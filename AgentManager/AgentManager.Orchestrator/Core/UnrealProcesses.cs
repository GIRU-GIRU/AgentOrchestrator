using System.Text.RegularExpressions;

namespace AgentManager.Orchestrator.Core;

public static partial class UnrealProcesses
{
    public const string P4_EXE = "p4.exe";

    public static readonly string[] UE_NAMES = ["unrealeditor.exe", "unrealeditor-cmd.exe", "dotnet.exe", "unrealbuildtool.exe", "livecodingconsole.exe"];

    [GeneratedRegex(@"(^|\s)-(game|server)(\s|$)")]
    private static partial Regex GameFlag();

    public static string? Kind(string name, string? cmd, OrchProject project)
    {
        var lower = (cmd ?? "").ToLowerInvariant();
        if (name is "unrealeditor.exe" or "unrealeditor-cmd.exe")
        {
            if (GameFlag().IsMatch(lower))
            {
                return "game";
            }
            if (name == "unrealeditor-cmd.exe" || lower.Contains("-run=", StringComparison.Ordinal))
            {
                return "commandlet";
            }
            return "editor";
        }
        if (project.RxGameProcess.IsMatch(name))
        {
            return "game";
        }
        if (name is "dotnet.exe" or "unrealbuildtool.exe" && lower.Contains("unrealbuildtool", StringComparison.Ordinal))
        {
            return lower.Contains("-singlefile", StringComparison.Ordinal) ? "ubt-single" : "ubt";
        }
        if (name == "livecodingconsole.exe")
        {
            return "livecoding";
        }
        if (name == P4_EXE)
        {
            var (verb, args) = Classifier.P4Verb(cmd ?? "");
            return verb is not null && Classifier.P4_CONTENT.Contains(verb) && !Classifier.P4IsHarmless(verb, args) ? "p4-sync" : null;
        }
        return null;
    }

    public static bool IsCandidate(Proc p, OrchProject project)
    {
        return UE_NAMES.Contains(p.Name) || project.NamedLikeGame(p.Name);
    }

    public static List<(Proc Proc, string Kind)> List(Snapshot snap, OrchProject project)
    {
        var found = new List<(Proc, string)>();
        foreach (var p in snap.Procs.ToList())
        {
            if (IsCandidate(p, project) || p.Name == P4_EXE)
            {
                var kind = Kind(p.Name, snap.Cmd(p.Pid), project);
                if (kind is not null)
                {
                    found.Add((p, kind));
                }
            }
        }
        return found;
    }

    /// <summary>Every editor on this project, the main one first: the oldest with rendering on.</summary>
    public static List<(int Pid, bool Rendering)> EditorRows(Snapshot snap, OrchProject project)
    {
        return List(snap, project).Where(x => x.Kind == "editor" && project.RxUproject.IsMatch(snap.Cmd(x.Proc.Pid)))
            .Select(x => (Pid: x.Proc.Pid, Rendering: !snap.Cmd(x.Proc.Pid).ToLowerInvariant().Contains("-nullrhi", StringComparison.Ordinal)))
            .OrderBy(x => x.Rendering ? 0 : 1).ThenBy(x => snap.Start(x.Pid)).ThenBy(x => x.Pid).ToList();
    }

    public static List<int> EditorPids(Snapshot snap, OrchProject project)
    {
        return EditorRows(snap, project).Select(x => x.Pid).ToList();
    }

    public static bool RemotePythonBusy(Snapshot snap)
    {
        foreach (var p in snap.Procs)
        {
            if (p.Name is "python.exe" or "pythonw.exe" or "py.exe" && snap.Cmd(p.Pid).ToLowerInvariant().Contains("ue_python", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
