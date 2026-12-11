using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentManager.Orchestrator.Native;

/// <summary>subprocess.Popen and subprocess.run the way orch.py calls them: list2cmdline quoting, std handles, creation flags.</summary>
public static unsafe class Launcher
{
    /// <summary>Popen(args, cwd, stdin=DEVNULL, stdout=log or DEVNULL, stderr=STDOUT or DEVNULL, creationflags, close_fds=True).</summary>
    public static void StartDetached(IReadOnlyList<string> args, string cwd, uint creationFlags, string? outputPath)
    {
        var security = new Win32.SECURITY_ATTRIBUTES { nLength = (uint)sizeof(Win32.SECURITY_ATTRIBUTES), bInheritHandle = 1 };
        var devnull = Win32.CreateFileW("NUL", Win32.GENERIC_READ | Win32.GENERIC_WRITE, Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE, &security,
            Win32.OPEN_EXISTING, 0, 0);
        if (devnull == Win32.INVALID_HANDLE_VALUE)
        {
            throw new IOException(Win32.WinErrorText(Marshal.GetLastPInvokeError()));
        }
        var output = devnull;
        if (outputPath is not null)
        {
            output = Win32.CreateFileW(outputPath, Win32.GENERIC_WRITE, Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE, &security, Win32.CREATE_ALWAYS,
                Win32.FILE_ATTRIBUTE_NORMAL, 0);
            if (output == Win32.INVALID_HANDLE_VALUE)
            {
                var error = Marshal.GetLastPInvokeError();
                Win32.CloseHandle(devnull);
                throw new IOException(Win32.WinErrorText(error) + ": " + PyRepr(outputPath));
            }
        }
        nint attributes = 0;
        try
        {
            nuint size = 0;
            Win32.InitializeProcThreadAttributeList(0, 1, 0, &size);
            attributes = (nint)NativeMemory.Alloc(size);
            if (Win32.InitializeProcThreadAttributeList(attributes, 1, 0, &size) == 0)
            {
                throw new IOException(Win32.WinErrorText(Marshal.GetLastPInvokeError()));
            }
            var handles = output == devnull ? stackalloc nint[] { devnull } : stackalloc nint[] { devnull, output };
            fixed (nint* list = handles)
            {
                if (Win32.UpdateProcThreadAttribute(attributes, 0, Win32.PROC_THREAD_ATTRIBUTE_HANDLE_LIST, list, (nuint)(handles.Length * sizeof(nint)), 0, 0) == 0)
                {
                    throw new IOException(Win32.WinErrorText(Marshal.GetLastPInvokeError()));
                }
                var startup = new Win32.STARTUPINFOEXW();
                startup.StartupInfo.cb = (uint)sizeof(Win32.STARTUPINFOEXW);
                startup.StartupInfo.dwFlags = Win32.STARTF_USESTDHANDLES;
                startup.StartupInfo.hStdInput = devnull;
                startup.StartupInfo.hStdOutput = output;
                startup.StartupInfo.hStdError = output;
                startup.lpAttributeList = attributes;
                var commandLine = (List2CmdLine(args) + "\0").ToCharArray();
                Win32.PROCESS_INFORMATION info;
                fixed (char* command = commandLine)
                {
                    if (Win32.CreateProcessW(null, command, 0, 0, 1, creationFlags | Win32.EXTENDED_STARTUPINFO_PRESENT, 0, cwd, &startup, &info) == 0)
                    {
                        throw new IOException(Win32.WinErrorText(Marshal.GetLastPInvokeError()));
                    }
                }
                Win32.CloseHandle(info.hThread);
                Win32.CloseHandle(info.hProcess);
            }
        }
        finally
        {
            if (attributes != 0)
            {
                Win32.DeleteProcThreadAttributeList(attributes);
                NativeMemory.Free((void*)attributes);
            }
            if (output != devnull)
            {
                Win32.CloseHandle(output);
            }
            Win32.CloseHandle(devnull);
        }
    }

    private static string PyRepr(string text)
    {
        return Py.PyStr.Repr(text);
    }

    /// <summary>subprocess.list2cmdline: the MS C runtime quoting rules.</summary>
    public static string List2CmdLine(IEnumerable<string> args)
    {
        var result = new StringBuilder();
        foreach (var arg in args)
        {
            var backslashes = 0;
            if (result.Length > 0)
            {
                result.Append(' ');
            }
            var needQuote = arg.Contains(' ') || arg.Contains('\t') || arg.Length == 0;
            if (needQuote)
            {
                result.Append('"');
            }
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    result.Append('\\', backslashes * 2);
                    backslashes = 0;
                    result.Append("\\\"");
                }
                else
                {
                    result.Append('\\', backslashes);
                    backslashes = 0;
                    result.Append(c);
                }
            }
            result.Append('\\', backslashes);
            if (needQuote)
            {
                result.Append('\\', backslashes);
                result.Append('"');
            }
        }
        return result.ToString();
    }

    /// <summary>subprocess.run(['taskkill', '/PID', pid, '/T', '/F'], capture_output=True)</summary>
    public static void RunTaskkill(int pid)
    {
        var info = new ProcessStartInfo("taskkill")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "/PID", pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "/T", "/F" })
        {
            info.ArgumentList.Add(arg);
        }
        using var process = Process.Start(info) ?? throw new IOException("taskkill did not start");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WaitAll(stdout, stderr);
    }

    /// <summary>~/.local/bin/claude.exe, else shutil.which('claude'): the working directory, then PATH, each with PATHEXT.</summary>
    public static string? FindClaudeCli()
    {
        var home = Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrEmpty(home))
        {
            home = (Environment.GetEnvironmentVariable("HOMEDRIVE") ?? "") + (Environment.GetEnvironmentVariable("HOMEPATH") ?? "");
        }
        var local = Path.Combine(home, ".local", "bin", "claude.exe");
        if (File.Exists(local) || Directory.Exists(local))
        {
            return local;
        }
        var pathExt = Environment.GetEnvironmentVariable("PATHEXT");
        var extensions = (string.IsNullOrEmpty(pathExt) ? ".COM;.EXE;.BAT;.CMD;.VBS;.JS;.WS;.MSC" : pathExt).Split(';', StringSplitOptions.RemoveEmptyEntries);
        var dirs = new List<string>();
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NoDefaultCurrentDirectoryInExePath")))
        {
            dirs.Add(".");
        }
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            if (!seen.Add(dir))
            {
                continue;
            }
            foreach (var ext in extensions)
            {
                var candidate = Path.Combine(dir, "claude" + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }
}
