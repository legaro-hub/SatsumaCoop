using System;
using System.Collections.Generic;
using System.Reflection;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace MSCCoop;

// Three native disposal triggers inspect a fixed prefix of a colliding item's name.
// A shorter name is unknown garbage, and must not leave the action throwing every Update.
sealed class NativeGarbageNameGuard
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    static FieldInfo Field<T>(Type owner, string name)
    {
        var field = owner.GetField(name, Flags);
        return field != null && !field.IsStatic && field.FieldType == typeof(T) ? field : null;
    }
    static readonly FieldInfo ComponentFsm = Field<Fsm>(typeof(PlayMakerFSM), "fsm"),
        Initialized = Field<bool>(typeof(Fsm), "initialized"), FsmName = Field<string>(typeof(Fsm), "name"), States = Field<FsmState[]>(typeof(Fsm), "states"),
        StateFsm = Field<Fsm>(typeof(FsmState), "fsm"), Actions = Field<FsmStateAction[]>(typeof(FsmState), "actions"),
        StateActive = Field<bool>(typeof(FsmState), "active"),
        Callbacks = Field<List<FsmStateAction>>(typeof(FsmState), "activeActions"),
        Pointer = Field<FsmStateAction>(typeof(FsmState), "activeAction"), PointerIndex = Field<int>(typeof(FsmState), "activeActionIndex");
    static readonly bool Supported = ComponentFsm != null && Initialized != null && FsmName != null && States != null &&
        StateFsm != null && Actions != null && StateActive != null && Callbacks != null && Pointer != null && PointerIndex != null;
    sealed class Pending
    {
        public PlayMakerFSM Component;
        public int Count;
    }
    sealed class Binding
    {
        public PlayMakerFSM Component;
        public FsmState State;
        public GetStringLeft Original;
        public SafePrefix Replacement;
    }
    sealed class SafePrefix : GetStringLeft
    {
        readonly NativeGarbageNameGuard owner;
        public SafePrefix(NativeGarbageNameGuard value, GetStringLeft original)
        {
            owner = value;
            stringVariable = original.stringVariable; charCount = original.charCount;
            storeResult = original.storeResult; everyFrame = original.everyFrame;
            Enabled = original.Enabled; Active = original.Active; Entered = original.Entered; Finished = original.Finished;
        }
        bool UnknownName()
        {
            var value = stringVariable.Value;
            if (value != null && value.Length >= charCount.Value) return false;
            storeResult.Value = string.Empty; owner.ShortNames++; Finish(); return true;
        }
        public override void OnEnter() { if (!UnknownName()) base.OnEnter(); }
        public override void OnUpdate() { if (!UnknownName()) base.OnUpdate(); }
    }
    readonly List<Pending> pending = new();
    readonly List<Binding> bindings = new();
    public int Bound => bindings.Count;
    public int PendingCount => pending.Count;
    public int Rejected { get; private set; }
    public long ShortNames { get; private set; }

    static int Profile(string path)
    {
        if (path == "ITEMS/garbage barrel(itemx)/Fire/GarbageTrigger") return 0;
        if (path == "YARD/Building/LOD/komposti/GarbageTrigger") return 1;
        return path == "LANDFILL/DisposalPit/GarbageTrigger" ? 2 : -1;
    }
    static string ScenePath(PlayMakerFSM component)
    {
        if (component.gameObject.hideFlags != HideFlags.None) return null;
        var root = component.transform.root;
        if (root.gameObject.hideFlags != HideFlags.None || root.gameObject.activeSelf && !root.gameObject.activeInHierarchy) return null;
        string path = ""; int depth = 0;
        for (var at = component.transform; at != null; at = at.parent)
        {
            if (++depth > 8) return null;
            path = path.Length == 0 ? at.name : at.name + "/" + path;
        }
        return path;
    }
    public void OnGameReady()
    {
        Clear(); Rejected = 0; ShortNames = 0;
        if (!Supported) return;
        var found = new PlayMakerFSM[3]; var duplicates = new bool[3];
        var components = Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM));
        if (components.Length > 32768) { Rejected++; return; }
        foreach (var value in components)
        {
            var component = value as PlayMakerFSM;
            if (component == null) continue;
            int profile = Profile(ScenePath(component)); if (profile < 0) continue;
            var raw = ComponentFsm.GetValue(component) as Fsm;
            if (raw == null || (string)FsmName.GetValue(raw) != "Logic") continue;
            if (found[profile] != null && !ReferenceEquals(found[profile], component)) duplicates[profile] = true;
            else found[profile] = component;
        }
        for (int i = 0; i < found.Length; i++)
            if (duplicates[i]) Rejected++;
            else if (found[i] != null) pending.Add(new Pending { Component = found[i], Count = i == 1 ? 6 : 5 });
        Update();
    }
    public void Update()
    {
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            var value = pending[i];
            if (value.Component == null) { pending.RemoveAt(i); continue; }
            int result = TryBind(value);
            if (result == 0) continue;
            if (result < 0) Rejected++;
            pending.RemoveAt(i);
        }
    }
    static bool Alias(FsmString value, string name) => value != null && value.UseVariable && value.Name == name;
    static bool Route(FsmState state, string ev, string target)
    {
        foreach (var route in state.Transitions)
            if (route != null && route.FsmEvent != null && route.FsmEvent.Name == ev && route.ToState == target) return true;
        return false;
    }
    int TryBind(Pending pendingValue)
    {
        var raw = ComponentFsm.GetValue(pendingValue.Component) as Fsm;
        if (raw == null) return 0;
        if ((string)FsmName.GetValue(raw) != "Logic") return -1;
        if (!(bool)Initialized.GetValue(raw)) return 0;
        var states = States.GetValue(raw) as FsmState[];
        if (states == null || states.Length > 16) return -1;
        FsmState state = null;
        foreach (var candidate in states)
            if (candidate != null && candidate.Name == "State 2") { if (state != null) return -1; state = candidate; }
        if (state == null || !ReferenceEquals(StateFsm.GetValue(state), raw)) return -1;
        var actions = Actions.GetValue(state) as FsmStateAction[];
        if (actions == null) return 0; // Native loading owns cold caches.
        int expected = pendingValue.Count == 6 ? 5 : 9;
        if (actions.Length != expected || state.IsSequence || state.Transitions == null || state.Transitions.Length != 2 ||
            !Route(state, "PROCEED", "Check if hand") || !Route(state, "FINISHED", "Reset")) return -1;
        var name = actions[0] as GetName; var prefix = actions[1] as GetStringLeft;
        if (name == null || name.GetType() != typeof(GetName) || !name.Enabled || name.everyFrame || name.gameObject == null ||
            !name.gameObject.UseVariable || name.gameObject.Name != "Object" || !Alias(name.storeName, "Name") ||
            prefix == null || prefix.GetType() != typeof(GetStringLeft) || !prefix.Enabled || prefix.everyFrame ||
            !ReferenceEquals(prefix.stringVariable, name.storeName) || !Alias(prefix.storeResult, "Name2") ||
            prefix.charCount == null || prefix.charCount.UseVariable || prefix.charCount.Value != pendingValue.Count) return -1;
        string[] literals = pendingValue.Count == 6 ? new[] { "charre", "spoile", "rotten" } :
            new[] { "empty", "spoil", "battery(Clone)", "fire extinguisher(itemx)", "oil filter(Clone)", "spark plug(Clone)", "light bulb(Clone)" };
        for (int i = 2; i < actions.Length; i++)
        {
            var compare = actions[i] as StringCompare;
            bool fullName = pendingValue.Count == 5 && i >= 4;
            if (compare == null || compare.GetType() != typeof(StringCompare) || !compare.Enabled || compare.everyFrame ||
                !ReferenceEquals(compare.stringVariable, fullName ? name.storeName : prefix.storeResult) ||
                compare.compareTo == null || compare.compareTo.UseVariable || compare.compareTo.Value != literals[i - 2] ||
                compare.equalEvent == null || compare.equalEvent.Name != "PROCEED" ||
                compare.notEqualEvent != null && !string.IsNullOrEmpty(compare.notEqualEvent.Name)) return -1;
        }
        var callbacks = Callbacks.GetValue(state) as List<FsmStateAction>;
        if (callbacks != null)
        {
            if (callbacks.Count > actions.Length) return -1;
            for (int i = 0; i < callbacks.Count; i++)
            {
                if (Array.IndexOf(actions, callbacks[i]) < 0) return -1;
                for (int j = 0; j < i; j++) if (ReferenceEquals(callbacks[i], callbacks[j])) return -1;
            }
        }
        var pointer = Pointer.GetValue(state) as FsmStateAction;
        if (pointer != null)
        {
            int member = Array.IndexOf(actions, pointer), index = (int)PointerIndex.GetValue(state);
            // Native OnExit revisits entered actions without changing activeActionIndex.
            if (member < 0 || index < 0 || index >= actions.Length || (bool)StateActive.GetValue(state) && index != member) return -1;
        }
        var replacement = new SafePrefix(this, prefix);
        var changed = (FsmStateAction[])actions.Clone(); changed[1] = replacement;
        Actions.SetValue(state, changed);
        if (callbacks != null)
            for (int i = 0; i < callbacks.Count; i++) if (ReferenceEquals(callbacks[i], prefix)) callbacks[i] = replacement;
        if (ReferenceEquals(pointer, prefix)) Pointer.SetValue(state, replacement);
        bindings.Add(new Binding { Component = pendingValue.Component, State = state, Original = prefix, Replacement = replacement });
        return 1;
    }
    public void Clear()
    {
        foreach (var binding in bindings)
        {
            if (binding.Component == null) continue;
            var state = binding.State; var replacement = binding.Replacement; var original = binding.Original;
            var actions = Actions.GetValue(state) as FsmStateAction[];
            if (actions != null && Array.IndexOf(actions, replacement) >= 0)
            {
                var restored = (FsmStateAction[])actions.Clone();
                for (int i = 0; i < restored.Length; i++) if (ReferenceEquals(restored[i], replacement)) restored[i] = original;
                Actions.SetValue(state, restored);
            }
            var callbacks = Callbacks.GetValue(state) as List<FsmStateAction>;
            if (callbacks != null)
                for (int i = 0; i < callbacks.Count; i++) if (ReferenceEquals(callbacks[i], replacement)) callbacks[i] = original;
            if (ReferenceEquals(Pointer.GetValue(state), replacement)) Pointer.SetValue(state, original);
            original.Active = replacement.Active; original.Finished = replacement.Finished; original.Entered = replacement.Entered;
        }
        bindings.Clear(); pending.Clear();
    }
}
