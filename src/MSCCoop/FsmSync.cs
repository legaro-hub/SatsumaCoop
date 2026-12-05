using System.Collections.Generic;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Mirrors part assembly, removal and bolting by driving the same PlayMaker states on every machine.
// Bolt changes pass through the host on the ordered control channel. The host echoes the accepted
// absolute state back to its origin too, so simultaneous turns converge on both machines.
sealed class FsmSync(ObjectRegistry registry, ObjectSync objects)
{
    const string AssembleEvent = "MSCCOOP_ASSEMBLE";
    const string AssembleEvent2 = "MSCCOOP_ASSEMBLE2";
    const string RemoveEvent = "MSCCOOP_REMOVE";
    const string StageEvent = "MSCCOOP_STAGE";
    const string ToggleEvent = "MSCCOOP_TOGGLE_";
    const string StepEvent = "MSCCOOP_STEP_";
    const string KeyIdleEvent = "MSCCOOP_KEY_IDLE";
    const string KeyReleaseEvent = "MSCCOOP_KEY_RELEASE";
    static readonly string[] AssemblyStates = { "Assemble", "Assemble 2", "GT", "Rally", "Sport", "Stock", "Assemble 3", "Assemble 4" };
    static readonly string[] RemovalStates = { "Remove part", "Remove part 1", "Remove part 2", "Remove part 3", "Remove part 4" };
    const float MaxPartTightness = 4096;
    const string AccState = "ACC on";
    const string KeyOffState = "Motor OFF";

    // Doors, hoods, lids and dashboard switches: each state is one position, and the game moves the
    // part and switches what it controls on entering it, so entering the same state on every
    // machine reproduces it. The first set whose states all exist wins, so longer sets come first.
    static readonly string[][] TogglePairs =
    {
        new[] { "Open door", "Close door" },
        new[] { "Open hood", "Close hood" },
        new[] { "Open hood 2", "Close hood 2" },
        new[] { "Open", "Close" },
        new[] { "Off", "Shorts", "Longs" },
        new[] { "Longs", "Shorts" },
        new[] { "Off", "Slow", "Fast" },
        new[] { "On", "Off" },
    };

    // The horn sounds for as long as its state is active, which ends on the local mouse release.
    static readonly string[] HornStates = { "State 1", "Mouse over 2" };

    sealed class Bolt
    {
        public FsmInt Stage;
        public FsmGameObject Part;
        public string TightnessFsm;
        public int MaxStage;
        public bool Ready;
    }

    // Keep an event together with its variables: an inactive FSM may receive several changes before
    // it wakes up. Writing all variables at receipt time would replay every event with the last part
    // or bolt stage instead of the payload that belonged to that event.
    sealed class DeferredAction
    {
        public string EventName;
        public System.Action Before;
        public System.Action After;
        public System.Func<bool> Ready;
        public GameObject RelatedPart;
        public LinkedListNode<DeferredAction> OrderNode;
        public PlayMakerFSM Fsm;
        public System.Func<bool> Completed;
    }

    sealed class AssemblyReplay
    {
        public byte CompletionVariant;
        public bool Remote;
        public bool Reached;
        public bool Warned;
        public float Started;
    }

    readonly NativeLogCutSync nativeLogCut = new(registry, objects);
    public System.Func<bool> IsLocallyDead { get; set; }
    readonly HingedPartSync hinges = new(registry, objects);
    readonly HouseDoorSync houseDoors = new(registry);
    public IResyncSection HouseDoorResync => houseDoors;
    readonly LightingSync lighting = new(registry);
    public void DumpLighting(System.IO.TextWriter writer) => lighting.Dump(writer);
    readonly MechanismSync mechanisms = new(registry, objects);
    readonly Dictionary<PlayMakerFSM, Bolt> bolts = new();
    readonly Dictionary<PlayMakerFSM, byte> assemblyVariants = new();
    readonly Dictionary<PlayMakerFSM, byte[]> assemblyCompletion = new();
    readonly Dictionary<PlayMakerFSM, AssemblyReplay> assemblyReplays = new();
    readonly List<DeferredAction> inFlight = new();
    readonly Dictionary<PlayMakerFSM, byte> removalVariants = new();
    readonly Dictionary<PlayMakerFSM, int> removalSequence = new();
    readonly HashSet<PlayMakerFSM> turning = new();
    readonly Dictionary<PlayMakerFSM, string[]> toggles = new();
    readonly Dictionary<PlayMakerFSM, int> toggleState = new();
    readonly Dictionary<PlayMakerFSM, Queue<DeferredAction>> deferred = new();
    readonly List<PlayMakerFSM> deferredFsms = new();
    readonly Dictionary<GameObject, LinkedList<DeferredAction>> partOrder = new();
    int deferredCount;
    int frame;
    const int MaxDeferred = 2000;
    const int DeferredCheckInterval = 10;
    Session session;
    bool applying;
    int unsupported;
    readonly Dictionary<PlayMakerFSM, string> unsupportedReasons = new();
    // A disabled sole action makes PlayMaker auto-send FINISHED. Keep this
    // exact native watch state pending on proxies until an authoritative split.
    sealed class LogWatchHold : FsmStateAction { }
    sealed class LogAuthorityWatch(FsmSync owner, LogCheck log, bool entered) : FsmStateAction
    {
        bool initialized = entered;
        public bool NativeEntered => initialized;
        bool CanRun => log.Enabled && !log.Completed && owner.LocalLogAuthority(log);
        public override void OnEnter()
        { initialized = false; if (CanRun) { initialized = true; log.Watch.OnEnter(); } }
        public override void OnUpdate()
        {
            if (!CanRun) return;
            if (!initialized) { initialized = true; log.Watch.OnEnter(); }
            else log.Watch.OnUpdate();
        }
        public void RestoreNative()
        {
            if (!initialized && log.Fsm != null && log.Fsm.Fsm.ActiveState == log.State && log.Enabled)
            { initialized = true; log.Watch.OnEnter(); }
        }
    }
    sealed class LogPersonalStress(FsmSync owner, LogCheck log, FloatSubtract native) : FsmStateAction
    {
        public override void OnEnter()
        {
            if (!owner.Active || !log.RemoteSplit && owner.LocalLogAuthority(log)) native.OnEnter();
            Finish();
        }
    }
    sealed class LogCheck
    {
        public PlayMakerFSM Fsm;
        public GameObject Root;
        public FsmState State;
        public LogWatchHold Hold;
        public LogAuthorityWatch Guard;
        public FsmStateAction Watch;
        public bool Enabled, Completed, RemoteSplit;
        public FsmState SplitState;
        public FsmStateAction Stress, StressGuard;
    }
    readonly Dictionary<PlayMakerFSM, LogCheck> logChecks = new();
    readonly List<PlayMakerFSM> staleLogChecks = new();
    FsmFloat money;
    readonly HashSet<PlayMakerFSM> walletSteps = new();
    readonly HashSet<PlayMakerFSM> ignitions = new();
    readonly List<PlayMakerFSM> turningKeys = new();
    readonly HashSet<PlayMakerFSM> jackSteps = new();
    readonly HashSet<PlayMakerFSM> remoteJackSteps = new();
    readonly Dictionary<PlayMakerFSM, Payment> payments = new();

    // What paying a bill or an order form changes outside the paper: events to the systems that cut
    // the power or the phone, variables such as the service order and the lottery ticket, and things
    // it switches on in the world.
    sealed class Payment
    {
        public readonly List<KeyValuePair<PlayMakerFSM, string>> Events = new();
        public readonly List<NamedVariable> Variables = new();
        public readonly List<GameObject> Shown = new();
    }

