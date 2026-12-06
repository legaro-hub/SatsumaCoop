using System;
using System.Security.Cryptography;

namespace MSCCoop.Net;

public enum HelmetAccess { Pending, Allowed, Denied }

// Transport/session arbitration only. The runtime supplies physical reach and
// native readiness. Network actor is always derived from a live Connection.
public sealed class HelmetSession
{
    static readonly RNGCryptoServiceProvider random = new RNGCryptoServiceProvider();
    sealed class Pending { public HelmetWearIntent Intent; public double Expires; }
    readonly uint[] tokens=new uint[Protocol.MaxPlayers],acks=new uint[Protocol.MaxPlayers];
    readonly uint[] actorLives=new uint[Protocol.MaxPlayers];
    readonly bool[] deadActors=new bool[Protocol.MaxPlayers],exhaustedLives=new bool[Protocol.MaxPlayers];
    readonly HelmetWearReason[] reasons=new HelmetWearReason[Protocol.MaxPlayers];
    readonly Connection[] peers=new Connection[Protocol.MaxPlayers];
    readonly Pending[] pending=new Pending[Protocol.MaxPlayers];
    readonly HelmetNativeStatus[] statuses=new HelmetNativeStatus[Protocol.MaxPlayers];
    readonly double[] lastStatus=new double[Protocol.MaxPlayers];
    Session session; HelmetWearLedger ledger; HelmetWearState state;
    uint localToken,localLife,sequence,saveBarrier,delivery,receivedDelivery; HelmetWearIntent? localPending;
    bool ready,closing,hostAvailable,hasHostAvailability; double nextPublish,nextRetry,nextStatus;
    public Func<byte,HelmetId,HelmetWearAction,HelmetAccess> Access;
    public Func<HelmetNativeStatus> NativeStatus;
    public event Action<HelmetWearState,HelmetWearState> Changed;
    public event Action<HelmetWearDecision> LocalDecision;
    public event Action<HelmetWearState> SaveClosing;
    public HelmetWearState State=>state;
    public bool ClosingForSave=>closing;
    public uint SaveBarrier=>saveBarrier;
    public bool RequestPending=>localPending.HasValue;
    public uint LocalLife=>localLife;
    public bool LocalLifeDead=>session!=null&&deadActors[session.LocalSlot];
    public bool HasActorDied(byte actor)=>actor<Protocol.MaxPlayers&&(session!=null&&session.IsHost?actorLives[actor]>1||deadActors[actor]:session!=null&&actor==session.LocalSlot&&(localLife>1||deadActors[actor]));
    public bool HasHostAvailability=>session!=null&&session.IsHost||hasHostAvailability;
    public bool HostAvailable=>session!=null&&session.IsHost?ReadNative().Available:hostAvailable;
    public int Rejected{get;private set;}
    public HelmetNativeStatus NativeFor(byte actor)=>actor<Protocol.MaxPlayers?statuses[actor]:default;
    public void Attach(Session value)
    {
        Detach();session=value;
        if(session!=null){session.MessageReceived+=OnMessage;session.PlayerLeft+=OnLeft;}
    }
    public void Detach()
    {
        if(session!=null){session.MessageReceived-=OnMessage;session.PlayerLeft-=OnLeft;}
        ClearWorld();session=null;
    }
    public void ClearWorld()
    {
        ready=closing=hostAvailable=hasHostAvailability=false;ledger=null;state=default;localToken=localLife=sequence=saveBarrier=delivery=receivedDelivery=0;localPending=null;
        Array.Clear(tokens,0,tokens.Length);Array.Clear(acks,0,acks.Length);Array.Clear(peers,0,peers.Length);
        Array.Clear(pending,0,pending.Length);Array.Clear(statuses,0,statuses.Length);Array.Clear(lastStatus,0,lastStatus.Length);
        Array.Clear(reasons,0,reasons.Length);nextPublish=nextRetry=nextStatus=0;
        Array.Clear(actorLives,0,actorLives.Length);Array.Clear(deadActors,0,deadActors.Length);Array.Clear(exhaustedLives,0,exhaustedLives.Length);
    }
    static uint Fresh()
    {
        var bytes=new byte[4];do{random.GetBytes(bytes);}while(BitConverter.ToUInt32(bytes,0)==0);
        return BitConverter.ToUInt32(bytes,0);
    }
    public void BeginWorld()
    {
        ClearWorld();if(session==null)return;ready=true;
        if(session.IsHost)
        {
            ledger=new HelmetWearLedger(Fresh());state=ledger.State;
            localToken=tokens[session.LocalSlot]=Fresh();localLife=actorLives[session.LocalSlot]=1;ledger.BeginActor(session.LocalSlot,localToken,localLife);
        }
    }
    bool Active=>ready&&session!=null&&session.State==SessionState.Connected;
    bool Current(Connection connection)
    {
        if(connection==null||!connection.Established||connection.Loading||connection.Slot>=Protocol.MaxPlayers||
            session.Players[connection.Slot]==null||session.Players[connection.Slot].Id!=connection.Id)return false;
        foreach(var peer in session.Connections)if(ReferenceEquals(peer,connection))return true;
        return false;
    }
    void BindPeers()
    {
        foreach(var peer in session.Connections)
        {
            if(!Current(peer)||ReferenceEquals(peers[peer.Slot],peer))continue;
            byte actor=peer.Slot;
            if(peers[actor]!=null)Release(actor);
            peers[actor]=peer;tokens[actor]=Fresh();acks[actor]=0;reasons[actor]=HelmetWearReason.Accepted;
            actorLives[actor]=1;deadActors[actor]=exhaustedLives[actor]=false;
            statuses[actor]=default;lastStatus[actor]=double.NegativeInfinity;pending[actor]=null;
            if(!ledger.BeginActor(actor,tokens[actor],actorLives[actor])){Rejected++;continue;}
            Publish(peer);
        }
    }
    public void Update()
    {
        if(!Active)return;
        if(session.IsHost)
        {
            BindPeers();statuses[session.LocalSlot]=ReadNative();lastStatus[session.LocalSlot]=session.Now;
            for(byte actor=0;actor<Protocol.MaxPlayers;actor++)
            {
                var request=pending[actor];if(request==null)continue;
                var access=closing||!HostAvailable||deadActors[actor]||exhaustedLives[actor]?HelmetAccess.Denied:Access==null?HelmetAccess.Denied:Access(actor,request.Intent.Helmet,request.Intent.Action);
                if(access==HelmetAccess.Pending&&session.Now<request.Expires)continue;
                Complete(actor,request.Intent,access==HelmetAccess.Allowed);pending[actor]=null;
            }
            if(session.Now>=nextPublish){nextPublish=session.Now+.5;PublishAll();}
        }
        else
        {
            if(state.Epoch==0||localToken==0||session.HostConnection==null||!session.HostConnection.Established)return;
            if(localPending.HasValue&&session.Now>=nextRetry)
            {
                HelmetLinkMessages.WriteRequest(session.BeginMessage(HelmetWearMessages.IntentType),localPending.Value);
                session.Send(session.HostConnection,Channel.Control);nextRetry=session.Now+.5;
            }
            if(session.Now>=nextStatus)
            {
                nextStatus=session.Now+.25;HelmetLinkMessages.WriteStatus(session.BeginMessage(HelmetWearMessages.IntentType),ReadNative());session.Send(session.HostConnection,Channel.Control);
            }
        }
    }
    HelmetNativeStatus ReadNative()
    {
        var value=NativeStatus==null?default:NativeStatus();value.Epoch=state.Epoch;value.ActorToken=localToken;value.ActorLife=localLife;value.SaveBarrier=saveBarrier;return value;
    }
    public bool Request(HelmetId helmet,HelmetWearAction action)
    {
        if(!Active||closing||!HostAvailable||LocalLifeDead||state.Epoch==0||localToken==0||localLife==0||localPending.HasValue||sequence==uint.MaxValue||!HelmetCatalogue.ValidId(helmet)||
            action!=HelmetWearAction.Wear&&action!=HelmetWearAction.Remove)return false;
        var request=new HelmetWearIntent{Epoch=state.Epoch,ActorToken=localToken,ActorLife=localLife,Sequence=++sequence,Helmet=helmet,Action=action};
        localPending=request;nextRetry=0;
        if(session.IsHost)Queue(session.LocalSlot,request);
        return true;
    }
    static bool Same(HelmetWearIntent a,HelmetWearIntent b)=>a.Epoch==b.Epoch&&a.ActorToken==b.ActorToken&&a.ActorLife==b.ActorLife&&a.Sequence==b.Sequence&&a.Helmet==b.Helmet&&a.Action==b.Action;
    void Queue(byte actor,HelmetWearIntent request)
    {
        if(actor>=Protocol.MaxPlayers||request.Epoch!=state.Epoch||request.ActorToken!=tokens[actor]||request.ActorLife==0||request.ActorLife!=actorLives[actor]||request.Sequence==0){Rejected++;return;}
        if(request.Sequence<=acks[actor]){if(actor!=session.LocalSlot)Publish(peers[actor]);return;}
        if(request.Sequence!=acks[actor]+1){Rejected++;return;}
        if(pending[actor]!=null)
        {if(!Same(pending[actor].Intent,request))Rejected++;return;}
        pending[actor]=new Pending{Intent=request,Expires=session.Now+5};
    }
    void Complete(byte actor,HelmetWearIntent intent,bool accessible)
    {
        bool duplicate;ledger.TryApply(actor,intent,accessible,out var decision,out duplicate);
        acks[actor]=intent.Sequence;reasons[actor]=decision.Reason;
        SetState(ledger.State);
        if(actor==session.LocalSlot)
        {localPending=null;LocalDecision?.Invoke(decision);}
        PublishAll();
    }
    void SetState(HelmetWearState value)
    {
        var old=state;state=value;
        if(old.Epoch!=value.Epoch||old.Revision!=value.Revision)Changed?.Invoke(old,value);
    }
    void Publish(Connection peer)
    {
        if(!Active||!session.IsHost||!Current(peer)||tokens[peer.Slot]==0||delivery==uint.MaxValue)return;
        HelmetLinkMessages.WriteSnapshot(session.BeginMessage(HelmetWearMessages.StateType),new HelmetLinkSnapshot{Delivery=++delivery,ActorToken=tokens[peer.Slot],ActorLife=actorLives[peer.Slot],ActorDead=deadActors[peer.Slot],Ack=acks[peer.Slot],Reason=reasons[peer.Slot],State=state,ClosingForSave=closing,Available=ReadNative().Available,SaveBarrier=saveBarrier});
        session.Send(peer,Channel.Control);
    }
    void PublishAll(){if(session!=null&&session.IsHost)foreach(var peer in session.Connections)Publish(peer);}
    void OnMessage(Connection from,MessageType type,BitReader reader)
    {
        if(!Active||from==null||!from.Established)return;
        if(type==HelmetWearMessages.IntentType&&session.IsHost)
        {
            if(!Current(from)){Rejected++;return;}BindPeers();byte kind=reader.ReadByte();
            if(kind==HelmetLinkMessages.Request)
            {if(HelmetWearMessages.TryReadIntent(reader,out var intent))Queue(from.Slot,intent);else Rejected++;}
            else if(kind==HelmetLinkMessages.Status)
            {
                if(!HelmetLinkMessages.ReadStatus(reader,out var status)||status.Epoch!=state.Epoch||status.ActorToken!=tokens[from.Slot]||status.ActorLife!=actorLives[from.Slot]){Rejected++;return;}
                statuses[from.Slot]=status;lastStatus[from.Slot]=session.Now;
            }
            else Rejected++;
        }
        else if(type==HelmetWearMessages.StateType&&!session.IsHost&&ReferenceEquals(from,session.HostConnection))
        {
            if(!HelmetLinkMessages.ReadSnapshot(reader,out var snapshot)||state.Epoch!=0&&snapshot.State.Epoch!=state.Epoch||snapshot.State.Revision<state.Revision||snapshot.Delivery<=receivedDelivery||snapshot.SaveBarrier<saveBarrier||snapshot.ActorLife<localLife){Rejected++;return;}
            bool newLife=snapshot.ActorLife>localLife;
            if(newLife?snapshot.Ack!=0||localToken!=0&&localToken==snapshot.ActorToken:snapshot.Ack>sequence||localToken!=snapshot.ActorToken){Rejected++;return;}
            localToken=snapshot.ActorToken;receivedDelivery=snapshot.Delivery;closing=snapshot.ClosingForSave;saveBarrier=snapshot.SaveBarrier;
            localLife=snapshot.ActorLife;deadActors[session.LocalSlot]=snapshot.ActorDead;
            hostAvailable=snapshot.Available;hasHostAvailability=true;
            var old=state;SetState(snapshot.State);
            if(newLife){sequence=0;ClearLocalRequest();nextStatus=0;}
            if(localPending.HasValue&&snapshot.Ack>=localPending.Value.Sequence)
            {
                var intent=localPending.Value;localPending=null;
                LocalDecision?.Invoke(new HelmetWearDecision{Actor=session.LocalSlot,Intent=intent,Accepted=snapshot.Reason==HelmetWearReason.Accepted,Reason=snapshot.Reason,State=state});
            }
            if(old.Epoch==0)nextStatus=0;
        }
    }
    void Release(byte actor)
    {
        if(ledger==null)return;ledger.ReleaseActor(actor);SetState(ledger.State);
        tokens[actor]=actorLives[actor]=acks[actor]=0;deadActors[actor]=exhaustedLives[actor]=false;pending[actor]=null;statuses[actor]=default;peers[actor]=null;
    }
    void OnLeft(PlayerInfo player)
    {if(session!=null&&session.IsHost&&player.Slot<Protocol.MaxPlayers){Release(player.Slot);PublishAll();}}
    public bool RestoreActualWearer(byte actor,HelmetId helmet)
    {
        if(!Active||!session.IsHost||!HostAvailable||closing||ledger==null||actor>=Protocol.MaxPlayers||deadActors[actor]||exhaustedLives[actor]||Access?.Invoke(actor,helmet,HelmetWearAction.Wear)!=HelmetAccess.Allowed)return false;
        if(!ledger.RestoreActualWearer(actor,helmet))return false;SetState(ledger.State);PublishAll();return true;
    }
    public void ReleaseForDeath(byte actor)
    { SetActorDead(actor,true); }
    void ClearLocalRequest()
    {
        if(!localPending.HasValue)return;
        var request=localPending.Value;localPending=null;
        LocalDecision?.Invoke(new HelmetWearDecision{Actor=session.LocalSlot,Intent=request,Reason=HelmetWearReason.OldConnection,State=state});
    }
    // Death is a new intent lifetime; save unwear deliberately is not. Repeated
    // dead notifications are idempotent until the authenticated alive transition.
    public void SetActorDead(byte actor,bool dead)
    {
        if(!Active||actor>=Protocol.MaxPlayers)return;
        if(!session.IsHost){if(actor==session.LocalSlot&&dead)deadActors[actor]=true;return;}
        BindPeers();
        if(ledger==null||tokens[actor]==0||actor!=session.LocalSlot&&!Current(peers[actor])||deadActors[actor]==dead)return;
        deadActors[actor]=dead;
        if(!dead){PublishAll();return;}
        ledger.RemoveForBarrier(actor);SetState(ledger.State);
        if(actorLives[actor]==uint.MaxValue)
        {
            exhaustedLives[actor]=true;
            if(pending[actor]!=null){Complete(actor,pending[actor].Intent,false);pending[actor]=null;}
            if(actor==session.LocalSlot)ClearLocalRequest();
            PublishAll();return;
        }
        uint token;do{token=Fresh();}while(token==tokens[actor]);
        if(!ledger.BeginActor(actor,token,actorLives[actor]+1)){exhaustedLives[actor]=true;PublishAll();return;}
        actorLives[actor]++;tokens[actor]=token;acks[actor]=0;reasons[actor]=HelmetWearReason.Accepted;
        pending[actor]=null;statuses[actor]=default;lastStatus[actor]=double.NegativeInfinity;
        if(actor==session.LocalSlot){localToken=token;localLife=actorLives[actor];sequence=0;ClearLocalRequest();}
        PublishAll();
    }
    public bool BeginSave()
    {
        if(!Active||!session.IsHost||ledger==null)return false;
        if(closing)return true;
        if(saveBarrier==uint.MaxValue)return false;
        closing=true;saveBarrier++;SaveClosing?.Invoke(state);
        for(byte actor=0;actor<Protocol.MaxPlayers;actor++)
        {
            if(pending[actor]!=null){Complete(actor,pending[actor].Intent,false);pending[actor]=null;}
            ledger.RemoveForBarrier(actor);
        }
        SetState(ledger.State);PublishAll();return true;
    }
    public bool SaveReady
    {
        get
        {
            if(!Active||!session.IsHost||!closing)return false;
            var local=ReadNative();if(!local.Idle||local.Worn!=HelmetId.None||localPending.HasValue)return false;
            foreach(var peer in session.Connections)
                if(Current(peer)&&(statuses[peer.Slot].SaveBarrier!=saveBarrier||!statuses[peer.Slot].Idle||statuses[peer.Slot].Worn!=HelmetId.None||session.Now-lastStatus[peer.Slot]>2))return false;
            return true;
        }
    }
    public void CancelSave(){if(Active&&session.IsHost&&closing){closing=false;PublishAll();}}
}
