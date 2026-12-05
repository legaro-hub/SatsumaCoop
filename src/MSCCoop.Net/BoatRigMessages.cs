using System;

namespace MSCCoop.Net;

// A single sample for all native boat bodies. Root is world-space; Hull is
// Root-local; Head is Hull-local. Local linear/angular velocities are relative
// to the parent (including subtraction of the parent's angular cross-offset).
// Linear velocity is measured at the body pose origin, not its center of mass.
public struct BoatRigBody
{
    public Vec3 Position, Velocity, AngularVelocity;
    public Quat Rotation;
}

// Logical engine continuation belongs to the same authority epoch as the rig.
// Fuel remains exclusively in SharedValueSync, whose delta baseline must not
// be changed by a boat handoff.
public struct BoatEngineState
{
    public bool Started;
    public sbyte SelectedGear;
    public float Rpm;
}

public struct BoatRigFrame
{
    public BoatRigBody Root, Hull, Head;
    public BoatEngineState Engine;
}

public struct BoatRigState
{
    public uint RootId, Epoch;
    public byte Owner;
    public ushort OwnerSeq;
    public uint Sequence, TimeMilliseconds;
    public BoatRigFrame Frame;
}

public struct BoatRigAuthority
{
    public uint RootId, Epoch;
    public OwnerInfo Owner;
    public uint Sequence, TimeMilliseconds;
    public BoatRigFrame Frame;
}

// No variable counts, type names, paths or peer-selected sub-body ids. The
// transport authenticates the sender; the runtime additionally binds RootId
// and the current Owner/OwnerSeq before accepting any decoded sample.
public static class BoatRigCodec
{
    public const int BodyBytes = 13 * 4;
    public const int EngineBytes = 2 + 4;
    public const int FrameBytes = 3 * BodyBytes + EngineBytes;
    public const int StateBytes = 4 + 4 + 1 + 2 + 4 + 4 + FrameBytes;
    public const int AuthorityBytes = StateBytes + 1;
    public const float MaxHullOffset = 16f;
    public const float MaxHeadOffset = 4f;
    public const float MaxVelocity = 256f;
    public const float MaxAngularVelocity = 64f;

    public static bool ValidFrame(BoatRigFrame value)
    {
        return ValidBody(value.Root, Quantize.PositionRangeXZ, Quantize.PositionRangeY)
            && ValidBody(value.Hull, MaxHullOffset, MaxHullOffset)
            && ValidBody(value.Head, MaxHeadOffset, MaxHeadOffset)
            && ValidEngine(value.Engine);
    }

    public static bool ValidEngine(BoatEngineState value)
    { return value.SelectedGear >= -1 && value.SelectedGear <= 1 && Finite(value.Rpm) && value.Rpm >= 0f && value.Rpm <= 4000f; }

    public static bool ValidState(BoatRigState value)
    {
        return value.RootId != 0 && value.Epoch != 0 && value.Owner < Protocol.MaxPlayers && ValidFrame(value.Frame);
    }

    public static bool ValidAuthority(BoatRigAuthority value)
    {
        return value.RootId != 0 && value.Epoch != 0
            && value.Owner.Owner < Protocol.MaxPlayers
            && ValidFrame(value.Frame);
    }

    public static bool MatchesStateContext(BoatRigState value, uint rootId, uint epoch, OwnerInfo current, byte sender)
    {
        return ValidState(value) && rootId != 0 && epoch != 0 && sender < Protocol.MaxPlayers
            && value.RootId == rootId && value.Epoch == epoch
            && value.Owner == sender && current.Owner == sender && value.OwnerSeq == current.Seq;
    }

    public static bool IsNewerSequence(uint incoming, uint accepted)
    { return incoming != accepted && unchecked(incoming - accepted) < 0x80000000u; }

    public static void WriteState(BitWriter writer, BoatRigState value)
    {
        if (writer == null) throw new ArgumentNullException("writer");
        if (!ValidState(value)) throw new ArgumentException("Invalid boat rig state.");
        writer.WriteUInt(value.RootId); writer.WriteUInt(value.Epoch); writer.WriteByte(value.Owner); writer.WriteUShort(value.OwnerSeq);
        writer.WriteUInt(value.Sequence); writer.WriteUInt(value.TimeMilliseconds);
        WriteFrame(writer, value.Frame);
    }

    public static BoatRigState ReadState(BitReader reader)
    {
        BoatRigState value;
        TryReadState(reader, out value);
        return value;
    }

