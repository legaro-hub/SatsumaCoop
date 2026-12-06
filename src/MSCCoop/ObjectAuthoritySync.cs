using System;
using System.Collections.Generic;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// Ownership changes are transactions, not permission to run local physics early.
// A remote writer is frozen and acknowledges its last raw frame before the host
// changes the canonical epoch; the new writer adopts that frame in FixedUpdate.
sealed partial class ObjectSync
{
    readonly ObjectAuthorityLedger authority = new();
    readonly KekmetRigSync kekmetRig = new();
    readonly Dictionary<uint,uint> completedTransferTokens = new();
    ObjectAuthorityBroker authorityBroker;
    readonly Dictionary<uint, ObjectAuthoritySeed> authorityFrames = new();
    readonly Dictionary<uint, OwnerInfo> physicsReady = new();
    readonly Dictionary<uint, int> grantAfterStep = new();
    readonly HashSet<uint> grantPrepared = new();
    readonly Dictionary<uint, double> requestRetry = new();
    readonly Dictionary<uint, ObjectAuthorityRevoke> revoked = new();
    readonly Dictionary<uint, int> revokeAckAfterStep = new();
    readonly Dictionary<uint,uint> completedRevokes = new();
    sealed class Transfer
    {
        public NetObject Object;
        public byte Actor;
        public bool Release, Canonical, CanonicalHeld, Cancelled;
        public ObjectClaimIntent Claim;
        public ObjectReleaseIntent ReleaseIntent;
        public ObjectAuthorityRevoke Revoke;
        public double Retry;
    }
    readonly Dictionary<uint, Transfer> transfers = new();
    readonly List<uint> authorityIds = new();
    const int MaxOwnerDeliveries=ObjectAuthorityLedger.Capacity*Protocol.MaxRemotePlayers, OwnerDeliveriesPerUpdate=32;
    const double OwnerDeliveryRetry=.25;
    sealed class OwnerDelivery { public Connection Peer;public ObjectOwnerCommit Commit;public double Retry; }
    readonly List<OwnerDelivery> ownerDeliveries=new();
    int ownerDeliveryCursor;readonly List<Connection> ownerDeliveryOverflowPeers=new();
    public int PendingOwnerCommits=>ownerDeliveries.Count;
    uint transferSequence;
    ObjectPushAuthority pushAuthority;
    bool restoringAuthority;

