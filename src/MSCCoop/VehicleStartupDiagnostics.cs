using System;
using System.Globalization;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// Command-only observations. Never initialize/re-enter an FSM or change engine,
// input, ownership, physics or save state while inspecting a stalled vehicle.
static class VehicleStartupDiagnostics
{
    static readonly string[] BoolNames = { "ACC", "Starting", "MotorOn", "ShutOff", "AutoClutch", "Clutch", "InWater", "Glowplug" };
    static readonly string[] FloatNames = { "FuelLevel", "PlugHeat", "StartTime", "Clutch", "ClutchInput", "Glowplug" };

    public static void Write(TextWriter writer, ObjectSync objects, ObjectRegistry registry, Session session)
    {
        if (writer == null) throw new ArgumentNullException("writer");
        writer.WriteLine("VSTART\tversion=1\tlevel=" + Text(Application.loadedLevelName) +
            "\tloading=" + Application.isLoadingLevel + "\ttimeScale=" + Number(Time.timeScale));
        if (session == null) writer.WriteLine("VSTART_SESSION\tmissing");
        else
        {
            writer.WriteLine("VSTART_SESSION\tstate=" + session.State + "\thost=" + session.IsHost +
                "\tlocal=" + session.LocalSlot + "\tholdGameMessages=" + session.HoldGameMessages +
                "\tpeers=" + session.Connections.Count);
            foreach (var peer in session.Connections)
                writer.WriteLine("VSTART_PEER\tslot=" + peer.Slot + "\testablished=" + peer.Established +
                    "\tloading=" + peer.Loading + "\tlastReceived=" + peer.LastReceived.ToString("R", CultureInfo.InvariantCulture));
        }
        if (registry == null) { writer.WriteLine("VSTART_REGISTRY\tmissing"); return; }
        foreach (var obj in registry.Objects)
        {
            if (obj == null || obj.Go == null || !obj.IsVehicle && obj.Go.name != "BOAT") continue;
            // Read the current native component; do not populate ObjectSync's body cache.
            var body = obj.Go.GetComponent<Rigidbody>();
            var vehicle = obj.Vehicle;
            writer.WriteLine("VSTART_VEHICLE\tid=" + obj.Id.ToString("x8") + "\tkey=" + Text(obj.Key) +
                "\tname=" + Text(obj.Go.name) + "\tactive=" + obj.Go.activeInHierarchy +
                "\twriter=" + (objects == null ? "missing" : objects.EffectivePhysicsWriter(obj).ToString(CultureInfo.InvariantCulture)) +
                "\tready=" + (objects == null ? "missing" : objects.IsPhysicsWriterReady(obj).ToString()) +
                "\towner=" + obj.Owner.Owner + "\theld=" + obj.Owner.Held + "\tepoch=" + obj.Owner.Seq +
                "\tpending=" + obj.Pending + "\tproxy=" + obj.Proxy +
                "\tkinematic=" + (body == null ? "missing" : body.isKinematic.ToString()) +
                "\tconstraints=" + (body == null ? "missing" : body.constraints.ToString()) +
                "\tsavedKinematic=" + obj.GameKinematic);
            foreach (var joint in obj.Go.GetComponents<Joint>())
                writer.WriteLine("VSTART_JOINT\tid=" + obj.Id.ToString("x8") + "\ttype=" + joint.GetType().Name +
                    "\tconnected=" + (joint.connectedBody == null ? "WORLD" : Text(joint.connectedBody.gameObject.name)) +
                    "\tanchor=" + Vector(joint.anchor) + "\tconnectedAnchor=" + Vector(joint.connectedAnchor) +
                    "\tbreakForce=" + Number(joint.breakForce) + "\tbreakTorque=" + Number(joint.breakTorque));
            var drive = vehicle == null ? null : vehicle.Drivetrain;
            if (drive == null) writer.WriteLine("VSTART_ENGINE\tid=" + obj.Id.ToString("x8") + "\tmissing");
            else writer.WriteLine("VSTART_ENGINE\tid=" + obj.Id.ToString("x8") + "\tenabled=" + drive.enabled +
                "\tstartEngine=" + drive.startEngine + "\trpm=" + Number(drive.rpm) + "\tgear=" + drive.gear +
                "\tengineFrictionFactor=" + Number(drive.engineFrictionFactor) + "\tautoClutch=" + drive.autoClutch);
            var control = vehicle == null ? null : vehicle.Controller;
            if (control == null) writer.WriteLine("VSTART_CONTROLLER\tid=" + obj.Id.ToString("x8") + "\tmissing");
            else writer.WriteLine("VSTART_CONTROLLER\tid=" + obj.Id.ToString("x8") + "\tenabled=" + control.enabled +
                "\tstartEngineInput=" + control.startEngineInput + "\tclutchInput=" + Number(control.clutchInput));
            if (obj.Go.name == "SATSUMA(557kg, 248)")
            {
                WriteFsm(writer, obj, "", "Setup");
                WriteAssemblyFreeze(writer, obj);
            }
            else WriteFsm(writer, obj, "", "LOD");
            if (obj.Go.name != "KEKMET(350-400psi)") continue;
            WriteFsm(writer, obj, "Simulation/Starter", "Starter");
            WriteFsm(writer, obj, "Simulation/Starter", "StartHelp");
            WriteFsm(writer, obj, "LOD/Dashboard/Ignition", "Use");
            var globals = PlayMakerGlobals.Instance.Variables;
            var rpm = globals.FindFsmFloat("RPMvalmet");
            writer.WriteLine("VSTART_GLOBAL\tRPMvalmet=" + (rpm == null ? "missing" : Number(rpm.Value)));
        }
    }