    public static bool TryReadState(BitReader reader, out BoatRigState value)
    {
        value = default(BoatRigState);
        if (reader == null) return false;
        if (reader.Overflow || reader.RemainingBits != StateBytes * 8)
        { reader.Invalidate(); return false; }
        var decoded = new BoatRigState();
        decoded.RootId = reader.ReadUInt(); decoded.Epoch = reader.ReadUInt(); decoded.Owner = reader.ReadByte(); decoded.OwnerSeq = reader.ReadUShort();
        decoded.Sequence = reader.ReadUInt(); decoded.TimeMilliseconds = reader.ReadUInt();
        decoded.Frame = ReadFrame(reader);
        if (reader.Overflow || reader.RemainingBits != 0 || !ValidState(decoded))
        { reader.Invalidate(); return false; }
        value = decoded;
        return true;
    }

    public static void WriteAuthority(BitWriter writer, BoatRigAuthority value)
    {
        if (writer == null) throw new ArgumentNullException("writer");
        if (!ValidAuthority(value)) throw new ArgumentException("Invalid boat rig authority.");
        writer.WriteUInt(value.RootId); writer.WriteUInt(value.Epoch); writer.WriteByte(value.Owner.Owner); writer.WriteUShort(value.Owner.Seq);
        writer.WriteByte(value.Owner.Held ? (byte)1 : (byte)0);
        writer.WriteUInt(value.Sequence); writer.WriteUInt(value.TimeMilliseconds);
        WriteFrame(writer, value.Frame);
    }

    public static BoatRigAuthority ReadAuthority(BitReader reader)
    {
        BoatRigAuthority value;
        TryReadAuthority(reader, out value);
        return value;
    }

    public static bool TryReadAuthority(BitReader reader, out BoatRigAuthority value)
    {
        value = default(BoatRigAuthority);
        if (reader == null) return false;
        if (reader.Overflow || reader.RemainingBits != AuthorityBytes * 8)
        { reader.Invalidate(); return false; }
        var decoded = new BoatRigAuthority();
        decoded.RootId = reader.ReadUInt(); decoded.Epoch = reader.ReadUInt();
        decoded.Owner = new OwnerInfo { Owner = reader.ReadByte(), Seq = reader.ReadUShort() };
        var held = reader.ReadByte(); decoded.Owner.Held = held == 1;
        decoded.Sequence = reader.ReadUInt(); decoded.TimeMilliseconds = reader.ReadUInt();
        decoded.Frame = ReadFrame(reader);
        if (reader.Overflow || reader.RemainingBits != 0 || held > 1 || !ValidAuthority(decoded))
        { reader.Invalidate(); return false; }
        value = decoded;
        return true;
    }

    public static void WriteRelease(BitWriter writer, BoatRigState value) { WriteState(writer, value); }
    public static BoatRigState ReadRelease(BitReader reader) { return ReadState(reader); }
    public static bool TryReadRelease(BitReader reader, out BoatRigState value) { return TryReadState(reader, out value); }

