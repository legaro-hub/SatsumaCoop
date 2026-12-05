using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// The native Piss/Logic stop state adds +5 dirt even after an empty attempt.
// Keep that one native penalty only when this cycle actually drained positive urine.
// Showering, swimming, running, sleeping and the player simulation remain native.
sealed class LocalHygieneFix
{
    const string PissPath = "PLAYER/Pivot/AnimPivot/Camera/FPSCamera/Piss";
    static readonly string[] DrainStates = { "Full power", "Pump", "State 4" };
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    readonly Dictionary<FsmStateAction, FsmStateAction> originals = new();
    readonly List<FsmState> patchedStates = new();
    PlayMakerFSM logic;
    FsmGameObject fluid;
    FloatAdd nativeDirt;
    bool gameReady;
    float retryAt;
    double spent;

    public bool Bound => logic != null && originals.Count != 0;
    public int EmptyStopsSkipped { get; private set; }
    public int WetStopsCharged { get; private set; }
    public double LastSpent { get; private set; }
    public string LastFailure { get; private set; } = "";
    public string DebugStatus => "Гигиена: исправление=" + Bound + "; пустых попыток=" + EmptyStopsSkipped +
        "; реальных потоков=" + WetStopsCharged + "; расход=" + LastSpent.ToString("R", Inv) +
        "; состояние=" + (logic == null ? "нет" : logic.ActiveStateName) + "; причина=" + LastFailure;

    public void OnLevelLoaded()
    {
        Detach();
        EmptyStopsSkipped = WetStopsCharged = 0;
        LastSpent = 0;
        LastFailure = "";
    }

    public void OnGameReady()
    {
        gameReady = true;
        if (!Bound) TryBind();
    }

    public void Update()
    {
        if (gameReady && !Bound && Time.realtimeSinceStartup >= retryAt)
            TryBind();
    }

    public void Detach()
    {
        // Remove only our actions, preserving hooks another module inserted afterwards.
        foreach (var state in patchedStates)
        {
            var restored = new List<FsmStateAction>();
            foreach (var action in state.Actions)
            {
                if (!originals.TryGetValue(action, out var original))
                    restored.Add(action);
                else if (original != null)
                    restored.Add(original);
            }
            state.Actions = restored.ToArray();
            // Future actions and the running cache are independent in shipped PlayMaker.
            // Our finished one-shot penalty is never replayed during cleanup.
            for (int i = state.ActiveActions.Count - 1; i >= 0; i--)
                if (originals.ContainsKey(state.ActiveActions[i])) state.ActiveActions.RemoveAt(i);
        }
        patchedStates.Clear();
        originals.Clear();
        logic = null;
        fluid = null;
        nativeDirt = null;
        spent = 0;
        gameReady = false;
        retryAt = 0;
    }

    void TryBind()
    {
        retryAt = Time.realtimeSinceStartup + .5f;
        var go = GameObject.Find(PissPath);
        var candidate = go == null ? null : go.GetPlayMaker("Logic");
        if (candidate == null || !candidate.Fsm.Started)
            return;
        var begin = candidate.GetState("Start urinate");
        var stop = candidate.GetState("State 1");
        var fluidVar = candidate.FsmVariables.FindFsmGameObject("Fluid");
        if (begin == null || stop == null || fluidVar == null || fluidVar.Value == null)
        {
            ProfileFailed("не найдены штатные состояния/Fluid");
            return;
        }
        FloatAdd penalty = null;
        foreach (var action in stop.Actions)
            if (action is FloatAdd add && add.Enabled && add.floatVariable != null &&
                add.floatVariable.Name == "PlayerDirtiness")
            {
                if (penalty != null || add.add == null || add.add.Value != 5 || add.everyFrame || add.perSecond)
                {
                    ProfileFailed("изменён штатный штраф загрязнения");
                    return;
                }
                penalty = add;
            }
        if (penalty == null)
        {
            ProfileFailed("штатный штраф загрязнения не найден");
            return;
        }
        var drains = new List<KeyValuePair<FsmState, FloatSubtract>>();
        foreach (var name in DrainStates)
        {
            var state = candidate.GetState(name);
            FloatSubtract drain = null;
            if (state != null)
                foreach (var action in state.Actions)
                    if (action is FloatSubtract subtract && subtract.Enabled && subtract.floatVariable != null &&
                        subtract.floatVariable.Name == "PlayerUrine")
                    {
                        if (drain != null || !subtract.everyFrame || !subtract.perSecond)
                        {
                            ProfileFailed("изменён штатный расход мочи: " + name);
                            return;
                        }
                        drain = subtract;
                    }
            if (drain == null)
            {
                ProfileFailed("не найден штатный расход мочи: " + name);
                return;
            }
            drains.Add(new KeyValuePair<FsmState, FloatSubtract>(state, drain));
        }
        // Validate the entire known profile before changing any action array.
        logic = candidate;
        fluid = fluidVar;
        nativeDirt = penalty;
        spent = 0;
        foreach (var drain in drains)
        {
            var sample = new DrainSample();
            var before = Prepare(new BeforeDrain(this, drain.Value.floatVariable, sample), drain.Key);
            var after = Prepare(new AfterDrain(this, drain.Value.floatVariable, sample), drain.Key);
            var actions = new List<FsmStateAction>();
            foreach (var action in drain.Key.Actions)
            {
                if (action == drain.Value)
                    actions.Add(before);
                actions.Add(action);
                if (action == drain.Value)
                    actions.Add(after);
            }
            drain.Key.Actions = actions.ToArray();
            if (candidate.Fsm.ActiveState == drain.Key)
            {
                int live = -1;
                for (int i = 0; i < drain.Key.ActiveActions.Count; i++)
                    if (drain.Key.ActiveActions[i] is FloatSubtract running && running.floatVariable?.Name == "PlayerUrine") { live = i; break; }
                if (live >= 0)
                {
                    before.Active = after.Active = true; before.Finished = after.Finished = false;
                    drain.Key.ActiveActions.Insert(live, before);
                    drain.Key.ActiveActions.Insert(live + 2, after);
                }
            }
            patchedStates.Add(drain.Key);
        }
        var reset = Prepare(new BeginCycle(this), begin);
        var beginActions = new List<FsmStateAction>(begin.Actions);
        beginActions.Insert(0, reset);
        begin.Actions = beginActions.ToArray();
        patchedStates.Add(begin);
        var conditional = Prepare(new StopCycle(this), stop, penalty);
        var stopActions = new List<FsmStateAction>(stop.Actions);
        stopActions[stopActions.IndexOf(penalty)] = conditional;
        stop.Actions = stopActions.ToArray();
        patchedStates.Add(stop);
        LastFailure = "";
        ModConsole.Print("Кооператив: пустые попытки мочеиспускания больше не загрязняют игрока.");
    }

