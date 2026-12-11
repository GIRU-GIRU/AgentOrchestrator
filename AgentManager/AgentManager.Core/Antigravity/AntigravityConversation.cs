using AgentManager.Core.Transcripts;

namespace AgentManager.Core.Antigravity;

/// <summary>
/// One Antigravity CLI conversation (<c>brain/&lt;id&gt;</c>) as read so far. Its <c>transcript.jsonl</c> is not a plain append-only log:
/// the CLI compacts it at checkpoints by rewriting the whole file, and a step is written while it runs and again when it ends, so the
/// reader starts over whenever the bytes it already read have changed (<see cref="TranscriptReader"/>) and applies each step once per
/// status by its <c>step_index</c> (<see cref="AppliedSteps"/>).
/// </summary>
public sealed class AntigravityConversation(string id, string transcriptPath)
{
    public string Id { get; } = id;

    public TranscriptReader Reader { get; } = new(transcriptPath);

    public SessionTracker Tracker { get; } = new();

    /// <summary>Each step's status as last applied; a step seen again with the same status changes nothing.</summary>
    public Dictionary<long, string> AppliedSteps { get; } = [];

    /// <summary>The steps whose tool calls have been started, so a step written again after it ends does not start them twice.</summary>
    public HashSet<long> StartedTools { get; } = [];

    /// <summary>Tool calls the model asked for and no tool step has answered yet, oldest first: each tool step answers the oldest.</summary>
    public List<string> OpenCalls { get; } = [];

    /// <summary>Its first step is a system message from another conversation: a subagent, shown on no card of its own.</summary>
    public bool IsSubagent { get; set; }

    /// <summary>The conversation that started it, when its first step names one.</summary>
    public string? ParentId { get; set; }

    /// <summary>The name the user gave it with <c>/rename</c>, from its annotation file.</summary>
    public string? Name { get; set; }

    public DateTime AnnotationWrite { get; set; }

    /// <summary>The window showing it, only when something names it (its command line, or a file only it holds); never a guess.</summary>
    public int? Pid { get; set; }

    public bool IsAlive { get; set; }

    public (int Pid, long Start)? Shell { get; set; }

    /// <summary>What the last liveness scan decided, so the log records a change once instead of every scan.</summary>
    public string? Placement { get; set; }

    /// <summary>
    /// What the Restart Manager last said held its files, under which agy windows and after which write; asked again only when either
    /// changed or <see cref="AntigravitySource.HOLDER_RECHECK"/> passed, since each question costs a large part of a core.
    /// </summary>
    public (string Under, DateTimeOffset Write, DateTimeOffset At, IReadOnlyList<int> Pids)? Holders { get; set; }

    public DateTimeOffset LastWrite { get; set; }

    /// <summary>
    /// Its conversation database, when it was found by that: an interactive window writes it (and its presence lock and annotation) at its
    /// first prompt or command, before any transcript exists (seen on agy 1.5.29).
    /// </summary>
    public string? Database { get; set; }

    /// <summary>When its first file was made: its start when nothing it holds has a time (a window that has only run <c>/rename</c>).</summary>
    public DateTimeOffset? FileCreatedAt { get; set; }

    public DateTimeOffset? BeganAt => Tracker.FirstEventAt ?? (HistoryPrompts.Count > 0 ? HistoryPrompts[0].At : FileCreatedAt);

    /// <summary>What the window showing it was opened with (<see cref="AgyWindow.InitialPrompt"/>): its first prompt, whether or not agy recorded it.</summary>
    public string? InitialPrompt { get; set; }

    public bool ReportedUnanswered { get; set; }

    /// <summary>Its prompts as <c>history.jsonl</c> recorded them, slash commands left out: the card's prompts until its transcript has any.</summary>
    public List<(DateTimeOffset At, string Text)> HistoryPrompts { get; } = [];

    /// <summary>Lines read and lines that were a step, for the log: a real transcript read as nothing would otherwise be a card that never shows.</summary>
    public int LinesRead { get; set; }

    public int LinesUsed { get; set; }

    public HashSet<string> SeenTypes { get; } = [];

    public HashSet<string> SeenStatuses { get; } = [];

    /// <summary>What the log was last told about what was read, so it says it once and again only when something new appears.</summary>
    public string? Reported { get; set; }
}

/// <summary>
/// Reads the lines of a JSONL file the writer may rewrite. It reads on from where it stopped while the bytes just before that point are
/// still the ones it read; when they differ, or the file got shorter, the file was rewritten and it reads it again from the start
/// (the caller skips steps it has applied).
/// </summary>
public sealed class TranscriptReader(string path)
{
    private const int SEAL_BYTES = 64;

    private JsonlTail tail = new(path);

    private byte[] seal = [];

    private DateTime readWrite;

    public string Path { get; } = path;

    /// <summary>A step rewritten in place keeps the length, so a newer write time is checked against the seal; an unchanged file is never opened.</summary>
    public bool HasNewData()
    {
        try
        {
            var info = new FileInfo(Path);
            if (!info.Exists)
            {
                return false;
            }

            return info.Length != tail.Offset || (info.LastWriteTimeUtc != readWrite && !IsSealIntact());
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>The lines since the last call, every line again after a rewrite.</summary>
    public List<string> ReadNewLines()
    {
        if (tail.Offset > 0 && !IsSealIntact())
        {
            tail = new JsonlTail(Path);
        }

        try
        {
            readWrite = File.GetLastWriteTimeUtc(Path);
        }
        catch (IOException)
        {
        }

        var lines = new List<string>();
        foreach (var line in tail.ReadNewLines())
        {
            lines.Add(System.Text.Encoding.UTF8.GetString(line.Span));
        }

        seal = ReadSeal(tail.Offset) ?? [];
        return lines;
    }

    private bool IsSealIntact()
    {
        var now = ReadSeal(tail.Offset);
        return now is not null && now.AsSpan().SequenceEqual(seal);
    }

    private byte[]? ReadSeal(long end)
    {
        try
        {
            var info = new FileInfo(Path);
            if (!info.Exists || info.Length < end)
            {
                return null;
            }

            var start = Math.Max(0, end - SEAL_BYTES);
            var bytes = new byte[end - start];
            using var stream = JsonlTail.OpenShared(Path);
            stream.Seek(start, SeekOrigin.Begin);
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            return null;
        }
    }
}
