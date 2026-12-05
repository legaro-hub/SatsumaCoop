using System;
using System.Collections.Generic;

namespace MSCCoop.Net;

public enum SeatClaimKind : byte { Acquire = 0, Release = 1 }
public struct SeatClaimAllocation
{
    public uint VehicleId;
    public byte SeatIndex;
}
public struct SeatClaimState
{
    public uint Epoch, Revision;
    public SeatClaimAllocation Actor0, Actor1, Actor2;
    public SeatClaimAllocation Get(byte actor)
    {
        switch (actor) { case 0: return Actor0; case 1: return Actor1; case 2: return Actor2; }
        return default(SeatClaimAllocation);
    }
    internal void Set(byte actor, SeatClaimAllocation allocation)
    {
        switch (actor) { case 0: Actor0 = allocation; break; case 1: Actor1 = allocation; break; case 2: Actor2 = allocation; break; }
    }
}
public struct SeatClaimIntent
{
    public uint Epoch, Sequence, VehicleId;
    public SeatClaimKind Kind;
    public byte SeatIndex;
}
public struct SeatClaimDecision
{
    public uint Epoch, Sequence, SnapshotRevision;
    public byte Actor;
    public bool Accepted;
}

public static class SeatClaimMessages
{
    public const int MaxVehicles = 64;
    public const int SeatsPerVehicle = 2;
    public static bool ValidState(SeatClaimState s)
    {
        if (Protocol.MaxPlayers != 3 || s.Epoch == 0 || s.Revision == 0) return false;
        for (byte actor = 0; actor < Protocol.MaxPlayers; actor++)
        {
            var a = s.Get(actor);
            if (a.SeatIndex >= SeatsPerVehicle || a.VehicleId == 0 && a.SeatIndex != 0) return false;
            if (a.VehicleId == 0) continue;
            for (byte other = 0; other < actor; other++)
            {
                var b = s.Get(other);
                if (b.VehicleId == a.VehicleId && b.SeatIndex == a.SeatIndex) return false;
            }
        }
        return true;
    }
    public static bool ValidState(SeatClaimState s, uint[] catalogue)
    {
        if (!ValidState(s) || catalogue == null || catalogue.Length == 0 || catalogue.Length > MaxVehicles) return false;
        for (byte actor = 0; actor < Protocol.MaxPlayers; actor++)
        { var id = s.Get(actor).VehicleId; if (id != 0 && Array.IndexOf(catalogue, id) < 0) return false; }
        return true;
    }
    public static bool ValidIntent(SeatClaimIntent i)
    {
        return i.Epoch != 0 && i.Sequence != 0 && (i.Kind == SeatClaimKind.Acquire
            ? i.VehicleId != 0 && i.SeatIndex < SeatsPerVehicle
            : i.Kind == SeatClaimKind.Release && i.VehicleId == 0 && i.SeatIndex == 0);
    }
    public static bool ValidDecision(SeatClaimDecision d)
    { return d.Epoch != 0 && d.Sequence != 0 && d.SnapshotRevision != 0 && d.Actor < Protocol.MaxPlayers; }
    public static bool IsNewer(SeatClaimState incoming, SeatClaimState current)
    { return ValidState(incoming) && incoming.Epoch == current.Epoch && incoming.Revision > current.Revision; }

    public static void WriteState(BitWriter w, SeatClaimState s)
    {
        if (!ValidState(s)) throw new ArgumentException("Invalid seat state.");
        w.WriteUInt(s.Epoch); w.WriteUInt(s.Revision);
        for (byte actor = 0; actor < Protocol.MaxPlayers; actor++)
        { var a = s.Get(actor); w.WriteUInt(a.VehicleId); w.WriteByte(a.SeatIndex); }
    }
    public static bool TryReadState(BitReader r, out SeatClaimState s)
    {
        var decoded = new SeatClaimState { Epoch = r.ReadUInt(), Revision = r.ReadUInt() };
        for (byte actor = 0; actor < Protocol.MaxPlayers; actor++)
            decoded.Set(actor, new SeatClaimAllocation { VehicleId = r.ReadUInt(), SeatIndex = r.ReadByte() });
        if (!Tail(r) || !ValidState(decoded)) { r.Invalidate(); s = default(SeatClaimState); return false; }
        s = decoded; return true;
    }
    public static bool TryReadState(BitReader r, uint[] catalogue, out SeatClaimState s)
    {
        SeatClaimState decoded;
        if (!TryReadState(r, out decoded) || !ValidState(decoded, catalogue))
        { r.Invalidate(); s = default(SeatClaimState); return false; }
        s = decoded; return true;
    }
    public static void WriteIntent(BitWriter w, SeatClaimIntent i)
    {
        if (!ValidIntent(i)) throw new ArgumentException("Invalid seat intent.");
        w.WriteUInt(i.Epoch); w.WriteUInt(i.Sequence); w.WriteByte((byte)i.Kind);
        w.WriteUInt(i.VehicleId); w.WriteByte(i.SeatIndex);
    }
    public static bool TryReadIntent(BitReader r, out SeatClaimIntent i)
    {
        var decoded = new SeatClaimIntent { Epoch = r.ReadUInt(), Sequence = r.ReadUInt(), Kind = (SeatClaimKind)r.ReadByte(), VehicleId = r.ReadUInt(), SeatIndex = r.ReadByte() };
        if (!Tail(r) || !ValidIntent(decoded)) { r.Invalidate(); i = default(SeatClaimIntent); return false; }
        i = decoded; return true;
    }
    public static void WriteDecision(BitWriter w, SeatClaimDecision d)
    {
        if (!ValidDecision(d)) throw new ArgumentException("Invalid seat decision.");
        w.WriteUInt(d.Epoch); w.WriteByte(d.Actor); w.WriteUInt(d.Sequence);
        w.WriteBool(d.Accepted); w.WriteUInt(d.SnapshotRevision);
    }
    public static bool TryReadDecision(BitReader r, out SeatClaimDecision d)
    {
        var decoded = new SeatClaimDecision { Epoch = r.ReadUInt(), Actor = r.ReadByte(), Sequence = r.ReadUInt(), Accepted = r.ReadBool(), SnapshotRevision = r.ReadUInt() };
        if (!Tail(r) || !ValidDecision(decoded)) { r.Invalidate(); d = default(SeatClaimDecision); return false; }
        d = decoded; return true;
    }
    static bool Tail(BitReader r)
    { return !r.Overflow && r.RemainingBits < 8 && r.Read(r.RemainingBits) == 0 && !r.Overflow; }
}

