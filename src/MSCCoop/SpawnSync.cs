using System;
using System.Collections;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Native counters and names are retained for saving. The host chooses each accepted number;
// a guest-created object stays provisional until that decision returns on ordered Control.
sealed class SpawnSync(ObjectRegistry registry, FsmSync fsms)
{
    const string SpawnEvent = "MSCCOOP_SPAWN";
    const string LoadState = "Add ID";
    const string BagPrefix = "shoppingbagx";
    const int MaxListItems = 64, MaxLists = 4, MaxQuantity = 4096, MaxRequests = 4096, MaxPending = 256;
    const double BagCheckInterval = .25;

    sealed class Spawner
    {
        public uint Id;
        public PlayMakerFSM Fsm;
        public FsmInt Count;
        public FsmString Prefix;
        public FsmGameObject New, Point;
        public bool ShoppingBag;
    }
    sealed class Birth
    {
        public uint Sequence, SourceId;
        public byte Origin;
        public Spawner Spawner;
        public int Number;
        public Vec3 Position;
        public Quat Rotation;
        public List<int[]> Contents;
    }
    sealed class PendingBirth
    {
        public Birth Request;
        public GameObject Go, Source;
        public bool Sent, Warned, CheckoutComplete;
        public double Started;
        public Rigidbody Body;
        public PlayMakerFSM Initializer; public bool InitializerEnabled;
        public bool Kinematic;
        public Vector3 Velocity, AngularVelocity;
        public Collider[] Colliders;
        public bool[] ColliderEnabled;
    }
    sealed class BagDelta
    {
        public uint Sequence;
        public List<int[]> Values;
    }
    sealed class Bag
    {
        public List<int[]> Seen;
        public readonly List<BagDelta> Pending = new();
    }

    readonly Dictionary<uint, Spawner> byId = new();
    readonly Dictionary<PlayMakerFSM, Spawner> byFsm = new();
    readonly Dictionary<GameObject, Bag> bags = new();
    readonly List<GameObject> bagList = new();
    readonly Dictionary<uint, PendingBirth> pending = new();
    readonly Dictionary<GameObject, PendingBirth> pendingByObject = new();
    readonly Dictionary<ulong, Birth> accepted = new();
    readonly HashSet<ulong> acceptedBagDeltas = new();
    Session session;
    FsmGameObject bagSpawn;
    Spawner applying;
    GameObject applied;
    Transform spawnPoint;
    bool ready;
    PlayMakerFSM checkoutFsm; FsmGameObject checkoutBag; FsmState checkoutCopy; CheckoutAction checkoutHook;
    double nextBagCheck;
    uint requestSequence, bagSequence;
    public int Requests { get; private set; }
    public int Accepted { get; private set; }
    public int Applied { get; private set; }
    public int Rejected { get; private set; }
    public int Unsupported { get; private set; }
    public int Pending => pending.Count;
    public int Spawners => byId.Count;
    public bool IsProvisional(GameObject go) => go != null && pendingByObject.ContainsKey(go);
    public string DebugStatus => "Создатели " + Spawners + ", запросы " + Requests + ", принято " + Accepted +
        ", применено " + Applied + ", ожидают " + Pending + ", отклонено " + Rejected + ", неизвестно " + Unsupported;

    bool Active => ready && session != null && session.State == SessionState.Connected;
    static ulong Token(byte slot, uint sequence) => ((ulong)slot << 32) | sequence;

    public void Attach(Session newSession)
    {
        if (session != null) session.MessageReceived -= OnMessage;
        session = newSession;
        session.MessageReceived += OnMessage;
    }

    public void Detach()
    {
        if (session != null) session.MessageReceived -= OnMessage;
        session = null;
        ready = false;
        RestoreCheckoutHook();
        foreach (var prediction in pending.Values) ReleasePrediction(prediction);
        pending.Clear();
        pendingByObject.Clear();
        accepted.Clear();
        acceptedBagDeltas.Clear();
    }

