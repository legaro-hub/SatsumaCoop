using System;

namespace MSCCoop.Net;

public enum HelmetId : byte { None = 0, White = 1, Blue = 2, Red = 3 }
public enum HelmetWearAction : byte { Wear = 1, Remove = 2 }
public enum HelmetWearReason : byte
{
    Accepted = 0, Invalid = 1, OldEpoch = 2, OldRequest = 3,
    RequestConflict = 4, Unavailable = 5, AlreadyWorn = 6,
    AlreadyWearing = 7, NotWearer = 8, RevisionExhausted = 9, OldConnection = 10,
}

public static class HelmetCatalogue
{
    public const int Count = 3;
    public const byte Nobody = byte.MaxValue;
    public static bool ValidId(HelmetId id) => id >= HelmetId.White && id <= HelmetId.Red;
    public static string Key(HelmetId id)
    {
        switch (id)
        {
            // The original exists during ObjectRegistry.CaptureAwake. Keep its
            // native stable key; pre-Build AddSpawned only keys late objects.
            case HelmetId.White: return "s:ITEMS/helmet(itemx)";
            case HelmetId.Blue: return "coop:helmet:garage-blue";
            case HelmetId.Red: return "coop:helmet:uncle-red";
            default: throw new ArgumentOutOfRangeException("id");
        }
    }
}

public struct HelmetWearState
{
    public uint Epoch, Revision;
    public byte White, Blue, Red;
    public byte Wearer(HelmetId id)
    {
        switch (id)
        {
            case HelmetId.White: return White;
            case HelmetId.Blue: return Blue;
            case HelmetId.Red: return Red;
            default: return HelmetCatalogue.Nobody;
        }
    }
    public HelmetId WornBy(byte actor)
    {
        if (actor >= Protocol.MaxPlayers) return HelmetId.None;
        for (byte id = 1; id <= HelmetCatalogue.Count; id++) if (Wearer((HelmetId)id) == actor) return (HelmetId)id;
        return HelmetId.None;
    }
    internal void Set(HelmetId id, byte wearer)
    {
        switch (id)
        {
            case HelmetId.White: White = wearer; break;
            case HelmetId.Blue: Blue = wearer; break;
            case HelmetId.Red: Red = wearer; break;
            default: throw new ArgumentOutOfRangeException("id");
        }
    }
    public static bool Valid(HelmetWearState state)
    {
        if (state.Epoch == 0 || state.Revision == 0) return false;
        int seen = 0;
        for (byte id = 1; id <= HelmetCatalogue.Count; id++)
        {
            byte wearer = state.Wearer((HelmetId)id);
            if (wearer == HelmetCatalogue.Nobody) continue;
            if (wearer >= Protocol.MaxPlayers || (seen & (1 << wearer)) != 0) return false;
            seen |= 1 << wearer;
        }
        return true;
    }
}

public struct HelmetWearIntent
{
    public uint Epoch, Sequence, ActorToken, ActorLife;
    public HelmetId Helmet;
    public HelmetWearAction Action;
}

public struct HelmetWearDecision
{
    public byte Actor;
    public HelmetWearIntent Intent;
    public bool Accepted;
    public HelmetWearReason Reason;
    public HelmetWearState State;
}

