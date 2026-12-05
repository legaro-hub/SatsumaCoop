using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Native hinged panels are continuous physics, not two deterministic animation
// frames. The host grants one peer panel authority, then that peer streams its
// angle relative to the connected car/pivot even while nobody is driving.
sealed class HingedPartSync(ObjectRegistry registry, ObjectSync objects)
{
    const string EventPrefix = "SATSUMACOOP_HINGE_";
    const byte PoseMarker = 255;
    const byte ReleaseMarker = 254;
    const byte TerminalMarker = 253;
    const string TerminalPrefix = "SATSUMACOOP_HINGE_STOP_";
    const float LocalRange = 8;
    const int LocalBits = 16;
    sealed class InputFlag { public FsmStateAction Action; public bool Enabled; }
    sealed class Panel
    {
        public uint Id, Revision, Sequence, LastReceived, LastIntent, ReleasedRevision, TerminalRevision;
        public byte Owner = Ownership.NoOwner;
        public int Current = -1;
        public PlayMakerFSM Fsm;
        public NetObject Part;
        public string[] States, Terminals;
        public bool Applying, DebugHolding, NativeDebug, GarageDoor;
        public bool ReleaseAfterPreparation, ApplyReleaseAfterPreparation;
        public uint NativeReadyRevision;
        public FsmFloat OpenLatchTorque;
        public string LastRemoval = "";
        public double NextSend;
        public readonly List<InputFlag> Inputs = new();
    }
    sealed class NativeHingeAction(HingedPartSync owner, PlayMakerFSM fsm, FsmState state, FsmStateAction native, bool active) : FsmStateAction
    {
        public readonly FsmStateAction Native = native;
        bool entered = active, wasDeferred;
        bool TryEnter()
        {
            if (owner.Preparing(fsm)) { wasDeferred = true; return false; }
            if (wasDeferred && !owner.Active) { Finish(); return false; }
            if (!Native.Enabled) { Finish(); return false; }
            Native.Init(state);
            if (!entered)
            {
                entered = true; Native.Finished = false; Native.Active = true;
                owner.NativeStarted(fsm);
                Native.OnEnter();
            }
            if (Native.Finished) { Finish(); return false; }
            return true;
        }
        public override void Awake() { Native.Init(state); Native.Awake(); }
        public override void OnEnter() { entered = wasDeferred = false; TryEnter(); }
        public override void OnUpdate() { bool started = entered; if (TryEnter() && started) { Native.OnUpdate(); if (Native.Finished) Finish(); } }
        public override void OnFixedUpdate() { bool started = entered; if (TryEnter() && started) { Native.OnFixedUpdate(); if (Native.Finished) Finish(); } }
        public override void OnLateUpdate() { bool started = entered; if (TryEnter() && started) { Native.OnLateUpdate(); if (Native.Finished) Finish(); } }
        public override void OnExit() { if (entered) { Native.Init(state); Native.OnExit(); } entered = wasDeferred = false; }
    }
    static FsmStateAction Unwrap(FsmStateAction action) => action is NativeHingeAction guarded ? guarded.Native : action;
    bool Preparing(PlayMakerFSM fsm) => Active && byFsm.TryGetValue(fsm, out var panel) && objects.IsHingePreparing(panel.Part);
    void NativeStarted(PlayMakerFSM fsm)
    {
        if (!Active || !byFsm.TryGetValue(fsm, out var panel) || panel.Owner != Local || objects.IsHingePreparing(panel.Part)) return;
        if (panel.NativeReadyRevision != panel.Revision)
        {
            objects.PrepareHingedNativeState(panel.Part);
            var state = fsm.GetState(fsm.ActiveStateName); bool torque = false;
            if (state != null) foreach (var action in state.Actions)
                if (Unwrap(action).GetType().Name == "AddTorque" || Unwrap(action).GetType().Name == "AddRelativeTorque") torque = true;
            if (torque && panel.OpenLatchTorque != null) objects.PrepareHingedProxyLatch(panel.Part, panel.OpenLatchTorque.Value);
        }
        panel.NativeReadyRevision = panel.Revision;
    }
    readonly Dictionary<uint, Panel> panels = new();
    readonly Dictionary<PlayMakerFSM, Panel> byFsm = new();
    readonly HashSet<PlayMakerFSM> hooked = new();
    readonly HashSet<PlayMakerFSM> nativeWrapped = new();
    Session session;
    uint intentSequence;
    byte Local => session.LocalSlot;
    bool Active => session != null && session.State == SessionState.Connected;
    public int Sent { get; private set; }
    public int Received { get; private set; }
    public int Rejected { get; private set; }
    public int Count => panels.Count;
    public void Attach(Session value) { Reset(); session = value; }
    public void Detach() { Reset(); session = null; }
    public void Reset()
    {
        foreach (var panel in panels.Values)
            foreach (var flag in panel.Inputs) flag.Action.Enabled = flag.Enabled;
        panels.Clear(); byFsm.Clear(); intentSequence = 0;
    }
    internal static bool IsNativeGarageDoorKey(string key) =>
        key == "s:YARD/Building/Garage/GarageDoors/DoorLeft/Coll#Use" ||
        key == "s:YARD/Building/Garage/GarageDoors/DoorRight/Coll#Use";
    static bool GarageTorqueState(PlayMakerFSM fsm, string name, float torque, int button)
    {
        var state = fsm.GetState(name); if (state == null) return false;
        int torques = 0, releases = 0, switches = 0;
        foreach (var wrapped in state.Actions)
        {
            var action = Unwrap(wrapped);
            if (action is HutongGames.PlayMaker.Actions.AddTorque native)
            {
                if (!native.everyFrame || native.x.Value != 0 || native.y.Value != 0 || native.z.Value != torque ||
                    native.space != Space.Self || native.forceMode != ForceMode.Force) return false;
                torques++;
            }
            else if (action is HutongGames.PlayMaker.Actions.GetMouseButtonUp up)
            { if ((int)up.button != button || up.sendEvent == null || up.sendEvent.Name != "FINISHED") return false; releases++; }
            else if (action is HutongGames.PlayMaker.Actions.GetMouseButtonDown down)
            { if ((int)down.button != 1 - button) return false; switches++; }
        }
        return torques == 1 && releases == 1 && switches == 1;
    }
    bool NativeGarageDoor(PlayMakerFSM fsm, NetObject part)
    {
        var key = registry.FsmKey(fsm);
        if (fsm.FsmName != "Use" || !IsNativeGarageDoorKey(key) || part?.Go == null || part.FixedAnchor ||
            part.Key + "/Coll#Use" != key || fsm.FsmVariables.FindFsmGameObject("Door")?.Value != part.Go) return false;
        var hinge = part.Go.GetComponent<HingeJoint>();
        var anchor = hinge?.connectedBody == null ? null : registry.Find(hinge.connectedBody.gameObject);
        if (part.Go.GetComponent<Rigidbody>() == null || anchor == null || !anchor.FixedAnchor) return false;
        float open = key.Contains("/DoorLeft/") ? 400 : -400;
        return GarageTorqueState(fsm, "Open", open, 0) && GarageTorqueState(fsm, "Close", -open, 1);
    }
    static int HeldButton(Panel panel, int index) => panel.GarageDoor && panel.States[index] == "Close" ? 1 : 0;
    static int HeldButton(Panel panel) => panel.Current < 0 ? 0 : HeldButton(panel, panel.Current);
    public bool Register(PlayMakerFSM fsm)
    {
        if (fsm == null || !registry.TryGetFsmId(fsm, out var id)) return false;
        var nativeActions = new HashSet<FsmStateAction>();
        foreach (var state in fsm.FsmStates) foreach (var action in state.Actions) nativeActions.Add(Unwrap(action));
        var limits = false;
        var states = new List<string>();
        foreach (var state in fsm.FsmStates)
        {
            var torque = false; var hasLimits = false;
            foreach (var action in state.Actions)
            {
                var type = Unwrap(action).GetType().Name;
                if (type == "AddTorque" || type == "AddRelativeTorque") torque = true;
                if (type == "SetHingeJointLimits") hasLimits = limits = true;
            }
            if (torque || hasLimits && state.Name != "Close door" && (state.Name.StartsWith("Close", StringComparison.Ordinal) || state.Name.StartsWith("Unlock", StringComparison.Ordinal))) states.Add(state.Name);
        }
        var part = objects.FindHingedPart(fsm);
        var garageDoor = NativeGarageDoor(fsm, part);
        if ((!limits && !garageDoor) || states.Count == 0 || states.Count > 32 || part == null) return false;
        var terminals = new List<string>();
        foreach (var name in states)
        {
            var state = fsm.GetState(name);
            foreach (var transition in state.Transitions)
                // Open/Close can transition directly into each other while a
                // native button is held. They start a new motion revision; only
                // states outside that motion set may publish a terminal pose.
                if (!string.IsNullOrEmpty(transition.ToState) && fsm.GetState(transition.ToState) != null &&
                    !states.Contains(transition.ToState) && !terminals.Contains(transition.ToState)) terminals.Add(transition.ToState);
        }
        if (terminals.Count > 16) return false;
        var panel = new Panel { Id = id, Fsm = fsm, Part = part, States = states.ToArray(), Terminals = terminals.ToArray(), GarageDoor = garageDoor };
        panel.OpenLatchTorque = fsm.FsmVariables.FindFsmFloat("OpenLockJointTorque");
        panels[id] = panel; byFsm[fsm] = panel;
        for (var i = 0; i < panel.States.Length; i++)
        {
            var state = fsm.GetState(panel.States[i]);
            foreach (var action in state.Actions)
            {
                var original = Unwrap(action); var type = original.GetType().Name;
                if (type == "GetMouseButtonUp" || type == "GetMouseButtonDown") panel.Inputs.Add(new InputFlag { Action = original, Enabled = original.Enabled });
            }
        }
        if (hooked.Add(fsm))
            for (var i = 0; i < panel.States.Length; i++)
            {
                var index = i;
                fsm.FsmInject(panel.States[i], () => OnNativeState(fsm, index), index: 0);
                fsm.AddSharedGlobalTransition(EventPrefix + i, panel.States[i]);
            }
        for (int i = 0; i < panel.Terminals.Length; i++) fsm.AddSharedGlobalTransition(TerminalPrefix + i, panel.Terminals[i]);
        if (nativeWrapped.Add(fsm))
            foreach (var state in fsm.FsmStates)
            {
                var terminal = Array.IndexOf(panel.Terminals, state.Name);
                if (terminal >= 0) { var at = terminal; fsm.FsmInject(state.Name, () => OnNativeTerminal(fsm, at), index: 0); }
                bool needsLatchRelease = false, appliesTorque = false;
                foreach (var action in state.Actions)
                {
                    if (action.GetType().Name == "AddTorque" || action.GetType().Name == "AddRelativeTorque") appliesTorque = needsLatchRelease = true;
                    if (action is HutongGames.PlayMaker.Actions.AddComponent added && added.component != null && added.component.Value == "FixedJoint") needsLatchRelease = true;
                }
                fsm.FsmInject(state.Name, () =>
                {
                    if (!byFsm.TryGetValue(fsm, out var current)) return;
                    objects.PrepareHingedNativeState(current.Part);
                    if (needsLatchRelease) objects.PrepareHingedProxyLatch(current.Part, appliesTorque && current.OpenLatchTorque != null ? current.OpenLatchTorque.Value : -1);
                }, index: 0);
                fsm.FsmInject(state.Name, () => { if (byFsm.TryGetValue(fsm, out var current)) objects.IsolateHingedProxy(current.Part); });
                if (Array.IndexOf(panel.States, state.Name) >= 0)
                {
                    var actions = state.Actions;
                    for (int i = 0; i < actions.Length; i++)
                    {
                        var original = actions[i];
                        if (!nativeActions.Contains(original)) continue;
                        int activeAt = state.ActiveActions.IndexOf(original);
                        var guard = new NativeHingeAction(this, fsm, state, original, activeAt >= 0) { Enabled = true }; guard.Init(state);
                        actions[i] = guard;
                        if (activeAt >= 0) { guard.Entered = original.Entered; guard.Finished = original.Finished; guard.Active = original.Active; state.ActiveActions[activeAt] = guard; }
                    }
                    state.Actions = actions;
                }
            }
        return true;
    }
    public bool Owns(uint id) => panels.ContainsKey(id);
    bool Running(Panel panel) => panel.Fsm != null && panel.Fsm.enabled && panel.Fsm.gameObject.activeInHierarchy && panel.Fsm.Fsm.Started;
    void OnNativeState(PlayMakerFSM fsm, int index)
    {
        if (!Active || !byFsm.TryGetValue(fsm, out var panel)) return;
        objects.PrepareHingedNativeState(panel.Part);
        if (panel.Applying) return;
        var click = Cursor.lockState == CursorLockMode.Locked && Input.GetMouseButtonDown(HeldButton(panel, index));
        var npc = session.IsHost && panel.States[index].StartsWith("NPC ", StringComparison.Ordinal);
        if (!click && !npc && panel.Owner != Local) return;
        RequestState(panel, index, alreadyEntered: true);
    }
    void RequestState(Panel panel, int index, bool alreadyEntered)
    {
        if (session.IsHost) Grant(panel, index, Local, !alreadyEntered);
        else
        {
            intentSequence++; if (intentSequence == 0) intentSequence++;
            var w = session.BeginMessage(MessageType.ToggleState);
            w.WriteUInt(panel.Id); w.WriteByte((byte)index); w.WriteByte(0); w.WriteUInt(intentSequence);
            session.Send(session.HostConnection, Channel.Control);
        }
    }
    void Grant(Panel panel, int index, byte owner, bool enter)
    {
        if (!Running(panel) || index < 0 || index >= panel.States.Length || !objects.BeginHingedMotion(panel.Part, owner)) { Rejected++; return; }
        panel.Revision++; if (panel.Revision == 0) panel.Revision++;
        panel.Owner = owner; panel.Current = index; panel.Sequence = panel.LastReceived = 0; panel.NextSend = 0;
        panel.NativeReadyRevision = 0; panel.ReleaseAfterPreparation = panel.ApplyReleaseAfterPreparation = false;
        SetInputs(panel);
        var w = session.BeginMessage(MessageType.ToggleState);
        w.WriteUInt(panel.Id); w.WriteByte((byte)index); w.WriteByte(1); w.WriteByte(owner); w.WriteUInt(panel.Revision);
        session.Broadcast(Channel.Control);
        if (enter) Enter(panel, index);
    }
    void SetInputs(Panel panel)
    {
        foreach (var flag in panel.Inputs) flag.Action.Enabled = flag.Enabled && panel.Owner == Local && flag.Action.GetType().Name != "GetMouseButtonUp";
    }
    void Enter(Panel panel, int index)
    {
        if (!Running(panel)) return;
        panel.Applying = true;
        try { panel.Fsm.SendEvent(EventPrefix + index); }
        finally { panel.Applying = false; objects.IsolateHingedProxy(panel.Part); }
    }
    void OnNativeTerminal(PlayMakerFSM fsm, int terminal)
    {
        if (!Active || !byFsm.TryGetValue(fsm, out var panel) || panel.Applying || panel.Owner != Local ||
            panel.Revision == 0 || objects.IsHingePreparing(panel.Part) || panel.TerminalRevision == panel.Revision || terminal < 0 || terminal >= panel.Terminals.Length ||
            !objects.TryGetHingedPose(panel.Part, out var anchor, out var position, out var rotation)) return;
        panel.TerminalRevision = panel.Revision;
        SendTerminal(panel, terminal, anchor, position, rotation);
    }
    void SendTerminal(Panel panel, int terminal, uint anchor, Vec3 position, Quat rotation)
    {
        var w = session.BeginMessage(MessageType.ToggleState);
        w.WriteUInt(panel.Id); w.WriteByte(TerminalMarker); w.WriteUInt(panel.Revision); w.WriteByte((byte)terminal); w.WriteUInt(anchor);
        Quantize.WriteVector(w, position, LocalRange, LocalBits); Quantize.WriteRotation(w, rotation, ObjectMessages.RotationBits);
        if (session.IsHost) session.Broadcast(Channel.Control); else session.Send(session.HostConnection, Channel.Control);
    }
    void EnterTerminal(Panel panel, int terminal)
    {
        var previous = panel.Applying; panel.Applying = true;
        try { objects.PrepareHingedNativeState(panel.Part); panel.Fsm.SendEvent(TerminalPrefix + terminal); }
        finally { panel.Applying = previous; objects.IsolateHingedProxy(panel.Part); }
    }
    public static bool TryReadTerminalPacket(BitReader r, out uint revision, out byte terminal, out uint anchor, out Vec3 position, out Quat rotation)
    {
        revision = r.ReadUInt(); terminal = r.ReadByte(); anchor = r.ReadUInt();
        position = Quantize.ReadVector(r, LocalRange, LocalBits); rotation = Quantize.ReadRotation(r, ObjectMessages.RotationBits);
        return !r.Overflow && r.RemainingBits <= 7 && revision != 0 && terminal < 16 && anchor != 0;
    }
    public void Receive(Connection from, uint id, int index, BitReader r)
    {
        if (!Active || from == null || !from.Established || !panels.TryGetValue(id, out var panel)) return;
        if (index == TerminalMarker)
        {
            if (!TryReadTerminalPacket(r, out var revision, out var terminal, out var anchor, out var position, out var rotation) ||
                revision != panel.Revision || terminal >= panel.Terminals.Length ||
                session.IsHost && from.Slot != panel.Owner || !session.IsHost && from != session.HostConnection)
            { Rejected++; return; }
            if (panel.TerminalRevision == revision) return;
            if (!objects.ApplyHingedTerminalPose(panel.Part, panel.Owner, anchor, position, rotation)) { Rejected++; return; }
            panel.TerminalRevision = revision;
            if (session.IsHost) SendTerminal(panel, terminal, anchor, position, rotation);
            EnterTerminal(panel, terminal); Received++; return;
        }
        if (index == ReleaseMarker)
        {
            var revision = r.ReadUInt();
            if (r.Overflow || r.RemainingBits != 0 || revision == 0 || revision != panel.Revision ||
                session.IsHost && from.Slot != panel.Owner || !session.IsHost && from != session.HostConnection) { Rejected++; return; }
            if (panel.ReleasedRevision == revision) return;
            panel.ReleasedRevision = revision;
            if (session.IsHost) SendRelease(panel);
            ReleaseNative(panel); Received++; return;
        }
        if (index == PoseMarker)
        {
            var revision = r.ReadUInt(); var sequence = r.ReadUInt(); var anchor = r.ReadUInt();
            var position = Quantize.ReadVector(r, LocalRange, LocalBits);
            var rotation = Quantize.ReadRotation(r, ObjectMessages.RotationBits);
            if (r.Overflow || r.RemainingBits > 7 || revision != panel.Revision || sequence == 0 || panel.Owner == Local ||
                session.IsHost && from.Slot != panel.Owner || !session.IsHost && from != session.HostConnection ||
                panel.LastReceived != 0 && unchecked((int)(sequence - panel.LastReceived)) <= 0 ||
                !objects.SetHingedPose(panel.Part, panel.Owner, anchor, position, rotation)) { Rejected++; return; }
            panel.LastReceived = sequence; Received++;
            return;
        }
        var mode = r.ReadByte();
        if (mode == 0)
        {
            var sequence = r.ReadUInt();
            if (r.Overflow || r.RemainingBits != 0 || !session.IsHost || index < 0 || index >= panel.States.Length || sequence == 0 ||
                panel.LastIntent != 0 && unchecked((int)(sequence - panel.LastIntent)) <= 0) { Rejected++; return; }
            panel.LastIntent = sequence;
            Grant(panel, index, from.Slot, true);
        }
        else if (mode == 1)
        {
            var owner = r.ReadByte(); var revision = r.ReadUInt();
            if (r.Overflow || r.RemainingBits != 0 || session.IsHost || from != session.HostConnection || owner >= Protocol.MaxPlayers ||
                index < 0 || index >= panel.States.Length || revision == 0 || unchecked((int)(revision - panel.Revision)) <= 0 ||
                !objects.BeginHingedMotion(panel.Part, owner)) { Rejected++; return; }
            panel.Owner = owner; panel.Revision = revision; panel.Current = index; panel.Sequence = panel.LastReceived = 0; panel.NextSend = 0;
            panel.NativeReadyRevision = 0; panel.ReleaseAfterPreparation = panel.ApplyReleaseAfterPreparation = false;
            SetInputs(panel); Enter(panel, index); Received++;
        }
        else Rejected++;
    }
    public void Update()
    {
        if (!Active) return;
        foreach (var panel in panels.Values)
        {
            if (panel.Owner != Local || panel.Revision == 0 || !Running(panel)) continue;
            if (objects.IsHingePreparing(panel.Part))
            {
                if (!panel.DebugHolding && !Input.GetMouseButton(HeldButton(panel))) panel.ReleaseAfterPreparation = true;
                continue;
            }
            if (panel.NativeReadyRevision == panel.Revision)
            {
                if (panel.ApplyReleaseAfterPreparation) { panel.ApplyReleaseAfterPreparation = false; ReleaseNative(panel); }
                if (panel.ReleaseAfterPreparation) { panel.ReleaseAfterPreparation = false; PublishRelease(panel); }
            }
            // A release may precede the host grant at high latency; do not keep
            // applying torque forever because GetMouseButtonUp was missed.
            if (!panel.DebugHolding && !Input.GetMouseButton(HeldButton(panel))) PublishRelease(panel);
            if (session.Now < panel.NextSend) continue;
            panel.NextSend = session.Now + .05;
            if (!objects.TryGetHingedPose(panel.Part, out var anchor, out var position, out var rotation)) { panel.Owner = Ownership.NoOwner; panel.Current = -1; continue; }
            panel.Sequence++; if (panel.Sequence == 0) panel.Sequence++;
            var w = session.BeginMessage(MessageType.ToggleState);
            w.WriteUInt(panel.Id); w.WriteByte(PoseMarker); w.WriteUInt(panel.Revision); w.WriteUInt(panel.Sequence); w.WriteUInt(anchor);
            Quantize.WriteVector(w, position, LocalRange, LocalBits);
            Quantize.WriteRotation(w, rotation, ObjectMessages.RotationBits);
            if (session.IsHost) session.Broadcast(Channel.State); else session.Send(session.HostConnection, Channel.State);
            Sent++;
        }
    }
    public void ReleaseLocalInteractions()
    {
        if (!Active) return;
        foreach (var panel in panels.Values)
            if (panel.Owner == Local) { objects.CancelHingedPreparation(panel.Part); panel.DebugHolding = false; PublishRelease(panel, true); }
    }
    static string NativeReleaseEvent(Panel panel)
    {
        var state = panel.Fsm.GetState(panel.Fsm.ActiveStateName);
        if (state == null) return null;
        foreach (var action in state.Actions)
            if (Unwrap(action) is HutongGames.PlayMaker.Actions.GetMouseButtonUp up && up.sendEvent != null && !string.IsNullOrEmpty(up.sendEvent.Name)) return up.sendEvent.Name;
        return null;
    }
    static bool HasRelease(Panel panel) => NativeReleaseEvent(panel) != null;
    void SendRelease(Panel panel)
    {
        var w = session.BeginMessage(MessageType.ToggleState); w.WriteUInt(panel.Id); w.WriteByte(ReleaseMarker); w.WriteUInt(panel.Revision);
        if (session.IsHost) session.Broadcast(Channel.Control); else session.Send(session.HostConnection, Channel.Control);
    }
    static bool MustDeferRelease(bool preparing, bool localOwner, uint nativeReadyRevision, uint revision, bool cancelBeforeEntry) =>
        !cancelBeforeEntry && (preparing || localOwner && nativeReadyRevision != revision);
    void PublishRelease(Panel panel, bool cancelBeforeEntry = false)
    {
        if (MustDeferRelease(objects.IsHingePreparing(panel.Part), panel.Owner == Local, panel.NativeReadyRevision, panel.Revision, cancelBeforeEntry))
        { panel.ReleaseAfterPreparation = true; return; }
        if (panel.Revision == 0 || panel.ReleasedRevision == panel.Revision || !HasRelease(panel)) return;
        panel.ReleasedRevision = panel.Revision; SendRelease(panel); ReleaseNative(panel, cancelBeforeEntry);
    }
    void ReleaseNative(Panel panel, bool cancelBeforeEntry = false)
    {
        if (MustDeferRelease(objects.IsHingePreparing(panel.Part), panel.Owner == Local, panel.NativeReadyRevision, panel.Revision, cancelBeforeEntry))
        { panel.ApplyReleaseAfterPreparation = true; return; }
        if (!Running(panel) || !HasRelease(panel)) return;
        var previous = panel.Applying; panel.Applying = true;
        try
        {
            objects.PrepareHingedNativeState(panel.Part);
            var release = NativeReleaseEvent(panel); if (release != null) panel.Fsm.SendEvent(release);
        }
        finally { panel.Applying = previous; objects.IsolateHingedProxy(panel.Part); }
    }
    public bool IsRemotePhysicalRemoval(PlayMakerFSM removal)
    {
        if (!Active || removal == null) return false;
        foreach (var panel in panels.Values)
            if (panel.Part.Go == removal.gameObject && panel.Owner != Ownership.NoOwner && panel.Owner != Local &&
                removal.gameObject.GetComponent<HingeJoint>() == null) return true;
        return false;
    }
    public void NoteRemoval(PlayMakerFSM removal)
    {
        if (removal == null) return;
        foreach (var panel in panels.Values)
        {
            if (panel.Part.Go != removal.gameObject) continue;
            var hinge = panel.Part.Go.GetComponent<HingeJoint>();
            var body = panel.Part.Go.GetComponent<Rigidbody>();
            var tightness = panel.Part.Go.GetPlayMaker("BoltCheck")?.FsmVariables.FindFsmFloat("Tightness");
            panel.LastRemoval = "t=" + Time.realtimeSinceStartup.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) +
                ";local=" + (session == null ? 255 : session.LocalSlot) + ";owner=" + panel.Owner + ";proxy=" + panel.Part.Proxy +
                ";state=" + panel.Fsm.ActiveStateName + ";hinge=" + (hinge != null) + ";joints=" + panel.Part.Go.GetComponents<Joint>().Length +
                ";kinematic=" + (body != null && body.isKinematic) + ";tightness=" + (tightness == null ? "" : tightness.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (Diagnostics.Logging) Diagnostics.Log("Снятие шарнирной детали " + panel.Part.Id + ": " + panel.LastRemoval);
        }
    }
    static string JointState(NetObject part)
    {
        if (part?.Go == null) return "";
        var result = "";
        foreach (var joint in part.Go.GetComponents<Joint>())
        {
            if (result.Length > 0) result += "|";
            result += joint.GetType().Name + ":body=" + (joint.connectedBody == null ? "none" : joint.connectedBody.name) +
                ":anchor=" + joint.anchor + ":connected=" + joint.connectedAnchor + ":auto=" + joint.autoConfigureConnectedAnchor + ":force=" + joint.breakForce + ":torque=" + joint.breakTorque;
        }
        return result;
    }
    public void Dump(TextWriter w)
    {
        w.WriteLine("fsmId\tpartId\tkey\towner\trevision\tsentSequence\treceivedSequence\tstate\tanchorId\tlocalX\tlocalY\tlocalZ\tqx\tqy\tqz\tqw\tstates\tproxy\tkinematic\tjoints\tlastRemoval\tangleFrames\theldButton\tmouseHeld\tnativeReadyRevision\treleasedRevision\tpreparing");
        foreach (var panel in panels.Values)
        {
            var valid = objects.TryGetHingedPose(panel.Part, out var anchor, out var p, out var q);
            int button = panel.Current >= 0 && panel.Current < panel.States.Length ? HeldButton(panel) : -1;
            w.WriteLine(panel.Id + "\t" + panel.Part.Id + "\t" + registry.FsmKey(panel.Fsm) + "\t" + panel.Owner + "\t" + panel.Revision + "\t" + panel.Sequence + "\t" + panel.LastReceived + "\t" + (panel.Fsm == null ? "" : panel.Fsm.ActiveStateName) + "\t" + (valid ? anchor : 0) + "\t" + p.X + "\t" + p.Y + "\t" + p.Z + "\t" + q.X + "\t" + q.Y + "\t" + q.Z + "\t" + q.W + "\t" + string.Join("|", panel.States) + "\t" + panel.Part.Proxy + "\t" + (panel.Part.Go != null && panel.Part.Go.GetComponent<Rigidbody>() != null && panel.Part.Go.GetComponent<Rigidbody>().isKinematic) + "\t" + JointState(panel.Part) + "\t" + panel.LastRemoval + "\t" + objects.DescribeHingeAngles(panel.Part) + "\t" + button + "\t" + (button >= 0 && Input.GetMouseButton(button)) + "\t" + panel.NativeReadyRevision + "\t" + panel.ReleasedRevision + "\t" + objects.IsHingePreparing(panel.Part));
        }
    }
    public bool TryDebugState(uint id, string nativeState)
    {
        if (!Active || !panels.TryGetValue(id, out var panel) || !Running(panel)) return false;
        var index = Array.IndexOf(panel.States, nativeState);
        if (index < 0) return false;
        panel.DebugHolding = true;
        RequestState(panel, index, false);
        return true;
    }
    public bool TryDebugRelease(uint id)
    {
        if (!Active || !panels.TryGetValue(id, out var panel) || (panel.Owner != Local && !panel.NativeDebug) || !Running(panel)) return false;
        var nativeOnly = panel.NativeDebug; panel.NativeDebug = panel.DebugHolding = false;
        if (!HasRelease(panel)) return false;
        if (nativeOnly) ReleaseNative(panel); else PublishRelease(panel); return true;
    }
}
