using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// One exact native articulated group; driver doors retain their independent
// authority policy. No support joints or replacement forces are introduced.
sealed class KekmetRigSync
{
    const MessageType RigMessage=(MessageType)121;
    static readonly string[] BodyPaths={"", "FrontAxle", "BrakePoint1", "BrakePoint2", "LOD/DriverHeadPivot", "DeadBody"};
    static readonly string[] WriterKeys={"LOD/Simulation/RevLimiter#MotorShake", "Dashboard/ParkingBrake#Use", "Dashboard/ParkingBrake#Brake", "Dashboard/ParkingBrake#Add Joint", "Dashboard/NewHydraulics/FrontHydArm#Use", "Dashboard/NewHydraulics/FrontHydLoader#Use", "LOD/Dashboard/Throttle#Use"};
    sealed class SavedBody { public Rigidbody Body;public bool Kinematic,Gravity;public RigidbodyInterpolation Interpolation; }
    sealed class SavedFsm { public PlayMakerFSM Fsm;public bool Enabled; }
    readonly List<SavedBody> bodies=new List<SavedBody>();
    readonly List<SavedFsm> writers=new List<SavedFsm>();
    readonly List<FsmTransition> parkingTransitions=new List<FsmTransition>();
    readonly List<KeyValuePair<FsmState,FsmStateAction>> parkingMarkers=new List<KeyValuePair<FsmState,FsmStateAction>>();
    bool adoptionSent,parkingObserved,adoptingBrake;OwnerInfo adoptingOwner;
    Session session;
    NetObject root;
    PlayMakerFSM arm,loader,parking,brake,addJoint;
    FsmFloat armRotation,loaderRotation,throttleLever,throttleUseValue,throttleNativeValue;
    FsmBool parkingOn;
    Transform armTarget,loaderTarget,throttleTarget;
    KekmetRigFrame last,frozen,grant;
    bool hasLast,hasFrozen,hasGrant,writer;
    uint frozenToken,grantToken;
    double nextSend;
    public bool Bound=>root!=null;
    public bool RootNativeKinematic=>Bound&&bodies[0].Kinematic;
    public bool WriterReady=>Bound&&writer;
    public NetObject Root=>root;
    public bool Manages(NetObject obj)=>Bound&&obj==root;
    public bool Bind(ObjectRegistry registry,Session session)
    {
        Clear();if(registry==null||session==null)return false;
        NetObject candidate=null;foreach(var obj in registry.Objects)if(obj!=null&&obj.Go!=null&&obj.Go.name=="KEKMET(350-400psi)"&&obj.Go.transform.parent==null){if(candidate!=null)return false;candidate=obj;}
        if(candidate==null)return false;
        var foundBodies=new List<SavedBody>();foreach(var path in BodyPaths){var node=path.Length==0?candidate.Go.transform:candidate.Go.transform.Find(path);var body=node==null?null:node.GetComponent<Rigidbody>();if(body==null)return false;foundBodies.Add(new SavedBody{Body=body,Kinematic=body.isKinematic,Gravity=body.useGravity,Interpolation=body.interpolation});}
        var axle=foundBodies[1].Body.GetComponent<HingeJoint>();if(axle==null||axle.connectedBody!=foundBodies[0].Body)return false;
        for(int i=2;i<=5;i++){var joint=foundBodies[i].Body.GetComponent<Joint>();if(joint==null||joint.connectedBody!=foundBodies[0].Body)return false;}
        var foundWriters=new List<SavedFsm>();foreach(var key in WriterKeys){int split=key.IndexOf('#');var node=candidate.Go.transform.Find(key.Substring(0,split));var fsm=node==null?null:node.gameObject.GetPlayMaker(key.Substring(split+1));if(fsm==null)return false;if(!fsm.Fsm.Initialized)fsm.Fsm.Init(fsm);foundWriters.Add(new SavedFsm{Fsm=fsm,Enabled=fsm.enabled});}
        var a=foundWriters[4].Fsm;var l=foundWriters[5].Fsm;var p=foundWriters[1].Fsm;
        if(a.FsmVariables.FindFsmFloat("ArmRot")==null||l.FsmVariables.FindFsmFloat("ArmRot")==null||p.FsmVariables.FindFsmBool("Brake")==null||p.GetState("On")==null||p.GetState("Off")==null)return false;
        // The native Use.Pivot is the authored lever transform, not the dashboard root.
        // #Throttle remains under its original Starter lifecycle; only its input is mirrored.
        var throttle=foundWriters[6].Fsm;var throttleEngine=throttle.gameObject.GetPlayMaker("Throttle");
        var lever=throttle.FsmVariables.FindFsmFloat("LeverPos");var throttleInput=throttle.FsmVariables.FindFsmFloat("Throttle");
        var engineInput=throttleEngine==null?null:throttleEngine.FsmVariables.FindFsmFloat("Throttle");var pivot=throttle.FsmVariables.FindFsmGameObject("Pivot");
        if(lever==null||throttleInput==null||engineInput==null||pivot==null||pivot.Value==null||pivot.Value.transform!=throttle.transform.Find("Pivot"))return false;
        throttleLever=lever;throttleUseValue=throttleInput;throttleNativeValue=engineInput;throttleTarget=pivot.Value.transform;
        root=candidate;this.session=session;bodies.AddRange(foundBodies);writers.AddRange(foundWriters);arm=a;loader=l;parking=p;brake=foundWriters[2].Fsm;addJoint=foundWriters[3].Fsm;armRotation=arm.FsmVariables.FindFsmFloat("ArmRot");loaderRotation=loader.FsmVariables.FindFsmFloat("ArmRot");parkingOn=parking.FsmVariables.FindFsmBool("Brake");
        armTarget=root.Go.transform.Find("Frontloader/ArmPivot/Arm");loaderTarget=root.Go.transform.Find("Frontloader/ArmPivot/Arm/LoaderPivot/Loader");if(armTarget==null||loaderTarget==null){Clear();return false;}
        foreach(var transition in parking.Fsm.GlobalTransitions)if(transition.EventName=="MSCCOOP_KEKMET_PARK_ON"||transition.EventName=="MSCCOOP_KEKMET_PARK_OFF"){Clear();return false;}
        parking.AddSharedGlobalTransition("MSCCOOP_KEKMET_PARK_ON","On");parking.AddSharedGlobalTransition("MSCCOOP_KEKMET_PARK_OFF","Off");
        foreach(var transition in parking.Fsm.GlobalTransitions)if(transition.EventName=="MSCCOOP_KEKMET_PARK_ON"||transition.EventName=="MSCCOOP_KEKMET_PARK_OFF")parkingTransitions.Add(transition);
        AddParkingMarker("On",true);AddParkingMarker("Off",false);
        last=Capture();if(!KekmetRigCodec.ValidFrame(last)){Clear();return false;}hasLast=true;writer=ObjectAuthorityMessages.EffectiveWriter(root.Owner)==session.LocalSlot;
        if(!writer)Freeze();return true;
    }
    sealed class ParkingMarker(KekmetRigSync owner,bool value):FsmStateAction
    {public override void OnEnter(){if(owner.adoptionSent&&owner.adoptingBrake==value)owner.parkingObserved=true;Finish();}}
    void AddParkingMarker(string name,bool value)
    {var state=parking.GetState(name);var marker=new ParkingMarker(this,value);NativeFsmActionAppend.Append(state,marker);parkingMarkers.Add(new KeyValuePair<FsmState,FsmStateAction>(state,marker));}
    KekmetRigFrame Capture()
    {
        var body=bodies[0].Body;var f=new KekmetRigFrame{Root=new ObjectAuthoritySeed{Id=root.Id,Owner=root.Owner,Time=session.HostTime,Position=Net(body.position),Rotation=Net(body.rotation),Velocity=Net(body.velocity),AngularVelocity=Net(body.angularVelocity)},ArmRotation=armRotation.Value,LoaderRotation=loaderRotation.Value,LeverPos=throttleLever.Value,ParkingBrake=parkingOn.Value};
        var inverse=Quaternion.Inverse(body.rotation);var velocity=body.velocity;for(int i=0;i<bodies.Count;i++){var child=bodies[i].Body;if(child.gameObject.activeSelf)f.ActiveBodies|=(byte)(1<<i);if(i==0)continue;var offset=child.position-body.position;f.Set(i,new BoatRigBody{Position=Net(inverse*offset),Rotation=Net(inverse*child.rotation),Velocity=Net(inverse*(child.velocity-velocity-Vector3.Cross(body.angularVelocity,offset))),AngularVelocity=Net(inverse*(child.angularVelocity-body.angularVelocity))});}return f;
    }
    public ObjectAuthoritySeed BeforeFreeze(NetObject obj)
    {
        if(!Manages(obj))return default(ObjectAuthoritySeed);
        if(writer){var frame=Capture();if(KekmetRigCodec.ValidFrame(frame)){last=frame;hasLast=true;}}
        if(hasLast&&ObjectAuthorityMessages.SameOwner(last.Root.Owner,root.Owner)){frozen=last;frozenToken=0;hasFrozen=true;}
        writer=false;adoptionSent=parkingObserved=false;Freeze();return hasFrozen&&ObjectAuthorityMessages.SameOwner(frozen.Root.Owner,root.Owner)?frozen.Root:default(ObjectAuthoritySeed);
    }
    void Freeze()
    {
        foreach(var item in writers)if(item.Fsm!=null&&(!adoptionSent||item.Fsm!=parking&&item.Fsm!=brake&&item.Fsm!=addJoint))item.Fsm.enabled=false;
        foreach(var item in bodies)if(item.Body!=null){item.Body.isKinematic=true;item.Body.interpolation=RigidbodyInterpolation.None;item.Body.velocity=Vector3.zero;item.Body.angularVelocity=Vector3.zero;}
        if(!adoptionSent)RemoveParkingAnchors();
    }
    void RemoveParkingAnchors()
    {
        if(bodies.Count!=6)return;
        for(int i=2;i<=3;i++)foreach(var joint in bodies[i].Body.GetComponents<SpringJoint>())if(joint.connectedBody==null){joint.spring=0;joint.damper=0;UnityEngine.Object.Destroy(joint);}
    }
    public bool SendBeforeAck(NetObject obj,Connection to,uint transferToken)
    {
        if(!Manages(obj))return false;if(writer)BeforeFreeze(obj);
        if(!hasFrozen||!ObjectAuthorityMessages.SameOwner(frozen.Root.Owner,root.Owner))return false;
        frozenToken=transferToken;
        if(to!=null){KekmetRigCodec.Write(session.BeginMessage(RigMessage),new KekmetRigPacket{Kind=KekmetRigKind.Frozen,TransferSequence=transferToken,Frame=frozen});return session.Send(to,Channel.Control);}return session.IsHost;
    }
    public bool HasFrozen(NetObject obj,uint token,OwnerInfo owner)=>Manages(obj)&&hasFrozen&&frozenToken==token&&ObjectAuthorityMessages.SameOwner(frozen.Root.Owner,owner);
    public bool MatchesFrozenSeed(NetObject obj,uint token,ObjectAuthoritySeed seed)=>HasFrozen(obj,token,seed.Owner)&&SameSeed(frozen.Root,seed);
    public bool Reepoch(NetObject obj,OwnerInfo oldOwner,OwnerInfo newOwner,uint transferToken)
    {
        if(!Manages(obj)||!session.IsHost||!ObjectAuthorityMessages.ValidOwner(newOwner))return false;
        if(!hasGrant||!ObjectAuthorityMessages.SameOwner(grant.Root.Owner,newOwner))
        {
            if(!HasFrozen(obj,transferToken,oldOwner))return false;grant=frozen;grant.Root.Owner=newOwner;hasGrant=true;
        }
        grantToken=transferToken;KekmetRigCodec.Write(session.BeginMessage(RigMessage),new KekmetRigPacket{Kind=KekmetRigKind.Grant,TransferSequence=transferToken,Frame=grant});session.Broadcast(Channel.Control);return true;
    }
    public bool ResumeSameEpoch(NetObject obj,OwnerInfo owner,uint token)
    {
        if(!Manages(obj)||!session.IsHost||!HasFrozen(obj,token,owner)||hasGrant&&ObjectAuthorityMessages.SameOwner(grant.Root.Owner,owner)&&frozen.Root.Time<grant.Root.Time)return false;
        grant=frozen;hasGrant=true;grantToken=token;adoptionSent=parkingObserved=false;
        KekmetRigCodec.Write(session.BeginMessage(RigMessage),new KekmetRigPacket{Kind=KekmetRigKind.Grant,TransferSequence=token,Frame=grant});session.Broadcast(Channel.Control);return true;
    }
    public bool SendCanonicalGrant(NetObject obj,Connection to,OwnerInfo owner,bool required)
    {
        if(!Manages(obj)||session==null||!session.IsHost||to==null||!to.Established)return false;
        if(!hasGrant||!ObjectAuthorityMessages.SameOwner(grant.Root.Owner,owner))return !required;
        KekmetRigCodec.Write(session.BeginMessage(RigMessage),new KekmetRigPacket{Kind=KekmetRigKind.Grant,TransferSequence=grantToken,Frame=grant});
        return session.Send(to,Channel.Control);
    }
    public bool CanCommitWriter(NetObject obj,OwnerInfo owner)=>Manages(obj)&&hasGrant&&(adoptionSent||ParkingAnchorsGone())&&KekmetRigCodec.ValidFrame(grant)&&ObjectAuthorityMessages.SameOwner(grant.Root.Owner,owner)&&ObjectAuthorityMessages.EffectiveWriter(owner)==session.LocalSlot;
    bool ParkingAnchorsGone(){for(int i=2;i<=3;i++)foreach(var joint in bodies[i].Body.GetComponents<SpringJoint>())if(joint!=null&&joint.connectedBody==null)return false;return true;}
    public bool CommitWriter(NetObject obj,ObjectAuthoritySeed seed)
    {
        if(!CanCommitWriter(obj,seed.Owner)||!SameSeed(grant.Root,seed))return false;
        if(!adoptionSent||!ObjectAuthorityMessages.SameOwner(adoptingOwner,seed.Owner))
        {
            adoptionSent=false;Freeze();Install(grant,seed,true);adoptingOwner=seed.Owner;adoptingBrake=grant.ParkingBrake;parkingObserved=false;adoptionSent=true;
            parking.enabled=true;brake.enabled=true;addJoint.enabled=false;
            parking.SendEvent(adoptingBrake?"MSCCOOP_KEKMET_PARK_ON":"MSCCOOP_KEKMET_PARK_OFF");
        }
        if(!parkingObserved||parkingOn.Value!=adoptingBrake||brake.ActiveStateName!=(adoptingBrake?"Brake ON":"Brake OFF")){Freeze();return false;}
        foreach(var item in writers)if(item.Fsm!=parking&&item.Fsm!=addJoint)item.Fsm.enabled=item.Enabled;
        writer=true;last=grant;hasLast=true;adoptionSent=parkingObserved=false;
        // Every body pose and velocity was restored with all six frozen. Generic
        // ObjectSync restores the root immediately after this call in the same Fixed.
        for(int i=1;i<bodies.Count;i++){var item=bodies[i];item.Body.useGravity=item.Gravity;item.Body.interpolation=item.Interpolation;item.Body.isKinematic=item.Kinematic;}
        RestoreVelocities(grant,seed);nextSend=0;return true;
    }
    void RestoreVelocities(KekmetRigFrame frame,ObjectAuthoritySeed seed)
    {
        var rotation=Unity(seed.Rotation);var velocity=Unity(seed.Velocity);var angular=Unity(seed.AngularVelocity);
        for(int i=1;i<bodies.Count;i++){var b=frame.Get(i);var child=bodies[i].Body;var offset=rotation*Unity(b.Position);child.velocity=velocity+Vector3.Cross(angular,offset)+rotation*Unity(b.Velocity);child.angularVelocity=angular+rotation*Unity(b.AngularVelocity);}
    }
    void Install(KekmetRigFrame frame,ObjectAuthoritySeed seed,bool nativeWriter)
    {
        var position=Unity(seed.Position);var rotation=Unity(seed.Rotation);var velocity=Unity(seed.Velocity);var angular=Unity(seed.AngularVelocity);var rootBody=bodies[0].Body;
        rootBody.position=position;rootBody.rotation=rotation;
        for(int i=1;i<bodies.Count;i++){var child=bodies[i].Body;var b=frame.Get(i);var offset=rotation*Unity(b.Position);child.position=position+offset;child.rotation=rotation*Unity(b.Rotation);child.gameObject.SetActive((frame.ActiveBodies&(1<<i))!=0);}
        ApplyThrottle(frame.LeverPos);armRotation.Value=frame.ArmRotation;loaderRotation.Value=frame.LoaderRotation;armTarget.localEulerAngles=new Vector3(0,frame.ArmRotation,0);loaderTarget.localEulerAngles=new Vector3(0,frame.LoaderRotation,0);if(!nativeWriter)parkingOn.Value=frame.ParkingBrake;
        rootBody.velocity=velocity;rootBody.angularVelocity=angular;
        for(int i=1;i<bodies.Count;i++){var b=frame.Get(i);var child=bodies[i].Body;var offset=rotation*Unity(b.Position);child.velocity=velocity+Vector3.Cross(angular,offset)+rotation*Unity(b.Velocity);child.angularVelocity=angular+rotation*Unity(b.AngularVelocity);}
    }
    void ApplyThrottle(float lever)
    {
        var value=lever/150f;throttleLever.Value=lever;throttleUseValue.Value=value;throttleNativeValue.Value=value;
        var rotation=throttleTarget.localEulerAngles;rotation.x=lever;throttleTarget.localEulerAngles=rotation;
    }
    public bool OnMessage(Connection from,MessageType type,BitReader reader)
    {
        if(type!=RigMessage)return false;if(!Bound||from==null)return true;KekmetRigPacket packet;if(!KekmetRigCodec.TryRead(reader,out packet)||packet.Frame.Root.Id!=root.Id)return true;
        var info=packet.Frame.Root.Owner;
        if(packet.Kind==KekmetRigKind.Grant)
        {
            if(from.Slot!=0||session.IsHost||info.Seq!=root.Owner.Seq&&!Seq.IsNewer(info.Seq,root.Owner.Seq))return true;
            if(hasGrant&&ObjectAuthorityMessages.SameOwner(grant.Root.Owner,info)&&packet.Frame.Root.Time<grant.Root.Time)return true;
            if(!hasGrant||!SameSeed(grant.Root,packet.Frame.Root))adoptionSent=parkingObserved=false;grant=packet.Frame;hasGrant=true;return true;
        }
        if(!ObjectAuthorityMessages.SameOwner(info,root.Owner))return true;
        bool authentic=session.IsHost?from.Slot==ObjectAuthorityMessages.EffectiveWriter(info):from.Slot==0;
        if(!authentic)return true;
        if(packet.Kind==KekmetRigKind.Frozen)
        {
            if(!session.IsHost)return true;frozen=packet.Frame;frozenToken=packet.TransferSequence;hasFrozen=true;return true;
        }
        if(hasLast&&ObjectAuthorityMessages.SameOwner(last.Root.Owner,info)&&packet.Frame.Root.Time<last.Root.Time)return true;
        last=packet.Frame;hasLast=true;
        if(session.IsHost){KekmetRigCodec.Write(session.BeginMessage(RigMessage),packet);session.Broadcast(Channel.State,from);}return true;
    }
    public void Update()
    {
        if(!Bound||!writer||ObjectAuthorityMessages.EffectiveWriter(root.Owner)!=session.LocalSlot||session.Now<nextSend)return;
        var frame=Capture();if(!KekmetRigCodec.ValidFrame(frame))return;last=frame;hasLast=true;nextSend=session.Now+.05;
        KekmetRigCodec.Write(session.BeginMessage(RigMessage),new KekmetRigPacket{Kind=KekmetRigKind.State,Frame=frame});if(session.IsHost)session.Broadcast(Channel.State);else if(session.HostConnection!=null)session.Send(session.HostConnection,Channel.State);
    }
    public void FixedUpdate(){ReplicaFollowRoot();}
    public void ReplicaFollowRoot()
    {
        if(!Bound||writer)return;Freeze();if(!hasLast||!ObjectAuthorityMessages.SameOwner(last.Root.Owner,root.Owner))return;
        var p=bodies[0].Body.position;var q=bodies[0].Body.rotation;
        for(int i=1;i<bodies.Count;i++){var value=last.Get(i);var body=bodies[i].Body;body.position=p+q*Unity(value.Position);body.rotation=q*Unity(value.Rotation);body.gameObject.SetActive((last.ActiveBodies&(1<<i))!=0);}
        ApplyThrottle(last.LeverPos);armRotation.Value=last.ArmRotation;loaderRotation.Value=last.LoaderRotation;armTarget.localEulerAngles=new Vector3(0,last.ArmRotation,0);loaderTarget.localEulerAngles=new Vector3(0,last.LoaderRotation,0);parkingOn.Value=last.ParkingBrake;
    }
    public void Clear()
    {
        foreach(var marker in parkingMarkers)NativeFsmActionAppend.Remove(marker.Key,marker.Value);parkingMarkers.Clear();adoptionSent=parkingObserved=false;
        if(parking!=null&&parkingTransitions.Count>0){var keep=new List<FsmTransition>();foreach(var transition in parking.Fsm.GlobalTransitions)if(!parkingTransitions.Contains(transition))keep.Add(transition);parking.Fsm.GlobalTransitions=keep.ToArray();}parkingTransitions.Clear();
        foreach(var item in writers)if(item.Fsm!=null)item.Fsm.enabled=item.Enabled;
        foreach(var item in bodies)if(item.Body!=null){item.Body.useGravity=item.Gravity;item.Body.interpolation=item.Interpolation;item.Body.isKinematic=item.Kinematic;}
        bodies.Clear();writers.Clear();root=null;session=null;arm=loader=parking=brake=addJoint=null;armRotation=loaderRotation=throttleLever=throttleUseValue=throttleNativeValue=null;parkingOn=null;armTarget=loaderTarget=throttleTarget=null;hasLast=hasFrozen=hasGrant=writer=false;frozenToken=grantToken=0;nextSend=0;
    }
    static bool SameSeed(ObjectAuthoritySeed a,ObjectAuthoritySeed b)=>a.Id==b.Id&&ObjectAuthorityMessages.SameOwner(a.Owner,b.Owner)&&a.Time==b.Time&&Same(a.Position,b.Position)&&Same(a.Rotation,b.Rotation)&&Same(a.Velocity,b.Velocity)&&Same(a.AngularVelocity,b.AngularVelocity);
    static bool Same(Vec3 a,Vec3 b)=>a.X==b.X&&a.Y==b.Y&&a.Z==b.Z;
    static bool Same(Quat a,Quat b)=>a.X==b.X&&a.Y==b.Y&&a.Z==b.Z&&a.W==b.W;
    static Vec3 Net(Vector3 v)=>new(v.x,v.y,v.z);
    static Quat Net(Quaternion q)=>new(q.x,q.y,q.z,q.w);
    static Vector3 Unity(Vec3 v)=>new(v.X,v.Y,v.Z);
    static Quaternion Unity(Quat q)=>new(q.X,q.Y,q.Z,q.W);
}
