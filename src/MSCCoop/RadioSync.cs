using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Native radios share one RadioChannels source which moves to the last selected
// physical speaker. Its broadcast is host driven; device knobs remain native.
sealed class RadioSync
{
    const MessageType Message = (MessageType)120;
    const byte Intent = 0, Snapshot = 1, Audio = 2;
    const int MaxSources = 4;
    internal struct State
    {
        public byte Kind, Channel; public float Tune, Volume; public bool Power, RadioMode;
        public bool Valid => Kind <= 3 && Channel <= 1 && Finite(Tune) && Finite(Volume) && Volume >= 0 && Volume <= 1 &&
            (Kind == 0 ? Tune >= .04999f && Tune <= .11001f && Power == (Volume > 0) && RadioMode : Tune == 0) &&
            (Kind != 2 || Volume == 0 || Volume >= .09999f);
        public bool Same(State other) => Kind == other.Kind && Channel == other.Channel && Tune == other.Tune && Volume == other.Volume && Power == other.Power && RadioMode == other.RadioMode;
    }
    internal struct SourceState
    { public byte Source; public uint Clip; public float Offset; public bool Playing, Loop; }
    internal struct Packet
    {
        public byte Mode; public uint Receiver, Sequence, Selected; public State Value; public bool Select, Advance;
        public float HostTime; public SourceState[] Sources;
    }
    internal static bool ValidPacket(Packet p)
    {
        if (p.Mode > Audio || p.Sequence == 0) return false;
        if (p.Mode != Audio) return p.Receiver != 0 && p.Value.Valid &&
            (p.Mode == Intent ? p.Selected == 0 && (!p.Advance || p.Value.Kind == 2) : !p.Select && !p.Advance);
        if (!Finite(p.HostTime) || p.HostTime < 0 || p.Sources == null || p.Sources.Length == 0 || p.Sources.Length > MaxSources) return false;
        int mask = 0;
        foreach (var s in p.Sources)
        {
            if (s.Source >= MaxSources || (mask & 1 << s.Source) != 0 || !Finite(s.Offset) || s.Offset < 0 || s.Offset > 86400 || s.Clip == 0 && (s.Playing || s.Offset != 0)) return false;
            mask |= 1 << s.Source;
        }
        return true;
    }
    internal static void WritePacket(BitWriter w, Packet p)
    {
        if (!ValidPacket(p)) throw new ArgumentOutOfRangeException("p");
        w.WriteByte(1); w.WriteByte(p.Mode); w.WriteUInt(p.Sequence);
        if (p.Mode == Audio)
        {
            w.WriteFloat(p.HostTime); w.WriteByte((byte)p.Sources.Length);
            foreach (var s in p.Sources) { w.WriteByte(s.Source); w.WriteUInt(s.Clip); w.WriteFloat(s.Offset); w.WriteBool(s.Playing); w.WriteBool(s.Loop); }
            return;
        }
        w.WriteUInt(p.Receiver); w.WriteUInt(p.Selected); w.WriteByte(p.Value.Kind); w.WriteByte(p.Value.Channel);
        w.WriteFloat(p.Value.Tune); w.WriteFloat(p.Value.Volume); w.WriteBool(p.Value.Power); w.WriteBool(p.Value.RadioMode); w.WriteBool(p.Select); w.WriteBool(p.Advance);
    }
    internal static bool TryReadPacket(BitReader r, out Packet p)
    {
        p = new Packet(); byte version = r.ReadByte(); p.Mode = r.ReadByte(); p.Sequence = r.ReadUInt();
        if (p.Mode == Audio)
        {
            p.HostTime = r.ReadFloat(); int count = r.ReadByte(); if (r.Overflow || count == 0 || count > MaxSources) return false;
            p.Sources = new SourceState[count];
            for (int i = 0; i < count; i++) p.Sources[i] = new SourceState { Source = r.ReadByte(), Clip = r.ReadUInt(), Offset = r.ReadFloat(), Playing = r.ReadBool(), Loop = r.ReadBool() };
        }
        else
        {
            p.Receiver = r.ReadUInt(); p.Selected = r.ReadUInt(); p.Value.Kind = r.ReadByte(); p.Value.Channel = r.ReadByte();
            p.Value.Tune = r.ReadFloat(); p.Value.Volume = r.ReadFloat(); p.Value.Power = r.ReadBool(); p.Value.RadioMode = r.ReadBool(); p.Select = r.ReadBool(); p.Advance = r.ReadBool();
        }
        return !r.Overflow && version == 1 && ValidPacket(p) && r.RemainingBits < 8 && r.Read(r.RemainingBits) == 0 && !r.Overflow;
    }
    internal static bool ValidIntent(byte sender, bool established, uint sequence, uint previous, float distanceSquared) =>
        sender < Protocol.MaxPlayers && established && sequence > previous && Finite(distanceSquared) && distanceSquared >= 0 && distanceSquared <= 16;
    internal static float SeekOffset(float offset, float sentAt, double now, float length, bool playing, bool loop)
    {
        if (!Finite(offset) || !Finite(sentAt) || double.IsNaN(now) || double.IsInfinity(now) || !Finite(length) || length <= 0) return 0;
        double target = offset + (playing ? Math.Max(0, Math.Min(5, now - sentAt)) : 0);
        return loop ? (float)(target % length) : (float)Math.Min(Math.Max(0, length - .01f), target);
    }
    sealed class Receiver
    {
        public uint Id, Seen; public string Key; public byte Kind; public Transform Root;
        public PlayMakerFSM Tuner, VolumeFsm, PowerFsm, ChannelFsm, ModeFsm;
        public FsmFloat Tune, Volume; public FsmBool Power, Channel, Mode; public FsmInt ChannelInt;
        public State Canonical, Observed, AppliedControls; public float AppliedTune; public bool HasCanonical, Dirty, Select, Advance, PendingApply, TuneApplied, ControlsApplied;
        public readonly uint[] LastIntent = new uint[Protocol.MaxPlayers];
        public GameObject Speaker => (Kind == 0 ? VolumeFsm : Kind == 1 ? PowerFsm : ChannelFsm)?.FsmVariables.FindFsmGameObject(Kind == 2 ? "SpeakerParent" : "Speaker")?.Value;
    }
    sealed class Hook(Action callback) : FsmStateAction
    { public Action Callback = callback; public override void OnEnter() { Callback?.Invoke(); Finish(); } }
    sealed class SavedHook { public PlayMakerFSM Fsm; public FsmState State; public Hook Action; }
    sealed class Paused { public PlayMakerFSM Fsm; public bool Enabled; }
    sealed class SavedAudioActions { public PlayMakerFSM Fsm; public FsmState State; public FsmStateAction[] Original; }
    sealed class BroadcastGuard(RadioSync owner, FsmStateAction original) : FsmStateAction
    {
        public FsmStateAction Original => original; bool entered;
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void OnEnter() { entered = !owner.Active || owner.session.IsHost; if (entered) { original.OnEnter(); if (original.Finished) Finish(); } else Finish(); }
        public override void OnUpdate() { if (entered) { original.OnUpdate(); if (original.Finished) Finish(); } }
        public override void OnLateUpdate() { if (entered) original.OnLateUpdate(); }
        public override void OnExit() { if (entered) original.OnExit(); entered = false; }
    }
    readonly Dictionary<uint, Receiver> receivers = new();
    readonly List<SavedHook> hooks = new(); readonly List<Paused> paused = new();
    readonly Dictionary<PlayMakerFSM, HashSet<string>> transitions = new();
    readonly List<SavedAudioActions> audioActions = new();
    readonly Dictionary<uint, AudioClip> clips = new(); readonly Dictionary<AudioClip, uint> clipIds = new();
    readonly AudioSource[] sources = new AudioSource[MaxSources];
    PlayMakerFSM fetch, cdAudio; Transform channels;
    Session session; bool ready, applying; uint revision = 1, sequence, audioSequence, seenAudio, selected, seenSelection;
    double discoverAt, fullAt, audioAt, clipRefreshAt;
    public Func<byte, Vector3?> ActorWorldPosition { get; set; }
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Rejected { get; private set; }
    public int MissingClips { get; private set; }
    public string DebugStatus => "Радио: устройств=" + receivers.Count + "; активное=" + selected.ToString("x8") + "; передано=" + Sent + "; принято=" + Applied + "; отклонено=" + Rejected + "; нет треков=" + MissingClips;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    static uint Next(ref uint value) { value++; if (value == 0) value++; return value; }
    static PlayMakerFSM Fsm(Transform at, string name)
    { if (at != null) foreach (var fsm in at.GetComponents<PlayMakerFSM>()) if (fsm.FsmName == name) return fsm; return null; }
    static string PathOf(Transform at)
    { string path = at.name; while (at.parent != null) { at = at.parent; path = at.name + "/" + path; } return path; }
    static string VehicleKey(Transform at)
    {
        for (var t = at; t != null; t = t.parent)
            if (t.name == "GIFU(750/450psi)" || t.name == "HAYOSIKO(1500kg, 250)" || t.name == "FERNDALE(1630kg)" || t.name == "KEKMET(350-400psi)") return t.name;
        return at.name == "radio(Clone)" ? "satsuma-analog" : null;
    }
    public void Attach(Session value) { Detach(); session = value; session.MessageReceived += Receive; Sent = Applied = Rejected = MissingClips = 0; }
    public void Detach() { if (session != null) session.MessageReceived -= Receive; Cleanup(); session = null; }
    public void OnLevelLoaded() => Cleanup();
    public void OnGameReady() { if (session == null) return; ready = true; Discover(); RefreshClips(); }
    void Cleanup()
    {
        foreach (var h in hooks)
        {
            h.Action.Callback = null; if (h.Fsm == null) continue;
            var actions = new List<FsmStateAction>(h.State.Actions); actions.Remove(h.Action); h.State.Actions = actions.ToArray(); h.State.ActiveActions.Remove(h.Action);
        }
        foreach (var saved in audioActions) if (saved.Fsm != null)
        { var active = saved.State.ActiveActions; for (int i = 0; i < active.Count; i++) if (active[i] is BroadcastGuard guard) active[i] = guard.Original; saved.State.Actions = saved.Original; }
        audioActions.Clear();
        foreach (var entry in transitions) if (entry.Key != null)
        { var keep = new List<FsmTransition>(); foreach (var t in entry.Key.Fsm.GlobalTransitions) if (!entry.Value.Contains(t.EventName)) keep.Add(t); entry.Key.Fsm.GlobalTransitions = keep.ToArray(); }
        foreach (var item in paused) if (item.Fsm != null) item.Fsm.enabled = item.Enabled;
        hooks.Clear(); paused.Clear(); transitions.Clear(); receivers.Clear(); clips.Clear(); clipIds.Clear(); Array.Clear(sources, 0, sources.Length);
        fetch = cdAudio = null; channels = null; ready = applying = false; revision = 1; sequence = audioSequence = seenAudio = selected = seenSelection = 0;
        discoverAt = fullAt = audioAt = clipRefreshAt = 0;
    }
    void AddHook(Receiver c, PlayMakerFSM fsm, bool select, bool advance, params string[] states)
    {
        if (fsm == null) return;
        foreach (string name in states)
        {
            var state = fsm.GetState(name); if (state == null) continue;
            var hook = new Hook(() => { if (!Active || applying) return; c.Dirty = true; c.Select |= select; c.Advance |= advance; }); hook.Init(state);
            var actions = new FsmStateAction[state.Actions.Length + 1]; actions[0] = hook; Array.Copy(state.Actions, 0, actions, 1, state.Actions.Length); state.Actions = actions;
            hooks.Add(new SavedHook { Fsm = fsm, State = state, Action = hook });
        }
    }
    void PauseBroadcast(PlayMakerFSM fsm)
    {
        if (fsm == null || session.IsHost) return;
        foreach (var item in paused) if (item.Fsm == fsm) return;
        paused.Add(new Paused { Fsm = fsm, Enabled = fsm.enabled }); fsm.enabled = false;
        if (fsm.FsmName != "Update") return;
        foreach (var state in fsm.FsmStates)
        {
            FsmStateAction[] changed = null;
            for (int i = 0; i < state.Actions.Length; i++)
            {
                var action = state.Actions[i]; string name = action.GetType().Name;
                if (!name.StartsWith("Audio", StringComparison.Ordinal) && name != "SetAudioClip" && !name.StartsWith("MasterAudioPlaylist", StringComparison.Ordinal)) continue;
                if (changed == null) { audioActions.Add(new SavedAudioActions { Fsm = fsm, State = state, Original = state.Actions }); changed = (FsmStateAction[])state.Actions.Clone(); }
                var guard = new BroadcastGuard(this, action) { Enabled = action.Enabled }; guard.Init(state); guard.Active = action.Active; guard.Entered = action.Entered; guard.Finished = action.Finished; changed[i] = guard;
                var active = state.ActiveActions; for (int j = 0; j < active.Count; j++) if (ReferenceEquals(active[j], action)) active[j] = guard;
            }
            if (changed != null) state.Actions = changed;
        }
    }
    void Add(Receiver c)
    {
        c.Id = Fnv.Hash32("radio:" + c.Key); if (receivers.ContainsKey(c.Id) || receivers.Count >= 12 || c.Volume == null) return;
        if (!Capture(c, out var initial)) return; c.Observed = initial; c.Canonical = initial; c.HasCanonical = session.IsHost;
        receivers.Add(c.Id, c);
        if (c.Kind == 0) { AddHook(c, c.Tuner, true, false, "Increase", "Decrease"); AddHook(c, c.VolumeFsm, true, false, "Increase", "Decrease"); }
        else if (c.Kind == 1)
        { AddHook(c, c.PowerFsm, true, false, "Switch"); AddHook(c, c.ChannelFsm, true, false, "Switch"); AddHook(c, c.VolumeFsm, false, false, "Increase", "Decrease"); }
        else if (c.Kind == 2)
        {
            AddHook(c, c.VolumeFsm, true, false, "On", "Decrease"); AddHook(c, c.ModeFsm, true, false, "Switch");
            AddHook(c, c.ChannelFsm, true, false, "Check status"); AddHook(c, Fsm(c.Root.Find("ButtonsCD/TrackChannelSwitch"), "ChangeTrack"), true, true, "Play");
        }
        else { AddHook(c, c.PowerFsm, false, false, "Switch"); AddHook(c, c.VolumeFsm, false, false, "Increase", "Decrease"); }
    }
    void Discover()
    {
        if (!Active) return;
        foreach (var fsm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
        {
            if (fsm == null) continue;
            if (fsm.gameObject.name == "RadioChannels" && fsm.FsmName == "Fetch" && fsm.GetState("Adjust") != null)
            {
                fetch = fsm; channels = fsm.transform;
                var one = channels.Find("Channel1"); var folk = channels.Find("Folk");
                sources[0] = one == null ? null : one.GetComponent<AudioSource>(); sources[1] = folk == null ? null : folk.GetComponent<AudioSource>();
                PauseBroadcast(Fsm(one, "Update")); PauseBroadcast(Fsm(folk, "Update"));
            }
            // Only these native object/FSM pairs can match a receiver below.
            // Avoid rebuilding hierarchy strings for every unrelated world FSM
            // on each discovery pass; newly created receivers are still scanned.
            string objectName = fsm.gameObject.name, fsmName = fsm.FsmName;
            bool candidate = fsmName == "Knob" && (objectName == "RadioTuner" || objectName == "Power" || objectName == "RadioVolume") ||
                objectName == "Paikallisradio" && (fsmName == "Play" || fsmName == "PlayOld") ||
                objectName == "CDPlayer" && fsmName == "Update" || objectName == "Power" && fsmName == "Use";
            if (!candidate) continue;
            string path = PathOf(fsm.transform);
            if (path == "RADIO/Paikallisradio" && (fsm.FsmName == "Play" || fsm.FsmName == "PlayOld")) PauseBroadcast(fsm);
            if (path == "SATSUMA(557kg, 248)/Electricity/SpeakerBass/CDPlayer" && fsm.FsmName == "Update")
            { cdAudio = fsm; sources[2] = fsm.GetComponent<AudioSource>(); PauseBroadcast(fsm); }
            if (fsm.FsmName == "Knob" && fsm.gameObject.name == "RadioTuner" && fsm.transform.parent?.parent != null)
            {
                var root = fsm.transform.parent.parent; string key = VehicleKey(root); if (key == null) continue;
                var volume = Fsm(root.Find("ButtonsRadio/RadioVolume"), "Knob"); if (volume == null) continue;
                Add(new Receiver { Key = key, Kind = 0, Root = root, Tuner = fsm, VolumeFsm = volume, Tune = fsm.FsmVariables.FindFsmFloat("Tune"), Volume = volume.FsmVariables.FindFsmFloat("Volume") });
            }
            else if (fsm.FsmName == "Knob" && (path == "ITEMS/radio(itemx)/Power" || path == "JAIL/RadioPivot/radio(Clone)/Power"))
            {
                var root = fsm.transform.parent; var volume = Fsm(root.Find("Volume"), "Knob"); var channel = Fsm(root.Find(path.StartsWith("ITEMS/", StringComparison.Ordinal) ? "Play" : "Channel"), "Knob");
                if (volume == null || channel == null) continue;
                Add(new Receiver { Key = path.StartsWith("ITEMS/", StringComparison.Ordinal) ? "portable-home" : "jail", Kind = 1, Root = root, PowerFsm = fsm, VolumeFsm = volume, ChannelFsm = channel,
                    Volume = volume.FsmVariables.FindFsmFloat("Volume"), Power = fsm.FsmVariables.FindFsmBool("On"), ChannelInt = fsm.FsmVariables.FindFsmInt("Channel"), Channel = channel.FsmVariables.FindFsmBool("On") });
            }
            else if (fsm.FsmName == "Knob" && fsm.gameObject.name == "RadioVolume" && fsm.transform.parent?.name == "ButtonsCD")
            {
                var root = fsm.transform.parent.parent; var mode = Fsm(root.Find("ButtonsCD/RadioCDSwitch"), "Use"); var channel = Fsm(root.Find("ButtonsCD/TrackChannelSwitch"), "ChangeChannel");
                if (mode == null || channel == null) continue;
                Add(new Receiver { Key = "satsuma-cd", Kind = 2, Root = root, VolumeFsm = fsm, ModeFsm = mode, ChannelFsm = channel,
                    Volume = fsm.FsmVariables.FindFsmFloat("Volume"), Mode = mode.FsmVariables.FindFsmBool("RadioOn"), Channel = channel.FsmVariables.FindFsmBool("Channel") });
            }
            else if (path == "KEKMET(350-400psi)/Dashboard/Radio/Power" && fsm.FsmName == "Use")
            {
                var root = fsm.transform.parent; var volume = Fsm(root.Find("Volume"), "Knob"); if (volume == null) continue;
                var speaker = root.Find("RADIO_speaker"); sources[3] = speaker == null ? null : speaker.GetComponent<AudioSource>();
                Add(new Receiver { Key = "kekmet-dashboard", Kind = 3, Root = root, PowerFsm = fsm, VolumeFsm = volume,
                    Power = fsm.FsmVariables.FindFsmBool("RadioOn"), Volume = volume.FsmVariables.FindFsmFloat("Volume") });
            }
        }
    }
    static bool Capture(Receiver c, out State state)
    {
        state = new State { Kind = c.Kind, Volume = c.Volume.Value, Tune = c.Tune == null ? 0 : c.Tune.Value, Channel = (byte)(c.Channel != null && c.Channel.Value ? 1 : 0),
            Power = c.Power == null ? c.Volume.Value > 0 : c.Power.Value, RadioMode = c.Mode == null || c.Mode.Value };
        return state.Valid;
    }
    void Enter(PlayMakerFSM fsm, string state)
    {
        if (fsm == null || !fsm.Fsm.Started || !fsm.gameObject.activeInHierarchy || fsm.GetState(state) == null) return;
        string name = "MSCCOOP_RADIO_" + state;
        if (!transitions.TryGetValue(fsm, out var names)) { names = new HashSet<string>(); transitions.Add(fsm, names); }
        if (names.Add(name)) fsm.AddSharedGlobalTransition(name, state); fsm.SendEvent(name);
    }
    static bool Ready(PlayMakerFSM fsm) => fsm != null && fsm.Fsm.Started && fsm.gameObject.activeInHierarchy;
    void Apply(Receiver c)
    {
        if (!c.HasCanonical || c.Root == null) return;
        var state = c.Canonical; bool nativeDiffers = !Capture(c, out var current) || !current.Same(state);
        bool tune = c.Kind == 0 && (!c.TuneApplied || c.AppliedTune != state.Tune || c.Tune.Value != state.Tune);
        bool controls = !c.ControlsApplied || !c.AppliedControls.Same(state) || nativeDiffers;
        applying = true;
        try
        {
            c.Volume.Value = state.Volume; if (c.Tune != null) c.Tune.Value = state.Tune;
            if (c.Power != null) c.Power.Value = state.Power; if (c.Channel != null) c.Channel.Value = state.Channel == 1; if (c.ChannelInt != null) c.ChannelInt.Value = state.Channel;
            if (c.Mode != null) c.Mode.Value = state.RadioMode; c.Observed = state;
            if (tune)
            {
                c.TuneApplied = false;
                if (Ready(c.Tuner)) { Enter(c.Tuner, "Wait1"); c.TuneApplied = true; c.AppliedTune = state.Tune; }
            }
            if (controls)
            {
                c.ControlsApplied = false;
                if (Ready(c.VolumeFsm))
                {
                    if (c.Kind == 0)
                    {
                        var mirror = c.VolumeFsm.FsmVariables.FindFsmFloat("Tune"); if (mirror != null) mirror.Value = state.Tune;
                        Enter(c.VolumeFsm, "Rotate knob");
                    }
                    else if (c.Kind == 1) { Enter(c.VolumeFsm, "Rotate knob"); Enter(c.PowerFsm, state.Power ? "Check channel" : "Off"); }
                    else if (c.Kind == 2)
                    {
                        if (state.Volume > 0) { c.Volume.Value = state.Volume - .1f; Enter(c.VolumeFsm, "On"); c.Volume.Value = state.Volume; }
                        else Enter(c.VolumeFsm, "Off");
                        Enter(c.ModeFsm, state.RadioMode ? "On" : "Off");
                    }
                    else { Enter(c.VolumeFsm, "Wait1"); Enter(c.PowerFsm, state.Power ? "On" : "Off"); }
                    c.ControlsApplied = true; c.AppliedControls = state;
                }
            }
            c.PendingApply = !c.ControlsApplied || c.Kind == 0 && !c.TuneApplied;
        }
        finally { applying = false; }
    }
    uint NativeSelected()
    {
        if (channels == null || channels.parent == null || fetch == null || fetch.ActiveStateName == "Off") return 0;
        foreach (var c in receivers.Values) if (c.Root != null && c.Root.gameObject.activeInHierarchy && c.VolumeFsm.gameObject.activeInHierarchy && Capture(c, out var value) && value.Power && value.RadioMode && c.Speaker == channels.parent.gameObject) return c.Id;
        return 0;
    }
    void SelectNative()
    {
        if (channels == null || fetch == null) return;
        applying = true;
        try
        {
            if (selected == 0) { if (fetch.ActiveStateName != "Off") Enter(fetch, "Off"); return; }
            if (!receivers.TryGetValue(selected, out var c) || !c.HasCanonical || !c.Canonical.Power || !c.Canonical.RadioMode || c.Root == null) return;
            if (NativeSelected() == selected) return;
            if (c.Kind == 0) Enter(c.VolumeFsm, "Check tune");
            else if (c.Kind == 1) Enter(c.PowerFsm, "Check channel");
            else if (c.Kind == 2) Enter(c.ChannelFsm, "State 1");
        }
        finally { applying = false; }
    }
    void Send(Packet p, Connection to = null)
    {
        var w = session.BeginMessage(Message); WritePacket(w, p); if (w.Overflow) { Rejected++; return; }
        if (to != null) session.Send(to, Channel.Control); else if (session.IsHost) session.Broadcast(Channel.Control); else session.Send(session.HostConnection, Channel.Control); Sent++;
    }
    void Broadcast(Receiver c)
    { if (c.HasCanonical) Send(new Packet { Mode = Snapshot, Receiver = c.Id, Sequence = revision, Selected = selected, Value = c.Canonical }); }
    void Accept(Receiver c, State value, bool select, bool advance, bool nativeAlreadyApplied = false)
    {
        c.Canonical = value; c.HasCanonical = true;
        if (!nativeAlreadyApplied) Apply(c);
        else { c.ControlsApplied = c.TuneApplied = true; c.AppliedControls = value; c.AppliedTune = value.Tune; }
        if (select) selected = value.Power && value.RadioMode && c.Kind != 3 ? c.Id : 0;
        if (!nativeAlreadyApplied && advance && c.Kind == 2 && !value.RadioMode && cdAudio != null) cdAudio.SendEvent("PLAY CD");
        Next(ref revision); SelectNative(); Broadcast(c); fullAt = 0;
    }
    public void Update()
    {
        if (!Active) return;
        if (session.Now >= discoverAt) { discoverAt = session.Now + 2; Discover(); }
        if (!session.IsHost) { foreach (var p in paused) if (p.Fsm != null && p.Fsm.enabled) p.Fsm.enabled = false; return; }
        uint native = NativeSelected(); if (native != selected) { selected = native; Next(ref revision); fullAt = 0; }
        if (session.Now >= fullAt) { fullAt = session.Now + 1; foreach (var c in receivers.Values) Broadcast(c); }
        if (session.Now >= audioAt) { audioAt = session.Now + .5; SendAudio(); }
    }
    public void LateUpdate()
    {
        if (!Active) return;
        foreach (var c in receivers.Values)
        {
            if (c.PendingApply && (Ready(c.VolumeFsm) || c.Kind == 0 && !c.TuneApplied && Ready(c.Tuner))) Apply(c);
            if (!c.Dirty) continue; c.Dirty = false;
            bool select = c.Select, advance = c.Advance; c.Select = c.Advance = false;
            if (!Capture(c, out var state)) continue;
            bool changed = !state.Same(c.Observed); c.Observed = state;
            if (!changed && !advance && (!select || NativeSelected() == selected)) continue;
            if (session.IsHost) Accept(c, state, select, advance, true);
            else Send(new Packet { Mode = Intent, Receiver = c.Id, Sequence = Next(ref sequence), Value = state, Select = select, Advance = advance });
        }
        if (!session.IsHost) SelectNative();
    }
    void Receive(Connection from, MessageType type, BitReader reader)
    {
        if (type != Message || !Active) return;
        if (!TryReadPacket(reader, out var p)) { Rejected++; return; }
        if (p.Mode == Audio)
        {
            if (session.IsHost || from != session.HostConnection || p.Sequence <= seenAudio) { Rejected++; return; }
            seenAudio = p.Sequence; ReceiveAudio(p); return;
        }
        if (!receivers.TryGetValue(p.Receiver, out var c) || c.Kind != p.Value.Kind || p.Selected != 0 && !receivers.ContainsKey(p.Selected)) { Rejected++; return; }
        if (p.Mode == Intent)
        {
            Vector3? position = from == null ? null : ActorWorldPosition?.Invoke(from.Slot);
            float distance = position.HasValue && c.Root != null ? (position.Value - c.Root.position).sqrMagnitude : float.PositiveInfinity;
            if (!session.IsHost || from == null || from.Slot >= Protocol.MaxPlayers || !ValidIntent(from.Slot, from.Established, p.Sequence, c.LastIntent[from.Slot], distance)) { Rejected++; return; }
            c.LastIntent[from.Slot] = p.Sequence; Accept(c, p.Value, p.Select, p.Advance); Applied++; return;
        }
        if (session.IsHost || from != session.HostConnection || p.Sequence <= c.Seen) { Rejected++; return; }
        c.Seen = p.Sequence; c.Canonical = p.Value; c.HasCanonical = true; Apply(c);
        if (p.Sequence >= seenSelection) { seenSelection = p.Sequence; selected = p.Selected; }
        SelectNative(); Applied++;
    }
    uint ClipId(AudioClip clip)
    {
        if (clip == null) return 0;
        if (clipIds.TryGetValue(clip, out var id)) return id;
        id = Fnv.Hash32(clip.name + "|" + clip.samples + "|" + clip.frequency + "|" + clip.channels);
        if (id == 0) return 0;
        if (clips.TryGetValue(id, out var previous) && previous != clip && (previous.samples != clip.samples || previous.frequency != clip.frequency || previous.channels != clip.channels)) return 0;
        clips[id] = clip; clipIds[clip] = id; return id;
    }
    void RefreshClips() { foreach (var clip in Resources.FindObjectsOfTypeAll<AudioClip>()) ClipId(clip); clipRefreshAt = session.Now + 2; }
    void SendAudio()
    {
        var result = new List<SourceState>(MaxSources);
        for (byte i = 0; i < sources.Length; i++) if (sources[i] != null)
        {
            var source = sources[i]; uint clip = ClipId(source.clip);
            result.Add(new SourceState { Source = i, Clip = clip, Offset = clip == 0 ? 0 : source.time, Playing = clip != 0 && source.isPlaying, Loop = source.loop });
        }
        if (result.Count != 0) Send(new Packet { Mode = Audio, Sequence = Next(ref audioSequence), HostTime = (float)session.HostTime, Sources = result.ToArray() });
    }
    void ReceiveAudio(Packet p)
    {
        foreach (var state in p.Sources)
        {
            var source = sources[state.Source]; if (source == null) continue;
            if (state.Clip == 0) { source.Stop(); source.clip = null; continue; }
            if (!clips.TryGetValue(state.Clip, out var clip))
            {
                if (session.Now >= clipRefreshAt) RefreshClips();
                if (!clips.TryGetValue(state.Clip, out clip)) { source.Stop(); MissingClips++; continue; }
            }
            bool changed = source.clip != clip; if (changed) { source.Stop(); source.clip = clip; }
            source.loop = state.Loop; float target = SeekOffset(state.Offset, p.HostTime, session.HostTime, clip.length, state.Playing, state.Loop);
            if (changed || Math.Abs(source.time - target) > .18f) source.time = target;
            if (state.Playing) { if (!source.isPlaying && source.gameObject.activeInHierarchy) source.Play(); }
            else if (source.isPlaying) source.Pause();
            Applied++;
        }
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus); writer.WriteLine("receiverId\tkey\tkind\ttune\tvolume\tpower\tchannel\tradioMode\tselected\tspeaker\tnativeVolume\tnativeTune");
        foreach (var c in receivers.Values) writer.WriteLine(c.Id.ToString("x8") + "\t" + c.Key + "\t" + c.Kind + "\t" + c.Canonical.Tune.ToString("R", CultureInfo.InvariantCulture) + "\t" + c.Canonical.Volume.ToString("R", CultureInfo.InvariantCulture) + "\t" + c.Canonical.Power + "\t" + c.Canonical.Channel + "\t" + c.Canonical.RadioMode + "\t" + (c.Id == selected) + "\t" + (c.Speaker == null ? "none" : PathOf(c.Speaker.transform)) + "\t" + c.Volume.Value + "\t" + c.Tune?.Value);
        for (int i = 0; i < sources.Length; i++) if (sources[i] != null) writer.WriteLine("audio\t" + i + "\t" + sources[i].clip?.name + "\t" + sources[i].time + "\t" + sources[i].isPlaying + "\t" + sources[i].mute + "\t" + sources[i].volume);
    }
}
