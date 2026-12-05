using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Native lightning and storm-related house decisions originate on the host.
// Local distance, thunder delay, billboards and owned-body forces remain native.
sealed class WorldEffectsSync(ObjectRegistry registry)
{
    const string StrikeEvent = "SATSUMACOOP_WORLD_STRIKE";
    const string HousePrefix = "SATSUMACOOP_WORLD_HOUSE_";
    const string FuseEvent = "SATSUMACOOP_WORLD_FUSE";
    static readonly string[] HouseStates = { "Lights off 2", "Ring phone", "Cut off", "Reset mat" };
    sealed class Profile
    {
        public byte Channel; public PlayMakerFSM Fsm; public FsmFloat X, Y;
        public bool Pending; public float PendingX, PendingY; public double Expires;
        public uint Seen;
    }
    sealed class SavedState { public PlayMakerFSM Fsm; public FsmState State; public FsmStateAction[] Original; public FsmStateAction Before, After; }
    sealed class SavedGlobals { public PlayMakerFSM Fsm; public FsmTransition[] Original; }
    sealed class QueuedFuse { public uint Id; public double Expires; }
    sealed class QueuedHouse { public byte Kind; public float Duration; public bool Power; public double Expires; }
    sealed class Instant(Action callback) : FsmStateAction { public override void OnEnter() { callback(); Finish(); } }
    sealed class Conditional(WorldEffectsSync owner, FsmStateAction original) : FsmStateAction
    {
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void OnEnter() { if (!owner.Active || owner.session.IsHost) original.OnEnter(); Finish(); }
    }
    sealed class HostWait(WorldEffectsSync owner, Wait original) : FsmStateAction
    {
        float deadline;
        float Now => original.realTime ? Time.realtimeSinceStartup : Time.time;
        public override void OnEnter() { deadline = Now + Mathf.Max(0, original.time.Value); }
        public override void OnUpdate()
        {
            if (owner.Active && !owner.session.IsHost || Now < deadline) return;
            if (original.finishEvent != null) Fsm.Event(original.finishEvent);
            Finish();
        }
    }
    readonly List<Profile> channels = new();
    readonly List<SavedState> states = new();
    readonly List<SavedGlobals> globals = new();
    readonly List<QueuedFuse> fuses = new();
    readonly List<QueuedHouse> houseEvents = new();
    readonly HashSet<uint> fuseIds = new();
    Session session; PlayMakerFSM house; FsmBool electricity; FsmFloat blackout;
    bool ready, applying; uint sequence, lastReceived; double nextPower;
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Rejected { get; private set; }
    bool Active => ready && session != null && session.State == SessionState.Connected;
    public string DebugStatus => "Гроза: каналов=" + channels.Count + "; передано=" + Sent + "; применено=" + Applied + "; отклонено=" + Rejected;
    public void Attach(Session value) { Detach(); session = value; session.MessageReceived += Receive; }
    public void Detach() { if (session != null) session.MessageReceived -= Receive; Restore(); session = null; }
    public void OnLevelLoaded() => Restore();
    void Restore()
    {
        ready = false;
        for (int savedAt = states.Count - 1; savedAt >= 0; savedAt--)
        {
            var saved = states[savedAt];
            if (saved.Before != null) ReplaceActive(saved.State, saved.After, saved.Before);
            else if (saved.After != null) saved.State.ActiveActions.Remove(saved.After);
            saved.State.Actions = saved.Original;
            if (saved.Fsm != null && saved.Fsm.Fsm.Started && saved.Fsm.ActiveStateName == saved.State.Name)
                foreach (var action in saved.Original) if (action is Wait wait && action.Enabled) wait.OnEnter();
        }
        foreach (var saved in globals) if (saved.Fsm != null) saved.Fsm.Fsm.GlobalTransitions = saved.Original;
        states.Clear(); globals.Clear(); channels.Clear(); fuses.Clear(); houseEvents.Clear(); fuseIds.Clear(); house = null; electricity = null; blackout = null;
        sequence = lastReceived = 0; nextPower = 0;
    }
    SavedState Save(PlayMakerFSM fsm, FsmState state)
    { var saved = new SavedState { Fsm = fsm, State = state, Original = state.Actions }; states.Add(saved); return saved; }
    static void ReplaceActive(FsmState state, FsmStateAction before, FsmStateAction after)
    {
        int at = state.ActiveActions.IndexOf(before); if (at < 0) return;
        after.Active = before.Active; after.Entered = before.Entered; after.Finished = before.Finished;
        state.ActiveActions[at] = after;
    }
    static T Init<T>(T action, FsmState state) where T : FsmStateAction { action.Init(state); return action; }
    void Insert(PlayMakerFSM fsm, string stateName, int index, Action callback)
    {
        var state = fsm.GetState(stateName); var saved = Save(fsm, state); var actions = new List<FsmStateAction>(state.Actions);
        saved.After = Init(new Instant(callback), state);
        actions.Insert(index, saved.After); state.Actions = actions.ToArray();
    }
    void Wrap(PlayMakerFSM fsm, string stateName, int index, bool wait)
    {
        var state = fsm.GetState(stateName); var saved = Save(fsm, state); var actions = (FsmStateAction[])state.Actions.Clone();
        saved.Before = actions[index];
        actions[index] = wait ? Init<FsmStateAction>(new HostWait(this, (Wait)actions[index]), state) : Init<FsmStateAction>(new Conditional(this, actions[index]), state);
        saved.After = actions[index]; ReplaceActive(state, saved.Before, saved.After);
        state.Actions = actions;
        // A newly installed wait has not received OnEnter when this state was already active.
        if (wait && fsm.Fsm.Started && fsm.ActiveStateName == stateName) actions[index].OnEnter();
    }
    public void OnGameReady()
    {
        Restore(); if (session == null) return;
        var all = Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM));
        for (byte i = 0; i < 4; i++)
        {
            string expected = "MAP/CloudSystem/Clouds/Thunder/Thunder " + (i + 1);
            PlayMakerFSM fsm = null;
            foreach (PlayMakerFSM candidate in all) if (candidate.FsmName == "Logic" && Path(candidate.transform) == expected) { fsm = candidate; break; }
            if (fsm == null) continue;
            if (!fsm.Fsm.Initialized) fsm.Fsm.Init(fsm);
            var show = fsm.GetState("Show lightning"); var first = fsm.GetState("Wait light"); var sound = fsm.GetState("Sound");
            var x = fsm.FsmVariables.FindFsmFloat("X"); var y = fsm.FsmVariables.FindFsmFloat("Y");
            if (show == null || show.Actions.Length != 9 || show.Actions[0] is not RandomFloat || show.Actions[1] is not RandomFloat ||
                show.Actions[8] is not SendEvent || first == null || first.Actions.Length != 3 || first.Actions[2] is not Wait ||
                sound == null || sound.Actions.Length != 5 || sound.Actions[4] is not Wait || x == null || y == null)
            { ModConsole.Warning("Кооператив: неизвестный профиль молнии " + expected); continue; }
            var p = new Profile { Channel = i, Fsm = fsm, X = x, Y = y }; channels.Add(p);
            globals.Add(new SavedGlobals { Fsm = fsm, Original = fsm.Fsm.GlobalTransitions });
            fsm.AddSharedGlobalTransition(StrikeEvent, "Show lightning");
            Wrap(fsm, "Wait light", 2, true); Wrap(fsm, "Sound", 4, true);
            Wrap(fsm, "Show lightning", 0, false); Wrap(fsm, "Show lightning", 1, false); Wrap(fsm, "Show lightning", 8, false);
            Insert(fsm, "Show lightning", 2, () => { if (Active && session.IsHost) Send(0, p.Channel, p.X.Value, p.Y.Value, 0, 0); });
        }
        foreach (PlayMakerFSM candidate in all) if (candidate.FsmName == "Status" && Path(candidate.transform) == "YARD/Building/Dynamics/HouseElectricity") { house = candidate; break; }
        if (house != null && !house.Fsm.Initialized) house.Fsm.Init(house);
        electricity = PlayMakerGlobals.Instance.Variables.FindFsmBool("HouseElectricity");
        if (house != null && Array.TrueForAll(HouseStates, s => house.GetState(s) != null) && house.GetState("Blow fuse")?.Actions.Length == 2)
        {
            blackout = house.FsmVariables.FindFsmFloat("Blackout");
            globals.Add(new SavedGlobals { Fsm = house, Original = house.Fsm.GlobalTransitions });
            for (byte i = 0; i < HouseStates.Length; i++)
            {
                byte choice = i; house.AddSharedGlobalTransition(HousePrefix + i, HouseStates[i]);
                Insert(house, HouseStates[i], 0, () => { if (Active && session.IsHost && !applying) Send((byte)(choice + 1), 0, 0, 0, blackout == null ? 0 : blackout.Value, 0); });
            }
        }
        // Observe the actual delayed native BLOWFUSE activation, rather than recreating
        // PlayMaker's potentially 50-minute/pause-sensitive scheduled event on the peer.
        foreach (var target in registry.Fsms)
        {
            if (target == null || target.FsmName != "Use" || !NativeFuseKey(registry.FsmKey(target))) continue;
            if (!target.Fsm.Initialized) target.Fsm.Init(target);
            FsmState broken = null;
            // Native BLOWFUSE is a local Set data transition, not a global event.
            var setData = target.GetState("Set data");
            if (setData != null) foreach (var route in setData.Transitions)
                if (route.EventName == "BLOWFUSE") { broken = target.GetState(route.ToState); break; }
            if (broken == null || !registry.TryGetFsmId(target, out var id)) continue;
            if (broken.Name != "State 6" || broken.Actions.Length != 1 || broken.Actions[0] is not SetIntValue) continue;
            globals.Add(new SavedGlobals { Fsm = target, Original = target.Fsm.GlobalTransitions });
            target.AddSharedGlobalTransition(FuseEvent, broken.Name);
            fuseIds.Add(id); uint holderId = id;
            Insert(target, broken.Name, 0, () => { if (Active && session.IsHost) Send(5, 0, 0, 0, 0, holderId); });
        }
        ready = channels.Count != 0; Sent = Applied = Rejected = 0;
    }
    void Send(byte kind, byte channel, float x, float y, float duration, uint fsm)
    {
        if (sequence == uint.MaxValue) return;
        var w = session.BeginMessage(MessageType.WorldEffects); Write(w, kind, channel, ++sequence, session.HostTime, x, y, duration, fsm, electricity != null && electricity.Value);
        session.Broadcast(Channel.Control); Sent++;
    }
    static void Write(BitWriter w, byte kind, byte channel, uint revision, double time, float x, float y, float duration, uint fsm, bool power)
    {
        w.WriteByte(kind); w.WriteByte(channel); w.WriteUInt(revision); w.WriteUInt((uint)(time * 1000));
        w.WriteFloat(x); w.WriteFloat(y); w.WriteFloat(duration); w.WriteUInt(fsm); w.WriteBool(power);
    }
    public static bool TryRead(BitReader r, out byte kind, out byte channel, out uint revision, out double time, out float x, out float y, out float duration, out uint fsm, out bool power)
    {
        kind = r.ReadByte(); channel = r.ReadByte(); revision = r.ReadUInt(); time = r.ReadUInt() / 1000.0;
        x = r.ReadFloat(); y = r.ReadFloat(); duration = r.ReadFloat(); fsm = r.ReadUInt(); power = r.ReadBool();
        return !r.Overflow && r.RemainingBits <= 7 && kind <= 6 && channel < 4 && revision != 0 && Finite(x) && Math.Abs(x) <= 1100 &&
            Finite(y) && Math.Abs(y) <= 1100 && Finite(duration) && duration >= 0 && duration <= 3000 &&
            (kind == 0 ? fsm == 0 : channel == 0 && x == 0 && y == 0 && (kind == 5 ? fsm != 0 && duration == 0 : fsm == 0));
    }
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    void Receive(Connection from, MessageType type, BitReader r)
    {
        if (type != MessageType.WorldEffects) return;
        if (!Active || session.IsHost || from == null || from != session.HostConnection || !from.Established ||
            !TryRead(r, out var kind, out var channel, out var revision, out var time, out var x, out var y, out var duration, out var fsm, out var power) ||
            revision <= lastReceived || Math.Abs(time - session.HostTime) > 5) { Rejected++; return; }
        Profile strike = kind == 0 ? channels.Find(p => p.Channel == channel) : null;
        PlayMakerFSM fuse = kind == 5 ? registry.FindFsm(fsm) : null;
        if (kind == 0 && strike == null || kind >= 1 && kind <= 4 && (house == null || houseEvents.Count >= 8) ||
            kind == 5 && (fuse == null || !fuseIds.Contains(fsm) || fuses.Count >= 8)) { Rejected++; return; }
        lastReceived = revision;
        if (kind != 0 && electricity != null) electricity.Value = power;
        if (strike != null) { strike.Pending = true; strike.PendingX = x; strike.PendingY = y; strike.Expires = session.Now + 3; strike.Seen = revision; }
        else if (kind == 5)
        {
            fuses.Add(new QueuedFuse { Id = fsm, Expires = session.Now + 30 });
        }
        else if (kind >= 1 && kind <= 4)
            houseEvents.Add(new QueuedHouse { Kind = kind, Duration = duration, Power = power, Expires = session.Now + 30 });
        Applied++;
    }
    public void Update()
    {
        if (!Active) return;
        if (session.IsHost && session.Now >= nextPower) { nextPower = session.Now + 2; Send(6, 0, 0, 0, 0, 0); }
        foreach (var p in channels)
        {
            if (!p.Pending) continue;
            if (session.Now > p.Expires) { p.Pending = false; continue; }
            if (!p.Fsm.enabled || !p.Fsm.gameObject.activeInHierarchy || !p.Fsm.Fsm.Started) continue;
            p.Pending = false; p.X.Value = p.PendingX; p.Y.Value = p.PendingY;
            p.Fsm.SendEvent(StrikeEvent);
        }
        for (int i = fuses.Count - 1; i >= 0; i--)
        {
            var queued = fuses[i];
            if (session.Now > queued.Expires) { fuses.RemoveAt(i); continue; }
            var target = registry.FindFsm(queued.Id);
            if (target == null || !target.enabled || !target.gameObject.activeInHierarchy || !target.Fsm.Started) continue;
            target.SendEvent(FuseEvent); fuses.RemoveAt(i);
        }
        if (house != null && house.enabled && house.gameObject.activeInHierarchy && house.Fsm.Started)
            while (houseEvents.Count != 0)
            {
                var command = houseEvents[0]; houseEvents.RemoveAt(0);
                if (session.Now > command.Expires) continue;
                if (electricity != null) electricity.Value = command.Power;
                if (blackout != null) blackout.Value = command.Duration;
                applying = true; try { house.SendEvent(HousePrefix + (command.Kind - 1)); } finally { applying = false; }
            }
        else for (int i = houseEvents.Count - 1; i >= 0; i--) if (session.Now > houseEvents[i].Expires) houseEvents.RemoveAt(i);
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus);
        writer.WriteLine("houseBound=" + (house != null) + "\tfuses=" + fuseIds.Count + "\tpendingHouse=" + houseEvents.Count + "\tpendingFuses=" + fuses.Count);
        writer.WriteLine("channel\tstate\tx\ty\tpending\trevision");
        foreach (var p in channels) writer.WriteLine(p.Channel + "\t" + p.Fsm.ActiveStateName + "\t" + p.X.Value + "\t" + p.Y.Value + "\t" + p.Pending + "\t" + p.Seen);
    }
    static bool NativeFuseKey(string key)
    {
        // Assembly renames each live holder to fuse holder(Clone); the registry retains its native identity.
        for (int i = 1; i <= 7; i++)
            if (key == "s:YARD/Building/Dynamics/FuseTable/Fusetable/Fuse" + i + "Pivot/fuseholder" + i.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + "#Use") return true;
        return false;
    }
    static string Path(Transform t) => t.parent == null ? t.name : Path(t.parent) + "/" + t.name;
}
