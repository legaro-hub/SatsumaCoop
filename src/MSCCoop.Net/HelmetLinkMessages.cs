namespace MSCCoop.Net;

public struct HelmetLinkSnapshot
{
    public uint Delivery, ActorToken, ActorLife, Ack, SaveBarrier;
    public bool ClosingForSave, Available, ActorDead;
    public HelmetWearReason Reason;
    public HelmetWearState State;
}
public struct HelmetNativeStatus
{
    public uint Epoch, ActorToken, ActorLife, SaveBarrier;
    public bool Available, Idle, CanEquip;
    public HelmetId Worn;
}
public static class HelmetLinkMessages
{
    public const byte Request = 1, Status = 2;
    public static void WriteSnapshot(BitWriter writer, HelmetLinkSnapshot value)
    {
        writer.WriteUInt(value.Delivery); writer.WriteUInt(value.ActorToken); writer.WriteUInt(value.ActorLife); writer.WriteUInt(value.Ack); writer.WriteUInt(value.SaveBarrier);
        writer.WriteBool(value.ClosingForSave); writer.WriteBool(value.Available); writer.WriteBool(value.ActorDead); writer.WriteByte((byte)value.Reason); HelmetWearMessages.WriteState(writer,value.State);
    }
    public static bool ReadSnapshot(BitReader reader,out HelmetLinkSnapshot value)
    {
        value=new HelmetLinkSnapshot{Delivery=reader.ReadUInt(),ActorToken=reader.ReadUInt(),ActorLife=reader.ReadUInt(),Ack=reader.ReadUInt(),SaveBarrier=reader.ReadUInt(),ClosingForSave=reader.ReadBool(),Available=reader.ReadBool(),ActorDead=reader.ReadBool(),Reason=(HelmetWearReason)reader.ReadByte()};
        return value.Delivery!=0 && value.ActorToken!=0 && value.ActorLife!=0 && value.Reason<=HelmetWearReason.OldConnection && (!value.ClosingForSave||value.SaveBarrier!=0) && HelmetWearMessages.TryReadState(reader,out value.State);
    }
    public static void WriteRequest(BitWriter writer,HelmetWearIntent value){writer.WriteByte(Request);HelmetWearMessages.WriteIntent(writer,value);}
    public static void WriteStatus(BitWriter writer,HelmetNativeStatus value)
    {
        writer.WriteByte(Status);writer.WriteUInt(value.Epoch);writer.WriteUInt(value.ActorToken);writer.WriteUInt(value.ActorLife);writer.WriteUInt(value.SaveBarrier);
        writer.WriteBool(value.Available);writer.WriteBool(value.Idle);writer.WriteBool(value.CanEquip);writer.WriteByte((byte)value.Worn);
    }
    public static bool ReadStatus(BitReader reader,out HelmetNativeStatus value)
    {
        value=new HelmetNativeStatus{Epoch=reader.ReadUInt(),ActorToken=reader.ReadUInt(),ActorLife=reader.ReadUInt(),SaveBarrier=reader.ReadUInt(),Available=reader.ReadBool(),Idle=reader.ReadBool(),CanEquip=reader.ReadBool(),Worn=(HelmetId)reader.ReadByte()};
        return HelmetWearMessages.Tail(reader)&&value.Epoch!=0&&value.ActorToken!=0&&value.ActorLife!=0&&value.Worn<=HelmetId.Red&&
            (!value.CanEquip||value.Available)&&(!(value.Idle||value.CanEquip)||value.Worn==HelmetId.None);
    }
}
