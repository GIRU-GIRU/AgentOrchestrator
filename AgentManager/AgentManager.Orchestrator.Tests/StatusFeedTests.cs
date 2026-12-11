using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentManager.Core.Orchestration;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// orch-status.json (write_status, orch.py 1341-1389) is a contract with the editor's orchestrator panel and Agent Manager's
/// StatusFeed.Parse. The same steps run through orch.py gave the golden feeds: every field name, its place, its JSON type
/// (an int and a float are told apart, as json.dumps writes them) and its value must match.
/// </summary>
public sealed partial class StatusFeedTests : IDisposable
{
    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    [Fact]
    public void TheFeedMatchesOrchPyWhileTheUserHoldsTheEditorAndAfterTheRelease()
    {
        var (held, released) = RunScenario();

        Assert.Equal(Signature(PyJson.Loads(PythonGoldens.FEED_HELD)), Signature(PyJson.Loads(held)));
        Assert.Equal(PythonGoldens.FEED_HELD, held);
        Assert.Equal(Signature(PyJson.Loads(PythonGoldens.FEED_RELEASED)), Signature(PyJson.Loads(released)));
        Assert.Equal(PythonGoldens.FEED_RELEASED, released);
    }

    [Fact]
    public void AgentManagerReadsTheFeedThePortWrites()
    {
        RunScenario(releaseAfter: false);
        using var document = JsonDocument.Parse(File.ReadAllText(h.Paths.StatusPath));
        var feed = StatusFeed.Parse(document.RootElement);

        Assert.True(feed.DaemonAlive);
        Assert.True(feed.HoldOn);
        Assert.Equal("tester", feed.HoldBy);
        Assert.Equal("tuning", feed.HoldReason);
        Assert.Equal(new[] { OrchHarness.Owner(100), OrchHarness.Owner(200) }, feed.Paused);
        Assert.Equal("Menu fix", feed.Lane!.Title);
        Assert.Equal("X", feed.Lane.Lane);
        Assert.Equal(1, feed.Queue.Single().Position);
        Assert.Equal(new[] { "working", "busy", "busy" }, feed.Agents.Select(a => a.State));
        Assert.Equal("Bash", feed.Agents[2].OpenTool);
        Assert.Equal("Fix the thing", feed.Tasks[0].Title);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_900_000_017), feed.GeneratedAt);
    }

    /// <summary>The steps the goldens' generator ran through orch.py, one for one.</summary>
    private (string Held, string Released) RunScenario(bool releaseAfter = true)
    {
        h.RunHook(100, "UserPromptSubmit", new PyDict { ["prompt"] = "fix the menu", ["session_id"] = "s100", ["session_title"] = "Menu fix", ["cwd"] = @"C:\x" });
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: verify menu", "--wait", "0");
        h.Advance(7);
        h.Env.Proc(201, 200, "bash.exe");
        h.Cli(200, "acquire", "--kind", "Build", "--purpose", "B: build", "--wait", "0");
        h.Advance(5);
        h.RunHook(300, "PreToolUse", new PyDict
        {
            ["tool_name"] = "Bash", ["tool_input"] = new PyDict { ["command"] = "grep -rn foo Source" }, ["session_id"] = "s300", ["transcript_path"] = "",
        });
        h.Cli(300, "task", "start", "Fix the thing", "--next", "build");
        h.Advance(3);
        h.Env.Proc(400, 1, "claude.exe");
        h.RunHook(400, "UserPromptSubmit", new PyDict { ["prompt"] = "gone", ["session_id"] = "s400" });
        h.Cli(400, "task", "start", "Left over");
        h.Env.Kill(400);
        h.Env.Proc(700, 1, "unrealeditor.exe", null, @"UnrealEditor.exe C:\x\MyGame.uproject");
        h.Env.Proc(710, 1, "unrealeditor.exe", null, @"UnrealEditor.exe C:\x\MyGame.uproject -nullrhi");
        h.Cli(null, "hold", "on", "--reason", "tuning", "--source", "editor", "--by", "tester");
        h.Env.Proc(800, 1, "dotnet.exe", (long)((h.Env.Clock - 30) * 1e7) + Orchestrator.DOTNET_TICKS_AT_UNIX_EPOCH, "dotnet UnrealBuildTool.dll MyGameEditor Win64 Development");
        using var db = h.Orch.connect();
        db.Tx(() =>
        {
            db.MetaSet("pie_probe", PyJson.Dumps(new PyDict { ["at"] = h.Env.Clock, ["running"] = true, ["editor_pid"] = 700L }));
            db.MetaSet("daemon_pid", "1");
            db.MetaSet("daemon_ticks", "10");
        });
        h.Advance(2);
        h.Orch.tick(db, null, true);
        var held = ReadFeed();
        if (!releaseAfter)
        {
            return (held, "");
        }
        h.Advance(4);
        h.Cli(null, "hold", "off");
        h.Orch.tick(db, null, true);
        return (held, ReadFeed());
    }

    /// <summary>The file as Python's text-mode read sees it, after checking that every line ends in CRLF as orch.py writes it.</summary>
    private string ReadFeed()
    {
        var raw = Encoding.UTF8.GetString(File.ReadAllBytes(h.Paths.StatusPath));
        Assert.DoesNotContain('\n', raw.Replace("\r\n", ""));
        return Normalize(raw.Replace("\r\n", "\n"));
    }

    [GeneratedRegex(@"""writerPid"": \d+")]
    private static partial Regex WriterPid();

    [GeneratedRegex(@"\b[0-9a-f]{32}\b")]
    private static partial Regex Uuid();

    /// <summary>The goldens' normalisation: uuid4 ids become placeholders in order of first appearance, writerPid becomes 0.</summary>
    private static string Normalize(string text)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        text = WriterPid().Replace(text, "\"writerPid\": 0");
        return Uuid().Replace(text, m =>
        {
            if (!ids.TryGetValue(m.Value, out var placeholder))
            {
                placeholder = "<id" + (ids.Count + 1) + ">";
                ids[m.Value] = placeholder;
            }
            return placeholder;
        });
    }

    /// <summary>Field names in order with their JSON types, so a mismatch reads as a schema difference before the value diff.</summary>
    private static string Signature(object? value)
    {
        return value switch
        {
            PyDict dict => "{" + string.Join(", ", dict.Select(pair => pair.Key + ":" + Signature(pair.Value))) + "}",
            List<object?> list => "[" + string.Join(" | ", list.Select(Signature).Distinct()) + "]",
            string => "str",
            long or BigInteger => "int",
            double => "float",
            bool => "bool",
            null => "null",
            _ => value.GetType().Name,
        };
    }
}
