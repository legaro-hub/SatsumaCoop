using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// A small whitelist of native mechanisms which do not use the normal Part/Detach contract.
// A local transition stops in WaitState before it consumes a source or changes world physics.
// Only a host decision may enter the original native action. Counts/charge remain host-native.
sealed class MechanismSync(ObjectRegistry registry, ObjectSync objects)
{
    const string WaitState = "SATSUMACOOP_MECHANISM_WAIT";
    const string EjectWaitState = "SATSUMACOOP_DISKETTE_WAIT";
    const string EjectGrantEvent = "SATSUMACOOP_DISKETTE_EJECT";
    const string EjectDenyEvent = "SATSUMACOOP_DISKETTE_STAY";
    const string EjectTestEvent = "SATSUMACOOP_DISKETTE_TEST";
    const string GrantEvent = "SATSUMACOOP_MECHANISM_GRANT";
    const string DenyEvent = "SATSUMACOOP_MECHANISM_DENY";
    const string TestEvent = "SATSUMACOOP_MECHANISM_TEST";
    const string PhaseEvent = "SATSUMACOOP_MECHANISM_PHASE_";
    const int MaxProfiles = 128, MaxClaims = 4096, MaxDeferred = 32;
    static readonly string[] ChargerPhases = { "Charge", "Done", "No elec", "Remove battery" };
    enum Kind : byte { Fuse = 1, Insert = 2, Charger = 3, Eject = 4, Diskette = 5 }
    sealed class TransitionFlag { public FsmTransition Transition; public string Target; }
    sealed class ActionFlag { public FsmStateAction Action; public bool Enabled; public ActiveActionPause Pause; }
    sealed class Commit
    {
        public uint Sequence, Source, Revision;
        public byte Actor, Count;
        public float Charge;
        public int Phase = -1;
    }
    sealed class Profile
    {
        public uint Id, Revision, Pending, ConnectedSource;
        public uint CanonicalDisketteSource, AttemptDisketteSource;
        public GameObject DiskettePivot;
        public Kind Kind;
        public PlayMakerFSM Fsm;
        public string Entry, Cancel;
        public FsmGameObject Source;
        public FsmBool DisketteIn;
        public bool Busy, Ejecting, PendingEject, Warned;
        public double BusySince;
        public FsmInt Count;
        public FsmFloat Charge;
        public int Capacity;
        public float RemoveThreshold = 1;
        public bool Applying, Executing;
        public double PendingUntil;
        public readonly List<TransitionFlag> Transitions = new();
        public readonly List<ActionFlag> Disabled = new();
        public readonly Queue<Commit> Deferred = new();
        public int CanonicalCount;
        public float CanonicalCharge;
    }
    sealed class Gate(MechanismSync owner, Profile profile, bool eject = false) : FsmStateAction
    {
        public override void OnEnter() { owner.Request(profile, eject); Finish(); }
    }
    readonly Dictionary<uint, Profile> profiles = new();
    readonly Dictionary<PlayMakerFSM, Profile> byFsm = new();
    readonly HashSet<PlayMakerFSM> waiting = new();
    readonly HashSet<PlayMakerFSM> phaseHooked = new();
    readonly HashSet<uint> consumed = new();
    readonly HashSet<uint> pendingConsumption = new();
    readonly Dictionary<uint, uint> charging = new();
    readonly uint[] lastIntent = new uint[Protocol.MaxPlayers];
    readonly double[] nextIntent = new double[Protocol.MaxPlayers];
    Session session;
    uint sequence;
    double nextScan;
    bool ready;
    public Func<ulong, Transform> RemoteHand { get; set; }
    public Action<Action> NativeScope { get; set; }
    public Action<PlayMakerFSM, string> SupportChanged { get; set; }
    public int Accepted { get; private set; }
    public int Rejected { get; private set; }
    public int Count => profiles.Count;
    public int PendingCount => waiting.Count;
    public string[] PendingDetails
    {
        get
        {
            var details = new List<string>();
            foreach (var fsm in waiting) if (fsm != null)
            {
                registry.TryGetFsmId(fsm, out var id);
                details.Add(registry.FsmKey(fsm) + " — ожидается нативное включение [" + id + "]");
            }
            details.Sort(StringComparer.Ordinal); return details.ToArray();
        }
    }
    bool Active => ready && session != null && session.State == SessionState.Connected;
    static bool Running(PlayMakerFSM fsm) => fsm != null && fsm.enabled && fsm.gameObject.activeInHierarchy && fsm.Fsm.Started;
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    static bool Newer(uint value, uint previous) => value != 0 && (previous == 0 || unchecked((int)(value - previous)) > 0);

