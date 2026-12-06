using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Steamworks;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop;

// Native-style co-op lobby and the paused-world recovery tools.
sealed class CoopMenu(NetRunner runner)
{
    const int WindowId = 0x53434350;
    const float Width = 420;
    Action pending;
    string address = "";
    string port = LanTransport.DefaultPort.ToString();
    string name = "Игрок";
    string campaignDraft;
    bool campaignLoaded;
    string localAddresses;
    int connectionMode;
    float nextSteamRefresh;
    Vector2 friendScroll;
    Vector2 windowScroll;
    float windowBodyHeight;
    readonly System.Collections.Generic.HashSet<ulong> invited = new();
    string restoreAsked;
    bool showBackups;
    bool showMechanisms;
    bool showRecovery; string recoverySearch=""; Vector2 recoveryScroll;
    System.Collections.Generic.List<NetObject> recoveryItems = new(); double nextRecovery;
    Vector2 mechanismScroll;
    string[] backups;
    FsmBool paused;
    GUIStyle header, dim, notice, lookButton;
    GUIStyle menuTitle, menuText, menuButton, menuField, menuSmall, rosterName, rosterDetail, rosterStatus, connectionButton, connectionHint;
    GUIStyle lobbyButton, summerOption, summerSelected, summerHint, campaignField;
    Texture2D menuBrown, menuHover, menuPressed, menuPixel;
    bool hubOpen, launching, nameLoaded;
    float slide;
    RenderTexture originalMenu;
    Camera suppressedCamera; int suppressedMask;
    CoopMenuScene preview;
    NativeMultiplayerEntry nativeEntry;
    readonly System.Collections.Generic.Dictionary<Collider, bool> nativeButtons = new();
    Vector2 hubScroll;
    bool showConnection, freshSummer;
    Font font;

    public void Update()
    {
        if (Application.loadedLevelName != "MainMenu") { ReleaseButtons(); preview?.Dispose(); preview = null; ReleaseOriginal(); RestoreNativeCamera(); slide = 0; return; }
        nativeEntry ??= new NativeMultiplayerEntry(OpenHub);
        nativeEntry.Update(!hubOpen && slide <= 0 && !launching && runner.InterfaceVisible);
        if (runner.Active && !launching) hubOpen = true;
        bool visible = hubOpen && runner.InterfaceVisible && !launching;
        if (visible && originalMenu == null) CaptureOriginal();
        slide = Mathf.MoveTowards(slide, visible ? 1 : 0, Time.unscaledDeltaTime / .55f);
        if ((visible || slide > 0) && !launching
        )
        {
            ShieldButtons();
            preview ??= new CoopMenuScene(runner);
            preview.Update();
            if (suppressedCamera == null && preview.Image != null && Camera.main != null)
            { suppressedCamera = Camera.main; suppressedMask = suppressedCamera.cullingMask; suppressedCamera.cullingMask = 0; }
        }
        else { ReleaseButtons(); preview?.Dispose(); preview = null; ReleaseOriginal(); RestoreNativeCamera(); }
    }

    void OpenHub()
    {
        if (originalMenu == null) CaptureOriginal();
        hubOpen = true; ShieldButtons();
    }

    void CaptureOriginal()
    {
        var nativeCamera = Camera.main;
        if (nativeCamera == null) return;
        originalMenu = new RenderTexture(Screen.width,Screen.height,24,RenderTextureFormat.ARGB32) { hideFlags = HideFlags.HideAndDontSave };
        originalMenu.Create();
        var previous = nativeCamera.targetTexture; var activeTexture=RenderTexture.active; int mask = nativeCamera.cullingMask;
        try { preview?.ShowNative(true); if (nativeCamera == suppressedCamera) nativeCamera.cullingMask = suppressedMask; nativeCamera.targetTexture = originalMenu; nativeCamera.Render(); }
        finally { RenderTexture.active=activeTexture; nativeCamera.targetTexture = previous; nativeCamera.cullingMask = mask; preview?.ShowNative(false); }
    }

    void RestoreNativeCamera()
    {
        if (suppressedCamera != null) suppressedCamera.cullingMask = suppressedMask;
        suppressedCamera = null;
    }

    void ReleaseOriginal()
    {
        if (originalMenu == null) return;
        if (RenderTexture.active == originalMenu) RenderTexture.active=null;
        originalMenu.Release(); UnityEngine.Object.Destroy(originalMenu); originalMenu = null;
    }

    public void OnLevelLoaded()
    {
        ReleaseButtons(); preview?.Dispose(); preview = null;
        nativeEntry?.Dispose(); nativeEntry = null;
        RestoreNativeCamera(); ReleaseOriginal(); slide = 0;
        launching = false; hubOpen = runner.Active; campaignLoaded = false;
    }

    public void Dispose()
    {
        ReleaseButtons(); preview?.Dispose(); preview = null;
        ReleaseOriginal(); RestoreNativeCamera();
        nativeEntry?.Dispose(); nativeEntry = null;
        if (menuBrown != null) UnityEngine.Object.Destroy(menuBrown);
        if (menuHover != null) UnityEngine.Object.Destroy(menuHover);
        if (menuPressed != null) UnityEngine.Object.Destroy(menuPressed);
        if (menuPixel != null) UnityEngine.Object.Destroy(menuPixel);
        if (font != null) UnityEngine.Object.Destroy(font);
    }

    void ShieldButtons()
    {
        if (nativeButtons.Count == 0)
        {
            var root = GameObject.Find("Interface/Buttons");
            if (root != null) foreach (var collider in root.GetComponentsInChildren<Collider>(true))
                nativeButtons[collider] = collider.enabled;
        }
        foreach (var pair in nativeButtons) if (pair.Key != null) pair.Key.enabled = false;
    }

    void ReleaseButtons()
    {
        foreach (var pair in nativeButtons) if (pair.Key != null) pair.Key.enabled = pair.Value;
        nativeButtons.Clear();
    }

    public void Draw()
    {
        if (pending != null && Event.current.type == EventType.Layout)
        {
            var action = pending; pending = null; action();
        }
        var scene = Application.loadedLevelName;
        if (scene == "MainMenu") { DrawMainMenu(); return; }
        if (scene == "GAME" ? !runner.Active || !Paused() : scene != "MainMenu") return;
        CreateStyles();
        var oldFont = GUI.skin.font; var oldMatrix = GUI.matrix;
        if (font != null) GUI.skin.font = font;
        var scale = Mathf.Clamp(Screen.height / 900f, 0.65f, 1.3f);
        GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
        var x = Mathf.Max(8, Screen.width / scale - Width - 16);
        windowBodyHeight = Mathf.Max(180, Screen.height / scale - 116);
        if (runner.InterfaceVisible)
            GUILayout.Window(WindowId, new Rect(x, 16, Width, 0), DrawWindow, "САТСУМА: КООПЕРАТИВ  •  " + BuildIdentity.Version);
        else if (GUI.Button(new Rect(x, 16, Width, 36), "Показать меню мода [F8]"))
            pending = runner.ToggleInterface;
        GUI.matrix = oldMatrix; GUI.skin.font = oldFont;
    }

