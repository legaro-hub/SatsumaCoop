using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// Starts every player into the host's save. The host's Continue click is mirrored to clients,
// and clients read and write saves in a scratch folder so their own save is never touched. A new
// game on the host is mirrored the same way once the game has written its fresh save: clients skip
// the intro and load that save. The host's save is backed up first.
sealed class GameFlow(string clientSaveDir, string backupDir, string hostSaveRoot = null)
{
    string SaveRoot => string.IsNullOrEmpty(hostSaveRoot) ? Application.persistentDataPath : hostSaveRoot;
    string HostDefaultPath => string.IsNullOrEmpty(hostSaveRoot) ? "" : hostSaveRoot;

    const string MenuScene = "MainMenu";
    const string GameScene = "GAME";
    const string ContinueState = "Reset globals 2";
    const string ContinueEvent = "MSCCOOP_CONTINUE";
    const string OwnOptionsFile = "options.txt";
    const string NewGameState = "State 1";
    const string BeginButton = "Licence/Buttons/ButtonBegin";
    const int BackupsKept = 10;
    const string ReopenSaveEvent = "SATCOOP_REOPEN_CHECKPOINT";
    static int hostReopenPending;
    readonly ReopenCheckpoint reopen = new ReopenCheckpoint();
    public static bool HostReopenPending => System.Threading.Interlocked.CompareExchange(ref hostReopenPending, 0, 0) != 0;
    public static bool TakeReopenRequest() => System.Threading.Interlocked.Exchange(ref hostReopenPending, 0) != 0;
    public string ReopenStatus => reopen.Active ? "Сохраняем текущий мир. После подтверждения мод заново создаст лобби в главном меню; дождитесь напарников." :
        reopen.State == ReopenCheckpoint.Phase.Committed ? "Мир сохранён. Мод заново создаёт лобби в главном меню; номер Steam-лобби может измениться." :
        reopen.State == ReopenCheckpoint.Phase.Failed ? reopen.Error :
        NativeSaveError ?? "Для повторного входа хосту надо сохранить мир и открыть вход заново. Это общая перезагрузка, а не вход в работающий мир.";
    public bool CanReopen => session != null && session.IsHost && session.State == SessionState.Connected &&
        InGame && !Application.isLoadingLevel && !nativeSavePending && !reopen.Active && !HostReopenPending && FindReopenGate() != null;

    SaveGate FindReopenGate()
    {
        foreach (var gate in saveGates)
            if (gate.Fsm != null && gate.Fsm.enabled && gate.Fsm.gameObject.activeInHierarchy && gate.Fsm.Fsm.Started &&
                gate.Fsm.ActiveStateName != "Mute audio" && gate.Fsm.ActiveStateName != gate.State.Name &&
                gate.Fsm.ActiveStateName != gate.Native.Name && gate.Fsm.ActiveStateName != "Load menu") return gate;
        return null;
    }

    public bool RequestReopen()
    {
        if (!CanReopen)
        {
            NativeSaveError = "Повторный вход пока закрыт. Хосту надо вернуться к штатному месту сохранения и сохранить мир.";
            return false;
        }
        var gate = FindReopenGate();
        if (gate == null || !reopen.Begin(WorldKey, Time.realtimeSinceStartup)) return false;
        if (!Backup(prune: false)) { FailReopen("Не удалось создать резервную копию. Вход не открыт."); return false; }
        config.AcceptingJoins = false;
        NativeSaveError = null;
        // Enter the exact existing native pipeline, including assembly/purchase save gates.
        // Never send an old save to a newly joined peer while the host world keeps running.
        try
        {
            bool installed = false;
            foreach (var transition in gate.Fsm.Fsm.GlobalTransitions)
                if (transition.EventName == ReopenSaveEvent) { installed = true; break; }
            if (!installed) gate.Fsm.AddSharedGlobalTransition(ReopenSaveEvent, "Mute audio");
            gate.Fsm.SendEvent(ReopenSaveEvent);
            return true;
        }
        catch (Exception e) { FailReopen("Не удалось начать штатное сохранение: " + e.Message); return false; }
    }

    void FailReopen(string reason)
    {
        if (!reopen.Active) return;
        reopen.Cancel(reason); System.Threading.Interlocked.Exchange(ref hostReopenPending, 0);
        NativeSaveError = reason;
    }

    readonly CampaignIdentity campaign = new();
    readonly CampaignDayCounter campaignDays = new();
    int savingCampaignDays=-1,savingCampaignWeekday;
    bool campaignDaysReady;
    public string CampaignName => campaign.Name(SaveRoot);
    public int CampaignDays => campaign.Days(SaveRoot);
    public bool? CampaignStartsFresh{get{byte mode=campaign.StartMode(SaveRoot);return mode==CampaignNameMessages.StartUnknown?(bool?)null:mode==CampaignNameMessages.StartFresh;}}
    public bool TrySetCampaignStartsFresh(bool value) => InMenu && !Application.isLoadingLevel && !startingFromHost && !returnToMenu && !nativeSavePending && !reopen.Active &&
        (session == null || session.IsHost) && campaign.TrySetStartMode(value);
    public bool TrySetCampaignName(string value) => InMenu && !Application.isLoadingLevel && !startingFromHost && !returnToMenu && !nativeSavePending && !reopen.Active &&
        (session == null || session.IsHost) && campaign.TrySetDraft(value);

