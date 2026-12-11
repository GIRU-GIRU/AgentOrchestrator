using AgentManager.Orchestrator.Core;

namespace AgentManager.Orchestrator.Native;

/// <summary>orch.py's _win_list / _win_start / _win_cmd: the Toolhelp process list, creation ticks and command lines.</summary>
public static unsafe class ProcessTable
{
    private const long FILETIME_TO_DOTNET_TICKS = 504911232000000000;
    private const int PROCESS_COMMAND_LINE_INFORMATION = 60;
    private const int COMMAND_LINE_BUFFER = 8192;

    public static List<Proc> List()
    {
        var snap = Win32.CreateToolhelp32Snapshot(Win32.TH32CS_SNAPPROCESS, 0);
        var found = new List<Proc>();
        var entry = new Win32.PROCESSENTRY32W { dwSize = (uint)sizeof(Win32.PROCESSENTRY32W) };
        try
        {
            var ok = Win32.Process32FirstW(snap, &entry);
            while (ok != 0)
            {
                found.Add(new Proc((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, new string(entry.szExeFile)));
                ok = Win32.Process32NextW(snap, &entry);
            }
        }
        finally
        {
            Win32.CloseHandle(snap);
        }
        return found;
    }

    /// <summary>.NET ticks of the creation time truncated to microseconds, the precision the old PowerShell owner ids carry.</summary>
    public static long StartTicks(int pid)
    {
        var handle = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, 0, (uint)pid);
        if (handle == 0)
        {
            return 0;
        }
        try
        {
            long creation;
            long exit;
            long kernel;
            long user;
            if (Win32.GetProcessTimes(handle, &creation, &exit, &kernel, &user) == 0)
            {
                return 0;
            }
            var ticks = creation + FILETIME_TO_DOTNET_TICKS;
            return ticks - ticks % 10;
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    public static string CommandLine(int pid)
    {
        var handle = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, 0, (uint)pid);
        if (handle == 0)
        {
            return "";
        }
        void* buffer = null;
        try
        {
            uint size = 0;
            buffer = System.Runtime.InteropServices.NativeMemory.AllocZeroed(COMMAND_LINE_BUFFER);
            var status = Win32.NtQueryInformationProcess(handle, PROCESS_COMMAND_LINE_INFORMATION, buffer, COMMAND_LINE_BUFFER, &size);
            if (status != 0 && size > COMMAND_LINE_BUFFER)
            {
                System.Runtime.InteropServices.NativeMemory.Free(buffer);
                buffer = System.Runtime.InteropServices.NativeMemory.AllocZeroed(size);
                status = Win32.NtQueryInformationProcess(handle, PROCESS_COMMAND_LINE_INFORMATION, buffer, size, &size);
            }
            if (status != 0)
            {
                return "";
            }
            var length = *(ushort*)buffer;
            var pointer = *(nint*)((byte*)buffer + 8);
            if (pointer == 0 || length == 0)
            {
                return "";
            }
            return new string((char*)pointer, 0, length / 2);
        }
        catch (Exception)
        {
            return "";
        }
        finally
        {
            if (buffer is not null)
            {
                System.Runtime.InteropServices.NativeMemory.Free(buffer);
            }
            Win32.CloseHandle(handle);
        }
    }
}