    bool Paused()
    {
        paused ??= PlayMakerGlobals.Instance.Variables.FindFsmBool("PlayerInMenu");
        return paused != null && paused.Value;
    }

    void CreateStyles()
    {
        if (header != null) return;
        try { font = Font.CreateDynamicFontFromOSFont("Arial", 14); } catch (Exception) { }
        header = new GUIStyle(GUI.skin.label) { font = font, fontStyle = FontStyle.Bold, wordWrap = true };
        dim = new GUIStyle(GUI.skin.label) { font = font, wordWrap = true };
        dim.normal.textColor = new Color(.8f, .8f, .8f);
        notice = new GUIStyle(dim); notice.normal.textColor = new Color(1f, .68f, .45f);
        lookButton = new GUIStyle(GUI.skin.button) { font = font, wordWrap = true, alignment = TextAnchor.MiddleCenter };
    }

    void DrawWindow(int id)
    {
        if (GUILayout.Button("Скрыть меню мода [F8]", GUILayout.Height(28))) pending = runner.ToggleInterface;
        windowScroll = GUILayout.BeginScrollView(windowScroll, false, false, GUILayout.Height(windowBodyHeight));
        if (runner.Active) DrawSession(runner.Session); else DrawStart();
        if (runner.Notice.Length > 0) { GUILayout.Space(8); GUILayout.Label(runner.Notice, notice); }
        GUILayout.Space(6);
        GUILayout.Label("Адаптация ИИ • Dook'Aleys • Говяжья Голова (тестер)", dim);
        GUILayout.EndScrollView();
    }

    void DrawStart()
    {
        GUILayout.Label("Совместная сборка машины для трёх игроков", header);
        GUILayout.Label("Имя игрока", dim);
        name = GUILayout.TextField(name, Protocol.MaxNameChars);
        DrawLooks();
        DrawCampaignField(false);
        var selectedMode = GUILayout.Toolbar(connectionMode, new[] { "Друзья Steam", "Подключение по IP" });
        if (selectedMode != connectionMode) pending = () => connectionMode = selectedMode;
        GUILayout.Space(8);
        if (connectionMode == 0) DrawSteam(); else DrawIp();
        GUILayout.Space(8);
        GUILayout.Label("Детали, болты и проводка синхронизируются. Одинаковые версии игры и мода обязательны. Сохраняет хозяин; у гостя используется отдельная копия мира.", dim);
        GUILayout.Label("Отключите оптимизатор MOP и «Заражение» через MSCLoader. Моды с новыми деталями должны совпадать у всех игроков.", dim);
        DrawBackups();
    }

    void DrawLooks()
    {
        GUILayout.Label("Внешность персонажа", header);
        GUILayout.BeginHorizontal();
        var portrait = PlayerLooks.Portrait(runner.PlayerLook);
        if (portrait != null) GUILayout.Label(portrait, GUILayout.Width(72), GUILayout.Height(108));
        int selected = GUILayout.SelectionGrid(runner.PlayerLook, PlayerLooks.Names, 2, lookButton, GUILayout.Width(Width - 120), GUILayout.Height(Mathf.Max(108, ((PlayerLooks.Names.Length + 1) / 2) * 44)));
        GUILayout.EndHorizontal();
        if (selected != runner.PlayerLook) pending = () => runner.PlayerLook = (byte)selected;
        GUILayout.Label("Выбран: " + PlayerLooks.Names[runner.PlayerLook] + ". Напарник увидит этот облик в игре.", dim);
    }

    void ApplyName() => runner.PlayerName = string.IsNullOrEmpty(name.Trim()) ? "Игрок" : name.Trim();

    void LoadCampaignDraft()
    {
        if (campaignLoaded) return;
        campaignDraft = runner.Flow.CampaignName; campaignLoaded = true;
    }

    bool ApplyCampaignName()
    {
        LoadCampaignDraft();
        if (!CampaignNameMessages.ValidName(CampaignNameMessages.Sanitize(campaignDraft)))
        { runner.ShowNotice("Введите название игры: до 40 символов."); return false; }
        if (!runner.Flow.TrySetCampaignName(campaignDraft))
        { runner.ShowNotice("Название можно изменить только в главном меню хозяина."); return false; }
        campaignDraft = runner.Flow.CampaignName;
        return true;
    }

    void HostSteam()
    {
        if (!ApplyCampaignName() || !ApplyCampaignStartMode(freshSummer)) return;
        ApplyName(); invited.Clear(); runner.HostSteam(ELobbyType.k_ELobbyTypeFriendsOnly, Protocol.MaxPlayers);
    }

    bool ApplyCampaignStartMode(bool fresh)
    {
        if (Application.loadedLevelName != "MainMenu" || (runner.Active && (runner.Session == null || !runner.Session.IsHost))) return false;
        if (!runner.Flow.TrySetCampaignStartsFresh(fresh || !runner.Flow.HasHostSave))
        { runner.ShowNotice("Режим нового мира можно изменить только в главном меню хозяина."); return false; }
        freshSummer = fresh; return true;
    }

    bool ShowCampaignDays()
    {
        if (Application.loadedLevelName != "MainMenu" || launching || runner.Flow.CampaignDays < 0) return false;
        if (runner.Active)
        {
            var session = runner.Session;
            if (session == null) return false;
            if (!session.IsHost) return runner.Flow.CampaignStartsFresh == false;
        }
        else if (runner.Lobby != null && runner.Lobby.Pending) return false;
        return runner.Flow.HasHostSave && !freshSummer && runner.Flow.CampaignStartsFresh != true;
    }

    string CampaignDaysText()
    {
        int days = runner.Flow.CampaignDays;
        if (days < 0) return "Прожито летом 1995: нет данных";
        int last = days % 10, lastTwo = days % 100;
        string unit = last == 1 && lastTwo != 11 ? "день" : last >= 2 && last <= 4 && (lastTwo < 12 || lastTwo > 14) ? "дня" : "дней";
        return "Прожито летом 1995: " + days + " " + unit;
    }

