using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentManager.Core.Diagnostics;

namespace AgentManager.Core.Sfx;

/// <summary>A take as the list shows it: <see cref="Title"/> empty shows its time; <see cref="Character"/> and <see cref="Folder"/> both empty is unfiled.</summary>
public sealed record TakeInfo(string Id, DateTimeOffset At, double Seconds, int Clips, string Title, string Character, string Folder);

/// <summary>A folder inside a character, as <c>characters.json</c> keeps it.</summary>
public sealed class SfxFolder
{
    public string Name { get; set; } = "";

    public bool IsCollapsed { get; set; }
}

/// <summary>The top of the takes list (ZOMBIE, GOLEM): takes go straight into a character or into one of its folders.</summary>
public sealed class SfxCharacter
{
    public string Name { get; set; } = "";

    public bool IsCollapsed { get; set; }

    public List<SfxFolder> Folders { get; set; } = [];
}

public sealed record RecordingsLibrary(IReadOnlyList<TakeInfo> Takes, IReadOnlyList<TakeInfo> Trash, IReadOnlyList<SfxCharacter> Characters);

/// <summary>Everything the recorder knows about one take, beside its WAV: where its clips are and how they were being processed.</summary>
public sealed class TakeSession
{
    public string Device { get; set; } = "";

    public int Rate { get; set; }

    public double Seconds { get; set; }

    public DateTimeOffset At { get; set; }

    public List<SoundRegion> Regions { get; set; } = [];

    public int Selected { get; set; }

    public Dictionary<string, double> Recipe { get; set; } = [];

    /// <summary>The export name box as it was on this take.</summary>
    public string Name { get; set; } = "";

    /// <summary>The user's name for the take; the WAV keeps its id. Changed only by <see cref="RecordingsStore.RenameTake"/>.</summary>
    public string Title { get; set; } = "";

    /// <summary>Where the take is filed; a folder needs a character. Changed only by <see cref="RecordingsStore.MoveTake"/> and the character and folder edits.</summary>
    public string Character { get; set; } = "";

    public string Folder { get; set; } = "";
}

/// <summary>Written beside every export, so an agent picking the file up for the audio pipeline knows its source and recipe.</summary>
public sealed class ExportRecord
{
    public string Take { get; set; } = "";

    public SoundRegion Region { get; set; } = new(0, 0);

    /// <summary>Everything the user told the SFX agent about this voice before the export, oldest first, joined by " → ".</summary>
    public string Description { get; set; } = "";

    /// <summary>The knobs this file was rendered with, its variation's pitch already in <c>pitch</c>.</summary>
    public Dictionary<string, double> Recipe { get; set; } = [];

    /// <summary>A variation's pitch offset from the clip as set, in semitones, and the seed of its noise textures.</summary>
    public double PitchOffset { get; set; }

    public int Seed { get; set; }

    public int Rate { get; set; }

    public double Seconds { get; set; }

    public double PeakDb { get; set; }

    public DateTimeOffset At { get; set; }
}

public sealed record ExportResult(string Path, string FileName);

/// <summary>
/// The SFX recorder's files in <c>recordings/</c>: <c>takes/</c> holds every raw take exactly as the microphone gave it
/// (mono 48 kHz 24-bit) with its session JSON, <c>exports/</c> the processed clips, each with the JSON that made it.
/// A raw take is never overwritten, and a deleted one goes to <c>takes/.trash/</c>, so a take is never lost to a bad
/// crop or a preset; an export is always a new numbered file. Writes go through a temp file. A take's name, character
/// and folder live in its session JSON and the files stay flat in <c>takes/</c>; <c>characters.json</c> keeps the
/// characters and folders (so an empty one stays) with whether each is folded, and a character or folder only a take
/// names is listed too.
/// </summary>
public sealed partial class RecordingsStore
{
    public const int MAX_PLACE_CHARS = 40;

    public const int MAX_TITLE_CHARS = 80;

    private const string TAKE_PREFIX = "take-";

    // Relaxed escaping: these files are read by people (and agents) too, and the lessons are full of quotes and '+'.
    private static readonly JsonSerializerOptions JSON = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly object gate = new();

    public RecordingsStore(string directory)
    {
        Directory = directory;
    }

    public string Directory { get; }

    public string TakesDirectory => Path.Combine(Directory, "takes");

    public string ExportsDirectory => Path.Combine(Directory, "exports");

