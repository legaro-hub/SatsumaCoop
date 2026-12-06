namespace MSCCoop.Net;

public static class HelmetWearMessages
{
    public const MessageType StateType = (MessageType)141, IntentType = (MessageType)142;
    public static void WriteState(BitWriter writer, HelmetWearState state)
    {
        writer.WriteUInt(state.Epoch); writer.WriteUInt(state.Revision);
        writer.WriteByte(state.White); writer.WriteByte(state.Blue); writer.WriteByte(state.Red);
    }
    public static bool TryReadState(BitReader reader, out HelmetWearState state)
    {
        state = new HelmetWearState { Epoch = reader.ReadUInt(), Revision = reader.ReadUInt(),
            White = reader.ReadByte(), Blue = reader.ReadByte(), Red = reader.ReadByte() };
        return Tail(reader) && HelmetWearState.Valid(state);
    }
    public static void WriteIntent(BitWriter writer, HelmetWearIntent intent)
    {
        writer.WriteUInt(intent.Epoch); writer.WriteUInt(intent.Sequence); writer.WriteUInt(intent.ActorToken); writer.WriteUInt(intent.ActorLife);
        writer.WriteByte((byte)intent.Helmet); writer.WriteByte((byte)intent.Action);
    }
    public static bool TryReadIntent(BitReader reader, out HelmetWearIntent intent)
    {
        intent = new HelmetWearIntent { Epoch = reader.ReadUInt(), Sequence = reader.ReadUInt(), ActorToken = reader.ReadUInt(), ActorLife = reader.ReadUInt(),
            Helmet = (HelmetId)reader.ReadByte(), Action = (HelmetWearAction)reader.ReadByte() };
        return Tail(reader) && intent.Epoch != 0 && intent.Sequence != 0 && intent.ActorToken != 0 && intent.ActorLife != 0 &&
            HelmetCatalogue.ValidId(intent.Helmet) && (intent.Action == HelmetWearAction.Wear || intent.Action == HelmetWearAction.Remove);
    }
    internal static bool Tail(BitReader reader) => !reader.Overflow && reader.RemainingBits <= 7 && reader.Read(reader.RemainingBits) == 0 && !reader.Overflow;
}