    public void OnLevelLoaded()
    {
        ready = false;
        RestoreCheckoutHook();
        byId.Clear(); byFsm.Clear(); bags.Clear(); bagList.Clear();
        pending.Clear(); pendingByObject.Clear(); accepted.Clear(); acceptedBagDeltas.Clear();
        requestSequence = bagSequence = 0;
        Requests = Accepted = Applied = Rejected = Unsupported = 0;
        if (session == null || Application.loadedLevelName != "GAME") return;
    }

    void DiscoverSpawners()
    {
        var root = GameObject.Find("Spawner");
        if (root == null)
            foreach (Transform candidate in Resources.FindObjectsOfTypeAll(typeof(Transform)))
                if (candidate.parent == null && candidate.name == "Spawner") { root = candidate.gameObject; break; }
        if (root == null) return;
        bagSpawn = PlayMakerGlobals.Instance.Variables.FindFsmGameObject("ShoppingBagSpawn");
        if (spawnPoint == null) spawnPoint = new GameObject("MSCCoop SpawnPoint").transform;
        foreach (var fsm in root.GetComponentsInChildren<PlayMakerFSM>(true))
        {
            if (fsm == null || byFsm.ContainsKey(fsm)) continue;
            var create = SpawnState(fsm);
            var vars = fsm.FsmVariables;
            var count = vars.FindFsmInt("ObjectNumberInt");
            var prefix = vars.FindFsmString("ObjectCreateName");
            var created = vars.FindFsmGameObject("New");
            if (create == null) continue;
            if (count == null || prefix == null || created == null) { Unsupported++; continue; }
            var spawner = new Spawner { Id = Fnv.Hash32(Path(fsm.transform) + "#" + fsm.FsmName),
                Fsm = fsm, Count = count, Prefix = prefix, New = created, Point = vars.FindFsmGameObject("SpawnPoint"), ShoppingBag = fsm.FsmName == "ShoppingBag" && prefix.Value.StartsWith(BagPrefix, StringComparison.Ordinal) };
            if (byId.ContainsKey(spawner.Id)) { Unsupported++; continue; }
            byId.Add(spawner.Id, spawner);
            byFsm[fsm] = spawner;
            fsm.FsmInject(create, () => OnCreated(spawner));
            if (fsm.GetState(LoadState) != null) fsm.FsmInject(LoadState, () => Register(spawner.New.Value));
            fsm.AddSharedGlobalTransition(SpawnEvent, create);
        }
    }

    public void OnGameReady()
    {
        DiscoverSpawners();
        ready = session != null;
        BindCheckout();
        foreach (var obj in registry.Objects)
            if (obj.Go != null && !bags.ContainsKey(obj.Go))
            {
                var nativeId = obj.Go.GetPlayMaker("Use")?.FsmVariables.FindFsmString("ID")?.Value;
                if ((obj.Go.name.StartsWith(BagPrefix) || (nativeId != null && nativeId.StartsWith(BagPrefix))) && CaptureBag(obj.Go) is { } initial)
                { bags[obj.Go] = new Bag { Seen = initial }; bagList.Add(obj.Go); }
            }
        foreach (var go in bagList) if (go != null) bags[go].Seen = CaptureBag(go);
    }

    public void Update()
    {
        if (!Active) return;
        if (byId.Count == 0 && session.Now >= nextBagCheck) DiscoverSpawners();
        if (checkoutHook == null && session.Now >= nextBagCheck) BindCheckout();
        // A product from a just-created shopping bag waits for that bag's canonical ID first.
        foreach (var birth in new List<PendingBirth>(pending.Values))
        {
            FreezePrediction(birth);
            if (!birth.Sent) TrySend(birth);
            if (!birth.Warned && session.Now - birth.Started > 10)
            {
                birth.Warned = true;
                Unsupported++;
                ModConsole.Warning("Кооператив: хозяин ещё не подтвердил созданный предмет " + birth.Request.Sequence);
            }
        }
        if (session.Now < nextBagCheck) return;
        nextBagCheck = session.Now + BagCheckInterval;
        for (var i = bagList.Count - 1; i >= 0; i--)
        {
            var go = bagList[i];
            if (go == null) { bags.Remove(go); bagList.RemoveAt(i); continue; }
            ObserveBag(go, bags[go]);
        }
    }

