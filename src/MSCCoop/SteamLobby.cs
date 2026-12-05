using System;
using System.Collections.Generic;
using System.Globalization;
using MSCCoop.Net;
using MSCLoader;
using Steamworks;

namespace MSCCoop;

sealed class SteamLobby
{
    const string VersionKey = "mscc_version";
    const string BuildKey = "mscc_build";
    const string ProtocolKey = "mscc_protocol";
    const string HostKey = "mscc_host";
    const string CampaignKey = "mscc_campaign";
    const string ModsKey = "mscc_mods";
    const string WorldStateKey = "mscc_world_state";
    const string MenuReady = "menu-ready";
    const string CheckpointRequired = "checkpoint-required";
    internal static string RejoinNotice(string state) => state == CheckpointRequired ?
        "Мир уже запущен. Для повторного входа хозяину надо сохранить мир и открыть новое лобби; затем используйте новое приглашение или адрес IP." : null;
    const int MaxListedMods = 5;
    const int PlayerLimit = Protocol.MaxPlayers;

    public sealed class Listing
    {
        public ulong Id;
        public string Host;
        public string Title;
        public int Members;
        public int Limit;
        public bool Compatible;
    }

    public readonly List<Listing> FriendLobbies = new();
    public readonly List<Listing> PublicLobbies = new();
    public readonly List<KeyValuePair<ulong, string>> OnlineFriends = new();

    readonly string modVersion;
    readonly uint gameBuild;
    readonly string hostName;
    string campaignTitle = "";
    readonly CallResult<LobbyCreated_t> created;
    readonly CallResult<LobbyMatchList_t> listed;
    readonly CallResult<LobbyEnter_t> joined;
    readonly Callback<LobbyDataUpdate_t> dataUpdated;
    readonly Dictionary<ulong, string> pendingFriendData = new();
    bool creating;
    bool createCanceled;
    ulong joining;
    bool joinCanceled;
    bool disposed;
    readonly Callback<GameLobbyJoinRequested_t> joinRequested;
    readonly Callback<LobbyChatUpdate_t> memberChanged;

    public SteamLobby(string modVersion, uint gameBuild, string hostName)
    {
        this.modVersion = modVersion;
        this.gameBuild = gameBuild;
        this.hostName = hostName;
        created = CallResult<LobbyCreated_t>.Create(OnCreated);
        listed = CallResult<LobbyMatchList_t>.Create(OnListed);
        joined = CallResult<LobbyEnter_t>.Create(OnJoinCompleted);
        dataUpdated = Callback<LobbyDataUpdate_t>.Create(OnLobbyDataUpdated);
        joinRequested = Callback<GameLobbyJoinRequested_t>.Create(r =>
        {
            if (!disposed) JoinRequested?.Invoke(r.m_steamIDLobby.m_SteamID);
        });
        memberChanged = Callback<LobbyChatUpdate_t>.Create(OnMemberChanged);
    }

    public event Action Hosted;
    // Route overlay invitations through NetRunner.JoinSteam, including its idle/menu guards.
    public event Action<ulong> JoinRequested;
    public event Action<ulong> JoinedAsClient;
    public event Action<string> Failed;
    public event Action<string> Warned;
    public event Action<ulong, ulong> MemberLeft;

    public ulong Current { get; private set; }

    public string CampaignTitle
    {
        get => campaignTitle;
        set
        {
            var title = CampaignNameMessages.Sanitize(value);
            if (!CampaignNameMessages.ValidName(title)) return;
            campaignTitle = title; PublishCampaignTitle();
        }
    }

    void PublishCampaignTitle()
    {
        if (disposed || Current == 0 || !CampaignNameMessages.ValidName(campaignTitle)) return;
        var lobby = new CSteamID(Current);
        if (SteamMatchmaking.GetLobbyOwner(lobby) == SteamUser.GetSteamID())
            SteamMatchmaking.SetLobbyData(lobby, CampaignKey, campaignTitle);
    }

    public bool Searching { get; private set; }
    public bool Pending => creating || joining != 0;

