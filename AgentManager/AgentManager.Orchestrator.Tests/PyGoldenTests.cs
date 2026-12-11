using System.Globalization;
using AgentManager.Orchestrator.Native;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Tests;

/// <summary>
/// The Python semantics the contracts depend on, against values Python 3.13 computed (Goldens/PythonGoldens.cs, frozen): float repr,
/// '%.1f', json.dumps and json.loads (including their error texts), subprocess.list2cmdline, ntpath.normcase and the daemon
/// mutex name derived from it. A row Python and the port disagree on goes into KNOWN_DIFFERENCES with the difference, so
/// it stays visible as a skip.
/// </summary>
public sealed class PyGoldenTests
{
    private static readonly Dictionary<string, string> KNOWN_DIFFERENCES = new(StringComparer.Ordinal);

    private static TheoryDataRow<string, string> Row(string input, string expected)
    {
        return new TheoryDataRow<string, string>(input, expected) { Skip = KNOWN_DIFFERENCES.GetValueOrDefault(input) };
    }

    public static IEnumerable<TheoryDataRow<string, string>> ReprCases()
    {
        return PythonGoldens.REPR.Select(x => Row(x.Input, x.Repr));
    }

    public static IEnumerable<TheoryDataRow<string, string>> Fixed1Cases()
    {
        return PythonGoldens.FIXED1.Select(x => Row("%.1f " + x.Input, x.Text));
    }

    public static IEnumerable<TheoryDataRow<string, string>> LoadsCases()
    {
        return PythonGoldens.LOADS.Select(x => Row(x.Input, x.Expected));
    }

    public static IEnumerable<TheoryDataRow<string, string>> NormCaseCases()
    {
        return PythonGoldens.NORMCASE.Select(x => Row(x.Path, x.NormCase + " " + x.Mutex));
    }

    public static TheoryData<string, int?, bool, string> DumpsCases()
    {
        var data = new TheoryData<string, int?, bool, string>();
        foreach (var (input, indent, ensureAscii, expected) in PythonGoldens.DUMPS)
        {
            data.Add(input, indent, ensureAscii, expected);
        }
        return data;
    }

    public static TheoryData<string[], string> List2CmdLineCases()
    {
        var data = new TheoryData<string[], string>();
        foreach (var (args, commandLine) in PythonGoldens.LIST2CMDLINE)
        {
            data.Add(args, commandLine);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ReprCases))]
    public void FloatReprMatchesPython(string input, string expected)
    {
        Assert.Equal(expected, PyFloat.Repr(double.Parse(input, NumberStyles.Float, CultureInfo.InvariantCulture)));
    }

    [Theory]
    [MemberData(nameof(Fixed1Cases))]
    public void PercentPointOneFMatchesPython(string format, string expected)
    {
        Assert.Equal(expected, PyFloat.Fixed1(double.Parse(format["%.1f ".Length..], NumberStyles.Float, CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void AgoInHoursIsPercentPointOneFInTheStatus()
    {
        using var h = new OrchHarness();
        h.Env.Proc(101, 100, "bash.exe");
        h.Cli(100, "acquire", "--kind", "PIE", "--purpose", "A: long", "--wait", "0");
        h.Advance(8100);
        string id8;
        using (var db = h.Orch.connect())
        {
            id8 = db.QueryOne("SELECT id FROM grants")!.Str("id")[..8];
        }
        Assert.Equal(PythonGoldens.STATUS_8100.Replace("{id8}", id8).Replace("{journal}", h.Paths.EventsPath), h.Cli(null, "status").Out);
    }

    [Theory]
    [MemberData(nameof(DumpsCases))]
    public void DumpsMatchesPython(string input, int? indent, bool ensureAscii, string expected)
    {
        Assert.Equal(expected, PyJson.Dumps(PyJson.Loads(input), indent, ensureAscii));
    }

    [Theory]
    [MemberData(nameof(LoadsCases))]
    public void LoadsMatchesPython(string input, string expected)
    {
        string actual;
        try
        {
            actual = "value:" + PyJson.Dumps(PyJson.Loads(input));
        }
        catch (PyException exception)
        {
            actual = "error:" + exception.PythonType + ": " + exception.Message;
        }
        Assert.Equal(expected, actual);
    }

    [Theory]
    [MemberData(nameof(List2CmdLineCases))]
    public void CommandLinesAreQuotedLikeSubprocess(string[] args, string expected)
    {
        Assert.Equal(expected, Launcher.List2CmdLine(args));
    }

    [Theory]
    [MemberData(nameof(NormCaseCases))]
    public void NormCaseAndTheDaemonMutexMatchPython(string path, string expected)
    {
        Assert.Equal(expected, PyPath.NormCase(path) + " " + Orchestrator.DaemonMutexName(path));
    }
}
