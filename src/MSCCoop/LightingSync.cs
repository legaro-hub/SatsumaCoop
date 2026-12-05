using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;
using MSCLoader;

namespace MSCCoop;

// Exact native light controls. Send absolute terminal choices through FsmSync,
// preserving native electricity, bulbs, fuses, rendering and local LOD logic.
sealed class LightingSync(ObjectRegistry registry)
{
    sealed class Profile
    {
        public PlayMakerFSM Fsm;
        public string[] States;
        public FsmBool Flag;
        public FsmInt Selection;
        public GameObject Lights;
    }
    sealed class ReplacedAction { public FsmState State; public int Index; public FsmStateAction Original, Replacement; }
    readonly List<ReplacedAction> shortcuts = new();
    sealed class OwnMoped(PlayMakerFSM fsm, StringCompare original, Transform vehicle) : FsmStateAction
    {
        public override void Init(FsmState state) { base.Init(state); original.Init(state); }
        public override void OnEnter()
        {
            var pov = PlayMakerGlobals.Instance.Variables.FindFsmGameObject("POV")?.Value;
            if (vehicle == null || pov == null || !pov.transform.IsChildOf(vehicle)) fsm.SendEvent("FINISHED");
            else original.OnEnter();
            Finish();
        }
    }
    readonly Dictionary<PlayMakerFSM, Profile> profiles = new();
    public int Count => profiles.Count;
    public void Clear()
    {
        foreach (var saved in shortcuts)
            if (saved.State.Actions != null && saved.Index < saved.State.Actions.Length && saved.State.Actions[saved.Index] == saved.Replacement)
                saved.State.Actions[saved.Index] = saved.Original;
        shortcuts.Clear(); profiles.Clear();
    }
    public bool Register(PlayMakerFSM fsm, Action<PlayMakerFSM, string[]> hook, Action<PlayMakerFSM, int> changed)
    {
        if (fsm == null || fsm.FsmName != "Use") return false;
        if (profiles.ContainsKey(fsm)) return true;
        string name = fsm.gameObject.name;
        string key = registry.FsmKey(fsm) ?? "";
        bool house = key.StartsWith("s:YARD/Building/Dynamics/LightSwitches/", StringComparison.Ordinal) ||
            key == "s:JOBS/HouseDrunkNew/LOD1/LIGHT/switch_drunkhouse#Use";
        bool flashlight = key == "s:ITEMS/flashlight(itemx)#Use";
        bool control = house || flashlight || name == "Lights" || name == "LightModes" || name == "ButtonLights" ||
            name == "KnobWorkLights" || name == "ButtonInteriorLight" || name == "InteriorLight" ||
            name == "Use" && fsm.transform.parent != null && fsm.transform.parent.name == "InteriorLight";
        if (!control) return false;
        // Inactive dashboards must be initialized before installing actions/events,
        // so their first native Start cannot replace an already registered hook.
        if (!fsm.Fsm.Initialized) fsm.Fsm.Init(fsm);
        var profile = new Profile { Fsm = fsm };
        if (flashlight)
        {
            profile.Flag = fsm.FsmVariables.FindFsmBool("On");
            if (profile.Flag == null || fsm.GetState("Open") == null || fsm.GetState("Close") == null) return false;
            profile.States = new[] { "Open", "Close" };
            AlignBool(fsm, "Open", profile.Flag, true); AlignBool(fsm, "Close", profile.Flag, false);
        }
        else if (house)
        {
            profile.Flag = fsm.FsmVariables.FindFsmBool("Switch");
            profile.Lights = fsm.FsmVariables.FindFsmGameObject("Lights")?.Value;
            if (profile.Flag == null || profile.Lights == null || fsm.GetState("ON") == null || fsm.GetState("OFF") == null) return false;
            profile.States = new[] { "ON", "OFF" };
            AlignBool(fsm, "ON", profile.Flag, true); AlignBool(fsm, "OFF", profile.Flag, false);
        }
        else if (fsm.GetState("Off") != null && fsm.GetState("Shorts") != null)
        {
            bool longs = fsm.GetState("Longs") != null;
            profile.States = longs ? new[] { "Off", "Shorts", "Longs" } : new[] { "Off", "Shorts" };
            profile.Selection = fsm.FsmVariables.FindFsmInt("Selection");
            if (profile.Selection != null)
                for (int i = 0; i < profile.States.Length; i++)
                { int selection = i; var value = profile.Selection; fsm.FsmInject(profile.States[i], () => value.Value = selection, index: 0); }
            profile.Flag = fsm.FsmVariables.FindFsmBool("LightsOn");
            if (profile.Flag != null) { AlignBool(fsm, "Off", profile.Flag, false); AlignBool(fsm, "Shorts", profile.Flag, true); }
        }
        else if (fsm.GetState("ON") != null && fsm.GetState("OFF") != null && fsm.FsmVariables.FindFsmBool("On") != null)
        {
            profile.Flag = fsm.FsmVariables.FindFsmBool("On"); profile.States = new[] { "ON", "OFF" };
            AlignBool(fsm, "ON", profile.Flag, true); AlignBool(fsm, "OFF", profile.Flag, false);
        }
        else if (fsm.GetState("On") != null && fsm.GetState("Off") != null && fsm.FsmVariables.FindFsmBool("On") != null)
        {
            profile.Flag = fsm.FsmVariables.FindFsmBool("On"); profile.States = new[] { "On", "Off" };
            AlignBool(fsm, "On", profile.Flag, true); AlignBool(fsm, "Off", profile.Flag, false);
        }
        else if (fsm.FsmVariables.FindFsmBool("LightON") != null && fsm.GetState("State 3") != null)
        {
            profile.Flag = fsm.FsmVariables.FindFsmBool("LightON");
            if (fsm.GetState("Light") != null && fsm.GetState("State 1") != null)
            {
                profile.States = new[] { "State 1", "State 3" };
                var flag = profile.Flag;
                // The normal click flips LightON in Flip 2, then enters Light;
                // replay the two native absolute setter states instead of a flip.
                fsm.FsmInject("Light", () => changed(fsm, flag.Value ? 0 : 1), index: 0);
            }
            else if (name == "InteriorLight" && fsm.GetState("State 2") != null)
                profile.States = new[] { "State 2", "State 3" };
            else return false;
        }
        else return false;
        var vehicle = fsm.transform.root;
        if (vehicle.name == "JONNEZ ES(Clone)" || vehicle.name == "JONNEZ ES COOP 2" || vehicle.name == "JONNEZ ES COOP 3")
        {
            var shortcut = fsm.GetState("State 1");
            if (shortcut != null && shortcut.Actions.Length == 2 && shortcut.Actions[0] is StringCompare compare &&
                compare.stringVariable.Name == "PlayerCurrentVehicle" && compare.compareTo.Value == "Jonnez")
            {
                var replacement = new OwnMoped(fsm, compare, vehicle); replacement.Init(shortcut);
                shortcuts.Add(new ReplacedAction { State = shortcut, Index = 0, Original = compare, Replacement = replacement });
                shortcut.Actions[0] = replacement;
            }
        }
        profiles.Add(fsm, profile); hook(fsm, profile.States); return true;
    }
    static void AlignBool(PlayMakerFSM fsm, string state, FsmBool flag, bool value) => fsm.FsmInject(state, () => flag.Value = value, index: 0);
    public void Dump(TextWriter writer)
    {
        writer.WriteLine("fsmId\tkey\tstate\tflag\tselection\tlightGroupActive\tlightCount\tenabledLights\tactiveLights");
        foreach (var profile in profiles.Values)
        {
            var fsm = profile.Fsm; if (fsm == null) continue;
            registry.TryGetFsmId(fsm, out var id);
            Transform root = profile.Lights != null ? profile.Lights.transform : fsm.transform.root;
            var lights = root.GetComponentsInChildren<Light>(true); int enabled = 0, active = 0;
            foreach (var light in lights) { if (light.enabled) enabled++; if (light.enabled && light.gameObject.activeInHierarchy) active++; }
            writer.WriteLine(id + "\t" + registry.FsmKey(fsm) + "\t" + fsm.ActiveStateName + "\t" +
                (profile.Flag == null ? "" : profile.Flag.Value.ToString()) + "\t" + (profile.Selection == null ? "" : profile.Selection.Value.ToString()) + "\t" +
                (profile.Lights == null ? "" : profile.Lights.activeSelf.ToString()) + "\t" + lights.Length + "\t" + enabled + "\t" + active);
        }
    }
}