// Host-only catalogue and transaction authority. Runtime checks proximity, native
// seat availability and life state before TryApply; those rejections are receipted too.
public sealed class SeatClaimLedger
{
    public const int ReceiptCapacity = 1024;
    struct Receipt { public SeatClaimIntent Intent; public SeatClaimDecision Decision; }
    readonly HashSet<uint> vehicles;
    readonly Dictionary<ulong, Receipt> receipts = new Dictionary<ulong, Receipt>();
    readonly ulong[] order = new ulong[ReceiptCapacity];
    readonly uint[] lastSequence = new uint[Protocol.MaxPlayers];
    SeatClaimState state;
    int next, count;
    public SeatClaimLedger(uint epoch, uint[] vehicleIds)
        : this(new SeatClaimState { Epoch = epoch, Revision = 1 }, vehicleIds) { }
    public SeatClaimLedger(SeatClaimState initial, uint[] vehicleIds)
    {
        if (!SeatClaimMessages.ValidState(initial, vehicleIds)) throw new ArgumentException("Invalid initial seat state.");
        vehicles = new HashSet<uint>();
        foreach (var id in vehicleIds)
            if (id == 0 || !vehicles.Add(id)) throw new ArgumentException("Invalid seat vehicle catalogue.");
        state = initial;
    }
    public SeatClaimState State { get { return state; } }
    public int ReceiptCount { get { return receipts.Count; } }
    public bool TryApply(byte actor, SeatClaimIntent intent, out SeatClaimDecision decision, out bool duplicate)
    { return Apply(actor, intent, false, out decision, out duplicate); }
    public bool Reject(byte actor, SeatClaimIntent intent, out SeatClaimDecision decision, out bool duplicate)
    { return Apply(actor, intent, true, out decision, out duplicate); }
    bool Apply(byte actor, SeatClaimIntent intent, bool reject, out SeatClaimDecision decision, out bool duplicate)
    {
        duplicate = false; decision = default(SeatClaimDecision);
        if (actor >= Protocol.MaxPlayers || !SeatClaimMessages.ValidIntent(intent) || intent.Epoch != state.Epoch) return false;
        var key = ((ulong)actor << 32) | intent.Sequence;
        Receipt old;
        if (receipts.TryGetValue(key, out old))
        {
            if (old.Intent.Kind == intent.Kind && old.Intent.VehicleId == intent.VehicleId && old.Intent.SeatIndex == intent.SeatIndex)
            { duplicate = true; decision = old.Decision; return decision.Accepted; }
            decision = Decision(actor, intent); return false;
        }
        decision = Decision(actor, intent);
        if (intent.Sequence <= lastSequence[actor]) return false;
        lastSequence[actor] = intent.Sequence;
        var allocation = default(SeatClaimAllocation);
        bool available = intent.Kind == SeatClaimKind.Release;
        if (intent.Kind == SeatClaimKind.Acquire && vehicles.Contains(intent.VehicleId))
        {
            allocation = new SeatClaimAllocation { VehicleId = intent.VehicleId, SeatIndex = intent.SeatIndex };
            available = true;
            for (byte other = 0; other < Protocol.MaxPlayers; other++)
            { var held = state.Get(other); if (other != actor && held.VehicleId == allocation.VehicleId && held.SeatIndex == allocation.SeatIndex) available = false; }
        }
        if (!reject && available)
        {
            var current = state.Get(actor);
            bool changed = current.VehicleId != allocation.VehicleId || current.SeatIndex != allocation.SeatIndex;
            if (!changed) decision.Accepted = true;
            else if (state.Revision != uint.MaxValue)
            { state.Set(actor, allocation); state.Revision++; decision.Accepted = true; }
        }
        decision.SnapshotRevision = state.Revision;
        if (count == ReceiptCapacity) receipts.Remove(order[next]); else count++;
        order[next] = key; next = (next + 1) % ReceiptCapacity;
        receipts[key] = new Receipt { Intent = intent, Decision = decision };
        return decision.Accepted;
    }
    public bool ReleaseActor(byte actor)
    {
        if (actor >= Protocol.MaxPlayers || state.Get(actor).VehicleId == 0 || state.Revision == uint.MaxValue) return false;
        state.Set(actor, default(SeatClaimAllocation)); state.Revision++; return true;
    }
    SeatClaimDecision Decision(byte actor, SeatClaimIntent intent)
    { return new SeatClaimDecision { Epoch = state.Epoch, Actor = actor, Sequence = intent.Sequence, SnapshotRevision = state.Revision }; }
}
