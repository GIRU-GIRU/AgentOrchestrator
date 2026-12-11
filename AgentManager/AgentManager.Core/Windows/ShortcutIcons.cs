using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using AgentManager.Core.Diagnostics;

namespace AgentManager.Core.Windows;

/// <summary>
/// Points the user's shortcuts to this app (the desktop one and the taskbar pin, which Windows draws from its own
/// shortcut) at the skin's icon. Only the icon field changes; a shortcut to anything else is never opened for writing.
/// </summary>
public static class ShortcutIcons
{
    private const uint STGM_READ = 0x0;

    private const uint STGM_READWRITE = 0x2;

    private const int MAX_PATH_CHARS = 32768;

    private const int SHCNE_UPDATEITEM = 0x2000;

    /// <summary>By item id list: the taskbar redrew a pin only for this form, not for the same path as text.</summary>
    private const uint SHCNF_IDLIST = 0x0000;

    /// <summary>The folders the user's own shortcuts live in: the desktop and the taskbar's pins.</summary>
    public static IReadOnlyList<string> UserFolders()
    {
        return
        [
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
        ];
    }

    /// <summary>
    /// Sets the icon of every shortcut in <paramref name="folders"/> whose target is <paramref name="exePath"/> to
    /// <paramref name="iconPath"/>, or back to the exe's own icon when it is null, and tells the shell; returns the
    /// shortcuts it changed. A missing folder, such as no taskbar pin, is skipped.
    /// </summary>
    public static IReadOnlyList<string> Point(IEnumerable<string> folders, string exePath, string? iconPath)
    {
        var location = iconPath ?? exePath;
        var changed = new List<string>();
        foreach (var folder in folders.Where(Directory.Exists))
        {
            foreach (var shortcut in Directory.EnumerateFiles(folder, "*.lnk"))
            {
                try
                {
                    if (SetIcon(shortcut, exePath, location))
                    {
                        changed.Add(shortcut);
                        Notify(shortcut);
                    }
                }
                catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn("skin", $"could not set the icon of {shortcut}: {error.Message}");
                }
            }
        }

        return changed;
    }

    /// <summary>The shortcut's target and icon location, read without opening it for writing.</summary>
    public static (string Target, string IconPath, int IconIndex) Read(string shortcut)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(shortcut, (int)STGM_READ);
            var target = new char[MAX_PATH_CHARS];
            link.GetPath(target, target.Length, IntPtr.Zero, 0);
            var icon = new char[MAX_PATH_CHARS];
            link.GetIconLocation(icon, icon.Length, out var index);
            return (Text(target), Text(icon), index);
        }
        finally
        {
            Marshal.ReleaseComObject(link);
        }
    }

    private static bool SetIcon(string shortcut, string exePath, string location)
    {
        var (target, icon, index) = Read(shortcut);
        if (!SamePath(target, exePath) || (SamePath(icon, location) && index == 0))
        {
            return false;
        }

        var link = (IShellLinkW)new ShellLink();
        try
        {
            var file = (IPersistFile)link;
            file.Load(shortcut, (int)STGM_READWRITE);
            link.SetIconLocation(location, 0);
            file.Save(null, true);
            return true;
        }
        finally
        {
            Marshal.ReleaseComObject(link);
        }
    }

    private static void Notify(string shortcut)
    {
        var item = ILCreateFromPathW(shortcut);
        if (item == IntPtr.Zero)
        {
            return;
        }

        try
        {
            SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_IDLIST, item, IntPtr.Zero);
        }
        finally
        {
            ILFree(item);
        }
    }

    private static bool SamePath(string a, string b)
    {
        return a.Length > 0 && b.Length > 0 && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    }

    private static string Text(char[] buffer)
    {
        var end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPathW(string path);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr item);

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] file, int size, IntPtr findData, uint flags);

        void GetIDList(out IntPtr list);

        void SetIDList(IntPtr list);

        void GetDescription([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] name, int size);

        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);

        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] dir, int size);

        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);

        void GetArguments([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] args, int size);

        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);

        void GetHotkey(out short hotkey);

        void SetHotkey(short hotkey);

        void GetShowCmd(out int showCmd);

        void SetShowCmd(int showCmd);

        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] char[] iconPath, int size, out int index);

        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int index);

        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);

        void Resolve(IntPtr window, uint flags);

        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
