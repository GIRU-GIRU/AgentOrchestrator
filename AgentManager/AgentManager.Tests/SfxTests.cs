using System.Buffers.Binary;
using System.Text.Json;
using AgentManager.Core.Sfx;

namespace AgentManager.Tests;

public sealed class SfxTests : IDisposable
{
    private const int RATE = 48000;

    private readonly string directory = Path.Combine(Path.GetTempPath(), "am-sfx-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void A24BitWavRoundTripsWithinOneStep()
    {
        var samples = Enumerable.Range(0, 4800).Select(i => (float)(0.8 * Math.Sin(2 * Math.PI * 440 * i / RATE))).ToArray();

        var bytes = WavFile.Encode(samples, RATE);
        var decoded = WavFile.Decode(bytes);

        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(24, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(34)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(22)));
        Assert.Equal(RATE, decoded.Rate);
        Assert.Equal(samples.Length, decoded.Samples.Length);
        Assert.All(samples.Zip(decoded.Samples), pair => Assert.InRange(Math.Abs(pair.First - pair.Second), 0, 2.5e-7));
    }

    [Fact]
    public void EncodingClampsOverloadsAndSilencesNaN()
    {
        var decoded = WavFile.Decode(WavFile.Encode([2f, -3f, float.NaN], RATE, WavSampleFormat.Pcm16));

        Assert.InRange(decoded.Samples[0], 0.999f, 1f);
        Assert.InRange(decoded.Samples[1], -1f, -0.999f);
        Assert.Equal(0f, decoded.Samples[2]);
    }

    [Fact]
    public void FloatWavRoundTripsExactly()
    {
        float[] samples = [0.1f, -0.25f, 0.5f];

        Assert.Equal(samples, WavFile.Decode(WavFile.Encode(samples, 44100, WavSampleFormat.Float32)).Samples);
    }

    [Fact]
    public void StereoIsMixedDownAndUnknownChunksAreSkipped()
    {
        var bytes = StereoPcm16WithOddChunk([(16384, 0), (-32768, -32768)]);

        var decoded = WavFile.Decode(bytes);

        Assert.Equal(44100, decoded.Rate);
        Assert.Equal(2, decoded.Samples.Length);
        Assert.Equal(0.25f, decoded.Samples[0], 4);
        Assert.Equal(-1f, decoded.Samples[1], 4);
    }

