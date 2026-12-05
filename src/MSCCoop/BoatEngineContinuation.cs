using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// A boat's successful start is native FSM state, not Rigidbody state. Only the
// new physics writer adopts it, while the whole rig and its force FSMs are frozen.
// Fuel remains exclusively in SharedValueSync; adopting it here would create a
// second fuel delta. No force, fuel consumption or starter roll is synthesized.
sealed class BoatEngineContinuation
{
    const string EngineOn = "MSCCOOP_BOAT_ENGINE_RESUME", EngineOff = "MSCCOOP_BOAT_ENGINE_STOP";
    const string First = "MSCCOOP_BOAT_GEAR_FIRST", Neutral = "MSCCOOP_BOAT_GEAR_NEUTRAL", Reverse = "MSCCOOP_BOAT_GEAR_REVERSE";
    sealed class AddedTransition { public PlayMakerFSM Fsm; public FsmTransition Transition; }
    readonly List<AddedTransition> transitions = new List<AddedTransition>();
    PlayMakerFSM sound, simulation, gears;
    FsmBool started;
    FsmInt selectedGear;
    FsmFloat rpm, soundRpm, rpmMax, throttle, steer, thrust, gearRatio;
    readonly List<FsmFloat> localInputs = new List<FsmFloat>();
    bool requestSent;
    BoatEngineState requested;

    public bool Bind(NetObject root)
    {
        Clear();
        if (root == null || root.Go == null) return false;
        sound = Find(root.Go.transform, "GFX/Audio", "Sound Engine");
        simulation = Find(root.Go.transform, "GFX/Audio/Engine", "Simulation");
        gears = Find(root.Go.transform, "GFX/Motor/Pivot/Gear", "Use");
        if (sound == null || simulation == null || gears == null ||
            !HasState(sound, "Actiave sim") || !HasState(sound, "Wait ignition") ||
            !HasState(gears, "First") || !HasState(gears, "Neutral") || !HasState(gears, "Reverse")) return false;
        started = sound.FsmVariables.FindFsmBool("Start");
        selectedGear = gears.FsmVariables.FindFsmInt("SelectedGear");
        rpm = simulation.FsmVariables.FindFsmFloat("RPM");
        soundRpm = sound.FsmVariables.FindFsmFloat("RPM");
        rpmMax = simulation.FsmVariables.FindFsmFloat("RPMmax");
        throttle = simulation.FsmVariables.FindFsmFloat("Throttle");
        steer = simulation.FsmVariables.FindFsmFloat("Steer");
        thrust = simulation.FsmVariables.FindFsmFloat("Thrust");
        gearRatio = simulation.FsmVariables.FindFsmFloat("Gear");
        if (started == null || selectedGear == null || rpm == null || soundRpm == null ||
            rpmMax == null || throttle == null || steer == null || thrust == null ||
            gearRatio == null) return false;
        if (!Inputs(root.Go.transform, "Throttle", "ThrottleRaw", "Throttle", "RPMmax") ||
            !Inputs(root.Go.transform, "Steering", "SteeringRaw", "Steering") ||
            !Inputs(root.Go.transform, "ThrottleSteer", "Steering", "Steer", "Thrust", "Rotation")) return false;
        return BindTransitions();
    }


    bool BindTransitions()
    {
        var fsms = new[] { sound, sound, gears, gears, gears };
        var events = new[] { EngineOn, EngineOff, First, Neutral, Reverse };
        var states = new[] { "Actiave sim", "Wait ignition", "First", "Neutral", "Reverse" };
        for (int i = 0; i < events.Length; i++)
            foreach (var transition in fsms[i].Fsm.GlobalTransitions)
                if (transition.EventName == events[i]) return false;
        for (int i = 0; i < events.Length; i++)
        {
            fsms[i].AddSharedGlobalTransition(events[i], states[i]);
            foreach (var transition in fsms[i].Fsm.GlobalTransitions)
                if (transition.EventName == events[i]) transitions.Add(new AddedTransition { Fsm = fsms[i], Transition = transition });
        }
        return transitions.Count == events.Length;
    }

