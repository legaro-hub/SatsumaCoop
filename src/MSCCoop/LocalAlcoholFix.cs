using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Native alcohol metabolism and personal needs remain native. A completed local kilju
// animation arms two delayed visual episodes; cooperative sleep is never changed.
sealed class LocalAlcoholFix
{
    const string ResetEvent = "SATSUMACOOP_ALCOHOL_RECHECK";
    const string KiljuFinishedState = "SATSUMACOOP_KILJU_FINISHED";
    internal const float Threshold = 3.8f;
    internal const double EpisodeSeconds = 6, CooldownSeconds = 35;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    PlayMakerFSM logic;
    FsmState test;
    FloatCompare original, originalActive;
    AlcoholGate replacement;
    FsmFloat drunk;
    FsmBool sleeps;
    FsmGameObject pov;
    GameObject death, knockOut;
    PlayMakerFSM knockOutLogic, deathLogic, drinkLogic;
    FsmState kiljuCompletedState;
    FsmTransition kiljuCompletedTransition;
    string kiljuOriginalTarget;
    FsmFloat kiljuAlcohol;
    readonly KiljuVomitSchedule kilju = new(new System.Random());
    public Func<bool> IsLocallyDead { get; set; }
    VomitJet jet;
    bool gameReady, addedReset, episode, scheduledEpisode;
    float retryAt, kiljuRetryAt;
    double endsAt, nextAllowed;
    public int Episodes { get; private set; }
    public int SuppressedPassouts { get; private set; }
    public bool Bound => logic != null && replacement != null;
    public bool Vomiting => episode && gameReady && !Unavailable(!scheduledEpisode);
    public bool KiljuBound => drinkLogic != null && kiljuCompletedState != null;
    public int KiljuCompletions { get; private set; }
    public int ScheduledEpisodes => kilju.Started;
    public int KiljuEpisodesRemaining => kilju.Remaining;
    public double KiljuDueSeconds => kilju.Armed && !kilju.Active && kilju.Remaining > 0 ? Math.Max(0, kilju.DueAt - Time.realtimeSinceStartup) : 0;
    public string LastFailure { get; private set; } = "";
    public string DebugStatus => "Алкоголь: исправление=" + Bound + "; рвота=" + Vomiting + "; эпизодов=" + Episodes +
        "; струя=" + (jet == null ? "0" : jet.Length.ToString("F2", Inv)) + "м; состояние=" + (logic == null ? "нет" : logic.ActiveStateName) +
        "; брага=" + KiljuBound + "; ожидается=" + KiljuEpisodesRemaining + "; задержка=" + KiljuDueSeconds.ToString("F1", Inv) + "с; причина=" + LastFailure;

