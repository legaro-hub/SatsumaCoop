using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// Native Unity 5 has IgnoreCollision, but no pair-state getter. A read-only native
// managed-IL audit found no pair-ignore writers. This ledger therefore owns only
// its narrow vanilla false -> true pairs; other mods' pair-ignore writers are not supported.
// No collider flags, layers, joints, masses or motion are changed here.
sealed class HeldItemCollisionGuard
{
    const string HandPath = "PLAYER/Pivot/AnimPivot/Camera/FPSCamera/1Hand_Assemble/Hand";
    const int MaxPairs = 8192, MaxBindings = 24;
    const float RescanSeconds = .2f;
    sealed class Pair
    {
        public Collider A, B;
        public byte Actor;
        public int Generation;
    }
    sealed class Binding
    {
        public GameObject Held, Vehicle;
        public byte Actor;
        public int Generation;
        public float NextScan;
        public Collider[] HeldShapes, VehicleShapes;
    }
    readonly ObjectRegistry registry;
    readonly PlayerSync players;
    readonly Dictionary<ulong, Pair> pairs = new();
    readonly List<ulong> remove = new();
    readonly List<Binding> bindings = new();
    Session session;
    PlayMakerFSM pickUp;
    FsmGameObject pickedObject, pov;
    FsmBool handEmpty;
    Transform player;
    bool ready;
    int generation;
    long introduced, restored, skipped;
    public Func<bool> IsLocallyDead { get; set; }
    public int PairCount => pairs.Count;
    public string DebugStatus => "Предмет в транспорте: пар=" + pairs.Count + "; связей=" + bindings.Count +
        "; исключено=" + introduced + "; возвращено=" + restored + "; лимит=" + skipped;
    public HeldItemCollisionGuard(ObjectRegistry registry, PlayerSync players)
    {
        this.registry = registry; this.players = players;
    }
    public void Attach(Session value)
    {
        Detach(); session = value;
        if (session != null) session.PlayerLeft += OnPlayerLeft;
    }
    public void Detach()
    {
        if (session != null) session.PlayerLeft -= OnPlayerLeft;
        Clear(); session = null; ready = false; pickUp = null; pickedObject = pov = null; handEmpty = null; player = null;
    }
    public void OnLevelLoaded()
    {
        Clear(); ready = false; pickUp = null; pickedObject = pov = null; handEmpty = null; player = null;
    }
    public void OnGameReady()
    {
        OnLevelLoaded();
        var root = GameObject.Find("PLAYER"); player = root == null ? null : root.transform;
        var hand = GameObject.Find(HandPath);
        if (hand != null) foreach (var fsm in hand.GetComponents<PlayMakerFSM>())
            if (fsm.FsmName == "PickUp") { pickUp = fsm; break; }
        if (pickUp != null)
        {
            pickedObject = pickUp.FsmVariables.FindFsmGameObject("PickedObject");
            handEmpty = pickUp.FsmVariables.FindFsmBool("HandEmpty");
        }
        pov = PlayMakerGlobals.Instance.Variables.FindFsmGameObject("POV");
        ready = true;
    }
    void OnPlayerLeft(PlayerInfo actor) => ReleaseActor(actor.Slot);
    public void Update() => Refresh();
    public void FixedUpdate() => Refresh();
    static bool IsTransport(NetObject obj) => obj?.Go != null &&
        (obj.IsVehicle || obj.HostControlled || obj.Go.name == "BOAT" || obj.Go.name == "FLATBED");
    internal static bool IsLoose(NetObject obj)
    {
        if (obj?.Go == null || obj.AttachedTo != null || IsTransport(obj) || obj.FixedAnchor || ObjectRegistry.IsNativeHingeBody(obj.Go)) return false;
        foreach (var joint in obj.Go.GetComponents<Joint>()) if (joint != null && joint.connectedBody != null) return false;
        return true;
    }
    static bool UnderPlayer(Transform at)
    {
        for (var t = at; t != null; t = t.parent)
            if (t.name == "PLAYER" || t.name.StartsWith("MSCCoop Player ", StringComparison.Ordinal)) return true;
        return false;
    }
    static bool Active(Collider collider) => collider != null && collider.enabled && collider.gameObject.activeInHierarchy;
    static bool Solid(Collider collider) => Active(collider) && !collider.isTrigger;
    internal static ulong PairKey(int a, int b)
    {
        uint x = unchecked((uint)a), y = unchecked((uint)b);
        return x <= y ? ((ulong)x << 32) | y : ((ulong)y << 32) | x;
    }
    uint VehicleFor(byte actor)
    {
        if (actor != session.LocalSlot) return players.SeatedVehicleFrame(actor);
        // Observe native parenting immediately, rather than waiting for the next 20Hz local pose.
        if (player == null || !player.gameObject.activeInHierarchy || player.parent == null ||
            IsLocallyDead != null && IsLocallyDead() || pov == null || pov.Value == null) return 0;
        for (var t = player.parent; t != null; t = t.parent)
        {
            var candidate = registry.Find(t.gameObject);
            if (IsTransport(candidate) && pov.Value.transform.IsChildOf(candidate.Go.transform)) return candidate.Id;
        }
        return 0;
    }
    GameObject NativeHeld()
    {
        if (pickUp == null || !pickUp.enabled || !pickUp.gameObject.activeInHierarchy || !pickUp.Fsm.Started ||
            handEmpty == null || handEmpty.Value || pickedObject == null || pickedObject.Value == null) return null;
        string state = pickUp.ActiveStateName;
        if (state == "Drop part" || state == "Drop part 2" || state == "Throw part" || state == "Drop tool" || state == "Drop ragdoll" || state == "Wait" || state == "Look for object") return null;
        // The native Hand.FixedJoint is the actual hold. A stale PickedObject after
        // a drop or broken hand joint must not keep suppressing collisions.
        var joint = pickUp.GetComponent<Joint>();
        var body = joint == null ? null : joint.connectedBody;
        if (body == null || !pickedObject.Value.transform.IsChildOf(body.transform)) return null;
        return body.gameObject;
    }
    void Refresh()
    {
        if (!ready || session == null || session.State != SessionState.Connected || Application.loadedLevelName != "GAME") { Clear(); return; }
        if (generation == int.MaxValue) { Clear(); generation = 0; }
        generation++;
        var native = NativeHeld();
        uint localVehicle = VehicleFor(session.LocalSlot);
        if (native != null && localVehicle != 0)
        {
            var obj = registry.Find(native);
            if (obj != null && IsLoose(obj)) Mark(native, registry.Find(localVehicle), session.LocalSlot);
        }
        foreach (var obj in registry.Objects)
        {
            if (obj == null || obj.Owner.Owner == session.LocalSlot || !obj.Owner.IsOwned || !obj.Owner.Held ||
                obj.Owner.Owner >= Protocol.MaxPlayers || !IsLoose(obj)) continue;
            uint vehicle = VehicleFor(obj.Owner.Owner);
            if (vehicle != 0) Mark(obj.Go, registry.Find(vehicle), obj.Owner.Owner);
        }
        remove.Clear();
        foreach (var pair in pairs) if (pair.Value.Generation != generation || pair.Value.A == null || pair.Value.B == null) remove.Add(pair.Key);
        foreach (var key in remove) { Restore(pairs[key]); pairs.Remove(key); }
        for (int i = bindings.Count - 1; i >= 0; i--) if (bindings[i].Generation != generation) bindings.RemoveAt(i);
    }
    void Mark(GameObject held, NetObject vehicle, byte actor)
    {
        if (held == null || !IsTransport(vehicle) || held == vehicle.Go) return;
        Binding binding = null;
        foreach (var saved in bindings) if (saved.Held == held && saved.Vehicle == vehicle.Go && saved.Actor == actor) { binding = saved; break; }
        if (binding == null)
        {
            if (bindings.Count >= MaxBindings) { skipped++; return; }
            binding = new Binding { Held = held, Vehicle = vehicle.Go, Actor = actor }; bindings.Add(binding);
        }
        binding.Generation = generation;
        if (binding.HeldShapes == null || Time.realtimeSinceStartup >= binding.NextScan)
        {
            binding.HeldShapes = held.GetComponentsInChildren<Collider>(true);
            binding.VehicleShapes = vehicle.Go.GetComponentsInChildren<Collider>(true);
            binding.NextScan = Time.realtimeSinceStartup + RescanSeconds;
        }
        foreach (var a in binding.HeldShapes)
        {
            if (!Solid(a)) continue;
            foreach (var b in binding.VehicleShapes)
            {
                if (!Solid(b) || a == b || b.transform.IsChildOf(held.transform) || UnderPlayer(b.transform)) continue;
                ulong key = PairKey(a.GetInstanceID(), b.GetInstanceID());
                pairs.TryGetValue(key, out var saved);
                if (saved != null && !((saved.A == a && saved.B == b) || (saved.A == b && saved.B == a)))
                { Restore(saved); pairs.Remove(key); saved = null; }
                if (saved == null)
                {
                    if (pairs.Count >= MaxPairs) { skipped++; continue; }
                    saved = new Pair { A = a, B = b, Actor = actor };
                    Physics.IgnoreCollision(a, b, true); pairs.Add(key, saved); introduced++;
                }
                saved.Actor = actor; saved.Generation = generation;
            }
        }
    }
    void Restore(Pair pair)
    {
        // Unity discards pair-ignore when a collider/body deactivates; do not call
        // IgnoreCollision on inactive objects (Unity5 only accepts active objects).
        if (Active(pair.A) && Active(pair.B)) Physics.IgnoreCollision(pair.A, pair.B, false);
        restored++;
    }
    public void ReleaseActor(byte actor)
    {
        remove.Clear(); foreach (var pair in pairs) if (pair.Value.Actor == actor) remove.Add(pair.Key);
        foreach (var key in remove) { Restore(pairs[key]); pairs.Remove(key); }
        for (int i = bindings.Count - 1; i >= 0; i--) if (bindings[i].Actor == actor) bindings.RemoveAt(i);
    }
    public void Clear()
    {
        foreach (var pair in pairs) Restore(pair.Value);
        pairs.Clear(); bindings.Clear(); remove.Clear();
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine(DebugStatus);
        writer.WriteLine("actor\theldId\theld\tvehicleId\tvehicle\tpairs\tbaseline");
        foreach (var binding in bindings)
        {
            int count = 0; foreach (var pair in pairs) if (pair.Value.Actor == binding.Actor && binding.Held != null && pair.Value.A != null && pair.Value.A.transform.IsChildOf(binding.Held.transform)) count++;
            writer.WriteLine(binding.Actor + "\t" + (registry.Find(binding.Held)?.Id ?? 0u) + "\t" + (binding.Held == null ? "" : binding.Held.name) + "\t" + (registry.Find(binding.Vehicle)?.Id ?? 0u) + "\t" + (binding.Vehicle == null ? "" : binding.Vehicle.name) + "\t" + count + "\tknown-vanilla-false");
        }
    }
}
