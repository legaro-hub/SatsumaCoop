using System;
using System.Collections.Generic;
using UnityEngine;
namespace MSCCoop;

// Read-only visual contacts. Never reparents a player or changes native cameras,
// seats, controllers, colliders, engine state or Rigidbody physics.
sealed class VehicleAvatarPose
{
    public struct Targets
    {
        public Vector3 Hips, LeftFoot, RightFoot, LeftHand, RightHand, Up, Forward, Right;
        public Vector3 WristAxis;
        public float Throttle;
        public bool Driver, Moped;
    }
    public readonly NetObject Vehicle;
    public readonly Transform Frame;
    readonly Transform driverHead, steering, throttleGrip, crank;
    Collider[] seatSurfaces; readonly Collider[] floorSurfaces;
    readonly Transform[] seatPivots, mountedSeatParts;
    public int SeatSurfaceRefreshes { get; private set; }
    readonly MeshFilter mopedSeat, steeringMesh;
    readonly bool moped, boat, tractor, combine, bus;
    public string Name => Vehicle.Go == null ? "missing" : Vehicle.Go.name;
    public bool IsMoped => moped;
    public bool IsBus => bus;
    public VehicleAvatarPose(NetObject vehicle)
    {
        Vehicle=vehicle;Frame=BoatPassengerFrame.Resolve(vehicle);
        var root=vehicle.Go.transform;var name=vehicle.Go.name;
        moped=IsMopedName(name);boat=name=="BOAT";tractor=name=="KEKMET(350-400psi)";
        combine=name=="COMBINE(350-400psi)";bus=name=="BUS";
        foreach(var t in root.GetComponentsInChildren<Transform>(true))
            if(t.name=="DriverHeadPivot"){driverHead=t;break;}
        var seats=new List<Collider>();var floors=new List<Collider>();
        foreach(var collider in root.GetComponentsInChildren<Collider>(true))
        {
            if(collider.isTrigger)continue;
            string p=Relative(root,collider.transform).ToLowerInvariant();
            if(p.Contains("seat")&&!p.Contains("seatbelt")||boat&&(p.EndsWith("boat_coll_006")||p.EndsWith("boat_coll_004")))seats.Add(collider);
            if(p.Contains("floor")||p.Contains("collider_bottom")||boat&&p.EndsWith("boat_coll_001")||
                tractor&&p.StartsWith("colliders/")||combine&&p.StartsWith("colliders/"))floors.Add(collider);
        }
        seatSurfaces=seats.ToArray();floorSurfaces=floors.ToArray();
        if(name=="SATSUMA(557kg, 248)")
        {
            seatPivots=new[] { root.Find("Interior/pivot_seat_driver"), root.Find("Interior/pivot_seat_passenger"),
                root.Find("Interior/pivot_seat_passenger_bucket"), root.Find("Interior/pivot_seat_rear") };
            mountedSeatParts=new Transform[seatPivots.Length];
            for(int i=0;i<seatPivots.Length;i++)mountedSeatParts[i]=MountedSeat(seatPivots[i]);
        }
        if(moped)
        {
            mopedSeat=root.Find("MESH/seat")?.GetComponent<MeshFilter>();
            throttleGrip=root.Find("LOD/Suspension/Steering/SteeringPivot/Throttle");
            crank=root.Find("LOD/Crank");
        }
        string wheel=tractor?"LOD/Dashboard/Steering/TractorSteeringPivot":combine?"LOD/Dashboard/Steering/CombineSteeringPivot":
            name=="HAYOSIKO(1500kg, 250)"?"LOD/Dashboard/Steering/VanSteeringPivot":
            name=="GIFU(750/450psi)"?"LOD/Dashboard/Steering/TruckSteeringPivot":
            name=="FERNDALE(1630kg)"?"LOD/Dashboard/Steering/MuscleSteeringPivot":
            name=="RCO_RUSCKO12(270)"?"LOD/Dashboard/Steering/RusckoSteeringPivot":
            name=="SATSUMA(557kg, 248)"?"Dashboard/Steering/CarSteeringPivot":null;
        steering=wheel==null?null:root.Find(wheel);
        if(steering!=null)foreach(var mesh in steering.GetComponentsInChildren<MeshFilter>(true))
            if(mesh.sharedMesh!=null&&!Relative(steering,mesh.transform).Contains("Bolt")){steeringMesh=mesh;break;}
    }
    internal static bool DriverSide(float driverX,float eyeX)=>Math.Abs(driverX)<.1f||driverX*eyeX>0;
    public static bool IsMopedName(string name) => name=="JONNEZ ES(Clone)"||name=="JONNEZ ES COOP 2"||name=="JONNEZ ES COOP 3";
    public static bool Supported(string name) => IsMopedName(name)||name=="SATSUMA(557kg, 248)"||
        name=="HAYOSIKO(1500kg, 250)"||name=="GIFU(750/450psi)"||name=="FERNDALE(1630kg)"||
        name=="RCO_RUSCKO12(270)"||name=="BOAT"||name=="KEKMET(350-400psi)"||name=="COMBINE(350-400psi)"||name=="BUS";
    static string Relative(Transform root,Transform t)
    { string p=t.name;while(t.parent!=null&&t.parent!=root){t=t.parent;p=t.name+"/"+p;}return p; }
    static Transform MountedSeat(Transform pivot) => pivot!=null&&pivot.childCount!=0?pivot.GetChild(0):null;
    void RefreshSeatSurfaces()
    {
        if(seatPivots==null||Vehicle.Go==null)return;
        bool changed=false;
        for(int i=0;i<seatPivots.Length;i++)
        {
            var part=MountedSeat(seatPivots[i]);if(ReferenceEquals(part,mountedSeatParts[i]))continue;
            mountedSeatParts[i]=part;changed=true;
        }
        if(!changed)return;
        var seats=new List<Collider>();var root=Vehicle.Go.transform;
        foreach(var collider in root.GetComponentsInChildren<Collider>(true))
        {
            if(collider.isTrigger)continue;string p=Relative(root,collider.transform).ToLowerInvariant();
            if(p.Contains("seat")&&!p.Contains("seatbelt"))seats.Add(collider);
        }
        seatSurfaces=seats.ToArray();SeatSurfaceRefreshes++;
    }
    public bool Evaluate(Vector3 eyes,Quaternion body,out Targets targets)
    {
        targets=default(Targets);
        if(Vehicle.Go==null||Frame==null)return false;
        RefreshSeatSurfaces();
        var up=Frame.up;var forward=body*Vector3.forward;forward-=up*Vector3.Dot(forward,up);
        if(forward.sqrMagnitude<.01f)forward=Frame.forward;forward.Normalize();var right=Vector3.Cross(up,forward).normalized;
        bool driver=moped||tractor||combine||!bus&&driverHead!=null&&Vector3.Distance(eyes,driverHead.position)<.46f&&
            (boat||DriverSide(Frame.InverseTransformPoint(driverHead.position).x,Frame.InverseTransformPoint(eyes).x));
        targets.Up=up;targets.Forward=forward;targets.Right=right;targets.Driver=driver;targets.Moped=moped;
        Vector3 hip=eyes-up*.62f+forward*.07f;
        if(moped&&mopedSeat!=null&&mopedSeat.sharedMesh!=null)
        {
            var bounds=MeshBoundsInFrame(mopedSeat,Frame);
            var local=Frame.InverseTransformPoint(eyes);local.x=bounds.center.x;
            local.y=bounds.max.y+.12f;local.z=Mathf.Clamp(local.z-.12f,bounds.min.z+.09f,bounds.max.z-.06f);
            hip=Frame.TransformPoint(local);
        }
        else if(Surface(seatSurfaces,eyes-forward*.09f,up,eyes-up*.25f,out var cushion))hip=cushion+up*.15f;
        targets.Hips=hip;
        if(moped&&crank!=null)
        {
            // The installed Jonnez has a native crank, not car pedals. The
            // right contact follows that part; the left uses its mirrored rest.
            var local=Frame.InverseTransformPoint(crank.position);local.x=Mathf.Max(.17f,Mathf.Abs(local.x)+.05f);
            local.y+=.13f;local.z-=.035f;targets.RightFoot=Frame.TransformPoint(local);local.x=-local.x;targets.LeftFoot=Frame.TransformPoint(local);
        }
        else
        {
            var front=hip+forward*(boat ? .35f : .47f);float width=boat ? .16f : .15f;
            targets.LeftFoot=Floor(front-right*width,hip,up);targets.RightFoot=Floor(front+right*width,hip,up);
            if(driver&&!boat)
            {
                var root=Vehicle.Go.transform;
                string left=tractor?"LOD/Dashboard/Clutch/Pivot/tractor_pedal_clutch":combine?"LOD/Dashboard/Clutch/Pivot/clutch":null;
                string r=tractor?"LOD/Dashboard/ThrottleFoot/Pivot/tractor_pedal_speed":combine?"LOD/Dashboard/Brake/Pivot/brake":null;
                var pedal=left==null?null:root.Find(left);if(pedal!=null)targets.LeftFoot=MeshCentre(pedal)+up*.09f-forward*.10f;
                pedal=r==null?null:root.Find(r);if(pedal!=null)targets.RightFoot=MeshCentre(pedal)+up*.09f-forward*.10f;
            }
        }
        targets.LeftHand=hip+up*.18f+forward*.25f-right*.20f;
        targets.RightHand=hip+up*.18f+forward*.25f+right*.20f;
        if(moped&&throttleGrip!=null)
        {
            targets.RightHand=throttleGrip.position;
            var bar=throttleGrip.parent;var local=bar.InverseTransformPoint(throttleGrip.position);local.x=-local.x;
            targets.LeftHand=bar.TransformPoint(local);
            // Native Throttle#Angle sets its Pivot X to -100*throttleInput.
            targets.WristAxis=throttleGrip.right;
            var v=Vehicle.Vehicle;
            float throttle=v==null?0:Vehicle.Proxy?v.Throttle:v.Drivetrain==null?v.Throttle:v.Drivetrain.throttle;
            targets.Throttle=Finite(throttle)?Mathf.Clamp01(throttle):0;
        }
        else if(driver&&steering!=null)
        {
            var centre=steeringMesh==null?steering.position:steeringMesh.transform.TransformPoint(steeringMesh.sharedMesh.bounds.center);
            float radius=.18f;if(steeringMesh!=null)radius=Mathf.Clamp(MeshBoundsInFrame(steeringMesh,Frame).extents.x,.14f,.25f);
            targets.LeftHand=centre-right*(radius*.85f)+up*.025f;
            targets.RightHand=centre+right*(radius*.85f)+up*.025f;
        }
        else if(driver&&boat)
        {
            var tiller=Vehicle.Go.transform.Find("GFX/Motor/Pivot/Steering/Handle")??Vehicle.Go.transform.Find("GFX/Motor/Pivot");
            if(tiller!=null)targets.RightHand=tiller.position+up*.12f;
        }
        return true;
    }
    Vector3 Floor(Vector3 position,Vector3 hip,Vector3 up)
    { return Surface(floorSurfaces,position+up*.6f,up,hip-up*.20f,out var floor)?floor+up*.08f:position-up*.44f; }
    static bool Surface(Collider[] colliders,Vector3 origin,Vector3 up,Vector3 highest,out Vector3 surface)
    {
        surface=Vector3.zero;float best=float.PositiveInfinity;
        foreach(var collider in colliders)
        {
            if(collider==null||!collider.enabled||!collider.gameObject.activeInHierarchy||
                !collider.Raycast(new Ray(origin,-up),out var hit,2f)||Vector3.Dot(hit.point-highest,up)>0)continue;
            if(hit.distance<best){best=hit.distance;surface=hit.point;}
        }
        return !float.IsPositiveInfinity(best);
    }
    static Vector3 MeshCentre(Transform part)
    { var mesh=part.GetComponent<MeshFilter>();return mesh?.sharedMesh==null?part.position:part.TransformPoint(mesh.sharedMesh.bounds.center); }
    static Bounds MeshBoundsInFrame(MeshFilter mesh,Transform frame)
    {
        var b=mesh.sharedMesh.bounds;var result=new Bounds(frame.InverseTransformPoint(mesh.transform.TransformPoint(b.center)),Vector3.zero);
        for(int i=0;i<8;i++)result.Encapsulate(frame.InverseTransformPoint(mesh.transform.TransformPoint(b.center+new Vector3(
            (i&1)==0?-b.extents.x:b.extents.x,(i&2)==0?-b.extents.y:b.extents.y,(i&4)==0?-b.extents.z:b.extents.z))));
        return result;
    }
    internal static float KickLift(float elapsed)
    {
        if(!Finite(elapsed)||elapsed<0||elapsed>=.5f)return 0;
        float phase=elapsed/.5f;return phase<.3f?phase/.3f*.23f:phase<.72f?.23f-(phase-.3f)/.42f*.35f:-.12f+(phase-.72f)/.28f*.12f;
    }
    static bool Finite(float value)=>!float.IsNaN(value)&&!float.IsInfinity(value);
}
