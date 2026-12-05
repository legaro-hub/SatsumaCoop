using System;
using MSCCoop.Net;
namespace MSCCoop;

// Geometric two-bone target, independent of Unity. The runtime applies these
// points by bone rotations, preserving measured upper/lower limb lengths.
static class VehiclePoseLimbMath
{
    public static bool Solve(Vec3 start,Vec3 middle,Vec3 end,Vec3 target,Vec3 hint,out Vec3 joint,out Vec3 reached)
    {
        joint=middle;reached=end;
        if(!Finite(start)||!Finite(middle)||!Finite(end)||!Finite(target)||!Finite(hint))return false;
        float a=(middle-start).Magnitude,b=(end-middle).Magnitude,d=(target-start).Magnitude;
        if(!Finite(a)||!Finite(b)||!Finite(d)||a<.001f||b<.001f||d<.0001f)return false;
        var direction=(target-start)*(1/d);float reach=Math.Max(Math.Abs(a-b)+.0001f,Math.Min(a+b-.0001f,d));
        float along=(a*a-b*b+reach*reach)/(2*reach),side=(float)Math.Sqrt(Math.Max(0,a*a-along*along));
        var bend=hint-direction*Dot(hint,direction);
        if(bend.Magnitude<.001f)bend=Cross(direction,new Vec3(1,0,0));
        if(bend.Magnitude<.001f)bend=Cross(direction,new Vec3(0,1,0));
        if(bend.Magnitude<.0001f)return false;
        joint=start+direction*along+bend*(side/bend.Magnitude);reached=start+direction*reach;
        return Finite(joint)&&Finite(reached);
    }
    static float Dot(Vec3 a,Vec3 b)=>a.X*b.X+a.Y*b.Y+a.Z*b.Z;
    static Vec3 Cross(Vec3 a,Vec3 b)=>new Vec3(a.Y*b.Z-a.Z*b.Y,a.Z*b.X-a.X*b.Z,a.X*b.Y-a.Y*b.X);
    static bool Finite(Vec3 v)=>Finite(v.X)&&Finite(v.Y)&&Finite(v.Z);
    static bool Finite(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
}