    void DrawCampaignField(bool nativeStyle)
    {
        LoadCampaignDraft();
        GUILayout.Label("НАЗВАНИЕ КАМПАНИИ", nativeStyle ? connectionHint : dim);
        GUI.SetNextControlName("CoopCampaignName");
        campaignDraft = nativeStyle ? GUILayout.TextField(campaignDraft, CampaignNameMessages.MaxNameChars, campaignField, GUILayout.Height(42)) : GUILayout.TextField(campaignDraft, CampaignNameMessages.MaxNameChars);
        if (ShowCampaignDays()) GUILayout.Label(CampaignDaysText(), nativeStyle ? rosterDetail : dim);
    }

    void DrawSteam()
    {
        var lobby = runner.Lobby;
        if (lobby == null)
        {
            GUILayout.Label("Steam недоступен. Запустите Steam и откройте игру из библиотеки. Подключение по IP доступно на соседней вкладке.", notice);
            return;
        }
        GUI.enabled = !lobby.Pending;
        if (GUILayout.Button(lobby.Pending ? "Steam обрабатывает запрос…" : "Создать лобби Steam до трёх игроков", GUILayout.Height(32)))
            pending = HostSteam;
        GUI.enabled = true;
        GUILayout.Label("После создания пригласите друга через Steam. Когда он подключится, отметьте готовность и нажмите «Старт».", dim);
        GUILayout.Space(8);
        GUILayout.BeginHorizontal();
        GUILayout.Label("Лобби друзей", header);
        if (GUILayout.Button("Обновить", GUILayout.Width(100))) nextSteamRefresh = 0;
        GUILayout.EndHorizontal();
        if (Event.current.type == EventType.Layout && Time.unscaledTime >= nextSteamRefresh)
        { nextSteamRefresh = Time.unscaledTime + 3f; lobby.RefreshFriends(); }
        if (lobby.FriendLobbies.Count == 0)
            GUILayout.Label("Друзья пока не создали лобби с этим модом. Можно принять приглашение через Steam.", dim);
        foreach (var listing in lobby.FriendLobbies)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label((string.IsNullOrEmpty(listing.Title) ? "Название не указано" : listing.Title) + "  " + listing.Members + "/" + listing.Limit + "\nХозяин: " + listing.Host);
            GUI.enabled = listing.Compatible && !lobby.Pending;
            if (GUILayout.Button(listing.Compatible ? "Войти" : "Другая версия", GUILayout.Width(120)))
            { var id = listing.Id; pending = () => { ApplyName(); runner.JoinSteam(id); }; }
            GUI.enabled = true; GUILayout.EndHorizontal();
        }
    }

    void DrawIp()
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label("Порт TCP и UDP", GUILayout.Width(160));
        port = GUILayout.TextField(port, 5);
        GUILayout.EndHorizontal();
        if (GUILayout.Button("Создать игру по IP", GUILayout.Height(30))) pending = Host;
        GUILayout.Label("IP хозяина игры (IPv4)", header);
        GUILayout.BeginHorizontal();
        address = GUILayout.TextField(address, 45);
        if (GUILayout.Button("Подключиться", GUILayout.Width(130))) pending = Join;
        GUILayout.EndHorizontal();
        GUILayout.Label("Подойдёт IP локальной сети или VPN. Для внешнего IP нужны доступные TCP и UDP порты у хозяина.", dim);
    }

    bool ReadInput(out int value)
    {
        if (!int.TryParse(port, out value) || value < 1024 || value > 65535)
        { runner.ShowNotice("Введите порт от 1024 до 65535. У всех игроков должен быть одинаковый порт."); return false; }
        ApplyName();
        return true;
    }

    void Host()
    {
        if (ReadInput(out var value) && ApplyCampaignName() && ApplyCampaignStartMode(freshSummer)) runner.HostLan(value);
    }

    void Join()
    {
        if (!ReadInput(out var value)) return;
        if (!IPAddress.TryParse(address.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        { runner.ShowNotice("Введите IPv4 хозяина, например 192.168.1.10."); return; }
        runner.JoinLan(ip, value);
    }

    void DrawSession(Session session)
    {
        var connected = session.State == SessionState.Connected;
        GUILayout.Label(session.IsHost ? "Вы — хозяин игры" : connected ? "Подключено к хозяину" : "Подключение…", header);
        GUILayout.Label(runner.ConnectionInfo, dim);
        if (Application.loadedLevelName == "MainMenu")
        {
            GUILayout.Label("Игра: " + runner.Flow.CampaignName, header);
            if (ShowCampaignDays()) GUILayout.Label(CampaignDaysText(), dim);
        }
        if (session.IsHost && (runner.Lobby == null || runner.Lobby.Current == 0))
        {
            if (localAddresses == null)
            {
                try
                {
                    var found = Array.FindAll(Dns.GetHostAddresses(Dns.GetHostName()), a => a.AddressFamily == AddressFamily.InterNetwork);
                    localAddresses = string.Join(", ", Array.ConvertAll(found, a => a.ToString()));
                }
                catch (Exception) { localAddresses = "Смотрите IPv4 в настройках сети Windows"; }
            }
            GUILayout.Label("Адреса этого компьютера: " + localAddresses, dim);
        }
        var count = 0;
        for (var i = 0; i < session.Players.Length; i++)
        {
            var player = session.Players[i]; if (player == null) continue; count++;
            var text = player.Name + (i == 0 ? " — хозяин" : "") + (i == session.LocalSlot ? " (вы)" : "");
            var c = runner.FindConnection(player.Id);
            if (c != null) text += "  •  " + (int)(c.Clock.Rtt * 1000) + " мс";
            GUILayout.Label(text);
        }
        GUILayout.Label("Игроков: " + count + "/" + Protocol.MaxPlayers, header);
        if (Application.loadedLevelName == "MainMenu")
        {
            DrawLooks();
            GUILayout.Label(session.IsHost ? "Дождитесь друзей и нажмите «Продолжить»." : "Ждите, пока хозяин запустит сохранение. Самостоятельно загружать игру не нужно.", dim);
        }
        else
        {
            GUILayout.Label(runner.AssemblyStatus, dim);
            if (GUILayout.Button("Записать отчёт об ошибке", GUILayout.Height(30))) pending = runner.Dump;
            if (GUILayout.Button("Пересинхронизировать двери дома", GUILayout.Height(30))) pending = runner.RequestResync;
            GUILayout.Label(runner.ResyncStatus, dim);
            DrawRecovery();
            if (session.IsHost)
            {
                GUI.enabled = runner.Flow.CanReopen;
                if (GUILayout.Button("Сохранить мир и открыть повторный вход", GUILayout.Height(38)))
                    pending = () => runner.RequestReopen();
                GUI.enabled = true;
                GUILayout.Label(runner.Flow.ReopenStatus, dim);
            }
            else GUILayout.Label("Для повторного входа попросите хозяина сохранить мир и открыть лобби заново. Затем войдите из главного меню.", dim);
            var waiting = runner.PendingMechanisms;
            if (waiting.Length > 0) GUILayout.Label("Ожидают включения предмета в игре: " + waiting.Length + ". Подключатся при его использовании.", dim);
            var mechanisms = runner.UnsupportedMechanisms;
            if (mechanisms.Length > 0)
            {
                showMechanisms = GUILayout.Toggle(showMechanisms, "Какие механизмы пока не синхронизируются (" + mechanisms.Length + ")");
                if (showMechanisms)
                {
                    mechanismScroll = GUILayout.BeginScrollView(mechanismScroll, GUILayout.Height(140));
                    foreach (var detail in mechanisms) GUILayout.Label(detail, dim);
                    GUILayout.EndScrollView();
                }
            }
        }
        if (session.IsHost && Application.loadedLevelName == "MainMenu" && runner.Lobby != null && runner.Lobby.Current != 0)
            DrawInvites();
        GUILayout.Space(8);
        if (GUILayout.Button("Выйти из совместной игры", GUILayout.Height(30))) pending = runner.Leave;
    }


    void MainMenuStyles()
    {
        CreateStyles();
        if (menuTitle != null) return;
        menuBrown = Swatch(new Color(.07f, .075f, .06f, 1f));
        menuPixel = Swatch(Color.white);
        menuHover = Swatch(new Color(.72f, .57f, .16f, .18f));
        menuPressed = Swatch(new Color(.72f, .57f, .16f, .12f));
        menuTitle = new GUIStyle(header) { fontSize = 31, fontStyle = FontStyle.BoldAndItalic, richText = false };
        menuTitle.normal.textColor = new Color(1f, .88f, .16f);
        menuText = new GUIStyle(dim) { fontSize = 20, richText = false };
        menuText.normal.textColor = new Color(.96f, .91f, .72f);
        menuSmall = new GUIStyle(menuText) { fontSize = 16 };
        menuButton = new GUIStyle(GUI.skin.button) { font = font, fontSize = 19, fontStyle = FontStyle.BoldAndItalic, richText = false, alignment = TextAnchor.MiddleCenter, wordWrap = true, padding = new RectOffset(12,12,8,8) };
        menuButton.normal.background = menuBrown; menuButton.normal.textColor = menuTitle.normal.textColor;
        menuButton.hover.background = menuHover; menuButton.hover.textColor = Color.white;
        menuButton.active.background = menuPressed; menuButton.active.textColor = menuTitle.normal.textColor;
        menuButton.normal.background = null; menuButton.hover.background = menuHover; menuButton.active.background = menuPressed;
        menuButton.onNormal = menuButton.normal; menuButton.onHover = menuButton.hover; menuButton.onActive = menuButton.active;
        menuField = new GUIStyle(GUI.skin.textField) { font = font, fontSize = 24, fontStyle = FontStyle.BoldAndItalic, richText = false, border = new RectOffset(0,0,0,0), padding = new RectOffset(0,0,7,7) };
        foreach (var state in new[] { menuField.normal, menuField.hover, menuField.active, menuField.focused, menuField.onNormal, menuField.onHover, menuField.onActive, menuField.onFocused })
        { state.background = null; state.textColor = menuTitle.normal.textColor; }
        rosterName = new GUIStyle(menuText) { fontSize = 18, fontStyle = FontStyle.BoldAndItalic, wordWrap = false, clipping = TextClipping.Clip };
        rosterName.normal.textColor = menuTitle.normal.textColor;
        rosterDetail = new GUIStyle(menuSmall) { fontSize = 14, wordWrap = false, clipping = TextClipping.Clip };
        rosterDetail.normal.textColor = new Color(.71f,.72f,.66f);
        rosterStatus = new GUIStyle(rosterDetail) { alignment = TextAnchor.MiddleRight };
        connectionButton = new GUIStyle(menuButton) { fontSize = 18, alignment = TextAnchor.MiddleLeft, padding = new RectOffset(0,0,6,6) };
        connectionHint = new GUIStyle(menuSmall) { fontSize = 15, wordWrap = true };
        lobbyButton = new GUIStyle(menuButton) { fontSize = 17, padding = new RectOffset(8,8,4,4) };
        summerOption = new GUIStyle(lobbyButton) { fontSize = 18, wordWrap = false };
        summerOption.normal.textColor = menuText.normal.textColor;
        summerSelected = new GUIStyle(summerOption);
        summerSelected.normal.background = menuPressed; summerSelected.normal.textColor = menuTitle.normal.textColor;
        summerSelected.hover.background = menuHover; summerSelected.hover.textColor = menuTitle.normal.textColor;
        summerSelected.active.background = menuPressed; summerSelected.active.textColor = menuTitle.normal.textColor;
        summerHint = new GUIStyle(menuSmall) { fontSize = 14, wordWrap = true };
        campaignField = new GUIStyle(menuField) { clipping = TextClipping.Clip };
        foreach (var state in new[] { campaignField.normal, campaignField.hover, campaignField.active, campaignField.focused, campaignField.onNormal, campaignField.onHover, campaignField.onActive, campaignField.onFocused })
        { state.background = null; state.textColor = menuTitle.normal.textColor; }
    }

    static Texture2D Swatch(Color colour)
    {
        var texture = new Texture2D(1,1,TextureFormat.ARGB32,false);
        texture.SetPixel(0,0,colour); texture.Apply();
        texture.hideFlags = HideFlags.HideAndDontSave;
        return texture;
    }

    void Surface(Rect area, Color color)
    {
        var previous = GUI.color;
        GUI.color = new Color(previous.r * color.r, previous.g * color.g, previous.b * color.b, previous.a * color.a);
        GUI.DrawTexture(area, menuPixel); GUI.color = previous;
    }

    void FieldLine(Rect area, string control)
    {
        bool focused = GUI.GetNameOfFocusedControl() == control;
        Surface(area, new Color(1f, .88f, .16f, focused ? .8f : .25f));
    }

    void DrawMainMenu()
    {
        MainMenuStyles();
        var oldMatrix = GUI.matrix; var oldFont = GUI.skin.font;
        float scale = Mathf.Min(Screen.width / 960f, Screen.height / 720f);
        float virtualWidth = Mathf.Min(1280f, Screen.width / scale);
        GUI.matrix = Matrix4x4.TRS(new Vector3((Screen.width-virtualWidth*scale)*.5f,(Screen.height-720f*scale)*.5f,0),Quaternion.identity,new Vector3(scale,scale,1));
        GUI.skin.font = font;
        if (launching) { GUI.matrix = oldMatrix; GUI.skin.font = oldFont; return; }
        if ((!hubOpen || !runner.InterfaceVisible) && slide <= 0)
        {
            if ((nativeEntry == null || !nativeEntry.Available || !runner.InterfaceVisible) && GUI.Button(new Rect(30,648,300,49),"MULTIPLAYER",menuButton))
                pending = () => { if (!runner.InterfaceVisible) runner.ToggleInterface(); OpenHub(); };
            GUI.matrix = oldMatrix; GUI.skin.font = oldFont; return;
        }
        GUI.DrawTexture(new Rect(-(Screen.width/scale-virtualWidth)*.5f,0,Screen.width/scale,720),menuBrown);
        float eased = slide*slide*(3-2*slide);
        if (originalMenu != null && eased < 1) GUI.DrawTexture(new Rect(-virtualWidth*eased,0,virtualWidth,720),originalMenu,ScaleMode.StretchToFill,false);
        GUI.matrix = GUI.matrix * Matrix4x4.TRS(new Vector3(virtualWidth*(1-eased),0,0),Quaternion.identity,Vector3.one);
        bool oldEnabled = GUI.enabled;
        GUI.enabled = oldEnabled && hubOpen && runner.InterfaceVisible && slide >= .99f;
        var oldButton = GUI.skin.button; var oldLabel = GUI.skin.label; var oldField = GUI.skin.textField;
        GUI.skin.button = menuButton; GUI.skin.label = menuSmall; GUI.skin.textField = menuField;
        var sceneRect = new Rect(0,0,virtualWidth,720);
        if (preview != null && preview.Image != null) GUI.DrawTexture(sceneRect,preview.Image,ScaleMode.StretchToFill,false);
        if (preview != null && !showConnection) preview.DrawNames(sceneRect,menuText);
        var oldCursor = GUI.skin.settings.cursorColor; var oldSelection = GUI.skin.settings.selectionColor;
        GUI.skin.settings.cursorColor = menuTitle.normal.textColor;
        GUI.skin.settings.selectionColor = new Color(.72f,.57f,.10f,.45f);
        if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape && showConnection)
        { showConnection = false; Event.current.Use(); }
        if(showConnection)DrawConnectionDrawer(virtualWidth);
        else
        {
            Surface(new Rect(24, 488, virtualWidth-48, 220), new Color(.035f, .04f, .03f, .78f));
            Surface(new Rect(48, 488, virtualWidth-96, 1), new Color(1f, .88f, .16f, .35f));
            Surface(new Rect(282, 508, 1, 180), new Color(1f, .88f, .16f, .12f));
            Surface(new Rect(virtualWidth-286, 508, 1, 180), new Color(1f, .88f, .16f, .12f));
            if (!nameLoaded) { name=runner.PlayerName; nameLoaded=true; }
            GUI.Label(new Rect(48,504,220,24),"НИК",rosterDetail);
            GUI.SetNextControlName("CoopNickname");
            string nextName=GUI.TextField(new Rect(48,527,220,37),name,Protocol.MaxNameChars,menuField);
            FieldLine(new Rect(48,565,220,1), "CoopNickname");
            if(nextName!=name){name=nextName;var selected=nextName;pending=()=>runner.PlayerName=selected;}
            GUI.Label(new Rect(48,583,220,21),"ВНЕШНОСТЬ",rosterDetail);
            if(GUI.Button(new Rect(44,608,34,36),"◀",lobbyButton))pending=()=>runner.PlayerLook=(byte)((runner.PlayerLook+PlayerLooks.Names.Length-1)%PlayerLooks.Names.Length);
            GUI.Label(new Rect(82,610,148,42),PlayerLooks.Names[runner.PlayerLook],menuSmall);
            if(GUI.Button(new Rect(234,608,34,36),"▶",lobbyButton))pending=()=>runner.PlayerLook=(byte)((runner.PlayerLook+1)%PlayerLooks.Names.Length);
            string settings = runner.Active && runner.Session.IsHost && runner.Lobby != null && runner.Lobby.Current != 0 ? "ПРИГЛАСИТЬ ДРУЗЕЙ" : runner.Active ? "О ЛОББИ" : "STEAM / IP";
            if(GUI.Button(new Rect(44,662,224,36),settings,lobbyButton))showConnection=true;
            DrawCompactRoster(virtualWidth);
        }
        GUI.skin.settings.cursorColor = oldCursor; GUI.skin.settings.selectionColor = oldSelection;
        if(runner.Notice.Length>0)
        {
            var noticeRect=showConnection?new Rect(60,110,virtualWidth-120,54):new Rect(48,432,virtualWidth-96,46);
            GUI.Label(noticeRect,runner.Notice,notice);
        }
        GUI.skin.button=oldButton;GUI.skin.label=oldLabel;GUI.skin.textField=oldField;GUI.enabled=oldEnabled;
        GUI.matrix=oldMatrix;GUI.skin.font=oldFont;
    }

    void DrawCompactRoster(float width)
    {
        float left=306, actionX=width-262, bodyWidth=width-616;
        bool oldEnabled=GUI.enabled, active=runner.Active;
        var session=runner.Session;
        if(active && session.State==SessionState.Connected)
        {
            int count=0;foreach(var player in session.Players)if(player!=null)count++;
            string countText=count+" / "+Protocol.MaxPlayers;
            GUI.Label(new Rect(left,504,bodyWidth-52,28),FitRosterName(runner.Flow.CampaignName,bodyWidth-52),rosterName);
            GUI.Label(new Rect(left+bodyWidth-48,505,48,25),countText,rosterStatus);
            if(ShowCampaignDays())GUI.Label(new Rect(left,535,bodyWidth,21),CampaignDaysText(),rosterDetail);
            int row=0;
            for(byte slot=0;slot<session.Players.Length;slot++)
            {
                var player=session.Players[slot];if(player==null)continue;
                var profile=runner.Profiles.Players[slot];float y=566+row*41;
                bool playerReady=profile!=null&&profile.Ready;
                GUI.Label(new Rect(left,y,bodyWidth-89,25),FitRosterName(player.Name,bodyWidth-89),rosterName);
                rosterStatus.normal.textColor=playerReady?new Color(.82f,.91f,.65f):new Color(.61f,.63f,.56f);
                GUI.Label(new Rect(left+bodyWidth-86,y+1,86,24),playerReady?"ГОТОВ":"НЕ ГОТОВ",rosterStatus);
                int look=profile!=null?profile.Look:0;
                string role=slot==0?(slot==session.LocalSlot?" • хозяин, вы":" • хозяин"):slot==session.LocalSlot?" • вы":"";
                GUI.Label(new Rect(left,y+23,bodyWidth,18),PlayerLooks.Names[Mathf.Clamp(look,0,PlayerLooks.Names.Length-1)]+role,rosterDetail);row++;
            }
            rosterStatus.normal.textColor=rosterDetail.normal.textColor;
            bool ready=runner.Profiles.LocalReady;
            if(GUI.Button(new Rect(actionX,502,214,36),ready?"СНЯТЬ ГОТОВНОСТЬ":"Я ГОТОВ",lobbyButton))pending=()=>runner.Profiles.SetReady(!ready);
            bool hasSave=session.IsHost&&runner.Flow.HasHostSave;
            bool? hostMode=session.IsHost?(bool?)(freshSummer||!hasSave):runner.Flow.CampaignStartsFresh;
            bool newSummer=hostMode==true;
            GUI.enabled=oldEnabled&&session.IsHost&&hasSave;
            if(GUI.Button(new Rect(actionX,545,214,34),(hostMode.HasValue?(newSummer?"● ":"○ "):"")+"НОВОЕ ЛЕТО 1995",newSummer?summerSelected:summerOption))
            {bool selected=!freshSummer;pending=()=>ApplyCampaignStartMode(selected);}
            GUI.enabled=oldEnabled;
            string description=!session.IsHost?(hostMode==true?"Хозяин начинает новое лето.":hostMode==false?"Продолжение сохранённого мира.":"Режим выбирает хозяин."):!hasSave?"Сохранения нет. Начнём с нуля.":newSummer?"С нуля. Текущий мир заменится.":"Продолжить сохранённый мир.";
            GUI.Label(new Rect(actionX+4,584,206,35),description,summerHint);
            GUI.enabled=oldEnabled&&session.IsHost&&runner.Profiles.CanStart&&runner.Flow.CanStartCoop;
            string start=!runner.Flow.HostTransportIsReady?"ПОДГОТОВКА…":newSummer?"НАЧАТЬ ЛЕТО":"ПРОДОЛЖИТЬ";
            if(GUI.Button(new Rect(actionX,624,214,42),session.IsHost?start:"ЖДЁМ ХОЗЯИНА",menuButton))pending=()=>Launch(newSummer);
            GUI.enabled=oldEnabled;
            if(GUI.Button(new Rect(actionX,675,214,28),"ПОКИНУТЬ ЛОББИ",lobbyButton))pending=runner.Leave;
        }
        else
        {
            if(active)GUI.Label(new Rect(left,528,bodyWidth,80),"Подключение к хозяину…",menuText);
            else
            {
                LoadCampaignDraft();GUI.Label(new Rect(left,504,bodyWidth,24),"НАЗВАНИЕ КАМПАНИИ",rosterDetail);
                GUI.SetNextControlName("CoopCampaignName");
                campaignDraft=GUI.TextField(new Rect(left,527,bodyWidth,37),campaignDraft,CampaignNameMessages.MaxNameChars,campaignField);
                FieldLine(new Rect(left,565,bodyWidth,1), "CoopCampaignName");
                if(ShowCampaignDays())GUI.Label(new Rect(left,582,bodyWidth,22),CampaignDaysText(),rosterDetail);
                GUI.Label(new Rect(left,626,bodyWidth,46),"До трёх игроков. Приглашай друзей через Steam или подключайся по IP.",connectionHint);
            }
            GUI.enabled=oldEnabled&&!active&&(runner.Lobby==null||!runner.Lobby.Pending);
            if(GUI.Button(new Rect(actionX,516,214,44),"СОЗДАТЬ ЛОББИ",menuButton))pending=()=>{if(connectionMode==0&&runner.Lobby!=null)HostSteam();else Host();};
            GUI.enabled=oldEnabled&&!active;
            if(GUI.Button(new Rect(actionX,575,214,42),"ПОДКЛЮЧИТЬСЯ",menuButton))showConnection=true;
            if(GUI.Button(new Rect(actionX,654,214,38),"НАЗАД",lobbyButton))pending=()=>{ReleaseOriginal();CaptureOriginal();hubOpen=false;};
            GUI.enabled=oldEnabled;
        }
    }

    string FitRosterName(string value,float width)
    {
        if(rosterName.CalcSize(new GUIContent(value)).x<=width)return value;
        while(value.Length>1&&rosterName.CalcSize(new GUIContent(value+"…")).x>width)value=value.Substring(0,value.Length-1);
        return value+"…";
    }

    void DrawConnectionDrawer(float width)
    {
        const float inset=28, gap=20;
        float drawerWidth=Mathf.Min(800,width-96);
        var area=new Rect((width-drawerWidth)*.5f,188,drawerWidth,508);
        Surface(area, new Color(.035f,.04f,.03f,.94f));
        Surface(new Rect(area.x,area.y,area.width,1),new Color(1f,.88f,.16f,.45f));
        float innerWidth=drawerWidth-inset*2;
        GUI.Label(new Rect(area.x+inset,area.y+12,innerWidth-144,42),runner.Active?runner.Session.IsHost?"ПРИГЛАШЕНИЯ":"ЛОББИ":"ИГРА ПО СЕТИ",menuTitle);
        if(GUI.Button(new Rect(area.xMax-inset-128,area.y+10,128,40),"ЗАКРЫТЬ",lobbyButton))showConnection=false;
        float bodyY=area.y+64;
        if(!runner.Active)
        {
            float tabWidth=(innerWidth-gap)*.5f;
            if(GUI.Button(new Rect(area.x+inset,bodyY,tabWidth,42),"STEAM",connectionMode==0?summerSelected:summerOption))
            {connectionMode=0;hubScroll=Vector2.zero;}
            if(GUI.Button(new Rect(area.x+inset+tabWidth+gap,bodyY,tabWidth,42),"IP / LAN",connectionMode==1?summerSelected:summerOption))
            {connectionMode=1;hubScroll=Vector2.zero;}
            bodyY+=56;
        }
        GUILayout.BeginArea(new Rect(area.x+inset,bodyY,innerWidth,area.yMax-bodyY-16));
        hubScroll=GUILayout.BeginScrollView(hubScroll,GUIStyle.none);
        if(runner.Active)
        {
            GUILayout.Label(runner.ConnectionInfo,connectionHint);
            GUILayout.Space(16);
            if(runner.Session.IsHost)
            {
                if(runner.Lobby!=null&&runner.Lobby.Current!=0)DrawMenuInvites();
                else
                {
                    if(localAddresses==null)
                        try{localAddresses=string.Join(", ",Array.ConvertAll(Array.FindAll(Dns.GetHostAddresses(Dns.GetHostName()),a=>a.AddressFamily==AddressFamily.InterNetwork),a=>a.ToString()));}
                        catch(Exception){localAddresses="IPv4 в настройках сети Windows";}
                    GUILayout.Label("АДРЕС ХОЗЯИНА",connectionHint);
                    GUILayout.Label(localAddresses,menuText);
                }
            }
            else GUILayout.Label("Приглашения отправляет хозяин лобби. Отметьте готовность на основном экране.",connectionHint);
        }
        else
        {
            DrawCampaignField(true);
            GUILayout.Space(16);
            if(connectionMode==0)DrawMenuSteam();else DrawMenuIp();
        }
        GUILayout.EndScrollView();GUILayout.EndArea();
    }

    void DrawMenuSteam()
    {
        var lobby=runner.Lobby;
        if(lobby==null){GUILayout.Label("Откройте Steam и запустите игру из библиотеки. Также можно подключиться по IP / LAN.",connectionHint);return;}
        bool enabled=GUI.enabled;GUI.enabled=enabled&&!lobby.Pending;
        if(GUILayout.Button(lobby.Pending?"СОЗДАЁМ ЛОББИ…":"СОЗДАТЬ ЛОББИ ДЛЯ ДРУЗЕЙ",connectionButton,GUILayout.Height(40)))pending=HostSteam;
        GUI.enabled=enabled;
        GUILayout.Space(15);
        GUILayout.BeginHorizontal();GUILayout.Label("ЛОББИ ДРУЗЕЙ",connectionHint);
        if(GUILayout.Button("ОБНОВИТЬ",connectionButton,GUILayout.Width(130),GUILayout.Height(30)))nextSteamRefresh=0;
        GUILayout.EndHorizontal();
        if(Event.current.type==EventType.Layout&&Time.unscaledTime>=nextSteamRefresh){nextSteamRefresh=Time.unscaledTime+3f;lobby.RefreshFriends();}
        if(lobby.FriendLobbies.Count==0)GUILayout.Label("Пока нет открытых лобби. Дождитесь приглашения друга или создайте своё.",connectionHint);
        foreach(var listing in lobby.FriendLobbies)
        {
            GUILayout.Space(8);GUILayout.BeginHorizontal();
            GUILayout.Label((string.IsNullOrEmpty(listing.Title)?"Название не указано":listing.Title)+"   "+listing.Members+" / "+listing.Limit+"\nХозяин: "+listing.Host,menuSmall,GUILayout.MinHeight(44),GUILayout.ExpandWidth(true));
            GUILayout.Space(16);
            GUI.enabled=enabled&&listing.Compatible&&!lobby.Pending;
            if(GUILayout.Button(listing.Compatible?"ВОЙТИ":"ДРУГАЯ ВЕРСИЯ",lobbyButton,GUILayout.Width(196),GUILayout.Height(44))){var id=listing.Id;pending=()=>{ApplyName();runner.JoinSteam(id);};}
            GUI.enabled=enabled;GUILayout.EndHorizontal();
        }
    }

    void DrawMenuInvites()
    {
        var lobby=runner.Lobby;
        if(Event.current.type==EventType.Layout&&Time.unscaledTime>=nextSteamRefresh){nextSteamRefresh=Time.unscaledTime+3f;lobby.RefreshFriends();}
        if(GUILayout.Button("ПРИГЛАСИТЬ ЧЕРЕЗ ОКНО STEAM",connectionButton,GUILayout.Height(40)))pending=runner.Invite;
        GUILayout.Space(14);GUILayout.Label("ДРУЗЬЯ В СЕТИ",connectionHint);
        if(lobby.OnlineFriends.Count==0)GUILayout.Label("Друзей в сети пока нет.",connectionHint);
        bool enabled=GUI.enabled;
        foreach(var friend in lobby.OnlineFriends)
        {
            GUILayout.Space(8);GUILayout.BeginHorizontal();GUILayout.Label(friend.Value,menuSmall,GUILayout.Height(44),GUILayout.ExpandWidth(true));
            GUILayout.Space(16);
            bool sent=invited.Contains(friend.Key);GUI.enabled=enabled&&!sent;
            if(GUILayout.Button(sent?"ПРИГЛАШЁН":"ПРИГЛАСИТЬ",lobbyButton,GUILayout.Width(196),GUILayout.Height(44))){var id=friend.Key;pending=()=>{if(lobby.TryInviteFriend(id))invited.Add(id);};}
            GUI.enabled=enabled;GUILayout.EndHorizontal();
        }
    }

    void DrawMenuIp()
    {
        GUILayout.BeginHorizontal();GUILayout.Label("ПОРТ TCP / UDP",connectionHint,GUILayout.Width(180),GUILayout.Height(44));
        port=GUILayout.TextField(port,5,menuField,GUILayout.Height(44),GUILayout.ExpandWidth(true));
        GUILayout.Space(16);
        if(GUILayout.Button("СОЗДАТЬ ИГРУ",lobbyButton,GUILayout.Width(196),GUILayout.Height(44)))pending=Host;
        GUILayout.EndHorizontal();
        GUILayout.Space(16);GUILayout.Label("IP ХОЗЯИНА",connectionHint);
        GUILayout.BeginHorizontal();address=GUILayout.TextField(address,45,menuField,GUILayout.Height(44),GUILayout.ExpandWidth(true));
        GUILayout.Space(16);
        if(GUILayout.Button("ПОДКЛЮЧИТЬСЯ",lobbyButton,GUILayout.Width(196),GUILayout.Height(44)))pending=Join;
        GUILayout.EndHorizontal();GUILayout.Space(16);
        GUILayout.Label("Для одной сети или VPN укажите IPv4 хозяина. У всех должен быть одинаковый порт. Для внешнего IP нужны доступные TCP и UDP у хозяина.",connectionHint);
    }

    void DrawLobby()
    {
        var session = runner.Session;
        if (session.State != SessionState.Connected)
        { GUILayout.Label("Подключение…", menuText); return; }
        GUILayout.Label(session.IsHost ? "Ваша компания" : "В гостях", menuTitle);
        var profiles = runner.Profiles.Players;
        for (byte i = 0; i < session.Players.Length; i++)
        {
            var player = session.Players[i]; if (player == null) continue;
            var profile = profiles[i];
            GUILayout.Label(player.Name + (i == session.LocalSlot ? " (вы)" : "") + " — " + (profile != null && profile.Ready ? "готов" : "собирается"), menuText);
        }
        GUILayout.Space(12);
        bool ownReady = runner.Profiles.LocalReady;
        if (GUILayout.Button(ownReady ? "НЕ ГОТОВ" : "ГОТОВ", menuButton, GUILayout.Height(49))) pending = () => runner.Profiles.SetReady(!ownReady);
        if (session.IsHost)
        {
            GUI.enabled = runner.Profiles.CanStart && runner.Flow.CanStartCoop;
            if (GUILayout.Button(runner.Flow.HasHostSave ? "СТАРТ • ПРОДОЛЖИТЬ" : "СТАРТ • ЛЕТО 1995", menuButton, GUILayout.Height(58)))
                pending = () => Launch(false);
            if (runner.Flow.HasHostSave && GUILayout.Button("НОВОЕ ЛЕТО 1995", menuButton, GUILayout.Height(42))) pending = () => Launch(true);
            GUI.enabled = true;
            GUILayout.Label(runner.Flow.HostTransportIsReady ? "Старт доступен, когда все готовы. Новая игра откроет штатную карточку персонажа." : "Steam очищает старое соединение. Дождитесь готовности.", menuSmall);
            if (runner.Lobby != null && runner.Lobby.Current != 0) DrawInvites();
            else
            {
                if (localAddresses == null)
                {
                    try { localAddresses = string.Join(", ", Array.ConvertAll(Array.FindAll(Dns.GetHostAddresses(Dns.GetHostName()), a => a.AddressFamily == AddressFamily.InterNetwork), a => a.ToString())); }
                    catch (Exception) { localAddresses = "IPv4 в настройках сети Windows"; }
                }
                GUILayout.Label("Адрес: " + localAddresses + " • порт " + port, menuSmall);
            }
        }
        else GUILayout.Label("Хозяин запустит мир, когда все будут готовы.", menuSmall);
        GUILayout.Space(12);
        if (GUILayout.Button("ВЫЙТИ ИЗ ЛОББИ", menuButton, GUILayout.Height(44))) pending = runner.Leave;
    }

    bool Launch(bool fresh)
    {
        if (!runner.Active || runner.Session == null || !runner.Session.IsHost || !runner.Profiles.CanStart || !runner.Flow.CanStartCoop || !ApplyCampaignName() || !ApplyCampaignStartMode(fresh)) return false;
        ReleaseButtons(); preview?.Dispose(); preview = null; ReleaseOriginal(); RestoreNativeCamera(); launching = true;
        if (runner.Flow.StartCoop(fresh)) return true;
        launching = false; runner.ShowNotice("Не удалось запустить мир. Дождитесь главного меню."); return false;
    }


    void DrawRecovery()
    {
        showRecovery = GUILayout.Toggle(showRecovery, "Вернуть потерянный предмет к себе");
        if (!showRecovery) return;
        GUILayout.Label(runner.Recovery.Notice, dim);
        string search=GUILayout.TextField(recoverySearch,64);
        if (search!=recoverySearch) { recoverySearch=search; nextRecovery=0; }
        if (Event.current.type==EventType.Layout && Time.realtimeSinceStartup>=nextRecovery) { nextRecovery=Time.realtimeSinceStartup+2; recoveryItems=runner.Recovery.List(recoverySearch); }
        recoveryScroll=GUILayout.BeginScrollView(recoveryScroll,GUILayout.Height(160));
        var viewer = GameObject.Find("PLAYER");
        foreach(var item in recoveryItems)
        {
            if(item.Go==null) continue; uint id=item.Id;
            string label=RecoveryNames.Display(item.Go.name);
            if(viewer!=null) label+=" • "+Vector3.Distance(viewer.transform.position,item.Go.transform.position).ToString("0",System.Globalization.CultureInfo.InvariantCulture)+" м";
            if(GUILayout.Button(label)) pending=()=>{runner.Recovery.Request(id);nextRecovery=0;};
        }
        GUILayout.EndScrollView();
        GUILayout.Label("В списке только свободные вещи. Взятые в руки и установленные детали сначала нужно освободить.",dim);
    }

    void DrawInvites()
    {
        var lobby = runner.Lobby;
        if (Event.current.type == EventType.Layout && Time.unscaledTime >= nextSteamRefresh)
        { nextSteamRefresh = Time.unscaledTime + 3f; lobby.RefreshFriends(); }
        GUILayout.Space(6);
        if (GUILayout.Button("Пригласить друга через окно Steam", GUILayout.Height(30))) pending = runner.Invite;
        GUILayout.Label("Друзья в сети", header);
        friendScroll = GUILayout.BeginScrollView(friendScroll, GUILayout.Height(120));
        foreach (var friend in lobby.OnlineFriends)
        {
            GUILayout.BeginHorizontal(); GUILayout.Label(friend.Value);
            var sent = invited.Contains(friend.Key); GUI.enabled = !sent;
            if (GUILayout.Button(sent ? "Отправлено" : "Пригласить", GUILayout.Width(110)))
            { var id = friend.Key; pending = () => { if (lobby.TryInviteFriend(id)) invited.Add(id); }; }
            GUI.enabled = true; GUILayout.EndHorizontal();
        }
        GUILayout.EndScrollView();
    }

    void DrawBackups()
    {
        var show = GUILayout.Toggle(showBackups, " Резервные копии сохранения хозяина");
        if (show != showBackups)
        {
            pending = () => { showBackups = show; backups = runner.Flow.Backups(); restoreAsked = null; };
        }
        if (!showBackups) return;
        backups ??= runner.Flow.Backups();
        if (backups.Length == 0) { GUILayout.Label("Копий пока нет. Они создаются перед совместной игрой.", dim); return; }
        for (var i = 0; i < Math.Min(3, backups.Length); i++)
        {
            var backup = backups[i];
            if (GUILayout.Button("Восстановить " + Path.GetFileName(backup))) pending = () => restoreAsked = backup;
        }
        if (restoreAsked == null) return;
        GUILayout.Label("Заменить текущее сохранение этой копией? Перед заменой тоже будет сделана резервная копия.", notice);
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Восстановить")) { var selected = restoreAsked; pending = () => runner.Flow.Restore(selected); }
        if (GUILayout.Button("Отмена")) pending = () => restoreAsked = null;
        GUILayout.EndHorizontal();
    }
}
