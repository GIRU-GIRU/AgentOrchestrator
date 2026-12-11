using System.Reflection;
using System.Text.RegularExpressions;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Cli;

/// <summary>
/// orch.py's argparse parser, rebuilt by hand: the same options in the same order, parsed by a port of Python 3.13's
/// _parse_known_args (abbreviations, --opt=value, '--', positionals interleaved with options, the same error texts).
/// Usage and help are the texts argparse prints at 80 columns, captured from orch.py.
/// </summary>
public sealed partial class ArgParser
{
    private const string UNRECOGNIZED = "\0unrecognized";

    private static PyDict? _texts;

    private readonly List<ArgAction> _actions = [];
    private readonly List<(string Option, ArgAction Action)> _options = [];
    private readonly List<(string Name, ArgParser Parser)> _subparsers = [];

    private ArgParser(string name)
    {
        Name = name;
        Prog = name.Length == 0 ? "orch" : "orch " + name;
        Add(new ArgAction { Dest = "help", OptionStrings = ["-h", "--help"], Kind = ActionKind.Help, Nargs = Nargs.Zero });
    }

    public string Name { get; }

    public string Prog { get; }

    private ArgParser Add(ArgAction action)
    {
        _actions.Add(action);
        foreach (var option in action.OptionStrings)
        {
            _options.Add((option, action));
        }
        return this;
    }

    private ArgParser Opt(string option, object? fallback = null, bool isInt = false, string[]? choices = null, bool required = false)
    {
        return Add(new ArgAction { Dest = option.TrimStart('-').Replace('-', '_'), OptionStrings = [option], Default = fallback, IsInt = isInt, Choices = choices, Required = required });
    }

    private ArgParser Flag(string option)
    {
        return Add(new ArgAction { Dest = option.TrimStart('-').Replace('-', '_'), OptionStrings = [option], Kind = ActionKind.StoreTrue, Nargs = Nargs.Zero, Default = false });
    }

    private ArgParser Positional(string dest, Nargs nargs = Nargs.One, object? fallback = null, string[]? choices = null)
    {
        return Add(new ArgAction { Dest = dest, Nargs = nargs, Default = fallback, Choices = choices, Required = nargs == Nargs.One });
    }

    private ArgParser Sub(string name)
    {
        var parser = new ArgParser(name);
        _subparsers.Add((name, parser));
        return parser;
    }

