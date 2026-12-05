using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Physical births outside native Spawner. Templates are references already loaded by the game;
// no assets are distributed. Every network identity is allocated once by the host.
sealed class DynamicItemSync(ObjectRegistry registry, FsmSync fsms, SpawnSync spawns)
{
    readonly ItemContentSync contents = new(registry);
    public static bool OwnsContentFsm(PlayMakerFSM fsm) => ItemContentSync.OwnsContentFsm(fsm);
    const int MaxBirths = 4096, MaxPending = 128, MaxName = 96;
    sealed class Template
    {
        public uint Id;
        public string Name, Signature;
        public GameObject Prefab;
    }
    sealed class Candidate
    {
        public GameObject Go;
        public Template Template;
        public uint Source;
        public int Frame;
    }
    sealed class Birth
    {
        public uint Sequence, Ordinal, Source, Consume;
        public byte Origin;
        public Template Template;
        public string Name;
        public Vec3 Position, Velocity, AngularVelocity;
        public Quat Rotation;
    }
    sealed class NestedBody
    {
        public Rigidbody Body;
        public bool Kinematic;
        public Vector3 Velocity, AngularVelocity;
    }
    sealed class Prediction
    {
        public Birth Birth;
        public GameObject Go;
        public Rigidbody Body;
        public bool Kinematic;
        public NestedBody[] Nested;
        public Collider[] Colliders;
        public bool[] Enabled;
        public double Started;
        public bool Warned;
    }
    readonly Dictionary<uint, Template> templates = new();
    readonly Dictionary<string, List<Template>> byName = new();
    readonly Dictionary<string, List<Template>> bySignature = new();
    readonly HashSet<GameObject> known = new();
    readonly HashSet<GameObject> candidates = new();
    readonly Predicate<GameObject> registeredBody = go => registry.Find(go) != null;
    readonly Predicate<GameObject> provisionalBody = go => spawns.IsProvisional(go);
    readonly List<Candidate> queued = new();
    readonly Dictionary<uint, Prediction> pending = new();
    readonly Dictionary<ulong, Birth> accepted = new();
    readonly HashSet<uint> applied = new();
    Session session;
    bool ready;
    double nextScan;
    uint sequence, ordinal;
    public int NativeCreateActions { get; private set; }
    public int NativeDestroyActions { get; private set; }
    public int CaptureHooks { get; private set; }
    public int KnownReplayBirths { get; private set; }
    public int UnknownBirths { get; private set; }
    public int Rejected { get; private set; }
    public int Accepted { get; private set; }
    public int Applied { get; private set; }
    public int UnsupportedContents { get; private set; }
    public int Prefabs => templates.Count;
    public int Pending => pending.Count;
    public bool PrepareNativeSave() => pending.Count == 0 && contents.PrepareNativeSave();
    public void CancelSavePreparation() => contents.CancelSavePreparation();
    public string DebugStatus => "Динамические: шаблонов " + Prefabs + ", Create/Destroy " + NativeCreateActions + "/" +
        NativeDestroyActions + ", перехватов " + CaptureHooks + ", принято/получено " + Accepted + "/" + Applied +
        ", ожидают " + Pending + ", неизвестных " + UnknownBirths + ", отклонено " + Rejected +
        ", содержимое требует проверки " + UnsupportedContents + ", пиво " + BeerCrates + "/" + BeerAccepted + ", отказов " + BeerRejected + ", ошибок каталога " + CatalogErrors + ", asset/deferred=" + AssetFsmsSkipped + "/" + DeferredCreatorFsms + "; " + contents.Status;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    static ulong Token(byte origin, uint request) => ((ulong)origin << 32) | request;
    static bool IsAsset(GameObject go) => go != null && go.transform.root.gameObject.activeSelf && !go.transform.root.gameObject.activeInHierarchy;
    static string PlainName(string name) => name.EndsWith("(Clone)", StringComparison.Ordinal) ? name.Substring(0, name.Length - 7) : name;


    const string BeerWaitState = "SATCOOP_BeerApproval", BeerGrantEvent = "SATCOOP_BEER_GRANT", BeerDenyEvent = "SATCOOP_BEER_DENY";
    sealed class Beer
    {
        public uint Id, Revision, Pending;
        public PlayMakerFSM Fsm;
        public FsmInt Count;
        public FsmGameObject Bottle;
        public int InitialCount, Canonical, Capacity;
        public readonly List<GameObject> Bottles = new();
        public FsmTransition Gate;
        public readonly List<GetRandomChild> Random = new();
        public readonly List<bool> RandomEnabled = new();
    }
    sealed class Consume
    {
        public byte Origin;
        public uint Sequence, Object, Revision;
        public int Count, Index;
        public bool Granted, Born;
    }
    sealed class BeerGateAction(DynamicItemSync owner, Beer beer) : FsmStateAction
    {
        public override void OnEnter() { owner.RequestBeer(beer); Finish(); }
    }
    readonly Dictionary<uint, Beer> beers = new();
    readonly Dictionary<ulong, Consume> consumes = new();
    readonly HashSet<PlayMakerFSM> beerHooked = new();
    uint consumeSequence, drinkSource, drinkRequest;
    public event Action<ulong, uint, string> DrinkStarted;
    // Native capture and canonical registration of the SAME object; never a replayed birth.
    public event Action<GameObject, uint> PhysicalAvailable;
    public int BeerRequests { get; private set; }
    public int BeerAccepted { get; private set; }
    public int BeerRejected { get; private set; }
    public int BeerCrates => beers.Count;

