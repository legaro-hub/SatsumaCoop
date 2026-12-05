using System;
using System.Globalization;
using System.Net;
using MSCCoop.Net;
using MSCLoader;
using Steamworks;
using UnityEngine;

namespace MSCCoop;

public class CoopMod : Mod
{
    public override string ID => "SatsumaCoop";
    public override string Name => "Сатсума: кооператив";
    public override string Version => BuildIdentity.Version;
    public override string Author => "Адаптация ИИ; Dook'Aleys; Говяжья Голова";
    public override Game SupportedGames => Game.MySummerCar;
    public override string Description => ModInformation.Summary + "\nDiscord: " + ModInformation.DiscordUrl + "\nGitHub: " + ModInformation.GitHubUrl;

    NetRunner runner;
    bool commandAdded;

    public override void ModSetup()
    {
        if (!NativeMscUnloaderBoundGuard0316.Install())
            ModConsole.Warning("Кооператив: исправление выгрузчика не применено: " + NativeMscUnloaderBoundGuard0316.Status);
        SetupFunction(Setup.OnMenuLoad, Init);
        SetupFunction(Setup.PostLoad, () => { if (runner != null) runner.OnGameReady(); });
        SetupFunction(Setup.OnModDisabled, Disable);
        SetupFunction(Setup.OnModEnabled, () => { if (Application.loadedLevelName == "MainMenu") Init(); });
    }

    void Disable()
    {
        if (runner == null) return;
        runner.ShutdownMod();
        UnityEngine.Object.Destroy(runner.gameObject);
        runner = null;
    }

    void Init()
    {
        ModInformation.Install();
        if (runner != null)
            return;
        var go = new GameObject("MSCCoop");
        UnityEngine.Object.DontDestroyOnLoad(go);
        runner = go.AddComponent<NetRunner>();
        runner.Init(Version, ModLoader.GetModSettingsFolder(this));
        // Console commands outlive the runner, which is recreated on every return to the menu.
        if (commandAdded)
            return;
        commandAdded = true;
        ConsoleCommand.Add(new CoopCommand(() => runner));
    }
}

class CoopCommand(Func<NetRunner> current) : ConsoleCommand
{
    public override string Name => "coop";

    public override string Help =>
        "Создать: coop host lan [порт]. Подключиться: coop join lan IPv4 [порт]. Выйти: coop leave. " +
        "Меню: F8 или coop ui. Состояние: coop dump. Версия: coop version.";

    public override void Run(string[] rawArgs)
    {
        var runner = current();
        var args = Array.FindAll(rawArgs, a => a.Length > 0);
        var verb = args.Length > 0 ? args[0] : "";
        var lan = args.Length > 1 && args[1] == "lan";
        switch (verb)
        {
            case "host" when lan:
                runner.HostLan(Port(args, 2));
                break;
            case "host":
                runner.HostLan(LanTransport.DefaultPort);
                break;
            case "join" when lan && args.Length > 2 && IPAddress.TryParse(args[2], out var address):
                runner.JoinLan(address, Port(args, 3));
                break;
            case "invite":
                runner.Invite();
                break;
            case "leave":
                runner.Leave();
                break;
            case "sim" when args.Length == 4:
                runner.SetSimulation(Number(args[1]), Number(args[2]), Number(args[3]));
                break;
            case "ui":
            case "overlay":
                runner.ToggleOverlay();
                break;
            case "dump":
                runner.Dump();
                break;
            case "version":
                runner.PrintVersion();
                break;
            case "log" when args.Length > 1:
                runner.SetLogging(args[1] == "on");
                break;
            default:
                ModConsole.Print(Help);
                break;
        }
    }

    static int Port(string[] args, int index) =>
        args.Length > index && int.TryParse(args[index], out var port) ? port : LanTransport.DefaultPort;

    static double Number(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
