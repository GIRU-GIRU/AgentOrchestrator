using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentManager.Core.Diagnostics;

namespace AgentManager.Core.Sfx;

/// <summary>One exchange with the SFX agent on a take: what the user asked, what it said, and the knobs it left.</summary>
public sealed class SfxAgentTurn
{
    public string Said { get; set; } = "";

    public string Reply { get; set; } = "";

    public Dictionary<string, double> Recipe { get; set; } = [];

    public DateTimeOffset At { get; set; }

    /// <summary>The agent answered a question and changed nothing: no version, no play button.</summary>
    public bool IsAnswerOnly { get; set; }

    /// <summary>The user's verdict on this version: 1 liked (▲ or exported), -1 rejected (▼), 0 none.</summary>
    public int Rating { get; set; }

    /// <summary>Lessons this answer added to what the agent knows about the user, shown under the reply.</summary>
    public List<string> Learned { get; set; } = [];

    /// <summary>What the recorder did on this answer's behalf (the files it exported, the game agent it started), shown under it.</summary>
    public List<string> Done { get; set; } = [];

    /// <summary>
    /// Sent and not answered: saved the moment the user sent it (<see cref="SfxAsking"/>), so their words survive the recorder or the
    /// manager closing. One the agent failed on says why in <see cref="Reply"/>; either is offered to send again.
    /// </summary>
    public bool IsUnanswered { get; set; }

    /// <summary>The user typed it (a verdict like "▲ I like v3" is not): only typed words may export, sent again or not.</summary>
    public bool IsTyped { get; set; }

    /// <summary>An export the answer asked for that waits for a recorder to render it, from <see cref="PendingTake"/>.</summary>
    public SfxExportRequest? PendingExport { get; set; }

    public string PendingTake { get; set; } = "";
}

/// <summary>What the agent is told about the clip it cannot hear.</summary>
public sealed record SfxClipFacts(double Seconds, double PeakDb, double LoudnessDb, double NoiseFloorDb, double PitchHz, double BrightnessHz)
{
    private const int DECIMATION = 4;

    private const double LOUD_WINDOW_SECONDS = 0.05;

    private const double LOUD_WITHIN_DB = 20;

    public static SfxClipFacts Measure(ReadOnlySpan<float> clip, int rate, double noiseFloorDb)
    {
        if (clip.Length == 0 || rate <= 0)
        {
            return new SfxClipFacts(0, -200, -200, noiseFloorDb, 0, 0);
        }

        var peak = 0f;
        var crossings = 0;
        for (var i = 0; i < clip.Length; i++)
        {
            peak = Math.Max(peak, Math.Abs(clip[i]));
            if (i > 0 && (clip[i - 1] < 0) != (clip[i] < 0))
            {
                crossings++;
            }
        }

        var window = Math.Max(1, (int)(LOUD_WINDOW_SECONDS * rate));
        var levels = new List<(int At, double Db)>();
        for (var at = 0; at + window <= clip.Length; at += window)
        {
            var sum = 0.0;
            for (var i = at; i < at + window; i++)
            {
                sum += clip[i] * (double)clip[i];
            }

            levels.Add((at, 10 * Math.Log10((sum / window) + 1e-20)));
        }

        var loudest = levels.Count == 0 ? (At: 0, Db: 20 * Math.Log10(peak + 1e-10)) : levels.MaxBy(level => level.Db);
        var loud = levels.Where(level => level.Db >= loudest.Db - LOUD_WITHIN_DB).ToList();
        var loudness = loud.Count == 0 ? loudest.Db : 10 * Math.Log10(loud.Average(level => Math.Pow(10, level.Db / 10)));
        var pitch = Pitch(clip, rate, loudest.At, window);
        var seconds = clip.Length / (double)rate;
        return new SfxClipFacts(seconds, 20 * Math.Log10(peak + 1e-10), loudness, noiseFloorDb, pitch, crossings / seconds / 2);
    }

