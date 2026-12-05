using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using UnityEngine;
namespace MSCCoop;

// Exact automatic native writes only. Manual pouring, refill, assembly and
// native Data/save/clamp actions retain their original execution paths.
sealed class NativeVehicleResourceGuard(ObjectRegistry registry,ObjectSync objects)
{
    internal sealed class Spec(string path,string fsm,string state,int index,string action,string field,string targetVariable,string constantTarget,bool everyFrame,bool perSecond)
    {
        public readonly string Path=path,Fsm=fsm,State=state,Action=action,Field=field,TargetVariable=targetVariable,ConstantTarget=constantTarget;
        public readonly int Index=index;public readonly bool EveryFrame=everyFrame,PerSecond=perSecond;
    }
    internal static readonly Spec[] Catalog={
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Transmission","Transmission","Lining Leak",2,"SubtractFsmFloat","ClutchFluid","db_Required5","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/Combustion","Cylinders","Remove power",1,"SubtractFsmFloat","Oil","db_Oilpan","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/Combustion","Cylinders","Water leak",0,"SubtractFsmFloat","Water","db_Radiator1","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/Combustion","Cylinders","Water leak",1,"SubtractFsmFloat","Water","db_Radiator2","",false,false),
        new Spec("SATSUMA(557kg, 248)/Electricity/PowerON/Markers","Consumption","State 6",0,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Electricity/PowerON/Markers","Consumption","State 7",0,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Electricity/PowerON/BeamsShort","Consumption","State 6",0,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Electricity/PowerON/BeamsShort","Consumption","State 7",0,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Electricity/PowerON/RearLights","Consumption","State 6",0,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Electricity/PowerON/RearLights","Consumption","State 7",0,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Starter","Starter","Turn key",6,"AddFsmFloat","Charge","db_Battery","",true,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Starter","Starter","Fuel Mixture",7,"AddFsmFloat","Charge","db_Battery","",true,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Starter","Starter","Start or not",7,"AddFsmFloat","Charge","db_Battery","",true,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Starter","Starter","Start engine",9,"AddFsmFloat","Charge","db_Battery","",true,false),
        new Spec("KEKMET(350-400psi)/Dashboard/Radio/Power","Consumption","State 1",3,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Electricity/PowerON/BeamsLong","Consumption","State 6",0,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Electricity/PowerON/BeamsLong","Consumption","State 7",0,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Interior/InteriorLight/Light","Usage","State 1",0,"SubtractFsmFloat","Charge","db_Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/Fuel","Mixture","Oil smoke",1,"SubtractFsmFloat","Oil","","Database/DatabaseMotor/Oilpan",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/Fuel","Mixture","Oil smoke",2,"AddFsmFloat","OilContamination","","Database/DatabaseMotor/Oilpan",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/SteamRadiator","Data","Release pressure",2,"SubtractFsmFloat","Water","db_Radiator1","",true,true),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/SteamRadiator","Data","Release pressure",3,"SubtractFsmFloat","Water","db_Radiator2","",true,true),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/N2O","Boost","Boost",14,"SubtractFsmFloat","Fluid","BottleDynamics","",true,true),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Electrics","Electrics","Charge battery",8,"AddFsmFloat","Charge","db_Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Electrics","Electrics","Run on battery",3,"SubtractFsmFloat","Charge","db_Battery","",false,false),
        new Spec("Database/DatabaseMotor/Oilpan","Data","Damaged",4,"FloatSubtract","Oil","","",true,true),
        new Spec("Database/DatabaseMotor/Oilpan","Data","Load Position",1,"FloatSubtract","Oil","","",true,true),
        new Spec("SATSUMA(557kg, 248)/Dashboard/TurnSignals","Blinkers","Hazard ON",3,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Dashboard/TurnSignals","Blinkers","Left ON",1,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/Dashboard/TurnSignals","Blinkers","Right ON",1,"SubtractFsmFloat","Charge","Battery","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/Oil","Oil","No oil",0,"SetFsmFloat","Oil","db_Required4","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/Oil","Oil","Calculate leak",3,"SubtractFsmFloat","Oil","db_Required4","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/Oil","Oil","Oil contamination",0,"SubtractFsmFloat","OilContamination","db_Required4","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Engine/Oil","Oil","Oil contamination",4,"AddFsmFloat","OilContamination","db_Required4","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Brakes","Brakes","Pedal pressed",5,"SubtractFsmFloat","BrakeFluidF","db_Required2","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Brakes","Brakes","Pedal pressed",6,"SubtractFsmFloat","BrakeFluidR","db_Required2","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Brakes","Brakes","Set pressure",0,"SubtractFsmFloat","BrakeFluidF","db_Required2","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Brakes","Brakes","Set pressure",1,"SubtractFsmFloat","BrakeFluidR","db_Required2","",false,false),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Brakes","BleedRear","State 3",0,"SubtractFsmFloat","BrakeFluidR","db_Required","",true,true),
        new Spec("SATSUMA(557kg, 248)/CarSimulation/Car/Brakes","BleedFront","State 3",0,"SubtractFsmFloat","BrakeFluidF","db_Required","",true,true),
        new Spec("SATSUMA(557kg, 248)/Wiring/FireElectric","Init","Sparks",3,"SubtractFsmFloat","Charge","db_Battery","",true,true),
    };
    sealed class SavedState{public PlayMakerFSM Fsm;public FsmState State;public FsmStateAction[] Original;}
    sealed class Guard(NativeVehicleResourceGuard owner,NetObject vehicle,PlayMakerFSM oilpan,FsmStateAction original,bool everyFrame):FsmStateAction
    {
        bool entered=original.Entered;
        public FsmStateAction Original=>original;
        bool Allowed=>Enabled&&owner.MayRun(vehicle,oilpan);
        public override void Init(FsmState state){base.Init(state);original.Init(state);}
        void Complete(){if(original.Finished)Finish();}
        public override void OnEnter()
        {
            entered=false;if(Allowed){entered=true;original.OnEnter();Complete();}else if(!everyFrame)Finish();
        }
        public override void OnUpdate()
        {
            if(!Allowed){entered=false;return;}
            if(!entered){if(!everyFrame)return;entered=true;original.OnEnter();Complete();return;}
            original.OnUpdate();Complete();
        }
        public override void OnLateUpdate(){if(entered&&Allowed){original.OnLateUpdate();Complete();}}
        public override void OnFixedUpdate(){if(entered&&Allowed){original.OnFixedUpdate();Complete();}}
        public override void OnExit(){if(entered&&Allowed)original.OnExit();entered=false;}
    }
    readonly List<SavedState> saved=new List<SavedState>();readonly HashSet<PlayMakerFSM> bound=new HashSet<PlayMakerFSM>();
    sealed class Target
    {
        public NetObject Vehicle; public Transform Node;
        public string Path, Fsm, Relative;
        public readonly List<Spec> Specs = new List<Spec>();
    }
    readonly List<Target> targets = new List<Target>();
    readonly List<NetObject> inventoryObjects = new List<NetObject>();
    readonly List<PlayMakerFSM> inventoryFsms = new List<PlayMakerFSM>();
    readonly List<PlayMakerFSM> components = new List<PlayMakerFSM>();
    bool inventoryReady;
    Session session;bool ready;double discoverAt;int guarded,rejected;
    bool Active=>ready&&session!=null&&session.State==SessionState.Connected;
    public string DebugStatus=>"Авторасход: FSM="+bound.Count+"; действий="+guarded+"; несовместимо="+rejected;
    public void Attach(Session value){Detach();session=value;}
    public void Detach(){Cleanup();session=null;}
    public void OnLevelLoaded()=>Cleanup();
    public void OnGameReady(){if(session==null)return;ready=true;inventoryReady=false;Discover();}
    void Cleanup()
    {
        foreach(var state in saved)
        {
            var active=state.State.ActiveActions;for(int i=0;i<active.Count;i++)if(active[i] is Guard guard){var original=guard.Original;original.Active=guard.Active;original.Entered=guard.Entered;original.Finished=guard.Finished;active[i]=original;}
            state.State.Actions=state.Original;
        }
        saved.Clear();bound.Clear();targets.Clear();inventoryObjects.Clear();inventoryFsms.Clear();components.Clear();inventoryReady=false;ready=false;discoverAt=0;guarded=rejected=0;
    }
    static string PathOf(Transform transform)
    {string path=transform.name;for(var parent=transform.parent;parent!=null;parent=parent.parent)path=parent.name+"/"+path;return path;}
    NetObject CurrentPart(PlayMakerFSM oilpan)
    {
        var part=oilpan.FsmVariables.FindFsmGameObject("ThisPart");for(var node=part==null||part.Value==null?null:part.Value.transform;node!=null;node=node.parent){var obj=registry.Find(node.gameObject);if(obj!=null)return obj;}return null;
    }
    bool MayRun(NetObject vehicle,PlayMakerFSM oilpan)
    {
        if(!Active)return true;
        if(oilpan!=null){vehicle=CurrentPart(oilpan);if(vehicle==null)return session.IsHost;}
        return vehicle!=null&&objects.IsPhysicsWriterReady(vehicle)&&objects.EffectivePhysicsWriter(vehicle)==session.LocalSlot;
    }
    bool InventoryChanged()
    {
        if(!inventoryReady||inventoryObjects.Count!=registry.Objects.Count||inventoryFsms.Count!=registry.Fsms.Count)return true;
        // Exact reference comparison also detects a remove/add replacement with
        // unchanged counts. This visits managed lists, not native hierarchies.
        for(int i=0;i<inventoryObjects.Count;i++)if(!ReferenceEquals(inventoryObjects[i],registry.Objects[i]))return true;
        for(int i=0;i<inventoryFsms.Count;i++)if(!ReferenceEquals(inventoryFsms[i],registry.Fsms[i]))return true;
        return false;
    }
    void AddTarget(NetObject vehicle,Spec spec)
    {
        Target target=null;foreach(var old in targets)if(ReferenceEquals(old.Vehicle,vehicle)&&old.Path==spec.Path&&old.Fsm==spec.Fsm){target=old;break;}
        if(target==null)
        {
            target=new Target{Vehicle=vehicle,Path=spec.Path,Fsm=spec.Fsm,Relative=vehicle==null?null:spec.Path.Substring(vehicle.Go.name.Length+1)};
            targets.Add(target);
        }
        target.Specs.Add(spec);
    }
    void RebuildInventory()
    {
        targets.Clear();
        foreach(var vehicle in registry.Objects)
        {
            if(vehicle==null||vehicle.Go==null||!vehicle.IsVehicle)continue;string prefix=vehicle.Go.name+"/";
            foreach(var spec in Catalog)if(spec.Path.StartsWith(prefix,StringComparison.Ordinal))AddTarget(vehicle,spec);
        }
        foreach(var spec in Catalog)if(spec.Path=="Database/DatabaseMotor/Oilpan")AddTarget(null,spec);
        inventoryObjects.Clear();inventoryObjects.AddRange(registry.Objects);
        inventoryFsms.Clear();inventoryFsms.AddRange(registry.Fsms);inventoryReady=true;
    }
    void ResolveNode(Target target)
    {
        if(target.Node!=null)return;
        if(target.Vehicle!=null)
        {
            if(target.Vehicle.Go!=null)target.Node=target.Vehicle.Go.transform.Find(target.Relative);
            return;
        }
        foreach(var fsm in registry.Fsms)if(fsm!=null&&fsm.FsmName==target.Fsm&&PathOf(fsm.transform)==target.Path){target.Node=fsm.transform;return;}
    }
    void Discover()
    {
        if(!Active)return;
        if(InventoryChanged())RebuildInventory();
        foreach(var target in targets)
        {
            if(target.Vehicle!=null&&(target.Vehicle.Go==null||!target.Vehicle.IsVehicle))continue;
            ResolveNode(target);if(target.Node==null)continue;
            // Recheck components at the existing 1s cadence. This still catches
            // late Awake, replacement and duplicate FSM components on known nodes.
            components.Clear();target.Node.gameObject.GetComponents<PlayMakerFSM>(components);
            foreach(var fsm in components)if(fsm!=null&&fsm.FsmName==target.Fsm&&!bound.Contains(fsm)&&
                (target.Vehicle!=null||registry.Fsms.Contains(fsm)))Bind(fsm,target.Vehicle,target.Specs);
        }
    }
    void Bind(PlayMakerFSM fsm,NetObject vehicle,List<Spec> specs)
    {
        if(!fsm.Fsm.Started||specs.Count==0||PathOf(fsm.transform)!=specs[0].Path)return;
        if(specs.Count==0)return;foreach(var spec in specs){var state=FindState(fsm,spec.State);if(state==null||spec.Index>=state.Actions.Length||!Matches(state.Actions[spec.Index],spec)){rejected++;return;}}
        var changed=new Dictionary<FsmState,SavedState>();
        foreach(var spec in specs)
        {
            var state=FindState(fsm,spec.State);SavedState save;if(!changed.TryGetValue(state,out save)){save=new SavedState{Fsm=fsm,State=state,Original=state.Actions};saved.Add(save);changed.Add(state,save);state.Actions=(FsmStateAction[])state.Actions.Clone();}
            var original=state.Actions[spec.Index];var wrapper=new Guard(this,vehicle,vehicle==null?fsm:null,original,spec.EveryFrame){Enabled=original.Enabled};wrapper.Init(state);wrapper.Active=original.Active;wrapper.Entered=original.Entered;wrapper.Finished=original.Finished;
            state.Actions[spec.Index]=wrapper;for(int i=0;i<state.ActiveActions.Count;i++)if(ReferenceEquals(state.ActiveActions[i],original))state.ActiveActions[i]=wrapper;guarded++;
        }
        bound.Add(fsm);
    }
    static FsmState FindState(PlayMakerFSM fsm,string name){foreach(var state in fsm.FsmStates)if(state.Name==name)return state;return null;}
    static bool Matches(FsmStateAction action,Spec spec)
    {
        if(action==null||action.GetType().Name!=spec.Action)return false;
        if(action is FloatSubtract local)return spec.Action=="FloatSubtract"&&local.floatVariable!=null&&local.floatVariable.Name==spec.Field&&local.everyFrame==spec.EveryFrame&&local.perSecond==spec.PerSecond;
        FsmOwnerDefault target;FsmString fsm,variable;bool every,perSecond=false;
        if(action is SubtractFsmFloat subtract){target=subtract.gameObject;fsm=subtract.fsmName;variable=subtract.variableName;every=subtract.everyFrame;perSecond=subtract.perSecond;}
        else if(action is AddFsmFloat add){target=add.gameObject;fsm=add.fsmName;variable=add.variableName;every=add.everyFrame;perSecond=add.perSecond;}
        else if(action is SetFsmFloat set){target=set.gameObject;fsm=set.fsmName;variable=set.variableName;every=set.everyFrame;}
        else return false;
        if(every!=spec.EveryFrame||perSecond!=spec.PerSecond||target==null||(int)target.OwnerOption!=1||target.GameObject==null||fsm==null||fsm.UseVariable||fsm.Value!=(spec.Path.EndsWith("/N2O",StringComparison.Ordinal)?"Pressure":"Data")||variable==null||variable.UseVariable||variable.Value!=spec.Field)return false;
        return spec.ConstantTarget.Length!=0?!target.GameObject.UseVariable&&target.GameObject.Value!=null&&PathOf(target.GameObject.Value.transform)==spec.ConstantTarget:target.GameObject.UseVariable&&target.GameObject.Name==spec.TargetVariable;
    }
    public void Update(){if(Active&&session.Now>=discoverAt){discoverAt=session.Now+1;Discover();}}
    public void LateUpdate(){}
    public void Dump(TextWriter output)
    {output.WriteLine(DebugStatus);foreach(var state in saved)output.WriteLine(PathOf(state.Fsm.transform)+"#"+state.Fsm.FsmName+"\t"+state.State.Name);}
}
