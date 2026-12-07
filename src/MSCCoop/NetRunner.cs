using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using Steamworks;
using UnityEngine;

namespace MSCCoop;

sealed class NetRunner : MonoBehaviour
{
    const float StatusInterval = 0.25f;

    static bool launchOptionsApplied;

    enum StartupKind { HostLan, JoinLan, JoinSteam }
    sealed class StartupOperation
    {
        public StartupKind Kind;
        public IPAddress Address;
        public ulong Lobby;
        public int Port, StableFrames;
        public double Deadline;
    }
    StartupOperation queuedStartup;

    string dumpDir;

    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly StringBuilder status = new();
    string modVersion;
    uint gameBuild;
    string playerName = "Игрок";
    byte playerLook;
    string lookSettingsPath;
    public byte PlayerLook
    {
        get => playerLook;
        set
        {
            if (!PlayerLooks.Valid(value)) return;
            playerLook = value;
            if (players != null) players.LocalLook = value;
            if (lookSettingsPath != null)
                try { Directory.CreateDirectory(Path.GetDirectoryName(lookSettingsPath)); File.WriteAllText(lookSettingsPath, value.ToString()); }
                catch (Exception e) { ModConsole.Warning("Кооператив: не удалось сохранить выбор внешности: " + e.Message); }
        }
    }
    public string PlayerName
    {
        get => playerName;
        set
        {
            playerName = LobbyProfileState.CleanName(value);
            if (nameSettingsPath != null)
                try { Directory.CreateDirectory(Path.GetDirectoryName(nameSettingsPath)); File.WriteAllText(nameSettingsPath, playerName, System.Text.Encoding.UTF8); }
                catch (Exception e) { ModConsole.Warning("Кооператив: не удалось сохранить ник: " + e.Message); }
        }
    }
    public string ConnectionInfo { get; private set; } = "";
    public string[] UnsupportedMechanisms => fsms.UnsupportedDetails;
    public string[] PendingMechanisms => fsms.PendingDetails;
    public string AssemblyStatus => "Сборка: " + fsms.AssemblyHooked + "; снятие: " + fsms.RemovalHooked + "; болты: " + fsms.BoltsHooked + "; не подключено механизмов: " + fsms.Unsupported + "; ожидают включения: " + fsms.PendingMechanisms + ".\nПередано действий: " + fsms.Sent + "; применено: " + fsms.Applied + "; неизвестно: " + fsms.Unknown + ".";
    public void ShowNotice(string message) => Report(message);
    SteamLobby lobby;
    SteamTransport steam;
    LanTransport lan;
    SimulatedTransport sim;
    Session session;
    ulong sessionLobby;
    sealed class ReopenHost
    {
        public bool Steam;
        public int Port;
        public ELobbyType Type;
        public string Name;
    }
    static ReopenHost pendingReopenHost;
    ReopenHost queuedReopenHost;
    bool hostUsesSteam;
    int hostLanPort = LanTransport.DefaultPort;
    ELobbyType hostLobbyType = ELobbyType.k_ELobbyTypeFriendsOnly;
    GameFlow flow;
    readonly ObjectSync objects = new();
    PlayerSync players;
    readonly VoiceSync voice = new();
    readonly NpcSync npcs = new();
    QuestSync quests;
    QuestParticipantPresence questPresence;
    SepticSync septic;
    SleepSync sleep;
    CompanyStress companyStress;
    HeldItemCollisionGuard heldItems;
    DamageSync damage;
    VehicleGlassSync glass;
    VehicleEffectsSync effects;
    WorldEffectsSync worldEffects;
    VehicleInstrumentSync instruments;
    ConsumableSync consumables;
    CoffeeSync coffee;
    readonly DeathSync death = new();
    readonly LocalHygieneFix hygiene = new();
    readonly LocalAlcoholFix alcohol = new();
    AdditionalVehicleSetup additionalVehicles;
    AdditionalMopedPersistence additionalMopeds;
    PassengerSeat passenger;
    DriverSeatHints driverHints;
    FsmSync fsms;
    WorldResync resync;
    public string ResyncStatus => resync == null ? "" : resync.Status;
    public void RequestResync()
    {
        if (resync == null || !resync.Request()) ShowNotice("Сверка ещё не готова или уже выполняется.");
    }
    readonly WorldSync world = new();
    MoneySync money;
    SharedPaymentSync payments;
    PlayerPositionSync positions;
    PubCardSync cards;
    ItemRecovery recovery;
    VehicleKeySync vehicleKeys;
    HelmetSync helmets;
    public ItemRecovery Recovery => recovery;
    readonly PhoneSync phone = new();
    SpawnSync spawns;
    DynamicItemSync items;
    readonly HoistSync hoist = new();
    SharedValueSync shared;
    CoopMenu menu;
    LobbyProfiles profiles;
    OdometerSync odometers;
    RadioSync radios;
    VehicleThermalSync thermal;
    NativeVehicleResourceGuard resources;
    UrinationSync urination;
    NativePresentationSync presentation;
    FireworksSync fireworks;
    string nameSettingsPath;
    public LobbyProfiles Profiles => profiles;
    double simLatency, simJitter, simLoss;
    string statusText = "";
    readonly NativeGarbageNameGuard garbageNames = new();
    readonly Stopwatch profile = new();
    int profiledFrames;
    double profiledMs;
    float nextStatus;
    bool previousRunInBackground;
    bool backgroundChanged;
    bool interfaceVisible = true;
    bool interfaceFocused = true;
    public bool InterfaceVisible => interfaceVisible;
    Font overlayFont;
    GUIStyle overlayStyle;

    double Now => clock.Elapsed.TotalSeconds;