    /// <summary>The fundamental around the loudest moment by normalised autocorrelation on a quarter-rate copy; 0 when it is not voiced.</summary>
    private static double Pitch(ReadOnlySpan<float> clip, int rate, int loudestAt, int window)
    {
        var low = rate / DECIMATION;
        var span = Math.Min(clip.Length, (int)(0.2 * rate));
        var from = Math.Clamp(loudestAt + (window / 2) - (span / 2), 0, Math.Max(0, clip.Length - span));
        var y = new double[span / DECIMATION];
        for (var i = 0; i < y.Length; i++)
        {
            var sum = 0.0;
            for (var j = 0; j < DECIMATION; j++)
            {
                sum += clip[from + (i * DECIMATION) + j];
            }

            y[i] = sum / DECIMATION;
        }

        var minLag = low / 500;
        var maxLag = Math.Min(low / 60, y.Length / 2);
        var best = 0.0;
        var bestLag = 0;
        for (var lag = minLag; lag <= maxLag; lag++)
        {
            double dot = 0, a = 0, b = 0;
            for (var i = 0; i + lag < y.Length; i++)
            {
                dot += y[i] * y[i + lag];
                a += y[i] * y[i];
                b += y[i + lag] * y[i + lag];
            }

            var score = dot / Math.Sqrt((a * b) + 1e-20);
            if (score > best)
            {
                best = score;
                bestLag = lag;
            }
        }

        return best < 0.5 || bestLag == 0 ? 0 : low / (double)bestLag;
    }
}

/// <summary>
/// The user asked in words for an export: every clip or the selected one, a name and a count when they gave them (empty and 0 keep
/// the recorder's), and <see cref="Game"/>, where in the game it goes in their words, when they asked for it in the game.
/// </summary>
public sealed record SfxExportRequest(bool IsAll, string Name, int Variations, string Game);

/// <summary><see cref="Lessons"/> is the agent's whole new list when it learned something, null when it did not.</summary>
public sealed record SfxAgentReply(Dictionary<string, double> Recipe, string Say, bool IsFresh, IReadOnlyList<string>? Lessons = null, SfxExportRequest? Export = null);

public sealed class SfxAgentException(string message) : Exception(message);

/// <summary>
/// The recorder's own agent: Claude Code run headless (<c>claude -p</c>) on the user's own login, chosen over an API
/// key, with the SFX skill as its whole system prompt and no tools. It cannot hear: it reads the
/// user's words, the clip's measurements, the knobs as they are and what was said before, and answers through a JSON
/// schema with knob changes and one line for the user. It runs in its own folder, which <c>AgentHub</c> keeps off the
/// grid, saves no session, and loads no settings, so no hook or project file reaches it.
/// </summary>
public sealed class SfxAgent
{
    public const string MODEL = "opus";

    public const string EFFORT = "medium";

    private const int HISTORY_TURNS = 12;

    public const int MAX_LESSONS = 25;

    private const int MAX_LESSON_CHARS = 300;

    public const int MAX_EXPORT_NAME_CHARS = 60;

    public const int MAX_GAME_CHARS = 300;

    /// <summary>Marks a lesson the user typed: a rule the agent may not drop or soften.</summary>
    public const string USER_LESSON = "(you were told) ";

    private static readonly TimeSpan TIMEOUT = TimeSpan.FromMinutes(3);

    public SfxAgent(string workFolder, string skillFile, string command)
    {
        WorkFolder = workFolder;
        SkillFile = skillFile;
        Command = command;
    }

    public string WorkFolder { get; }

    public string SkillFile { get; }

    public string Command { get; }

    public async Task<SfxAgentReply> AskAsync(string said, IReadOnlyDictionary<string, double> current, IReadOnlyList<SfxAgentTurn> history, IReadOnlyList<string> lessons, SfxClipFacts? facts, CancellationToken cancel)
    {
        if (!File.Exists(SkillFile))
        {
            throw new SfxAgentException($"The SFX agent's skill is missing ({SkillFile}).");
        }

        Directory.CreateDirectory(WorkFolder);
        var start = new ProcessStartInfo(Command)
        {
            WorkingDirectory = WorkFolder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in Arguments(SkillFile))
        {
            start.ArgumentList.Add(argument);
        }

        var clock = Stopwatch.StartNew();
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new SfxAgentException($"Claude Code could not be started ({Command}): {exception.Message}");
        }

