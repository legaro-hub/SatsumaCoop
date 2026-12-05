using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// The native save FSM owns the units, rollover and ES2 tags. Only the acknowledged
// physics writer may advance its counters; the host retains the complete saved state.
sealed class OdometerSync(ObjectRegistry registry, ObjectSync objects)
{
    const MessageType Message = (MessageType)119;
    const byte Report = 0, Snapshot = 1, FlushRequest = 2;
    const double Interval = .1;
    internal struct Value
    {
        public byte Kind; public int Reading; public float Part, Target;
        public bool Valid => Kind <= 1 && Reading >= 0 && Reading <= 999999999 && Finite(Part) && Finite(Target) &&
            (Kind == 0 ? Part >= 0 && Part < 10000 && Target == 0 : Part >= 0 && Part < Target && Target >= 300 && Target <= 3300 && Math.Abs(Target / 300 - Math.Round(Target / 300)) < .0001);
        public double Progress => Kind == 0 ? Reading * 10000.0 + Part : Reading * 30.0 + Part - Target + 300;
        public bool Same(Value other) => Kind == other.Kind && Reading == other.Reading && Part == other.Part && Target == other.Target;
    }
    internal struct Packet
    { public byte Mode, Actor; public uint Vehicle, Sequence, Barrier; public ushort Epoch; public Value State; }
    internal static bool ValidPacket(Packet p) => p.Mode == FlushRequest ? p.Barrier != 0 :
        p.Mode <= Snapshot && p.Vehicle != 0 && p.Actor < Protocol.MaxPlayers && p.Sequence != 0 && p.State.Valid;
    internal static void WritePacket(BitWriter w, Packet p)
    {
        if (!ValidPacket(p)) throw new ArgumentOutOfRangeException("p");
        w.WriteByte(1); w.WriteByte(p.Mode);
        if (p.Mode == FlushRequest) { w.WriteUInt(p.Barrier); return; }
        w.WriteUInt(p.Vehicle); w.WriteByte(p.Actor); w.WriteUShort(p.Epoch); w.WriteUInt(p.Sequence); w.WriteUInt(p.Barrier);
        w.WriteByte(p.State.Kind); w.WriteUInt((uint)p.State.Reading); w.WriteFloat(p.State.Part); w.WriteFloat(p.State.Target);
    }
    internal static bool TryReadPacket(BitReader r, out Packet p)
    {
        p = new Packet(); byte version = r.ReadByte(); p.Mode = r.ReadByte();
        if (p.Mode == FlushRequest) p.Barrier = r.ReadUInt();
        else
        {
            p.Vehicle = r.ReadUInt(); p.Actor = r.ReadByte(); p.Epoch = r.ReadUShort(); p.Sequence = r.ReadUInt(); p.Barrier = r.ReadUInt();
            p.State.Kind = r.ReadByte(); uint reading = r.ReadUInt(); p.State.Reading = reading > int.MaxValue ? -1 : (int)reading;
            p.State.Part = r.ReadFloat(); p.State.Target = r.ReadFloat();
        }
        return !r.Overflow && version == 1 && ValidPacket(p) && r.RemainingBits < 8 && r.Read(r.RemainingBits) == 0 && !r.Overflow;
    }
    internal static bool AcceptReport(byte sender, byte writer, ushort epoch, ushort expectedEpoch,
        uint sequence, byte previousActor, ushort previousEpoch, uint previousSequence, Value value, Value previous)
    {
        return sender < Protocol.MaxPlayers && sender == writer && epoch == expectedEpoch && sequence != 0 && value.Valid && value.Kind == previous.Kind &&
            (sender != previousActor || epoch != previousEpoch || sequence > previousSequence) && value.Progress + .05 >= previous.Progress;
    }
    sealed class Counter
    {
        public NetObject Vehicle; public PlayMakerFSM Fsm; public FsmInt Reading; public FsmFloat Part, Target;
        public FsmString Numbers; public FsmFloat Rotation; public Transform[] Digits; public int NumberReading = -1;
        public Value Canonical, LastSent; public bool HasCanonical, AwaitingSeed; public ushort Epoch;
        public byte Actor, ReportActor = Ownership.NoOwner; public ushort ReportEpoch; public uint LastReport, Revision, LastBarrier, LocalSequence;
        public uint SeenRevision; public double NextSend;
    }
    sealed class SavedState
    { public PlayMakerFSM Fsm; public FsmState State; public FsmStateAction[] Original; }
    sealed class IncrementGuard(OdometerSync owner, Counter counter, FsmStateAction original, bool everyFrame) : FsmStateAction
    {
        public FsmStateAction Original => original;
        bool entered;
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        void Complete() { if (original.Finished) Finish(); }
        public override void OnEnter()
        {
            entered = owner.MayAdvance(counter);
            if (entered) { original.OnEnter(); Complete(); }
            else if (!everyFrame) Finish();
        }
        public override void OnUpdate()
        {
            if (!owner.MayAdvance(counter)) { entered = false; return; }
            if (!entered) { entered = true; original.OnEnter(); Complete(); }
            original.OnUpdate(); Complete();
        }
        public override void OnLateUpdate() { if (entered && owner.MayAdvance(counter)) { original.OnLateUpdate(); Complete(); } }
        public override void OnExit() { if (entered) original.OnExit(); entered = false; }
    }
    readonly List<Counter> counters = new();
    readonly Dictionary<uint, Counter> byVehicle = new();
    readonly List<SavedState> savedStates = new();
    Session session; bool ready; double discoverAt, nextSnapshot, barrierRetry; uint barrier, barrierSerial;
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Rejected { get; private set; }
    public string DebugStatus => "Пробег: счётчиков=" + counters.Count + "; передано=" + Sent + "; принято=" + Applied + "; отклонено=" + Rejected;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    static uint Next(ref uint value) { value++; if (value == 0) value++; return value; }
    public void Attach(Session value)
    {
        Detach(); session = value; session.MessageReceived += Receive;
        objects.PhysicsWriterFreezing += Freezing; objects.PhysicsWriterPreparing += Preparing;
        Sent = Applied = Rejected = 0;
    }
    public void Detach()
    {
        if (session != null) session.MessageReceived -= Receive;
        objects.PhysicsWriterFreezing -= Freezing; objects.PhysicsWriterPreparing -= Preparing;
        Cleanup(); session = null;
    }
    public void OnLevelLoaded() => Cleanup();
    public void OnGameReady() { if (session == null) return; ready = true; Discover(); }
    void Cleanup()
    {
        for (int i = savedStates.Count - 1; i >= 0; i--)
        {
            var saved = savedStates[i]; if (saved.Fsm == null) continue;
            var active = saved.State.ActiveActions;
            for (int j = 0; j < active.Count; j++) if (active[j] is IncrementGuard guard)
            { var original = guard.Original; original.Active = guard.Active; original.Entered = guard.Entered; original.Finished = guard.Finished; active[j] = original; }
            saved.State.Actions = saved.Original;
        }
        savedStates.Clear(); counters.Clear(); byVehicle.Clear(); ready = false; discoverAt = nextSnapshot = barrierRetry = 0; barrier = barrierSerial = 0;
    }
    bool MayAdvance(Counter c) => !Active || c.HasCanonical && !c.AwaitingSeed && objects.IsPhysicsWriterReady(c.Vehicle) && objects.EffectivePhysicsWriter(c.Vehicle) == session.LocalSlot;
    static string Relative(string name) => name == "GIFU(750/450psi)" ? "Dashboard/Odometer" : name == "HAYOSIKO(1500kg, 250)" ? "Odometer" :
        name == "KEKMET(350-400psi)" ? "Dashboard/HourMeter" : name == "SATSUMA(557kg, 248)" ? "Gauges/Odometer" : null;
    void Discover()
    {
        if (!Active) return;
        foreach (var vehicle in registry.Objects)
        {
            if (vehicle.Go == null || !vehicle.IsVehicle || byVehicle.ContainsKey(vehicle.Id)) continue;
            string relative = Relative(vehicle.Go.name); if (relative == null) continue;
            Transform anchor = vehicle.Go.transform;
            if (vehicle.Go.name == "SATSUMA(557kg, 248)")
            {
                anchor = null;
                foreach (var part in registry.Objects) if (part.Go != null && part.Go.name == "dashboard meters(Clone)")
                { anchor = part.Go.transform; if (part.Go.activeSelf) break; }
            }
            var target = anchor == null ? null : anchor.Find(relative); if (target == null) continue;
            PlayMakerFSM fsm = null; foreach (var candidate in target.GetComponents<PlayMakerFSM>()) if (candidate.FsmName == "Data") { fsm = candidate; break; }
            if (fsm == null || !fsm.Fsm.Started) continue;
            byte kind = (byte)(vehicle.Go.name == "KEKMET(350-400psi)" ? 1 : 0);
            var vars = fsm.FsmVariables; var reading = vars.FindFsmInt(kind == 1 ? "HoursReading" : "OdometerReading");
            var partValue = vars.FindFsmFloat(kind == 1 ? "Seconds" : "Odo"); var limit = kind == 1 ? vars.FindFsmFloat("SecondsTarget") : null;
            if (reading == null || partValue == null || kind == 1 && limit == null || fsm.GetState("Save game") == null) continue;
            var c = new Counter { Vehicle = vehicle, Fsm = fsm, Reading = reading, Part = partValue, Target = limit,
                Numbers = vars.FindFsmString("Numbers"), Rotation = vars.FindFsmFloat(kind == 1 ? "HoursRot" : "KmRot"),
                Canonical = new Value { Kind = kind }, Epoch = vehicle.Owner.Seq, Actor = objects.EffectivePhysicsWriter(vehicle), Digits = new Transform[kind == 1 ? 5 : 6] };
            string[] names = kind == 1 ? new[] { "000001", "000010", "000100", "001000", "010000" } : new[] { "000001", "000010", "000100", "001000", "010000", "100000" };
            for (int i = 0; i < names.Length; i++) c.Digits[i] = target.Find(names[i]);
            if (session.IsHost) { if (!Capture(c, out var initial)) continue; c.Canonical = initial; c.HasCanonical = true; c.Revision = 1; }
            byVehicle.Add(vehicle.Id, c); counters.Add(c); Guard(c);
        }
    }
    static bool Persisted(Counter c, string name) => name == c.Part.Name || name == c.Reading.Name || c.Target != null && name == c.Target.Name;
    void Guard(Counter c)
    {
        foreach (var state in c.Fsm.FsmStates)
        {
            FsmStateAction[] changed = null;
            for (int i = 0; i < state.Actions.Length; i++)
            {
                var action = state.Actions[i]; bool guard = false, everyFrame = false;
                if (action is FloatAdd add) { guard = Persisted(c, add.floatVariable.Name); everyFrame = add.everyFrame; }
                else if (action is IntAdd integer) { guard = Persisted(c, integer.intVariable.Name); everyFrame = integer.everyFrame; }
                else if (action is SetFloatValue set) { guard = Persisted(c, set.floatVariable.Name); everyFrame = set.everyFrame; }
                else if (action is FloatOperator op) { guard = Persisted(c, op.storeResult.Name); everyFrame = op.everyFrame; }
                if (!guard) continue;
                if (changed == null) { savedStates.Add(new SavedState { Fsm = c.Fsm, State = state, Original = state.Actions }); changed = (FsmStateAction[])state.Actions.Clone(); }
                var replacement = new IncrementGuard(this, c, action, everyFrame) { Enabled = action.Enabled }; replacement.Init(state);
                replacement.Active = action.Active; replacement.Entered = action.Entered; replacement.Finished = action.Finished; changed[i] = replacement;
                var active = state.ActiveActions; for (int j = 0; j < active.Count; j++) if (ReferenceEquals(active[j], action)) active[j] = replacement;
            }
            if (changed != null) state.Actions = changed;
        }
    }
    static bool Capture(Counter c, out Value state)
    { state = new Value { Kind = c.Canonical.Kind, Reading = c.Reading.Value, Part = c.Part.Value, Target = c.Target == null ? 0 : c.Target.Value }; return state.Valid; }
    static void Apply(Counter c)
    {
        if (!c.HasCanonical || c.Fsm == null) return;
        c.Reading.Value = c.Canonical.Reading; c.Part.Value = c.Canonical.Part; if (c.Target != null) c.Target.Value = c.Canonical.Target;
        if (c.Numbers != null && c.NumberReading != c.Canonical.Reading) { c.NumberReading = c.Canonical.Reading; c.Numbers.Value = c.NumberReading.ToString(CultureInfo.InvariantCulture); }
        if (c.Rotation != null) c.Rotation.Value = c.Canonical.Kind == 0 ? c.Canonical.Part / -27.777769088745117f : c.Canonical.Part * -1.2f;
        Digits(c);
    }
    internal static float DigitAngle(Value value, int digit)
    {
        if (digit == 0) return value.Kind == 0 ? value.Part / -27.777769088745117f : value.Part * -1.2f;
        int at = (value.Kind == 0 ? 5 : 4) - digit, divisor = 1, length = 1;
        while (value.Reading / divisor >= 10) { divisor *= 10; length++; }
        if (at < 0 || at >= length) return 0;
        for (int i = 0; i < at; i++) divisor /= 10;
        return -(value.Reading / divisor % 10) * 36;
    }
    static void Digits(Counter c)
    { for (int i = 0; i < c.Digits.Length; i++) if (c.Digits[i] != null) c.Digits[i].localRotation = Quaternion.Euler(DigitAngle(c.Canonical, i), 0, 0); }
    void Send(Packet p, Connection to = null)
    {
        var writer = session.BeginMessage(Message); WritePacket(writer, p); if (writer.Overflow) { Rejected++; return; }
        if (to != null) session.Send(to, Channel.Control); else if (session.IsHost) session.Broadcast(Channel.Control); else session.Send(session.HostConnection, Channel.Control); Sent++;
    }
    void SendSnapshot(Counter c, uint ack = 0, Connection to = null)
    {
        if (!c.HasCanonical) return;
        Send(new Packet { Mode = Snapshot, Vehicle = c.Vehicle.Id, Actor = c.Actor, Epoch = c.Epoch, Sequence = Next(ref c.Revision), Barrier = ack, State = c.Canonical }, to);
    }
    void CaptureLocal(Counter c, bool force, uint ack = 0)
    {
        if (!Capture(c, out var value)) return;
        if (value.Progress + .05 < c.Canonical.Progress) { Apply(c); Rejected++; return; }
        if (session.IsHost)
        {
            bool changed = !c.HasCanonical || !value.Same(c.Canonical); c.Canonical = value; c.HasCanonical = true;
            c.Actor = objects.EffectivePhysicsWriter(c.Vehicle); c.Epoch = c.Vehicle.Owner.Seq;
            if (changed || force) SendSnapshot(c, ack);
        }
        else if (force || !value.Same(c.LastSent))
        {
            c.LastSent = value;
            Send(new Packet { Mode = Report, Vehicle = c.Vehicle.Id, Actor = session.LocalSlot, Epoch = c.Vehicle.Owner.Seq,
                Sequence = Next(ref c.LocalSequence), Barrier = ack, State = value });
        }
    }
    void Freezing(NetObject vehicle)
    {
        if (!Active || !byVehicle.TryGetValue(vehicle.Id, out var c) || objects.EffectivePhysicsWriter(vehicle) != session.LocalSlot || !c.HasCanonical) return;
        // Synchronous Control report must precede the core revoke acknowledgement.
        CaptureLocal(c, true);
    }
    void Preparing(NetObject vehicle, byte writer, ushort epoch)
    {
        if (!Active || !byVehicle.TryGetValue(vehicle.Id, out var c)) return;
        if (writer == Ownership.NoOwner) writer = 0;
        c.LastBarrier = 0;
        if (session.IsHost)
        {
            c.Actor = writer; c.Epoch = epoch; c.AwaitingSeed = false;
            // Core publishes the ownership grant after this callback on the same ordered channel.
            SendSnapshot(c);
        }
        else c.AwaitingSeed = writer == session.LocalSlot && (!c.HasCanonical || c.Epoch != epoch);
        Apply(c);
    }
    public void Update()
    {
        if (!Active) return;
        if (session.Now >= discoverAt) { discoverAt = session.Now + 1; Discover(); }
        bool full = session.Now >= nextSnapshot; if (full) nextSnapshot = session.Now + 1;
        foreach (var c in counters)
        {
            if (MayAdvance(c) && session.Now >= c.NextSend) { c.NextSend = session.Now + Interval; CaptureLocal(c, full); }
            else if (session.IsHost && full) SendSnapshot(c);
        }
    }
    public void LateUpdate()
    {
        if (!Active) return;
        foreach (var c in counters) if (!MayAdvance(c)) Apply(c);
    }
    void Receive(Connection from, MessageType type, BitReader reader)
    {
        if (type != Message || !Active) return;
        if (!TryReadPacket(reader, out var p)) { Rejected++; return; }
        if (p.Mode == FlushRequest)
        {
            if (session.IsHost || from != session.HostConnection) { Rejected++; return; }
            foreach (var c in counters) if (MayAdvance(c)) CaptureLocal(c, true, p.Barrier);
            return;
        }
        if (!byVehicle.TryGetValue(p.Vehicle, out var counter) || p.State.Kind != counter.Canonical.Kind) { Rejected++; return; }
        if (p.Mode == Report)
        {
            if (!session.IsHost || from == null || !from.Established || p.Actor != from.Slot ||
                !AcceptReport(from.Slot, objects.EffectivePhysicsWriter(counter.Vehicle), p.Epoch, counter.Vehicle.Owner.Seq,
                    p.Sequence, counter.ReportActor, counter.ReportEpoch, counter.LastReport, p.State, counter.Canonical)) { Rejected++; return; }
            counter.Canonical = p.State; counter.HasCanonical = true; counter.Actor = p.Actor; counter.Epoch = p.Epoch;
            counter.ReportActor = p.Actor; counter.ReportEpoch = p.Epoch; counter.LastReport = p.Sequence;
            if (p.Barrier == barrier) counter.LastBarrier = barrier;
            Apply(counter); SendSnapshot(counter, p.Barrier); Applied++; return;
        }
        if (session.IsHost || from != session.HostConnection || p.Sequence <= counter.SeenRevision) { Rejected++; return; }
        bool ownLive = counter.HasCanonical && !counter.AwaitingSeed && counter.Epoch == p.Epoch && p.Actor == session.LocalSlot &&
            objects.IsPhysicsWriterReady(counter.Vehicle) && objects.EffectivePhysicsWriter(counter.Vehicle) == session.LocalSlot;
        counter.SeenRevision = p.Sequence; counter.Canonical = p.State; counter.HasCanonical = true; counter.Actor = p.Actor; counter.Epoch = p.Epoch;
        if (counter.AwaitingSeed && p.Epoch == counter.Vehicle.Owner.Seq) counter.AwaitingSeed = false;
        if (!ownLive) Apply(counter); Applied++;
    }
    public bool PrepareNativeSave()
    {
        if (!Active || !session.IsHost) return true;
        bool external = false;
        foreach (var c in counters)
        {
            if (!c.HasCanonical || c.Epoch != c.Vehicle.Owner.Seq || objects.EffectivePhysicsWriter(c.Vehicle) == session.LocalSlot && !objects.IsPhysicsWriterReady(c.Vehicle)) return false;
            if (objects.EffectivePhysicsWriter(c.Vehicle) != session.LocalSlot) external = true;
        }
        if (external && barrier == 0) { barrier = Next(ref barrierSerial); barrierRetry = 0; }
        bool complete = true;
        foreach (var c in counters) if (objects.EffectivePhysicsWriter(c.Vehicle) != session.LocalSlot && c.LastBarrier != barrier) complete = false;
        if (!complete)
        {
            if (session.Now >= barrierRetry) { barrierRetry = session.Now + .25; Send(new Packet { Mode = FlushRequest, Barrier = barrier }); }
            return false;
        }
        foreach (var c in counters) { if (MayAdvance(c)) CaptureLocal(c, false); Apply(c); }
        barrier = 0; foreach (var c in counters) c.LastBarrier = 0; return true;
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus);
        writer.WriteLine("vehicleId\twriter\tepoch\tready\tawaitingSeed\tkind\tcanonicalReading\tcanonicalPart\tcanonicalTarget\tnativeReading\tnativePart\tnativeTarget\tstate");
        foreach (var c in counters) writer.WriteLine(c.Vehicle.Id + "\t" + objects.EffectivePhysicsWriter(c.Vehicle) + "\t" + c.Vehicle.Owner.Seq + "\t" + objects.IsPhysicsWriterReady(c.Vehicle) + "\t" + c.AwaitingSeed + "\t" + c.Canonical.Kind + "\t" + c.Canonical.Reading + "\t" + c.Canonical.Part.ToString("R", CultureInfo.InvariantCulture) + "\t" + c.Canonical.Target.ToString("R", CultureInfo.InvariantCulture) + "\t" + c.Reading.Value + "\t" + c.Part.Value.ToString("R", CultureInfo.InvariantCulture) + "\t" + (c.Target == null ? "0" : c.Target.Value.ToString("R", CultureInfo.InvariantCulture)) + "\t" + c.Fsm.ActiveStateName);
    }
}