    /// <summary>The briefs the recorder wrote for game agents (<see cref="SfxGameHandoff"/>), kept as the record of what was asked.</summary>
    public string HandoffsDirectory => Path.Combine(Directory, "handoffs");

    public string TrashDirectory => Path.Combine(TakesDirectory, ".trash");

    /// <summary>
    /// Where the one voice every character shared lived until voices became per character: <see cref="AdoptSharedVoice"/> moves it
    /// into a character's voice at startup.
    /// </summary>
    public string ConversationFile => Path.Combine(Directory, "conversation.json");

    /// <summary>
    /// One voice per character: each character's
    /// conversation with the SFX agent, a turn list as <c>conversation.json</c> was, and the knobs as last set for it, named in
    /// <c>index.json</c>. The empty character is the unfiled takes' voice.
    /// </summary>
    public string VoicesDirectory => Path.Combine(Directory, "voices");

    private string VoiceIndexFile => Path.Combine(VoicesDirectory, "index.json");

    public string ConversationsDirectory => Path.Combine(Directory, "conversations");

    /// <summary>What the SFX agent has learned about the user's taste, across every voice; read into every request.</summary>
    public string LessonsFile => Path.Combine(Directory, "agent-lessons.json");

    public string LessonsHistoryDirectory => Path.Combine(Directory, "lessons-history");

    public string CharactersFile => Path.Combine(Directory, "characters.json");

    public TakeInfo SaveTake(ReadOnlySpan<float> samples, int rate, TakeSession session)
    {
        lock (gate)
        {
            System.IO.Directory.CreateDirectory(TakesDirectory);
            var stamp = TAKE_PREFIX + session.At.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var id = stamp;
            for (var n = 2; File.Exists(WavOf(TakesDirectory, id)); n++)
            {
                id = stamp + "-" + n.ToString(CultureInfo.InvariantCulture);
            }

            session.Rate = rate;
            session.Seconds = samples.Length / (double)rate;
            WriteAtomic(WavOf(TakesDirectory, id), WavFile.Encode(samples, rate));
            WriteAtomic(SessionOf(TakesDirectory, id), JsonSerializer.SerializeToUtf8Bytes(session, JSON));
            AppLog.Info("sfx", $"take {id} saved: {session.Seconds:F2} s, {session.Regions.Count} clips, from {session.Device}");
            return Info(TakesDirectory, id)!;
        }
    }

    /// <summary>The takes, the trash and the characters with their folders, all read at once.</summary>
    public RecordingsLibrary ListLibrary()
    {
        lock (gate)
        {
            var takes = Infos(TakesDirectory);
            var trash = Infos(TrashDirectory);
            return new RecordingsLibrary(takes, trash, Characters(takes, trash));
        }
    }

    public IReadOnlyList<TakeInfo> ListTakes()
    {
        lock (gate)
        {
            return Infos(TakesDirectory);
        }
    }

    public IReadOnlyList<TakeInfo> ListTrash()
    {
        lock (gate)
        {
            return Infos(TrashDirectory);
        }
    }

    public (WavAudio Audio, TakeSession Session)? LoadTake(string id)
    {
        lock (gate)
        {
            var wav = WavOf(TakesDirectory, id);
            if (!IsTakeId(id) || !File.Exists(wav))
            {
                return null;
            }

            var audio = WavFile.Decode(File.ReadAllBytes(wav));
            var session = ReadSession(TakesDirectory, id) ?? new TakeSession { At = File.GetLastWriteTime(wav), Rate = audio.Rate };
            session.Seconds = audio.Samples.Length / (double)audio.Rate;
            session.Recipe = SfxKnobs.Complete(session.Recipe);
            return (audio, session);
        }
    }

    /// <summary>
    /// The take's name, character and folder stay as stored, and the session given takes them: the recorder holds a
    /// session from when the take was loaded, and a knob saved from it must not put an old name or folder back.
    /// </summary>
    public void SaveSession(string id, TakeSession session)
    {
        lock (gate)
        {
            if (IsTakeId(id) && File.Exists(WavOf(TakesDirectory, id)))
            {
                if (ReadSession(TakesDirectory, id) is { } stored)
                {
                    session.Title = stored.Title;
                    session.Character = stored.Character;
                    session.Folder = stored.Folder;
                }

                WriteAtomic(SessionOf(TakesDirectory, id), JsonSerializer.SerializeToUtf8Bytes(session, JSON));
            }
        }
    }

