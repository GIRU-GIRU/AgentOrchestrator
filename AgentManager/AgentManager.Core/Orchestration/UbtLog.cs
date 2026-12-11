using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentManager.Core.Transcripts;

namespace AgentManager.Core.Orchestration;

/// <summary>One UnrealBuildTool run as its <c>Log.txt</c> tells it so far.</summary>
public sealed record UbtRun(
    DateTimeOffset StartedAt,
    string Target,
    bool IsFull,
    int Done,
    int Total,
    string? Current,
    string? Result,
    DateTimeOffset? EndedAt,
    DateTimeOffset LastWriteAt,
    string? FirstError)
{
    /// <summary>A UBT that died leaves a log with no result; past this long unwritten it is not shown as running.</summary>
    public static readonly TimeSpan STALE_AFTER = TimeSpan.FromMinutes(20);

    public bool IsRunningAt(DateTimeOffset now)
    {
        return Result is null && now - LastWriteAt < STALE_AFTER;
    }

    public LaneProgress ToProgress(string? by)
    {
        var outcome = Result switch
        {
            null => ProgressOutcome.Running,
            "Succeeded" => ProgressOutcome.Succeeded,
            _ => ProgressOutcome.Failed,
        };
        var detail = outcome switch
        {
            ProgressOutcome.Succeeded => Total == 0 ? "up to date: nothing to compile" : $"{Total} actions",
            ProgressOutcome.Failed => FirstError is null ? null : UbtLog.ShortError(FirstError),
            _ => null,
        };
        return new LaneProgress(ProgressKind.Build, Target, by, Done, Total, Current, StartedAt, Result is null ? null : EndedAt ?? LastWriteAt, outcome, detail,
            "build:" + StartedAt.ToUnixTimeSeconds());
    }
}

/// <summary>
/// Reads UBT's own log, which every build writes whoever starts it (an agent's <c>editor_rebuild.py</c> or <c>Build.bat</c>, the user's IDE,
/// a packaging script): <c>Log started at</c>, the <c>Command line</c>, the action count, a <c>[n/N]</c> line per action and <c>Result:</c>.
/// A <c>-singlefile</c> compile check and a <c>-Mode=</c> run (UHT alone) are not builds anyone waits on, so they read as not full.
/// </summary>
public static partial class UbtLog
{
    [GeneratedRegex(@"^Log started at .*\((?<iso>[0-9T:\-]+Z)\)")]
    private static partial Regex Started();

    [GeneratedRegex(@"^Command line: (?<line>.*)$")]
    private static partial Regex CommandLine();

    [GeneratedRegex(@"UnrealBuildTool\.(?:dll|exe)""?\s+(?<target>[^-\s""]\S*)\s+(?<platform>[^-\s]\S*)\s+(?<config>[^-\s]\S*)", RegexOptions.IgnoreCase)]
    private static partial Regex TargetWords();

    [GeneratedRegex(@"-Target=""(?<target>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex TargetOption();

    [GeneratedRegex(@"(?:run (?<n>\d+) action\(s\)|^Building (?<n>\d+) actions? with)")]
    private static partial Regex ActionCount();

    [GeneratedRegex(@"^\[(?<done>\d+)/(?<total>\d+)\] (?<what>.*)$")]
    private static partial Regex Action();

    [GeneratedRegex(@"^Result: (?<result>\w+)")]
    private static partial Regex ResultLine();

    [GeneratedRegex(@"^Total execution time: (?<seconds>[\d.]+) seconds")]
    private static partial Regex TookLine();

    [GeneratedRegex(@"(?:\berror [A-Z]+\d+:|\): (?:fatal )?[Ee]rror\b|^Error: )")]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"^\s*(?<path>.+?)\((?<line>\d+)(?:,\d+)?\)\s*:\s*(?:fatal )?[Ee]rror(?: [A-Z]+\d+)?\s*:\s*(?<message>.*)$")]
    private static partial Regex CompileError();

    [GeneratedRegex(@"^\s*(?<path>\S.*?)\s*:\s*(?:fatal )?error [A-Z]+\d+\s*:\s*(?<message>.*)$")]
    private static partial Regex ToolError();