    public int Sent { get; private set; }
    public int Applied { get; private set; }
    public int Unknown { get; private set; }
    public int AssemblyHooked { get; private set; }
    public int RemovalHooked { get; private set; }
    public int BoltsHooked { get; private set; }
    public int Unsupported => unsupported;
    public int PendingMechanisms => mechanisms.PendingCount;
    public string[] PendingDetails => mechanisms.PendingDetails;
    public string[] UnsupportedDetails
    {
        get
        {
            var details = new List<string>();
            foreach (var pair in unsupportedReasons)
            {
                var fsm = pair.Key; registry.TryGetFsmId(fsm, out var id);
                details.Add(UnsupportedLabel(fsm) + " — " + pair.Value + " [" + id.ToString("x8") + "; " + registry.FsmKey(fsm) + "]");
            }
            details.Sort(System.StringComparer.Ordinal); return details.ToArray();
        }
    }
    static string UnsupportedLabel(PlayMakerFSM fsm)
    {
        if (fsm == null) return "Удалённый механизм";
        var path = fsm.transform.name;
        if (path.StartsWith("fuseholder", System.StringComparison.Ordinal)) return "Предохранитель " + path.Substring("fuseholder".Length);
        var parent = fsm.transform.parent;
        if (path == "Insert" && parent != null && parent.name == "ChangeBatteries") return "Батарейки: " + (parent.parent == null ? path : parent.parent.name);
        if (path == "TriggerCharger") return "Зарядное устройство аккумулятора";
        if (path == "TriggerDiskette") return "Дисковод компьютера";
        return path + " (" + fsm.FsmName + ")";
    }
    void MarkUnsupported(PlayMakerFSM fsm, string reason)
    {
        if (fsm == null) return;
        unsupportedReasons[fsm] = reason; unsupported = unsupportedReasons.Count;
    }
    public void DumpUnsupported(System.IO.TextWriter writer)
    {
        writer.WriteLine("fsmId\tkey\treason");
        foreach (var pair in unsupportedReasons)
        {
            registry.TryGetFsmId(pair.Key, out var id);
            writer.WriteLine(id + "\t" + registry.FsmKey(pair.Key) + "\t" + pair.Value.Replace("\t", " ").Replace("\r", " ").Replace("\n", " "));
        }
    }
    public System.Func<ulong, Transform> MechanismRemoteHand { get => mechanisms.RemoteHand; set => mechanisms.RemoteHand = value; }
    public void DumpMechanisms(System.IO.TextWriter writer) => mechanisms.Dump(writer);
    public bool TryDebugMechanism(uint fsmId, uint sourceObjectId) => mechanisms.TryDebug(fsmId, sourceObjectId);
    public string MechanismStatus => "механизмов=" + mechanisms.Count + "; ожидают включения=" + mechanisms.PendingCount + "; подтверждено=" + mechanisms.Accepted + "; отклонено=" + mechanisms.Rejected;
    void MechanismSupport(PlayMakerFSM fsm, string reason)
    {
        if (reason == null) { unsupportedReasons.Remove(fsm); unsupported = unsupportedReasons.Count; }
        else MarkUnsupported(fsm, reason);
    }
    void MechanismNative(System.Action action)
    {
        var previous = applying; applying = true;
        try { action(); } finally { applying = previous; }
    }
    public void ReleaseLocalInteractions() => hinges.ReleaseLocalInteractions();
    public void DumpHinges(System.IO.TextWriter writer) => hinges.Dump(writer);
    public void DumpHouseDoors(System.IO.TextWriter writer) => houseDoors.Dump(writer);
    public string HingeStatus => "шарниров=" + hinges.Count + "; поз отправлено=" + hinges.Sent + "; принято=" + hinges.Received + "; отклонено=" + hinges.Rejected;
    public bool TryDebugHingeState(uint id, string nativeState) => hinges.TryDebugState(id, nativeState);
    public bool TryDebugHingeRelease(uint id) => hinges.TryDebugRelease(id);

    bool Active => session != null && session.State == SessionState.Connected;

    public void Attach(Session newSession)
    {
        if (session != null)
            session.MessageReceived -= OnMessage;
        session = newSession;
        hinges.Attach(newSession);
        houseDoors.Attach(newSession);
        mechanisms.NativeScope = MechanismNative; mechanisms.SupportChanged = MechanismSupport; mechanisms.Attach(newSession);
        session.MessageReceived += OnMessage;
    }

    public void Detach()
    {
        if (session != null)
            session.MessageReceived -= OnMessage;
        session = null;
        nativeLogCut.Reset();
        hinges.Detach();
        houseDoors.Detach();
        mechanisms.Detach();
        ResetLogChecks();
        bolts.Clear();
        assemblyVariants.Clear();
        assemblyCompletion.Clear();
        assemblyReplays.Clear();
        inFlight.Clear();
        jackSteps.Clear(); remoteJackSteps.Clear();
        removalVariants.Clear();
        removalSequence.Clear();
        turning.Clear();
        toggles.Clear();
        toggleState.Clear();
        lighting.Clear();
        deferred.Clear();
        deferredFsms.Clear();
        partOrder.Clear();
        deferredCount = 0;
        AssemblyHooked = RemovalHooked = BoltsHooked = unsupported = 0;
        unsupportedReasons.Clear();
    }

    public int Deferred => deferredCount + inFlight.Count;

    public int NativeSaveBusy
    {
        get
        {
            int count = assemblyReplays.Count + turning.Count;
            foreach (var action in inFlight) if (SavedPartAction(action)) count++;
            foreach (var pair in deferred)
                foreach (var action in pair.Value) if (SavedPartAction(action)) count++;
            return count;
        }
    }

    static bool SavedPartAction(DeferredAction action) => action != null &&
        (action.RelatedPart != null || action.EventName != null &&
        (action.EventName.StartsWith(AssembleEvent, System.StringComparison.Ordinal) ||
         action.EventName.StartsWith(RemoveEvent, System.StringComparison.Ordinal) || action.EventName == StageEvent));

    public bool PrepareNativeAssemblySave()
    {
        if (!Active || !session.IsHost) return true;
        // Never invent Installed/Bolted flags or serialize visual attachment. Native assembly
        // completion writes Data.Installed; Get scroll 2 writes Stage into the native bolt array.
        // Saveall must wait until those exact native chains have finished before SAVEGAME.
        UpdateAssemblyReplays();
        return NativeSaveBusy == 0;
    }



    // Events for FSMs that were inactive when they arrived, e.g. doors of a building switched off by
    // distance, are entered once the FSM is running again, in the order they arrived.
    public void Update()
    {
        hinges.Update();
        houseDoors.Update();
        mechanisms.Update();
        nativeLogCut.Update();
        UpdateLogChecks();
        UpdateAssemblyReplays();
        StopKeysAtAcc();
        if (deferredFsms.Count == 0 || ++frame % DeferredCheckInterval != 0)
            return;
        for (var i = deferredFsms.Count - 1; i >= 0; i--)
        {
            var fsm = deferredFsms[i];
            if (fsm != null && !IsRunning(fsm))
                continue;
            var queue = deferred[fsm];
            while (fsm != null && queue.Count > 0 && CanEnter(fsm, queue.Peek()))
            {
                deferredCount--;
                Enter(fsm, queue.Dequeue());
            }
            if (fsm == null || queue.Count == 0)
            {
                deferredCount -= queue.Count;
                while (queue.Count > 0)
                    CompleteOrder(queue.Dequeue());
                deferred.Remove(fsm);
                deferredFsms.RemoveAt(i);
            }
        }
    }

    static bool IsRunning(PlayMakerFSM fsm) => fsm.enabled && fsm.gameObject.activeInHierarchy && fsm.Fsm.Started;

    public void OnGameReady()
    {
        nativeLogCut.Reset();
        nativeLogCut.Active = () => Active; nativeLogCut.IsDead = () => IsLocallyDead?.Invoke() == true;
        hinges.Reset();
        houseDoors.Reset();
        mechanisms.OnGameReady();
        ResetLogChecks();
        money = PlayMakerGlobals.Instance.Variables.FindFsmFloat("PlayerMoney");
        walletSteps.Clear();
        payments.Clear();
        ignitions.Clear();
        turningKeys.Clear();
        bolts.Clear();
        assemblyVariants.Clear();
        assemblyCompletion.Clear();
        assemblyReplays.Clear();
        inFlight.Clear();
        jackSteps.Clear(); remoteJackSteps.Clear();
        removalVariants.Clear();
        removalSequence.Clear();
        turning.Clear();
        toggles.Clear();
        toggleState.Clear();
        lighting.Clear();
        deferred.Clear();
        deferredFsms.Clear();
        partOrder.Clear();
        deferredCount = 0;
        AssemblyHooked = RemovalHooked = BoltsHooked = unsupported = 0;
        unsupportedReasons.Clear();
        foreach (var fsm in registry.Fsms)
        {
            try
            {
                Hook(fsm);
            }
            catch (System.Exception ex)
            {
                MarkUnsupported(fsm, "Ошибка подключения: " + ex.GetType().Name + ": " + ex.Message);
                registry.TryGetFsmId(fsm, out var id);
                ModConsole.Warning("Кооператив: не удалось подключить механизм " + fsm.FsmName + " (" + id.ToString("x8") + "): " + ex.Message);
            }
        }
        nativeLogCut.Bind();
        if (unsupported > 0)
            ModConsole.Warning("Кооператив: неизвестная структура у " + unsupported + " механизмов. Их действия не синхронизируются.");
    }

