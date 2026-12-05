using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Native window state is committed by the host. A native punch/collision first
// reaches a waiting state; each copy runs its own original shatter actions once.
sealed class VehicleGlassSync(ObjectRegistry registry)
{
    const string WaitBreak = "SATSUMACOOP_GLASS_WAIT_BREAK", WaitRepair = "SATSUMACOOP_GLASS_WAIT_REPAIR";
    const string GrantBreak = "SATSUMACOOP_GLASS_BREAK", GrantRepair = "SATSUMACOOP_GLASS_REPAIR", AlreadyBroken = "SATSUMACOOP_GLASS_DONE";
    const string StoreTail = "SATSUMACOOP_GLASS_STORE_TAIL";
    static readonly string[] Paths = {
        "SATSUMA(557kg, 248)/Body/Windshield", "HAYOSIKO(1500kg, 250)/LOD/Windshield",
        "GIFU(750/450psi)/LOD/WindshieldLeft", "GIFU(750/450psi)/LOD/WindshieldRight", "FERNDALE(1630kg)/Windshield",
        "STORE/LOD/GFX_Store/BreakableWindows/BreakableWindow", "STORE/LOD/GFX_Pub/BreakableWindowsPub/BreakableWindowPub"
    };
    sealed class SavedActions { public FsmState State; public FsmStateAction[] Original; }
    sealed class SavedTransition { public FsmTransition Transition; public string Original; }
    sealed class Muted { public AudioSource Audio; public bool WasMuted; public int RestoreFrame; }
    sealed class Pane
    {
        public uint Id, Revision, Pending;
        public readonly uint[] LastRequest = new uint[Protocol.MaxPlayers];
        public readonly double[] NextRequest = new double[Protocol.MaxPlayers];
        public string Path, BreakState, RepairState;
        public bool Store, Canonical, Applied, NeedsApply, Effects, Waiting, Consequences;
        public PlayMakerFSM Fsm, Punch;
        public FsmBool Flag;
        public NetObject Vehicle;
        public GameObject Intact, Collider, Fragments;
        public FsmState[] States;
        public FsmTransition[] Globals;
        public readonly List<SavedActions> Actions = new();
        public readonly List<SavedTransition> Transitions = new();
        public AudioSource[] Audio = new AudioSource[0];
        public double ApplyDeadline;
    }
    sealed class EnterAction(Action callback) : FsmStateAction { public override void OnEnter() => callback(); }
    sealed class KeepNativeObject(FsmStateAction original, Func<bool> active, Func<GameObject> target) : FsmStateAction
    {
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void OnEnter() { if (active()) { var go = target(); if (go != null) go.SetActive(false); } else original.OnEnter(); Finish(); }
    }
    readonly Dictionary<uint, Pane> panes = new();
    readonly List<Muted> muted = new();
    Session session;
    uint requestSequence;
    double nextSnapshot;
    int missing;
    bool ready;
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Rejected { get; private set; }
    public int Effects { get; private set; }
    bool Active => session != null && session.State == SessionState.Connected && Application.loadedLevelName == "GAME" && ready;
    public string DebugStatus
    {
        get { int broken = 0; foreach (var p in panes.Values) if (p.Canonical) broken++;
            return "Стекло: профилей=" + panes.Count + "; разбито=" + broken + "; не найдено=" + missing + "; отправлено=" + Sent + "; применено=" + Applied + "; эффектов=" + Effects + "; отклонено=" + Rejected; }
    }
    public void Attach(Session value) { Detach(); session = value; session.MessageReceived += OnMessage; requestSequence = 0; Sent = Applied = Rejected = Effects = 0; }
    public void Detach() { if (session != null) session.MessageReceived -= OnMessage; session = null; Restore(); }
    public void OnLevelLoaded() => Restore();
    public void OnGameReady()
    {
        if (session == null || Application.loadedLevelName != "GAME") return;
        Restore(); missing = 0;
        var all = Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM));
        for (int i = 0; i < Paths.Length; i++)
        {
            var p = new Pane { Id = Fnv.Hash32("glass:" + Paths[i]), Path = Paths[i], Store = i >= 5, BreakState = i >= 5 ? "Shatter" : "Break glass" };
            foreach (PlayMakerFSM fsm in all)
                if (fsm != null && fsm.gameObject.hideFlags == HideFlags.None && Path(fsm.transform) == p.Path && fsm.FsmName == (p.Store ? "Break" : "Data")) { p.Fsm = fsm; break; }
            if (p.Fsm == null)
            {
                // The native shop FSM destroys its own object after shattering.
                // Its saved flag lives on STORE and must still participate in
                // host snapshots when this scene starts with an absent pane.
                if (p.Store)
                {
                    p.Flag = FindStoreFlag(all, i == 5 ? "WindowStoreBroken" : "WindowPubBroken");
                    if (p.Flag != null && p.Flag.Value)
                    {
                        p.Canonical = p.Applied = true; p.Revision = session.IsHost ? 1u : 0u;
                        panes.Add(p.Id, p); continue;
                    }
                }
                missing++; continue;
            }
            try
            {
                if (!p.Fsm.Fsm.Initialized) p.Fsm.Fsm.Init(p.Fsm);
                p.Vehicle = registry.Find(p.Fsm.transform.root.gameObject);
                if (p.Fsm.GetState(p.BreakState) == null) throw new InvalidOperationException("Не найдено штатное состояние разбивания.");
                if (p.Store)
                {
                    if (p.Fsm.GetState("State 1") == null || p.Fsm.GetState("Destroy") == null || p.Fsm.GetState("State 3") == null) throw new InvalidOperationException("Изменился профиль витрины.");
                    foreach (var action in p.Fsm.GetState(p.BreakState).Actions)
                        if (action is SetFsmBool flag && (flag.variableName.Value == "WindowStoreBroken" || flag.variableName.Value == "WindowPubBroken"))
                        { var target = p.Fsm.Fsm.GetOwnerDefaultTarget(flag.gameObject); p.Flag = target?.GetPlayMaker(flag.fsmName.Value)?.FsmVariables.FindFsmBool(flag.variableName.Value); }
                    p.Punch = p.Fsm.gameObject.GetPlayMaker("Use");
                    foreach (var action in p.Fsm.GetState(p.BreakState).Actions)
                        if (action is ActivateGameObject closed && !closed.activate.Value && !closed.activate.UseVariable)
                        { p.Intact = p.Fsm.Fsm.GetOwnerDefaultTarget(closed.gameObject); break; }
                }
                else
                {
                    p.Flag = p.Fsm.FsmVariables.FindFsmBool("Damaged");
                    p.Intact = p.Fsm.FsmVariables.FindFsmGameObject("Windshield")?.Value;
                    p.Collider = p.Fsm.FsmVariables.FindFsmGameObject("Collider")?.Value;
                    p.Fragments = p.Fsm.FsmVariables.FindFsmGameObject("BrokenWindshield")?.Value;
                    if (p.Flag == null || p.Fsm.FsmVariables.FindFsmGameObject("BrokenWindshield") == null || p.Fsm.GetState("Assemble") == null) throw new InvalidOperationException("Изменился профиль лобового стекла.");
                    p.RepairState = p.Fsm.GetState("Reset") != null ? "Reset" : p.Fsm.GetState("State 1") != null ? "State 1" : null;
                    p.Punch = p.Collider == null ? null : p.Collider.GetPlayMaker("Break");
                }
                if (p.Fragments == null)
                    foreach (var action in p.Fsm.GetState(p.BreakState).Actions)
                        if (action is ActivateGameObject activate && activate.activate.Value && !activate.activate.UseVariable)
                        { p.Fragments = p.Fsm.Fsm.GetOwnerDefaultTarget(activate.gameObject); break; }
                if (p.Flag == null) throw new InvalidOperationException("Не найдено первичное штатное состояние стекла.");
                p.Audio = p.Fragments == null ? new AudioSource[0] : p.Fragments.GetComponentsInChildren<AudioSource>(true);
                p.Canonical = p.Flag.Value;
                p.Applied = p.Canonical && (p.Intact == null || !p.Intact.activeSelf);
                p.Revision = session.IsHost ? 1u : 0u; p.NeedsApply = session.IsHost && p.Canonical != p.Applied;
                panes.Add(p.Id, p); Hook(p);
            }
            catch (Exception e) { Rejected++; missing++; RestorePane(p); panes.Remove(p.Id); ModConsole.Warning("Кооператив: стекло " + p.Path + ": " + e.Message); }
        }
        ready = true; nextSnapshot = 0;
        ModConsole.Print("Кооператив: подключены штатные профили стекла. " + DebugStatus);
    }
    static FsmBool FindStoreFlag(UnityEngine.Object[] all, string name)
    {
        foreach (PlayMakerFSM fsm in all)
            if (fsm != null && fsm.FsmName == "Fuelprices" && Path(fsm.transform) == "STORE")
                return fsm.FsmVariables.FindFsmBool(name);
        return null;
    }
    void Hook(Pane p)
    {
        p.States = p.Fsm.FsmStates; p.Globals = (FsmTransition[])p.Fsm.Fsm.GlobalTransitions.Clone();
        foreach (var state in p.States)
        {
            foreach (var transition in state.Transitions) Redirect(p, transition);
            var original = state.Actions; var changed = (FsmStateAction[])original.Clone(); bool replaced = false;
            if (!p.Store && state.Name == p.BreakState)
                for (int i = 0; i < changed.Length; i++)
                    if (changed[i] is DestroyObject destroy && (destroy.gameObject.Value == p.Intact || destroy.gameObject.Value == p.Collider))
                    { var keep = new KeepNativeObject(changed[i], () => Active, () => destroy.gameObject.Value) { Enabled = changed[i].Enabled }; keep.Init(state); changed[i] = keep; replaced = true; }
            if (replaced) { p.Actions.Add(new SavedActions { State = state, Original = original }); state.Actions = changed; }
        }
        foreach (var transition in p.Fsm.Fsm.GlobalTransitions) Redirect(p, transition);
        var states = new List<FsmState>(p.States);
        AddState(p, states, WaitBreak, () => Request(p, true));
        if (p.RepairState != null) AddState(p, states, WaitRepair, () => Request(p, false));
        var done = new FsmState(p.Fsm.Fsm) { Name = AlreadyBroken, Actions = new FsmStateAction[0], Transitions = new FsmTransition[0] }; states.Add(done);
        if (p.Store)
        {
            foreach (var transition in p.Fsm.GetState(p.BreakState).Transitions)
                if (transition.ToState == "State 3") { p.Transitions.Add(new SavedTransition { Transition = transition, Original = transition.ToState }); transition.ToState = StoreTail; }
            AddState(p, states, StoreTail, () => StoreTailReached(p),
                new FsmTransition { FsmEvent = FsmEvent.GetFsmEvent("SATSUMACOOP_GLASS_SKIP_PRICE"), ToState = "Destroy" },
                new FsmTransition { FsmEvent = FsmEvent.GetFsmEvent("SATSUMACOOP_GLASS_NATIVE_PRICE"), ToState = "State 3" });
        }
        p.Fsm.Fsm.States = states.ToArray();
        p.Fsm.AddSharedGlobalTransition(GrantBreak, p.BreakState);
        p.Fsm.AddSharedGlobalTransition(AlreadyBroken, AlreadyBroken);
        p.Fsm.AddSharedGlobalTransition("SATSUMACOOP_GLASS_INTACT", p.Store ? "State 1" : "Assemble");
        if (p.RepairState != null) p.Fsm.AddSharedGlobalTransition(GrantRepair, p.RepairState);
    }
    void StoreTailReached(Pane p)
    {
        // A second break report can arrive during native Shatter's 1.7s wait.
        // Keep the first host-only price/talk consequence until this tail consumes it.
        var nativePrice = !Active || session.IsHost && p.Consequences;
        p.Consequences = false;
        p.Fsm.SendEvent(nativePrice ? "SATSUMACOOP_GLASS_NATIVE_PRICE" : "SATSUMACOOP_GLASS_SKIP_PRICE");
    }
    static void AddState(Pane p, List<FsmState> states, string name, Action enter, params FsmTransition[] transitions)
    { var state = new FsmState(p.Fsm.Fsm) { Name = name, Transitions = transitions }; var action = new EnterAction(enter) { Enabled = true }; action.Init(state); state.Actions = new FsmStateAction[] { action }; states.Add(state); }
    static void Redirect(Pane p, FsmTransition transition)
    {
        var next = transition.ToState == p.BreakState ? WaitBreak : p.RepairState != null && transition.ToState == p.RepairState ? WaitRepair : null;
        if (next != null) { p.Transitions.Add(new SavedTransition { Transition = transition, Original = transition.ToState }); transition.ToState = next; }
    }
    static bool Running(Pane p) => p.Fsm != null && p.Fsm.enabled && p.Fsm.gameObject.activeInHierarchy && p.Fsm.Fsm.Started;
    void Request(Pane p, bool broken)
    {
        if (!Active) { p.Fsm.SendEvent(broken ? GrantBreak : GrantRepair); return; }
        p.Waiting = true;
        if (session.IsHost) { Commit(p, broken, broken && !p.Flag.Value); return; }
        requestSequence++; if (requestSequence == 0) requestSequence++;
        p.Pending = requestSequence;
        var w = session.BeginMessage(MessageType.GlassRequest); WriteRequest(w, p.Id, requestSequence, broken); session.Send(session.HostConnection, Channel.Control); Sent++;
    }
    static void WriteRequest(BitWriter w, uint id, uint request, bool broken) { w.WriteUInt(id); w.WriteUInt(request); w.WriteBool(broken); }
    static void WriteState(BitWriter w, uint id, uint revision, bool broken, bool effects) { w.WriteUInt(id); w.WriteUInt(revision); w.WriteBool(broken); w.WriteBool(effects); }
    static bool TryReadRequest(BitReader r, out uint id, out uint sequence, out bool broken)
    { id = r.ReadUInt(); sequence = r.ReadUInt(); broken = r.ReadBool(); return !r.Overflow && r.RemainingBits <= 7 && id != 0 && sequence != 0; }
    static bool TryReadState(BitReader r, out uint id, out uint revision, out bool broken, out bool effects)
    { id = r.ReadUInt(); revision = r.ReadUInt(); broken = r.ReadBool(); effects = r.ReadBool(); return !r.Overflow && r.RemainingBits <= 7 && id != 0 && revision != 0 && (!effects || broken); }
    static bool Newer(uint value, uint previous) => value != 0 && (previous == 0 || unchecked((int)(value - previous)) > 0);
    void SendState(Pane p, bool effects, Connection only = null)
    {
        var w = session.BeginMessage(MessageType.GlassState); WriteState(w, p.Id, p.Revision, p.Canonical, effects);
        if (only == null) session.Broadcast(Channel.Control); else session.Send(only, Channel.Control); Sent++;
    }
    void Commit(Pane p, bool broken, bool effects)
    {
        if (!session.IsHost || !broken && p.RepairState == null) { Rejected++; return; }
        if (p.Canonical != broken) { p.Canonical = broken; p.Revision++; if (p.Revision == 0) p.Revision++; }
        else effects = false;
        if (p.Revision == 0) p.Revision = 1;
        p.NeedsApply = p.Applied != broken || p.Waiting; p.Effects = effects; p.Consequences |= effects;
        SendState(p, effects); Apply(p);
    }
    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (!Active || from == null || !from.Established) return;
        if (type == MessageType.GlassRequest)
        {
            if (!TryReadRequest(r, out var id, out var sequence, out var broken) || !session.IsHost || from.Slot >= Protocol.MaxPlayers || !panes.TryGetValue(id, out var p) || !Newer(sequence, p.LastRequest[from.Slot])) { Rejected++; return; }
            p.LastRequest[from.Slot] = sequence;
            // Repairs are world actions of the host. Native break reports can
            // originate from either peer's punch or vehicle physics; only host commits.
            if (!broken || session.Now < p.NextRequest[from.Slot]) { Rejected++; SendState(p, false, from); return; }
            p.NextRequest[from.Slot] = session.Now + .05;
            Commit(p, true, !p.Canonical);
        }
        else if (type == MessageType.GlassState)
        {
            if (!TryReadState(r, out var id, out var revision, out var broken, out var effects) || session.IsHost || from != session.HostConnection || !panes.TryGetValue(id, out var p) ||
                !Newer(revision, p.Revision) && revision != p.Revision) { Rejected++; return; }
            if (revision == p.Revision && broken != p.Canonical) { Rejected++; return; }
            var fresh = Newer(revision, p.Revision);
            p.Revision = revision; p.Canonical = broken; p.Pending = 0;
            p.NeedsApply |= p.Applied != broken || p.Waiting; p.Effects = fresh && effects; p.Consequences = false;
            Apply(p);
        }
    }
    void Apply(Pane p)
    {
        if (!p.NeedsApply || !Running(p)) return;
        if (p.Applied == p.Canonical)
        {
            if (p.Waiting) p.Fsm.SendEvent(p.Canonical ? AlreadyBroken : "SATSUMACOOP_GLASS_INTACT");
            p.Waiting = p.NeedsApply = false; return;
        }
        if (!p.Canonical && p.RepairState == null) { p.NeedsApply = false; Rejected++; return; }
        if (!p.Effects)
            foreach (var audio in p.Audio) if (audio != null) { muted.Add(new Muted { Audio = audio, WasMuted = audio.mute, RestoreFrame = Time.frameCount + 1 }); audio.mute = true; }
        p.Applied = p.Canonical; p.NeedsApply = p.Waiting = false; p.ApplyDeadline = session.Now + 2;
        if (p.Effects) Effects++;
        p.Fsm.SendEvent(p.Canonical ? GrantBreak : GrantRepair); Applied++;
    }
    public void Update()
    {
        for (int i = muted.Count - 1; i >= 0; i--)
            if (Time.frameCount > muted[i].RestoreFrame) { if (muted[i].Audio != null) muted[i].Audio.mute = muted[i].WasMuted; muted.RemoveAt(i); }
        if (!Active) return;
        foreach (var p in panes.Values)
        {
            Apply(p);
            if (session.IsHost && p.Flag != null && !p.Waiting && !p.NeedsApply && session.Now >= p.ApplyDeadline && p.Flag.Value != p.Canonical)
                Commit(p, p.Flag.Value, false);
        }
        if (session.IsHost && session.Now >= nextSnapshot) { nextSnapshot = session.Now + 1; foreach (var p in panes.Values) SendState(p, false); }
    }
    void Restore()
    {
        ready = false;
        foreach (var p in panes.Values) RestorePane(p);
        panes.Clear();
        foreach (var flag in muted) if (flag.Audio != null) flag.Audio.mute = flag.WasMuted;
        muted.Clear(); nextSnapshot = 0; missing = 0;
    }
    static void RestorePane(Pane p)
    {
        if (p.Fsm == null) return;
        if (p.Waiting && p.Fsm.Fsm.Started) p.Fsm.SendEvent(p.Canonical && p.Applied ? AlreadyBroken : p.Canonical ? GrantBreak : p.RepairState != null ? GrantRepair : "SATSUMACOOP_GLASS_INTACT");
        foreach (var changed in p.Actions) changed.State.Actions = changed.Original;
        foreach (var changed in p.Transitions) changed.Transition.ToState = changed.Original;
        if (p.States != null) p.Fsm.Fsm.States = p.States;
        if (p.Globals != null) p.Fsm.Fsm.GlobalTransitions = p.Globals;
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus);
        foreach (var p in panes.Values)
            writer.WriteLine("GLASS\t" + p.Id + "\t" + p.Path + "\tbroken=" + p.Canonical + "\tnative=" + (p.Flag == null ? "—" : p.Flag.Value.ToString()) + "\trevision=" + p.Revision +
                "\tvehicle=" + (p.Vehicle == null ? 0 : p.Vehicle.Id) + "\tapplied=" + p.Applied + "\tpending=" + p.Pending + "\twaiting=" + p.Waiting + "\tstate=" + (p.Fsm == null ? "—" : p.Fsm.ActiveStateName) +
                "\tintact=" + (p.Intact != null && p.Intact.activeSelf) + "\tcollider=" + (p.Collider != null && p.Collider.activeSelf) + "\tfragments=" + (p.Fragments != null && p.Fragments.activeSelf));
    }
    static string Path(Transform t) => t.parent == null ? t.name : Path(t.parent) + "/" + t.name;
}
