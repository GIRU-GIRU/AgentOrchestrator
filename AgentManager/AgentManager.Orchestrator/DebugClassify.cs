using System.Text;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

/// <summary>
/// `orch debug-classify` (not in orch.py; for the parity harness): each stdin line {"tool": ..., "input": {...}} becomes
/// {"category": ..., "kind": ..., "flags": {...}} on stdout, classified against an empty process snapshot. Touches no state.
/// A line that makes the classifier throw prints the same object with empty results plus "error": the Python repr.
/// </summary>
public static class DebugClassify
{
    public static int Run(OrchEnvironment env, OrchProject project)
    {
        var text = Encoding.UTF8.GetString(env.ReadStdin());
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (PyStr.Strip(line).Length == 0)
            {
                continue;
            }
            env.Out.Print(ClassifyLine(line, project));
        }
        return 0;
    }

    public static string ClassifyLine(string line, OrchProject project)
    {
        try
        {
            var request = PyValue.AsDict(PyJson.Loads(line));
            var tool = PyValue.AsStr(PyValue.Or(request.Get("tool"), ""));
            var result = Classifier.ClassifyTool(tool, request.Get("input"), Snapshot.Empty, project);
            return PyJson.Dumps(new PyDict { ["category"] = result.Category, ["kind"] = result.Kind, ["flags"] = SortedFlags(result.Flags) });
        }
        catch (Exception exception) when (exception is PyException or ArgumentException)
        {
            return PyJson.Dumps(new PyDict { ["category"] = null, ["kind"] = null, ["flags"] = new PyDict(), ["error"] = Orchestrator.ExceptionRepr(exception) });
        }
    }

    private static PyDict SortedFlags(PyDict flags)
    {
        var sorted = new PyDict();
        foreach (var key in PyStr.Sorted(flags.Keys))
        {
            sorted[key] = flags[key];
        }
        return sorted;
    }
}