    readonly SaveReceiver receiver = new();
    Session session;
    SessionConfig config;
    PlayMakerFSM continueFsm;
    PlayMakerFSM beginFsm;
    PlayMakerFSM newGameFsm;
    readonly NativeIntroSkip introSkip = new NativeIntroSkip();
    PlayMakerFSM continueCandidate, newGameCandidate, beginCandidate;
    bool beginWarning;
    bool pendingClientContinue;
    double pendingClientContinueUntil;
    Collider continueButton;
    Collider newGameButton;
    Collider beginButton;
    readonly List<MenuStartGate> menuStartGates = new();
    public Func<bool> HostTransportReady { get; set; }
    public bool HostTransportIsReady => HostTransportReady == null || HostTransportReady();
    public bool CanStartCoop => InMenu && !Application.isLoadingLevel && session != null && session.IsHost && session.State == SessionState.Connected && HostTransportIsReady;
    bool saveReady;
    bool startingFromHost;
    bool saveSent;
    bool returnToMenu;
    bool nativeSavePending;
    readonly List<PlayMakerFSM> saveButtons = new();
    readonly HashSet<PlayMakerFSM> saveHooks = new();
    readonly List<SaveGate> saveGates = new();
    public Func<bool> NativeSaveReady { get; set; }
    public Action<string> SaveFailed { get; set; }
    public int NativeSaveGateCount => saveGates.Count;
    public string NativeSaveError { get; private set; }
    sealed class SaveGate
    {
        public PlayMakerFSM Fsm;
        public FsmState State, Native, Mute;
        public FsmStateAction[] Actions, MuteActions;
        public FsmTransition[] Transitions;
        public NativeSaveReadiness Readiness;
        public string Approve, Cancel;
        public Rigidbody Body;
        public bool Kinematic, MixerMuted, Captured;
    }
    sealed class SaveGateAction(GameFlow owner, SaveGate gate) : FsmStateAction
    {
        public override void OnEnter() { gate.Readiness = new NativeSaveReadiness(Time.realtimeSinceStartup, 8); owner.PollSave(gate); }
        public override void OnUpdate() => owner.PollSave(gate);
    }
    public string WorldKey { get; private set; }
    const string MopedTransferFile = "satcoop-mopeds.txt";
    byte[] transferredMopedData;
    object worldTransferBinding;
    public Func<string, byte[]> ReadMopedTransfer { get; set; }
    public byte[] TransferredMopedData => transferredMopedData == null ? null : (byte[])transferredMopedData.Clone();
    public event Action<string> WorldStarting;
    public event Action BeforeHostSave;
    public event Action<string> HostSaveCompleted;
    public bool AllPlayersReady
    {
        get
        {
            if (session == null || session.State != SessionState.Connected || !InGame) return false;
            foreach (var connection in session.Connections) if (connection.Established && connection.Loading) return false;
            return true;
        }
    }

    // Set by -coop-autostart for testing on one machine: the host continues once a client is connected.
    public bool AutoStart;

    static bool InMenu => Application.loadedLevelName == MenuScene;
    static bool InGame => Application.loadedLevelName == GameScene;

    public bool CanJoin()
    {
        if (ReopenCheckpoint.JoinMenuReady(InMenu, Application.isLoadingLevel, startingFromHost, returnToMenu))
            return true;
        ModConsole.Error("Кооператив: дождитесь главного меню после выхода. Если мир уже запущен, хосту надо сохранить его и открыть вход заново.");
        return false;
    }

    public void Attach(Session newSession, SessionConfig newConfig)
    {
        worldTransferBinding = new object(); transferredMopedData = null;
        if (session != null) session.MessageReceived -= OnMessage;
        session = newSession;
        campaignDaysReady = false;
        campaign.Attach(newSession,SaveRoot);
        config = newConfig;
        config.AcceptingJoins = !InGame;
        receiver.Reset(); pendingClientContinue = false; transferredMopedData = null;
        saveReady = false; saveSent = false;
        startingFromHost = false;
        session.MessageReceived += OnMessage;
    }

    public void Detach()
    {
        worldTransferBinding = new object(); transferredMopedData = null;
        RestoreSaveHooks();
        CancelMenuStarts();
        introSkip.Restore(); beginFsm = null; pendingClientContinue = false;
        FailReopen("Сессия завершилась до подтверждения сохранения. Повторный вход не открыт.");
        var wasClient = session != null && !session.IsHost;
        if (session != null) session.MessageReceived -= OnMessage;
        session = null;
        campaignDaysReady=false;campaignDays.Detach();campaign.Detach();
        SetMenuButtons(true);
        if (!wasClient)
            return;

        // A session can drop while the host's save is loading; clearing the redirect then would let the
        // client continue into its own save, so it is only cleared once the client is back in the menu.
        if (InMenu && !startingFromHost)
            ES2GlobalSettings.defaultPCDataPath = HostDefaultPath;
        else
            returnToMenu = true;
    }

