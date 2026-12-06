using System.Collections.Generic;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

partial class ObjectSync
{
    sealed class NativeWearableHold
    { public ObjectAuthoritySeed Seed; public bool Kinematic; }
    readonly Dictionary<NetObject,NativeWearableHold> nativeWearables=new();
    bool IsNativeWearableSuspended(NetObject obj)=>obj!=null&&nativeWearables.ContainsKey(obj);
    public bool NativeHelmetSuspended(NetObject obj)=>IsNativeWearableSuspended(obj);
    public bool NativeHelmetWorldReady=>Active&&worldReady;
    public bool TryNativeHelmetPose(NetObject obj,out Vector3 position,out Quaternion rotation)
    {
        position=Vector3.zero;rotation=Quaternion.identity;
        if(!Active||obj==null||!authorityFrames.TryGetValue(obj.Id,out var seed)||seed.Id!=obj.Id||!ObjectAuthorityMessages.ValidSeed(seed)||!ObjectAuthorityMessages.SameOwner(seed.Owner,obj.Owner))return false;
        position=ToUnity(seed.Position);rotation=ToUnity(seed.Rotation);return true;
    }
    static bool IsHelmetObject(NetObject obj)
    {
        if(obj?.Go==null||obj.IsVehicle||obj.AttachedTo!=null||obj.Go.GetComponent<Rigidbody>()==null)return false;
        for(byte id=1;id<=HelmetCatalogue.Count;id++)if(obj.Key==HelmetCatalogue.Key((HelmetId)id))return true;
        return false;
    }
    public HelmetAccess PrepareNativeHelmet(byte actor,NetObject obj)
    {
        if(!Active||!session.IsHost||actor>=Protocol.MaxPlayers||!IsHelmetObject(obj)||IsNativeWearableSuspended(obj))return HelmetAccess.Denied;
        if(obj.Owner.Held)return obj.Owner.Owner==actor?HelmetAccess.Pending:HelmetAccess.Denied;
        if(obj.Pending||transfers.ContainsKey(obj.Id)||authority.TryGetClaim(obj.Id,out _)||authority.TryGetRelease(obj.Id,out _))return HelmetAccess.Pending;
        if(EffectivePhysicsWriter(obj)!=Local||!IsPhysicsWriterReady(obj))
        {TransferCanonical(obj,Local,false);return HelmetAccess.Pending;}
        return HelmetAccess.Allowed;
    }
    public bool SuspendNativeHelmet(NetObject obj)
    {
        if(!Active||!IsHelmetObject(obj))return false;
        if(nativeWearables.ContainsKey(obj))return true;
        if(session.IsHost&&(obj.Owner.Held||obj.Pending||transfers.ContainsKey(obj.Id)||!IsPhysicsWriterReady(obj)))return false;
        var seed=CaptureAuthoritySeedRaw(obj);if(!ObjectAuthorityMessages.ValidSeed(seed))return false;
        var body=Body(obj);if(body==null)return false;
        nativeWearables.Add(obj,new NativeWearableHold{Seed=seed,Kinematic=body.isKinematic});
        body.velocity=body.angularVelocity=Vector3.zero;body.isKinematic=true;return true;
    }
    public bool ResumeNativeHelmet(NetObject obj,Vector3 position,Quaternion rotation)
    {
        if(!Active||!IsHelmetObject(obj)||!FiniteVector(position)||!FiniteRotation(rotation))return false;
        if(!nativeWearables.TryGetValue(obj,out var hold))return false;
        if(session.IsHost&&obj.Owner.IsOwned&&obj.Owner.Owner!=Local)return false;
        if(!session.IsHost&&(!authorityFrames.TryGetValue(obj.Id,out var final)||final.Id!=obj.Id||!ObjectAuthorityMessages.ValidSeed(final)||
            !ObjectAuthorityMessages.SameOwner(final.Owner,obj.Owner)||!Seq.IsNewer(final.Owner.Seq,hold.Seed.Owner.Seq)))return false;
        nativeWearables.Remove(obj);var body=Body(obj);
        if(body!=null){body.isKinematic=hold.Kinematic;body.velocity=body.angularVelocity=Vector3.zero;}
        obj.Buffer?.Clear();obj.HasTarget=false;obj.LastSentTime=double.NaN;obj.LastSentPosition=position;obj.RestSteps=0;
        if(session.IsHost)
        {
            // Host held the loose object's authority before granting wear. Make a
            // fresh epoch even when its old owner already was the default host.
            if(obj.Owner.IsOwned)
            {if(obj.Owner.Owner!=Local||!table.Release(obj.Id,Local,out var released))return false;ApplyOwner(obj,released);}
            if(!table.TryClaim(obj.Id,Local,false,out var claimed))return false;ApplyOwner(obj,claimed);
            if(!table.Release(obj.Id,Local,out var owner))return false;ApplyOwner(obj,owner);
            SetPose(obj,ToNet(position),ToNet(rotation));
            var seed=new ObjectAuthoritySeed{Id=obj.Id,Owner=owner,Time=session.HostTime,Position=ToNet(position),Rotation=ToNet(rotation)};
            PublishOwnerCommit(obj,new ObjectOwnerCommit{Seed=seed,Requester=Ownership.NoOwner,Accepted=true});
        }
        else
        {
            // Ordered owner commits may already hold the host's final drop pose.
            // Start there; never seed velocity from the moving first-person rig.
            if(authorityFrames.TryGetValue(obj.Id,out var seed)&&ObjectAuthorityMessages.SameOwner(seed.Owner,obj.Owner))
            {position=ToUnity(seed.Position);rotation=ToUnity(seed.Rotation);}
            SetPose(obj,ToNet(position),ToNet(rotation));BeginProxy(obj);
        }
        return true;
    }
    void ClearNativeWearables()
    {
        foreach(var pair in nativeWearables)
        {var body=pair.Key.Go==null?null:Body(pair.Key);if(body!=null)body.isKinematic=pair.Value.Kinematic;}
        nativeWearables.Clear();
    }
}
