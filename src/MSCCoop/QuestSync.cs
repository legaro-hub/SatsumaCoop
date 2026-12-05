using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Deliberately finite coverage: native sewage, firewood, grandma, farm, moving,
// uncle and Fleetari flags. Only host controllers advance jobs. The packet never
// accepts paths, variable names or arbitrary PlayMaker events from a peer.
sealed class QuestSync(ObjectRegistry registry)
{
    public Func<byte, float, bool> CreditPlayer { get; set; }
    public Func<byte, bool> ActorAlive { get; set; }
    public Func<byte, Vector3?> ActorWorldPosition { get; set; }
    const MessageType StateType = (MessageType)68;
    const MessageType IntentType = (MessageType)69;
    const string PayEvent = "SATSUMACOOP_QUEST_COLLECT";
    const int MaxFields = 128;
    const double SnapshotInterval = 0.25;
    const double MaximumPoseAge = 6;
    sealed class Spec(string path, string fsm, string name, byte kind, float min, float max)
    {
        public readonly string Path = path, Fsm = fsm, Name = name;
        public readonly byte Kind = kind;
        public readonly float Min = min, Max = max;
    }
    static readonly Spec[] Specs =
    {
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Drunk", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Drunkangry", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Ferndale", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "FleetariRally", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "FleetariShit", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "FuelStolen", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Moving", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Mummo1", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Mummo2", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Mummo3Church", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "OrderReady", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "RepairReady", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Shit1", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Shit2", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Shit3", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Shit4", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Shit5", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "SuskiAway", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "SuskiLarge", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Tohvakka1", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Tohvakka2", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Uncle", 0, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/Telephone/Logic/PhoneLogic", "Ring", "Wood1", 0, 0f, 1f),
        new Spec("Systems/PhoneBills", "Data", "PhonePaid", 0, 0f, 1f),
        new Spec("JOBS/HouseShit1/WasteWell_2000litre/Shit/Level1/ShitLevelTrigger", "Level", "Called", 0, 0f, 1f),
        new Spec("JOBS/HouseShit1/WasteWell_2000litre/Shit/Level1/ShitLevelTrigger", "Level", "ShitLevel", 2, -10000f, 10000f),
        new Spec("JOBS/HouseShit2/WasteWell_2000litre/Shit/Level2/ShitLevelTrigger", "Level", "Called", 0, 0f, 1f),
        new Spec("JOBS/HouseShit2/WasteWell_2000litre/Shit/Level2/ShitLevelTrigger", "Level", "ShitLevel", 2, -10000f, 10000f),
        new Spec("JOBS/HouseShit3/WasteWell_2000litre/Shit/Level3/ShitLevelTrigger", "Level", "Called", 0, 0f, 1f),
        new Spec("JOBS/HouseShit3/WasteWell_2000litre/Shit/Level3/ShitLevelTrigger", "Level", "ShitLevel", 2, -10000f, 10000f),
        new Spec("JOBS/HouseShit4/WasteWell_2000litre/Shit/Level4/ShitLevelTrigger", "Level", "Called", 0, 0f, 1f),
        new Spec("JOBS/HouseShit4/WasteWell_2000litre/Shit/Level4/ShitLevelTrigger", "Level", "ShitLevel", 2, -10000f, 10000f),
        new Spec("JOBS/HouseShit5/WasteWell_2000litre/Shit/Level5/ShitLevelTrigger", "Level", "Called", 0, 0f, 1f),
        new Spec("JOBS/HouseShit5/WasteWell_2000litre/Shit/Level5/ShitLevelTrigger", "Level", "ShitLevel", 2, -10000f, 10000f),
        new Spec("JOBS/HouseWood1", "Logic", "Order", 0, 0f, 1f),
        new Spec("JOBS/HouseWood1", "Logic", "WaitTime", 2, 0f, 10000000f),
        new Spec("JOBS/Mummola", "Logic", "OrderFish", 0, 0f, 1f),
        new Spec("JOBS/Mummola", "Logic", "OrderGroceries", 0, 0f, 1f),
        new Spec("JOBS/Mummola", "Logic", "Bonus", 0, 0f, 1f),
        new Spec("JOBS/Mummola", "Logic", "Dead", 0, 0f, 1f),
        new Spec("JOBS/Mummola", "Logic", "WaitTime", 2, 0f, 10000000f),
        new Spec("REPAIRSHOP/BoozeJob", "Job", "BoozeJob", 0, 0f, 1f),
        new Spec("REPAIRSHOP/BoozeJob", "Job", "BoozeJobDone", 0, 0f, 1f),
        new Spec("REPAIRSHOP/BoozeJob", "Job", "BoozeJobSpeak", 0, 0f, 1f),
        new Spec("JOBS/Farm/Job", "Data", "JobDone", 0, 0f, 1f),
        new Spec("JOBS/Farm/Job", "Data", "JobStage", 1, -1f, 1000f),
        new Spec("JOBS/Farm/Job", "Data", "WaitTime", 2, 0f, 10000000f),
        new Spec("JOBS/HouseDrunk/Moving", "Data", "MovingJob", 0, 0f, 1f),
        new Spec("JOBS/HouseDrunk/Moving", "Data", "MovingJobStage", 1, -1f, 1000f),
        new Spec("JOBS/HouseDrunk/Moving", "Data", "WaitTime", 2, 0f, 10000000f),
        new Spec("YARD/UNCLE/Home/UncleHome", "Logic", "Key", 1, -1f, 1000f),
        new Spec("YARD/UNCLE/Home/UncleHome", "Logic", "Stage", 1, -1f, 1000f),
        new Spec("KILJUGUY/HikerPivot/JokkeHiker2", "Logic", "Activate", 0, 0f, 1f),
        new Spec("KILJUGUY/HikerPivot/JokkeHiker2", "Logic", "Called", 0, 0f, 1f),
        new Spec("KILJUGUY/HikerPivot/JokkeHiker2", "Logic", "Paid", 0, 0f, 1f),
        new Spec("KILJUGUY/HikerPivot/JokkeHiker2", "Logic", "DrunkStage", 1, -1f, 1000f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/Wood1", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/BoozeJob", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/GrandmaFood", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/GrandmaFish", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/HouseDrunk/Moving/Stuff", "", "activeSelf", 3, 0f, 1f),
        new Spec("INSPECTION/BoozeJobTrigger", "", "activeSelf", 3, 0f, 1f),
        new Spec("Sheets/ServiceBrochure/PriceDiscount", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/Shit1", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/Shit2", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/Shit3", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/Shit4", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/Shit5", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/HouseShit4/LOD/ShitNPC/ShitMan4/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("JOBS/HouseShit4/LOD/ShitNPC/ShitMan4/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/HouseDrunk/Moving/JokkeHiker1/Pivot/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("JOBS/HouseDrunk/Moving/JokkeHiker1/Pivot/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/Farm/Farmer/Walker/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("JOBS/Farm/Farmer/Walker/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/HouseShit2/LOD/ShitNPC/ShitMan2/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("JOBS/HouseShit2/LOD/ShitNPC/ShitMan2/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/UNCLE/UncleWalking/Uncle/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("YARD/UNCLE/UncleWalking/Uncle/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/HouseWood1/LOD/NPC/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("JOBS/HouseWood1/LOD/NPC/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/HouseShit1/LOD/ShitNPC/ShitMan1/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("JOBS/HouseShit1/LOD/ShitNPC/ShitMan1/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/Mummola/LOD/GrannyTalking/Granny/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("JOBS/Mummola/LOD/GrannyTalking/Granny/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/HouseShit5/LOD/ShitNPC/ShitMan5/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("JOBS/HouseShit5/LOD/ShitNPC/ShitMan5/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("JOBS/HouseShit3/LOD/ShitNPC/ShitMan3/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("JOBS/HouseShit3/LOD/ShitNPC/ShitMan3/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("KILJUGUY/HikerPivot/JokkeHiker2/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("KILJUGUY/HikerPivot/JokkeHiker2/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/Haybale", "", "activeSelf", 3, 0f, 1f),
        new Spec("YARD/Building/LIVINGROOM/LOD_livingroom/MAP/Darts/Combine", "", "activeSelf", 3, 0f, 1f),
        new Spec("REPAIRSHOP/JunkYardJob", "Distance", "JunkCar1Delivered", 0, 0f, 1f),
        new Spec("REPAIRSHOP/JunkYardJob", "Distance", "JunkCar2Delivered", 0, 0f, 1f),
        new Spec("REPAIRSHOP/JunkYardJob", "Distance", "JunkCar3Delivered", 0, 0f, 1f),
        new Spec("REPAIRSHOP/JunkYardJob", "Distance", "JunkCar4Delivered", 0, 0f, 1f),
        new Spec("REPAIRSHOP/JunkYardJob/PayMoney", "Use", "Money", 2, 0f, 100000f),
        new Spec("REPAIRSHOP/JunkYardJob/PayMoney", "", "activeSelf", 3, 0f, 1f),
    };
    static readonly string[] Controllers =
    {
        "JOBS/HouseWood1#Logic",
        "REPAIRSHOP/JunkYardJob#Distance",
        "JOBS/Mummola#Logic",
        "REPAIRSHOP/BoozeJob#Job",
        "JOBS/Farm/Job#Data",
        "JOBS/HouseDrunk/Moving#Data",
        "YARD/UNCLE/Home/UncleHome#Logic",
        "KILJUGUY/HikerPivot/JokkeHiker2#Logic",
        "JOBS/HouseShit1/WasteWell_2000litre/Shit/Level1/ShitLevelTrigger#Level",
        "JOBS/HouseShit2/WasteWell_2000litre/Shit/Level2/ShitLevelTrigger#Level",
        "JOBS/HouseShit3/WasteWell_2000litre/Shit/Level3/ShitLevelTrigger#Level",
        "JOBS/HouseShit4/WasteWell_2000litre/Shit/Level4/ShitLevelTrigger#Level",
        "JOBS/HouseShit5/WasteWell_2000litre/Shit/Level5/ShitLevelTrigger#Level",
    };
    static readonly string[] PaymentPaths =
    {
        "REPAIRSHOP/JunkYardJob/PayMoney",
        "JOBS/HouseShit4/LOD/ShitNPC/ShitMan4/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney",
        "JOBS/HouseDrunk/Moving/JokkeHiker1/Pivot/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney",
        "JOBS/Farm/Farmer/Walker/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney",
        "JOBS/HouseShit2/LOD/ShitNPC/ShitMan2/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney",
        "YARD/UNCLE/UncleWalking/Uncle/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney",
        "JOBS/HouseWood1/LOD/NPC/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney",
        "JOBS/HouseShit1/LOD/ShitNPC/ShitMan1/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney",
        "JOBS/Mummola/LOD/GrannyTalking/Granny/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney",
        "JOBS/HouseShit5/LOD/ShitNPC/ShitMan5/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney",
        "JOBS/HouseShit3/LOD/ShitNPC/ShitMan3/skeleton/pelvis/RotationPivot/spine_middle/spine_upper/collar_left/shoulder_left/arm_left/hand_left/finger_left/PayMoney",
        "KILJUGUY/HikerPivot/JokkeHiker2/Char/skeleton/pelvis/spine_middle/spine_upper/collar_right/shoulder_right/arm_right/hand_right/PayMoney",
    };
    sealed class Binding
    {
        public byte Id;
        public GameObject Object;
        public FsmBool Bool;
        public FsmInt Int;
        public FsmFloat Float;
        public float Read() => Bool != null ? (Bool.Value ? 1f : 0f) : Int != null ? Int.Value : Float != null ? Float.Value : Object.activeSelf ? 1f : 0f;
        public void Set(float value)
        {
            if (Bool != null) Bool.Value = value != 0;
            else if (Int != null) Int.Value = (int)value;
            else if (Float != null) Float.Value = value;
            else if (Object != null && Object.activeSelf != (value != 0)) Object.SetActive(value != 0);
        }
    }
    sealed class ControllerFlag { public PlayMakerFSM Fsm; public bool Enabled; }
    sealed class ActionFlag { public FsmStateAction Action; public bool Enabled; }
    sealed class Payment
    {
        public uint Id;
        public PlayMakerFSM Fsm;
        public FsmFloat Money;
        public string Entry;
        public bool Busy, Taxable;
    }
    readonly QuestIncomeReceipts income = new();
    FsmFloat netIncome;
    readonly List<Binding> bindings = new();
    readonly Dictionary<byte, Binding> byField = new();
    readonly List<ControllerFlag> disabled = new();
    readonly List<ActionFlag> disabledActions = new();
    readonly Dictionary<uint, Payment> payments = new();
    readonly HashSet<PlayMakerFSM> hookedPayments = new();
    readonly Dictionary<ulong, uint> lastIntent = new();
    readonly double[] poseObservedAt = new double[Protocol.MaxPlayers];
    readonly ulong[] observedPlayerIds = new ulong[Protocol.MaxPlayers];
    Session session;
    bool ready;
    uint revision, receivedRevision, intentSequence;
    double nextSnapshot, nextIntent;
    public int BoundFields => bindings.Count;
    public int PaymentPoints => payments.Count;
    public int Missing { get; private set; }
    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int AcceptedIntents { get; private set; }
    public int Rejected { get; private set; }
    bool Active => ready && session != null && session.State == SessionState.Connected;

    public void Attach(Session newSession)
    {
        Detach();
        session = newSession;
        income.Attach(newSession);
        if (session != null) { session.MessageReceived += OnMessage; session.PlayerLeft += OnPlayerLeft; }
    }
    public void Detach()
    {
        if (session != null) { session.MessageReceived -= OnMessage; session.PlayerLeft -= OnPlayerLeft; }
        ReleaseScene();
        income.Detach();
        session = null;
        revision = receivedRevision = intentSequence = 0;
        lastIntent.Clear();
    }
    public void OnLevelLoaded() => ReleaseScene();
    void ReleaseScene()
    {
        ready = false;
        netIncome = null;
        ClearActorPoses();
        lastIntent.Clear();
        foreach (var flag in disabledActions) flag.Action.Enabled = flag.Enabled;
        disabledActions.Clear();
        foreach (var flag in disabled) if (flag.Fsm != null) flag.Fsm.enabled = flag.Enabled;
        disabled.Clear();
        bindings.Clear();
        byField.Clear();
        payments.Clear();
        nextSnapshot = nextIntent = 0;
        receivedRevision = 0;
    }
    static string NativePath(Transform t)
    {
        var name = t.name;
        while (t.parent != null) { t = t.parent; name = t.name + "/" + name; }
        return name;
    }
    public void OnGameReady()
    {
        ReleaseScene();
        if (session == null) return;
        Missing = 0;
        netIncome = PlayMakerGlobals.Instance.Variables.FindFsmFloat("PlayerNetIncome");
        income.ReadLocalIncome = () => netIncome == null ? float.NaN : netIncome.Value;
        income.WriteLocalIncome = value => netIncome.Value = value;
        var sceneObjects = new Dictionary<string, GameObject>();
        var fsms = new Dictionary<string, PlayMakerFSM>();
        // Resources includes sleeping LODs, unlike GameObject.Find. Exact paths in
        // Specs cannot name a prefab or another arbitrary object from the wire.
        foreach (var t in Resources.FindObjectsOfTypeAll<Transform>())
        {
            var path = NativePath(t);
            if (!sceneObjects.ContainsKey(path)) sceneObjects[path] = t.gameObject;
        }
        foreach (var fsm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
        {
            var key = NativePath(fsm.transform) + "#" + fsm.FsmName;
            if (!fsms.ContainsKey(key)) fsms[key] = fsm;
        }
        // Some native NPCs are reparented during Start (the farmer moves to HUMANS).
        // The registry retains their original stable scene identity.
        foreach (var fsm in registry.Fsms)
        {
            if (fsm == null) continue;
            string stable = registry.FsmKey(fsm);
            if (stable == null || !stable.StartsWith("s:", StringComparison.Ordinal)) continue;
            stable = stable.Substring(2); int split = stable.LastIndexOf('#');
            if (split <= 0) continue;
            fsms[stable] = fsm;
            sceneObjects[stable.Substring(0, split)] = fsm.gameObject;
        }
        for (byte i = 0; i < Specs.Length; i++)
        {
            var spec = Specs[i];
            if (SepticSync.OwnsLevel(spec.Path, spec.Fsm, spec.Name)) continue;
            if (!sceneObjects.TryGetValue(spec.Path, out var go)) { Missing++; continue; }
            var binding = new Binding { Id = i, Object = go };
            if (spec.Kind != 3)
            {
                if (!fsms.TryGetValue(spec.Path + "#" + spec.Fsm, out var fsm)) { Missing++; continue; }
                if (spec.Kind == 0) binding.Bool = fsm.FsmVariables.FindFsmBool(spec.Name);
                else if (spec.Kind == 1) binding.Int = fsm.FsmVariables.FindFsmInt(spec.Name);
                else binding.Float = fsm.FsmVariables.FindFsmFloat(spec.Name);
                if (binding.Bool == null && binding.Int == null && binding.Float == null) { Missing++; continue; }
            }
            bindings.Add(binding);
            byField[i] = binding;
        }
        if (!session.IsHost)
        {
            foreach (var key in Controllers)
            {
                if (!fsms.TryGetValue(key, out var fsm)) continue;
                disabled.Add(new ControllerFlag { Fsm = fsm, Enabled = fsm.enabled });
                fsm.enabled = false;
            }
        }
        foreach (var path in PaymentPaths)
        {
            if (!fsms.TryGetValue(path + "#Use", out var fsm) || !registry.TryGetFsmId(fsm, out var id)) { Missing++; continue; }
            var money = fsm.FsmVariables.FindFsmFloat("Money");
            var button = fsm.GetState("Wait button");
            string entry = null;
            if (button != null)
                foreach (var transition in button.Transitions)
                    if (transition.EventName == "USE") entry = transition.ToState;
            if (money == null || entry == null || fsm.GetState(entry) == null) { Missing++; continue; }
            var point = new Payment { Id = id, Fsm = fsm, Money = money, Entry = entry };
            payments[id] = point;
            if (hookedPayments.Add(fsm)) fsm.AddSharedGlobalTransition(PayEvent, entry);
            // Both native mouse paths use the same host transaction; observers never receive cash.
            foreach (var action in button.Actions)
                if (action.GetType().Name == "GetMouseButtonDown") Disable(action);
            // Native entry/animation remains original, but neither an observer nor the host
            // of a guest collector may add personal cash/taxable income as a side effect.
            foreach (var state in fsm.FsmStates)
                foreach (var action in state.Actions)
                    if (action is FloatAdd add && add.floatVariable != null)
                    {
                        if (add.floatVariable.Name == "PlayerNetIncome") { point.Taxable = true; Disable(action); }
                        else if (add.floatVariable.Name == "PlayerMoney") Disable(action);
                    }
            if (!session.IsHost)
            {
                var calc = fsm.GetState("State 2");
                if (calc != null)
                    foreach (var action in calc.Actions)
                    {
                        var type = action.GetType().Name;
                        if (type == "RandomInt" || type == "ConvertIntToFloat" || type == "FloatMultiply") Disable(action);
                    }
            }
        }
        ready = true;
        if (Missing > 0) ModConsole.Warning("Кооператив: не найдены " + Missing + " точек заданий. Эти точки не синхронизируются.");
    }
    void Disable(FsmStateAction action)
    {
        disabledActions.Add(new ActionFlag { Action = action, Enabled = action.Enabled });
        action.Enabled = false;
    }
    public void Update()
    {
        if (!Active) return;
        income.Update();
        foreach (var point in payments.Values)
            if (point.Money.Value <= 0 || !point.Fsm.gameObject.activeSelf) point.Busy = false;
        if (session.IsHost)
        {
            if (session.Now >= nextSnapshot) { nextSnapshot = session.Now + SnapshotInterval; SendState(); }
        }
        if (Cursor.lockState != CursorLockMode.Locked || !Input.GetMouseButtonDown(0)) return;
        foreach (var point in payments.Values)
        {
            if (point.Fsm != null && point.Fsm.enabled && point.Fsm.gameObject.activeInHierarchy && point.Fsm.ActiveStateName == "Wait button")
            { RequestPayment(point.Id); break; }
        }
    }
    public bool RequestPayment(uint fsmId)
    {
        if (!Active || !payments.TryGetValue(fsmId, out var point)) return false;
        if (session.IsHost) return Collect(point, session.LocalSlot, null);
        if (session.Now < nextIntent || point.Money.Value <= 0 || !point.Fsm.gameObject.activeInHierarchy) return false;
        nextIntent = session.Now + 0.3;
        intentSequence++;
        if (intentSequence == 0) intentSequence++;
        var w = session.BeginMessage(IntentType);
        w.WriteByte(1); // only CollectPayment is currently allowed
        w.WriteUInt(intentSequence);
        w.WriteUInt(fsmId);
        return session.Send(session.HostConnection, Channel.Control);
    }
    bool Collect(Payment point, byte actor, Connection from)
    {
        var amount = point.Money.Value;
        if (point.Busy || point.Fsm == null || !CanCollect(point, actor, from) || !point.Fsm.enabled || !point.Fsm.gameObject.activeInHierarchy || !point.Fsm.Fsm.Started ||
            float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0 || amount > 100000 ||
            (point.Fsm.ActiveStateName != "Wait player" && point.Fsm.ActiveStateName != "Wait button")) return false;
        point.Busy = true;
        QuestIncomeReceipts.Ticket incomeTicket = null;
        if (point.Taxable && !income.TryReserve(actor, amount, out incomeTicket)) { point.Busy = false; return false; }
        bool credited = false;
        try
        {
            if (CreditPlayer == null || !CreditPlayer(actor, amount)) { income.Cancel(incomeTicket); point.Busy = false; return false; }
            credited = true;
            if (incomeTicket != null) income.Commit(incomeTicket);
            // Native entry removes the offered cash; only its collector was credited.
            point.Fsm.SendEvent(PayEvent);
            AcceptedIntents++;
            nextSnapshot = 0;
            return true;
        }
        // A successful wallet credit consumes this offer even if native cleanup throws.
        catch { if (!credited) { income.Cancel(incomeTicket); point.Busy = false; } throw; }
    }
    void ClearActorPoses()
    {
        for (int i = 0; i < poseObservedAt.Length; i++) { poseObservedAt[i] = double.NaN; observedPlayerIds[i] = 0; }
    }
    void OnPlayerLeft(PlayerInfo player)
    {
        if (player == null || player.Slot >= poseObservedAt.Length) return;
        poseObservedAt[player.Slot] = double.NaN;
        observedPlayerIds[player.Slot] = 0;
        lastIntent.Remove(player.Id);
    }
    public void ObserveActorPose(byte actor, Vector3 position, float yaw, bool inVehicle)
    {
        if (!Active || actor >= Protocol.MaxPlayers || session.Players[actor] == null ||
            !Finite(position.x) || !Finite(position.y) || !Finite(position.z) || !Finite(yaw) ||
            double.IsNaN(session.Now) || double.IsInfinity(session.Now)) return;
        poseObservedAt[actor] = session.Now;
        observedPlayerIds[actor] = session.Players[actor].Id;
    }
    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    // Pure policy, shared by local collection and authenticated remote requests.
    // The actor comes from the current Connection, never from a packet field.
    internal static bool EligibleActor(Session current, Connection from, byte actor, bool alive, double poseAge, Vec3 position, Vec3 cash)
    {
        if (current == null || current.State != SessionState.Connected || !current.IsHost || current.HoldGameMessages ||
            actor >= Protocol.MaxPlayers || current.Players[actor] == null || !alive ||
            double.IsNaN(poseAge) || double.IsInfinity(poseAge) || poseAge < 0 || poseAge > MaximumPoseAge ||
            !Finite(position.X) || !Finite(position.Y) || !Finite(position.Z) || !Finite(cash.X) || !Finite(cash.Y) || !Finite(cash.Z)) return false;
        if (from == null)
        {
            if (actor != current.LocalSlot) return false;
        }
        else if (!from.Established || from.Loading || from.Slot != actor || !current.Connections.Contains(from) ||
            current.Players[actor].Id != from.Id) return false;
        double x = (double)position.X - cash.X, y = (double)position.Y - cash.Y, z = (double)position.Z - cash.Z;
        return x * x + y * y + z * z <= 9;
    }
    bool CanCollect(Payment point, byte actor, Connection from)
    {
        if (actor >= Protocol.MaxPlayers || session.Players[actor] == null || observedPlayerIds[actor] != session.Players[actor].Id ||
            ActorAlive == null || ActorWorldPosition == null) return false;
        try
        {
            var position = ActorWorldPosition(actor);
            if (!position.HasValue) return false;
            var p = position.Value;
            var cash = point.Fsm.transform.position;
            return EligibleActor(session, from, actor, ActorAlive(actor), session.Now - poseObservedAt[actor],
                new Vec3(p.x, p.y, p.z), new Vec3(cash.x, cash.y, cash.z));
        }
        catch { return false; }
    }
    static bool ValidValue(byte id, float value)
    {
        if (id >= Specs.Length || float.IsNaN(value) || float.IsInfinity(value)) return false;
        var spec = Specs[id];
        if (value < spec.Min || value > spec.Max) return false;
        return spec.Kind == 2 || value == (int)value;
    }
    // Entire bounded packet is parsed before any live game value is written.
    // Public for the offline protocol test harness; it has no Unity side effects.
    public static bool TryReadSnapshot(BitReader r, out uint packetRevision, out byte[] ids, out float[] values)
    {
        packetRevision = r.ReadUInt();
        var count = r.ReadByte();
        ids = null;
        values = null;
        if (r.Overflow || packetRevision == 0 || count == 0 || count > MaxFields || count > Specs.Length || r.RemainingBits < count * 40) return false;
        var parsedIds = new byte[count];
        var parsedValues = new float[count];
        var seen = new bool[Specs.Length];
        for (var i = 0; i < count; i++)
        {
            var id = r.ReadByte();
            var value = r.ReadFloat();
            if (r.Overflow || !ValidValue(id, value) || seen[id]) return false;
            seen[id] = true;
            parsedIds[i] = id;
            parsedValues[i] = value;
        }
        if (r.Overflow || r.RemainingBits > 7) return false;
        ids = parsedIds;
        values = parsedValues;
        return true;
    }
    void SendState()
    {
        var valid = new List<Binding>();
        foreach (var binding in bindings)
            if (binding.Object != null && ValidValue(binding.Id, binding.Read())) valid.Add(binding);
        if (valid.Count == 0 || valid.Count > MaxFields) return;
        revision++;
        if (revision == 0) revision++;
        var w = session.BeginMessage(StateType);
        w.WriteUInt(revision);
        w.WriteByte((byte)valid.Count);
        foreach (var binding in valid) { w.WriteByte(binding.Id); w.WriteFloat(binding.Read()); }
        session.Broadcast(Channel.Control);
        Sent++;
    }
    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (!Active) return;
        if (type == StateType)
        {
            if (session.IsHost || from != session.HostConnection) { Rejected++; return; }
            if (!TryReadSnapshot(r, out var incomingRevision, out var ids, out var values) || unchecked((int)(incomingRevision - receivedRevision)) <= 0) { Rejected++; return; }
            receivedRevision = incomingRevision;
            for (var i = 0; i < ids.Length; i++)
                if (byField.TryGetValue(ids[i], out var binding) && binding.Object != null) binding.Set(values[i]);
            Applied++;
        }
        else if (type == IntentType)
        {
            var kind = r.ReadByte();
            if (kind == 2 || kind == 3) { if (!income.Receive(from, kind, r)) Rejected++; return; }
            var sequence = r.ReadUInt();
            var id = r.ReadUInt();
            if (r.Overflow || r.RemainingBits != 0 || kind != 1 || sequence == 0 || !session.IsHost || from == null || !from.Established || from.Loading || from.Slot >= Protocol.MaxPlayers ||
                !session.Connections.Contains(from) || session.Players[from.Slot] == null || session.Players[from.Slot].Id != from.Id ||
                !payments.TryGetValue(id, out var point) || lastIntent.TryGetValue(from.Id, out var previous) && unchecked((int)(sequence - previous)) <= 0) { Rejected++; return; }
            lastIntent[from.Id] = sequence;
            if (!Collect(point, from.Slot, from)) Rejected++;
        }
    }
    public void Dump(TextWriter w)
    {
        w.WriteLine("QUEST\tready=" + ready + "\tfields=" + BoundFields + "\tpayments=" + PaymentPoints + "\tmissing=" + Missing + "\tsent=" + Sent + "\tapplied=" + Applied + "\tincomePending=" + income.PendingCount + "\taccepted=" + AcceptedIntents + "\trejected=" + Rejected + "\trevision=" + (session != null && session.IsHost ? revision : receivedRevision));
        foreach (var point in payments.Values)
            if (point.Fsm != null) w.WriteLine("QUESTPAYMENT\t" + point.Id + "\t" + registry.FsmKey(point.Fsm) + "\t" + point.Money.Value + "\t" + point.Fsm.gameObject.activeInHierarchy + "\t" + point.Fsm.ActiveStateName);
        foreach (var binding in bindings)
        {
            var spec = Specs[binding.Id];
            if (binding.Object != null) w.WriteLine("QUESTFIELD\t" + binding.Id + "\t" + spec.Path + "#" + spec.Fsm + "\t" + spec.Name + "\t" + binding.Read());
        }
    }
}
