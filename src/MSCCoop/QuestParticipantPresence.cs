using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Only exact native quest distance reads consider other live participants.
// The native comparisons, item triggers, quest transitions and globals remain native.
sealed class QuestParticipantPresence(ObjectRegistry registry)
{
    const double FreshSeconds=6,BindInterval=1;
    internal sealed class Spec
    {
        public readonly string Path,Fsm,State,Source,Target,ThresholdVariable,Equal,Less,Greater,Result;
        public readonly int Index,Compare;public readonly bool EveryFrame;public readonly float Threshold;
        public Spec(string path,string fsm,string state,int index,string source,string target,bool everyFrame,int compare,float threshold,string equal,string less,string greater,string result="Distance")
        {Path=path;Fsm=fsm;State=state;Index=index;Source=source;Target=target;EveryFrame=everyFrame;Compare=compare;Threshold=threshold;Equal=equal;Less=less;Greater=greater;Result=result;}
        public Spec(string path,string fsm,string state,int index,string source,string target,bool everyFrame,int compare,string threshold,string equal,string less,string greater,string result="Distance")
            :this(path,fsm,state,index,source,target,everyFrame,compare,0,equal,less,greater,result){ThresholdVariable=threshold;}
    }
    internal static readonly Spec[] Catalog={
        new Spec("JOBS/HouseWood1","LOD","ON",1,"","SavePlayerCam",true,2,"LOD","FINISHED","","FINISHED"),
        new Spec("JOBS/HouseWood1","LOD","OFF",1,"","SavePlayerCam",true,2,"LOD","","FINISHED",""),
        new Spec("JOBS/Mummola","LOD","ON",1,"","SavePlayerCam",true,2,"LOD","FINISHED","","FINISHED"),
        new Spec("JOBS/Mummola","LOD","OFF",1,"","SavePlayerCam",true,2,"LOD","","FINISHED",""),
        new Spec("JOBS/HouseShit1","LOD","ON",1,"","SavePlayerCam",true,2,"LOD","FINISHED","","FINISHED"),
        new Spec("JOBS/HouseShit1","LOD","OFF",1,"","SavePlayerCam",true,2,"LOD","","FINISHED",""),
        new Spec("JOBS/HouseShit2","LOD","ON",1,"","SavePlayerCam",true,2,"LOD","FINISHED","","FINISHED"),
        new Spec("JOBS/HouseShit2","LOD","OFF",1,"","SavePlayerCam",true,2,"LOD","","FINISHED",""),
        new Spec("JOBS/HouseShit3","LOD","ON",1,"","SavePlayerCam",true,2,"LOD","FINISHED","","FINISHED"),
        new Spec("JOBS/HouseShit3","LOD","OFF",1,"","SavePlayerCam",true,2,"LOD","","FINISHED",""),
        new Spec("JOBS/HouseShit4","LOD","ON",1,"","SavePlayerCam",true,2,"LOD","FINISHED","","FINISHED"),
        new Spec("JOBS/HouseShit4","LOD","OFF",1,"","SavePlayerCam",true,2,"LOD","","FINISHED",""),
        new Spec("JOBS/HouseShit5","LOD","ON",1,"","SavePlayerCam",true,2,"LOD","FINISHED","","FINISHED"),
        new Spec("JOBS/HouseShit5","LOD","OFF",1,"","SavePlayerCam",true,2,"LOD","","FINISHED",""),
        new Spec("JOBS/HouseWood1/LOD/NPC","LOD","Distance",1,"","SavePlayerCam",false,2,400,"","PROCEED","FINISHED"),
        new Spec("JOBS/HouseWood1/LOD/NPC","LOD","State 4",1,"","SavePlayerCam",false,2,400,"","FINISHED","PROCEED"),
        new Spec("JOBS/HouseWood1","Logic","Player left?",1,"","@PLAYER",true,2,400,"","","PROCEED"),
        new Spec("JOBS/Mummola","Logic","Reset",1,"","SavePlayerCam",true,2,400,"","","FINISHED"),
        new Spec("JOBS/Mummola/LOD/GrannyTalking","Granny","Check distance",2,"DistanceTarget","@PLAYER",false,8,30,"","ACTIVATE",""),
        new Spec("JOBS/Mummola/LOD/GrannyTalking","Granny","Check distance 2",0,"DistanceTarget","@PLAYER",false,1,31,"OFF","ACTIVATE","OFF"),
        new Spec("JOBS/Mummola/LOD/GrannyTalking","Granny","Speak",2,"DistanceTarget","@PLAYER",true,3,31,"","","OFF"),
        new Spec("JOBS/Mummola/LOD/GrannyTalking","Listening","State 2",0,"","@PLAYER",false,1,5,"","PROCEED",""),
        new Spec("JOBS/Mummola/LOD/GrannyTalking/Granny/PotatoBox/ItemTrigger","Logic","Wait trigger",0,"","SavePlayerCam",true,1,20,"","","STOP"),
        new Spec("JOBS/Mummola/LOD/GrannyTalking/Granny/PotatoBox/ItemTrigger","Logic","Wait trigger 2",0,"","SavePlayerCam",true,1,20,"STOP","LOOP","STOP"),
        new Spec("JOBS/Farm","LOD","ON",1,"","SavePlayerCam",true,2,"LOD","FINISHED","","FINISHED"),
        new Spec("JOBS/Farm","LOD","OFF",1,"","SavePlayerCam",true,2,"LOD","","FINISHED",""),
        new Spec("JOBS/Farm/Farmer/Walker","Logic","Towards pick point",1,"","SavePlayerCam",true,4,4,"","PLAYER","","DistancePlayer"),
        new Spec("JOBS/Farm/Farmer/Walker","Logic","Distance 2",2,"","SavePlayerCam",true,3,5,"","","PROCEED","DistancePlayer"),
        new Spec("JOBS/Farm/Farmer/Walker","Issues","State 1",0,"","SavePlayer",false,1,12,"","ENABLED",""),
        new Spec("JOBS/Farm/Farmer/Walker","Issues","State 3",0,"","SavePlayer",false,1,12,"","ENABLED",""),
        new Spec("JOBS/Farm/Job","Data","Loop",0,"@PLAYER","Target",false,1,"PlayerDistance","","","TOOFAR"),
        new Spec("JOBS/Farm/Job","Data","Player close?",0,"@PLAYER","Target",true,1,"PlayerDistance","","FINISHED",""),
        new Spec("REPAIRSHOP/LOD/Office/Fleetari","Work","Wait player",0,"@REPAIRSHOP/LOD/Office/PlayerDistance","@PLAYER",true,2,"PlayerDistance","","PROCEED",""),
        new Spec("REPAIRSHOP/LOD/Office/Fleetari","Work","State 2",1,"@REPAIRSHOP/LOD/Office/PlayerDistance","SavePlayer",true,3,"PlayerDistance","","PROCEED",""),
    };
    sealed class Target{public PlayMakerFSM Fsm;public readonly List<Spec> Specs=new();public bool Done;}
    sealed class Saved{public FsmState State;public FsmStateAction Original,Wrapper;}
    sealed class DistanceAction(QuestParticipantPresence owner,PlayMakerFSM fsm,GetDistance native):FsmStateAction
    {
        bool entered=native.Entered;
        public override void Init(FsmState state){base.Init(state);native.Init(state);}
        void Complete(){if(native.Finished)Finish();}
        public override void OnEnter()
        {
            entered=true;native.Active=true;native.Finished=false;native.Entered=true;
            native.OnEnter();owner.Merge(fsm,native);Complete();
        }
        public override void OnUpdate(){if(!entered)return;native.OnUpdate();owner.Merge(fsm,native);Complete();}
        public override void OnLateUpdate(){if(entered){native.OnLateUpdate();Complete();}}
        public override void OnFixedUpdate(){if(entered){native.OnFixedUpdate();Complete();}}
        public override void OnExit(){if(entered){native.OnExit();native.Active=false;}entered=false;}
    }
    readonly List<Target> targets=new();readonly List<Saved> saved=new();
    readonly Connection[] posePeers=new Connection[Protocol.MaxPlayers];readonly ulong[] poseIds=new ulong[Protocol.MaxPlayers];readonly double[] poseTimes=new double[Protocol.MaxPlayers];
    Session session;bool ready;double nextBind;
    public Func<byte,Vector3?> ActorPosition{get;set;}
    public Func<byte,bool> IsDead{get;set;}
    public int Bound=>saved.Count;public int Rejected{get;private set;}
    bool Active=>ready&&session!=null&&session.State==SessionState.Connected&&session.IsHost;
    public void Attach(Session value){Detach();session=value;}
    public void Detach(){Reset();session=null;}
    public void OnLevelLoaded()=>Reset();
    void Reset()
    {
        ready=false;
        foreach(var value in saved)
        {
            var actions=value.State.Actions;
            for(int i=0;i<actions.Length;i++)if(ReferenceEquals(actions[i],value.Wrapper))actions[i]=value.Original;
            value.State.Actions=actions;
            int at=value.State.ActiveActions.IndexOf(value.Wrapper);
            if(at>=0){value.Original.Finished=value.Wrapper.Finished;value.Original.Entered=value.Wrapper.Entered;value.Original.Active=value.Wrapper.Active;value.State.ActiveActions[at]=value.Original;}
        }
        saved.Clear();targets.Clear();Array.Clear(posePeers,0,posePeers.Length);Array.Clear(poseIds,0,poseIds.Length);Array.Clear(poseTimes,0,poseTimes.Length);nextBind=0;Rejected=0;
    }
    static string PathOf(Transform value){string path=value.name;for(var p=value.parent;p!=null;p=p.parent)path=p.name+"/"+path;return path;}
    bool MatchesIdentity(PlayMakerFSM fsm,Spec spec)
    {
        if(fsm==null||fsm.FsmName!=spec.Fsm)return false;
        return PathOf(fsm.transform)==spec.Path||registry.FsmKey(fsm)=="s:"+spec.Path+"#"+spec.Fsm;
    }
    public void OnGameReady()
    {
        Reset();if(session==null||!session.IsHost)return;ready=true;
        foreach(var spec in Catalog)
        {
            Target group=null;foreach(var old in targets)if(old.Specs[0].Path==spec.Path&&old.Specs[0].Fsm==spec.Fsm){group=old;break;}
            if(group==null){group=new Target();targets.Add(group);}
            group.Specs.Add(spec);
        }
        // Registry intentionally hashes only synchronized interaction FSMs; native LOD,
        // Logic, Granny and Issues must also be discovered without changing that hash.
        var native=new HashSet<PlayMakerFSM>(Resources.FindObjectsOfTypeAll<PlayMakerFSM>());
        foreach(var fsm in registry.Fsms)if(fsm!=null)native.Add(fsm);
        foreach(var group in targets)
        {
            foreach(var fsm in native)if(MatchesIdentity(fsm,group.Specs[0]))
            {if(group.Fsm!=null&&!ReferenceEquals(group.Fsm,fsm)){group.Done=true;Rejected++;break;}group.Fsm=fsm;}
        }
        BindReady();
    }
    void BindReady()
    {
        if(!Active)return;
        foreach(var group in targets)
        {
            var fsm=group.Fsm;if(group.Done||fsm==null||!fsm.Fsm.Started||!fsm.Fsm.Initialized)continue;
            bool valid=true;foreach(var spec in group.Specs)if(!Validate(fsm,spec)){valid=false;break;}
            group.Done=true;if(!valid){Rejected++;continue;}
            foreach(var spec in group.Specs)
            {
                var state=fsm.GetState(spec.State);var native=(GetDistance)state.Actions[spec.Index];
                var wrapper=new DistanceAction(this,fsm,native){Enabled=native.Enabled,Active=native.Active,Entered=native.Entered,Finished=native.Finished};wrapper.Init(state);
                var actions=(FsmStateAction[])state.Actions.Clone();actions[spec.Index]=wrapper;state.Actions=actions;
                for(int i=0;i<state.ActiveActions.Count;i++)if(ReferenceEquals(state.ActiveActions[i],native))state.ActiveActions[i]=wrapper;
                saved.Add(new Saved{State=state,Original=native,Wrapper=wrapper});
            }
        }
    }
    internal static bool Validate(PlayMakerFSM fsm,Spec spec)
    {
        var state=fsm.GetState(spec.State);if(state==null||spec.Index>=state.Actions.Length||spec.Compare>=state.Actions.Length)return false;
        var read=state.Actions[spec.Index] as GetDistance;var compare=state.Actions[spec.Compare] as FloatCompare;
        if(read==null||compare==null||read.gameObject==null||read.target==null||read.storeResult==null||read.storeResult.Name!=spec.Result||!read.storeResult.UseVariable||read.everyFrame!=spec.EveryFrame||compare.float1==null||compare.float1.Name!=spec.Result||!compare.float1.UseVariable||!ReferenceEquals(compare.float1,read.storeResult)||compare.float2==null||compare.tolerance==null||compare.tolerance.Value!=0)return false;
        bool source=spec.Source.Length==0?read.gameObject.OwnerOption==OwnerDefaultOption.UseOwner:read.gameObject.OwnerOption==OwnerDefaultOption.SpecifyGameObject&&read.gameObject.GameObject!=null&&(spec.Source.StartsWith("@",StringComparison.Ordinal)?!read.gameObject.GameObject.UseVariable&&read.gameObject.GameObject.Value!=null&&PathOf(read.gameObject.GameObject.Value.transform)==spec.Source.Substring(1):read.gameObject.GameObject.UseVariable&&read.gameObject.GameObject.Name==spec.Source);
        bool target=spec.Target=="@PLAYER"?!read.target.UseVariable&&read.target.Value!=null&&PathOf(read.target.Value.transform)=="PLAYER":read.target.UseVariable&&read.target.Name==spec.Target;
        bool threshold=spec.ThresholdVariable!=null?compare.float2.UseVariable&&compare.float2.Name==spec.ThresholdVariable:!compare.float2.UseVariable&&compare.float2.Value==spec.Threshold;
        return source&&target&&threshold&&Event(compare.equal)==spec.Equal&&Event(compare.lessThan)==spec.Less&&Event(compare.greaterThan)==spec.Greater;
    }
    static string Event(FsmEvent value)=>value==null?"":value.Name;
    Connection CurrentPeer(byte actor)
    {
        if(session==null||actor==0||actor>=Protocol.MaxPlayers||session.Players[actor]==null)return null;
        foreach(var peer in session.Connections)if(peer.Established&&peer.Slot==actor&&peer.Id==session.Players[actor].Id)return peer;return null;
    }
    public void ObserveActorPose(byte actor,Vector3 position,float yaw,bool inVehicle)
    {
        if(!Active||!Finite(position))return;var peer=CurrentPeer(actor);if(peer==null||peer.Loading)return;
        posePeers[actor]=peer;poseIds[actor]=peer.Id;poseTimes[actor]=session.Now;
    }
    internal static bool Finite(Vector3 v)=>!float.IsNaN(v.x)&&!float.IsNaN(v.y)&&!float.IsNaN(v.z)&&!float.IsInfinity(v.x)&&!float.IsInfinity(v.y)&&!float.IsInfinity(v.z)&&Math.Abs(v.x)<=20000&&Math.Abs(v.y)<=20000&&Math.Abs(v.z)<=20000;
    void Merge(PlayMakerFSM fsm,GetDistance read)
    {
        if(!Active||ActorPosition==null||IsDead==null)return;
        var source=read.gameObject.OwnerOption==OwnerDefaultOption.UseOwner?fsm.gameObject:read.gameObject.GameObject.Value;
        // The farm loop uses PLAYER as the first endpoint; keep its actual Target as anchor.
        if(read.gameObject.OwnerOption==OwnerDefaultOption.SpecifyGameObject&&source!=null&&PathOf(source.transform)=="PLAYER")source=read.target.Value;
        if(source==null||read.target.Value==null||!Finite(source.transform.position)||float.IsNaN(read.storeResult.Value)||float.IsInfinity(read.storeResult.Value))return;
        float closest=read.storeResult.Value;
        for(byte actor=1;actor<Protocol.MaxPlayers;actor++)
        {
            var peer=CurrentPeer(actor);
            if(peer==null||peer.Loading||!ReferenceEquals(peer,posePeers[actor])||peer.Id!=poseIds[actor]||session.Now<poseTimes[actor]||session.Now-poseTimes[actor]>FreshSeconds||IsDead(actor))continue;
            var position=ActorPosition(actor);if(!position.HasValue||!Finite(position.Value))continue;
            float distance=Vector3.Distance(source.transform.position,position.Value);if(distance<closest)closest=distance;
        }
        read.storeResult.Value=closest;
    }
    public void Update(){if(Active&&session.Now>=nextBind){nextBind=session.Now+BindInterval;BindReady();}}
    public void Dump(TextWriter output){output.WriteLine("questPresence host="+Active+" bound="+Bound+" rejected="+Rejected+" freshness="+FreshSeconds+"s");}
}