    public event Action<NetObject, byte, ushort> PhysicsWriterPreparing;
    public event Action<NetObject> PhysicsWriterFreezing;
    // Dependencies may wait for an ordered semantic seed; they must not consult local Ready.
    public Func<NetObject, bool> PhysicsWriterDependenciesReady { get; set; }
    // Semantic final journals must be acknowledged while this owner/epoch is
    // still current, before an ownership intent or revoke ACK can advance it.
    public Func<NetObject, bool> PhysicsWriterFreezeDependenciesReady { get; set; }
    public byte EffectivePhysicsWriter(NetObject obj)
    {
        if (obj == null) return byte.MaxValue;
        int depth = 0;
        while (obj.AttachedTo != null && depth++ < 16) obj = obj.AttachedTo;
        return ObjectAuthorityMessages.EffectiveWriter(obj.Owner);
    }
    public bool IsPhysicsWriterReady(NetObject obj)
    {
        if (!Active || obj == null || IsNativeWearableSuspended(obj)) return false;
        int depth = 0;
        while (obj.AttachedTo != null && depth++ < 16) obj = obj.AttachedTo;
        if (boatRig.Manages(obj)) return obj.Owner.Owner == Local && !obj.Pending && !obj.Proxy;
        return EffectivePhysicsWriter(obj) == Local && !obj.Pending &&
            physicsReady.TryGetValue(obj.Id, out var ready) && ObjectAuthorityMessages.SameOwner(ready, obj.Owner);
    }
    void ClearAuthority()
    {
        ClearNativeWearables();
        restoringAuthority=true;ownerDeliveries.Clear();ownerDeliveryCursor=0;ownerDeliveryOverflowPeers.Clear();
        kekmetRig.Clear(); completedTransferTokens.Clear();
        authority.Clear(); authorityBroker = null; authorityFrames.Clear(); physicsReady.Clear();
        grantAfterStep.Clear(); grantPrepared.Clear(); requestRetry.Clear(); transfers.Clear(); revoked.Clear(); revokeAckAfterStep.Clear(); completedRevokes.Clear();
        if (pushAuthority != null) UnityEngine.Object.Destroy(pushAuthority);
        pushAuthority = null;
    }
    void BindAuthority()
    {
        restoringAuthority=false;
        authorityBroker = new ObjectAuthorityBroker(table, id => CaptureAuthoritySeed(registry.Find(id)));
        if(!kekmetRig.Bind(registry,session)) MSCLoader.ModConsole.Error("Кооператив: штатная физическая сборка трактора не найдена. Проверьте версию игры.");
        foreach (var obj in registry.Objects)
        {
            if (boatRig.Manages(obj)) continue;
            if (session.IsHost) { physicsReady[obj.Id] = obj.Owner; obj.Pending=false; EndProxy(obj); }
            else { obj.Pending = false; BeginProxy(obj); if(kekmetRig.Manages(obj))obj.GameKinematic=kekmetRig.RootNativeKinematic; }
        }
        var player = GameObject.Find("PLAYER");
        if (player != null) { pushAuthority = player.AddComponent<ObjectPushAuthority>(); pushAuthority.Owner = this; }
    }
    ObjectAuthoritySeed CaptureAuthoritySeedRaw(NetObject obj)
    {
        if (obj == null || obj.Go == null) return default;
        if (nativeWearables.TryGetValue(obj, out var worn))
        { var snapshot = worn.Seed; snapshot.Owner = obj.Owner; snapshot.Time = session.HostTime; return snapshot; }
        if ((Body(obj)==null || obj.Proxy) && authorityFrames.TryGetValue(obj.Id, out var raw) &&
            ObjectAuthorityMessages.SameOwner(raw.Owner, obj.Owner)) return raw;
        var body = Body(obj);
        var seed = new ObjectAuthoritySeed { Id = obj.Id, Owner = obj.Owner, Time = session.HostTime,
            Position = ToNet(body == null || body.isKinematic ? obj.Go.transform.position : body.position),
            Rotation = ToNet(body == null || body.isKinematic ? obj.Go.transform.rotation : body.rotation),
            Velocity = ToNet(body == null ? Vector3.zero : body.velocity),
            AngularVelocity = ToNet(body == null ? Vector3.zero : body.angularVelocity) };
        return seed;
    }
    ObjectAuthoritySeed CaptureAuthoritySeed(NetObject obj)
    {
        var seed = CaptureAuthoritySeedRaw(obj);
        return ObjectAuthorityMessages.ValidSeed(seed) ? seed : default;
    }
    ObjectAuthoritySeed FreezeAuthority(NetObject obj)
    {
        if (IsPhysicsWriterReady(obj)) { PhysicsWriterFreezing?.Invoke(obj); SendFinalVehiclePose(obj); }
        var seed = kekmetRig.Manages(obj)?kekmetRig.BeforeFreeze(obj):CaptureAuthoritySeed(obj);
        if (ObjectAuthorityMessages.ValidSeed(seed)) authorityFrames[obj.Id] = seed;
        physicsReady.Remove(obj.Id); obj.Pending = true;
        BeginProxy(obj);
        if(kekmetRig.Manages(obj))obj.GameKinematic=kekmetRig.RootNativeKinematic;
        return seed;
    }
    void EnforceAuthority(NetObject obj)
    {
        if (obj == null || obj.Go == null || IsNativeWearableSuspended(obj) || boatRig.Manages(obj) || hingeMotions.ContainsKey(obj)) return;
        if (session.IsHost && worldReady && !physicsReady.ContainsKey(obj.Id) && !obj.Owner.IsOwned && !obj.Pending &&
            !grantAfterStep.ContainsKey(obj.Id) && !transfers.ContainsKey(obj.Id)) physicsReady[obj.Id]=obj.Owner;
        if (IsPhysicsWriterReady(obj)) return;
        BeginProxy(obj);
        var body = Body(obj);
        if (body != null && !body.isKinematic) { obj.GameKinematic = false; body.isKinematic = true; }
        var v = obj.Vehicle;
        if (v == null) return;
        if (v.Drivetrain != null && v.Drivetrain.enabled) { v.DrivetrainWasEnabled=true; v.Drivetrain.enabled=false; }
        if (v.Controller != null && v.Controller.enabled) { v.ControllerWasEnabled=true; v.Controller.enabled=false; }
        foreach (var fsm in v.DriverOnly) if (fsm != null) fsm.enabled = false;
    }
    void QueueLocalClaim(NetObject obj, bool held)
    {
        if (authority.TryGetClaim(obj.Id, out var existing) && existing.Held == held) return;
        var old = obj.Owner;
        bool hasSeed = EffectivePhysicsWriter(obj) == Local && IsPhysicsWriterReady(obj);
        var seed = FreezeAuthority(obj);
        hasSeed &= ObjectAuthorityMessages.ValidSeed(seed);
        if (!authority.BeginClaim(obj.Id, old.Seq, held, hasSeed, seed, out var intent)) return;
        requestRetry[obj.Id] = session.Now + .5;
        if (session.IsHost) HandleAuthorityClaim(Local, intent);
        else SendClaim(intent);
    }
    void QueueLocalRelease(NetObject obj)
    {
        if (authority.TryGetRelease(obj.Id, out _)) return;
        var old = obj.Owner;
        if (old.Owner != Local) { CancelLocalClaim(obj); return; }
        bool hasSeed = IsPhysicsWriterReady(obj);
        var seed = FreezeAuthority(obj);
        hasSeed &= ObjectAuthorityMessages.ValidSeed(seed);
        if (!authority.BeginRelease(obj.Id, old.Seq, hasSeed, seed, out var intent)) return;
        requestRetry[obj.Id] = session.Now + .5;
        if (session.IsHost) HandleAuthorityRelease(Local, intent);
        else SendRelease(intent);
    }
    void CancelLocalClaim(NetObject obj)
    {
        if (!authority.TryGetClaim(obj.Id, out _) && !grantAfterStep.ContainsKey(obj.Id)) return;
        authority.Cancel(obj.Id); requestRetry.Remove(obj.Id); grantAfterStep.Remove(obj.Id);
        physicsReady.Remove(obj.Id); obj.Pending = true; BeginProxy(obj);
        // A grant already in flight is acknowledged by the ledger, then released
        // without ever enabling this claimant's physics.
        if (obj.Owner.Owner == Local) QueueLocalRelease(obj);
    }
    void SendClaim(ObjectClaimIntent intent)
    { var obj=registry.Find(intent.Id);if(PhysicsWriterFreezeDependenciesReady!=null&&!PhysicsWriterFreezeDependenciesReady(obj))return;if(!gifuParking.SendBeforeAck(obj))return;if(intent.HasSeed&&kekmetRig.Manages(obj))kekmetRig.SendBeforeAck(obj,session.HostConnection,0); var w = session.BeginMessage(MessageType.ObjectClaim); ObjectAuthorityMessages.WriteClaim(w, intent); session.Send(session.HostConnection, Channel.Control); }
    void SendRelease(ObjectReleaseIntent intent)
    { var obj=registry.Find(intent.Id);if(PhysicsWriterFreezeDependenciesReady!=null&&!PhysicsWriterFreezeDependenciesReady(obj))return;if(!gifuParking.SendBeforeAck(obj))return;if(intent.HasSeed&&kekmetRig.Manages(obj))kekmetRig.SendBeforeAck(obj,session.HostConnection,0); var w = session.BeginMessage(MessageType.ObjectRelease); ObjectAuthorityMessages.WriteRelease(w, intent); session.Send(session.HostConnection, Channel.Control); }
    Connection AuthorityConnection(byte slot)
    { foreach (var c in session.Connections) if (c.Established && c.Slot == slot) return c; return null; }
    bool ClaimPermitted(NetObject obj, byte actor, ObjectClaimIntent intent)
    {
        if (obj == null || obj.Go == null || obj.HostControlled || boatRig.Manages(obj) || actor >= Protocol.MaxPlayers || obj.AttachedTo != null) return false;
        if (!intent.Held && cargoSupports.IsBound(obj)) return false;
        var owner = table.Get(obj.Id);
        if(owner.Owner!=actor)
        {
            var actorPosition=actor==Local?GameObject.Find("PLAYER")?.transform.position:ActorWorldPosition?.Invoke(actor);
            if(!actorPosition.HasValue)return false;
            if(TryGetBounds(obj.Go,out var bounds))
            {if(bounds.SqrDistance(actorPosition.Value)>4f*4f)return false;}
            else if((actorPosition.Value-obj.Go.transform.position).sqrMagnitude>4f*4f)return false;
        }
        return owner.Owner == actor || !owner.IsOwned || !owner.Held && intent.Held;
    }
    void HandleAuthorityClaim(byte actor, ObjectClaimIntent intent)
    {
        var obj = registry.Find(intent.Id);
        if (authorityBroker == null || obj == null) return;
        if(authorityBroker.TryGetReceipt(actor,intent,out var cached)){PublishOwnerCommit(obj,cached);return;}
        bool permitted = !IsNativeWearableSuspended(obj) && !authorityBroker.IsRetired(actor,intent.RequestSequence) && ClaimPermitted(obj, actor, intent);
        if(intent.HasSeed&&kekmetRig.Manages(obj)&&!kekmetRig.MatchesFrozenSeed(obj,0,intent.Seed))permitted=false;
        var old = table.Get(intent.Id);
        if(intent.HasSeed && ObjectAuthorityMessages.MatchesSeedContext(intent.Seed,obj.Id,old,actor)) authorityFrames[obj.Id]=intent.Seed;
        if (permitted && intent.ExpectedOwnerSequence == old.Seq && ObjectAuthorityMessages.ValidClaim(intent) &&
            (!intent.HasSeed || ObjectAuthorityMessages.MatchesSeedContext(intent.Seed, obj.Id, old, actor)))
        {
            if (transfers.TryGetValue(obj.Id, out var pending))
            {
                if (!pending.Canonical && !pending.Release && pending.Actor == actor && pending.Claim.RequestSequence == intent.RequestSequence) SendRevoke(pending);
                return; // Ordered arbitration; never start two grants for one epoch.
            }
            if (intent.HasSeed) authorityFrames[obj.Id] = intent.Seed;
            if (NeedsRevoke(obj, actor, intent.HasSeed))
            { StartTransfer(new Transfer { Object = obj, Actor = actor, Claim = intent }); return; }
            FreezeHostWriter(obj);
        }
        if (!authorityBroker.ProcessClaim(actor, intent, permitted, out var commit, out _)) return;
        if (commit.Accepted && intent.Held) { cargoSupports.Remove(obj); cargoSeeds.Remove(obj); }
        PublishOwnerCommit(obj, commit);
    }
    void HandleAuthorityRelease(byte actor, ObjectReleaseIntent intent)
    {
        var obj = registry.Find(intent.Id);
        if (authorityBroker == null || obj == null || obj.HostControlled || boatRig.Manages(obj)) return;
        if(authorityBroker.TryGetReceipt(actor,intent,out var cached)){PublishOwnerCommit(obj,cached);return;}
        bool permitted = !IsNativeWearableSuspended(obj) && !authorityBroker.IsRetired(actor,intent.RequestSequence) && !cargoSupports.IsBound(obj);
        if(intent.HasSeed&&kekmetRig.Manages(obj)&&!kekmetRig.HasFrozen(obj,0,obj.Owner))permitted=false;
        var old = table.Get(obj.Id);
        if(intent.HasSeed && ObjectAuthorityMessages.MatchesSeedContext(intent.Seed,obj.Id,old,actor)) authorityFrames[obj.Id]=intent.Seed;
        if (permitted && old.Owner == actor && old.Seq == intent.ExpectedOwnerSequence && ObjectAuthorityMessages.ValidRelease(intent) &&
            (!intent.HasSeed || ObjectAuthorityMessages.MatchesSeedContext(intent.Seed, obj.Id, old, actor)))
        {
            if (transfers.ContainsKey(obj.Id)) return;
            if (intent.HasSeed) authorityFrames[obj.Id] = intent.Seed;
            if (NeedsRevoke(obj, actor, intent.HasSeed))
            { StartTransfer(new Transfer { Object = obj, Actor = actor, Release = true, ReleaseIntent = intent }); return; }
            FreezeHostWriter(obj);
        }
        if (!authorityBroker.ProcessRelease(actor, intent, permitted, out var commit, out _)) return;
        PublishOwnerCommit(obj, commit);
    }
    bool NeedsRevoke(NetObject obj, byte actor, bool actorFrozen)
    {
        byte old = EffectivePhysicsWriter(obj);
        return old != Local && !(old == actor && actorFrozen) && AuthorityConnection(old) != null;
    }
    void FreezeHostWriter(NetObject obj)
    { if (EffectivePhysicsWriter(obj) == Local) { FreezeAuthority(obj);if(kekmetRig.Manages(obj))kekmetRig.SendBeforeAck(obj,null,0); } }
    void StartTransfer(Transfer transfer)
    {
        var obj = transfer.Object;
        transferSequence++; if (transferSequence == 0) transferSequence++;
        transfer.Revoke = new ObjectAuthorityRevoke { Id = obj.Id, TransferSequence = transferSequence, Owner = obj.Owner };
        transfer.Retry = session.Now + .5; transfers[obj.Id] = transfer; SendRevoke(transfer);
    }
    void SendRevoke(Transfer transfer)
    {
        var to = AuthorityConnection(ObjectAuthorityMessages.EffectiveWriter(transfer.Revoke.Owner));
        if (to == null) return;
        var w = session.BeginMessage(MessageType.ObjectRevoke);
        ObjectAuthorityMessages.WriteRevoke(w, transfer.Revoke); session.Send(to, Channel.Control);
    }
    void ReadRevoke(Connection from, BitReader r)
    {
        if (session.IsHost || from != session.HostConnection || !ObjectAuthorityMessages.TryReadRevoke(r, out var value)) return;
        var obj = registry.Find(value.Id);
        if (obj == null || boatRig.Manages(obj) || !ObjectAuthorityMessages.SameOwner(value.Owner, obj.Owner) || EffectivePhysicsWriter(obj) != Local) return;
        if(completedRevokes.TryGetValue(obj.Id,out var done)&&unchecked((int)(value.TransferSequence-done))<=0)return;
        if (revoked.TryGetValue(obj.Id, out var previous) && previous.TransferSequence != value.TransferSequence && unchecked((int)(value.TransferSequence-previous.TransferSequence)) <= 0) return;
        if (!revoked.TryGetValue(obj.Id, out previous) || previous.TransferSequence != value.TransferSequence) FreezeAuthority(obj);
        revoked[obj.Id] = value; revokeAckAfterStep[obj.Id] = fixedStep + 1;
    }
    void ReadRevokeAck(Connection from, BitReader r)
    {
        if (!session.IsHost || from == null || !ObjectAuthorityMessages.TryReadAck(r, out var ack)) return;
        if (!transfers.TryGetValue(ack.Seed.Id, out var transfer) || ack.TransferSequence != transfer.Revoke.TransferSequence ||
            !ObjectAuthorityMessages.MatchesSeedContext(ack.Seed, transfer.Object.Id, transfer.Revoke.Owner, from.Slot) ||
            !ObjectAuthorityMessages.SameOwner(transfer.Object.Owner, transfer.Revoke.Owner) ||
            kekmetRig.Manages(transfer.Object)&&!kekmetRig.MatchesFrozenSeed(transfer.Object,ack.TransferSequence,ack.Seed)) return;
        authorityFrames[ack.Seed.Id] = ack.Seed; transfers.Remove(ack.Seed.Id);completedTransferTokens[ack.Seed.Id]=ack.TransferSequence;
        if(transfer.Cancelled)
        { PublishOwnerCommit(transfer.Object,new ObjectOwnerCommit{Seed=ack.Seed,Requester=Ownership.NoOwner,Accepted=true});return; }
        if (transfer.Canonical) CompleteCanonicalTransfer(transfer.Object, transfer.Actor, transfer.CanonicalHeld);
        else if (transfer.Release) HandleAuthorityReleaseAfterRevoke(transfer.Actor, transfer.ReleaseIntent);
        else HandleAuthorityClaimAfterRevoke(transfer.Actor, transfer.Claim);
    }
    void HandleAuthorityReleaseAfterRevoke(byte actor,ObjectReleaseIntent intent)
    {
        var obj=registry.Find(intent.Id);
        if(obj==null||!authorityBroker.ProcessRelease(actor,intent,!cargoSupports.IsBound(obj),out var commit,out _))return;
        PublishOwnerCommit(obj,commit);
    }
    void HandleAuthorityClaimAfterRevoke(byte actor, ObjectClaimIntent intent)
    {
        var obj = registry.Find(intent.Id);
        if (obj == null || !authorityBroker.ProcessClaim(actor, intent, ClaimPermitted(obj, actor, intent), out var commit, out _)) return;
        if (commit.Accepted && intent.Held) { cargoSupports.Remove(obj); cargoSeeds.Remove(obj); }
        PublishOwnerCommit(obj, commit);
    }
    void PublishOwnerCommit(NetObject obj, ObjectOwnerCommit commit)
    {
        if (!ObjectAuthorityMessages.ValidCommit(commit)) return;
        if(!commit.Accepted&&kekmetRig.Manages(obj)&&kekmetRig.HasFrozen(obj,0,obj.Owner))
            kekmetRig.ResumeSameEpoch(obj,obj.Owner,0);
        if(commit.Accepted&&kekmetRig.Manages(obj))
        {
            uint token=completedTransferTokens.TryGetValue(obj.Id,out var transferToken)?transferToken:0;
            if(ObjectAuthorityMessages.SameOwner(obj.Owner,commit.Seed.Owner)&&token!=0)
            {if(!kekmetRig.ResumeSameEpoch(obj,obj.Owner,token))return;}
            else if(!kekmetRig.Reepoch(obj,obj.Owner,commit.Seed.Owner,token))return;
        }
        if(commit.Accepted) PhysicsWriterPreparing?.Invoke(obj,ObjectAuthorityMessages.EffectiveWriter(commit.Seed.Owner),commit.Seed.Owner.Seq);
        AcceptOwnerCommit(obj, commit);
        foreach(var peer in session.Connections)
        {
            if(!CurrentAuthorityPeer(peer))continue;
            if(!SendOwnerDelivery(peer,commit))QueueOwnerDelivery(peer,commit);
        }
        completedTransferTokens.Remove(obj.Id);
    }
    bool CurrentAuthorityPeer(Connection peer)=>peer!=null&&peer.Established&&session.Connections.Contains(peer)&&peer.Slot<Protocol.MaxPlayers&&session.Players[peer.Slot]!=null&&session.Players[peer.Slot].Id==peer.Id;
    bool CurrentOwnerDelivery(OwnerDelivery value)=>CurrentAuthorityPeer(value.Peer)&&registry.Find(value.Commit.Seed.Id)!=null&&ObjectAuthorityMessages.SameOwner(table.Get(value.Commit.Seed.Id),value.Commit.Seed.Owner);
    bool SendOwnerDelivery(Connection peer,ObjectOwnerCommit commit)
    {
        var obj=registry.Find(commit.Seed.Id);if(obj==null||!CurrentAuthorityPeer(peer))return false;
        // Retry the exact prepared articulated frame before its generic owner receipt.
        // This only resends immutable data; it never freezes or re-enters native actions.
        if(kekmetRig.Manages(obj)&&!kekmetRig.SendCanonicalGrant(obj,peer,commit.Seed.Owner,commit.Accepted))return false;
        var w=session.BeginMessage(MessageType.ObjectOwner);ObjectAuthorityMessages.WriteCommit(w,commit);return session.Send(peer,Channel.Control);
    }
    void QueueOwnerDelivery(Connection peer,ObjectOwnerCommit commit)
    {
        for(int i=ownerDeliveries.Count-1;i>=0;i--)
        {
            var value=ownerDeliveries[i];
            if(!CurrentOwnerDelivery(value)){ownerDeliveries.RemoveAt(i);continue;}
            if(ReferenceEquals(value.Peer,peer)&&value.Commit.Seed.Id==commit.Seed.Id&&value.Commit.Requester==commit.Requester&&value.Commit.RequestSequence==commit.RequestSequence)
            {if(commit.Seed.Time>=value.Commit.Seed.Time)value.Commit=commit;return;}
        }
        if(ownerDeliveries.Count>=MaxOwnerDeliveries){if(!ownerDeliveryOverflowPeers.Contains(peer))ownerDeliveryOverflowPeers.Add(peer);return;}
        ownerDeliveries.Add(new OwnerDelivery{Peer=peer,Commit=commit,Retry=session.Now+OwnerDeliveryRetry});
    }
    void RetryOwnerDeliveries()
    {
        // Overflow only removes the affected established guest through normal cleanup.
        // Host simulation and other peers remain alive; no required grant is silently lost.
        for(int i=ownerDeliveryOverflowPeers.Count-1;i>=0;i--)
        {
            var peer=ownerDeliveryOverflowPeers[i];ownerDeliveryOverflowPeers.RemoveAt(i);
            if(session.DisconnectPeer(peer))MSCLoader.ModConsole.Error("Кооператив: гость отключён из-за переполнения очереди физики.");
        }
        for(int examined=0;ownerDeliveries.Count>0&&examined<OwnerDeliveriesPerUpdate;examined++)
        {
            ownerDeliveryCursor%=ownerDeliveries.Count;var value=ownerDeliveries[ownerDeliveryCursor];
            bool remove=!CurrentOwnerDelivery(value);
            if(!remove&&session.Now>=value.Retry){value.Retry=session.Now+OwnerDeliveryRetry;remove=SendOwnerDelivery(value.Peer,value.Commit);}
            if(remove)ownerDeliveries.RemoveAt(ownerDeliveryCursor);else ownerDeliveryCursor++;
        }
    }
    void ReadOwnerCommit(Connection from, BitReader r)
    {
        if (session.IsHost || from != session.HostConnection || !ObjectAuthorityMessages.TryReadCommit(r, out var commit)) return;
        var obj = registry.Find(commit.Seed.Id); if (obj == null || boatRig.Manages(obj)) return;
        AcceptOwnerCommit(obj, commit);
    }
    void AcceptOwnerCommit(NetObject obj, ObjectOwnerCommit commit)
    {
        var info = commit.Seed.Owner;
        if (!ObjectAuthorityMessages.ValidCommit(commit) || info.Seq != obj.Owner.Seq && !Seq.IsNewer(info.Seq, obj.Owner.Seq) ||
            info.Seq == obj.Owner.Seq && !ObjectAuthorityMessages.SameOwner(info, obj.Owner)) return;
        bool changed = !ObjectAuthorityMessages.SameOwner(obj.Owner, info);
        if (changed) { physicsReady.Remove(obj.Id); grantAfterStep.Remove(obj.Id); grantPrepared.Remove(obj.Id); }
        ApplyOwner(obj, info);
        var result = authority.Receive(commit, Local, obj.Owner);
        if (!result.Canonical || result.Reply == ObjectAuthorityReply.Stale) return;
        authorityFrames[obj.Id] = commit.Seed;
        if (changed || obj.Proxy)
        {
            BeginProxy(obj); obj.Buffer.Clear();
            obj.Buffer.Add(commit.Seed.Time, session.HostTime, new MotionState { Position=commit.Seed.Position, Rotation=commit.Seed.Rotation,
                Velocity=commit.Seed.Velocity, AngularVelocity=commit.Seed.AngularVelocity });
        }
        if (result.RequiresRelease) { QueueLocalRelease(obj); return; }
        if(result.Reply==ObjectAuthorityReply.Denied&&commit.Requester==Local)DropDeniedPickup(obj);
        if ((!commit.Accepted||revoked.ContainsKey(obj.Id)) && EffectivePhysicsWriter(obj) == Local && !IsPhysicsWriterReady(obj))
            authority.RearmCanonical(commit.Seed,Local,obj.Owner);
        if (authority.TryPeekGrant(obj.Id, obj.Owner, out _)) { obj.Pending = true; BeginProxy(obj); grantAfterStep[obj.Id] = fixedStep + 1; grantPrepared.Remove(obj.Id); }
        else if (EffectivePhysicsWriter(obj) != Local) obj.Pending = false;
        if (!authority.TryGetClaim(obj.Id,out _)&&!authority.TryGetRelease(obj.Id,out _))requestRetry.Remove(obj.Id);
        if (changed) { revoked.Remove(obj.Id); revokeAckAfterStep.Remove(obj.Id); }
    }
    void AuthorityFixedUpdate()
    {
        authorityIds.Clear(); foreach (var pair in revokeAckAfterStep) if (fixedStep >= pair.Value) authorityIds.Add(pair.Key);
        foreach (var id in authorityIds)
        {
            if (!revoked.TryGetValue(id, out var revoke) || !authorityFrames.TryGetValue(id, out var seed) ||
                !ObjectAuthorityMessages.SameOwner(seed.Owner, revoke.Owner)) { revokeAckAfterStep.Remove(id); continue; }
            var obj=registry.Find(id);
            if(PhysicsWriterFreezeDependenciesReady!=null&&!PhysicsWriterFreezeDependenciesReady(obj))continue;
            if(!gifuParking.SendBeforeAck(obj))continue;
            if(kekmetRig.Manages(obj)&&!kekmetRig.SendBeforeAck(obj,session.HostConnection,revoke.TransferSequence))continue;
            var w = session.BeginMessage(MessageType.ObjectRevokeAck);
            ObjectAuthorityMessages.WriteAck(w, new ObjectAuthorityAck { TransferSequence=revoke.TransferSequence, Seed=seed });
            session.Send(session.HostConnection, Channel.Control); revokeAckAfterStep.Remove(id);
        }
        authorityIds.Clear(); foreach (var pair in grantAfterStep) if (fixedStep >= pair.Value) authorityIds.Add(pair.Key);
        foreach (var id in authorityIds)
        {
            var obj = registry.Find(id);
            if (obj == null || obj.Go == null || !authority.TryPeekGrant(id, obj.Owner, out var seed)) { grantAfterStep.Remove(id); continue; }
            if (IsNativeWearableSuspended(obj)) continue;
            if(kekmetRig.Manages(obj)&&!kekmetRig.CanCommitWriter(obj,obj.Owner))continue;
            if(PhysicsWriterDependenciesReady != null && !PhysicsWriterDependenciesReady(obj))continue;
            if(grantPrepared.Add(id))PhysicsWriterPreparing?.Invoke(obj, Local, obj.Owner.Seq);
            if(kekmetRig.Manages(obj)&&!kekmetRig.CommitWriter(obj,seed))continue;
            var body = Body(obj);
            if (body != null)
            {
                body.position = ToUnity(seed.Position); body.rotation = ToUnity(seed.Rotation);
                obj.Go.transform.position=body.position; obj.Go.transform.rotation=body.rotation;
            }
            // A native assembled part has no body: retain its parent-local pose.
            if(obj.Vehicle!=null)ApplyVehicle(obj.Vehicle);
            foreach(var part in attached)
            {
                if(part.AttachedTo!=obj||hingeMotions.ContainsKey(part))continue;
                var child=Body(part);if(child==null)continue;
                var offset=ToUnity(seed.Rotation)*part.LocalPositionTarget;
                child.position=ToUnity(seed.Position)+offset;child.rotation=ToUnity(seed.Rotation)*part.LocalRotationTarget;
                part.LocalPosition=part.LocalPositionTarget;part.LocalRotation=part.LocalRotationTarget;
            }
            physicsReady[id]=obj.Owner; obj.Pending=false; EndProxy(obj);
            if (body != null && !body.isKinematic) { body.velocity=ToUnity(seed.Velocity); body.angularVelocity=ToUnity(seed.AngularVelocity); body.WakeUp(); }
            if (!authority.CompleteGrant(id,obj.Owner)) { physicsReady.Remove(id); obj.Pending=true; BeginProxy(obj); continue; }
            grantAfterStep.Remove(id); grantPrepared.Remove(id); requestRetry.Remove(id);
            if(revoked.TryGetValue(id,out var completedRevoke)){completedRevokes[id]=completedRevoke.TransferSequence;revoked.Remove(id);revokeAckAfterStep.Remove(id);}
        }
    }
    void AuthorityUpdate()
    {
        RetryOwnerDeliveries();if(!Active)return;
        kekmetRig.Update();
        authorityIds.Clear(); foreach(var pair in requestRetry) if(session.Now>=pair.Value)authorityIds.Add(pair.Key);
        foreach(var id in authorityIds)
        {
            requestRetry[id]=session.Now+.5;
            if(authority.TryGetClaim(id,out var claim)){if(session.IsHost)HandleAuthorityClaim(Local,claim);else SendClaim(claim);}
            else if(authority.TryGetRelease(id,out var release)){if(session.IsHost)HandleAuthorityRelease(Local,release);else SendRelease(release);}
            else requestRetry.Remove(id);
        }
        if(!session.IsHost)return;
        foreach(var transfer in transfers.Values)if(session.Now>=transfer.Retry){transfer.Retry=session.Now+.5;SendRevoke(transfer);}
    }
    void TransferCanonical(NetObject obj, byte actor, bool held)
    {
        if(obj==null||transfers.ContainsKey(obj.Id))return;
        // A canonical no-op must not freeze the only default-host solver and then
        // return without a commit/grant. Existing transactions remain untouched above.
        if(actor==Ownership.NoOwner&&!table.Get(obj.Id).IsOwned)return;
        if(NeedsRevoke(obj,actor,false)){StartTransfer(new Transfer{Object=obj,Actor=actor,Canonical=true,CanonicalHeld=held});return;}
        FreezeHostWriter(obj); CompleteCanonicalTransfer(obj,actor,held);
    }
    void CompleteCanonicalTransfer(NetObject obj,byte actor,bool held)
    {
        var seed=CaptureAuthoritySeed(obj);
        var current=table.Get(obj.Id);
        OwnerInfo owner;
        if(actor==Ownership.NoOwner)
        { if(!current.IsOwned)return; if(!table.Release(obj.Id,current.Owner,out owner))return; }
        else
        {
            if(current.IsOwned&&current.Owner!=actor){if(current.Held||!table.Release(obj.Id,current.Owner,out _))return;}
            if(!table.TryClaim(obj.Id,actor,held,out owner))return;
        }
        seed.Owner=owner;
        PublishOwnerCommit(obj,new ObjectOwnerCommit{Seed=seed,Requester=Ownership.NoOwner,Accepted=true});
    }
    void BroadcastOwner(uint id,OwnerInfo info,NetObject withPose)
    {
        var obj=registry.Find(id);if(obj==null||boatRig.Manages(obj))return;
        var seed=CaptureAuthoritySeed(obj);seed.Owner=info;
        PublishOwnerCommit(obj,new ObjectOwnerCommit{Seed=seed,Requester=Ownership.NoOwner,Accepted=true});
    }
    void AuthorityPlayerLeft(byte actor)
    {
        if(!session.IsHost)return;
        authorityBroker?.ResetActor(actor);
        authorityIds.Clear();
        foreach(var pair in transfers)
        {
            if(ObjectAuthorityMessages.EffectiveWriter(pair.Value.Revoke.Owner)==actor)authorityIds.Add(pair.Key);
            else if(pair.Value.Actor==actor)pair.Value.Cancelled=true;
        }
        foreach(var id in authorityIds)transfers.Remove(id);
    }
    // Read-only, command-driven transaction inspection. No native action or retry runs here.
    public void DumpAuthority(System.IO.TextWriter writer)
    {
        writer.WriteLine("authority ledger="+authority.Count+" ready="+physicsReady.Count+" grants="+grantAfterStep.Count+" transfers="+transfers.Count+" revoked="+revoked.Count+" retries="+requestRetry.Count+" ownerOutbox="+ownerDeliveries.Count+" fixed="+fixedStep);
        writer.WriteLine("id\tname\towner\tready\tpending\tproxy\tgrantAfter\tprepared\tretry\ttransfer\trevoked\tframe\tledger");
        foreach(var obj in registry.Objects)
        {
            if(!obj.Pending&&!grantAfterStep.ContainsKey(obj.Id)&&!transfers.ContainsKey(obj.Id)&&!revoked.ContainsKey(obj.Id)&&!requestRetry.ContainsKey(obj.Id))continue;
            int after;double retry;Transfer transfer;ObjectAuthorityRevoke revoke;ObjectAuthoritySeed frame;
            string tx=transfers.TryGetValue(obj.Id,out transfer)?"actor="+transfer.Actor+",canonical="+transfer.Canonical+",release="+transfer.Release+",cancelled="+transfer.Cancelled+",token="+transfer.Revoke.TransferSequence:"-";
            string rev=revoked.TryGetValue(obj.Id,out revoke)?revoke.TransferSequence+"/"+revoke.Owner.Owner+"/"+revoke.Owner.Seq:"-";
            string raw=authorityFrames.TryGetValue(obj.Id,out frame)?"valid="+ObjectAuthorityMessages.ValidSeed(frame)+",owner="+frame.Owner.Owner+"/"+frame.Owner.Seq+",time="+frame.Time.ToString("R",System.Globalization.CultureInfo.InvariantCulture):"-";
            writer.WriteLine(obj.Id.ToString("x8")+"\t"+(obj.Go==null?"null":obj.Go.name)+"\t"+obj.Owner.Owner+"/"+obj.Owner.Seq+"/"+obj.Owner.Held+"\t"+IsPhysicsWriterReady(obj)+"\t"+obj.Pending+"\t"+obj.Proxy+"\t"+(grantAfterStep.TryGetValue(obj.Id,out after)?after:-1)+"\t"+grantPrepared.Contains(obj.Id)+"\t"+(requestRetry.TryGetValue(obj.Id,out retry)?retry.ToString("R",System.Globalization.CultureInfo.InvariantCulture):"-")+"\t"+tx+"\t"+rev+"\t"+raw+"\t"+authority.DebugState(obj.Id));
        }
    }
    public bool IsPhysicsWriterFinalizing(NetObject obj,byte actor,ushort epoch)
    {
        if(obj==null||obj.Owner.Seq!=epoch||EffectivePhysicsWriter(obj)!=actor)return false;
        return transfers.ContainsKey(obj.Id)||revoked.ContainsKey(obj.Id);
    }
    bool LoadBodies(Transform tool,Transform lift,System.Func<NetObject,bool> visit)
    {
        var own=tool==null?null:registry.Find(tool.gameObject);
        if(own!=null&&!visit(own))return false;
        if(lift==null)return true;
        foreach(var collider in Physics.OverlapSphere(lift.position,LoadReach))
        {
            var body=collider.attachedRigidbody;var load=body==null?null:registry.Find(body.gameObject);
            int depth=0;while(load!=null&&load.AttachedTo!=null&&depth++<16)load=load.AttachedTo;
            if(load!=null&&!visit(load))return false;
        }
        return true;
    }
    public bool IsLoadPhysicsReady(Transform tool,Transform lift)=>LoadBodies(tool,lift,obj=>IsPhysicsWriterReady(obj));
    public void CancelLoadClaim(Transform tool,Transform lift)
    {LoadBodies(tool,lift,obj=>{CancelLocalClaim(obj);return true;});}
    public void OnLocalPush(Collider collider)
    {
        if(!Active||!worldReady||collider==null)return;
        var rb=collider.attachedRigidbody;var obj=rb==null?null:registry.Find(rb.gameObject);
        if(obj==null||obj.FixedAnchor||obj.HostControlled||boatRig.Manages(obj)||obj.Owner.Held)return;
        int depth=0;while(obj.AttachedTo!=null&&depth++<16)obj=obj.AttachedTo;
        if(EffectivePhysicsWriter(obj)!=Local&&!obj.Owner.IsOwned)Claim(obj,false);
    }
}

sealed class ObjectPushAuthority : MonoBehaviour
{
    public ObjectSync Owner;
    CharacterController controller;
    void Awake(){controller=GetComponent<CharacterController>();}
    void OnControllerColliderHit(ControllerColliderHit hit){if(hit!=null)Owner?.OnLocalPush(hit.collider);}
    void OnTriggerStay(Collider collider)
    {
        // Loose remote copies are ray-pickable triggers. Request authority only
        // while walking into one, then let the native dynamic solver push it.
        if(controller!=null&&controller.enabled&&controller.velocity.sqrMagnitude>.04f)Owner?.OnLocalPush(collider);
    }
}