    public void RenameTake(string id, string? title)
    {
        lock (gate)
        {
            var clean = CleanLabel(title, MAX_TITLE_CHARS);
            if (EditSession(id, session => session.Title = clean))
            {
                AppLog.Info("sfx", $"take {id} named \"{clean}\"");
            }
        }
    }

    /// <summary>Files the take in <paramref name="character"/> (empty: unfiled) and its <paramref name="folder"/> (empty: straight in the character), making either if it is new.</summary>
    public void MoveTake(string id, string? character, string? folder)
    {
        lock (gate)
        {
            var who = CleanLabel(character, MAX_PLACE_CHARS);
            var what = who.Length > 0 ? CleanLabel(folder, MAX_PLACE_CHARS) : "";
            var characters = Characters(Infos(TakesDirectory), Infos(TrashDirectory));
            if (who.Length > 0)
            {
                var owner = Find(characters, who) ?? Add(characters, who);
                who = owner.Name;
                if (what.Length > 0)
                {
                    what = (Find(owner.Folders, what) ?? Add(owner.Folders, what)).Name;
                }

                WriteCharacters(characters);
            }

            if (EditSession(id, session => (session.Character, session.Folder) = (who, what)))
            {
                AppLog.Info("sfx", $"take {id} filed in {(who.Length == 0 ? "unfiled" : what.Length == 0 ? who : who + " / " + what)}");
            }
        }
    }

    /// <summary>Makes the character, or finds it by name whatever its case; returns its name as listed, or "" for an empty name.</summary>
    public string CreateCharacter(string? name)
    {
        lock (gate)
        {
            var clean = CleanLabel(name, MAX_PLACE_CHARS);
            if (clean.Length == 0)
            {
                return "";
            }

            var characters = Characters(Infos(TakesDirectory), Infos(TrashDirectory));
            var character = Find(characters, clean) ?? Add(characters, clean);
            WriteCharacters(characters);
            return character.Name;
        }
    }

    /// <summary>Makes the folder in the character (or finds it); returns its name as listed, or "" when either name is empty or the character is unknown.</summary>
    public string CreateFolder(string? character, string? name)
    {
        lock (gate)
        {
            var clean = CleanLabel(name, MAX_PLACE_CHARS);
            var characters = Characters(Infos(TakesDirectory), Infos(TrashDirectory));
            if (clean.Length == 0 || Find(characters, character ?? "") is not { } owner)
            {
                return "";
            }

            var folder = Find(owner.Folders, clean) ?? Add(owner.Folders, clean);
            WriteCharacters(characters);
            return folder.Name;
        }
    }

    /// <summary>Renames the character and refiles its takes, the trash's too; a name another character has merges the two. Returns the name it ends up with.</summary>
    public string RenameCharacter(string from, string? to)
    {
        lock (gate)
        {
            var clean = CleanLabel(to, MAX_PLACE_CHARS);
            var characters = Characters(Infos(TakesDirectory), Infos(TrashDirectory));
            if (Find(characters, from) is not { } moving || clean.Length == 0 || clean == moving.Name)
            {
                return Find(characters, from)?.Name ?? "";
            }

            if (characters.FirstOrDefault(c => c != moving && IsSame(c.Name, clean)) is { } into)
            {
                foreach (var folder in moving.Folders.Where(folder => Find(into.Folders, folder.Name) is null))
                {
                    into.Folders.Add(folder);
                }

                characters.Remove(moving);
                clean = into.Name;
            }
            else
            {
                moving.Name = clean;
            }

            Refile(session => IsSame(session.Character, from), session => session.Character = clean);
            WriteCharacters(characters);
            RenameVoice(from, clean);
            AppLog.Info("sfx", $"character {from} renamed {clean}");
            return clean;
        }
    }

    // The voice goes with the name; merged into a character that has a voice of its own, it is archived, never written over.
    private void RenameVoice(string from, string to)
    {
        var index = ReadVoiceIndex();
        if (VoiceEntry(index, from) is not { } moving)
        {
            return;
        }

        if (index.FirstOrDefault(entry => entry != moving && IsSame(entry.Character, to)) is not null)
        {
            var file = Path.Combine(VoicesDirectory, moving.File);
            if (File.Exists(file))
            {
                ArchiveFile(file, SafeName(from), DateTimeOffset.Now);
            }

            index.Remove(moving);
        }
        else
        {
            moving.Character = to;
        }

        WriteVoiceIndex(index);
    }