    /// <summary>Up to this many characters the failed build's line stays on one line of the bar.</summary>
    private const int SHORT_ERROR_LENGTH = 140;

    /// <summary>
    /// A compiler, UHT or linker error as the bar says it: <c>File.cpp:12: message</c> (BUILD FAILED shows only the first
    /// error, short). The path is cut to its file name and the error code dropped.
    /// </summary>
    public static string ShortError(string line)
    {
        if (CompileError().Match(line) is { Success: true } compile)
        {
            return Json.OneLine($"{FileName(compile.Groups["path"].Value)}:{compile.Groups["line"].Value}: {compile.Groups["message"].Value}", SHORT_ERROR_LENGTH);
        }

        if (ToolError().Match(line) is { Success: true } tool)
        {
            return Json.OneLine($"{FileName(tool.Groups["path"].Value)}: {tool.Groups["message"].Value}", SHORT_ERROR_LENGTH);
        }

        return Json.OneLine(line.Trim(), SHORT_ERROR_LENGTH);
    }

    private static string FileName(string path) => path.Trim().Split('\\', '/').Last();

    /// <summary>Parses a whole log; <see cref="Reader"/> does the same a line at a time.</summary>
    public static UbtRun? Parse(IEnumerable<string> lines, DateTimeOffset lastWriteAt)
    {
        var state = new State();
        foreach (var line in lines)
        {
            state.Add(line);
        }

        return state.Run(lastWriteAt);
    }

    private sealed class State
    {
        private DateTimeOffset? startedAt;

        private string target = "a build";

        private bool isFull = true;

        private int done;

        private int total;

        private string? current;

        private string? result;

        private double? seconds;

        private string? firstError;