    public bool Active => session != null && session.State != SessionState.Idle;
    public Session Session => session;
    public SteamLobby Lobby => lobby;
    public GameFlow Flow => flow;

    // The last thing that went wrong, shown in the co-op menu.
    public string Notice { get; private set; } = "";

    public void Init(string version, string dataDir)
    {
        modVersion = version;
        dumpDir = Path.Combine(dataDir, "dumps");
        var clientSaveDir = Path.Combine(dataDir, "client-save");
        additionalMopeds = new AdditionalMopedPersistence(new AdditionalMopedCampaignStore(Path.Combine(dataDir, "mopeds")));
        additionalVehicles = new AdditionalVehicleSetup(objects.Registry, additionalMopeds);
        passenger = new PassengerSeat(objects.Registry);
        driverHints = new DriverSeatHints(objects.Registry) { IsLocallyDead = () => death.LocalDead };
        passenger.DriverHoverBlocked = () => driverHints.Hovered;
        passenger.NativeDriverChanged += objects.SetNativeDriver;
        passenger.IsLocallyDead = () => death.LocalDead;
        alcohol.IsLocallyDead = () => death.LocalDead;
        players = new PlayerSync(objects.Registry, passenger);
        players.Init();
        heldItems = new HeldItemCollisionGuard(objects.Registry, players) { IsLocallyDead = () => death.LocalDead };
        companyStress = new CompanyStress(players) { IsLocallyDead = () => death.LocalDead, IsDead = death.IsDead, IsSleeping = () => sleep != null && sleep.Waiting };
        passenger.SeatOccupied = players.IsSeatOccupied;
        passenger.ActorWorldPosition = actor => players.TryGetWorldPose(actor, out var pose, out _, out _) ? (Vector3?)pose : null;
        objects.ActorWorldPosition = actor => players.TryGetWorldPose(actor, out var pose, out _, out _) ? (Vector3?)pose : null;
        players.IsCustomSeated = () => cards != null && cards.Seated;
        players.IsVomiting = () => alcohol.Vomiting;
        lookSettingsPath = Path.Combine(dataDir, "player-look.txt");
        try { if (File.Exists(lookSettingsPath) && byte.TryParse(File.ReadAllText(lookSettingsPath).Trim(), out var savedLook) && PlayerLooks.Valid(savedLook)) playerLook = savedLook; }
        catch (Exception e) { ModConsole.Warning("Кооператив: не удалось прочитать выбор внешности: " + e.Message); }
        players.LocalLook = playerLook;
        nameSettingsPath = Path.Combine(dataDir, "player-name.txt");
        try { if (File.Exists(nameSettingsPath)) playerName = LobbyProfileState.CleanName(File.ReadAllText(nameSettingsPath)); }
        catch (Exception e) { ModConsole.Warning("Кооператив: не удалось прочитать ник: " + e.Message); }
        profiles = new LobbyProfiles(this);
        fsms = new FsmSync(objects.Registry, objects);
        resync = new WorldResync(fsms.HouseDoorResync);
        fsms.IsLocallyDead = () => death.LocalDead;
        fsms.MechanismRemoteHand = players.TryGetRemoteHand;
        objects.RecoveryTransactionsSettled = () => fsms.NativeSaveBusy == 0;
        spawns = new SpawnSync(objects.Registry, fsms);
        items = new DynamicItemSync(objects.Registry, fsms, spawns);
        shared = new SharedValueSync(objects.Registry);
        quests = new QuestSync(objects.Registry);
        quests.ActorAlive = actor => !death.IsDead(actor);
        quests.ActorWorldPosition = actor => players.TryGetWorldPose(actor, out var pose, out _, out _) ? (Vector3?)pose : null;
        players.PoseObserved += quests.ObserveActorPose;
        questPresence = new QuestParticipantPresence(objects.Registry)
        {
            ActorPosition = actor => players.TryGetWorldPose(actor, out var pose, out _, out _) ? (Vector3?)pose : null,
            IsDead = death.IsDead
        };
        players.PoseObserved += questPresence.ObserveActorPose;
        septic = new SepticSync(objects.Registry)
        {
            ActorWorldPosition = actor => players.TryGetWorldPose(actor, out var pose, out _, out _) ? (Vector3?)pose : null,
            IsLocallyDead = () => death.LocalDead
        };
        sleep = new SleepSync(world);
        damage = new DamageSync(objects.Registry, objects);
        glass = new VehicleGlassSync(objects.Registry);
        effects = new VehicleEffectsSync(objects.Registry, objects);
        worldEffects = new WorldEffectsSync(objects.Registry);
        instruments = new VehicleInstrumentSync(objects.Registry, objects);
        odometers = new OdometerSync(objects.Registry, objects);
        urination = new UrinationSync(players);
        thermal = new VehicleThermalSync(objects.Registry, objects);
        resources = new NativeVehicleResourceGuard(objects.Registry, objects);
        objects.PhysicsWriterDependenciesReady = obj =>
            thermal.IsPhysicsWriterDependencyReady(obj) && objects.IsGifuParkingDependencyReady(obj) && damage.IsPhysicsWriterDependencyReady(obj);
        objects.PhysicsWriterFreezeDependenciesReady = obj => damage.IsPhysicsWriterFreezeReady(obj);
        radios = new RadioSync();
        radios.ActorWorldPosition = actor => players.TryGetWorldPose(actor, out var pose, out _, out _) ? (Vector3?)pose : null;
        consumables = new ConsumableSync(objects.Registry) { RemoteHand = players.TryGetRemoteHand };
        coffee = new CoffeeSync(objects.Registry) { RemoteHand = players.TryGetRemoteHand };
        presentation = new NativePresentationSync(objects.Registry) { RemoteHand = players.TryGetRemoteHand, IsDead = death.IsDead };
        fireworks = new FireworksSync(objects.Registry, objects) { IsDead = death.IsDead, ActorPosition = actor => players.TryGetWorldPose(actor, out var pose, out _, out _) ? (Vector3?)pose : null };
        items.PhysicalAvailable += fireworks.OnPhysicalAvailable;
        death.RemoteDead = (slot, dead, time) =>
        {
            if (session != null && slot == session.LocalSlot) { if (!dead) players.ResetLocalMotion(); }
            else players.SetRemoteDead(slot, dead, time);
            helmets?.SetActorDead(slot, dead);
            if (dead) { heldItems?.ReleaseActor(slot); passenger.ReleaseActor(slot); }
        };
        death.LocalDeathStarted = () =>
        {
            if (sleep.Waiting && sleep.CanCancel) sleep.Cancel();
            fsms.ReleaseLocalInteractions();
            objects.ReleaseLocalOwnership();
        };
        string testSaveRoot = null;
        flow = new GameFlow(clientSaveDir, Path.Combine(dataDir, "save-backups"), testSaveRoot);
        flow.WorldStarting += world =>
        {
            additionalMopeds.LoadWorld(world, session, session != null && session.IsHost,
                session != null && session.IsHost ? null : flow.TransferredMopedData);
            if (!additionalMopeds.CanCreate) ModConsole.Warning("Кооператив: " + additionalMopeds.Status);
        };
        flow.ReadMopedTransfer = world => additionalMopeds.ExportTransfer(world, session, session != null && session.IsHost);
        flow.BeforeHostSave += () =>
        {
            if (session != null && session.IsHost && !additionalVehicles.CaptureSave(flow.WorldKey, session, true))
                ModConsole.Warning("Кооператив: " + additionalVehicles.PersistenceStatus);
        };
        flow.HostSaveCompleted += world =>
        {
            if (additionalMopeds.HasStagedSave && !additionalMopeds.SaveCompleted(world, session, session != null && session.IsHost))
                ModConsole.Warning("Кооператив: " + additionalMopeds.Status);
        };
        flow.BeforeHostSave += () => { cards?.PrepareForSave(); damage?.CancelSavePreparation(); };
        flow.NativeSaveReady = () => payments.PrepareNativeSave() && septic.PrepareNativeSave() && thermal.PrepareNativeSave() && shared.PrepareNativeSave() && odometers.PrepareNativeSave() && fsms.PrepareNativeAssemblySave() && (cards == null || cards.ReadyToSave()) && objects.PrepareNativeVehicleSave() && (spawns == null || spawns.PrepareNativePurchaseSave()) && (items == null || items.PrepareNativeSave()) && (damage == null || damage.PrepareNativeSave()) && (helmets == null || helmets.PrepareNativeSave());
        flow.SaveFailed = ShowNotice;
        flow.SaveFailed += _ => additionalMopeds.CancelSavePreparation();
        positions = new PlayerPositionSync(players, flow, dataDir) { ExitTransport = ExitTransport, IsLocallyDead = () => death.LocalDead };
        money = new MoneySync(flow, positions, Path.Combine(dataDir, "wallets"));
        payments = new SharedPaymentSync(objects.Registry,money)
        {
            ActorAlive = actor => !death.IsDead(actor),
            ActorWorldPosition = actor => players.TryGetWorldPose(actor,out var pose,out _,out _) ? (Vector3?)pose : null
        };
        players.PoseObserved += payments.ObserveActorPose;
        quests.CreditPlayer = (actor, amount) => money.Credit(actor, amount);
        cards = new PubCardSync(players, money) { IsLocallyDead = () => death.LocalDead };
        cards.StressPenalty += companyStress.AddPubLoss;
        recovery = new ItemRecovery(objects);
        vehicleKeys = new VehicleKeySync(objects.Registry,players,positions,flow,dataDir);
        helmets = new HelmetSync(objects.Registry,objects,players,positions,flow,dataDir) { IsLocallyDead = () => death.LocalDead, IsDead = death.IsDead };
        flow.SaveFailed += _ => { cards?.CancelSavePreparation(); money?.CancelSavePreparation(); vehicleKeys?.CancelSavePreparation(); septic?.CancelSavePreparation(); items?.CancelSavePreparation(); damage?.CancelSavePreparation(); helmets?.CancelSavePreparation(); };
        death.ExitTransport = ExitTransport;
        flow.OnLevelLoaded();
        menu = new CoopMenu(this);
        gameBuild = ComputeGameBuild();
        try
        {
            if (!File.Exists(nameSettingsPath)) playerName = LobbyProfileState.CleanName(SteamFriends.GetPersonaName());
            lobby = new SteamLobby(modVersion, gameBuild, playerName);
            lobby.JoinRequested += JoinSteam;
            lobby.Hosted += () => StartSession(steam, host: true, 0);
            lobby.JoinedAsClient += OnJoinedLobby;
            lobby.Failed += Report;
            lobby.Warned += Warn;
            lobby.MemberLeft += OnLobbyMemberLeft;
            steam = new SteamTransport(lobby.IsMember, () => lobby.Current);
        }
        catch (Exception e)
        {
            lobby?.Dispose(); lobby = null;
            steam?.Dispose(); steam = null;
            ModConsole.Warning("Кооператив: Steam недоступен. Подключение по IP работает отдельно. " + e.Message);
        }

        // MOP switches off what is far from the player, which the other players still need in sync.
        if (ModLoader.IsModPresent("MOP"))
            Warn("Для совместной игры отключите оптимизатор MOP в MSCLoader: он отключает удалённые детали и мешает синхронизации.");

        // Native saving returns through MSCLoader, which destroys this runner and its lobby.
        // Recreate the transport only after GameFlow has verified the checkpoint and profile writes.
        var reopen = pendingReopenHost; pendingReopenHost = null;
        if (GameFlow.TakeReopenRequest() && reopen != null)
        {
            queuedReopenHost = reopen;
            Notice = "Мир сохранён. Дожидаемся загрузки меню и открываем лобби снова.";
            return;
        }

        // MSCLoader recreates every mod object on each return to the menu; launch options apply once.
        if (launchOptionsApplied)
            return;
        launchOptionsApplied = true;
        var args = Environment.GetCommandLineArgs();
        int launchPort = LanTransport.DefaultPort;
        QueueStartupOperation(args, launchPort);
        flow.AutoStart = Array.IndexOf(args, "-coop-autostart") >= 0;
    }