    public void Hook(PlayMakerFSM fsm)
    {
        if (SepticSync.OwnsControl(fsm)) return;
        if (lighting.Register(fsm, (control, states) => HookToggle(control, states), OnLocalToggle)) return;
        if (HookMopedFuelTap(fsm)) return;
        if (mechanisms.Register(fsm)) return;
        switch (fsm.FsmName)
        {
            case "Check joint" when HookLogSplit(fsm):
                break;
            case "Assembly":
                HookAssembly(fsm);
                break;
            case "Removal":
                HookRemoval(fsm);
                break;
            case "Screw":
                HookScrew(fsm);
                break;
            case "Use" when fsm.gameObject.name == "ButtonHorn":
            case "Horn":
                HookToggle(fsm, HornStates);
                break;
            case "Use" when IsJack(fsm) && fsm.GetState("On terrain") != null:
                HookJack(fsm, IsCarJackStep, "Lift/lift");
                break;
            case "Use" when IsJack(fsm):
                HookJack(fsm, IsFloorJackStep, "Lifter/lift");
                break;
            case "Use" or "UseNew" when IsIgnition(fsm):
                HookIgnition(fsm);
                break;
            case "Use" when PayoutState(fsm) is string take:
                HookSteps(fsm, state => state == take);
                walletSteps.Add(fsm);
                break;
            case "Button" when PaymentState(fsm) is string pay:
                HookPayment(fsm, pay);
                break;
            case "Buy" when fsm.GetState("Remove stock") != null && fsm.GetState("Add stock") != null:
                HookShelf(fsm);
                break;
            case "Use" when IsShopBox(fsm):
                HookSteps(fsm, IsBoxOpenStep);
                break;
            case "Use" when fsm.FsmVariables.FindFsmString("ID") != null && (fsm.GetState("Destroy") != null || fsm.GetState("Is garbage") != null):
                HookSteps(fsm, IsConsumedStep);
                break;
            case "Use":
                HookToggle(fsm);
                break;
            case "Knob" when fsm.gameObject.name == "Open" && fsm.transform.parent != null &&
                (fsm.transform.parent.name == "flashlight(itemx)" || fsm.transform.parent.name == "radio(itemx)") &&
                fsm.GetState("On") != null && fsm.GetState("Off") != null:
                // The native Switch flips On before entering these states. Replay must keep that
                // flag aligned too, so the other player's next click closes the open cover.
                var coverOn = fsm.FsmVariables.FindFsmBool("On");
                if (coverOn != null)
                {
                    fsm.FsmInject("On", () => coverOn.Value = true, index: 0);
                    fsm.FsmInject("Off", () => coverOn.Value = false, index: 0);
                }
                HookToggle(fsm, new[] { "On", "Off" });
                break;
            case "Knob" when fsm.FsmVariables.FindFsmGameObject("Windows") != null:
                HookSteps(fsm, IsWindowStep);
                break;
            case "Usage" when fsm.GetState("Activate dash") != null:
                HookSteps(fsm, IsTurnSignalStep);
                break;
            case "Assemble":
                HookSteps(fsm, IsWireStep);
                break;
            case "BoltCheck" when fsm.GetState("Break off") != null:
                HookSteps(fsm, IsBreakOff);
                break;
        }
    }

    static string AssemblyEventFor(int variant) => variant == 0 ? AssembleEvent : variant == 1 ? AssembleEvent2 : AssembleEvent + "_" + variant;

    static string RemovalEventFor(int variant) => variant == 0 ? RemoveEvent : RemoveEvent + "_" + variant;

    void HookAssembly(PlayMakerFSM fsm)
    {
        var part = fsm.FsmVariables.FindFsmGameObject("Part");
        if (part == null)
        {
            if (fsm.GetState("Show bolts") == null || fsm.FsmVariables.FindFsmGameObject("db_Block") == null)
                MarkUnsupported(fsm, fsm.gameObject.name == "TriggerDiskette" ? "Дисковод требует общего состояния DOS и установленных программ; этот профиль пока не подключён." : "Монтаж использует отдельный нативный профиль, без переменной Part.");
            return;
        }
        byte mask = 0;
        for (byte i = 0; i < AssemblyStates.Length; i++)
        {
            var state = fsm.GetState(AssemblyStates[i]);
            if (state == null)
                continue;
            var variant = i;
            fsm.FsmInject(state.Name, () => OnLocalAssemble(fsm, part, variant), index: 0);
            fsm.AddSharedGlobalTransition(AssemblyEventFor(i), AssemblyEntry(fsm, state.Name));
            mask |= (byte)(1 << i);
        }
        if (mask == 0)
        {
            MarkUnsupported(fsm, "Не найдено поддерживаемое конечное состояние монтажа.");
            return;
        }
        assemblyVariants[fsm] = mask;
        var completion = new byte[AssemblyStates.Length];
        for (byte i = 0; i < completion.Length; i++)
            completion[i] = AssemblyCompletion(fsm, i);
        assemblyCompletion[fsm] = completion;
        AssemblyHooked++;
    }

    // The local hand reaches the final assembly state only after its native preparation. Body,
    // seat and exhaust parts create a Joint in Freeze car -> Set joint -> Wait before Assemble 2.
    // Entering that final state directly leaves no Joint and the native Removal FSM drops the part.
    static string AssemblyEntry(PlayMakerFSM fsm, string target)
    {
        foreach (var state in fsm.FsmStates)
        {
            if (state.Name.StartsWith("Freeze car") && FollowsTo(fsm, state.Name, target))
                return state.Name;
        }
        return target;
    }

    static bool FollowsTo(PlayMakerFSM fsm, string start, string target)
    {
        var state = fsm.GetState(start);
        for (var hop = 0; hop < 32 && state != null; hop++)
        {
            if (state.Name == target)
                return true;
            if (state.Transitions.Length != 1)
                return false;
            state = fsm.GetState(state.Transitions[0].ToState);
        }
        return false;
    }

    // Some native flows contain several Assemble states for one click: e.g. a front spoiler sets
    // its variant flag in Assemble, then creates the Joint and finishes in Assemble 3. Battery,
    // extinguisher and N2O bottle flows also cross Assemble -> Assemble 2 -> Assemble 3. They are
    // one transaction, so neither local intermediate states nor a delayed replay are new packets.
    static byte AssemblyCompletion(PlayMakerFSM fsm, byte variant)
    {
        var result = variant;
        var state = fsm.GetState(AssemblyStates[variant]);
        for (var hop = 0; hop < 32 && state != null; hop++)
        {
            var index = System.Array.IndexOf(AssemblyStates, state.Name);
            if (index >= 0)
                result = (byte)index;
            if (state.Transitions.Length != 1)
                break;
            state = fsm.GetState(state.Transitions[0].ToState);
        }
        return result;
    }

    void UpdateAssemblyReplays()
    {
        for (var i = inFlight.Count - 1; i >= 0; i--)
        {
            var action = inFlight[i];
            if (action.Fsm != null && !action.Completed())
                continue;
            inFlight.RemoveAt(i);
            FinishAction(action);
        }
        // Local multi-state chains only need a suppression token. Remote chains additionally hold
        // their DeferredAction and per-part order until native preparation and mounting finish.
        var finished = new List<PlayMakerFSM>();
        foreach (var pair in assemblyReplays)
        {
            if (!pair.Value.Remote && (pair.Key == null || pair.Value.Reached))
                finished.Add(pair.Key);
            else if (!pair.Value.Warned && Time.realtimeSinceStartup - pair.Value.Started > 10)
            {
                pair.Value.Warned = true;
                Unknown++;
                ModConsole.Warning("Кооператив: установка детали ещё не завершилась: " + registry.FsmKey(pair.Key) + ". Текущее состояние: " + (pair.Key == null ? "объект удалён" : pair.Key.ActiveStateName));
            }
        }
        foreach (var fsm in finished)
            assemblyReplays.Remove(fsm);
    }

    void HookRemoval(PlayMakerFSM fsm)
    {
        var detach = fsm.FsmVariables.FindFsmBool("Detach");
        if (detach == null)
        {
            MarkUnsupported(fsm, "Снятие использует отдельный нативный профиль, без признака Detach.");
            return;
        }
        byte mask = 0;
        for (byte i = 0; i < RemovalStates.Length; i++)
        {
            var state = fsm.GetState(RemovalStates[i]);
            if (state == null)
                continue;
            var variant = i;
            fsm.FsmInject(state.Name, () => OnLocalRemove(fsm, detach, variant), index: 0);
            // Covers create a loose replacement rather than adding a Rigidbody to this object.
            // Register that exact output after CreateObject, on both the local and replay paths.
            if (variant != 0)
                fsm.FsmInject(state.Name, () => OnCoverCreated(fsm), index: -1);
            fsm.AddSharedGlobalTransition(RemovalEventFor(i), state.Name);
            mask |= (byte)(1 << i);
        }
        if (mask == 0)
        {
            MarkUnsupported(fsm, "Не найдено поддерживаемое конечное состояние снятия.");
            return;
        }
        removalVariants[fsm] = mask;
        RemovalHooked++;
    }

    void HookScrew(PlayMakerFSM fsm)
    {
        var stage = fsm.FsmVariables.FindFsmInt("Stage");
        var partVar = fsm.FsmVariables.FindFsmGameObject("PartAssembled");
        var pin = fsm.GetState("Screw 2") == null && fsm.GetState("1") != null && fsm.GetState("0") != null;
        var up = pin ? "1" : "Screw 2";
        var down = pin ? "0" : "Unscrew 2";
        if (stage == null || partVar == null || fsm.GetState("Get scroll 2") == null || fsm.GetState("Stages 2") == null ||
            fsm.GetState(up) == null || fsm.GetState(down) == null)
        {
            HookTurns(fsm);
            return;
        }
        var stateName = fsm.ActiveStateName;
        var bolt = new Bolt
        {
            Stage = stage,
            Part = partVar,
            MaxStage = pin ? 1 : 8,
            TightnessFsm = TightnessTarget(fsm),
            Ready = IsRunning(fsm) && !string.IsNullOrEmpty(stateName) && stateName != "Setup 2" && stateName != "Save data 2",
        };
        bolts[fsm] = bolt;
        fsm.FsmInject(up, () => OnLocalTurn(fsm), index: 0);
        fsm.FsmInject(down, () => OnLocalTurn(fsm), index: 0);
        fsm.FsmInject("Get scroll 2", () => OnStageSettled(fsm), index: 0);
        fsm.AddSharedGlobalTransition(StageEvent, "Stages 2");
        BoltsHooked++;
    }