        AppLog.Info("sfx", $"agent asked (pid {process.Id}): \"{said}\"");
        var output = process.StandardOutput.ReadToEndAsync(cancel);
        var errors = process.StandardError.ReadToEndAsync(cancel);
        await process.StandardInput.WriteAsync(Prompt(said, current, history, lessons, facts).AsMemory(), cancel);
        process.StandardInput.Close();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TIMEOUT);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw cancel.IsCancellationRequested ? new OperationCanceledException(cancel) : new SfxAgentException($"The SFX agent did not answer within {TIMEOUT.TotalMinutes:0} minutes.");
        }

        var text = await output;
        var problem = (await errors).Trim();
        if (text.Trim().Length == 0)
        {
            throw new SfxAgentException(problem.Length > 0 ? "Claude Code: " + Last(problem) : $"Claude Code exited with {process.ExitCode} and said nothing.");
        }

        var reply = Read(text, current);
        AppLog.Info("sfx", $"agent answered in {clock.Elapsed.TotalSeconds:F1} s ({(reply.IsFresh ? "fresh" : "from the current knobs")}{(reply.Lessons is null ? "" : $", {reply.Lessons.Count} lessons")}): {reply.Say}");
        return reply;
    }

    public static IReadOnlyList<string> Arguments(string skillFile)
    {
        return
        [
            "-p", "--output-format", "json", "--json-schema", Schema(), "--no-session-persistence", "--tools", "", "--setting-sources", "",
            "--model", MODEL, "--effort", EFFORT, "--system-prompt-file", skillFile,
        ];
    }

    /// <summary>The answer's shape; each knob's range is in it, so Claude Code validates the numbers before they arrive.</summary>
    public static string Schema()
    {
        var knobs = new JsonObject();
        foreach (var knob in SfxKnobs.All)
        {
            knobs[knob.Id] = new JsonObject { ["type"] = "number", ["minimum"] = knob.Min, ["maximum"] = knob.Max };
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["start"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("current", "neutral") },
                ["changes"] = new JsonObject { ["type"] = "object", ["properties"] = knobs, ["additionalProperties"] = false },
                ["say"] = new JsonObject { ["type"] = "string" },
                ["lessons"] = new JsonObject
                {
                    ["type"] = "array",
                    ["maxItems"] = MAX_LESSONS,
                    ["items"] = new JsonObject { ["type"] = "string", ["maxLength"] = MAX_LESSON_CHARS },
                },
                ["export"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["clips"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("all", "selected") },
                        ["name"] = new JsonObject { ["type"] = "string", ["maxLength"] = MAX_EXPORT_NAME_CHARS },
                        ["variations"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = SfxVariations.MAX_COUNT },
                        ["game"] = new JsonObject { ["type"] = "string", ["maxLength"] = MAX_GAME_CHARS },
                    },
                    ["required"] = new JsonArray("clips"),
                    ["additionalProperties"] = false,
                },
            },
            ["required"] = new JsonArray("start", "changes", "say"),
            ["additionalProperties"] = false,
        };
        return schema.ToJsonString();
    }

    public static string Prompt(string said, IReadOnlyDictionary<string, double> current, IReadOnlyList<SfxAgentTurn> history, IReadOnlyList<string> lessons, SfxClipFacts? facts)
    {
        var text = new StringBuilder();
        text.Append("The user says: \"").Append(said.Trim()).Append("\"\n\n");
        text.Append("What you have learned about this user's taste so far (it outranks the skill's starting points; lines marked \"(you were told)\" are the user's own rules):\n");
        if (lessons.Count == 0)
        {
            text.Append("- nothing yet\n");
        }

        foreach (var lesson in lessons)
        {
            text.Append("- ").Append(lesson).Append('\n');
        }

        text.Append('\n');
        if (facts is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"The selected clip as recorded: {facts.Seconds:F2} s long, peak {facts.PeakDb:F1} dBFS, loudness {facts.LoudnessDb:F1} dBFS, the room's noise floor {facts.NoiseFloorDb:F1} dBFS, ");
            text.Append(facts.PitchHz > 0 ? string.Create(CultureInfo.InvariantCulture, $"voice pitch about {facts.PitchHz:F0} Hz") : "no clear pitch (unvoiced or noisy)");
            text.Append(CultureInfo.InvariantCulture, $", brightness about {facts.BrightnessHz:F0} Hz.\n\n");
        }

        history = history.Where(turn => !turn.IsUnanswered).ToList();
        var recent = history.Skip(Math.Max(0, history.Count - HISTORY_TURNS)).ToList();
        if (recent.Count > 0)
        {
            text.Append("Earlier on this take, oldest first:\n");
            var number = history.Take(history.Count - recent.Count).Count(turn => !turn.IsAnswerOnly);
            foreach (var turn in recent)
            {
                var label = turn.IsAnswerOnly ? "" : $" (this made v{++number})";
                var verdict = turn.Rating > 0 ? " The user liked this version." : turn.Rating < 0 ? " The user rejected this version." : "";
                text.Append("- The user said \"").Append(turn.Said).Append("\"; you answered \"").Append(turn.Reply).Append('"').Append(label).Append('.').Append(verdict).Append('\n');
            }

            text.Append('\n');
        }

        text.Append("The knobs now (id = value; range; what it does):\n");
        foreach (var knob in SfxKnobs.All)
        {
            var value = current.TryGetValue(knob.Id, out var set) ? set : knob.Neutral;
            text.Append(string.Create(CultureInfo.InvariantCulture, $"{knob.Id} = {value:0.###} {knob.Unit}").TrimEnd());
            text.Append(CultureInfo.InvariantCulture, $"; {knob.Min:0.###} to {knob.Max:0.###}{(knob.IsSwitch ? " (a switch)" : "")}; neutral {knob.Neutral:0.###}; {knob.Tip}\n");
        }

        return text.ToString();
    }

    /// <summary>Claude Code's <c>--output-format json</c> result, its <c>structured_output</c> applied to the knobs it started from.</summary>
    public static SfxAgentReply Read(string output, IReadOnlyDictionary<string, double> current)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(output);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new SfxAgentException("Claude Code's answer was not JSON: " + Last(output));
        }

        var result = root.TryGetProperty("result", out var resultText) && resultText.ValueKind == JsonValueKind.String ? resultText.GetString() ?? "" : "";
        if (root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True)
        {
            throw new SfxAgentException("Claude Code: " + (result.Length > 0 ? result : root.TryGetProperty("subtype", out var subtype) ? subtype.ToString() : "error"));
        }

        var answer = root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object ? structured : ParseResult(result);
        var isFresh = answer.TryGetProperty("start", out var start) && start.ValueKind == JsonValueKind.String && start.GetString() == "neutral";
        var recipe = isFresh ? SfxKnobs.Neutral() : SfxKnobs.Complete(current);
        if (answer.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Object)
        {
            foreach (var change in changes.EnumerateObject())
            {
                if (SfxKnobs.Find(change.Name) is { } knob && change.Value.ValueKind == JsonValueKind.Number)
                {
                    recipe[knob.Id] = knob.Clamp(change.Value.GetDouble());
                }
            }
        }

        var say = answer.TryGetProperty("say", out var said) && said.ValueKind == JsonValueKind.String ? said.GetString() ?? "" : "";
        List<string>? lessons = null;
        if (answer.TryGetProperty("lessons", out var learned) && learned.ValueKind == JsonValueKind.Array)
        {
            lessons = learned.EnumerateArray()
                .Where(lesson => lesson.ValueKind == JsonValueKind.String)
                .Select(lesson => (lesson.GetString() ?? "").Trim())
                .Where(lesson => lesson.Length > 0)
                .Select(lesson => lesson.Length > MAX_LESSON_CHARS ? lesson[..MAX_LESSON_CHARS] : lesson)
                .Distinct()
                .Take(MAX_LESSONS)
                .ToList();
        }

        return new SfxAgentReply(recipe, say.Trim(), isFresh, lessons, ReadExport(answer));
    }

    private static SfxExportRequest? ReadExport(JsonElement answer)
    {
        if (!answer.TryGetProperty("export", out var export) || export.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var isAll = !(export.TryGetProperty("clips", out var clips) && clips.ValueKind == JsonValueKind.String && clips.GetString() == "selected");
        var name = export.TryGetProperty("name", out var named) && named.ValueKind == JsonValueKind.String ? (named.GetString() ?? "").Trim() : "";
        var count = export.TryGetProperty("variations", out var counted) && counted.ValueKind == JsonValueKind.Number && counted.TryGetDouble(out var number) ? (int)Math.Round(number) : 0;
        var game = export.TryGetProperty("game", out var place) && place.ValueKind == JsonValueKind.String ? RecordingsStore.CleanLabel(place.GetString(), MAX_GAME_CHARS) : "";
        return new SfxExportRequest(isAll, name.Length > MAX_EXPORT_NAME_CHARS ? name[..MAX_EXPORT_NAME_CHARS] : name, count <= 0 ? 0 : Math.Min(count, SfxVariations.MAX_COUNT), game);
    }

    /// <summary>
    /// The agent's new list, with every rule the user typed kept whatever it returned: those are directions, not
    /// lessons it may revise.
    /// </summary>
    public static List<string> KeepUsersRules(IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        var kept = after.ToList();
        foreach (var rule in before.Where(lesson => lesson.StartsWith(USER_LESSON, StringComparison.Ordinal)))
        {
            if (!kept.Contains(rule))
            {
                kept.Insert(0, rule);
            }
        }

        return kept.Take(MAX_LESSONS + before.Count(lesson => lesson.StartsWith(USER_LESSON, StringComparison.Ordinal))).ToList();
    }

    private static JsonElement ParseResult(string result)
    {
        try
        {
            using var document = JsonDocument.Parse(result);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document.RootElement.Clone();
            }
        }
        catch (JsonException)
        {
        }

        throw new SfxAgentException("The SFX agent answered without knob changes: " + Last(result));
    }

    private static string Last(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 400 ? trimmed : "…" + trimmed[^400..];
    }
}
