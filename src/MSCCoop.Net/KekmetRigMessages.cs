using System;
namespace MSCCoop.Net;

public enum KekmetRigKind : byte { State, Frozen, Grant }
public struct KekmetRigFrame
{
    public ObjectAuthoritySeed Root;
    public BoatRigBody FrontAxle, BrakePoint1, BrakePoint2, DriverHead, DeadBody;
    public float ArmRotation, LoaderRotation, LeverPos;
    public bool ParkingBrake;
    public byte ActiveBodies;
    public BoatRigBody Get(int index) { switch(index) {case 1:return FrontAxle;case 2:return BrakePoint1;case 3:return BrakePoint2;case 4:return DriverHead;case 5:return DeadBody;}return default(BoatRigBody); }
    public void Set(int index, BoatRigBody value) { switch(index) {case 1:FrontAxle=value;break;case 2:BrakePoint1=value;break;case 3:BrakePoint2=value;break;case 4:DriverHead=value;break;case 5:DeadBody=value;break;} }
}
public struct KekmetRigPacket
{
    public KekmetRigKind Kind;
    public uint TransferSequence;
    public KekmetRigFrame Frame;
}
public static class KekmetRigCodec
{
    public const int PacketBytes = 1 + 4 + ObjectAuthorityMessages.SeedBytes + 5 * BoatRigCodec.BodyBytes + 12 + 2;
    public static bool ValidFrame(KekmetRigFrame f)
    {
        if (!Finite(f.LeverPos) || f.LeverPos<0 || f.LeverPos>70 || !ObjectAuthorityMessages.ValidSeed(f.Root) || f.ActiveBodies > 63 || (f.ActiveBodies & 1)==0 || !Finite(f.ArmRotation) || !Finite(f.LoaderRotation) || Math.Abs(f.ArmRotation)>720 || Math.Abs(f.LoaderRotation)>720) return false;
        for(int i=1;i<=5;i++) { var b=f.Get(i);var q=b.Rotation;double norm=(double)q.X*q.X+(double)q.Y*q.Y+(double)q.Z*q.Z+(double)q.W*q.W;
            if(!Vector(b.Position,32)||!Vector(b.Velocity,256)||!Vector(b.AngularVelocity,64)||!Finite(q.X)||!Finite(q.Y)||!Finite(q.Z)||!Finite(q.W)||norm<.98||norm>1.02)return false; }
        return true;
    }
    public static bool Valid(KekmetRigPacket p) => (p.Kind==KekmetRigKind.State&&p.TransferSequence==0||p.Kind==KekmetRigKind.Frozen||p.Kind==KekmetRigKind.Grant)&&ValidFrame(p.Frame);
    public static void Write(BitWriter w,KekmetRigPacket p)
    {
        if(w==null)throw new ArgumentNullException("writer");if(!Valid(p)||w.Overflow||w.RemainingBits<PacketBytes*8)throw new ArgumentException("Invalid KEKMET rig packet or capacity.");
        w.WriteByte((byte)p.Kind);w.WriteUInt(p.TransferSequence);ObjectAuthorityMessages.WriteSeed(w,p.Frame.Root);
        for(int i=1;i<=5;i++){var b=p.Frame.Get(i);WriteVector(w,b.Position);w.WriteFloat(b.Rotation.X);w.WriteFloat(b.Rotation.Y);w.WriteFloat(b.Rotation.Z);w.WriteFloat(b.Rotation.W);WriteVector(w,b.Velocity);WriteVector(w,b.AngularVelocity);}
        w.WriteFloat(p.Frame.ArmRotation);w.WriteFloat(p.Frame.LoaderRotation);w.WriteFloat(p.Frame.LeverPos);w.WriteByte(p.Frame.ParkingBrake?(byte)1:(byte)0);w.WriteByte(p.Frame.ActiveBodies);
    }
    public static bool TryRead(BitReader r,out KekmetRigPacket p)
    {
        p=default(KekmetRigPacket);if(r==null)return false;if(r.Overflow||r.RemainingBits!=PacketBytes*8){r.Invalidate();return false;}
        var decoded=new KekmetRigPacket{Kind=(KekmetRigKind)r.ReadByte(),TransferSequence=r.ReadUInt()};var raw=new byte[ObjectAuthorityMessages.SeedBytes];r.ReadBytes(raw,0,raw.Length);ObjectAuthoritySeed root;
        if(!ObjectAuthorityMessages.TryReadSeed(new BitReader(raw,raw.Length),out root)){r.Invalidate();return false;}decoded.Frame.Root=root;
        for(int i=1;i<=5;i++)decoded.Frame.Set(i,new BoatRigBody{Position=ReadVector(r),Rotation=new Quat(r.ReadFloat(),r.ReadFloat(),r.ReadFloat(),r.ReadFloat()),Velocity=ReadVector(r),AngularVelocity=ReadVector(r)});
        decoded.Frame.ArmRotation=r.ReadFloat();decoded.Frame.LoaderRotation=r.ReadFloat();decoded.Frame.LeverPos=r.ReadFloat();byte brake=r.ReadByte();decoded.Frame.ParkingBrake=brake==1;decoded.Frame.ActiveBodies=r.ReadByte();
        if(r.Overflow||r.RemainingBits!=0||brake>1||!Valid(decoded)){r.Invalidate();return false;}p=decoded;return true;
    }
    static void WriteVector(BitWriter w,Vec3 v){w.WriteFloat(v.X);w.WriteFloat(v.Y);w.WriteFloat(v.Z);}
    static Vec3 ReadVector(BitReader r)=>new(r.ReadFloat(),r.ReadFloat(),r.ReadFloat());
    static bool Finite(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
    static bool Vector(Vec3 v,float bound)=>Finite(v.X)&&Finite(v.Y)&&Finite(v.Z)&&Math.Abs(v.X)<=bound&&Math.Abs(v.Y)<=bound&&Math.Abs(v.Z)<=bound;
}