    // Wheel bolts write Use.Tightness, ordinary bolts write BoltCheck.Tightness, and the oil-pan
    // drain plug has no part-wide total at all. Read the actual native action instead of guessing.
    static string TightnessTarget(PlayMakerFSM fsm)
    {
        var state = fsm.GetState("Wait 3");
        if (state == null)
            return null;
        foreach (var action in state.Actions)
        {
            if (action is AddFsmFloat add && add.variableName.Value == "Tightness" &&
                add.gameObject.GameObject.Name == "PartAssembled" && add.addValue.Value == 1 && !add.everyFrame && !add.perSecond)
                return add.fsmName.Value;
        }
        return null;
    }

    static FsmFloat TightnessFor(Bolt bolt)
    {
        var part = bolt.Part.Value;
        var check = part == null || bolt.TightnessFsm == null ? null : part.GetPlayMaker(bolt.TightnessFsm);
        return check == null ? null : check.FsmVariables.FindFsmFloat("Tightness");
    }

    void OnCoverCreated(PlayMakerFSM fsm)
    {
        if (!Active || !registry.TryGetFsmId(fsm, out var id))
            return;
        var go = fsm.FsmVariables.FindFsmGameObject("Part")?.Value;
        if (go == null || registry.Find(go) != null)
            return;
        removalSequence.TryGetValue(fsm, out var number);
        removalSequence[fsm] = ++number;
        var added = registry.AddSpawned("c:" + id.ToString("x8") + ":" + number, go);
        if (added != null)
        {
            foreach (var child in added)
                Hook(child);
        }
    }

    bool HookMopedFuelTap(PlayMakerFSM fsm)
    {
        if (fsm == null || fsm.FsmName != "Use") return false;
        var key = registry.FsmKey(fsm);
        if (key != "s:JONNEZ ES(Clone)/LOD/Dashboard/FuelTap#Use" &&
            key != "coop:vehicle:jonnez:2/LOD/Dashboard/FuelTap#Use" &&
            key != "coop:vehicle:jonnez:3/LOD/Dashboard/FuelTap#Use") return false;
        var position = fsm.FsmVariables.FindFsmInt("FuelTapState");
        if (position == null || fsm.GetState("On") == null || fsm.GetState("Off") == null || fsm.GetState("Res") == null)
        {
            MarkUnsupported(fsm, "Изменился штатный профиль топливного крана мопеда.");
            return true;
        }
        // Native State 1/2 changes the counter before Test chooses the terminal
        // state. The terminal itself only rotates the mesh; replay must also
        // align the counter used by the starter and the other player's next click.
        fsm.FsmInject("On", () => position.Value = 0, index: 0);
        fsm.FsmInject("Off", () => position.Value = 1, index: 0);
        fsm.FsmInject("Res", () => position.Value = 2, index: 0);
        HookToggle(fsm, new[] { "On", "Off", "Res" });
        return true;
    }

    void HookToggle(PlayMakerFSM fsm)
    {
        if (houseDoors.Register(fsm)) return;
        if (hinges.Register(fsm)) return;
        foreach (var states in TogglePairs)
        {
            if (System.Array.TrueForAll(states, s => fsm.GetState(s) != null))
            {
                HookToggle(fsm, states);
                return;
            }
        }
    }

    void HookToggle(PlayMakerFSM fsm, string[] states)
    {
        toggles[fsm] = states;
        for (var i = 0; i < states.Length; i++)
        {
            var index = i;
            fsm.FsmInject(states[i], () => OnLocalToggle(fsm, index), index: 0);
            fsm.AddSharedGlobalTransition(ToggleEvent + i, states[i]);
        }
    }

    void OnLocalToggle(PlayMakerFSM fsm, int index)
    {
        if (applying || !Active || !registry.TryGetFsmId(fsm, out var id))
            return;
        bool parking=objects.IsGifuParkingUse(fsm);ushort parkingEpoch=0;
        if(parking){if(objects.TryPublishGifuParking(fsm,index,out parkingEpoch))Sent++;return;}
        if (!parking && toggleState.TryGetValue(fsm, out var current) && current == index)
            return;
        toggleState[fsm] = index;
        var w = session.BeginMessage(MessageType.ToggleState);
        w.WriteUInt(id);
        w.WriteByte((byte)index);
        // Unreleased .16 exact GIFU parking layout adds the current physics epoch.
        if(parking)w.WriteUShort(parkingEpoch);
        session.Broadcast(Channel.Control);
        Sent++;
        if (Diagnostics.Logging)
            Diagnostics.Log("ФСМ: отправлено " + registry.FsmKey(fsm));
    }

    void ApplyToggle(uint id, int index, ushort? parkingEpoch = null)
    {
        var fsm = registry.FindFsm(id);
        if (fsm == null || !toggles.TryGetValue(fsm, out var pair) || index >= pair.Length)
        {
            MarkUnknown("переключатель", id);
            return;
        }
        bool parking=objects.IsGifuParkingUse(fsm);
        if(parking&&!parkingEpoch.HasValue)return;
        // Replaying the state the door is already in would snap its animation back and play it again.
        if (!parking && toggleState.TryGetValue(fsm, out var current) && current == index)
            return;
        toggleState[fsm] = index;
        if(parking)
        {
            if(!parkingEpoch.HasValue)return;
            ushort epoch=parkingEpoch.Value;
            // The module keeps one latest epoch-tagged presentation. Do not let
            // a generic deferred animation interrupt a later writer restoration.
            objects.PrepareGifuParkingReplay(index,epoch);Applied++;
            return;
        }
        Apply(fsm, ToggleEvent + index);
    }

    // Adjusting screws (carburettor, valves, steering wheel bolts) and caps step a value in a Screw or
    // Unscrew state. Each step is deterministic, so replaying the same states in order on every
    // machine over the reliable channel keeps the values equal.
    void HookTurns(PlayMakerFSM fsm) => HookSteps(fsm, IsTurnStep);

    static bool IsTurnStep(string state) => state.StartsWith("Screw") || state.StartsWith("Unscrew");

    // A wire end connects in "Sound", which also tells the other end of the wire to close the loop.
    static bool IsWireStep(string state) => state == "Sound";

    // Each pump of the floor jack or the car jack raises it one fixed step, and lowering is one step
    // too. The car jack checks for terrain before it raises, so its raise is replayed from that check
    // and its own "Up" follows from there.
    static bool IsJack(PlayMakerFSM fsm) => fsm.transform.parent != null && fsm.transform.parent.name.EndsWith("jack(itemx)");

    static bool IsFloorJackStep(string state) => state == "Up" || state == "Down";

    static bool IsCarJackStep(string state) => state == "On terrain" || state == "Up 2";

    // A pump raises the car a few centimetres, too slowly for the car's movement to claim it, so every
    // machine would lift its own copy and the copies drift apart. Whoever pumps takes over the jack
    // and what rests on it, and the others follow.
    void HookJack(PlayMakerFSM fsm, System.Func<string, bool> isStep, string liftPath)
    {
        HookSteps(fsm, isStep);
        jackSteps.Add(fsm);
        var jack = fsm.transform.parent;
        var lift = jack.Find(liftPath);
        if (lift == null)
            return;
        foreach (var state in fsm.FsmStates)
        {
            if (!isStep(state.Name)) continue;
            var original=state.Actions;
            var guarded=new JackAuthorityStep(state,original,objects,jack,lift,()=>{bool marked=remoteJackSteps.Remove(fsm);return applying||marked;},()=>Active,MechanismNative);
            guarded.Init(state);
            state.Actions=new FsmStateAction[]{guarded};
            // An action already entered before the mod bound keeps its active
            // array until that native step exits. The next entry uses the gate.
        }
    }

    void OnLocalJack(Transform jack, Transform lift)
    {
        if (!applying && Active)
            objects.ClaimLoad(jack, lift);
    }

    // Every vehicle's key goes in, switches the electrics on in "Test" and stops at accessories in
    // "ACC on"; "Motor OFF" pulls it out. A key left at accessories powers the lights, the radio and
    // the wipers with the engine off, so its position is shared.
    static bool IsIgnition(PlayMakerFSM fsm) =>
        fsm.GetState(AccState) != null && fsm.GetState(KeyOffState) != null && fsm.GetState("Test") != null && fsm.GetState("Shut off") != null;

    void HookIgnition(PlayMakerFSM fsm)
    {
        ignitions.Add(fsm);
        HookSteps(fsm, state => state == AccState || state == KeyOffState);
        fsm.AddSharedGlobalTransition(StepEvent + KeyInState(fsm), KeyInState(fsm));
        fsm.AddSharedGlobalTransition(KeyIdleEvent, "Wait button");
        fsm.AddSharedGlobalTransition(KeyReleaseEvent, "Shut off");
    }

    // Vehicles that need no key in hand start at the electrics.
    static string KeyInState(PlayMakerFSM fsm) => fsm.GetState("Sound") != null ? "Sound" : "Test";

    // "ACC on" waits for the mouse to be released and starts the engine if it is held, which it never
    // is for a key turned by someone else, so the key is stopped there once it arrives.
    void TurnKeyToAcc(PlayMakerFSM fsm)
    {
        var acc = fsm.FsmVariables.FindFsmBool("ACC");
        if (acc != null && acc.Value)
            return;
        Apply(fsm, StepEvent + KeyInState(fsm));
        if (!turningKeys.Contains(fsm))
            turningKeys.Add(fsm);
    }

