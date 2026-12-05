using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Resources have one host-native writer. Guest hose contacts are bounded semantic
// observations, not a second pump simulation or a claim that the flexible hose rig is synchronized.
sealed class SepticSync(ObjectRegistry registry)
{
    const string Truck = "GIFU(750/450psi)", TankPath = Truck + "/ShitTank";
    const string HydraulicPath = Truck + "/Dashboard/Knobs/Hydraulics";
    const string SpillPath = TankPath + "/Lever/Pivot/OpenSpill", DeployPath = Truck + "/ActivateHose";
    const string EventPrefix = "SATSUMACOOP_SEPTIC_";
    const double SnapshotSeconds = .2, ContactSeconds = .2, ContactExpiry = 1.5;
    const float HoseReach = 35, HandReach = 3.5f, ControlReach = 3.5f;
    sealed class Well { public PlayMakerFSM Fsm; public FsmFloat Level; public Transform Surface; public Collider Trigger; }
    sealed class Disabled { public PlayMakerFSM Fsm; public bool Enabled; }
    sealed class Saved { public FsmState State; public FsmStateAction[] Original; }
    sealed class Hook { public FsmState State; public FsmStateAction Action; }
    sealed class Callback(Action callback) : FsmStateAction
    { public override void OnEnter() { callback(); Finish(); } }
    sealed class NativeWrite(SepticSync owner,FsmStateAction original,bool needsContact=true) : FsmStateAction
    {
        bool entered = original.Entered;
        public FsmStateAction Original => original;
        bool Allowed => !owner.Active || owner.session.IsHost && !owner.closingForSave && (!needsContact || owner.ApplyContact());
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void Awake() { original.Awake(); }
        void Complete() { if(original.Finished) Finish(); }
        void EnterNative(){entered=true;original.Active=true;original.Entered=true;original.Finished=false;original.OnEnter();Complete();}
        public override void OnEnter() { entered=false; if(Allowed && original.Enabled)EnterNative(); }
        public override void OnUpdate()
        {
            if(!Allowed || !original.Enabled) return;
            if(!entered){EnterNative();return;}
            original.OnUpdate(); Complete();
        }
        public override void OnFixedUpdate(){if(entered&&Allowed&&original.Enabled){original.OnFixedUpdate();Complete();}}
        public override void OnLateUpdate(){if(entered&&Allowed&&original.Enabled){original.OnLateUpdate();Complete();}}
        public override void OnExit(){if(entered)original.OnExit();original.Active=false;original.Entered=false;entered=false;}
    }
    readonly Well[] wells = new Well[SepticMessages.PitCount];
    readonly List<PlayMakerFSM> nativeFsms = new();
    readonly List<Disabled> disabled = new(); readonly List<Saved> saved = new(); readonly List<Hook> hooks = new();
    readonly Dictionary<GameObject,bool> visualsBefore = new();
    readonly Dictionary<byte,SepticPacket> controlsPending = new();
    readonly Dictionary<Connection,uint> acceptedSequence = new();
    readonly Dictionary<Connection,bool> savePeers = new();
    readonly PlayMakerFSM[] controls = new PlayMakerFSM[3];
    readonly bool[] canonicalControls = new bool[3];
    readonly bool[] replayControl = new bool[3], replayValue = new bool[3]; readonly double[] replayUntil = new double[3];
    Session session; NetObject gifu; PlayMakerFSM wasteFsm,pump,spill,hand;
    FsmFloat waste; FsmBool hoseAttached,hoseIn,pumpRunning,sucking,spillRunning,hydraulicOn,spillOpen,handEmpty;
    FsmGameObject wellObject,pickedObject; GameObject endpoint,deployed,suckVisual,pumpSound,spillVisual; PlayMakerFSM coupler,tachometer; FsmFloat tachRpm; Drivetrain nativeDrivetrain; SepticPacket lastSnapshot;
    bool ready,applying,closingForSave,pendingContactSignoff; uint epoch,revision,receivedRevision,sequence,saveSerial,saveBarrier;
    double nextSnapshot,nextContact,sourceAt,saveRetry; byte sourceActor=Ownership.NoOwner,sourcePit;
    bool sourceHolding,sourceAttached; Vector3 sourcePoint; int rejected,applied,sent;
    public Func<byte,Vector3?> ActorWorldPosition { get; set; }
    public Func<bool> IsLocallyDead { get; set; }
    bool Active => ready && session!=null && session.State==SessionState.Connected && Application.loadedLevelName=="GAME";
    public string DebugStatus => "Ассенизатор: готов="+ready+"; поколение="+epoch+"; яма="+sourcePit+"; источник="+sourceActor+"; применено="+applied+"; отклонено="+rejected;
    static string WellPath(int i) => "JOBS/HouseShit"+i+"/WasteWell_2000litre/Shit/Level"+i+"/ShitLevelTrigger";
    public static bool OwnsLevel(string path,string fsm,string name)
    { if(fsm!="Level"||name!="ShitLevel")return false;for(int i=1;i<=5;i++)if(path==WellPath(i))return true;return false; }
    static string PathOf(Transform t){string p=t.name;for(var at=t.parent;at!=null;at=at.parent)p=at.name+"/"+p;return p;}
    public static bool OwnsControl(PlayMakerFSM fsm)
    {if(fsm==null||fsm.FsmName!="Use")return false;string p=PathOf(fsm.transform);return p==HydraulicPath||p==SpillPath||p==DeployPath;}
    public void Attach(Session value)
    {Detach();session=value;if(session!=null){session.MessageReceived+=OnMessage;session.PlayerLeft+=OnPlayerLeft;}}
    public void Detach()
    {if(session!=null){session.MessageReceived-=OnMessage;session.PlayerLeft-=OnPlayerLeft;}Reset();session=null;}
    public void OnLevelLoaded()=>Reset();
    void Reset()
    {
        ready=false;
        nativeFsms.Clear();
        foreach(var state in saved)
        {
            var active=state.State.ActiveActions;
            for(int i=0;i<active.Count;i++)if(active[i] is NativeWrite wrapper){var native=wrapper.Original;native.Active=wrapper.Active;native.Entered=wrapper.Entered;native.Finished=wrapper.Finished;active[i]=native;}
            state.State.Actions=state.Original;
        }
        foreach(var hook in hooks)
        {var list=new List<FsmStateAction>(hook.State.Actions);list.Remove(hook.Action);hook.State.Actions=list.ToArray();hook.State.ActiveActions.Remove(hook.Action);}
        foreach(var flag in disabled)if(flag.Fsm!=null)flag.Fsm.enabled=flag.Enabled;
        foreach(var visual in visualsBefore)if(visual.Key!=null&&visual.Key.activeSelf!=visual.Value)visual.Key.SetActive(visual.Value);
        visualsBefore.Clear();
        saved.Clear();hooks.Clear();disabled.Clear();controlsPending.Clear();acceptedSequence.Clear();savePeers.Clear();
        for(int i=0;i<5;i++)wells[i]=null;for(int i=0;i<3;i++){controls[i]=null;canonicalControls[i]=false;replayControl[i]=false;replayValue[i]=false;replayUntil[i]=0;}
        gifu=null;wasteFsm=pump=spill=hand=null;waste=null;hoseAttached=hoseIn=pumpRunning=sucking=spillRunning=hydraulicOn=spillOpen=handEmpty=null;
        wellObject=pickedObject=null;endpoint=deployed=suckVisual=pumpSound=spillVisual=null;coupler=tachometer=null;tachRpm=null;nativeDrivetrain=null;lastSnapshot=default(SepticPacket);epoch=revision=receivedRevision=sequence=saveBarrier=0;
        sourceActor=Ownership.NoOwner;sourcePit=0;sourceHolding=sourceAttached=false;sourcePoint=Vector3.zero;sourceAt=0;
        nextSnapshot=nextContact=saveRetry=0;closingForSave=applying=pendingContactSignoff=false;
    }
    PlayMakerFSM Find(string path,string name)
    {PlayMakerFSM found=null;foreach(var fsm in nativeFsms)if(fsm!=null&&fsm.FsmName==name&&PathOf(fsm.transform)==path){if(found!=null&&!ReferenceEquals(found,fsm))return null;found=fsm;}return found;}
    static GameObject ActionTarget(FsmStateAction action)
    {var field=action.GetType().GetField("gameObject");var owner=field?.GetValue(action) as FsmOwnerDefault;return owner?.GameObject?.Value;}
    static string Text(FsmStateAction action,string name)
    {var value=action.GetType().GetField(name)?.GetValue(action);return value is FsmString s?s.Value:null;}
    static bool BoolField(FsmStateAction action,string name)
    {var value=action.GetType().GetField(name)?.GetValue(action);return value is bool b?b:value is FsmBool f&&f.Value;}
    static bool Mutation(FsmStateAction action,string type,string targetFsm,string variable)
    {return action!=null&&action.GetType().Name==type&&Text(action,"fsmName")==targetFsm&&Text(action,"variableName")==variable&&BoolField(action,"everyFrame")&&BoolField(action,"perSecond");}
    void Disable(PlayMakerFSM fsm){disabled.Add(new Disabled{Fsm=fsm,Enabled=fsm.enabled});fsm.enabled=false;}
    void HookControl(int kind,string state,bool value)
    {
        var fsm=controls[kind];var native=fsm.GetState(state);
        fsm.AddSharedGlobalTransition(EventPrefix+kind+"_"+(value?1:0),state);
        var callback=new Callback(()=>OnLocalControl((byte)kind,value));callback.Init(native);
        var list=new List<FsmStateAction>(native.Actions);list.Add(callback);native.Actions=list.ToArray();hooks.Add(new Hook{State=native,Action=callback});
    }
    public void OnGameReady()
    {
        Reset();if(session==null)return;
        // The network registry intentionally excludes native Pump, RPM, Level, Trigger and Attach controllers.
        // Resolve only exact native scene profiles, including inactive hose/LOD children, without changing network IDs.
        foreach(var obj in registry.Objects)if(obj?.Go!=null&&obj.Go.name==Truck){gifu=obj;break;}
        var jobs=GameObject.Find("JOBS");
        foreach(PlayMakerFSM candidate in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
        {
            if(candidate==null||candidate.gameObject.hideFlags!=HideFlags.None)continue;
            string path=PathOf(candidate.transform);
            if(gifu?.Go!=null&&candidate.transform.IsChildOf(gifu.Go.transform)||jobs!=null&&candidate.transform.IsChildOf(jobs.transform)&&path.StartsWith("JOBS/HouseShit",StringComparison.Ordinal))nativeFsms.Add(candidate);
        }
        foreach(var obj in registry.Objects)if(obj?.Go!=null&&obj.Go.name==Truck){gifu=obj;break;}
        nativeDrivetrain=gifu?.Go.GetComponent<Drivetrain>();tachometer=Find(Truck+"/LOD/Dashboard/Gauges/Tachometer","RPM");tachRpm=tachometer?.FsmVariables.FindFsmFloat("RPM");
        wasteFsm=Find(TankPath,"Waste");pump=Find(TankPath,"Pump");spill=Find(TankPath,"SpillPump");
        controls[0]=Find(HydraulicPath,"Use");controls[1]=Find(SpillPath,"Use");controls[2]=Find(DeployPath,"Use");
        if(gifu==null||nativeDrivetrain==null||tachRpm==null||wasteFsm==null||pump==null||spill==null||controls[0]==null||controls[1]==null||controls[2]==null){FailBind("profile 1");return;}
        waste=wasteFsm.FsmVariables.FindFsmFloat("Waste");hoseAttached=pump.FsmVariables.FindFsmBool("HoseAttached");hoseIn=pump.FsmVariables.FindFsmBool("HoseInShit");
        pumpRunning=pump.FsmVariables.FindFsmBool("PumpRunning");sucking=pump.FsmVariables.FindFsmBool("Sucking");wellObject=pump.FsmVariables.FindFsmGameObject("ShitWell");
        spillRunning=spill.FsmVariables.FindFsmBool("SpillPump");hydraulicOn=controls[0].FsmVariables.FindFsmBool("On");spillOpen=controls[1].FsmVariables.FindFsmBool("Open");
        if(waste==null||hoseAttached==null||hoseIn==null||pumpRunning==null||sucking==null||wellObject==null||spillRunning==null||hydraulicOn==null||spillOpen==null){FailBind("profile 2");return;}
        for(int i=0;i<5;i++)
        {
            var fsm=Find(WellPath(i+1),"Level");var trigger=Find(WellPath(i+1),"Trigger");
            var level=fsm?.FsmVariables.FindFsmFloat("ShitLevel");var surface=fsm?.FsmVariables.FindFsmGameObject("Level")?.Value;
            var shape=trigger==null?null:trigger.GetComponent<Collider>();var end=trigger?.FsmVariables.FindFsmGameObject("HoseEnd")?.Value;
            if(fsm==null||level==null||surface==null||shape==null||!shape.isTrigger||end==null||endpoint!=null&&endpoint!=end){FailBind("profile 3");return;}
            endpoint=end;wells[i]=new Well{Fsm=fsm,Level=level,Surface=surface.transform,Trigger=shape};
        }
        var release=controls[2].GetState("Remove part");var restore=controls[2].GetState("Put hose back");
        if(controls[0].GetState("ON")==null||controls[0].GetState("OFF")==null||controls[1].GetState("Open")==null||controls[1].GetState("Close")==null||
            release==null||restore==null||release.Actions.Length!=3||restore.Actions.Length!=5){FailBind("profile 4");return;}
        deployed=ActionTarget(release.Actions[2]);
        if(deployed==null||ActionTarget(restore.Actions[4])!=deployed){FailBind("hose target identity");return;}
        coupler=Find(Truck+"/HOSE/hose coupler(xxxxx)","Attach");
        var state=pump.GetState("Suck shit");
        if(deployed==null||state==null||state.Actions.Length!=15||!Mutation(state.Actions[7],"SubtractFsmFloat","Level","ShitLevel")||
            !Mutation(state.Actions[8],"AddFsmFloat","Waste","Waste")||!Mutation(state.Actions[9],"AddFsmFloat","Data","PumpShit")){FailBind("profile 5");return;}
        suckVisual=ActionTarget(state.Actions[2]);
        var hydraulicPump=Find(HydraulicPath,"Pump");var nativeRunning=hydraulicPump?.GetState("Running");
        pumpSound=nativeRunning==null||nativeRunning.Actions.Length==0?null:ActionTarget(nativeRunning.Actions[0]);
        var openShower=spill.GetState("Open shower");spillVisual=openShower==null||openShower.Actions.Length==0?null:ActionTarget(openShower.Actions[0]);
        if(coupler==null||suckVisual==null||pumpSound==null||spillVisual==null){FailBind("profile 6");return;}
        var original=state.Actions;var guarded=(FsmStateAction[])original.Clone();
        for(int i=7;i<=9;i++){var guard=new NativeWrite(this,original[i]);guard.Init(state);guarded[i]=guard;}
        saved.Add(new Saved{State=state,Original=original});state.Actions=guarded;
        for(int i=0;i<state.ActiveActions.Count;i++)for(int j=7;j<=9;j++)if(ReferenceEquals(state.ActiveActions[i],original[j]))state.ActiveActions[i]=guarded[j];
        HookControl(0,"ON",true);HookControl(0,"OFF",false);HookControl(1,"Open",true);HookControl(1,"Close",false);HookControl(2,"Remove part",true);HookControl(2,"Put hose back",false);
        var handGo=GameObject.Find("PLAYER/Pivot/AnimPivot/Camera/FPSCamera/1Hand_Assemble/Hand");
        if(handGo!=null)foreach(var fsm in handGo.GetComponents<PlayMakerFSM>())if(fsm.FsmName=="PickUp"){hand=fsm;break;}
        pickedObject=hand?.FsmVariables.FindFsmGameObject("PickedObject");handEmpty=hand?.FsmVariables.FindFsmBool("HandEmpty");
        foreach(var nativeState in spill.FsmStates)
        {var nativeActions=nativeState.Actions;var replacement=(FsmStateAction[])nativeActions.Clone();
            for(int i=0;i<replacement.Length;i++){var guard=new NativeWrite(this,nativeActions[i],false);guard.Init(nativeState);replacement[i]=guard;}
            saved.Add(new Saved{State=nativeState,Original=nativeActions});nativeState.Actions=replacement;
            for(int i=0;i<nativeState.ActiveActions.Count;i++)for(int j=0;j<nativeActions.Length;j++)if(ReferenceEquals(nativeState.ActiveActions[i],nativeActions[j]))nativeState.ActiveActions[i]=replacement[j];}
        if(!session.IsHost){visualsBefore[suckVisual]=suckVisual.activeSelf;visualsBefore[pumpSound]=pumpSound.activeSelf;visualsBefore[spillVisual]=spillVisual.activeSelf;Disable(pump);Disable(spill);}
        else{epoch=BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(),0);if(epoch==0)epoch=1;sourceActor=session.LocalSlot;sourceAt=session.Now;sourcePoint=endpoint.transform.position;canonicalControls[0]=hydraulicOn.Value;canonicalControls[1]=spillOpen.Value;canonicalControls[2]=deployed.activeSelf;}
        ready=true;
    }
    void FailBind(string reason){Reset();ModConsole.Warning("Кооператив: штатный профиль ассенизатора изменён; откачка не подключена ("+reason+").");}
    static Vec3 ToNet(Vector3 p)=>new Vec3(p.x,p.y,p.z);
    static Vector3 ToUnity(Vec3 p)=>new Vector3(p.X,p.Y,p.Z);
    static bool Newer(uint a,uint b)=>a!=0&&(b==0||unchecked((int)(a-b))>0);
    uint Next(){sequence++;if(sequence==0)sequence++;return sequence;}
    bool Send(Connection to,SepticPacket packet)
    {if(to==null||!to.Established||!SepticMessages.Valid(packet))return false;var w=session.BeginMessage(SepticMessages.Type);SepticMessages.Write(w,packet);return !w.Overflow&&session.Send(to,Channel.Control);}
    bool Party(Connection from)=>from!=null&&from.Established&&!from.Loading&&session.Connections.Contains(from)&&from.Slot<Protocol.MaxPlayers;
    void OnPlayerLeft(PlayerInfo actor)
    {if(sourceActor==actor.Slot)ResetContact();var gone=new List<Connection>();foreach(var c in acceptedSequence.Keys)if(c.Slot==actor.Slot)gone.Add(c);foreach(var c in gone){acceptedSequence.Remove(c);savePeers.Remove(c);}}
    void ResetContact(){sourceActor=session==null?Ownership.NoOwner:session.LocalSlot;sourcePit=0;sourceHolding=sourceAttached=false;sourceAt=session==null?0:session.Now;sourcePoint=endpoint==null?Vector3.zero:endpoint.transform.position;}
    bool HoldingEndpoint()
    {
        if(hand==null||!hand.enabled||!hand.gameObject.activeInHierarchy||!hand.Fsm.Started||handEmpty==null||handEmpty.Value||pickedObject?.Value==null||IsLocallyDead?.Invoke()==true)return false;
        var joint=hand.GetComponent<Joint>();return joint!=null&&joint.connectedBody!=null&&pickedObject.Value.transform.IsChildOf(endpoint.transform)&&joint.connectedBody.gameObject==endpoint;
    }
    byte PitAt(Vector3 point)
    {for(int i=0;i<5;i++){var shape=wells[i].Trigger;if(shape==null||!shape.enabled||!shape.gameObject.activeInHierarchy)continue;var bounds=shape.bounds;bounds.Expand(.25f);if(bounds.Contains(point))return(byte)(i+1);}return 0;}
    bool NearActor(byte actor,Vector3 point,float reach)
    {var actorPoint=ActorWorldPosition?.Invoke(actor);return actorPoint.HasValue&&(actorPoint.Value-point).sqrMagnitude<=reach*reach;}
    bool NearTruck(Vector3 point)=>gifu?.Go!=null&&(point-gifu.Go.transform.position).sqrMagnitude<=HoseReach*HoseReach;
    bool Contact(SepticPacket packet,byte actor)
    {
        var point=ToUnity(packet.Endpoint);
        if(!NearTruck(point)||packet.Pit!=0&&PitAt(point)!=packet.Pit)return false;
        if(packet.Holding&&!NearActor(actor,point,HandReach))return false;
        bool same=sourceActor==actor&&session.Now-sourceAt<=ContactExpiry;
        if(!same&&(!packet.Holding||!NearActor(actor,point,HandReach)||sourceHolding&&session.Now-sourceAt<=ContactExpiry))return false;
        if(ActorWorldPosition?.Invoke(actor)==null)return false;
        if(same&&!packet.Holding&&actor!=session.LocalSlot){float move=.5f+5*(float)Math.Min(.5,Math.Max(0,session.Now-sourceAt));
            if((point-sourcePoint).sqrMagnitude>move*move||packet.Pit!=0&&packet.Pit!=sourcePit&&!NearActor(actor,point,HandReach))return false;}
        sourceActor=actor;sourcePoint=point;sourcePit=packet.Pit;sourceAttached=packet.HoseAttached;sourceHolding=packet.Holding;sourceAt=session.Now;return true;
    }
    bool NativeHoseAttached()
    {if(coupler==null)return false;foreach(var joint in coupler.GetComponents<FixedJoint>())if(joint!=null&&joint.connectedBody!=null&&joint.connectedBody.gameObject==wasteFsm.gameObject)return true;return false;}
    SepticPacket LocalContact()
    {var point=endpoint.transform.position;return new SepticPacket{Mode=SepticMode.Contact,Epoch=epoch,Sequence=Next(),Holding=HoldingEndpoint(),Pit=deployed.activeSelf?PitAt(point):(byte)0,HoseAttached=NativeHoseAttached(),Endpoint=ToNet(point)};}
    bool SendLocalContact(Connection to)
    {
        bool holding=HoldingEndpoint();
        if(holding)pendingContactSignoff=true;
        // Passive nonowners have no endpoint observation to offer. Preserve a
        // final release even when the host source-assignment snapshot is late.
        if(!holding&&!pendingContactSignoff&&sourceActor!=session.LocalSlot)return true;
        var packet=LocalContact();if(!Send(to,packet))return false;
        if(!packet.Holding)pendingContactSignoff=false;
        return true;
    }
    bool ApplyContact()
    {
        if(!Active||!session.IsHost)return false;
        if(nativeDrivetrain==null||float.IsNaN(nativeDrivetrain.rpm)||float.IsInfinity(nativeDrivetrain.rpm)||nativeDrivetrain.rpm<0||nativeDrivetrain.rpm>10000){hoseIn.Value=false;return false;}
        bool valid=sourceActor<Protocol.MaxPlayers&&session.Now-sourceAt<=ContactExpiry&&sourcePit>0&&sourceAttached&&canonicalControls[2]&&NearTruck(sourcePoint)&&PitAt(sourcePoint)==sourcePit;
        if(sourceActor!=session.LocalSlot)
        {bool established=false;foreach(var peer in session.Connections)if(Party(peer)&&peer.Slot==sourceActor){established=true;break;}valid &= established&&ActorWorldPosition?.Invoke(sourceActor)!=null;}
        if(valid){wellObject.Value=wells[sourcePit-1].Fsm.gameObject;hoseIn.Value=true;hoseAttached.Value=sourceAttached;}
        else hoseIn.Value=false;
        return valid;
    }
    void OnLocalControl(byte kind,bool value)
    {
        if(!Active||epoch==0||closingForSave)return;
        if(applying||replayControl[kind]&&replayValue[kind]==value&&session.Now<=replayUntil[kind]){replayControl[kind]=false;return;}
        if(session.IsHost){canonicalControls[kind]=value;nextSnapshot=0;return;}
        controlsPending[kind]=new SepticPacket{Mode=SepticMode.Control,Epoch=epoch,Sequence=Next(),Control=kind,Value=value};
    }
    void ApplyControl(byte kind,bool value)
    {
        canonicalControls[kind]=value;
        bool actual=kind==0?hydraulicOn.Value:kind==1?spillOpen.Value:deployed.activeSelf;
        if(actual==value)return;
        if(kind==0)hydraulicOn.Value=value;else if(kind==1){spillOpen.Value=value;spillRunning.Value=value;}
        replayControl[kind]=true;replayValue[kind]=value;replayUntil[kind]=session.Now+1;
        applying=true;try{controls[kind].SendEvent(EventPrefix+kind+"_"+(value?1:0));}finally{applying=false;}
    }
    void ReadControl(Connection from,SepticPacket packet)
    {
        if(closingForSave||!NearActor(from.Slot,controls[packet.Control].transform.position,ControlReach)){rejected++;return;}
        ApplyControl(packet.Control,packet.Value);nextSnapshot=0;
    }
    public void Update()
    {
        if(!Active)return;
        if(session.IsHost)
        {
            if(!tachometer.enabled||!tachometer.gameObject.activeInHierarchy)tachRpm.Value=nativeDrivetrain.rpm;
            if(sourceActor==session.LocalSlot||HoldingEndpoint())Contact(LocalContact(),session.LocalSlot);
            ApplyContact();
            if(session.Now>=nextSnapshot){nextSnapshot=session.Now+SnapshotSeconds;Snapshot();}
        }
        else
        {
            foreach(var flag in disabled)if(flag.Fsm!=null)flag.Fsm.enabled=false;
            bool flushed=FlushControls();
            if(flushed&&epoch!=0&&session.Now>=nextContact){nextContact=session.Now+ContactSeconds;SendLocalContact(session.HostConnection);}
        }
    }
    bool FlushControls()
    {
        if(controlsPending.Count==0)return true;
        var pending=new List<SepticPacket>(controlsPending.Values);pending.Sort((a,b)=>a.Sequence.CompareTo(b.Sequence));
        foreach(var packet in pending){if(packet.Epoch!=epoch){controlsPending.Remove(packet.Control);continue;}if(!Send(session.HostConnection,packet))return false;controlsPending.Remove(packet.Control);}
        return true;
    }
    public void LateUpdate()
    {
        if(!Active)return;
        if(session.IsHost)ApplyContact();
        else if(receivedRevision!=0)
        {
            // Native Level can retain authored Y=5 while Called=false. Its
            // observed visual output is independent from the resource scalar.
            for(int i=0;i<5;i++){var at=wells[i].Surface.localPosition;at.y=lastSnapshot.SurfaceY[i];wells[i].Surface.localPosition=at;}
            sucking.Value=lastSnapshot.Sucking;pumpRunning.Value=lastSnapshot.PumpRunning;
            if(suckVisual.activeSelf!=lastSnapshot.Sucking)suckVisual.SetActive(lastSnapshot.Sucking);
            if(pumpSound.activeSelf!=lastSnapshot.PumpRunning)pumpSound.SetActive(lastSnapshot.PumpRunning);
            if(spillVisual.activeSelf!=lastSnapshot.Spilling)spillVisual.SetActive(lastSnapshot.Spilling);
        }
    }
    SepticPacket Capture()
    {
        var levels=new float[5];var surfaceY=new float[5];for(int i=0;i<5;i++){levels[i]=wells[i].Level.Value;surfaceY[i]=wells[i].Surface.localPosition.y;}
        return new SepticPacket{Mode=SepticMode.Snapshot,Epoch=epoch,Revision=revision,Waste=waste.Value,Pits=levels,SurfaceY=surfaceY,
            HydraulicOn=canonicalControls[0],SpillOpen=canonicalControls[1],Deployed=canonicalControls[2],PumpRunning=pumpRunning.Value,
            Sucking=sucking.Value&&sourcePit>0,HoseAttached=hoseAttached.Value,Spilling=spillVisual.activeSelf,SourceActor=sourceActor,Pit=sourcePit,Endpoint=ToNet(sourcePoint)};
    }
    bool Snapshot()
    {
        revision++;if(revision==0)revision++;var packet=Capture();if(!SepticMessages.Valid(packet)){rejected++;return false;}
        bool accepted=true;foreach(var peer in session.Connections)if(Party(peer)){if(Send(peer,packet))sent++;else accepted=false;}
        return accepted;
    }
    void ApplySnapshot(SepticPacket packet)
    {
        if(epoch!=0&&packet.Epoch!=epoch){rejected++;return;}
        if(!Newer(packet.Revision,receivedRevision))return;
        epoch=packet.Epoch;receivedRevision=packet.Revision;lastSnapshot=packet;
        waste.Value=packet.Waste;for(int i=0;i<5;i++)wells[i].Level.Value=packet.Pits[i];
        sourceActor=packet.SourceActor;sourcePit=packet.Pit;sourcePoint=ToUnity(packet.Endpoint);
        ApplyControl(0,packet.HydraulicOn);ApplyControl(1,packet.SpillOpen);ApplyControl(2,packet.Deployed);
        pumpRunning.Value=packet.PumpRunning;sucking.Value=packet.Sucking;hoseAttached.Value=packet.HoseAttached;
        applied++;
    }
    void OnMessage(Connection from,MessageType type,BitReader reader)
    {
        if(type!=SepticMessages.Type||!Active||!Party(from))return;
        if(!SepticMessages.TryRead(reader,out var packet)){rejected++;return;}
        if(!session.IsHost)
        {
            if(from!=session.HostConnection){rejected++;return;}
            if(packet.Mode==SepticMode.Snapshot){ApplySnapshot(packet);return;}
            if(packet.Mode==SepticMode.SaveRequest&&packet.Epoch==epoch&&FlushControls())
            {if(SendLocalContact(from))Send(from,new SepticPacket{Mode=SepticMode.SaveAck,Epoch=epoch,Token=packet.Token});}
            return;
        }
        if(packet.Epoch!=epoch){rejected++;return;}
        if(packet.Mode==SepticMode.SaveAck){if(packet.Token==saveBarrier&&savePeers.ContainsKey(from))savePeers[from]=true;return;}
        if(packet.Mode!=SepticMode.Control&&packet.Mode!=SepticMode.Contact){rejected++;return;}
        if(acceptedSequence.TryGetValue(from,out var previous)&&!Newer(packet.Sequence,previous)){rejected++;return;}
        acceptedSequence[from]=packet.Sequence;
        if(packet.Mode==SepticMode.Control)ReadControl(from,packet);
        else if(!closingForSave&&!Contact(packet,from.Slot))rejected++;
    }
    public bool PrepareNativeSave()
    {
        if(session==null||!session.IsHost||session.State!=SessionState.Connected)return true;
        // A rejected native profile installs no mutations. Preserve native host saving in that degraded state.
        if(!ready)return true;
        if(!Active)return false;
        closingForSave=true;
        if(saveBarrier==0){saveSerial++;if(saveSerial==0)saveSerial++;saveBarrier=saveSerial;saveRetry=0;savePeers.Clear();}
        var removed=new List<Connection>();foreach(var peer in savePeers.Keys)if(!Party(peer))removed.Add(peer);foreach(var peer in removed)savePeers.Remove(peer);
        foreach(var peer in session.Connections)if(Party(peer)&&!savePeers.ContainsKey(peer))savePeers.Add(peer,false);
        bool complete=true;foreach(var pair in savePeers)if(!pair.Value)complete=false;
        if(!complete){if(session.Now>=saveRetry){saveRetry=session.Now+.25;foreach(var pair in savePeers)if(!pair.Value)Send(pair.Key,new SepticPacket{Mode=SepticMode.SaveRequest,Epoch=epoch,Token=saveBarrier});}return false;}
        return Snapshot();
    }
    public void CancelSavePreparation(){closingForSave=false;saveBarrier=0;savePeers.Clear();saveRetry=0;}
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus+"; save="+closingForSave+"; очереди="+controlsPending.Count);
        if(!ready)return;writer.WriteLine("waste="+waste.Value+"; pump="+pump.ActiveStateName+"; running="+pumpRunning.Value+"; sucking="+sucking.Value+"; endpoint="+endpoint.transform.position.ToString("F3"));
        for(int i=0;i<5;i++)writer.WriteLine("pit="+(i+1)+"; level="+wells[i].Level.Value+"; surface="+wells[i].Surface.localPosition.y+"; native="+wells[i].Fsm.enabled);
    }
}