    static string SpawnState(PlayMakerFSM fsm)
    {
        foreach (var t in fsm.FsmGlobalTransitions) if (t.EventName == "SPAWNITEM") return t.ToState;
        return null;
    }

    void OnCreated(Spawner spawner)
    {
        var go = spawner.New.Value;
        if (applying == spawner) { applied = go; return; }
        if (!Active) { Register(go); return; }
        if (go == null) return;
        // A lazy native BagCreator may only have started in this very checkout.
        // Hook its later Copy contents before returning to the native caller.
        if (spawner.ShoppingBag) BindCheckout();
        if (requestSequence == uint.MaxValue || pending.Count >= MaxPending || accepted.Count >= MaxRequests)
        {
            Rejected++;
            ModConsole.Warning("Кооператив: достигнут лимит запросов создания предметов в этой сессии.");
            return;
        }
        var source = spawner.Point?.Value ?? bagSpawn?.Value;
        var request = new Birth { Sequence = ++requestSequence, Origin = session.LocalSlot, Spawner = spawner,
            Number = spawner.Count.Value, SourceId = registry.Find(source)?.Id ?? 0,
            Position = ToNet(go.transform.position), Rotation = ToNet(go.transform.rotation) };
        if (session.IsHost && !spawner.ShoppingBag) Accept(request, go);
        else
        {
            var birth = new PendingBirth { Request = request, Go = go, Source = source, Started = session.Now, CheckoutComplete = !spawner.ShoppingBag };
            CapturePrediction(birth);
            // Native bag Use/State 1 makes a completed purchase dynamic. The
            // native checkout has not yet finished activation and inventory copying.
            if (spawner.ShoppingBag) birth.Kinematic = false;
            pending.Add(request.Sequence, birth);
            pendingByObject[go] = birth;
            TrySend(birth);
        }
    }

    static void CapturePrediction(PendingBirth birth)
    {
        birth.Body = birth.Go.GetComponent<Rigidbody>();
        if (birth.Body != null)
        {
            birth.Kinematic = birth.Body.isKinematic;
            birth.Velocity = birth.Body.velocity;
            birth.AngularVelocity = birth.Body.angularVelocity;
        }
        if (birth.Request.Spawner.ShoppingBag)
        {
            birth.Initializer = birth.Go.GetPlayMaker("Use");
            birth.InitializerEnabled = birth.Initializer != null && birth.Initializer.enabled;
        }
        birth.Colliders = birth.Go.GetComponentsInChildren<Collider>(true);
        birth.ColliderEnabled = new bool[birth.Colliders.Length];
        for (int i = 0; i < birth.Colliders.Length; i++) birth.ColliderEnabled[i] = birth.Colliders[i].enabled;
        FreezePrediction(birth);
    }

    static void FreezePrediction(PendingBirth birth)
    {
        if (birth.Initializer != null) birth.Initializer.enabled = false;
        if (birth.Body != null) birth.Body.isKinematic = true;
        if (birth.Colliders != null) foreach (var collider in birth.Colliders) if (collider != null) collider.enabled = false;
    }

    static void ReleasePrediction(PendingBirth birth)
    {
        if (birth.Body != null)
        {
            birth.Body.isKinematic = birth.Kinematic;
            birth.Body.velocity = birth.Velocity;
            birth.Body.angularVelocity = birth.AngularVelocity;
        }
        if (birth.Colliders != null) for (int i = 0; i < birth.Colliders.Length; i++)
            if (birth.Colliders[i] != null) birth.Colliders[i].enabled = birth.ColliderEnabled[i];
        if (birth.Initializer != null) birth.Initializer.enabled = birth.InitializerEnabled;
    }