    void StopKeysAtAcc()
    {
        for (var i = turningKeys.Count - 1; i >= 0; i--)
        {
            var fsm = turningKeys[i];
            if (fsm == null)
            {
                turningKeys.RemoveAt(i);
                continue;
            }
            var state = fsm.ActiveStateName;
            if (state != AccState && state != "ACC on 2" && state != "Motor starting")
                continue;
            // Past the wait the starter is already turning; "Shut off" lets go of it.
            fsm.SendEvent(state == "Motor starting" ? KeyReleaseEvent : KeyIdleEvent);
            turningKeys.RemoveAt(i);
        }
    }

    // Cash an NPC holds out after a job is there on every machine, and taking it is a click that leads
    // from "Wait button" into the state adding it to the wallet. Taking it is replayed so the cash is
    // gone everywhere, without paying again: the wallet is shared.
    static string PayoutState(PlayMakerFSM fsm) =>
        fsm.gameObject.name.StartsWith("PayMoney") ? Target(fsm, "Wait button", "USE") : null;

    // Bills and order forms pay in the state "Check money" leads to when the wallet holds enough.
    static string PaymentState(PlayMakerFSM fsm) => Target(fsm, "Check money", "BUY");

    static string Target(PlayMakerFSM fsm, string from, string eventName)
    {
        var state = fsm.GetState(from);
        if (state == null)
            return null;
        foreach (var transition in state.Transitions)
        {
            if (transition.EventName == eventName)
                return transition.ToState;
        }
        return null;
    }

    // The paper is only open on the payer's screen, so on the others its pay state is not replayed:
    // what it changed elsewhere is read back after it ran and set the same way there.
    void HookPayment(PlayMakerFSM fsm, string stateName)
    {
        if (SharedPaymentSync.OwnsPayment(fsm)) return;
        var state = fsm.GetState(stateName);
        var payment = new Payment();
        foreach (var action in state.Actions)
        {
            switch (action)
            {
                case SendEvent send when send.eventTarget.target == FsmEventTarget.EventTarget.GameObjectFSM:
                    var receiver = FindFsm(Owner(fsm, send.eventTarget.gameObject), send.eventTarget.fsmName.Value);
                    if (receiver != null)
                        payment.Events.Add(new KeyValuePair<PlayMakerFSM, string>(receiver, send.sendEvent.Name));
                    break;
                case SetFsmBool setBool:
                    AddVariable(payment, FindFsm(Owner(fsm, setBool.gameObject), setBool.fsmName.Value)?.FsmVariables.FindFsmBool(setBool.variableName.Value));
                    break;
                case SetFsmInt setInt:
                    AddVariable(payment, FindFsm(Owner(fsm, setInt.gameObject), setInt.fsmName.Value)?.FsmVariables.FindFsmInt(setInt.variableName.Value));
                    break;
                case SetFsmFloat setFloat:
                    AddVariable(payment, FindFsm(Owner(fsm, setFloat.gameObject), setFloat.fsmName.Value)?.FsmVariables.FindFsmFloat(setFloat.variableName.Value));
                    break;
                // Switching on parts of the paper itself, such as the name on a rally form, stays on the paper.
                case ActivateGameObject activate when activate.activate.Value:
                    var shown = Owner(fsm, activate.gameObject);
                    if (shown != null && shown.transform.root.name != "Sheets")
                        payment.Shown.Add(shown);
                    break;
            }
        }
        payments[fsm] = payment;
        fsm.FsmInject(stateName, () => OnLocalPayment(fsm, payment), index: -1);
    }

    static void AddVariable(Payment payment, NamedVariable variable)
    {
        if (variable != null)
            payment.Variables.Add(variable);
    }

    static GameObject Owner(PlayMakerFSM fsm, FsmOwnerDefault owner) =>
        owner.OwnerOption == OwnerDefaultOption.UseOwner ? fsm.gameObject : owner.GameObject.Value;

    void OnLocalPayment(PlayMakerFSM fsm, Payment payment)
    {
        if (applying || !Active || SharedPaymentSync.OwnsPayment(fsm) || !registry.TryGetFsmId(fsm, out var id))
            return;
        var w = session.BeginMessage(MessageType.Payment);
        w.WriteUInt(id);
        WritePayment(w, payment);
        session.Broadcast(Channel.Control);
        Sent++;
    }

    static void WritePayment(BitWriter w, Payment payment)
    {
        foreach (var variable in payment.Variables)
        {
            switch (variable)
            {
                case FsmBool b:
                    w.WriteBool(b.Value);
                    break;
                case FsmInt i:
                    w.WriteUInt((uint)i.Value);
                    break;
                case FsmFloat f:
                    w.WriteFloat(f.Value);
                    break;
            }
        }
    }

    // Both machines know the same pay states, so the values come in the order they were collected.
    static bool ReadPayment(BitReader r, Payment payment)
    {
        foreach (var variable in payment.Variables)
        {
            switch (variable)
            {
                case FsmBool b:
                    b.Value = r.ReadBool();
                    break;
                case FsmInt i:
                    i.Value = (int)r.ReadUInt();
                    break;
                case FsmFloat f:
                    f.Value = r.ReadFloat();
                    break;
            }
        }
        return !r.Overflow;
    }

    void ApplyPayment(Connection from, uint id, BitReader r)
    {
        var fsm = registry.FindFsm(id);
        if (SharedPaymentSync.OwnsPayment(fsm)) return;
        if (fsm == null || !payments.TryGetValue(fsm, out var payment))
        {
            MarkUnknown("платёж", id);
            return;
        }
        if (!ReadPayment(r, payment))
            return;
        Applied++;
        if (ShouldRelay)
        {
            var w = session.BeginMessage(MessageType.Payment);
            w.WriteUInt(id);
            WritePayment(w, payment);
            session.Broadcast(Channel.Control, from);
        }
        foreach (var e in payment.Events)
            e.Key.SendEvent(e.Value);
        foreach (var go in payment.Shown)
            go.SetActive(true);
    }

    // Picking a product off a store shelf puts it in the picker's own cart and takes it off the shelf,
    // which everyone shares. Only the shelf is mirrored, as the absolute count taken, since the
    // product's own copy of that count is only refreshed when its player picks something.
    void HookShelf(PlayMakerFSM fsm)
    {
        var bought = fsm.FsmVariables.FindFsmInt("Bought");
        if (bought == null)
        {
            MarkUnsupported(fsm, "В магазине не найден общий счётчик снятого товара Bought.");
            return;
        }
        foreach (var state in new[] { "Remove stock", "Add stock" })
            fsm.FsmInject(state, () => OnLocalStock(fsm, bought), index: -1);
    }

    void OnLocalStock(PlayMakerFSM fsm, FsmInt bought)
    {
        if (!Active || !registry.TryGetFsmId(fsm, out var id))
            return;
        var w = session.BeginMessage(MessageType.ShelfStock);
        w.WriteUInt(id);
        w.WriteByte((byte)Mathf.Clamp(bought.Value, 0, byte.MaxValue));
        session.Broadcast(Channel.Control);
        Sent++;
    }

    void ApplyStock(uint id, int bought)
    {
        var fsm = registry.FindFsm(id);
        if (fsm == null)
        {
            MarkUnknown("полка", id);
            return;
        }
        Applied++;
        var v = fsm.FsmVariables;
        v.FindFsmInt("Bought").Value = bought;
        var inventory = v.FindFsmGameObject("Inventory")?.Value;
        if (inventory != null)
        {
            foreach (var table in inventory.GetComponents<PlayMakerHashTableProxy>())
            {
                if (table.referenceName == "Bought" && table.hashTable != null)
                    table.hashTable[fsm.gameObject.name] = bought;
            }
        }
        // The shelf shows one child per product, named by its number, and the first ones go first.
        var products = v.FindFsmGameObject("ProductList")?.Value;
        if (products == null)
            return;
        foreach (Transform product in products.transform)
        {
            if (int.TryParse(product.name, out var number))
                product.gameObject.SetActive(number > bought);
        }
    }

    static PlayMakerFSM FindFsm(GameObject go, string name)
    {
        if (go == null)
            return null;
        foreach (var fsm in go.GetComponents<PlayMakerFSM>())
        {
            if (fsm.FsmName == name)
                return fsm;
        }
        return null;
    }

    // Opening a delivered box takes the part out, activates it and destroys the box.
    static bool IsShopBox(PlayMakerFSM fsm) => fsm.transform.parent != null && fsm.transform.parent.name == "Boxes";

    static bool IsBoxOpenStep(string state) => state == "State 1" || state == "State 2";

    // Eaten food and emptied bottles are not destroyed: these states strip the item and move it away.
    static bool IsConsumedStep(string state) => state == "Destroy" || state == "Is garbage";

    // One scroll step of a window crank moves the glass a fixed amount.
    static bool IsWindowStep(string state) => state == "State 1" || state == "State 2";

    // Turn signals blink on their own once switched on, until they are switched off again.
    static bool IsTurnSignalStep(string state) => state == "Activate dash" || state == "Activate dash 2" || state == "State 3";

    // Loose parts break off on a random roll during crashes, which only the driver's machine simulates.
    static bool IsBreakOff(string state) => state == "Break off";

