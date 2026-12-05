using System;
using System.Collections.Generic;

namespace MSCCoop.Net;

public enum CoffeeIntentKind : byte
{
    SetCap = 0,
    BeginPour = 1,
    EndPour = 2,
    Drink = 3,
}

public struct CoffeeState
{
    public uint Epoch, Revision, PotId, CupId;
    public float Water, Ground, Coffee, Caffeine, CupCoffee, CupCaffeine, BoilVolume;
    public bool CapOpen;
    public byte DataPhase, PourActor;
}

public struct CoffeeIntent
{
    public uint Epoch, Sequence;
    public CoffeeIntentKind Kind;
    public bool CapOpen;
}

public struct CoffeeDecision
{
    public uint Epoch, Sequence, SnapshotRevision;
    public byte Actor;
    public bool Accepted;
    public CoffeeIntentKind Kind;
    public float ConsumedAmount, ConsumedCaffeine;
}

// Only the fixed, locally bound pot/cup catalogue is accepted. No names or peer-selected paths.
public static class CoffeeMessages
{
    public const byte NoActor = 7;
    public const float CupCapacity = 0.3f;
    public const float PourPerSecond = 0.16f;
    public const float MaxPourStep = 0.1f;
    public const float MaxBoilVolume = 0.600001f;

    public static bool ValidState(CoffeeState value, uint potId, uint cupId)
    {
        return potId != 0 && cupId != 0 && potId != cupId
            && value.PotId == potId && value.CupId == cupId
            && value.Epoch != 0 && value.Revision != 0
            && Range(value.Water, 2) && Range(value.Ground, 26)
            && Range(value.Coffee, 2) && Range(value.Caffeine, 1.5f)
            && Range(value.CupCoffee, CupCapacity) && Range(value.CupCaffeine, 1.5f)
            && Range(value.BoilVolume, MaxBoilVolume) && value.DataPhase <= 4
            && (value.PourActor < Protocol.MaxPlayers || value.PourActor == NoActor);
    }

    public static bool ValidIntent(CoffeeIntent value)
    {
        return value.Epoch != 0 && value.Sequence != 0 && ValidKind(value.Kind)
            && (value.Kind == CoffeeIntentKind.SetCap || !value.CapOpen);
    }

    public static bool ValidDecision(CoffeeDecision value)
    {
        return value.Epoch != 0 && value.Sequence != 0 && value.SnapshotRevision != 0
            && value.Actor < Protocol.MaxPlayers && ValidKind(value.Kind)
            && Range(value.ConsumedAmount, CupCapacity) && Range(value.ConsumedCaffeine, 1.5f)
            && ((value.Accepted && value.Kind == CoffeeIntentKind.Drink && value.ConsumedAmount > 0.01f)
                || (value.ConsumedAmount == 0 && value.ConsumedCaffeine == 0));
    }

    public static void WriteState(BitWriter writer, CoffeeState value)
    {
        if (!ValidState(value, value.PotId, value.CupId)) throw new ArgumentException("Invalid coffee state.");
        writer.WriteUInt(value.Epoch); writer.WriteUInt(value.Revision);
        writer.WriteUInt(value.PotId); writer.WriteUInt(value.CupId);
        writer.WriteFloat(value.Water); writer.WriteFloat(value.Ground);
        writer.WriteFloat(value.Coffee); writer.WriteFloat(value.Caffeine);
        writer.WriteFloat(value.CupCoffee); writer.WriteFloat(value.CupCaffeine);
        writer.WriteFloat(value.BoilVolume); writer.WriteBool(value.CapOpen);
        writer.WriteByte(value.DataPhase); writer.WriteByte(value.PourActor);
    }

    public static bool TryReadState(BitReader reader, uint potId, uint cupId, out CoffeeState value)
    {
        var decoded = new CoffeeState();
        decoded.Epoch = reader.ReadUInt(); decoded.Revision = reader.ReadUInt();
        decoded.PotId = reader.ReadUInt(); decoded.CupId = reader.ReadUInt();
        decoded.Water = reader.ReadFloat(); decoded.Ground = reader.ReadFloat();
        decoded.Coffee = reader.ReadFloat(); decoded.Caffeine = reader.ReadFloat();
        decoded.CupCoffee = reader.ReadFloat(); decoded.CupCaffeine = reader.ReadFloat();
        decoded.BoilVolume = reader.ReadFloat(); decoded.CapOpen = reader.ReadBool();
        decoded.DataPhase = reader.ReadByte(); decoded.PourActor = reader.ReadByte();
        if (!ValidTail(reader) || !ValidState(decoded, potId, cupId))
        { reader.Invalidate(); value = default(CoffeeState); return false; }
        value = decoded;
        return true;
    }

    public static void WriteIntent(BitWriter writer, CoffeeIntent value)
    {
        if (!ValidIntent(value)) throw new ArgumentException("Invalid coffee intent.");
        writer.WriteUInt(value.Epoch); writer.WriteUInt(value.Sequence);
        writer.WriteByte((byte)value.Kind); writer.WriteBool(value.CapOpen);
    }

