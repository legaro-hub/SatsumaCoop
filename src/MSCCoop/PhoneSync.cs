using System;
using System.Collections.Generic;
using System.IO;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;
using Random = UnityEngine.Random;

namespace MSCCoop;

// One host-owned call transaction. A guest's handset requests an answer; only the
// host acknowledges it and runs world/quest effects. Only the accepting player
// enables native caller audio/subtitles; ringing stays a shared world sound.
sealed class PhoneSync
{
    const string LogicPath = "YARD/Building/LIVINGROOM/Telephone/Logic";
    const int MaxTopicChars = 32;
    static readonly string[] Topics = { "ORDER", "FUEL", "DRUNK", "SHIT1", "SHIT2", "SHIT3", "SHIT4", "SHIT5", "WOOD1", "REPAIR", "FLEETARISHIT", "FLEETARIRALLY", "FERNDALE", "DRUNKANGRY", "MOVING", "MUMMO1", "MUMMO2", "MUMMO3", "SUSKI1", "SUSKI2", "UNCLE", "TOHVAKKA1", "TOHVAKKA2", "JOKE1", "JOKE2", "JOKE3" };
    static readonly string[] SeededStates = { "State 3", "Order", "Stolen fuel", "Ferndale", "Random" };
    sealed class ActionFlag { public FsmStateAction Action; public bool Enabled; }
    readonly List<ActionFlag> changedActions = new();
    readonly List<ActionFlag> personalActions = new();
    readonly HashSet<PlayMakerFSM> hookedHandles = new();
    readonly HashSet<PlayMakerFSM> hookedSchedulers = new();
    sealed class RandomReplacement { public FsmState State; public int Index; public FsmStateAction Original, Replacement; }
    readonly List<RandomReplacement> randomActions = new();
    sealed class ScopedRandomAction(PhoneSync phone, FsmStateAction inner) : FsmStateAction
    {
        public override void Init(FsmState state) { base.Init(state); inner.Init(state); }
        public override void OnEnter()
        {
            var saved = Random.seed;
            try
            {
                if (phone.Active && phone.live) Random.seed = phone.seed;
                inner.Finished = false;
                inner.OnEnter();
            }
            finally { Random.seed = saved; }
            Finish();
        }
    }
    Session session;
    PlayMakerFSM scheduler, jokes, call;
    GameObject callObject;
    FsmString topic, subtitle;
    FsmBool answer, thunder;
    bool schedulerEnabled, jokesEnabled, disabledScheduler;
    bool ready, applying, live, accepted;
    uint callId;
    int seed;
    ulong answerActor;
    public int RingsSent { get; private set; }
    public int RingsReceived { get; private set; }
    public int AnswersAccepted { get; private set; }
    public int HangupsAccepted { get; private set; }
    public int Rejected { get; private set; }
    public int SuppressedEffects => changedActions.Count;
    public uint CurrentCallId => callId;
    public ulong AnswerActor => answerActor;
    public bool LocalConversation => Active && IsLocalAnswer;
    bool IsLocalAnswer => accepted && answerActor != 0 && answerActor == LocalId;
    public string CurrentTopic => topic == null ? "" : topic.Value;
    bool Active => ready && session != null && session.State == SessionState.Connected;
    ulong LocalId => session?.Players[session.LocalSlot]?.Id ?? 0;

