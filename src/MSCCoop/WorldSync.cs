using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using MSCCoop.Net;
using MSCLoader;
using UnityEngine;

namespace MSCCoop;

// The host owns time of day and weather. Clients are moved onto the host's two-hour light block
// through the same WAKEUP event the game uses after sleeping, and onto the host's weather through
// the state the game uses when it loads weather from a save. Sleeping only moves time on the host:
// when the host wakes, every client's world wakes with it, and a client that slept is put back on
// the host's time.
sealed class WorldSync
{
    const double TimeInterval = 1;
    const double WeatherInterval = 1;
    const float MinuteTolerance = 1f;
    const string WeatherEvent = "MSCCOOP_WEATHER";
    const string CrashSitePath = "TRAFFIC/CrashSite";
    const string SpawnCandlesEvent = "SPAWN";
    const int CandleSeed = 1;
    const string WakeEvent = "WAKEUP";

    // Beds, passing out, being knocked out and being arrested all skip time and wake the world.
    static readonly string[] WakeFsms = { "Activate", "BackToHome" };
    static readonly string[] WakeStates = { "Wake up", "Wake up 2" };

    Session session;
    bool ready;
    double nextTime;
    double nextWeather;
    bool hostWoke;
    bool wokeHere;
    readonly HashSet<PlayMakerFSM> wakeHooks = new();
    readonly HashSet<PlayMakerFSM> weatherHooks = new();
    sealed class WeatherAction { public FsmState State; public FsmStateAction Replacement; }
    sealed class WeatherSkip(bool continuous) : FsmStateAction
    { public override void OnEnter() { if (!continuous) Finish(); } }
    readonly Dictionary<FsmStateAction, WeatherAction> guestWeatherActions = new();
    bool weatherReceived;
    PlayMakerFSM rain;
    FsmFloat rainMedium;
    FsmFloat rainHeavy;

    // Voluntary-bed barriers can suppress only their own cancelled/client wake.
    public Func<PlayMakerFSM, bool> NativeWakeAllowed { get; set; }
    public event Action HostWakeApplied;
    public string DebugStatus => "Мир: день=" + (day == null ? 0 : day.Value) +
        "; часы=" + (block == null ? 0 : block.Value) + "; минуты=" + (blockMinutes == null ? 0 : blockMinutes.Value) +
        "; готов=" + ready;

    PlayMakerFSM color;
    PlayMakerFSM clock;
    FsmInt block;
    FsmFloat blockMinutes;
    FsmFloat clockMinutes;
    FsmInt day;

    PlayMakerFSM weather;
    Transform clouds;
    FsmFloat posX;
    FsmFloat posZ;
    FsmFloat rotation;
    FsmInt weatherType;
    FsmInt cloudId;
    FsmFloat thunderForce;
    FsmFloat offset;

    public void Attach(Session newSession)
    {
        if (session != null)
            session.MessageReceived -= OnMessage;
        session = newSession;
        session.MessageReceived += OnMessage;
        nextTime = nextWeather = 0;
        weatherReceived = false;
        if (ready) ConfigureGuestWeather();
        hostWoke = wokeHere = false;
    }

    public void Detach()
    {
        RestoreGuestWeather();
        if (session != null)
            session.MessageReceived -= OnMessage;
        session = null;
        ready = false;
        hostWoke = wokeHere = false;
    }

    public void OnLevelLoaded()
    {
        RestoreGuestWeather();
        weatherReceived = false;
        ready = false;
        hostWoke = wokeHere = false;
        wakeHooks.RemoveWhere(fsm => fsm == null);
        weatherHooks.RemoveWhere(fsm => fsm == null);
    }

    // In mortal mode candles mark where the player last died, each dropped onto whatever lies under a
    // random spot near it. Placing them again from one seed puts them in the same places everywhere.
    static void PlaceCandles()
    {
        var site = GameObject.Find(CrashSitePath);
        var fsm = site == null ? null : site.GetPlayMaker("Candles");
        if (fsm == null || fsm.ActiveStateName != "State 5" && fsm.ActiveStateName != "State 7")
            return;
        var saved = UnityEngine.Random.seed;
        UnityEngine.Random.seed = CandleSeed;
        fsm.SendEvent(SpawnCandlesEvent);
        UnityEngine.Random.seed = saved;
    }