    public static bool TryReadIntent(BitReader reader, out CoffeeIntent value)
    {
        var decoded = new CoffeeIntent();
        decoded.Epoch = reader.ReadUInt(); decoded.Sequence = reader.ReadUInt();
        decoded.Kind = (CoffeeIntentKind)reader.ReadByte(); decoded.CapOpen = reader.ReadBool();
        if (!ValidTail(reader) || !ValidIntent(decoded))
        { reader.Invalidate(); value = default(CoffeeIntent); return false; }
        value = decoded;
        return true;
    }

    public static void WriteDecision(BitWriter writer, CoffeeDecision value)
    {
        if (!ValidDecision(value)) throw new ArgumentException("Invalid coffee decision.");
        writer.WriteUInt(value.Epoch); writer.WriteByte(value.Actor); writer.WriteUInt(value.Sequence);
        writer.WriteBool(value.Accepted); writer.WriteByte((byte)value.Kind);
        writer.WriteUInt(value.SnapshotRevision);
        writer.WriteFloat(value.ConsumedAmount); writer.WriteFloat(value.ConsumedCaffeine);
    }

    public static bool TryReadDecision(BitReader reader, out CoffeeDecision value)
    {
        var decoded = new CoffeeDecision();
        decoded.Epoch = reader.ReadUInt(); decoded.Actor = reader.ReadByte(); decoded.Sequence = reader.ReadUInt();
        decoded.Accepted = reader.ReadBool(); decoded.Kind = (CoffeeIntentKind)reader.ReadByte();
        decoded.SnapshotRevision = reader.ReadUInt();
        decoded.ConsumedAmount = reader.ReadFloat(); decoded.ConsumedCaffeine = reader.ReadFloat();
        if (!ValidTail(reader) || !ValidDecision(decoded))
        { reader.Invalidate(); value = default(CoffeeDecision); return false; }
        value = decoded;
        return true;
    }

    // Snapshots are ordered within one epoch; an old scene/session can never replace a new one.
    public static bool IsNewer(CoffeeState incoming, CoffeeState current)
    {
        return ValidState(incoming, current.PotId, current.CupId)
            && incoming.Epoch == current.Epoch && incoming.Revision > current.Revision;
    }

    static bool ValidKind(CoffeeIntentKind kind) { return (byte)kind <= (byte)CoffeeIntentKind.Drink; }
    static bool Range(float value, float maximum)
    { return !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0 && value <= maximum; }
    static bool ValidTail(BitReader reader)
    { return !reader.Overflow && reader.RemainingBits < 8 && reader.Read(reader.RemainingBits) == 0 && !reader.Overflow; }
}

// Host-only transaction ledger. Native host FSMs still own brewing; this class does not invent a recipe.
public sealed class CoffeeLedger
{
    public const int ReceiptCapacity = 4096;
    struct Receipt { public CoffeeIntent Intent; public CoffeeDecision Decision; }
    readonly Dictionary<ulong, Receipt> receipts = new Dictionary<ulong, Receipt>();
    readonly ulong[] receiptOrder = new ulong[ReceiptCapacity];
    readonly uint[] lastSequence = new uint[Protocol.MaxPlayers];
    int receiptNext, receiptCount;
    CoffeeState state;

    public CoffeeLedger(CoffeeState initialState)
    {
        if (!CoffeeMessages.ValidState(initialState, initialState.PotId, initialState.CupId))
            throw new ArgumentException("Invalid initial coffee state.");
        state = initialState;
    }

    public CoffeeState State { get { return state; } }
    public int ReceiptCount { get { return receipts.Count; } }

    // The runtime supplies physical fields only. Cap and pouring actor belong to transactions.
    public bool TryCommitNative(CoffeeState observed)
    {
        if (!CoffeeMessages.ValidState(observed, state.PotId, state.CupId)
            || observed.Epoch != state.Epoch) return false;
        observed.Epoch = state.Epoch; observed.Revision = state.Revision;
        observed.CapOpen = state.CapOpen; observed.PourActor = state.PourActor;
        if (SamePhysical(observed, state)) return true;
        if (state.Revision == uint.MaxValue) return false;
        observed.Revision++;
        state = observed;
        return true;
    }

    public bool TryApply(byte actor, CoffeeIntent intent, out CoffeeDecision decision)
    {
        bool duplicate;
        return TryApply(actor, intent, out decision, out duplicate);
    }

    public bool TryApply(byte actor, CoffeeIntent intent, out CoffeeDecision decision, out bool duplicate)
    { return Apply(actor, intent, false, out decision, out duplicate); }

    // Record a runtime proximity/ownership rejection too, so replaying the same sequence later cannot succeed.
    public bool Reject(byte actor, CoffeeIntent intent, out CoffeeDecision decision, out bool duplicate)
    { return Apply(actor, intent, true, out decision, out duplicate); }

