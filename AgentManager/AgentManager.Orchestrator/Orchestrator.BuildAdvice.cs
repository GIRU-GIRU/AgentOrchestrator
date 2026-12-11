using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

public sealed partial class Orchestrator
{
    private const int UBT_LOG_HEAD_BYTES = 32 * 1024;
    private const int UBT_LOG_TAIL_BYTES = 4 * 1024;
    private const int PLUGIN_SOURCE_DEPTH = 3;

    private static readonly HashSet<string> FULL_BUILD_FLAGS = ["-waitmutex", "-frommsbuild", "-architecture=x64"];
    private static readonly HashSet<string> SOURCE_EXTENSIONS = [".h", ".hpp", ".hh", ".c", ".cc", ".cpp", ".cxx", ".inl", ".inc", ".ipp", ".cs", ".usf", ".ush", ".ispc", ".rc", ".def", ".lib", ".dll", ".uplugin"];
    private static readonly HashSet<string> SOURCE_FOLDER_NAMES = ["source", "shaders"];
    private static readonly HashSet<string> SOURCE_WALK_SKIP = ["binaries", "intermediate", "content", "saved", "deriveddatacache", "__pycache__", ".vs", ".git"];

    [GeneratedRegex(@"Log started at [^\n]*\((\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)Z\)")]
    private static partial Regex RxUbtStarted();

    [GeneratedRegex(@"^Command line: ([^\r\n]*)", RegexOptions.Multiline)]
    private static partial Regex RxUbtCommand();

    [GeneratedRegex(@"^Result: ([^\r\n]*)", RegexOptions.Multiline)]
    private static partial Regex RxUbtResult();

    [GeneratedRegex(@"^Total execution time: (\d+(?:\.\d+)?) seconds", RegexOptions.Multiline)]
    private static partial Regex RxUbtTotal();

