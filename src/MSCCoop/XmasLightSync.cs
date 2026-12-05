using System;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCLoader;
using UnityEngine;
namespace MSCCoop;

// One exact native accessory. Replicas replay only its material setters; native
// waits, electrical tests and the battery debit run only on the vehicle writer.
sealed class XmasLightSync
{
    public const string RelativePath = "Interior/xmas lights(xxxxx)";
    static readonly string[] Colours = { "Red", "Green", "Blue", "Yellow" };
    readonly PlayMakerFSM fsm;
    readonly FsmStateAction onMaterial, offMaterial;
    readonly FsmStateAction[][] colourActions;
    readonly FsmState battery;
    readonly FsmStateAction[] batteryOriginal;
    readonly ChargeGuard charge;
    bool replica, wasEnabled;
    byte appliedPhase = byte.MaxValue;
    public string NativeState => fsm == null ? "" : fsm.ActiveStateName;
    public bool NativeEnabled => fsm != null && fsm.enabled;
    public Transform Source => fsm == null ? null : fsm.transform;

    sealed class ChargeGuard(Func<bool> writer, FsmStateAction original) : FsmStateAction
    {
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void OnEnter() { if (writer()) original.OnEnter(); Finish(); }
    }
    XmasLightSync(PlayMakerFSM fsm, Func<bool> writer)
    {
        this.fsm = fsm;
        onMaterial = fsm.GetState("Set material").Actions[0];
        offMaterial = fsm.GetState("Off").Actions[0];
        colourActions = new FsmStateAction[Colours.Length][];
        for (int i = 0; i < Colours.Length; i++)
        {
            var actions = fsm.GetState(Colours[i]).Actions; int first = i == 0 ? 2 : 0;
            colourActions[i] = new[] { actions[first], actions[first + 1] };
        }
        battery = fsm.GetState("Battery"); batteryOriginal = battery.Actions;
        charge = new ChargeGuard(writer, batteryOriginal[0]); charge.Init(battery);
        battery.Actions = new FsmStateAction[] { charge };
        ReplaceActive(battery, batteryOriginal[0], charge);
    }
    public static XmasLightSync TryCreate(GameObject vehicle, Func<bool> writer)
    {
        if (vehicle == null || vehicle.name != "SATSUMA(557kg, 248)" || writer == null) return null;
        var node = vehicle.transform.Find(RelativePath);
        var fsm = node == null ? null : node.gameObject.GetPlayMaker("Blink");
        if (fsm == null) return null;
        if (!fsm.Fsm.Initialized) fsm.Fsm.Init(fsm);
        var off = fsm.GetState("Off"); var on = fsm.GetState("Set material"); var battery = fsm.GetState("Battery");
        if (off?.Actions.Length != 3 || off.Actions[0] is not SetMaterial ||
            on?.Actions.Length != 1 || on.Actions[0] is not SetMaterial ||
            battery?.Actions.Length != 1 || battery.Actions[0] is not SubtractFsmFloat) return null;
        for (int i = 0; i < Colours.Length; i++)
        {
            var state = fsm.GetState(Colours[i]); int first = i == 0 ? 2 : 0;
            if (state?.Actions.Length != first + 3 || state.Actions[first] is not SetProperty ||
                state.Actions[first + 1] is not SetMaterialColor || state.Actions[first + 2] is not Wait) return null;
        }
        return new XmasLightSync(fsm, writer);
    }
    static void ReplaceActive(FsmState state, FsmStateAction before, FsmStateAction after)
    {
        int index = state.ActiveActions.IndexOf(before); if (index < 0) return;
        after.Active = before.Active; after.Entered = before.Entered; after.Finished = before.Finished;
        state.ActiveActions[index] = after;
    }
    public byte Phase
    {
        get
        {
            if (fsm == null) return 0;
            string state = fsm.ActiveStateName;
            for (byte i = 0; i < Colours.Length; i++) if (state == Colours[i]) return (byte)(i + 1);
            // These instantaneous native states retain the preceding/following colour.
            if (state == "Battery") return 4;
            if (state == "Set material") return 1;
            return 0;
        }
    }
    public void SetReplica(bool value)
    {
        if (fsm == null) { replica = false; return; }
        if (replica == value) return;
        replica = value;
        if (value) { wasEnabled = fsm.enabled; fsm.enabled = false; }
        else
        {
            // Resume the native paused cycle with matching presentation. This never
            // enters a native state or executes its Battery/Wait/electricity actions.
            appliedPhase = byte.MaxValue; Apply(Phase, true); fsm.enabled = wasEnabled;
        }
    }
    public void EnforceReplica() { if (replica && fsm != null) fsm.enabled = false; }
    public void Apply(byte phase, bool active)
    {
        if (fsm == null || phase > 4) return;
        if (!active) phase = 0;
        if (phase == appliedPhase) return;
        if (phase == 0) offMaterial.OnEnter();
        else
        {
            onMaterial.OnEnter();
            foreach (var action in colourActions[phase - 1]) action.OnEnter();
        }
        appliedPhase = phase;
    }
    public void Dispose()
    {
        SetReplica(false);
        if (battery.Actions.Length == 1 && battery.Actions[0] == charge) battery.Actions = batteryOriginal;
        ReplaceActive(battery, charge, batteryOriginal[0]);
    }
}
