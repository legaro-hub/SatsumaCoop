using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Selects the physical item for the one LOCAL native helmet animation. It never
// sets PlayerHelmet, the visor or another player's HUD. The native Logic FSM is
// still responsible for its original equip/remove animation and protection.
// The caller must arbitrate wear first and intercept the world Use action before
// its EQUIP event; making three world objects alone does not select a helmet.
sealed class NativeHelmetBinding
{
    public const string LogicPath = "PLAYER/Pivot/AnimPivot/Camera/FPSCamera/FPSCamera/Helmet";
    const string RemoveEvent = "SATSUMACOOP_HELMET_REMOVE";
    readonly PlayMakerFSM logic;
    readonly FsmGameObject selected;
    readonly FsmBool localWorn;
    readonly GameObject[] helmets;

    NativeHelmetBinding(PlayMakerFSM logic, FsmGameObject selected, FsmBool localWorn, GameObject[] helmets)
    {
        this.logic = logic; this.selected = selected; this.localWorn = localWorn; this.helmets = (GameObject[])helmets.Clone();
        logic.AddSharedGlobalTransition(RemoveEvent, "Anim off1");
    }

    public HelmetId Selected
    {
        get
        {
            for (int i = 0; i < helmets.Length; i++) if (selected.Value == helmets[i]) return (HelmetId)(i + 1);
            return HelmetId.None;
        }
    }
    public bool Ready => logic != null && logic.enabled && logic.gameObject.activeInHierarchy &&
        logic.Fsm.Started && logic.ActiveStateName == "Wait" && !localWorn.Value;

    public static bool TryBind(PlayMakerFSM logic, GameObject[] physical, FsmBool localPlayerHelmet,
        out NativeHelmetBinding binding, out string reason)
    {
        binding = null; reason = "";
        if (logic == null || !logic.Fsm.Initialized || !logic.Fsm.Started || logic.FsmName != "Logic" ||
            PathOf(logic.transform) != LogicPath)
        { reason = "Не найдена активная штатная Logic шлема"; return false; }
        if (physical == null || physical.Length != HelmetCatalogue.Count || localPlayerHelmet == null ||
            localPlayerHelmet.Name != "PlayerHelmet")
        { reason = "Неполный каталог трёх физических шлемов или локальное состояние"; return false; }
        for (int i = 0; i < physical.Length; i++)
        {
            if (!PhysicalProfile(physical[i])) { reason = "Не совпал физический профиль шлема " + (i + 1); return false; }
            for (int j = 0; j < i; j++) if (physical[i] == physical[j])
            { reason = "Два ID указывают на один физический шлем"; return false; }
        }
        var target = logic.FsmVariables.FindFsmGameObject("Helmet");
        if (target == null || target.Value != physical[0] || !LogicProfile(logic))
        { reason = "Штатный профиль Logic или исходная ссылка Helmet изменены"; return false; }
        binding = new NativeHelmetBinding(logic, target, localPlayerHelmet, physical);
        return true;
    }

    // Must run before the accepted local native EQUIP action. A pending removal
    // or an equip animation must retain its selected item until native Wait.
    public bool TrySelectForEquip(HelmetId id)
    {
        if (!HelmetCatalogue.ValidId(id) || !Ready || Selected == HelmetId.None || !PhysicalProfile(helmets[(int)id - 1])) return false;
        selected.Value = helmets[(int)id - 1];
        return true;
    }
    // Do not redirect a live native remove animation to a different world item.
    public bool TryRestoreDefault()
    {
        if (!Ready || Selected == HelmetId.None || helmets[0] == null) return false;
        selected.Value = helmets[0]; return true;
    }
    public bool TryStartEquip(HelmetId id)
    {
        if (!TrySelectForEquip(id)) return false;
        logic.SendEvent("EQUIP"); return true;
    }
    public bool TryStartRemove()
    {
        if (logic == null || !logic.enabled || !logic.gameObject.activeInHierarchy || !logic.Fsm.Started || Selected == HelmetId.None) return false;
        string state = logic.ActiveStateName;
        if (state != "Helmet ON" && state != "State 1" && state != "State 2") return false;
        // OFF is only a transition in State 1. After an authoritative removal
        // (save/death/disconnect), enter the verified SAME native removal path
        // from the two other worn states, preserving its original actions.
        logic.SendEvent(RemoveEvent); return true;
    }
    public void DetachNativeGate()
    {
        if (logic == null) return;
        var keep = new List<FsmTransition>();
        foreach (var transition in logic.Fsm.GlobalTransitions) if (transition.EventName != RemoveEvent) keep.Add(transition);
        logic.Fsm.GlobalTransitions = keep.ToArray();
    }

    static bool PhysicalProfile(GameObject item)
    {
        if (item == null || item.GetComponent<Rigidbody>() == null || item.GetComponent<MeshCollider>() == null) return false;
        var shell = item.transform.Find("helmet_shell"); var lining = item.transform.Find("helmet_lining");
        var visor = item.transform.Find("VisorPivot/helmet_visor");
        return MeshProfile(shell) && MeshProfile(lining) && MeshProfile(visor);
    }
    static bool MeshProfile(Transform part) => part != null && part.GetComponent<MeshFilter>()?.sharedMesh != null &&
        part.GetComponent<MeshRenderer>() != null;
    static string PathOf(Transform item)
    {
        string path = item.name;
        for (var parent = item.parent; parent != null; parent = parent.parent) path = parent.name + "/" + path;
        return path;
    }