    public void Attach(Session value) { Reset(); session = value; }
    public void Detach() { Reset(); session = null; }
    public void Reset()
    {
        ready = false;
        foreach (var profile in profiles.Values)
        {
            foreach (var flag in profile.Transitions) flag.Transition.ToState = flag.Target;
            foreach (var flag in profile.Disabled) { flag.Action.Enabled = flag.Enabled; flag.Pause?.Restore(); }
            if (profile.Fsm == null) continue;
            if (IsWaiting(profile)) Deny(profile);
            var states = new List<FsmState>();
            foreach (var state in profile.Fsm.Fsm.States) if (state.Name != WaitState && state.Name != EjectWaitState) states.Add(state);
            profile.Fsm.Fsm.States = states.ToArray();
            var globals = new List<FsmTransition>();
            foreach (var transition in profile.Fsm.Fsm.GlobalTransitions)
                if (transition.EventName != GrantEvent && transition.EventName != DenyEvent && transition.EventName != TestEvent &&
                    transition.EventName != EjectGrantEvent && transition.EventName != EjectDenyEvent && transition.EventName != EjectTestEvent && !transition.EventName.StartsWith(PhaseEvent, StringComparison.Ordinal)) globals.Add(transition);
            profile.Fsm.Fsm.GlobalTransitions = globals.ToArray();
        }
        profiles.Clear(); byFsm.Clear(); waiting.Clear(); consumed.Clear(); pendingConsumption.Clear(); charging.Clear();
        Array.Clear(lastIntent, 0, lastIntent.Length); Array.Clear(nextIntent, 0, nextIntent.Length);
        sequence = 0; nextScan = 0; Accepted = Rejected = 0;
    }
    public void OnGameReady() { Reset(); ready = true; }
    Kind Recognize(PlayMakerFSM fsm)
    {
        if (fsm == null) return 0;
        var name = fsm.gameObject.name;
        var key = registry.FsmKey(fsm);
        if (fsm.FsmName == "Removal" && fsm.GetState("Remove part") != null &&
            key.StartsWith("s:YARD/Building/Dynamics/FuseTable/Fusetable/Fuse", StringComparison.Ordinal) &&
            key.IndexOf("/fuseholder", StringComparison.Ordinal) >= 0 && key.EndsWith("#Removal", StringComparison.Ordinal)) return Kind.Fuse;
        if (fsm.FsmName == "Assembly" && name == "TriggerCharger" && fsm.GetState("Init") != null && fsm.GetState("Charge") != null) return Kind.Charger;
        if (fsm.FsmName == "Assembly" && key == "s:YARD/Building/BEDROOM1/COMPUTER/Computer/Meshes/386_case(xxxxx)/DiskDrive/TriggerDiskette#Assembly" &&
            fsm.GetState("Delay") != null && fsm.GetState("Diskette in") != null && fsm.GetState("Sound") != null && fsm.GetState("State 3") != null) return Kind.Diskette;
        var parent = fsm.transform.parent;
        var root = parent == null ? null : parent.parent;
        if (parent == null || root == null || parent.name != "ChangeBatteries" ||
            !(root.name.StartsWith("radio(", StringComparison.Ordinal) || root.name.StartsWith("flashlight(", StringComparison.Ordinal))) return 0;
        if (name == "Insert" && fsm.FsmName == "Assembly" && fsm.GetState("Add battery") != null) return Kind.Insert;
        if (name == "Remove" && fsm.FsmName == "Knob" && fsm.GetState("State 2") != null && fsm.GetState("Get scroll") != null) return Kind.Eject;
        return 0;
    }
    // Returns true only for the explicit whitelist. An uninitialized native action is retried later,
    // and is still reported as pending/unsupported until the hook can actually be installed.
    public bool Register(PlayMakerFSM fsm)
    {
        var kind = Recognize(fsm);
        if (kind == 0) return false;
        if (byFsm.ContainsKey(fsm)) return true;
        if (session == null || !fsm.Fsm.Started)
        {
            waiting.Add(fsm);
            SupportChanged?.Invoke(fsm, null);
            return true;
        }
        if (profiles.Count >= MaxProfiles || !registry.TryGetFsmId(fsm, out var id)) return true;
        var profile = new Profile { Id = id, Fsm = fsm, Kind = kind };
        profile.Entry = kind == Kind.Fuse ? "Remove part" : kind == Kind.Insert ? "Add battery" : kind == Kind.Eject ? "State 2" : kind == Kind.Diskette ? "Delay" : "Init";
        profile.Cancel = kind == Kind.Fuse ? "Mouse off" : kind == Kind.Insert ? "Check for Part collision" : kind == Kind.Eject ? "State 1" : kind == Kind.Diskette ? "Check for diskette" : "Check for battery";
        profile.Source = fsm.FsmVariables.FindFsmGameObject(kind == Kind.Charger ? "Battery" : kind == Kind.Diskette ? "Diskette" : "Part");
        if (kind == Kind.Diskette)
        {
            profile.DisketteIn = fsm.FsmVariables.FindFsmBool("DisketteIn");
            if (profile.Source == null || profile.DisketteIn == null)
            { SupportChanged?.Invoke(fsm, "Нативный профиль дисковода изменился: нет Diskette/DisketteIn."); return true; }
        }
        if (kind == Kind.Insert || kind == Kind.Eject)
        {
            var insert = kind == Kind.Insert ? fsm : fsm.transform.parent.Find("Insert")?.GetComponent<PlayMakerFSM>();
            profile.Count = insert?.FsmVariables.FindFsmInt("Batteries");
            profile.Capacity = fsm.transform.parent.parent.name.StartsWith("radio(", StringComparison.Ordinal) ? 10 : 4;
            foreach (var chargeFsm in fsm.transform.parent.parent.GetComponentsInChildren<PlayMakerFSM>(true))
                if (chargeFsm.FsmName == "Charge" && chargeFsm.FsmVariables.FindFsmFloat("Charge") is FsmFloat charge) { profile.Charge = charge; break; }
            if (profile.Count == null || profile.Charge == null || (kind == Kind.Insert && profile.Source == null))
            {
                waiting.Add(fsm); SupportChanged?.Invoke(fsm, "Ожидается инициализация счётчика и заряда батареек."); return true;
            }
            if (kind == Kind.Eject)
                foreach (var action in fsm.GetState("State 1").Actions)
                    if (action is FloatCompare compare && compare.float2 != null) profile.RemoveThreshold = compare.float2.Value;
            profile.CanonicalCount = profile.Count.Value; profile.CanonicalCharge = profile.Charge.Value;
        }
        if (kind == Kind.Charger && profile.Source == null) return true;
        var target = kind == Kind.Insert ? "Wait" : profile.Entry;
        var gateTransitions = new List<FsmTransition>();
        foreach (var state in fsm.FsmStates)
            foreach (var transition in state.Transitions)
                if (transition.ToState == target && state.Name != WaitState) gateTransitions.Add(transition);
        // A saved diskette also sends DISKETTEIN directly to Assemble. Gate that exact
        // alternate entry too; the host grant alone may run Delay -> Assemble.
        if (kind == Kind.Diskette)
            foreach (var transition in fsm.Fsm.GlobalTransitions)
                if (transition.EventName == "DISKETTEIN" && transition.ToState == "Assemble") gateTransitions.Add(transition);
        // PLACEBATT is a native battery callback after Init, not another user connection request.
        // Gate it too, but permit it only while the host-granted battery remains this charger's lease.
        if (kind == Kind.Charger)
            foreach (var transition in fsm.Fsm.GlobalTransitions)
                if (transition.ToState == "Init" && transition.EventName == "PLACEBATT") gateTransitions.Add(transition);
        if (gateTransitions.Count == 0 || fsm.GetState(profile.Cancel) == null)
        {
            SupportChanged?.Invoke(fsm, "Нативный профиль изменился: не найден безопасный вход действия."); return true;
        }
        var ejectTransitions = new List<FsmTransition>();
        if (kind == Kind.Diskette)
        {
            foreach (var transition in fsm.GetState("Diskette in").Transitions)
                if (transition.EventName == "EJECT" && transition.ToState == "Sound") ejectTransitions.Add(transition);
            if (ejectTransitions.Count != 1)
            { SupportChanged?.Invoke(fsm, "Нативный профиль дисковода изменился: нет безопасного извлечения."); return true; }
        }
        var wait = new FsmState(fsm.Fsm) { Name = WaitState };
        var gate = new Gate(this, profile) { Enabled = true }; gate.Init(wait);
        wait.Actions = new FsmStateAction[] { gate };
        wait.Transitions = new FsmTransition[0];
        var all = new List<FsmState>(fsm.Fsm.States) { wait };
        if (kind == Kind.Diskette)
        {
            var ejectWait = new FsmState(fsm.Fsm) { Name = EjectWaitState };
            var ejectGate = new Gate(this, profile, true) { Enabled = true }; ejectGate.Init(ejectWait);
            ejectWait.Actions = new FsmStateAction[] { ejectGate };
            ejectWait.Transitions = new FsmTransition[0]; all.Add(ejectWait);
            foreach (var transition in ejectTransitions)
            {
                profile.Transitions.Add(new TransitionFlag { Transition = transition, Target = transition.ToState }); transition.ToState = EjectWaitState;
            }
        }
        fsm.Fsm.States = all.ToArray();
        foreach (var transition in gateTransitions)
        {
            profile.Transitions.Add(new TransitionFlag { Transition = transition, Target = transition.ToState }); transition.ToState = WaitState;
        }
        fsm.AddSharedGlobalTransition(GrantEvent, profile.Entry); fsm.AddSharedGlobalTransition(DenyEvent, profile.Cancel); fsm.AddSharedGlobalTransition(TestEvent, WaitState);
        if (kind == Kind.Diskette)
        {
            fsm.AddSharedGlobalTransition(EjectGrantEvent, "Sound"); fsm.AddSharedGlobalTransition(EjectDenyEvent, "Diskette in"); fsm.AddSharedGlobalTransition(EjectTestEvent, EjectWaitState);
            foreach (var action in fsm.GetState("Assemble").Actions)
                if (action is SetParent parent && parent.parent != null) { profile.DiskettePivot = parent.parent.Value; break; }
            if (profile.DisketteIn.Value && profile.Source.Value != null)
            {
                var source = registry.Find(profile.Source.Value);
                if (source != null) { profile.ConnectedSource = source.Id; profile.CanonicalDisketteSource = source.Id; charging[source.Id] = profile.Id; }
            }
        }
        profiles[id] = profile; byFsm[fsm] = profile; waiting.Remove(fsm);
        if (!session.IsHost)
        {
            if (kind == Kind.Insert)
                foreach (var action in fsm.GetState(profile.Entry).Actions)
                    if (action is IntAdd || action is AddFsmFloat || action is SendEventByName) Disable(profile, action);
            if (kind == Kind.Eject)
                foreach (var action in fsm.GetState(profile.Entry).Actions)
                    if (action is CreateObject || action is SubtractFsmInt) Disable(profile, action);
            if (kind == Kind.Charger)
                foreach (var state in fsm.FsmStates)
                {
                    if (state.Name != "Charge" && state.Name != "Done" && state.Name != "No elec") continue;
                    foreach (var action in state.Actions)
                        if (action is FloatCompare || action is BoolTest || action is BoolAllTrue ||
                            action is FloatAdd add && add.floatVariable != null && add.floatVariable.Name == "HouseElectricityKWH") Disable(profile, action);
                }
        }
        if (kind == Kind.Charger)
        {
            for (int i = 0; i < ChargerPhases.Length; i++) fsm.AddSharedGlobalTransition(PhaseEvent + i, ChargerPhases[i]);
            if (phaseHooked.Add(fsm))
                for (int i = 0; i < ChargerPhases.Length; i++)
                {
                    var phase = i; fsm.FsmInject(ChargerPhases[i], () => OnChargerPhase(fsm, phase), index: 0);
                }
            if (Array.IndexOf(ChargerPhases, fsm.ActiveStateName) >= 0 && profile.Source.Value != null)
            {
                var source = registry.Find(profile.Source.Value);
                if (source != null) { profile.ConnectedSource = source.Id; charging[source.Id] = profile.Id; }
            }
        }
        SupportChanged?.Invoke(fsm, null);
        return true;
    }
    static void Disable(Profile profile, FsmStateAction action)
    {
        ActiveActionPause pause = null;
        foreach (var state in profile.Fsm.Fsm.States)
            if (Array.IndexOf(state.Actions, action) >= 0) { pause = ActiveActionPause.Pause(state, action); break; }
        profile.Disabled.Add(new ActionFlag { Action = action, Enabled = action.Enabled, Pause = pause }); action.Enabled = false;
    }
    void Scope(Action action) { if (NativeScope != null) NativeScope(action); else action(); }
    static bool IsWaiting(Profile profile) => profile.Fsm != null && (profile.Fsm.ActiveStateName == WaitState || profile.Fsm.ActiveStateName == EjectWaitState);
    void Deny(Profile profile)
    {
        if (profile.Fsm == null) return;
        if (profile.Kind != Kind.Diskette) { profile.Fsm.SendEvent(DenyEvent); return; }
        RestoreCanonicalDiskette(profile);
    }

