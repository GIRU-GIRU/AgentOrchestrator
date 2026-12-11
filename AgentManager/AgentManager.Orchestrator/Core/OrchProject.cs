using System.Text.Json;
using System.Text.RegularExpressions;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Core;

/// <summary>
/// orch.py's find_uproject / use_project / deploy_pattern: everything that names the game comes from the project file. Its stem
/// is the name, `&lt;Name&gt;Editor` the editor target, `&lt;Name&gt;`, `&lt;Name&gt;Client` and `&lt;Name&gt;Server` the game executables.
/// With no project file no editor or game process is this project's.
/// </summary>
public sealed class OrchProject
{
    public const string DEFAULT_DEPLOY_PATTERN = @"\bsteamcmd(\.exe)?\b.*\+run_app_build|\bbutler(\.exe)?\s+push\b|(^|[\\/\s""'])deploy\.(cmd|bat|ps1|sh)\b";

    private const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static readonly Regex NEVER = new("(?!)");

    public OrchProject(string root, string uproject, string? deployPattern = null)
    {
        Root = root;
        Uproject = uproject;
        Name = uproject.Length > 0 ? Path.GetFileNameWithoutExtension(uproject) : "";
        EditorTarget = Name.Length > 0 ? Name + "Editor" : "";
        UhtTimestamps = ["Intermediate", "Build", "Win64", EditorTarget, EditorTarget + ".uhttimestamps"];
        FullBuildWords = [EditorTarget.ToLowerInvariant(), "win64", "development"];
        var name = Regex.Escape(Name);
        if (Name.Length > 0)
        {
            RxUproject = new Regex(@"(^|[\\/""'\s])" + name + @"\.uproject([""'\s]|$)", I);
            RxGameProcess = new Regex("^" + name + @"(client|server)?(-win64-\w+)?\.exe$", I);
            RxGameExe = new Regex(@"\b" + name + @"(Client|Server)?(-Win64-\w+)?\.exe", I);
            RxUeWord = new Regex("Unreal|LiveCodingConsole|" + name, I);
        }
        else
        {
            RxUproject = RxGameProcess = RxGameExe = NEVER;
            RxUeWord = new Regex("Unreal|LiveCodingConsole", I);
        }
        RxDeploy = DeployPattern(deployPattern);
    }

    /// <summary>PROJECT: the folder that holds Tools/Orchestrator/orch.cmd.</summary>
    public string Root { get; }

    /// <summary>UPROJECT: the project file's absolute path, or "" when there is none.</summary>
    public string Uproject { get; }

    public string Name { get; }

    public string EditorTarget { get; }

    public string[] UhtTimestamps { get; }

    public HashSet<string> FullBuildWords { get; }

    public Regex RxUproject { get; }

    public Regex RxGameProcess { get; }

    public Regex RxGameExe { get; }

    public Regex RxUeWord { get; }

    public Regex RxDeploy { get; }

    /// <summary>ORCH_UPROJECT (absolute, or relative to the project root), else the single *.uproject in the root; "" when there is none or more than one.</summary>
    public static string FindUproject(string root, string? overridePath)
    {
        if (!string.IsNullOrEmpty(overridePath))
        {
            return PyPath.AbsPath(PyPath.Join(root, overridePath));
        }
        try
        {
            var found = Directory.GetFiles(root, "*.uproject").Where(f => !Path.GetFileName(f).StartsWith('.')).ToList();
            return found.Count == 1 ? PyPath.AbsPath(found[0]) : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "";
        }
    }

    public static OrchProject Find(string root, Func<string, string?> getEnv)
    {
        return new OrchProject(root, FindUproject(root, getEnv("ORCH_UPROJECT")), getEnv("ORCH_DEPLOY_PATTERN"));
    }

    /// <summary>ORCH_DEPLOY_PATTERN, a regular expression, replaces the default; one that does not compile is ignored.</summary>
    private static Regex DeployPattern(string? custom)
    {
        if (!string.IsNullOrEmpty(custom))
        {
            try
            {
                return new Regex(custom, I);
            }
            catch (ArgumentException)
            {
            }
        }
        return new Regex(DEFAULT_DEPLOY_PATTERN, I);
    }

    public bool NamedLikeGame(string name)
    {
        return Name.Length > 0 && name.StartsWith(Name.ToLowerInvariant(), StringComparison.Ordinal);
    }

    /// <summary>The project's EngineAssociation, or "" when the project file has none or cannot be read.</summary>
    public string Association()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Uproject));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("EngineAssociation", out var value))
            {
                return "";
            }
            return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or NotSupportedException)
        {
            return "";
        }
    }

    /// <summary>Engine folders to look in, best first: UE_ROOT, then the engine the project's EngineAssociation names (EngineCheck).</summary>
    public List<string> EngineRoots(Func<string, string?> getEnv)
    {
        var roots = new List<string> { getEnv("UE_ROOT") ?? "" };
        if (Uproject.Length > 0)
        {
            roots.Add(EngineCheck.EngineRoot(Uproject, getEnv) ?? "");
        }
        return roots.Where(r => r.Length > 0).ToList();
    }
}