    static bool LogName(string name) => name == "log" || name == "log(Clone)";
    bool HookLogSplit(PlayMakerFSM fsm)
    {
        if (logChecks.ContainsKey(fsm)) return true;
        var root = fsm.transform.parent;
        if (!LogName(fsm.gameObject.name) || root == null || !LogName(root.name) || root.GetComponent<Rigidbody>() == null) return false;
        var state = fsm.GetState("State 1"); var split = fsm.GetState("State 2");
        if (state == null || split == null || state.Actions.Length != 1 || state.Actions[0] is not HutongGames.PlayMaker.Actions.HasComponent watch ||
            watch.component == null || watch.component.Value != "FixedJoint")
        { MarkUnsupported(fsm, "Изменилась нативная проверка цельного полена."); return true; }
        var hold = new LogWatchHold(); hold.Init(state);
        var log = new LogCheck { Fsm = fsm, Root = root.gameObject, State = state, Hold = hold, Watch = watch, Enabled = watch.Enabled };
        var guard = new LogAuthorityWatch(this, log, fsm.Fsm.ActiveState == state && state.ActiveActions.Contains(watch)); guard.Init(state); log.Guard = guard;
        state.Actions = new FsmStateAction[] { guard, hold };
        // Unity's PlayMaker ignores Enabled in its running action cache. Replace
        // only this exact cached watcher, preserving its already-entered native
        // state, and never restart unrelated actions or the owning FSM state.
        if (fsm.Fsm.ActiveState == state)
        {
            int at = state.ActiveActions.IndexOf(watch);
            if (at >= 0) { guard.Finished = false; guard.Active = true; state.ActiveActions[at] = guard; }
            if (!state.ActiveActions.Contains(hold)) { hold.Finished = false; hold.Active = true; state.ActiveActions.Add(hold); }
        }
        // PlayerStress belongs to the actor. Replay the native shared rename,
        // count and parenting actions without relieving the observer's stress.
        for (int i = 0; i < split.Actions.Length; i++)
            if (split.Actions[i] is FloatSubtract stress && stress.floatVariable != null && stress.floatVariable.Name == "PlayerStress")
            {
                var personal = new LogPersonalStress(this, log, stress); personal.Init(split);
                log.SplitState = split; log.Stress = stress; log.StressGuard = personal; split.Actions[i] = personal; break;
            }
        logChecks[fsm] = log;
        nativeLogCut.Register(root.gameObject, fsm);
        HookSteps(fsm, name => name == "State 2");
        return true;
    }
    byte LogOwner(LogCheck log)
    {
        var root = log.Root == null ? null : registry.Find(log.Root);
        return root == null || !root.Owner.IsOwned ? MSCCoop.Net.Ownership.NoOwner : root.Owner.Owner;
    }
    bool LocalLogAuthority(LogCheck log)
    {
        if (!Active) return true;
        var root = log.Root == null ? null : registry.Find(log.Root);
        return root == null ? session.IsHost : objects.IsPhysicsWriterReady(root) &&
            objects.EffectivePhysicsWriter(root) == session.LocalSlot;
    }
    void ResetLogChecks()
    {
        foreach (var log in logChecks.Values)
        {
            if (log.Watch != null) log.Watch.Enabled = log.Enabled;
            if (log.SplitState != null && log.StressGuard != null)
            {
                int at = System.Array.IndexOf(log.SplitState.Actions, log.StressGuard); if (at >= 0) log.SplitState.Actions[at] = log.Stress;
                int activeAt = log.SplitState.ActiveActions.IndexOf(log.StressGuard); if (activeAt >= 0) log.SplitState.ActiveActions[activeAt] = log.Stress;
            }
            if (log.State != null && log.Hold != null)
            {
                var actions = new List<FsmStateAction>(log.State.Actions);
                int guardAt = actions.IndexOf(log.Guard); if (guardAt >= 0) actions[guardAt] = log.Watch;
                actions.Remove(log.Hold); log.State.Actions = actions.ToArray();
                int activeAt = log.State.ActiveActions.IndexOf(log.Guard);
                if (activeAt >= 0) { log.Watch.Active = true; log.Watch.Finished = false; log.State.ActiveActions[activeAt] = log.Watch; }
                log.State.ActiveActions.Remove(log.Hold); log.Hold.Active = false;
                log.Guard?.RestoreNative();
            }
        }
        logChecks.Clear(); staleLogChecks.Clear();
    }
    void UpdateLogChecks()
    {
        staleLogChecks.Clear();
        foreach (var pair in logChecks)
        {
            var log = pair.Value;
            if (log.Fsm == null || log.Root == null) { staleLogChecks.Add(pair.Key); continue; }
            // The wrapper checks authority on every native update; toggling only
            // Enabled would not pause an action already in ActiveActions.
        }
        foreach (var fsm in staleLogChecks) logChecks.Remove(fsm);
    }
    bool ValidateLogStep(Connection from, uint id, int stateIndex)
    {
        var fsm = registry.FindFsm(id);
        if (fsm == null || !logChecks.TryGetValue(fsm, out var log)) return true;
        if (log.Completed || stateIndex >= fsm.FsmStates.Length || fsm.FsmStates[stateIndex].Name != "State 2") return false;
        if (!session.IsHost) return from == session.HostConnection;
        return from != null && from.Established && LogOwner(log) == from.Slot;
    }
    void RefreshLog(LogCheck log)
    {
        var root = log.Root == null ? null : registry.Find(log.Root);
        var half = log.Fsm == null ? null : registry.Find(log.Fsm.gameObject);
        if (root != null) objects.RefreshBody(root);
        if (half != null) objects.RefreshBody(half);
    }

