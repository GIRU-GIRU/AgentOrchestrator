using System.Runtime.InteropServices;

namespace AgentManager.Orchestrator.Native;

/// <summary>The kernel32 / ntdll / user32 calls orch.py makes through ctypes, source-generated so they stay AOT-safe.</summary>
public static unsafe partial class Win32
{
    public const uint TH32CS_SNAPPROCESS = 0x2;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const int ERROR_ALREADY_EXISTS = 183;
    public const uint STARTF_USESTDHANDLES = 0x100;
    public const uint EXTENDED_STARTUPINFO_PRESENT = 0x80000;
    public const nint PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x20002;
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 1;
    public const uint FILE_SHARE_WRITE = 2;
    public const uint OPEN_EXISTING = 3;
    public const uint CREATE_ALWAYS = 2;
    public const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    public const uint FILE_TYPE_CHAR = 2;
    public const int STD_OUTPUT_HANDLE = -11;
    public const int STD_ERROR_HANDLE = -12;
    public static readonly nint INVALID_HANDLE_VALUE = -1;

    private static readonly List<nint> HELD_MUTEXES = [];

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public nint lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct STARTUPINFOW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    public const uint LCMAP_LOWERCASE = 0x100;

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int LCMapStringEx(string localeName, uint mapFlags, string source, int sourceLength, char* destination, int destinationLength, nint versionInformation, nint reserved, nint sortHandle);

    /// <summary>
    /// Python 3.12+'s ntpath.normcase on Windows: LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_LOWERCASE). It leaves letters
    /// alone that ToLowerInvariant maps (U+1E9E, U+212A, U+2126, Cherokee, Georgian Mtavruli), and the daemon's mutex name and
    /// the files table are built from it, so a Python and a C# orchestrator must agree.
    /// </summary>
    public static string InvariantLowercase(string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        var size = LCMapStringEx("", LCMAP_LOWERCASE, text, text.Length, null, 0, 0, 0, 0);
        if (size <= 0)
        {
            throw new InvalidOperationException($"LCMapStringEx failed ({Marshal.GetLastPInvokeError()})");
        }

        var buffer = new char[size];
        fixed (char* destination = buffer)
        {
            var written = LCMapStringEx("", LCMAP_LOWERCASE, text, text.Length, destination, size, 0, 0, 0);
            return new string(buffer, 0, written);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int Process32FirstW(nint snapshot, PROCESSENTRY32W* entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int Process32NextW(nint snapshot, PROCESSENTRY32W* entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(uint access, int inherit, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int GetProcessTimes(nint process, long* creation, long* exit, long* kernel, long* user);

    [LibraryImport("ntdll.dll")]
    public static partial int NtQueryInformationProcess(nint process, int infoClass, void* buffer, uint length, uint* returnLength);

    [LibraryImport("user32.dll")]
    public static partial int GetLastInputInfo(LASTINPUTINFO* info);

    [LibraryImport("user32.dll")]
    public static partial int EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint context);

    [LibraryImport("user32.dll")]
    public static partial int IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    public static partial int IsHungAppWindow(nint window);

    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint window, uint* processId);

    [LibraryImport("kernel32.dll")]
    public static partial uint GetTickCount();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateMutexW(nint attributes, int initialOwner, string name);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint CreateFileW(string name, uint access, uint share, SECURITY_ATTRIBUTES* security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CreateProcessW(string? application, char* commandLine, nint processAttributes, nint threadAttributes, int inheritHandles,
        uint creationFlags, nint environment, string? currentDirectory, STARTUPINFOEXW* startupInfo, PROCESS_INFORMATION* processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int InitializeProcThreadAttributeList(nint list, int count, uint flags, nuint* size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int UpdateProcThreadAttribute(nint list, uint flags, nint attribute, void* value, nuint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    public static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll")]
    public static partial nint GetStdHandle(int which);

    [LibraryImport("kernel32.dll")]
    public static partial uint GetFileType(nint handle);

    [LibraryImport("kernel32.dll")]
    public static partial int GetConsoleMode(nint handle, uint* mode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial int WriteConsoleW(nint handle, char* buffer, uint count, uint* written, nint reserved);

    [LibraryImport("kernel32.dll")]
    public static partial uint GetACP();

    /// <summary>((GetTickCount() - dwTime) &amp; 0xFFFFFFFF) / 1000.0, or 0 when the call fails.</summary>
    public static double HumanIdleSeconds()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)sizeof(LASTINPUTINFO) };
        if (GetLastInputInfo(&info) == 0)
        {
            return 0;
        }
        return unchecked(GetTickCount() - info.dwTime) / 1000.0;
    }

    /// <summary>A moving log proves nothing: a frozen game thread's background threads keep logging.</summary>
    public static HashSet<int> HungWindowPids()
    {
        var found = new HashSet<int>();
        var handle = GCHandle.Alloc(found);
        try
        {
            EnumWindows(&LookAtWindow, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        return found;
    }

    [UnmanagedCallersOnly]
    private static int LookAtWindow(nint window, nint context)
    {
        if (IsWindowVisible(window) != 0 && IsHungAppWindow(window) != 0)
        {
            uint pid = 0;
            GetWindowThreadProcessId(window, &pid);
            ((HashSet<int>)GCHandle.FromIntPtr(context).Target!).Add((int)pid);
        }
        return 1;
    }

    /// <summary>False when the mutex already existed. The handle is kept for the life of the process, as orch.py's daemon keeps it.</summary>
    public static bool CreateNamedMutex(string name)
    {
        var handle = CreateMutexW(0, 0, name);
        var error = Marshal.GetLastPInvokeError();
        if (handle != 0)
        {
            lock (HELD_MUTEXES)
            {
                HELD_MUTEXES.Add(handle);
            }
        }
        return error != ERROR_ALREADY_EXISTS;
    }

    /// <summary>What Python's OSError prints for a Windows error: "[WinError n] message", trailing dots and blanks removed.</summary>
    public static string WinErrorText(int code)
    {
        var message = new System.ComponentModel.Win32Exception(code).Message.TrimEnd();
        while (message.Length > 0 && (message[^1] == '.' || message[^1] <= ' '))
        {
            message = message[..^1];
        }
        return "[WinError " + code + "] " + message;
    }

    public static bool IsConsole(nint handle)
    {
        if (handle == 0 || handle == INVALID_HANDLE_VALUE || GetFileType(handle) != FILE_TYPE_CHAR)
        {
            return false;
        }
        uint mode;
        return GetConsoleMode(handle, &mode) != 0;
    }

    public static void WriteConsole(nint handle, string text)
    {
        fixed (char* p = text)
        {
            var offset = 0;
            while (offset < text.Length)
            {
                uint written;
                var chunk = (uint)Math.Min(text.Length - offset, 8192);
                if (WriteConsoleW(handle, p + offset, chunk, &written, 0) == 0 || written == 0)
                {
                    return;
                }
                offset += (int)written;
            }
        }
    }
}
