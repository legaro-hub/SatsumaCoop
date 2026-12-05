using System;
using MSCCoop.Net;
using UnityEngine;
namespace MSCCoop;

// BOAT has a jointed physical hull (GFX) and an independent spring-mounted driver camera.
// Passenger positions use the visible hull; the registered root remains its network/seat identity.
static class BoatPassengerFrame
{
    const float EyesAboveBench=.68f;
    static readonly Vec3 FallbackLeft=new Vec3(-.25f,.72343785f,-1.331818f);
    internal static Transform Resolve(NetObject obj)
    {
        if(obj?.Go==null)return null;
        var root=obj.Go.transform;
        if(obj.Go.name=="BOAT")
        {
            var hull=root.Find("GFX");
            if(hull!=null && hull.GetComponent<Rigidbody>()!=null)return hull;
        }
        return root;
    }
    internal static Vector3 BenchEyesInHull(MeshCollider bench,Transform hull,byte index)
    {
        Vec3[] corners=null;
        if(bench!=null && bench.sharedMesh!=null && hull!=null)
        {
            corners=new Vec3[8];var bounds=bench.sharedMesh.bounds;
            for(int i=0;i<8;i++)
            {
                var local=bounds.center+new Vector3((i&1)==0?-bounds.extents.x:bounds.extents.x,
                    (i&2)==0?-bounds.extents.y:bounds.extents.y,(i&4)==0?-bounds.extents.z:bounds.extents.z);
                var point=hull.InverseTransformPoint(bench.transform.TransformPoint(local));
                corners[i]=new Vec3(point.x,point.y,point.z);
            }
        }
        var eyes=EyesFromBenchCorners(corners,index);
        return new Vector3(eyes.X,eyes.Y,eyes.Z);
    }
    // Managed geometry core, tested against the actual installed mesh bounds and parent rotation.
    // DriverHead, spring displacement and current camera position are deliberately not inputs.
    internal static Vec3 EyesFromBenchCorners(Vec3[] corners,byte index)
    {
        if(index>1)throw new ArgumentOutOfRangeException("index");
        var fallback=FallbackLeft;if(index==1)fallback.X=-fallback.X;
        if(corners==null || corners.Length!=8)return fallback;
        var min=corners[0];var max=min;
        foreach(var p in corners)
        {
            if(!Finite(p.X)||!Finite(p.Y)||!Finite(p.Z))return fallback;
            min=new Vec3(Math.Min(min.X,p.X),Math.Min(min.Y,p.Y),Math.Min(min.Z,p.Z));
            max=new Vec3(Math.Max(max.X,p.X),Math.Max(max.Y,p.Y),Math.Max(max.Z,p.Z));
        }
        return new Vec3((min.X+max.X)*.5f+(index==0?-.25f:.25f),max.Y+EyesAboveBench,(min.Z+max.Z)*.5f);
    }
    static bool Finite(float value)=>!float.IsNaN(value)&&!float.IsInfinity(value);
}
