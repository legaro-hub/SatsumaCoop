using System;
namespace MSCCoop.Net;

public enum VehicleThermalProfile : byte { Satsuma, Gifu, Hayosiko, Ferndale, Ruscko }
public enum VehicleThermalMode : byte { Report, Snapshot, FlushRequest }
public struct VehicleThermalState
{
    public VehicleThermalProfile Profile;
    public float Temperature, CoolantTemperature, Heat, WaterLevel, WaterPressure;
}
public struct VehicleThermalPacket
{
    public VehicleThermalMode Mode;
    public uint Vehicle, Sequence, Barrier;
    public byte Actor;
    public ushort Epoch;
    public VehicleThermalState State;
}
// Raw native units. Profile-specific absent fields are zero, never fabricated.
public static class VehicleThermalMessages
{
    public const int StateBytes=21, PacketBytes=38, FlushBytes=6;
    public static bool ValidState(VehicleThermalState s)
    {
        if((byte)s.Profile>4||!Range(s.Temperature,-1000,10000)||!Range(s.Heat,-1000000000,1000000000)||!Range(s.WaterLevel,-1000,1000)||!Range(s.CoolantTemperature,-1000,10000)||!Range(s.WaterPressure,0,1000000))return false;
        if(s.Profile!=VehicleThermalProfile.Satsuma&&(s.CoolantTemperature!=0||s.WaterPressure!=0))return false;
        return s.Profile!=VehicleThermalProfile.Ruscko||s.WaterLevel==0;
    }
    public static bool Same(VehicleThermalState a,VehicleThermalState b)=>a.Profile==b.Profile&&a.Temperature==b.Temperature&&a.CoolantTemperature==b.CoolantTemperature&&a.Heat==b.Heat&&a.WaterLevel==b.WaterLevel&&a.WaterPressure==b.WaterPressure;
    public static bool Valid(VehicleThermalPacket p)
    {
        if(p.Mode==VehicleThermalMode.FlushRequest)return p.Barrier!=0&&p.Vehicle==0&&p.Sequence==0&&p.Actor==0&&p.Epoch==0&&Same(p.State,default(VehicleThermalState));
        return (p.Mode==VehicleThermalMode.Report||p.Mode==VehicleThermalMode.Snapshot)&&p.Vehicle!=0&&p.Actor<Protocol.MaxPlayers&&p.Sequence!=0&&ValidState(p.State);
    }
    public static void Write(BitWriter w,VehicleThermalPacket p)
    {
        if(!Valid(p))throw new ArgumentException("Invalid vehicle thermal packet.");int bytes=p.Mode==VehicleThermalMode.FlushRequest?FlushBytes:PacketBytes;
        if(w==null)throw new ArgumentNullException("w");if(w.Overflow||w.RemainingBits<bytes*8)throw new ArgumentException("Insufficient thermal packet capacity.");
        w.WriteByte(1);w.WriteByte((byte)p.Mode);
        if(p.Mode==VehicleThermalMode.FlushRequest){w.WriteUInt(p.Barrier);return;}
        w.WriteUInt(p.Vehicle);w.WriteByte(p.Actor);w.WriteUShort(p.Epoch);w.WriteUInt(p.Sequence);w.WriteUInt(p.Barrier);
        w.WriteByte((byte)p.State.Profile);w.WriteFloat(p.State.Temperature);w.WriteFloat(p.State.CoolantTemperature);w.WriteFloat(p.State.Heat);w.WriteFloat(p.State.WaterLevel);w.WriteFloat(p.State.WaterPressure);
    }
    public static bool TryRead(BitReader r,out VehicleThermalPacket packet)
    {
        packet=default(VehicleThermalPacket);if(r==null)return false;if(r.Overflow||r.RemainingBits!=PacketBytes*8&&r.RemainingBits!=FlushBytes*8)return Fail(r);
        byte version=r.ReadByte();var p=new VehicleThermalPacket{Mode=(VehicleThermalMode)r.ReadByte()};
        if(p.Mode==VehicleThermalMode.FlushRequest){if(r.RemainingBits!=32)return Fail(r);p.Barrier=r.ReadUInt();}
        else{if(r.RemainingBits!=(PacketBytes-2)*8)return Fail(r);p.Vehicle=r.ReadUInt();p.Actor=r.ReadByte();p.Epoch=r.ReadUShort();p.Sequence=r.ReadUInt();p.Barrier=r.ReadUInt();p.State=new VehicleThermalState{Profile=(VehicleThermalProfile)r.ReadByte(),Temperature=r.ReadFloat(),CoolantTemperature=r.ReadFloat(),Heat=r.ReadFloat(),WaterLevel=r.ReadFloat(),WaterPressure=r.ReadFloat()};}
        if(version!=1||r.Overflow||r.RemainingBits!=0||!Valid(p))return Fail(r);packet=p;return true;
    }
    static bool Range(float v,float min,float max)=>!float.IsNaN(v)&&!float.IsInfinity(v)&&v>=min&&v<=max;
    static bool Fail(BitReader r){r.Invalidate();return false;}
}