    public void OnLevelLoaded()
    {
        campaignDaysReady = false;
        menuStartGates.RemoveAll(gate => gate.Fsm == null);
        if (session != null) session.HostSaveNoticesEnabled = false;
        introSkip.Restore(); beginFsm = null;
        if (InMenu)
        {
            CompleteNativeSave();
            campaignDays.Detach();campaign.InvalidateLocal();campaign.ResetStartMode();campaign.EnterMenu();
            RestoreSaveHooks(); saveButtons.Clear(); saveHooks.RemoveWhere(fsm => fsm == null);
            if (session == null || session.IsHost)
                ES2GlobalSettings.defaultPCDataPath = HostDefaultPath;
            returnToMenu = false;
            continueFsm = newGameFsm = beginFsm = null;
            continueCandidate = newGameCandidate = beginCandidate = null;
            introSkip.Restore(); beginWarning = false;
            HookMenu();
        }
        if (config != null)
            config.AcceptingJoins = InMenu && session != null && session.IsHost;

        if (InGame && session != null && !session.IsHost && !startingFromHost)
        {
            ModConsole.Error("Кооператив: мир загружен без хоста. Выходим из сессии.");
            session.Leave();
        }
        startingFromHost = false;
    }

    public void OnGameReady()
    {
        if (session == null)
            return;
        session.HostSaveNoticesEnabled = true;
        if (!session.IsHost)
            DisableSaving();
        else
        {
            saveButtons.Clear();
            foreach (PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
                if (fsm != null && fsm.gameObject.name == "SAVEGAME" && fsm.FsmName == "Button" && fsm.gameObject.hideFlags == HideFlags.None) saveButtons.Add(fsm);
            HookSaving();
            try
            {
                var globals=PlayMakerGlobals.Instance;
                var nativeDay=globals==null?null:globals.Variables.FindFsmInt("GlobalDay");
                campaign.CompleteFreshDays(SaveRoot,WorldKey,nativeDay==null?0:nativeDay.Value,()=>
                {if(!Backup(prune:false))throw new IOException("Резервная копия перед нулевым днём новой кампании не создана.");});
            }
            catch(Exception e){ModConsole.Warning("Кооператив: начало счётчика дней не подтверждено. "+e.Message);}
            campaignDays.Bind(true,campaign.Days(SaveRoot));
            campaignDaysReady = true;
            campaign.ObserveDays(WorldKey,campaignDays.Value);
        }
        session.BeginMessage(MessageType.Ready);
        session.Broadcast(Channel.Control);
    }

    // Saving quits to the menu. On a client it would write the scratch copy of the host's save and
    // drop out of the session, so only the host can save.
    static void DisableSaving()
    {
        foreach (PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
        {
            if (fsm.gameObject.name == "SAVEGAME" && fsm.FsmName == "Button" && fsm.gameObject.hideFlags == HideFlags.None)
                fsm.enabled = false;
        }
    }

    public void Update()
    {
        if(InGame&&campaignDaysReady&&session!=null&&session.IsHost){campaignDays.Check();campaign.ObserveDays(WorldKey,campaignDays.Value);}
        campaign.Update(SaveRoot);
        if (reopen.Expired(Time.realtimeSinceStartup))
            FailReopen("Сохранение не подтвердилось вовремя. Повторный вход не открыт; проверьте штатное сохранение хоста.");
        if (InGame && session != null && session.IsHost) HookSaving();
        if (InMenu)
        {
            TryHookMenu();
            if (pendingClientContinue && session != null && !session.IsHost)
            {
                if (continueFsm != null)
                {
                    pendingClientContinue = false; continueFsm.SendEvent(ContinueEvent);
                }
                else if (Time.realtimeSinceStartup > pendingClientContinueUntil)
                {
                    pendingClientContinue = false; Fail("Штатный переход Continue не инициализировался после получения мира.");
                }
            }
            SetMenuButtons(session == null || session.IsHost && HostTransportIsReady);
            if (AutoStart && continueFsm != null && CanStartCoop && HasClient())
            {
                AutoStart = false;
                continueFsm.SendEvent(ContinueEvent);
            }
        }

        if (returnToMenu && InGame && !Application.isLoadingLevel)
        {
            returnToMenu = false;
            ModConsole.Print("Кооператив: возвращаемся в главное меню.");
            Application.LoadLevel(MenuScene);
        }
    }

    public bool HasHostSave => File.Exists(Path.Combine(SaveRoot, "defaultES2File.txt"));
    public string DebugStatus => "menu="+InMenu+" game="+InGame+" saveReady="+saveReady+" saveSent="+saveSent+
        " startingFromHost="+startingFromHost+" pendingClientContinue="+pendingClientContinue+
        " continue="+DescribeMenuFsm(continueCandidate)+" newGame="+DescribeMenuFsm(newGameCandidate)+
        " begin="+DescribeMenuFsm(beginCandidate)+" introGuard="+introSkip.Bound+" campaign="+campaign.DebugStatus+" dayObserverReady="+campaignDaysReady+" dayObserver="+campaignDays.DebugStatus+
        " saveTransition="+(session==null?"none":session.NativeSavePhase.ToString());
    static string DescribeMenuFsm(PlayMakerFSM fsm) => fsm == null ? "missing" :
        fsm.ActiveStateName+"/started="+fsm.Fsm.Started+"/enabled="+fsm.enabled+"/active="+fsm.gameObject.activeInHierarchy;

    public bool StartCoop(bool fresh)
    {
        if (!CanStartCoop) return false;
        if (fresh || !HasHostSave)
        {
            if (newGameFsm == null) return false;
            newGameFsm.SendEvent("SATCOOP_NEW_GAME");
        }
        else
        {
            if (continueFsm == null) return false;
            continueFsm.SendEvent(ContinueEvent);
        }
        return true;
    }

    void HookMenu()
    {
        // Continue is intentionally inactive when there is no native save. It
        // cannot be the discovery gate for the independent New Game pipeline.
        foreach (PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
        {
            if (fsm == null || fsm.FsmName != "SetSize") continue;
            string path = MenuPath(fsm.transform);
            if (path == "Interface/Buttons/ButtonContinue") { continueCandidate = fsm; continueButton = fsm.GetComponent<Collider>(); }
            else if (path == "Interface/Buttons/ButtonNewgame") { newGameCandidate = fsm; newGameButton = fsm.GetComponent<Collider>(); }
            else if (path == BeginButton) { beginCandidate = fsm; beginButton = fsm.GetComponent<Collider>(); }
        }
        TryHookMenu();
    }
    static string MenuPath(Transform t)
    {
        string path = t.name; for (t = t.parent; t != null; t = t.parent) path = t.name + "/" + path; return path;
    }
    void TryHookMenu()
    {
        if (continueFsm == null && continueCandidate != null && continueCandidate.Fsm.Started)
        {
            var state = continueCandidate.GetState(ContinueState);
            if (InstallMenuStartGate(continueCandidate, state, "CONTINUE", "Reset globals", true, () =>
                { BackUpSave(); OnContinue(); return session == null || !session.IsHost || saveSent; }))
            {
                continueCandidate.AddSharedGlobalTransition(ContinueEvent, ContinueState);
                continueFsm = continueCandidate; continueButton = continueFsm.GetComponent<Collider>(); saveSent = false;
            }
        }
        if (newGameFsm == null && newGameCandidate != null && newGameCandidate.Fsm.Started)
        {
            var state = newGameCandidate.GetState(NewGameState);
            if (InstallMenuStartGate(newGameCandidate, state, "NEW_GAME", "Mouse", false, () => { HookNewGame(); return true; }))
            {
                newGameCandidate.AddSharedGlobalTransition("SATCOOP_NEW_GAME", NewGameState);
                newGameFsm = newGameCandidate; newGameButton = newGameFsm.GetComponent<Collider>();
            }
        }
        // Licence is activated by native New Game. Its actions can still be lazy
        // at that moment; retry after Started, before native Init Steam's 1s wait ends.
        if (beginFsm == null && beginCandidate != null && beginCandidate.Fsm.Started)
        {
            var terminal = beginCandidate.GetState(NewGameState);
            if (InstallMenuStartGate(beginCandidate, beginCandidate.GetState("State 2"), "BEGIN", "Delete save", false, null) && introSkip.TryBind(terminal,
                () => session != null && session.IsHost && session.State == SessionState.Connected,
                () => { if (!HostTransportIsReady) return false; OnContinue(); return session != null && session.IsHost && session.State == SessionState.Connected && HostTransportIsReady && saveSent; }))
                beginFsm = beginCandidate;
            else if (!beginWarning)
            {
                beginWarning = true;
                ModConsole.Warning("Кооператив: переход новой игры ещё не готов: " + introSkip.Status);
            }
        }
    }
    sealed class MenuStartGate
    {
        public PlayMakerFSM Fsm; public FsmState State, Native;
        public string Approve, Cancel; public Func<bool> Prepare; public bool ClientContinue, Waiting;
        public Session EnteredSession; public double Started;
    }
    sealed class MenuStartAction(GameFlow owner, MenuStartGate gate) : FsmStateAction
    {
        public override void OnEnter() { gate.EnteredSession = owner.session; gate.Started = Time.realtimeSinceStartup; gate.Waiting = true; owner.PollMenuStart(gate); }
        public override void OnUpdate() => owner.PollMenuStart(gate);
        public override void OnExit() { gate.Waiting = false; gate.EnteredSession = null; }
    }
    bool InstallMenuStartGate(PlayMakerFSM fsm, FsmState state, string suffix, string next, bool clientContinue, Func<bool> prepare)
    {
        foreach (var existing in menuStartGates) if (ReferenceEquals(existing.State, state)) return true;
        var mouse = fsm.GetState("Mouse");
        if (state == null || state.Actions == null || state.Actions.Length == 0 || state.Transitions == null || state.Transitions.Length != 1 ||
            state.Transitions[0].EventName != "FINISHED" || state.Transitions[0].ToState != next ||
            mouse == null || mouse.Actions.Length != 2 || mouse.Actions[0] is not SetScale || mouse.Actions[1] is not MousePickEvent ||
            ReferenceEquals(fsm.Fsm.ActiveState, state)) return false;
        // Metadata-verified Mouse is the safe input state. Move ALL native actions
        // behind one gate, including Begin's path before native Delete save.
        var gate = new MenuStartGate { Fsm = fsm, State = state, ClientContinue = clientContinue, Prepare = prepare,
            Approve = "SATCOOP_MENU_READY_" + suffix, Cancel = "SATCOOP_MENU_CANCEL_" + suffix };
        gate.Native = new FsmState(fsm.Fsm) { Name = "SATCOOP_MENU_NATIVE_" + suffix, Actions = state.Actions, Transitions = state.Transitions };
        foreach (var action in gate.Native.Actions) action.Init(gate.Native);
        var approval = new MenuStartAction(this, gate); approval.Init(state);
        state.Actions = new FsmStateAction[] { approval }; state.Transitions = new FsmTransition[0];
        fsm.Fsm.States = new List<FsmState>(fsm.Fsm.States) { gate.Native }.ToArray();
        fsm.AddSharedGlobalTransition(gate.Approve, gate.Native.Name); fsm.AddSharedGlobalTransition(gate.Cancel, "Mouse");
        menuStartGates.Add(gate); return true;
    }
    void PollMenuStart(MenuStartGate gate)
    {
        if (!gate.Waiting) return;
        var entered = gate.EnteredSession;
        if (!ReferenceEquals(entered, session) || entered != null && (entered.State != SessionState.Connected || !entered.IsHost && !(gate.ClientContinue && startingFromHost)))
        { CancelMenuStart(gate, null); return; }
        try
        {
            if (entered != null && entered.IsHost && !HostTransportIsReady)
            {
                double now = Time.realtimeSinceStartup;
                if (double.IsNaN(now) || double.IsInfinity(now) || now < gate.Started || now - gate.Started >= 8)
                    CancelMenuStart(gate, "Steam ещё очищает старое соединение. Повторите запуск после готовности.");
                return;
            }
            if (gate.Prepare != null && !gate.Prepare()) { CancelMenuStart(gate, "Не удалось подготовить совместный мир. Повторите запуск."); return; }
            // Prepare can close the session synchronously. A native transition
            // must never fall through after that cancellation or replacement.
            if (!gate.Waiting || !ReferenceEquals(entered, session) || entered != null && (entered.State != SessionState.Connected || entered.IsHost && !HostTransportIsReady))
            { CancelMenuStart(gate, null); return; }
            gate.Waiting = false; gate.EnteredSession = null; gate.Fsm.SendEvent(gate.Approve);
        }
        catch (Exception e) { CancelMenuStart(gate, "Не удалось подготовить запуск: " + e.Message); }
    }
    void CancelMenuStart(MenuStartGate gate, string reason)
    {
        gate.Waiting = false; gate.EnteredSession = null;
        if (gate.Fsm != null) gate.Fsm.SendEvent(gate.Cancel);
        if (reason != null) ModConsole.Warning("Кооператив: " + reason);
    }
    void CancelMenuStarts() { foreach (var gate in menuStartGates) if (gate.Waiting) CancelMenuStart(gate, null); }

    void HookNewGame()
    {
        BackUpSave();
        if(session!=null&&session.IsHost)campaign.PrepareFresh();
        TryHookMenu();
    }

    // A session can still break things that end up in the save, and a new game or a death in mortal
    // mode deletes it, so the host's save is copied aside before every game a session starts.
    void BackUpSave()
    {
        if (session != null && session.IsHost)
            Backup(prune: true);
    }

    bool Backup(bool prune)
    {
        var dir = Path.Combine(backupDir, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture));
        try
        {
            CopySave(SaveRoot, dir);
            if (prune)
            {
                var backups = Backups();
                for (var i = BackupsKept; i < backups.Length; i++)
                    Directory.Delete(backups[i], true);
            }
            ModConsole.Print("Кооператив: резервная копия сохранения создана в " + dir);
            return true;
        }
        catch (Exception e)
        {
            ModConsole.Warning("Кооператив: не удалось создать резервную копию сохранения. " + e.Message);
            return false;
        }
    }

    // Newest first.
    public string[] Backups()
    {
        if (!Directory.Exists(backupDir))
            return new string[0];
        var backups = Directory.GetDirectories(backupDir);
        Array.Sort(backups, StringComparer.Ordinal);
        Array.Reverse(backups);
        return backups;
    }

    // The save being replaced is backed up first, so a restore can be undone. The menu is reloaded
    // because it only looks for a save when it opens.
    public void Restore(string backup)
    {
        if (!Backup(prune: false))
            return;
        try
        {
            foreach (var path in Directory.GetFiles(SaveRoot, "*.txt"))
            {
                if (Path.GetFileName(path) != OwnOptionsFile)
                    File.Delete(path);
            }
            CopySave(backup, SaveRoot);
        }
        catch (Exception e)
        {
            ModConsole.Error("Кооператив: не удалось восстановить сохранение. " + e.Message);
            return;
        }
        ModConsole.Print("Кооператив: сохранение восстановлено из " + backup);
        Application.LoadLevel(MenuScene);
    }

    static void CopySave(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var path in Directory.GetFiles(from, "*.txt"))
        {
            var name = Path.GetFileName(path);
            if (name != OwnOptionsFile)
                File.Copy(path, Path.Combine(to, name), true);
        }
    }

    bool HasClient()
    {
        var connections = session.Connections;
        for (var i = 0; i < connections.Count; i++)
        {
            if (connections[i].Established)
                return true;
        }
        return false;
    }

    void SetMenuButtons(bool enabled)
    {
        bool host = session != null && session.IsHost;
        if (continueButton != null) continueButton.enabled = enabled && (!host || continueFsm != null);
        if (newGameButton != null) newGameButton.enabled = enabled && (!host || newGameFsm != null);
        if (beginButton != null) beginButton.enabled = enabled && (!host || beginFsm != null);
    }

    void OnContinue()
    {
        if (session == null || !session.IsHost || session.State != SessionState.Connected || !HostTransportIsReady || saveSent)
            return;
        try
        {
            WorldKey = WorldIdentity.EnsureHost(SaveRoot, () =>
            {
                if (!Backup(prune: false)) throw new IOException("Резервная копия перед первым идентификатором мира не создана.");
            });
            campaign.CommitHost(SaveRoot,WorldKey,()=>
            {if(!Backup(prune:false))throw new IOException("Резервная копия перед записью названия кампании не создана.");});
        }
        catch (Exception e)
        {
            Fail("Не удалось определить сохранённый мир или записать его название. " + e.Message);
            return;
        }
        saveSent = true;
        reopen.Reset();
        var entered = session; var transferBinding = worldTransferBinding; string transferWorld = WorldKey;
        List<SaveFile> files;
        try
        {
            WorldStarting?.Invoke(transferWorld);
            if (!ReferenceEquals(session, entered) || !ReferenceEquals(worldTransferBinding, transferBinding) || entered.State != SessionState.Connected || !entered.IsHost || WorldKey != transferWorld) return;
            files = ReadSave(SaveRoot);
            AppendMopedTransfer(files, transferWorld, ReadMopedTransfer == null ? null : ReadMopedTransfer(transferWorld));
            if (!ReferenceEquals(session, entered) || !ReferenceEquals(worldTransferBinding, transferBinding) || entered.State != SessionState.Connected || !entered.IsHost || WorldKey != transferWorld) return;
        }
        catch (Exception e) { if (ReferenceEquals(session, entered) && ReferenceEquals(worldTransferBinding, transferBinding) && entered.State == SessionState.Connected && entered.IsHost) Fail("Не удалось подготовить положения дополнительных мопедов: " + e.Message); return; }
        var connections = session.Connections;
        for (var i = 0; i < connections.Count; i++)
        {
            if (!connections[i].Established)
                continue;
            if (!SaveTransfer.TrySend(session, connections[i], files))
            {
                Fail("Не удалось отправить сохранение. Соединение закрыто; запустите совместную игру снова.");
                return;
            }
            session.BeginMessage(MessageType.StartGame);
            session.Send(connections[i], Channel.Bulk);
            connections[i].Loading = true;
        }
        config.AcceptingJoins = false;
        ModConsole.Print("Кооператив: сохранение отправлено. Подключено гостей: " + connections.Count + ".");
    }

    void OnMessage(Connection from, MessageType type, BitReader reader)
    {
        if(type==CampaignNameMessages.Type){campaign.OnMessage(from,reader);return;}
        switch (type)
        {
            case MessageType.SaveBegin when !session.IsHost:
                worldTransferBinding = new object(); transferredMopedData = null;
                receiver.Reset();
                from.Loading = true;
                saveReady = false;
                break;
            case MessageType.SaveChunk when !session.IsHost:
                if (!receiver.HandleChunk(reader))
                    Fail("Получен повреждённый блок сохранения.");
                break;
            case MessageType.SaveComplete when !session.IsHost:
                if (receiver.Complete(reader, out var files))
                {
                    var receivingSession = session; var receivingBinding = worldTransferBinding;
                    try
                    {
                        WriteClientSave(files);
                        if (ReferenceEquals(session, receivingSession) && ReferenceEquals(worldTransferBinding, receivingBinding) && receivingSession.State == SessionState.Connected && !receivingSession.IsHost) saveReady = true;
                    }
                    catch (Exception e)
                    {
                        if (ReferenceEquals(session, receivingSession) && ReferenceEquals(worldTransferBinding, receivingBinding) && receivingSession.State == SessionState.Connected && !receivingSession.IsHost)
                            Fail("Не удалось проверить идентификатор полученного мира. " + e.Message);
                    }
                }
                else
                {
                    Fail("Не удалось получить целое сохранение хоста.");
                }
                break;
            case MessageType.StartGame when !session.IsHost:
                if (!saveReady || !InMenu)
                {
                    Fail("Хост запустил игру до завершения передачи сохранения.");
                    break;
                }
                ES2GlobalSettings.defaultPCDataPath = clientSaveDir;
                startingFromHost = true;
                from.Loading = true;
                // A fresh client menu may have no save and an inactive Continue.
                // Activate only that native button, then wait for its normal Start.
                if (continueCandidate == null) { Fail("Не найден штатный переход Continue."); break; }
                continueCandidate.gameObject.SetActive(true); continueCandidate.enabled = true;
                pendingClientContinue = true; pendingClientContinueUntil = Time.realtimeSinceStartup + 10;
                TryHookMenu();
                break;
            case MessageType.Ready:
                from.Loading = false;
                if (session.IsHost)
                    ModConsole.Print("Кооператив: игрок " + from.Slot + " завершил загрузку мира.");
                break;
        }
    }

    void HookSaving()
    {
        foreach (var button in saveButtons)
        {
            if (button == null || !button.Fsm.Started || saveHooks.Contains(button)) continue;
            if (button.GetState("Save all") == null || button.GetState("Load menu") == null) continue;
            var state = button.GetState("Save all"); var mute = button.GetState("Mute audio");
            if (mute == null || button.GetState("Wait") == null) continue;
            var gate = new SaveGate { Fsm = button, State = state, Mute = mute, Actions = state.Actions,
                Transitions = state.Transitions, MuteActions = mute.Actions, Approve = "SATCOOP_SAVE_READY", Cancel = "SATCOOP_SAVE_CANCEL" };
            foreach (var action in mute.Actions) if (action is SetIsKinematic kinematic)
                gate.Body = button.Fsm.GetOwnerDefaultTarget(kinematic.gameObject)?.GetComponent<Rigidbody>();
            CaptureSaveControls(gate);
            button.FsmInject("Mute audio", () => CaptureSaveControls(gate), index: 0);
            gate.Native = new FsmState(button.Fsm) { Name = "SATCOOP_NATIVE_SAVE_ALL", Actions = gate.Actions, Transitions = gate.Transitions };
            foreach (var action in gate.Actions) action.Init(gate.Native);
            var approval = new SaveGateAction(this, gate); approval.Init(state);
            state.Actions = new FsmStateAction[] { approval }; state.Transitions = new FsmTransition[0];
            button.Fsm.States = new List<FsmState>(button.Fsm.States) { gate.Native }.ToArray();
            button.AddSharedGlobalTransition(gate.Approve, gate.Native.Name); button.AddSharedGlobalTransition(gate.Cancel, "Wait");
            saveHooks.Add(button); saveGates.Add(gate);
        }
    }
    void CaptureSaveControls(SaveGate gate)
    {
        gate.Kinematic = gate.Body != null && gate.Body.isKinematic;
        gate.MixerMuted = MasterAudio.MixerMuted; gate.Captured = true;
    }
    void PollSave(SaveGate gate)
    {
        if (gate.Readiness == null || gate.Readiness.State != NativeSaveReadiness.Status.Waiting || nativeSavePending) return;
        // Establish the bounded silence allowance before polling ordinary save
        // barriers. Some of those callbacks consume their completed token, so no
        // extra network wait or second poll may be inserted after they succeed.
        var preparation = session == null ? HostSavePhase.Failed : session.PrepareNativeSave();
        if (preparation == HostSavePhase.Failed)
        { CancelSave(gate, "Напарники не подтвердили переход к сохранению. Мир не записан; повторите попытку."); return; }
        var status = gate.Readiness.Poll(Time.realtimeSinceStartup, () => preparation == HostSavePhase.Ready &&
            session != null && session.IsHost && session.State == SessionState.Connected && (NativeSaveReady == null || NativeSaveReady()));
        if (status == NativeSaveReadiness.Status.Waiting) return;
        if (status == NativeSaveReadiness.Status.Ready)
        {
            try { BeginNativeSave(); gate.Fsm.SendEvent(gate.Approve); }
            catch (Exception e) { nativeSavePending = false; CancelSave(gate, "Не удалось подготовить сохранение: " + e.Message); }
        }
        else CancelSave(gate, gate.Readiness.Error);
    }
    void CancelSave(SaveGate gate, string reason)
    {
        session?.CancelNativeSave();
        if (gate.Captured)
        {
            if (gate.Body != null) gate.Body.isKinematic = gate.Kinematic;
            MasterAudio.MixerMuted = gate.MixerMuted;
        }
        var interaction = PlayMakerGlobals.Instance.Variables.FindFsmString("GUIinteraction"); if (interaction != null) interaction.Value = "";
        if (gate.Fsm != null) gate.Fsm.SendEvent(gate.Cancel);
        FailReopen("Сохранение отменено: " + reason + " Повторный вход не открыт.");
        NativeSaveError = reason; ModConsole.Error("Кооператив: сохранение отменено. " + reason); SaveFailed?.Invoke(reason);
    }
    void RestoreSaveHooks()
    {
        foreach (var gate in saveGates)
        {
            if (gate.Fsm == null) continue;
            if (gate.Fsm.ActiveStateName == gate.State.Name) CancelSave(gate, "Совместная сессия завершена до записи мира.");
            gate.State.Actions = gate.Actions; gate.State.Transitions = gate.Transitions; gate.Mute.Actions = gate.MuteActions;
            foreach (var action in gate.Actions) action.Init(gate.State);
            var states = new List<FsmState>(gate.Fsm.Fsm.States); states.Remove(gate.Native); gate.Fsm.Fsm.States = states.ToArray();
            var globals = new List<FsmTransition>();
            foreach (var transition in gate.Fsm.Fsm.GlobalTransitions) if (transition.EventName != gate.Approve && transition.EventName != gate.Cancel && transition.EventName != ReopenSaveEvent) globals.Add(transition);
            gate.Fsm.Fsm.GlobalTransitions = globals.ToArray();
        }
        saveGates.Clear(); saveHooks.Clear();
    }
    void BeginNativeSave()
    {
        if (session == null || !session.IsHost || nativeSavePending) return;
        nativeSavePending = true; NativeSaveError = null;
        if (reopen.Active && !reopen.NativeStarted(WorldKey)) throw new IOException("Мир изменился до начала контрольного сохранения.");
        campaignDays.Check();savingCampaignDays=campaignDays.Value;savingCampaignWeekday=campaignDays.Weekday;
        BeforeHostSave?.Invoke();
        campaign.MarkSavePending(SaveRoot,WorldKey,()=>
        {if(!Backup(prune:false))throw new IOException("Резервная копия перед журналом дней не создана.");});
    }
    void CompleteNativeSave()
    {
        if (!nativeSavePending) return;
        nativeSavePending = false;
        try
        {
            var completedWorld = WorldIdentity.ReadExisting(SaveRoot);
            if (!WorldIdentity.Valid(completedWorld) || completedWorld != WorldKey)
                throw new IOException("Идентификатор мира после штатного сохранения отсутствует или изменился.");
            campaign.SaveDays(SaveRoot,WorldKey,savingCampaignDays,savingCampaignWeekday,()=>
            {if(!Backup(prune:false))throw new IOException("Резервная копия перед записью счётчика дней не создана.");});
            campaign.ValidateSaved(SaveRoot,WorldKey);
            HostSaveCompleted?.Invoke(WorldKey);
            if (reopen.Active)
            {
                if (!reopen.Commit(completedWorld)) throw new IOException("Контрольное сохранение не относится к запрошенному миру.");
                System.Threading.Interlocked.Exchange(ref hostReopenPending, 1);
            }
        }
        catch (Exception e)
        {
            FailReopen("Сохранение не подтверждено: " + e.Message + " Повторный вход не открыт.");
            ModConsole.Warning("Кооператив: не удалось связать позиции с сохранением: " + e.Message);
        }
    }

    void Fail(string reason)
    {
        ModConsole.Error("Кооператив: " + reason);
        session.Leave();
    }

    static List<SaveFile> ReadSave(string dir)
    {
        var files = new List<SaveFile>();
        foreach (var path in Directory.GetFiles(dir, "*.txt"))
        {
            var name = Path.GetFileName(path);
            if (name != OwnOptionsFile && !IsMopedTransfer(name) && SaveTransfer.IsSafeName(name))
                files.Add(new SaveFile(name, File.ReadAllBytes(path)));
        }
        return files;
    }

    static bool IsMopedTransfer(string name) => string.Equals(name, MopedTransferFile, StringComparison.OrdinalIgnoreCase);
    internal static void AppendMopedTransfer(List<SaveFile> files, string world, byte[] data)
    {
        if (files == null) throw new IOException("Нет передаваемого сохранения.");
        foreach (var file in files) if (file != null && IsMopedTransfer(file.Name)) throw new IOException("Повтор данных дополнительных мопедов.");
        if (data == null) return;
        if (data.Length != 160) throw new IOException("Неверный размер данных дополнительных мопедов.");
        var owned = (byte[])data.Clone();
        AdditionalMopedCampaignStore.Decode(owned, world);
        files.Add(new SaveFile(MopedTransferFile, owned));
    }
    internal static byte[] ReceivedMopedTransfer(List<SaveFile> files, string world)
    {
        if (files == null) throw new IOException("Нет полученного сохранения.");
        byte[] result = null;
        foreach (var file in files)
        {
            if (file == null || !IsMopedTransfer(file.Name)) continue;
            if (file.Name != MopedTransferFile || result != null || file.Data == null) throw new IOException("Повтор или неверное имя данных дополнительных мопедов.");
            if (file.Data.Length != 160) throw new IOException("Неверный размер данных дополнительных мопедов.");
            var owned = (byte[])file.Data.Clone();
            AdditionalMopedCampaignStore.Decode(owned, world);
            result = owned;
        }
        return result;
    }
    void WriteClientSave(List<SaveFile> files)
    {
        var receivingSession = session; var receivingBinding = worldTransferBinding;
        if (receivingSession == null || receivingSession.IsHost || receivingSession.State != SessionState.Connected || receivingBinding == null) throw new IOException("Получение мира уже завершено.");
        transferredMopedData = null;
        Directory.CreateDirectory(clientSaveDir);
        foreach (var old in Directory.GetFiles(clientSaveDir, "*.txt"))
            File.Delete(old);
        foreach (var file in files)
            if (!IsMopedTransfer(file.Name)) File.WriteAllBytes(Path.Combine(clientSaveDir, file.Name), file.Data);
        var receivedWorld = WorldIdentity.ReadExisting(clientSaveDir);
        if (!WorldIdentity.Valid(receivedWorld)) throw new IOException("В полученном сохранении нет идентификатора мира хоста.");
        var mopedData = ReceivedMopedTransfer(files, receivedWorld);
        WorldKey = receivedWorld;
        transferredMopedData = mopedData;
        campaign.UseTransferred(clientSaveDir,receivedWorld);
        if (!ReferenceEquals(session, receivingSession) || !ReferenceEquals(worldTransferBinding, receivingBinding) || receivingSession.State != SessionState.Connected || receivingSession.IsHost) throw new IOException("Получение мира было отменено.");
        WorldStarting?.Invoke(WorldKey);
        if (!ReferenceEquals(session, receivingSession) || !ReferenceEquals(worldTransferBinding, receivingBinding) || receivingSession.State != SessionState.Connected || receivingSession.IsHost) throw new IOException("Получение мира было отменено.");

        var ownOptions = Path.Combine(SaveRoot, OwnOptionsFile);
        if (File.Exists(ownOptions))
            File.Copy(ownOptions, Path.Combine(clientSaveDir, OwnOptionsFile), true);
    }
}

// Pure lifecycle guard for the native checkpoint. It stores no save bytes or Unity references.
sealed class ReopenCheckpoint
{
    public enum Phase { Idle, Requested, Saving, Committed, Failed }
    public Phase State { get; private set; }
    public string World { get; private set; }
    public string Error { get; private set; }
    double started;
    public bool Active => State == Phase.Requested || State == Phase.Saving;
    public static bool JoinMenuReady(bool menu, bool loading, bool starting, bool returning) => menu && !loading && !starting && !returning;
    public bool Begin(string world, double now)
    {
        if (Active || !WorldIdentity.Valid(world) || double.IsNaN(now) || double.IsInfinity(now) || now < 0) return false;
        World = world; started = now; Error = null; State = Phase.Requested; return true;
    }
    public bool NativeStarted(string world)
    {
        if (State != Phase.Requested || world != World) return false;
        State = Phase.Saving; return true;
    }
    public bool Commit(string world)
    {
        if (State != Phase.Saving || world != World) return false;
        State = Phase.Committed; return true;
    }
    public void Cancel(string reason) { if (!Active) return; Error = reason; State = Phase.Failed; }
    public bool Expired(double now) => Active && (double.IsNaN(now) || double.IsInfinity(now) || now < started || now - started > 60);
    public void Reset() { State = Phase.Idle; World = Error = null; started = 0; }
}
