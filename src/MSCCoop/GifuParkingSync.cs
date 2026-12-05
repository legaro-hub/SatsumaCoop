using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Exact native GIFU parking only. Observers present its accepted lever/lamp/flag,
// never its world anchors, physical brakes, air consumption or broken-anchor feedback.
sealed class GifuParkingSync(ObjectRegistry registry,ObjectSync objects)
{
    const string RootPath="GIFU(750/450psi)", ParkingPath=RootPath+"/Dashboard/Knobs/Parking Brake";
    const string Prefix="SATSUMACOOP_GIFU_PARK_";
    enum Mode { Hold, Native, Present, Restore, Reject }
    enum Kind { Add, Brake, On, Off, Flip }
    readonly List<Step> steps=new();readonly List<KeyValuePair<FsmState,FsmStateAction>> markers=new();
    NetObject root;Session session;PlayMakerFSM use,add,brake;Rigidbody engine,tank;
    FsmBool brakeFlag;FsmObject cabinJoint,tankJoint;
    bool bound,failed,frozen,canonical,restoring,replayPending,arming;
    bool originalUse,originalAdd,originalBrake;int generation,animationGeneration,animationIndex,replayIndex;
    ushort animationEpoch,replayEpoch,restoringEpoch;bool animationWriter;
    int rejected,published,removed;
    sealed class SeedDebt(Connection peer,ushort epoch,bool value,uint ack){public readonly Connection Peer=peer;public readonly ushort Epoch=epoch;public readonly bool Value=value;public readonly uint Ack=ack;}
    readonly List<SeedDebt> seedDebts=new();
    bool canonicalReady,futureSeed,futureValue,presentationDue;ushort canonicalEpoch,futureEpoch;Connection seedSource;double nextSeed,nextSeedRetry;
    bool intentPending,intentValue;ushort intentEpoch;uint intentSequence,nextIntentSequence,acceptedIntentSequence;ushort acceptedIntentEpoch;Connection acceptedIntentSource;double nextIntentRetry;
    public string DebugStatus=>"ready="+bound+";failed="+failed+";localWriter="+LocalWriter+";frozen="+frozen+";brake="+canonical+";restore="+restoring+";arming="+arming+";epoch="+(root==null?0:root.Owner.Seq)+";removed="+removed+";published="+published+";rejected="+rejected+";seedReady="+canonicalReady+";seedEpoch="+canonicalEpoch+";futureSeed="+futureSeed+";seedDebt="+seedDebts.Count+";intentPending="+intentPending+";intentSeq="+intentSequence+";acceptedIntentSeq="+acceptedIntentSequence;
    bool Active=>bound&&session!=null&&session.State==SessionState.Connected;
    bool LocalWriter=>Active&&root!=null&&!root.Proxy&&!root.Pending&&objects.IsPhysicsWriterReady(root)&&objects.EffectivePhysicsWriter(root)==session.LocalSlot;
    public static bool Claims(PlayMakerFSM fsm)=>fsm!=null&&fsm.FsmName=="Use"&&PathOf(fsm.transform)==ParkingPath;
    public bool Manages(NetObject obj)=>bound&&obj==root;
    public bool Owns(PlayMakerFSM fsm)=>Claims(fsm);
    static string PathOf(Transform t){if(t==null)return "";string p=t.name;for(t=t.parent;t!=null;t=t.parent)p=t.name+"/"+p;return p;}
    static PlayMakerFSM Find(Transform t,string name){if(t==null)return null;PlayMakerFSM found=null;foreach(var f in t.GetComponents<PlayMakerFSM>())if(f.FsmName==name){if(found!=null)return null;found=f;}return found;}
    static bool Types(PlayMakerFSM f,string state,params string[] types){var s=f?.GetState(state);if(s==null||s.Actions.Length!=types.Length)return false;for(int i=0;i<types.Length;i++)if(s.Actions[i]==null||s.Actions[i].GetType().Name!=types[i])return false;return true;}
    static object Field(FsmStateAction a,string name)=>a?.GetType().GetField(name,BindingFlags.Instance|BindingFlags.Public)?.GetValue(a);
    static string Text(FsmStateAction a,string name)=>(Field(a,name) as FsmString)?.Value;
    static GameObject Target(FsmStateAction a)=>(Field(a,"gameObject") as FsmOwnerDefault)?.GameObject?.Value;
    bool Profile()
    {
        if(use==null||add==null||brake==null||engine==null||tank==null||brakeFlag==null||cabinJoint==null||tankJoint==null)return false;
        if(!Types(use,"On","EnableFSM","SendEvent","SetBoolValue","ActivateGameObject")||!Types(use,"Off","EnableFSM","DestroyComponent","DestroyComponent","SetBoolValue","SubtractFsmFloat","ActivateGameObject")||
            !Types(use,"Flip","SetBoolValue","SetStringValue","BoolTest")||!Types(use,"Anim ON","PlayAnimation")||!Types(use,"Anim OFF","SetBoolValue","SetStringValue","PlayAnimation")||!Types(use,"Test 2","BoolTest")||
            !Types(add,"State 2","GetVelocity")||!Types(add,"Check speed","GetVelocity","FloatAbs","FloatCompare")||!Types(add,"State 3","HasComponent","HasComponent")||!Types(add,"State 1","HasComponent","HasComponent")||!Types(add,"State 4","SendEvent")||!Types(add,"State 5")||
            !Types(add,"Add joint","AddComponent","AddComponent","SetProperty","SetProperty","SetProperty","SetProperty","SetProperty","SetProperty","SetProperty","SetProperty")||
            !Types(brake,"Brake OFF","GetFsmBool","SetProperty","GetFsmBool","BoolTest")||!Types(brake,"Brake ON","SetProperty","SetProperty","SetProperty","SetProperty","SetProperty","SetProperty","SetProperty","SetProperty","GetFsmBool","BoolTest"))return false;
        var create=add.GetState("Add joint").Actions;var off=use.GetState("Off").Actions;
        if(Target(create[0])!=engine.gameObject||Target(create[1])!=tank.gameObject||Text(create[0],"component")!="SpringJoint"||Text(create[1],"component")!="SpringJoint"||
            Target(off[1])!=engine.gameObject||Target(off[2])!=tank.gameObject||Text(off[1],"component")!="SpringJoint"||Text(off[2],"component")!="SpringJoint"||Text(use.GetState("On").Actions[0],"fsmName")!="Add Joint"||Text(off[0],"fsmName")!="Add Joint")return false;
        return true;
    }
    public bool Bind(Session value)
    {
        Clear();session=value;
        foreach(var obj in registry.Objects)if(obj?.Go!=null&&PathOf(obj.Go.transform)==RootPath){if(root!=null){failed=true;return false;}root=obj;}
        var at=root?.Go.transform.Find("Dashboard/Knobs/Parking Brake");use=Find(at,"Use");add=Find(at,"Add Joint");brake=Find(at,"Brake");
        engine=root?.Go.transform.Find("Engine")?.GetComponent<Rigidbody>();tank=root?.Go.transform.Find("ShitTank")?.GetComponent<Rigidbody>();
        brakeFlag=use?.FsmVariables.FindFsmBool("Brake");cabinJoint=add?.FsmVariables.FindFsmObject("JointCabin");tankJoint=add?.FsmVariables.FindFsmObject("JointShitTank");
        originalUse=use!=null&&use.enabled;originalAdd=add!=null&&add.enabled;originalBrake=brake!=null&&brake.enabled;
        if(!Profile())
        {
            failed=true;if(use!=null)use.enabled=false;if(add!=null)add.enabled=false;if(brake!=null)brake.enabled=false;
            ModConsole.Error("Кооператив: штатный профиль парковочного тормоза GIFU изменён; парковочные контроллеры отключены до выхода из сессии.");return false;
        }
        canonical=brakeFlag.Value;canonicalEpoch=root.Owner.Seq;canonicalReady=session.IsHost;seedSource=session.HostConnection;bound=true;generation++;
        use.AddSharedGlobalTransition(Prefix+"RESTORE","Test 2");use.AddSharedGlobalTransition(Prefix+"PRESENT_ON","Anim ON");use.AddSharedGlobalTransition(Prefix+"PRESENT_OFF","Anim OFF");use.AddSharedGlobalTransition(Prefix+"IDLE","Wait player");
        brake.AddSharedGlobalTransition(Prefix+"BRAKE_ON","Brake ON");brake.AddSharedGlobalTransition(Prefix+"BRAKE_OFF","Brake OFF");
        foreach(var state in add.FsmStates)Wrap(add,state,Kind.Add);
        foreach(var state in brake.FsmStates)Wrap(brake,state,Kind.Brake);
        Wrap(use,use.GetState("On"),Kind.On);Wrap(use,use.GetState("Off"),Kind.Off);Wrap(use,use.GetState("Flip"),Kind.Flip);
        AddMarker("Anim ON",0);AddMarker("Anim OFF",1);
        // A pre-existing native observer anchor must be removed under the paused
        // watch. Never enter Off to clean a replica: Off consumes air and relays.
        Freeze(root);return true;
    }
    void Wrap(PlayMakerFSM f,FsmState state,Kind kind)
    {
        var step=new Step(this,state,state.Actions,kind);step.Init(state);state.Actions=new FsmStateAction[]{step};
        if(f.Fsm.ActiveState==state){step.AdoptEntered();state.ActiveActions.Clear();state.ActiveActions.Add(step);step.Active=true;step.Entered=true;step.Finished=false;}
        steps.Add(step);
    }
    sealed class AnimationMarker(GifuParkingSync owner,int index):FsmStateAction
    {public override void OnEnter(){owner.Animation(index);Finish();}}
    void AddMarker(string name,int index)
    {var state=use.GetState(name);var marker=new AnimationMarker(this,index);marker.Init(state);var list=new List<FsmStateAction>(state.Actions);list.Insert(0,marker);state.Actions=list.ToArray();markers.Add(new KeyValuePair<FsmState,FsmStateAction>(state,marker));}
    void Animation(int index)
    {animationGeneration=generation;animationEpoch=root.Owner.Seq;animationIndex=index;animationWriter=LocalWriter&&!restoring&&!replayPending;}
    bool NativeTerminal(int index)=>!frozen&&LocalWriter&&!restoring&&!replayPending&&animationWriter&&animationGeneration==generation&&animationEpoch==root.Owner.Seq&&animationIndex==index;
    public bool TryPublish(PlayMakerFSM fsm,int index,out ushort epoch)
    {
        epoch=0;if(!Owns(fsm))return true;
        if(!bound||index>1||!NativeTerminal(index)){rejected++;return false;}
        canonical=index==0;canonicalEpoch=root.Owner.Seq;canonicalReady=true;presentationDue=false;epoch=root.Owner.Seq;published++;
        if(session.IsHost){acceptedIntentSequence=0;acceptedIntentSource=null;foreach(var peer in session.Connections)QueueSeed(peer,epoch,canonical);}
        else{nextIntentSequence++;if(nextIntentSequence==0)nextIntentSequence++;intentSequence=nextIntentSequence;intentEpoch=epoch;intentValue=canonical;intentPending=true;nextIntentRetry=0;SendIntent();}
        return true;
    }
    public bool Accept(Connection from,int index,ushort epoch,uint sequence)
    {
        if(!Active||index<0||index>1||sequence==0||!CurrentPeer(from)||from.Loading||epoch!=root.Owner.Seq){rejected++;return false;}
        if(!session.IsHost)return ReferenceEquals(from,session.HostConnection)&&!root.Pending;
        if(from.Slot!=objects.EffectivePhysicsWriter(root)||root.Pending&&!objects.IsPhysicsWriterFinalizing(root,from.Slot,epoch)){rejected++;return false;}
        if(ReferenceEquals(acceptedIntentSource,from)&&acceptedIntentEpoch==epoch&&unchecked((int)(sequence-acceptedIntentSequence))<=0)
        {QueueSeed(from,epoch,canonical);return false;}
        acceptedIntentSource=from;acceptedIntentEpoch=epoch;acceptedIntentSequence=sequence;return true;
    }
    public string ReplayEvent(int index)=>Prefix+(index==0?"PRESENT_ON":"PRESENT_OFF");
    public void PrepareReplay(int index,ushort epoch)
    {
        replayPending=true;replayIndex=index;replayEpoch=epoch;restoring=false;
        if(bound&&epoch==root.Owner.Seq){canonical=index==0;brakeFlag.Value=canonical;canonicalEpoch=epoch;canonicalReady=true;presentationDue=false;}
    }
    Mode Terminal(int index)
    {
        if(!bound)return Mode.Native;
        if(replayPending)
        {
            bool valid=replayIndex==index&&replayEpoch==root.Owner.Seq;replayPending=false;
            if(valid){canonical=index==0;return Mode.Present;}return Mode.Reject;
        }
        if(restoring)
        {
            if(LocalWriter&&restoringEpoch==root.Owner.Seq&&canonical==(index==0))return Mode.Restore;
            return Mode.Reject;
        }
        if(NativeTerminal(index)){canonical=index==0;return Mode.Native;}
        rejected++;return Mode.Reject;
    }
    bool Allowed(Kind kind,string state)
    {
        if(!bound)return true;
        if(frozen||!LocalWriter)return false;
        if(kind==Kind.Add&&arming&&state!="State 2")return false;
        return kind!=Kind.Flip||!restoring&&!replayPending;
    }
    void Entered(Kind kind,string state)
    {if(kind==Kind.Add&&state=="State 2")arming=false;}
    bool ActionAllowed(Kind kind,Mode mode,int index)
    {
        if(mode==Mode.Reject)return false;
        if(kind==Kind.On&&mode==Mode.Present)return index>=2;
        if(kind==Kind.Off&&mode==Mode.Present)return index==3||index==5;
        if(kind==Kind.Off&&mode==Mode.Restore&&index==4)return false;
        return true;
    }
    void TerminalFinished(Mode mode)
    {if(mode==Mode.Restore)restoring=false;}
    void RemoveAnchor(FsmObject variable,Rigidbody target)
    {
        var joint=variable?.Value as SpringJoint;
        // Only the two exact native AddComponent outputs, never a FixedJoint,
        // connected spring, hose joint or another mod's unreferenced spring.
        if(joint==null||target==null||joint.gameObject!=target.gameObject||joint.connectedBody!=null)return;
        joint.spring=0;joint.damper=0;UnityEngine.Object.DestroyImmediate(joint);variable.Value=null;removed++;
    }
    public void Freeze(NetObject obj)
    {
        if(!Manages(obj)||frozen)return;
        // Keep the accepted terminal/host seed. A partially entered native
        // animation or callback group must not replace it during a freeze.
        generation++;animationWriter=false;restoring=replayPending=false;arming=true;frozen=true;
        add.enabled=false;RemoveAnchor(cabinJoint,engine);RemoveAnchor(tankJoint,tank);
    }
    public void Committed(NetObject obj)
    {
        if(!Manages(obj)||!LocalWriter||!frozen||!DependencyReady(obj))return;
        frozen=false;generation++;animationWriter=false;replayPending=presentationDue=false;restoring=true;restoringEpoch=root.Owner.Seq;arming=true;
        brakeFlag.Value=canonical;add.enabled=false;
        // Restore the accepted semantic brake through the native chain. Enabling
        // AddJoint is protected until State2, so no old HasComponent watch races.
        brake.SendEvent(Prefix+(canonical?"BRAKE_ON":"BRAKE_OFF"));
        use.SendEvent(Prefix+"RESTORE");
    }
    bool CurrentPeer(Connection peer)=>peer!=null&&peer.Established&&session.Connections.Contains(peer)&&peer.Slot<Protocol.MaxPlayers&&session.Players[peer.Slot]!=null&&session.Players[peer.Slot].Id==peer.Id;
    void CheckSeedSource()
    {
        if(session==null||session.IsHost||ReferenceEquals(seedSource,session.HostConnection))return;
        seedSource=session.HostConnection;canonicalReady=futureSeed=presentationDue=false;
    }
    void AdoptSeed(ushort epoch,bool value)
    {
        bool changed=!canonicalReady||canonicalEpoch!=epoch||canonical!=value;
        canonical=value;canonicalEpoch=epoch;canonicalReady=true;brakeFlag.Value=value;
        if(changed)presentationDue=true;
    }
    public bool DependencyReady(NetObject obj)
    {
        if(!Manages(obj))return true;
        if(!Active)return false;
        if(session.IsHost)return true;
        CheckSeedSource();
        if(!CurrentPeer(session.HostConnection)||session.HostConnection.Loading)return false;
        if(futureSeed&&futureEpoch==root.Owner.Seq){AdoptSeed(futureEpoch,futureValue);futureSeed=false;}
        return canonicalReady&&canonicalEpoch==root.Owner.Seq;
    }
    public void ObserveToggle(int index,ushort epoch)
    {
        if(!bound||index<0||index>1||epoch!=root.Owner.Seq)return;AdoptSeed(epoch,index==0);
        if(session.IsHost)foreach(var peer in session.Connections)QueueSeed(peer,epoch,canonical);
    }
    public bool ReceiveSeed(Connection from,int index,ushort epoch,uint ack)
    {
        if(!Active||session.IsHost||index<0x80||index>0x81||!ReferenceEquals(from,session.HostConnection)||!CurrentPeer(from)||from.Loading){rejected++;return false;}
        CheckSeedSource();bool value=index==0x80;
        if(epoch==root.Owner.Seq)
        {
            if(intentPending&&intentEpoch==epoch&&ack==intentSequence&&value==intentValue)intentPending=false;
            if(intentPending&&intentEpoch==epoch)return true;
            // A ready writer already has the accepted seed and may have published
            // a newer local intent in the opposite direction. Do not rewind it.
            if(!LocalWriter||!canonicalReady||canonicalEpoch!=epoch)AdoptSeed(epoch,value);
            return true;
        }
        if(epoch==unchecked((ushort)(root.Owner.Seq+1)))
        {futureSeed=true;futureEpoch=epoch;futureValue=value;return true;}
        rejected++;return false;
    }
    bool SendIntent()
    {
        nextIntentRetry=session.Now+.25;
        if(!intentPending)return true;
        if(intentEpoch!=root.Owner.Seq||objects.EffectivePhysicsWriter(root)!=session.LocalSlot)
        {intentPending=false;return false;}
        // This immutable frame was created only by a Ready writer. It remains
        // sendable while voluntary release/revoke has frozen that same epoch.
        var peer=session.HostConnection;if(!CurrentPeer(peer)||peer.Loading)return false;
        if(!registry.TryGetFsmId(use,out var id))return false;
        var w=session.BeginMessage(MessageType.ToggleState);w.WriteUInt(id);w.WriteByte((byte)(intentValue?0:1));w.WriteUShort(intentEpoch);w.WriteUInt(intentSequence);
        return session.Send(peer,Channel.Control);
    }
    public bool SendBeforeAck(NetObject obj)
    {
        if(!Manages(obj)||session==null||session.IsHost)return true;
        if(intentPending&&session.Now>=nextIntentRetry)SendIntent();
        return !intentPending;
    }
    bool SendSeed(SeedDebt debt)
    {
        if(!registry.TryGetFsmId(use,out var id))return false;
        var w=session.BeginMessage(MessageType.ToggleState);w.WriteUInt(id);w.WriteByte((byte)(debt.Value?0x80:0x81));w.WriteUShort(debt.Epoch);w.WriteUInt(debt.Ack);
        return session.Send(debt.Peer,Channel.Control);
    }
    void QueueSeed(Connection peer,ushort epoch,bool value)
    {
        if(!CurrentPeer(peer)||peer.Loading)return;
        for(int i=seedDebts.Count-1;i>=0;i--)if(ReferenceEquals(seedDebts[i].Peer,peer))seedDebts.RemoveAt(i);
        var debt=new SeedDebt(peer,epoch,value,acceptedIntentSequence);if(!SendSeed(debt)&&seedDebts.Count<Protocol.MaxPlayers)seedDebts.Add(debt);
    }
    public void Preparing(NetObject obj,byte writer,ushort epoch)
    {
        if(!Manages(obj)||!Active||!session.IsHost)return;
        if(canonicalEpoch!=epoch){acceptedIntentSequence=0;acceptedIntentSource=null;}
        canonicalEpoch=epoch;canonicalReady=true;
        // This ordered semantic frame precedes the ObjectOwner grant. A failed
        // send remains immutable debt; the receiver stays dependency-frozen.
        foreach(var peer in session.Connections)QueueSeed(peer,epoch,canonical);
    }
    public void Update()
    {
        if(!Active)return;
        if(!session.IsHost){DependencyReady(root);if(intentPending&&session.Now>=nextIntentRetry)SendIntent();}
        if(presentationDue&&canonicalReady&&canonicalEpoch==root.Owner.Seq&&!LocalWriter&&use.enabled&&use.gameObject.activeInHierarchy&&use.Fsm.Started)
        {presentationDue=false;PrepareReplay(canonical?0:1,canonicalEpoch);use.SendEvent(ReplayEvent(canonical?0:1));}
        if(!session.IsHost)return;
        if(session.Now>=nextSeedRetry)
        {
            nextSeedRetry=session.Now+.25;
            for(int i=seedDebts.Count-1;i>=0;i--)
            {
                var debt=seedDebts[i];
                if(!CurrentPeer(debt.Peer)||debt.Peer.Loading||debt.Epoch!=canonicalEpoch||debt.Value!=canonical||debt.Ack!=acceptedIntentSequence||SendSeed(debt))seedDebts.RemoveAt(i);
            }
        }
        if(session.Now<nextSeed)return;
        nextSeed=session.Now+1;
        foreach(var peer in session.Connections)QueueSeed(peer,canonicalEpoch,canonical);
    }
    public void Dump(TextWriter writer)=>writer.WriteLine("# gifu-parking "+DebugStatus);
    static void RemoveGlobals(PlayMakerFSM f)
    {if(f==null)return;var list=new List<FsmTransition>();foreach(var t in f.Fsm.GlobalTransitions)if(!t.EventName.StartsWith(Prefix,StringComparison.Ordinal))list.Add(t);f.Fsm.GlobalTransitions=list.ToArray();}
    public void Clear()
    {
        bool wasBound=bound;bound=false;generation++;restoring=replayPending=animationWriter=false;frozen=false;
        foreach(var step in steps)step.Restore();steps.Clear();
        foreach(var pair in markers){var list=new List<FsmStateAction>(pair.Key.Actions);list.Remove(pair.Value);pair.Key.Actions=list.ToArray();pair.Key.ActiveActions.Remove(pair.Value);}markers.Clear();
        RemoveGlobals(use);RemoveGlobals(brake);
        if(use!=null)use.enabled=originalUse;if(brake!=null)brake.enabled=originalBrake;
        if(add!=null){add.enabled=wasBound?canonical:originalAdd;if(wasBound&&canonical&&add.gameObject.activeInHierarchy)add.SendEvent("GLOBALEVENT");}
        root=null;session=null;use=add=brake=null;engine=tank=null;brakeFlag=null;cabinJoint=tankJoint=null;failed=false;rejected=published=removed=0;
        seedDebts.Clear();canonicalReady=futureSeed=presentationDue=false;canonicalEpoch=futureEpoch=0;seedSource=null;nextSeed=nextSeedRetry=0;
        intentPending=false;intentEpoch=0;intentSequence=nextIntentSequence=acceptedIntentSequence=0;acceptedIntentEpoch=0;acceptedIntentSource=null;nextIntentRetry=0;
    }
    sealed class Step(GifuParkingSync owner,FsmState state,FsmStateAction[] native,Kind kind):FsmStateAction
    {
        bool entered,blocked;Mode mode;int enteredGeneration;
        // Native actions were initialized by their live FSM before PostLoad.
        // Preserve their cached owner/state/component data and Awake side effects.
        public override void Init(FsmState value)=>base.Init(value);
        public void AdoptEntered(){entered=true;mode=Mode.Native;enteredGeneration=owner.generation;}
        public override void OnEnter(){entered=blocked=false;mode=Mode.Hold;TryEnter();}
        bool TryEnter()
        {
            if(blocked||Fsm.IsSwitchingState)return false;
            bool terminal=kind==Kind.On||kind==Kind.Off;
            if(!entered)
            {
                if(terminal)mode=owner.Terminal(kind==Kind.On?0:1);
                else
                {
                    if(!owner.Allowed(kind,state.Name))
                    {if(kind==Kind.Flip){owner.use.SendEvent(Prefix+"IDLE");Finish();}return false;}
                    mode=Mode.Native;
                }
                entered=true;enteredGeneration=owner.generation;owner.Entered(kind,state.Name);
                foreach(var action in native)action.Entered=false;
                for(int i=0;i<native.Length;i++)
                {
                    if(!Continue())return false;
                    var action=native[i];if(!action.Enabled||!owner.ActionAllowed(kind,mode,i)){action.Finished=true;continue;}
                    action.Active=true;action.Finished=false;action.Entered=true;action.OnEnter();
                    if(Fsm.IsSwitchingState||blocked)return false;
                }
            }
            if(!Continue())return false;
            Complete();return !Finished;
        }
        bool Continue()
        {
            if(!owner.bound)return true;
            if(enteredGeneration!=owner.generation){blocked=true;return false;}
            if(kind!=Kind.On&&kind!=Kind.Off)return owner.Allowed(kind,state.Name);
            if(mode==Mode.Present)return true;
            if(mode==Mode.Restore)return !owner.frozen&&owner.LocalWriter&&owner.restoring&&owner.restoringEpoch==owner.root.Owner.Seq;
            return mode==Mode.Native&&owner.NativeTerminal(kind==Kind.On?0:1);
        }
        void Complete()
        {if(Fsm.IsSwitchingState||blocked)return;foreach(var a in native)if(a.Entered&&a.Enabled&&!a.Finished)return;owner.TerminalFinished(mode);Finish();}
        void Tick(int callback)
        {
            bool prior=entered;if(!TryEnter())return;
            if(prior)foreach(var a in native)if(a.Entered&&a.Enabled&&!a.Finished){if(!Continue())return;if(callback==0)a.OnUpdate();else if(callback==1)a.OnFixedUpdate();else a.OnLateUpdate();if(Fsm.IsSwitchingState||blocked)return;}
            Complete();
        }
        public override void OnUpdate()=>Tick(0);
        public override void OnFixedUpdate()=>Tick(1);
        public override void OnLateUpdate()=>Tick(2);
        public override void OnExit(){if(entered)foreach(var a in native)if(a.Entered){a.OnExit();a.Active=false;}blocked=true;entered=false;}
        public void Restore()
        {
            var all=new List<FsmStateAction>(state.Actions);int entry=all.IndexOf(this);if(entry>=0){all.RemoveAt(entry);all.InsertRange(entry,native);state.Actions=all.ToArray();}
            int at=state.ActiveActions.IndexOf(this);
            if(at>=0&&entered){state.ActiveActions.RemoveAt(at);foreach(var a in native)if(a.Entered&&a.Enabled&&!a.Finished)state.ActiveActions.Insert(at++,a);}
        }
    }
}