    void TrySend(PendingBirth birth)
    {
        if (birth.Sent || !birth.CheckoutComplete) return;
        if (birth.Source != null && pendingByObject.ContainsKey(birth.Source)) return;
        birth.Request.SourceId = registry.Find(birth.Source)?.Id ?? 0;
        birth.Request.Position = ToNet(birth.Go.transform.position);
        birth.Request.Rotation = ToNet(birth.Go.transform.rotation);
        if (session.IsHost)
        {
            Accept(birth.Request, birth.Go);
            if (accepted.ContainsKey(Token(birth.Request.Origin, birth.Request.Sequence)))
            { ReleasePrediction(birth); pending.Remove(birth.Request.Sequence); pendingByObject.Remove(birth.Go); }
            return;
        }
        WriteBirth(birth.Request, false);
        session.Broadcast(Channel.Control);
        birth.Sent = true;
        Requests++;
    }

    void WriteBirth(Birth birth, bool canonical)
    {
        var w = session.BeginMessage(MessageType.SpawnItem);
        w.WriteBool(canonical);
        w.WriteByte(birth.Origin);
        w.WriteUInt(birth.Sequence);
        w.WriteUInt(birth.Spawner.Id);
        w.WriteUInt((uint)birth.Number);
        w.WriteUInt(birth.SourceId);
        ObjectMessages.WritePose(w, birth.Position, birth.Rotation);
        PurchaseBagPayload.Write(w, birth.Contents);
    }

    void Accept(Birth birth, GameObject predicted)
    {
        ulong token = Token(birth.Origin, birth.Sequence);
        if (accepted.TryGetValue(token, out var previous))
        {
            WriteBirth(previous, true); session.Broadcast(Channel.Control);
            return;
        }
        if (accepted.Count >= MaxRequests || birth.Spawner.Count.Value < 0 || birth.Spawner.Count.Value > int.MaxValue - MaxRequests)
        { Rejected++; return; }
        var spawner = birth.Spawner;
        int number = predicted != null ? Mathf.Max(1, spawner.Count.Value) : spawner.Count.Value + 1;
        int attempts = 0;
        while (registry.Has("i:" + spawner.Prefix.Value + number) && attempts++ < MaxRequests) number++;
        if (attempts >= MaxRequests) { Rejected++; return; }
        birth.Number = number;
        spawner.Count.Value = Mathf.Max(spawner.Count.Value, number);
        var go = predicted != null ? predicted : ApplySpawn(spawner, number, registry.Find(birth.SourceId)?.Go,
            ToUnity(birth.Position), ToUnity(birth.Rotation), birth.Contents);
        if (go == null) { Rejected++; return; }
        RenameNative(go, spawner.Prefix.Value + number);
        Register(go);
        if (birth.Contents != null && bags.TryGetValue(go, out var initialBag)) initialBag.Seen = PurchaseBagPayload.Copy(birth.Contents);
        accepted.Add(token, birth);
        Accepted++;
        WriteBirth(birth, true);
        session.Broadcast(Channel.Control);
    }

    static void RenameNative(GameObject go, string name)
    {
        string old = go.name;
        // Native bag startup changes the visible GO name after deriving its ES2
        // identity. A delayed grant must remap that identity, not the display name.
        string nativeId = go.GetPlayMaker("Use")?.FsmVariables.FindFsmString("ID")?.Value;
        if (nativeId != null && nativeId.StartsWith(BagPrefix, StringComparison.Ordinal)) old = nativeId;
        go.name = name;
        // Use/Save FSMs derive their ES2 tags from the native name during Start. If Start has
        // already run while awaiting the host, update those derived string variables as well.
        foreach (var fsm in go.GetComponentsInChildren<PlayMakerFSM>(true))
            foreach (var variable in fsm.FsmVariables.StringVariables)
                variable.Value = PurchaseBagPayload.RemapTag(variable.Value, old, name);
    }

