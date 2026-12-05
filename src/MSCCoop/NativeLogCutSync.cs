using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Claims a native two-body log before the native blade is enabled. No split,
// force, damage, collider or held-object state is manufactured here.
sealed class NativeLogCutSync(ObjectRegistry registry, ObjectSync objects)
{
    const string AbortEvent = "MSCCOOP_LOGCUT_ABORT";
    const float WaitSeconds = 10;
    sealed class Log
    {
        public GameObject Root, Half;
        public PlayMakerFSM Check;
        public Collider[] Shapes;
    }
    readonly Dictionary<GameObject, Log> logs = new();
    readonly List<NativeLogCutStep> steps = new();
    PlayMakerFSM axe;
    Transform player, pivot;
    Collider[] blades;
    Log target;
    bool sessionUse;
    bool nativeFixedUpdates;
    float started;
    int generation;
    int waits, entries, cancelled;
    string status = "not bound";
    public Func<bool> Active { get; set; }
    public Func<bool> IsDead { get; set; }
    bool CanUse => Active != null && Active() && IsDead?.Invoke() != true && player != null && player.gameObject.activeInHierarchy;
    public string DebugStatus => "bound=" + (axe != null) + "; state=" + (axe == null ? "none" : axe.ActiveStateName) +
        "; target=" + (target?.Root == null ? "none" : target.Root.GetInstanceID().ToString()) + "; phase=" + status +
        "; waits=" + waits + "; nativeEntries=" + entries + "; cancelled=" + cancelled;

