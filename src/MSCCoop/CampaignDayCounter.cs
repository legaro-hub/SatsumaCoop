using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Counts only proven native weekday increments. It never writes the native clock.
sealed class CampaignDayTally
{
    public int Value{get;private set;}=-1;
    int expected,before;bool entered,wrap;
    public void Begin(int value,int weekday)
    {Value=value>=-1&&value<=CampaignNameMessages.MaxDays?value:-1;expected=weekday;entered=wrap=false;if(weekday<1||weekday>7)Unknown();}
    public void Unknown(){Value=-1;entered=wrap=false;}
    public void Observe(int weekday)
    {
        if(wrap&&weekday==8)return;
        if(wrap&&weekday==1){wrap=false;expected=1;return;}
        if(weekday!=expected||weekday<1||weekday>7)Unknown();
    }
    public void Before(int weekday)
    {Observe(weekday);if(entered){Unknown();return;}before=weekday;entered=weekday>=1&&weekday<=7;}
    public void After(int weekday)
    {
        if(!entered||weekday!=before+1){Unknown();return;}
        entered=false;expected=weekday;wrap=weekday==8;
        if(Value>=0){if(Value==CampaignNameMessages.MaxDays)Unknown();else Value++;}
    }
}

sealed class CampaignDayCounter
{
    sealed class Profile(string path,string fsm,string state,int index)
    {public readonly string Path=path,Fsm=fsm,State=state;public readonly int Index=index;}
    static readonly Profile[] Profiles={
        new("MAP/SUN/Pivot/SUN","Color","Next day",0),
        new("CARPARTS/PartsCar/seat rear(Clone)/Sleep/SleepTrigger","Activate","Advance day",2),
        new("YARD/Building/BEDROOM1/LOD_bedroom1/Sleep/SleepTrigger","Activate","Advance day",2),
        new("Systems/KnockOut","Activate","Advance day",2),
        new("Systems/PassOut","Activate","Advance day",2),
        new("RCO_RUSCKO12(270)/LOD/Sleep/SleepTrigger","Activate","Advance day",2),
        new("GIFU(750/450psi)/LOD/Sleep/SleepTrigger","Activate","Advance day",2),
        new("CABIN/LOD/Sleep/SleepTrigger","Activate","Advance day",2),
        new("COTTAGE/LOD/Sleep/SleepTrigger","Activate","Advance day",2),
        new("JAIL/Sleep/SleepTrigger","Activate","Advance day",2),
        new("Systems/PlayerWanted","Activate","Advance day",2),
        new("ITEMS/sofa(itemx)/Sleep/SleepTrigger","Activate","Advance day",2)};
    sealed class Hook{public FsmState State;public Marker Action;}
    sealed class Marker(CampaignDayCounter owner,int operation):FsmStateAction
    {public override void OnEnter(){try{owner.ObserveAction(operation);}finally{Finish();}}}
    readonly List<Hook> hooks=new();readonly CampaignDayTally tally=new();
    FsmInt weekday;bool active;int bound;public int Value=>tally.Value;
    public int Weekday{get{Check();return weekday!=null&&weekday.Value>=1&&weekday.Value<=7?weekday.Value:0;}}
    public string DebugStatus=>"days="+Value+";nativeDay="+(weekday==null?0:weekday.Value)+";profiles="+bound+";hostObserver="+active;
    static string PathOf(Transform t){string path=t.name;for(var p=t.parent;p!=null;p=p.parent)path=p.name+"/"+path;return path;}
    static bool Transition(FsmState state,string name,string target)
    {var ts=state.Transitions;return ts!=null&&ts.Length==1&&ts[0].EventName==name&&ts[0].ToState==target;}
    static bool NativeIncrement(FsmState state,Profile profile)
    {
        int index=profile.Index;
        if(state==null||state.Actions==null||state.Actions.Length!=index+1||!Transition(state,"FINISHED","Check day"))return false;
        if(index==2)
        {
            string first=profile.Path=="Systems/PlayerWanted"?"EnableFSM":"IntOperator",second=profile.Path=="Systems/PlayerWanted"?"SetIntValue":"IntClamp";
            if(state.Actions[0]==null||state.Actions[1]==null||!state.Actions[0].Enabled||!state.Actions[1].Enabled||state.Actions[0].GetType().Name!=first||state.Actions[1].GetType().Name!=second)return false;
        }
        var a=state.Actions[index] as IntAdd;
        return a!=null&&a.Enabled&&!a.everyFrame&&a.intVariable!=null&&a.intVariable.Name=="GlobalDay"&&a.intVariable.UseVariable&&
            a.add!=null&&!a.add.UseVariable&&a.add.Value==1;
    }
    void Add(FsmState state,List<FsmStateAction> actions,int op)
    {var marker=new Marker(this,op);marker.Init(state);actions.Add(marker);hooks.Add(new Hook{State=state,Action=marker});}
    void Install(FsmState state,int index)
    {
        var old=state.Actions;var list=new List<FsmStateAction>(old.Length+2);
        for(int i=0;i<old.Length;i++){if(i==index)Add(state,list,0);list.Add(old[i]);if(i==index)Add(state,list,1);}
        state.Actions=list.ToArray(); // Native actions keep their existing Init/Awake/cache state.
    }
    void InstallConsole(PlayMakerFSM fsm)
    {
        var state=fsm.GetState("Set day");if(state==null)return;var actions=state.Actions;
        for(int i=0;i<actions.Length;i++)if(actions[i] is SetIntValue a&&a.Enabled&&!a.everyFrame&&a.intVariable!=null&&
            a.intVariable.UseVariable&&a.intVariable.Name=="GlobalDay"&&a.intValue!=null&&a.intValue.UseVariable&&a.intValue.Name=="ValueInt")
        {var list=new List<FsmStateAction>(actions);Add(state,list,2);state.Actions=list.ToArray();return;}
    }
    public void Bind(bool host,int days)
    {
        Detach();if(!host)return;
        weekday=PlayMakerGlobals.Instance.Variables.FindFsmInt("GlobalDay");
        if(weekday==null)return;active=true;tally.Begin(days,weekday.Value);bool sun=false;
        var found=new HashSet<string>();
        foreach(PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
        {
            if(fsm==null||fsm.gameObject.hideFlags!=HideFlags.None)continue;string path=PathOf(fsm.transform);
            if(path=="Systems/OptionsMenu/Console"&&fsm.FsmName=="Console"){InstallConsole(fsm);continue;}
            foreach(var p in Profiles)if(path==p.Path&&fsm.FsmName==p.Fsm)
            {
                string key=path+"#"+p.Fsm;if(!found.Add(key)){tally.Unknown();continue;}
                var state=fsm.GetState(p.State);if(!NativeIncrement(state,p)){tally.Unknown();continue;}
                Install(state,p.Index);bound++;if(p.Index==0)sun=true;break;
            }
        }
        if(!sun)tally.Unknown();
    }
    void ObserveAction(int operation)
    {
        if(!active||weekday==null)return;
        if(operation==0)tally.Before(weekday.Value);else if(operation==1)tally.After(weekday.Value);else tally.Unknown();
    }
    public void Check(){if(active&&weekday!=null)tally.Observe(weekday.Value);}
    public void Detach()
    {
        active=false;
        foreach(var hook in hooks)
        {
            var actions=hook.State.Actions;var list=new List<FsmStateAction>(actions.Length);
            foreach(var action in actions)if(!ReferenceEquals(action,hook.Action))list.Add(action);
            if(list.Count!=actions.Length)hook.State.Actions=list.ToArray();
            hook.State.ActiveActions.Remove(hook.Action);
        }
        hooks.Clear();weekday=null;bound=0;tally.Begin(-1,0);
    }
}
