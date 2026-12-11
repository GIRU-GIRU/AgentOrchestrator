using System.Text.RegularExpressions;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>msg, inbox and channels (the AI bridge), and the message text Agent Manager's OrchestratorData regexes parse.</summary>
public sealed class MessagingTests : IDisposable
{
    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    [Fact]
    public void DirectMessageByTitleReachesTheHookedSession()
    {
        h.RunHook(200, "UserPromptSubmit", new PyDict { ["prompt"] = "x", ["session_id"] = "s200", ["session_title"] = "Menu fix" });
        Assert.Equal((0, "NAMED " + OrchHarness.Owner(100) + " as Alice\n"), h.Cli(100, "name", "  Alice "));
        Assert.Equal((0, "SENT to " + OrchHarness.Owner(200) + "\n"), h.Cli(100, "msg", "--to", "menu FIX", "  ship it  "));
        var res = h.Post(200, "Read");
        var context = (string)((PyDict)res!["hookSpecificOutput"]!)["additionalContext"]!;
        Assert.Equal("[orchestrator] Message from Alice [" + OrchHarness.Owner(100) + "]:\nship it\n(reply with: Tools/Orchestrator/orch.cmd msg --to " + OrchHarness.Owner(100) + " \"...\")", context);
        var body = context["[orchestrator] ".Length..];
        var m = Regex.Match(body, @"^Message from (?<name>.*?) ?\[(?<owner>[^\]]+)\]:\r?\n(?<body>.*)$", RegexOptions.Singleline);
        Assert.True(m.Success);
        Assert.Equal(OrchHarness.Owner(100), m.Groups["owner"].Value);
        Assert.Null(h.Post(200, "Read"));
    }

    [Fact]
    public void AMessageFileLosesItsByteOrderMark()
    {
        var brief = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(brief, "Round 5", new System.Text.UTF8Encoding(true));
        try
        {
            h.Cli(100, "msg", "--to", "bom-work", "--file", brief);
            var (_, output) = h.Cli(200, "inbox", "bom-work");
            Assert.Contains("Round 5", output);
            Assert.DoesNotContain("\uFEFF", output, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(brief);
        }
    }

    [Fact]
    public void RefusalsAndEmptyInbox()
    {
        Assert.Equal((2, "ORCHESTRATOR: no agent claude:1:1.\n"), h.Cli(100, "msg", "--to", "claude:1:1", "hi"));
        Assert.Equal((2, "ORCHESTRATOR: msg needs some text, or --file <path>.\n"), h.Cli(100, "msg", "--to", "x", "   "));
        Assert.Equal((0, "inbox empty\n"), h.Cli(100, "inbox"));
    }

    [Fact]
    public void TheMasterAgentAddressReachesOnlyHimAndJoinsNoOne()
    {
        Assert.Equal((0, "SENT to the master-agent backlog\n"), h.Cli(100, "msg", "--to", "master-agent", "early"));
        Assert.Equal((2, "ORCHESTRATOR: master-agent is not a channel; it is read only with --as master-agent.\n"), h.Cli(200, "inbox", "master-agent"));
        var (code, output) = h.Cli(300, "--as", "master-agent", "inbox", "master-agent");
        Assert.Equal(0, code);
        Assert.Contains("early", output);
        Assert.DoesNotContain("You are on the", output);
        Assert.Equal((0, "SENT to agent:master-agent\n"), h.Cli(100, "msg", "--to", "master-agent", "report"));
        Assert.Equal((0, "inbox empty\n"), h.Cli(200, "inbox"));
        Assert.Contains("report", h.Cli(300, "--as", "master-agent", "inbox", "master-agent").Out);
    }

    [Fact]
    public void ChannelBacklogJoinAndFanOut()
    {
        Assert.Equal((0, "SENT to the menu-work backlog: a new channel, no agent has that name\n"), h.Cli(100, "msg", "--to", "Menu-Work", "first"));
        var (code, output) = h.Cli(100, "inbox", "menu-work");
        Assert.Equal(0, code);
        Assert.EndsWith("inbox empty\n", output);
        Assert.DoesNotContain("You are on the", output);
        (_, output) = h.Cli(200, "inbox", "menu-work");
        Assert.StartsWith("[orchestrator] You are on the menu-work channel", output);
        Assert.Contains("[orchestrator] Message on menu-work from  [" + OrchHarness.Owner(100) + "]:\nfirst\n(reply with: Tools/Orchestrator/orch.cmd msg --to menu-work \"...\", wait with: Tools/Orchestrator/orch.cmd inbox menu-work --wait 540)", output);
        h.Cli(300, "--as", "Codex Bob", "inbox", "menu-work");
        Assert.Equal((0, "SENT to " + OrchHarness.Owner(200) + ", agent:codex bob\n"), h.Cli(100, "msg", "--to", "menu-work", "second"));
        (_, output) = h.Cli(300, "--as", "codex bob", "inbox", "menu-work");
        Assert.Contains("\nsecond\n", output);
        (_, output) = h.Cli(100, "inbox", "menu-work");
        Assert.Equal("inbox empty\n", output);
        using var db = h.Orch.connect();
        Assert.Equal("[\"" + OrchHarness.Owner(100) + "\", \"" + OrchHarness.Owner(200) + "\", \"agent:codex bob\"]", db.MetaGet("channel_members:menu-work"));
    }

    [Fact]
    public void MessageFromFile()
    {
        var file = Path.Combine(h.Paths.StateDir, "note.txt");
        File.WriteAllText(file, "line one\r\nline two & | <x>\n");
        h.Cli(200, "name", "Bee");
        Assert.Equal(0, h.Cli(100, "msg", "--to", "bee", "--file", file).Code);
        var (_, output) = h.Cli(200, "inbox", "--wait", "4");
        Assert.Contains(":\nline one\nline two & | <x>\n(reply with:", output);
    }

    [Fact]
    public void InboxWaitPollsUntilTheDeadline()
    {
        var start = h.Env.Clock;
        Assert.Equal((0, "inbox empty\n"), h.Cli(100, "inbox", "--wait", "5"));
        Assert.Equal(start + 6, h.Env.Clock);
    }
}