    public bool IsMember(ulong user)
    {
        if (disposed || Current == 0 || user == 0)
            return false;
        var lobby = new CSteamID(Current);
        var count = SteamMatchmaking.GetNumLobbyMembers(lobby);
        for (var i = 0; i < count; i++)
        {
            if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i).m_SteamID == user)
                return true;
        }
        return false;
    }

    public void Create(ELobbyType type, int maxPlayers)
    {
        if (!CanStartOperation()) return;
        creating = true;
        createCanceled = false;
        // One host and up to two guests; the wire protocol is the single capacity authority.
        var call = SteamMatchmaking.CreateLobby(type, PlayerLimit);
        if (call.m_SteamAPICall == 0)
        {
            creating = false;
            Failed?.Invoke("Steam не принял запрос на создание лобби.");
            return;
        }
        created.Set(call);
    }

    bool CanStartOperation()
    {
        if (disposed) return false;
        if (Pending)
        {
            Failed?.Invoke("Steam ещё обрабатывает предыдущий запрос. Дождитесь ответа.");
            return false;
        }
        if (Current != 0)
        {
            Failed?.Invoke("Сначала выйдите из текущего лобби.");
            return false;
        }
        return true;
    }

    public void Join(ulong lobby)
    {
        if (!CanStartOperation()) return;
        var target = new CSteamID(lobby);
        if (!target.IsValid())
        {
            Failed?.Invoke("Неверный номер лобби Steam.");
            return;
        }
        joining = lobby;
        joinCanceled = false;
        var call = SteamMatchmaking.JoinLobby(target);
        if (call.m_SteamAPICall == 0)
        {
            joining = 0;
            Failed?.Invoke("Steam не принял запрос на вход в лобби.");
            return;
        }
        joined.Set(call);
    }

    public void Invite()
    {
        if (!CanInvite()) return;
        if (!SteamUtils.IsOverlayEnabled())
        {
            Failed?.Invoke("Включите оверлей Steam для My Summer Car или пригласите друга из списка в меню мода.");
            return;
        }
        SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(Current));
    }

    public void InviteFriend(ulong friend) => TryInviteFriend(friend);

    public bool TryInviteFriend(ulong friend)
    {
        if (!CanInvite()) return false;
        if (SteamMatchmaking.InviteUserToLobby(new CSteamID(Current), new CSteamID(friend))) return true;
        Failed?.Invoke("Steam не смог отправить приглашение. Проверьте подключение и доступность друга.");
        return false;
    }

    bool CanInvite()
    {
        if (disposed) return false;
        if (Current == 0)
        {
            Failed?.Invoke("Сначала создайте лобби Steam.");
            return false;
        }
        var checkpointNotice = RejoinNotice(SteamMatchmaking.GetLobbyData(new CSteamID(Current), WorldStateKey));
        if (checkpointNotice != null) { Failed?.Invoke(checkpointNotice); return false; }
        if (SteamMatchmaking.GetNumLobbyMembers(new CSteamID(Current)) >= PlayerLimit)
        {
            Failed?.Invoke("В лобби уже три игрока.");
            return false;
        }
        return true;
    }

    // A native checkpoint/reload is required before rejoining a changed world. Lobby
    // metadata explains a refused old invitation; it never enables a live-world join.
    public void SetJoinable(bool joinable)
    {
        if (disposed || Current == 0) return;
        var lobby = new CSteamID(Current);
        if (SteamMatchmaking.GetLobbyOwner(lobby) != SteamUser.GetSteamID()) return;
        if (!joinable)
        {
            SteamMatchmaking.SetLobbyJoinable(lobby, false);
            SteamMatchmaking.SetLobbyData(lobby, WorldStateKey, CheckpointRequired);
        }
        else
        {
            // Publish a ready phase before opening the native gate. Failure stays closed.
            if (!SteamMatchmaking.SetLobbyData(lobby, WorldStateKey, MenuReady))
            { Warned?.Invoke("Steam не подтвердил готовность нового лобби. Вход остаётся закрыт; повторите создание."); return; }
            SteamMatchmaking.SetLobbyJoinable(lobby, true);
        }
    }

    // Friends in this game who sit in a lobby show up here once Steam has sent that lobby's data; a
    // lobby without it belongs to something else than this mod.
    public void RefreshFriends()
    {
        if (disposed) return;
        FriendLobbies.Clear();
        OnlineFriends.Clear();
        pendingFriendData.Clear();
        var seen = new HashSet<ulong>();
        var app = SteamUtils.GetAppID().m_AppId;
        var count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
        for (var i = 0; i < count; i++)
        {
            var friend = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
            if (SteamFriends.GetFriendPersonaState(friend) == EPersonaState.k_EPersonaStateOffline)
                continue;
            var name = SteamFriends.GetFriendPersonaName(friend);
            OnlineFriends.Add(new KeyValuePair<ulong, string>(friend.m_SteamID, name));
            if (!SteamFriends.GetFriendGamePlayed(friend, out var game) || game.m_gameID.AppID().m_AppId != app)
                continue;
            var lobby = game.m_steamIDLobby;
            if (!lobby.IsValid() || lobby.m_SteamID == Current || !seen.Add(lobby.m_SteamID))
                continue;
            if (SteamMatchmaking.GetLobbyData(lobby, ProtocolKey).Length == 0)
            {
                pendingFriendData[lobby.m_SteamID] = name;
                if (!SteamMatchmaking.RequestLobbyData(lobby)) pendingFriendData.Remove(lobby.m_SteamID);
            }
            else
                FriendLobbies.Add(Describe(lobby, name));
        }
        OnlineFriends.Sort((a, b) => string.Compare(a.Value, b.Value, StringComparison.OrdinalIgnoreCase));
    }

    void OnLobbyDataUpdated(LobbyDataUpdate_t update)
    {
        if (disposed || update.m_bSuccess == 0 || !pendingFriendData.TryGetValue(update.m_ulSteamIDLobby, out var name)) return;
        pendingFriendData.Remove(update.m_ulSteamIDLobby);
        var lobby = new CSteamID(update.m_ulSteamIDLobby);
        if (lobby.m_SteamID != Current && SteamMatchmaking.GetLobbyData(lobby, ProtocolKey).Length != 0)
            FriendLobbies.Add(Describe(lobby, name));
    }

    public void SearchPublic()
    {
        if (disposed || Searching)
            return;
        Searching = true;
        SteamMatchmaking.AddRequestLobbyListStringFilter(ProtocolKey, Protocol.Version.ToString(CultureInfo.InvariantCulture), ELobbyComparison.k_ELobbyComparisonEqual);
        SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
        var call = SteamMatchmaking.RequestLobbyList();
        if (call.m_SteamAPICall == 0)
        {
            Searching = false;
            Failed?.Invoke("Steam не принял запрос поиска лобби.");
            return;
        }
        listed.Set(call);
    }

    void OnListed(LobbyMatchList_t result, bool ioFailure)
    {
        Searching = false;
        PublicLobbies.Clear();
        if (disposed) return;
        if (ioFailure)
        {
            Failed?.Invoke("Steam не смог загрузить список лобби. Попробуйте обновить его позже.");
            return;
        }
        for (var i = 0; i < (int)result.m_nLobbiesMatching; i++)
        {
            var lobby = SteamMatchmaking.GetLobbyByIndex(i);
            if (lobby.m_SteamID != Current)
                PublicLobbies.Add(Describe(lobby, SteamMatchmaking.GetLobbyData(lobby, HostKey)));
        }
    }

    Listing Describe(CSteamID lobby, string host) => new()
    {
        Id = lobby.m_SteamID,
        Host = host,
        Title = CampaignNameMessages.Sanitize(SteamMatchmaking.GetLobbyData(lobby, CampaignKey)),
        Members = SteamMatchmaking.GetNumLobbyMembers(lobby),
        Limit = SteamMatchmaking.GetLobbyMemberLimit(lobby),
        Compatible = SteamMatchmaking.GetLobbyMemberLimit(lobby) == PlayerLimit
            && SteamMatchmaking.GetLobbyData(lobby, ProtocolKey) == Protocol.Version.ToString(CultureInfo.InvariantCulture)
            && SteamMatchmaking.GetLobbyData(lobby, VersionKey) == modVersion
            && SteamMatchmaking.GetLobbyData(lobby, BuildKey) == gameBuild.ToString(CultureInfo.InvariantCulture),
    };

    public void Leave()
    {
        // Bound call results remain alive to clean up canceled native operations when they finish.
        if (creating) createCanceled = true;
        if (joining != 0) joinCanceled = true;
        if (Current != 0) SteamMatchmaking.LeaveLobby(new CSteamID(Current));
        Current = 0;
    }

    void OnCreated(LobbyCreated_t result, bool ioFailure)
    {
        creating = false;
        if (disposed || createCanceled)
        {
            createCanceled = false;
            if (!ioFailure && result.m_eResult == EResult.k_EResultOK)
                SteamMatchmaking.LeaveLobby(new CSteamID(result.m_ulSteamIDLobby));
            if (disposed) created.Dispose();
            return;
        }
        if (ioFailure || result.m_eResult != EResult.k_EResultOK)
        {
            Failed?.Invoke("Не удалось создать лобби Steam: " + result.m_eResult);
            return;
        }
        Current = result.m_ulSteamIDLobby;
        var lobby = new CSteamID(Current);
        SteamMatchmaking.SetLobbyData(lobby, VersionKey, modVersion);
        SteamMatchmaking.SetLobbyData(lobby, BuildKey, gameBuild.ToString(CultureInfo.InvariantCulture));
        SteamMatchmaking.SetLobbyData(lobby, ProtocolKey, Protocol.Version.ToString(CultureInfo.InvariantCulture));
        SteamMatchmaking.SetLobbyData(lobby, HostKey, hostName);
        PublishCampaignTitle();
        SteamMatchmaking.SetLobbyData(lobby, ModsKey, string.Join(",", ModList()));
        SteamMatchmaking.SetLobbyData(lobby, WorldStateKey, MenuReady);
        Hosted?.Invoke();
    }

    void OnJoinCompleted(LobbyEnter_t result, bool ioFailure)
    {
        ulong expected = joining;
        bool canceled = joinCanceled;
        joining = 0;
        joinCanceled = false;
        if (disposed || canceled || expected == 0)
        {
            if (!ioFailure && result.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                SteamMatchmaking.LeaveLobby(new CSteamID(result.m_ulSteamIDLobby));
            if (disposed) joined.Dispose();
            return;
        }
        if (ioFailure)
        {
            Failed?.Invoke("Steam не ответил на запрос входа в лобби. Проверьте соединение и повторите попытку.");
            return;
        }
        if (result.m_ulSteamIDLobby != expected)
        {
            if (result.m_EChatRoomEnterResponse == (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
                SteamMatchmaking.LeaveLobby(new CSteamID(result.m_ulSteamIDLobby));
            Failed?.Invoke("Steam вернул другое лобби. Повторите подключение.");
            return;
        }
        OnEntered(result);
    }

    void OnEntered(LobbyEnter_t result)
    {
        // Steam reports a refused join through the same callback, with the lobby it was refused.
        var response = (EChatRoomEnterResponse)result.m_EChatRoomEnterResponse;
        if (response != EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
        {
            var checkpointNotice = RejoinNotice(SteamMatchmaking.GetLobbyData(new CSteamID(result.m_ulSteamIDLobby), WorldStateKey));
            if (checkpointNotice != null) { Failed?.Invoke(checkpointNotice); return; }
            Failed?.Invoke(response switch
            {
                EChatRoomEnterResponse.k_EChatRoomEnterResponseFull => "В лобби уже три игрока.",
                EChatRoomEnterResponse.k_EChatRoomEnterResponseDoesntExist => "Лобби больше нет: хозяин вышел.",
                _ => "Steam не разрешил войти в лобби (" + response + ").",
            });
            return;
        }
        var lobby = new CSteamID(result.m_ulSteamIDLobby);
        var staleCheckpointNotice = RejoinNotice(SteamMatchmaking.GetLobbyData(lobby, WorldStateKey));
        if (staleCheckpointNotice != null)
        { SteamMatchmaking.LeaveLobby(lobby); Failed?.Invoke(staleCheckpointNotice); return; }
        var owner = SteamMatchmaking.GetLobbyOwner(lobby);
        // Steam transfers lobby ownership automatically when its owner leaves; this mod does not
        // migrate the running host session, so a client must not silently become a new host.
        if (!owner.IsValid() || owner == SteamUser.GetSteamID())
        {
            SteamMatchmaking.LeaveLobby(lobby);
            Failed?.Invoke("Хозяин покинул лобби во время подключения. Попросите его создать новое.");
            return;
        }

        Current = result.m_ulSteamIDLobby;
        var hostVersion = SteamMatchmaking.GetLobbyData(lobby, VersionKey);
        var hostBuild = SteamMatchmaking.GetLobbyData(lobby, BuildKey);
        var hostProtocol = SteamMatchmaking.GetLobbyData(lobby, ProtocolKey);
        string problem = null;
        if (SteamMatchmaking.GetLobbyMemberLimit(lobby) != PlayerLimit)
            problem = "Лобби рассчитано на другое число игроков. Создайте новое лобби с одинаковой версией мода.";
        else if (hostProtocol != Protocol.Version.ToString(CultureInfo.InvariantCulture) || hostVersion != modVersion)
            problem = "Версии мода не совпадают: у хозяина " + hostVersion + " (протокол " + hostProtocol + "), у вас " + modVersion + " (протокол " + Protocol.Version + "). Установите одинаковый SatsumaCoop.dll.";
        else if (hostBuild != gameBuild.ToString(CultureInfo.InvariantCulture))
            problem = "Версии игры не совпадают: у хозяина сборка " + hostBuild + ", у вас " + gameBuild + ". Обновите игру до одной версии.";

        if (problem != null)
        {
            Leave();
            Failed?.Invoke(problem);
            return;
        }
        var difference = CompareMods(SteamMatchmaking.GetLobbyData(lobby, ModsKey));
        if (difference != null)
            Warned?.Invoke(difference);
        JoinedAsClient?.Invoke(owner.m_SteamID);
    }

    // Mods that add objects or change the scene make the players' worlds differ in what can sync.
    static string[] ModList()
    {
        var mods = new List<string>();
        foreach (var mod in ModLoader.LoadedMods)
        {
            if (!mod.isDisabled && !mod.ID.StartsWith("MSCLoader"))
                mods.Add(mod.ID + " " + mod.Version);
        }
        mods.Sort(StringComparer.Ordinal);
        return mods.ToArray();
    }

    static string CompareMods(string hostList)
    {
        var host = hostList.Length == 0 ? new string[0] : hostList.Split(',');
        var own = ModList();
        var missing = Array.FindAll(host, m => Array.IndexOf(own, m) < 0);
        var extra = Array.FindAll(own, m => Array.IndexOf(host, m) < 0);
        if (missing.Length == 0 && extra.Length == 0)
            return null;
        var text = "Наборы модов различаются. Часть объектов может не синхронизироваться.";
        if (missing.Length > 0)
            text += " Только у хозяина: " + Names(missing) + ".";
        if (extra.Length > 0)
            text += " Только у вас: " + Names(extra) + ".";
        return text;
    }

    static string Names(string[] mods) =>
        string.Join(", ", mods, 0, Math.Min(mods.Length, MaxListedMods)) + (mods.Length > MaxListedMods ? " и ещё " + (mods.Length - MaxListedMods) : "");

    void OnMemberChanged(LobbyChatUpdate_t update)
    {
        const EChatMemberStateChange gone = EChatMemberStateChange.k_EChatMemberStateChangeLeft
            | EChatMemberStateChange.k_EChatMemberStateChangeDisconnected
            | EChatMemberStateChange.k_EChatMemberStateChangeKicked
            | EChatMemberStateChange.k_EChatMemberStateChangeBanned;
        if (update.m_ulSteamIDLobby == Current && ((EChatMemberStateChange)update.m_rgfChatMemberStateChange & gone) != 0)
            MemberLeft?.Invoke(update.m_ulSteamIDLobby, update.m_ulSteamIDUserChanged);
    }

    public void Dispose()
    {
        if (disposed) return;
        Leave();
        disposed = true;
        Searching = false;
        // Steam operations are not canceled by disposing CallResult. Retain the pending handlers
        // until they can leave a late successful lobby, then dispose those handlers themselves.
        if (!creating) created.Dispose();
        if (joining == 0) joined.Dispose();
        listed.Dispose();
        dataUpdated.Dispose();
        joinRequested.Dispose();
        memberChanged.Dispose();
        pendingFriendData.Clear();
    }
}
