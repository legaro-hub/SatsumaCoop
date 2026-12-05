using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// BOAT is one native jointed assembly, never three independent generic object proxies.
// A parked boat keeps its last live writer; only a new driver, death or disconnect changes it.
sealed class BoatRigSync
{
    readonly BoatRigPhysics physics = new();
    readonly BoatRigBuffer buffer = new();
    readonly List<Collider> driverColliders = new();
    readonly List<bool> driverColliderFlags = new();
    readonly List<Connection> readyPeers = new();
    SendSchedule schedule;
    PlayMakerFSM drive;
    Session session;
    Ownership table;
    BoatRigFrame latest;
    bool authority, haveSequence;
    uint epoch, receivedSequence, sentSequence;
    double latestTime, nextAuthorityRefresh, nextReleaseRetry;
    bool releasePending;
    BoatRigState pendingRelease;

    public bool Manages(NetObject obj) => physics.Manages(obj);
    bool Bound => session != null && physics.Root != null;
    byte Local => session.LocalSlot;

    public bool Bind(ObjectRegistry registry, Session newSession, Ownership owners)
    {
        Clear();
        session = newSession; table = owners;
        if (!physics.Bind(registry)) return false;
        latest = physics.Capture(); latestTime = session.HostTime;
        foreach (var fsm in physics.Root.Go.GetComponentsInChildren<PlayMakerFSM>(true))
        {
            if (fsm.FsmName != "PlayerTrigger" || fsm.gameObject.name != "DriveTrigger") continue;
            drive = fsm;
            foreach (var collider in fsm.GetComponents<Collider>())
            { driverColliders.Add(collider); driverColliderFlags.Add(collider.enabled); }
            break;
        }
        if (session.IsHost)
        {
            epoch = BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0);
            if (epoch == 0) epoch = 1;
            var stale = table.Get(physics.Root.Id);
            if (stale.IsOwned) table.Release(physics.Root.Id, stale.Owner, out _);
            table.TryClaim(physics.Root.Id, 0, false, out var owner);
            ApplyAuthority(new BoatRigAuthority { RootId = physics.Root.Id, Epoch = epoch, Owner = owner,
                Frame = latest, TimeMilliseconds = Milliseconds(latestTime) });
        }
        else
        {
            // No local buoyancy/controls may run while the reliable initial authority is loading.
            Mirror(new OwnerInfo { Owner = 0 });
            physics.QueueWriter(false, latest);
        }
        return true;
    }

    public void Clear()
    {
        physics.DisposeRestore();
        for (var i = 0; i < driverColliders.Count; i++)
            if (driverColliders[i] != null) driverColliders[i].enabled = driverColliderFlags[i];
        driverColliders.Clear(); driverColliderFlags.Clear(); drive = null;
        buffer.Clear(); schedule.Clear(); authority = haveSequence = false;
        epoch = receivedSequence = sentSequence = 0; session = null; table = null;
        readyPeers.Clear(); releasePending = false; pendingRelease = default;
        latestTime = nextAuthorityRefresh = nextReleaseRetry = 0;
    }

    // true means this object is reserved to the boat path, including its two native children.
    public bool RequestClaim(NetObject obj, bool held)
    {
        if (!Manages(obj)) return false;
        if (!Bound || obj != physics.Root) return true;
        if (session.IsHost) HostClaim(Local, held, null);
        else
        {
            obj.Pending = true;
            var w = session.BeginMessage(MessageType.ObjectClaim);
            w.WriteUInt(obj.Id); w.WriteBool(held);
            session.Send(session.HostConnection, Channel.Control);
        }
        return true;
    }

    public bool HandleClaim(Connection from, NetObject obj, bool held)
    {
        if (!Manages(obj)) return false;
        if (obj == physics.Root && from != null && from.Established && from.Slot < Protocol.MaxPlayers)
            HostClaim(from.Slot, held, from);
        return true;
    }

    void HostClaim(byte actor, bool held, Connection reply)
    {
        if (!Bound || !session.IsHost || !authority) return;
        var frame = CurrentFrame();
        if (!BoatRigCodec.ValidFrame(frame)) return;
        if (!table.TryClaim(physics.Root.Id, actor, held, out var owner))
        { if (reply != null) SendAuthority(reply); return; }
        var message = new BoatRigAuthority { RootId = physics.Root.Id, Epoch = epoch, Owner = owner,
            Frame = frame, TimeMilliseconds = Milliseconds(session.HostTime) };
        ApplyAuthority(message);
        BroadcastAuthority(message);
    }

    void Mirror(OwnerInfo owner)
    {
        physics.Root.Owner = physics.Hull.Owner = physics.Head.Owner = owner;
        physics.Root.Pending = physics.Hull.Pending = physics.Head.Pending = false;
        physics.Root.RestSteps = physics.Hull.RestSteps = physics.Head.RestSteps = 0;
        bool heldElsewhere = owner.Held && owner.Owner != Local;
        for (var i = 0; i < driverColliders.Count; i++)
            if (driverColliders[i] != null) driverColliders[i].enabled = driverColliderFlags[i] && !heldElsewhere;
        if (heldElsewhere && drive != null && drive.ActiveStateName == "Player in car")
            drive.SendEvent("MSCCOOP_LEAVE_SEAT");
    }

    bool ApplyAuthority(BoatRigAuthority message)
    {
        if (!Bound || message.RootId != physics.Root.Id || !BoatRigCodec.ValidAuthority(message)) return false;
        var previous = physics.Root.Owner;
        if (authority && message.Epoch != epoch) return false;
        if (authority && message.Owner.Seq != previous.Seq && !Seq.IsNewer(message.Owner.Seq, previous.Seq)) return false;
        if (authority && message.Owner.Seq == previous.Seq)
        {
            // A denied simultaneous claim may repeat canonical authority. Never rewind the rig.
            if (message.Owner.Owner != previous.Owner || message.Owner.Held != previous.Held) return false;
            Mirror(previous); return true;
        }
        bool sameWriter = authority && previous.Owner == message.Owner.Owner;
        bool local = message.Owner.Owner == Local;
        bool correctMode = local ? physics.Mode == BoatRigMode.Writer || physics.Mode == BoatRigMode.PendingWriter
            : physics.Mode == BoatRigMode.Replica;
        if (!sameWriter || !correctMode)
        {
            if (!physics.QueueWriter(local, message.Frame)) return false;
            buffer.Clear();
        }
        // An ordinary driver exit changes the packet epoch only; it keeps native physics intact.
        authority = true; epoch = message.Epoch; haveSequence = false;
        receivedSequence = sentSequence = message.Sequence;
        latest = message.Frame; latestTime = message.TimeMilliseconds / 1000.0;
        if (!local) buffer.Add(latestTime, session.HostTime, latest);
        if (releasePending && (message.Owner.Owner != Local || message.Owner.Seq != pendingRelease.OwnerSeq)) releasePending = false;
        Mirror(message.Owner);
        return true;
    }

    public bool OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if (type != MessageType.BoatRigState && type != MessageType.BoatRigAuthority && type != MessageType.BoatRigRelease) return false;
        if (!Bound || from == null || !from.Established) return true;
        if (type == MessageType.BoatRigAuthority)
        {
            if (!session.IsHost && from == session.HostConnection && BoatRigCodec.TryReadAuthority(reader, out var owner))
                ApplyAuthority(owner);
            return true;
        }
        if (type == MessageType.BoatRigRelease)
        {
            if (session.IsHost && BoatRigCodec.TryReadRelease(reader, out var release) && SourceMatches(from, release) &&
                (!haveSequence || BoatRigCodec.IsNewerSequence(release.Sequence, receivedSequence)) &&
                release.TimeMilliseconds / 1000.0 <= session.HostTime + 2 &&
                release.TimeMilliseconds / 1000.0 >= session.HostTime - 10)
            {
                // Death publishes this before PlayerLife; authenticated ownership is the proof.
                latest = release.Frame; latestTime = release.TimeMilliseconds / 1000.0;
                FallbackToHost();
            }
            return true;
        }
        if (!BoatRigCodec.TryReadState(reader, out var state) || !authority || state.RootId != physics.Root.Id ||
            state.Epoch != epoch || state.Owner != physics.Root.Owner.Owner || state.OwnerSeq != physics.Root.Owner.Seq ||
            state.Owner == Local || session.IsHost && !SourceMatches(from, state) ||
            !session.IsHost && from != session.HostConnection ||
            haveSequence && !BoatRigCodec.IsNewerSequence(state.Sequence, receivedSequence)) return true;
        double time = state.TimeMilliseconds / 1000.0;
        if (time > session.HostTime + 2 || time < session.HostTime - 10 || time <= latestTime && haveSequence) return true;
        if (!buffer.Add(time, session.HostTime, state.Frame)) return true;
        latest = state.Frame; latestTime = time; receivedSequence = state.Sequence; haveSequence = true;
        if (session.IsHost)
        {
            var w = session.BeginMessage(MessageType.BoatRigState);
            BoatRigCodec.WriteState(w, state);
            session.Broadcast(Channel.State, from);
        }
        return true;
    }

    bool SourceMatches(Connection from, BoatRigState state) =>
        authority && from != null && from.Established &&
        BoatRigCodec.MatchesStateContext(state, physics.Root.Id, epoch, physics.Root.Owner, from.Slot);

    public void ReleaseLocal()
    {
        if (!Bound || !authority || physics.Root.Owner.Owner != Local) return;
        latest = CurrentFrame(); latestTime = session.HostTime;
        if (!BoatRigCodec.ValidFrame(latest)) return;
        if (session.IsHost) { FallbackToHost(); return; }
        var message = new BoatRigState { RootId = physics.Root.Id, Epoch = epoch, Owner = Local,
            OwnerSeq = physics.Root.Owner.Seq, Sequence = ++sentSequence,
            TimeMilliseconds = Milliseconds(latestTime), Frame = latest };
        physics.QueueWriter(false, latest);
        pendingRelease = message; releasePending = true; nextReleaseRetry = 0;
        RetryRelease();
    }

    public void PlayerLeft(byte slot)
    {
        for (var i = readyPeers.Count - 1; i >= 0; i--)
            if (readyPeers[i].Slot == slot) readyPeers.RemoveAt(i);
        if (Bound && authority && session.IsHost && physics.Root.Owner.Owner == slot) FallbackToHost();
    }

    void FallbackToHost()
    {
        var frame = CurrentFrame();
        if (!BoatRigCodec.ValidFrame(frame)) return;
        table.Release(physics.Root.Id, physics.Root.Owner.Owner, out _);
        if (!table.TryClaim(physics.Root.Id, 0, false, out var owner)) return;
        var message = new BoatRigAuthority { RootId = physics.Root.Id, Epoch = epoch, Owner = owner,
            Frame = frame, TimeMilliseconds = Milliseconds(session.HostTime) };
        ApplyAuthority(message); BroadcastAuthority(message);
    }

    BoatRigFrame CurrentFrame()
    {
        if (physics.Mode == BoatRigMode.Writer)
        {
            var frame = physics.Capture();
            if (BoatRigCodec.ValidFrame(frame)) return frame;
        }
        return latest;
    }

    public void SendAuthority(Connection to)
    {
        if (!Bound || !authority || !session.IsHost || to == null || !to.Established) return;
        if (!readyPeers.Contains(to)) readyPeers.Add(to);
        var message = new BoatRigAuthority { RootId = physics.Root.Id, Epoch = epoch, Owner = physics.Root.Owner,
            Sequence = sentSequence, Frame = CurrentFrame(), TimeMilliseconds = Milliseconds(session.HostTime) };
        var w = session.BeginMessage(MessageType.BoatRigAuthority);
        BoatRigCodec.WriteAuthority(w, message); session.Send(to, Channel.Control);
    }

    void BroadcastAuthority(BoatRigAuthority message)
    {
        var w = session.BeginMessage(MessageType.BoatRigAuthority);
        BoatRigCodec.WriteAuthority(w, message); session.Broadcast(Channel.Control);
    }

    public void Update()
    {
        if (!Bound || session.State != SessionState.Connected) return;
        physics.EnforceReplica();
        RetryRelease();
        if (session.IsHost && authority && session.Now >= nextAuthorityRefresh)
        {
            nextAuthorityRefresh = session.Now + 1;
            foreach (var peer in readyPeers) if (peer.Established) SendAuthority(peer);
        }
    }

    void RetryRelease()
    {
        if (!releasePending || session.IsHost || session.HostConnection == null || session.Now < nextReleaseRetry) return;
        nextReleaseRetry = session.Now + .5;
        // Refresh time, but preserve the exact authenticated epoch/revision and coherent frame.
        pendingRelease.TimeMilliseconds = Milliseconds(session.HostTime);
        var w = session.BeginMessage(MessageType.BoatRigRelease);
        BoatRigCodec.WriteRelease(w, pendingRelease);
        session.Send(session.HostConnection, Channel.Control);
    }

    public void FixedUpdate()
    {
        if (!Bound) return;
        // Applying a replica sample also freezes/mutes the whole rig. Keep one
        // enforcement pass per callback, including the initial authority wait.
        if (physics.Mode == BoatRigMode.Replica) SampleReplica();
        else physics.FixedUpdate();
    }

    void SampleReplica()
    {
        if (authority && physics.Mode == BoatRigMode.Replica &&
            buffer.Sample(session.HostTime - buffer.Delay, out var frame) && physics.ApplyReplica(frame)) return;
        // No sample, an invalid sample, or pending writer: still block native
        // writers at this callback boundary without changing ownership or delay.
        physics.EnforceReplica();
    }

    public void LateUpdate()
    {
        if (!Bound || session.State != SessionState.Connected) return;
        buffer.AdvanceDelay(Time.deltaTime);
        SampleReplica();
        if (!authority || physics.Mode != BoatRigMode.Writer || physics.Root.Owner.Owner != Local ||
            !schedule.TryAdvance(session.HostTime, .05)) return;
        var frame = physics.Capture();
        if (!BoatRigCodec.ValidFrame(frame)) return;
        latest = frame; latestTime = session.HostTime;
        var message = new BoatRigState { RootId = physics.Root.Id, Epoch = epoch, Owner = Local,
            OwnerSeq = physics.Root.Owner.Seq, Sequence = ++sentSequence,
            TimeMilliseconds = Milliseconds(latestTime), Frame = frame };
        var w = session.BeginMessage(MessageType.BoatRigState);
        BoatRigCodec.WriteState(w, message); session.Broadcast(Channel.State);
    }

    static uint Milliseconds(double time) => unchecked((uint)(long)(time * 1000));
}