    void RestoreCanonicalDiskette(Profile profile)
    {
        // Denials carry no new hardware grant. Restore only our last accepted host snapshot,
        // never the attempted source/operation or a guessed "eject means previously inserted".
        uint canonical = profile.CanonicalDisketteSource;
        var expected = canonical == 0 ? null : registry.Find(canonical);
        if (canonical != 0 && expected?.Go == null)
        {
            SupportChanged?.Invoke(profile.Fsm, "Ожидается ранее подтверждённая дискета для восстановления дисковода.");
            return;
        }
        var attempt = registry.Find(profile.AttemptDisketteSource);
        if (attempt == null && profile.Source?.Value != null) attempt = registry.Find(profile.Source.Value);
        Scope(() =>
        {
            // An old native alternate entry may have parented a rejected source. Undo only
            // that exact diskette under this drive's verified native pivot, with no new claim.
            if (attempt?.Go != null && attempt.Id != canonical && profile.DiskettePivot != null &&
                attempt.Go.transform.IsChildOf(profile.DiskettePivot.transform) &&
                !(attempt.Owner.Held && attempt.Owner.Owner != session.LocalSlot) &&
                (!charging.TryGetValue(attempt.Id, out var other) || other == profile.Id))
            {
                var use = attempt.Go.GetPlayMaker("Use");
                if (use != null && use.Fsm.Started && use.GetState("Remove part") != null)
                {
                    var flag = use.FsmVariables.FindFsmBool("DisketteInDrive"); if (flag != null) flag.Value = false;
                    if (attempt.Go.GetComponent<Rigidbody>() == null) use.SendEvent("REMOVE");
                    else attempt.Go.transform.SetParent(null, true); // Do not add a second body on repeated recovery.
                    objects.RefreshBody(attempt);
                }
            }
            profile.Busy = false; profile.Ejecting = false; profile.Deferred.Clear();
            if (profile.ConnectedSource != 0 && profile.ConnectedSource != canonical &&
                charging.TryGetValue(profile.ConnectedSource, out var previousReceiver) && previousReceiver == profile.Id) charging.Remove(profile.ConnectedSource);
            profile.ConnectedSource = canonical; profile.Source.Value = expected?.Go;
            if (canonical != 0)
            {
                charging[canonical] = profile.Id;
                var use = expected.Go.GetPlayMaker("Use");
                // A foreign held object is never taken or reparented by a local denial.
                if (!(expected.Owner.Held && expected.Owner.Owner != session.LocalSlot) && use != null && use.Fsm.Started &&
                    profile.DiskettePivot != null && (!expected.Go.transform.IsChildOf(profile.DiskettePivot.transform) || expected.Go.GetComponent<Rigidbody>() != null))
                {
                    ReleaseSourceFromHand(expected); use.SendEvent("INSERT"); objects.RefreshBody(expected);
                }
                profile.Fsm.SendEvent(EjectDenyEvent);
            }
            else
            {
                // Check for diskette does not reset these mirrors itself; native Eject does.
                profile.DisketteIn.Value = false;
                var dosGo = profile.Fsm.FsmVariables.FindFsmGameObject("DOS")?.Value;
                var dos = dosGo == null ? null : dosGo.GetPlayMaker("Typer");
                if (dos != null && dos.Fsm.Started)
                {
                    var inside = dos.FsmVariables.FindFsmBool("DisketteIn"); if (inside != null) inside.Value = false;
                    var disk = dos.FsmVariables.FindFsmGameObject("Diskette"); if (disk != null) disk.Value = null;
                    var contents = dos.FsmVariables.FindFsmString("DisketteContents"); if (contents != null) contents.Value = "";
                }
                var sensor = profile.Fsm.GetComponent<SphereCollider>(); if (sensor != null) sensor.enabled = true;
                profile.Fsm.SendEvent(DenyEvent);
            }
            profile.DisketteIn.Value = canonical != 0;
        });
    }