// Host-only arbitration. A physical helmet has one current wearer, never a permanent
// owner/account. A free white/blue/red helmet can be worn by any current session slot.
// The runtime must independently validate reach, item authority, death and local FSM
// readiness before passing accessible=true. This ledger never changes Unity objects.
public sealed class HelmetWearLedger
{
    readonly uint[] requests = new uint[Protocol.MaxPlayers];
    readonly uint[] actorTokens = new uint[Protocol.MaxPlayers];
    readonly uint[] actorLives = new uint[Protocol.MaxPlayers];
    readonly HelmetWearDecision[] receipts = new HelmetWearDecision[Protocol.MaxPlayers];
    HelmetWearState state;
    public HelmetWearState State => state;
    public HelmetWearLedger(uint epoch)
    {
        if (epoch == 0) throw new ArgumentOutOfRangeException("epoch");
        state = new HelmetWearState { Epoch = epoch, Revision = 1,
            White = HelmetCatalogue.Nobody, Blue = HelmetCatalogue.Nobody, Red = HelmetCatalogue.Nobody };
    }
    // The integration remaps only still-present actual wearers before restoring.
    // Fresh epoch invalidates all packets from the saved/previous session.
    public HelmetWearLedger(uint freshEpoch, HelmetWearState restored) : this(freshEpoch)
    {
        if (!HelmetWearState.Valid(restored)) throw new ArgumentException("Invalid restored wear state", "restored");
        state.White = restored.White; state.Blue = restored.Blue; state.Red = restored.Red;
    }
    // The host gives a new unpredictable token to each established connection/
    // life before accepting intents. It is not a permanent helmet owner identity.
    public bool BeginActor(byte actor, uint freshToken, uint life = 1)
    {
        if (actor >= Protocol.MaxPlayers || freshToken == 0 || life == 0) return false;
        if (actorTokens[actor] == freshToken && actorLives[actor] == life) return true;
        if (actorTokens[actor] != 0 && (life <= actorLives[actor] || actorTokens[actor] == freshToken)) return false;
        if (actorTokens[actor] != 0 && state.WornBy(actor) != HelmetId.None) return false;
        actorTokens[actor] = freshToken; actorLives[actor] = life; requests[actor] = 0; receipts[actor] = default; return true;
    }
    static bool Same(HelmetWearIntent a, HelmetWearIntent b) => a.Epoch == b.Epoch && a.Sequence == b.Sequence && a.ActorToken == b.ActorToken && a.ActorLife == b.ActorLife && a.Helmet == b.Helmet && a.Action == b.Action;
    public bool TryApply(byte actor, HelmetWearIntent intent, bool accessible, out HelmetWearDecision decision, out bool duplicate)
    {
        duplicate = false;
        decision = new HelmetWearDecision { Actor = actor, Intent = intent, State = state, Reason = HelmetWearReason.Invalid };
        if (actor >= Protocol.MaxPlayers || intent.Sequence == 0 || !HelmetCatalogue.ValidId(intent.Helmet) ||
            intent.Action != HelmetWearAction.Wear && intent.Action != HelmetWearAction.Remove) return false;
        if (intent.Epoch != state.Epoch) { decision.Reason = HelmetWearReason.OldEpoch; return false; }
        if (intent.ActorToken == 0 || intent.ActorToken != actorTokens[actor] || intent.ActorLife == 0 || intent.ActorLife != actorLives[actor]) { decision.Reason = HelmetWearReason.OldConnection; return false; }
        if (intent.Sequence == requests[actor])
        {
            if (!Same(intent, receipts[actor].Intent)) { decision.Reason = HelmetWearReason.RequestConflict; return false; }
            decision = receipts[actor]; decision.State = state; duplicate = true; return decision.Accepted;
        }
        if (intent.Sequence < requests[actor]) { decision.Reason = HelmetWearReason.OldRequest; return false; }
        if (!accessible) decision.Reason = HelmetWearReason.Unavailable;
        else if (state.Revision == uint.MaxValue) decision.Reason = HelmetWearReason.RevisionExhausted;
        else if (intent.Action == HelmetWearAction.Wear)
        {
            if (state.Wearer(intent.Helmet) != HelmetCatalogue.Nobody) decision.Reason = HelmetWearReason.AlreadyWorn;
            else if (state.WornBy(actor) != HelmetId.None) decision.Reason = HelmetWearReason.AlreadyWearing;
            else { state.Set(intent.Helmet, actor); decision.Accepted = true; }
        }
        else if (state.Wearer(intent.Helmet) != actor) decision.Reason = HelmetWearReason.NotWearer;
        else { state.Set(intent.Helmet, HelmetCatalogue.Nobody); decision.Accepted = true; }
        if (decision.Accepted) { state.Revision++; decision.Reason = HelmetWearReason.Accepted; }
        decision.State = state; requests[actor] = intent.Sequence; receipts[actor] = decision;
        return decision.Accepted;
    }
    // Called after the runtime has prepared the one physical helmet's safe drop.
    // Releasing does not grant anything to a new occupant of this player slot.
    public bool ReleaseActor(byte actor)
    {
        if (actor >= Protocol.MaxPlayers || state.Revision == uint.MaxValue) return false;
        actorTokens[actor] = actorLives[actor] = requests[actor] = 0; receipts[actor] = default;
        var worn = state.WornBy(actor);
        if (worn == HelmetId.None) return false;
        state.Set(worn, HelmetCatalogue.Nobody); state.Revision++;
        return true;
    }
    // Host-only save barrier/restore operations. They do not consume a player's
    // request sequence or change its connection token.
    public bool RemoveForBarrier(byte actor)
    {
        if (actor >= Protocol.MaxPlayers || state.Revision == uint.MaxValue) return false;
        var worn = state.WornBy(actor); if (worn == HelmetId.None) return false;
        state.Set(worn, HelmetCatalogue.Nobody); state.Revision++; return true;
    }
    public bool RestoreActualWearer(byte actor, HelmetId helmet)
    {
        if (actor >= Protocol.MaxPlayers || !HelmetCatalogue.ValidId(helmet) || state.Revision == uint.MaxValue ||
            state.WornBy(actor) != HelmetId.None || state.Wearer(helmet) != HelmetCatalogue.Nobody) return false;
        state.Set(helmet, actor); state.Revision++; return true;
    }
}
