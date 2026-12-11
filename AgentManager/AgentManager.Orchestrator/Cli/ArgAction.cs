namespace AgentManager.Orchestrator.Cli;

public enum Nargs
{
    One,
    Optional,
    Zero,
    Parser,
}

public enum ActionKind
{
    Store,
    StoreTrue,
    Help,
    Subparsers,
}

/// <summary>One argparse action: an option or a positional, with its dest, default, type and choices.</summary>
public sealed class ArgAction
{
    public required string Dest { get; init; }

    public string[] OptionStrings { get; init; } = [];

    public ActionKind Kind { get; init; } = ActionKind.Store;

    public Nargs Nargs { get; init; } = Nargs.One;

    public bool IsInt { get; init; }

    public string[]? Choices { get; init; }

    public object? Default { get; init; }

    public bool Required { get; init; }

    public bool Suppressed => Kind == ActionKind.Help;

    public bool IsPositional => OptionStrings.Length == 0;

    /// <summary>argparse's _get_action_name: what an error message calls this argument.</summary>
    public string Name => IsPositional ? Dest : string.Join('/', OptionStrings);
}
