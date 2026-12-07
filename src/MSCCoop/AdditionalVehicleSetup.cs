using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HutongGames.PlayMaker;
using MSCLoader;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// Each extra bike is a complete, independent native hierarchy made before registry.Build.
// Its native ES2 actions never read or write the original bike's persistent keys.
sealed class AdditionalVehicleSetup(ObjectRegistry registry)
{
    readonly AdditionalMopedPersistence persistence;
    public AdditionalVehicleSetup(ObjectRegistry registry, AdditionalMopedPersistence persistence) : this(registry)
    { this.persistence = persistence ?? throw new ArgumentNullException(nameof(persistence)); }
    public string PersistenceStatus => persistence == null ? "Сеансовые копии без данных кампании" : persistence.Status;
    public bool LastSaveSucceeded => persistence != null && persistence.LastSaveSucceeded;
    // Called only after the existing object/vehicle native-save readiness barrier.
    public bool CaptureSave(string world, object sessionBinding, bool isHost)
    {
        if (persistence == null || !persistence.BeginSavePreparation(world, sessionBinding, isHost)) return false;
        AdditionalMopedRecord[] records = null;
        if (isHost && copies[0].Go != null && copies[1].Go != null)
        {
            records = new AdditionalMopedRecord[2];
            for (int i = 0; i < records.Length; i++)
            {
                var p = copies[i].Go.transform.position; var q = copies[i].Go.transform.rotation;
                records[i] = new AdditionalMopedRecord { Id = (byte)copies[i].Number, Position = new Vec3 { X = p.x, Y = p.y, Z = p.z }, Rotation = new Quat { X = q.x, Y = q.y, Z = q.z, W = q.w } };
            }
        }
        return persistence.CaptureSave(world, sessionBinding, isHost, records);
    }

    const string OriginalName = "JONNEZ ES(Clone)";
    const string ExitEvent = "SATSUMACOOP_EXTRA_MOPED_LEAVE";
    static readonly Vector3[] Offsets = { new(3.2f, 0, 0), new(-3.2f, 0, 0), new(0, 0, 3.2f), new(0, 0, -3.2f), new(4.5f, 0, 2), new(-4.5f, 0, 2) };
    sealed class CopyState(int number)
    {
        public readonly int Number = number;
        public string Name => "JONNEZ ES COOP " + Number;
        public string Key => "coop:vehicle:jonnez:" + Number;
        public GameObject Go;
        public PlayMakerFSM Driver;
        public int Fsms, Persistence, Exists, Remapped;
        public string Reason = "Не создан";
        public void Clear() { Go = null; Driver = null; Fsms = Persistence = Exists = Remapped = 0; }
        public string Status => "Мопед " + Number + ": " + (Go == null ? "нет" : "создан") + "; FSM=" + Fsms +
            "; сохранение/загрузка защищены=" + Persistence + "; Exists=" + Exists + "; ссылки=" + Remapped + "; " + Reason;
    }
    readonly CopyState[] copies = { new(2), new(3) };
    public GameObject SecondMoped => copies[0].Go;
    public GameObject ThirdMoped => copies[1].Go;
    public int ExtraMopedCount => (copies[0].Go == null ? 0 : 1) + (copies[1].Go == null ? 0 : 1);
    public string DebugStatus => "Дополнительные мопеды: " + ExtraMopedCount + "/2. " + copies[0].Status + " | " + copies[1].Status;

    sealed class NoPersistence(PlayMakerFSM fsm, bool exists) : FsmStateAction
    {
        public override void OnEnter()
        {
            // Every native Check data state has an EXISTS route to a guarded load,
            // which keeps the already copied runtime values and continues initialization.
            if (exists) fsm.SendEvent("EXISTS");
            Finish();
        }
    }

    public void OnLevelLoaded()
    {
        foreach (var item in copies)
        {
            if (item.Go != null) { item.Go.SetActive(false); UnityEngine.Object.Destroy(item.Go); }
            item.Clear(); item.Reason = "Ожидает загрузки мира";
        }
    }