    public void Attach(Session newSession)
    {
        Detach();
        session = newSession;
        if (session != null) session.MessageReceived += OnMessage;
    }
    public void Detach()
    {
        if (session != null) session.MessageReceived -= OnMessage;
        ReleaseScene();
        session = null;
        callId = 0;
    }
    public void OnLevelLoaded() => ReleaseScene();
    void ReleaseScene()
    {
        ready = false;
        if (live) ApplyHangUp();
        foreach (var flag in changedActions) flag.Action.Enabled = flag.Enabled;
        changedActions.Clear();
        foreach (var flag in personalActions) flag.Action.Enabled = flag.Enabled;
        personalActions.Clear();
        if (disabledScheduler)
        {
            if (scheduler != null) scheduler.enabled = schedulerEnabled;
            if (jokes != null) jokes.enabled = jokesEnabled;
        }
        disabledScheduler = false;
        foreach (var item in randomActions)
        {
            var actions = item.State.Actions;
            if (item.Index < actions.Length && actions[item.Index] == item.Replacement) actions[item.Index] = item.Original;
            item.State.Actions = actions;
        }
        randomActions.Clear();
        scheduler = jokes = call = null;
        callObject = null;
        topic = subtitle = null;
        answer = thunder = null;
        live = accepted = applying = false;
        answerActor = 0;
    }
    public void OnGameReady()
    {
        if (session == null) return;
        ReleaseScene();
        var logic = GameObject.Find(LogicPath);
        var ring = logic == null ? null : logic.transform.Find("Ring");
        var useHandle = logic == null ? null : logic.transform.Find("UseHandle");
        var phoneLogic = logic == null ? null : logic.transform.Find("PhoneLogic");
        if (ring == null || useHandle == null || phoneLogic == null)
        {
            ModConsole.Error("Кооператив: не найден домашний телефон. Звонки не синхронизируются.");
            return;
        }
        callObject = ring.gameObject;
        call = callObject.GetPlayMaker("Ring");
        scheduler = phoneLogic.gameObject.GetPlayMaker("Ring");
        jokes = phoneLogic.gameObject.GetPlayMaker("Jokes");
        var handle = useHandle.gameObject.GetPlayMaker("Use");
        if (call == null || scheduler == null || handle == null) return;
        topic = call.FsmVariables.FindFsmString("Topic");
        answer = call.FsmVariables.FindFsmBool("Answer");
        thunder = call.FsmVariables.FindFsmBool("Thunder");
        subtitle = PlayMakerGlobals.Instance.Variables.FindFsmString("GUIsubtitle");
        if (topic == null || answer == null) return;
        foreach (var stateName in SeededStates)
        {
            var state = call.GetState(stateName);
            if (state == null) continue;
            var actions = state.Actions;
            for (var i = 0; i < actions.Length; i++)
            {
                var original = actions[i];
                var name = original.GetType().Name;
                if (name != "RandomInt" && name != "SendRandomEvent") continue;
                var replacement = new ScopedRandomAction(this, original) { Enabled = original.Enabled };
                replacement.Init(state);
                randomActions.Add(new RandomReplacement { State = state, Index = i, Original = original, Replacement = replacement });
                actions[i] = replacement;
            }
            state.Actions = actions;
        }
        if (hookedHandles.Add(handle))
        {
            handle.FsmInject("Pick phone", OnLocalPickUp, index: 0);
            handle.FsmInject("Close phone", OnLocalHangUp, index: 0);
        }
        if (hookedSchedulers.Add(scheduler)) scheduler.FsmInject("Ring", OnHostRing, index: 0);
        // These are the native world mutations of Ring, not presentation actions.
        // Removing a disabled action preserves PlayMaker's normal FINISHED flow.
        foreach (var state in call.FsmStates)
        {
            foreach (var action in state.Actions)
            {
                var name = action.GetType().Name;
                var personal = state.Name == "Lightning" || state.Name == "Random" || state.Name == "State 14" || state.Name == "Sleep" || state.Name == "State 1";
                if ((personal && name != "SetFsmInt") || IsConversationAction(action))
                    personalActions.Add(new ActionFlag { Action = action, Enabled = action.Enabled });
                if (!session.IsHost && (name.StartsWith("SetFsm", StringComparison.Ordinal) || name.StartsWith("AddToFsm", StringComparison.Ordinal) ||
                    (name == "ActivateGameObject" && !personal && state.Name != "Disable phone") ||
                    ((name == "SendEvent" || name == "SendEventByName") && state.Name != "State 2" && !personal)))
                    Suppress(action);
            }
        }
        if (!session.IsHost)
        {
            // Native Pick phone may not set Answer ahead of the host acknowledgement.
            foreach (var action in handle.GetState("Pick phone").Actions)
                if (action.GetType().Name == "SetFsmBool") Suppress(action);
            schedulerEnabled = scheduler.enabled;
            jokesEnabled = jokes != null && jokes.enabled;
            disabledScheduler = true;
            scheduler.enabled = false;
            if (jokes != null) jokes.enabled = false;
        }
        ready = true;
    }
    // Exact Ring presentation channels from the native profile. HouseFoley/phone_ring
    // is deliberately absent; quest actions and their waits are not changed.
    internal static bool IsConversationAction(FsmStateAction action)
    {
        if (action == null) return false;
        var type = action.GetType();
        if (type.Name == "MasterAudioPlaySound" || type.Name == "MasterAudioStopAllOfSound")
        {
            var field = type.GetField("soundGroupName");
            var group = field == null ? null : field.GetValue(action) as FsmString;
            return group != null && (group.Value == "Callers" || group.Value == "Teimo");
        }
        if (type.Name == "SetStringValue")
        {
            var field = type.GetField("stringVariable");
            var variable = field == null ? null : field.GetValue(action) as FsmString;
            return variable != null && variable.Name == "GUIsubtitle";
        }
        return false;
    }
    void Suppress(FsmStateAction action)
    {
        changedActions.Add(new ActionFlag { Action = action, Enabled = action.Enabled });
        action.Enabled = false;
    }
    public void Update()
    {
        if (Active && session.IsHost && live && (callObject == null || !callObject.activeSelf || (accepted && !KnownPlayer(answerActor))))
            AcceptHangUp();
    }
    void OnHostRing()
    {
        if (!Active || !session.IsHost || callObject.activeSelf || !ValidTopic(topic.Value)) return;
        BeginHostCall(topic.Value);
    }
    static bool ValidTopic(string value) => value != null && Array.IndexOf(Topics, value) >= 0;
    void BeginHostCall(string newTopic)
    {
        callId++;
        if (callId == 0) callId++;
        seed = Random.Range(int.MinValue, int.MaxValue);
        topic.Value = newTopic;
        answer.Value = false;
        live = true;
        accepted = false;
        answerActor = 0;
        ResetPersonalActions(0);
        var w = session.BeginMessage(MessageType.PhoneRing);
        w.WriteUInt(callId);
        w.WriteString(newTopic, MaxTopicChars);
        w.WriteUInt((uint)seed);
        w.WriteBool(thunder != null && thunder.Value);
        session.Broadcast(Channel.Control);
        RingsSent++;
    }
    public bool TryDebugCall(string newTopic)
    {
        if (!Active || !session.IsHost || live || callObject.activeSelf || !ValidTopic(newTopic)) return false;
        BeginHostCall(newTopic);
        callObject.SetActive(true);
        return true;
    }
    void OnLocalPickUp()
    {
        if (!Active || applying || !live || accepted) return;
        if (session.IsHost) AcceptAnswer(LocalId);
        else SendIntent(MessageType.PhoneAnswer);
    }
    void OnLocalHangUp()
    {
        if (!Active || applying || !live || (accepted && !IsLocalAnswer)) return;
        if (session.IsHost) AcceptHangUp();
        else SendIntent(MessageType.PhoneHangup);
    }
    void SendIntent(MessageType type)
    {
        var w = session.BeginMessage(type);
        w.WriteUInt(callId);
        w.WriteByte(0);
        session.Send(session.HostConnection, Channel.Control);
    }
    void AcceptAnswer(ulong actor)
    {
        if (!live || accepted || actor == 0 || !KnownPlayer(actor)) return;
        accepted = true;
        answerActor = actor;
        var w = session.BeginMessage(MessageType.PhoneAnswer);
        w.WriteUInt(callId);
        w.WriteByte(1);
        w.WriteULong(actor);
        session.Broadcast(Channel.Control);
        ApplyAnswer();
        AnswersAccepted++;
    }
    void AcceptHangUp()
    {
        if (!live) return;
        var w = session.BeginMessage(MessageType.PhoneHangup);
        w.WriteUInt(callId);
        w.WriteByte(1);
        session.Broadcast(Channel.Control);
        ApplyHangUp();
        HangupsAccepted++;
    }
    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (type != MessageType.PhoneRing && type != MessageType.PhoneAnswer && type != MessageType.PhoneHangup) return;
        if (!Active) return;
        var incomingId = r.ReadUInt();
        if (type == MessageType.PhoneRing)
        {
            var newTopic = r.ReadString(MaxTopicChars);
            var newSeed = (int)r.ReadUInt();
            var newThunder = r.ReadBool();
            if (r.Overflow || r.RemainingBits > 7 || incomingId == 0 || !ValidTopic(newTopic) || session.IsHost || from != session.HostConnection || unchecked((int)(incomingId - callId)) <= 0) { Rejected++; return; }
            ApplyHangUp();
            callId = incomingId;
            seed = newSeed;
            topic.Value = newTopic;
            if (thunder != null) thunder.Value = newThunder;
            answer.Value = false;
            live = true;
            accepted = false;
            answerActor = 0;
            ResetPersonalActions(0);
            callObject.SetActive(true);
            RingsReceived++;
            return;
        }
        var mode = r.ReadByte();
        ulong actor = 0;
        if (type == MessageType.PhoneAnswer && mode == 1) actor = r.ReadULong();
        if (r.Overflow || r.RemainingBits > 7 || incomingId == 0 || incomingId != callId || mode > 1 || !live) { Rejected++; return; }
        if (session.IsHost)
        {
            if (mode != 0 || from == null || !from.Established) { Rejected++; return; }
            if (type == MessageType.PhoneAnswer) AcceptAnswer(from.Id);
            else
            {
                if (accepted && answerActor != from.Id) { Rejected++; return; }
                AcceptHangUp();
            }
        }
        else
        {
            if (mode != 1 || from != session.HostConnection) { Rejected++; return; }
            if (type == MessageType.PhoneAnswer)
            {
                if (accepted || !KnownPlayer(actor)) { Rejected++; return; }
                accepted = true;
                answerActor = actor;
                ApplyAnswer();
                AnswersAccepted++;
            }
            else { ApplyHangUp(); HangupsAccepted++; }
        }
    }
    bool KnownPlayer(ulong id)
    {
        foreach (var p in session.Players) if (p != null && p.Id == id) return true;
        return false;
    }
    void ResetPersonalActions(ulong actor)
    {
        foreach (var flag in personalActions)
            flag.Action.Enabled = flag.Enabled && actor != 0 && actor == LocalId;
    }
    void ApplyAnswer()
    {
        applying = true;
        try
        {
            ResetPersonalActions(answerActor);
            // Thunder/ending consequences affect only the actual handset holder.
            // Quest SetFsmInt in the ending remains host-only independently of its actor.
            answer.Value = true;
        }
        finally { applying = false; }
    }
    void ApplyHangUp()
    {
        bool localPresentation = IsLocalAnswer;
        applying = true;
        try
        {
            live = accepted = false;
            answerActor = 0;
            if (answer != null) answer.Value = false;
            if (callObject != null && callObject.activeSelf) callObject.SetActive(false);
            if (localPresentation)
            {
                if (subtitle != null) subtitle.Value = "";
                MasterAudio.StopAllOfSound("Callers");
                MasterAudio.StopAllOfSound("Teimo");
            }
            ResetPersonalActions(0);
        }
        finally { applying = false; }
    }
    public void Dump(TextWriter w) => w.WriteLine("PHONE\tready=" + ready + "\tlive=" + live + "\tcall=" + callId + "\ttopic=" + CurrentTopic + "\tstate=" + (call == null ? "" : call.ActiveStateName) + "\taccepted=" + accepted + "\tactor=" + answerActor + "\tlocalConversation=" + LocalConversation + "\tpersonalActions=" + personalActions.Count + "\tringSent=" + RingsSent + "\tringReceived=" + RingsReceived + "\tanswer=" + AnswersAccepted + "\thangup=" + HangupsAccepted + "\trejected=" + Rejected + "\tsuppressed=" + SuppressedEffects);
}
