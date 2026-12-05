using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// One stock pot/cup, one host ledger. Native host Fire/Data/Empty and receivers
// keep the real recipe. A cup transfer spends water and fills the cup atomically;
// only its acknowledged drinker enters the native personal drinking animation.
sealed class CoffeeSync(ObjectRegistry registry)
{
    const string Prefix = "SATCOOP_COFFEE_";
    const MessageType StateType = (MessageType)98, IntentType = (MessageType)99, DecisionType = (MessageType)100;
    const int MaxPending = 8;
    static uint epochCounter = unchecked((uint)Environment.TickCount);
    sealed class Entry
    {
        public PlayMakerFSM Fsm;
        public FsmState State, Native;
        public FsmStateAction[] Actions;
        public FsmTransition[] Transitions;
        public CoffeeIntentKind Kind;
        public bool Cap;
        public string Event;
    }
    sealed class EntryGate(CoffeeSync owner, Entry entry) : FsmStateAction
    {
        public override void OnEnter() { owner.Request(entry); Finish(); }
    }
    sealed class DrinkReceiptAction(CoffeeSync owner) : FsmStateAction
    {
        public override void OnEnter() { owner.InjectDrinkReceipt(); Finish(); }
    }
    sealed class Pending
    {
        public CoffeeIntent Intent;
        public Entry Entry;
        public double Sent, Until;
    }
    sealed class FsmFlag { public PlayMakerFSM Fsm; public bool Enabled; }
    sealed class ActionFlag { public FsmStateAction Action; public bool Enabled; public ActiveActionPause Pause; }
    readonly List<Entry> entries = new();
    readonly List<FsmFlag> disabledFsms = new();
    readonly List<ActionFlag> disabledActions = new();
    readonly Dictionary<uint, Pending> pending = new();
    readonly List<uint> expired = new();
    Session session;
    NetObject pot, cup;
    PlayMakerFSM data, fire, empty, cap, cupUse, panPour;
    FsmFloat water, ground, coffee, caffeine, boilVolume, cupCoffee, cupCaffeine, cupPos;
    FsmBool capOpen;
    GameObject functions, capMesh, boilObject;
    Transform panTarget, cupTarget, cupLevel;
    Renderer potWaterRenderer, cupWaterRenderer;
    AudioSource boilAudio;
    CoffeeLedger ledger;
    CoffeeState canonical;
    CoffeeDecision drinkReceipt;
    bool drinkReceiptPending;
    bool ready, gotState;
    uint sequence, lastSentRevision;
    double nextSend, nextFull, nextScan, nextHeartbeat, pourUntil;
    Entry pourEntry, endEntry, drinkEntry, openEntry, closeEntry;
    public Func<ulong, Transform> RemoteHand { get; set; }
    public int Accepted { get; private set; }
    public int Rejected { get; private set; }
    public int Drinks { get; private set; }
    public int StatesReceived { get; private set; }
    public GameObject DebugPot => pot?.Go;
    public GameObject DebugCup => cup?.Go;
    public Transform DebugPanTarget => panTarget;
    public Transform DebugCupTarget => cupTarget;
    public string DebugStatus => "кофе: " + (ready ? "связан" : "ожидание") + ", ревизия=" + canonical.Revision +
        ", принято=" + Accepted + ", выпито=" + Drinks + ", отказов=" + Rejected;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    bool HaveState => Active && (session.IsHost || gotState);

    static bool IsPot(GameObject go) => go != null && go.name == "coffee pan(itemx)" && go.GetPlayMaker("Data") != null;
    static bool IsCup(GameObject go) => go != null && go.name == "coffee cup(itemx)" && go.GetPlayMaker("Use") != null;
    public static bool OwnsContentFsm(PlayMakerFSM fsm) => fsm != null &&
        ((fsm.FsmName == "Data" && IsPot(fsm.gameObject)) || (fsm.FsmName == "Use" && IsCup(fsm.gameObject)));
    public static bool Covers(PlayMakerFSM fsm, string field) => OwnsContentFsm(fsm) &&
        (field == "Water" || field == "Ground" || field == "Coffee" || field == "Caffeine" || field == "BoilVolume" || field == "CapOpen");

