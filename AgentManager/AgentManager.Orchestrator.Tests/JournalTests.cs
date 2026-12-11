using System.Text;

namespace AgentManager.Orchestrator.Tests;

/// <summary>journal (orch.py 394-401): the line layout and its CRLF, and the rename to .1 once the file passes 4 MiB.</summary>
public sealed class JournalTests : IDisposable
{
    private const long ROTATE_ABOVE = 4 * 1024 * 1024;

    private readonly OrchHarness h = new();

    public void Dispose()
    {
        h.Dispose();
    }

    [Fact]
    public void LinesAreWhatOrchPyWrites()
    {
        h.Orch.journal("claude:100:1000", "grant", "abc\ndef");
        h.Orch.journal("", "daemon", "x");
        h.Orch.journal(null, "a-very-long-kind", "y");
        Assert.Equal(PythonGoldens.JOURNAL_BYTES, Encoding.UTF8.GetString(File.ReadAllBytes(h.Paths.EventsPath)));
    }

    [Fact]
    public void TheLogIsRenamedOnceItPassesFourMebibytes()
    {
        var path = h.Paths.EventsPath;
        h.Orch.journal("", "test", "x");
        var line = new FileInfo(path).Length;
        File.WriteAllBytes(path, Filler(ROTATE_ABOVE - line, (byte)'a'));
        File.WriteAllBytes(path + ".1", Filler(10, (byte)'o'));

        h.Orch.journal("", "test", "x");
        Assert.Equal(ROTATE_ABOVE, new FileInfo(path).Length);
        Assert.Equal(10, new FileInfo(path + ".1").Length);

        h.Orch.journal("", "test", "x");
        Assert.False(File.Exists(path));
        Assert.Equal(ROTATE_ABOVE + line, new FileInfo(path + ".1").Length);
        Assert.Equal((byte)'a', File.ReadAllBytes(path + ".1")[0]);

        h.Orch.journal("", "test", "x");
        Assert.Equal(line, new FileInfo(path).Length);
    }

    private static byte[] Filler(long length, byte value)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, value);
        return bytes;
    }
}
