using System.Collections.Generic;

namespace MSCCoop.Net;

public enum ObjectAuthorityReply : byte { Ignored, Stale, Remote, Denied, Cancelled, PendingGrant, Released }
public struct ObjectAuthorityReception
{
    // Canonical context validation is distinct from matching our latest request.
    public bool Canonical;
    public ObjectAuthorityReply Reply;
    public bool RequiresRelease;
}

// Request correlation and a pending FixedUpdate seed only. This class neither
// arbitrates ownership nor changes physics. Runtime authenticates the host and
// applies its canonical owner graph before passing currentCanonical to Receive.
public sealed class ObjectAuthorityLedger
{
    public const int Capacity = 4096;
    sealed class Entry
    {
        public bool IsRelease, HasIntent, Cancelled, Grant, Known, Applied;
        public ObjectClaimIntent Claim;
        public ObjectReleaseIntent Release;
        public ObjectAuthoritySeed Seed;
        public OwnerInfo Canonical, AppliedOwner;
        public double Time;
        public byte LocalSlot;
        public uint Sequence => IsRelease ? Release.RequestSequence : Claim.RequestSequence;
    }
    readonly Dictionary<uint, Entry> entries = new Dictionary<uint, Entry>();
    uint sequence;
    public int Count => entries.Count;
    public uint LastRequestSequence => sequence;
    public void Clear() { entries.Clear(); } // Never reuse a token after disconnect.