    static void WriteFrame(BitWriter writer, BoatRigFrame value)
    {
        WriteBody(writer, value.Root); WriteBody(writer, value.Hull); WriteBody(writer, value.Head);
        writer.WriteByte(value.Engine.Started ? (byte)1 : (byte)0);
        writer.WriteByte((byte)(value.Engine.SelectedGear + 1));
        writer.WriteFloat(value.Engine.Rpm);
    }
    static BoatRigFrame ReadFrame(BitReader reader)
    {
        var value = new BoatRigFrame { Root = ReadBody(reader), Hull = ReadBody(reader), Head = ReadBody(reader) };
        byte started = reader.ReadByte(), gear = reader.ReadByte();
        float rpm = reader.ReadFloat();
        // Do not turn malformed discrete values into a valid default engine.
        if (started > 1 || gear > 2) { reader.Invalidate(); return value; }
        value.Engine = new BoatEngineState { Started = started == 1, SelectedGear = (sbyte)(gear - 1), Rpm = rpm };
        return value;
    }
    static void WriteBody(BitWriter writer, BoatRigBody value)
    {
        WriteVector(writer, value.Position);
        writer.WriteFloat(value.Rotation.X); writer.WriteFloat(value.Rotation.Y);
        writer.WriteFloat(value.Rotation.Z); writer.WriteFloat(value.Rotation.W);
        WriteVector(writer, value.Velocity); WriteVector(writer, value.AngularVelocity);
    }
    static BoatRigBody ReadBody(BitReader reader)
    {
        return new BoatRigBody {
            Position = ReadVector(reader),
            Rotation = new Quat(reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat()),
            Velocity = ReadVector(reader), AngularVelocity = ReadVector(reader)
        };
    }
    static void WriteVector(BitWriter writer, Vec3 value)
    { writer.WriteFloat(value.X); writer.WriteFloat(value.Y); writer.WriteFloat(value.Z); }
    static Vec3 ReadVector(BitReader reader)
    { return new Vec3(reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat()); }
    static bool ValidBody(BoatRigBody value, float maximumXZ, float maximumY)
    {
        var q = value.Rotation;
        double norm = (double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W;
        return VectorRange(value.Position, maximumXZ, maximumY)
            && VectorRange(value.Velocity, MaxVelocity, MaxVelocity)
            && VectorRange(value.AngularVelocity, MaxAngularVelocity, MaxAngularVelocity)
            && Finite(q.X) && Finite(q.Y) && Finite(q.Z) && Finite(q.W)
            && norm >= 0.98 && norm <= 1.02;
    }
    static bool VectorRange(Vec3 value, float maximumXZ, float maximumY)
    {
        return Finite(value.X) && Finite(value.Y) && Finite(value.Z)
            && Math.Abs(value.X) <= maximumXZ && Math.Abs(value.Y) <= maximumY && Math.Abs(value.Z) <= maximumXZ;
    }
    static bool Finite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }
}

// All three buffers receive exactly the same timestamp and arrival and are
// sampled at one render time. No independently drifting child timeline.
public sealed class BoatRigBuffer
{
    readonly SnapshotBuffer root = new SnapshotBuffer();
    readonly SnapshotBuffer hull = new SnapshotBuffer();
    readonly SnapshotBuffer head = new SnapshotBuffer();
    double lastSampleTime = double.NaN;
    BoatEngineState latestEngine;
    public int Count { get { return root.Count; } }
    public double Delay { get { return root.Delay; } }
    public void Clear() { root.Clear(); hull.Clear(); head.Clear(); lastSampleTime = double.NaN; latestEngine = default(BoatEngineState); }
    public bool Add(double sampleTime, double arrivalTime, BoatRigFrame value)
    {
        if (double.IsNaN(sampleTime) || double.IsInfinity(sampleTime)
            || double.IsNaN(arrivalTime) || double.IsInfinity(arrivalTime)
            || !BoatRigCodec.ValidFrame(value) || (!double.IsNaN(lastSampleTime) && sampleTime <= lastSampleTime)) return false;
        lastSampleTime = sampleTime;
        latestEngine = value.Engine;
        root.Add(sampleTime, arrivalTime, Motion(value.Root));
        hull.Add(sampleTime, arrivalTime, Motion(value.Hull));
        head.Add(sampleTime, arrivalTime, Motion(value.Head));
        return true;
    }
    public void AdvanceDelay(double deltaTime)
    {
        if (double.IsNaN(deltaTime) || double.IsInfinity(deltaTime) || deltaTime < 0) return;
        root.AdvanceDelay(deltaTime); hull.AdvanceDelay(deltaTime); head.AdvanceDelay(deltaTime);
    }
    public bool Sample(double renderTime, out BoatRigFrame value)
    {
        value = default(BoatRigFrame);
        if (double.IsNaN(renderTime) || double.IsInfinity(renderTime)) return false;
        MotionState a, b, c;
        if (!root.Sample(renderTime, out a) || !hull.Sample(renderTime, out b) || !head.Sample(renderTime, out c)) return false;
        // Engine state is discrete and comes from the newest accepted packet;
        // interpolation/extrapolation applies only to the physical bodies.
        var result = new BoatRigFrame { Root = Body(a), Hull = Body(b), Head = Body(c), Engine = latestEngine };
        if (!BoatRigCodec.ValidFrame(result)) return false;
        value = result; return true;
    }
    static MotionState Motion(BoatRigBody value)
    { return new MotionState { Position = value.Position, Rotation = value.Rotation, Velocity = value.Velocity, AngularVelocity = value.AngularVelocity }; }
    static BoatRigBody Body(MotionState value)
    { return new BoatRigBody { Position = value.Position, Rotation = value.Rotation, Velocity = value.Velocity, AngularVelocity = value.AngularVelocity }; }
}
