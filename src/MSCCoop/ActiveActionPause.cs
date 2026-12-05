using HutongGames.PlayMaker;
namespace MSCCoop;
// The shipped PlayMaker keeps an active list independent from FsmState.Actions and ignores
// Enabled in OnUpdate. Pause only the exact cached action; never finish the owning state.
sealed class ActiveActionPause
{
    sealed class Hold : FsmStateAction { }
    readonly FsmState state;
    readonly FsmStateAction original, hold;
    readonly bool active, finished;
    ActiveActionPause(FsmState state, FsmStateAction original, int index)
    {
        this.state = state; this.original = original;
        active = original.Active; finished = original.Finished;
        hold = new Hold { Enabled = true, Finished = false, Active = true };
        state.ActiveActions[index] = hold;
    }
    internal static ActiveActionPause Pause(FsmState state, FsmStateAction action)
    {
        if (state == null || action == null) return null;
        int index = state.ActiveActions.IndexOf(action);
        return index < 0 ? null : new ActiveActionPause(state, action, index);
    }
    internal void Restore()
    {
        int index = state.ActiveActions.IndexOf(hold);
        if (index < 0) return;
        original.Finished = finished; original.Active = active;
        state.ActiveActions[index] = original;
    }
}
