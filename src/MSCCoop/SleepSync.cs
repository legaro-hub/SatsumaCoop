using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Only voluntary beds enter this barrier. Passing out, arrest and other forced transitions are
// deliberately left to their native FSMs. All connected players must be lying down before the host commits.
sealed class SleepSync
{
    const string ReadyState = "SATCOOP Sleep ready";
    const string TailPrefix = "SATCOOP Sleep tail ";
    const string GoEvent = "SATCOOP_SLEEP_GO";
    const string ContinueEvent = "SATCOOP_SLEEP_CONTINUE";
    const string CancelEvent = "SATCOOP_SLEEP_CANCEL";
    const string LieEvent = "SATCOOP_SLEEP_TEST_LIE";
    const byte AllMask = (1 << Protocol.MaxPlayers) - 1;

    sealed class Bed
    {
        public PlayMakerFSM Fsm;
        public string Wake;
        public bool SuppressWake;
        public bool AtTail;
    }

    sealed class EnterAction(Action enter) : FsmStateAction
    {
        public override void OnEnter() => enter(); // No Finish: a barrier waits for an explicit event.
    }

    // These two native actions are one-shot. Keep their original initialized references/targets,
    // while leaving animation, fading, parenting and player-control restoration entirely native.
    sealed class GuardedWakeAction(FsmStateAction original, Func<bool> allow) : FsmStateAction
    {
        public override void Init(FsmState state)
        {
            base.Init(state);
            original.Init(state);
        }

        public override void OnEnter()
        {
            if (allow())
                original.OnEnter();
            Finish();
        }
    }

    readonly WorldSync world;
    readonly Dictionary<PlayMakerFSM, Bed> beds = new();
    Session session;
    Bed current;
    bool ready;
    bool focused;
    bool committed;
    bool cancelPending;
    bool hostWakeReceived;
    byte mask;
    uint cycle = 1;
    double nextStatus;
    double nextScan;
    public int Started { get; private set; }
    public int Completed { get; private set; }
    public int Cancelled { get; private set; }
    public int Rejected { get; private set; }
    public int Hooked => beds.Count;
    bool AtReady => current != null && current.Fsm != null && current.Fsm.ActiveStateName == ReadyState;
    public bool Waiting => AtReady || committed;
    public bool CanCancel => AtReady && !committed && !cancelPending;
    public int ReadyCount => CountBits((byte)(mask & PresentMask()));
    public int NeededCount => CountBits(PresentMask());
    static int CountBits(byte value) { int count = 0; while (value != 0) { count += value & 1; value >>= 1; } return count; }
    byte PresentMask() { byte value = 0; if (session != null) for (byte i = 0; i < Protocol.MaxPlayers; i++) if (session.Players[i] != null) value |= (byte)(1 << i); return value; }
    public string DebugBedPath => current == null || current.Fsm == null ? "" : Path(current.Fsm.transform);
    public string DebugStatus => "Сон: готовы " + ReadyCount + "/" + NeededCount + "; цикл=" + cycle + "; кроватей=" + Hooked +
        "; ожидаем=" + Waiting + "; начат=" + committed + "; отмена=" + cancelPending +
        "; начато=" + Started + "; завершено=" + Completed + "; отменено=" + Cancelled +
        "; отклонено=" + Rejected + "; состояние=" + (current == null || current.Fsm == null ? "—" : current.Fsm.ActiveStateName);
    bool Active => ready && session != null && session.State == SessionState.Connected;

    public SleepSync(WorldSync sharedWorld)
    {
        world = sharedWorld;
        world.NativeWakeAllowed = AllowWorldWake;
        world.HostWakeApplied += OnWorldWake;
    }

    public void SetFocus(bool value) => focused = value;

    public void Attach(Session value)
    {
        if (session != null)
        {
            session.MessageReceived -= OnMessage;
            session.PlayerLeft -= OnPlayerLeft;
        }
        AbortLocal();
        session = value;
        session.MessageReceived += OnMessage;
        session.PlayerLeft += OnPlayerLeft;
        cycle = 1;
        mask = 0;
        committed = cancelPending = hostWakeReceived = false;
        Started = Completed = Cancelled = Rejected = 0;
        nextStatus = nextScan = 0;
    }