    bool Inputs(Transform root, string name, params string[] names)
    {
        var fsm = Find(root, "Controls", name);
        if (fsm == null) return false;
        foreach (var variableName in names)
        {
            var value = fsm.FsmVariables.FindFsmFloat(variableName);
            if (value == null) return false;
            localInputs.Add(value);
        }
        return true;
    }
    static PlayMakerFSM Find(Transform root, string path, string name)
    {
        var node = root.Find(path);
        if (node == null) return null;
        PlayMakerFSM result = null;
        foreach (var fsm in node.GetComponents<PlayMakerFSM>())
            if (fsm != null && fsm.FsmName == name)
            { if (result != null) return null; result = fsm; }
        return result;
    }
    static bool HasState(PlayMakerFSM fsm, string name)
    {
        foreach (var state in fsm.FsmStates) if (state.Name == name) return true;
        return false;
    }

    public BoatEngineState Capture()
    {
        if (sound == null || simulation == null || gears == null) return default(BoatEngineState);
        int gear = selectedGear.Value;
        if (gear < -1 || gear > 1) return new BoatEngineState { Rpm = float.NaN };
        return new BoatEngineState { Started = started.Value, SelectedGear = (sbyte)gear, Rpm = rpm.Value };
    }

    public bool Adopt(BoatEngineState value)
    {
        if (sound == null || simulation == null || gears == null || !BoatRigCodec.ValidEngine(value) ||
            !sound.Fsm.Started || !gears.Fsm.Started) return false;
        // Activating the native Engine GameObject must never run its force or
        // fuel actions before the atomic rig transition has enabled the writer.
        simulation.enabled = false;
        if (requestSent && (requested.Started != value.Started || requested.SelectedGear != value.SelectedGear || requested.Rpm != value.Rpm)) return false;
        if (!requestSent)
        {
            requested = value; requestSent = true;
            SeedInputs(value.Started ? value.Rpm : 0);
            started.Value = value.Started;
            // Enter native states once per authority transaction. In particular,
            // a native no-fuel stop needs its full 0.4-second Reset thrust stage;
            // restarting the event each FixedUpdate would prevent completion.
            gears.SendEvent(value.SelectedGear > 0 ? First : value.SelectedGear < 0 ? Reverse : Neutral);
            sound.SendEvent(value.Started ? EngineOn : EngineOff);
        }
        // Native presentation may wake objects, but a replica or pending writer
        // still cannot run Simulation until BoatRigPhysics restores all writers.
        if (simulation.enabled) simulation.enabled = false;
        // SendEvent normally completes synchronously outside the target FSM.
        // If native startup/breakpoints delay it, keep ALL bodies frozen and
        // retry at a later FixedUpdate rather than enabling a half-restored rig.
        bool engineReady = started.Value
            ? simulation.gameObject.activeSelf && (sound.ActiveStateName == "0-2000rpm" || sound.ActiveStateName == "1000-4000" || sound.ActiveStateName == "Actiave sim")
            : !simulation.gameObject.activeSelf && sound.ActiveStateName == "Wait ignition";
        float expectedRatio = value.SelectedGear > 0 ? -10 : value.SelectedGear < 0 ? 64 : 10000;
        if (!engineReady || selectedGear.Value != value.SelectedGear || gearRatio.Value != expectedRatio) return false;
        SeedInputs(started.Value ? value.Rpm : 0);
        return true;
    }

    public void BeginAdoption() { requestSent = false; requested = default(BoatEngineState); }

    void SeedInputs(float nativeRpm)
    {
        foreach (var input in localInputs) input.Value = 0;
        throttle.Value = steer.Value = thrust.Value = 0;
        rpm.Value = soundRpm.Value = nativeRpm;
        rpmMax.Value = Mathf.Max(400, nativeRpm);
    }

    public void Clear()
    {
        foreach (var added in transitions)
        {
            if (added.Fsm == null) continue;
            var keep = new List<FsmTransition>();
            foreach (var transition in added.Fsm.Fsm.GlobalTransitions)
                if (transition != added.Transition) keep.Add(transition);
            added.Fsm.Fsm.GlobalTransitions = keep.ToArray();
        }
        transitions.Clear();
        sound = simulation = gears = null;
        started = null; selectedGear = null;
        rpm = soundRpm = rpmMax = throttle = steer = thrust = gearRatio = null;
        localInputs.Clear(); BeginAdoption();
    }
}
