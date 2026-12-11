using System.Globalization;
using System.Text;
using AgentManager.Core.Diagnostics;

namespace AgentManager.Core.Sfx;

/// <summary>What the user exported and where in the game it goes, in their words; the take's character and folder say whose voice it is.</summary>
public sealed record SfxHandoff(string Said, string Game, IReadOnlyList<string> Files, string Take, string Character, string Folder);

/// <summary><see cref="IsStarted"/> is false when this run may not start agents (a probe or a scratch run): the brief is still written.</summary>
public sealed record SfxHandoffResult(string BriefPath, string Title, bool IsStarted);

/// <summary>
/// Hands exported files to a project agent: a Claude Code started in the project with a brief, so the sound reaches the game
/// through the project's own audio pipeline and skills. The brief is a file beside the recordings, so the user's words never pass
/// through a command line, and it is kept as the record of the ask.
/// </summary>
public sealed class SfxGameHandoff
{
    private const int MAX_TITLE_CHARS = 60;

    public const string TITLE_PREFIX = "SFX in game: ";

    private const string BRIEF_PROMPT_START = "Read the brief at ";

    private const string HANDOFFS_FOLDER = "handoffs";

    private readonly Func<string> projectFolder;

    private readonly Action<string, string, string> run;

    public SfxGameHandoff(string briefsDirectory, Func<string> projectFolder, string agentCommand, bool mayStart, Action<string, string, string>? run = null)
    {
        BriefsDirectory = briefsDirectory;
        this.projectFolder = projectFolder;
        AgentCommand = agentCommand;
        MayStart = mayStart;
        this.run = run ?? Windows.Launcher.RunInTerminal;
    }

    public string BriefsDirectory { get; }

    public string AgentCommand { get; }

    public bool MayStart { get; }

    public SfxHandoffResult Start(SfxHandoff handoff, DateTimeOffset at)
    {
        Directory.CreateDirectory(BriefsDirectory);
        var stem = RecordingsStore.SafeName(handoff.Game);
        var path = Path.Combine(BriefsDirectory, at.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + (stem.Length > 40 ? stem[..40] : stem) + ".md");
        File.WriteAllText(path, Brief(handoff), new UTF8Encoding(false));
        var title = Title(handoff.Game);
        if (!MayStart)
        {
            AppLog.Info("sfx", $"game hand-off brief written, no agent started (a probe or scratch run): {path}");
            return new SfxHandoffResult(path, title, false);
        }

        var folder = projectFolder();
        run(Command(AgentCommand, title, path), folder, title);
        AppLog.Info("sfx", $"game agent started in {folder} as \"{title}\" with {path}");
        return new SfxHandoffResult(path, title, true);
    }

    public static bool IsBriefPrompt(string? prompt) => prompt is not null && prompt.StartsWith(BRIEF_PROMPT_START, StringComparison.Ordinal) && prompt.Contains(HANDOFFS_FOLDER, StringComparison.OrdinalIgnoreCase);

    /// <summary>The agent's first prompt only names the brief: the command line goes through Windows Terminal and <c>cmd /c</c>.</summary>
    public static string Command(string agentCommand, string title, string briefPath)
    {
        if (briefPath.IndexOfAny(['"', '%', '&', '|', '<', '>', '^', '!']) >= 0)
        {
            throw new ArgumentException($"The brief's path cannot go on a command line: {briefPath}");
        }

        return $"{agentCommand} -n \"{title}\" \"{BRIEF_PROMPT_START}{briefPath} and do what it asks.\"";
    }

    /// <summary>The session's name, so the game agent's card says what it is doing; only characters a command line takes plainly.</summary>
    public static string Title(string game)
    {
        var kept = new string(game.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '\'' or '.' or ',' or '/').ToArray());
        var clean = RecordingsStore.CleanLabel(kept, MAX_TITLE_CHARS);
        return TITLE_PREFIX + (clean.Length == 0 ? "recorded sound" : clean);
    }

    public static string Brief(SfxHandoff handoff)
    {
        var place = handoff.Character.Length == 0 ? "unfiled" : handoff.Folder.Length == 0 ? handoff.Character : handoff.Character + " / " + handoff.Folder;
        var text = new StringBuilder();
        text.Append("# Put the user's recorded sound in the game\n\n");
        text.Append("The user recorded this in Agent Manager's SFX recorder (`s`) and told its agent: \"").Append(handoff.Said).Append("\"\n\n");
        text.Append("Where it goes in the game, in their words: **").Append(handoff.Game).Append("**\n\n");
        text.Append("The take: ").Append(handoff.Take.Length == 0 ? "untitled" : handoff.Take).Append(" (").Append(place).Append(").\n\n");
        text.Append("The files, finished by the recorder (cropped, processed and peak-normalised; each has a JSON beside it saying how it was made):\n\n");
        foreach (var file in handoff.Files)
        {
            text.Append("- `").Append(file).Append("`\n");
        }

        text.Append("""

            Do it the way this project adds audio (load the project's audio skill or docs first, if it has them):

            1. Find the sound event or asset the user means. If it is not clear which, or none exists yet (a new one needs code or a Blueprint to play it), ask the user before you make anything.
            2. Several files are usually takes of one sound for the event to pick between; ask if they look like different sounds.
               For more files (other takes, a whole folder or character, another version of the voice, more variations), use the `sfx` MCP
               tools: `sfx_list` shows the takes by character and folder and the voice's versions, `sfx_export` renders them in the user's
               running Agent Manager. Never start another Agent Manager to export.
            3. These are the user's own recordings, not licensed, downloaded or generated audio, so they may go into the project's tracked source audio.
            4. Replace the existing sound's audio in place where the project allows it, so everything that plays it keeps working.
            5. Level them against the project's own sounds as it plays them: the recorder's peak is not the project's level.
            6. Rebuild whatever the project's audio tools need only while nothing is running the project, check out what you change, and submit nothing.
            7. End with `orch.cmd task test` naming what to listen for and where, and tell the user the same. Nobody has heard it in game until they have.

            """);
        return text.ToString();
    }
}
