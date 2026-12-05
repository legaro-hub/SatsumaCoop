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

// Profiles name native resource fields explicitly. Car wear, bolts, UI and container logic counters
// are deliberately outside this module. Liquid transfer is simulated on the host exactly once;
// an interacting peer may report an external refill, or spend an exclusively held spray can.
sealed class ItemContentSync(ObjectRegistry registry)
{
    readonly WoodCarrierSync carriers = new(registry);
    const MessageType DeltaMessage = (MessageType)77, TotalMessage = (MessageType)78, UseMessage = (MessageType)79;
    const MessageType SaveBarrierMessage = (MessageType)138;
    const int MaxRequests = 4096, MaxPending = 64;
    const string WaitState = "SATCOOP_ContentApproval", AllowEvent = "SATCOOP_CONTENT_ALLOW", DenyEvent = "SATCOOP_CONTENT_DENY";
    sealed class Delta { public uint Sequence; public float Value; }
    sealed class Scalar
    {
        public uint Id, Revision, LastSent, LastAck;
        public NetObject Object;
        public PlayMakerFSM Fsm;
        public FsmFloat Value, Mirror;
        public FsmInt Integer, IntegerMirror;
        public string Field;
        public bool MirrorOnly, Driver;
        public float Max, Total, Seen;
        public bool Liquid, AllowPositiveExternal;
        public FsmBool Pouring;
        public GameObject Particle;
        public readonly List<Delta> Pending = new();
    }
    sealed class Gate
    {
        public uint Id, Pending, Revision;
        public NetObject Object;
        public PlayMakerFSM Fsm;
        public FsmInt Quantity;
        public FsmBool Consumed;
        public FsmFloat Fluid;
        public float Total, Dose, LeaseUntil;
        public byte Lease = Ownership.NoOwner;
        public string Entry, Deny;
        public readonly List<FsmTransition> Transitions = new();
        public readonly List<FsmStateAction> Disabled = new();
        public readonly List<bool> WasEnabled = new();
    }
    sealed class StateFlag { public PlayMakerFSM Fsm; public bool Enabled; }
    sealed class GateAction(ItemContentSync owner, Gate gate) : FsmStateAction
    {
        public override void OnEnter() { owner.RequestUse(gate); Finish(); }
    }
    sealed class Use
    {
        public byte Actor;
        public uint Sequence, Object, Revision;
        public bool Granted;
        public float Total;
    }
    readonly Dictionary<uint, Scalar> scalars = new();
    readonly Dictionary<uint, Gate> gates = new();
    readonly List<StateFlag> flags = new();
    readonly HashSet<PlayMakerFSM> disabledFsms = new();
    readonly HashSet<GameObject> seen = new();
    readonly uint[] lastDelta = new uint[Protocol.MaxPlayers];
    readonly Dictionary<ulong, Use> acceptedUses = new();
    Session session;
    bool ready;
    double nextPoll, nextFull, nextScan;
    uint sequence, useSequence;
    uint saveSerial, saveBarrier, guestSaveBarrier;
    double saveRetry, guestSaveRetry;
    readonly Dictionary<Connection, bool> savePeers = new();
    public int Accepted { get; private set; }
    public int Rejected { get; private set; }
    public int UsesAccepted { get; private set; }
    public int NativeGates => gates.Count;
    public int Fields => scalars.Count;
    public string Status => "содержимое: полей=" + Fields + ", шлюзов=" + NativeGates + ", принято=" + Accepted +
        ", использовано=" + UsesAccepted + ", отказов=" + Rejected;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    static ulong Token(byte actor, uint request) => ((ulong)actor << 32) | request;
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    static GameObject PhysicalRoot(Transform t)
    {
        for (; t != null; t = t.parent)
            if (t.GetComponent<Rigidbody>() != null) return t.gameObject;
        return null;
    }
    static string Kind(GameObject go)
    {
        if (go == null) return "";
        string name = go.name.ToLowerInvariant();
        var use = go.GetPlayMaker("Use");
        string id = use?.FsmVariables.FindFsmString("ID")?.Value;
        name += "|" + (id ?? "").ToLowerInvariant();
        if (use?.FsmVariables.FindFsmFloat("ChargeMax") != null && use.FsmVariables.FindFsmFloat("Charge") != null) return "carbattery";
        if (name.Contains("flashlight")) return "flashlight";
        if (name.Contains("radio(itemx)")) return "radio";
        if (name.Contains("n2obottle") || name.Contains("n2o bottle")) return "n2o";
        if (name.Contains("coffee cup")) return "coffeecup";
        if (name.Contains("ground coffee") || name.Contains("groundcoffee")) return "ground";
        if (name.Contains("grill charcoal") || name.Contains("grillcharcoal")) return "coalpackage";
        if (name.Contains("coffee pan")) return "coffeepan";
        if (go.GetPlayMaker("Data")?.FsmVariables.FindFsmFloat("Charcoal") != null) return "grill";
        if (name.Contains("motor oil") || name.Contains("motoroil")) return "oil";
        if (name.Contains("brake fluid") || name.Contains("brakefluid")) return "brake";
        if (name.Contains("two stroke") || name.Contains("twostroke")) return "two";
        if (name.Contains("coolant")) return "coolant";
        if (name.Contains("gasoline")) return "gasoline";
        if (name.Contains("diesel")) return "diesel";
        if (name.Contains("mosquito")) return "mosquito";
        if (name.Contains("spray can") || name.Contains("spraycan")) return "paint";
        if (name.Contains("fire extinguisher") || name.Contains("fireextinguisher")) return "extinguisher";
        return "";
    }
    public static bool OwnsContentFsm(PlayMakerFSM fsm)
    {
        if (CoffeeSync.OwnsContentFsm(fsm)) return true;
        if (fsm == null || fsm.FsmName != "Data") return false;
        string kind = Kind(PhysicalRoot(fsm.transform));
        if (kind == "radio") return true; // root Charge is a save mirror of Play#Charge.
        if (fsm.FsmVariables.FindFsmFloat("Fluid") == null) return false;
        return kind == "oil" || kind == "brake" || kind == "two" || kind == "coolant" || kind == "gasoline" || kind == "diesel";
    }
    public void Attach(Session value)
    {
        carriers.Attach(value);
        if (session != null) session.MessageReceived -= OnMessage;
        session = value;
        if (session != null) session.MessageReceived += OnMessage;
    }
    public void Detach()
    {
        carriers.Detach();
        if (session != null) session.MessageReceived -= OnMessage;
        Reset();
        session = null;
    }
    public void OnLevelLoaded() { carriers.OnLevelLoaded(); Reset(); }
    void Reset()
    {
        ready = false;
        foreach (var flag in flags) if (flag.Fsm != null) flag.Fsm.enabled = flag.Enabled;
        foreach (var gate in gates.Values)
        {
            foreach (var transition in gate.Transitions) transition.ToState = gate.Entry;
            for (int i = 0; i < gate.Disabled.Count; i++) gate.Disabled[i].Enabled = gate.WasEnabled[i];
            if (gate.Fsm != null && gate.Fsm.ActiveStateName == WaitState) gate.Fsm.SendEvent(DenyEvent);
        }
        foreach (var action in resourceActions) { action.Action.Enabled = action.Enabled; action.Pause?.Restore(); }
        resourceActions.Clear(); resourceActionSet.Clear(); resourceRoots.Clear(); portableRoots.Clear(); chargerWriters.Clear();
        flags.Clear(); disabledFsms.Clear(); scalars.Clear(); gates.Clear(); seen.Clear();
        Array.Clear(lastDelta, 0, lastDelta.Length); acceptedUses.Clear();
        sequence = useSequence = 0; nextPoll = nextFull = nextScan = 0;
        saveBarrier = guestSaveBarrier = 0; saveRetry = guestSaveRetry = 0; savePeers.Clear();
        Accepted = Rejected = UsesAccepted = 0;
    }
    public void OnGameReady()
    {
        if (session == null) return;
        ready = true; carriers.OnGameReady();
        foreach (PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
            if (fsm != null && fsm.FsmName == "Assembly" && fsm.gameObject.name == "TriggerCharger") chargerWriters.Add(fsm);
        GuardCharger();
        Scan();
    }
    public bool IsWoodCarrierSource(uint id) => carriers.IsNativeBirthSource(id);
    public void RestoreWoodBirthParent(uint source, GameObject go) => carriers.RestoreNativeBirthParent(source, go);
    public bool Covers(PlayMakerFSM fsm, string field)
    {
        if (CoffeeSync.Covers(fsm, field)) return true;
        if (carriers.Covers(fsm, field)) return true;
        foreach (var scalar in scalars.Values)
            if ((scalar.Fsm == fsm && scalar.Field == field) || (scalar.Mirror != null && scalar.Mirror.Name == field &&
                fsm.gameObject == scalar.Object.Go && fsm.FsmName == "Use") ||
                (scalar.IntegerMirror != null && scalar.IntegerMirror.Name == field && fsm.gameObject == scalar.Object.Go)) return true;
        foreach (var gate in gates.Values)
            if (gate.Fsm == fsm && ((gate.Quantity != null && field == "Quantity") || (gate.Fluid != null && field == "Fluid"))) return true;
        return false;
    }
    void Scan()
    {
        foreach (var obj in registry.Objects)
        {
            if (obj.Go == null || seen.Contains(obj.Go) || !ReadyToInspect(obj.Go)) continue;
            try { Add(obj); seen.Add(obj.Go); }
            catch (Exception ex) { Rejected++; ModConsole.Warning("Кооператив: пропущен профиль содержимого " + obj.Go.name + ": " + ex.Message); }
        }
    }

    sealed class ActionFlag { public FsmStateAction Action; public bool Enabled; public ActiveActionPause Pause; }
    readonly List<ActionFlag> resourceActions = new();
    readonly HashSet<FsmStateAction> resourceActionSet = new();
    readonly Dictionary<NetObject, string> resourceRoots = new();
    void DisableRemoteAction(FsmState state, FsmStateAction action)
    {
        if (session.IsHost || action == null || !resourceActionSet.Add(action)) return;
        resourceActions.Add(new ActionFlag { Action = action, Enabled = action.Enabled, Pause = ActiveActionPause.Pause(state, action) });
        action.Enabled = false;
    }
    void HostReceiver(PlayMakerFSM fsm)
    {
        if (session.IsHost || fsm == null || !disabledFsms.Add(fsm)) return;
        flags.Add(new StateFlag { Fsm = fsm, Enabled = fsm.enabled }); fsm.enabled = false;
    }
    void AddGroundAndCharcoal(NetObject obj, string kind)
    {
        var go = obj.Go;
        var use = go.GetPlayMaker("Use");
        if (kind == "ground" && use != null) AddScalar(obj, use, "Ground", 100, true, null, false);
        if (kind == "coalpackage" && use != null) AddScalar(obj, use, "Contents", 140, true, null, false);
        // The fixed pot/cup are owned atomically by CoffeeSync.
        if (kind == "grill")
        {
            resourceRoots[obj] = kind;
            var data = go.GetPlayMaker("Data");
            if (data != null) AddScalar(obj, data, "Charcoal", 100, true, null, false);
            foreach (var fsm in go.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (fsm.FsmName == "Charcoal" && fsm.gameObject.name == "TriggerCharcoals") HostReceiver(fsm);
                // Guest fire/ember rendering remains native; its fuel spending is host-only.
                if (!fsm.Fsm.Started) continue;
                foreach (var state in fsm.Fsm.States)
                    foreach (var action in state.Actions)
                        if ((action is SubtractFsmFloat sub && sub.variableName.Value == "Charcoal") ||
                            (action is SetFsmFloat set && set.variableName.Value == "Charcoal"))
                            DisableRemoteAction(state, action);
            }
        }
    }

    static bool ReadyToInspect(GameObject go)
    {
        foreach (var fsm in go.GetComponents<PlayMakerFSM>())
            if ((fsm.FsmName == "Use" || fsm.FsmName == "Data") && !fsm.Fsm.Started) return false;
        string kind = Kind(go);
        if (kind == "oil" || kind == "brake" || kind == "two" || kind == "coolant" || kind == "gasoline" || kind == "diesel")
            foreach (var fsm in go.GetComponentsInChildren<PlayMakerFSM>(true))
                if (fsm.FsmName == "Data" && fsm.FsmVariables.FindFsmFloat("Fluid") != null && !fsm.Fsm.Started) return false;
        return true;
    }


    readonly List<PlayMakerFSM> chargerWriters = new();
    readonly Dictionary<NetObject, string> portableRoots = new();

    Scalar FindScalar(NetObject obj, PlayMakerFSM fsm, string field)
    {
        foreach (var scalar in scalars.Values)
            if (scalar.Object == obj && scalar.Fsm == fsm && scalar.Field == field) return scalar;
        return null;
    }
    void AddInteger(NetObject obj, PlayMakerFSM fsm, string field, int max, FsmInt mirror)
    {
        var integer = fsm.FsmVariables.FindFsmInt(field);
        if (integer == null) return;
        string path = "";
        for (var t = fsm.transform; t != null && t != obj.Go.transform; t = t.parent) path = "/" + t.name + path;
        uint id = Fnv.Hash32(path + "#" + fsm.FsmName + "." + field, obj.Id);
        if (scalars.ContainsKey(id)) return;
        int initial = !fsm.Fsm.Started && mirror != null ? mirror.Value : integer.Value;
        integer.Value = initial;
        scalars[id] = new Scalar { Id = id, Object = obj, Fsm = fsm, Field = field, Integer = integer,
            IntegerMirror = mirror, Max = max, Total = initial, Seen = initial, MirrorOnly = true };
    }
    void AddPortable(NetObject obj, string kind)
    {
        var go = obj.Go;
        var use = go.GetPlayMaker("Use");
        if (use != null && use.FsmVariables.FindFsmFloat("Condition") != null && use.FsmVariables.FindFsmFloat("SpoilingRate") != null)
        {
            AddScalar(obj, use, "Condition", 100, true, null, false);
            portableRoots[obj] = "food";
            if (use.Fsm.Started)
                foreach (var state in use.Fsm.States)
                    foreach (var action in state.Actions)
                        if (action is FloatSubtract sub && sub.floatVariable?.Name == "Condition") DisableRemoteAction(state, action);
        }
        if (kind == "carbattery" && use != null)
        {
            AddScalar(obj, use, "Charge", 145, true, null, false);
            AddScalar(obj, use, "ChargeMax", 145, true, null, false);
            AddScalar(obj, use, "DischargeRate", 10, true, null, false);
            portableRoots[obj] = kind;
            if (use.Fsm.Started)
                foreach (var state in use.Fsm.States)
                    foreach (var action in state.Actions)
                        if ((action is FloatSubtract sub && (sub.floatVariable?.Name == "Charge" || sub.floatVariable?.Name == "ChargeMax")) ||
                            (action is FloatAdd add && add.floatVariable?.Name == "DischargeRate") ||
                            (action is SubtractFsmFloat remote && remote.variableName?.Value == "Charge"))
                            DisableRemoteAction(state, action);
        }
        if (kind == "flashlight" || kind == "radio")
        {
            portableRoots[obj] = kind;
            var cache = go.GetPlayMaker(kind == "flashlight" ? "Use" : "Data");
            foreach (var fsm in go.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (fsm.FsmName == "Charge" && fsm.FsmVariables.FindFsmFloat("Charge") != null)
                {
                    AddScalar(obj, fsm, "Charge", 1, true, cache?.FsmVariables.FindFsmFloat("Charge"), false);
                    if (fsm.Fsm.Started)
                        foreach (var state in fsm.Fsm.States)
                            foreach (var action in state.Actions)
                                if (action is FloatSubtract sub && sub.floatVariable?.Name == "Charge") DisableRemoteAction(state, action);
                }
                if (fsm.FsmName == "Assembly" && fsm.gameObject.name == "Insert")
                    AddInteger(obj, fsm, "Batteries", kind == "flashlight" ? 4 : 10, cache?.FsmVariables.FindFsmInt("Batteries"));
            }
        }
        if (kind == "n2o")
        {
            foreach (var fsm in go.GetComponentsInChildren<PlayMakerFSM>(true))
                if (fsm.FsmName == "Pressure" && fsm.FsmVariables.FindFsmFloat("Fluid") != null)
                {
                    AddScalar(obj, fsm, "Fluid", 5, false, use?.FsmVariables.FindFsmFloat("Fluid"));
                    var scalar = FindScalar(obj, fsm, "Fluid");
                    if (scalar != null) scalar.Driver = true;
                }
        }
    }
    void GuardCharger()
    {
        foreach (var charger in chargerWriters)
        {
            if (charger == null || !charger.Fsm.Started) continue;
            var charge = charger.GetState("Charge");
            if (charge == null) continue;
            foreach (var action in charge.Actions)
                if (action is AddFsmFloat add && add.variableName?.Value == "Charge") DisableRemoteAction(charge, action);
        }
    }

    void Add(NetObject obj)
    {
        var go = obj.Go;
        string kind = Kind(go);
        var use = go.GetPlayMaker("Use");
        bool liquid = kind == "oil" || kind == "brake" || kind == "two" || kind == "coolant" || kind == "gasoline" || kind == "diesel";
        if (liquid)
        {
            float max = kind == "oil" ? 4 : kind == "brake" ? 1 : kind == "two" ? 5 : kind == "coolant" ? 10 : 20;
            foreach (var data in go.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                if (data.FsmName != "Data" || data.FsmVariables.FindFsmFloat("Fluid") == null) continue;
                AddScalar(obj, data, "Fluid", max, true, use?.FsmVariables.FindFsmFloat("Fluid"));
                if (kind == "diesel" && data.FsmVariables.FindFsmFloat("FluidFuelOil") != null)
                    AddScalar(obj, data, "FluidFuelOil", 20, true, null);
                if (!session.IsHost && disabledFsms.Add(data))
                {
                    flags.Add(new StateFlag { Fsm = data, Enabled = data.enabled });
                    data.enabled = false;
                    var pouring = data.FsmVariables.FindFsmBool("Pouring");
                    if (pouring != null) pouring.Value = false;
                }
            }
        }
        AddGroundAndCharcoal(obj, kind);
        AddPortable(obj, kind);
        if (use == null || use.FsmVariables.FindFsmInt("DestroyedBottles") != null) return;
        if (kind == "paint" || kind == "extinguisher")
            AddScalar(obj, use, "Fluid", 100, false, null);
        AddGate(obj, use, kind);
    }
    void AddScalar(NetObject obj, PlayMakerFSM fsm, string field, float max, bool liquid, FsmFloat mirror, bool allowPositive = true)
    {
        var value = fsm.FsmVariables.FindFsmFloat(field);
        if (value == null || !Finite(value.Value)) return;
        string path = "";
        for (var t = fsm.transform; t != null && t != obj.Go.transform; t = t.parent) path = "/" + t.name + path;
        uint id = Fnv.Hash32(path + "#" + fsm.FsmName + "." + field, obj.Id);
        if (scalars.ContainsKey(id)) return;
        float initial = !fsm.Fsm.Started && mirror != null && Finite(mirror.Value) ? mirror.Value : value.Value;
        value.Value = initial;
        var scalar = new Scalar { Id = id, Object = obj, Fsm = fsm, Value = value, Mirror = mirror, Max = max,
            Field = field, Liquid = liquid, AllowPositiveExternal = allowPositive, Total = Mathf.Clamp(initial, 0, max), Seen = initial,
            Pouring = fsm.FsmVariables.FindFsmBool("Pouring"), Particle = fsm.FsmVariables.FindFsmGameObject("Particle")?.Value };
        scalars[id] = scalar;
    }
    void AddGate(NetObject obj, PlayMakerFSM fsm, string kind)
    {
        FsmInt quantity = fsm.FsmVariables.FindFsmInt("Quantity");
        FsmBool consumed = fsm.FsmVariables.FindFsmBool("ItemConsumed");
        FsmFloat fluid = kind == "mosquito" ? fsm.FsmVariables.FindFsmFloat("Fluid") : null;
        string entry = quantity != null ? (fsm.GetState("Create Plug") != null ? "Create Plug" : fsm.GetState("Create Fuse") != null ? "Create Fuse" : null) :
            consumed != null ? (fsm.GetState("Add inventory") != null ? "Add inventory" : fsm.GetState("Eat 2") != null ? "Eat 2" : fsm.GetState("Eat") != null ? "Eat" : null) :
            fluid != null ? "Play anim" : null;
        if (entry == null || fsm.GetState(entry) == null) return;
        var gate = new Gate { Id = obj.Id, Object = obj, Fsm = fsm, Quantity = quantity, Consumed = consumed, Fluid = fluid,
            Entry = entry, Deny = fsm.GetState("Wait player 2") != null ? "Wait player 2" : "Wait player",
            Total = quantity != null ? quantity.Value : consumed != null ? consumed.Value ? 0 : 1 : fluid.Value,
            Dose = fluid != null ? 41 : 1 };
        if (!Finite(gate.Total) || gate.Total < 0 || gate.Total > 100) return;
        foreach (var state in fsm.Fsm.States)
            foreach (var transition in state.Transitions ?? new FsmTransition[0])
                if (transition.ToState == entry) gate.Transitions.Add(transition);
        if (gate.Transitions.Count == 0) return;
        if (fluid != null)
            foreach (var action in fsm.GetState(entry).Actions)
                if (action is FloatSubtract subtract && subtract.floatVariable != null && subtract.floatVariable.Name == "Fluid")
                { gate.Disabled.Add(action); gate.WasEnabled.Add(action.Enabled); action.Enabled = false; }
        var wait = new FsmState(fsm.Fsm) { Name = WaitState, Transitions = new FsmTransition[0] };
        var enter = new GateAction(this, gate) { Enabled = true }; enter.Init(wait);
        wait.Actions = new FsmStateAction[] { enter };
        var states = new List<FsmState>(fsm.Fsm.States) { wait }; fsm.Fsm.States = states.ToArray();
        fsm.AddSharedGlobalTransition(AllowEvent, entry); fsm.AddSharedGlobalTransition(DenyEvent, gate.Deny);
        foreach (var transition in gate.Transitions) transition.ToState = WaitState;
        fsm.FsmInject(entry, () => Put(gate), index: -1);
        gates[obj.Id] = gate;
    }
    public void Update()
    {
        if (!Active) return;
        carriers.Update();
        if (session.Now >= nextScan)
        {
            nextScan = session.Now + .25; Scan();
            foreach (var resource in new List<KeyValuePair<NetObject, string>>(resourceRoots))
                if (resource.Key.Go != null) AddGroundAndCharcoal(resource.Key, resource.Value);
            foreach (var portable in new List<KeyValuePair<NetObject, string>>(portableRoots))
                if (portable.Key.Go != null) AddPortable(portable.Key, portable.Value == "food" ? Kind(portable.Key.Go) : portable.Value);
            GuardCharger();
        }
        // Never allow a remote replica's native Pouring flag to make its local receivers fill too.
        if (!session.IsHost)
            foreach (var flag in flags)
                if (flag.Fsm != null)
                {
                    flag.Fsm.enabled = false;
                    var pouring = flag.Fsm.FsmVariables.FindFsmBool("Pouring");
                    if (pouring != null) pouring.Value = false;
                }
        ContinueGuestSave();
        if (session.Now < nextPoll) return;
        nextPoll = session.Now + .2;
        bool full = session.Now >= nextFull;
        if (full) nextFull = session.Now + 2;
        foreach (var scalar in scalars.Values)
        {
            if (scalar.Object.Go == null || scalar.Fsm == null) continue;
            Observe(scalar);
            if (session.IsHost && full) SendTotal(scalar, session.LocalSlot, 0);
        }
    }
    bool CanSpend(Scalar scalar, byte actor)
    {
        if (scalar.MirrorOnly || scalar.Liquid) return false;
        if (scalar.Driver)
        {
            for (var attached = scalar.Object; attached != null; attached = attached.AttachedTo)
                if (attached.IsVehicle) return attached.Owner.Owner == actor;
            var car = scalar.Object.Go.GetComponentInParent<CarDynamics>();
            return car != null && registry.Find(car.gameObject)?.Owner.Owner == actor;
        }
        var owner = scalar.Object.Owner;
        return owner.Owner == actor && owner.Held;
    }
    bool Observe(Scalar scalar)
    {
        float current = scalar.Integer != null ? scalar.Integer.Value : scalar.Value.Value;
        if (!Finite(current)) { Put(scalar, scalar.Seen); Rejected++; return true; }
        float delta = current - scalar.Seen;
        if (Mathf.Abs(delta) < .00001f) return true;
        if (session.IsHost)
        {
            scalar.Total = Mathf.Clamp(scalar.Total + delta, 0, scalar.Max);
            scalar.Revision++; Put(scalar, scalar.Total);
            SendTotal(scalar, session.LocalSlot, 0);
        }
        else
        {
            // Liquid Data is disabled locally. Positive external writes are native pump refills;
            // other negative use requires the same exclusive held owner as ObjectSync.
            if (scalar.MirrorOnly || (scalar.Liquid && (delta < 0 || !scalar.AllowPositiveExternal)) || (!scalar.Liquid && !CanSpend(scalar, session.LocalSlot)) ||
                scalar.Pending.Count >= MaxPending || sequence == uint.MaxValue)
            { Put(scalar, scalar.Seen); Rejected++; return true; }
            var change = new Delta { Sequence = ++sequence, Value = delta };
            float previousSeen = scalar.Seen;
            scalar.Pending.Add(change); scalar.Seen = current;
            var w = session.BeginMessage(DeltaMessage);
            w.WriteUInt(scalar.Id); w.WriteUInt(change.Sequence); w.WriteFloat(delta);
            if (session.Send(session.HostConnection, Channel.Control)) scalar.LastSent = change.Sequence;
            else { scalar.Pending.Remove(change); scalar.Seen = previousSeen; Rejected++; return false; }
        }
        return true;
    }
    static void Put(Scalar scalar, float value)
    {
        if (scalar.Integer != null) scalar.Integer.Value = Mathf.RoundToInt(value);
        else scalar.Value.Value = value;
        if (scalar.IntegerMirror != null) scalar.IntegerMirror.Value = Mathf.RoundToInt(value);
        if (scalar.Mirror != null) scalar.Mirror.Value = value;
        scalar.Seen = value;
    }
    void SendTotal(Scalar scalar, byte actor, uint request)
    {
        var w = session.BeginMessage(TotalMessage);
        w.WriteUInt(scalar.Id); w.WriteByte(actor); w.WriteUInt(request); w.WriteUInt(scalar.Revision);
        w.WriteFloat(scalar.Total); w.WriteBool(scalar.Pouring != null && scalar.Pouring.Value);
        session.Broadcast(Channel.Control);
    }
    void RequestUse(Gate gate)
    {
        if (!Active) { gate.Fsm.SendEvent(AllowEvent); return; }
        var globals = PlayMakerGlobals.Instance.Variables;
        bool blocked = gate.Entry == "Add inventory" ? (globals.FindFsmInt("PlayerCigarettes")?.Value ?? 0) > 0 :
            (globals.FindFsmBool("PlayerHelmet")?.Value ?? false) || (globals.FindFsmBool("PlayerHandLeft")?.Value ?? false);
        if (blocked || gate.Pending != 0 || useSequence == uint.MaxValue)
        { gate.Fsm.SendEvent(DenyEvent); Rejected++; return; }
        gate.Pending = ++useSequence;
        var use = new Use { Actor = session.LocalSlot, Sequence = gate.Pending, Object = gate.Id };
        if (session.IsHost) AcceptUse(use);
        else
        {
            WriteUse(use, false);
            if (!session.Send(session.HostConnection, Channel.Control))
            { gate.Pending = 0; gate.Fsm.SendEvent(DenyEvent); Rejected++; }
        }
    }
    void AcceptUse(Use use)
    {
        ulong token = Token(use.Actor, use.Sequence);
        if (acceptedUses.TryGetValue(token, out var previous)) { WriteUse(previous, true); session.Broadcast(Channel.Control); return; }
        if (!gates.TryGetValue(use.Object, out var gate) || acceptedUses.Count >= MaxRequests) { Rejected++; return; }
        bool foreignHold = gate.Object.Owner.Held && gate.Object.Owner.Owner != use.Actor;
        use.Granted = gate.Total > .00001f && !foreignHold && (gate.LeaseUntil <= session.Now || gate.Lease == use.Actor);
        if (use.Granted)
        {
            gate.Total = Mathf.Max(0, gate.Total - gate.Dose);
            gate.Lease = use.Actor; gate.LeaseUntil = (float)session.Now + (gate.Fluid != null ? 4.3f : gate.Quantity != null ? .2f : 7);
            gate.Revision++; UsesAccepted++;
        }
        else Rejected++;
        use.Total = gate.Total; use.Revision = gate.Revision; acceptedUses[token] = use;
        ApplyUse(gate, use); WriteUse(use, true); session.Broadcast(Channel.Control);
    }
    static void Put(Gate gate)
    {
        if (gate.Quantity != null) gate.Quantity.Value = (int)gate.Total;
        if (gate.Consumed != null) gate.Consumed.Value = gate.Total <= 0;
        if (gate.Fluid != null) gate.Fluid.Value = gate.Total;
    }
    void ApplyUse(Gate gate, Use use)
    {
        if (use.Revision < gate.Revision) return;
        bool local = use.Actor == session.LocalSlot && gate.Pending == use.Sequence;
        if (local) gate.Pending = 0;
        gate.Revision = use.Revision; gate.Total = use.Total; Put(gate);
        if (!use.Granted) { if (local) gate.Fsm.SendEvent(DenyEvent); return; }
        if (local)
        {
            // Native entry remains the only source of player inventory/vitals and spawned children.
            if (gate.Quantity != null) gate.Quantity.Value = (int)gate.Total + 1;
            if (gate.Consumed != null) gate.Consumed.Value = false;
            gate.Fsm.SendEvent(AllowEvent);
        }
        else if (gate.Quantity != null && gate.Total <= 0 && gate.Fsm.GetState("Empty") != null)
        {
            gate.Fsm.AddSharedGlobalTransition("SATCOOP_CONTENT_EMPTY", "Empty");
            gate.Fsm.SendEvent("SATCOOP_CONTENT_EMPTY");
        }
    }
    void WriteUse(Use use, bool canonical)
    {
        var w = session.BeginMessage(UseMessage);
        w.WriteBool(canonical); w.WriteByte(use.Actor); w.WriteUInt(use.Sequence); w.WriteUInt(use.Object);
        w.WriteBool(use.Granted); w.WriteUInt(use.Revision); w.WriteFloat(use.Total);
    }
    static bool ValidTail(BitReader r)
    {
        int remaining = r.RemainingBits;
        return !r.Overflow && remaining >= 0 && remaining <= 7 && (remaining == 0 || r.Read(remaining) == 0);
    }

    bool CurrentSavePeer(Connection peer) => peer != null && peer.Established && !peer.Loading &&
        peer.Slot < Protocol.MaxPlayers && peer.Slot != session.LocalSlot && session.Connections.Contains(peer) &&
        session.Players[peer.Slot] != null && session.Players[peer.Slot].Id == peer.Id;

    bool SendSaveBarrier(Connection peer, byte mode, uint token)
    {
        if (peer == null || !peer.Established || token == 0) return false;
        var w = session.BeginMessage(SaveBarrierMessage);
        w.WriteByte(1); w.WriteByte(mode); w.WriteUInt(token);
        return !w.Overflow && session.Send(peer, Channel.Control);
    }

    // Container content is deliberately outside SharedValueSync. Flush native work even
    // between polling ticks, then wait for its own receipts before approving a save.
    bool FlushForSave()
    {
        bool complete = true;
        foreach (var scalar in scalars.Values)
        {
            if (scalar.Object.Go == null || scalar.Fsm == null) continue;
            if (!Observe(scalar)) complete = false;
            float value = scalar.Integer != null ? scalar.Integer.Value : scalar.Value.Value;
            if (!Finite(value) || Mathf.Abs(value - scalar.Seen) >= .00001f || scalar.Pending.Count != 0) complete = false;
        }
        foreach (var gate in gates.Values) if (gate.Pending != 0) complete = false;
        return complete;
    }

    void ContinueGuestSave()
    {
        if (!Active || session.IsHost || guestSaveBarrier == 0 || session.Now < guestSaveRetry) return;
        guestSaveRetry = session.Now + .25;
        if (!FlushForSave())
        {
            // A full host snapshot has no per-request ACK. Repeating the original
            // sequence also recovers a refused ACK enqueue without applying twice.
            foreach (var scalar in scalars.Values)
                foreach (var pending in scalar.Pending)
                {
                    var w = session.BeginMessage(DeltaMessage);
                    w.WriteUInt(scalar.Id); w.WriteUInt(pending.Sequence); w.WriteFloat(pending.Value);
                    if (session.Send(session.HostConnection, Channel.Control)) scalar.LastSent = Math.Max(scalar.LastSent, pending.Sequence);
                }
            foreach (var gate in gates.Values)
                if (gate.Pending != 0)
                {
                    WriteUse(new Use { Actor = session.LocalSlot, Sequence = gate.Pending, Object = gate.Id }, false);
                    session.Send(session.HostConnection, Channel.Control);
                }
            return;
        }
        // All deltas and use receipts have completed; this ACK uses the same ordered
        // reliable channel, so the host has already applied the reported native work.
        if (SendSaveBarrier(session.HostConnection, 1, guestSaveBarrier)) guestSaveBarrier = 0;
    }

    void ReadSaveBarrier(Connection from, BitReader r)
    {
        if (!CurrentSavePeer(from) || r.Overflow || r.RemainingBits != 48) { Rejected++; return; }
        byte version = r.ReadByte(), mode = r.ReadByte(); uint token = r.ReadUInt();
        if (version != 1 || mode > 2 || token == 0 || r.Overflow || r.RemainingBits != 0) { Rejected++; return; }
        if (session.IsHost)
        {
            if (mode == 1 && token == saveBarrier && savePeers.ContainsKey(from)) savePeers[from] = true;
            else Rejected++;
            return;
        }
        if (from != session.HostConnection || mode == 1) { Rejected++; return; }
        if (mode == 2)
        {
            if (guestSaveBarrier == token) { guestSaveBarrier = 0; guestSaveRetry = 0; }
            return;
        }
        if (guestSaveBarrier != token) { Scan(); guestSaveBarrier = token; guestSaveRetry = 0; }
        ContinueGuestSave();
    }

    public bool PrepareNativeSave()
    {
        if (session == null || session.State != SessionState.Connected) return true;
        if (!session.IsHost || !ready) return false;
        if (saveBarrier == 0) Scan();
        if (!FlushForSave()) return false;
        bool started = saveBarrier == 0;
        if (started)
        {
            saveSerial++; if (saveSerial == 0) saveSerial++;
            saveBarrier = saveSerial; saveRetry = 0; savePeers.Clear();
        }
        // Track the connection instance, not a reusable player slot. A departed or
        // loading world cannot supply resource changes for this save.
        var removed = new List<Connection>();
        foreach (var peer in savePeers.Keys) if (!CurrentSavePeer(peer)) removed.Add(peer);
        foreach (var peer in removed) savePeers.Remove(peer);
        bool joined = false;
        foreach (var peer in session.Connections)
            if (CurrentSavePeer(peer) && !savePeers.ContainsKey(peer)) { savePeers.Add(peer, false); joined = true; }
        if (joined && !started)
        {
            // Steam IDs can reconnect into new Connection objects. Rotate the token
            // so a delayed ACK from that player's previous connection cannot count.
            saveSerial++; if (saveSerial == 0) saveSerial++;
            saveBarrier = saveSerial; saveRetry = 0;
            foreach (var peer in session.Connections) if (savePeers.ContainsKey(peer)) savePeers[peer] = false;
        }
        bool complete = true;
        foreach (var pair in savePeers) if (!pair.Value) complete = false;
        if (!complete)
        {
            if (session.Now >= saveRetry)
            {
                saveRetry = session.Now + .25;
                foreach (var pair in savePeers) if (!pair.Value) SendSaveBarrier(pair.Key, 0, saveBarrier);
            }
            return false;
        }
        saveBarrier = 0; savePeers.Clear(); return true;
    }

    public void CancelSavePreparation()
    {
        if (session != null && session.IsHost && saveBarrier != 0)
            foreach (var peer in savePeers.Keys) if (CurrentSavePeer(peer)) SendSaveBarrier(peer, 2, saveBarrier);
        saveBarrier = guestSaveBarrier = 0; saveRetry = guestSaveRetry = 0; savePeers.Clear();
    }

    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (!Active || (type != DeltaMessage && type != TotalMessage && type != UseMessage && type != SaveBarrierMessage)) return;
        if (type == SaveBarrierMessage) { ReadSaveBarrier(from, r); return; }
        if (type == UseMessage)
        {
            bool canonical = r.ReadBool(); byte actor = r.ReadByte();
            uint request = r.ReadUInt(), id = r.ReadUInt(); bool granted = r.ReadBool(); uint revision = r.ReadUInt(); float total = r.ReadFloat();
            if (!ValidTail(r) || actor >= Protocol.MaxPlayers || request == 0 || !Finite(total) || total < 0 || total > 100 || !gates.TryGetValue(id, out var gate))
            { Rejected++; return; }
            var use = new Use { Actor = actor, Sequence = request, Object = id, Granted = granted, Revision = revision, Total = total };
            if (session.IsHost)
            {
                if (canonical || from == null || actor != from.Slot) { Rejected++; return; }
                AcceptUse(use);
            }
            else
            {
                if (!canonical || from != session.HostConnection) { Rejected++; return; }
                ulong token = Token(actor, request);
                if (acceptedUses.ContainsKey(token)) return;
                if (acceptedUses.Count >= MaxRequests) { Rejected++; return; }
                acceptedUses[token] = use; ApplyUse(gate, use);
            }
            return;
        }
        uint field = r.ReadUInt();
        if (!scalars.TryGetValue(field, out var scalar)) { Rejected++; return; }
        if (type == DeltaMessage)
        {
            uint request = r.ReadUInt(); float delta = r.ReadFloat();
            if (!ValidTail(r) || !session.IsHost || from == null || from.Slot >= Protocol.MaxPlayers || request == 0 || !Finite(delta) || Mathf.Abs(delta) > scalar.Max)
            { Rejected++; return; }
            if (request > lastDelta[from.Slot])
            {
                bool allowed = !scalar.MirrorOnly && (scalar.Liquid ? delta >= 0 && scalar.AllowPositiveExternal : CanSpend(scalar, from.Slot));
                lastDelta[from.Slot] = request;
                if (allowed)
                {
                    Observe(scalar); scalar.Total = Mathf.Clamp(scalar.Total + delta, 0, scalar.Max);
                    scalar.Revision++; Put(scalar, scalar.Total); Accepted++;
                }
                else Rejected++;
            }
            SendTotal(scalar, from.Slot, request);
        }
        else
        {
            byte actor = r.ReadByte(); uint request = r.ReadUInt(), revision = r.ReadUInt(); float total = r.ReadFloat(); bool pouring = r.ReadBool();
            if (!ValidTail(r) || session.IsHost || from != session.HostConnection || actor >= Protocol.MaxPlayers || !Finite(total) || total < 0 || total > scalar.Max || (scalar.Integer != null && total != Mathf.Round(total)))
            { Rejected++; return; }
            if (actor == session.LocalSlot && request > scalar.LastSent) { Rejected++; return; }
            // A refused local enqueue is still native work, not permission to erase
            // it with a host snapshot. The next poll/barrier retries that delta.
            if (!Observe(scalar)) return;
            if (actor == session.LocalSlot && request >= scalar.LastAck)
            { scalar.LastAck = request; scalar.Pending.RemoveAll(p => p.Sequence <= request); }
            if (revision < scalar.Revision) return;
            scalar.Revision = revision; scalar.Total = total;
            float predicted = total;
            foreach (var pending in scalar.Pending) predicted += pending.Value;
            Put(scalar, Mathf.Clamp(predicted, 0, scalar.Max));
            if (scalar.Liquid && scalar.Particle != null) scalar.Particle.SetActive(pouring);
        }
    }
    public void Dump(TextWriter writer)
    {
        carriers.Dump(writer);
        writer.WriteLine("content-status\t0\t" + Status + "\t");
        foreach (var scalar in scalars.Values)
            if (scalar.Fsm != null && scalar.Object.Go != null) writer.WriteLine("content\t" + scalar.Id + "\t" + scalar.Object.Go?.name + "#" + scalar.Fsm.FsmName + "." + scalar.Field +
                "\tobject=" + scalar.Object.Id + "; total=" + scalar.Total.ToString("R", CultureInfo.InvariantCulture) + "; native=" +
                (scalar.Integer != null ? scalar.Integer.Value : scalar.Value.Value).ToString("R", CultureInfo.InvariantCulture) + "; max=" + scalar.Max + "; revision=" + scalar.Revision +
                "; pending=" + scalar.Pending.Count + "; mode=" + (scalar.MirrorOnly ? "host-native-count" : scalar.Driver ? "vehicle-driver-delta" : scalar.Liquid ? "host-native-resource" : "exclusive-held-delta"));
        foreach (var gate in gates.Values)
            if (gate.Fsm != null && gate.Object.Go != null) writer.WriteLine("content-gate\t" + gate.Id + "\t" + gate.Object.Go?.name + "\tentry=" + gate.Entry + "; total=" + gate.Total +
                "; pending=" + gate.Pending + "; revision=" + gate.Revision);
    }
}