    public void Detach()
    {
        if (session != null)
        {
            session.MessageReceived -= OnMessage;
            session.PlayerLeft -= OnPlayerLeft;
        }
        AbortLocal();
        session = null;
        ready = false;
        mask = 0;
        committed = cancelPending = hostWakeReceived = false;
    }

    public void OnLevelLoaded()
    {
        current = null;
        ready = false;
        mask = 0;
        committed = cancelPending = hostWakeReceived = false;
        var dead = new List<PlayMakerFSM>();
        foreach (var pair in beds)
            if (pair.Key == null)
                dead.Add(pair.Key);
        foreach (var fsm in dead)
            beds.Remove(fsm);
    }

    public void OnGameReady()
    {
        HomeAdditions.Ensure();
        ScanBeds();
        ready = true;
        nextScan = nextStatus = 0;
        ModConsole.Print("Кооператив: совместный сон подключён к кроватям: " + Hooked + ". Для перемотки должны лечь все подключённые игроки.");
    }

    void ScanBeds()
    {
        foreach (PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
        {
            if (fsm == null || beds.ContainsKey(fsm) || fsm.gameObject.hideFlags != HideFlags.None || fsm.FsmName != "Activate" ||
                fsm.GetState("Calc sleep") == null || fsm.GetState("Calc rates") == null || fsm.GetState("Get positions") == null)
                continue;
            var wake = fsm.GetState("Wake up") != null ? "Wake up" : fsm.GetState("Wake up 2") != null ? "Wake up 2" : null;
            if (wake == null || fsm.GetState("State 5") == null)
                continue;
            try
            {
                HookBed(fsm, wake);
            }
            catch (Exception e)
            {
                ModConsole.Warning("Кооператив: не удалось подключить совместный сон: " + Path(fsm.transform) + ". " + e.Message);
            }
        }
    }

    void HookBed(PlayMakerFSM fsm, string wake)
    {
        var bed = new Bed { Fsm = fsm, Wake = wake };
        var originalStates = (FsmState[])fsm.FsmStates.Clone();
        AddBarrier(fsm, ReadyState, () => OnReady(bed), "Calc sleep", wake);
        // Preserve the native route into sleep, including the bedroom smoking/fire check.
        foreach (var state in originalStates)
            foreach (var transition in state.Transitions)
                if (transition.ToState == "Calc sleep")
                    transition.ToState = ReadyState;
        var rates = fsm.GetState("Calc rates");
        for (var i = 0; i < rates.Transitions.Length; i++)
        {
            var transition = rates.Transitions[i];
            var tailName = TailPrefix + i;
            AddBarrier(fsm, tailName, () => OnTail(bed), transition.ToState, wake);
            transition.ToState = tailName;
        }
        var wakeState = fsm.GetState(wake);
        var actions = wakeState.Actions;
        for (var i = 0; i < actions.Length; i++)
        {
            var action = actions[i];
            var changesClock = action is SetFsmInt set && set.fsmName.Value == "Color" && set.variableName.Value == "Time";
            var wakesWorld = action is SendEvent send && send.sendEvent != null && send.sendEvent.Name == "WAKEUP";
            if (!changesClock && !wakesWorld)
                continue;
            var guarded = new GuardedWakeAction(action, () => AllowBedWorldWake(bed)) { Enabled = action.Enabled };
            guarded.Init(wakeState);
            actions[i] = guarded;
        }
        wakeState.Actions = actions;
        fsm.FsmInject(wake, () => world.NotifyNativeWake(fsm), index: 0);
        fsm.AddSharedGlobalTransition(CancelEvent, wake);
        fsm.AddSharedGlobalTransition(LieEvent, "Get positions");
        fsm.FsmInject("State 5", () => OnBedFinished(bed), index: -1);
        beds.Add(fsm, bed);
    }

    static void AddBarrier(PlayMakerFSM fsm, string name, Action enter, string onward, string wake)
    {
        var state = new FsmState(fsm.Fsm) { Name = name };
        var action = new EnterAction(enter) { Enabled = true };
        action.Init(state);
        state.Actions = new FsmStateAction[] { action };
        state.Transitions = new[]
        {
            new FsmTransition { FsmEvent = FsmEvent.GetFsmEvent(GoEvent), ToState = onward },
            new FsmTransition { FsmEvent = FsmEvent.GetFsmEvent(ContinueEvent), ToState = onward },
            new FsmTransition { FsmEvent = FsmEvent.GetFsmEvent(CancelEvent), ToState = wake },
        };
        var states = new List<FsmState>(fsm.FsmStates) { state };
        fsm.Fsm.States = states.ToArray();
    }

    void OnReady(Bed bed)
    {
        if (!Active)
        {
            bed.SuppressWake = false;
            bed.AtTail = false;
            bed.Fsm.SendEvent(GoEvent);
            return;
        }
        if (current != null && current != bed)
        {
            bed.SuppressWake = true;
            bed.Fsm.SendEvent(CancelEvent);
            return;
        }
        current = bed;
        bed.AtTail = false;
        bed.SuppressWake = false;
        committed = cancelPending = hostWakeReceived = false;
        if (session.IsHost)
        {
            mask |= (byte)(1 << session.LocalSlot);
            SendReady();
            TryStart();
        }
        else
            SendReadyRequest();
    }

    void OnTail(Bed bed)
    {
        if (!Active || session.IsHost)
        {
            bed.Fsm.SendEvent(ContinueEvent);
            return;
        }
        bed.AtTail = true;
        if (hostWakeReceived && committed && current == bed)
            WakeGuest();
    }

    bool AllowBedWorldWake(Bed bed) => !bed.SuppressWake && (session == null || session.IsHost);
    bool AllowWorldWake(PlayMakerFSM fsm) => !beds.TryGetValue(fsm, out var bed) || AllowBedWorldWake(bed);

    void OnBedFinished(Bed bed)
    {
        bed.AtTail = false;
        bed.SuppressWake = false;
        if (current == bed)
            current = null;
    }

    void TryStart()
    {
        if (!Active || !session.IsHost || committed || !AtReady || (mask & PresentMask()) != PresentMask() || !EnoughPresent())
            return;
        committed = true;
        cancelPending = false;
        Started++;
        var writer = session.BeginMessage(MessageType.SleepGo);
        writer.WriteUInt(cycle);
        session.Broadcast(Channel.Control);
        current.Fsm.SendEvent(GoEvent);
    }

    bool EnoughPresent()
    {
        // A host may continue the campaign alone; the ready mask already requires every present player.
        if (NeededCount < 1)
            return false;
        foreach (var connection in session.Connections)
            if (connection.Established && connection.Loading)
                return false;
        return true;
    }

    void SendReady()
    {
        var writer = session.BeginMessage(MessageType.SleepReady);
        writer.WriteUInt(cycle);
        writer.WriteByte(mask);
        session.Broadcast(Channel.Control);
    }

    void SendReadyRequest()
    {
        var writer = session.BeginMessage(MessageType.SleepReady);
        writer.WriteUInt(cycle);
        writer.WriteByte((byte)(1 << session.LocalSlot));
        session.Send(session.HostConnection, Channel.Control);
    }

    public bool Cancel()
    {
        if (!Active || !CanCancel)
            return false;
        if (session.IsHost)
            CancelRound();
        else
        {
            cancelPending = true;
            var writer = session.BeginMessage(MessageType.SleepCancel);
            writer.WriteUInt(cycle);
            session.Send(session.HostConnection, Channel.Control);
        }
        return true;
    }

    void CancelRound()
    {
        if (committed)
            return;
        var writer = session.BeginMessage(MessageType.SleepCancel);
        writer.WriteUInt(cycle);
        session.Broadcast(Channel.Control);
        Cancelled++;
        AbortLocal();
        NextCycle();
        SendReady();
    }

    void NextCycle()
    {
        cycle = cycle == uint.MaxValue ? 1 : cycle + 1;
        mask = 0;
        committed = cancelPending = hostWakeReceived = false;
    }

    void OnWorldWake()
    {
        if (!Active || !committed)
            return;
        if (session.IsHost)
        {
            Completed++;
            NextCycle();
            SendReady();
        }
        else
        {
            hostWakeReceived = true;
            if (current != null && current.AtTail)
                WakeGuest();
        }
    }

    void WakeGuest()
    {
        var bed = current;
        if (bed == null)
            return;
        bed.SuppressWake = true;
        bed.Fsm.SendEvent(CancelEvent); // Wake animation only: clock/broadcast actions are guarded.
        Completed++;
        NextCycle();
    }

    void AbortLocal()
    {
        if (current != null && current.Fsm != null)
        {
            current.SuppressWake = true;
            current.Fsm.SendEvent(CancelEvent);
        }
        current = null;
    }

    void OnPlayerLeft(PlayerInfo player)
    {
        if (player.Slot == session.LocalSlot)
            return;
        if (session.IsHost && !committed && (mask != 0 || current != null))
            CancelRound();
        else
        {
            AbortLocal();
            mask = 0;
            committed = cancelPending = hostWakeReceived = false;
        }
    }

    void OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if (type != MessageType.SleepReady && type != MessageType.SleepGo && type != MessageType.SleepCancel)
            return;
        var packetCycle = reader.ReadUInt();
        var packetMask = type == MessageType.SleepReady ? reader.ReadByte() : (byte)0;
        if (!Active || reader.Overflow || from == null || !from.Established || packetCycle == 0)
        {
            Rejected++;
            return;
        }
        if (session.IsHost)
        {
            if (packetCycle != cycle || from.Slot == session.LocalSlot || from.Slot >= Protocol.MaxPlayers ||
                session.Players[from.Slot] == null || from.Loading || committed)
            {
                Rejected++;
                return;
            }
            if (type == MessageType.SleepReady && packetMask == (1 << from.Slot))
            {
                mask |= packetMask;
                SendReady();
                TryStart();
            }
            else if (type == MessageType.SleepCancel)
                CancelRound();
            else
                Rejected++;
            return;
        }
        if (from != session.HostConnection || (packetMask & ~AllMask) != 0 || packetCycle < cycle)
        {
            Rejected++;
            return;
        }
        if (type == MessageType.SleepReady)
        {
            if (packetCycle > cycle)
            {
                // Reliable host order normally delivers Cancel/WorldWake first. A newer round
                // still releases an interrupted wait instead of leaving the camera black forever.
                AbortLocal();
                committed = cancelPending = hostWakeReceived = false;
                cycle = packetCycle;
            }
            mask = packetMask;
        }
        else if (packetCycle != cycle)
            Rejected++;
        else if (type == MessageType.SleepCancel && !committed)
        {
            Cancelled++;
            AbortLocal();
            NextCycle();
        }
        else if (type == MessageType.SleepGo && current != null && !committed)
        {
            committed = true;
            cancelPending = false;
            Started++;
            current.Fsm.SendEvent(GoEvent);
        }
        else
            Rejected++;
    }