    public void Register(GameObject root, PlayMakerFSM check)
    {
        if (root == null || check == null) return;
        logs[root] = new Log { Root = root, Half = check.gameObject, Check = check, Shapes = root.GetComponentsInChildren<Collider>(true) };
    }
    public bool Bind()
    {
        var go = GameObject.Find("PLAYER"); player = go == null ? null : go.transform;
        var at = player == null ? null : player.Find("Pivot/AnimPivot/Camera/Ax");
        axe = at == null ? null : FindUse(at.gameObject); pivot = at == null ? null : at.Find("Pivot");
        var colliderRoot = pivot == null ? null : pivot.Find("Collider");
        var calculate = axe == null ? null : axe.GetState("Calculate force");
        if (calculate == null || axe.GetState("Idle ax") == null || pivot == null || colliderRoot == null || !NativeCalculate(calculate))
        { status = "native axe profile unavailable"; axe = null; return false; }
        blades = colliderRoot.GetComponents<Collider>();
        if (blades.Length != 2 || !(blades[0] is BoxCollider || blades[0] is SphereCollider) || !(blades[1] is BoxCollider || blades[1] is SphereCollider))
        { status = "native blade profile unavailable"; axe = null; return false; }
        axe.AddSharedGlobalTransition(AbortEvent, "Idle ax");
        foreach (var name in new[] { "Raise ax", "Calculate force", "Hit", "Test drunk", "Stop ax" })
        {
            var state = axe.GetState(name); if (state == null) continue;
            var step = new NativeLogCutStep(this, state, state.Actions, name == "Calculate force");
            step.Init(state); state.Actions = new FsmStateAction[] { step };
            if (axe.Fsm.ActiveState == state)
            {
                step.AdoptEntered(); state.ActiveActions.Clear(); state.ActiveActions.Add(step);
                step.Active = true; step.Finished = false;
            }
            steps.Add(step);
        }
        // Wrappers need FixedUpdate even where the original state had only an Update timer.
        nativeFixedUpdates = axe.Fsm.HandleFixedUpdate; axe.Fsm.HandleFixedUpdate = true;
        status = "ready"; generation++; return true;
    }
    static PlayMakerFSM FindUse(GameObject go)
    { foreach (var fsm in go.GetComponents<PlayMakerFSM>()) if (fsm.FsmName == "Use") return fsm; return null; }
    static bool NativeCalculate(FsmState state)
    {
        var expected = new[] { "FloatOperator", "FloatOperator", "FloatClamp", "SetProperty", "SetIsKinematic", "ActivateGameObject" };
        if (state.Actions.Length != expected.Length) return false;
        for (int i = 0; i < expected.Length; i++) if (state.Actions[i] == null || state.Actions[i].GetType().Name != expected[i]) return false;
        return true;
    }
    static bool UseState(string state) => state == "Raise ax" || state == "Calculate force" || state == "Hit" || state == "Test drunk" || state == "Stop ax";
    bool Intact(Log log)
    {
        if (log?.Root == null || log.Half == null || log.Check == null || !log.Root.activeInHierarchy || !log.Half.activeInHierarchy ||
            (log.Root.name != "log" && log.Root.name != "log(Clone)")) return false;
        var root = registry.Find(log.Root); var joint = log.Half.GetComponent<FixedJoint>(); var body = log.Root.GetComponent<Rigidbody>();
        return root != null && !root.Owner.Held && body != null && joint != null && joint.connectedBody == body;
    }
    bool InReach(Log log)
    {
        if (!Intact(log) || player == null || (player.position - log.Root.transform.position).sqrMagnitude > 16f) return false;
        foreach (var shape in log.Shapes)
        {
            if (shape == null || !shape.enabled || !shape.gameObject.activeInHierarchy) continue;
            foreach (var blade in blades) if (NativeLogCutGeometry.MayContact(pivot, blade, shape.bounds)) return true;
        }
        return false;
    }
    void Choose()
    {
        Log selected = null; float distance = float.PositiveInfinity;
        foreach (var log in logs.Values)
        {
            if (!InReach(log)) continue;
            float candidate = (player.position - log.Root.transform.position).sqrMagnitude;
            if (candidate < distance) { selected = log; distance = candidate; }
        }
        if (target != selected)
        {
            if (target?.Root != null) objects.CancelNativeLogCut(target.Root);
            target = selected;
        }
        status = target == null ? "native miss" : "requesting unheld writer";
    }
    internal int Enter(bool calculate, bool startsUse)
    {
        // Recovery can follow a real joint break after Maintain already ended
        // the use. It must not choose another log until a new Raise/Calculate.
        if (!startsUse && target != null && !Intact(target)) End();
        if (!sessionUse)
        {
            if (!startsUse) return generation;
            sessionUse = CanUse; started = Time.realtimeSinceStartup;
        }
        if (sessionUse && startsUse && CanUse && (target == null || !Intact(target))) Choose();
        if (target != null && CanUse) objects.PrepareNativeLogCut(target.Root, target.Half);
        return generation;
    }
    internal bool TryNative(bool calculate, int entryGeneration)
    {
        if (entryGeneration != generation) return false;
        if (!sessionUse) return true; // An ordinary offline state remains native.
        if (!CanUse) { Abort("session/player ended"); return false; }
        if (target == null) return true; // No reachable whole log: preserve a real miss.
        if (!Intact(target) || !InReach(target)) { Abort("target changed or out of reach"); return false; }
        bool ready = objects.PrepareNativeLogCut(target.Root, target.Half);
        if (!calculate || ready) { status = "native " + (calculate ? "strike" : "use"); return true; }
        waits++; status = "waiting for both native bodies";
        if (Time.realtimeSinceStartup - started > WaitSeconds) Abort("authority wait timed out");
        return false;
    }
    internal void NativeEntered() { entries++; }
    internal void Maintain()
    {
        if (!sessionUse || target == null) return;
        if (!CanUse) { Abort("session/player ended"); return; }
        // A physically broken joint ends protection without freezing either half.
        if (!Intact(target)) { End(); return; }
        objects.PrepareNativeLogCut(target.Root, target.Half);
    }
    void Abort(string reason)
    {
        status = reason; cancelled++; generation++; End();
        // Do not Finish the Calculate wrapper: FINISHED would enable the blade.
        // The native Idle state disables it and restores the original axe body.
        if (axe != null && axe.Fsm.Started && axe.gameObject.activeInHierarchy) axe.SendEvent(AbortEvent);
    }
    void End()
    {
        if (target?.Root != null) objects.CancelNativeLogCut(target.Root);
        target = null; sessionUse = false;
    }
    public void Update()
    {
        if (axe == null) return;
        if (!UseState(axe.ActiveStateName) || !axe.enabled || !axe.gameObject.activeInHierarchy || !CanUse) End();
    }
    public void Reset()
    {
        generation++;
        if (axe != null && UseState(axe.ActiveStateName) && axe.Fsm.Started && axe.gameObject.activeInHierarchy) axe.SendEvent(AbortEvent);
        End();
        foreach (var step in steps) step.Restore();
        if (axe != null) axe.Fsm.HandleFixedUpdate = nativeFixedUpdates;
        steps.Clear(); logs.Clear(); axe = null; player = pivot = null; blades = null; status = "not bound";
    }