    void Register(GameObject go)
    {
        if (go == null) return;
        var added = registry.AddSpawned("i:" + go.name, go);
        if (added != null) foreach (var fsm in added) fsms.Hook(fsm);
        if (go.name.StartsWith(BagPrefix) && !bags.ContainsKey(go))
        {
            var values = CaptureBag(go);
            if (values == null) { Unsupported++; return; }
            bags[go] = new Bag { Seen = values };
            bagList.Add(go);
        }
    }

    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (type == MessageType.BagContents) { ReadBag(from, r); return; }
        if (type != MessageType.SpawnItem) return;
        bool canonical = r.ReadBool();
        byte origin = r.ReadByte();
        uint sequence = r.ReadUInt(), spawnerId = r.ReadUInt();
        int number = (int)r.ReadUInt();
        uint source = r.ReadUInt();
        ObjectMessages.ReadPose(r, out var position, out var rotation);
        bool contentsValid = PurchaseBagPayload.Read(r, out var initialContents);
        if (r.Overflow || !contentsValid || r.RemainingBits > 7 || !Active || sequence == 0 || origin >= Protocol.MaxPlayers || !Finite(position) || !byId.TryGetValue(spawnerId, out var spawner))
        { Rejected++; return; }
        if (spawner.ShoppingBag != (initialContents != null)) { Rejected++; return; }
        var birth = new Birth { Origin = origin, Sequence = sequence, Spawner = spawner, Number = number,
            SourceId = source, Position = position, Rotation = rotation, Contents = initialContents };
        if (session.IsHost)
        {
            if (canonical || from == null || !from.Established || from.Loading || origin != from.Slot) { Rejected++; return; }
            Requests++;
            Accept(birth, null);
            return;
        }
        if (!canonical || number < 1 || from != session.HostConnection) { Rejected++; return; }
        spawner.Count.Value = Mathf.Max(spawner.Count.Value, number);
        if (origin == session.LocalSlot && pending.TryGetValue(sequence, out var local))
        {
            pending.Remove(sequence);
            if (!ReferenceEquals(local.Go, null)) pendingByObject.Remove(local.Go);
            if (local.Go == null)
            {
                // The player consumed it before its ID returned: propagate the destruction once.
                session.BeginMessage(MessageType.ObjectGone).WriteUInt(Fnv.Hash32("i:" + spawner.Prefix.Value + number));
                session.Broadcast(Channel.Control);
            }
            else
            {
                RenameNative(local.Go, spawner.Prefix.Value + number);
                ReleasePrediction(local);
                Register(local.Go);
                if (initialContents != null)
                {
                    PutBag(local.Go, initialContents);
                    if (bags.TryGetValue(local.Go, out var bag)) bag.Seen = PurchaseBagPayload.Copy(initialContents);
                }
            }
        }
        else ApplySpawn(spawner, number, registry.Find(source)?.Go, ToUnity(position), ToUnity(rotation), initialContents);
        Applied++;
    }

    GameObject ApplySpawn(Spawner spawner, int number, GameObject source, Vector3 position, Quaternion rotation, List<int[]> initialContents)
    {
        var existing = registry.Find(Fnv.Hash32("i:" + spawner.Prefix.Value + number));
        if (existing != null) return existing.Go;
        if (spawner.ShoppingBag && checkoutBag == null)
        { BindCheckout(); if (checkoutBag == null) { Unsupported++; return null; } }
        int count = spawner.Count.Value;
        var previousSpawn = bagSpawn?.Value;
        var previousPoint = spawner.Point?.Value;
        var previousCheckout = checkoutBag?.Value;
        spawnPoint.position = position; spawnPoint.rotation = rotation;
        if (bagSpawn != null) bagSpawn.Value = source != null ? source : spawnPoint.gameObject;
        if (spawner.Point != null) spawner.Point.Value = source != null ? source : spawnPoint.gameObject;
        spawner.Count.Value = number - 1;
        applying = spawner; applied = null;
        try { spawner.Fsm.SendEvent(SpawnEvent); }
        finally
        {
            applying = null;
            spawner.Count.Value = Mathf.Max(count, number);
            if (bagSpawn != null) bagSpawn.Value = previousSpawn;
            if (spawner.Point != null) spawner.Point.Value = previousPoint;
            if (spawner.ShoppingBag && checkoutBag != null) checkoutBag.Value = previousCheckout;
        }
        var go = applied;
        if (go == null) { Unsupported++; return null; }
        if (spawner.ShoppingBag)
        {
            // Native BagCreator/Activate bag -> Copy contents, without replaying
            // the host checkout or touching its cart/money/personal player.
            PurchaseBagPayload.Complete(() => go.transform.SetParent(null, true), () => go.SetActive(true), () => PutBag(go, initialContents));
        }
        go.transform.position = position; go.transform.rotation = rotation;
        var body = go.GetComponent<Rigidbody>();
        if (body != null) { body.velocity = Vector3.zero; body.angularVelocity = Vector3.zero; }
        Register(go);
        if (initialContents != null && bags.TryGetValue(go, out var bag)) bag.Seen = PurchaseBagPayload.Copy(initialContents);
        return go;
    }

    sealed class CheckoutAction(SpawnSync owner) : FsmStateAction
    { public override void OnEnter() { owner.CheckoutCompleted(); Finish(); } }
    void BindCheckout()
    {
        if (checkoutHook != null) return;
        if (checkoutFsm == null)
            foreach (var spawner in byId.Values)
            {
                if (!spawner.ShoppingBag) continue;
                string create = SpawnState(spawner.Fsm); var state = create == null ? null : spawner.Fsm.GetState(create);
                if (state == null) continue;
                foreach (var action in state.Actions)
                    if (action is SetFsmGameObject set && set.fsmName.Value == "Create" && set.variableName.Value == "Bag")
                    {
                        var target = spawner.Fsm.Fsm.GetOwnerDefaultTarget(set.gameObject);
                        if (target != null) checkoutFsm = target.GetPlayMaker("Create");
                    }
            }
        if (checkoutFsm == null) return;
        checkoutBag = checkoutFsm.FsmVariables.FindFsmGameObject("Bag");
        if (!checkoutFsm.Fsm.Started) return;
        checkoutCopy = checkoutFsm.GetState("Copy contents");
        if (checkoutBag == null || checkoutCopy == null) return;
        var actions = new List<FsmStateAction>(checkoutCopy.Actions);
        checkoutHook = new CheckoutAction(this) { Enabled = true }; checkoutHook.Init(checkoutCopy);
        actions.Add(checkoutHook); checkoutCopy.Actions = actions.ToArray();
    }
    void RestoreCheckoutHook()
    {
        if (checkoutFsm != null && checkoutCopy != null && checkoutHook != null)
        {
            var actions = new List<FsmStateAction>(checkoutCopy.Actions); actions.Remove(checkoutHook); checkoutCopy.Actions = actions.ToArray();
            checkoutCopy.ActiveActions.Remove(checkoutHook);
        }
        checkoutFsm = null; checkoutBag = null; checkoutCopy = null; checkoutHook = null;
    }
    void CheckoutCompleted()
    {
        if (!Active || checkoutBag == null || checkoutBag.Value == null || !pendingByObject.TryGetValue(checkoutBag.Value, out var birth)) return;
        var values = CaptureBag(birth.Go);
        if (!PurchaseBagPayload.Valid(values)) { Rejected++; return; }
        birth.Request.Contents = PurchaseBagPayload.Copy(values); birth.CheckoutComplete = true;
        TrySend(birth);
    }
    // Called by the host native-save gate. Never silently save an unfinished
    // purchase whose native creator or ID/ES2 tag initialization has not settled.
    public bool PrepareNativePurchaseSave()
    {
        if (!Active) return false;
        if (pending.Count != 0) return false;
        foreach (var go in bagList)
        {
            if (go == null) continue;
            var use = go.GetPlayMaker("Use");
            if (use == null || !use.Fsm.Started || string.IsNullOrEmpty(use.FsmVariables.FindFsmString("ID")?.Value)) return false;
            if (bags[go].Pending.Count != 0) return false;
            ObserveBag(go, bags[go]);
        }
        return true;
    }
    static bool Finite(Vec3 v) => !float.IsNaN(v.X) && !float.IsNaN(v.Y) && !float.IsNaN(v.Z) &&
        !float.IsInfinity(v.X) && !float.IsInfinity(v.Y) && !float.IsInfinity(v.Z) &&
        Math.Abs(v.X) <= 100000 && Math.Abs(v.Y) <= 100000 && Math.Abs(v.Z) <= 100000;

    static List<int[]> CaptureBag(GameObject go)
    {
        var lists = go.GetComponents<PlayMakerArrayListProxy>();
        if (lists.Length > MaxLists) return null;
        var values = new List<int[]>();
        foreach (var list in lists)
        {
            var items = list._arrayList;
            int count = items?.Count ?? 0;
            if (count > MaxListItems) return null;
            var data = new int[count];
            for (int i = 0; i < count; i++)
            {
                if (!(items[i] is int value) || value < 0 || value > MaxQuantity) return null;
                data[i] = value;
            }
            values.Add(data);
        }
        return values;
    }

    static List<int[]> Difference(List<int[]> newer, List<int[]> older)
    {
        if (newer == null || older == null || newer.Count != older.Count) return null;
        var delta = new List<int[]>();
        bool changed = false;
        for (int l = 0; l < newer.Count; l++)
        {
            var data = new int[Mathf.Max(newer[l].Length, older[l].Length)];
            for (int i = 0; i < data.Length; i++) { data[i] = (i < newer[l].Length ? newer[l][i] : 0) - (i < older[l].Length ? older[l][i] : 0); changed |= data[i] != 0; }
            delta.Add(data);
        }
        return changed ? delta : null;
    }

    static bool AddDelta(List<int[]> target, List<int[]> delta)
    {
        if (target.Count != delta.Count) return false;
        for (int l = 0; l < target.Count; l++)
            if (target[l].Length < delta[l].Length) { var expanded = target[l]; Array.Resize(ref expanded, delta[l].Length); target[l] = expanded; }
        for (int l = 0; l < target.Count; l++)
            for (int i = 0; i < delta[l].Length; i++)
                target[l][i] = Mathf.Clamp(target[l][i] + delta[l][i], 0, MaxQuantity);
        return true;
    }

    static void PutBag(GameObject go, List<int[]> values)
    {
        var lists = go.GetComponents<PlayMakerArrayListProxy>();
        for (int l = 0; l < lists.Length && l < values.Count; l++)
        {
            var target = lists[l]._arrayList ??= new ArrayList();
            target.Clear();
            foreach (var value in values[l]) target.Add(value);
        }
    }

    void ObserveBag(GameObject go, Bag bag)
    {
        var current = CaptureBag(go);
        var delta = Difference(current, bag.Seen);
        if (delta == null) return;
        if (session.IsHost)
        {
            bag.Seen = current;
            SendBag(go, true, session.LocalSlot, 0, current);
            return;
        }
        if (bag.Pending.Count >= MaxPending || bagSequence == uint.MaxValue) { Rejected++; return; }
        var request = new BagDelta { Sequence = ++bagSequence, Values = delta };
        bag.Pending.Add(request);
        bag.Seen = current;
        SendBag(go, false, session.LocalSlot, request.Sequence, delta);
    }

    void SendBag(GameObject go, bool canonical, byte origin, uint sequence, List<int[]> values)
    {
        var obj = registry.Find(go);
        if (obj == null || values == null) { Unsupported++; return; }
        var w = session.BeginMessage(MessageType.BagContents);
        w.WriteBool(canonical); w.WriteByte(origin); w.WriteUInt(sequence); w.WriteUInt(obj.Id);
        w.WriteByte((byte)values.Count);
        foreach (var list in values)
        {
            w.WriteByte((byte)list.Length);
            foreach (var value in list) w.WriteUInt(unchecked((uint)value));
        }
        session.Broadcast(Channel.Control);
    }

    void ReadBag(Connection from, BitReader r)
    {
        bool canonical = r.ReadBool();
        byte origin = r.ReadByte();
        uint sequence = r.ReadUInt(), id = r.ReadUInt();
        int listCount = r.ReadByte();
        if (listCount > MaxLists) { Rejected++; return; }
        var values = new List<int[]>();
        for (int l = 0; l < listCount; l++)
        {
            int count = r.ReadByte();
            if (count > MaxListItems) { Rejected++; return; }
            var data = new int[count];
            for (int i = 0; i < count; i++)
            {
                data[i] = unchecked((int)r.ReadUInt());
                if (data[i] < (canonical ? 0 : -MaxQuantity) || data[i] > MaxQuantity) { Rejected++; return; }
            }
            values.Add(data);
        }
        if (r.Overflow || r.RemainingBits > 7 || !Active || origin >= Protocol.MaxPlayers || listCount == 0) { Rejected++; return; }
        if (session.IsHost ? canonical || from == null || !from.Established || from.Loading || origin != from.Slot || sequence == 0
            : !canonical || from != session.HostConnection) { Rejected++; return; }
        var go = registry.Find(id)?.Go;
        if (go == null || !bags.TryGetValue(go, out var bag)) { Unsupported++; return; }
        if (session.IsHost)
        {
            ulong token = Token(origin, sequence);
            if (acceptedBagDeltas.Contains(token)) { SendBag(go, true, origin, sequence, CaptureBag(go)); return; }
            if (acceptedBagDeltas.Count >= MaxRequests) { Rejected++; return; }
            var current = CaptureBag(go);
            if (current == null || !AddDelta(current, values)) { Unsupported++; return; }
            PutBag(go, current);
            bag.Seen = current;
            acceptedBagDeltas.Add(token);
            SendBag(go, true, origin, sequence, current);
        }
        else
        {
            // Capture a native change that occurred since the last polling pass before replacing
            // the predicted state. Echoes acknowledge only this origin's already-accepted deltas.
            ObserveBag(go, bag);
            if (origin == session.LocalSlot) bag.Pending.RemoveAll(p => p.Sequence <= sequence);
            foreach (var prediction in bag.Pending)
                if (!AddDelta(values, prediction.Values)) { Unsupported++; return; }
            PutBag(go, values);
            bag.Seen = values;
        }
    }


    static string Path(Transform t)
    {
        string path = t.name;
        for (var parent = t.parent; parent != null; parent = parent.parent) path = parent.name + "/" + path;
        return path;
    }
    static Vec3 ToNet(Vector3 v) => new(v.x, v.y, v.z);
    static Quat ToNet(Quaternion q) => new(q.x, q.y, q.z, q.w);
    static Vector3 ToUnity(Vec3 v) => new(v.X, v.Y, v.Z);
    static Quaternion ToUnity(Quat q) => new(q.X, q.Y, q.Z, q.W);
}