    void Request(Profile profile, bool eject)
    {
        if (profile.Pending != 0) return;
        profile.PendingEject = eject;
        if (profile.Kind == Kind.Diskette)
            profile.AttemptDisketteSource = profile.Source?.Value == null ? 0 : registry.Find(profile.Source.Value)?.Id ?? 0;
        if (!Active) { Deny(profile); return; }
        var source = profile.Source == null || profile.Kind == Kind.Fuse || profile.Kind == Kind.Eject || profile.Kind == Kind.Diskette && eject ? null : registry.Find(profile.Source.Value);
        if (profile.Kind == Kind.Charger && profile.ConnectedSource != 0 && source != null && source.Id == profile.ConnectedSource)
        {
            Enter(profile, new Commit { Source = source.Id }); return;
        }
        if (profile.Pending != 0) return;
        if (sequence == uint.MaxValue) { Rejected++; Deny(profile); return; }
        var request = new Commit { Sequence = ++sequence, Source = source == null ? 0 : source.Id, Actor = session.LocalSlot };
        profile.Pending = request.Sequence; profile.PendingUntil = session.Now + 12;
        if (session.IsHost) Decide(profile, request);
        else
        {
            var w = session.BeginMessage(MessageType.MechanismAction); WriteRequest(w, profile.Id, request.Sequence, request.Source);
            if (!session.Send(session.HostConnection, Channel.Control)) { profile.Pending = 0; Deny(profile); }
        }
    }
    static void WriteRequest(BitWriter w, uint id, uint request, uint source)
    {
        w.WriteByte(0); w.WriteUInt(id); w.WriteUInt(request); w.WriteUInt(source);
    }
    // Fixed-size packets; no caller-provided event/state/field name or object graph is accepted.
    public static bool TryReadPacket(BitReader r, out byte mode, out uint id, out uint request, out uint source, out byte actor,
        out uint revision, out bool accepted, out byte count, out float charge, out byte phase)
    {
        mode = r.ReadByte(); id = r.ReadUInt(); request = source = revision = 0; actor = count = phase = 0; charge = 0; accepted = false;
        if (mode == 0) { request = r.ReadUInt(); source = r.ReadUInt(); }
        else if (mode == 1)
        {
            request = r.ReadUInt(); source = r.ReadUInt(); actor = r.ReadByte(); revision = r.ReadUInt(); accepted = r.ReadBool(); count = r.ReadByte(); charge = r.ReadFloat();
        }
        else if (mode == 2) { revision = r.ReadUInt(); phase = r.ReadByte(); source = r.ReadUInt(); }
        else return false;
        return !r.Overflow && r.RemainingBits <= 7 && id != 0 &&
            (mode != 0 || request != 0) &&
            (mode != 1 || request != 0 && actor < Protocol.MaxPlayers && count <= 10 && Finite(charge) && charge >= 0 && charge <= 1 && (!accepted || revision != 0)) &&
            (mode != 2 || revision != 0 && phase < ChargerPhases.Length);
    }
    public void Receive(Connection from, BitReader r)
    {
        if (!Active || from == null || !from.Established) return;
        if (!TryReadPacket(r, out var mode, out var id, out var request, out var source, out var actor, out var revision, out var accepted, out var count, out var charge, out var phase)) { Rejected++; return; }
        if (!profiles.TryGetValue(id, out var profile))
        {
            if (mode == 0 && session.IsHost && from.Slot < Protocol.MaxPlayers && Newer(request, lastIntent[from.Slot]) && session.Now >= nextIntent[from.Slot])
            {
                lastIntent[from.Slot] = request; nextIntent[from.Slot] = session.Now + .05;
                SendDecision(new Profile { Id = id }, new Commit { Sequence = request, Source = source, Actor = from.Slot }, false);
            }
            Rejected++; return;
        }
        if (mode == 0)
        {
            if (!session.IsHost || from.Slot >= Protocol.MaxPlayers || !Newer(request, lastIntent[from.Slot])) { Rejected++; return; }
            lastIntent[from.Slot] = request;
            if (session.Now < nextIntent[from.Slot]) { Reject(profile, new Commit { Sequence = request, Source = source, Actor = from.Slot }); return; }
            nextIntent[from.Slot] = session.Now + .05;
            Decide(profile, new Commit { Sequence = request, Source = source, Actor = from.Slot });
        }
        else
        {
            if (session.IsHost || from != session.HostConnection) { Rejected++; return; }
            bool ownDecision = mode == 1 && profile.Pending != 0 && profile.Pending == request && actor == session.LocalSlot;
            if (ownDecision) profile.Pending = 0;
            if (mode == 1 && !accepted) { if (ownDecision && IsWaiting(profile)) Deny(profile); Rejected++; return; }
            if (!Newer(revision, profile.Revision) || mode == 2 && profile.Kind != Kind.Charger || count > profile.Capacity && profile.Capacity != 0 ||
                mode == 1 && (profile.Kind == Kind.Fuse || profile.Kind == Kind.Eject) && source != 0 ||
                mode == 1 && (profile.Kind == Kind.Fuse || profile.Kind == Kind.Charger) && (count != 0 || charge != 0) ||
                mode == 1 && (profile.Kind == Kind.Insert || profile.Kind == Kind.Charger) && source == 0 ||
                mode == 1 && profile.Kind == Kind.Diskette && (source == 0 || count > 1 || charge != 0)) { Rejected++; return; }
            profile.Revision = revision;
            if (mode == 1 && profile.Kind == Kind.Diskette) profile.CanonicalDisketteSource = count == 0 ? source : 0;
            var commit = new Commit { Sequence = request, Source = source, Actor = actor, Revision = revision, Count = count, Charge = charge, Phase = mode == 2 ? phase : -1 };
            if (mode == 1 && profile.Kind == Kind.Insert) ConsumeSource(source);
            if (profile.Count != null) { profile.CanonicalCount = count; profile.CanonicalCharge = charge; profile.Count.Value = count; profile.Charge.Value = charge; }
            QueueOrEnter(profile, commit); Accepted++;
        }
    }
    bool Near(byte actor, Transform target)
    {
        Transform hand = null;
        if (actor == session.LocalSlot)
        {
            var player = GameObject.Find("PLAYER"); if (player != null) hand = player.transform;
        }
        else if (actor < session.Players.Length && session.Players[actor] != null && RemoteHand != null) hand = RemoteHand(session.Players[actor].Id);
        return hand != null && target != null && (hand.position - target.position).sqrMagnitude <= 16;
    }
    bool ValidSource(Profile profile, Commit request, out NetObject source)
    {
        source = registry.Find(request.Source);
        if (source == null || source.Go == null || source.Go.GetPlayMaker("Use") is not PlayMakerFSM use || !use.Fsm.Started) return false;
        var name = source.Go.name;
        bool correct = profile.Kind == Kind.Insert ? name.StartsWith("r20 battery(", StringComparison.Ordinal) :
            profile.Kind == Kind.Diskette ? name.StartsWith("diskette(", StringComparison.Ordinal) &&
                use.FsmVariables.FindFsmBool("DisketteInDrive") is FsmBool inside && !inside.Value &&
                use.GetState("State 1") != null && use.GetState("Remove part") != null : name.StartsWith("battery(", StringComparison.Ordinal);
        bool held = source.Owner.Owner == request.Actor && source.Owner.Held;
        if (objects.WasRecentlyHeld(source, request.Actor, 1)) held = true;
        if (request.Actor == session.LocalSlot && objects.WasRecentlyHeldLocally(source)) held = true;
        return correct && held && source.Go.activeInHierarchy && (source.Go.transform.position - profile.Fsm.transform.position).sqrMagnitude <= 9 &&
            !consumed.Contains(source.Id) && (!charging.TryGetValue(source.Id, out var receiver) || receiver == profile.Id);
    }
    void Decide(Profile profile, Commit request)
    {
        bool allowed = Running(profile.Fsm) && Near(request.Actor, profile.Fsm.transform) && !profile.Executing &&
            profile.Deferred.Count == 0 && !profile.Busy && profile.Revision < uint.MaxValue;
        NetObject source = null;
        if (profile.Kind == Kind.Fuse || profile.Kind == Kind.Eject) allowed &= request.Source == 0;
        else if (profile.Kind == Kind.Diskette && request.Source == 0)
        {
            source = registry.Find(profile.ConnectedSource);
            allowed &= profile.DisketteIn.Value && source?.Go != null && profile.Source.Value == source.Go;
            if (source != null) request.Source = source.Id;
            request.Count = 1; // Fixed diskette operation marker: 0 insert, 1 eject.
        }
        else
        {
            allowed &= ValidSource(profile, request, out source);
            if (profile.Kind == Kind.Diskette) allowed &= !profile.DisketteIn.Value && profile.ConnectedSource == 0 && charging.Count < MaxProfiles;
        }
        if (profile.Kind == Kind.Insert) allowed &= profile.Count.Value >= 0 && profile.Count.Value < profile.Capacity && consumed.Count < MaxClaims;
        if (profile.Kind == Kind.Eject) allowed &= profile.Count.Value > 0 && profile.Count.Value <= profile.Capacity &&
            Finite(profile.Charge.Value) && profile.Charge.Value < profile.RemoveThreshold;
        if (profile.Kind == Kind.Charger) allowed &= profile.ConnectedSource == 0 && charging.Count < MaxProfiles;
        if (!allowed) { Reject(profile, request); return; }
        if (profile.Kind == Kind.Insert) consumed.Add(source.Id);
        if (profile.Kind == Kind.Charger || profile.Kind == Kind.Diskette && request.Count == 0) { profile.ConnectedSource = source.Id; charging[source.Id] = profile.Id; }
        profile.Revision++; request.Revision = profile.Revision;
        if (profile.Kind == Kind.Diskette) profile.CanonicalDisketteSource = request.Count == 0 ? request.Source : 0;
        profile.Executing = true;
        try
        {
            Enter(profile, request);
            if (profile.Count != null)
            {
                request.Count = (byte)Math.Max(0, Math.Min(profile.Capacity, profile.Count.Value));
                request.Charge = Finite(profile.Charge.Value) ? Mathf.Clamp01(profile.Charge.Value) : 0;
                profile.CanonicalCount = request.Count; profile.CanonicalCharge = request.Charge;
            }
        }
        finally { profile.Executing = false; }
        if (profile.Pending == request.Sequence && request.Actor == session.LocalSlot) profile.Pending = 0;
        SendDecision(profile, request, true); Accepted++;
    }
    void Reject(Profile profile, Commit request)
    {
        if (request.Actor == session.LocalSlot && profile.Pending == request.Sequence)
        {
            profile.Pending = 0; if (IsWaiting(profile)) Deny(profile);
        }
        SendDecision(profile, request, false); Rejected++;
    }
    void SendDecision(Profile profile, Commit request, bool accepted)
    {
        var w = session.BeginMessage(MessageType.MechanismAction);
        w.WriteByte(1); w.WriteUInt(profile.Id); w.WriteUInt(request.Sequence); w.WriteUInt(request.Source); w.WriteByte(request.Actor);
        w.WriteUInt(profile.Revision); w.WriteBool(accepted); w.WriteByte(request.Count); w.WriteFloat(request.Charge);
        session.Broadcast(Channel.Control);
    }
    void ConsumeSource(uint id)
    {
        var source = registry.Find(id);
        if (source?.Go == null) return;
        var use = source.Go.GetPlayMaker("Use");
        if (use != null && use.Fsm.Started)
        {
            ReleaseSourceFromHand(source);
            Scope(() => use.SendEvent("GARBAGE"));
            objects.RefreshBody(source);
            pendingConsumption.Remove(id);
        }
        else if (pendingConsumption.Count < 128) pendingConsumption.Add(id);
    }
    // R20 consumption and diskette mounting remove the body without exiting native PickUp.
    // Drop this exact source while its Rigidbody still exists, then permit native consumption.
    void ReleaseSourceFromHand(NetObject source)
    {
        if (source?.Go == null) return;
        var player = GameObject.Find("PLAYER");
        var hand = player == null ? null : player.transform.Find("Pivot/AnimPivot/Camera/FPSCamera/1Hand_Assemble/Hand");
        var pickup = hand == null ? null : hand.gameObject.GetPlayMaker("PickUp");
        if (pickup != null && pickup.Fsm.Started && pickup.FsmVariables.FindFsmGameObject("PickedObject")?.Value == source.Go)
            pickup.SendEvent("DROP_PART");
        objects.ReleaseWithoutPose(source);
        objects.TakeOutOfProxy(source);
    }

