using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Scene-local construction only, before ObjectRegistry.Build. Extra physical
// helmets keep native mesh/collider/body and Use. Their fixed blue/red palette
// keeps the native Paint variable API but guards every action before Start:
// its external db_Helmet otherwise points at the white DB. No native DB writes.
sealed class NativeHelmetSetup
{
    const float PlacementRadius = .22f;
    readonly ObjectRegistry registry;
    readonly GameObject[] items = new GameObject[HelmetCatalogue.Count];
    readonly PlayMakerFSM[] uses = new PlayMakerFSM[HelmetCatalogue.Count];
    readonly Material[] colors = new Material[2];
    bool cleanupQueued;
    public NativeHelmetBinding Binding { get; private set; }
    public PlayMakerFSM Logic { get; private set; }
    public FsmBool LocalWorn { get; private set; }
    public bool Ready { get; private set; }
    public bool DefaultPositionsReady { get; private set; }
    public string Failure { get; private set; } = "Не подготовлено";
    public GameObject Item(HelmetId id) => HelmetCatalogue.ValidId(id) ? items[(int)id - 1] : null;
    public PlayMakerFSM Use(HelmetId id) => HelmetCatalogue.ValidId(id) ? uses[(int)id - 1] : null;
    public NativeHelmetSetup(ObjectRegistry registry) { this.registry = registry; }
    public void DisableForLoad(string reason) { DefaultPositionsReady = false; Failure = reason; }