    // Compatibility entry point: both independent copies must exist before registry.Build.
    public bool EnsureSecondMoped() => EnsureExtraMopeds();
    public bool EnsureExtraMopeds()
    {
        if (Application.loadedLevelName != "GAME") return false;
        if (persistence != null && !persistence.CanCreate)
        { foreach (var item in copies) Fail(item, persistence.Status); return false; }
        GameObject source = null;
        foreach (GameObject go in Resources.FindObjectsOfTypeAll(typeof(GameObject)))
            if (go != null && go.name == OriginalName && go.transform.parent == null && go.hideFlags == HideFlags.None && go.GetComponent<CarDynamics>() != null)
            { source = go; break; }
        bool valid = source != null && source.GetComponent<Rigidbody>() != null && source.GetComponent<Drivetrain>() != null &&
            source.GetComponent<CarController>() != null && source.GetComponent<Axles>() != null;
        bool complete = true;
        foreach (var item in copies)
        {
            if (item.Go != null) { registry.AddSpawned(item.Key, item.Go); continue; }
            if (!valid) { Fail(item, source == null ? "Не найден штатный JONNEZ ES." : "Профиль двигателя и колёс штатного мопеда не совпал."); complete = false; continue; }
            if (!EnsureCopy(item, source)) complete = false;
        }
        return complete;
    }

    bool EnsureCopy(CopyState item, GameObject source)
    {
        item.Clear();
        if (!TrySpawnPose((byte)item.Number, source, out var position, out var rotation, out var restored)) return Fail(item, "Рядом со штатным мопедом нет свободного места.");
        try
        {
            // Installed PlayMaker IL: Awake initializes data; first Start enters actions.
            // Stop the new hierarchy in this call, before Unity can invoke its first Start.
            item.Go = (GameObject)UnityEngine.Object.Instantiate(source);
            item.Go.SetActive(false); item.Go.name = item.Name;
            var references = new Dictionary<UnityEngine.Object, UnityEngine.Object>();
            MapHierarchy(source.transform, item.Go.transform, references);
            foreach (var pair in references)
            {
                if (pair.Key is not PlayMakerFSM original || pair.Value is not PlayMakerFSM copy) continue;
                if (ReferenceEquals(original.Fsm, copy.Fsm) || ReferenceEquals(original.FsmVariables, copy.FsmVariables))
                    throw new InvalidOperationException("Копия разделяет FSM со штатным мопедом.");
                if (copy.Fsm.Started) throw new InvalidOperationException("FSM копии запустился до установки защиты сохранения.");
                if (!copy.Fsm.Initialized) copy.Fsm.Init(copy);
                CheckDistinctActions(original, copy);
                item.Fsms++;
            }
            // Unity already remaps serialized references. Repair any native nested
            // wrapper that still points inside the original, never a global POV/player.
            foreach (var pair in references)
                if (pair.Value is Component component && component is not Transform && component is not PlayMakerFSM && IsGameComponent(component.GetType()))
                    RemapFields(item, component, references, new HashSet<object>(), 0);
            foreach (var copy in item.Go.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                foreach (var variable in copy.FsmVariables.GameObjectVariables)
                    if (variable != null && variable.Value != null && references.TryGetValue(variable.Value, out var value))
                    { variable.Value = (GameObject)value; item.Remapped++; }
                foreach (var variable in copy.FsmVariables.ObjectVariables)
                    if (variable != null && variable.Value != null && references.TryGetValue(variable.Value, out var value))
                    { variable.Value = value; item.Remapped++; }
                foreach (var state in copy.FsmStates)
                {
                    var actions = state.Actions;
                    for (int i = 0; i < actions.Length; i++)
                    {
                        var action = actions[i]; if (action == null) continue;
                        RemapFields(item, action, references, new HashSet<object>(), 0);
                        var name = action.GetType().Name;
                        if (name.StartsWith("Save", StringComparison.Ordinal) || name.StartsWith("Load", StringComparison.Ordinal))
                        { var guard = new NoPersistence(copy, false) { Enabled = action.Enabled }; guard.Init(state); actions[i] = guard; item.Persistence++; }
                        else if (name == "Exists")
                        {
                            bool route = false; foreach (var transition in state.Transitions) if (transition.FsmEvent.Name == "EXISTS") route = true;
                            if (!route) throw new InvalidOperationException("Неизвестный маршрут Exists в копии.");
                            var guard = new NoPersistence(copy, true) { Enabled = action.Enabled }; guard.Init(state); actions[i] = guard; item.Exists++;
                        }
                    }
                    state.Actions = actions;
                }
                if (copy.FsmName == "PlayerTrigger" && copy.gameObject.name == "DriveTrigger") item.Driver = copy;
            }
            if (item.Fsms < 47 || item.Persistence != 8 || item.Exists != 3 || item.Driver == null ||
                item.Driver.GetState("Player in car") == null || item.Driver.GetState("Create player") == null)
                throw new InvalidOperationException("Нативный профиль копии не совпал: FSM=" + item.Fsms + ", Save/Load=" + item.Persistence + ", Exists=" + item.Exists);
            item.Driver.AddSharedGlobalTransition(ExitEvent, "Create player");
            item.Go.transform.position = position; item.Go.transform.rotation = rotation;
            foreach (var body in item.Go.GetComponentsInChildren<Rigidbody>(true)) { body.velocity = Vector3.zero; body.angularVelocity = Vector3.zero; }
            registry.AddSpawned(item.Key, item.Go);
            item.Go.SetActive(true);
            item.Reason = restored ? "Восстановлено сохранённое положение; ключи штатного мопеда не изменяются" : "Копия размещена рядом со штатным мопедом; " + PersistenceStatus;
            ModConsole.Print("Кооператив: создан дополнительный штатный мопед, отдельный сетевой ID. " + item.Status);
            return true;
        }
        catch (Exception e)
        {
            if (item.Go != null) { item.Go.SetActive(false); UnityEngine.Object.Destroy(item.Go); }
            item.Go = null; item.Driver = null;
            return Fail(item, e.Message);
        }
    }