    static void WriteFsm(TextWriter writer, NetObject obj, string path, string name)
    {
        var node = path.Length == 0 ? obj.Go.transform : obj.Go.transform.Find(path);
        PlayMakerFSM found = null;
        if (node != null) foreach (var fsm in node.GetComponents<PlayMakerFSM>())
            if (fsm.FsmName == name) { found = fsm; break; }
        string prefix = "VSTART_FSM\tid=" + obj.Id.ToString("x8") + "\tpath=" + path + "\tname=" + name;
        if (found == null) { writer.WriteLine(prefix + "\tmissing"); return; }
        writer.WriteLine(prefix + "\tenabled=" + found.enabled + "\tactive=" + found.gameObject.activeInHierarchy +
            "\tstarted=" + (found.Fsm == null ? "missing" : found.Fsm.Started.ToString()) + "\tstate=" + Text(found.ActiveStateName));
        if (found.Fsm == null) return;
        var variables = found.FsmVariables;
        foreach (var key in BoolNames)
        {
            var value = variables.FindFsmBool(key);
            if (value != null) writer.WriteLine("VSTART_VAR\tpath=" + path + "\tfsm=" + name + "\tbool=" + key + "\tvalue=" + value.Value);
        }
        foreach (var key in FloatNames)
        {
            var value = variables.FindFsmFloat(key);
            if (value != null) writer.WriteLine("VSTART_VAR\tpath=" + path + "\tfsm=" + name + "\tfloat=" + key + "\tvalue=" + Number(value.Value));
        }
    }

    static void WriteAssemblyFreeze(TextWriter writer, NetObject obj)
    {
        foreach (var fsm in obj.Go.GetComponentsInChildren<PlayMakerFSM>(true))
        {
            if (fsm.FsmName != "Assembly") continue;
            string state = fsm.ActiveStateName;
            if (state != "Freeze car" && state != "Set joint" && state != "Wait 2" && state != "Assemble 2" && state != "Unfreeze car") continue;
            string path = fsm.transform.name;
            for (var parent = fsm.transform.parent; parent != null && parent != obj.Go.transform; parent = parent.parent)
                path = parent.name + "/" + path;
            writer.WriteLine("VSTART_ASSEMBLY\tid=" + obj.Id.ToString("x8") + "\tpath=" + Text(path) +
                "\tenabled=" + fsm.enabled + "\tactive=" + fsm.gameObject.activeInHierarchy +
                "\tstarted=" + (fsm.Fsm == null ? "missing" : fsm.Fsm.Started.ToString()) + "\tstate=" + Text(state));
        }
    }

    static string Number(float value) => value.ToString("R", CultureInfo.InvariantCulture);
    static string Vector(Vector3 value) => Number(value.x) + "," + Number(value.y) + "," + Number(value.z);
    static string Text(string value) => (value ?? "").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
}
