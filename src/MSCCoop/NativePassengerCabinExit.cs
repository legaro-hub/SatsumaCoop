using System;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace MSCCoop;

// Completes only the native cabin contact that belonged to a finished custom
// passenger seat. Disabling the capsule can lose the native Trigger EXIT.
// Never reset the Crouch FSM, camera, capsule, input, or another body's stop.
sealed class NativePassengerCabinExit
{
    readonly Transform player, vehicle;
    readonly PlayMakerFSM outer, drive, crouch;
    readonly BoxCollider area;
    readonly FsmBool inCar;
    bool sent;
    public string Status { get; private set; }

    public NativePassengerCabinExit(Transform player, Transform vehicle, PlayMakerFSM outer,
        PlayMakerFSM drive, BoxCollider area)
    {
        this.player = player; this.vehicle = vehicle; this.outer = outer;
        this.drive = drive; this.area = area;
        if (player != null)
            foreach (var fsm in player.GetComponents<PlayMakerFSM>())
                if (fsm.FsmName == "Crouch") { crouch = fsm; inCar = fsm.FsmVariables.FindFsmBool("PlayerInCar"); break; }
        Status = "waiting";
    }

    // true means retired, including a newer genuine seat/driver taking control.
    public bool TryComplete(bool customSeated, bool bodyBusy, string currentVehicle, GameObject pov,
        bool anotherCabinContact)
    {
        if (player == null || crouch == null || inCar == null) { Status = "gone"; return true; }
        if (bodyBusy) { Status = "body-busy"; return false; }
        if (customSeated || player.parent != null || !string.IsNullOrEmpty(currentVehicle) ||
            pov != null && !pov.transform.IsChildOf(player)) { Status = "new-body-owner"; return true; }
        if (anotherCabinContact) { Status = "other-cabin"; return false; }
        if (vehicle != null && area != null && !Outside(area, player.GetComponent<CharacterController>()))
        { Status = "inside"; return false; }
        if (drive != null && drive.enabled && drive.gameObject.activeInHierarchy && drive.Fsm.Started &&
            drive.ActiveStateName == "Player in car") { Status = "native-driver"; return false; }

        string reset;
        if (ValidProfile(out reset) && outer.enabled && outer.gameObject.activeInHierarchy && outer.Fsm.Started)
        {
            if (outer.ActiveStateName == "Press return")
            {
                if (!sent) { sent = true; outer.SendEvent("FINISHED"); }
                Status = "native-exit";
                return false; // Native actions may run at the next PlayMaker update.
            }
            if (outer.ActiveStateName == reset || outer.ActiveStateName == "Wait for player")
            {
                if (!inCar.Value) { Status = "native-complete"; return true; }
                // The native reset can be queued; do not outrun its actions.
                if (outer.ActiveStateName == reset) { Status = "native-reset"; return false; }
            }
        }
        // A destroyed/unloaded/disabled cabin cannot deliver its lost EXIT. This is
        // only the exact local native flag after our successful outside custom exit.
        // A live, validated Press return branch above always gets its native cleanup.
        inCar.Value = false;
        Status = "flag-recovered";
        return true;
    }

    internal bool ValidProfile(out string reset)
    {
        reset = "Reset player";
        if (vehicle == null || outer == null || area == null || outer.FsmName != "PlayerTrigger" ||
            area.transform != outer.transform || outer.gameObject.name != "PlayerTrigger") return false;
        string path;
        if (!Profile(vehicle, out path, out reset) || vehicle.Find(path) != outer.transform) return false;
        var entry = outer.Fsm.GetState("Press return"); var end = outer.Fsm.GetState(reset);
        var idle = outer.Fsm.GetState("Wait for player");
        if (entry == null || end == null || idle == null || !Transition(entry, "FINISHED", reset) ||
            !Transition(end, "FINISHED", "Wait for player") || !SetsFlag(entry, true) ||
            !SetsFlag(vehicle.name == "SATSUMA(557kg, 248)" ? idle : end, false)) return false;
        foreach (var action in entry.Actions)
            if (action is TriggerEvent exit && exit.Enabled && (int)exit.trigger == 2 &&
                exit.collideTag.Value == "Player" && exit.sendEvent != null && exit.sendEvent.Name == "FINISHED") return true;
        return false;
    }