    public void Update()
    {
        if (!Active)
            return;
        if (focused && CanCancel && Input.GetKeyDown(KeyCode.Backspace))
            Cancel();
        if (current != null && (current.Fsm == null || !current.Fsm.gameObject.activeInHierarchy))
        {
            if (session.IsHost && !committed)
                CancelRound();
            else if (!committed)
                Cancel();
        }
        if (session.Now >= nextScan)
        {
            nextScan = session.Now + 2;
            ScanBeds();
        }
        if (session.Now < nextStatus)
            return;
        nextStatus = session.Now + 1;
        if (session.IsHost)
        {
            SendReady();
            TryStart();
        }
        else if (AtReady && !committed && !cancelPending)
            SendReadyRequest();
    }

    // A test helper may enter the native positioning/animation path; this does not set fatigue,
    // change the clock, teleport the player or bypass the all-player ready barrier.
    public bool TestLie()
    {
        if (!Active || current != null)
            return false;
        var player = GameObject.Find("PLAYER");
        if (player == null)
            return false;
        Bed nearest = null;
        var distance = float.PositiveInfinity;
        foreach (var bed in beds.Values)
        {
            if (bed.Fsm == null || !bed.Fsm.enabled || !bed.Fsm.gameObject.activeInHierarchy)
                continue;
            var candidate = (bed.Fsm.transform.position - player.transform.position).sqrMagnitude;
            if (candidate < distance)
            {
                nearest = bed;
                distance = candidate;
            }
        }
        if (nearest == null)
            return false;
        nearest.Fsm.SendEvent(LieEvent);
        return true;
    }

    static string Path(Transform transform) => transform.parent == null ? transform.name : Path(transform.parent) + "/" + transform.name;
}
