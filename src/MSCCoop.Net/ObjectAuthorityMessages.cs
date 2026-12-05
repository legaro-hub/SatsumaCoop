using System;

namespace MSCCoop.Net;

// Full, unquantized pose for an authority transaction. NoOwner is canonical;
// slot zero is its effective writer without rewriting the OwnerInfo epoch.
public struct ObjectAuthoritySeed
{
    public uint Id;
    public OwnerInfo Owner;
    public double Time;
    public Vec3 Position, Velocity, AngularVelocity;
    public Quat Rotation;
}
public struct ObjectClaimIntent
{
    public uint Id, RequestSequence;
    public ushort ExpectedOwnerSequence;
    public bool Held, HasSeed;
    public ObjectAuthoritySeed Seed;
}
public struct ObjectReleaseIntent
{
    public uint Id, RequestSequence;
    public ushort ExpectedOwnerSequence;
    public bool HasSeed;
    public ObjectAuthoritySeed Seed;
}
public struct ObjectOwnerCommit
{
    public ObjectAuthoritySeed Seed;
    public byte Requester;
    public uint RequestSequence;
    public bool Accepted;
}

public struct ObjectAuthorityRevoke
{
    public uint Id, TransferSequence;
    public OwnerInfo Owner;
}
public struct ObjectAuthorityAck
{
    public uint TransferSequence;
    public ObjectAuthoritySeed Seed;
}

public static class ObjectAuthorityMessages
{
    public const int SeedBytes = 68;
    public const int ClaimBytes = 12;
    public const int ClaimWithSeedBytes = ClaimBytes + SeedBytes;
    public const int ReleaseBytes = 11;
    public const int ReleaseWithSeedBytes = ReleaseBytes + SeedBytes;
    public const int CommitBytes = SeedBytes + 6;
    public const int RevokeBytes = 12;
    public const int AckBytes = 4 + SeedBytes;
    public const float MaxVelocity = 256f;
    public const float MaxAngularVelocity = 64f;
    public const double MaxTime = 1000000000.0;

