using System;

namespace MSCCoop.Net;

public enum FireworkPhase : byte { Idle, Fuse, Flight, Burst, Spent, Cancelled }
public enum FireworkMessageKind : byte { Hello, Ignite, Phase, Reject }
public struct FireworkMessage
{
    public FireworkMessageKind Kind;
    public uint Epoch, Sequence, Id, Revision, TimeMs;
    public FireworkPhase Phase;
    public Vec3 Position;
}

// One bounded control packet. No names, prefab references, target fire IDs or actor claims.
public static class FireworksMessages
{
    public const int Bytes = 34, MaxRockets = 4096;
    public static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    public static bool ValidPosition(Vec3 p) => Finite(p.X) && Finite(p.Y) && Finite(p.Z) &&
        Math.Abs(p.X) <= 8192 && Math.Abs(p.Z) <= 8192 && Math.Abs(p.Y) <= 1024;
    static bool Zero(Vec3 p) => p.X == 0 && p.Y == 0 && p.Z == 0;
    public static bool Valid(FireworkMessage m)
    {
        if (m.Epoch == 0 || !ValidPosition(m.Position)) return false;
        if (m.Kind == FireworkMessageKind.Hello)
            return m.Id == 0 && m.Sequence == 0 && m.Revision == 0 && m.TimeMs == 0 && m.Phase == FireworkPhase.Idle && Zero(m.Position);
        if (m.Kind == FireworkMessageKind.Ignite || m.Kind == FireworkMessageKind.Reject)
            return m.Id != 0 && m.Sequence != 0 && m.Revision == 0 && m.TimeMs == 0 && m.Phase == FireworkPhase.Idle && Zero(m.Position);
        return m.Kind == FireworkMessageKind.Phase && m.Id != 0 && m.Sequence == 0 &&
            m.Revision != 0 && m.Phase >= FireworkPhase.Fuse && m.Phase <= FireworkPhase.Cancelled;
    }
    public static void Write(BitWriter w, FireworkMessage m)
    {
        if (!Valid(m)) throw new ArgumentException("Invalid firework control packet.", "m");
        w.WriteByte((byte)m.Kind); w.WriteUInt(m.Epoch); w.WriteUInt(m.Sequence); w.WriteUInt(m.Id);
        w.WriteUInt(m.Revision); w.WriteByte((byte)m.Phase); w.WriteUInt(m.TimeMs);
        w.WriteFloat(m.Position.X); w.WriteFloat(m.Position.Y); w.WriteFloat(m.Position.Z);
    }
    public static bool TryRead(BitReader r, out FireworkMessage m)
    {
        m = new FireworkMessage { Kind = (FireworkMessageKind)r.ReadByte(), Epoch = r.ReadUInt(), Sequence = r.ReadUInt(),
            Id = r.ReadUInt(), Revision = r.ReadUInt(), Phase = (FireworkPhase)r.ReadByte(), TimeMs = r.ReadUInt(),
            Position = new Vec3(r.ReadFloat(), r.ReadFloat(), r.ReadFloat()) };
        if (r.Overflow || r.RemainingBits > 7 || !Valid(m)) return false;
        while (r.RemainingBits > 0) if (r.Read(1) != 0) return false;
        return !r.Overflow;
    }
    public static bool MayAdvance(FireworkPhase current, FireworkPhase next)
    {
        if (current == FireworkPhase.Spent || current == FireworkPhase.Cancelled || next <= current) return false;
        if (next == FireworkPhase.Cancelled) return current < FireworkPhase.Burst;
        return next >= FireworkPhase.Fuse && next <= FireworkPhase.Spent;
    }
    // Unknown native bodies are simulated by the host. A registered body must have
    // a completed writer handoff; rocket ownership alone never authorizes other bodies.
    public static bool MayApplyForce(bool registered, bool host, bool writerReady) => registered ? writerReady : host;
    public static bool LiveBurst(FireworkPhase previous, uint eventTime, uint now)
    {
        int age = unchecked((int)(now - eventTime));
        return previous == FireworkPhase.Flight && age >= -500 && age <= 1500;
    }
    public static bool NativeFireEnabled(bool initial, FireworkPhase phase) => initial && phase != FireworkPhase.Burst && phase != FireworkPhase.Spent;
    public static bool NativeWaterEnabled(bool initial, FireworkPhase phase) => initial || phase != FireworkPhase.Idle;
    public static bool MayRequest(bool host, bool fromHost, bool authenticated, byte actor, uint currentEpoch, uint packetEpoch,
        uint sequence, uint previous, bool alive, bool near, bool idle) => host && !fromHost && authenticated &&
        actor < Protocol.MaxPlayers && currentEpoch != 0 && currentEpoch == packetEpoch && sequence != 0 &&
        sequence > previous && alive && near && idle;
}