    // Called only when the player explicitly writes a diagnostic report. Native
    // axe/stump state and collider flags are observed without restarting a FSM,
    // changing a log's owner, or applying another physical strike.
    public void DumpLogs(System.IO.TextWriter writer)
    {
        writer.WriteLine("# native-log-cut " + nativeLogCut.DebugStatus);
        writer.WriteLine("kind\tfsmId\tkey\tstate\tcompleted\tremoteSplit\twatchEnabled\twatchFinished\twatchActive\tguardNativeEntered\tguardCached\tholdCached\trootPhysics\thalfPhysics");
        foreach (var log in logChecks.Values)
        {
            uint id = 0; if (log.Fsm != null) registry.TryGetFsmId(log.Fsm, out id);
            writer.WriteLine("log\t" + id + "\t" + (log.Fsm == null ? "destroyed" : registry.FsmKey(log.Fsm)) + "\t" +
                (log.Fsm == null ? "" : log.Fsm.ActiveStateName) + "\t" + log.Completed + "\t" + log.RemoteSplit + "\t" +
                (log.Watch != null && log.Watch.Enabled) + "\t" + (log.Watch != null && log.Watch.Finished) + "\t" +
                (log.Watch != null && log.Watch.Active) + "\t" + (log.Guard != null && log.Guard.NativeEntered) + "\t" +
                (log.State != null && log.State.ActiveActions.Contains(log.Guard)) + "\t" +
                (log.State != null && log.State.ActiveActions.Contains(log.Hold)) + "\t" + LogBodyStatus(log.Root) + "\t" +
                LogBodyStatus(log.Fsm == null ? null : log.Fsm.gameObject));
        }
        var player = GameObject.Find("PLAYER");
        var axe = player == null ? null : player.transform.Find("Pivot/AnimPivot/Camera/Ax");
        var axeUse = axe == null ? null : axe.gameObject.GetPlayMaker("Use");
        var pivot = axe == null ? null : axe.Find("Pivot");
        var blade = pivot == null ? null : pivot.Find("Collider");
        var bladeShape = blade == null ? null : blade.GetComponent<Collider>();
        writer.WriteLine("native-axe\tstate=" + (axeUse == null ? "missing" : axeUse.ActiveStateName) +
            ";enabled=" + (axeUse != null && axeUse.enabled) + ";started=" + (axeUse != null && axeUse.Fsm.Started) +
            ";active=" + (axe != null && axe.gameObject.activeInHierarchy) +
            ";rotation=" + axeUse?.FsmVariables.FindFsmFloat("Rotation")?.Value +
            ";force=" + axeUse?.FsmVariables.FindFsmFloat("Force")?.Value +
            ";pivot=" + LogBodyStatus(pivot == null ? null : pivot.gameObject) +
            ";bladeActive=" + (blade != null && blade.gameObject.activeInHierarchy) +
            ";bladeEnabled=" + (bladeShape != null && bladeShape.enabled) +
            ";bladeTrigger=" + (bladeShape != null && bladeShape.isTrigger) +
            ";bladeLayer=" + (blade == null ? -1 : blade.gameObject.layer));
        foreach (var path in new[] { "YARD/MachineHall/Logging", "COTTAGE/Logging", "CABIN/LOD/Logging" })
        {
            var source = GameObject.Find(path + "/Logwall");
            var use = source == null ? null : source.GetPlayMaker("Use");
            var stump = GameObject.Find(path + "/Pölkky");
            var checkAt = stump == null ? null : stump.transform.Find("LogCheck");
            var check = checkAt == null ? null : checkAt.GetComponent<PlayMakerFSM>();
            writer.WriteLine("native-stump\t" + path + ";sourceState=" + (use == null ? "missing" : use.ActiveStateName) +
                ";noLog=" + use?.FsmVariables.FindFsmBool("NoLog")?.Value + ";ax=" + use?.FsmVariables.FindFsmBool("Ax")?.Value +
                ";sourceLog=" + LogBodyStatus(use?.FsmVariables.FindFsmGameObject("Log")?.Value) +
                ";checkState=" + (check == null ? "missing" : check.ActiveStateName) +
                ";checkActive=" + (checkAt != null && checkAt.gameObject.activeInHierarchy));
        }
    }
    string LogBodyStatus(GameObject go)
    {
        if (go == null) return "missing";
        var obj = registry.Find(go); var body = go.GetComponent<Rigidbody>(); var joint = go.GetComponent<FixedJoint>();
        int shapes = 0, solid = 0;
        foreach (var shape in go.GetComponentsInChildren<Collider>(true))
        {
            if (shape == null || shape.attachedRigidbody != body) continue;
            shapes++; if (shape.enabled && shape.gameObject.activeInHierarchy && !shape.isTrigger) solid++;
        }
        return "id=" + (obj == null ? 0u : obj.Id) + ";name=" + go.name + ";active=" + go.activeInHierarchy + ";layer=" + go.layer +
            ";owner=" + (obj == null ? 255 : obj.Owner.Owner) + ";seq=" + (obj == null ? 0 : obj.Owner.Seq) +
            ";effective=" + (obj == null ? 255 : objects.EffectivePhysicsWriter(obj)) +
            ";ready=" + (obj != null && objects.IsPhysicsWriterReady(obj)) + ";pending=" + (obj != null && obj.Pending) +
            ";proxy=" + (obj != null && obj.Proxy) + ";attached=" + (obj?.AttachedTo == null ? 0u : obj.AttachedTo.Id) +
            ";body=" + (body != null) + ";kinematic=" + (body != null && body.isKinematic) +
            ";solid=" + solid + "/" + shapes + ";joint=" + (joint != null) +
            ";jointBody=" + (joint?.connectedBody == null ? "none" : joint.connectedBody.name) +
            ";breakForce=" + (joint == null ? "" : joint.breakForce.ToString("R", System.Globalization.CultureInfo.InvariantCulture)) +
            ";breakTorque=" + (joint == null ? "" : joint.breakTorque.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
    }

    void HookSteps(PlayMakerFSM fsm, System.Func<string, bool> isStep)
    {
        var states = fsm.FsmStates;
        var hooked = false;
        for (var i = 0; i < states.Length; i++)
        {
            var name = states[i].Name;
            if (!isStep(name))
                continue;
            var index = i;
            fsm.FsmInject(name, () => OnLocalStep(fsm, index), index: 0);
            fsm.AddSharedGlobalTransition(StepEvent + name, name);
            hooked = true;
        }
        if (!hooked)
            MarkUnsupported(fsm, "Не найдено состояние действия для этого профиля механизма.");
    }

    void OnLocalStep(PlayMakerFSM fsm, int stateIndex)
    {
        if (applying || !Active || !registry.TryGetFsmId(fsm, out var id))
            return;
        if (logChecks.TryGetValue(fsm, out var log))
        {
            if (log.Completed || !LocalLogAuthority(log)) return;
            log.Completed = true; RefreshLog(log);
        }
        var w = session.BeginMessage(MessageType.StateStep);
        w.WriteUInt(id);
        w.WriteByte((byte)stateIndex);
        session.Broadcast(Channel.Control);
        Sent++;
        if (Diagnostics.Logging)
            Diagnostics.Log("ФСМ: отправлено " + registry.FsmKey(fsm));
    }

    void ApplyStep(uint id, int stateIndex)
    {
        var fsm = registry.FindFsm(id);
        if (fsm == null || stateIndex >= fsm.FsmStates.Length)
        {
            MarkUnknown("действие", id);
            return;
        }
        if (logChecks.TryGetValue(fsm, out var log))
        {
            if (log.Completed || fsm.FsmStates[stateIndex].Name != "State 2") return;
            log.Completed = true; log.RemoteSplit = true;
            Apply(fsm, StepEvent + "State 2", () =>
            {
                // The authoritative solver already broke this joint. Replay the
                // same native two-half split, never another CreateObject birth.
                var joint = fsm.GetComponent<FixedJoint>(); if (joint != null) UnityEngine.Object.Destroy(joint);
            }, () => RefreshLog(log));
            return;
        }
        if (ignitions.Contains(fsm) && fsm.FsmStates[stateIndex].Name == AccState)
        {
            TurnKeyToAcc(fsm);
            return;
        }
        if(jackSteps.Contains(fsm))
        { Apply(fsm,StepEvent+fsm.FsmStates[stateIndex].Name,()=>remoteJackSteps.Add(fsm)); return; }
        Apply(fsm, StepEvent + fsm.FsmStates[stateIndex].Name);
    }

    void OnLocalAssemble(PlayMakerFSM fsm, FsmGameObject partVar, byte variant)
    {
        if (assemblyReplays.TryGetValue(fsm, out var replay))
        {
            if (replay.CompletionVariant == variant)
                replay.Reached = true;
            return;
        }
        if (applying || !Active || !registry.TryGetFsmId(fsm, out var id))
            return;
        // The save also assembles parts while loading; only an assembly from the local hand is news.
        var part = registry.Find(partVar.Value);
        if (part == null || !objects.WasRecentlyHeldLocally(part))
            return;
        var completion = assemblyCompletion[fsm][variant];
        if (completion != variant)
            assemblyReplays[fsm] = new AssemblyReplay { CompletionVariant = completion, Started = Time.realtimeSinceStartup };

        var w = session.BeginMessage(MessageType.PartAssemble);
        w.WriteUInt(id);
        w.WriteByte(variant);
        w.WriteUInt(part.Id);
        session.Broadcast(Channel.Control);
        Sent++;
        if (Diagnostics.Logging)
            Diagnostics.Log("ФСМ: отправлено " + registry.FsmKey(fsm));
        objects.ReleaseWithoutPose(part);
        objects.RefreshBody(part);
    }

    void OnLocalRemove(PlayMakerFSM fsm, FsmBool detach, byte variant)
    {
        hinges.NoteRemoval(fsm);
        if (!applying && hinges.IsRemotePhysicalRemoval(fsm)) return;
        objects.PrepareHingedRemoval(registry.Find(fsm.gameObject));
        // Detach is set when a removal cascades from another part; every machine runs that cascade itself.
        if (applying || !Active || detach.Value || !registry.TryGetFsmId(fsm, out var id))
            return;
        var w = session.BeginMessage(MessageType.PartRemove);
        w.WriteUInt(id);
        w.WriteByte(variant);
        session.Broadcast(Channel.Control);
        Sent++;
        if (Diagnostics.Logging)
            Diagnostics.Log("ФСМ: отправлено " + registry.FsmKey(fsm));
        var part = registry.Find(fsm.gameObject);
        if (part != null)
            objects.ClaimNextStep(part);
    }

    void OnLocalTurn(PlayMakerFSM fsm)
    {
        if (!applying && Active)
            turning.Add(fsm);
    }

    void OnStageSettled(PlayMakerFSM fsm)
    {
        if (!bolts.TryGetValue(fsm, out var bolt))
            return;
        // Setup loads this bolt's stage from the part's saved array before reaching Get scroll 2.
        // A remote change must not interrupt that setup and be overwritten by the saved value.
        bolt.Ready = true;
        if (applying || !turning.Remove(fsm) || !Active || !registry.TryGetFsmId(fsm, out var id))
            return;
        var w = session.BeginMessage(MessageType.BoltStage);
        w.WriteUInt(id);
        w.Write((uint)Mathf.Clamp(bolt.Stage.Value, 0, bolt.MaxStage), 4);
        var tightness = TightnessFor(bolt);
        w.WriteFloat(tightness == null ? 0 : tightness.Value);
        session.Broadcast(Channel.Control);
        Sent++;
        if (Diagnostics.Logging)
            Diagnostics.Log("ФСМ: отправлено " + registry.FsmKey(fsm));
    }

    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        switch (type)
        {
            case MessageType.MechanismAction:
                mechanisms.Receive(from, r);
                break;
            case MessageType.PartAssemble:
                var assemblyId = r.ReadUInt();
                var variant = r.ReadByte();
                var partId = r.ReadUInt();
                if (r.Overflow || variant >= AssemblyStates.Length)
                    return;
                if (ShouldRelay)
                {
                    var w = session.BeginMessage(type);
                    w.WriteUInt(assemblyId);
                    w.WriteByte(variant);
                    w.WriteUInt(partId);
                    session.Broadcast(Channel.Control, from);
                }
                ApplyAssemble(assemblyId, variant, partId);
                break;
            case MessageType.PartRemove:
                var removalId = r.ReadUInt();
                var removalVariant = r.ReadByte();
                if (r.Overflow || removalVariant >= RemovalStates.Length)
                    return;
                if (ShouldRelay)
                {
                    var w = session.BeginMessage(type);
                    w.WriteUInt(removalId);
                    w.WriteByte(removalVariant);
                    session.Broadcast(Channel.Control, from);
                }
                ApplyRemove(removalId, removalVariant);
                break;
            case MessageType.StateStep:
                var turnId = r.ReadUInt();
                var turnState = r.ReadByte();
                if (r.Overflow || r.RemainingBits != 0 || !ValidateLogStep(from, turnId, turnState))
                    return;
                if (ShouldRelay)
                {
                    var w = session.BeginMessage(type);
                    w.WriteUInt(turnId);
                    w.WriteByte(turnState);
                    session.Broadcast(Channel.Control, from);
                }
                ApplyStep(turnId, turnState);
                break;
            case MessageType.Payment:
                var paymentId = r.ReadUInt();
                if (!r.Overflow)
                    ApplyPayment(from, paymentId, r);
                break;
            case MessageType.ShelfStock:
                var shelfId = r.ReadUInt();
                var bought = r.ReadByte();
                if (r.Overflow)
                    return;
                if (ShouldRelay)
                {
                    var w = session.BeginMessage(type);
                    w.WriteUInt(shelfId);
                    w.WriteByte(bought);
                    session.Broadcast(Channel.Control, from);
                }
                ApplyStock(shelfId, bought);
                break;
            case MessageType.ToggleState:
                var toggleId = r.ReadUInt();
                var toggleIndex = r.ReadByte();
                bool parkingToggle=objects.IsGifuParkingUse(registry.FindFsm(toggleId));
                ushort receivedParkingEpoch=parkingToggle?r.ReadUShort():(ushort)0;
                uint receivedParkingSequence=parkingToggle?r.ReadUInt():0;
                if(parkingToggle&&(r.Overflow||r.RemainingBits!=0))return;
                // Canonical parking seeds bypass ordinary toggle dedupe and never relay.
                if(parkingToggle&&(toggleIndex==0x80||toggleIndex==0x81))
                {if(!r.Overflow)objects.ReceiveGifuParkingSeed(from,toggleIndex,receivedParkingEpoch,receivedParkingSequence);return;}
                if (r.Overflow || parkingToggle&&!objects.AcceptGifuParking(from,toggleIndex,receivedParkingEpoch,receivedParkingSequence))
                    return;
                if (hinges.Owns(toggleId))
                {
                    hinges.Receive(from, toggleId, toggleIndex, r);
                    return;
                }
                if (ShouldRelay)
                {
                    var w = session.BeginMessage(type);
                    w.WriteUInt(toggleId);
                    w.WriteByte(toggleIndex);
                    if(parkingToggle){w.WriteUShort(receivedParkingEpoch);w.WriteUInt(receivedParkingSequence);}
                    session.Broadcast(Channel.Control, from);
                }
                ApplyToggle(toggleId, toggleIndex, parkingToggle?receivedParkingEpoch:(ushort?)null);
                break;
            case MessageType.BoltStage:
                var boltId = r.ReadUInt();
                var stage = (int)r.Read(4);
                var tightness = r.ReadFloat();
                if (r.Overflow || stage > 8 || float.IsNaN(tightness) || float.IsInfinity(tightness) || tightness < 0 || tightness > MaxPartTightness)
                    return;
                ApplyStage(boltId, stage, tightness);
                break;
        }
    }