        public void Add(string line)
        {
            if (Started().Match(line) is { Success: true } started)
            {
                startedAt = DateTimeOffset.TryParse(started.Groups["iso"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
                return;
            }

            if (CommandLine().Match(line) is { Success: true } command)
            {
                var text = command.Groups["line"].Value;
                isFull = !text.Contains("-singlefile", StringComparison.OrdinalIgnoreCase) && !text.Contains("-Mode=", StringComparison.OrdinalIgnoreCase);
                if (TargetOption().Match(text) is { Success: true } option)
                {
                    target = option.Groups["target"].Value;
                }
                else if (TargetWords().Match(text) is { Success: true } words)
                {
                    target = $"{words.Groups["target"].Value} {words.Groups["platform"].Value} {words.Groups["config"].Value}";
                }

                return;
            }

            if (Action().Match(line) is { Success: true } action)
            {
                done = int.Parse(action.Groups["done"].Value, CultureInfo.InvariantCulture);
                total = int.Parse(action.Groups["total"].Value, CultureInfo.InvariantCulture);
                current = Json.OneLine(action.Groups["what"].Value.Replace(" [NoUba]", "", StringComparison.Ordinal), 120);
                return;
            }

            if (total == 0 && ActionCount().Match(line) is { Success: true } count)
            {
                total = int.Parse(count.Groups["n"].Value, CultureInfo.InvariantCulture);
                return;
            }

            if (ResultLine().Match(line) is { Success: true } ended)
            {
                result = ended.Groups["result"].Value;
                return;
            }

            if (TookLine().Match(line) is { Success: true } took)
            {
                seconds = double.TryParse(took.Groups["seconds"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
                return;
            }

            if (firstError is null && ErrorLine().IsMatch(line))
            {
                firstError = Json.OneLine(line.Trim(), 200);
            }
        }

        public UbtRun? Run(DateTimeOffset lastWriteAt)
        {
            if (startedAt is not { } start)
            {
                return null;
            }

            DateTimeOffset? endedAt = seconds is { } took ? start.AddSeconds(took) : result is null ? null : lastWriteAt;
            return new UbtRun(start, target, isFull, done, total, current, result, endedAt, lastWriteAt, firstError);
        }
    }

    /// <summary>
    /// Follows the newest of UBT's logs a line at a time, opened shared so UBT goes on writing, and starts over when UBT replaces the file
    /// (each run moves the last <c>Log.txt</c> to a backup and starts a new one). Reads nothing unless the file grew.
    /// The size comes from an open handle and the time of the last write from when the reader saw it grow: UBT keeps the log open for the
    /// whole run, and NTFS may leave the directory's size and last-write time where they were when it opened it until it closes it.
    /// </summary>
    public sealed class Reader(IReadOnlyList<string> candidates)
    {
        private string? path;

        private long offset;

        private const int HEAD_BYTES = 120;

        private string? firstLine;

        private State state = new();

        private readonly StringBuilder partial = new();

        private DateTimeOffset grewAt;

        public UbtRun? Last { get; private set; }

        public UbtRun? Poll(DateTimeOffset? now = null)
        {
            var newest = candidates.Select(c => new FileInfo(c)).Where(f => f.Exists).MaxBy(f => f.LastWriteTimeUtc);
            var length = newest is null ? -1 : LengthOf(newest.FullName);
            if (newest is null || length < 0)
            {
                Last = null;
                return null;
            }

            if (length != offset)
            {
                // A new file of the same name inherits the old one's creation time when it comes within seconds (file system tunnelling), so
                // the first line, which carries the run's start, is what tells a new run.
                var head = Head(newest.FullName);
                var isNewRun = newest.FullName != path || length < offset || head != firstLine;
                // A log seen for the first time last grew no later than its directory time says; one that grew while watched, just now.
                grewAt = isNewRun ? new DateTimeOffset(newest.LastWriteTimeUtc, TimeSpan.Zero) : now ?? DateTimeOffset.UtcNow;
                if (isNewRun)
                {
                    path = newest.FullName;
                    offset = 0;
                    firstLine = head;
                    state = new State();
                    partial.Clear();
                }

                Read(newest.FullName);
            }

            Last = state.Run(grewAt);
            return Last;
        }

        private static long LengthOf(string file)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return stream.Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return -1;
            }
        }

        private static string? Head(string file)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var bytes = new byte[HEAD_BYTES];
                var read = stream.Read(bytes, 0, bytes.Length);
                var text = Encoding.UTF8.GetString(bytes, 0, read);
                var end = text.IndexOf('\n');
                return end < 0 ? text : text[..end];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private void Read(string file)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.Seek(offset, SeekOrigin.Begin);
                using var text = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                partial.Append(text.ReadToEnd());
                offset = stream.Length;
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            var all = partial.ToString();
            var end = all.LastIndexOf('\n');
            if (end < 0)
            {
                return;
            }

            foreach (var line in all[..end].Split('\n'))
            {
                state.Add(line.TrimEnd('\r'));
            }

            partial.Clear();
            partial.Append(all[(end + 1)..]);
        }
    }

    /// <summary>
    /// Where UBT writes its log: under the user's local app data for an installed engine, and inside the engine for one built from source
    /// (<c>Engine/Programs/UnrealBuildTool</c>, also where an engine reached through a junction logs). <c>AGENTMANAGER_UBT_LOG</c>
    /// replaces them, for a test or a screenshot run.
    /// </summary>
    public static IReadOnlyList<string> LogPaths(string projectRoot)
    {
        if (Environment.GetEnvironmentVariable("AGENTMANAGER_UBT_LOG") is { Length: > 0 } overridden)
        {
            return [overridden];
        }

        var paths = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnrealBuildTool", "Log.txt") };
        if (EngineAssociation(projectRoot) is { } version)
        {
            paths.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Epic Games", "UE_" + version, "Engine", "Programs", "UnrealBuildTool", "Log.txt"));
        }

        return paths;
    }

    private static string? EngineAssociation(string projectRoot)
    {
        try
        {
            var project = Directory.EnumerateFiles(projectRoot, "*.uproject").FirstOrDefault();
            if (project is null)
            {
                return null;
            }

            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(project));
            return document.RootElement.Str("EngineAssociation") is { Length: > 0 } version && !version.StartsWith('{') ? version : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