    sealed class NativeLogCutStep(NativeLogCutSync owner, FsmState state, FsmStateAction[] native, bool calculate) : FsmStateAction
    {
        bool entered, blocked;
        int entryGeneration;
        public void AdoptEntered() { entered = true; entryGeneration = owner.Enter(calculate, calculate || state.Name == "Raise ax"); }
        public override void OnEnter() { entered = blocked = false; entryGeneration = owner.Enter(calculate, calculate || state.Name == "Raise ax"); TryEnter(); }
        bool TryEnter()
        {
            if (blocked || Fsm.IsSwitchingState) return false;
            if (!entered)
            {
                if (!owner.TryNative(calculate, entryGeneration)) return false;
                entered = true; owner.NativeEntered();
                // Match native ActivateActions: only entered actions receive Exit,
                // and an event requested by OnEnter stops this entry batch.
                foreach (var action in native) action.Entered = false;
                foreach (var action in native)
                {
                    if (!action.Enabled) { action.Finished = true; continue; }
                    action.Init(state); action.Active = true; action.Finished = false; action.Entered = true;
                    action.OnEnter();
                    if (Fsm.IsSwitchingState || blocked) return false;
                }
            }
            Complete(); return !Finished;
        }
        void Complete()
        {
            if (Fsm.IsSwitchingState || blocked) return;
            foreach (var action in native) if (action.Entered && action.Enabled && !action.Finished) return;
            Finish();
        }
        public override void OnUpdate()
        { bool prior = entered; if (!TryEnter()) return; owner.Maintain(); if (prior) foreach (var action in native) if (action.Entered && action.Enabled && !action.Finished) action.OnUpdate(); Complete(); }
        public override void OnFixedUpdate()
        { bool prior = entered; if (!TryEnter()) return; owner.Maintain(); if (prior) foreach (var action in native) if (action.Entered && action.Enabled && !action.Finished) action.OnFixedUpdate(); Complete(); }
        public override void OnLateUpdate()
        { bool prior = entered; if (!TryEnter()) return; if (prior) foreach (var action in native) if (action.Entered && action.Enabled && !action.Finished) action.OnLateUpdate(); Complete(); }
        public override void OnExit()
        {
            if (entered) foreach (var action in native) if (action.Entered) { action.Init(state); action.OnExit(); action.Active = false; }
            blocked = true; entered = false;
        }
        public void Restore()
        {
            if (state.Actions.Length == 1 && state.Actions[0] == this) state.Actions = native;
            int at = state.ActiveActions.IndexOf(this);
            // An unentered Calculate keeps its non-finishing cache entry until
            // the already-requested native Idle transition takes effect.
            if (at >= 0 && entered)
            {
                state.ActiveActions.RemoveAt(at);
                foreach (var action in native) if (action.Entered && action.Enabled && !action.Finished) state.ActiveActions.Insert(at++, action);
            }
        }
    }
}