    void ReleaseBeer()
    {
        foreach (var beer in beers.Values)
        {
            if (beer.Fsm == null) continue;
            if (beer.Gate != null) beer.Gate.ToState = "Remove bottle";
            for (int i = 0; i < beer.Random.Count; i++)
                beer.Random[i].Enabled = beer.RandomEnabled[i];
            if (beer.Fsm.ActiveStateName == BeerWaitState) beer.Fsm.SendEvent(BeerDenyEvent);
        }
        beers.Clear(); consumes.Clear(); beerHooked.Clear();
        consumeSequence = drinkSource = drinkRequest = 0;
        BeerRequests = BeerAccepted = BeerRejected = 0;
    }

    void HookBeer(GameObject go)
    {
        if (go == null) return;
        var obj = registry.Find(go);
        if (obj == null) return;
        foreach (var fsm in go.GetComponents<PlayMakerFSM>())
        {
            if (fsm == null || fsm.FsmName != "Use" || beerHooked.Contains(fsm)) continue;
            var count = fsm.FsmVariables.FindFsmInt("DestroyedBottles");
            var bottle = fsm.FsmVariables.FindFsmGameObject("Bottle");
            var check = fsm.GetState("Check drink");
            var remove = fsm.GetState("Remove bottle");
            if (count == null || bottle == null || check == null || remove == null) continue;
            FsmTransition gate = null;
            foreach (var transition in check.Transitions)
                if (transition.EventName == "USE" && transition.ToState == "Remove bottle") gate = transition;
            if (gate == null) continue;
            var beer = new Beer { Id = obj.Id, Fsm = fsm, Count = count, Bottle = bottle,
                InitialCount = count.Value, Canonical = count.Value, Gate = gate };
            for (int i = 0; i < go.transform.childCount; i++) beer.Bottles.Add(go.transform.GetChild(i).gameObject);
            beer.Capacity = beer.Canonical + beer.Bottles.Count;
            if (beer.Capacity < 1 || beer.Capacity > 24) { UnsupportedContents++; continue; }
            foreach (var action in remove.Actions)
                if (action is GetRandomChild random)
                {
                    beer.Random.Add(random); beer.RandomEnabled.Add(random.Enabled);

                }
            if (beer.Random.Count != 1) { UnsupportedContents++; continue; }
            foreach (var random in beer.Random) random.Enabled = false;
            var waiting = new FsmState(fsm.Fsm) { Name = BeerWaitState };
            var gateAction = new BeerGateAction(this, beer) { Enabled = true };
            gateAction.Init(waiting);
            waiting.Actions = new FsmStateAction[] { gateAction };
            waiting.Transitions = new FsmTransition[0];
            var states = new List<FsmState>(fsm.Fsm.States) { waiting };
            fsm.Fsm.States = states.ToArray();
            fsm.AddSharedGlobalTransition(BeerGrantEvent, "Remove bottle");
            fsm.AddSharedGlobalTransition(BeerDenyEvent, "Wait player");
            gate.ToState = BeerWaitState;
            beers[obj.Id] = beer;
            beerHooked.Add(fsm);
        }
    }

    void RequestBeer(Beer beer)
    {
        if (!Active)
        {
            // Outside the shared session keep the game's original behavior.
            foreach (var random in beer.Random) random.Enabled = true;
            beer.Fsm.SendEvent(BeerGrantEvent);
            return;
        }
        if (beer.Pending != 0 || consumeSequence == uint.MaxValue || consumes.Count >= MaxBirths)
        { beer.Fsm.SendEvent(BeerDenyEvent); BeerRejected++; return; }
        beer.Pending = ++consumeSequence;
        BeerRequests++;
        var consume = new Consume { Origin = session.LocalSlot, Sequence = beer.Pending, Object = beer.Id };
        if (session.IsHost) AcceptBeer(consume);
        else { WriteConsume(consume, 0); session.Broadcast(Channel.Control); }
    }

    void AcceptBeer(Consume consume)
    {
        ulong token = Token(consume.Origin, consume.Sequence);
        if (consumes.TryGetValue(token, out var previous))
        { WriteConsume(previous, 1); session.Broadcast(Channel.Control); return; }
        if (!beers.TryGetValue(consume.Object, out var beer) || consumes.Count >= MaxBirths)
        { BeerRejected++; return; }
        consume.Granted = beer.Canonical < beer.Capacity;
        if (consume.Granted)
        {
            consume.Index = beer.Canonical - beer.InitialCount;
            consume.Count = ++beer.Canonical;
            consume.Revision = ++beer.Revision;
            BeerAccepted++;
        }
        else
        {
            consume.Count = beer.Canonical;
            consume.Revision = beer.Revision;
            BeerRejected++;
        }
        consumes.Add(token, consume);
        ApplyBeer(beer, consume);
        WriteConsume(consume, 1);
        session.Broadcast(Channel.Control);
    }