    static void CheckDistinctActions(PlayMakerFSM original, PlayMakerFSM copy)
    {
        if (!original.Fsm.Initialized) return;
        foreach (var state in copy.FsmStates)
        {
            var old = original.GetState(state.Name); if (old == null) throw new InvalidOperationException("Потеряно нативное состояние копии.");
            var a = old.Actions; var b = state.Actions;
            if (ReferenceEquals(a, b)) throw new InvalidOperationException("Копия разделяет массив действий с оригиналом.");
            for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
                if (a[i] != null && ReferenceEquals(a[i], b[i])) throw new InvalidOperationException("Копия разделяет действие с оригиналом.");
        }
    }

    static void MapHierarchy(Transform original, Transform copy, Dictionary<UnityEngine.Object, UnityEngine.Object> map)
    {
        map[original] = copy; map[original.gameObject] = copy.gameObject;
        var source = original.GetComponents<Component>(); var target = copy.GetComponents<Component>();
        var occurrences = new Dictionary<Type, int>();
        foreach (var component in source)
        {
            if (component == null) continue;
            var type = component.GetType(); occurrences.TryGetValue(type, out var at); occurrences[type] = at + 1;
            int count = 0; Component match = null;
            foreach (var candidate in target)
                if (candidate != null && candidate.GetType() == type && count++ == at) { match = candidate; break; }
            if (match == null) throw new InvalidOperationException("Не скопирован компонент мопеда: " + type.Name);
            map[component] = match;
        }
        if (original.childCount != copy.childCount) throw new InvalidOperationException("Иерархия копии мопеда изменилась.");
        for (int i = 0; i < original.childCount; i++) MapHierarchy(original.GetChild(i), copy.GetChild(i), map);
    }
    static bool IsGameComponent(Type type)
    {
        var name = type.Assembly.GetName().Name;
        return name == "Assembly-CSharp" || name == "Assembly-CSharp-firstpass" || name == "Assembly-UnityScript" || name == "Assembly-UnityScript-firstpass";
    }
    void RemapFields(CopyState item, object owner, Dictionary<UnityEngine.Object, UnityEngine.Object> map, HashSet<object> visited, int depth)
    {
        if (owner == null || depth > 12 || !visited.Add(owner)) return;
        for (var type = owner.GetType(); type != null && type != typeof(object) && type != typeof(Component) && type != typeof(Behaviour) && type != typeof(MonoBehaviour) && type != typeof(FsmStateAction); type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.IsStatic || field.IsNotSerialized || !field.IsPublic && !field.IsDefined(typeof(SerializeField), false)) continue;
                var value = field.GetValue(owner); var changed = RemapValue(item, value, map, visited, depth + 1);
                if (!ReferenceEquals(value, changed) && !field.IsInitOnly) field.SetValue(owner, changed);
            }
    }
    object RemapValue(CopyState item, object value, Dictionary<UnityEngine.Object, UnityEngine.Object> map, HashSet<object> visited, int depth)
    {
        if (value == null) return null;
        if (value is UnityEngine.Object unity) { if (map.TryGetValue(unity, out var replacement)) { item.Remapped++; return replacement; } return value; }
        if (value is FsmGameObject go)
        {
            if (!(go.UseVariable && !string.IsNullOrEmpty(go.Name)) && go.Value != null && map.TryGetValue(go.Value, out var replacement)) { go.Value = (GameObject)replacement; item.Remapped++; }
            return value;
        }
        if (value is FsmObject obj)
        {
            if (!(obj.UseVariable && !string.IsNullOrEmpty(obj.Name)) && obj.Value != null && map.TryGetValue(obj.Value, out var replacement)) { obj.Value = replacement; item.Remapped++; }
            return value;
        }
        if (value is FsmOwnerDefault target) { RemapValue(item, target.GameObject, map, visited, depth + 1); return value; }
        if (value is Array array)
        {
            var result = (Array)array.Clone();
            for (int i = 0; i < result.Length; i++) result.SetValue(RemapValue(item, result.GetValue(i), map, visited, depth + 1), i);
            return result;
        }
        var type = value.GetType();
        if (!type.IsPrimitive && !type.IsEnum && type != typeof(string) &&
            (type.Namespace == "HutongGames.PlayMaker" || type.IsSerializable && !type.IsValueType && type.Assembly.GetName().Name.StartsWith("Assembly-", StringComparison.Ordinal)))
            RemapFields(item, value, map, visited, depth);
        return value;
    }

    bool TrySpawnPose(byte id, GameObject source, out Vector3 position, out Quaternion rotation, out bool restored)
    {
        restored = false;
        if (persistence != null && !persistence.CanCreate)
        { position = Vector3.zero; rotation = Quaternion.identity; return false; }
        if (persistence != null && persistence.TrySavedPose(id, out var saved))
        {
            position = new Vector3(saved.Position.X, saved.Position.Y, saved.Position.Z);
            rotation = new Quaternion(saved.Rotation.X, saved.Rotation.Y, saved.Rotation.Z, saved.Rotation.W);
            restored = true; return true;
        }
        return TryPlacement(source, out position, out rotation);
    }

    bool TryPlacement(GameObject source, out Vector3 position, out Quaternion rotation)
    {
        position = Vector3.zero; rotation = Quaternion.Euler(0, source.transform.eulerAngles.y, 0);
        if (!Ground(source.transform.position, source.transform, out var originalGround)) return false;
        var offset = Mathf.Clamp(source.transform.position.y - originalGround.y, -.5f, 1.2f);
        foreach (var local in Offsets)
        {
            var candidate = source.transform.position + rotation * local;
            if (!Ground(candidate, source.transform, out var floor)) continue;
            bool reserved = false;
            foreach (var item in copies) if (item.Go != null) { var gap = item.Go.transform.position - floor; gap.y = 0; if (gap.sqrMagnitude < 6.25f) { reserved = true; break; } }
            if (reserved) continue;
            if (!MopedSpawnClearance.IsClear(floor, rotation, source.transform)) continue;
            // Sweep a conservative bike-sized capsule down into the destination.
            // Ignore triggers explicitly; terrain bounds must not reject the entire map.
            var center = floor + Vector3.up * 2f; var forward = rotation * Vector3.forward * .55f; bool blocked = false;
            foreach (var hit in Physics.CapsuleCastAll(center - forward, center + forward, .65f, Vector3.down, 1.1f))
                if (hit.collider != null && !hit.collider.isTrigger && !hit.transform.IsChildOf(source.transform)) { blocked = true; break; }
            if (blocked) continue;
            position = floor + Vector3.up * (offset + .2f); return true;
        }
        return false;
    }
    static bool Ground(Vector3 at, Transform ignored, out Vector3 point)
    {
        point = Vector3.zero; float closest = float.PositiveInfinity; bool found = false;
        // Nearby roof/awning hits are above the original bike's ground band.
        // Keep looking through the ray hits for the actual adjacent ground.
        foreach (var hit in Physics.RaycastAll(at + Vector3.up * 8, Vector3.down, 30))
        {
            if (hit.collider == null || hit.collider.isTrigger || hit.rigidbody != null || hit.transform.IsChildOf(ignored) || hit.normal.y < .65f || hit.point.y > at.y + 1f || hit.distance >= closest) continue;
            closest = hit.distance; point = hit.point; found = true;
        }
        return found;
    }
    bool Fail(CopyState item, string text) { item.Reason = text; ModConsole.Warning("Кооператив: мопед " + item.Number + " не создан: " + text); return false; }
    public void Detach()
    {
        persistence?.Detach();
        foreach (var item in copies)
        {
            if (item.Go == null) continue;
            var globals = PlayMakerGlobals.Instance;
            var pov = globals == null ? null : globals.Variables.FindFsmGameObject("POV")?.Value;
            if (pov != null && pov.transform.IsChildOf(item.Go.transform))
            {
                if (item.Driver != null && item.Driver.Fsm.Started) item.Driver.SendEvent(ExitEvent);
                pov = globals.Variables.FindFsmGameObject("POV")?.Value;
                if (pov != null && pov.transform.IsChildOf(item.Go.transform))
                { item.Reason = "Копия сохранена до выгрузки сцены: водитель ещё внутри"; continue; }
            }
            item.Go.SetActive(false); UnityEngine.Object.Destroy(item.Go); item.Clear(); item.Reason = "Сеанс завершён";
        }
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus);
        foreach (var item in copies)
        {
            if (item.Go == null) { writer.WriteLine("MOPED" + item.Number + "\tmissing=true\treason=" + item.Reason); continue; }
            var obj = registry.Find(item.Go);
            writer.WriteLine("MOPED" + item.Number + "\tid=" + (obj == null ? 0 : obj.Id) + "\tkey=" + item.Key + "\tposition=" + item.Go.transform.position +
                "\tactive=" + item.Go.activeInHierarchy + "\tkinematic=" + (item.Go.GetComponent<Rigidbody>() != null && item.Go.GetComponent<Rigidbody>().isKinematic) +
                "\tvehicle=" + (obj != null && obj.IsVehicle) + "\tdriver=" + (item.Driver == null ? "—" : item.Driver.ActiveStateName));
        }
    }
}
