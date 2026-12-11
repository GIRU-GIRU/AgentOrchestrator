using AgentManager.Orchestrator.Cli;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// build_parser (orch.py 2263-2346) under Python 3.13's argparse: positionals interleaved with options, abbreviations,
/// --opt=value, '--', negative numbers, and the usage/error text and exit code of every refusal. Each expected namespace
/// or error is what orch.py's parser produced for the same argv.
/// </summary>
public sealed class ArgParserTests : IDisposable
{
    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    public static TheoryData<string[], string> Cases()
    {
        var data = new TheoryData<string[], string>();
        foreach (var (argv, expected) in PythonGoldens.ARGPARSE)
        {
            data.Add(argv, expected);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ParsesLikePython(string[] argv, string expected)
    {
        string actual;
        try
        {
            var parsed = ArgParser.Build().Parse(argv);
            if (!expected.StartsWith("ns:", StringComparison.Ordinal))
            {
                actual = "parsed";
            }
            else
            {
                var python = (PyDict)PyJson.Loads(expected["ns:".Length..])!;
                var mine = new PyDict();
                foreach (var key in python.Keys)
                {
                    Assert.True(parsed.Has(key), "no " + key + " in the namespace");
                    mine[key] = parsed.Get(key);
                }
                actual = "ns:" + PyJson.Dumps(mine);
            }
        }
        catch (ArgParseExit exit)
        {
            actual = "exit:" + exit.Code + ":" + exit.Stderr + exit.Stdout;
        }
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ATitleAfterTheOptionsStillNamesTheTask()
    {
        var (code, output) = h.Cli(100, "task", "start", "--next", "build", "Fix it");
        Assert.Equal(0, code);
        Assert.StartsWith("TASK ", output);
        using var db = h.Orch.connect();
        var task = db.QueryOne("SELECT * FROM tasks")!;
        Assert.Equal("Fix it", task.Str("title"));
        Assert.Equal("build", task.Str("next_step"));
    }

    [Fact]
    public void MessageTextBeforeTheRecipientIsTheMessage()
    {
        h.Cli(200, "name", "Bee");
        Assert.Equal((0, "SENT to " + OrchHarness.Owner(200) + "\n"), h.Cli(100, "msg", "ship it", "--to", "bee"));
        Assert.Contains(":\nship it\n(reply with:", h.Cli(200, "inbox").Out);
    }

    [Fact]
    public void AUsageErrorExitsTwoWithTheUsageOnStderr()
    {
        var (code, output) = h.Cli(100, "task", "start", "Fix", "it");
        Assert.Equal(2, code);
        Assert.EndsWith("orch: error: unrecognized arguments: it\n", output);
        using var db = h.Orch.connect();
        Assert.Null(db.QueryOne("SELECT * FROM tasks"));
    }
}