    public static bool ValidOwner(OwnerInfo value) =>
        (value.Owner < Protocol.MaxPlayers || value.Owner == Ownership.NoOwner) &&
        (value.Owner != Ownership.NoOwner || !value.Held);
    public static bool SameOwner(OwnerInfo a, OwnerInfo b) => a.Owner == b.Owner && a.Seq == b.Seq && a.Held == b.Held;
    public static byte EffectiveWriter(OwnerInfo value) => !ValidOwner(value) ? byte.MaxValue : value.Owner == Ownership.NoOwner ? (byte)0 : value.Owner;
    public static bool ValidSeed(ObjectAuthoritySeed value)
    {
        var q = value.Rotation;
        double norm = (double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W;
        return value.Id != 0 && ValidOwner(value.Owner) && !double.IsNaN(value.Time) && !double.IsInfinity(value.Time) && value.Time >= 0 && value.Time <= MaxTime
            && VectorRange(value.Position, Quantize.PositionRangeXZ, Quantize.PositionRangeY)
            && VectorRange(value.Velocity, MaxVelocity, MaxVelocity) && VectorRange(value.AngularVelocity, MaxAngularVelocity, MaxAngularVelocity)
            && Finite(q.X) && Finite(q.Y) && Finite(q.Z) && Finite(q.W) && norm >= .98 && norm <= 1.02;
    }
    public static bool ValidClaim(ObjectClaimIntent value) => value.Id != 0 && value.RequestSequence != 0 &&
        (!value.HasSeed || ValidSeed(value.Seed) && value.Seed.Id == value.Id && value.Seed.Owner.Seq == value.ExpectedOwnerSequence);
    public static bool ValidRelease(ObjectReleaseIntent value) => value.Id != 0 && value.RequestSequence != 0 &&
        (!value.HasSeed || ValidSeed(value.Seed) && value.Seed.Id == value.Id && value.Seed.Owner.Seq == value.ExpectedOwnerSequence);
    public static bool ValidCommit(ObjectOwnerCommit value) => ValidSeed(value.Seed) &&
        (value.Requester < Protocol.MaxPlayers && value.RequestSequence != 0 ||
         value.Requester == Ownership.NoOwner && value.RequestSequence == 0 && value.Accepted);
    public static bool MatchesSeedContext(ObjectAuthoritySeed value, uint id, OwnerInfo owner, byte sender) =>
        ValidSeed(value) && value.Id == id && SameOwner(value.Owner, owner) && sender < Protocol.MaxPlayers && sender == EffectiveWriter(owner);
    public static bool MatchesCommitContext(ObjectOwnerCommit value, uint id, byte sender) => sender == 0 && value.Seed.Id == id && ValidCommit(value);

    public static bool ValidRevoke(ObjectAuthorityRevoke value) => value.Id != 0 && value.TransferSequence != 0 && ValidOwner(value.Owner);
    public static bool ValidAck(ObjectAuthorityAck value) => value.TransferSequence != 0 && ValidSeed(value.Seed);
    public static void WriteRevoke(BitWriter writer, ObjectAuthorityRevoke value)
    {
        if (!ValidRevoke(value)) throw new ArgumentException("Invalid object authority revoke.");
        CheckWriter(writer, RevokeBytes); writer.WriteUInt(value.Id); writer.WriteUInt(value.TransferSequence);
        writer.WriteByte(value.Owner.Owner); writer.WriteUShort(value.Owner.Seq); writer.WriteByte(value.Owner.Held ? (byte)1 : (byte)0);
    }
    public static bool TryReadRevoke(BitReader reader, out ObjectAuthorityRevoke value)
    {
        value = default(ObjectAuthorityRevoke); if (!BeginRead(reader, RevokeBytes)) return false;
        var decoded = new ObjectAuthorityRevoke { Id = reader.ReadUInt(), TransferSequence = reader.ReadUInt(), Owner = new OwnerInfo { Owner = reader.ReadByte(), Seq = reader.ReadUShort() } };
        byte held = reader.ReadByte(); decoded.Owner.Held = held == 1;
        if (!EndRead(reader) || held > 1 || !ValidRevoke(decoded)) return Fail(reader);
        value = decoded; return true;
    }
    public static void WriteAck(BitWriter writer, ObjectAuthorityAck value)
    {
        if (!ValidAck(value)) throw new ArgumentException("Invalid object authority ACK.");
        CheckWriter(writer, AckBytes); writer.WriteUInt(value.TransferSequence); WriteSeedFields(writer, value.Seed);
    }
    public static bool TryReadAck(BitReader reader, out ObjectAuthorityAck value)
    {
        value = default(ObjectAuthorityAck); if (!BeginRead(reader, AckBytes)) return false;
        var decoded = new ObjectAuthorityAck { TransferSequence = reader.ReadUInt(), Seed = ReadSeedFields(reader) };
        if (!EndRead(reader) || !ValidAck(decoded)) return Fail(reader);
        value = decoded; return true;
    }
    public static void WriteSeed(BitWriter writer, ObjectAuthoritySeed value)
    {
        if (!ValidSeed(value)) throw new ArgumentException("Invalid object authority seed.");
        CheckWriter(writer, SeedBytes); WriteSeedFields(writer, value);
    }
    public static bool TryReadSeed(BitReader reader, out ObjectAuthoritySeed value)
    {
        value = default(ObjectAuthoritySeed); if (!BeginRead(reader, SeedBytes)) return false;
        var decoded = ReadSeedFields(reader);
        if (!EndRead(reader) || !ValidSeed(decoded)) return Fail(reader);
        value = decoded; return true;
    }
    public static void WriteClaim(BitWriter writer, ObjectClaimIntent value)
    {
        if (!ValidClaim(value)) throw new ArgumentException("Invalid object claim intent.");
        CheckWriter(writer, value.HasSeed ? ClaimWithSeedBytes : ClaimBytes); writer.WriteUInt(value.Id); writer.WriteUInt(value.RequestSequence); writer.WriteUShort(value.ExpectedOwnerSequence); writer.WriteByte(value.Held ? (byte)1 : (byte)0);
        writer.WriteByte(value.HasSeed ? (byte)1 : (byte)0); if (value.HasSeed) WriteSeedFields(writer, value.Seed);
    }
    public static bool TryReadClaim(BitReader reader, out ObjectClaimIntent value)
    {
        value = default(ObjectClaimIntent); if (reader == null) return false;
        if (reader.Overflow || reader.RemainingBits != ClaimBytes * 8 && reader.RemainingBits != ClaimWithSeedBytes * 8) return Fail(reader);
        var decoded = new ObjectClaimIntent { Id = reader.ReadUInt(), RequestSequence = reader.ReadUInt(), ExpectedOwnerSequence = reader.ReadUShort() };
        byte held = reader.ReadByte(), hasSeed = reader.ReadByte(); decoded.Held = held == 1; decoded.HasSeed = hasSeed == 1;
        if (held > 1 || hasSeed > 1 || reader.RemainingBits != (decoded.HasSeed ? SeedBytes * 8 : 0)) return Fail(reader);
        if (decoded.HasSeed) decoded.Seed = ReadSeedFields(reader);
        if (!EndRead(reader) || !ValidClaim(decoded)) return Fail(reader);
        value = decoded; return true;
    }
    public static void WriteRelease(BitWriter writer, ObjectReleaseIntent value)
    {
        if (!ValidRelease(value)) throw new ArgumentException("Invalid object release intent.");
        CheckWriter(writer, value.HasSeed ? ReleaseWithSeedBytes : ReleaseBytes);
        writer.WriteUInt(value.Id); writer.WriteUInt(value.RequestSequence); writer.WriteUShort(value.ExpectedOwnerSequence); writer.WriteByte(value.HasSeed ? (byte)1 : (byte)0);
        if (value.HasSeed) WriteSeedFields(writer, value.Seed);
    }
    public static bool TryReadRelease(BitReader reader, out ObjectReleaseIntent value)
    {
        value = default(ObjectReleaseIntent);
        if (reader == null) return false;
        if (reader.Overflow || reader.RemainingBits != ReleaseBytes * 8 && reader.RemainingBits != ReleaseWithSeedBytes * 8) return Fail(reader);
        var decoded = new ObjectReleaseIntent { Id = reader.ReadUInt(), RequestSequence = reader.ReadUInt(), ExpectedOwnerSequence = reader.ReadUShort() };
        byte hasSeed = reader.ReadByte(); decoded.HasSeed = hasSeed == 1;
        if (hasSeed > 1 || reader.RemainingBits != (decoded.HasSeed ? SeedBytes * 8 : 0)) return Fail(reader);
        if (decoded.HasSeed) decoded.Seed = ReadSeedFields(reader);
        if (!EndRead(reader) || !ValidRelease(decoded)) return Fail(reader);
        value = decoded; return true;
    }
    public static void WriteCommit(BitWriter writer, ObjectOwnerCommit value)
    {
        if (!ValidCommit(value)) throw new ArgumentException("Invalid object owner commit.");
        CheckWriter(writer, CommitBytes); WriteSeedFields(writer, value.Seed);
        writer.WriteByte(value.Requester); writer.WriteUInt(value.RequestSequence); writer.WriteByte(value.Accepted ? (byte)1 : (byte)0);
    }
    public static bool TryReadCommit(BitReader reader, out ObjectOwnerCommit value)
    {
        value = default(ObjectOwnerCommit); if (!BeginRead(reader, CommitBytes)) return false;
        var decoded = new ObjectOwnerCommit { Seed = ReadSeedFields(reader), Requester = reader.ReadByte(), RequestSequence = reader.ReadUInt() };
        byte accepted = reader.ReadByte(); decoded.Accepted = accepted == 1;
        if (!EndRead(reader) || accepted > 1 || !ValidCommit(decoded)) return Fail(reader);
        value = decoded; return true;
    }
    static void WriteSeedFields(BitWriter w, ObjectAuthoritySeed value)
    {
        w.WriteUInt(value.Id); w.WriteByte(value.Owner.Owner); w.WriteUShort(value.Owner.Seq); w.WriteByte(value.Owner.Held ? (byte)1 : (byte)0);
        w.WriteULong(unchecked((ulong)BitConverter.DoubleToInt64Bits(value.Time)));
        WriteVector(w, value.Position); w.WriteFloat(value.Rotation.X); w.WriteFloat(value.Rotation.Y); w.WriteFloat(value.Rotation.Z); w.WriteFloat(value.Rotation.W);
        WriteVector(w, value.Velocity); WriteVector(w, value.AngularVelocity);
    }
    static ObjectAuthoritySeed ReadSeedFields(BitReader r)
    {
        var value = new ObjectAuthoritySeed { Id = r.ReadUInt(), Owner = new OwnerInfo { Owner = r.ReadByte(), Seq = r.ReadUShort() } };
        byte held = r.ReadByte(); value.Owner.Held = held == 1; if (held > 1) r.Invalidate();
        value.Time = BitConverter.Int64BitsToDouble(unchecked((long)r.ReadULong())); value.Position = ReadVector(r);
        value.Rotation = new Quat(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat()); value.Velocity = ReadVector(r); value.AngularVelocity = ReadVector(r); return value;
    }
    static void WriteVector(BitWriter w, Vec3 v) { w.WriteFloat(v.X); w.WriteFloat(v.Y); w.WriteFloat(v.Z); }
    static Vec3 ReadVector(BitReader r) => new(r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
    static bool VectorRange(Vec3 v, float xz, float y) => Finite(v.X) && Finite(v.Y) && Finite(v.Z) && Math.Abs(v.X) <= xz && Math.Abs(v.Y) <= y && Math.Abs(v.Z) <= xz;
    static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    static bool BeginRead(BitReader r, int bytes) => r != null && (!r.Overflow && r.RemainingBits == bytes * 8 || Fail(r));
    static bool EndRead(BitReader r) => !r.Overflow && r.RemainingBits == 0;
    static bool Fail(BitReader r) { if (r != null) r.Invalidate(); return false; }
    static void CheckWriter(BitWriter w, int bytes)
    { if (w == null) throw new ArgumentNullException("writer"); if (w.Overflow || w.RemainingBits < bytes * 8) throw new ArgumentException("Insufficient authority message capacity."); }
}