    // Clients only talk to the host, so the host forwards every change to the other clients.
    bool ShouldRelay => session.IsHost && session.Connections.Count > 1;

    void ApplyAssemble(uint assemblyId, byte variant, uint partId)
    {
        var fsm = registry.FindFsm(assemblyId);
        var part = registry.Find(partId);
        if (fsm == null || part == null || !assemblyVariants.TryGetValue(fsm, out var mask) || (mask & (1 << variant)) == 0)
        {
            MarkUnknown("установка", assemblyId);
            return;
        }
        var partVar = fsm.FsmVariables.FindFsmGameObject("Part");
        var replay = new AssemblyReplay { CompletionVariant = assemblyCompletion[fsm][variant], Remote = true };
        Apply(fsm, AssemblyEventFor(variant), () =>
        {
            replay.Started = Time.realtimeSinceStartup;
            assemblyReplays[fsm] = replay;
            objects.TakeOutOfProxy(part);
            partVar.Value = part.Go;
        }, () =>
        {
            assemblyReplays.Remove(fsm);
            objects.RefreshBody(part);
        }, null, part.Go, () => replay.Reached);
    }

    void ApplyRemove(uint removalId, byte variant)
    {
        var fsm = registry.FindFsm(removalId);
        if (fsm == null || !removalVariants.TryGetValue(fsm, out var mask) || (mask & (1 << variant)) == 0)
        {
            MarkUnknown("снятие", removalId);
            return;
        }
        Apply(fsm, RemovalEventFor(variant), null, () =>
        {
            var part = registry.Find(fsm.gameObject);
            if (part != null)
                objects.RefreshBody(part);
        }, null, fsm.gameObject);
    }

    // Native turns finish synchronously: IntAdd changes Stage and AddFsmFloat changes the part's
    // total before returning to Get scroll 2. On the host, replace only this bolt's contribution.
    // Summing every FSM's Stage would lose saved stages in bolts whose Setup has not run yet.
    public static float ReconcileBoltTightness(float hostTotal, int oldStage, int newStage) =>
        System.Math.Max(0, System.Math.Min(MaxPartTightness, hostTotal + newStage - oldStage));

    void ApplyStage(uint boltId, int stage, float tightness)
    {
        var fsm = registry.FindFsm(boltId);
        if (fsm == null || !bolts.TryGetValue(fsm, out var bolt) || stage > bolt.MaxStage)
        {
            MarkUnknown("болт", boltId);
            return;
        }
        var hostCanonical = session.IsHost;
        FsmFloat total = null;
        var canonicalTotal = tightness;
        Apply(fsm, StageEvent, () =>
        {
            // Cancel an unfinished local notification before re-entering Get scroll 2. Otherwise
            // the replay can be sent back as another local turn, creating an echo loop.
            turning.Remove(fsm);
            total = TightnessFor(bolt);
            if (hostCanonical)
                canonicalTotal = total == null ? 0 : ReconcileBoltTightness(total.Value, bolt.Stage.Value, stage);
            bolt.Stage.Value = stage;
        }, () =>
        {
            if (total != null)
                total.Value = canonicalTotal;
            if (hostCanonical && Active && session.IsHost)
            {
                var w = session.BeginMessage(MessageType.BoltStage);
                w.WriteUInt(boltId);
                w.Write((uint)stage, 4);
                w.WriteFloat(canonicalTotal);
                // Include the requesting guest. TCP control order defines the final accepted state
                // even when both players predicted different changes to the same bolt.
                session.Broadcast(Channel.Control);
            }
        }, () => bolt.Ready, bolt.Part.Value);
    }

    void MarkUnknown(string what, uint id)
    {
        Unknown++;
        if (Diagnostics.Logging)
            Diagnostics.Log("ФСМ: неизвестно " + what + " " + id.ToString("x8"));
    }

    bool CanEnter(PlayMakerFSM fsm, DeferredAction action) =>
        IsRunning(fsm) && !assemblyReplays.ContainsKey(fsm) && (action.Ready == null || action.Ready()) &&
        (action.OrderNode == null || action.OrderNode.List.First == action.OrderNode);

    void CompleteOrder(DeferredAction action)
    {
        var node = action.OrderNode;
        if (node == null)
            return;
        var list = node.List;
        list.Remove(node);
        action.OrderNode = null;
        if (list.Count == 0)
            partOrder.Remove(action.RelatedPart);
    }

    void Apply(PlayMakerFSM fsm, string eventName, System.Action before = null, System.Action after = null, System.Func<bool> ready = null, GameObject relatedPart = null, System.Func<bool> completed = null)
    {
        Applied++;
        var action = new DeferredAction { EventName = eventName, Before = before, After = after, Ready = ready, Fsm = fsm, Completed = completed };
        // Include immediately started asynchronous assembly: its native Wait must retain the part's
        // place in the order, rather than letting a later removal interrupt mounting halfway.
        if (relatedPart != null)
        {
            if (!partOrder.TryGetValue(relatedPart, out var order))
                partOrder[relatedPart] = order = new LinkedList<DeferredAction>();
            action.RelatedPart = relatedPart;
            action.OrderNode = order.AddLast(action);
        }
        if (!deferred.TryGetValue(fsm, out var queue) && CanEnter(fsm, action))
        {
            Enter(fsm, action);
            return;
        }
        if (Diagnostics.Logging)
            Diagnostics.Log("ФСМ: отложено " + registry.FsmKey(fsm) + " " + eventName);
        if (deferredCount >= MaxDeferred)
        {
            CompleteOrder(action);
            return;
        }
        if (queue == null)
        {
            queue = new Queue<DeferredAction>();
            deferred[fsm] = queue;
            deferredFsms.Add(fsm);
        }
        queue.Enqueue(action);
        deferredCount++;
    }

    void FinishAction(DeferredAction action)
    {
        var wasApplying = applying;
        applying = true;
        try
        {
            action.After?.Invoke();
        }
        finally
        {
            CompleteOrder(action);
            applying = wasApplying;
        }
    }

    void Enter(PlayMakerFSM fsm, DeferredAction action)
    {
        if (Diagnostics.Logging)
            Diagnostics.Log("ФСМ: применено " + registry.FsmKey(fsm) + " " + action.EventName + " из " + fsm.ActiveStateName);
        var wallet = walletSteps.Contains(fsm) && money != null ? money.Value : float.NaN;
        var wasApplying = applying;
        applying = true;
        try
        {
            action.Before?.Invoke();
            fsm.SendEvent(action.EventName);
            if (action.Completed != null && !action.Completed())
                inFlight.Add(action);
            else
                FinishAction(action);
        }
        catch
        {
            assemblyReplays.Remove(fsm);
            CompleteOrder(action);
            throw;
        }
        finally
        {
            applying = wasApplying;
            if (!float.IsNaN(wallet))
                money.Value = wallet;
        }
    }
}
