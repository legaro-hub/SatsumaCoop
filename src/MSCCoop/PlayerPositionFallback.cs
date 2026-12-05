using System;
namespace MSCCoop;

// A bounded radial search used only while capturing a saved on-foot location.
// The production probe keeps all native collision/ground checks unchanged.
static class PlayerPositionFallback
{
    public struct Point { public float X,Y,Z; public Point(float x,float y,float z){X=x;Y=y;Z=z;} }
    public delegate bool Probe(Point candidate,out Point safe);
    const float D2=1.555635f,D3=2.474874f;
    static readonly float[,] offsets={
        {0,0},{2.2f,0},{-2.2f,0},{0,2.2f},{0,-2.2f},{D2,D2},{D2,-D2},{-D2,D2},{-D2,-D2},
        {3.5f,0},{-3.5f,0},{0,3.5f},{0,-3.5f},{D3,D3},{D3,-D3},{-D3,D3},{-D3,-D3}
    };
    static bool Finite(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
    static bool Valid(Point p)=>Finite(p.X)&&Finite(p.Y)&&Finite(p.Z)&&Math.Abs(p.X)<=5000&&Math.Abs(p.Z)<=5000&&p.Y>=-100&&p.Y<=1000;
    public static bool TryFind(Point origin,Probe probe,out Point safe)
    {
        safe=default(Point);if(probe==null||!Valid(origin))return false;
        for(int i=0;i<offsets.GetLength(0);i++)
        {
            var candidate=new Point(origin.X+offsets[i,0],origin.Y,origin.Z+offsets[i,1]);
            Point result;if(Valid(candidate)&&probe(candidate,out result)&&Valid(result)&&result.X==candidate.X&&result.Z==candidate.Z) {safe=result;return true;}
        }
        return false;
    }
}
