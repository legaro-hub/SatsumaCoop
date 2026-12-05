using System;
namespace MSCCoop.Net;

public enum SepticMode : byte { Snapshot, Control, Contact, SaveRequest, SaveAck }
public struct SepticPacket
{
    public SepticMode Mode;
    public uint Epoch, Revision, Sequence, Token;
    public float Waste;
    public float[] Pits, SurfaceY;
    public bool HydraulicOn, SpillOpen, Deployed, PumpRunning, Sucking, HoseAttached, Spilling, Holding, Value;
    public byte SourceActor, Pit, Control;
    public Vec3 Endpoint;
}

// Byte-aligned version 2 payload. A snapshot is one complete tank/five-pit cut;
// five independent native SurfaceY values follow Pits, before all booleans.
// Spilling follows HoseAttached as the seventh strict boolean; it is the actual
// native shower output, distinct from an open valve on an empty tank.
// Contact/control are requests, never authority to mutate native amounts.
// Session/epoch admission and request correlation belong to the owning module.
public static class SepticMessages
{
    public const MessageType Type = (MessageType)134;
    public const byte Version = 2;
    public const int PitCount = 5, HeaderBytes = 6, SnapshotBytes = 75, ControlBytes = 12,
        ContactBytes = 25, SaveBytes = 10;
    public static int PacketBytes(SepticMode mode)
    {
        switch (mode)
        {
            case SepticMode.Snapshot: return SnapshotBytes;
            case SepticMode.Control: return ControlBytes;
            case SepticMode.Contact: return ContactBytes;
            case SepticMode.SaveRequest: case SepticMode.SaveAck: return SaveBytes;
            default: return 0;
        }
    }
    public static bool Valid(SepticPacket p)
    {
        if (p.Epoch == 0) return false;
        switch (p.Mode)
        {
            case SepticMode.Snapshot:
                if (p.Revision == 0 || !Range(p.Waste, -2000, 12000) || p.Pits == null || p.Pits.Length != PitCount || p.SurfaceY == null || p.SurfaceY.Length != PitCount ||
                    p.SourceActor >= Protocol.MaxPlayers && p.SourceActor != Ownership.NoOwner || p.Pit > PitCount || !ValidEndpoint(p.Endpoint)) return false;
                for (int i = 0; i < PitCount; i++) if (!Range(p.Pits[i], -2, 6) || !Range(p.SurfaceY[i], -2, 6)) return false;
                return true;
            case SepticMode.Control: return p.Sequence != 0 && p.Control <= 2;
            case SepticMode.Contact: return p.Sequence != 0 && p.Pit <= PitCount && ValidEndpoint(p.Endpoint);
            case SepticMode.SaveRequest: case SepticMode.SaveAck: return p.Token != 0;
            default: return false;
        }
    }
    public static void Write(BitWriter w, SepticPacket p)
    {
        if (w == null) throw new ArgumentNullException("w");
        if (!Valid(p)) throw new ArgumentException("Invalid septic packet.");
        if (w.Overflow || w.RemainingBits < PacketBytes(p.Mode) * 8) throw new ArgumentException("Insufficient septic packet capacity.");
        w.WriteByte(Version); w.WriteByte((byte)p.Mode); w.WriteUInt(p.Epoch);
        switch (p.Mode)
        {
            case SepticMode.Snapshot:
                w.WriteUInt(p.Revision); w.WriteFloat(p.Waste);
                for (int i = 0; i < PitCount; i++) w.WriteFloat(p.Pits[i]);
                for (int i = 0; i < PitCount; i++) w.WriteFloat(p.SurfaceY[i]);
                WriteBool(w, p.HydraulicOn); WriteBool(w, p.SpillOpen); WriteBool(w, p.Deployed);
                WriteBool(w, p.PumpRunning); WriteBool(w, p.Sucking); WriteBool(w, p.HoseAttached); WriteBool(w, p.Spilling);
                w.WriteByte(p.SourceActor); w.WriteByte(p.Pit); WriteEndpoint(w, p.Endpoint); break;
            case SepticMode.Control:
                w.WriteUInt(p.Sequence); w.WriteByte(p.Control); WriteBool(w, p.Value); break;
            case SepticMode.Contact:
                w.WriteUInt(p.Sequence); WriteBool(w, p.Holding); w.WriteByte(p.Pit); WriteBool(w, p.HoseAttached); WriteEndpoint(w, p.Endpoint); break;
            case SepticMode.SaveRequest: case SepticMode.SaveAck: w.WriteUInt(p.Token); break;
        }
    }
    public static bool TryRead(BitReader r, out SepticPacket packet)
    {
        packet = default(SepticPacket);
        if (r == null) return false;
        if (r.Overflow || r.RemainingBits < HeaderBytes * 8) return Fail(r);
        int bits = r.RemainingBits;
        byte version = r.ReadByte(); var mode = (SepticMode)r.ReadByte();
        int bytes = PacketBytes(mode);
        if (version != Version || bytes == 0 || bits != bytes * 8) return Fail(r);
        var p = new SepticPacket { Mode = mode, Epoch = r.ReadUInt() };
        switch (mode)
        {
            case SepticMode.Snapshot:
                p.Revision = r.ReadUInt(); p.Waste = r.ReadFloat(); p.Pits = new float[PitCount]; p.SurfaceY = new float[PitCount];
                for (int i = 0; i < PitCount; i++) p.Pits[i] = r.ReadFloat();
                for (int i = 0; i < PitCount; i++) p.SurfaceY[i] = r.ReadFloat();
                if (!ReadBool(r, out p.HydraulicOn) || !ReadBool(r, out p.SpillOpen) || !ReadBool(r, out p.Deployed) ||
                    !ReadBool(r, out p.PumpRunning) || !ReadBool(r, out p.Sucking) || !ReadBool(r, out p.HoseAttached) || !ReadBool(r, out p.Spilling)) return Fail(r);
                p.SourceActor = r.ReadByte(); p.Pit = r.ReadByte(); p.Endpoint = ReadEndpoint(r); break;
            case SepticMode.Control:
                p.Sequence = r.ReadUInt(); p.Control = r.ReadByte(); if (!ReadBool(r, out p.Value)) return Fail(r); break;
            case SepticMode.Contact:
                p.Sequence = r.ReadUInt(); if (!ReadBool(r, out p.Holding)) return Fail(r);
                p.Pit = r.ReadByte(); if (!ReadBool(r, out p.HoseAttached)) return Fail(r); p.Endpoint = ReadEndpoint(r); break;
            case SepticMode.SaveRequest: case SepticMode.SaveAck: p.Token = r.ReadUInt(); break;
        }
        if (r.Overflow || r.RemainingBits != 0 || !Valid(p)) return Fail(r);
        packet = p; return true;
    }
    static void WriteBool(BitWriter w, bool value) => w.WriteByte(value ? (byte)1 : (byte)0);
    static bool ReadBool(BitReader r, out bool value)
    { byte raw = r.ReadByte(); value = raw == 1; return !r.Overflow && raw <= 1; }
    static void WriteEndpoint(BitWriter w, Vec3 point) { w.WriteFloat(point.X); w.WriteFloat(point.Y); w.WriteFloat(point.Z); }
    static Vec3 ReadEndpoint(BitReader r) => new Vec3(r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
    static bool ValidEndpoint(Vec3 point) => Range(point.X, -20000, 20000) && Range(point.Y, -20000, 20000) && Range(point.Z, -20000, 20000);
    static bool Range(float value, float min, float max) => !float.IsNaN(value) && !float.IsInfinity(value) && value >= min && value <= max;
    static bool Fail(BitReader r) { r.Invalidate(); return false; }
}
