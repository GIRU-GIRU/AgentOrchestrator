using System.Globalization;
using System.Text;

namespace AgentManager.Core.Sfx;

/// <summary>Renders a take's clips with a voice; the real one is the recorder's own chain in the page (<c>SfxPageRenderer</c>).</summary>
public interface ISfxRenderer
{
    Task LoadAsync(float[] samples, int rate);

    Task<float[]> RenderAsync(SoundRegion region, Dictionary<string, double> knobs, SfxVariation variation);
}

/// <summary>
/// What an agent asked to export: takes by id, or a character's (and one folder's) takes; a version of their character's voice
/// (null: that voice as last set in the recorder); how many variations of each clip; a file name stem (empty: each take's folder, else character);
/// and which clips by number from 1 (empty: all).
/// </summary>
public sealed record SfxExportAsk(IReadOnlyList<string> Takes, string Character, string Folder, int? Version, int Variations, string Name, IReadOnlyList<int> Clips);

public sealed record SfxExportOutcome(IReadOnlyList<ExportResult> Files, string Text);

/// <summary>
/// Exports takes with a voice for agents, behind the sfx MCP tools, so no agent drives a second Agent Manager to make files. The files are the recorder's own: <see cref="RecordingsStore.Export"/> names and
/// numbers them and writes the JSON of how each was made, and the render is the recorder's chain, so an export sounds as the
/// recorder plays it. Each take is rendered with its own character's voice. One export at a time.
/// </summary>
public sealed class SfxExporter
{
    private readonly RecordingsStore store;

    private readonly ISfxRenderer renderer;

    private readonly SemaphoreSlim one = new(1, 1);

    public SfxExporter(RecordingsStore store, ISfxRenderer renderer)
    {
        this.store = store;
        this.renderer = renderer;
    }

    /// <summary>Each character's voice (its versions, and the one its knobs are on now) and every take by character and folder, for an agent to choose from.</summary>
    public string List()
    {
        var library = store.ListLibrary();
        var text = new StringBuilder("Each character has its own voice; a take exports with its character's.\n\nTakes (id · name · length · clips), by character and folder:\n");
        foreach (var character in library.Characters)
        {
            text.Append(character.Name).Append('\n');
            AppendVoice(text, character.Name);
            foreach (var folder in character.Folders)
            {
                text.Append("  ").Append(folder.Name).Append('\n');
                AppendTakes(text, library.Takes.Where(take => IsSame(take.Character, character.Name) && IsSame(take.Folder, folder.Name)), "    ");
            }

            AppendTakes(text, library.Takes.Where(take => IsSame(take.Character, character.Name) && take.Folder.Length == 0), "  ");
        }

        var unfiled = library.Takes.Where(take => take.Character.Length == 0).ToList();
        if (unfiled.Count > 0)
        {
            text.Append("unfiled\n");
            AppendVoice(text, "");
            AppendTakes(text, unfiled, "  ");
        }

        return text.ToString();
    }

    public async Task<SfxExportOutcome> ExportAsync(SfxExportAsk ask)
    {
        var library = store.ListLibrary();
        var takes = Choose(ask, library.Takes, out var problem);
        if (problem is not null)
        {
            throw new SfxExportException(problem);
        }

        var characters = takes.Select(take => take.Character).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ask.Version is not null && characters.Count > 1)
        {
            throw new SfxExportException($"Those takes are of {string.Join(", ", characters.Select(Shown))}, each with its own voice: a version names one voice, so export one character at a time, or leave version out.");
        }

        var voices = characters.ToDictionary(character => character, character => VoiceFor(character, ask.Version), StringComparer.OrdinalIgnoreCase);
        var count = Math.Clamp(ask.Variations, 1, SfxVariations.MAX_COUNT);
        var files = new List<ExportResult>();
        var skipped = new List<string>();
        await one.WaitAsync();
        try
        {
            foreach (var take in takes)
            {
                if (store.LoadTake(take.Id) is not { } loaded)
                {
                    skipped.Add($"{take.Id}: its file is gone");
                    continue;
                }

                var regions = loaded.Session.Regions;
                var clips = ask.Clips.Count == 0 ? Enumerable.Range(1, regions.Count).ToList() : ask.Clips.Where(clip => clip >= 1 && clip <= regions.Count).Distinct().ToList();
                if (clips.Count == 0)
                {
                    skipped.Add($"{take.Id}: {(regions.Count == 0 ? "no clips" : $"no clip {string.Join(", ", ask.Clips)} (it has {regions.Count})")}");
                    continue;
                }

                var (voice, description) = voices[take.Character];
                var name = ask.Name.Trim().Length > 0 ? ask.Name : take.Folder.Length > 0 ? take.Folder : take.Character.Length > 0 ? take.Character : "sfx";
                await renderer.LoadAsync(loaded.Audio.Samples, loaded.Audio.Rate);
                foreach (var clip in clips)
                {
                    var region = regions[clip - 1];
                    foreach (var variation in SfxVariations.Make(count, voice.GetValueOrDefault("vary"), Environment.TickCount ^ clip))
                    {
                        var samples = await renderer.RenderAsync(region, voice, variation);
                        if (samples.Length == 0)
                        {
                            continue;
                        }

                        var used = new Dictionary<string, double>(voice) { ["pitch"] = voice.GetValueOrDefault("pitch") + variation.PitchOffset };
                        var record = new ExportRecord { Take = take.Id, Region = region, Description = description, Recipe = used, PitchOffset = variation.PitchOffset, Seed = variation.Seed, At = DateTimeOffset.Now };
                        files.Add(store.Export(name, samples, loaded.Audio.Rate, record));
                    }
                }
            }
        }
        finally
        {
            one.Release();
        }

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Exported {files.Count} files from {takes.Count - skipped.Count} takes with {(ask.Version is { } v ? $"v{v} of {Shown(characters[0])}'s voice" : "each take's character's voice as last set")} into {store.ExportsDirectory}:\n");
        foreach (var file in files)
        {
            text.Append(file.Path).Append('\n');
        }

