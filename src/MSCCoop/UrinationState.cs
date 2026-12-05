using System;
using MSCCoop.Net;
namespace MSCCoop;
internal struct UrinationState
{
    public byte Mode; public uint Seed; public Vec3 Origin, Velocity, Gravity; public float Emission, Size, Life; public bool Sound;
    static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    internal static bool Finite(Vec3 v) => Finite(v.X) && Finite(v.Y) && Finite(v.Z);
    public bool Valid => Mode == 0 || Mode <= 3 && Seed != 0 && Finite(Origin) && Origin.Magnitude <= 3 && Finite(Velocity) && Velocity.Magnitude <= 20 &&
        Finite(Gravity) && Gravity.Magnitude <= 40 && Finite(Emission) && Emission > 0 && Emission <= 4096 && Finite(Size) && Size >= .001f && Size <= .1f && Finite(Life) && Life >= .05f && Life <= 3;
    public bool Strong => Mode != 0 && Mode != 2 && Emission > 20;
    public static byte NativeMode(string state, bool active, bool emit, float urine, float emission, bool blocked) =>
        blocked || !active || !emit || !Finite(urine) || urine <= 0 || !Finite(emission) || emission <= 0 ? (byte)0 :
        state == "Full power" ? (byte)1 : state == "Pump" ? (byte)2 : state == "State 4" ? (byte)3 : (byte)0;
}
internal static class UrinationWire
{
    public const MessageType Message = (MessageType)125;
    internal struct Packet { public byte Actor; public uint Sequence; public UrinationState Value; }
    public static void Write(BitWriter w, Packet p)
    {
        if (p.Actor >= Protocol.MaxPlayers || p.Sequence == 0 || !p.Value.Valid) throw new ArgumentOutOfRangeException("p");
        w.WriteByte(1); w.WriteByte(p.Actor); w.WriteUInt(p.Sequence); w.WriteByte(p.Value.Mode);
        if (p.Value.Mode == 0) return;
        w.WriteUInt(p.Value.Seed); Vector(w, p.Value.Origin); Vector(w, p.Value.Velocity); Vector(w, p.Value.Gravity);
        w.WriteFloat(p.Value.Emission); w.WriteFloat(p.Value.Size); w.WriteFloat(p.Value.Life); w.WriteBool(p.Value.Sound);
    }
    static void Vector(BitWriter w, Vec3 v) { w.WriteFloat(v.X); w.WriteFloat(v.Y); w.WriteFloat(v.Z); }
    static Vec3 Vector(BitReader r) => new Vec3(r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
    public static bool Read(BitReader r, out Packet p)
    {
        p = new Packet(); byte version = r.ReadByte(); p.Actor = r.ReadByte(); p.Sequence = r.ReadUInt(); p.Value.Mode = r.ReadByte();
        if (p.Value.Mode != 0)
        {
            p.Value.Seed = r.ReadUInt(); p.Value.Origin = Vector(r); p.Value.Velocity = Vector(r); p.Value.Gravity = Vector(r);
            p.Value.Emission = r.ReadFloat(); p.Value.Size = r.ReadFloat(); p.Value.Life = r.ReadFloat(); p.Value.Sound = r.ReadBool();
        }
        return !r.Overflow && version == 1 && p.Actor < Protocol.MaxPlayers && p.Sequence != 0 && p.Value.Valid && r.RemainingBits < 8 && r.Read(r.RemainingBits) == 0 && !r.Overflow;
    }
    internal static bool Accept(byte sender, bool hostRelay, byte actor, uint sequence, uint previous, bool connected, bool aliveOnFoot, UrinationState state) =>
        connected && actor < Protocol.MaxPlayers && (hostRelay || sender == actor) && sequence != 0 && sequence > previous && state.Valid && (state.Mode == 0 || aliveOnFoot);
}
internal static class UrineFlowMath
{
    public static Vec3 Position(Vec3 position, Vec3 velocity, Vec3 acceleration, float seconds) => position + velocity * seconds + acceleration * (.5f * seconds * seconds);
    public static uint Next(ref uint seed) { seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5; if (seed == 0) seed = 0x6d2b79f5; return seed; }
    public static float Random(ref uint seed) => (Next(ref seed) & 0x00ffffff) / 16777216f;
    public static float VisualRate(UrinationState s) => s.Mode == 0 ? 0 : s.Mode == 2 ? Math.Max(1, Math.Min(8, s.Emission * .2f)) : Math.Max(8, Math.Min(45, s.Emission * .05f));

}

