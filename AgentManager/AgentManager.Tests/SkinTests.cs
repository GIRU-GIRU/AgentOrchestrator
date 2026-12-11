using AgentManager.Core.Model;
using AgentManager.Core.State;
using AgentManager.Core.Windows;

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

    [Fact]
    public void MedievalRetroShowsTheCrestIconAndStandardTheAppsOwn()
    {
        var app = Path.Combine("C:", "Apps", "AgentManager");
        Assert.Equal(Path.Combine(app, Skins.ICON_FOLDER, "AgentManager-MedievalRetro.ico"), Skins.IconPath(Skins.Of(Skins.MEDIEVAL_RETRO), app));
        Assert.Null(Skins.IconPath(Skins.Of(Skins.STANDARD), app));
    }

    [Fact]
    public void EverySkinIconIsBuiltIntoTheApp()
    {
        var icons = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AgentManager.App", Skins.ICON_FOLDER);
        Assert.All(Skins.ALL.Where(skin => skin.IconFile is not null), skin => Assert.True(File.Exists(Path.Combine(icons, skin.IconFile!)), skin.IconFile));
    }

    [Fact]
    public void APickedSkinRepointsOnlyTheAppsShortcutsAndOnlyTheirIcon()
    {
        var dir = Path.Combine(Path.GetTempPath(), "am-skin-icon-" + Guid.NewGuid().ToString("N"));
        var pins = Path.Combine(dir, "pins");
        Directory.CreateDirectory(pins);
        try
        {
            var exe = Path.Combine(dir, "AgentManager.exe");
            var other = Path.Combine(dir, "Other.exe");
            var icon = Path.Combine(dir, "crest.ico");
            File.WriteAllBytes(exe, []);
            File.WriteAllBytes(other, []);
            File.WriteAllBytes(icon, []);
            var ours = MakeShortcut(Path.Combine(dir, "Agent Manager.lnk"), exe, dir, "--flag");
            var theirs = MakeShortcut(Path.Combine(dir, "Other.lnk"), other, dir, "");
            var oursBytes = File.ReadAllBytes(ours);
            var theirsBytes = File.ReadAllBytes(theirs);
            var missing = Path.Combine(dir, "no-taskbar-pins");

            var changed = ShortcutIcons.Point([dir, missing], exe, icon);

            Assert.Equal([ours], changed);
            Assert.Equal((exe, icon, 0), ShortcutIcons.Read(ours));
            Assert.Equal(theirsBytes, File.ReadAllBytes(theirs));
            Assert.NotEqual(oursBytes, File.ReadAllBytes(ours));
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            var link = shell.CreateShortcut(ours);
            Assert.Equal("--flag", (string)link.Arguments);
            Assert.Equal(dir, (string)link.WorkingDirectory);

            Assert.Empty(ShortcutIcons.Point([dir], exe, icon));

            Assert.Equal([ours], ShortcutIcons.Point([dir], exe, null));
            Assert.Equal((exe, exe, 0), ShortcutIcons.Read(ours));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static string MakeShortcut(string path, string target, string workingDirectory, string arguments)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        var link = shell.CreateShortcut(path);
        link.TargetPath = target;
        link.WorkingDirectory = workingDirectory;
        link.Arguments = arguments;
        link.IconLocation = target + ",0";
        link.Save();
        return path;
    }
}