    [GeneratedRegex(@"""[^""]*""|\S+")]
    private static partial Regex RxCommandToken();

    [GeneratedRegex(@"unrealbuildtool\.(dll|exe)$", RegexOptions.IgnoreCase)]
    private static partial Regex RxUbtTool();

    /// <summary>A plain full build of this project's editor target. An unknown flag is not one: this only ever answers towards silence.</summary>
    private bool is_full_build_command(string line)
    {
        var tokens = RxCommandToken().Matches(line).Select(m => m.Value.Trim('"')).ToList();
        if (tokens.Count == 0 || !RxUbtTool().IsMatch(tokens[0]))
        {
            return false;
        }
        var words = new HashSet<string>();
        var project = "";
        foreach (var token in tokens.Skip(1))
        {
            var lower = token.ToLowerInvariant();
            if (lower.StartsWith("-project=", StringComparison.Ordinal))
            {
                project = token["-project=".Length..];
            }
            else if (lower.StartsWith('-'))
            {
                if (!FULL_BUILD_FLAGS.Contains(lower))
                {
                    return false;
                }
            }
            else
            {
                words.Add(lower);
            }
        }
        return PROJECT_INFO.Uproject.Length > 0 && words.SetEquals(PROJECT_INFO.FullBuildWords) && project.Length > 0
            && PyPath.NormCase(PyPath.AbsPath(project)) == PyPath.NormCase(PROJECT_INFO.Uproject);
    }

    private static string ReadUbtLogHead(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[UBT_LOG_HEAD_BYTES];
        var count = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Encoding.UTF8.GetString(buffer, 0, count);
    }

    private static string ReadUbtLogTail(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Seek(Math.Max(0, file.Length - UBT_LOG_TAIL_BYTES), SeekOrigin.Begin);
        var buffer = new byte[UBT_LOG_TAIL_BYTES];
        var count = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return Encoding.UTF8.GetString(buffer, 0, count);
    }

    /// <summary>The newest full build UBT's logs still hold. A -singlefile run rotates Log.txt into Log-backup-*, so look there too.</summary>
    private (double Started, string Path)? newest_full_build_log()
    {
        (double Started, string Path)? newest = null;
        var logs = new List<string> { PyPath.Join(_paths.UbtLogDir, "Log.txt") };
        logs.AddRange(Directory.GetFiles(_paths.UbtLogDir, "Log-backup-*.txt"));
        foreach (var path in logs)
        {
            var head = ReadUbtLogHead(path);
            var started = RxUbtStarted().Match(head);
            var command = RxUbtCommand().Match(head);
            if (started.Success && command.Success && is_full_build_command(command.Groups[1].Value))
            {
                var at = _parse_iso(started.Groups[1].Value);
                if (newest is null || at > newest.Value.Started)
                {
                    newest = (at, path);
                }
            }
        }
        return newest;
    }

    private static double EpochOf(DateTime utc)
    {
        return (utc.Ticks - DateTime.UnixEpoch.Ticks) / 1e7;
    }

    /// <summary>os.path.getmtime: throws when the path is gone, where File.GetLastWriteTimeUtc would answer 1601.</summary>
    private static double ModifiedTime(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new FileNotFoundException(path);
        }
        return EpochOf(File.GetLastWriteTimeUtc(path));
    }

    /// <summary>
    /// True at the first source file or source folder newer than <paramref name="started"/>. A folder's time moves when an entry is added,
    /// removed or renamed, the only sign of a deleted file or of one moved in with an old time; it is read with a stat of its own, because a
    /// listing of the parent holds a stale copy of a folder's time. Plugins nest (Vendor/SomePlugin/Source), so their folders are searched
    /// PLUGIN_SOURCE_DEPTH down for Source and Shaders.
    /// </summary>
    private bool source_changed_since(double started)
    {
        if (ModifiedTime(PROJECT_INFO.Uproject) > started)
        {
            return true;
        }
        // Source is popped first: that is where a change is most likely, and the first one ends the walk.
        var stack = new Stack<(string Path, bool IsSource, int Depth)>();
        foreach (var name in new[] { "Plugins", "Shaders", "Source" })
        {
            var root = PyPath.Join(PROJECT, name);
            var isRootSource = name != "Plugins";
            if (isRootSource && ModifiedTime(root) > started)
            {
                return true;
            }
            stack.Push((root, isRootSource, 0));
        }
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false, ReturnSpecialDirectories = false };
        while (stack.Count > 0)
        {
            var (path, isSource, depth) = stack.Pop();
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
            {
                var name = entry.Name.ToLowerInvariant();
                if (entry.Attributes.HasFlag(FileAttributes.Directory))
                {
                    if (SOURCE_WALK_SKIP.Contains(name) || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }
                    var isInnerSource = isSource || SOURCE_FOLDER_NAMES.Contains(name);
                    if (isInnerSource && ModifiedTime(entry.FullName) > started)
                    {
                        return true;
                    }
                    if (isInnerSource || depth < PLUGIN_SOURCE_DEPTH)
                    {
                        stack.Push((entry.FullName, isInnerSource, depth + 1));
                    }
                }
                else if (SOURCE_EXTENSIONS.Contains(Path.GetExtension(name)) && EpochOf(entry.LastWriteTimeUtc) > started)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// The start of the last successful full build if it covers the tree, else null. UHT's timestamp file newer than that build's end (a
    /// -singlefile run with the editor open rewrites it) or gone means a later build may compile against stale generated headers.
    /// </summary>
    private double? covering_build_start()
    {
        var newest = newest_full_build_log();
        if (newest is null)
        {
            return null;
        }
        var (started, path) = newest.Value;
        var tail = ReadUbtLogTail(path);
        var results = RxUbtResult().Matches(tail);
        var totals = RxUbtTotal().Matches(tail);
        if (results.Count == 0 || PyStr.Strip(results[^1].Groups[1].Value) != "Succeeded" || totals.Count == 0)
        {
            return null;
        }
        var total = double.Parse(totals[^1].Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (ModifiedTime(PyPath.Join(PROJECT, PROJECT_INFO.UhtTimestamps)) > started + total)
        {
            return null;
        }
        return source_changed_since(started) ? null : started;
    }

    /// <summary>
    /// Advice beside a Build grant, never a refusal: all agents share one source tree, so one full build compiles everyone's saved edits. It
    /// fails towards silence, because a false "not needed" would ship old code in someone's test: whatever the log cannot prove says nothing.
    /// </summary>
    public string build_not_needed_line()
    {
        double? started;
        try
        {
            started = covering_build_start();
        }
        catch (Exception)
        {
            return "";
        }
        return started is null ? "" : "BUILD NOT NEEDED: no source changed since the full " + PROJECT_INFO.EditorTarget + " build that started "
            + DateTime.UnixEpoch.AddSeconds(started.Value).ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            + ". Skip the build; keep or cancel this grant as you need.";
    }

    private void print_build_advice(Core.DbRow g)
    {
        if (g.Str("kind") == "Build")
        {
            var line = build_not_needed_line();
            if (line.Length > 0)
            {
                Out.Print(line);
            }
        }
    }
}
