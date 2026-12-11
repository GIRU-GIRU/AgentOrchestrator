using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Core;

/// <summary>
/// The engine the project asks for, with the same rules as Tools/Orchestrator/tools/engine_check.py (which the Python editor tools use):
/// EngineRoot (the engine folder the project asks for) and Check (the ENGINE CHECK line). EngineAssociation resolves the way the engine's Windows desktop platform resolves
/// it: a version such as "5.6" is the Launcher's UE_5.6 entry in LauncherInstalled.dat, then the old launcher's registry key,
/// then the Launcher's default folder; any other name is a source build under HKCU\Software\Epic Games\Unreal Engine\Builds.
/// Environment reads (UE_ROOT, ProgramData, ProgramFiles) go through the caller's getEnv, so tests can point them elsewhere.
/// </summary>
public static partial class EngineCheck
{
    /// <summary>A registry value: (HKLM rather than HKCU, key, value name) to the string, or null. Tests pass a fake.</summary>
    public delegate string? RegistryReader(bool localMachine, string key, string name);

    public const int EXIT_FOUND = 0;
    public const int EXIT_MISSING = 1;
    public const int EXIT_UNKNOWN = 2;

    public const string LEGACY_LAUNCHER_KEY = @"SOFTWARE\EpicGames\Unreal Engine";
    public const string SOURCE_BUILDS_KEY = @"Software\Epic Games\Unreal Engine\Builds";
    private const string LAUNCHER_DEFAULT_FOLDER = "the Launcher default folder";

    [GeneratedRegex(@"^\d+\.\d+$")]
    private static partial Regex VersionAssociation();

    /// <summary>The engine folder (the one holding Engine/) the project asks for, or null.</summary>
    public static string? EngineRoot(string projectFile, Func<string, string?> getEnv, RegistryReader? registry = null)
    {
        var overrideRoot = UeRoot(getEnv);
        if (overrideRoot is not null)
        {
            return overrideRoot;
        }
        var association = AssociationOf(projectFile);
        if (association.Length == 0 || !OperatingSystem.IsWindows())
        {
            return null;
        }
        return Locate(association, getEnv, registry ?? RegistryValue).Found?.Folder;
    }

    /// <summary>(exit code, the one line engine_check.py would print). Only EXIT_MISSING's line is ever shown by the orchestrator.</summary>
    public static (int Code, string Line) Check(string projectFile, Func<string, string?> getEnv, RegistryReader? registry = null)
    {
        var name = Path.GetFileName(projectFile);
        object? data;
        try
        {
            data = ReadJson(projectFile);
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            return (EXIT_UNKNOWN, "Engine check skipped: cannot read " + projectFile + " (" + e.Message + ").");
        }
        if (data is not PyDict dict)
        {
            return (EXIT_UNKNOWN, "Engine check skipped: cannot read " + projectFile + ".");
        }
        var association = dict.Get("EngineAssociation") is string s ? s.Trim() : "";
        if (association.Length == 0)
        {
            return (EXIT_UNKNOWN, "Engine check skipped: " + name + " names no EngineAssociation.");
        }
        var isVersion = VersionAssociation().IsMatch(association);
        var overrideRoot = UeRoot(getEnv);
        if (overrideRoot is not null)
        {
            var version = EngineVersion(overrideRoot)!.Value;
            if (!isVersion || version.Short == association)
            {
                return (EXIT_FOUND, "Engine OK: " + name + " needs " + association + "; Unreal Engine " + version.Full + " is at " + overrideRoot + " (UE_ROOT).");
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            return (EXIT_UNKNOWN, "Engine check skipped: it reads the Windows engine registrations only; set UE_ROOT.");
        }
        var (found, wrong) = Locate(association, getEnv, registry ?? RegistryValue);
        if (found is not null)
        {
            return (EXIT_FOUND, "Engine OK: " + name + " needs " + association + "; Unreal Engine " + found.Value.Full + " is at " + found.Value.Folder + " (" + found.Value.Source + ").");
        }
        if (overrideRoot is not null)
        {
            wrong.Insert(0, "UE_ROOT is " + overrideRoot + ", which holds Unreal Engine " + EngineVersion(overrideRoot)!.Value.Full);
        }
        var detail = wrong.Count > 0 ? " (" + string.Join("; ", wrong) + ")" : "";
        if (isVersion)
        {
            return (EXIT_MISSING, "ENGINE CHECK: " + name + " needs Unreal Engine " + association + " and this machine does not have it" + detail + ". Tell the user before "
                + "any build, editor launch or asset save: install " + association + " from the Epic Games Launcher (Library > Engine Versions > +) or set "
                + "UE_ROOT to it, close any editor of the old version, then rebuild.");
        }
        return (EXIT_MISSING, "ENGINE CHECK: " + name + " needs the source engine build registered as " + association + " and this machine has none under "
            + "HKCU\\" + SOURCE_BUILDS_KEY + detail + ". Tell the user before any build or editor launch; register the build (its Setup or UnrealVersionSelector) "
            + "or set UE_ROOT. A local change to the project's EngineAssociation is the usual cause.");
    }

    /// <summary>The project's EngineAssociation, stripped, or "" when it cannot be read.</summary>
    public static string AssociationOf(string projectFile)
    {
        try
        {
            return ReadJson(projectFile) is PyDict dict && dict.Get("EngineAssociation") is string s ? s.Trim() : "";
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            return "";
        }
    }

    /// <summary>("5.6", "5.6.1") from the folder's Engine/Build/Build.version, or null when it holds no engine.</summary>
    public static (string Short, string Full)? EngineVersion(string folder)
    {
        try
        {
            if (ReadJson(PyPath.Join(folder, @"Engine\Build\Build.version")) is not PyDict data
                || !data.ContainsKey("MajorVersion") || !data.ContainsKey("MinorVersion"))
            {
                return null;
            }
            var major = PyIntOf(data.Get("MajorVersion"));
            var minor = PyIntOf(data.Get("MinorVersion"));
            var patchValue = data.Get("PatchVersion");
            var patch = PyValue.Truthy(patchValue) ? PyIntOf(patchValue) : BigInteger.Zero;
            if (major is null || minor is null || patch is null)
            {
                return null;
            }
            return (major + "." + minor, major + "." + minor + "." + patch);
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            return null;
        }
    }

    private static string? UeRoot(Func<string, string?> getEnv)
    {
        var root = getEnv("UE_ROOT") ?? "";
        return root.Length > 0 && EngineVersion(root) is not null ? root : null;
    }

    private static ((string Folder, string Source, string Full)? Found, List<string> Wrong) Locate(string association, Func<string, string?> getEnv, RegistryReader registry)
    {
        var isVersion = VersionAssociation().IsMatch(association);
        var candidates = Registrations(association, getEnv, registry);
        if (isVersion)
        {
            var programFiles = getEnv("ProgramFiles");
            var defaultRoot = PyPath.Join(string.IsNullOrEmpty(programFiles) ? @"C:\Program Files" : programFiles, "Epic Games");
            candidates.Add((LAUNCHER_DEFAULT_FOLDER, PyPath.Join(defaultRoot, "UE_" + association)));
        }
        var wrong = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (source, folder) in candidates)
        {
            if (!seen.Add(PyPath.NormCase(PyPath.NormPath(folder))))
            {
                continue;
            }
            var version = EngineVersion(folder);
            if (version is not null && (!isVersion || version.Value.Short == association))
            {
                return ((folder, source, version.Value.Full), wrong);
            }
            if (source != LAUNCHER_DEFAULT_FOLDER)
            {
                wrong.Add(source + " lists it at " + folder + ", which holds " + (version is not null ? "Unreal Engine " + version.Value.Full : "no engine"));
            }
        }
        return (null, wrong);
    }