    public bool Prepare(bool requireSafeDefaults = true)
    {
        if (cleanupQueued) return false;
        if (Ready) return true;
        if (Application.loadedLevelName != "GAME") return false;
        try
        {
            GameObject original = null; Transform garageTable = null, uncle = null;
            foreach (Transform t in Resources.FindObjectsOfTypeAll(typeof(Transform)))
            {
                if (t == null || t.gameObject.hideFlags != HideFlags.None) continue;
                string path = PathOf(t);
                if (path == "ITEMS/helmet(itemx)") original = t.gameObject;
                else if (path == NativeHelmetBinding.LogicPath) Logic = t.GetComponent<PlayMakerFSM>();
                else if (path == "YARD/Building/Garage/garage_table") garageTable = t;
                else if (path == "YARD/UNCLE") uncle = t;
            }
            if (original == null || Logic == null || garageTable == null || uncle == null)
                return Fail("Не найдены штатные шлем/Logic/гараж/дядя");
            var originalUse = original.GetPlayMaker("Use");
            if (!UseProfile(originalUse, Logic) || !PhysicalProfile(original)) return Fail("Не совпал штатный физический/Use профиль");
            if (!PlacementSphereCovers(original)) return Fail("Размер или масштаб штатного шлема не подходит для проверки места");
            LocalWorn = PlayMakerGlobals.Instance.Variables.FindFsmBool("PlayerHelmet");
            if (LocalWorn == null) return Fail("Не найдено штатное локальное состояние PlayerHelmet");
            bool nativeIdle = !LocalWorn.Value && Logic.ActiveStateName == "Wait";
            // These are serialized native landmark positions. Reject another scene
            // layout instead of silently putting a helmet in an unrelated building.
            if ((uncle.position - new Vector3(31.6399994f, 0, -39.9799995f)).sqrMagnitude > .01f)
                return Fail("Изменился исходный ориентир дома дяди");
            var blue = original.transform.position; var red = blue;
            string blueReason = "проверка не требуется", redReason = blueReason;
            bool blueReady = true, redReady = true;
            if (nativeIdle && requireSafeDefaults)
            {
                // This cache exists for this synchronous Prepare only. A later
                // load cannot reuse geometry or transforms from this scene.
                var probe = new PlacementProbe();
                blueReady = TryBluePosition(garageTable, probe, out blue, out blueReason);
                redReady = TryRedPosition(probe, out red, out redReason);
            }
            DefaultPositionsReady = nativeIdle && (!requireSafeDefaults || blueReady && redReady);
            // Placement is affected by local loose objects, unlike the native
            // profile. Keep the same three registered IDs on every peer even
            // when the host cannot safely activate the extras this load.
            if (!DefaultPositionsReady) { blue = red = original.transform.position; }
            items[0] = original; uses[0] = originalUse;
            Create(1, blue, new Color(.08f, .22f, .75f, 1));
            Create(2, red, new Color(.75f, .055f, .035f, 1));
            string reason;
            if (!NativeHelmetBinding.TryBind(Logic, items, LocalWorn, out var binding, out reason)) return Fail(reason);
            Binding = binding;
            for (byte id = 2; id <= HelmetCatalogue.Count; id++) registry.AddSpawned(HelmetCatalogue.Key((HelmetId)id), items[id - 1]);
            Ready = true; Failure = DefaultPositionsReady ? "" : nativeIdle ?
                "Синий шлем: " + blueReason + "; красный шлем: " + redReason + "; общие шлемы отключены на эту загрузку" :
                "Штатный шлем ещё надет или идёт его анимация; общие шлемы отключены у хоста на эту загрузку";
            if (!DefaultPositionsReady) ModConsole.Warning("Кооператив: " + Failure);
            return true;
        }
        catch (Exception e) { return Fail(e.Message); }
    }
    void Create(int index, Vector3 position, Color color)
    {
        // Unity has no inactive-clone overload here. Clone the temporarily
        // inactive native source so a copied Paint/Use cannot receive OnEnable
        // before its guards. Restore the original within this same call.
        GameObject copy; bool originalActive = items[0].activeSelf;
        try { items[0].SetActive(false); copy = (GameObject)UnityEngine.Object.Instantiate(items[0]); }
        finally { items[0].SetActive(originalActive); }
        items[index] = copy; copy.SetActive(false);
        copy.name = index == 1 ? "helmet coop blue(itemx)" : "helmet coop red(itemx)";
        copy.transform.SetParent(items[0].transform.parent, false);
        var use = copy.GetPlayMaker("Use"); var paint = copy.GetPlayMaker("Paint");
        if (use == null || paint == null || ReferenceEquals(use.Fsm, uses[0].Fsm) || ReferenceEquals(use.FsmVariables, uses[0].FsmVariables) || use.Fsm.Started || paint.Fsm.Started)
            throw new InvalidOperationException("Копия шлема запущена до защиты или разделяет FSM");
        if (!use.Fsm.Initialized) use.Fsm.Init(use);
        if (!UseProfile(use, Logic)) throw new InvalidOperationException("Не совпал профиль Use копии шлема");
        foreach (var state in use.FsmStates)
        {
            var source = uses[0].GetState(state.Name);
            if (source == null || ReferenceEquals(source.Actions, state.Actions)) throw new InvalidOperationException("Общий массив действий шлема");
            for (int i = 0; i < state.Actions.Length; i++)
                if (i >= source.Actions.Length || ReferenceEquals(source.Actions[i], state.Actions[i])) throw new InvalidOperationException("Общее действие шлема");
        }
        // There are no variables or internal item references in this native Use.
        // Its only external receiver must be this process's LOCAL native Logic.
        ((SendEventByName)use.GetState("State 3").Actions[0]).eventTarget.gameObject.GameObject.Value = Logic.gameObject;
        GuardFixedPaint(paint, copy);
        var shell = copy.transform.Find("helmet_shell").GetComponent<MeshRenderer>();
        colors[index - 1] = new Material(shell.sharedMaterial); colors[index - 1].color = color;
        shell.sharedMaterial = colors[index - 1];
        copy.transform.position = position; copy.transform.rotation = items[0].transform.rotation;
        var body = copy.GetComponent<Rigidbody>(); body.velocity = body.angularVelocity = Vector3.zero;
        uses[index] = use;
        // Caller installs the wear interceptor before activating the copies.
    }
    sealed class FixedPaintAction : FsmStateAction { public override void OnEnter() { Finish(); } }
    static void GuardFixedPaint(PlayMakerFSM paint, GameObject copy)
    {
        if (!paint.Fsm.Initialized) paint.Fsm.Init(paint);
        if (paint.FsmStates.Length != 6 || paint.FsmVariables.FindFsmGameObject("db_Helmet") == null ||
            paint.FsmVariables.FindFsmGameObject("ThisPart") == null || paint.FsmVariables.FindFsmObject("MeshRenderer") == null ||
            paint.FsmVariables.FindFsmColor("Color") == null || paint.FsmVariables.FindFsmInt("PaintType") == null)
            throw new InvalidOperationException("Не совпал Paint API дополнительного шлема");
        foreach (var spec in new[]{"Set color:SetProperty,Wait", "Paint type:IntCompare,IntCompare,IntCompare,IntCompare", "Regular:SetMaterial", "Matte:SetMaterial", "State 2:SetFsmColor,SetFsmInt", "State 1:"})
        {
            var pair = spec.Split(':'); var state = paint.GetState(pair[0]);
            var names = pair[1].Length == 0 ? new string[0] : pair[1].Split(',');
            if (state == null || state.Actions.Length != names.Length) throw new InvalidOperationException("Не совпало состояние Paint копии");
            var guarded = new FsmStateAction[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                if (state.Actions[i] == null || state.Actions[i].GetType().Name != names[i]) throw new InvalidOperationException("Не совпало действие Paint копии");
                var action = new FixedPaintAction { Enabled = state.Actions[i].Enabled }; action.Init(state); guarded[i] = action;
            }
            state.Actions = guarded;
        }
        paint.FsmVariables.FindFsmGameObject("db_Helmet").Value = null;
        paint.FsmVariables.FindFsmGameObject("ThisPart").Value = copy.transform.Find("helmet_shell").gameObject;
        paint.FsmVariables.FindFsmObject("MeshRenderer").Value = copy.transform.Find("helmet_shell").GetComponent<MeshRenderer>();
    }
    public void ActivateCopies() { if (Ready && DefaultPositionsReady) for (int i = 1; i < items.Length; i++) if (items[i] != null) items[i].SetActive(true); }
    bool Fail(string reason)
    {
        Failure = reason; Cleanup(); Failure = reason;
        ModConsole.Warning("Кооператив: дополнительные шлемы отключены: " + reason); return false;
    }
    public void Cleanup()
    {
        if (cleanupQueued) { if (Logic == null || Application.loadedLevelName != "GAME") CleanupNow(); return; }
        if (Ready && Binding != null && Binding.Selected > HelmetId.White && !Binding.Ready && Logic != null &&
            Logic.gameObject.activeInHierarchy && Application.loadedLevelName == "GAME")
        {
            // A selected extra must survive its native removal animation even
            // if the session/runner ends. Do not leave Logic.Helmet dangling.
            cleanupQueued = true; Binding.TryStartRemove();
            var pending = Logic.gameObject.AddComponent<DeferredCleanup>(); pending.Owner = this;
            return;
        }
        CleanupNow();
    }
    sealed class DeferredCleanup : MonoBehaviour
    {
        public NativeHelmetSetup Owner;
        PlayMakerFSM resettingUse; FsmTransition[] originalGlobals;
        void Update()
        {
            if (Owner == null || Owner.Logic == null) { Owner?.CleanupNow(); UnityEngine.Object.Destroy(this); return; }
            if (resettingUse != null)
            {
                if (resettingUse.ActiveStateName != "Wait player") return;
                resettingUse.Fsm.GlobalTransitions = originalGlobals;
                Owner.CleanupNow(); UnityEngine.Object.Destroy(this); return;
            }
            Owner.Binding.TryStartRemove();
            if (!Owner.Binding.Ready) return;
            Owner.Binding.TryRestoreDefault();
            var originalUse = Owner.uses[0];
            if (originalUse != null && originalUse.Fsm.Started && originalUse.ActiveStateName == "State 3")
            {
                resettingUse = originalUse; originalGlobals = originalUse.Fsm.GlobalTransitions;
                originalUse.AddSharedGlobalTransition("SATSUMACOOP_HELMET_CLEANUP_WAIT", "Wait player");
                originalUse.SendEvent("SATSUMACOOP_HELMET_CLEANUP_WAIT"); return;
            }
            Owner.CleanupNow(); UnityEngine.Object.Destroy(this);
        }
    }
    void CleanupNow()
    {
        cleanupQueued = false;
        Binding?.TryRestoreDefault();
        Binding?.DetachNativeGate();
        for (int i = 1; i < items.Length; i++)
        {
            if (items[i] != null) { items[i].SetActive(false); UnityEngine.Object.Destroy(items[i]); }
            items[i] = null;
        }
        foreach (var material in colors) if (material != null) UnityEngine.Object.Destroy(material);
        Array.Clear(colors, 0, colors.Length); Array.Clear(items, 0, items.Length); Array.Clear(uses, 0, uses.Length);
        Binding = null; Logic = null; LocalWorn = null; Ready = DefaultPositionsReady = false;
    }
    static bool PhysicalProfile(GameObject item) => item.GetComponent<Rigidbody>() != null && item.GetComponent<MeshCollider>() != null &&
        item.transform.Find("helmet_shell")?.GetComponent<MeshFilter>()?.sharedMesh != null &&
        item.transform.Find("helmet_lining")?.GetComponent<MeshFilter>()?.sharedMesh != null &&
        item.transform.Find("VisorPivot/helmet_visor")?.GetComponent<MeshFilter>()?.sharedMesh != null;
    static bool UseProfile(PlayMakerFSM use, PlayMakerFSM logic)
    {
        if (use == null || !use.Fsm.Initialized || use.FsmVariables.GameObjectVariables.Length != 0 || use.FsmStates.Length != 5) return false;
        foreach (var pair in new[]{"Wait player:2", "Wait button:3", "State 1:1", "State 2:1", "State 3:1"})
        {
            var fields = pair.Split(':'); var state = use.GetState(fields[0]);
            if (state == null || state.Actions.Length != int.Parse(fields[1])) return false;
        }
        var entry = use.GetState("State 3").Actions[0] as SendEventByName;
        return entry != null && entry.Enabled && !entry.everyFrame && entry.sendEvent != null && !entry.sendEvent.UseVariable && entry.sendEvent.Value == "EQUIP" &&
            entry.eventTarget != null && entry.eventTarget.gameObject?.GameObject?.Value == logic.gameObject && entry.eventTarget.fsmName?.Value == "Logic";
    }
    static bool TryBluePosition(Transform table, PlacementProbe probe, out Vector3 position, out string reason)
    {
        position = Vector3.zero; reason = "не найдена статическая опора гаражного стола";
        var colliders = table.GetComponentsInChildren<Collider>(true);
        foreach (var collider in colliders)
        {
            if (collider == null || collider.isTrigger || collider.attachedRigidbody != null || collider.bounds.size.x < .5f) continue;
            var box = collider.bounds; var candidate = new Vector3(box.center.x, box.max.y + .28f, box.center.z);
            if (Clear(candidate, probe, out reason)) { position = candidate; reason = "место найдено"; return true; }
        }
        return false;
    }
    static bool TryRedPosition(PlacementProbe probe, out Vector3 position, out string reason)
    {
        // Native holiday-present initial world center is (26.865,.308,-36.289).
        // Keep the original probe first, then a finite set within 1.2 m of that
        // landmark. Its saved movable pose is not an anchor. The native convex
        // garden table can obstruct the first point; it is never ignored.
        position = Vector3.zero; reason = "не найдена статическая опора рядом с подарком";
        var origins = new[] {
            new Vector3(27.4f, 3f, -36.289f), new Vector3(27.9f, 3f, -36.289f), new Vector3(25.9f, 3f, -36.289f),
            new Vector3(26.865f, 3f, -35.289f), new Vector3(26.865f, 3f, -37.289f),
            new Vector3(27.9f, 3f, -35.789f), new Vector3(27.9f, 3f, -36.789f),
            new Vector3(25.9f, 3f, -35.789f), new Vector3(25.9f, 3f, -36.789f) };
        foreach (var origin in origins)
        {
            var hits = Physics.RaycastAll(origin, Vector3.down, 5f);
            if (hits.Length > 32) { reason = "слишком много опор рядом с подарком"; return false; }
            Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            foreach (var hit in hits)
            {
                if (hit.collider == null || hit.collider.isTrigger || hit.rigidbody != null ||
                    !Finite(hit.distance) || hit.distance < 0 || hit.distance > 5 ||
                    !Finite(hit.point.x) || !Finite(hit.point.y) || !Finite(hit.point.z) ||
                    Mathf.Abs(hit.point.x - origin.x) > .01f || Mathf.Abs(hit.point.z - origin.z) > .01f || hit.point.y < -2 || hit.point.y > 3 ||
                    !Finite(hit.normal.x) || !Finite(hit.normal.y) || !Finite(hit.normal.z) || hit.normal.y < .65f) continue;
                var candidate = hit.point + Vector3.up * .28f;
                if (Clear(candidate, probe, out reason)) { position = candidate; reason = "место найдено"; return true; }
                // Never try a lower surface under a blocked top support.
                break;
            }
        }
        return false;
    }
    static bool Clear(Vector3 point, PlacementProbe probe, out string reason)
    {
        reason = "";
        var overlaps = Physics.OverlapSphere(point, PlacementRadius);
        if (overlaps.Length > 64) { reason = "слишком много препятствий для проверки"; return false; }
        foreach (var collider in overlaps)
        {
            if (collider == null || collider.isTrigger) continue;
            // No collider is ignored, including the selected support. Primitive,
            // moving, convex and unreadable obstacles retain the old guard.
            var mesh = collider as MeshCollider;
            if (mesh == null) { reason = "место занято: " + collider.name; return false; }
            if (!probe.ClearMesh(mesh, point, out reason)) return false;
        }
        return true;
    }
    static bool SupportedScale(Transform transform)
    {
        for (var current = transform; current != null; current = current.parent)
        {
            var scale = current.localScale;
            if (!Finite(scale.x) || !Finite(scale.y) || !Finite(scale.z) || scale.x <= 0 || scale.y <= 0 || scale.z <= 0 ||
                Mathf.Abs(scale.x - scale.y) > .0001f || Mathf.Abs(scale.x - scale.z) > .0001f) return false;
        }
        return true;
    }
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    static bool PlacementSphereCovers(GameObject original)
    {
        var collider = original.GetComponent<MeshCollider>(); var mesh = collider.sharedMesh;
        if (mesh == null || !mesh.isReadable || mesh.vertexCount < 3 || mesh.vertexCount > 256 || !SupportedScale(original.transform)) return false;
        var matrix = original.transform.localToWorldMatrix;
        var points = mesh.vertices;
        if (points.Length != mesh.vertexCount) return false;
        foreach (var vertex in points)
        {
            var offset = matrix.MultiplyVector(vertex);
            if (!Finite(offset.x) || !Finite(offset.y) || !Finite(offset.z) || offset.sqrMagnitude > (PlacementRadius - .005f) * (PlacementRadius - .005f)) return false;
        }
        return true;
    }
    sealed class PlacementProbe
    {
        sealed class Cached
        { public Mesh Mesh; public Matrix4x4 Matrix; public HelmetPlacementPlan Plan; public string Failure; public int IndexCount; }
        const int MaxMeshes = 8, MaxTotalVertices = 131072, MaxTotalIndices = 786432;
        const long MaxTriangleWork = 4 * 1024 * 1024;
        readonly Dictionary<MeshCollider, Cached> cache = new();
        int vertices, indices; long triangleWork;
        public bool ClearMesh(MeshCollider collider, Vector3 position, out string reason)
        {
            reason = "";
            if (collider.attachedRigidbody != null || collider.convex || !SupportedScale(collider.transform))
            { reason = "неподдерживаемое препятствие: " + collider.name; return false; }
            var mesh = collider.sharedMesh; var matrix = collider.transform.localToWorldMatrix;
            if (!cache.TryGetValue(collider, out var saved))
            {
                if (cache.Count >= MaxMeshes) { reason = "превышен предел сеток проверки"; return false; }
                saved = new Cached { Mesh = mesh, Matrix = matrix }; cache.Add(collider, saved);
                try
                {
                    if (mesh == null || !mesh.isReadable || mesh.vertexCount < 3 || mesh.vertexCount > HelmetPlacementPlan.MaxVertices ||
                        mesh.vertexCount > MaxTotalVertices - vertices || mesh.subMeshCount < 1 || mesh.subMeshCount > 8)
                        saved.Failure = "сетка недоступна или превышает предел проверки";
                    else
                    {
                        // Vertex count is bounded before either native array is
                        // read. Unity 5 has no index-count API; this local scene
                        // array is bounded immediately after that one read.
                        vertices += mesh.vertexCount;
                        var points = mesh.vertices; var triangles = mesh.triangles;
                        if (points.Length != mesh.vertexCount || triangles.Length > HelmetPlacementPlan.MaxIndices || triangles.Length > MaxTotalIndices - indices)
                            saved.Failure = "неверный размер сетки препятствия";
                        else
                        {
                            indices += triangles.Length;
                            var world = new Vec3[points.Length];
                            for (int i = 0; i < world.Length; i++)
                            { var point = matrix.MultiplyPoint3x4(points[i]); world[i] = new Vec3(point.x, point.y, point.z); }
                            HelmetPlacementPlan.TryCreate(world, triangles, out saved.Plan, out saved.Failure);
                            saved.IndexCount = triangles.Length;
                        }
                    }
                }
                catch (Exception e) { saved.Failure = "геометрия не прочитана: " + e.GetType().Name; }
            }
            for (int row = 0; row < 4; row++) for (int column = 0; column < 4; column++)
                if (matrix[row, column] != saved.Matrix[row, column]) { reason = "преобразование препятствия изменилось"; return false; }
            if (mesh != saved.Mesh || saved.Plan == null) { reason = saved.Failure ?? "геометрия препятствия изменилась"; return false; }
            // One distance pass plus at most 26 escape rays per triangle.
            long work = 9L * saved.IndexCount;
            if (work > MaxTriangleWork - triangleWork) { reason = "превышен общий предел проверки геометрии"; return false; }
            triangleWork += work;
            if (!saved.Plan.ClearSphere(new Vec3(position.x, position.y, position.z), PlacementRadius, out reason))
            { reason = collider.name + ": " + reason; return false; }
            return true;
        }
    }
    static string PathOf(Transform item) { string path = item.name; while (item.parent != null) { item = item.parent; path = item.name + "/" + path; } return path; }
}