// Bounded initial purchase recipe, shared by the real SpawnItem writer/reader.
// This is physical bag inventory only; it never replays personal economy effects.
static class PurchaseBagPayload
{
    public static bool Valid(List<int[]> values)
    {
        if (values == null || values.Count == 0 || values.Count > 4) return false;
        foreach (var row in values)
        { if (row == null || row.Length > 64) return false; foreach (int value in row) if (value < 0 || value > 4096) return false; }
        return true;
    }
    public static List<int[]> Copy(List<int[]> values)
    { if (values == null) return null; var result = new List<int[]>(); foreach (var row in values) result.Add((int[])row.Clone()); return result; }
    public static void Write(BitWriter writer, List<int[]> values)
    {
        writer.WriteBool(values != null); if (values == null) return;
        writer.WriteByte((byte)values.Count);
        foreach (var row in values) { writer.WriteByte((byte)row.Length); foreach (int value in row) writer.WriteUInt((uint)value); }
    }
    public static bool Read(BitReader reader, out List<int[]> values)
    {
        values = null; if (!reader.ReadBool()) return !reader.Overflow;
        int count = reader.ReadByte(); if (reader.Overflow || count == 0 || count > 4) return false;
        var result = new List<int[]>();
        for (int n = 0; n < count; n++)
        {
            int length = reader.ReadByte(); if (reader.Overflow || length > 64) return false;
            var row = new int[length];
            for (int i = 0; i < length; i++) { uint value = reader.ReadUInt(); if (reader.Overflow || value > 4096) return false; row[i] = (int)value; }
            result.Add(row);
        }
        values = result; return true;
    }
    public static string RemapTag(string value, string oldId, string newId)
    { return !string.IsNullOrEmpty(value) && !string.IsNullOrEmpty(oldId) && value.StartsWith(oldId, StringComparison.Ordinal) ? newId + value.Substring(oldId.Length) : value; }
    public static void Complete(Action detach, Action activate, Action copy)
    { detach(); activate(); copy(); }
}