    // OnMenuLoad runs while Unity can still report isLoadingLevel. Only CLI connection
    // intent is deferred; the ordinary public menu guards and native world start stay intact.
    void QueueStartupOperation(string[] args, int port)
    {
        StartupOperation request = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out var lobbyId))
                request = new StartupOperation { Kind = StartupKind.JoinSteam, Lobby = lobbyId };
            else if (args[i] == "-coop-lan-join" && IPAddress.TryParse(args[i + 1], out var address)
                && (request == null || request.Kind != StartupKind.JoinSteam))
                request = new StartupOperation { Kind = StartupKind.JoinLan, Address = address };
        }
        // An explicit invitation/join wins over an automatic host flag.
        if (request == null && Array.IndexOf(args, "-coop-lan-host") >= 0)
            request = new StartupOperation { Kind = StartupKind.HostLan };
        if (request != null) { request.Port = port; request.Deadline = Now + 120; }
        queuedStartup = request;
    }

    void CancelStartupOperation() => queuedStartup = null;

    void ResumeStartupOperation()
    {
        var request = queuedStartup;
        if (request == null) return;
        if (Now >= request.Deadline || Application.loadedLevelName != "MainMenu" || Active || queuedReopenHost != null
            || lobby != null && (lobby.Pending || lobby.Current != 0))
        { CancelStartupOperation(); return; }
        if (Application.isLoadingLevel) { request.StableFrames = 0; return; }
        if (++request.StableFrames < 2) return;
        // Consume before calling the same public path: manual actions/Leave can never
        // resurrect this request, and a refused attempt is not an automatic retry.
        CancelStartupOperation();
        if (request.Kind == StartupKind.HostLan) HostLan(request.Port);
        else if (request.Kind == StartupKind.JoinLan) JoinLan(request.Address, request.Port);
        else JoinSteam(request.Lobby);
    }

    void ExitTransport() { cards?.ExitForDeath(); passenger.ExitForDeath(); }

    public void HostSteam(ELobbyType type, int maxPlayers)
    {
        CancelStartupOperation();
        if (!RequireSteam() || !RequireIdle())
            return;
        Notice = "";
        ConnectionInfo = "Лобби Steam до трёх игроков";
        hostUsesSteam = true; hostLobbyType = type;
        lobby.CampaignTitle = flow.CampaignName;
        lobby.Create(type, Protocol.MaxPlayers);
    }

    public void JoinSteam(ulong lobbyId)
    {
        CancelStartupOperation();
        if (!RequireSteam() || !RequireIdle() || !flow.CanJoin())
            return;
        Notice = "";
        ConnectionInfo = "Подключение через Steam";
        lobby.Join(lobbyId);
    }

    public void Invite()
    {
        if (RequireSteam())
            lobby.Invite();
    }

    public void HostLan(int port)
    {
        CancelStartupOperation();
        if (!RequireIdle() || !flow.CanJoin())
            return;
        Notice = "";
        lobby?.Leave();
        lan?.Dispose();
        try
        {
            lan = LanTransport.Listen(port);
            hostUsesSteam = false; hostLanPort = port;
            ConnectionInfo = "Порт: " + port + " (TCP и UDP)";
            StartSession(lan, host: true, 0);
        }
        catch (Exception e) { lan?.Dispose(); Report("Не удалось создать игру: " + e.Message); }
    }

    public void JoinLan(IPAddress address, int port)
    {
        CancelStartupOperation();
        if (!RequireIdle() || !flow.CanJoin())
            return;
        Notice = "";
        lan?.Dispose();
        try
        {
            lan = LanTransport.Connect(address, port);
            ConnectionInfo = "Адрес хоста: " + address + ":" + port;
            StartSession(lan, host: false, LanTransport.HostId);
        }
        catch (Exception e) { lan?.Dispose(); Report("Не удалось подключиться: " + e.Message); }
    }

    public void Leave()
    {
        garbageNames.Clear();
        CancelStartupOperation();
        queuedReopenHost = null;
        session?.Leave();
        lobby?.Leave();
    }

    public bool RequestReopen()
    {
        if (session == null || !session.IsHost || !flow.CanReopen) return false;
        pendingReopenHost = new ReopenHost { Steam = hostUsesSteam, Port = hostLanPort, Type = hostLobbyType, Name = PlayerName };
        if (flow.RequestReopen()) return true;
        pendingReopenHost = null; return false;
    }

    void ResumeReopenedLobby()
    {
        if (queuedReopenHost == null || Application.loadedLevelName != "MainMenu" || Application.isLoadingLevel) return;
        if (Active || lobby != null && lobby.Pending) return;
        var reopen = queuedReopenHost; queuedReopenHost = null;
        PlayerName = reopen.Name;
        if (reopen.Steam) HostSteam(reopen.Type, Protocol.MaxPlayers);
        else HostLan(reopen.Port);
        if (Active || lobby != null && lobby.Pending)
            Notice = "Мир сохранён. Лобби открывается снова: пригласите друга и дождитесь подключения перед «Продолжить».";
    }

    public void ShutdownMod()
    {
        Leave();
        driverHints?.Dispose();
        // Complete the guest return while the runner still owns its isolated save redirect.
        flow.Update();
    }

    public void SetSimulation(double latencyMs, double jitterMs, double lossPercent)
    {
        simLatency = latencyMs / 1000;
        simJitter = jitterMs / 1000;
        simLoss = lossPercent / 100;
        ApplySimulation();
    }

    public void ToggleInterface() => interfaceVisible = !interfaceVisible;

    public void ToggleOverlay() => ToggleInterface();

    public void PrintVersion() =>
        ModConsole.Print("Кооператив: мод " + modVersion + ", протокол " + Protocol.Version + ", сборка игры " + gameBuild + ".");

    public void Dump()
    {
        try
        {
            var path = Diagnostics.Write(dumpDir, session, objects.Registry, shared, WriteRuntimeDiagnostics);
            Notice = "Отчёт сохранён: " + path;
            ModConsole.Print("Кооператив: состояние записано в " + path);
        }
        catch (Exception error) { Report("Не удалось записать отчёт: " + error.Message); }
    }
    void WriteRuntimeDiagnostics(TextWriter writer)
    {
        writer.WriteLine("# garbage-prefix bound=" + garbageNames.Bound + " pending=" + garbageNames.PendingCount + " rejected=" + garbageNames.Rejected + " shortNames=" + garbageNames.ShortNames);
        writer.WriteLine("# mod-runtime averageModMsPerFrame="+profiledMs.ToString("R",System.Globalization.CultureInfo.InvariantCulture)+
            " lastFrameMs="+(Time.unscaledDeltaTime*1000f).ToString("R",System.Globalization.CultureInfo.InvariantCulture)+
            " timeScale="+Time.timeScale.ToString("R",System.Globalization.CultureInfo.InvariantCulture));
        writer.WriteLine("# game-flow "+flow.DebugStatus);
        writer.WriteLine("# startup-connection " + (queuedStartup == null ? "none" : queuedStartup.Kind + ";stableFrames=" + queuedStartup.StableFrames));
        if (steam != null) writer.WriteLine("# steam-transport "+steam.DebugStatus);
        VehicleStartupDiagnostics.Write(writer,objects,objects.Registry,session);
        writer.WriteLine("# object-authority"); objects.DumpAuthority(writer);
        writer.WriteLine("# hinges"); fsms.DumpHinges(writer);
        writer.WriteLine("# house-doors"); fsms.DumpHouseDoors(writer);
        writer.WriteLine("# resync"); resync.Dump(writer);
        writer.WriteLine("# logs-and-axe"); fsms.DumpLogs(writer);
        writer.WriteLine("# mechanisms"); fsms.DumpMechanisms(writer);
        writer.WriteLine("# unsupported-mechanisms"); fsms.DumpUnsupported(writer);
        writer.WriteLine("# trailer"); objects.DumpTrailer(writer);
        writer.WriteLine("# fireworks"); fireworks.Dump(writer);
        writer.WriteLine("# vehicle-effects"); effects.Dump(writer);
        writer.WriteLine("# vehicle-thermal"); thermal.Dump(writer);
        writer.WriteLine("# vehicle-resources"); resources.Dump(writer);
        writer.WriteLine("# septic"); septic.Dump(writer);
        writer.WriteLine("# shared-payments"); payments.Dump(writer);
        writer.WriteLine("# quest-participants"); questPresence.Dump(writer);
        writer.WriteLine("# shared-helmets"); helmets?.Dump(writer);
        writer.WriteLine("# additional-mopeds"); additionalVehicles.Dump(writer);
    }

    public void SetLogging(bool on)
    {
        Diagnostics.Logging = on;
        ModConsole.Print("Кооператив: журнал событий " + (on ? "включён" : "выключен") + ".");
    }

    void StartSession(ITransport transport, bool host, ulong hostId)
    {
        if (Active) { if (transport == steam) lobby?.Leave(); Report("Сначала выйдите из текущей совместной игры."); return; }
        DetachSessionTransport();
        sessionLobby = transport == steam ? lobby.Current : 0;
        previousRunInBackground = Application.runInBackground;
        backgroundChanged = true;
        Application.runInBackground = true;
        sim = new SimulatedTransport(transport, Environment.TickCount);
        ApplySimulation();
        var config = new SessionConfig { ModVersion = modVersion, GameBuild = gameBuild, PlayerName = playerName, ConnectTimeout = transport == steam ? 30 : 10 };
        session = new Session(sim, config);
        flow.HostTransportReady = transport == steam ? () => steam != null && steam.AdmissionReady : null;
        flow.Attach(session, config);
        profiles.Attach(session);
        odometers.Attach(session);
        thermal.Attach(session);
        resources.Attach(session);
        radios.Attach(session);
        urination.Attach(session);
        presentation.Attach(session);
        fireworks.Attach(session);
        players.Attach(session);
        heldItems.Attach(session);
        companyStress.Attach(session);
        passenger.Attach(session);
        positions.Attach(session, transport == steam);
        voice.Attach(session);
        npcs.Attach(session);
        quests.Attach(session);
        questPresence.Attach(session);
        septic.Attach(session);
        sleep.Attach(session);
        death.Attach(session);
        objects.Attach(session);
        fsms.Attach(session);
        resync.Attach(session);
        world.Attach(session);
        money.Attach(session);
        payments.Attach(session);
        cards.Attach(session);
        recovery.Attach(session);
        vehicleKeys.Attach(session);
        helmets.Attach(session);
        phone.Attach(session);
        spawns.Attach(session);
        items.Attach(session);
        damage.Attach(session);
        glass.Attach(session);
        effects.Attach(session);
        worldEffects.Attach(session);
        instruments.Attach(session);
        coffee.Attach(session);
        consumables.Attach(session);
        hoist.Attach(session);
        shared.Attach(session);
        session.PlayerJoined += p => ModConsole.Print("Кооператив: " + p.Name + " подключился");
        session.PlayerLeft += p => ModConsole.Print("Кооператив: " + p.Name + " вышел");
        session.Ended += OnEnded;
        if (host)
            session.Host(Now);
        else
            session.Connect(hostId, Now);
        ModConsole.Print(host ? "Кооператив: ожидаем игроков." : "Кооператив: подключаемся к хосту.");
    }

    void OnJoinedLobby(ulong owner)
    {
        if (RequireIdle() && flow.CanJoin())
            StartSession(steam, host: false, owner);
        else
            lobby.Leave();
    }

    void DetachSessionTransport()
    {
        sessionLobby = 0;
        sim?.Dispose();
        sim = null;
    }

    void OnEnded(EndReason reason)
    {
        garbageNames.Clear();
        DetachSessionTransport();
        heldItems?.Detach();
        recovery.Detach();
        vehicleKeys.Detach();
        helmets.Detach();
        cards.Detach();
        passenger.Detach();
        profiles.Detach();
        odometers.Detach();
        thermal.Detach();
        resources.Detach();
        radios.Detach();
        urination.Detach();
        presentation.Detach();
        fireworks.Detach();
        flow.Detach();
        positions.Detach();
        companyStress.Detach();
        players.Detach();
        voice.Detach();
        npcs.Detach();
        septic.Detach();
        questPresence.Detach();
        quests.Detach();
        sleep.Detach();
        death.Detach();
        hygiene.Detach();
        alcohol.Detach();
        additionalVehicles.Detach();
        objects.Detach();
        fsms.Detach();
        resync.Detach();
        world.Detach();
        payments.Detach();
        money.Detach();
        phone.Detach();
        spawns.Detach();
        items.Detach();
        damage.Detach();
        glass.Detach();
        effects.Detach();
        worldEffects.Detach();
        instruments.Detach();
        coffee.Detach();
        consumables.Detach();
        hoist.Detach();
        shared.Detach();
        var text = reason == EndReason.Rejected ? "rejected (" + session.LastRejectReason + ")" : reason.ToString();
        var endedNotice = Describe(reason, session.LastRejectReason);
        if (lan == null && steam != null && (reason == EndReason.TimedOut || reason == EndReason.ConnectFailed))
            endedNotice = "Не удалось установить соединение Steam." + (string.IsNullOrEmpty(steam.LastError) ? "" : " " + steam.LastError);
        ModConsole.Print("Кооператив: сессия завершена. " + endedNotice);
        Notice = endedNotice;
        lobby?.Leave();
        lan?.Dispose();
        lan = null;
        if (backgroundChanged) { Application.runInBackground = previousRunInBackground; backgroundChanged = false; }
    }

    static string Describe(EndReason reason, RejectReason reject) => reason switch
    {
        EndReason.Left => "",
        EndReason.HostLeft => "Хост закрыл совместную игру.",
        EndReason.TimedOut => "Соединение потеряно.",
        EndReason.ConnectFailed => "Не удалось связаться с хостом. Проверьте IP и порт.",
        _ => reject switch
        {
            RejectReason.Full => "В игре уже три игрока.",
            RejectReason.InProgress => "Хост уже загрузил мир. Подключайтесь, пока он находится в главном меню.",
            RejectReason.GameBuildMismatch => "У хоста другая версия игры.",
            _ => "У хоста другая версия мода. Установите одинаковый архив у всех игроков.",
        },
    };

    void Report(string message)
    {
        Notice = message;
        ModConsole.Error("Кооператив: " + message);
    }

    void Warn(string message)
    {
        Notice = message;
        ModConsole.Warning("Кооператив: " + message);
    }

    void OnLobbyMemberLeft(ulong departedLobby, ulong user)
    {
        if (session == null || sessionLobby == 0 || departedLobby != sessionLobby) return;
        if (!session.IsHost)
        {
            session.NotifyLobbyHostDeparture(user);
            return;
        }
        var connections = session.Connections;
        for (var i = 0; i < connections.Count; i++)
        {
            if (connections[i].Id == user)
                connections[i].LastReceived = double.NegativeInfinity;
        }
    }

    void ApplySimulation()
    {
        if (sim == null)
            return;
        sim.Latency = simLatency;
        sim.Jitter = simJitter;
        sim.Loss = simLoss;
    }

    bool RequireSteam()
    {
        if (steam != null)
            return true;
        Report("Steam недоступен. Используйте подключение по IP.");
        return false;
    }

    bool RequireIdle()
    {
        if (!Active)
            return true;
        Report("Сначала выйдите из текущей совместной игры.");
        return false;
    }

    void OnApplicationFocus(bool focused)
    {
        interfaceFocused = focused;
        sleep?.SetFocus(focused);
        cards?.SetFocus(focused);
    }

    void Update()
    {
        if (interfaceFocused && Input.GetKeyDown(KeyCode.F8)) ToggleInterface();
        profile.Start();
        steam?.Update(Now);
        session?.Update(Now);
        garbageNames.Update();
        flow.Update();
        ResumeReopenedLobby();
        ResumeStartupOperation();
        profiles.Update();
        menu?.Update();
        death.Update();
        hygiene.Update();
        alcohol.Update();
        driverHints?.Update();
        passenger.Update();
        cards.Update();
        players.Update(Time.deltaTime);
        companyStress.Update();
        voice.Update();
        npcs.Update();
        questPresence.Update();
        quests.Update();
        sleep.Update();
        phone.Update();
        objects.Update();
        septic.Update();
        world.Update();
        fsms.Update();
        positions.Update();
        money.Update();
        payments.Update();
        vehicleKeys.Update();
        helmets.Update();
        shared.Update();
        spawns.Update();
        items.Update();
        damage.Update();
        glass.Update();
        effects.Update();
        worldEffects.Update();
        instruments.Update();
        odometers.Update();
        thermal.Update();
        resources.Update();
        radios.Update();
        coffee.Update();
        consumables.Update();
        presentation.Update();
        fireworks.Update();
        hoist.Update();
        heldItems?.Update();
        resync.Update();
        profile.Stop();
        profiledFrames++;
        if (Time.unscaledTime >= nextStatus)
        {
            nextStatus = Time.unscaledTime + StatusInterval;
            profiledMs = profile.Elapsed.TotalMilliseconds / Math.Max(1, profiledFrames);
            profile.Reset();
            profiledFrames = 0;
            if (interfaceVisible) statusText = BuildStatus();
        }
    }

    public void OnGameReady()
    {
        additionalVehicles.EnsureSecondMoped();
        helmets.PrepareBeforeRegistry();
        objects.OnGameReady();
        if (session != null) garbageNames.OnGameReady(); else garbageNames.Clear();
        fsms.OnGameReady();
        world.OnGameReady();
        money.OnGameReady();
        phone.OnGameReady();
        spawns.OnGameReady();
        items.OnGameReady();
        damage.OnGameReady();
        glass.OnGameReady();
        effects.OnGameReady();
        worldEffects.OnGameReady();
        instruments.OnGameReady();
        odometers.OnGameReady();
        thermal.OnGameReady();
        resources.OnGameReady();
        radios.OnGameReady();
        urination.OnGameReady();
        coffee.OnGameReady();
        consumables.OnGameReady();
        presentation.OnGameReady();
        fireworks.OnGameReady();
        hoist.OnGameReady();
        shared.OnGameReady();
        players.OnGameReady();
        companyStress.OnGameReady();
        voice.OnGameReady();
        npcs.OnGameReady();
        quests.OnGameReady();
        questPresence.OnGameReady();
        septic.OnGameReady();
        sleep.OnGameReady();
        death.OnGameReady();
        hygiene.OnGameReady();
        alcohol.OnGameReady();
        passenger.OnGameReady();
        driverHints?.OnGameReady();
        heldItems.OnGameReady();
        positions.OnGameReady();
        cards.OnGameReady();
        recovery.OnGameReady();
        vehicleKeys.OnGameReady();
        payments.OnGameReady();
        helmets.OnGameReady();
        resync.OnGameReady();
        // Advertise readiness only after every local module has finished native initialization.
        flow.OnGameReady();
        if (session != null)
            session.HoldGameMessages = false;
    }

    void FixedUpdate()
    {
        profile.Start();
        heldItems?.FixedUpdate();
        objects.FixedUpdate();
        profile.Stop();
    }

    void LateUpdate()
    {
        profile.Start();
        objects.LateUpdate();
        passenger.LateUpdate();
        cards.LateUpdate();
        players.LateUpdate(Time.deltaTime);
        helmets.LateUpdate();
        urination.LateUpdate(Time.deltaTime);
        presentation.LateUpdate();
        septic.LateUpdate();
        npcs.LateUpdate(Time.deltaTime);
        damage.LateUpdate();
        effects.LateUpdate();
        instruments.LateUpdate();
        odometers.LateUpdate();
        thermal.LateUpdate();
        resources.LateUpdate();
        radios.LateUpdate();
        coffee.LateUpdate();
        vehicleKeys.LateUpdate();
        payments.LateUpdate();
        profile.Stop();
    }

    // Sent by mods that add objects to the scene from their own OnLevelWasLoaded, whose order
    // against this one is not defined, so every machine identifies the same objects.
    void OnSceneCloned() => objects.OnSceneCloned();

    void OnLevelWasLoaded(int level)
    {
        garbageNames.Clear();
        if (Application.loadedLevelName != "MainMenu") CancelStartupOperation();
        heldItems?.OnLevelLoaded();
        if (session != null)
            session.HoldGameMessages = Application.loadedLevelName == "GAME";
        if (session != null && session.IsHost)
            lobby?.SetJoinable(Application.loadedLevelName == "MainMenu");
        flow.OnLevelLoaded();
        additionalMopeds.CancelSavePreparation();
        recovery.OnLevelLoaded();
        resync.OnLevelLoaded();
        vehicleKeys.OnLevelLoaded();
        helmets.OnLevelLoaded();
        cards.OnLevelLoaded();
        positions.OnLevelLoaded();
        companyStress.OnLevelLoaded();
        players.OnLevelLoaded();
        voice.OnLevelLoaded();
        npcs.OnLevelLoaded();
        septic.OnLevelLoaded();
        questPresence.OnLevelLoaded();
        quests.OnLevelLoaded();
        sleep.OnLevelLoaded();
        death.OnLevelLoaded();
        hygiene.OnLevelLoaded();
        alcohol.OnLevelLoaded();
        additionalVehicles.OnLevelLoaded();
        driverHints?.ClearScene();
        passenger.OnLevelLoaded();
        objects.OnLevelLoaded();
        world.OnLevelLoaded();
        payments.OnLevelLoaded();
        money.OnLevelLoaded();
        phone.OnLevelLoaded();
        spawns.OnLevelLoaded();
        items.OnLevelLoaded();
        damage.OnLevelLoaded();
        glass.OnLevelLoaded();
        effects.OnLevelLoaded();
        worldEffects.OnLevelLoaded();
        instruments.OnLevelLoaded();
        odometers.OnLevelLoaded();
        thermal.OnLevelLoaded();
        resources.OnLevelLoaded();
        radios.OnLevelLoaded();
        urination.OnLevelLoaded();
        presentation.OnLevelLoaded();
        fireworks.OnLevelLoaded();
        menu?.OnLevelLoaded();
        coffee.OnLevelLoaded();
        consumables.OnLevelLoaded();
        hoist.OnLevelLoaded();
        shared.OnLevelLoaded();
    }

    void OnGUI()
    {
        if (interfaceVisible && Active && Application.loadedLevelName == "GAME")
        {
            if (overlayFont == null) overlayFont = Font.CreateDynamicFontFromOSFont("Arial", 14);
            overlayStyle ??= new GUIStyle(GUI.skin.label) { font = overlayFont, fontSize = 14, wordWrap = true };
            var panelWidth = Mathf.Min(460f, Screen.width * .55f);
            var panelX = Screen.width - panelWidth - 10;
            var panelHeight = overlayStyle.CalcHeight(new GUIContent(statusText), panelWidth - 20) + 16;
            GUI.Box(new Rect(panelX, 10, panelWidth, panelHeight), "");
            GUI.Label(new Rect(panelX + 10, 16, panelWidth - 20, panelHeight - 12), statusText, overlayStyle);
        }
        if (interfaceVisible && sleep != null && sleep.Waiting && Application.loadedLevelName == "GAME")
        {
            if (overlayFont == null) overlayFont = Font.CreateDynamicFontFromOSFont("Arial", 14);
            var sleepStyle = new GUIStyle(GUI.skin.label) { font = overlayFont, fontSize = 18, alignment = TextAnchor.MiddleCenter, wordWrap = true };
            float sx = (Screen.width - 420) * .5f;
            GUI.Box(new Rect(sx, Screen.height - 150, 420, 116), "");
            GUI.Label(new Rect(sx + 12, Screen.height - 144, 396, 52), sleep.CanCancel ? "Ожидаем игроков: спят " + sleep.ReadyCount + "/" + sleep.NeededCount + "\nBackspace — встать" : "Все спят. Время проматывает хост…", sleepStyle);
            if (sleep.CanCancel && GUI.Button(new Rect(sx + 70, Screen.height - 84, 280, 36), "Встать и отменить общий сон", new GUIStyle(GUI.skin.button) { font = overlayFont, fontSize = 16 })) sleep.Cancel();
        }
        if (interfaceVisible && death.CanRespawn && Application.loadedLevelName == "GAME")
        {
            if (overlayFont == null) overlayFont = Font.CreateDynamicFontFromOSFont("Arial", 14);
            GUI.Label(new Rect((Screen.width - 520) * .5f, Screen.height - 110, 520, 80),
                "Вы погибли. Enter — продолжить с кладбища.\nНапарник продолжает играть.",
                new GUIStyle(GUI.skin.label) { font = overlayFont, fontSize = 20, alignment = TextAnchor.MiddleCenter, wordWrap = true });
        }
        driverHints?.Draw(interfaceVisible);
        cards?.Draw(interfaceVisible);
        menu.Draw();
    }

    string BuildStatus()
    {
        if (!Active) return "";
        status.Length = 0;
        status.Append("САТСУМА: КООПЕРАТИВ  •  ").Append(session.IsHost ? "Хост" : "Гость").AppendLine();
        for (var i = 0; i < session.Players.Length; i++)
        {
            var p = session.Players[i]; if (p == null) continue;
            status.Append(p.Name);
            var c = FindConnection(p.Id);
            if (c != null) status.Append("  •  задержка ").Append((int)(c.Clock.Rtt * 1000)).Append(" мс");
            status.AppendLine();
        }
        status.Append(AssemblyStatus).AppendLine();
        status.Append("F8 — скрыть/показать меню мода");
        return status.ToString();
    }

    public Connection FindConnection(ulong id)
    {
        var connections = session.Connections;
        for (var i = 0; i < connections.Count; i++)
        {
            if (connections[i].Id == id)
                return connections[i];
        }
        return null;
    }

    // Steam's build id is missing when the game runs outside Steam. The game assembly's MVID changes with every game update.
    static uint ComputeGameBuild()
    {
        var mvid = typeof(CarDynamics).Assembly.ManifestModule.ModuleVersionId.ToByteArray();
        return Fnv.Hash32(mvid, 0, mvid.Length);
    }

    void OnApplicationQuit() => Leave();

    // MSCLoader destroys every object, DontDestroyOnLoad ones included, when the game returns to the main menu.
    void OnDestroy()
    {
        garbageNames.Clear();
        menu?.Dispose();
        helmets?.Detach();
        resync?.Detach();
        profiles?.Detach();
        odometers?.Detach();
        thermal?.Detach();
        resources?.Detach();
        radios?.Detach();
        urination?.Detach();
        presentation?.Detach();
        fireworks?.Detach();
        payments?.Detach();
        septic?.Detach();
        questPresence?.Detach();
        Leave();
        additionalMopeds?.Detach();
        heldItems?.Detach();
        companyStress?.Dispose();
        driverHints?.Dispose();
        lobby?.Dispose();
        steam?.Dispose();
        lan?.Dispose();
    }
}