    public void Attach(Session value)
    {
        Detach(); session = value;
        if (session != null) { session.MessageReceived += OnMessage; session.PlayerLeft += OnPlayerLeft; }
    }
    public void Detach()
    {
        if (session != null) { session.MessageReceived -= OnMessage; session.PlayerLeft -= OnPlayerLeft; }
        Reset(); session = null;
    }
    public void OnLevelLoaded() => Reset();
    void Reset()
    {
        ready = false;
        if (panPour != null && panPour.Fsm.Started) panPour.SendEvent("POUROFF");
        // Restore only the states and actions this module changed, including the
        // independent active action cache in the installed legacy PlayMaker.
        foreach (var flag in disabledActions) { flag.Action.Enabled = flag.Enabled; flag.Pause?.Restore(); }
        foreach (var e in entries)
        {
            if (e.Fsm == null) continue;
            if (e.Fsm.ActiveStateName == e.State.Name || e.Fsm.ActiveStateName == e.Native.Name)
                e.Fsm.SendEvent(e.Event + (e.Fsm == cap && capOpen != null && capOpen.Value ? "_CANCEL_OPEN" : "_CANCEL"));
            e.State.Actions = e.Actions; e.State.Transitions = e.Transitions;
            foreach (var action in e.Actions) action.Init(e.State);
            var states = new List<FsmState>(e.Fsm.Fsm.States); states.Remove(e.Native); e.Fsm.Fsm.States = states.ToArray();
            var globals = new List<FsmTransition>();
            foreach (var transition in e.Fsm.Fsm.GlobalTransitions)
                if (transition.EventName != e.Event && transition.EventName != e.Event + "_CANCEL" && transition.EventName != e.Event + "_CANCEL_OPEN") globals.Add(transition);
            e.Fsm.Fsm.GlobalTransitions = globals.ToArray();
        }
        foreach (var flag in disabledFsms) if (flag.Fsm != null) flag.Fsm.enabled = flag.Enabled;
        // The lid may have changed since we captured the guest component flag.
        if (empty != null && capOpen != null) empty.enabled = capOpen.Value;
        entries.Clear(); disabledActions.Clear(); disabledFsms.Clear(); pending.Clear(); expired.Clear();
        pot = cup = null; data = fire = empty = cap = cupUse = panPour = null;
        water = ground = coffee = caffeine = boilVolume = cupCoffee = cupCaffeine = cupPos = null; capOpen = null;
        functions = capMesh = boilObject = null; panTarget = cupTarget = cupLevel = null;
        potWaterRenderer = cupWaterRenderer = null; boilAudio = null;
        pourEntry = endEntry = drinkEntry = openEntry = closeEntry = null;
        ledger = null; canonical = default(CoffeeState); drinkReceipt = default(CoffeeDecision);
        drinkReceiptPending = false; gotState = false;
        sequence = lastSentRevision = 0; nextSend = nextFull = nextScan = nextHeartbeat = pourUntil = 0;
        Accepted = Rejected = Drinks = StatesReceived = 0;
    }
    public void OnGameReady() { Reset(); if (session != null) TryBind(); }
    static PlayMakerFSM ChildFsm(GameObject root, string child, string name)
    {
        var transform = root.transform.Find(child);
        return transform == null ? null : transform.gameObject.GetPlayMaker(name);
    }
    void TryBind()
    {
        foreach (var obj in registry.Objects)
        {
            if (IsPot(obj.Go)) pot = obj;
            else if (IsCup(obj.Go)) cup = obj;
        }
        if (pot == null || cup == null || pot.Go == null || cup.Go == null) return;
        data = pot.Go.GetPlayMaker("Data"); fire = pot.Go.GetPlayMaker("Fire"); empty = pot.Go.GetPlayMaker("Empty");
        cap = ChildFsm(pot.Go, "Cap", "Use"); cupUse = cup.Go.GetPlayMaker("Use");
        panPour = ChildFsm(pot.Go, "PanTarget", "Pour");
        if (data == null || fire == null || empty == null || cap == null || cupUse == null || panPour == null ||
            !data.Fsm.Started || !cap.Fsm.Started || !cupUse.Fsm.Started || !panPour.Fsm.Started) return;
        water = data.FsmVariables.FindFsmFloat("Water"); ground = data.FsmVariables.FindFsmFloat("Ground");
        coffee = data.FsmVariables.FindFsmFloat("Coffee"); caffeine = data.FsmVariables.FindFsmFloat("Caffeine");
        boilVolume = data.FsmVariables.FindFsmFloat("BoilVolume"); capOpen = data.FsmVariables.FindFsmBool("CapOpen");
        cupCoffee = cupUse.FsmVariables.FindFsmFloat("Coffee"); cupCaffeine = cupUse.FsmVariables.FindFsmFloat("Caffeine");
        cupPos = cupUse.FsmVariables.FindFsmFloat("Pos");
        if (water == null || ground == null || coffee == null || caffeine == null || boilVolume == null || capOpen == null ||
            cupCoffee == null || cupCaffeine == null || cupPos == null) return;
        panTarget = panPour.transform;
        foreach (var action in cupUse.GetState("Pour").Actions)
        {
            if (action is GetDistance distance) cupTarget = cupUse.Fsm.GetOwnerDefaultTarget(distance.gameObject)?.transform;
            if (action is SetPosition level) cupLevel = cupUse.Fsm.GetOwnerDefaultTarget(level.gameObject)?.transform;
            if (action is SetMaterialColor color) cupWaterRenderer = cupUse.Fsm.GetOwnerDefaultTarget(color.gameObject)?.GetComponent<Renderer>();
        }
        foreach (var state in data.Fsm.States)
            foreach (var action in state.Actions)
            {
                if (action is SetMaterialColor color) potWaterRenderer = data.Fsm.GetOwnerDefaultTarget(color.gameObject)?.GetComponent<Renderer>();
                if (state.Name == "Boil water" && action is ActivateGameObject activate)
                    boilObject = data.Fsm.GetOwnerDefaultTarget(activate.gameObject);
            }
        boilAudio = boilObject == null ? null : boilObject.GetComponent<AudioSource>();
        functions = cap.FsmVariables.FindFsmGameObject("Functions")?.Value;
        capMesh = cap.FsmVariables.FindFsmGameObject("Cap")?.Value;
        if (functions == null || capMesh == null || cupTarget == null || cupLevel == null) return;
        // Neither the old cup increment nor the old pan decrement can run, on
        // either peer. Everything else in those native states remains intact.
        PauseMatching(cupUse, "Pour", action => action is FloatAdd add && add.floatVariable.Name == "Coffee");
        PauseMatching(panPour, "Pour", action => action is SubtractFsmFloat sub && sub.variableName.Value == "Water");
        openEntry = HookEntry(cap, "ON", CoffeeIntentKind.SetCap, true);
        closeEntry = HookEntry(cap, "Sound", CoffeeIntentKind.SetCap, false);
        pourEntry = HookEntry(cupUse, "State 5", CoffeeIntentKind.BeginPour, false);
        endEntry = HookEntry(cupUse, "Reset pan", CoffeeIntentKind.EndPour, false);
        drinkEntry = HookEntry(cupUse, "Play anim", CoffeeIntentKind.Drink, false);
        // SendEvent may queue entry until a later PlayMaker update. Inject the
        // private receipt at actual native OnEnter, before native SetFsmFloat
        // copies the dose, not into shared cup fields while merely scheduling it.
        var receiptAction = new DrinkReceiptAction(this); receiptAction.Init(drinkEntry.Native);
        var drinkActions = new List<FsmStateAction> { receiptAction }; drinkActions.AddRange(drinkEntry.Actions);
        drinkEntry.Native.Actions = drinkActions.ToArray();
        if (!session.IsHost)
        {
            Disable(data); Disable(fire); Disable(empty);
            Disable(ChildFsm(pot.Go, "Functions/TriggerWater", "Water"));
            Disable(ChildFsm(pot.Go, "Functions/TriggerCoffee", "Coffee"));
        }
        ready = true;
        if (session.IsHost)
        {
            if (++epochCounter == 0) epochCounter++;
            canonical = ReadNative(new CoffeeState { Epoch = epochCounter, Revision = 1, PotId = pot.Id, CupId = cup.Id,
                CapOpen = capOpen.Value, PourActor = CoffeeMessages.NoActor });
            ledger = new CoffeeLedger(canonical); gotState = true;
            SendState();
        }
    }
    void Disable(PlayMakerFSM fsm)
    {
        if (fsm == null) return;
        disabledFsms.Add(new FsmFlag { Fsm = fsm, Enabled = fsm.enabled }); fsm.enabled = false;
    }
    void PauseMatching(PlayMakerFSM fsm, string stateName, Predicate<FsmStateAction> matches)
    {
        var state = fsm.GetState(stateName);
        foreach (var action in state.Actions) if (matches(action))
        {
            disabledActions.Add(new ActionFlag { Action = action, Enabled = action.Enabled, Pause = ActiveActionPause.Pause(state, action) });
            action.Enabled = false;
        }
    }
    Entry HookEntry(PlayMakerFSM fsm, string stateName, CoffeeIntentKind kind, bool capValue)
    {
        var state = fsm.GetState(stateName);
        var entry = new Entry { Fsm = fsm, State = state, Actions = state.Actions, Transitions = state.Transitions,
            Kind = kind, Cap = capValue, Event = Prefix + entries.Count };
        entry.Native = new FsmState(fsm.Fsm) { Name = entry.Event + "_NATIVE", Actions = entry.Actions, Transitions = entry.Transitions };
        foreach (var action in entry.Actions) action.Init(entry.Native);
        var gate = new EntryGate(this, entry); gate.Init(state);
        // These are short one-shot entry states, never the active continuous
        // native Pour state. Existing cached entries are removed explicitly.
        state.ActiveActions.Clear(); state.Actions = new FsmStateAction[] { gate }; state.Transitions = new FsmTransition[0];
        fsm.Fsm.States = new List<FsmState>(fsm.Fsm.States) { entry.Native }.ToArray();
        fsm.AddSharedGlobalTransition(entry.Event, entry.Native.Name);
        fsm.AddSharedGlobalTransition(entry.Event + "_CANCEL", fsm == cap ? "Wait player" : "Delay");
        if (fsm == cap) fsm.AddSharedGlobalTransition(entry.Event + "_CANCEL_OPEN", "Wait player 2");
        entries.Add(entry); return entry;
    }
    void Enter(Entry entry)
    {
        if (entry?.Fsm == null) return;
        entry.Fsm.SendEvent(entry.Event);
    }
    void CancelEntry(Entry entry)
    {
        if (entry?.Fsm == null) return;
        if (entry.Fsm.ActiveStateName == entry.State.Name)
            entry.Fsm.SendEvent(entry.Event + (entry.Fsm == cap && canonical.CapOpen ? "_CANCEL_OPEN" : "_CANCEL"));
    }
    void Request(Entry entry)
    {
        // Approved states have separate native actions; their natural terminal
        // may enter Reset pan in this same dispatch. It must still request End.
        if (!HaveState || pending.Count >= MaxPending) { CancelEntry(entry); return; }
        var intent = new CoffeeIntent { Epoch = canonical.Epoch, Sequence = ++sequence, Kind = entry.Kind, CapOpen = entry.Cap };
        if (intent.Sequence == 0) { CancelEntry(entry); return; }
        var request = new Pending { Intent = intent, Entry = entry, Sent = session.Now, Until = session.Now + 3 };
        pending[intent.Sequence] = request;
        if (session.IsHost) HandleIntent(session.LocalSlot, intent, null);
        else if (!SendIntent(intent)) { pending.Remove(intent.Sequence); CancelEntry(entry); }
    }
    bool SendIntent(CoffeeIntent intent)
    {
        if (session.HostConnection == null) return false;
        CoffeeMessages.WriteIntent(session.BeginMessage(IntentType), intent);
        return session.Send(session.HostConnection, Channel.Control);
    }
    bool Near(byte actor, Transform target, float distance)
    {
        if (target == null || actor >= session.Players.Length || session.Players[actor] == null) return false;
        Transform player;
        if (actor == session.LocalSlot) player = GameObject.Find("PLAYER")?.transform;
        else player = RemoteHand?.Invoke(session.Players[actor].Id);
        return player != null && (player.position - target.position).sqrMagnitude <= distance * distance;
    }
    bool HeldCup(byte actor) => cup?.Go != null && cup.Owner.Owner == actor && cup.Owner.Held && Near(actor, cup.Go.transform, 3);
    bool CanPour(byte actor, float tolerance) => HeldCup(actor) && panTarget != null && cupTarget != null &&
        (panTarget.position - cupTarget.position).sqrMagnitude <= tolerance * tolerance;
    bool Allowed(byte actor, CoffeeIntent intent)
    {
        if (actor >= session.Players.Length || session.Players[actor] == null) return false;
        switch (intent.Kind)
        {
            case CoffeeIntentKind.SetCap: return Near(actor, pot.Go.transform, 3);
            case CoffeeIntentKind.BeginPour: return CanPour(actor, .12f);
            case CoffeeIntentKind.EndPour: return ledger.State.PourActor == actor;
            case CoffeeIntentKind.Drink: return HeldCup(actor) && ledger.State.CupCoffee > .01f;
        }
        return false;
    }
    void HandleIntent(byte actor, CoffeeIntent intent, Connection from)
    {
        if (ledger == null) return;
        ledger.TryCommitNative(ReadNative(ledger.State));
        CoffeeDecision decision; bool duplicate;
        if (Allowed(actor, intent)) ledger.TryApply(actor, intent, out decision, out duplicate);
        else ledger.Reject(actor, intent, out decision, out duplicate);
        if (!CoffeeMessages.ValidDecision(decision)) { Rejected++; return; }
        canonical = ledger.State;
        if (!duplicate)
        {
            if (decision.Accepted)
            {
                Accepted++;
                if (intent.Kind == CoffeeIntentKind.SetCap) ApplyCap(canonical.CapOpen, true);
                if (intent.Kind == CoffeeIntentKind.BeginPour) pourUntil = session.Now + .8;
            }
            else Rejected++;
        }
        // Write the ledger edits before any later native observation, otherwise
        // a pre-transaction cup value would resurrect consumed coffee.
        WriteNative(canonical); SendState();
        CoffeeMessages.WriteDecision(session.BeginMessage(DecisionType), decision);
        if (from != null) session.Send(from, Channel.Control);
        if (actor == session.LocalSlot) ApplyDecision(decision);
    }
    void ApplyDecision(CoffeeDecision decision)
    {
        if (decision.Epoch != canonical.Epoch || decision.Actor != session.LocalSlot ||
            !pending.TryGetValue(decision.Sequence, out var request) || request.Intent.Kind != decision.Kind) return;
        pending.Remove(decision.Sequence);
        if (!decision.Accepted) { CancelEntry(request.Entry); return; }
        switch (decision.Kind)
        {
            case CoffeeIntentKind.SetCap: CancelEntry(request.Entry); break;
            case CoffeeIntentKind.BeginPour:
                nextHeartbeat = session.Now + .25;
                if (request.Entry != null) Enter(request.Entry);
                break;
            case CoffeeIntentKind.EndPour: if (request.Entry != null) Enter(request.Entry); break;
            case CoffeeIntentKind.Drink:
                drinkReceipt = decision; drinkReceiptPending = true;
                Enter(drinkEntry);
                WriteNative(canonical);
                break;
        }
    }
    void InjectDrinkReceipt()
    {
        // All original Play anim OnEnter actions execute in this same dispatch.
        // They copy the dose to the personal Drink FSM and then clear the cup.
        bool valid = HaveState && drinkReceiptPending && drinkReceipt.Epoch == canonical.Epoch &&
            drinkReceipt.Actor == session.LocalSlot && drinkReceipt.Kind == CoffeeIntentKind.Drink && drinkReceipt.Accepted;
        cupCoffee.Value = valid ? drinkReceipt.ConsumedAmount : 0;
        cupCaffeine.Value = valid ? drinkReceipt.ConsumedCaffeine : 0;
        cupPos.Value = cupCoffee.Value / 3.75f;
        drinkReceiptPending = false; drinkReceipt = default(CoffeeDecision);
        if (valid) Drinks++;
    }
    void ApplyCap(bool open, bool playNative)
    {
        bool changed = capOpen.Value != open;
        if (playNative && (changed || cap.ActiveStateName == openEntry.State.Name || cap.ActiveStateName == closeEntry.State.Name))
            Enter(open ? openEntry : closeEntry);
        capOpen.Value = open;
        if (capMesh.activeSelf == open) capMesh.SetActive(!open);
        if (functions.activeSelf != open) functions.SetActive(open);
        empty.enabled = session.IsHost && open;
    }
    public void Update()
    {
        if (session == null || session.State != SessionState.Connected) return;
        if (!ready)
        {
            if (session.Now >= nextScan) { nextScan = session.Now + .5; TryBind(); }
            return;
        }
        if (pot.Go == null || cup.Go == null) { Reset(); return; }
        if (!session.IsHost) foreach (var flag in disabledFsms) if (flag.Fsm != null) flag.Fsm.enabled = false;
        expired.Clear();
        foreach (var pair in pending)
        {
            if (session.Now >= pair.Value.Until && pair.Value.Intent.Kind != CoffeeIntentKind.Drink) { CancelEntry(pair.Value.Entry); expired.Add(pair.Key); }
            else if (!session.IsHost && session.Now - pair.Value.Sent >= .5)
            { pair.Value.Sent = session.Now; SendIntent(pair.Value.Intent); }
        }
        foreach (var id in expired) pending.Remove(id);
        if (!HaveState) return;
        // A periodic BeginPour refresh is a lease, not a second resource debit.
        if (cupUse.ActiveStateName == "Pour" && canonical.PourActor == session.LocalSlot && session.Now >= nextHeartbeat)
        {
            nextHeartbeat = session.Now + .25;
            var intent = new CoffeeIntent { Epoch = canonical.Epoch, Sequence = ++sequence, Kind = CoffeeIntentKind.BeginPour };
            if (session.IsHost) HandleIntent(session.LocalSlot, intent, null);
            else SendIntent(intent);
        }
        if (session.IsHost && ledger.State.PourActor != CoffeeMessages.NoActor &&
            (session.Now > pourUntil || !CanPour(ledger.State.PourActor, .16f)))
        { ledger.CancelPour(ledger.State.PourActor); canonical = ledger.State; WriteNative(canonical); }
    }
    public void LateUpdate()
    {
        if (!HaveState) return;
        if (session.IsHost)
        {
            ledger.TryCommitNative(ReadNative(ledger.State));
            ledger.StepPour(Time.deltaTime);
            canonical = ledger.State; WriteNative(canonical);
            if (session.Now >= nextSend && (canonical.Revision != lastSentRevision || session.Now >= nextFull)) SendState();
        }
        else { WriteNative(canonical); ApplyVisuals(canonical); }
    }
    static float Bounded(float value, float maximum) => float.IsNaN(value) || float.IsInfinity(value) ? 0 : Mathf.Clamp(value, 0, maximum);
    CoffeeState ReadNative(CoffeeState value)
    {
        value.Water = Bounded(water.Value, 2); value.Ground = Bounded(ground.Value, 26);
        value.Coffee = Bounded(coffee.Value, 2); value.Caffeine = Bounded(caffeine.Value, 1.5f);
        value.CupCoffee = Bounded(cupCoffee.Value, .3f); value.CupCaffeine = Bounded(cupCaffeine.Value, 1.5f);
        value.BoilVolume = Bounded(boilVolume.Value, .6f);
        value.DataPhase = data.ActiveStateName == "Cooking" ? (byte)1 : data.ActiveStateName == "Boil water" ? (byte)2 :
            data.ActiveStateName == "Stop boiling" ? (byte)3 : data.ActiveStateName == "State 2" ? (byte)4 : (byte)0;
        return value;
    }
    void WriteNative(CoffeeState value)
    {
        water.Value = value.Water; ground.Value = value.Ground; coffee.Value = value.Coffee; caffeine.Value = value.Caffeine;
        boilVolume.Value = value.BoilVolume; cupCoffee.Value = value.CupCoffee; cupCaffeine.Value = value.CupCaffeine;
        cupPos.Value = value.CupCoffee / 3.75f; capOpen.Value = value.CapOpen;
        var targetWater = panPour.FsmVariables.FindFsmFloat("CoffeeInPan");
        if (targetWater != null) targetWater.Value = value.Water;
        ApplyCap(value.CapOpen, false);
        if (value.PourActor == CoffeeMessages.NoActor && panPour.ActiveStateName != "State 1") panPour.SendEvent("POUROFF");
    }
    void ApplyVisuals(CoffeeState value)
    {
        if (cupLevel != null)
        {
            var position = cupLevel.localPosition; position.z = value.CupCoffee / 3.75f; cupLevel.localPosition = position;
        }
        if (potWaterRenderer != null) potWaterRenderer.material.color = new Color(.463f, .105f, 0, value.Caffeine);
        if (cupWaterRenderer != null) cupWaterRenderer.material.color = new Color(.463f, .105f, 0, value.CupCaffeine);
        bool boiling = value.DataPhase == 2 || value.DataPhase == 3 && value.BoilVolume > 0;
        if (boilObject != null && boilObject.activeSelf != boiling) boilObject.SetActive(boiling);
        if (boilAudio != null) boilAudio.volume = value.BoilVolume;
    }
    void SendState()
    {
        if (!Active || !session.IsHost || ledger == null) return;
        canonical = ledger.State;
        CoffeeMessages.WriteState(session.BeginMessage(StateType), canonical); session.Broadcast(Channel.Control);
        lastSentRevision = canonical.Revision; nextSend = session.Now + .1; nextFull = session.Now + 1;
    }
    void OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if (type != StateType && type != IntentType && type != DecisionType || !Active) return;
        if (type == StateType)
        {
            if (session.IsHost || from != session.HostConnection || !CoffeeMessages.TryReadState(reader, pot.Id, cup.Id, out var incoming))
            { Rejected++; return; }
            if (gotState && (incoming.Epoch != canonical.Epoch || incoming.Revision < canonical.Revision)) { Rejected++; return; }
            bool capChanged = !gotState || incoming.CapOpen != canonical.CapOpen;
            canonical = incoming; gotState = true; StatesReceived++;
            if (capChanged) ApplyCap(canonical.CapOpen, true);
            WriteNative(canonical); ApplyVisuals(canonical);
            return;
        }
        if (type == IntentType)
        {
            if (!session.IsHost || from == null || !from.Established || !CoffeeMessages.TryReadIntent(reader, out var intent))
            { Rejected++; return; }
            HandleIntent(from.Slot, intent, from); return;
        }
        if (session.IsHost || from != session.HostConnection || !CoffeeMessages.TryReadDecision(reader, out var decision) ||
            !gotState || decision.Epoch != canonical.Epoch || decision.Actor != session.LocalSlot)
        { Rejected++; return; }
        ApplyDecision(decision);
    }
    void OnPlayerLeft(PlayerInfo player)
    {
        if (Active && session.IsHost && ledger != null && ledger.CancelPour(player.Slot))
        { canonical = ledger.State; WriteNative(canonical); SendState(); }
    }
    public void Dump(TextWriter writer)
    {
        writer.WriteLine("ready\tepoch\trevision\tpot\tcup\twater\tground\tcoffee\tcaffeine\tcupCoffee\tcupCaffeine\tcapOpen\tphase\tboilVolume\tpourActor\tpotData\tcupUse\tcapUse\tpending\taccepted\trejected\tdrinks\tdrinkReceiptPending");
        writer.WriteLine(ready + "\t" + canonical.Epoch + "\t" + canonical.Revision + "\t" + pot?.Id + "\t" + cup?.Id + "\t" +
            canonical.Water + "\t" + canonical.Ground + "\t" + canonical.Coffee + "\t" + canonical.Caffeine + "\t" +
            canonical.CupCoffee + "\t" + canonical.CupCaffeine + "\t" + canonical.CapOpen + "\t" + canonical.DataPhase + "\t" +
            canonical.BoilVolume + "\t" + canonical.PourActor + "\t" + data?.ActiveStateName + "\t" + cupUse?.ActiveStateName + "\t" +
            cap?.ActiveStateName + "\t" + pending.Count + "\t" + Accepted + "\t" + Rejected + "\t" + Drinks + "\t" + drinkReceiptPending);
    }
}
