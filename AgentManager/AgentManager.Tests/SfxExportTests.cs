using System.Text.Json.Nodes;
using AgentManager.Core.Sfx;

namespace AgentManager.Tests;

public sealed class SfxExportTests : IDisposable
{
    private const int RATE = 48000;

    private readonly string directory = Path.Combine(Path.GetTempPath(), "am-sfx-export-tests-" + Guid.NewGuid().ToString("N"));

    private readonly RecordingsStore store;

    private readonly FakeRenderer renderer = new();

    public SfxExportTests()
    {
        store = new RecordingsStore(directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AWholeCharacterExportsEveryClipOfEveryTakeNamedByItsFolder()
    {
        Take(1, "ZOMBIE KING", "Aggro", 2);
        Take(2, "ZOMBIE KING", "Hurt", 1);
        Take(3, "WRAITH", "", 1);
        store.SaveKnobs("Zombie King", new Dictionary<string, double>(SfxKnobs.Neutral()) { ["rasp"] = 0.4 });

        var outcome = await Exporter().ExportAsync(Ask(character: "zombie king", variations: 2));

        Assert.Equal(6, outcome.Files.Count);
        Assert.Equal(["aggro_01.wav", "aggro_02.wav", "aggro_03.wav", "aggro_04.wav", "hurt_01.wav", "hurt_02.wav"], outcome.Files.Select(file => file.FileName).Order().ToArray());
        Assert.All(renderer.Knobs, knobs => Assert.Equal(0.4, knobs["rasp"]));
        Assert.Equal(2, renderer.Loaded.Count);
        Assert.All(outcome.Files, file => Assert.True(File.Exists(file.Path) && File.Exists(Path.ChangeExtension(file.Path, ".json"))));
        Assert.Contains("Exported 6 files from 2 takes", outcome.Text);
    }

    [Fact]
    public async Task EachTakeExportsWithItsOwnCharactersVoice()
    {
        var king = Take(1, "ZOMBIE KING", "Aggro", 1);
        var wraith = Take(2, "WRAITH", "", 1);
        store.SaveKnobs("ZOMBIE KING", new Dictionary<string, double>(SfxKnobs.Neutral()) { ["rasp"] = 0.45 });
        store.SaveConversation("WRAITH", [new SfxAgentTurn { Said = "wet gurgle", Reply = "Wetter.", Recipe = new(SfxKnobs.Neutral()) { ["growl"] = 0.6 } }]);

        var outcome = await new SfxExporter(store, renderer).ExportAsync(new SfxExportAsk([king, wraith], "", "", null, 1, "", []));

        Assert.Equal(2, outcome.Files.Count);
        Assert.Contains(renderer.Knobs, knobs => knobs["rasp"] == 0.45 && knobs["growl"] == 0);
        Assert.Contains(renderer.Knobs, knobs => knobs["growl"] == 0.6 && knobs["rasp"] == 0);
        Assert.Contains("wet gurgle", File.ReadAllText(Path.ChangeExtension(outcome.Files.Single(file => file.FileName.StartsWith("wraith", StringComparison.Ordinal)).Path, ".json")));
    }

    [Fact]
    public async Task AVersionNamesOneVoiceSoTakesOfTwoCharactersAreRefusedIt()
    {
        var king = Take(1, "ZOMBIE KING", "Aggro", 1);
        var wraith = Take(2, "WRAITH", "", 1);

        var refused = await Assert.ThrowsAsync<SfxExportException>(() => Exporter().ExportAsync(new SfxExportAsk([king, wraith], "", "", 1, 1, "", [])));

        Assert.Contains("each with its own voice", refused.Message);
        Assert.Empty(renderer.Loaded);
    }

    [Fact]
    public async Task AVersionClipsAFolderAndANameNarrowTheExport()
    {
        Take(1, "ZOMBIE KING", "Aggro", 3);
        Take(2, "ZOMBIE KING", "Hurt", 1);
        var ghostly = SfxKnobs.Neutral();
        ghostly["wobble"] = 20;
        store.SaveConversation("ZOMBIE KING", [
            new SfxAgentTurn { Said = "raspy", Reply = "Raspier.", Recipe = SfxKnobs.Neutral() },
            new SfxAgentTurn { Said = "what changed?", Reply = "Nothing.", IsAnswerOnly = true, Recipe = SfxKnobs.Neutral() },
            new SfxAgentTurn { Said = "ghostly", Reply = "Ghostly.", Recipe = ghostly },
        ]);

        var outcome = await Exporter().ExportAsync(Ask(character: "ZOMBIE KING", folder: "aggro", version: 2, name: "king read", clips: [2, 9]));

        var file = Assert.Single(outcome.Files);
        Assert.Equal("king_read_01.wav", file.FileName);
        Assert.Equal(20, Assert.Single(renderer.Knobs)["wobble"]);
        Assert.Contains("raspy → ghostly", File.ReadAllText(Path.ChangeExtension(file.Path, ".json")));
    }

    [Fact]
    public async Task AnExportThatMatchesNothingSaysWhatToAskFor()
    {
        Take(1, "ZOMBIE KING", "Aggro", 1);
        var exporter = Exporter();

        var noCharacter = await Assert.ThrowsAsync<SfxExportException>(() => exporter.ExportAsync(Ask(character: "OLD GOLEM")));
        var nothing = await Assert.ThrowsAsync<SfxExportException>(() => exporter.ExportAsync(Ask()));
        var noVersion = await Assert.ThrowsAsync<SfxExportException>(() => exporter.ExportAsync(Ask(character: "ZOMBIE KING", version: 3)));

        Assert.Contains("No takes in OLD GOLEM", noCharacter.Message);
        Assert.Contains("sfx_list", nothing.Message);
        Assert.Contains("no versions yet", noVersion.Message);
        Assert.Empty(renderer.Loaded);
    }

    [Fact]
    public void TheListShowsTheVoicesVersionsAndEveryTakeByCharacterAndFolder()
    {
        var id = Take(1, "ZOMBIE KING", "Aggro", 2);
        store.RenameTake(id, "big roar");
        var unfiled = Take(2, "", "", 1);
        var raspy = SfxKnobs.Neutral();
        raspy["rasp"] = 0.6;
        store.SaveConversation("ZOMBIE KING", [new SfxAgentTurn { Said = "raspy and evil", Reply = "Done.", Recipe = raspy, Rating = 1 }]);
        store.SaveKnobs("ZOMBIE KING", raspy);

        var list = Exporter().List();

        Assert.Contains("ZOMBIE KING\n  voice now: v1\n    v1: \"raspy and evil\" (liked)\n  Aggro\n    " + id + " · \"big roar\" · 1.00 s · 2 clips", list);
        Assert.Contains("unfiled\n  voice: no versions yet\n  " + unfiled, list);
    }

    [Fact]
    public async Task TheMcpServerTalksToTheRunningManagerThroughThePipe()
    {
        Take(1, "ZOMBIE KING", "Aggro", 1);
        var pipe = "am-sfx-test-" + Guid.NewGuid().ToString("N");
        using var server = new SfxExportServer(Exporter(), pipe);
        server.Start();
        var mcp = new SfxMcp((request, token) => SfxExportClient.AskAsync(pipe, request, token));
        var token = TestContext.Current.CancellationToken;

        var init = JsonNode.Parse((await mcp.HandleAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""", token))!)!;
        var initialized = await mcp.HandleAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", token);
        var tools = JsonNode.Parse((await mcp.HandleAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", token))!)!;
        var exported = JsonNode.Parse((await mcp.HandleAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"sfx_export","arguments":{"character":"Zombie King","variations":2}}}""", token))!)!;
        var wrong = JsonNode.Parse((await mcp.HandleAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"sfx_export","arguments":{"character":"nobody"}}}""", token))!)!;
        var unknown = JsonNode.Parse((await mcp.HandleAsync("""{"jsonrpc":"2.0","id":5,"method":"resources/list"}""", token))!)!;

        Assert.Equal("2025-03-26", init["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Null(initialized);
        Assert.Equal(["sfx_list", "sfx_export"], tools["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>()).ToArray());
        Assert.False(exported["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("Exported 2 files", exported["result"]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.True(wrong["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(-32601, unknown["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task WithNoManagerRunningTheToolSaysSo()
    {
        var response = await SfxExportClient.AskAsync("am-sfx-nobody-" + Guid.NewGuid().ToString("N"), new SfxPipeRequest("list"), TestContext.Current.CancellationToken);

        Assert.False(response.Ok);
        Assert.Contains("Agent Manager is not running", response.Text);
    }

    private SfxExporter Exporter()
    {
        return new SfxExporter(store, renderer);
    }

    private static SfxExportAsk Ask(string character = "", string folder = "", int? version = null, int variations = 1, string name = "", IReadOnlyList<int>? clips = null)
    {
        return new SfxExportAsk([], character, folder, version, variations, name, clips ?? []);
    }

    /// <summary>A one-second take with <paramref name="clips"/> clips, filed where asked.</summary>
    private string Take(int minute, string character, string folder, int clips)
    {
        var regions = Enumerable.Range(0, clips).Select(i => new SoundRegion(i * 0.3, i * 0.3 + 0.2)).ToList();
        var session = new TakeSession { At = new DateTimeOffset(2026, 11, 22, 20, minute, 0, TimeSpan.Zero), Regions = regions };
        var id = store.SaveTake(new float[RATE], RATE, session).Id;
        if (character.Length > 0)
        {
            store.MoveTake(id, character, folder);
        }

        return id;
    }

    private sealed class FakeRenderer : ISfxRenderer
    {
        public List<float[]> Loaded { get; } = [];

        public List<Dictionary<string, double>> Knobs { get; } = [];

        public Task LoadAsync(float[] samples, int rate)
        {
            Loaded.Add(samples);
            return Task.CompletedTask;
        }

        public Task<float[]> RenderAsync(SoundRegion region, Dictionary<string, double> knobs, SfxVariation variation)
        {
            Knobs.Add(knobs);
            return Task.FromResult(Enumerable.Repeat(0.1f, (int)((region.End - region.Start) * RATE)).ToArray());
        }
    }
}
