using System;
using System.Collections.Generic;

namespace MSCCoop.Net;

// Host receipt cache around the real ownership arbiter. The caller must complete
// revoke -> old writer frozen/full-frame ACK before permitting a transfer. This
// pure broker does not revoke, freeze or touch the canonical frame cache itself.
public sealed class ObjectAuthorityBroker
{
    public const int ReceiptCapacity = 2048;
    struct Receipt
    {
        public bool Release;
        public ObjectClaimIntent Claim;
        public ObjectReleaseIntent ReleaseIntent;
        public ObjectOwnerCommit Commit;
    }
    readonly Ownership ownership;
    readonly Func<uint, ObjectAuthoritySeed> canonical;
    readonly Dictionary<ulong, Receipt> receipts = new Dictionary<ulong, Receipt>();
    readonly ulong[] order = new ulong[ReceiptCapacity];
    readonly uint[] retired = new uint[Protocol.MaxPlayers];
    int next, count;
    public ObjectAuthorityBroker(Ownership ownership, Func<uint, ObjectAuthoritySeed> canonicalLatestRaw)
    {
        if (ownership == null || canonicalLatestRaw == null) throw new ArgumentNullException();
        this.ownership = ownership; canonical = canonicalLatestRaw;
    }
    public bool TryGetReceipt(byte actor, ObjectClaimIntent intent, out ObjectOwnerCommit commit)
    {
        commit = default(ObjectOwnerCommit); Receipt receipt;
        if (actor >= Protocol.MaxPlayers || !ObjectAuthorityMessages.ValidClaim(intent) || !receipts.TryGetValue(((ulong)actor << 32) | intent.RequestSequence, out receipt) || receipt.Release || !SameClaim(receipt.Claim, intent)) return false;
        commit = receipt.Commit; return true;
    }
    public bool TryGetReceipt(byte actor, ObjectReleaseIntent intent, out ObjectOwnerCommit commit)
    {
        commit = default(ObjectOwnerCommit); Receipt receipt;
        if (actor >= Protocol.MaxPlayers || !ObjectAuthorityMessages.ValidRelease(intent) || !receipts.TryGetValue(((ulong)actor << 32) | intent.RequestSequence, out receipt) || !receipt.Release || !SameRelease(receipt.ReleaseIntent, intent)) return false;
        commit = receipt.Commit; return true;
    }
    public bool IsRetired(byte actor, uint token) => actor >= Protocol.MaxPlayers || token == 0 || token <= retired[actor];
    public int ReceiptCount => receipts.Count;
    public uint LastRequestSequence(byte actor) => actor < Protocol.MaxPlayers ? retired[actor] : 0;
    // Only after authenticated Session.PlayerLeft has removed this connection.
    // Rebuild FIFO order as slot/token keys may be reused by the next client;
    // leaving old ring entries could later evict its new receipt.
    public void ResetActor(byte actor)
    {
        if (actor >= Protocol.MaxPlayers) return;
        var keep = new List<ulong>(count);
        int first = (next - count + ReceiptCapacity) % ReceiptCapacity;
        for (int i = 0; i < count; i++)
        {
            ulong key = order[(first + i) % ReceiptCapacity];
            if ((byte)(key >> 32) == actor) receipts.Remove(key);
            else if (receipts.ContainsKey(key)) keep.Add(key);
        }
        Array.Clear(order, 0, order.Length);
        for (int i = 0; i < keep.Count; i++) order[i] = keep[i];
        count = keep.Count; next = count % ReceiptCapacity; retired[actor] = 0;
    }
    // New authenticated lobby/session only; never clear receipts to retry a claim.
    public void Clear() { receipts.Clear(); Array.Clear(retired, 0, retired.Length); next = count = 0; }
    public bool ProcessClaim(byte actor, ObjectClaimIntent intent, bool permitted, out ObjectOwnerCommit commit, out bool duplicate)
    {
        commit = default(ObjectOwnerCommit); duplicate = false;
        if (actor >= Protocol.MaxPlayers || !ObjectAuthorityMessages.ValidClaim(intent)) return false;
        ulong key = ((ulong)actor << 32) | intent.RequestSequence; Receipt cached;
        if (receipts.TryGetValue(key, out cached))
        {
            if (!cached.Release && SameClaim(cached.Claim, intent)) { commit = cached.Commit; duplicate = true; return true; }
            return Denial(actor, intent.Id, intent.RequestSequence, out commit);
        }
        ObjectAuthoritySeed frame; OwnerInfo current;
        if (!Current(intent.Id, out frame, out current)) return false;
        commit = Decision(actor, intent.RequestSequence, frame);
        if (intent.RequestSequence <= retired[actor]) return true;
        retired[actor] = intent.RequestSequence;
        bool correct = intent.ExpectedOwnerSequence == current.Seq && (!intent.HasSeed ||
            ObjectAuthorityMessages.SameOwner(intent.Seed.Owner, current) && ObjectAuthorityMessages.EffectiveWriter(current) == actor);
        OwnerInfo granted;
        if (permitted && correct && ownership.TryClaim(intent.Id, actor, intent.Held, out granted))
        {
            if (intent.HasSeed) frame = intent.Seed;
            frame.Owner = granted; commit.Seed = frame; commit.Accepted = true;
        }
        Save(key, new Receipt { Claim = intent, Commit = commit }); return true;
    }
    public bool ProcessRelease(byte actor, ObjectReleaseIntent intent, bool permitted, out ObjectOwnerCommit commit, out bool duplicate)
    {
        commit = default(ObjectOwnerCommit); duplicate = false;
        if (actor >= Protocol.MaxPlayers || !ObjectAuthorityMessages.ValidRelease(intent)) return false;
        ulong key = ((ulong)actor << 32) | intent.RequestSequence; Receipt cached;
        if (receipts.TryGetValue(key, out cached))
        {
            if (cached.Release && SameRelease(cached.ReleaseIntent, intent)) { commit = cached.Commit; duplicate = true; return true; }
            return Denial(actor, intent.Id, intent.RequestSequence, out commit);
        }
        ObjectAuthoritySeed frame; OwnerInfo current;
        if (!Current(intent.Id, out frame, out current)) return false;
        commit = Decision(actor, intent.RequestSequence, frame);
        if (intent.RequestSequence <= retired[actor]) return true;
        retired[actor] = intent.RequestSequence;
        bool correct = intent.ExpectedOwnerSequence == current.Seq && current.Owner == actor && (!intent.HasSeed ||
            ObjectAuthorityMessages.SameOwner(intent.Seed.Owner, current) && ObjectAuthorityMessages.EffectiveWriter(current) == actor);
        OwnerInfo released;
        if (permitted && correct && ownership.Release(intent.Id, actor, out released))
        {
            if (intent.HasSeed) frame = intent.Seed;
            frame.Owner = released; commit.Seed = frame; commit.Accepted = true;
        }
        Save(key, new Receipt { Release = true, ReleaseIntent = intent, Commit = commit }); return true;
    }
    bool Current(uint id, out ObjectAuthoritySeed frame, out OwnerInfo current)
    {
        current = ownership.Get(id); frame = canonical(id);
        return ObjectAuthorityMessages.ValidSeed(frame) && frame.Id == id && ObjectAuthorityMessages.SameOwner(frame.Owner, current);
    }
    bool Denial(byte actor, uint id, uint sequence, out ObjectOwnerCommit commit)
    {
        ObjectAuthoritySeed frame; OwnerInfo current; commit = default(ObjectOwnerCommit);
        if (!Current(id, out frame, out current)) return false;
        commit = Decision(actor, sequence, frame); return true;
    }
    static ObjectOwnerCommit Decision(byte actor, uint sequence, ObjectAuthoritySeed seed) =>
        new ObjectOwnerCommit { Seed = seed, Requester = actor, RequestSequence = sequence, Accepted = false };
    void Save(ulong key, Receipt receipt)
    {
        if (count == ReceiptCapacity) receipts.Remove(order[next]); else count++;
        order[next] = key; next = (next + 1) % ReceiptCapacity; receipts[key] = receipt;
    }
    static bool SameClaim(ObjectClaimIntent a, ObjectClaimIntent b) => a.Id == b.Id && a.RequestSequence == b.RequestSequence &&
        a.ExpectedOwnerSequence == b.ExpectedOwnerSequence && a.Held == b.Held && a.HasSeed == b.HasSeed && (!a.HasSeed || SameSeed(a.Seed, b.Seed));
    static bool SameRelease(ObjectReleaseIntent a, ObjectReleaseIntent b) => a.Id == b.Id && a.RequestSequence == b.RequestSequence &&
        a.ExpectedOwnerSequence == b.ExpectedOwnerSequence && a.HasSeed == b.HasSeed && (!a.HasSeed || SameSeed(a.Seed, b.Seed));
    static bool SameSeed(ObjectAuthoritySeed a, ObjectAuthoritySeed b) => a.Id == b.Id && ObjectAuthorityMessages.SameOwner(a.Owner, b.Owner) &&
        BitConverter.DoubleToInt64Bits(a.Time) == BitConverter.DoubleToInt64Bits(b.Time) && SameVector(a.Position,b.Position) &&
        SameFloat(a.Rotation.X,b.Rotation.X) && SameFloat(a.Rotation.Y,b.Rotation.Y) && SameFloat(a.Rotation.Z,b.Rotation.Z) && SameFloat(a.Rotation.W,b.Rotation.W) && SameVector(a.Velocity,b.Velocity) && SameVector(a.AngularVelocity,b.AngularVelocity);
    static bool SameVector(Vec3 a, Vec3 b) => SameFloat(a.X,b.X) && SameFloat(a.Y,b.Y) && SameFloat(a.Z,b.Z);
    static bool SameFloat(float a, float b) => new FloatBits { Float = a }.UInt == new FloatBits { Float = b }.UInt;
}
