using System;
namespace MSCCoop.Net;
// The server supplies a tracked pose for the authenticated requester; the packet has no destination.
public static class RecoveryPlacement
{
    public static bool TryOrigin(byte actor, Func<byte,Vec3?> trackedPose, out Vec3 origin)
    {
        origin=default;
        if(actor>=Protocol.MaxPlayers || trackedPose==null)return false;
        var pose=trackedPose(actor);
        if(!pose.HasValue || !Finite(pose.Value.X) || !Finite(pose.Value.Y) || !Finite(pose.Value.Z))return false;
        origin=pose.Value;return true;
    }
    public static Vec3 Candidate(Vec3 origin,float halfWidth,float halfDepth,int ring,int sector)
    {
        if(!Finite(halfWidth)||!Finite(halfDepth)||halfWidth<0||halfDepth<0||ring<0||ring>=3||sector<0||sector>=12)throw new ArgumentOutOfRangeException();
        double angle=sector*Math.PI/6;
        float radius=1.5f+Math.Max(halfWidth,halfDepth)+ring*1.1f;
        return origin+new Vec3((float)Math.Cos(angle)*radius,0,(float)Math.Sin(angle)*radius);
    }
    static bool Finite(float value)=>!float.IsNaN(value)&&!float.IsInfinity(value);
}
