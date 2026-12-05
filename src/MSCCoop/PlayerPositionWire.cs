using System;
using MSCCoop.Net;

namespace MSCCoop;

static class PlayerPositionWire
{
    public struct Restore
    {
        public uint Sequence;
        public byte Slot;
        public string World;
        public PlayerLocationStore.Location Location;
    }
    public static void WriteRestore(BitWriter writer, Restore value)
    {
        if (value.Sequence == 0 || value.Slot >= Protocol.MaxPlayers || !PlayerLocationStore.ValidKey(value.World) || !PlayerLocationStore.Valid(value.Location))
            throw new ArgumentException("Недопустимая позиция игрока.");
        writer.WriteUInt(value.Sequence); writer.WriteByte(value.Slot); writer.WriteString(value.World, 64);
        writer.WriteFloat(value.Location.X); writer.WriteFloat(value.Location.Y); writer.WriteFloat(value.Location.Z); writer.WriteFloat(value.Location.Yaw);
    }
    public static bool ReadRestore(BitReader reader, string identity, string world, byte slot, out Restore value)
    {
        value = new Restore { Sequence = reader.ReadUInt(), Slot = reader.ReadByte(), World = reader.ReadString(64),
            Location = new PlayerLocationStore.Location { Identity = identity, X = reader.ReadFloat(), Y = reader.ReadFloat(), Z = reader.ReadFloat(), Yaw = reader.ReadFloat() } };
        bool valid = value.Sequence != 0 && value.Slot == slot && slot < Protocol.MaxPlayers && PlayerLocationStore.ValidKey(world) && value.World == world &&
            PlayerLocationStore.Valid(value.Location) && Tail(reader);
        if (!valid) { reader.Invalidate(); value = default(Restore); } return valid;
    }
    public static void WriteProfile(BitWriter writer, bool ack, bool accepted, string profile)
    {
        if (!PlayerLocationStore.ValidIdentity("lan:" + profile) || !ack && !accepted) throw new ArgumentException("Недопустимый профиль игрока.");
        writer.WriteBool(ack); if (ack) writer.WriteBool(accepted);
        for (int i = 0; i < 32; i += 2) writer.WriteByte(Convert.ToByte(profile.Substring(i, 2), 16));
    }
    public static bool ReadProfile(BitReader reader, out bool ack, out bool accepted, out string profile)
    {
        ack = reader.ReadBool(); accepted = !ack || reader.ReadBool();
        var text = new System.Text.StringBuilder(32);
        for (int i = 0; i < 16; i++) text.Append(reader.ReadByte().ToString("x2")); profile = text.ToString();
        bool valid = PlayerLocationStore.ValidIdentity("lan:" + profile) && Tail(reader);
        if (!valid) { reader.Invalidate(); profile = null; } return valid;
    }
    static bool Tail(BitReader reader) => !reader.Overflow && reader.RemainingBits < 8 && reader.Read(reader.RemainingBits) == 0 && !reader.Overflow;
}
