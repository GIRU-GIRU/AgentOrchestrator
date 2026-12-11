using System.Reflection;
using System.Windows;
using AgentManager.Core;
using AgentManager.Core.Diagnostics;
using AgentManager.Core.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentManager.App;

public partial class App : Application
{
    /// <summary>Capped, Chromium waits on vsync and queues frames, so a dragged card lags the pointer by about a frame more than uncapped. It still draws only when something changes, so a still canvas costs the same.</summary>
    private const string BROWSER_ARGUMENTS = "--disable-frame-rate-limit";

    /// <summary>Only one manager acts for the user: it moves the logins (two would both switch, and both restart Codex's daemon), serves the sfx exports and starts project agents from the SFX recorder. A <c>--screenshot</c> run never asks for it, so it cannot keep the user's copy from having it.</summary>
    private const string USER_COPY = "AgentManager.UserCopy.";

    private ServiceProvider? services;

    private AgentManager.Core.Sfx.SfxExportServer? sfxExportServer;

    private Mutex? userCopy;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetEnvironmentVariable("AGENTMANAGER_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentManager");
        var claudeDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(home, ".claude");
        var codexDir = Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex");

        AppLog.Configure(Path.Combine(appData, "logs"));
        AppLog.Tag = e.Args.Contains("--screenshot") ? $"(screenshot pid {Environment.ProcessId}) " : "";
        AppLog.Info("app", $"start {Assembly.GetExecutingAssembly().GetName().Version} pid {Environment.ProcessId} · {Environment.ProcessPath} {string.Join(' ', e.Args)}");
        var forgotten = AgentManager.Core.Windows.Launcher.ForgetAgentSession();
        if (forgotten.Count > 0)
        {
            AppLog.Warn("app", "started from inside an agent session; dropped its variables so they don't reach resumed agents: " + string.Join(", ", forgotten));
        }
        DispatcherUnhandledException += (_, args) => AppLog.Error("app", "unhandled exception on the UI thread", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => AppLog.Error("app", "unhandled exception", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => AppLog.Error("app", "unobserved task exception", args.Exception);
        var store = ManagerStore.Load(Path.Combine(appData, "state.json"));
        var skin = Skins.Of(store.Settings.Skin);
        Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "FF" + skin.Ground.TrimStart('#'));
        Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", $"{Environment.GetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS")} {BROWSER_ARGUMENTS}".Trim());

        var collection = new ServiceCollection();
        collection.AddWpfBlazorWebView();
#if DEBUG
        collection.AddBlazorWebViewDeveloperTools();
#endif
        collection.AddLogging(logging => logging.AddProvider(new AppLogProvider()));
        collection.AddSingleton(store);
        var hasScratchData = Environment.GetEnvironmentVariable("AGENTMANAGER_DATA") is not null;
        var isTestAskingForMasterAgent = Environment.GetEnvironmentVariable("AGENTMANAGER_MASTER_AGENT") == "1";
        var masterAgent = new MasterAgentSetup(Path.Combine(AppContext.BaseDirectory, MasterAgent.PROMPT_FOLDER, MasterAgent.PROMPT_FILE), MasterAgent.MayStartItself(e.Args.Contains("--screenshot"), hasScratchData, isTestAskingForMasterAgent), Path.Combine(appData, MasterAgent.PROMPT_FOLDER));
        collection.AddSingleton(provider => new AgentHub(provider.GetRequiredService<ManagerStore>(), claudeDir, codexDir, Path.Combine(appData, "live.json"), AgentManager.Core.Windows.LogonSession.LogonAt(), masterAgent, provider.GetRequiredService<AgentManager.Core.Accounts.AccountGuard>(),
            mayCheckDepot: (!e.Args.Contains("--screenshot") && !hasScratchData) || Environment.GetEnvironmentVariable("AGENTMANAGER_DEPOT_CHECK") == "1",
            antigravityDir: AgentManager.Core.Antigravity.AntigravitySource.DefaultDirectory()));
        collection.AddSingleton(new AgentManager.Core.Accounts.ClaudeAccounts(claudeDir, AgentManager.Core.Accounts.ClaudeAccounts.ConfigPathFor(claudeDir), Path.Combine(appData, "accounts"), script => AgentManager.Core.Windows.Launcher.EndWhatScriptRuns(script), AgentManager.Core.Windows.Launcher.IsScriptRunning));
        collection.AddSingleton(new AgentManager.Core.Accounts.CodexAccounts(codexDir, Path.Combine(appData, "accounts", "codex"), AgentManager.Core.Windows.Launcher.IsScriptRunning));
        var isTestAskingForAutoSwitch = Environment.GetEnvironmentVariable("AGENTMANAGER_AUTOSWITCH") == "1";
        var mayMoveLogins = isTestAskingForAutoSwitch || (!e.Args.Contains("--screenshot") && !hasScratchData);
        var isOnlyManager = false;
        if (mayMoveLogins)
        {
            userCopy = new Mutex(true, USER_COPY + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(claudeDir + "|" + codexDir))), out isOnlyManager);
        }

        collection.AddSingleton(provider => new AgentManager.Core.Accounts.AccountGuard(provider.GetRequiredService<ManagerStore>(), provider.GetRequiredService<AgentManager.Core.Accounts.ClaudeAccounts>(), provider.GetRequiredService<AgentManager.Core.Accounts.CodexAccounts>(), new AgentManager.Core.Accounts.AccountSystem(), mayMoveLogins && isOnlyManager, AgentManager.Core.Windows.Launcher.AgentCommand(AgentManager.Core.Model.AgentKind.Codex).Trim('"'), fetcher: new AgentManager.Core.Accounts.HttpUsageFetcher()));
        collection.AddSingleton<Desktop>();
        collection.AddSingleton(new AgentManager.Core.Notes.NotesStore(Path.Combine(appData, "notes")));
        var recordings = new AgentManager.Core.Sfx.RecordingsStore(Path.Combine(appData, "recordings"));
        collection.AddSingleton(recordings);
        collection.AddSingleton<SfxRecorderLink>();

        // A project agent started from the SFX recorder: only the user's own copy starts one.
        var mayActForUser = !e.Args.Contains("--screenshot") && !hasScratchData && isOnlyManager;
        collection.AddSingleton(provider => new AgentManager.Core.Sfx.SfxGameHandoff(recordings.HandoffsDirectory, () => provider.GetRequiredService<AgentHub>().DefaultFolder(), AgentManager.Core.Windows.Launcher.AgentCommand(AgentManager.Core.Model.AgentKind.Claude), mayActForUser));
        var sfxAgent = new AgentManager.Core.Sfx.SfxAgent(Path.Combine(appData, "SfxAgent"), Path.Combine(AppContext.BaseDirectory, "SfxAgent", "sfx-agent-skill.md"), AgentManager.Core.Windows.Launcher.AgentCommand(AgentManager.Core.Model.AgentKind.Claude).Trim('"'));
        collection.AddSingleton(sfxAgent);
        // The export service behind the sfx MCP tools: the user's own copy serves it, or a test run that names its own pipe.
        var sfxRenderer = new SfxPageRenderer();
        collection.AddSingleton(sfxRenderer);
        collection.AddSingleton(provider => new AgentManager.Core.Sfx.SfxExporter(recordings, sfxRenderer));
        var servesSfxExports = mayActForUser || Environment.GetEnvironmentVariable("AGENTMANAGER_SFX_PIPE") is { Length: > 0 };
        collection.AddSingleton(new AgentManager.Core.Sfx.SfxAsking(recordings, sfxAgent.AskAsync));
        services = collection.BuildServiceProvider();
        services.GetRequiredService<AgentHub>().IgnoreClaudeSessionsIn(sfxAgent.WorkFolder);
        services.GetRequiredService<AgentHub>().Start();
        if (servesSfxExports)
        {
            sfxExportServer = new AgentManager.Core.Sfx.SfxExportServer(services.GetRequiredService<AgentManager.Core.Sfx.SfxExporter>(), AgentManager.Core.Sfx.SfxExportServer.DefaultPipeName);
            sfxExportServer.Start();
        }

        SessionEnding += (_, args) => services?.GetRequiredService<AgentHub>().FreezeOpenWindows($"Windows is ending the session ({args.ReasonSessionEnding})");

        var window = new MainWindow(services, ScreenshotRequest.From(e.Args));
        window.Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(skin.Ground));
        MainWindow = window;
        SkinIcon.MayPointShortcuts = mayActForUser;
        SkinIcon.Apply(skin);
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Info("app", $"exit code {e.ApplicationExitCode}");
        sfxExportServer?.Dispose();
        services?.GetService<AgentManager.Core.Notes.NotesStore>()?.Dispose();
        services?.GetService<AgentHub>()?.Dispose();
        services?.Dispose();
        userCopy?.Dispose();
        base.OnExit(e);
    }
}
