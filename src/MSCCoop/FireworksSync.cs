using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Exact installed rocket/Trigger#Use profile. DynamicItemSync remains the only birth owner.
sealed class FireworksSync(ObjectRegistry registry, ObjectSync objects)
{
    const MessageType Wire = (MessageType)133;
    const string FlightEvent = "SATCOOP_ROCKET_FLIGHT", BurstEvent = "SATCOOP_ROCKET_BURST", ReturnEvent = "SATCOOP_ROCKET_RETURN";
    sealed class Rocket
    {
        public GameObject Go; public NetObject Object; public PlayMakerFSM Use, Fire, Water;
        public FsmGameObject Bag, Owner; public GameObject OriginalBag;
        public bool FireEnabled, WaterEnabled, Redirecting;
        public uint Source, Pending; public double Retry, Until;
        public FireworkMessage Canonical; public bool ForceApplied, LiveBurst;
        public readonly List<SavedState> Saved = new();
        public FsmTransition[] Globals;
    }
    sealed class SavedState
    {
        public FsmState State; public FsmStateAction[] Actions; public NativeAction[] Guards; public FsmTransition[] Transitions;
    }
    // Each original has its own lifecycle, including the independent ActiveActions cache.
    // A denied continuous action does not Finish and cannot create an automatic FINISHED event.
    sealed class NativeAction(FireworksSync owner, Rocket rocket, FsmState state, FsmStateAction native, bool entered) : FsmStateAction
    {
        public readonly FsmStateAction Native = native;
        public bool EnteredNative = entered;
        bool Run()
        {
            if (!owner.MayRun(rocket, state, Native)) return false;
            Native.Init(state);
            if (!EnteredNative)
            {
                EnteredNative = true; Native.Active = Native.Entered = true; Native.Finished = false;
                if (state.Name == "State 1" && Native is Explosion)
                { owner.ApplyForce(rocket); Native.Finished = true; }
                else if (state.Name == "State 1" && Native is GetPosition)
                { rocket.Use.FsmVariables.FindFsmVector3("Pos").Value = ToUnity(rocket.Canonical.Position); Native.Finished = true; }
                else Native.OnEnter();
            }
            if (Native.Finished) { Finish(); return false; }
            return true;
        }
        public override void Awake() { Native.Init(state); Native.Awake(); }
        public override void OnEnter() { EnteredNative = false; Run(); }
        public override void OnUpdate() { bool started = EnteredNative; if (Run() && started) { Native.OnUpdate(); if (Native.Finished) Finish(); } }
        public override void OnFixedUpdate() { bool started = EnteredNative; if (Run() && started) { Native.OnFixedUpdate(); if (Native.Finished) Finish(); } }
        public override void OnLateUpdate() { bool started = EnteredNative; if (Run() && started) { Native.OnLateUpdate(); if (Native.Finished) Finish(); } }
        public override void OnExit() { if (EnteredNative) { Native.Init(state); Native.OnExit(); } EnteredNative = false; }
    }
    struct Resume { public Rocket Rocket; public FsmState State; public FsmStateAction Action; public float Time; }
    readonly Dictionary<GameObject, Rocket> byGo = new();
    readonly Dictionary<uint, Rocket> byId = new();
    readonly Dictionary<uint, FireworkMessage> deferred = new();
    readonly Dictionary<GameObject, uint> deferredPhysical = new();
    readonly Dictionary<Connection, uint> requests = new();
    readonly List<Rocket> rockets = new();
    readonly List<Rocket> pending = new();
    Session session; bool ready; uint epoch, epochSerial, sequence; double nextScan, nextFull; int snapshot = -1;
    public Func<byte, bool> IsDead { get; set; }
    public Func<byte, Vector3?> ActorPosition { get; set; }
    public int Accepted { get; private set; }
    public int Rejected { get; private set; }
    public int Cues { get; private set; }
    public int Bursts { get; private set; }
    public int SourceRestored { get; private set; }
    public string DebugStatus => "rockets=" + rockets.Count + "; epoch=" + epoch + "; accepted=" + Accepted + "; cues=" + Cues + "; bursts=" + Bursts + "; rejected=" + Rejected + "; sourceBag=" + SourceRestored;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    public void Attach(Session value) { Detach(); session = value; if (session != null) session.MessageReceived += OnMessage; }
    public void Detach() { if (session != null) session.MessageReceived -= OnMessage; Release(true); session = null; }
    public void OnLevelLoaded() => Release(false);
    public void OnGameReady()
    {
        Release(false); if (session == null) return;
        if (session.IsHost) { epochSerial++; if (epochSerial == 0) epochSerial++; epoch = epochSerial; }
        ready = true; Scan(); if (session.IsHost) SendHello();
    }
    void Release(bool resume)
    {
        ready = false; var resumes = new List<Resume>();
        foreach (var r in rockets)
        {
            if (r.Use == null) continue;
            foreach (var saved in r.Saved)
            {
                saved.State.Actions = saved.Actions; saved.State.Transitions = saved.Transitions;
                for (int i = 0; i < saved.Guards.Length; i++)
                {
                    var guard = saved.Guards[i]; var native = guard.Native;
                    int at = saved.State.ActiveActions.IndexOf(guard);
                    if (at >= 0)
                    {
                        saved.State.ActiveActions[at] = native;
                        native.Active = guard.Active; native.Entered = guard.Entered;
                        if (!guard.EnteredNative && resume && native.Enabled && r.Use.Fsm.ActiveState == saved.State)
                            resumes.Add(new Resume { Rocket = r, State = saved.State, Action = native, Time = saved.State.RealStartTime });
                    }
                    native.Init(saved.State);
                }
            }
            r.Use.Fsm.GlobalTransitions = r.Globals;
            if (r.Bag != null) r.Bag.Value = r.OriginalBag;
        }
        // Host flags were never paused by this module. On a replica, restore the
        // native phase's desired flags, not a stale pre-ignition snapshot.
        if (session != null && !session.IsHost) foreach (var r in rockets)
        {
            if (r.Fire != null) r.Fire.enabled = FireworksMessages.NativeFireEnabled(r.FireEnabled, r.Canonical.Phase);
            if (r.Water != null) r.Water.enabled = FireworksMessages.NativeWaterEnabled(r.WaterEnabled, r.Canonical.Phase);
        }
        // Every array/cache/reference is restored before any skipped native entry resumes.
        foreach (var item in resumes)
            if (item.Rocket.Use != null && item.Rocket.Use.Fsm.Started && item.Rocket.Use.Fsm.ActiveState == item.State && item.State.RealStartTime == item.Time)
            { item.Action.Active = item.Action.Entered = true; item.Action.Finished = false; item.Action.OnEnter(); }
        byGo.Clear(); byId.Clear(); deferred.Clear(); deferredPhysical.Clear(); requests.Clear(); rockets.Clear(); pending.Clear();
        epoch = sequence = 0; nextScan = nextFull = 0; snapshot = -1;
    }
    static string Plain(string name) => name.EndsWith("(Clone)", StringComparison.Ordinal) ? name.Substring(0, name.Length - 7) : name;
    static bool IsRocket(GameObject go) => go != null && Plain(go.name) == "rocket" && go.GetComponent<Rigidbody>() != null && go.transform.Find("Trigger") != null;
    public void OnPhysicalAvailable(GameObject go, uint source)
    {
        if (!Active || !IsRocket(go)) return;
        Rocket r;
        if (!byGo.TryGetValue(go, out r))
        {
            if (rockets.Count >= FireworksMessages.MaxRockets) { Rejected++; return; }
            r = Bind(go, source);
            if (r == null) { if (deferredPhysical.Count < 128) deferredPhysical[go] = source; return; }
            deferredPhysical.Remove(go);
            byGo.Add(go, r); rockets.Add(r);
        }
        if (source != 0) r.Source = source;
        RestoreSource(r);
        var obj = registry.Find(go);
        if (obj == null) return;
        r.Object = obj; byId[obj.Id] = r;
        FireworkMessage value;
        if (deferred.TryGetValue(obj.Id, out value)) { deferred.Remove(obj.Id); Apply(r, value); }
    }
    void RestoreSource(Rocket r)
    {
        if (r.Source == 0 || r.Bag == null) return;
        var source = registry.Find(r.Source);
        if (source?.Go == null || Plain(source.Go.name) != "fireworks bag(itemx)" || source.Go.GetPlayMaker("Open") == null) return;
        if (r.Bag.Value != source.Go) { r.Bag.Value = source.Go; SourceRestored++; }
        // On the origin this callback precedes native SetFsmGameObject(Bag).
        // A remote clone needs the same native source reference after co-op leaves.
        if (r.OriginalBag == null) r.OriginalBag = source.Go;
        r.Use.FsmVariables.FindFsmGameObject("Bag").Value = source.Go;
    }
    Rocket Bind(GameObject go, uint source)
    {
        var trigger = go.transform.Find("Trigger"); var use = trigger.gameObject.GetPlayMaker("Use");
        var fire = go.GetPlayMaker("Explosion"); var water = trigger.gameObject.GetPlayMaker("InWater");
        // Native CreateObject runs before the clone's Start. Retry the captured GO,
        // including provisional objects that do not yet have a canonical registry ID.
        if (use == null || !use.Fsm.Started) return null;
        if (!NativeProfile(go, use, fire, water)) { Rejected++; return null; }
        var bag = fire.FsmVariables.FindFsmGameObject("Bag");
        var r = new Rocket { Go = go, Use = use, Fire = fire, Water = water, Bag = bag, OriginalBag = bag.Value,
            FireEnabled = fire.enabled, WaterEnabled = water.enabled, Source = source,
            Owner = use.FsmVariables.FindFsmGameObject("Owner"), Globals = use.Fsm.GlobalTransitions };
        r.Owner.Value = go;
        foreach (var state in use.FsmStates)
        {
            if (state.Name == "Wait player" || state.Name == "Wait button" || state.Name == "State 4") continue;
            var actions = state.Actions; var guards = new NativeAction[actions.Length];
            var replacement = new FsmStateAction[actions.Length];
            for (int i = 0; i < actions.Length; i++)
            {
                var action = actions[i]; bool active = state.ActiveActions.Contains(action);
                var guard = new NativeAction(this, r, state, action, active) { Enabled = action.Enabled, Active = action.Active, Entered = action.Entered, Finished = action.Finished };
                guard.Init(state); guards[i] = guard; replacement[i] = guard;
                int at = state.ActiveActions.IndexOf(action); if (at >= 0) state.ActiveActions[at] = guard;
            }
            var transitions = state.Transitions;
            state.Actions = replacement; r.Saved.Add(new SavedState { State = state, Actions = actions, Guards = guards, Transitions = transitions });
            // Native easing/waits may finish their presentation, but only a host cue advances the replica.
            if (!session.IsHost && (state.Name == "ON 3" || state.Name == "ON")) state.Transitions = new FsmTransition[0];
        }
        use.AddSharedGlobalTransition(FlightEvent, "ON"); use.AddSharedGlobalTransition(BurstEvent, "Distance?"); use.AddSharedGlobalTransition(ReturnEvent, "Wait player");
        use.AddSharedGlobalTransition("SATCOOP_ROCKET_VISUAL_BURST", "State 1"); use.AddSharedGlobalTransition("SATCOOP_ROCKET_SPENT", "ON 2");
        if (!session.IsHost) { fire.enabled = false; water.enabled = false; }
        return r;
    }
    internal static bool NativeProfile(GameObject go, PlayMakerFSM use, PlayMakerFSM fire, PlayMakerFSM water)
    {
        if (go == null || use == null || fire == null || water == null || use.FsmName != "Use" || fire.FsmName != "Explosion" || water.FsmName != "InWater") return false;
        var fuse = use.GetState("ON 3"); var flight = use.GetState("ON"); var burst = use.GetState("State 1");
        if (fuse == null || flight == null || burst == null || fuse.Actions.Length != 8 || flight.Actions.Length != 5 || burst.Actions.Length != 8 ||
            use.GetState("Check fire area") == null || use.GetState("Random") == null || use.GetState("State 5") == null || use.GetState("State 2") == null || use.GetState("ON 2") == null ||
            fire.FsmVariables.FindFsmGameObject("Bag") == null || use.FsmVariables.FindFsmGameObject("Bag") == null || use.FsmVariables.FindFsmGameObject("Owner") == null || use.FsmVariables.FindFsmVector3("Pos") == null) return false;
        var ease = fuse.Actions[7] as EaseFloat; var force = flight.Actions[3] as AddForce; var wait = flight.Actions[4] as Wait; var blast = burst.Actions[5] as Explosion;
        if (ease == null || ease.time.Value != 5 || !ease.realTime || force == null || force.y.Value != 27 || force.space != Space.Self || force.forceMode != ForceMode.Force || !force.everyFrame ||
            wait == null || wait.time.Value != 2.5f || !wait.realTime || blast == null || blast.force.Value != 200 || blast.radius.Value != 6 || blast.upwardsModifier.Value != 0 || blast.forceMode != ForceMode.Force || blast.everyFrame || blast.invertMask.Value) return false;
        if (blast.layerMask == null || blast.layerMask.Length != 4) return false;
        int mask = 0; foreach (var layer in blast.layerMask) { if (layer == null || layer.Value < 0 || layer.Value > 31) return false; mask |= 1 << layer.Value; }
        return mask == ((1 << 18) | (1 << 19) | (1 << 17) | (1 << 22)) &&
            use.Fsm.GetOwnerDefaultTarget(force.gameObject) == go && go.transform.Find("Fireworks") != null && go.transform.Find("Firewire/Sparks") != null && go.transform.Find("Trails") != null;
    }
    void Scan()
    {
        var physical = new List<KeyValuePair<GameObject, uint>>(deferredPhysical);
        foreach (var item in physical)
            if (item.Key == null) deferredPhysical.Remove(item.Key); else OnPhysicalAvailable(item.Key, item.Value);
        foreach (var obj in registry.Objects)
            if (obj.Go != null && !byGo.ContainsKey(obj.Go) && Plain(obj.Go.name) == "rocket") OnPhysicalAvailable(obj.Go, 0);
        var lost = new List<Connection>();
        foreach (var connection in requests.Keys) if (!session.Connections.Contains(connection)) lost.Add(connection);
        foreach (var connection in lost) requests.Remove(connection);
    }
    bool Near(byte actor, Rocket r)
    {
        var point = ActorPosition?.Invoke(actor);
        if (!point.HasValue && actor == session.LocalSlot) { var player = GameObject.Find("PLAYER"); if (player != null) point = player.transform.position; }
        return point.HasValue && FireworksMessages.ValidPosition(ToNet(point.Value)) && (point.Value - r.Go.transform.position).sqrMagnitude <= 9;
    }
    bool Alive(byte actor) => actor < Protocol.MaxPlayers && session.Players[actor] != null && (IsDead == null || !IsDead(actor));
    void Request(Rocket r)
    {
        if (r.Pending != 0 || r.Canonical.Phase != FireworkPhase.Idle || r.Object == null || epoch == 0) return;
        if (sequence == uint.MaxValue || pending.Count >= 128) { Cancel(r); return; }
        var m = new FireworkMessage { Kind = FireworkMessageKind.Ignite, Epoch = epoch, Sequence = ++sequence, Id = r.Object.Id };
        r.Pending = m.Sequence; r.Until = session.Now + 3; r.Retry = session.Now + .5; pending.Add(r);
        if (session.IsHost)
        {
            bool fire = r.Fire != null && r.Fire.enabled && r.Fire.ActiveStateName == "State 1";
            if (fire || Alive(session.LocalSlot) && Near(session.LocalSlot, r)) { Accepted++; Commit(r, FireworkPhase.Fuse); }
            else { Rejected++; Cancel(r); }
        }
        else Send(m, session.HostConnection);
    }
    void Cancel(Rocket r) { r.Pending = 0; if (r.Use != null && r.Canonical.Phase == FireworkPhase.Idle && r.Use.ActiveStateName == "ON 3") r.Use.SendEvent(ReturnEvent); }
    bool MayRun(Rocket r, FsmState state, FsmStateAction action)
    {
        if (!Active) return false;
        var phase = r.Canonical.Phase; var name = state.Name;
        if (name == "ON 3")
        {
            if (phase == FireworkPhase.Idle) { Request(r); phase = r.Canonical.Phase; }
            if (phase != FireworkPhase.Fuse) return false;
            if (!session.IsHost && action is EnableFSM) return false;
        }
        else if (name == "ON")
        {
            if (session.IsHost && phase == FireworkPhase.Fuse) { Commit(r, FireworkPhase.Flight); phase = r.Canonical.Phase; }
            if (phase != FireworkPhase.Flight) return false;
            if (action is AddForce && (r.Object == null || !objects.IsPhysicsWriterReady(r.Object))) return false;
        }
        else if (name == "State 1")
        {
            if (session.IsHost && phase == FireworkPhase.Flight) { Commit(r, FireworkPhase.Burst); phase = r.Canonical.Phase; }
            if (phase != FireworkPhase.Burst) return false;
        }
        else if (name == "State 2")
        {
            if (session.IsHost && phase < FireworkPhase.Burst) { Commit(r, FireworkPhase.Cancelled); phase = r.Canonical.Phase; }
            if (phase != FireworkPhase.Cancelled) return false;
        }
        else if (name == "ON 2")
        {
            if (session.IsHost && phase == FireworkPhase.Burst) { Commit(r, FireworkPhase.Spent); phase = r.Canonical.Phase; }
            if (phase != FireworkPhase.Burst && phase != FireworkPhase.Spent) return false;
        }
        else if (!session.IsHost)
        {
            if (name == "Check fire area")
            {
                if (phase == FireworkPhase.Burst && !r.Redirecting)
                { r.Redirecting = true; r.Use.Fsm.Event(FsmEvent.GetFsmEvent("SATCOOP_ROCKET_VISUAL_BURST")); }
                return false;
            }
            if (name == "Random" || name == "State 5" || phase != FireworkPhase.Burst) return false;
        }
        // Remote ignition/flight must not clear somebody else's local interaction prompt.
        return session.IsHost || !(action is SetBoolValue) && !(action is SetStringValue);
    }
    void Commit(Rocket r, FireworkPhase phase)
    {
        if (!session.IsHost || r.Object == null || !FireworksMessages.MayAdvance(r.Canonical.Phase, phase) || r.Canonical.Revision == uint.MaxValue) return;
        var value = new FireworkMessage { Kind = FireworkMessageKind.Phase, Epoch = epoch, Id = r.Object.Id,
            Revision = r.Canonical.Revision + 1, Phase = phase, TimeMs = (uint)(session.HostTime * 1000), Position = ToNet(r.Use.transform.position) };
        if (!FireworksMessages.Valid(value)) { Rejected++; return; }
        r.Pending = 0; if (phase == FireworkPhase.Burst) r.LiveBurst = true;
        r.Canonical = value;
        Cues++; Send(r.Canonical, null);
    }
    void Apply(Rocket r, FireworkMessage m)
    {
        if (r.Canonical.Revision >= m.Revision || !FireworksMessages.MayAdvance(r.Canonical.Phase, m.Phase)) return;
        r.LiveBurst = m.Phase == FireworkPhase.Burst && FireworksMessages.LiveBurst(r.Canonical.Phase, m.TimeMs, (uint)(session.HostTime * 1000));
        r.Pending = 0; r.Canonical = m; Cues++;
        if (m.Phase == FireworkPhase.Fuse) r.Use.SendEvent("EXPLOSION");
        else if (m.Phase == FireworkPhase.Flight) r.Use.SendEvent(FlightEvent);
        else if (m.Phase == FireworkPhase.Burst) { r.Redirecting = false; r.Use.SendEvent(r.LiveBurst ? BurstEvent : "SATCOOP_ROCKET_VISUAL_BURST"); }
        else if (m.Phase == FireworkPhase.Cancelled) r.Use.SendEvent("GLOBALEVENT");
        // A final snapshot never repeats a three-second old blast/force for a late observer.
        else if (m.Phase == FireworkPhase.Spent) { CleanupSpent(r); r.Use.SendEvent("SATCOOP_ROCKET_SPENT"); }
    }
    static void CleanupSpent(Rocket r)
    {
        // Exact native State1/ON2 terminal presentation, without replaying an old blast.
        foreach (var path in new[] { "Trails", "Firewire", "Fireworks", "ExplosionClose" })
        { var child = r.Go.transform.Find(path); if (child != null) UnityEngine.Object.Destroy(child.gameObject); }
        var cap = r.Go.transform.Find("mesh/cap"); if (cap != null) cap.gameObject.SetActive(false);
    }
    void ApplyForce(Rocket r)
    {
        if (r.ForceApplied) return; r.ForceApplied = true; Bursts++;
        if (!r.LiveBurst) return;
        Vector3 center = ToUnity(r.Canonical.Position);
        foreach (var collider in Physics.OverlapSphere(center, 6))
        {
            if (collider == null || ((1 << collider.gameObject.layer) & ((1 << 18) | (1 << 19) | (1 << 17) | (1 << 22))) == 0) continue;
            // Deliberately the same-GO lookup and per-collider multiplicity of native Explosion.
            var body = collider.gameObject.GetComponent<Rigidbody>(); if (body == null) continue;
            NetObject obj = null;
            for (var t = body.transform; t != null && obj == null; t = t.parent) obj = registry.Find(t.gameObject);
            if (FireworksMessages.MayApplyForce(obj != null, session.IsHost, obj != null && objects.IsPhysicsWriterReady(obj)))
                body.AddExplosionForce(200, center, 6, 0, ForceMode.Force);
        }
    }
    bool Send(FireworkMessage message, Connection target)
    {
        FireworksMessages.Write(session.BeginMessage(Wire), message);
        if (target != null) return session.Send(target, Channel.Control);
        session.Broadcast(Channel.Control); return true;
    }
    void SendHello() => Send(new FireworkMessage { Kind = FireworkMessageKind.Hello, Epoch = epoch }, null);
    void OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if (type != Wire || !Active) return;
        FireworkMessage m;
        if (!FireworksMessages.TryRead(reader, out m)) { Rejected++; return; }
        if (session.IsHost)
        {
            // A stale-world request must not consume this world's sequence receipt.
            if (m.Kind != FireworkMessageKind.Ignite || m.Epoch != epoch || from == null || !from.Established ||
                from == session.HostConnection || !session.Connections.Contains(from) || from.Slot >= Protocol.MaxPlayers ||
                session.Players[from.Slot] == null || session.Players[from.Slot].Id != from.Id) { Rejected++; return; }
            uint previous = 0; requests.TryGetValue(from, out previous);
            Rocket r; bool known = byId.TryGetValue(m.Id, out r) && r.Go != null;
            if (m.Sequence <= previous)
            { if (known && r.Canonical.Revision != 0) Send(r.Canonical, from); else { m.Kind = FireworkMessageKind.Reject; Send(m, from); } return; }
            requests[from] = m.Sequence;
            if (known && FireworksMessages.MayRequest(true, false, true, from.Slot, epoch, m.Epoch, m.Sequence, previous,
                Alive(from.Slot), Near(from.Slot, r), r.Canonical.Phase == FireworkPhase.Idle))
            { Accepted++; Commit(r, FireworkPhase.Fuse); r.Use.SendEvent("EXPLOSION"); }
            else { Rejected++; m.Kind = FireworkMessageKind.Reject; Send(m, from); }
            return;
        }
        if (from != session.HostConnection) { Rejected++; return; }
        if (m.Kind == FireworkMessageKind.Hello) { if (epoch == 0) epoch = m.Epoch; return; }
        if (m.Epoch != epoch || epoch == 0) { Rejected++; return; }
        Rocket rocket;
        if (m.Kind == FireworkMessageKind.Reject)
        { if (byId.TryGetValue(m.Id, out rocket) && rocket.Pending == m.Sequence) Cancel(rocket); return; }
        if (m.Kind != FireworkMessageKind.Phase) { Rejected++; return; }
        if (byId.TryGetValue(m.Id, out rocket)) Apply(rocket, m);
        else if (deferred.Count < FireworksMessages.MaxRockets)
        { FireworkMessage old; if (!deferred.TryGetValue(m.Id, out old) || old.Revision < m.Revision) deferred[m.Id] = m; }
        else Rejected++;
    }
    public void Update()
    {
        if (!Active) return;
        if (session.Now >= nextScan) { nextScan = session.Now + .5; Scan(); }
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            var r = pending[i];
            if (r.Go == null || r.Pending == 0) { pending.RemoveAt(i); continue; }
            if (session.Now >= r.Until) { Cancel(r); pending.RemoveAt(i); continue; }
            if (!session.IsHost && session.Now >= r.Retry)
            { r.Retry = session.Now + .5; Send(new FireworkMessage { Kind = FireworkMessageKind.Ignite, Epoch = epoch, Id = r.Object.Id, Sequence = r.Pending }, session.HostConnection); }
        }
        if (session.IsHost)
        {
            if (snapshot < 0 && session.Now >= nextFull) { nextFull = session.Now + 2; snapshot = 0; SendHello(); }
            for (int count = 0; snapshot >= 0 && snapshot < rockets.Count && count < 8; snapshot++, count++)
            { var r = rockets[snapshot]; if (r.Go != null && r.Canonical.Revision != 0) Send(r.Canonical, null); }
            if (snapshot >= rockets.Count) snapshot = -1;
        }
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine("id\tsource\tphase\trevision\tstate\twriter\tready\tburstOnce\tbag");
        foreach (var r in rockets) if (r.Go != null)
            writer.WriteLine((r.Object == null ? 0 : r.Object.Id) + "\t" + r.Source + "\t" + r.Canonical.Phase + "\t" + r.Canonical.Revision + "\t" + r.Use.ActiveStateName + "\t" +
                objects.EffectivePhysicsWriter(r.Object) + "\t" + objects.IsPhysicsWriterReady(r.Object) + "\t" + r.ForceApplied + "\t" + (r.Bag.Value == null ? "null" : r.Bag.Value.name));
    }
    static Vec3 ToNet(Vector3 p) => new(p.x, p.y, p.z);
    static Vector3 ToUnity(Vec3 p) => new(p.X, p.Y, p.Z);
}