    public bool BeginClaim(uint id, ushort expectedOwnerSequence, bool held, out ObjectClaimIntent intent) =>
        BeginClaim(id, expectedOwnerSequence, held, false, default(ObjectAuthoritySeed), out intent);
    public bool BeginClaim(uint id, ushort expectedOwnerSequence, bool held, bool hasSeed, ObjectAuthoritySeed seed, out ObjectClaimIntent intent)
    {
        intent = default(ObjectClaimIntent);
        var next = new ObjectClaimIntent { Id = id, RequestSequence = sequence == uint.MaxValue ? 0 : sequence + 1, ExpectedOwnerSequence = expectedOwnerSequence, Held = held, HasSeed = hasSeed, Seed = seed };
        if (!ObjectAuthorityMessages.ValidClaim(next)) return false;
        var entry = GetOrCreate(id); if (entry == null) return false;
        sequence = next.RequestSequence; entry.Claim = next; entry.IsRelease = false; entry.HasIntent = true; entry.Cancelled = false; entry.Grant = false;
        intent = next; return true;
    }
    public bool BeginRelease(uint id, ushort expectedOwnerSequence, bool hasSeed, ObjectAuthoritySeed seed, out ObjectReleaseIntent intent)
    {
        intent = default(ObjectReleaseIntent);
        var next = new ObjectReleaseIntent { Id = id, RequestSequence = sequence == uint.MaxValue ? 0 : sequence + 1, ExpectedOwnerSequence = expectedOwnerSequence, HasSeed = hasSeed, Seed = seed };
        if (!ObjectAuthorityMessages.ValidRelease(next)) return false;
        var entry = GetOrCreate(id); if (entry == null) return false;
        sequence = next.RequestSequence; entry.Release = next; entry.IsRelease = true; entry.HasIntent = true; entry.Cancelled = false; entry.Grant = false;
        intent = next; return true;
    }
    public bool TryGetClaim(uint id, out ObjectClaimIntent value)
    { Entry entry; value = default(ObjectClaimIntent); if (!entries.TryGetValue(id, out entry) || !entry.HasIntent || entry.IsRelease) return false; value = entry.Claim; return true; }
    public bool TryGetRelease(uint id, out ObjectReleaseIntent value)
    { Entry entry; value = default(ObjectReleaseIntent); if (!entries.TryGetValue(id, out entry) || !entry.HasIntent || !entry.IsRelease) return false; value = entry.Release; return true; }
    public void Cancel(uint id)
    {
        Entry entry; if (!entries.TryGetValue(id, out entry)) return;
        if (entry.HasIntent || entry.Grant) { entry.HasIntent = false; entry.Grant = false; entry.Cancelled = true; }
    }
    public ObjectAuthorityReception Receive(ObjectOwnerCommit commit, byte localSlot, OwnerInfo currentCanonical)
    {
        var result = new ObjectAuthorityReception();
        if (localSlot >= Protocol.MaxPlayers || !ObjectAuthorityMessages.ValidCommit(commit) || !ObjectAuthorityMessages.SameOwner(commit.Seed.Owner, currentCanonical)) return result;
        var entry = GetOrCreate(commit.Seed.Id); if (entry == null) return result;
        if (entry.Known && (commit.Seed.Owner.Seq != entry.Canonical.Seq && !Seq.IsNewer(commit.Seed.Owner.Seq, entry.Canonical.Seq) ||
            commit.Seed.Owner.Seq == entry.Canonical.Seq && !ObjectAuthorityMessages.SameOwner(commit.Seed.Owner, entry.Canonical)))
        { result.Reply = ObjectAuthorityReply.Stale; return result; }
        result.Canonical = true;
        if (entry.Known && ObjectAuthorityMessages.SameOwner(commit.Seed.Owner, entry.Canonical) && commit.Seed.Time < entry.Time)
        { result.Reply = ObjectAuthorityReply.Stale; return result; }
        if (entry.Grant && !ObjectAuthorityMessages.SameOwner(entry.Seed.Owner, currentCanonical)) entry.Grant = false;
        entry.Known = true; entry.Canonical = currentCanonical; entry.Time = commit.Seed.Time;
        bool localWriter = ObjectAuthorityMessages.EffectiveWriter(currentCanonical) == localSlot;
        if (commit.Requester == localSlot)
        {
            if (commit.RequestSequence != entry.Sequence || !entry.HasIntent && !entry.Cancelled)
            { result.Reply = ObjectAuthorityReply.Stale; return result; }
            if (entry.Cancelled)
            { result.Reply = ObjectAuthorityReply.Cancelled; result.RequiresRelease = commit.Accepted && currentCanonical.Owner == localSlot; return result; }
            if (!commit.Accepted)
            { entry.HasIntent = false; entry.Grant = false; result.Reply = ObjectAuthorityReply.Denied; return result; }
            if (entry.IsRelease)
            {
                entry.HasIntent = false; entry.Grant = false;
                result.Reply = currentCanonical.Owner == Ownership.NoOwner ? ObjectAuthorityReply.Released : ObjectAuthorityReply.Stale;
                // Releasing host0 ownership does not remove its default-world solver.
                // It must adopt the accepted NoOwner frame at Fixed just like a guest-to-host release.
                if (currentCanonical.Owner == Ownership.NoOwner && localWriter)
                { entry.Seed = commit.Seed; entry.Grant = true; entry.LocalSlot = localSlot; result.Reply = ObjectAuthorityReply.PendingGrant; }
                return result;
            }
            if (currentCanonical.Owner != localSlot || currentCanonical.Held != entry.Claim.Held)
            { result.Reply = ObjectAuthorityReply.Stale; return result; }
            entry.Seed = commit.Seed; entry.Grant = true; entry.LocalSlot = localSlot; result.Reply = ObjectAuthorityReply.PendingGrant; return result;
        }
        result.Reply = ObjectAuthorityReply.Remote;
        // A host canonical transfer can give us default-host simulation or a new
        // local owner without a pickup request. It cannot overrule newer intent.
        if (commit.Accepted && localWriter && !entry.HasIntent)
        {
            if (entry.Cancelled) { result.Reply = ObjectAuthorityReply.Cancelled; result.RequiresRelease = currentCanonical.Owner == localSlot; }
            else if (!entry.Applied || !ObjectAuthorityMessages.SameOwner(entry.AppliedOwner, currentCanonical))
            { entry.Seed = commit.Seed; entry.Grant = true; entry.LocalSlot = localSlot; result.Reply = ObjectAuthorityReply.PendingGrant; }
        }
        return result;
    }
    public bool TryPeekGrant(uint id, OwnerInfo currentCanonical, out ObjectAuthoritySeed seed)
    {
        seed = default(ObjectAuthoritySeed); Entry entry;
        if (!entries.TryGetValue(id, out entry) || !entry.Grant || entry.Cancelled ||
            !ObjectAuthorityMessages.SameOwner(entry.Seed.Owner, currentCanonical) || ObjectAuthorityMessages.EffectiveWriter(currentCanonical) != entry.LocalSlot) return false;
        seed = entry.Seed; return true;
    }
    // Explicit authoritative resume after a rejected transfer froze the current
    // writer. Ordinary duplicate receipts must never implicitly re-arm a writer.
    public bool RearmCanonical(ObjectAuthoritySeed seed, byte localSlot, OwnerInfo currentCanonical)
    {
        if (localSlot >= Protocol.MaxPlayers || !ObjectAuthorityMessages.ValidSeed(seed) || !ObjectAuthorityMessages.SameOwner(seed.Owner, currentCanonical) || ObjectAuthorityMessages.EffectiveWriter(currentCanonical) != localSlot) return false;
        var entry = GetOrCreate(seed.Id); if (entry == null || entry.HasIntent || entry.Cancelled) return false;
        if (entry.Known && (seed.Owner.Seq != entry.Canonical.Seq && !Seq.IsNewer(seed.Owner.Seq, entry.Canonical.Seq) || seed.Owner.Seq == entry.Canonical.Seq && (!ObjectAuthorityMessages.SameOwner(seed.Owner, entry.Canonical) || seed.Time < entry.Time))) return false;
        entry.Known = true; entry.Canonical = currentCanonical; entry.Time = seed.Time; entry.Seed = seed; entry.LocalSlot = localSlot; entry.Grant = true; return true;
    }
    public bool CompleteGrant(uint id, OwnerInfo currentCanonical)
    {
        ObjectAuthoritySeed seed; if (!TryPeekGrant(id, currentCanonical, out seed)) return false;
        var entry = entries[id]; entry.Grant = false; entry.HasIntent = false; entry.Applied = true; entry.AppliedOwner = currentCanonical; return true;
    }
    // Command-only diagnostics; an unknown object never allocates a ledger entry.
    public string DebugState(uint id)
    {
        Entry entry; if (!entries.TryGetValue(id, out entry)) return "unknown";
        return "known=" + entry.Known + ";canonical=" + OwnerText(entry.Canonical) + ";time=" + entry.Time.ToString("R", System.Globalization.CultureInfo.InvariantCulture) +
            ";intent=" + entry.HasIntent + ";release=" + entry.IsRelease + ";request=" + entry.Sequence + ";cancelled=" + entry.Cancelled +
            ";grant=" + entry.Grant + ";local=" + entry.LocalSlot + ";seed=" + OwnerText(entry.Seed.Owner) +
            ";applied=" + entry.Applied + ";appliedOwner=" + OwnerText(entry.AppliedOwner);
    }
    static string OwnerText(OwnerInfo value) => value.Owner + "/" + value.Seq + "/" + value.Held;
    Entry GetOrCreate(uint id)
    {
        Entry entry; if (entries.TryGetValue(id, out entry)) return entry;
        if (id == 0 || entries.Count >= Capacity) return null;
        entry = new Entry(); entries.Add(id, entry); return entry;
    }
}