    /// <summary>Renames a folder of the character and refiles its takes; a name another folder there has merges the two. Returns the name it ends up with.</summary>
    public string RenameFolder(string character, string from, string? to)
    {
        lock (gate)
        {
            var clean = CleanLabel(to, MAX_PLACE_CHARS);
            var characters = Characters(Infos(TakesDirectory), Infos(TrashDirectory));
            if (Find(characters, character) is not { } owner || Find(owner.Folders, from) is not { } moving || clean.Length == 0 || clean == moving.Name)
            {
                return from;
            }

            if (owner.Folders.FirstOrDefault(f => f != moving && IsSame(f.Name, clean)) is { } into)
            {
                owner.Folders.Remove(moving);
                clean = into.Name;
            }
            else
            {
                moving.Name = clean;
            }

            Refile(session => IsSame(session.Character, character) && IsSame(session.Folder, from), session => session.Folder = clean);
            WriteCharacters(characters);
            AppLog.Info("sfx", $"folder {character} / {from} renamed {clean}");
            return clean;
        }
    }

    /// <summary>Removes the character and its folders; no take is deleted: its takes, the trash's too, become unfiled. Its voice stays, for a character made again under that name.</summary>
    public void RemoveCharacter(string name)
    {
        lock (gate)
        {
            var characters = Characters(Infos(TakesDirectory), Infos(TrashDirectory));
            characters.RemoveAll(c => IsSame(c.Name, name));
            Refile(session => IsSame(session.Character, name), session => (session.Character, session.Folder) = ("", ""));
            WriteCharacters(characters);
            AppLog.Info("sfx", $"character {name} removed; its takes are unfiled");
        }
    }

    /// <summary>Removes the folder; its takes stay in the character.</summary>
    public void RemoveFolder(string character, string name)
    {
        lock (gate)
        {
            var characters = Characters(Infos(TakesDirectory), Infos(TrashDirectory));
            Find(characters, character)?.Folders.RemoveAll(f => IsSame(f.Name, name));
            Refile(session => IsSame(session.Character, character) && IsSame(session.Folder, name), session => session.Folder = "");
            WriteCharacters(characters);
            AppLog.Info("sfx", $"folder {character} / {name} removed; its takes are in {character}");
        }
    }

    /// <summary>Folds or unfolds the character (<paramref name="folder"/> empty) or one of its folders in the list.</summary>
    public void SetCollapsed(string character, string folder, bool isCollapsed)
    {
        lock (gate)
        {
            var characters = Characters(Infos(TakesDirectory), Infos(TrashDirectory));
            if (Find(characters, character) is not { } owner)
            {
                return;
            }

            if (folder.Length == 0)
            {
                owner.IsCollapsed = isCollapsed;
            }
            else if (Find(owner.Folders, folder) is { } shown)
            {
                shown.IsCollapsed = isCollapsed;
            }

            WriteCharacters(characters);
        }
    }

    public void TrashTake(string id)
    {
        lock (gate)
        {
            Move(id, TakesDirectory, TrashDirectory);
            AppLog.Info("sfx", $"take {id} moved to the trash");
        }
    }

    public void RestoreTake(string id)
    {
        lock (gate)
        {
            Move(id, TrashDirectory, TakesDirectory);
            AppLog.Info("sfx", $"take {id} restored");
        }
    }

    /// <summary>The character's conversation with the SFX agent, oldest first; empty for a character with no voice yet.</summary>
    public List<SfxAgentTurn> LoadConversation(string character)
    {
        lock (gate)
        {
            return VoiceEntry(ReadVoiceIndex(), character) is { } entry ? ReadTurns(Path.Combine(VoicesDirectory, entry.File)) : [];
        }
    }

    public void SaveConversation(string character, IReadOnlyList<SfxAgentTurn> turns)
    {
        lock (gate)
        {
            var index = ReadVoiceIndex();
            var entry = VoiceEntry(index, character) ?? AddVoice(index, character);
            WriteAtomic(Path.Combine(VoicesDirectory, entry.File), JsonSerializer.SerializeToUtf8Bytes(turns, JSON));
        }
    }

    /// <summary>The knobs as last set in the character's voice; empty when none were saved, for the caller to start from its latest version.</summary>
    public Dictionary<string, double> LoadKnobs(string character)
    {
        lock (gate)
        {
            return VoiceEntry(ReadVoiceIndex(), character) is { Knobs: { } knobs } ? new(knobs) : [];
        }
    }