    public void OnGameReady()
    {
        if (session == null)
            return;
        PlaceCandles();
        var sun = GameObject.Find("MAP/SUN/Pivot/SUN");
        var cloudObject = GameObject.Find("MAP/CloudSystem/Clouds");
        if (sun == null || cloudObject == null)
        {
            ModConsole.Error("Кооператив: не найдены объекты солнца и облаков. Время и погода не синхронизируются.");
            return;
        }

        color = sun.GetPlayMaker("Color");
        clock = sun.GetPlayMaker("Clock");
        block = color.FsmVariables.FindFsmInt("Time");
        blockMinutes = color.FsmVariables.FindFsmFloat("Minutes");
        clockMinutes = clock.FsmVariables.FindFsmFloat("Minutes");
        day = PlayMakerGlobals.Instance.Variables.FindFsmInt("GlobalDay");

        weather = cloudObject.GetPlayMaker("Weather");
        clouds = cloudObject.transform;
        var v = weather.FsmVariables;
        posX = v.FindFsmFloat("PosX");
        posZ = v.FindFsmFloat("PosZ");
        rotation = v.FindFsmFloat("Rotation");
        weatherType = v.FindFsmInt("WeatherType");
        cloudId = v.FindFsmInt("WeatherCloudID");
        thunderForce = v.FindFsmFloat("ThunderForce");
        offset = v.FindFsmFloat("Offset");
        if (block == null || blockMinutes == null || clockMinutes == null || day == null || posX == null || posZ == null
            || rotation == null || weatherType == null || cloudId == null || thunderForce == null || offset == null)
        {
            ModConsole.Error("Кооператив: логика времени или погоды изменилась. Их синхронизация недоступна.");
            return;
        }
        if (weatherHooks.Add(weather))
        {
            weather.AddSharedGlobalTransition(WeatherEvent, "Set cloud");
            // The host announces a new weather roll as soon as it happens.
            weather.FsmInject("Move clouds", () => nextWeather = 0, index: 0);
        }
        var rainObject = GameObject.Find("PLAYER/Rain");
        rain = rainObject == null ? null : rainObject.GetPlayMaker("Rain");
        rainMedium = rain == null ? null : rain.FsmVariables.FindFsmFloat("RainMedium");
        rainHeavy = rain == null ? null : rain.FsmVariables.FindFsmFloat("RainHeavy");
        ConfigureGuestWeather();
        HookWakes();
        ready = true;
    }

