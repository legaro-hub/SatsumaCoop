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

// Native WoodTrigger owns collect/unload and CreateObject. Peers mirror its exact proxy mask;
// DynamicItemSync registers the resulting physical firewood once, rather than replaying CreateObject.
sealed class WoodCarrierSync(ObjectRegistry registry)
{
    const MessageType Message = (MessageType)91;
    const int MaxRequests = 4096, MaxQueued = 32, MaxMeshes = 32;
    const string CollectWait = "SATCOOP_WoodCollect", UnloadWait = "SATCOOP_WoodUnload";
    const string NativeCollect = "SATCOOP_WOOD_NATIVE_COLLECT", NativeUnload = "SATCOOP_WOOD_NATIVE_UNLOAD", NativeWait = "SATCOOP_WOOD_NATIVE_WAIT";
    sealed class Carrier
    {
        public NetObject Object;
        public PlayMakerFSM Trigger, Pickup;
        public FsmInt Index, PickupIndex;
        public FsmGameObject Source, Mesh;
        public GameObject[] Meshes;
        public GameObject BirthParent;
        public readonly Queue<Request> Queue = new();
        public Request Running, Pending;
        public uint Revision, LastMask;
        public int LastIndex;
    }
    sealed class Request
    {
        public byte Actor, Kind;
        public uint Sequence, Carrier, Source, Revision, Mask;
        public int Index;
        public bool Granted;
        public double Started, LastSend;
    }
    sealed class TransitionFlag { public FsmTransition Transition; public string State; }
    sealed class ActionFlag { public FsmState State; public FsmStateAction Action; public bool WasEnabled, Added; }
    sealed class Entry(WoodCarrierSync owner, Carrier carrier, byte kind) : FsmStateAction
    {
        public override void OnEnter() { owner.RequestLocal(carrier, kind); Finish(); }
    }
    sealed class Complete(WoodCarrierSync owner, Carrier carrier) : FsmStateAction
    {
        public override void OnEnter() { owner.CompleteNative(carrier); Finish(); }
    }
    sealed class Visibility(Carrier carrier, GameObjectIsVisible native) : FsmStateAction
    {
        public override void OnEnter()
        {
            // Renderer.isVisible is camera dependent and cannot decide a peer's native transaction.
            var mesh = carrier.Mesh.Value;
            Fsm.Event(mesh != null && mesh.activeSelf ? native.trueEvent : native.falseEvent);
            Finish();
        }
    }
    readonly Dictionary<uint, Carrier> carriers = new();
    readonly Dictionary<ulong, Request> results = new();
    readonly HashSet<ulong> queued = new();
    readonly HashSet<uint> collected = new();
    readonly Dictionary<uint, ulong> sourceClaims = new();
    readonly List<TransitionFlag> transitions = new();
    readonly List<ActionFlag> actions = new();
    readonly List<KeyValuePair<PlayMakerFSM, FsmState>> states = new();
    Session session;
    bool ready;
    uint sequence;
    double nextScan, nextFull;
    public int Accepted { get; private set; }
    public int Rejected { get; private set; }
    public int TimedOut { get; private set; }
    public int Unsupported { get; private set; }
    bool Active => ready && session != null && session.State == SessionState.Connected;
    static ulong Token(Request r) => ((ulong)r.Actor << 32) | r.Sequence;
    public void Attach(Session value)
    {
        if (session != null) session.MessageReceived -= OnMessage;
        session = value;
        if (session != null) session.MessageReceived += OnMessage;
    }
    public void Detach() { if (session != null) session.MessageReceived -= OnMessage; Reset(); session = null; }
    public void OnLevelLoaded() => Reset();
    void Reset()
    {
        ready = false;
        foreach (var flag in transitions) flag.Transition.ToState = flag.State;
        foreach (var flag in actions)
            if (flag.Added)
            {
                var list = new List<FsmStateAction>(flag.State.Actions); list.Remove(flag.Action); flag.State.Actions = list.ToArray();
            }
            else flag.Action.Enabled = flag.WasEnabled;
        foreach (var item in states)
            if (item.Key != null)
            {
                var list = new List<FsmState>(item.Key.Fsm.States); list.Remove(item.Value); item.Key.Fsm.States = list.ToArray();
            }
        foreach (var c in carriers.Values)
            if (c.Trigger != null && (c.Trigger.ActiveStateName == CollectWait || c.Trigger.ActiveStateName == UnloadWait)) c.Trigger.SendEvent(NativeWait);
        carriers.Clear(); results.Clear(); queued.Clear(); collected.Clear(); sourceClaims.Clear(); transitions.Clear(); actions.Clear(); states.Clear();
        sequence = 0; nextScan = nextFull = 0; Accepted = Rejected = TimedOut = Unsupported = 0;
    }
    public void OnGameReady() { if (session == null) return; ready = true; Scan(); }
    static GameObject PhysicalRoot(Transform t)
    {
        for (; t != null; t = t.parent) if (t.GetComponent<Rigidbody>() != null) return t.gameObject;
        return null;
    }
    void Scan()
    {
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null || carriers.ContainsKey(obj.Id) || !obj.Go.name.ToLowerInvariant().Contains("wood carrier")) continue;
            foreach (var trigger in obj.Go.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (trigger.FsmName != "Trigger" || trigger.gameObject.name != "WoodTrigger" || !trigger.Fsm.Started) continue;
                var index = trigger.FsmVariables.FindFsmInt("WoodsIndex");
                var source = trigger.FsmVariables.FindFsmGameObject("FirewoodObject");
                var mesh = trigger.FsmVariables.FindFsmGameObject("WoodMesh");
                var array = trigger.GetComponent<PlayMakerArrayListProxy>()?._arrayList;
                if (index == null || source == null || mesh == null || array == null || array.Count == 0 || array.Count > MaxMeshes) continue;
                var meshes = new GameObject[array.Count]; bool valid = true;
                for (int i = 0; i < meshes.Length; i++) { meshes[i] = array[i] as GameObject; if (meshes[i] == null) valid = false; }
                var fetch = trigger.GetState("Fetch array"); var activate = trigger.GetState("Activae wood"); var nativeArray = trigger.GetState("Array");
                var unload = trigger.GetState("State 5") ?? trigger.GetState("State 6");
                if (!valid || fetch == null || activate == null || nativeArray == null || unload == null) { Unsupported++; continue; }
                var c = new Carrier { Object = obj, Trigger = trigger, Index = index, Source = source, Mesh = mesh, Meshes = meshes };
                foreach (var candidate in obj.Go.GetComponentsInChildren<PlayMakerFSM>(true))
                    if (candidate.gameObject.name == "PickupTrigger" && candidate.FsmName == "Use") { c.Pickup = candidate; c.PickupIndex = candidate.FsmVariables.FindFsmInt("Woods"); break; }
                if (c.Pickup == null) { Unsupported++; continue; }
                foreach (var action in unload.Actions)
                    if (action is SetParent nativeParent && nativeParent.parent?.Value != null && nativeParent.parent.Value.name == "ITEMS" && nativeParent.parent.Value.transform.parent == null)
                        c.BirthParent = nativeParent.parent.Value;
                carriers.Add(obj.Id, c);
                AddWait(c, CollectWait, 0); AddWait(c, UnloadWait, 1);
                foreach (var state in trigger.Fsm.States)
                    foreach (var transition in state.Transitions ?? new FsmTransition[0])
                        if (transition.ToState == "Fetch array") Redirect(transition, CollectWait);
                foreach (var transition in trigger.FsmGlobalTransitions)
                    if (transition.FsmEvent.Name == "PICKWOOD") Redirect(transition, UnloadWait);
                trigger.AddSharedGlobalTransition(NativeCollect, "Fetch array"); trigger.AddSharedGlobalTransition(NativeUnload, "Array"); trigger.AddSharedGlobalTransition(NativeWait, "Wait wood");
                foreach (var action in nativeArray.Actions)
                    if (action is GameObjectIsVisible visible)
                    {
                        actions.Add(new ActionFlag { State = nativeArray, Action = action, WasEnabled = action.Enabled }); action.Enabled = false;
                        AddAction(nativeArray, new Visibility(c, visible)); break;
                    }
                AddAction(activate, new Complete(this, c)); AddAction(unload, new Complete(this, c));
                c.LastIndex = index.Value; c.LastMask = Capture(c);
                break;
            }
        }
    }
    void Redirect(FsmTransition transition, string state)
    {
        transitions.Add(new TransitionFlag { Transition = transition, State = transition.ToState }); transition.ToState = state;
    }
    void AddWait(Carrier c, string name, byte kind)
    {
        var state = new FsmState(c.Trigger.Fsm) { Name = name, Transitions = new FsmTransition[0] };
        var action = new Entry(this, c, kind) { Enabled = true }; action.Init(state); state.Actions = new FsmStateAction[] { action };
        var list = new List<FsmState>(c.Trigger.Fsm.States) { state }; c.Trigger.Fsm.States = list.ToArray(); states.Add(new KeyValuePair<PlayMakerFSM, FsmState>(c.Trigger, state));
    }
    void AddAction(FsmState state, FsmStateAction action)
    {
        action.Enabled = true; action.Init(state); var list = new List<FsmStateAction>(state.Actions) { action }; state.Actions = list.ToArray();
        actions.Add(new ActionFlag { State = state, Action = action, Added = true });
    }
    static uint Capture(Carrier c)
    {
        uint mask = 0; for (int i = 0; i < c.Meshes.Length; i++) if (c.Meshes[i] != null && c.Meshes[i].activeSelf) mask |= 1u << i;
        return mask;
    }
    void Put(Carrier c, Request r)
    {
        c.Index.Value = r.Index;
        if (c.PickupIndex != null) c.PickupIndex.Value = r.Index;
        for (int i = 0; i < c.Meshes.Length; i++) if (c.Meshes[i] != null) c.Meshes[i].SetActive((r.Mask & (1u << i)) != 0);
        if (c.Pickup != null) c.Pickup.gameObject.SetActive(r.Mask != 0);
        c.LastIndex = r.Index; c.LastMask = r.Mask; c.Revision = r.Revision;
    }
    void RequestLocal(Carrier c, byte kind)
    {
        if (!Active) { c.Trigger.SendEvent(kind == 0 ? NativeCollect : NativeUnload); return; }
        if (c.Pending != null || sequence == uint.MaxValue) { Rejected++; c.Trigger.SendEvent(NativeWait); return; }
        var sourceGo = c.Source.Value;
        var source = kind == 0 && sourceGo != null ? registry.Find(PhysicalRoot(sourceGo.transform)) : null;
        if (kind == 0 && source == null) { Rejected++; c.Trigger.SendEvent(NativeWait); return; }
        var r = new Request { Actor = session.LocalSlot, Kind = kind, Sequence = ++sequence, Carrier = c.Object.Id, Source = source?.Id ?? 0, Started = session.Now, LastSend = session.Now };
        c.Pending = r;
        if (session.IsHost) Queue(r);
        else if (!SendRequest(r)) { c.Pending = null; Rejected++; c.Trigger.SendEvent(NativeWait); }
    }
    bool SendRequest(Request r) { Write(r, false); return session.Send(session.HostConnection, Channel.Control); }
    void Queue(Request r)
    {
        ulong token = Token(r);
        if (results.TryGetValue(token, out var old)) { Write(old, true); session.Broadcast(Channel.Control); return; }
        if (queued.Contains(token)) return;
        if (!carriers.TryGetValue(r.Carrier, out var c)) { Rejected++; return; }
        if (results.Count + queued.Count >= MaxRequests || c.Queue.Count >= MaxQueued)
        { Finish(c, r, false); return; }
        queued.Add(token); r.Started = session.Now; c.Queue.Enqueue(r);
    }
    bool Validate(Carrier c, Request r)
    {
        if (c.Object.Go == null || c.Revision == uint.MaxValue) return false;
        if (r.Kind == 1) return Capture(c) != 0 && (!c.Object.Owner.Held || c.Object.Owner.Owner == r.Actor);
        var wood = registry.Find(r.Source);
        if (wood?.Go == null || collected.Contains(r.Source) || sourceClaims.ContainsKey(r.Source) || wood.Owner.Held || wood.Go.transform.parent != null || wood.Go.name != "firewood(Clone)" || c.Index.Value >= 9) return false;
        var collider = c.Trigger.GetComponent<Collider>();
        if (collider == null) return false;
        var bounds = collider.bounds; bounds.Expand(.4f);
        return bounds.Contains(wood.Go.transform.position);
    }
    void StartNext(Carrier c)
    {
        if (c.Running != null || c.Queue.Count == 0) return;
        string state = c.Trigger.ActiveStateName;
        if (state != "Wait wood" && state != "Wait" && state != CollectWait && state != UnloadWait) return;
        var r = c.Queue.Dequeue();
        if (session.Now - r.Started > 3 || !Validate(c, r)) { Finish(c, r, false); return; }
        c.Running = r; r.Started = session.Now;
        if (r.Kind == 0) { sourceClaims[r.Source] = Token(r); c.Source.Value = registry.Find(r.Source).Go; }
        c.Trigger.SendEvent(r.Kind == 0 ? NativeCollect : NativeUnload);
    }
    void CompleteNative(Carrier c)
    {
        if (!Active || !session.IsHost || c.Running == null) return;
        var r = c.Running; c.Running = null;
        if (r.Kind == 0) { sourceClaims.Remove(r.Source); collected.Add(r.Source); }
        c.Revision++; Accepted++; Finish(c, r, true);
    }
    void Finish(Carrier c, Request r, bool granted)
    {
        r.Granted = granted; r.Revision = c.Revision; r.Index = c.Index.Value; r.Mask = Capture(c);
        queued.Remove(Token(r));
        if (!granted && r.Kind == 0)
        {
            sourceClaims.Remove(r.Source);
            if (registry.Find(r.Source)?.Go == null) collected.Add(r.Source);
        }
        if (results.Count < MaxRequests) results[Token(r)] = r;
        if (!granted) Rejected++;
        if (c.Pending != null && Token(c.Pending) == Token(r)) { c.Pending = null; if (!granted) c.Trigger.SendEvent(NativeWait); }
        c.LastIndex = r.Index; c.LastMask = r.Mask;
        Write(r, true); session.Broadcast(Channel.Control);
    }
    public void Update()
    {
        if (!Active) return;
        if (session.Now >= nextScan) { nextScan = session.Now + .5; Scan(); }
        bool full = session.Now >= nextFull; if (full) nextFull = session.Now + 2;
        foreach (var c in carriers.Values)
        {
            if (c.Trigger == null || c.Object.Go == null) continue;
            if (session.IsHost)
            {
                if (c.Running != null && session.Now - c.Running.Started > 2)
                {
                    var stalled = c.Running; c.Running = null; TimedOut++; c.Trigger.SendEvent(NativeWait); Finish(c, stalled, false);
                }
                StartNext(c);
                uint mask = Capture(c);
                if (c.Running == null && (full || mask != c.LastMask || c.Index.Value != c.LastIndex))
                {
                    if (mask != c.LastMask || c.Index.Value != c.LastIndex) c.Revision++;
                    var r = new Request { Kind = 2, Actor = session.LocalSlot, Carrier = c.Object.Id, Index = c.Index.Value, Mask = mask, Revision = c.Revision };
                    c.LastIndex = r.Index; c.LastMask = r.Mask; Write(r, true); session.Broadcast(Channel.Control);
                }
            }
            else if (c.Pending != null)
            {
                if (session.Now - c.Pending.Started > 8) { c.Pending = null; TimedOut++; c.Trigger.SendEvent(NativeWait); }
                else if (session.Now - c.Pending.LastSend > .5) { c.Pending.LastSend = session.Now; SendRequest(c.Pending); }
            }
        }
    }
    static void WritePayload(BitWriter w, Request r, bool canonical, int count)
    {
        w.WriteBool(canonical); w.WriteByte(r.Kind); w.WriteByte(r.Actor); w.WriteUInt(r.Sequence); w.WriteUInt(r.Carrier); w.WriteUInt(r.Source);
        w.WriteBool(r.Granted); w.WriteUInt(r.Revision); w.WriteByte((byte)(r.Index + 1)); w.WriteByte((byte)count); w.WriteUInt(r.Mask);
    }
    void Write(Request r, bool canonical)
    {
        var w = session.BeginMessage(Message);
        WritePayload(w, r, canonical, carriers.TryGetValue(r.Carrier, out var c) ? c.Meshes.Length : 0);
    }
    static bool ReadPayload(BitReader reader, out Request r, out bool canonical, out int count)
    {
        canonical = reader.ReadBool();
        r = new Request { Kind = reader.ReadByte(), Actor = reader.ReadByte(), Sequence = reader.ReadUInt(), Carrier = reader.ReadUInt(), Source = reader.ReadUInt(), Granted = reader.ReadBool(), Revision = reader.ReadUInt(), Index = reader.ReadByte() - 1 };
        count = reader.ReadByte(); r.Mask = reader.ReadUInt(); int tail = reader.RemainingBits;
        return !reader.Overflow && tail >= 0 && tail <= 7 && (tail == 0 || reader.Read(tail) == 0) && r.Actor < Protocol.MaxPlayers && r.Kind <= 2 &&
            r.Index >= -1 && r.Index <= 9 && count >= 1 && count <= MaxMeshes && (count == 32 || (r.Mask >> count) == 0);
    }
    void OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if (!Active || type != Message) return;
        if (!ReadPayload(reader, out var r, out bool canonical, out int count) || !carriers.TryGetValue(r.Carrier, out var c) || count != c.Meshes.Length)
        { Rejected++; return; }
        if (session.IsHost)
        {
            if (canonical || from == null || from.Slot != r.Actor || r.Kind > 1 || r.Sequence == 0) { Rejected++; return; }
            Queue(r);
        }
        else
        {
            if (!canonical || from != session.HostConnection || r.Kind != 2 && r.Sequence == 0) { Rejected++; return; }
            if (r.Revision >= c.Revision) Put(c, r);
            if (c.Pending != null && r.Actor == session.LocalSlot && r.Sequence == c.Pending.Sequence)
            { c.Pending = null; c.Trigger.SendEvent(NativeWait); }
            if (r.Kind != 2 && r.Sequence != 0 && !results.ContainsKey(Token(r)) && results.Count < MaxRequests)
            { results[Token(r)] = r; if (r.Granted) Accepted++; else Rejected++; }
        }
    }
    public bool IsNativeBirthSource(uint id) => carriers.TryGetValue(id, out var c) && c.BirthParent != null;
    public void RestoreNativeBirthParent(uint source, GameObject go)
    {
        if (go != null && go.name == "firewood(Clone)" && carriers.TryGetValue(source, out var c) && c.BirthParent != null)
            go.transform.parent = c.BirthParent.transform;
    }
    public bool Covers(PlayMakerFSM fsm, string field)
    {
        foreach (var c in carriers.Values) if (c.Trigger == fsm && field == "WoodsIndex" || c.Pickup == fsm && field == "Woods") return true;
        return false;
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine("wood-status\t0\tпереносок=" + carriers.Count + "; принято=" + Accepted + "; отказов=" + Rejected + "; timeout=" + TimedOut + "; unsupported=" + Unsupported);
        foreach (var c in carriers.Values)
            writer.WriteLine("wood-carrier\t" + c.Object.Id + "\t" + c.Object.Go?.name + "\tindex=" + c.Index.Value + "; mask=" + Capture(c).ToString("x8", CultureInfo.InvariantCulture) + "; revision=" + c.Revision + "; state=" + c.Trigger.ActiveStateName + "; queue=" + c.Queue.Count + "; pending=" + (c.Pending?.Sequence ?? 0));
    }
}