    public void SaveKnobs(string character, IReadOnlyDictionary<string, double> knobs)
    {
        lock (gate)
        {
            var index = ReadVoiceIndex();
            var entry = VoiceEntry(index, character) ?? AddVoice(index, character);
            entry.Knobs = new(knobs);
            WriteVoiceIndex(index);
        }
    }

    /// <summary>The knobs the character's voice plays with: as last set, else its latest version, else neutral.</summary>
    public Dictionary<string, double> CurrentKnobs(string character)
    {
        var knobs = LoadKnobs(character);
        return SfxKnobs.Complete(knobs.Count > 0 ? knobs : LoadConversation(character).LastOrDefault(turn => !turn.IsAnswerOnly)?.Recipe ?? SfxKnobs.Neutral());
    }

    /// <summary>The characters that have a voice, the unfiled one as "".</summary>
    public IReadOnlyList<string> VoiceCharacters()
    {
        lock (gate)
        {
            return ReadVoiceIndex().Select(entry => entry.Character).ToList();
        }
    }

    /// <summary>
    /// The one shared voice of the recorder before voices were per character goes to the character it was being made for: the
    /// character of the take its last export was asked on, else of the newest take, else unfiled. A character that already has a
    /// voice keeps it, and the shared one is archived instead. Nothing is deleted. Returns where it went, or null when there was none.
    /// </summary>
    public string? AdoptSharedVoice(IReadOnlyDictionary<string, double> knobsAsLastSet)
    {
        lock (gate)
        {
            if (!File.Exists(ConversationFile))
            {
                return null;
            }

            var turns = ReadTurns(ConversationFile);
            var takes = Infos(TakesDirectory).Concat(Infos(TrashDirectory)).ToList();
            var asked = turns.LastOrDefault(turn => turn.PendingTake.Length > 0)?.PendingTake;
            var character = takes.FirstOrDefault(take => take.Id == asked)?.Character ?? Infos(TakesDirectory).FirstOrDefault()?.Character ?? "";
            var index = ReadVoiceIndex();
            if (VoiceEntry(index, character) is not null)
            {
                ArchiveFile(ConversationFile, "conversation", DateTimeOffset.Now);
                AppLog.Info("sfx", $"the shared voice was archived: {(character.Length == 0 ? "unfiled" : character)} has a voice of its own");
                return null;
            }

            var entry = AddVoice(index, character);
            entry.Knobs = knobsAsLastSet.Count > 0 ? new(knobsAsLastSet) : null;
            WriteVoiceIndex(index);
            File.Move(ConversationFile, Path.Combine(VoicesDirectory, entry.File), overwrite: true);
            AppLog.Info("sfx", $"the shared voice is now {(character.Length == 0 ? "unfiled" : character)}'s ({turns.Count} turns)");
            return character;
        }
    }

    public List<string> LoadLessons()
    {
        lock (gate)
        {
            try
            {
                return File.Exists(LessonsFile) ? JsonSerializer.Deserialize<List<string>>(File.ReadAllBytes(LessonsFile), JSON) ?? [] : [];
            }
            catch (JsonException exception)
            {
                AppLog.Warn("sfx", $"unreadable lessons file ({exception.Message}); the agent starts without them");
                return [];
            }
        }
    }

    /// <summary>The list before every change is copied to <c>lessons-history/</c>, so a lesson the agent or the user dropped can be found again.</summary>
    public void SaveLessons(IReadOnlyList<string> lessons, DateTimeOffset at)
    {
        lock (gate)
        {
            System.IO.Directory.CreateDirectory(Directory);
            if (File.Exists(LessonsFile))
            {
                System.IO.Directory.CreateDirectory(LessonsHistoryDirectory);
                var stamp = at.ToLocalTime().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
                File.Copy(LessonsFile, Path.Combine(LessonsHistoryDirectory, "lessons-" + stamp + ".json"), overwrite: true);
            }

            WriteAtomic(LessonsFile, JsonSerializer.SerializeToUtf8Bytes(lessons, JSON));
            AppLog.Info("sfx", $"agent lessons now {lessons.Count}");
        }
    }