    void ApplyBeer(Beer beer, Consume consume)
    {
        bool local = consume.Origin == session.LocalSlot && beer.Pending == consume.Sequence;
        if (local) beer.Pending = 0;
        if (!consume.Granted)
        {
            if (local && beer.Fsm != null) beer.Fsm.SendEvent(BeerDenyEvent);
            return;
        }
        if (consume.Revision < beer.Revision) return;
        DrinkStarted?.Invoke(session.Players[consume.Origin]?.Id ?? 0, consume.Object, "DRINKBEER");
        beer.Revision = consume.Revision;
        beer.Canonical = consume.Count;
        if (local && beer.Fsm != null && consume.Index >= 0 && consume.Index < beer.Bottles.Count && beer.Bottles[consume.Index] != null)
        {
            // The original native state increments the count and destroys this one child, then
            // sends DRINKBEER to the local player. Remote copies never execute player effects.
            beer.Count.Value = consume.Count - 1;
            beer.Bottle.Value = beer.Bottles[consume.Index];
            drinkSource = consume.Object; drinkRequest = consume.Sequence;
            beer.Fsm.SendEvent(BeerGrantEvent);
        }
        else
        {
            beer.Count.Value = consume.Count;
            int removed = Mathf.Min(beer.Bottles.Count, consume.Count - beer.InitialCount);
            for (int i = 0; i < removed; i++)
                if (beer.Bottles[i] != null) UnityEngine.Object.Destroy(beer.Bottles[i]);
            if (consume.Count == beer.Capacity && beer.Fsm != null)
            {
                beer.Fsm.gameObject.name = "empty(itemx)";
                var body = beer.Fsm.GetComponent<Rigidbody>();
                if (body != null) body.mass = 1;
                // Keep the native Use FSM's own final check and save fields.
                beer.Fsm.SendEvent(BeerDenyEvent);
            }
        }
    }

    static void ApplyBeerFixture(Beer beer, int count, uint revision)
    {
        beer.Canonical = count; beer.Revision = revision; beer.Count.Value = count;
        int removed = Mathf.Min(beer.Bottles.Count, count - beer.InitialCount);
        for (int i = 0; i < removed; i++)
            if (beer.Bottles[i] != null) UnityEngine.Object.Destroy(beer.Bottles[i]);
        if (count == beer.Capacity && beer.Fsm != null) beer.Fsm.gameObject.name = "empty(itemx)";
    }

    void WriteConsume(Consume consume, byte kind)
    {
        var w = session.BeginMessage(MessageType.DynamicContents);
        w.WriteByte(kind); w.WriteByte(consume.Origin); w.WriteUInt(consume.Sequence); w.WriteUInt(consume.Object);
        w.WriteBool(consume.Granted); w.WriteUInt(consume.Revision); w.WriteUInt(unchecked((uint)consume.Count));
        w.WriteUInt(unchecked((uint)consume.Index));
    }

    void ReadConsume(Connection from, BitReader r)
    {
        byte kind = r.ReadByte(), origin = r.ReadByte();
        uint request = r.ReadUInt(), source = r.ReadUInt();
        bool granted = r.ReadBool();
        uint revision = r.ReadUInt();
        int count = unchecked((int)r.ReadUInt()), index = unchecked((int)r.ReadUInt());
        if (r.Overflow || !Active || request == 0 || origin >= Protocol.MaxPlayers || count < 0 || count > 24 ||
            !beers.TryGetValue(source, out var beer))
        { BeerRejected++; return; }
        var consume = new Consume { Origin = origin, Sequence = request, Object = source, Granted = granted,
            Revision = revision, Count = count, Index = index };
        if (session.IsHost)
        {
            if (kind != 0 || from == null || origin != from.Slot) { BeerRejected++; return; }
            AcceptBeer(consume);
        }
        else
        {
            if (kind == 2)
            {
                if (revision < beer.Revision || count < beer.InitialCount || count > beer.Capacity) return;
                ApplyBeerFixture(beer, count, revision);
                return;
            }
            if (kind != 1 || index < 0 || index >= 24) { BeerRejected++; return; }
            ulong token = Token(origin, request);
            if (consumes.ContainsKey(token)) return;
            if (consumes.Count >= MaxBirths) { BeerRejected++; return; }
            consumes[token] = consume;
            ApplyBeer(beer, consume);
        }
    }


    readonly HashSet<PlayMakerFSM> contentsCatalogued = new();
    readonly List<string> contentsUnsupported = new();
    public int CatalogErrors { get; private set; }
    public int PhysicalCreateActions { get; private set; }

