using System;
using System.Collections;
using HutongGames.PlayMaker;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// Read-only gate. Native Assembly/Data and the saved bolt array remain the only
// writers of seat installation/fastening. A nearby loose seat never counts.
sealed class SatsumaSeatAssembly
{
    readonly Transform vehicle, pivot;
    readonly string partName;
    readonly FsmBool installed;
    readonly int count;
    GameObject cachedPart;
    PlayMakerArrayListProxy array;
    PlayMakerFSM[] screws;
    SatsumaSeatAssembly(Transform vehicle, Transform pivot, string partName, FsmBool installed, int count)
    { this.vehicle=vehicle;this.pivot=pivot;this.partName=partName;this.installed=installed;this.count=count; }
    public static SatsumaSeatAssembly Bind(Transform vehicle, string trigger, int count)
    {
        var assembly=vehicle.Find(trigger)?.gameObject.GetPlayMaker("Assembly");
        if(assembly==null)return null;
        var parent=assembly.FsmVariables.FindFsmGameObject("Parent");
        var db=assembly.FsmVariables.FindFsmGameObject("db_ThisPart");
        var name=assembly.FsmVariables.FindFsmString("HandChild");
        var data=db?.Value==null?null:db.Value.GetPlayMaker("Data");
        var installed=data?.FsmVariables.FindFsmBool("Installed");
        if(parent?.Value==null||!parent.Value.transform.IsChildOf(vehicle)||name==null||installed==null)return null;
        return new SatsumaSeatAssembly(vehicle,parent.Value.transform,name.Value,installed,count);
    }
    public bool Available() => Available(true);
    public bool InstalledAndFastened() => Available(false);
    bool Available(bool requireVisible)
    {
        if(vehicle==null||pivot==null||installed==null||!installed.Value)return false;
        GameObject part=null;
        foreach(Transform child in pivot)
            if(child.name==partName&&(!requireVisible||child.gameObject.activeInHierarchy)){part=child.gameObject;break;}
        if(part==null)return false;
        if(cachedPart!=part)
        {
            cachedPart=part;array=part.GetComponent<PlayMakerArrayListProxy>();
            screws=part.GetComponentsInChildren<PlayMakerFSM>(true);
        }
        if(!AllFastened(array?._arrayList,count))return false;
        int found=0;
        foreach(var fsm in screws)
        {
            if(fsm==null||fsm.FsmName!="Screw")continue;
            var owner=fsm.FsmVariables.FindFsmGameObject("PartAssembled");
            if(owner?.Value!=part)continue;
            found++;
            // A loaded bolt can remain in Setup until first interaction. The
            // saved native array is authoritative there; live unscrewing is not.
            if(fsm.Fsm.Started && fsm.ActiveStateName!="Setup 2" && fsm.ActiveStateName!="Save data 2")
            {
                var stage=fsm.FsmVariables.FindFsmInt("Stage");
                if(stage==null||stage.Value!=8)return false;
            }
        }
        return found==count;
    }
    internal static bool AllFastened(IList stages,int expected)
    {
        if(stages==null||expected<=0||stages.Count!=expected)return false;
        foreach(var item in stages)
        {
            double value;
            if(item is int i)value=i;else if(item is float f)value=f;else if(item is double d)value=d;else return false;
            if(double.IsNaN(value)||double.IsInfinity(value)||value!=8)return false;
        }
        return true;
    }
    public static bool AnyInstalledAndFastened(SatsumaSeatAssembly[] seats)
    { if(seats==null)return false;foreach(var seat in seats)if(seat?.InstalledAndFastened()==true)return true;return false; }
    public static bool AnyAvailable(SatsumaSeatAssembly[] seats)
    { if(seats==null)return false;foreach(var seat in seats)if(seat?.Available()==true)return true;return false; }
}