    void HookWakes()
    {
        foreach (PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM)))
        {
            if (fsm.gameObject.hideFlags != HideFlags.None || System.Array.IndexOf(WakeFsms, fsm.FsmName) < 0 || !wakeHooks.Add(fsm))
                continue;
            foreach (var state in WakeStates)
            {
                if (fsm.GetState(state) != null)
                    fsm.FsmInject(state, () => NotifyNativeWake(fsm), index: 0);
            }
        }
    }

    // Runs just before the wake state moves the clock, so the host sends the new time a frame later.
    public void NotifyNativeWake(PlayMakerFSM fsm)
    {
        if (session == null || (NativeWakeAllowed != null && !NativeWakeAllowed(fsm)))
            return;
        if (session.IsHost)
            hostWoke = true;
        else
            wokeHere = true;
    }

    // The game broadcasts WAKEUP to every FSM after a sleep. The player's own ones (drunkenness, the
    // bladder, the wanted level) only wake for whoever slept.
    static void WakeWorld()
    {
        foreach (var fsm in new List<PlayMakerFSM>(PlayMakerFSM.FsmList))
        {
            if (fsm != null && fsm.transform.root.name != "PLAYER" && fsm.gameObject.name != "PlayerWanted")
                fsm.SendEvent(WakeEvent);
        }
    }

    public void Update()
    {
        if (!ready || session == null || !session.IsHost || session.State != SessionState.Connected)
            return;
        var now = session.Now;
        if (now >= nextTime || hostWoke)
        {
            nextTime = now + TimeInterval;
            var woke = hostWoke;
            var w = session.BeginMessage(woke ? MessageType.WorldWake : MessageType.WorldTime);
            hostWoke = false;
            w.WriteUInt((uint)day.Value);
            w.WriteByte((byte)block.Value);
            w.WriteFloat(blockMinutes.Value);
            w.WriteFloat(clockMinutes.Value);
            session.Broadcast(Channel.Control);
            if (woke)
                HostWakeApplied?.Invoke();
        }
        if (now >= nextWeather)
        {
            nextWeather = now + WeatherInterval;
            var w = session.BeginMessage(MessageType.WorldWeather);
            w.WriteFloat(posX.Value);
            w.WriteFloat(posZ.Value);
            w.WriteFloat(rotation.Value);
            w.WriteByte((byte)weatherType.Value);
            w.WriteByte((byte)cloudId.Value);
            w.WriteFloat(thunderForce.Value);
            w.WriteFloat(offset.Value);
            w.WriteFloat(rainMedium == null ? 0.5f : rainMedium.Value);
            w.WriteFloat(rainHeavy == null ? 0.8f : rainHeavy.Value);
            session.Broadcast(Channel.Control);
        }
    }

    void OnMessage(Connection from, MessageType type, BitReader r)
    {
        if (session == null || session.IsHost || from == null || !from.Established || from != session.HostConnection)
            return;
        switch (type)
        {
            case MessageType.WorldTime:
            case MessageType.WorldWake:
                var hostDay = (int)r.ReadUInt();
                var hostBlock = r.ReadByte();
                var hostBlockMinutes = r.ReadFloat();
                var hostClockMinutes = r.ReadFloat();
                if (!r.Overflow && ready && hostDay >= 0 && hostDay <= 100000 && hostBlock <= 24 &&
                    Finite(hostBlockMinutes) && Finite(hostClockMinutes) && hostBlockMinutes >= 0 && hostBlockMinutes <= 120 &&
                    hostClockMinutes >= 0 && hostClockMinutes <= 120)
                    ApplyTime(hostDay, hostBlock, hostBlockMinutes, hostClockMinutes, type == MessageType.WorldWake);
                break;
            case MessageType.WorldWeather:
                var x = r.ReadFloat();
                var z = r.ReadFloat();
                var rot = r.ReadFloat();
                var kind = r.ReadByte();
                var cloud = r.ReadByte();
                var thunder = r.ReadFloat();
                var off = r.ReadFloat();
                var medium = r.ReadFloat();
                var heavy = r.ReadFloat();
                if (!r.Overflow && ready && ValidWeather(x, z, rot, kind, cloud, thunder, off, medium, heavy))
                    ApplyWeather(x, z, rot, kind, cloud, thunder, off, medium, heavy);
                break;
        }
    }

    void ApplyTime(int hostDay, int hostBlock, float hostBlockMinutes, float hostClockMinutes, bool woke)
    {
        day.Value = hostDay;
        if (block.Value != hostBlock || woke)
        {
            block.Value = hostBlock;
            if (woke || wokeHere)
            {
                WakeWorld();
            }
            else
            {
                color.SendEvent(WakeEvent);
                clock.SendEvent(WakeEvent);
            }
        }
        wokeHere = false;
        if (woke || Mathf.Abs(blockMinutes.Value - hostBlockMinutes) > MinuteTolerance ||
            Mathf.Abs(clockMinutes.Value - hostClockMinutes) > MinuteTolerance)
        {
            blockMinutes.Value = hostBlockMinutes;
            clockMinutes.Value = hostClockMinutes;
        }
        if (woke)
            HostWakeApplied?.Invoke();
    }

    static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    static bool ValidWeather(float x, float z, float rot, int kind, int cloud, float thunder, float off, float medium, float heavy)
    {
        return Finite(x) && Mathf.Abs(x) <= 100000 && Finite(z) && Mathf.Abs(z) <= 100000 &&
            Finite(rot) && rot >= 0 && rot <= 360 && kind >= 0 && kind <= 2 && cloud >= 0 && cloud <= 6 &&
            Finite(thunder) && thunder >= 0 && thunder <= 1000 && Finite(off) && Mathf.Abs(off) <= 1000000 &&
            Finite(medium) && medium >= 0 && medium <= 1 && Finite(heavy) && heavy >= 0 && heavy <= 1;
    }

    void RestoreGuestWeather()
    {
        foreach (var pair in guestWeatherActions)
        {
            var state = pair.Value.State; var replacement = pair.Value.Replacement;
            var actions = (FsmStateAction[])state.Actions.Clone();
            for (int i = 0; i < actions.Length; i++) if (actions[i] == replacement) actions[i] = pair.Key;
            int at = state.ActiveActions.IndexOf(replacement);
            if (at >= 0) { pair.Key.Active = replacement.Active; pair.Key.Entered = replacement.Entered; pair.Key.Finished = replacement.Finished; state.ActiveActions[at] = pair.Key; }
            state.Actions = actions;
        }
        guestWeatherActions.Clear();
    }

    void GuardGuestAction(PlayMakerFSM fsm, string stateName, int index, string actionName)
    {
        var state = fsm == null ? null : fsm.GetState(stateName);
        if (state == null || state.Actions == null || index >= state.Actions.Length ||
            state.Actions[index].GetType().Name != actionName)
        {
            ModConsole.Warning("Кооператив: неизвестная логика погоды: " + stateName + "/" + actionName);
            return;
        }
        var action = state.Actions[index];
        if (guestWeatherActions.ContainsKey(action)) return;
        var replacement = new WeatherSkip(actionName == "FloatCompare") { Enabled = action.Enabled, Active = action.Active, Entered = action.Entered, Finished = action.Finished };
        replacement.Init(state);
        var actions = (FsmStateAction[])state.Actions.Clone(); actions[index] = replacement; state.Actions = actions;
        int at = state.ActiveActions.IndexOf(action); if (at >= 0) state.ActiveActions[at] = replacement;
        guestWeatherActions.Add(action, new WeatherAction { State = state, Replacement = replacement });
    }

    void ConfigureGuestWeather()
    {
        RestoreGuestWeather();
        if (session == null || session.IsHost) return;
        // Keep native cloud movement, material shading, local roof checks and rain effects.
        // Only the host rolls a new cloud cycle or random storm/rain strength.
        GuardGuestAction(weather, "Move clouds", 4, "FloatCompare");
        GuardGuestAction(weather, "Thunder", 0, "RandomFloat");
        if (rain != null)
        {
            GuardGuestAction(rain, "No rain", 6, "RandomFloat");
            GuardGuestAction(rain, "No rain", 7, "RandomFloat");
        }
    }

    void ApplyWeather(float x, float z, float rot, int kind, int cloud, float thunder, float off, float medium, float heavy)
    {
        bool changed = !weatherReceived || weatherType.Value != kind || cloudId.Value != cloud;
        weatherReceived = true;
        posX.Value = x;
        posZ.Value = z;
        rotation.Value = rot;
        weatherType.Value = kind;
        cloudId.Value = cloud;
        thunderForce.Value = thunder;
        offset.Value = off;
        if (rainMedium != null) rainMedium.Value = medium;
        if (rainHeavy != null) rainHeavy.Value = heavy;
        // Even a cloud of the same type can move in Z or turn; update its actual transform.
        clouds.position = new Vector3(x, clouds.position.y, z);
        clouds.rotation = Quaternion.Euler(0, rot, 0);
        if (changed) weather.SendEvent(WeatherEvent);
    }

    public void Dump(System.IO.TextWriter writer)
    {
        writer.WriteLine("ready\tstate\ttype\tcloud\tx\tz\trotation\tthunder\toffset\tactualX\tactualZ\trainState\trainYes\tcloudYes\trainEmission\trainMedium\trainHeavy\tguardedActions");
        if (!ready) return;
        writer.WriteLine(ready + "\t" + weather.ActiveStateName + "\t" + weatherType.Value + "\t" + cloudId.Value + "\t" +
            posX.Value + "\t" + posZ.Value + "\t" + rotation.Value + "\t" + thunderForce.Value + "\t" + offset.Value + "\t" +
            clouds.position.x + "\t" + clouds.position.z + "\t" + (rain == null ? "" : rain.ActiveStateName) + "\t" +
            (rain == null ? "" : Convert.ToString(rain.FsmVariables.FindFsmBool("RainYes")?.Value)) + "\t" +
            (rain == null ? "" : Convert.ToString(rain.FsmVariables.FindFsmBool("CloudYes")?.Value)) + "\t" +
            (rain == null ? "" : Convert.ToString(rain.FsmVariables.FindFsmFloat("RainEmission")?.Value)) + "\t" +
            (rainMedium == null ? 0 : rainMedium.Value) + "\t" + (rainHeavy == null ? 0 : rainHeavy.Value) + "\t" + guestWeatherActions.Count);
    }

}