    T Prepare<T>(T action, FsmState state, FsmStateAction original = null) where T : FsmStateAction
    {
        action.Init(state);
        action.Enabled = true;
        originals.Add(action, original);
        return action;
    }

    void ProfileFailed(string reason)
    {
        if (LastFailure != reason)
            ModConsole.Warning("Кооператив: исправление гигиены не применено: " + reason + ".");
        LastFailure = reason;
    }

    internal static double PositiveDrain(float before, float after, bool streamActive)
    {
        if (!streamActive || !Finite(before) || !Finite(after) || before <= 0 || after >= before)
            return 0;
        return Math.Min((double)before, (double)before - after);
    }

    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    void Record(float before, float after)
    {
        var actual = fluid != null && fluid.Value != null && fluid.Value.activeInHierarchy;
        spent += PositiveDrain(before, after, actual);
    }

    void Stop()
    {
        LastSpent = spent;
        spent = 0;
        if (LastSpent > 0)
        {
            // Exactly the validated native one-shot FloatAdd. No vitals rollback/polling.
            if (nativeDirt != null && Finite(nativeDirt.floatVariable.Value))
            {
                nativeDirt.floatVariable.Value += nativeDirt.add.Value;
                WetStopsCharged++;
            }
        }
        else
            EmptyStopsSkipped++;
    }

    public void Dump(TextWriter writer)
    {
        writer.WriteLine("bound\temptySkipped\twetCharged\tlastUrineSpent\tstate\terror");
        writer.WriteLine(Bound + "\t" + EmptyStopsSkipped + "\t" + WetStopsCharged + "\t" +
            LastSpent.ToString("R", Inv) + "\t" + (logic == null ? "" : logic.ActiveStateName) + "\t" + LastFailure);
    }

    sealed class DrainSample { public float Before; public bool Valid; }
    sealed class BeforeDrain : FsmStateAction
    {
        readonly LocalHygieneFix owner;
        readonly FsmFloat urine;
        readonly DrainSample sample;
        public BeforeDrain(LocalHygieneFix owner, FsmFloat urine, DrainSample sample)
        { this.owner = owner; this.urine = urine; this.sample = sample; }
        void Capture() { sample.Before = urine.Value; sample.Valid = owner.Bound; }
        public override void OnEnter() => Capture();
        public override void OnUpdate() => Capture();
    }
    sealed class AfterDrain : FsmStateAction
    {
        readonly LocalHygieneFix owner;
        readonly FsmFloat urine;
        readonly DrainSample sample;
        public AfterDrain(LocalHygieneFix owner, FsmFloat urine, DrainSample sample)
        { this.owner = owner; this.urine = urine; this.sample = sample; }
        void Capture()
        {
            if (sample.Valid) owner.Record(sample.Before, urine.Value);
            sample.Valid = false;
        }
        public override void OnEnter() => Capture();
        public override void OnUpdate() => Capture();
    }
    sealed class BeginCycle : FsmStateAction
    {
        readonly LocalHygieneFix owner;
        public BeginCycle(LocalHygieneFix owner) { this.owner = owner; }
        public override void OnEnter() { owner.spent = 0; Finish(); }
    }
    sealed class StopCycle : FsmStateAction
    {
        readonly LocalHygieneFix owner;
        public StopCycle(LocalHygieneFix owner) { this.owner = owner; }
        public override void OnEnter() { owner.Stop(); Finish(); }
    }
}
