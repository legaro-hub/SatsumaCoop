using System.Collections.Generic;
using UnityEngine;
namespace MSCCoop;

// A remote loose body is a visual replica, not another infinitely heavy load in local PhysX.
// Keep ray-pickable convex shapes as triggers. Unity 5 cannot use a concave mesh as a trigger.
// Native joints, vehicle hulls and installed parts keep their normal collision handling.
sealed class ReplicaCollisionGuard
{
    sealed class State
    {
        public Collider Collider;
        public bool Enabled, Trigger;
    }
    readonly Dictionary<NetObject,List<State>> isolated = new();
    public int Count => isolated.Count;
    public static bool Eligible(NetObject obj)
    {
        return obj?.Go != null && obj.AttachedTo == null && !obj.IsVehicle && obj.Go.name != "BOAT" &&
            !obj.FixedAnchor && obj.Go.GetComponent<Joint>() == null && !ObjectRegistry.IsNativeHingeBody(obj.Go);
    }
    public void Update(NetObject obj, byte local)
    {
        bool isolate = obj != null && obj.Proxy && Eligible(obj);
        if (!isolate) { Restore(obj); return; }
        if (!isolated.TryGetValue(obj,out var states)) { states=new List<State>(); isolated.Add(obj,states); }
        var rootBody=obj.Go.GetComponent<Rigidbody>();
        foreach(var collider in obj.Go.GetComponentsInChildren<Collider>(true))
        {
            // Never change a separate installed body's collider through its parent hierarchy.
            if(collider==null || collider.attachedRigidbody!=rootBody)continue;
            State saved=null;
            foreach(var state in states)if(state.Collider==collider){saved=state;break;}
            if(saved==null){saved=new State{Collider=collider,Enabled=collider.enabled,Trigger=collider.isTrigger};states.Add(saved);}
            if(!saved.Enabled || saved.Trigger)continue;
            var mesh=collider as MeshCollider;
            if(mesh!=null && !mesh.convex)collider.enabled=false;
            else collider.isTrigger=true;
        }
    }
    public bool WasSolid(Collider collider)
    {
        foreach(var pair in isolated)foreach(var state in pair.Value)
            if(state.Collider==collider)return state.Enabled && !state.Trigger;
        return collider!=null && collider.enabled && !collider.isTrigger;
    }
    public void Restore(NetObject obj)
    {
        if(obj==null || !isolated.TryGetValue(obj,out var states))return;
        foreach(var state in states)
        {
            if(state.Collider==null)continue;
            state.Collider.isTrigger=state.Trigger;
            state.Collider.enabled=state.Enabled;
        }
        isolated.Remove(obj);
    }
    public void Clear()
    {
        var keys=new List<NetObject>(isolated.Keys);
        foreach(var obj in keys)Restore(obj);
    }
}
