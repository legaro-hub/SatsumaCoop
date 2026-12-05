using System;

namespace MSCCoop.Net;

public enum HostSaveKind : byte { Prepare, Acknowledge, Cancel }
public struct HostSavePacket { public HostSaveKind Kind; public uint Token; }

// Control notice, not permission to load/save a world. No peer-chosen timeout.
public static class HostSaveMessages
{
    public const MessageType Type = (MessageType)143;
    public const int Bytes = 6;
    public static bool Valid(HostSavePacket p) => (byte)p.Kind <= (byte)HostSaveKind.Cancel && p.Token != 0;
    public static void Write(BitWriter w, HostSavePacket p)
    {
        if (w == null || !Valid(p) || w.Overflow || w.RemainingBits < Bytes * 8) throw new ArgumentException("Invalid host-save notice.");
        w.WriteByte(1); w.WriteByte((byte)p.Kind); w.WriteUInt(p.Token);
    }
    public static bool TryRead(BitReader r, out HostSavePacket p)
    {
        p = default(HostSavePacket); if (r == null) return false;
        if (r.Overflow || r.RemainingBits != Bytes * 8) { r.Invalidate(); return false; }
        byte version = r.ReadByte(); var candidate = new HostSavePacket { Kind = (HostSaveKind)r.ReadByte(), Token = r.ReadUInt() };
        if (version != 1 || r.Overflow || !Valid(candidate)) { r.Invalidate(); return false; }
        p = candidate; return true;
    }
}

public enum HostSavePhase { Idle, Waiting, Ready, Failed }

// One bounded native-save silence allowance. Duplicate packets never renew it;
// Ready means every expected peer acknowledged BEFORE the blocking native save.
public sealed class HostSaveCoordinator
{
    public const double GraceSeconds = 60, AcknowledgeSeconds = 8, RetrySeconds = .25;
    public HostSavePhase Phase { get; private set; }
    public uint Token { get; private set; }
    public byte Expected { get; private set; }
    public byte Acknowledged { get; private set; }
    public double Deadline { get; private set; }
    double ackDeadline;
    uint serial, lastHostToken;
    bool host;
    static bool Time(double value) => !double.IsNaN(value) && !double.IsInfinity(value) && value >= 0;
    public bool Begin(byte expected, double now)
    {
        if (Phase != HostSavePhase.Idle || !Time(now) || (expected & ~6) != 0 || serial == uint.MaxValue) return false;
        host = true; Token = ++serial; Expected = expected; Acknowledged = 0;
        ackDeadline = now + AcknowledgeSeconds; Deadline = now + GraceSeconds;
        Phase = expected == 0 ? HostSavePhase.Ready : HostSavePhase.Waiting; return true;
    }
    public bool Acknowledge(byte actor, uint token, double now)
    {
        Tick(now);
        if (!host || (Phase != HostSavePhase.Waiting && Phase != HostSavePhase.Ready) || actor == 0 || actor >= Protocol.MaxPlayers || token != Token || (Expected & (1 << actor)) == 0) return false;
        Acknowledged |= (byte)(1 << actor);
        if (Acknowledged == Expected) Phase = HostSavePhase.Ready;
        return true;
    }
    public bool Receive(uint token, double now)
    {
        Tick(now);
        if (!Time(now) || token == 0 || host || token < lastHostToken) return false;
        if (token == lastHostToken) return Phase == HostSavePhase.Ready && now < Deadline;
        if (Phase != HostSavePhase.Idle) return false;
        lastHostToken = Token = token; Deadline = now + GraceSeconds; Phase = HostSavePhase.Ready;
        return true;
    }
    public bool Cancel(uint token)
    {
        if (token == 0 || token != Token || Phase == HostSavePhase.Idle) return false;
        Phase = HostSavePhase.Idle; Deadline = ackDeadline = 0; Expected = Acknowledged = 0; host = false; return true;
    }
    public bool Active(double now) => Time(now) && now < Deadline && (Phase == HostSavePhase.Waiting || Phase == HostSavePhase.Ready);
    public void Tick(double now)
    {
        if (Phase == HostSavePhase.Idle || Phase == HostSavePhase.Failed) return;
        if (!Time(now) || now >= Deadline || host && Phase == HostSavePhase.Waiting && now >= ackDeadline)
        { Phase = HostSavePhase.Failed; Deadline = 0; }
    }
}