    bool Apply(byte actor, CoffeeIntent intent, bool reject, out CoffeeDecision decision, out bool duplicate)
    {
        duplicate = false;
        decision = default(CoffeeDecision);
        if (actor >= Protocol.MaxPlayers || !CoffeeMessages.ValidIntent(intent) || intent.Epoch != state.Epoch)
            return false;
        var key = ((ulong)actor << 32) | intent.Sequence;
        Receipt previous;
        if (receipts.TryGetValue(key, out previous))
        {
            if (previous.Intent.Kind == intent.Kind && previous.Intent.CapOpen == intent.CapOpen)
            { duplicate = true; decision = previous.Decision; return decision.Accepted; }
            decision = MakeDecision(actor, intent, false);
            return false;
        }
        decision = MakeDecision(actor, intent, false);
        if (intent.Sequence <= lastSequence[actor]) return false;
        lastSequence[actor] = intent.Sequence;
        var next = state;
        if (!reject)
        {
            switch (intent.Kind)
            {
                case CoffeeIntentKind.SetCap:
                    next.CapOpen = intent.CapOpen;
                    decision.Accepted = true;
                    break;
                case CoffeeIntentKind.BeginPour:
                    if (next.PourActor == actor) decision.Accepted = true;
                    else if (next.PourActor == CoffeeMessages.NoActor && next.Water > 0.11f
                        && next.CupCoffee < CoffeeMessages.CupCapacity)
                    {
                        next.PourActor = actor;
                        next.CupCaffeine = next.Caffeine;
                        decision.Accepted = true;
                    }
                    break;
                case CoffeeIntentKind.EndPour:
                    if (next.PourActor == actor)
                    { next.PourActor = CoffeeMessages.NoActor; decision.Accepted = true; }
                    break;
                case CoffeeIntentKind.Drink:
                    if (next.CupCoffee > 0.01f && (next.PourActor == CoffeeMessages.NoActor || next.PourActor == actor))
                    {
                        decision.ConsumedAmount = next.CupCoffee;
                        decision.ConsumedCaffeine = next.CupCaffeine;
                        next.CupCoffee = 0; next.CupCaffeine = 0;
                        next.PourActor = CoffeeMessages.NoActor;
                        decision.Accepted = true;
                    }
                    break;
            }
        }
        if (decision.Accepted && !SameState(next, state))
        {
            if (state.Revision == uint.MaxValue)
            { decision.Accepted = false; decision.ConsumedAmount = decision.ConsumedCaffeine = 0; }
            else { next.Revision++; state = next; }
        }
        decision.SnapshotRevision = state.Revision;
        Remember(key, intent, decision);
        return decision.Accepted;
    }

    public float StepPour(float deltaSeconds)
    {
        if (float.IsNaN(deltaSeconds) || float.IsInfinity(deltaSeconds) || deltaSeconds <= 0
            || state.PourActor == CoffeeMessages.NoActor || state.Revision == uint.MaxValue) return 0;
        var next = state;
        var amount = Math.Min(CoffeeMessages.PourPerSecond * Math.Min(deltaSeconds, CoffeeMessages.MaxPourStep),
            Math.Min(Math.Max(0, CoffeeMessages.CupCapacity - next.CupCoffee), Math.Max(0, next.Water - 0.1f)));
        next.Water -= amount;
        next.CupCoffee += amount;
        // Native pan pour subtracts water only; its Data FSM clamps coffee on a later native step.
        if (next.Water <= 0.1f || next.CupCoffee >= CoffeeMessages.CupCapacity)
            next.PourActor = CoffeeMessages.NoActor;
        if (!SameState(next, state)) { next.Revision++; state = next; }
        return amount;
    }

    public bool CancelPour(byte actor)
    {
        if (actor >= Protocol.MaxPlayers || state.PourActor != actor || state.Revision == uint.MaxValue) return false;
        state.PourActor = CoffeeMessages.NoActor; state.Revision++;
        return true;
    }

    CoffeeDecision MakeDecision(byte actor, CoffeeIntent intent, bool accepted)
    {
        return new CoffeeDecision { Epoch = state.Epoch, Actor = actor, Sequence = intent.Sequence,
            Accepted = accepted, Kind = intent.Kind, SnapshotRevision = state.Revision };
    }

    void Remember(ulong key, CoffeeIntent intent, CoffeeDecision decision)
    {
        if (receiptCount == ReceiptCapacity) receipts.Remove(receiptOrder[receiptNext]);
        else receiptCount++;
        receiptOrder[receiptNext] = key;
        receiptNext = (receiptNext + 1) % ReceiptCapacity;
        receipts[key] = new Receipt { Intent = intent, Decision = decision };
    }

    static bool SamePhysical(CoffeeState a, CoffeeState b)
    {
        return a.Water == b.Water && a.Ground == b.Ground && a.Coffee == b.Coffee
            && a.Caffeine == b.Caffeine && a.CupCoffee == b.CupCoffee && a.CupCaffeine == b.CupCaffeine
            && a.BoilVolume == b.BoilVolume && a.DataPhase == b.DataPhase;
    }
    static bool SameState(CoffeeState a, CoffeeState b)
    { return SamePhysical(a, b) && a.CapOpen == b.CapOpen && a.PourActor == b.PourActor; }
}
