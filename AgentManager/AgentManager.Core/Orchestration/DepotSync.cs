using System.Text.Json;
using AgentManager.Core.Accounts;
using AgentManager.Core.Windows;
using AgentManager.Core.Transcripts;

namespace AgentManager.Core.Orchestration;

public sealed record DepotChange(int Change, string Who, DateTimeOffset At, string Description);

/// <summary>How far the workspace is behind the depot, from <c>.claude/scripts/tools/sync.py --check</c> (a sync preview, read-only).</summary>
public sealed record BehindReport(int Have, int Head, int Files, int Content, int Code, int Changes, IReadOnlyList<DepotChange> Recent, string? Error, int Resolves = 0)
{
    public bool IsBehind => Error is null && Files > 0;

    /// <summary>Nothing to sync and nothing waiting for a resolve: a failed sync was finished some other way, so its red bar goes.</summary>
    public bool IsClear => Error is null && Files == 0 && Resolves == 0;

    /// <summary>How far behind, in the sync question's one line: changes when p4 named them, else files.</summary>
    public string BehindWords => Changes > 0 ? $"{Changes} {(Changes == 1 ? "CHANGE" : "CHANGES")}" : $"{Files} {(Files == 1 ? "FILE" : "FILES")}";

    public static BehindReport Failed(string why) => new(0, 0, 0, 0, 0, 0, [], why);
}

/// <summary>
/// The workspace's p4 side as the manager sees it: how far it is behind (<c>.claude/scripts/tools/sync.py --check</c>, read-only) and the progress file a sync
/// writes. The manager never syncs: its Sync buttons hand the sync to MASTER AGENT (<see cref="SyncHandOff"/>).
/// </summary>
public static class DepotSync
{
    public static readonly string SCRIPT = Path.Combine(".claude", "scripts", "tools", "sync.py");

    public static readonly string PROGRESS_FILE = Path.Combine("progress", "sync.json");

    /// <summary>A project without the sync script is not under Perforce: nothing is behind, so nothing asks about syncing.</summary>
    private static readonly BehindReport NOT_A_DEPOT = new(0, 0, 0, 0, 0, 0, [], null);

    private static readonly TimeSpan CHECK_TIMEOUT = TimeSpan.FromSeconds(45);

    public static string ProjectRoot(string stateDir) => Path.GetFullPath(Path.Combine(stateDir, "..", ".."));

    public static BehindReport Check(string stateDir, EditorLaunch.Runner run)
    {
        var root = ProjectRoot(stateDir);
        if (!File.Exists(Path.Combine(root, SCRIPT)))
        {
            return NOT_A_DEPOT;
        }

        var result = run("python", [Path.Combine(root, SCRIPT), "--check"], root, CHECK_TIMEOUT);
        var line = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault(l => l.StartsWith('{'));
        return line is null ? BehindReport.Failed("p4 check said " + Json.OneLine(result.Output, 200)) : ParseCheck(line);
    }

    public static BehindReport ParseCheck(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.Str("error") is { Length: > 0 } error)
            {
                return BehindReport.Failed(error);
            }

            var recent = root.Items("recent").Select(c => new DepotChange((int)c.Num("change"), c.Str("who") ?? "", Json.FromUnixSeconds(c.Real("time")), c.Str("desc") ?? "")).ToArray();
            return new BehindReport((int)root.Num("have"), (int)root.Num("head"), (int)root.Num("files"), (int)root.Num("content"), (int)root.Num("code"), (int)root.Num("changes"), recent, null,
                (int)root.Num("resolves"));
        }
        catch (JsonException exception)
        {
            return BehindReport.Failed("unreadable p4 check: " + exception.Message);
        }
    }

    /// <summary>
    /// The progress file <c>sync.py</c> rewrites after each batch; a run whose process has gone without saying how it ended failed. A failure's
    /// line is <c>sync.py</c>'s <c>summary</c> as it wrote it, one short sentence naming the file.
    /// </summary>
    public static LaneProgress? ReadProgress(string json, Func<int, bool> isAlive, DateTimeOffset now)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var started = Json.FromUnixSeconds(root.Real("startedAt"));
            var ended = root.Real("endedAt") > 0 ? Json.FromUnixSeconds(root.Real("endedAt")) : (DateTimeOffset?)null;
            var state = root.Str("state") ?? "";
            var outcome = state switch
            {
                "succeeded" => ProgressOutcome.Succeeded,
                "failed" => ProgressOutcome.Failed,
                _ => ProgressOutcome.Running,
            };
            string? detail = root.Str("summary");
            if (outcome == ProgressOutcome.Running && !isAlive((int)root.Num("pid")))
            {
                outcome = ProgressOutcome.Failed;
                ended = Json.FromUnixSeconds(root.Real("updatedAt"));
                detail = "The sync stopped before it finished.";
            }
            else if (outcome == ProgressOutcome.Succeeded && root.Num("resolves") > 0)
            {
                outcome = ProgressOutcome.Failed;
            }

            var what = root.Flag("codeOnly") ? "p4 sync · code and docs (content waits for the editor to close)" : "p4 sync";
            var current = root.Str("current") is { Length: > 0 } file ? file : null;
            return new LaneProgress(ProgressKind.Sync, what, root.Str("by"), (int)root.Num("done"), (int)root.Num("total"), current, started, ended, outcome, detail,
                "sync:" + started.ToUnixTimeMilliseconds());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The answers to the header button's sync prompt.</summary>
public enum SyncLaunchChoice
{
    Cancel,
    LaunchOnly,
    SyncAndLaunch,
}