    [Fact]
    public void ATakeCutOffMidWriteStillReads()
    {
        var bytes = WavFile.Encode(new float[100], RATE);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), int.MaxValue);

        Assert.Equal(100, WavFile.Decode(bytes).Samples.Length);
    }

    [Fact]
    public void AFileThatIsNotWavIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => WavFile.Decode("hello, this is not audio"u8.ToArray()));
    }

    [Fact]
    public void TwoSoundsInATakeAreTwoClipsWithTheirLeadAndTail()
    {
        var take = Room(4.0);
        Sound(take, 0.50, 1.20);
        Sound(take, 2.40, 3.10);

        var regions = SoundRegions.Find(take, RATE);

        Assert.Equal(2, regions.Count);
        Assert.InRange(regions[0].Start, 0.47, 0.50);
        Assert.InRange(regions[0].End, 1.25, 1.36);
        Assert.InRange(regions[1].Start, 2.37, 2.40);
        Assert.InRange(regions[1].End, 3.15, 3.26);
    }

    [Fact]
    public void ABreathInsideAGroanDoesNotSplitIt()
    {
        var take = Room(3.0);
        Sound(take, 0.50, 1.00);
        Sound(take, 1.15, 1.80);

        Assert.Single(SoundRegions.Find(take, RATE));
    }

    [Fact]
    public void AClickIsNotAClip()
    {
        var take = Room(3.0);
        Sound(take, 1.00, 1.03);
        Sound(take, 2.00, 2.60);

        var regions = SoundRegions.Find(take, RATE);

        Assert.Single(regions);
        Assert.InRange(regions[0].Start, 1.95, 2.00);
    }

    [Fact]
    public void SilenceHasNoClips()
    {
        Assert.Empty(SoundRegions.Find(Room(2.0, level: 0.0002), RATE));
        Assert.Empty(SoundRegions.Find(ReadOnlySpan<float>.Empty, RATE));
    }

    [Fact]
    public void ATakeThatIsOneLongSoundIsOneClip()
    {
        var take = Room(2.0);
        Sound(take, 0, 2.0);

        var region = Assert.Single(SoundRegions.Find(take, RATE));

        Assert.InRange(region.Start, 0, 0.02);
        Assert.InRange(region.End, 1.98, 2.0);
    }

    [Fact]
    public void ClipsCloseTogetherNeverOverlap()
    {
        var take = Room(2.0);
        Sound(take, 0.20, 0.60);
        Sound(take, 0.95, 1.40);

        var regions = SoundRegions.Find(take, RATE, new RegionOptions { MinGapSeconds = 0.2, TailSeconds = 0.5 });

        Assert.Equal(2, regions.Count);
        Assert.True(regions[0].End <= regions[1].Start);
    }

    [Fact]
    public void EveryKnobIsUniqueInRangeAndShown()
    {
        Assert.Equal(SfxKnobs.All.Count, SfxKnobs.All.Select(k => k.Id).Distinct().Count());
        Assert.All(SfxKnobs.All, knob => Assert.InRange(knob.Neutral, knob.Min, knob.Max));
        Assert.All(SfxKnobs.All, knob => Assert.Contains(knob.Group, SfxKnobs.Groups));
        Assert.All(SfxKnobs.Groups, group => Assert.Contains(SfxKnobs.All, knob => knob.Group == group));
    }

    [Fact]
    public void ARecipeAlwaysHasEveryKnob()
    {
        var neutral = SfxKnobs.Neutral();
        var saved = SfxKnobs.Complete(new Dictionary<string, double> { ["pitch"] = -40, ["gone"] = 3, ["drive"] = double.NaN });

        Assert.Equal(SfxKnobs.All.Count, neutral.Count);
        Assert.Equal(0, neutral["pitch"]);
        Assert.Equal(-90, neutral["gate"]);
        Assert.Equal(-12, saved["pitch"]);
        Assert.Equal(0, saved["drive"]);
        Assert.False(saved.ContainsKey("gone"));
        Assert.Equal(1, saved["voice"]);
    }

    [Fact]
    public void KnobsShowTheirValueAndSwitchesShowOnOrOff()
    {
        Assert.Equal("off", SfxKnobs.Find("gate")!.Show(-90));
        Assert.Equal("-50 dB", SfxKnobs.Find("gate")!.Show(-50));
        Assert.Equal("-4.0 st", SfxKnobs.Find("pitch")!.Show(-4));
        Assert.Equal("on", SfxKnobs.Find("tape")!.Show(1));
        Assert.True(SfxKnobs.Find("reverse")!.IsSwitch);
        Assert.False(SfxKnobs.Find("drive")!.IsSwitch);
    }

    [Fact]
    public void ATakeIsSavedListedAndLoadedBack()
    {
        var store = new RecordingsStore(directory);
        var samples = Room(1.0, level: 0.1);
        var at = new DateTimeOffset(2026, 11, 22, 15, 10, 0, TimeSpan.Zero);
        var session = new TakeSession { Device = "Microphone (USB Audio)", At = at, Regions = [new(0.1, 0.5)], Recipe = new Dictionary<string, double> { ["pitch"] = -4 } };

        var first = store.SaveTake(samples, RATE, session);
        var second = store.SaveTake(samples, RATE, new TakeSession { At = at.AddMinutes(1) });
        var loaded = store.LoadTake(first.Id);

        Assert.Equal([second.Id, first.Id], store.ListTakes().Select(t => t.Id));
        Assert.Equal(1.0, first.Seconds, 3);
        Assert.Equal(1, first.Clips);
        Assert.NotNull(loaded);
        Assert.Equal(samples.Length, loaded.Value.Audio.Samples.Length);
        Assert.Equal("Microphone (USB Audio)", loaded.Value.Session.Device);
        Assert.Equal([new SoundRegion(0.1, 0.5)], loaded.Value.Session.Regions);
        Assert.Equal(-4, loaded.Value.Session.Recipe["pitch"]);
    }

    [Fact]
    public void TwoTakesInOneSecondKeepBothFiles()
    {
        var store = new RecordingsStore(directory);
        var at = DateTimeOffset.Now;

        var first = store.SaveTake(new float[480], RATE, new TakeSession { At = at });
        var second = store.SaveTake(new float[480], RATE, new TakeSession { At = at });

        Assert.NotEqual(first.Id, second.Id);
        Assert.EndsWith("-2", second.Id);
        Assert.Equal(2, store.ListTakes().Count);
    }

    [Fact]
    public void ADeletedTakeGoesToTheTrashAndComesBack()
    {
        var store = new RecordingsStore(directory);
        var take = store.SaveTake(new float[480], RATE, new TakeSession { At = DateTimeOffset.Now });

        store.TrashTake(take.Id);

        Assert.Empty(store.ListTakes());
        Assert.Single(store.ListTrash());
        Assert.True(File.Exists(Path.Combine(store.TrashDirectory, take.Id + ".wav")));

        store.RestoreTake(take.Id);

        Assert.Single(store.ListTakes());
        Assert.Empty(store.ListTrash());
    }

    [Fact]
    public void ATakeIdCannotReachOutsideTheTakesFolder()
    {
        var store = new RecordingsStore(directory);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "take-x.wav"), WavFile.Encode(new float[10], RATE));

        Assert.Null(store.LoadTake("take-..\\take-x"));
        Assert.Null(store.LoadTake("other"));
        store.TrashTake("take-..\\take-x");
        Assert.True(File.Exists(Path.Combine(directory, "take-x.wav")));
    }

    [Fact]
    public void ATakeIsNamedAndFiledAndASessionLoadedEarlierCannotUndoEither()
    {
        var store = new RecordingsStore(directory);
        var session = new TakeSession { At = DateTimeOffset.Now, Name = "zombie" };
        var take = store.SaveTake(new float[480], RATE, session);

        store.RenameTake(take.Id, "  Wraith   groan\n");
        store.MoveTake(take.Id, "Old Golem", "attacks");
        session.Recipe["pitch"] = -3;
        store.SaveSession(take.Id, session);

        var listed = store.ListLibrary().Takes.Single();
        Assert.Equal(("Wraith groan", "Old Golem", "attacks"), (listed.Title, listed.Character, listed.Folder));
        Assert.Equal(("Wraith groan", "Old Golem"), (session.Title, session.Character));
        var loaded = store.LoadTake(take.Id)!.Value.Session;
        Assert.Equal(-3, loaded.Recipe["pitch"]);
        Assert.Equal("zombie", loaded.Name);
        Assert.Equal(["attacks"], store.ListLibrary().Characters.Single().Folders.Select(f => f.Name));

        store.MoveTake(take.Id, "", "attacks");

        Assert.Equal(("", ""), (store.ListLibrary().Takes.Single().Character, store.ListLibrary().Takes.Single().Folder));
    }

    [Fact]
    public void ATakeFromBeforeFoldersIsUntitledAndUnfiledAndCanStillBeNamed()
    {
        var store = new RecordingsStore(directory);
        Directory.CreateDirectory(store.TakesDirectory);
        File.WriteAllBytes(Path.Combine(store.TakesDirectory, "take-old.wav"), WavFile.Encode(new float[RATE / 2], RATE));
        File.WriteAllText(Path.Combine(store.TakesDirectory, "take-old.json"), """{"device":"mic","rate":48000,"seconds":0.5,"regions":[],"name":"zombie"}""");
        File.WriteAllBytes(Path.Combine(store.TakesDirectory, "take-bare.wav"), WavFile.Encode(new float[RATE], RATE));

        var library = store.ListLibrary();

        Assert.Equal(2, library.Takes.Count);
        Assert.All(library.Takes, t => Assert.Equal(("", "", ""), (t.Title, t.Character, t.Folder)));
        Assert.Empty(library.Characters);

        store.RenameTake("take-bare", "breath");

        var bare = store.ListLibrary().Takes.Single(t => t.Id == "take-bare");
        Assert.Equal("breath", bare.Title);
        Assert.Equal(1.0, bare.Seconds, 3);
    }

    [Fact]
    public void ATrashedTakeKeepsWhereItWasFiledAndATakeAloneKeepsItsCharacterListed()
    {
        var store = new RecordingsStore(directory);
        var take = store.SaveTake(new float[480], RATE, new TakeSession { At = DateTimeOffset.Now });
        store.MoveTake(take.Id, "Wight", "pain");

        store.TrashTake(take.Id);

        Assert.Equal(("Wight", "pain"), (store.ListTrash().Single().Character, store.ListTrash().Single().Folder));
        store.RestoreTake(take.Id);
        File.Delete(store.CharactersFile);
        var library = store.ListLibrary();
        Assert.Equal(("Wight", "pain"), (library.Takes.Single().Character, library.Takes.Single().Folder));
        Assert.Equal(["Wight"], library.Characters.Select(c => c.Name));
        Assert.Equal(["pain"], library.Characters[0].Folders.Select(f => f.Name));
    }

    [Fact]
    public void AnEmptyCharacterOrFolderStaysAndANameIsOneWhateverItsCase()
    {
        var store = new RecordingsStore(directory);

        Assert.Equal("OLD GOLEM", store.CreateCharacter(" OLD  GOLEM "));
        Assert.Equal("OLD GOLEM", store.CreateCharacter("old golem"));
        Assert.Equal("attacks", store.CreateFolder("old golem", "attacks"));
        Assert.Equal("attacks", store.CreateFolder("OLD GOLEM", "ATTACKS"));
        Assert.Equal("", store.CreateFolder("nobody", "attacks"));
        Assert.Equal("", store.CreateCharacter("  "));
        store.CreateCharacter("Wight");

        var characters = new RecordingsStore(directory).ListLibrary().Characters;
        Assert.Equal(["OLD GOLEM", "Wight"], characters.Select(c => c.Name));
        Assert.Equal(["attacks"], characters[0].Folders.Select(f => f.Name));
        Assert.Empty(characters[1].Folders);
    }

    [Fact]
    public void RenamingACharacterOrFolderTakesItsTakesAlongAndASharedNameMergesThem()
    {
        var store = new RecordingsStore(directory);
        var at = DateTimeOffset.Now;
        store.SaveTake(new float[480], RATE, new TakeSession { At = at, Character = "Wight", Folder = "pain" });
        var trashed = store.SaveTake(new float[480], RATE, new TakeSession { At = at, Character = "Zombies", Folder = "idle" });
        store.TrashTake(trashed.Id);

        Assert.Equal("WIGHT", store.RenameCharacter("wight", "WIGHT"));
        Assert.Equal("hurt", store.RenameFolder("WIGHT", "pain", "hurt"));
        Assert.Equal("WIGHT", store.RenameCharacter("Zombies", "wight"));

        var library = store.ListLibrary();
        Assert.Equal(["WIGHT"], library.Characters.Select(c => c.Name));
        Assert.Equal(["hurt", "idle"], library.Characters[0].Folders.Select(f => f.Name));
        Assert.Equal(("WIGHT", "hurt"), (library.Takes.Single().Character, library.Takes.Single().Folder));
        Assert.Equal(("WIGHT", "idle"), (library.Trash.Single().Character, library.Trash.Single().Folder));
    }

    [Fact]
    public void RemovingACharacterOrFolderNeverDeletesATake()
    {
        var store = new RecordingsStore(directory);
        var at = DateTimeOffset.Now;
        var golem = store.SaveTake(new float[480], RATE, new TakeSession { At = at, Character = "Golem", Folder = "roars" });
        store.SaveTake(new float[480], RATE, new TakeSession { At = at, Character = "Old Golem", Folder = "attacks" });

        store.RemoveFolder("golem", "ROARS");

        Assert.Equal(("Golem", ""), Place(store, golem.Id));
        store.RemoveCharacter("GOLEM");
        var library = store.ListLibrary();
        Assert.Equal(2, library.Takes.Count);
        Assert.Equal(("", ""), Place(store, golem.Id));
        Assert.Equal(["Old Golem"], library.Characters.Select(c => c.Name));
    }

    [Fact]
    public void FoldingIsKeptForEachCharacterAndFolder()
    {
        var store = new RecordingsStore(directory);
        store.CreateCharacter("Wight");
        store.CreateFolder("Wight", "pain");
        store.CreateFolder("Wight", "idle");

        store.SetCollapsed("wight", "", true);
        store.SetCollapsed("Wight", "PAIN", true);

        var wight = new RecordingsStore(directory).ListLibrary().Characters.Single();
        Assert.True(wight.IsCollapsed);
        Assert.Equal([("idle", false), ("pain", true)], wight.Folders.Select(f => (f.Name, f.IsCollapsed)));
    }

    [Fact]
    public void ExportsAreNumberedAndNeverOverwrite()
    {
        var store = new RecordingsStore(directory);
        var clip = new[] { 0f, 0.5f, -0.25f };

        var first = store.Export("Zombie Groan", clip, RATE, new ExportRecord { Take = "take-1", Description = "raspy and evil → more ghostly" });
        var other = store.Export("zombie", clip, RATE, new ExportRecord());
        var second = store.Export("zombie groan", clip, RATE, new ExportRecord());

        Assert.Equal("zombie_groan_01.wav", first.FileName);
        Assert.Equal("zombie_01.wav", other.FileName);
        Assert.Equal("zombie_groan_02.wav", second.FileName);
        var record = JsonSerializer.Deserialize<ExportRecord>(File.ReadAllBytes(Path.ChangeExtension(first.Path, ".json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("take-1", record.Take);
        Assert.Equal("raspy and evil → more ghostly", record.Description);
        Assert.Equal(-6.02, record.PeakDb, 2);
        Assert.Equal(RATE, record.Rate);
        Assert.Equal(clip.Length, WavFile.Decode(File.ReadAllBytes(first.Path)).Samples.Length);
    }

    [Theory]
    [InlineData("Zombie Groan!", "zombie_groan")]
    [InlineData("  wraith-attack  2 ", "wraith-attack_2")]
    [InlineData("../../evil", "evil")]
    [InlineData("", "sfx")]
    [InlineData(null, "sfx")]
    [InlineData("???", "sfx")]
    public void ExportNamesAreSafeFileNames(string? name, string expected)
    {
        Assert.Equal(expected, RecordingsStore.SafeName(name));
    }

    [Fact]
    public void UndoGoesBackAndRedoForward()
    {
        var history = new EditHistory<string>();

        history.Record("a");
        history.Record("b");

        Assert.True(history.TryUndo("c", out var back));
        Assert.Equal("b", back);
        Assert.True(history.TryUndo(back, out back));
        Assert.Equal("a", back);
        Assert.False(history.TryUndo(back, out _));
        Assert.True(history.TryRedo(back, out var forward));
        Assert.Equal("b", forward);
        Assert.True(history.TryRedo(forward, out forward));
        Assert.Equal("c", forward);
        Assert.False(history.CanRedo);
    }

    [Fact]
    public void ANewEditAfterAnUndoDropsTheRedo()
    {
        var history = new EditHistory<int>(limit: 3);
        history.Record(1);
        history.TryUndo(2, out _);

        history.Record(1);

        Assert.False(history.CanRedo);
        history.Record(2);
        history.Record(3);
        history.Record(4);
        Assert.True(history.TryUndo(5, out var a));
        Assert.True(history.TryUndo(a, out var b));
        Assert.True(history.TryUndo(b, out var c));
        Assert.Equal([4, 3, 2], [a, b, c]);
        Assert.False(history.CanUndo);
    }

    [Fact]
    public void TheFirstVariationIsTheClipAsSetAndTheRestSpreadAcrossTheRange()
    {
        var variations = SfxVariations.Make(5, 2.0, seed: 3);

        Assert.Equal(5, variations.Count);
        Assert.Equal(new SfxVariation(0, 1337), variations[0]);
        Assert.All(variations.Skip(1), v => Assert.InRange(v.PitchOffset, -2.0, 2.0));
        var offsets = variations.Skip(1).Select(v => v.PitchOffset).Order().ToArray();
        Assert.True(offsets[0] < -1 && offsets[^1] > 1, "the spread reaches both ends");
        Assert.Equal(4, variations.Skip(1).Select(v => v.Seed).Distinct().Count());
        Assert.Equal(variations, SfxVariations.Make(5, 2.0, seed: 3));
    }

    [Fact]
    public void VariationCountsAreClamped()
    {
        Assert.Single(SfxVariations.Make(0, 1, 1));
        Assert.Equal(SfxVariations.MAX_COUNT, SfxVariations.Make(99, 1, 1).Count);
        Assert.Equal(2, SfxVariations.Make(2, 1, 1).Count);
        Assert.InRange(Math.Abs(SfxVariations.Make(2, 1, 1)[1].PitchOffset), 0.75, 1);
        Assert.All(SfxVariations.Make(4, 0, 1), v => Assert.Equal(0, v.PitchOffset));
    }

    [Fact]
    public void TheAgentsAnswerMovesOnlyTheKnobsItNamesFromTheCurrentOnes()
    {
        var current = SfxKnobs.Neutral();
        current["pitch"] = -5;
        current["rasp"] = 0.4;

        var reply = SfxAgent.Read(Output("""{"start":"current","changes":{"rasp":0.9,"wobble":20},"say":"More breath and a shake."}"""), current);

        Assert.False(reply.IsFresh);
        Assert.Equal(-5, reply.Recipe["pitch"]);
        Assert.Equal(0.9, reply.Recipe["rasp"]);
        Assert.Equal(20, reply.Recipe["wobble"]);
        Assert.Equal("More breath and a shake.", reply.Say);
        Assert.Equal(SfxKnobs.All.Count, reply.Recipe.Count);
    }

    [Fact]
    public void AFreshAnswerStartsFromNeutralAndClampsAndIgnoresUnknownKnobs()
    {
        var current = SfxKnobs.Neutral();
        current["pitch"] = -5;

        var reply = SfxAgent.Read(Output("""{"start":"neutral","changes":{"throat":-30,"chains":1},"say":"A giant."}"""), current);

        Assert.True(reply.IsFresh);
        Assert.Equal(0, reply.Recipe["pitch"]);
        Assert.Equal(-8, reply.Recipe["throat"]);
        Assert.False(reply.Recipe.ContainsKey("chains"));
    }

    [Fact]
    public void AnAnswerInTheResultTextIsReadWhenThereIsNoStructuredOutput()
    {
        var output = JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result = """{"start":"current","changes":{"fry":0.5},"say":"Creakier."}""" });

        Assert.Equal(0.5, SfxAgent.Read(output, SfxKnobs.Neutral()).Recipe["fry"]);
    }

    [Theory]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"result":"Invalid API key · Please run /login"}""", "Please run /login")]
    [InlineData("""{"type":"result","subtype":"success","is_error":false,"result":"I would make it raspier."}""", "without knob changes")]
    [InlineData("not json at all", "not JSON")]
    public void AFailedAnswerSaysWhy(string output, string expected)
    {
        var failure = Assert.Throws<SfxAgentException>(() => SfxAgent.Read(output, SfxKnobs.Neutral()));

        Assert.Contains(expected, failure.Message);
    }

    [Fact]
    public void LessonsComeBackOnlyWhenTheAgentLearnedSomething()
    {
        var quiet = SfxAgent.Read(Output("""{"start":"current","changes":{},"say":"Noted."}"""), SfxKnobs.Neutral());
        var taught = SfxAgent.Read(Output("""{"start":"current","changes":{},"say":"Noted.","lessons":["  once: likes light fry  ","","once: likes light fry","Crush above 0.1 is too distorted."]}"""), SfxKnobs.Neutral());

        Assert.Null(quiet.Lessons);
        Assert.Equal(["once: likes light fry", "Crush above 0.1 is too distorted."], taught.Lessons);
    }

    [Fact]
    public void TheUsersOwnRulesSurviveWhateverTheAgentReturns()
    {
        string[] before = ["old lesson", SfxAgent.USER_LESSON + "never slow my voice down"];

        var after = SfxAgent.KeepUsersRules(before, ["a new lesson"]);

        Assert.Equal([SfxAgent.USER_LESSON + "never slow my voice down", "a new lesson"], after);
        Assert.DoesNotContain("old lesson", after);
    }

    [Fact]
    public void EveryChangeToTheLessonsKeepsTheListBefore()
    {
        var store = new RecordingsStore(directory);

        store.SaveLessons(["first"], DateTimeOffset.Now);
        store.SaveLessons(["first", "second"], DateTimeOffset.Now.AddSeconds(1));

        Assert.Equal(["first", "second"], store.LoadLessons());
        var kept = Assert.Single(Directory.GetFiles(store.LessonsHistoryDirectory));
        Assert.Equal(["first"], JsonSerializer.Deserialize<List<string>>(File.ReadAllText(kept)));
    }

    [Fact]
    public void TheSchemaNamesEveryKnobWithItsRange()
    {
        using var schema = JsonDocument.Parse(SfxAgent.Schema());
        var knobs = schema.RootElement.GetProperty("properties").GetProperty("changes").GetProperty("properties");

        Assert.All(SfxKnobs.All, knob =>
        {
            var property = knobs.GetProperty(knob.Id);
            Assert.Equal(knob.Min, property.GetProperty("minimum").GetDouble());
            Assert.Equal(knob.Max, property.GetProperty("maximum").GetDouble());
        });
        Assert.Equal(["start", "changes", "say"], schema.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(SfxAgent.MAX_LESSONS, schema.RootElement.GetProperty("properties").GetProperty("lessons").GetProperty("maxItems").GetInt32());
    }

    [Fact]
    public void TheAgentRunsHeadlessWithNoToolsSessionOrSettings()
    {
        var arguments = SfxAgent.Arguments("C:/skill.md");

        Assert.Equal("-p", arguments[0]);
        Assert.Equal("", arguments[arguments.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("", arguments[arguments.ToList().IndexOf("--setting-sources") + 1]);
        Assert.Contains("--no-session-persistence", arguments);
        Assert.Equal("C:/skill.md", arguments[arguments.ToList().IndexOf("--system-prompt-file") + 1]);
        Assert.Equal(SfxAgent.MODEL, arguments[arguments.ToList().IndexOf("--model") + 1]);
    }

    [Fact]
    public void ThePromptCarriesTheWordsTheClipTheKnobsAndWhatWasSaid()
    {
        var current = SfxKnobs.Neutral();
        current["pitch"] = -4.5;
        var history = new List<SfxAgentTurn>
        {
            new() { Said = "raspy and evil", Reply = "Darker and rougher.", Rating = 1 },
            new() { Said = "can I hear the original?", Reply = "Press original.", IsAnswerOnly = true },
            new() { Said = "more", Reply = "Rougher still.", Rating = -1 },
        };
        string[] lessons = ["Never turn tape on: the user wants their own speed.", SfxAgent.USER_LESSON + "keep the words understandable"];

        var prompt = SfxAgent.Prompt("more ghostly", current, history, lessons, new SfxClipFacts(1.2, -6, -18, -64, 120, 900));

        Assert.StartsWith("The user says: \"more ghostly\"", prompt);
        Assert.Contains("voice pitch about 120 Hz", prompt);
        Assert.Contains("noise floor -64.0 dBFS", prompt);
        Assert.Contains("The user said \"raspy and evil\"; you answered \"Darker and rougher.\" (this made v1). The user liked this version.", prompt);
        Assert.Contains("you answered \"Press original.\".\n", prompt);
        Assert.Contains("you answered \"Rougher still.\" (this made v2). The user rejected this version.", prompt);
        Assert.Contains("- Never turn tape on: the user wants their own speed.\n", prompt);
        Assert.Contains("- (you were told) keep the words understandable\n", prompt);
        Assert.Contains("pitch = -4.5 st; -12 to 7", prompt);
        Assert.Contains("tape = 0; 0 to 1 (a switch)", prompt);
        Assert.All(SfxKnobs.All, knob => Assert.Contains("\n" + knob.Id + " = ", prompt));
    }

    [Fact]
    public void ClipFactsFindThePitchAndTheLevels()
    {
        var clip = Enumerable.Range(0, RATE).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * 140 * i / RATE))).ToArray();

        var facts = SfxClipFacts.Measure(clip, RATE, -63);

        Assert.InRange(facts.PitchHz, 136, 144);
        Assert.InRange(facts.PeakDb, -6.1, -5.9);
        Assert.InRange(facts.LoudnessDb, -9.2, -8.8);
        Assert.InRange(facts.BrightnessHz, 135, 145);
        Assert.Equal(1.0, facts.Seconds, 3);
        Assert.Equal(-63, facts.NoiseFloorDb);
    }

    [Fact]
    public void NoiseHasNoPitchAndTheTakeHasAFloor()
    {
        var noise = Room(1.0, level: 0.2);

        Assert.Equal(0, SfxClipFacts.Measure(noise, RATE, -60).PitchHz);
        Assert.InRange(SoundRegions.NoiseFloorDb(Room(2.0), RATE), -75, -65);
    }

    [Fact]
    public void ANewVoiceKeepsTheOldConversationAndStartsEmpty()
    {
        var store = new RecordingsStore(directory);
        store.SaveConversation("Wraith", [new SfxAgentTurn { Said = "demonic", Reply = "Down and doubled.", Recipe = new() { ["pitch"] = -8 } }]);

        Assert.Equal("demonic", Assert.Single(store.LoadConversation("wraith")).Said);

        store.ArchiveConversation("Wraith", DateTimeOffset.Now);

        Assert.Empty(store.LoadConversation("Wraith"));
        var archived = Assert.Single(Directory.GetFiles(store.ConversationsDirectory));
        Assert.Contains("demonic", File.ReadAllText(archived));
    }

    [Fact]
    public void EachCharacterKeepsItsOwnVoiceAndKnobs()
    {
        var store = new RecordingsStore(directory);
        store.SaveConversation("Zombie King", [new SfxAgentTurn { Said = "nasty evil ghost man", Recipe = new() { ["pitch"] = -2 } }]);
        store.SaveKnobs("Zombie King", new Dictionary<string, double> { ["pitch"] = -1 });
        store.SaveConversation("Golem-King", [new SfxAgentTurn { Said = "another with the same file name" }]);

        store.ArchiveConversation("Wraith", DateTimeOffset.Now);

        Assert.Equal("nasty evil ghost man", Assert.Single(store.LoadConversation("zombie king")).Said);
        Assert.Equal(-1, store.CurrentKnobs("Zombie King")["pitch"]);
        Assert.Equal("another with the same file name", Assert.Single(store.LoadConversation("Golem-King")).Said);
        Assert.Empty(store.LoadConversation("Wraith"));
        Assert.Equal(SfxKnobs.Neutral(), store.CurrentKnobs("Wraith"));
        Assert.False(Directory.Exists(store.ConversationsDirectory));
    }

    [Fact]
    public void AVoiceGoesWithItsCharactersNameAndAMergeNeverWritesOverOne()
    {
        var store = new RecordingsStore(directory);
        store.CreateCharacter("Wraith");
        store.CreateCharacter("Zombie");
        store.CreateCharacter("Wight");
        store.SaveConversation("Wraith", [new SfxAgentTurn { Said = "wraith voice" }]);
        store.SaveConversation("Zombie", [new SfxAgentTurn { Said = "zombie voice" }]);
        store.SaveConversation("Wight", [new SfxAgentTurn { Said = "wight voice" }]);

        store.RenameCharacter("Wraith", "Wraith Lord");
        store.RenameCharacter("Zombie", "Wight");
        store.RemoveCharacter("Wraith Lord");

        Assert.Equal("wraith voice", Assert.Single(store.LoadConversation("Wraith Lord")).Said);
        Assert.Empty(store.LoadConversation("Wraith"));
        Assert.Equal("wight voice", Assert.Single(store.LoadConversation("Wight")).Said);
        Assert.Contains("zombie voice", File.ReadAllText(Assert.Single(Directory.GetFiles(store.ConversationsDirectory))));
    }

    [Fact]
    public void TheOldSharedVoiceGoesToTheCharacterItLastExportedFor()
    {
        var store = new RecordingsStore(directory);
        var king = store.SaveTake(Room(1.0), RATE, new TakeSession { At = DateTimeOffset.Now.AddHours(-1), Character = "Zombie King" }).Id;
        store.SaveTake(Room(1.0), RATE, new TakeSession { At = DateTimeOffset.Now, Character = "Wraith" });
        File.WriteAllText(store.ConversationFile, $$"""[{"said":"nasty evil ghost man","recipe":{"pitch":-2},"pendingTake":"{{king}}"}]""");

        var adopted = store.AdoptSharedVoice(new Dictionary<string, double> { ["pitch"] = -3 });

        Assert.Equal("Zombie King", adopted);
        Assert.False(File.Exists(store.ConversationFile));
        Assert.Equal("nasty evil ghost man", Assert.Single(store.LoadConversation("Zombie King")).Said);
        Assert.Equal(-3, store.LoadKnobs("Zombie King")["pitch"]);
        Assert.Null(store.AdoptSharedVoice(new Dictionary<string, double>()));
    }

    [Fact]
    public void AnOldSharedVoiceWithNoExportGoesToTheNewestTakesCharacterAndNeverOverAVoice()
    {
        var store = new RecordingsStore(directory);
        store.SaveTake(Room(1.0), RATE, new TakeSession { At = DateTimeOffset.Now, Character = "Wraith" });
        store.SaveConversation("Wraith", [new SfxAgentTurn { Said = "wraith voice" }]);
        File.WriteAllText(store.ConversationFile, """[{"said":"made before"}]""");

        Assert.Null(store.AdoptSharedVoice(new Dictionary<string, double>()));

        Assert.Equal("wraith voice", Assert.Single(store.LoadConversation("Wraith")).Said);
        Assert.False(File.Exists(store.ConversationFile));
        Assert.Contains("made before", File.ReadAllText(Assert.Single(Directory.GetFiles(store.ConversationsDirectory))));
    }

    [Theory]
    [InlineData("C:\\Users\\me\\AppData\\Local\\AgentManager\\SfxAgent", true)]
    [InlineData("c:/users/me/appdata/local/agentmanager/sfxagent/", true)]
    [InlineData("C:\\Users\\me\\AppData\\Local\\AgentManager\\SfxAgent\\sub", true)]
    [InlineData("C:\\Users\\me\\AppData\\Local\\AgentManager\\SfxAgentOther", false)]
    [InlineData("C:\\Work\\MyProject", false)]
    [InlineData(null, false)]
    public void TheSfxAgentsOwnSessionsAreNeverCards(string? cwd, bool isIgnored)
    {
        Assert.Equal(isIgnored, AgentManager.Core.Claude.ClaudeSource.IsInFolder(cwd, ["C:\\Users\\me\\AppData\\Local\\AgentManager\\SfxAgent"]));
    }

    private static (string Character, string Folder) Place(RecordingsStore store, string id)
    {
        var take = store.ListTakes().Single(t => t.Id == id);
        return (take.Character, take.Folder);
    }

    [Fact]
    public void AnExportTheUserAskedForComesBackWithItsClipsNameCountAndPlaceInTheGame()
    {
        var plain = SfxAgent.Read(Output("""{"start":"current","changes":{},"say":"Exporting."}"""), SfxKnobs.Neutral());
        var all = SfxAgent.Read(Output("""{"start":"current","changes":{"rasp":0.6},"say":"Raspier, exporting.","export":{"clips":"all"}}"""), SfxKnobs.Neutral());
        var named = SfxAgent.Read(Output("""{"start":"current","changes":{},"say":"Done.","export":{"clips":"selected","name":"  wraith groan ","variations":40,"game":"the  wraith's\ngroans"}}"""), SfxKnobs.Neutral());

        Assert.Null(plain.Export);
        Assert.Equal(new SfxExportRequest(true, "", 0, ""), all.Export);
        Assert.Equal(0.6, all.Recipe["rasp"]);
        Assert.Equal(new SfxExportRequest(false, "wraith groan", SfxVariations.MAX_COUNT, "the wraith's groans"), named.Export);
        Assert.Contains("\"export\"", SfxAgent.Schema());
    }

    [Fact]
    public void AGameHandOffWritesItsBriefAndStartsAnAgentInTheProjectOnlyWhenThisRunMay()
    {
        var started = new List<(string Command, string Folder, string Title)>();
        var handoff = new SfxHandoff("export it and put it in game as the Old Golem's swing grunt", "the Old Golem's swing grunt", [@"C:\rec\exports\grunt_01.wav", @"C:\rec\exports\grunt_02.wav"], "big swing grunt", "OLD GOLEM", "attacks");
        var at = new DateTimeOffset(2026, 11, 22, 21, 0, 0, TimeSpan.Zero);

        var probe = new SfxGameHandoff(Path.Combine(directory, "probe"), () => @"C:\Project", "claude", mayStart: false, (command, folder, title) => started.Add((command, folder, title))).Start(handoff, at);
        var real = new SfxGameHandoff(Path.Combine(directory, "real"), () => @"C:\Project", "claude", mayStart: true, (command, folder, title) => started.Add((command, folder, title))).Start(handoff, at);

        Assert.False(probe.IsStarted);
        Assert.True(File.Exists(probe.BriefPath));
        Assert.True(real.IsStarted);
        var (command, folder, title) = Assert.Single(started);
        Assert.Equal(@"C:\Project", folder);
        Assert.Equal("SFX in game: the Old Golem's swing grunt", title);
        Assert.Equal($"claude -n \"{title}\" \"Read the brief at {real.BriefPath} and do what it asks.\"", command);
        var brief = File.ReadAllText(real.BriefPath);
        Assert.Contains("**the Old Golem's swing grunt**", brief);
        Assert.Contains(@"`C:\rec\exports\grunt_02.wav`", brief);
        Assert.Contains("(OLD GOLEM / attacks)", brief);
        Assert.Contains("audio skill", brief);
        Assert.Contains("sfx_export", brief);
    }

    [Fact]
    public void NothingTheUserSaysReachesTheGameAgentsCommandLine()
    {
        Assert.Equal("SFX in game: wraith groans dont stop", SfxGameHandoff.Title("wraith \"groans\" & dont % stop|"));
        Assert.Equal("SFX in game: recorded sound", SfxGameHandoff.Title("\"&%"));
        Assert.Throws<ArgumentException>(() => SfxGameHandoff.Command("claude", "SFX in game: x", @"C:\a&b\brief.md"));
    }

    [Fact]
    public async Task TheUsersWordsAreSavedTheMomentTheyAreSentAndTheAnswerFillsThemInWithTheRecorderClosed()
    {
        var store = new RecordingsStore(directory);
        var answer = new TaskCompletionSource<SfxAgentReply>();
        var asking = new SfxAsking(store, (_, _, _, _, _, _) => answer.Task);
        SfxAskResult? finished = null;
        asking.Finished += result => finished = result;
        var raspy = SfxKnobs.Neutral();
        raspy["rasp"] = 0.7;

        var run = asking.Start("hook it up to the golem king, keep him quiet", true, "Zombie King", SfxKnobs.Neutral(), [], [], null, "take-1");
        var waiting = Assert.Single(store.LoadConversation("Zombie King"));
        Assert.True(waiting.IsUnanswered);
        Assert.Equal("hook it up to the golem king, keep him quiet", waiting.Said);
        Assert.Null(asking.Start("another", true, "Wraith", SfxKnobs.Neutral(), [], [], null, "take-1"));

        answer.SetResult(new SfxAgentReply(raspy, "Raspier, and passing it to the game.", false, ["once: likes rasp"], new SfxExportRequest(true, "", 0, "the golem king, quiet and rare")));
        await asking.WaitAsync();

        var turn = Assert.Single(store.LoadConversation("Zombie King"));
        Assert.False(turn.IsUnanswered);
        Assert.False(turn.IsAnswerOnly);
        Assert.Equal("Raspier, and passing it to the game.", turn.Reply);
        Assert.Equal(0.7, turn.Recipe["rasp"]);
        Assert.Equal(new SfxExportRequest(true, "", 0, "the golem king, quiet and rare"), turn.PendingExport);
        Assert.Equal("take-1", turn.PendingTake);
        Assert.Equal(["once: likes rasp"], store.LoadLessons());
        Assert.Equal(0.7, store.LoadKnobs("Zombie King")["rasp"]);
        Assert.Empty(store.LoadConversation("Wraith"));
        Assert.Equal(run, finished!.Run);
        Assert.Null(asking.Current);
    }

    [Fact]
    public async Task AVerdictNeverLeavesAnExportWaitingAndAFailureKeepsTheWordsToSendAgain()
    {
        var store = new RecordingsStore(directory);
        var asking = new SfxAsking(store, (_, _, _, _, _, _) => Task.FromResult(new SfxAgentReply(SfxKnobs.Neutral(), "Noted.", false, null, new SfxExportRequest(true, "", 0, "the game"))));
        asking.Start("▲ I kept v2 (exported it)", false, "", SfxKnobs.Neutral(), [], [], null, "take-1");
        await asking.WaitAsync();
        var failing = new SfxAsking(store, (_, _, _, _, _, _) => Task.FromException<SfxAgentReply>(new SfxAgentException("Claude Code: usage limit")));
        failing.Start("make it raspy", true, "", SfxKnobs.Neutral(), [], [], null, "take-1");
        await failing.WaitAsync();

        var turns = store.LoadConversation("");
        Assert.Null(turns[0].PendingExport);
        Assert.True(turns[0].IsAnswerOnly);
        Assert.True(turns[1].IsUnanswered);
        Assert.True(turns[1].IsTyped);
        Assert.Equal("not answered: Claude Code: usage limit", turns[1].Reply);
    }

    [Fact]
    public async Task CancellingTakesTheWordsBackOutOfTheConversation()
    {
        var store = new RecordingsStore(directory);
        var asking = new SfxAsking(store, async (_, _, _, _, _, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            throw new InvalidOperationException();
        });
        SfxAskResult? finished = null;
        asking.Finished += result => finished = result;

        asking.Start("more ghostly", true, "Wraith", SfxKnobs.Neutral(), [], [], null, "take-1");
        asking.Cancel();
        await asking.WaitAsync();

        Assert.Empty(store.LoadConversation("Wraith"));
        Assert.True(finished!.IsCancelled);
    }

    [Fact]
    public void TheAgentIsNeverToldAboutAMessageItNeverAnswered()
    {
        var history = new List<SfxAgentTurn>
        {
            new() { Said = "raspy", Reply = "Raspier.", Recipe = SfxKnobs.Neutral() },
            new() { Said = "cut off when the manager closed", IsUnanswered = true, IsAnswerOnly = true },
        };

        var prompt = SfxAgent.Prompt("more", SfxKnobs.Neutral(), history, [], null);

        Assert.Contains("\"raspy\"", prompt);
        Assert.DoesNotContain("cut off when the manager closed", prompt);
    }

    private static string Output(string structured)
    {
        return "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"\",\"structured_output\":" + structured + "}";
    }

    private static float[] Room(double seconds, double level = 0.0005)
    {
        var random = new Random(7);
        return Enumerable.Range(0, (int)(seconds * RATE)).Select(_ => (float)((random.NextDouble() * 2 - 1) * level)).ToArray();
    }

    private static void Sound(float[] take, double from, double to)
    {
        for (var i = (int)(from * RATE); i < Math.Min(take.Length, (int)(to * RATE)); i++)
        {
            take[i] += (float)(0.4 * Math.Sin(2 * Math.PI * 140 * i / RATE));
        }
    }

    private static byte[] StereoPcm16WithOddChunk((short Left, short Right)[] frames)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var data = frames.Length * 4;
        writer.Write("RIFF"u8);
        writer.Write(4 + 24 + 8 + 4 + 8 + data);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)2);
        writer.Write(44100);
        writer.Write(44100 * 4);
        writer.Write((ushort)4);
        writer.Write((ushort)16);
        writer.Write("LIST"u8);
        writer.Write(3);
        writer.Write("abc"u8);
        writer.Write((byte)0);
        writer.Write("data"u8);
        writer.Write(data);
        foreach (var (left, right) in frames)
        {
            writer.Write(left);
            writer.Write(right);
        }

        return stream.ToArray();
    }
}
