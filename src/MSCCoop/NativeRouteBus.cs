using System;
using System.Collections.Generic;
using UnityEngine;
namespace MSCCoop;

// Only the scheduled native route bus is host-simulated. Passenger triggers, audio and
// distance-based visual LOD remain local. No other NPC_CARS vehicle is opted into physics sync.
sealed class NativeRouteBus
{
    internal const string RootPath = "NPC_CARS/BUS";
    static readonly string[] MotionKeys = {
        "#Steering", "#Throttle", "#Shifting",
        "NavigationAI#Navigation", "NavigationAI#Brakezones", "NavigationAI#StopBus",
        "NavigationAI#Passing", "NavigationAI#PassCheck", "NavigationAI#Raycast",
        "Route#Start", "Route#Angrytimer", "Route#DrivingIssue"
    };
    sealed class Saved { public Behaviour Component; public bool Enabled; }
    readonly List<Saved> saved = new();
    NetObject bus;
    bool replica;
    public NetObject Object => bus;
    internal static bool OwnerAllowed(bool hostControlled, byte owner, bool held) => !hostControlled || owner == 0 && held;
    internal static bool IsRootPath(string path) => string.Equals(path, RootPath, StringComparison.Ordinal);
    internal static bool IsMotionKey(string key) => Array.IndexOf(MotionKeys, key) >= 0;
    internal static bool IsRoot(GameObject go) => go != null && go.name == "BUS" && go.transform.parent != null &&
        go.transform.parent.name == "NPC_CARS" && go.transform.parent.parent == null &&
        go.GetComponent<Rigidbody>() != null && go.GetComponent<CarDynamics>() != null;
    public void Bind(ObjectRegistry registry, bool isHost)
    {
        Clear();
        foreach (var obj in registry.Objects) if (obj.HostControlled) { bus = obj; break; }
        if (bus == null || isHost) return;
        replica = true;
        Save(bus.Go.GetComponent<CarDynamics>());
        foreach (var key in MotionKeys)
        {
            int split = key.IndexOf('#'); string path = key.Substring(0, split), name = key.Substring(split + 1);
            var t = path.Length == 0 ? bus.Go.transform : bus.Go.transform.Find(path);
            if (t == null) continue;
            foreach (var fsm in t.GetComponents<PlayMakerFSM>()) if (fsm.FsmName == name) Save(fsm);
        }
        Enforce();
    }
    void Save(Behaviour component)
    {
        if (component == null) return;
        foreach (var item in saved) if (item.Component == component) return;
        saved.Add(new Saved { Component = component, Enabled = component.enabled });
    }
    public void Enforce()
    {
        if (!replica) return;
        foreach (var item in saved) if (item.Component != null && item.Component.enabled) item.Component.enabled = false;
    }
    public void Clear()
    {
        foreach (var item in saved) if (item.Component != null) item.Component.enabled = item.Enabled;
        saved.Clear(); bus = null; replica = false;
    }
}