    public static ArgParser Build()
    {
        var p = new ArgParser("");
        p.Opt("--owner");
        p.Opt("--owner-pid", 0L, isInt: true);
        p.Add(new ArgAction { Dest = "as_name", OptionStrings = ["--as"] });
        p.Add(new ArgAction { Dest = "action", Kind = ActionKind.Subparsers, Nargs = Nargs.Parser });
        p.Sub("status").Flag("--json").Flag("--probe").Opt("--history", 5L, isInt: true);
        foreach (var name in new[] { "acquire", "queue" })
        {
            p.Sub(name).Opt("--kind", choices: Orchestrator.LONG_KINDS).Opt("--purpose", "").Opt("--requirements", "").Opt("--minutes", 15L, isInt: true)
                .Opt("--wait", isInt: true).Opt("--id").Flag("--keep-processes").Flag("--until-granted");
        }
        foreach (var name in new[] { "finish", "cancel" })
        {
            p.Sub(name).Opt("--id").Opt("--evidence", "").Flag("--keep-processes").Flag("--keep-pie");
        }
        p.Sub("release-pie").Flag("--master").Flag("--past-holder").Opt("--reason", "");
        foreach (var name in new[] { "ready", "begin", "prepare", "heartbeat" })
        {
            p.Sub(name).Opt("--id").Opt("--code-evidence", "").Opt("--blueprint-evidence", "").Opt("--schedule-evidence", "").Opt("--evidence", "")
                .Opt("--editor-pid", 0L, isInt: true).Opt("--map", "");
        }
        p.Sub("guard").Opt("--operation", "Work", choices: ["Work", "Compile", "PieStart", "PieStop", "Inspect"]);
        p.Sub("transfer").Opt("--id").Opt("--to", required: true);
        p.Sub("reorder").Opt("--id", required: true).Opt("--to", required: true, isInt: true).Opt("--reason", required: true);
        p.Sub("recover").Opt("--id", required: true).Opt("--reason", "").Flag("--handoff-confirmed");
        p.Sub("task").Positional("task_action", choices: ["start", "update", "block", "test", "done", "cancel", "handoff", "claim", "list"])
            .Positional("id_or_title", Nargs.Optional).Opt("--next").Opt("--files").Opt("--on", "user").Opt("--why", "").Opt("--evidence", "")
            .Opt("--note", "").Opt("--to", "").Flag("--all");
        p.Sub("hold").Positional("hold_action", Nargs.Optional, "status", ["on", "off", "wait", "status"]).Opt("--by").Opt("--reason").Opt("--source")
            .Flag("--stop-pie").Flag("--stopped-pie").Flag("--user-asked").Opt("--wait", 540L, isInt: true).Flag("--json");
        p.Sub("inbox").Positional("channel", Nargs.Optional).Opt("--wait", 0L, isInt: true);
        p.Sub("msg").Opt("--to", required: true).Opt("--file").Positional("text", Nargs.Optional, "");
        p.Sub("name").Positional("agent_name");
        p.Sub("reap");
        p.Sub("config").Positional("key", choices: ["resurrect", "lane-turn"]).Positional("value", choices: ["on", "off"]);
        p.Sub("hook").Positional("event").Opt("--payload-file");
        p.Sub("daemon");
        return p;
    }

