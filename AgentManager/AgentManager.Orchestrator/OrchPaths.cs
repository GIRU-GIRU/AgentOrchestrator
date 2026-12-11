using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

/// <summary>PROJECT and STATE_DIR and the files in it, joined the way os.path.join joins them.</summary>
public sealed class OrchPaths
{
    public OrchPaths(string project, string stateDir, string? claudeSessionsDir = null, string? ubtLogDir = null, OrchProject? info = null)
    {
        Project = project;
        Info = info ?? OrchProject.Find(project, Environment.GetEnvironmentVariable);
        StateDir = stateDir;
        ClaudeSessionsDir = claudeSessionsDir ?? PyPath.Join(ExpandUser("~"), ".claude", "sessions");
        UbtLogDir = ubtLogDir ?? PyPath.Join(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "UnrealBuildTool");
    }

    public string Project { get; }

    /// <summary>The project file and every name derived from it (find_uproject / use_project).</summary>
    public OrchProject Info { get; }

    public string StateDir { get; }

    /// <summary>Claude Code's own session registry (CLAUDE_SESSIONS_DIR): one &lt;pid&gt;.json per running Claude process.</summary>
    public string ClaudeSessionsDir { get; }

    /// <summary>Where UnrealBuildTool writes Log.txt and rotates it to Log-backup-*.txt (UBT_LOG_DIR).</summary>
    public string UbtLogDir { get; }

    public string DbPath => PyPath.Join(StateDir, "orch.db");

    public string MirrorPath => PyPath.Join(StateDir, "orch-mirror.json");

    public string StatusPath => PyPath.Join(StateDir, "orch-status.json");

    public string EventsPath => PyPath.Join(StateDir, "orch-events.log");

    public string HookFieldsPath => PyPath.Join(StateDir, "orch-hook-fields.log");

    public string ResumeDir => PyPath.Join(StateDir, "resume");

    /// <summary>What an editor's own plugin says about its PIE (FOrchestratorStatus::ReportPieState).</summary>
    public string EditorReportPath(long pid)
    {
        return PyPath.Join(StateDir, "editors", pid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json");
    }

    /// <summary>
    /// orch.py's PROJECT is three folders above the script. The exe can live anywhere, so PROJECT is the nearest folder
    /// above the exe, then above the working directory, that holds .claude/scripts/orch; the working directory if none does.
    /// </summary>
    public static OrchPaths Resolve(OrchEnvironment env)
    {
        var project = FindProject(Path.GetDirectoryName(env.ExecutablePath)) ?? FindProject(Directory.GetCurrentDirectory())
            ?? PyPath.AbsPath(Directory.GetCurrentDirectory());
        var state = env.GetEnv("ORCH_STATE");
        var config = env.GetEnv("CLAUDE_CONFIG_DIR");
        var claudeDir = string.IsNullOrEmpty(config) ? PyPath.Join(ExpandUser("~", env), ".claude") : config;
        return new OrchPaths(project, string.IsNullOrEmpty(state) ? PyPath.Join(project, "Saved", "Orchestration") : state, PyPath.Join(claudeDir, "sessions"), null,
            OrchProject.Find(project, env.GetEnv));
    }

    /// <summary>os.path.expanduser('~') on Windows: USERPROFILE, else HOMEDRIVE + HOMEPATH, else '~' unchanged.</summary>
    private static string ExpandUser(string path, OrchEnvironment? env = null)
    {
        var profile = env is null ? Environment.GetEnvironmentVariable("USERPROFILE") : env.GetEnv("USERPROFILE");
        if (!string.IsNullOrEmpty(profile))
        {
            return profile;
        }
        var drive = env is null ? Environment.GetEnvironmentVariable("HOMEDRIVE") : env.GetEnv("HOMEDRIVE");
        var home = env is null ? Environment.GetEnvironmentVariable("HOMEPATH") : env.GetEnv("HOMEPATH");
        return string.IsNullOrEmpty(home) ? path : PyPath.Join(drive ?? "", home);
    }

    private static string? FindProject(string? start)
    {
        for (var dir = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".claude", "scripts", "orch")))
            {
                return PyPath.AbsPath(dir.FullName);
            }
        }
        return null;
    }
}
