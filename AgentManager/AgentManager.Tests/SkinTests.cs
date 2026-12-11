using AgentManager.Core.Model;
using AgentManager.Core.State;

namespace AgentManager.Tests;

public sealed class SkinTests
{
    [Fact]
    public void AStateFileWithNoSkinOrAnUnknownOneShowsTheDefaultLook()
    {
        var dir = Path.Combine(Path.GetTempPath(), "am-skin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "state.json");
            File.WriteAllText(path, """{"Settings":{"HistoryHours":12}}""");
            Assert.Equal(Skins.DEFAULT, Skins.Of(ManagerStore.Load(path).Settings.Skin).Id);

            File.WriteAllText(path, """{"Settings":{"Skin":"a-skin-from-a-newer-build"}}""");
            Assert.Equal(Skins.DEFAULT, Skins.Of(ManagerStore.Load(path).Settings.Skin).Id);
            Assert.Equal(Skins.DEFAULT, Skins.Of(null).Id);
            Assert.Equal(Skins.MEDIEVAL_RETRO, Skins.DEFAULT);

            File.WriteAllText(path, """{"Settings":{"Skin":"default"}}""");
            Assert.Equal(Skins.STANDARD, Skins.Of(ManagerStore.Load(path).Settings.Skin).Id);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void APickedSkinSurvivesARestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "am-skin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "state.json");
            var store = ManagerStore.Load(path);
            store.Change(data => data.Settings.Skin = Skins.MEDIEVAL_RETRO);
            store.SaveIfDirty();

            Assert.Equal(Skins.MEDIEVAL_RETRO, Skins.Of(ManagerStore.Load(path).Settings.Skin).Id);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void EverySkinHasAUniqueIdAndTheDefaultComesFirst()
    {
        Assert.Equal(Skins.DEFAULT, Skins.ALL[0].Id);
        Assert.Equal(Skins.ALL.Count, Skins.ALL.Select(skin => skin.Id).Distinct().Count());
        Assert.All(Skins.ALL, skin => Assert.Matches("^[a-z][a-z-]*$", skin.Id));
        Assert.All(Skins.ALL, skin => Assert.Matches("^#[0-9A-F]{6}$", skin.Ground));
    }

    [Theory]
    [InlineData(Activity.Think, false, "PONDERING")]
    [InlineData(Activity.Code, false, "SCRIBING")]
    [InlineData(Activity.Test, false, "DIVINING")]
    [InlineData(Activity.Build, false, "SMELTING")]
    [InlineData(Activity.Tools, false, "FORGING")]
    [InlineData(Activity.Lane, false, "SMITHING")]
    [InlineData(Activity.Think, true, "SUMMONING")]
    public void TheSwordLineNamesWhatTheAgentIsDoing(Activity activity, bool isOnSubagents, string word)
    {
        Assert.Equal(word, Skins.ForgeWord(activity, isOnSubagents));
    }
}