    void QueueOrEnter(Profile profile, Commit commit)
    {
        if (CanEnter(profile, commit) && profile.Deferred.Count == 0) Enter(profile, commit);
        else if (profile.Deferred.Count < MaxDeferred) profile.Deferred.Enqueue(commit);
        else { Rejected++; SupportChanged?.Invoke(profile.Fsm, "Переполнена очередь отложенных действий механизма."); }
    }
    bool CanEnter(Profile profile, Commit commit)
    {
        if (!Running(profile.Fsm) || profile.Busy) return false;
        if (profile.Kind == Kind.Diskette)
        {
            var diskette = registry.Find(commit.Source);
            var use = diskette?.Go == null ? null : diskette.Go.GetPlayMaker("Use");
            return use != null && use.Fsm.Started;
        }
        if (profile.Kind != Kind.Charger || commit.Phase < 0) return true;
        return profile.Fsm.ActiveStateName != "Init" && profile.Fsm.ActiveStateName != "Minus";
    }
    void Enter(Profile profile, Commit commit)
    {
        if (profile.Fsm == null) return;
        profile.Applying = true;
        try
        {
            Scope(() =>
            {
                if (profile.Kind == Kind.Diskette)
                {
                    var diskette = registry.Find(commit.Source);
                    var use = diskette?.Go == null ? null : diskette.Go.GetPlayMaker("Use");
                    if (use == null || !use.Fsm.Started) { Rejected++; return; }
                    profile.Source.Value = diskette.Go;
                    profile.ConnectedSource = commit.Source; charging[commit.Source] = profile.Id;
                    ReleaseSourceFromHand(diskette);
                    profile.Ejecting = commit.Count == 1; profile.Busy = true; profile.Warned = false; profile.BusySince = session.Now;
                }
                if (profile.Kind == Kind.Charger && commit.Source != 0)
                {
                    var source = registry.Find(commit.Source);
                    if (source?.Go == null) return;
                    profile.Source.Value = source.Go; profile.ConnectedSource = commit.Source;
                }
                if (profile.Kind == Kind.Insert && profile.Source != null)
                {
                    var source = registry.Find(commit.Source); profile.Source.Value = source == null ? null : source.Go;
                    ReleaseSourceFromHand(source);
                }
                if (!session.IsHost && profile.Count != null)
                {
                    // Eject reads the old slot index before subtracting. Add reads the new index.
                    profile.Count.Value = profile.Kind == Kind.Eject ? commit.Count + 1 : commit.Count; profile.Charge.Value = commit.Charge;
                }
                if (commit.Phase >= 0) profile.Fsm.SendEvent(PhaseEvent + commit.Phase);
                else profile.Fsm.SendEvent(profile.Kind == Kind.Diskette && commit.Count == 1 ? EjectGrantEvent : GrantEvent);
                if (profile.Kind == Kind.Charger && commit.Phase == 3) profile.ConnectedSource = 0;
                if (profile.Kind == Kind.Fuse)
                {
                    if (registry.Find(profile.Fsm.gameObject) == null && profile.Fsm.gameObject.GetComponent<Rigidbody>() != null)
                        registry.AddSpawned("m:fuse:" + profile.Id, profile.Fsm.gameObject);
                    var detached = registry.Find(profile.Fsm.gameObject); if (detached != null) objects.RefreshBody(detached);
                }
                if (!session.IsHost && profile.Count != null)
                {
                    profile.Count.Value = profile.CanonicalCount; profile.Charge.Value = profile.CanonicalCharge;
                }
            });
        }
        finally { profile.Applying = false; }
    }
    void OnChargerPhase(PlayMakerFSM fsm, int phase)
    {
        if (!Active || !session.IsHost || !byFsm.TryGetValue(fsm, out var profile) || profile.Applying || profile.Executing || profile.ConnectedSource == 0 || profile.Revision == uint.MaxValue) return;
        profile.Revision++;
        var source = profile.ConnectedSource;
        var w = session.BeginMessage(MessageType.MechanismAction); w.WriteByte(2); w.WriteUInt(profile.Id); w.WriteUInt(profile.Revision); w.WriteByte((byte)phase); w.WriteUInt(source); session.Broadcast(Channel.Control);
        if (phase == 3) { charging.Remove(source); profile.ConnectedSource = 0; }
    }
    public void Update()
    {
        if (!Active) return;
        if (session.Now >= nextScan)
        {
            nextScan = session.Now + .2;
            var retry = new List<PlayMakerFSM>(waiting);
            foreach (var fsm in retry)
            {
                if (fsm == null) { waiting.Remove(fsm); continue; }
                try { Register(fsm); }
                catch (Exception ex) { waiting.Remove(fsm); Rejected++; SupportChanged?.Invoke(fsm, "Ошибка профиля механизма: " + ex.Message); }
            }
        }
        if (pendingConsumption.Count > 0)
        {
            var retrySources = new List<uint>(pendingConsumption);
            for (int i = 0; i < retrySources.Count && i < 16; i++)
            {
                var source = registry.Find(retrySources[i]);
                if (source == null || source.Go == null) pendingConsumption.Remove(retrySources[i]); else ConsumeSource(retrySources[i]);
            }
        }
        foreach (var profile in profiles.Values)
        {
            if (profile.Pending != 0 && session.Now >= profile.PendingUntil) { profile.Pending = 0; if (profile.Fsm != null && IsWaiting(profile)) Deny(profile); Rejected++; }
            if (profile.Kind == Kind.Diskette && profile.Busy && profile.Fsm != null)
            {
                var reached = profile.Ejecting ? !profile.DisketteIn.Value && profile.Fsm.ActiveStateName == "Check for diskette" :
                    profile.DisketteIn.Value && profile.Fsm.ActiveStateName == "Diskette in";
                if (reached)
                {
                    var source = registry.Find(profile.ConnectedSource);
                    if (source != null)
                    {
                        objects.RefreshBody(source);
                        if (profile.Ejecting && session.IsHost) objects.ClaimNextStep(source);
                    }
                    if (profile.Ejecting) { charging.Remove(profile.ConnectedSource); profile.ConnectedSource = 0; }
                    profile.Busy = false; SupportChanged?.Invoke(profile.Fsm, null);
                }
                else if (!profile.Warned && session.Now - profile.BusySince > 10)
                {
                    profile.Warned = true; SupportChanged?.Invoke(profile.Fsm, "Дисковод ожидает завершения нативной анимации.");
                }
            }
            while (profile.Deferred.Count > 0 && CanEnter(profile, profile.Deferred.Peek())) Enter(profile, profile.Deferred.Dequeue());
        }
    }
    public bool TryDebug(uint id, uint sourceId)
    {
        if (!Active || !profiles.TryGetValue(id, out var profile) || !Running(profile.Fsm) || profile.Pending != 0) return false;
        if (profile.Source != null && !(profile.Kind == Kind.Diskette && sourceId == 0)) { var source = registry.Find(sourceId); if (source == null && sourceId != 0) return false; profile.Source.Value = source == null ? null : source.Go; }
        var accepted = Accepted; profile.Fsm.SendEvent(profile.Kind == Kind.Diskette && sourceId == 0 ? EjectTestEvent : TestEvent); return !session.IsHost || Accepted > accepted;
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine("fsmId\tkey\tprofile\tstate\trevision\tpending\tsource\tbatteries\tcharge\tdeferred\tdisketteIn\tbusy");
        foreach (var profile in profiles.Values)
            writer.WriteLine(profile.Id + "\t" + registry.FsmKey(profile.Fsm) + "\t" + profile.Kind + "\t" + (profile.Fsm == null ? "" : profile.Fsm.ActiveStateName) + "\t" + profile.Revision + "\t" + profile.Pending + "\t" + profile.ConnectedSource + "\t" + (profile.Count == null ? "" : profile.Count.Value.ToString()) + "\t" + (profile.Charge == null ? "" : profile.Charge.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)) + "\t" + profile.Deferred.Count + "\t" + (profile.DisketteIn == null ? "" : profile.DisketteIn.Value.ToString()) + "\t" + profile.Busy);
        foreach (var fsm in waiting) { registry.TryGetFsmId(fsm, out var id); writer.WriteLine(id + "\t" + registry.FsmKey(fsm) + "\tОжидает нативную инициализацию"); }
    }
}