    private static PyDict Texts()
    {
        if (_texts is null)
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AgentManager.Orchestrator.Cli.argparse-help.json")
                ?? throw new InvalidOperationException("argparse-help.json is not embedded");
            using var reader = new StreamReader(stream);
            _texts = PyValue.AsDict(PyJson.Loads(reader.ReadToEnd()));
        }
        return _texts;
    }

    public static string Help(string parser)
    {
        return PyValue.AsStr(PyValue.AsDict(Texts()[parser]).Get("help"));
    }

    public static string Usage(string parser)
    {
        return PyValue.AsStr(PyValue.AsDict(Texts()[parser]).Get("usage"));
    }

    public ParsedArgs Parse(string[] argv)
    {
        var (ns, extras) = ParseKnownArgs([.. argv], new Dictionary<string, object?>(StringComparer.Ordinal));
        if (extras.Count > 0)
        {
            throw Error("unrecognized arguments: " + string.Join(' ', extras));
        }
        return new ParsedArgs(ns);
    }

    private ArgParseExit Error(string message)
    {
        return new ArgParseExit(2, "", Usage(Name) + Prog + ": error: " + message + "\n");
    }

    private (Dictionary<string, object?> Namespace, List<string> Extras) ParseKnownArgs(List<string> args, Dictionary<string, object?> ns)
    {
        foreach (var action in _actions)
        {
            if (!action.Suppressed && !ns.ContainsKey(action.Dest))
            {
                ns[action.Dest] = action.Default;
            }
        }
        List<string> extras;
        try
        {
            extras = ParseCore(args, ns);
        }
        catch (ArgumentError error)
        {
            throw Error(error.ToString());
        }
        if (ns.Remove(UNRECOGNIZED, out var unrecognized) && unrecognized is List<string> more)
        {
            extras.AddRange(more);
        }
        return (ns, extras);
    }

    private sealed class ArgumentError(ArgAction? action, string message) : Exception(message)
    {
        public override string ToString()
        {
            return action is null ? Message : "argument " + action.Name + ": " + Message;
        }
    }

    private sealed record OptionTuple(ArgAction? Action, string OptionString, string? Sep, string? ExplicitArg);

    private ArgAction? Lookup(string option)
    {
        foreach (var (name, action) in _options)
        {
            if (name == option)
            {
                return action;
            }
        }
        return null;
    }

    [GeneratedRegex(@"^-\d+$|^-\d*\.\d+$")]
    private static partial Regex NegativeNumber();

    private List<OptionTuple>? ParseOptional(string arg)
    {
        if (arg.Length == 0 || arg[0] != '-')
        {
            return null;
        }
        var exact = Lookup(arg);
        if (exact is not null)
        {
            return [new OptionTuple(exact, arg, null, null)];
        }
        if (arg.Length == 1)
        {
            return null;
        }
        var eq = arg.IndexOf('=');
        if (eq >= 0)
        {
            var prefix = arg[..eq];
            var action = Lookup(prefix);
            if (action is not null)
            {
                return [new OptionTuple(action, prefix, "=", arg[(eq + 1)..])];
            }
        }
        var tuples = OptionTuples(arg);
        if (tuples.Count > 0)
        {
            return tuples;
        }
        if (NegativeNumber().IsMatch(arg))
        {
            return null;
        }
        if (arg.Contains(' '))
        {
            return null;
        }
        return [new OptionTuple(null, arg, null, null)];
    }

    private List<OptionTuple> OptionTuples(string optionString)
    {
        var result = new List<OptionTuple>();
        var eq = optionString.IndexOf('=');
        var optionPrefix = eq >= 0 ? optionString[..eq] : optionString;
        string? sep = eq >= 0 ? "=" : null;
        string? explicitArg = eq >= 0 ? optionString[(eq + 1)..] : null;
        if (optionString[1] == '-')
        {
            foreach (var (name, action) in _options)
            {
                if (name.StartsWith(optionPrefix, StringComparison.Ordinal))
                {
                    result.Add(new OptionTuple(action, name, sep, explicitArg));
                }
            }
        }
        else
        {
            var shortPrefix = optionString[..2];
            var shortExplicit = optionString[2..];
            foreach (var (name, action) in _options)
            {
                if (name == shortPrefix)
                {
                    result.Add(new OptionTuple(action, name, "", shortExplicit));
                }
                else if (name.StartsWith(optionPrefix, StringComparison.Ordinal))
                {
                    result.Add(new OptionTuple(action, name, sep, explicitArg));
                }
            }
        }
        return result;
    }

    private static string NargsPattern(ArgAction action)
    {
        var option = !action.IsPositional;
        return action.Nargs switch
        {
            Nargs.One => option ? "([A])" : "(-*A-*)",
            Nargs.Optional => option ? "(A?)" : "(-*A?-*)",
            Nargs.Parser => option ? "(A[AO]*)" : "(-*A[-AO]*)",
            _ => option ? "([AO]{0})" : "((?:-*A){0}-*)",
        };
    }

    private static int MatchArgument(ArgAction action, string pattern)
    {
        var m = Regex.Match(pattern, "\\A" + NargsPattern(action));
        if (!m.Success)
        {
            throw new ArgumentError(action, action.Nargs switch
            {
                Nargs.Optional => "expected at most one argument",
                Nargs.One => "expected one argument",
                _ => "expected " + (action.Nargs == Nargs.Zero ? "0" : "1") + " argument",
            });
        }
        return m.Groups[1].Length;
    }

    private static List<int> MatchArgumentsPartial(List<ArgAction> actions, string pattern)
    {
        for (var i = actions.Count; i > 0; i--)
        {
            var regex = "\\A" + string.Concat(actions.Take(i).Select(NargsPattern));
            var m = Regex.Match(pattern, regex);
            if (m.Success)
            {
                var result = Enumerable.Range(1, i).Select(g => m.Groups[g].Length).ToList();
                var end = m.Index + m.Length;
                if (end < pattern.Length && pattern[end] == 'O')
                {
                    while (result.Count > 0 && result[^1] == 0)
                    {
                        result.RemoveAt(result.Count - 1);
                    }
                }
                return result;
            }
        }
        return [];
    }

    private List<string> ParseCore(List<string> argStrings, Dictionary<string, object?> ns)
    {
        var optionIndices = new Dictionary<int, List<OptionTuple>>();
        var patternParts = new System.Text.StringBuilder();
        for (var i = 0; i < argStrings.Count; i++)
        {
            if (argStrings[i] == "--")
            {
                patternParts.Append('-');
                for (i++; i < argStrings.Count; i++)
                {
                    patternParts.Append('A');
                }
                break;
            }
            var tuples = ParseOptional(argStrings[i]);
            if (tuples is null)
            {
                patternParts.Append('A');
            }
            else
            {
                optionIndices[i] = tuples;
                patternParts.Append('O');
            }
        }
        var pattern = patternParts.ToString();
        var seen = new HashSet<ArgAction>();
        var extras = new List<string>();
        var positionals = _actions.Where(a => a.IsPositional).ToList();

        void TakeAction(ArgAction action, List<string> strings, string? optionString = null)
        {
            seen.Add(action);
            var values = GetValues(action, strings);
            switch (action.Kind)
            {
                case ActionKind.Help:
                    throw new ArgParseExit(0, Help(Name), "");
                case ActionKind.StoreTrue:
                    ns[action.Dest] = true;
                    break;
                case ActionKind.Subparsers:
                    var list = (List<string>)values!;
                    var parserName = list[0];
                    ns[action.Dest] = parserName;
                    var sub = _subparsers.First(s => s.Name == parserName).Parser;
                    var (subNs, subExtras) = sub.ParseKnownArgs(list.Skip(1).ToList(), new Dictionary<string, object?>(StringComparer.Ordinal));
                    foreach (var (key, value) in subNs)
                    {
                        ns[key] = value;
                    }
                    if (subExtras.Count > 0)
                    {
                        if (ns.GetValueOrDefault(UNRECOGNIZED) is not List<string> pending)
                        {
                            pending = [];
                            ns[UNRECOGNIZED] = pending;
                        }
                        pending.AddRange(subExtras);
                    }
                    break;
                default:
                    ns[action.Dest] = values;
                    break;
            }
        }

        int ConsumeOptional(int startIndex)
        {
            var tuples = optionIndices[startIndex];
            if (tuples.Count > 1)
            {
                throw new ArgumentError(null, "ambiguous option: " + argStrings[startIndex] + " could match " + string.Join(", ", tuples.Select(t => t.OptionString)));
            }
            var (action, optionString, sep, explicitArg) = tuples[0];
            var actionTuples = new List<(ArgAction Action, List<string> Args, string Option)>();
            int stop;
            while (true)
            {
                if (action is null)
                {
                    extras.Add(argStrings[startIndex]);
                    return startIndex + 1;
                }
                if (explicitArg is not null)
                {
                    var argCount = MatchArgument(action, "A");
                    if (argCount == 0 && optionString[1] != '-' && explicitArg.Length > 0)
                    {
                        if (!string.IsNullOrEmpty(sep) || explicitArg[0] == '-')
                        {
                            throw new ArgumentError(action, "ignored explicit argument " + PyStr.Repr(explicitArg));
                        }
                        actionTuples.Add((action, [], optionString));
                        optionString = optionString[0] + explicitArg[..1];
                        var next = Lookup(optionString);
                        if (next is not null)
                        {
                            action = next;
                            explicitArg = explicitArg[1..];
                            if (explicitArg.Length == 0)
                            {
                                sep = explicitArg = null;
                            }
                            else if (explicitArg[0] == '=')
                            {
                                sep = "=";
                                explicitArg = explicitArg[1..];
                            }
                            else
                            {
                                sep = "";
                            }
                        }
                        else
                        {
                            extras.Add(optionString[0] + explicitArg);
                            stop = startIndex + 1;
                            break;
                        }
                    }
                    else if (argCount == 1)
                    {
                        stop = startIndex + 1;
                        actionTuples.Add((action, [explicitArg], optionString));
                        break;
                    }
                    else
                    {
                        throw new ArgumentError(action, "ignored explicit argument " + PyStr.Repr(explicitArg));
                    }
                }
                else
                {
                    var start = startIndex + 1;
                    var argCount = MatchArgument(action, pattern[start..]);
                    stop = start + argCount;
                    actionTuples.Add((action, argStrings.GetRange(start, argCount), optionString));
                    break;
                }
            }
            foreach (var (a, args, option) in actionTuples)
            {
                TakeAction(a, args, option);
            }
            return stop;
        }

        int ConsumePositionals(int startIndex)
        {
            var argCounts = MatchArgumentsPartial(positionals, pattern[startIndex..]);
            for (var k = 0; k < argCounts.Count; k++)
            {
                var action = positionals[k];
                var count = argCounts[k];
                var args = argStrings.GetRange(startIndex, count);
                if (action.Nargs == Nargs.Parser)
                {
                    if (pattern[startIndex] == '-')
                    {
                        args.Remove("--");
                    }
                }
                else if (pattern.IndexOf('-', startIndex, count) >= 0)
                {
                    args.Remove("--");
                }
                startIndex += count;
                TakeAction(action, args);
            }
            positionals.RemoveRange(0, argCounts.Count);
            return startIndex;
        }

        var cursor = 0;
        var maxOptionIndex = optionIndices.Count > 0 ? optionIndices.Keys.Max() : -1;
        while (cursor <= maxOptionIndex)
        {
            var nextOption = cursor;
            while (nextOption <= maxOptionIndex && !optionIndices.ContainsKey(nextOption))
            {
                nextOption++;
            }
            if (cursor != nextOption)
            {
                var end = ConsumePositionals(cursor);
                if (end > cursor)
                {
                    cursor = end;
                    continue;
                }
                cursor = end;
            }
            if (!optionIndices.ContainsKey(cursor))
            {
                extras.AddRange(argStrings.GetRange(cursor, nextOption - cursor));
                cursor = nextOption;
            }
            cursor = ConsumeOptional(cursor);
        }
        var stopIndex = ConsumePositionals(cursor);
        extras.AddRange(argStrings.Skip(stopIndex));

        var required = _actions.Where(a => !seen.Contains(a) && a.Required).Select(a => a.Name).ToList();
        if (required.Count > 0)
        {
            throw new ArgumentError(null, "the following arguments are required: " + string.Join(", ", required));
        }
        return extras;
    }

    private object? GetValues(ArgAction action, List<string> strings)
    {
        if (strings.Count == 0 && action.Nargs == Nargs.Optional)
        {
            var value = action.Default;
            if (value is string s)
            {
                value = GetValue(action, s);
                CheckValue(action, value);
            }
            return value;
        }
        if (strings.Count == 1 && action.Nargs is Nargs.One or Nargs.Optional)
        {
            var value = GetValue(action, strings[0]);
            CheckValue(action, value);
            return value;
        }
        if (action.Nargs == Nargs.Parser)
        {
            var parserName = strings[0];
            if (!_subparsers.Any(s => s.Name == parserName))
            {
                throw new ArgumentError(action, "invalid choice: " + PyStr.Repr(parserName) + " (choose from " + string.Join(", ", _subparsers.Select(s => s.Name)) + ")");
            }
            return strings;
        }
        return strings;
    }

    private static object? GetValue(ArgAction action, string text)
    {
        if (!action.IsInt)
        {
            return text;
        }
        if (PyInt.TryParse(text, out var value))
        {
            return value;
        }
        throw new ArgumentError(action, "invalid int value: " + PyStr.Repr(text));
    }

    private static void CheckValue(ArgAction action, object? value)
    {
        if (action.Choices is not null && !(value is string s && action.Choices.Contains(s)))
        {
            throw new ArgumentError(action, "invalid choice: " + PyStr.Repr(PyValue.ToStr(value)) + " (choose from " + string.Join(", ", action.Choices) + ")");
        }
    }
}