    void AuditContents(GameObject go)
    {
        if (go == null) return;
        uint objectId = registry.Find(go)?.Id ?? 0;
        foreach (var fsm in go.GetComponentsInChildren<PlayMakerFSM>(true))
        {
            if (fsm == null || !contentsCatalogued.Add(fsm) || (fsm.FsmName != "Use" && fsm.FsmName != "Data")) continue;
            // ConsumableSync owns these exact native containers; do not install a second writer.
            string rootName = go.name.ToLowerInvariant();
            if (rootName.Contains("bucket") || rootName.Contains("water bucket")) continue;
            // Canonical beer state is covered by the transaction gate below.
            if (fsm.FsmVariables.FindFsmInt("DestroyedBottles") != null) continue;
            var fields = new List<string>();
            foreach (var variable in fsm.FsmVariables.FloatVariables) if (!contents.Covers(fsm, variable.Name)) fields.Add("float:" + variable.Name);
            foreach (var variable in fsm.FsmVariables.IntVariables) if (!contents.Covers(fsm, variable.Name)) fields.Add("int:" + variable.Name);
            if (fields.Count == 0) continue;
            UnsupportedContents++;
            contentsUnsupported.Add(objectId + "\t" + go.name.Replace("\t", " ") + "#" + fsm.FsmName + "\t" + string.Join(",", fields.ToArray()));
        }
    }


    sealed class Creator
    {
        public PlayMakerFSM Fsm;
        public string State;
        public CreateObject Action;
        public Template Template;
        public int Hits;
    }
    readonly List<Creator> creators = new();
    readonly List<PlayMakerFSM> deferredCreators = new();
    readonly List<string> catalogFailures = new();
    public int AssetFsmsSkipped { get; private set; }
    public int DeferredCreatorFsms => deferredCreators.Count;
    void InspectCreator(PlayMakerFSM fsm)
    {
        if (fsm == null || fsm.Fsm == null || fsm.Fsm.States == null) return;
        foreach (var state in fsm.Fsm.States)
        {
            if (state == null || state.Actions == null) continue;
            foreach (var action in state.Actions)
            {
                if (action is DestroyObject) NativeDestroyActions++;
                if (action is CreateObject create)
                {
                    NativeCreateActions++;
                    if (create.gameObject == null || create.gameObject.Value == null) continue;
                    if (AddTemplate(create.gameObject.Value) != null) PhysicalCreateActions++;
                }
            }
        }
        HookCreators(fsm);
    }
    static string ScenePath(Transform t)
    {
        if (t == null) return "";
        string path = t.name;
        while (t.parent != null) { t = t.parent; path = t.name + "/" + path; }
        return path;
    }
    static void DumpDrink(TextWriter writer)
    {
        var player = GameObject.Find("PLAYER");
        var at = player == null ? null : player.transform.Find("Pivot/AnimPivot/Camera/FPSCamera/FPSCamera/Drink");
        var drink = at == null ? null : at.gameObject.GetPlayMaker("Drink");
        if (drink == null) { writer.WriteLine("native-drink\t0\tmissing\t"); return; }
        var hand = drink.FsmVariables.FindFsmGameObject("Hand")?.Value;
        var globals = PlayMakerGlobals.Instance.Variables;
        writer.WriteLine("native-drink\t0\t" + ScenePath(at) + "\tstate=" + drink.ActiveStateName + "; enabled=" + drink.enabled +
            "; started=" + drink.Fsm.Started + "; active=" + drink.gameObject.activeInHierarchy +
            "; handActive=" + (hand != null && hand.activeInHierarchy) + "; PlayerDrinkOn=" +
            globals.FindFsmBool("PlayerDrinkOn")?.Value + "; PlayerHandLeft=" + globals.FindFsmBool("PlayerHandLeft")?.Value +
            "; SavePlayerCam=" + (globals.FindFsmGameObject("SavePlayerCam")?.Value == null ? "null" : ScenePath(globals.FindFsmGameObject("SavePlayerCam").Value.transform)));
    }

    public void Attach(Session value)
    {
        if (session != null) session.MessageReceived -= OnMessage;
        session = value;
        session.MessageReceived += OnMessage;
        contents.Attach(value);
    }
    public void Detach()
    {
        if (session != null) session.MessageReceived -= OnMessage;
        contents.Detach();
        ReleaseBeer();
        session = null; ready = false;
        foreach (var prediction in pending.Values) Release(prediction);
        pending.Clear(); queued.Clear(); candidates.Clear(); accepted.Clear(); applied.Clear();
    }
    public void OnLevelLoaded()
    {
        contents.OnLevelLoaded();
        ReleaseBeer();
        ready = false;
        templates.Clear(); byName.Clear(); bySignature.Clear(); known.Clear(); candidates.Clear(); queued.Clear();
        pending.Clear(); accepted.Clear(); applied.Clear(); sequence = ordinal = 0;
        contentsCatalogued.Clear(); contentsUnsupported.Clear(); creators.Clear(); deferredCreators.Clear(); catalogFailures.Clear();
        AssetFsmsSkipped = 0; CatalogErrors = PhysicalCreateActions = 0;
        NativeCreateActions = NativeDestroyActions = CaptureHooks = KnownReplayBirths = UnknownBirths = Rejected = Accepted = Applied = UnsupportedContents = 0;
        if (session == null || Application.loadedLevelName != "GAME") return;
    }