    static bool Actions(PlayMakerFSM fsm, string state, params string[] names)
    {
        var found = fsm.GetState(state);
        if (found == null || found.Actions == null || found.Actions.Length != names.Length) return false;
        for (int i = 0; i < names.Length; i++)
            if (found.Actions[i] == null || !found.Actions[i].Enabled || found.Actions[i].GetType().FullName !=
                (names[i] == "MasterAudioPlaySound" ? names[i] : "HutongGames.PlayMaker.Actions." + names[i])) return false;
        return true;
    }
    static bool Transition(PlayMakerFSM fsm, string state, params string[] pairs)
    {
        var found = fsm.GetState(state);
        if (found == null || found.Transitions == null || found.Transitions.Length * 2 != pairs.Length) return false;
        for (int i = 0; i < found.Transitions.Length; i++)
            if (found.Transitions[i] == null || found.Transitions[i].EventName != pairs[i * 2] || found.Transitions[i].ToState != pairs[i * 2 + 1]) return false;
        return true;
    }
    static bool Variable(FsmOwnerDefault owner, string name) => owner != null && owner.OwnerOption == OwnerDefaultOption.SpecifyGameObject &&
        owner.GameObject != null && owner.GameObject.UseVariable && owner.GameObject.Name == name;
    static bool Flag(FsmStateAction action, string name, bool value)
    {
        var set = action as SetBoolValue;
        return set != null && set.boolVariable != null && set.boolVariable.UseVariable && set.boolVariable.Name == name &&
            set.boolValue != null && !set.boolValue.UseVariable && set.boolValue.Value == value;
    }
    static bool LogicProfile(PlayMakerFSM fsm)
    {
        if (fsm.FsmStates == null || fsm.FsmStates.Length != 10 || fsm.Fsm.GlobalTransitions == null || fsm.Fsm.GlobalTransitions.Length != 1 ||
            fsm.Fsm.GlobalTransitions[0] == null || fsm.Fsm.GlobalTransitions[0].EventName != "HELMETON" || fsm.Fsm.GlobalTransitions[0].ToState != "Equip") return false;
        if (!Actions(fsm, "Wait", "ActivateGameObject") || !Transition(fsm, "Wait", "EQUIP", "Anim1") ||
            !Actions(fsm, "Anim1", "MasterAudioPlaySound", "ActivateGameObject", "Wait") || !Transition(fsm, "Anim1", "FINISHED", "Disable helmet") ||
            !Actions(fsm, "Disable helmet", "SetParent", "ActivateGameObject", "SendEventByName", "Wait") || !Transition(fsm, "Disable helmet", "FINISHED", "Stop anim1") ||
            !Actions(fsm, "Stop anim1", "SetProperty", "ActivateGameObject", "SetParent", "ActivateGameObject", "Wait") || !Transition(fsm, "Stop anim1", "FINISHED", "Equip") ||
            !Actions(fsm, "Equip", "SetProperty", "SetParent", "ActivateGameObject", "ActivateGameObject", "SetBoolValue") || !Transition(fsm, "Equip", "FINISHED", "Helmet ON") ||
            !Actions(fsm, "Helmet ON", "SetStringValue", "AudioMixerSetFloatValue", "SetBoolValue", "GetRotation", "FloatCompare") || !Transition(fsm, "Helmet ON", "FINISHED", "State 1", "BEEHIT", "State 2") ||
            !Actions(fsm, "State 1", "SetStringValue", "AudioMixerSetFloatValue", "SetBoolValue", "GetRotation", "FloatCompare", "GetButtonDown") || !Transition(fsm, "State 1", "FINISHED", "Helmet ON", "OFF", "Anim off1") ||
            !Actions(fsm, "State 2", "SetFsmBool", "ActivateGameObject") || !Transition(fsm, "State 2", "FINISHED", "Helmet ON") ||
            !Actions(fsm, "Anim off1", "MasterAudioPlaySound", "SetStringValue", "SetBoolValue", "SetBoolValue", "ActivateGameObject", "Wait") || !Transition(fsm, "Anim off1", "FINISHED", "Anim off2") ||
            !Actions(fsm, "Anim off2", "ActivateGameObject", "AudioMixerSetFloatValue", "SetParent", "ActivateGameObject", "SetVelocity", "ActivateGameObject", "SetProperty", "Wait") || !Transition(fsm, "Anim off2", "FINISHED", "Wait")) return false;
        var disable = fsm.GetState("Disable helmet").Actions;
        var stop = fsm.GetState("Stop anim1").Actions;
        var equip = fsm.GetState("Equip").Actions;
        var off = fsm.GetState("Anim off2").Actions;
        return Variable(((SetParent)disable[0]).gameObject, "Helmet") && Variable(((ActivateGameObject)disable[1]).gameObject, "Helmet") &&
            Variable(((SetParent)stop[2]).gameObject, "Helmet") && Variable(((SetParent)equip[1]).gameObject, "Helmet") &&
            Variable(((ActivateGameObject)equip[2]).gameObject, "Flies") && Variable(((ActivateGameObject)equip[3]).gameObject, "Helmet") &&
            Flag(equip[4], "PlayerHelmet", true) && Flag(fsm.GetState("Anim off1").Actions[3], "PlayerHelmet", false) &&
            Variable(((SetParent)off[2]).gameObject, "Helmet") && Variable(((ActivateGameObject)off[3]).gameObject, "Helmet") &&
            Variable(((SetVelocity)off[4]).gameObject, "Helmet") && Variable(((ActivateGameObject)off[5]).gameObject, "Flies");
    }
}