        foreach (var reason in skipped)
        {
            text.Append("skipped ").Append(reason).Append('\n');
        }

        Diagnostics.AppLog.Info("sfx", $"export service: {files.Count} files from {takes.Count} takes ({(ask.Character.Length > 0 ? ask.Character + (ask.Folder.Length > 0 ? " / " + ask.Folder : "") : string.Join(", ", ask.Takes))})");
        return new SfxExportOutcome(files, text.ToString());
    }

    /// <summary>The character's voice at <paramref name="version"/>, or as last set, and what the user said to reach it.</summary>
    private (Dictionary<string, double> Voice, string Description) VoiceFor(string character, int? version)
    {
        var conversation = store.LoadConversation(character);
        var versions = Versions(conversation);
        Dictionary<string, double> voice;
        int upTo;
        if (version is { } wanted)
        {
            if (wanted < 1 || wanted > versions.Count)
            {
                throw new SfxExportException(versions.Count == 0 ? $"{Shown(character)}'s voice has no versions yet; leave version out to use its knobs as they are." : $"There is no v{wanted}: {Shown(character)}'s voice has v1 to v{versions.Count}.");
            }

            voice = SfxKnobs.Complete(versions[wanted - 1].Turn.Recipe);
            upTo = versions[wanted - 1].Index;
        }
        else
        {
            voice = store.CurrentKnobs(character);
            upTo = conversation.FindLastIndex(turn => !turn.IsAnswerOnly && SfxKnobs.SameValues(turn.Recipe, voice));
        }

        return (voice, string.Join(" → ", conversation.Take(upTo + 1).Where(turn => !turn.IsAnswerOnly && !turn.IsUnanswered).Select(turn => turn.Said)));
    }

    private void AppendVoice(StringBuilder text, string character)
    {
        var versions = Versions(store.LoadConversation(character));
        if (versions.Count == 0)
        {
            text.Append("  voice: no versions yet\n");
            return;
        }

        var current = store.CurrentKnobs(character);
        var now = versions.FindLastIndex(version => SfxKnobs.SameValues(version.Turn.Recipe, current));
        text.Append("  voice now: ").Append(now >= 0 ? $"v{now + 1}" : "set by hand, matches no version").Append('\n');
        foreach (var (turn, index) in versions.Select((version, index) => (version.Turn, index)))
        {
            text.Append(CultureInfo.InvariantCulture, $"    v{index + 1}: \"{Short(turn.Said)}\"{(turn.Rating > 0 ? " (liked)" : turn.Rating < 0 ? " (rejected)" : "")}\n");
        }
    }

    private static string Shown(string character)
    {
        return character.Length == 0 ? "unfiled" : character;
    }

    private static List<TakeInfo> Choose(SfxExportAsk ask, IReadOnlyList<TakeInfo> takes, out string? problem)
    {
        problem = null;
        if (ask.Takes.Count > 0)
        {
            var missing = ask.Takes.Where(id => takes.All(take => take.Id != id)).ToList();
            if (missing.Count > 0)
            {
                problem = $"No take {string.Join(", ", missing)}; sfx_list shows the takes.";
                return [];
            }

            return takes.Where(take => ask.Takes.Contains(take.Id)).ToList();
        }

        if (ask.Character.Trim().Length == 0)
        {
            problem = "Name the takes, or a character (and a folder in it); sfx_list shows them.";
            return [];
        }

        var chosen = takes.Where(take => IsSame(take.Character, ask.Character.Trim()) && (ask.Folder.Trim().Length == 0 || IsSame(take.Folder, ask.Folder.Trim()))).ToList();
        if (chosen.Count == 0)
        {
            problem = $"No takes in {ask.Character}{(ask.Folder.Trim().Length > 0 ? " / " + ask.Folder : "")}; sfx_list shows the characters and folders.";
        }

        return chosen;
    }

    private static List<(SfxAgentTurn Turn, int Index)> Versions(List<SfxAgentTurn> conversation)
    {
        return conversation.Select((turn, index) => (turn, index)).Where(pair => !pair.turn.IsAnswerOnly && !pair.turn.IsUnanswered).ToList();
    }

    private static void AppendTakes(StringBuilder text, IEnumerable<TakeInfo> takes, string indent)
    {
        foreach (var take in takes)
        {
            var name = take.Title.Length > 0 ? $"\"{take.Title}\"" : "untitled";
            text.Append(CultureInfo.InvariantCulture, $"{indent}{take.Id} · {name} · {take.Seconds:F2} s · {take.Clips} {(take.Clips == 1 ? "clip" : "clips")}\n");
        }
    }

    private static string Short(string text)
    {
        return text.Length > 90 ? text[..90] + "…" : text;
    }

    private static bool IsSame(string a, string b)
    {
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class SfxExportException(string message) : Exception(message);