    /// <summary>A new voice for the character: its conversation so far is kept in <c>conversations/</c>, never deleted, and its knobs are forgotten.</summary>
    public void ArchiveConversation(string character, DateTimeOffset at)
    {
        lock (gate)
        {
            var index = ReadVoiceIndex();
            if (VoiceEntry(index, character) is not { } entry)
            {
                return;
            }

            var file = Path.Combine(VoicesDirectory, entry.File);
            if (File.Exists(file))
            {
                ArchiveFile(file, SafeName(character.Length == 0 ? "unfiled" : character), at);
            }

            index.Remove(entry);
            WriteVoiceIndex(index);
            AppLog.Info("sfx", $"new voice for {(character.Length == 0 ? "unfiled" : character)}");
        }
    }

    /// <summary>Writes <c>&lt;name&gt;_NN.wav</c> at the next free number, never over an earlier export.</summary>
    public ExportResult Export(string name, ReadOnlySpan<float> samples, int rate, ExportRecord record)
    {
        lock (gate)
        {
            System.IO.Directory.CreateDirectory(ExportsDirectory);
            var safe = SafeName(name);
            var next = 1;
            foreach (var file in System.IO.Directory.EnumerateFiles(ExportsDirectory, safe + "_*.wav"))
            {
                var match = NumberedExport().Match(Path.GetFileNameWithoutExtension(file));
                if (match.Success && match.Groups["name"].Value == safe && int.TryParse(match.Groups["n"].Value, CultureInfo.InvariantCulture, out var n))
                {
                    next = Math.Max(next, n + 1);
                }
            }

            var stem = safe + "_" + next.ToString("D2", CultureInfo.InvariantCulture);
            var peak = 0f;
            foreach (var sample in samples)
            {
                peak = Math.Max(peak, Math.Abs(sample));
            }

            record.Rate = rate;
            record.Seconds = samples.Length / (double)rate;
            record.PeakDb = Math.Round(20 * Math.Log10(Math.Max(peak, 1e-9)), 2);
            var path = Path.Combine(ExportsDirectory, stem + ".wav");
            WriteAtomic(path, WavFile.Encode(samples, rate));
            WriteAtomic(Path.Combine(ExportsDirectory, stem + ".json"), JsonSerializer.SerializeToUtf8Bytes(record, JSON));
            AppLog.Info("sfx", $"exported {stem}.wav: {record.Seconds:F2} s, peak {record.PeakDb:F1} dBFS, from {record.Take} {record.Region.Start:F2}-{record.Region.End:F2} s{(record.Description.Length > 0 ? $", \"{record.Description}\"" : "")}");
            return new ExportResult(path, stem + ".wav");
        }
    }

    /// <summary>Lower case letters, digits, <c>_</c> and <c>-</c>, as project audio files are commonly named; never empty.</summary>
    public static string SafeName(string? name)
    {
        var lowered = (name ?? "").Trim().ToLowerInvariant();
        var safe = Unsafe().Replace(Spaces().Replace(lowered, "_"), "");
        safe = safe.Trim('_', '-');
        return safe.Length == 0 ? "sfx" : safe;
    }

    /// <summary>One line, single spaces, no control characters, at most <paramref name="maxLength"/> characters: a take's name, a character's or a folder's.</summary>
    public static string CleanLabel(string? text, int maxLength)
    {
        var spaced = Spaces().Replace(text ?? "", " ");
        var clean = new string(spaced.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > maxLength ? clean[..maxLength].TrimEnd() : clean;
    }

    private static bool IsSame(string? a, string? b)
    {
        return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
    }

    private static SfxCharacter? Find(List<SfxCharacter> characters, string name)
    {
        return characters.FirstOrDefault(c => IsSame(c.Name, name));
    }

    private static SfxFolder? Find(List<SfxFolder> folders, string name)
    {
        return folders.FirstOrDefault(f => IsSame(f.Name, name));
    }

    private static SfxCharacter Add(List<SfxCharacter> characters, string name)
    {
        var character = new SfxCharacter { Name = name };
        characters.Add(character);
        return character;
    }

    private static SfxFolder Add(List<SfxFolder> folders, string name)
    {
        var folder = new SfxFolder { Name = name };
        folders.Add(folder);
        return folder;
    }

    private sealed class VoiceIndexEntry
    {
        public string Character { get; set; } = "";

        public string File { get; set; } = "";

        public Dictionary<string, double>? Knobs { get; set; }
    }

    private List<VoiceIndexEntry> ReadVoiceIndex()
    {
        try
        {
            return File.Exists(VoiceIndexFile) ? (JsonSerializer.Deserialize<List<VoiceIndexEntry>>(File.ReadAllBytes(VoiceIndexFile), JSON) ?? []).Where(entry => entry is not null && entry.File.Length > 0).ToList() : [];
        }
        catch (JsonException exception)
        {
            AppLog.Warn("sfx", $"unreadable voices index ({exception.Message}); every character starts a new voice, the old files stay in voices/");
            return [];
        }
    }

    private void WriteVoiceIndex(List<VoiceIndexEntry> index)
    {
        System.IO.Directory.CreateDirectory(VoicesDirectory);
        WriteAtomic(VoiceIndexFile, JsonSerializer.SerializeToUtf8Bytes(index, JSON));
    }

    private static VoiceIndexEntry? VoiceEntry(List<VoiceIndexEntry> index, string character)
    {
        return index.FirstOrDefault(entry => IsSame(entry.Character, character));
    }

    // SafeName is lossy ("A!" and "A?" are both "a"), so a taken file name gets a number, and nothing is ever written over.
    private VoiceIndexEntry AddVoice(List<VoiceIndexEntry> index, string character)
    {
        var stem = SafeName(character.Length == 0 ? "unfiled" : character);
        var file = stem + ".json";
        for (var n = 2; index.Any(entry => IsSame(entry.File, file)) || File.Exists(Path.Combine(VoicesDirectory, file)); n++)
        {
            file = $"{stem}_{n}.json";
        }

        var entry = new VoiceIndexEntry { Character = character, File = file };
        index.Add(entry);
        WriteVoiceIndex(index);
        return entry;
    }

    private static List<SfxAgentTurn> ReadTurns(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<SfxAgentTurn>>(File.ReadAllBytes(path), JSON) ?? [] : [];
        }
        catch (JsonException exception)
        {
            AppLog.Warn("sfx", $"unreadable conversation {Path.GetFileName(path)} ({exception.Message}); a new voice starts");
            return [];
        }
    }

    private void ArchiveFile(string path, string stem, DateTimeOffset at)
    {
        System.IO.Directory.CreateDirectory(ConversationsDirectory);
        var archived = Path.Combine(ConversationsDirectory, stem + "-" + at.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".json");
        File.Move(path, archived, overwrite: false);
        AppLog.Info("sfx", $"conversation kept as {Path.GetFileName(archived)}");
    }

        /// <summary><c>characters.json</c>, cleaned and sorted, with every character and folder a take or a trashed take names.</summary>
    private List<SfxCharacter> Characters(IReadOnlyList<TakeInfo> takes, IReadOnlyList<TakeInfo> trash)
    {
        List<SfxCharacter> saved;
        try
        {
            saved = File.Exists(CharactersFile) ? JsonSerializer.Deserialize<List<SfxCharacter>>(File.ReadAllBytes(CharactersFile), JSON) ?? [] : [];
        }
        catch (JsonException exception)
        {
            AppLog.Warn("sfx", $"unreadable characters file ({exception.Message}); the characters the takes name are listed");
            saved = [];
        }

        var characters = new List<SfxCharacter>();
        foreach (var listed in saved.Where(c => c is not null))
        {
            var name = CleanLabel(listed.Name, MAX_PLACE_CHARS);
            if (name.Length == 0 || Find(characters, name) is not null)
            {
                continue;
            }

            var character = new SfxCharacter { Name = name, IsCollapsed = listed.IsCollapsed };
            foreach (var folder in (listed.Folders ?? []).Where(f => f is not null))
            {
                var folderName = CleanLabel(folder.Name, MAX_PLACE_CHARS);
                if (folderName.Length > 0 && Find(character.Folders, folderName) is null)
                {
                    character.Folders.Add(new SfxFolder { Name = folderName, IsCollapsed = folder.IsCollapsed });
                }
            }

            characters.Add(character);
        }

        foreach (var info in takes.Concat(trash).Where(info => info.Character.Length > 0))
        {
            var character = Find(characters, info.Character) ?? Add(characters, info.Character);
            if (info.Folder.Length > 0 && Find(character.Folders, info.Folder) is null)
            {
                Add(character.Folders, info.Folder);
            }
        }

        characters.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        foreach (var character in characters)
        {
            character.Folders.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        }

        return characters;
    }

    private void WriteCharacters(List<SfxCharacter> characters)
    {
        System.IO.Directory.CreateDirectory(Directory);
        WriteAtomic(CharactersFile, JsonSerializer.SerializeToUtf8Bytes(characters, JSON));
    }

    /// <summary>Changes the take's session; a take with none gets one, with its length read from the WAV. False when the take is not there.</summary>
    private bool EditSession(string id, Action<TakeSession> change)
    {
        var wav = WavOf(TakesDirectory, id);
        if (!IsTakeId(id) || !File.Exists(wav))
        {
            return false;
        }

        var session = ReadSession(TakesDirectory, id);
        if (session is null)
        {
            var audio = WavFile.Decode(File.ReadAllBytes(wav));
            session = new TakeSession { At = File.GetLastWriteTime(wav), Rate = audio.Rate, Seconds = audio.Samples.Length / (double)audio.Rate };
        }

        change(session);
        WriteAtomic(SessionOf(TakesDirectory, id), JsonSerializer.SerializeToUtf8Bytes(session, JSON));
        return true;
    }

    /// <summary>Applies <paramref name="change"/> to every take, in the trash too, whose session <paramref name="isFiledThere"/>.</summary>
    private void Refile(Func<TakeSession, bool> isFiledThere, Action<TakeSession> change)
    {
        foreach (var directory in new[] { TakesDirectory, TrashDirectory }.Where(System.IO.Directory.Exists))
        {
            foreach (var file in System.IO.Directory.EnumerateFiles(directory, TAKE_PREFIX + "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (ReadSession(directory, id) is { } session && isFiledThere(session))
                {
                    change(session);
                    WriteAtomic(file, JsonSerializer.SerializeToUtf8Bytes(session, JSON));
                }
            }
        }
    }

    private static bool IsTakeId(string id)
    {
        return id.StartsWith(TAKE_PREFIX, StringComparison.Ordinal) && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !id.Contains("..", StringComparison.Ordinal);
    }

    private static IReadOnlyList<TakeInfo> Infos(string directory)
    {
        if (!System.IO.Directory.Exists(directory))
        {
            return [];
        }

        return System.IO.Directory.EnumerateFiles(directory, TAKE_PREFIX + "*.wav")
            .Select(file => Info(directory, Path.GetFileNameWithoutExtension(file)))
            .OfType<TakeInfo>()
            .OrderByDescending(info => info.At)
            .ToList();
    }

    private static TakeInfo? Info(string directory, string id)
    {
        var wav = WavOf(directory, id);
        if (!File.Exists(wav))
        {
            return null;
        }

        var session = ReadSession(directory, id);
        var seconds = session?.Seconds ?? 0;
        if (session is null)
        {
            try
            {
                var audio = WavFile.Decode(File.ReadAllBytes(wav));
                seconds = audio.Samples.Length / (double)audio.Rate;
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        var character = CleanLabel(session?.Character, MAX_PLACE_CHARS);
        var folder = character.Length > 0 ? CleanLabel(session?.Folder, MAX_PLACE_CHARS) : "";
        return new TakeInfo(id, session?.At ?? File.GetLastWriteTime(wav), seconds, session?.Regions.Count ?? 0, CleanLabel(session?.Title, MAX_TITLE_CHARS), character, folder);
    }

    private static TakeSession? ReadSession(string directory, string id)
    {
        var path = SessionOf(directory, id);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<TakeSession>(File.ReadAllBytes(path), JSON) : null;
        }
        catch (JsonException exception)
        {
            AppLog.Warn("sfx", $"take {id}: unreadable session file ({exception.Message}); its clips start over");
            return null;
        }
    }

    private void Move(string id, string from, string to)
    {
        if (!IsTakeId(id) || !File.Exists(WavOf(from, id)))
        {
            return;
        }

        System.IO.Directory.CreateDirectory(to);
        File.Move(WavOf(from, id), WavOf(to, id), overwrite: true);
        if (File.Exists(SessionOf(from, id)))
        {
            File.Move(SessionOf(from, id), SessionOf(to, id), overwrite: true);
        }
    }

    private static string WavOf(string directory, string id)
    {
        return Path.Combine(directory, id + ".wav");
    }

    private static string SessionOf(string directory, string id)
    {
        return Path.Combine(directory, id + ".json");
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex("[^a-z0-9_-]")]
    private static partial Regex Unsafe();

    [GeneratedRegex(@"^(?<name>.+)_(?<n>\d+)$")]
    private static partial Regex NumberedExport();
}