    void BuildCatalog()
    {
        foreach (PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
        {
            if (fsm == null || fsm.Fsm == null) continue;
            if (IsAsset(fsm.gameObject)) { AssetFsmsSkipped++; continue; }
            // Inactive scene objects have not run Awake/Start; accessing their lazy action data
            // requires an owner context that does not exist yet. Defer them until native Start.
            if (!fsm.Fsm.Started) { deferredCreators.Add(fsm); continue; }
            try { InspectCreator(fsm); }
            catch (Exception ex) { CatalogFailure(ScenePath(fsm.transform) + "#" + fsm.FsmName, ex); }
        }
        foreach (Rigidbody body in Resources.FindObjectsOfTypeAll(typeof(Rigidbody)))
        {
            if (body == null) continue;
            try
            {
                if (IsAsset(body.gameObject) && body.transform.parent == null) AddTemplate(body.gameObject);
            }
            catch (Exception ex) { CatalogFailure(ScenePath(body.transform), ex); }
        }
    }

    void CatalogFailure(string source, Exception ex)
    {
        CatalogErrors++;
        if (catalogFailures.Count < 32) catalogFailures.Add(source + "\t" + ex.GetType().Name + ": " + ex.Message + " at " + ex.StackTrace);
        if (CatalogErrors <= 8) ModConsole.Warning("Кооператив: пропущен шаблон/создатель " + source + ": " + ex.Message);
    }

    Template AddTemplate(GameObject prefab)
    {
        if (prefab == null || prefab.GetComponent<Rigidbody>() == null || prefab.GetComponent<CarDynamics>() != null) return null;
        string name = PlainName(prefab.name), signature = Signature(prefab);
        uint id = Fnv.Hash32("native-item:" + name + "|" + signature);
        if (templates.TryGetValue(id, out var existing)) return existing;
        var template = new Template { Id = id, Name = name, Signature = signature, Prefab = prefab };
        templates.Add(id, template);
        if (!byName.TryGetValue(name, out var names)) byName[name] = names = new List<Template>();
        names.Add(template);
        if (!bySignature.TryGetValue(signature, out var shapes)) bySignature[signature] = shapes = new List<Template>();
        shapes.Add(template);
        return template;
    }

    static string Signature(GameObject go)
    {
        var parts = new List<string>();
        var body = go.GetComponent<Rigidbody>();
        parts.Add(body == null ? "no-body" : body.mass.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        foreach (var mesh in go.GetComponentsInChildren<MeshFilter>(true))
            if (mesh.sharedMesh != null) parts.Add("mesh:" + mesh.sharedMesh.name);
        foreach (var mesh in go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            if (mesh.sharedMesh != null) parts.Add("skin:" + mesh.sharedMesh.name);
        foreach (var collider in go.GetComponentsInChildren<Collider>(true)) parts.Add("collider:" + collider.GetType().Name);
        foreach (var fsm in go.GetComponentsInChildren<PlayMakerFSM>(true)) parts.Add("fsm:" + fsm.FsmName);
        parts.Sort(StringComparer.Ordinal);
        return string.Join(";", parts.ToArray());
    }

    void HookCreators(PlayMakerFSM fsm)
    {
        if (fsm == null) return;
        foreach (var state in fsm.Fsm.States)
        {
            if (state == null || state.Actions == null) continue;
            var actions = state.Actions;
            // Insert from the end so each callback follows its actual CreateObject, including
            // states that create several sausages or pieces into the same result variable.
            for (int i = actions.Length - 1; i >= 0; i--)
            {
                if (!(actions[i] is CreateObject create) || !create.Enabled) continue;
                var template = create.gameObject == null ? null : AddTemplate(create.gameObject.Value);
                if (template == null) continue;
                // Native Drink intentionally has no named result. Give the action a private result
                // holder so the actual throw is captured synchronously, including throw velocity.
                if (create.storeObject == null || string.IsNullOrEmpty(create.storeObject.Name))
                    create.storeObject = new FsmGameObject { Name = "SATCOOP_PRIVATE_BIRTH", UseVariable = false };
                var capture = new Creator { Fsm = fsm, State = state.Name, Action = create, Template = template };
                creators.Add(capture);
                fsm.FsmInject(state.Name, () => { capture.Hits++; Queue(capture.Action.storeObject.Value, capture.Template, SourceOf(fsm.transform)); }, index: i + 1);
                CaptureHooks++;
            }
        }
    }

    uint SourceOf(Transform current)
    {
        for (; current != null; current = current.parent)
        {
            var obj = registry.Find(current.gameObject);
            if (obj != null) return obj.Id;
        }
        return 0;
    }

    public void Dump(TextWriter writer)
    {
        if (writer == null) return;
        writer.WriteLine("kind\tid\tname\tdetail");
        writer.WriteLine("status\t0\t" + DebugStatus.Replace("\t", " ") + "\t");
        contents.Dump(writer);
        DumpDrink(writer);
        foreach (var failure in catalogFailures) writer.WriteLine("catalog-error\t0\t" + failure.Replace("\r", " ").Replace("\n", " "));
        foreach (var creator in creators)
            if (creator.Fsm != null) writer.WriteLine("creator\t" + creator.Template.Id + "\t" + ScenePath(creator.Fsm.transform) + "#" + creator.Fsm.FsmName + "/" + creator.State + "\ttemplate=" + creator.Template.Name + "; hits=" + creator.Hits + "; result=" + (creator.Action.storeObject.Value == null ? "null" : creator.Action.storeObject.Value.name));
        var ordered = new List<Template>(templates.Values);
        ordered.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        foreach (var template in ordered)
            writer.WriteLine("template\t" + template.Id.ToString(CultureInfo.InvariantCulture) + "\t" + template.Name.Replace("\t", " ") + "\t" + template.Signature.Replace("\t", " "));
        foreach (var unsupported in contentsUnsupported) writer.WriteLine("unsupported-contents\t" + unsupported);
        foreach (var beer in beers.Values)
            writer.WriteLine("beer\t" + beer.Id + "\t" + (beer.Fsm == null ? "destroyed" : beer.Fsm.gameObject.name) + "\tcount=" + beer.Canonical + "/" + beer.Capacity + "; revision=" + beer.Revision + "; pending=" + beer.Pending);
        foreach (var candidate in queued)
            if (candidate.Go != null) writer.WriteLine("queued\t" + candidate.Source + "\t" + candidate.Go.name + "\t" + candidate.Template.Name);
        foreach (var prediction in pending.Values)
            writer.WriteLine("pending\t" + prediction.Birth.Sequence + "\t" + prediction.Birth.Name + "\t" + prediction.Birth.Template.Name);
    }

    public void OnGameReady()
    {
        // PlayMaker action parameters are still null during OnLevelWasLoaded.
        // Inspect only after native initialization and save loading have settled.
        if (session == null) return;
        BuildCatalog();
        foreach (Rigidbody body in Resources.FindObjectsOfTypeAll(typeof(Rigidbody)))
            if (body != null && !IsAsset(body.gameObject)) known.Add(body.gameObject);
        contents.OnGameReady();
        foreach (var obj in registry.Objects) if (obj.Go != null) { HookBeer(obj.Go); AuditContents(obj.Go); }
        ready = session != null;
        nextScan = 0;
    }

    void Queue(GameObject go, Template template, uint source)
    {
        if (!Active || go == null || IsAsset(go) || candidates.Contains(go)) return;
        candidates.Add(go);
        PhysicalAvailable?.Invoke(go, source);
        // A native prefab may contain several already-jointed bodies (the chopping
        // log is two halves). They belong to this birth, not additional births.
        foreach (var body in go.GetComponentsInChildren<Rigidbody>(true)) if (body != null) known.Add(body.gameObject);
        queued.Add(new Candidate { Go = go, Template = template, Source = source, Frame = Time.frameCount + 1 });
    }

    // Keep managed identity checks ahead of any Unity hierarchy lookup. The
    // catalog and birth hooks already know almost every body in a settled scene.
    internal static bool NeedsBodyInspection<T>(T body, HashSet<T> knownBodies, HashSet<T> queuedBodies,
        Predicate<T> registered, Predicate<T> provisional) where T : class =>
        body != null && !knownBodies.Contains(body) && !queuedBodies.Contains(body) &&
        !registered(body) && !provisional(body);

    public void Update()
    {
        contents.Update();
        if (!Active) return;
        for (int i = queued.Count - 1; i >= 0; i--)
        {
            var candidate = queued[i];
            if (Time.frameCount < candidate.Frame) continue;
            queued.RemoveAt(i);
            var go = candidate.Go;
            if (go == null) continue;
            known.Add(go);
            if (registry.Find(go) != null || spawns.IsProvisional(go)) { KnownReplayBirths++; continue; }
            if (go.GetComponent<Rigidbody>() == null || !go.activeInHierarchy) { UnknownBirths++; continue; }
            Submit(go, candidate.Template, candidate.Source);
        }
        foreach (var prediction in pending.Values)
        {
            Freeze(prediction);
            if (!prediction.Warned && session.Now - prediction.Started > 10)
            { prediction.Warned = true; Rejected++; ModConsole.Warning("Кооператив: ожидание ID динамического предмета превышает 10 секунд."); }
        }
        if (session.Now < nextScan) return;
        nextScan = session.Now + .5;
        for (int i = deferredCreators.Count - 1; i >= 0; i--)
        {
            var creator = deferredCreators[i];
            if (creator != null && !creator.Fsm.Started) continue;
            deferredCreators.RemoveAt(i);
            if (creator == null) continue;
            try { InspectCreator(creator); }
            catch (Exception ex) { CatalogFailure(ScenePath(creator.transform) + "#" + creator.FsmName, ex); }
        }
        foreach (Rigidbody body in Resources.FindObjectsOfTypeAll(typeof(Rigidbody)))
        {
            if (body == null) continue;
            var go = body.gameObject;
            if (!NeedsBodyInspection(go, known, candidates, registeredBody, provisionalBody) || IsAsset(go)) continue;
            known.Add(go);
            if (!go.activeInHierarchy) continue;
            Template template = null;
            if (byName.TryGetValue(PlainName(go.name), out var names) && names.Count == 1) template = names[0];
            else if (bySignature.TryGetValue(Signature(go), out var matches) && matches.Count == 1) template = matches[0];
            if (template == null)
            {
                UnknownBirths++;
                if (UnknownBirths <= 12) ModConsole.Warning("Кооператив: неизвестный новый физический предмет: " + go.name);
                continue;
            }
            Queue(go, template, 0);
        }
    }

    void Submit(GameObject go, Template template, uint source)
    {
        if (template == null || sequence == uint.MaxValue || pending.Count >= MaxPending || accepted.Count >= MaxBirths)
        { Rejected++; return; }
        var body = go.GetComponent<Rigidbody>();
        uint consumed = 0;
        if (template.Name == "BottleBeerFly" && drinkSource != 0 && drinkRequest != 0)
        { source = drinkSource; consumed = drinkRequest; drinkSource = drinkRequest = 0; }
        var birth = new Birth { Consume = consumed, Sequence = ++sequence, Origin = session.LocalSlot, Template = template, Source = source,
            Name = go.name.Length > MaxName ? go.name.Substring(0, MaxName) : go.name, Position = ToNet(go.transform.position),
            Rotation = ToNet(go.transform.rotation), Velocity = ToNet(body.velocity), AngularVelocity = ToNet(body.angularVelocity) };
        if (session.IsHost) Accept(birth, go);
        else
        {
            var colliders = go.GetComponentsInChildren<Collider>(true);
            var enabled = new bool[colliders.Length];
            for (int i = 0; i < colliders.Length; i++) enabled[i] = colliders[i].enabled;
            var prediction = new Prediction { Birth = birth, Go = go, Body = body, Kinematic = body.isKinematic,
                Colliders = colliders, Enabled = enabled, Started = session.Now };
            var nested = new List<NestedBody>();
            foreach (var child in go.GetComponentsInChildren<Rigidbody>(true))
                if (child != null && child != body) nested.Add(new NestedBody { Body = child, Kinematic = child.isKinematic,
                    Velocity = child.velocity, AngularVelocity = child.angularVelocity });
            prediction.Nested = nested.ToArray();
            pending.Add(birth.Sequence, prediction);
            Freeze(prediction);
            Write(birth, false);
            session.Broadcast(Channel.Control);
        }
    }

    static void Freeze(Prediction prediction)
    {
        if (prediction.Body != null) prediction.Body.isKinematic = true;
        if (prediction.Nested != null) foreach (var child in prediction.Nested) if (child.Body != null) child.Body.isKinematic = true;
        foreach (var collider in prediction.Colliders) if (collider != null) collider.enabled = false;
    }
    static void Release(Prediction prediction)
    {
        if (prediction.Body != null)
        {
            prediction.Body.isKinematic = prediction.Kinematic;
            prediction.Body.velocity = ToUnity(prediction.Birth.Velocity);
            prediction.Body.angularVelocity = ToUnity(prediction.Birth.AngularVelocity);
        }
        if (prediction.Nested != null) foreach (var child in prediction.Nested)
            if (child.Body != null) { child.Body.isKinematic = child.Kinematic; child.Body.velocity = child.Velocity; child.Body.angularVelocity = child.AngularVelocity; }
        for (int i = 0; i < prediction.Colliders.Length; i++)
            if (prediction.Colliders[i] != null) prediction.Colliders[i].enabled = prediction.Enabled[i];
    }

    void Accept(Birth birth, GameObject predicted)
    {
        ulong token = Token(birth.Origin, birth.Sequence);
        if (accepted.TryGetValue(token, out var previous)) { Write(previous, true); session.Broadcast(Channel.Control); return; }
        if (accepted.Count >= MaxBirths || ordinal == uint.MaxValue ||
            (birth.Template.Name == "firewood" && contents.IsWoodCarrierSource(birth.Source) && birth.Origin != session.LocalSlot))
        { Rejected++; return; }
        do { birth.Ordinal = ++ordinal; } while (registry.Has("d:" + birth.Ordinal));
        Consume consumed = null;
        if (birth.Consume != 0 && (!consumes.TryGetValue(Token(birth.Origin, birth.Consume), out consumed) ||
            !consumed.Granted || consumed.Object != birth.Source || consumed.Born || birth.Template.Name != "BottleBeerFly"))
        { Rejected++; return; }
        var go = predicted != null ? predicted : Instantiate(birth);
        if (go == null) { Rejected++; return; }
        Register(go, birth.Ordinal, birth.Source);
        accepted.Add(token, birth);
        if (consumed != null) consumed.Born = true;
        Accepted++;
        Write(birth, true);
        session.Broadcast(Channel.Control);
    }

    void Register(GameObject go, uint canonical, uint source)
    {
        var rootKey = "d:" + canonical;
        var added = registry.AddSpawned(rootKey, go);
        // Register actual nested bodies from the SAME clone, before hooking their
        // FSMs. Preserve native joints/references; never Instantiate a half-log.
        int nested = 0;
        foreach (var body in go.GetComponentsInChildren<Rigidbody>(true))
        {
            if (body == null) continue;
            known.Add(body.gameObject);
            if (body.gameObject == go || registry.Find(body.gameObject) != null) continue;
            if (++nested > 32) { UnknownBirths++; break; }
            var childAdded = registry.AddSpawned(rootKey + "/body/" + BodyPath(go.transform, body.transform), body.gameObject);
            if (childAdded != null) { if (added == null) added = childAdded; else added.AddRange(childAdded); }
        }
        PhysicalAvailable?.Invoke(go, source);
        if (added != null) foreach (var fsm in added) fsms.Hook(fsm);
        AuditContents(go);
        known.Add(go);
        HookBeer(go);
    }

    static string BodyPath(Transform root, Transform child)
    {
        var parts = new List<string>();
        for (var current = child; current != null && current != root; current = current.parent)
            parts.Add(current.name + "[" + current.GetSiblingIndex().ToString(CultureInfo.InvariantCulture) + "]");
        parts.Reverse(); return string.Join("/", parts.ToArray());
    }

    GameObject Instantiate(Birth birth)
    {
        var go = UnityEngine.Object.Instantiate(birth.Template.Prefab, ToUnity(birth.Position), ToUnity(birth.Rotation)) as GameObject;
        if (go == null) return null;
        go.name = birth.Name;
        if (birth.Template.Name == "firewood") contents.RestoreWoodBirthParent(birth.Source, go);
        var body = go.GetComponent<Rigidbody>();
        if (body != null) { body.velocity = ToUnity(birth.Velocity); body.angularVelocity = ToUnity(birth.AngularVelocity); }
        return go;
    }

    void Write(Birth birth, bool canonical)
    {
        var w = session.BeginMessage(MessageType.DynamicItem);
        w.WriteBool(canonical); w.WriteByte(birth.Origin); w.WriteUInt(birth.Sequence); w.WriteUInt(birth.Ordinal);
        w.WriteUInt(birth.Template.Id); w.WriteUInt(birth.Source); w.WriteUInt(birth.Consume); w.WriteString(birth.Name, MaxName);
        ObjectMessages.WritePose(w, birth.Position, birth.Rotation);
        WriteVector(w, birth.Velocity); WriteVector(w, birth.AngularVelocity);
    }

    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (type == MessageType.DynamicContents) { ReadConsume(from, r); return; }
        if (type != MessageType.DynamicItem) return;
        bool canonical = r.ReadBool();
        byte origin = r.ReadByte();
        uint request = r.ReadUInt(), canonicalId = r.ReadUInt(), prefab = r.ReadUInt(), source = r.ReadUInt(), consumed = r.ReadUInt();
        string name = r.ReadString(MaxName);
        ObjectMessages.ReadPose(r, out var position, out var rotation);
        Vec3 velocity = ReadVector(r), angular = ReadVector(r);
        if (r.Overflow || !Active || request == 0 || origin >= Protocol.MaxPlayers || !templates.TryGetValue(prefab, out var template) ||
            !Finite(velocity) || !Finite(angular) || !Finite(position))
        { Rejected++; return; }
        var birth = new Birth { Origin = origin, Sequence = request, Ordinal = canonicalId, Source = source, Consume = consumed, Template = template,
            Name = name, Position = position, Rotation = rotation, Velocity = velocity, AngularVelocity = angular };
        if (session.IsHost)
        {
            if (canonical || from == null || origin != from.Slot) { Rejected++; return; }
            Accept(birth, null);
        }
        else
        {
            if (!canonical || canonicalId == 0 || from != session.HostConnection) { Rejected++; return; }
            if (!applied.Add(canonicalId)) return;
            if (origin == session.LocalSlot && pending.TryGetValue(request, out var prediction))
            {
                pending.Remove(request);
                Release(prediction);
                if (prediction.Go != null) Register(prediction.Go, canonicalId, birth.Source);
                else { session.BeginMessage(MessageType.ObjectGone).WriteUInt(Fnv.Hash32("d:" + canonicalId)); session.Broadcast(Channel.Control); }
            }
            else
            {
                var go = Instantiate(birth);
                if (go == null) { Rejected++; return; }
                Register(go, canonicalId, birth.Source);
            }
            Applied++;
        }
    }

    static bool Finite(Vec3 v) => !float.IsNaN(v.X) && !float.IsNaN(v.Y) && !float.IsNaN(v.Z) &&
        !float.IsInfinity(v.X) && !float.IsInfinity(v.Y) && !float.IsInfinity(v.Z) &&
        Mathf.Abs(v.X) < 100000 && Mathf.Abs(v.Y) < 100000 && Mathf.Abs(v.Z) < 100000;
    static void WriteVector(BitWriter w, Vec3 value) { w.WriteFloat(value.X); w.WriteFloat(value.Y); w.WriteFloat(value.Z); }
    static Vec3 ReadVector(BitReader r) => new(r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
    static Vec3 ToNet(Vector3 v) => new(v.x, v.y, v.z);
    static Quat ToNet(Quaternion q) => new(q.x, q.y, q.z, q.w);
    static Vector3 ToUnity(Vec3 v) => new(v.X, v.Y, v.Z);
    static Quaternion ToUnity(Quat q) => new(q.X, q.Y, q.Z, q.W);
}
