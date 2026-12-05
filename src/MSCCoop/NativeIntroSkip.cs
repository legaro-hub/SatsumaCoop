using System;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;

namespace MSCCoop;

// Only the final, metadata-verified Intro load is intercepted. Native deletion,
// Generate ID, saves, globals and Init Steam remain in their original states.
sealed class NativeIntroSkip
{
    FsmState state;
    FsmStateAction[] originalActions;
    LoadLevel native;
    IntroLoad wrapper;
    string originalLevel;
    bool originalActive, originalEntered, originalFinished;
    public bool Bound => wrapper != null;
    public string Status { get; private set; } = "waiting for native Begin FSM";

    public bool TryBind(FsmState terminal, Func<bool> coopHost, Func<bool> prepare)
    {
        if (Bound) return ReferenceEquals(state, terminal);
        if (terminal == null || terminal.Actions == null) { Status = "waiting for native state data"; return false; }
        if (terminal.Actions.Length != 1 || !(terminal.Actions[0] is LoadLevel load) ||
            !ValidLoad(load.levelName == null ? null : load.levelName.Value, load.additive, load.async, load.dontDestroyOnLoad != null && load.dontDestroyOnLoad.Value) ||
            !load.Enabled || terminal.Fsm != null && ReferenceEquals(terminal.Fsm.ActiveState, terminal))
        { Status = "unsupported or already active native Intro terminal"; return false; }
        state = terminal; native = load; originalActions = terminal.Actions; originalLevel = load.levelName.Value;
        originalActive = load.Active; originalEntered = load.Entered; originalFinished = load.Finished;
        wrapper = new IntroLoad(load, coopHost, prepare); wrapper.Init(terminal);
        terminal.Actions = new FsmStateAction[] { wrapper };
        int active = terminal.ActiveActions.IndexOf(load);
        if (active >= 0) terminal.ActiveActions[active] = wrapper;
        Status = "bound after native initialization";
        return true;
    }
    internal static bool ValidLoad(string level, bool additive, bool async, bool persistent) =>
        level == "Intro" && !additive && !async && !persistent;

    public void Restore()
    {
        if (wrapper == null) return;
        if (state.Actions.Length == 1 && ReferenceEquals(state.Actions[0], wrapper)) state.Actions = originalActions;
        // A callback may close the session while PlayMaker is iterating this list.
        // Leave that single active wrapper intact; its policy is already vanilla.
        wrapper.CancelCoop();
        if (!wrapper.InCallback)
        {
            int active = state.ActiveActions.IndexOf(wrapper);
            if (active >= 0) state.ActiveActions[active] = native;
        }
        native.levelName.Value = originalLevel;
        if (!wrapper.EnteredNative) { native.Active = originalActive; native.Entered = originalEntered; native.Finished = originalFinished; }
        state = null; originalActions = null; native = null; wrapper = null; originalLevel = null;
        Status = "restored";
    }
    internal sealed class IntroLoad(LoadLevel native, Func<bool> coopHost, Func<bool> prepare) : FsmStateAction
    {
        bool cancelled;
        public bool EnteredNative { get; private set; }
        public bool InCallback { get; private set; }
        public override void Init(FsmState value) { State = value; } // The started native action retains its initialized cache.
        public void CancelCoop() { cancelled = true; }
        public override void OnEnter()
        {
            InCallback = true;
            try
            {
                bool coop = !cancelled && coopHost != null && coopHost();
                // Failure must not fall through to the birth scene or load an untransferred world.
                if (coop && (prepare == null || !prepare() || cancelled || !coopHost())) { Finish(); return; }
                native.levelName.Value = coop ? "GAME" : "Intro";
                native.Active = native.Entered = true; native.Finished = false; EnteredNative = true;
                native.OnEnter(); Finished = native.Finished;
            }
            finally { InCallback = false; }
        }
        public override void OnUpdate() { if (EnteredNative && !native.Finished) { native.OnUpdate(); Finished = native.Finished; } }
        public override void OnFixedUpdate() { if (EnteredNative && !native.Finished) { native.OnFixedUpdate(); Finished = native.Finished; } }
        public override void OnLateUpdate() { if (EnteredNative && !native.Finished) { native.OnLateUpdate(); Finished = native.Finished; } }
        public override void OnExit() { if (EnteredNative) native.OnExit(); }
    }
}
