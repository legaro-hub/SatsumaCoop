using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Exact native containers only. Fermentation, filling triggers and heater clocks
// run once on the host. A guest's personal ladle uses acknowledged transactions,
// never a difference between two independently simulated container values.
sealed class ConsumableSync(ObjectRegistry registry)
{
    const MessageType StateType = (MessageType)85, IntentType = (MessageType)86, SteamType = (MessageType)87;
    const int MaxFields = 96, MaxPending = 32;
    const string SteamEvent = "SATCOOP_STEAM", IdleEvent = "SATCOOP_STEAM_IDLE";
    static readonly string[] SaunaPaths = { "YARD/Building/SAUNA/Sauna", "COTTAGE/Sauna" };
    sealed class Field
    {
        public uint Id, ObjectId; public string Name; public float Min, Max;
        public FsmFloat Float; public FsmBool Bool; public GameObject Object, ActiveObject;
        public float Read() => Float != null ? Float.Value : Bool != null ? (Bool.Value ? 1 : 0) : ReadActiveObject();
        public void Set(float value) { if (Float != null) Float.Value = value; else if (Bool != null) Bool.Value = value != 0; else SetActiveObject(value != 0); }
        // Keep native Unity object access out of the scalar path. The exact
        // production sender/receiver can then be audited on the managed runtime.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        float ReadActiveObject() => ActiveObject != null && ActiveObject.activeSelf ? 1 : 0;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        void SetActiveObject(bool value) { if (ActiveObject != null) ActiveObject.SetActive(value); }
        public bool Valid(float value) => Finite(value) && value >= Min && value <= Max && (Float != null || value == 0 || value == 1);
    }
    sealed class FsmFlag { public PlayMakerFSM Fsm; public bool Enabled; }
    sealed class ActionFlag { public FsmStateAction Action; public bool Enabled; }
    sealed class Replacement { public FsmState State; public int Index; public FsmStateAction Original, Wrapper; }
    sealed class Stove { public byte Id; public PlayMakerFSM Steam, Simulation; public FsmFloat Heat; public bool Applying, Personal; public uint Sequence, Received; public double Last = -100; }
    sealed class Pending { public uint Sequence, Field; }
    sealed class Beer { public GameObject Object; public Transform Hand; public double Until; }
    sealed class LadleAction(ConsumableSync sync, FsmStateAction original, uint field) : FsmStateAction
    {
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void OnEnter()
        {
            if (!sync.Active) { original.Finished = false; original.OnEnter(); }
            else sync.lastPickupSucceeded = sync.TakeWater(field);
            Finish();
        }
    }
    sealed class LadleLoadedAction(ConsumableSync sync, FsmStateAction original) : FsmStateAction
    {
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void OnEnter()
        {
            if (!sync.Active || sync.lastPickupSucceeded) { original.Finished = false; original.OnEnter(); }
            else if (sync.ladleWater != null) sync.ladleWater.Value = false;
            Finish();
        }
    }
    sealed class PersonalAction(ConsumableSync sync, Stove stove, FsmStateAction original, bool cleaning) : FsmStateAction
    {
        bool run;
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void OnEnter()
        {
            run = !sync.Active || stove.Personal && (!cleaning || sync.Near(stove));
            if (!run) { Finish(); return; }
            original.Finished = false; original.OnEnter(); if (original.Finished) Finish();
        }
        public override void OnUpdate() { if (run) { original.OnUpdate(); if (original.Finished) Finish(); } }
        public override void OnFixedUpdate() { if (run) original.OnFixedUpdate(); }
        public override void OnLateUpdate() { if (run) original.OnLateUpdate(); }
        public override void OnExit() { if (run) original.OnExit(); }
    }
    readonly Dictionary<uint, Field> fields = new();
    readonly Dictionary<FsmFloat, Field> floatFields = new();
    readonly List<FsmFlag> disabledFsms = new();
    readonly List<ActionFlag> disabledActions = new();
    readonly List<Replacement> replacements = new();
    readonly Dictionary<PlayMakerFSM, Stove> stovesByFsm = new();
    readonly List<Stove> stoves = new();
    readonly HashSet<PlayMakerFSM> steamHooks = new(), throwHooks = new();
    readonly List<Pending> pending = new();
    readonly Dictionary<ulong, uint> lastIntent = new();
    readonly Dictionary<ulong, bool> loaded = new();
    readonly Dictionary<ulong, double> thrownUntil = new();
    readonly List<Beer> beers = new();
    Session session; PlayMakerFSM ladle, kilju; Transform player; FsmBool ladleWater;
    GameObject beerTemplate;
    bool ready, lastPickupSucceeded; uint epoch, receivedEpoch, receivedAck, revision, receivedRevision, intentSequence, lastLadleSequence; double nextSnapshot;
    public Func<ulong, Transform> RemoteHand { get; set; }
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Accepted { get; private set; }
    public int Rejected { get; private set; }
    public int SteamSent { get; private set; }
    public int SteamPlayed { get; private set; }
    public int DrinksShown { get; private set; }
    public int MissingDrinkHand { get; private set; }
    public int FieldCount => fields.Count;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    ulong LocalId => session?.Players[session.LocalSlot]?.Id ?? 0;
    public void Attach(Session value) { Detach(); session = value; if (session != null) session.MessageReceived += OnMessage; }
    public void Detach() { if (session != null) session.MessageReceived -= OnMessage; ReleaseScene(); session = null; }
    public void OnLevelLoaded() { ReleaseScene(); steamHooks.Clear(); throwHooks.Clear(); }
    void ReleaseScene()
    {
        ready = false;
        foreach (var flag in disabledFsms) if (flag.Fsm != null) flag.Fsm.enabled = flag.Enabled;
        foreach (var flag in disabledActions) flag.Action.Enabled = flag.Enabled;
        foreach (var item in replacements)
        {
            var actions = item.State.Actions;
            if (item.Index < actions.Length && actions[item.Index] == item.Wrapper) actions[item.Index] = item.Original;
            item.State.Actions = actions;
        }
        foreach (var beer in beers) if (beer.Object != null) UnityEngine.Object.Destroy(beer.Object);
        disabledFsms.Clear(); disabledActions.Clear(); replacements.Clear(); fields.Clear(); floatFields.Clear(); stoves.Clear(); stovesByFsm.Clear(); pending.Clear(); lastIntent.Clear(); loaded.Clear(); thrownUntil.Clear(); beers.Clear();
        player = null; ladle = kilju = null; ladleWater = null; beerTemplate = null;
        epoch = receivedEpoch = receivedAck = revision = receivedRevision = intentSequence = lastLadleSequence = 0; nextSnapshot = 0;
    }
    void Disable(PlayMakerFSM fsm)
    {
        if (fsm == null) return;
        foreach (var item in disabledFsms) if (item.Fsm == fsm) return;
        disabledFsms.Add(new FsmFlag { Fsm = fsm, Enabled = fsm.enabled }); fsm.enabled = false;
    }
    void Disable(FsmStateAction action) { disabledActions.Add(new ActionFlag { Action = action, Enabled = action.Enabled }); action.Enabled = false; }
    void Replace(FsmState state, int index, FsmStateAction replacement)
    {
        var actions = state.Actions; var original = actions[index]; replacement.Enabled = original.Enabled; replacement.Init(state);
        replacements.Add(new Replacement { State = state, Index = index, Original = original, Wrapper = replacement }); actions[index] = replacement; state.Actions = actions;
    }
    static PlayMakerFSM Find(Transform parent, string path, string name)
    {
        var child = path.Length == 0 ? parent : parent.Find(path); return child == null ? null : child.gameObject.GetPlayMaker(name);
    }
    void Bind(PlayMakerFSM fsm, uint objectId, string name, float min, float max, bool boolean = false)
    {
        if (fsm == null || fields.Count >= MaxFields) return;
        var value = boolean ? null : fsm.FsmVariables.FindFsmFloat(name);
        var flag = boolean ? fsm.FsmVariables.FindFsmBool(name) : null;
        if (value == null && flag == null) return;
        var field = new Field { Id = Fnv.Hash32(fsm.FsmName + ":" + name, objectId), ObjectId = objectId, Name = name, Min = min, Max = max, Float = value, Bool = flag, Object = fsm.gameObject };
        if (fields.ContainsKey(field.Id)) return;
        fields[field.Id] = field; if (value != null) floatFields[value] = field;
    }
    static object Member(object obj, string name)
    {
        if (obj == null) return null;
        var type = obj.GetType(); var field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
        if (field != null) return field.GetValue(obj);
        var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance); return prop == null ? null : prop.GetValue(obj, null);
    }
    static GameObject Target(FsmStateAction action)
    {
        var target = Member(action, "gameObject");
        var direct = target as FsmGameObject; if (direct != null) return direct.Value;
        var owner = target as FsmOwnerDefault;
        if (owner == null) return null;
        return (int)owner.OwnerOption == 0 ? action.Fsm.GameObject : owner.GameObject.Value;
    }
    void BindPresentation(PlayMakerFSM fsm, uint rootId)
    {
        if (fsm == null) return;
        foreach (var state in fsm.FsmStates) foreach (var action in state.Actions)
        {
            if (action.GetType().Name != "ActivateGameObject") continue;
            var go = Target(action); if (go == null || !go.transform.IsChildOf(fsm.transform) || go == fsm.gameObject) continue;
            var path = RelativePath(go.transform, fsm.transform); var id = Fnv.Hash32("active:" + path, rootId);
            if (!fields.ContainsKey(id) && fields.Count < MaxFields) fields[id] = new Field { Id = id, ObjectId = rootId, Name = "active:" + path, Min = 0, Max = 1, Object = go, ActiveObject = go };
        }
    }
    static string RelativePath(Transform child, Transform root)
    {
        var path = child.name; for (var t = child.parent; t != null && t != root; t = t.parent) path = t.name + "/" + path; return path;
    }
    public void OnGameReady()
    {
        if (session == null) return;
        ReleaseScene(); var playerGo = GameObject.Find("PLAYER"); if (playerGo != null) player = playerGo.transform;
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null) continue;
            if (obj.Go.name.StartsWith("water bucket(", StringComparison.Ordinal))
            {
                var level = Find(obj.Go.transform, "Water", "Level"); Bind(level, obj.Id, "Water", 0, 5);
                if (!session.IsHost) Disable(Find(obj.Go.transform, "BucketTrigger", "Level"));
            }
            else if (obj.Go.name.StartsWith("bucket(", StringComparison.Ordinal))
            {
                kilju = obj.Go.GetPlayMaker("Use");
                foreach (var name in new[] { "Water", "Sugar", "Vinegar" }) Bind(kilju, obj.Id, name, 0, 30);
                Bind(kilju, obj.Id, "Yeast", 0, 10); Bind(kilju, obj.Id, "Alcohol", 0, 1);
                Bind(kilju, obj.Id, "Sweetness", 0, 100000); Bind(kilju, obj.Id, "SugarWaterRatio", 0, 100000);
                Bind(kilju, obj.Id, "Time", 0, 10000000); Bind(kilju, obj.Id, "BrewTime", 1, 10000000);
                Bind(kilju, obj.Id, "KiljuFinished", 0, 1, true); Bind(kilju, obj.Id, "LidOn", 0, 1, true); BindPresentation(kilju, obj.Id);
                if (!session.IsHost)
                {
                    Disable(kilju); Disable(obj.Go.GetPlayMaker("Empty"));
                    Disable(Find(obj.Go.transform, "TriggerIngredients", "Level")); Disable(Find(obj.Go.transform, "BucketTrigger", "Level")); Disable(Find(obj.Go.transform, "TriggerFill", "Fill"));
                }
            }
        }
        for (byte i = 0; i < SaunaPaths.Length; i++) SetupStove(i);
        if (player != null)
        {
            var hand = player.Find("Pivot/AnimPivot/Camera/FPSCamera/FPSCamera/SaunaThrow");
            ladle = hand == null ? null : hand.gameObject.GetPlayMaker("Use"); ladleWater = ladle == null ? null : ladle.FsmVariables.FindFsmBool("Water");
            if (ladle != null)
            {
                foreach (var state in ladle.FsmStates)
                {
                    for (var i = 0; i < state.Actions.Length; i++)
                    {
                        var action = state.Actions[i];
                        if (action.GetType().Name == "SetBoolValue" && (state.Name == "Water is" || state.Name == "Water is 2")) { Replace(state, i, new LadleLoadedAction(this, action)); continue; }
                        if (action.GetType().Name != "SubtractFsmFloat") continue;
                        var target = Target(action); var fsmName = Member(action, "fsmName") as FsmString; var variable = Member(action, "variableName") as FsmString;
                        var targetFsm = target == null || fsmName == null ? null : target.GetPlayMaker(fsmName.Value);
                        var targetFloat = targetFsm == null || variable == null ? null : targetFsm.FsmVariables.FindFsmFloat(variable.Value);
                        if (targetFloat != null && floatFields.TryGetValue(targetFloat, out var field)) Replace(state, i, new LadleAction(this, action, field.Id));
                    }
                }
                if (throwHooks.Add(ladle)) ladle.FsmInject("Throw part", OnLocalThrow, index: 0);
            }
            var drink = player.Find("Pivot/AnimPivot/Camera/FPSCamera/FPSCamera/Drink");
            if (drink != null) foreach (var t in drink.GetComponentsInChildren<Transform>(true)) if (t.name.IndexOf("BeerBottle", StringComparison.OrdinalIgnoreCase) >= 0) { beerTemplate = t.gameObject; break; }
        }
        epoch = session.IsHost ? unchecked((uint)DateTime.UtcNow.Ticks) : 0; if (session.IsHost && epoch == 0) epoch = 1;
        ready = true; if (ladleWater != null) loaded[LocalId] = ladleWater.Value;
        if (fields.Count == 0) ModConsole.Warning("Кооператив: не найдены нативные ведра и сауна. Вода и брага не синхронизируются.");
    }
    void SetupStove(byte id)
    {
        var root = GameObject.Find(SaunaPaths[id]); if (root == null) return;
        var steam = Find(root.transform, id == 0 ? "Kiuas/StoveTrigger" : "Stove/StoveTrigger", "Steam");
        var sim = Find(root.transform, id == 0 ? "Simulation" : "Stove/Simulation", "Time"); if (steam == null || sim == null) return;
        var stove = new Stove { Id = id, Steam = steam, Simulation = sim, Heat = sim.FsmVariables.FindFsmFloat("StoveHeat") }; if (stove.Heat == null) return;
        stoves.Add(stove); stovesByFsm[steam] = stove;
        var rootId = Fnv.Hash32("sauna:" + id);
        foreach (var name in new[] { "StoveHeat", "SaunaHeat", "Time", "Power", "MaxHeat", "MaxSaunaHeat", "KnobRotation" }) Bind(sim, rootId, name, -1000, 1000000);
        BindPresentation(sim, rootId);
        if (!session.IsHost) Disable(sim);
        if (steamHooks.Add(steam))
        {
            steam.AddSharedGlobalTransition(SteamEvent, "Check stove heat"); steam.AddSharedGlobalTransition(IdleEvent, "Idle");
            steam.FsmInject("Check stove heat", () => OnNativeSteam(steam), index: 0);
        }
        foreach (var state in steam.FsmStates)
        {
            for (var i = 0; i < state.Actions.Length; i++)
            {
                var action = state.Actions[i]; var name = action.GetType().Name;
                if (!session.IsHost && name == "SubtractFsmFloat") { Disable(action); continue; }
                var prop = name == "SetProperty" ? Member(action, "targetProperty") : null;
                var targetType = prop == null ? "" : Member(prop, "TargetTypeName") as string ?? "";
                var personal = targetType.IndexOf("VignetteAndChromaticAberration", StringComparison.Ordinal) >= 0 || name == "FloatSubtract" || name == "SendEventByName";
                if (personal) Replace(state, i, new PersonalAction(this, stove, action, name != "SetProperty"));
            }
        }
    }
    bool Near(Stove stove)
    {
        if (player == null || stove.Steam == null) return false;
        var delta = player.position - stove.Steam.transform.position; return delta.x * delta.x + delta.z * delta.z <= 16 && Mathf.Abs(delta.y) <= 3;
    }
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    bool ChangeWater(uint fieldId)
    {
        if (!fields.TryGetValue(fieldId, out var field) || field.Name != "Water" || field.Max != 5 || field.Read() < .1999f) return false;
        field.Set(Mathf.Max(0, field.Read() - .2f)); return true;
    }
    bool TakeWater(uint fieldId)
    {
        if (!Active) return false;
        if (session.IsHost)
        {
            if (ChangeWater(fieldId)) { loaded[LocalId] = true; Accepted++; nextSnapshot = 0; return true; }
            return false;
        }
        if (pending.Count >= MaxPending || !ChangeWater(fieldId)) return false;
        intentSequence++; if (intentSequence == 0) intentSequence++;
        var w = session.BeginMessage(IntentType); w.WriteByte(1); w.WriteUInt(intentSequence); w.WriteUInt(fieldId); lastLadleSequence = intentSequence;
        if (session.Send(session.HostConnection, Channel.Control)) { pending.Add(new Pending { Sequence = intentSequence, Field = fieldId }); return true; }
        if (fields.TryGetValue(fieldId, out var field)) field.Set(Mathf.Min(5, field.Read() + .2f));
        return false;
    }
    void OnLocalThrow()
    {
        if (!Active) return;
        if (session.IsHost) ConsumeCharge(LocalId);
        else
        {
            intentSequence++; if (intentSequence == 0) intentSequence++;
            var w = session.BeginMessage(IntentType); w.WriteByte(2); w.WriteUInt(intentSequence); w.WriteUInt(0); lastLadleSequence = intentSequence; session.Send(session.HostConnection, Channel.Control);
        }
    }
    bool ConsumeCharge(ulong actor)
    {
        if (!loaded.TryGetValue(actor, out var hasWater) || !hasWater) return false;
        loaded[actor] = false; thrownUntil[actor] = session.Now + 5; return true;
    }
    void OnNativeSteam(PlayMakerFSM fsm)
    {
        if (!Active || !stovesByFsm.TryGetValue(fsm, out var stove) || stove.Applying) return;
        if (!session.IsHost)
        {
            var w = session.BeginMessage(SteamType); w.WriteByte(0); w.WriteByte(stove.Id); w.WriteUInt(++intentSequence); session.Send(session.HostConnection, Channel.Control);
            fsm.SendEvent(IdleEvent); return;
        }
        if (!AcceptSteam(stove, LocalId, true, false)) fsm.SendEvent(IdleEvent);
    }
    bool AcceptSteam(Stove stove, ulong actor, bool entered, bool debug)
    {
        if (!Finite(stove.Heat.Value) || stove.Heat.Value < 0 || stove.Heat.Value > 10000 || session.Now - stove.Last < .3 ||
            !debug && (!thrownUntil.TryGetValue(actor, out var until) || session.Now > until)) { Rejected++; return false; }
        thrownUntil.Remove(actor); stove.Last = session.Now; stove.Sequence++; if (stove.Sequence == 0) stove.Sequence++;
        stove.Personal = Near(stove);
        var w = session.BeginMessage(SteamType); w.WriteByte(1); w.WriteByte(stove.Id); w.WriteUInt(stove.Sequence); w.WriteFloat(stove.Heat.Value); session.Broadcast(Channel.Control);
        SteamSent++; if (!entered) ReplaySteam(stove); else SteamPlayed++;
        nextSnapshot = 0; return true;
    }
    void ReplaySteam(Stove stove)
    {
        stove.Personal = Near(stove); stove.Applying = true;
        try { stove.Steam.SendEvent(SteamEvent); SteamPlayed++; }
        finally { stove.Applying = false; }
    }
    public void Update()
    {
        if (!Active) return;
        if (!session.IsHost) foreach (var flag in disabledFsms) if (flag.Fsm != null && flag.Fsm.enabled) flag.Fsm.enabled = false;
        if (session.IsHost && session.Now >= nextSnapshot) { nextSnapshot = session.Now + .2; SendState(); }
        for (var i = beers.Count - 1; i >= 0; i--) if (beers[i].Object == null || beers[i].Hand == null || session.Now >= beers[i].Until)
        { if (beers[i].Object != null) UnityEngine.Object.Destroy(beers[i].Object); beers.RemoveAt(i); }
    }
    void SendState()
    {
        if (fields.Count == 0 || fields.Count > MaxFields) return;
        var valid = new List<Field>(); foreach (var field in fields.Values) if (field.Valid(field.Read())) valid.Add(field);
        if (valid.Count == 0) return;
        revision++; if (revision == 0) revision++;
        // Shared native values and revision are sampled once. ACK and ladle
        // ownership belong to the receiving peer, never to the first guest.
        var values = new float[valid.Count];
        for (var i = 0; i < valid.Count; i++) values[i] = valid[i].Read();
        foreach (var connection in session.Connections)
        {
            if (!connection.Established) continue;
            lastIntent.TryGetValue(connection.Id, out var acknowledged);
            loaded.TryGetValue(connection.Id, out var guestLoaded);
            var w = session.BeginMessage(StateType);
            w.WriteUInt(epoch); w.WriteUInt(revision); w.WriteUInt(acknowledged);
            w.WriteBool(guestLoaded); w.WriteByte((byte)valid.Count);
            for (var i = 0; i < valid.Count; i++) { w.WriteUInt(valid[i].Id); w.WriteFloat(values[i]); }
            if (session.Send(connection, Channel.Control)) Sent++;
        }
    }
    // Parse the complete bounded packet before touching any native state.
    public static bool TryReadSnapshot(BitReader r, out uint packetEpoch, out uint packetRevision, out uint acknowledged, out bool hasLadleWater, out uint[] ids, out float[] values)
    {
        packetEpoch = r.ReadUInt(); packetRevision = r.ReadUInt(); acknowledged = r.ReadUInt(); hasLadleWater = r.ReadBool(); var count = r.ReadByte(); ids = null; values = null;
        if (r.Overflow || packetEpoch == 0 || packetRevision == 0 || count == 0 || count > MaxFields || r.RemainingBits < count * 64) return false;
        var keys = new uint[count]; var parsed = new float[count]; var seen = new HashSet<uint>();
        for (var i = 0; i < count; i++)
        {
            keys[i] = r.ReadUInt(); parsed[i] = r.ReadFloat();
            if (r.Overflow || keys[i] == 0 || !seen.Add(keys[i]) || !Finite(parsed[i]) || parsed[i] < -1000 || parsed[i] > 10000000) return false;
        }
        if (r.Overflow || r.RemainingBits > 7) return false;
        ids = keys; values = parsed; return true;
    }
    bool ValidateFields(uint[] ids, float[] values)
    {
        if (ids == null || values == null || ids.Length == 0 || ids.Length != values.Length || ids.Length > MaxFields) return false;
        for (var i = 0; i < ids.Length; i++) if (!fields.TryGetValue(ids[i], out var field) || !field.Valid(values[i])) return false;
        return true;
    }
    public static bool ValidSequence(uint incomingEpoch, uint expectedEpoch, uint incomingRevision, uint previousRevision, uint ack, uint previousAck, uint lastSent)
    {
        return incomingEpoch != 0 && (expectedEpoch == 0 || expectedEpoch == incomingEpoch) && incomingRevision != 0 &&
            unchecked((int)(incomingRevision - previousRevision)) > 0 && unchecked((int)(ack - previousAck)) >= 0 && unchecked((int)(lastSent - ack)) >= 0;
    }
    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (!Active || from == null || !from.Established) return;
        if (type == StateType)
        {
            if (session.IsHost || from != session.HostConnection || !TryReadSnapshot(r, out var incomingEpoch, out var rev, out var ack, out var water, out var ids, out var values) || !ValidSequence(incomingEpoch, receivedEpoch, rev, receivedRevision, ack, receivedAck, intentSequence)) { Rejected++; return; }
            if (!ValidateFields(ids, values)) { Rejected++; return; }
            receivedEpoch = incomingEpoch; receivedRevision = rev; receivedAck = ack;
            for (var i = 0; i < ids.Length; i++) fields[ids[i]].Set(values[i]);
            pending.RemoveAll(p => unchecked((int)(p.Sequence - ack)) <= 0);
            foreach (var p in pending) ChangeWater(p.Field);
            if (ladleWater != null && pending.Count == 0 && unchecked((int)(ack - lastLadleSequence)) >= 0) ladleWater.Value = water;
            Applied++;
        }
        else if (type == IntentType)
        {
            var kind = r.ReadByte(); var sequence = r.ReadUInt(); var id = r.ReadUInt();
            if (!session.IsHost || r.Overflow || r.RemainingBits != 0 || sequence == 0 || kind < 1 || kind > 2 || lastIntent.TryGetValue(from.Id, out var prev) && unchecked((int)(sequence - prev)) <= 0) { Rejected++; return; }
            lastIntent[from.Id] = sequence;
            if (kind == 1 && ChangeWater(id)) { loaded[from.Id] = true; Accepted++; }
            else if (kind == 2 && id == 0 && ConsumeCharge(from.Id)) Accepted++; else Rejected++;
            nextSnapshot = 0;
        }
        else if (type == SteamType)
        {
            var mode = r.ReadByte(); var id = r.ReadByte(); var sequence = r.ReadUInt(); var heat = mode == 1 ? r.ReadFloat() : 0;
            Stove stove = null; foreach (var item in stoves) if (item.Id == id) stove = item;
            if (r.Overflow || r.RemainingBits != 0 || mode > 1 || sequence == 0 || stove == null || !Finite(heat) || heat < 0 || heat > 10000) { Rejected++; return; }
            if (mode == 0 && session.IsHost)
            {
                if (lastIntent.TryGetValue(from.Id, out var prev) && unchecked((int)(sequence - prev)) <= 0) { Rejected++; return; }
                lastIntent[from.Id] = sequence; AcceptSteam(stove, from.Id, false, false);
            }
            else if (mode == 1 && !session.IsHost && from == session.HostConnection && unchecked((int)(sequence - stove.Received)) > 0)
            { stove.Received = sequence; stove.Heat.Value = heat; ReplaySteam(stove); }
            else Rejected++;
        }
    }
    public bool TryDebugSaunaHeat(bool cottage, float stoveHeat, float saunaHeat)
    {
        if (!Active || !session.IsHost || !Finite(stoveHeat) || !Finite(saunaHeat) || stoveHeat < 0 || stoveHeat > 1000 || saunaHeat < 0 || saunaHeat > 500) return false;
        foreach (var stove in stoves) if (stove.Id == (cottage ? 1 : 0))
        { stove.Heat.Value = stoveHeat; var air = stove.Simulation.FsmVariables.FindFsmFloat("SaunaHeat"); if (air != null) air.Value = saunaHeat; nextSnapshot = 0; return true; }
        return false;
    }
    public bool TryDebugSteam(bool cottage)
    {
        if (!Active || !session.IsHost) return false;
        foreach (var stove in stoves) if (stove.Id == (cottage ? 1 : 0)) return AcceptSteam(stove, LocalId, false, true);
        return false;
    }
    public bool TryDebugSetWater(uint objectId, float litres)
    {
        if (!Active || !session.IsHost || !Finite(litres)) return false;
        foreach (var field in fields.Values) if (field.ObjectId == objectId && field.Name == "Water" && field.Valid(litres)) { field.Set(litres); nextSnapshot = 0; return true; }
        return false;
    }
    public bool TryDebugKilju(float water, float sugar, float yeast, bool lidOn)
    {
        if (!Active || !session.IsHost || kilju == null || !Finite(water) || !Finite(sugar) || !Finite(yeast) || water < 0 || water > 30 || sugar < 0 || sugar > 30 || yeast < 0 || yeast > 10) return false;
        kilju.FsmVariables.FindFsmFloat("Water").Value = water; kilju.FsmVariables.FindFsmFloat("Sugar").Value = sugar; kilju.FsmVariables.FindFsmFloat("Yeast").Value = yeast; kilju.FsmVariables.FindFsmBool("LidOn").Value = lidOn; nextSnapshot = 0; return true;
    }
    public void OnDrinkStarted(ulong actor, uint crate, string nativeEvent)
    {
        if (!Active || actor == LocalId || nativeEvent != "DRINKBEER") return;
        var hand = RemoteHand == null ? null : RemoteHand(actor); if (hand == null || beerTemplate == null) { MissingDrinkHand++; return; }
        var visual = CopyMeshTree(beerTemplate.transform); visual.name = "SatsumaCoop Beer"; visual.transform.parent = hand;
        visual.transform.localScale = beerTemplate.transform.localScale; visual.transform.localPosition = new Vector3(.02f, .02f, .06f); visual.transform.localRotation = Quaternion.Euler(0, 0, 90); visual.SetActive(true);
        beers.Add(new Beer { Object = visual, Hand = hand, Until = session.Now + 7 }); DrinksShown++;
    }
    static GameObject CopyMeshTree(Transform source)
    {
        var go = new GameObject(source.name); go.layer = 0; go.transform.localScale = source.localScale;
        var mesh = source.GetComponent<MeshFilter>(); var renderer = source.GetComponent<MeshRenderer>();
        if (mesh != null && renderer != null) { go.AddComponent<MeshFilter>().sharedMesh = mesh.sharedMesh; go.AddComponent<MeshRenderer>().sharedMaterials = renderer.sharedMaterials; }
        for (var i = 0; i < source.childCount; i++) { var child = source.GetChild(i); var copy = CopyMeshTree(child); copy.transform.parent = go.transform; copy.transform.localPosition = child.localPosition; copy.transform.localRotation = child.localRotation; copy.transform.localScale = child.localScale; }
        return go;
    }
    public void Dump(TextWriter w)
    {
        w.WriteLine("CONSUMABLE\tready=" + ready + "\tfields=" + fields.Count + "\tsent=" + Sent + "\tapplied=" + Applied + "\taccepted=" + Accepted + "\trejected=" + Rejected + "\tsteam=" + SteamSent + "/" + SteamPlayed + "\tdrinks=" + DrinksShown + "\tmissingDrinkHand=" + MissingDrinkHand + "\tpending=" + pending.Count);
        foreach (var field in fields.Values) w.WriteLine("CONSUMABLEFIELD\t" + field.Id + "\tobject=" + field.ObjectId + "\t" + field.Name + "\t" + field.Read());
        foreach (var stove in stoves)
        {
            w.WriteLine("SAUNA\t" + stove.Id + "\theat=" + stove.Heat.Value + "\tstate=" + stove.Steam.ActiveStateName + "\tpersonal=" + stove.Personal + "\tsequence=" + stove.Sequence + "/" + stove.Received);
        }
    }
}