    public void OnLevelLoaded()
    {
        Detach(); Episodes = SuppressedPassouts = KiljuCompletions = 0; LastFailure = "";
    }
    public void OnGameReady() { gameReady = true; if (!Bound) TryBind(); if (!KiljuBound) TryBindKilju(); }
    public void Update()
    {
        double now = Time.realtimeSinceStartup;
        if (gameReady && !Bound && now >= retryAt) TryBind();
        if (gameReady && !KiljuBound && now >= kiljuRetryAt) TryBindKilju();
        bool blocked = Unavailable(false);
        double paused = kilju.Advance(now, blocked);
        if (scheduledEpisode && episode) endsAt += paused;
        if (episode && (scheduledEpisode ? !blocked && now >= endsAt : now >= endsAt || Unavailable())) StopEpisode();
        if (gameReady && !episode && kilju.TryStart(now, blocked, false))
        {
            episode = scheduledEpisode = true; endsAt = now + EpisodeSeconds; Episodes++;
        }
        if (jet != null)
        {
            var camera = pov?.Value == null ? null : pov.Value.transform;
            if (camera != null) jet.Update(camera.position + camera.forward * .18f - camera.up * .14f, camera.forward, Vomiting);
            else jet.Update(Vector3.zero, Vector3.forward, false);
        }
    }
    public void Detach()
    {
        gameReady = false; StopEpisode();
        RestoreKiljuHook(); kilju.Reset();
        if (test != null && replacement != null)
        {
            var actions = new List<FsmStateAction>(test.Actions);
            int at = actions.IndexOf(replacement); if (at >= 0) { actions[at] = original; test.Actions = actions.ToArray(); }
            if (ReplaceActive(test, replacement, originalActive ?? original) && logic != null && logic.Fsm.ActiveState == test)
                (originalActive ?? original).OnEnter();
        }
        if (logic != null)
        {
            // Re-enter only the idle alcohol test when returning control to the vanilla action.
            if (logic.enabled && logic.Fsm.Started && logic.ActiveStateName == "Test alc") logic.SendEvent(ResetEvent);
            if (addedReset)
            {
                var transitions = new List<FsmTransition>();
                foreach (var t in logic.Fsm.GlobalTransitions) if (t.EventName != ResetEvent) transitions.Add(t);
                logic.Fsm.GlobalTransitions = transitions.ToArray();
            }
        }
        jet?.Destroy(); jet = null;
        logic = null; test = null; original = originalActive = null; replacement = null;
        drunk = null; sleeps = null; pov = null; death = knockOut = null; knockOutLogic = deathLogic = null;
        addedReset = false; retryAt = kiljuRetryAt = 0; endsAt = nextAllowed = 0;
    }
    void TryBind()
    {
        retryAt = Time.realtimeSinceStartup + .5f;
        var systems = GameObject.Find("Systems");
        var at = systems == null ? null : systems.transform.Find("PassOut");
        var candidate = at == null ? null : at.gameObject.GetPlayMaker("Activate");
        if (candidate == null || !candidate.Fsm.Started) return;
        var state = candidate.Fsm.GetState("Test alc");
        FloatCompare comparison = null;
        if (state != null)
            foreach (var action in state.Actions)
                if (action is FloatCompare value && value.float1 != null && value.float1.Name == "PlayerDrunk")
                {
                    if (comparison != null) { Failed("неоднозначная штатная алкогольная проверка"); return; }
                    comparison = value;
                }
        if (comparison == null || !comparison.Enabled || comparison.float2 == null || comparison.float2.UseVariable ||
            Math.Abs(comparison.float2.Value - Threshold) > .0001f || !comparison.everyFrame || comparison.tolerance == null || comparison.tolerance.Value != 0 ||
            comparison.equal?.Name != "FINISHED" || comparison.greaterThan?.Name != "FINISHED" || !string.IsNullOrEmpty(comparison.lessThan?.Name) ||
            state.Transitions.Length != 1 || state.Transitions[0].EventName != "FINISHED" || state.Transitions[0].ToState != "Check hunger")
        { Failed("изменён штатный профиль Test alc / PlayerDrunk >= 3.8"); return; }
        var globals = PlayMakerGlobals.Instance.Variables;
        var view = globals.FindFsmGameObject("POV");
        if (view?.Value == null) return;
        var alcohol = globals.FindFsmFloat("PlayerDrunk");
        if (alcohol == null) { Failed("не найдена глобальная PlayerDrunk"); return; }
        FloatCompare activeComparison = null;
        if (candidate.Fsm.ActiveState == state)
            foreach (var active in state.ActiveActions)
                if (active is FloatCompare value && value.float1 != null && value.float1.Name == "PlayerDrunk" &&
                    value.float2 != null && Math.Abs(value.float2.Value - Threshold) < .0001f)
                {
                    if (activeComparison != null) { Failed("неоднозначная активная алкогольная проверка"); return; }
                    activeComparison = value;
                }
        if (candidate.Fsm.ActiveState == state && activeComparison == null)
        { Failed("активный кэш Test alc не соответствует штатной алкогольной проверке"); return; }
        logic = candidate; test = state; original = comparison; originalActive = activeComparison; drunk = alcohol;
        pov = view; sleeps = globals.FindFsmBool("PlayerSleeps");
        death = systems.transform.Find("Death")?.gameObject; knockOut = systems.transform.Find("KnockOut")?.gameObject;
        knockOutLogic = knockOut == null ? null : knockOut.GetPlayMaker("Activate");
        deathLogic = death == null ? null : death.GetPlayMaker("Activate Dead Body");
        jet = new VomitJet(view.Value.transform);
        replacement = new AlcoholGate(this); replacement.Init(state); replacement.Enabled = true;
        var actions = new List<FsmStateAction>(state.Actions); actions[actions.IndexOf(comparison)] = replacement; state.Actions = actions.ToArray();
        if (activeComparison != null && ReplaceActive(state, activeComparison, replacement)) replacement.OnEnter();
        bool found = false;
        foreach (var transition in candidate.Fsm.GlobalTransitions) if (transition.EventName == ResetEvent) found = true;
        if (!found)
        {
            var transitions = new List<FsmTransition>(candidate.Fsm.GlobalTransitions);
            transitions.Add(new FsmTransition { FsmEvent = FsmEvent.GetFsmEvent(ResetEvent), ToState = "Test alc" });
            candidate.Fsm.GlobalTransitions = transitions.ToArray(); addedReset = true;
        }
        LastFailure = "";
        // These are exclusively pre-passout alcohol states. Do not interrupt an actual sleep,
        // knockout, death, transport exit or a passout whose world changes already began.
        if (!Unavailable() && (candidate.ActiveStateName == "Check hunger" || candidate.ActiveStateName == "Still drunk check"))
            candidate.SendEvent(ResetEvent);
        ModConsole.Print("Кооператив: сильное опьянение вызывает рвоту вместо алкогольного отключения.");
    }
    void TryBindKilju()
    {
        kiljuRetryAt = Time.realtimeSinceStartup + .5f;
        var player = GameObject.Find("PLAYER");
        var at = player == null ? null : player.transform.Find("Pivot/AnimPivot/Camera/FPSCamera/FPSCamera/Drink");
        var candidate = at == null ? null : at.gameObject.GetPlayMaker("Drink");
        if (candidate == null || !candidate.Fsm.Started) return;
        var idle = candidate.Fsm.GetState("State 4");
        var calc = candidate.Fsm.GetState("Calc");
        var start = candidate.Fsm.GetState("Kilju");
        bool nativeStart = false, nativeAnimation = false;
        if (idle != null) foreach (var t in idle.Transitions)
            if (t.EventName == "DRINKKILJU" && t.ToState == "Kilju") nativeStart = true;
        if (calc != null) foreach (var action in calc.Actions)
            if (action is PlayAnimation animation && animation.Enabled && animation.animName != null &&
                !animation.animName.UseVariable && animation.animName.Value == "drink_rotate" && animation.finishEvent?.Name == "FINISHED") nativeAnimation = true;
        var alcohol = candidate.FsmVariables.FindFsmFloat("KiljuAlc");
        if (!nativeStart || !nativeAnimation || start == null || alcohol == null || calc.Transitions.Length != 1 ||
            calc.Transitions[0].EventName != "FINISHED" || calc.Transitions[0].ToState != "State 4" || candidate.Fsm.GetState(KiljuFinishedState) != null)
        {
            if (LastFailure != "изменён штатный профиль завершения бутылки браги")
                Failed("изменён штатный профиль завершения бутылки браги");
            return;
        }
        var completed = new FsmState(candidate.Fsm) { Name = KiljuFinishedState };
        var notify = new KiljuFinishedAction(this); notify.Init(completed);
        completed.Actions = new FsmStateAction[] { notify };
        completed.Transitions = new[] { new FsmTransition { FsmEvent = FsmEvent.Finished, ToState = "State 4" } };
        candidate.Fsm.States = new List<FsmState>(candidate.Fsm.States) { completed }.ToArray();
        drinkLogic = candidate; kiljuAlcohol = alcohol; kiljuCompletedState = completed;
        kiljuCompletedTransition = calc.Transitions[0]; kiljuOriginalTarget = kiljuCompletedTransition.ToState;
        kiljuCompletedTransition.ToState = completed.Name;
    }
    void RestoreKiljuHook()
    {
        if (kiljuCompletedTransition != null && kiljuCompletedTransition.ToState == KiljuFinishedState)
            kiljuCompletedTransition.ToState = kiljuOriginalTarget;
        if (drinkLogic != null && kiljuCompletedState != null)
        {
            if (drinkLogic.Fsm.ActiveState == kiljuCompletedState) drinkLogic.SendEvent("FINISHED");
            var states = new List<FsmState>(drinkLogic.Fsm.States); states.Remove(kiljuCompletedState); drinkLogic.Fsm.States = states.ToArray();
        }
        drinkLogic = null; kiljuCompletedState = null; kiljuCompletedTransition = null; kiljuOriginalTarget = null; kiljuAlcohol = null;
    }
    void OnKiljuFinished()
    {
        if (!gameReady || !KiljuBound || kiljuAlcohol == null || !Finite(kiljuAlcohol.Value) || kiljuAlcohol.Value <= 0) return;
        KiljuCompletions++;
        kilju.CompleteBottle(Time.realtimeSinceStartup);
    }
    sealed class KiljuFinishedAction(LocalAlcoholFix owner) : FsmStateAction
    {
        public override void OnEnter() { owner.OnKiljuFinished(); Finish(); }
    }
    // Actions is future-entry data. Unity's shipped PlayMaker executes a separate active list.
    internal static bool ReplaceActive(FsmState state, FsmStateAction before, FsmStateAction after)
    {
        if (state == null || before == null || after == null) return false;
        int at = state.ActiveActions.IndexOf(before);
        if (at < 0) return false;
        after.Finished = false; after.Active = true;
        state.ActiveActions[at] = after;
        return true;
    }
    void Failed(string message)
    {
        if (LastFailure != message) ModConsole.Warning("Кооператив: алкогольное исправление не подключено: " + message + ".");
        LastFailure = message;
    }
    internal static bool KnockoutBusy(string state, bool active) => active && !string.IsNullOrEmpty(state) && state != "State 1";
    bool Unavailable(bool includeSleep = true) => includeSleep && sleeps != null && sleeps.Value ||
        (IsLocallyDead != null ? IsLocallyDead() : deathLogic != null && death.activeInHierarchy && deathLogic.Fsm.Started && !string.IsNullOrEmpty(deathLogic.ActiveStateName)) ||
        knockOutLogic != null && KnockoutBusy(knockOutLogic.ActiveStateName, knockOut.activeInHierarchy && knockOutLogic.enabled && knockOutLogic.Fsm.Started);
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    internal static bool ReadyToVomit(float alcohol, double now, double allowedAt, bool active, bool unavailable) =>
        !active && !unavailable && Finite(alcohol) && alcohol >= Threshold &&
        !double.IsNaN(now) && !double.IsInfinity(now) && !double.IsNaN(allowedAt) && !double.IsInfinity(allowedAt) && now >= allowedAt;
    void Observe()
    {
        if (!Bound || !gameReady || logic.ActiveStateName != "Test alc") return;
        double now = Time.realtimeSinceStartup;
        if (!ReadyToVomit(drunk.Value, now, nextAllowed, episode, Unavailable())) return;
        episode = true; endsAt = now + EpisodeSeconds; nextAllowed = now + CooldownSeconds;
        Episodes++; SuppressedPassouts++;
    }
    void StopEpisode()
    {
        if (scheduledEpisode) kilju.Finish(Time.realtimeSinceStartup);
        episode = scheduledEpisode = false;
    }
    sealed class AlcoholGate(LocalAlcoholFix owner) : FsmStateAction
    {
        public override void OnEnter() => owner.Observe();
        public override void OnUpdate() => owner.Observe();
        // Deliberately never Finish: disabling the sole action would auto-send FINISHED
        // and enter the original passout pipeline anyway.
    }
    public void Dump(TextWriter writer)
    {
        double now = Time.realtimeSinceStartup;
        writer.WriteLine("bound\tvomiting\tepisodes\tsuppressedAlcoholPassouts\tdrunk\tcooldownSeconds\tnativeState\tjetVisible\tjetLength\terror");
        writer.WriteLine("UNAVAILABLE\tsleeps=" + (sleeps != null && sleeps.Value) + "\tdeath=" + (death != null && death.activeInHierarchy) + "\tknockout=" + (knockOutLogic == null ? "нет" : knockOutLogic.ActiveStateName));
        writer.WriteLine("KILJU\tbound=" + KiljuBound + "\tcompleted=" + KiljuCompletions + "\tarmed=" + kilju.Armed + "\tscheduledActive=" + scheduledEpisode + "\tremaining=" + kilju.Remaining + "\tstarted=" + kilju.Started + "\tdueSeconds=" + KiljuDueSeconds.ToString("F3", Inv) + "\tnativeState=" + (drinkLogic == null ? "" : drinkLogic.ActiveStateName));
        writer.WriteLine("CACHE\tfutureGate=" + (test != null && Array.IndexOf(test.Actions, replacement) >= 0) + "\tactiveGate=" + (test != null && test.ActiveActions.Contains(replacement)) + "\tglobalReference=" + ReferenceEquals(drunk, PlayMakerGlobals.Instance.Variables.FindFsmFloat("PlayerDrunk")));
        writer.WriteLine(Bound + "\t" + Vomiting + "\t" + Episodes + "\t" + SuppressedPassouts + "\t" +
            (drunk == null ? "" : drunk.Value.ToString("R", Inv)) + "\t" + Math.Max(0, nextAllowed - now).ToString("F3", Inv) + "\t" +
            (logic == null ? "" : logic.ActiveStateName) + "\t" + (jet != null && jet.Visible) + "\t" +
            (jet == null ? "0" : jet.Length.ToString("F3", Inv)) + "\t" + LastFailure);
    }
}