    bool SetsFlag(FsmState state, bool value)
    {
        if (state.Actions == null) return false;
        foreach (var action in state.Actions)
            if (action is SetFsmBool set && set.Enabled && !set.everyFrame &&
                !set.fsmName.UseVariable && set.fsmName.Value == "Crouch" &&
                !set.variableName.UseVariable && set.variableName.Value == "PlayerInCar" &&
                !set.setValue.UseVariable && set.setValue.Value == value &&
                outer.Fsm.GetOwnerDefaultTarget(set.gameObject) == player.gameObject) return true;
        return false;
    }


    internal static bool MatchesBinding(Transform vehicle, PlayMakerFSM outer, PlayMakerFSM drive,
        BoxCollider area, Transform head)
    {
        string path, reset;
        return Profile(vehicle, out path, out reset) && outer != null && drive != null && area != null && head != null &&
            outer.FsmName == "PlayerTrigger" && drive.FsmName == "PlayerTrigger" &&
            outer.gameObject.name == "PlayerTrigger" && drive.gameObject.name == "DriveTrigger" &&
            area.transform == outer.transform && vehicle.Find(path) == outer.transform &&
            (vehicle.name == "BOAT" ? vehicle.Find("GFX/Triggers/DriveTrigger") : outer.transform.Find("DriveTrigger")) ==
                drive.transform && head.IsChildOf(vehicle);
    }

    static bool Profile(Transform vehicle, out string path, out string reset)
    {
        path = null; reset = "Reset player";
        if (vehicle == null) return false;
        switch (vehicle.name)
        {
            case "SATSUMA(557kg, 248)": path = "PlayerTrigger"; reset = "Player reset"; break;
            case "HAYOSIKO(1500kg, 250)": case "FERNDALE(1630kg)":
            case "RCO_RUSCKO12(270)": case "GIFU(750/450psi)": path = "LOD/PlayerTrigger"; break;
            case "BOAT": path = "GFX/Triggers/PlayerTrigger"; break;
            default: return false;
        }
        return true;
    }

    // Collider.bounds becomes empty when native rendering LOD disables its object.
    // Host validation uses the same authored BoxCollider under its actual transforms.
    internal static bool TryAreaWorldY(BoxCollider area, out float low, out float high)
    {
        low = float.PositiveInfinity; high = float.NegativeInfinity;
        if (area == null || !Finite(area.center) || !Finite(area.size) ||
            area.size.x <= 0 || area.size.y <= 0 || area.size.z <= 0) return false;
        var half = area.size * .5f;
        for (int i = 0; i < 8; i++)
        {
            var p = area.center + new Vector3((i & 1) == 0 ? -half.x : half.x,
                (i & 2) == 0 ? -half.y : half.y, (i & 4) == 0 ? -half.z : half.z);
            p = area.transform.TransformPoint(p);
            if (!Finite(p)) return false;
            low = Math.Min(low, p.y); high = Math.Max(high, p.y);
        }
        return high > low;
    }

    static bool Transition(FsmState state, string ev, string target)
    {
        if (state.Transitions == null) return false;
        foreach (var transition in state.Transitions)
            if (transition.FsmEvent != null && transition.FsmEvent.Name == ev && transition.ToState == target) return true;
        return false;
    }

    // Test the actual capsule shape even when its original enabled flag was false.
    // Transform its enclosing box into the native area frame; disjoint boxes prove
    // outside. Touching/overlap stays native and cannot prematurely clear InCar.
    internal static bool Outside(BoxCollider area, CharacterController controller)
    {
        if (area == null || controller == null) return false;
        float radius = controller.radius, halfY = Math.Max(controller.height * .5f, radius);
        if (!Finite(radius) || !Finite(halfY) || radius <= 0 || !Finite(area.center) || !Finite(area.size) ||
            area.size.x <= 0 || area.size.y <= 0 || area.size.z <= 0) return false;
        var half = new Vector3(radius, halfY, radius);
        var low = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var high = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        for (int i = 0; i < 8; i++)
        {
            var p = controller.center + new Vector3((i & 1) == 0 ? -half.x : half.x,
                (i & 2) == 0 ? -half.y : half.y, (i & 4) == 0 ? -half.z : half.z);
            p = area.transform.InverseTransformPoint(controller.transform.TransformPoint(p));
            if (!Finite(p)) return false;
            low = Vector3.Min(low, p); high = Vector3.Max(high, p);
        }
        var a = area.center - area.size * .5f; var b = area.center + area.size * .5f;
        return high.x < a.x || low.x > b.x || high.y < a.y || low.y > b.y || high.z < a.z || low.z > b.z;
    }
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
}