    private static List<(string Source, string Folder)> Registrations(string association, Func<string, string?> getEnv, RegistryReader registry)
    {
        var found = new List<(string, string)>();
        if (VersionAssociation().IsMatch(association))
        {
            found.AddRange(LauncherInstalls(getEnv).Where(i => i.App == "UE_" + association).Select(i => ("the Epic Games Launcher", i.Folder)));
            if (registry(true, LEGACY_LAUNCHER_KEY + "\\" + association, "InstalledDirectory") is { Length: > 0 } legacy)
            {
                found.Add(("the old launcher registry key", legacy));
            }
        }
        if (registry(false, SOURCE_BUILDS_KEY, association) is { Length: > 0 } build)
        {
            found.Add(("the source builds registry key", build));
        }
        return found;
    }

    private static List<(string App, string Folder)> LauncherInstalls(Func<string, string?> getEnv)
    {
        var programData = getEnv("ProgramData");
        var list = PyPath.Join(string.IsNullOrEmpty(programData) ? @"C:\ProgramData" : programData, "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");
        var installs = new List<(string, string)>();
        try
        {
            if (ReadJson(list) is PyDict data && data.Get("InstallationList") is List<object?> entries)
            {
                foreach (var entry in entries)
                {
                    if (entry is PyDict d && d.Get("InstallLocation") is string { Length: > 0 } folder)
                    {
                        installs.Add((d.Get("AppName") as string ?? "", folder));
                    }
                }
            }
        }
        catch (Exception e) when (IsReadFailure(e))
        {
        }
        return installs;
    }

    private static string? RegistryValue(bool localMachine, string key, string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            using var handle = (localMachine ? Microsoft.Win32.Registry.LocalMachine : Microsoft.Win32.Registry.CurrentUser).OpenSubKey(key);
            return handle?.GetValue(name) as string;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>json.load of a utf-8-sig file.</summary>
    private static object? ReadJson(string path)
    {
        var text = File.ReadAllText(path, new System.Text.UTF8Encoding(false, true));
        return PyJson.Loads(text.StartsWith('\ufeff') ? text[1..] : text);
    }

    private static bool IsReadFailure(Exception e)
    {
        return e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PyException
            or System.Text.DecoderFallbackException;
    }

    /// <summary>Python's int() of a JSON value, or null where it raises.</summary>
    private static BigInteger? PyIntOf(object? value)
    {
        switch (value)
        {
            case bool b:
                return b ? BigInteger.One : BigInteger.Zero;
            case long l:
                return l;
            case BigInteger big:
                return big;
            case double d:
                return double.IsFinite(d) ? new BigInteger(Math.Truncate(d)) : null;
            case string s:
                var text = s.Trim().Replace("_", "", StringComparison.Ordinal);
                return s.Trim().Length > 0 && !s.Trim().StartsWith('_') && !s.Trim().EndsWith('_') && !s.Contains("__", StringComparison.Ordinal)
                    && BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
            default:
                return null;
        }
    }
}
