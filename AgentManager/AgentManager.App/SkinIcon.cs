using System.Windows;
using System.Windows.Media.Imaging;
using AgentManager.Core.Diagnostics;
using AgentManager.Core.State;
using AgentManager.Core.Windows;

namespace AgentManager.App;

/// <summary>The window's icon and the user's Agent Manager shortcuts follow the skin, at startup and on a pick.</summary>
internal static class SkinIcon
{
    private static readonly Uri APP_ICON = new("pack://application:,,,/AgentManager.ico");

    /// <summary>Only the user's own copy repoints their shortcuts: a probe or scratch run never writes outside its data folder.</summary>
    public static bool MayPointShortcuts { get; set; }

    public static void Apply(Skin skin)
    {
        var iconPath = Skins.IconPath(skin, AppContext.BaseDirectory);
        if (iconPath is not null && !File.Exists(iconPath))
        {
            AppLog.Warn("skin", $"no icon at {iconPath}; keeping the app's own");
            iconPath = null;
        }

        Application.Current.Dispatcher.Invoke(() =>
        {
            if (Application.Current.MainWindow is { } window)
            {
                window.Icon = BitmapFrame.Create(iconPath is null ? APP_ICON : new Uri(iconPath));
            }
        });

        if (!MayPointShortcuts || Environment.ProcessPath is not { } exePath)
        {
            return;
        }

        Task.Run(() =>
        {
            var changed = ShortcutIcons.Point(ShortcutIcons.UserFolders(), exePath, iconPath);
            if (changed.Count > 0)
            {
                AppLog.Info("skin", $"shortcut icons now {iconPath ?? exePath}: {string.Join(", ", changed)}");
            }
        });
    }
}
