"""Which files a process holds open, read from the system handle table, and whether a save over one would be refused. Changes nothing."""
import ctypes
import os
import threading
from ctypes import wintypes

ntdll = ctypes.WinDLL('ntdll')
kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)
psapi = ctypes.WinDLL('psapi', use_last_error=True)
kernel32.OpenProcess.restype = wintypes.HANDLE
kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
kernel32.DuplicateHandle.argtypes = [wintypes.HANDLE, wintypes.HANDLE, wintypes.HANDLE, ctypes.POINTER(wintypes.HANDLE), wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
kernel32.GetCurrentProcess.restype = wintypes.HANDLE
kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
kernel32.GetFileType.argtypes = [wintypes.HANDLE]
kernel32.GetFinalPathNameByHandleW.argtypes = [wintypes.HANDLE, wintypes.LPWSTR, wintypes.DWORD, wintypes.DWORD]
kernel32.CreateFileW.restype = wintypes.HANDLE
kernel32.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]

SYSTEM_EXTENDED_HANDLE_INFORMATION = 64
STATUS_INFO_LENGTH_MISMATCH = 0xC0000004
PROCESS_DUP_HANDLE = 0x0040
PROCESS_QUERY_INFORMATION = 0x0400
PROCESS_VM_READ = 0x0010
DUPLICATE_SAME_ACCESS = 2
FILE_TYPE_DISK = 1
DELETE = 0x00010000
FILE_SHARE_ALL = 1 | 2 | 4
OPEN_EXISTING = 3
ERROR_SHARING_VIOLATION = 32
INVALID_HANDLE = wintypes.HANDLE(-1).value
PER_HANDLE_TIMEOUT = 0.25
# Read-write masks that named pipes carry, on which a query can block forever. A plain read handle (0x00120089) is what a package loader holds, so it stays in.
SKIP_ACCESS = (0x0012019F, 0x001A019F, 0x0016019F)


class Entry(ctypes.Structure):
    _fields_ = [('Object', ctypes.c_void_p), ('UniqueProcessId', ctypes.c_size_t), ('HandleValue', ctypes.c_size_t),
                ('GrantedAccess', wintypes.ULONG), ('CreatorBackTraceIndex', wintypes.USHORT), ('ObjectTypeIndex', wintypes.USHORT),
                ('HandleAttributes', wintypes.ULONG), ('Reserved', wintypes.ULONG)]


def _table():
    size = 1 << 24
    while True:
        buffer = ctypes.create_string_buffer(size)
        needed = wintypes.ULONG()
        status = ntdll.NtQuerySystemInformation(SYSTEM_EXTENDED_HANDLE_INFORMATION, buffer, size, ctypes.byref(needed))
        if status & 0xFFFFFFFF == STATUS_INFO_LENGTH_MISMATCH:
            size *= 2
            continue
        if status != 0:
            raise OSError('NtQuerySystemInformation %x' % (status & 0xFFFFFFFF))
        break
    count = ctypes.c_size_t.from_buffer(buffer, 0).value
    offset = 2 * ctypes.sizeof(ctypes.c_size_t)
    return (Entry * count).from_buffer(buffer, offset)


def _path(handle, out):
    if kernel32.GetFileType(handle) != FILE_TYPE_DISK:
        return
    buffer = ctypes.create_unicode_buffer(1024)
    length = kernel32.GetFinalPathNameByHandleW(handle, buffer, 1024, 0)
    if length:
        out.append(buffer.value[4:] if buffer.value.startswith('\\\\?\\') else buffer.value)


def open_files(pid):
    source = kernel32.OpenProcess(PROCESS_DUP_HANDLE, False, pid)
    if not source:
        raise OSError('cannot open pid %d: %d' % (pid, ctypes.get_last_error()))
    current = kernel32.GetCurrentProcess()
    files = []
    try:
        for entry in _table():
            if entry.UniqueProcessId != pid or entry.GrantedAccess in SKIP_ACCESS:
                continue
            copy = wintypes.HANDLE()
            if not kernel32.DuplicateHandle(source, wintypes.HANDLE(entry.HandleValue), current, ctypes.byref(copy), 0, False, DUPLICATE_SAME_ACCESS):
                continue
            out = []
            worker = threading.Thread(target=_path, args=(copy, out), daemon=True)
            worker.start()
            worker.join(PER_HANDLE_TIMEOUT)
            if worker.is_alive():
                continue
            kernel32.CloseHandle(copy)
            files.extend(out)
    finally:
        kernel32.CloseHandle(source)
    return files


def save_would_work(path):
    """A package save replaces the file. Opening it for DELETE asks the same question without doing it: refused while another handle does not share delete."""
    handle = kernel32.CreateFileW(path, DELETE, FILE_SHARE_ALL, None, OPEN_EXISTING, 0, None)
    if handle in (INVALID_HANDLE, None):
        return ctypes.get_last_error() != ERROR_SHARING_VIOLATION
    kernel32.CloseHandle(handle)
    return True


def loaded_modules(pid, root):
    psapi.EnumProcessModulesEx.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.HMODULE), wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), wintypes.DWORD]
    psapi.GetModuleFileNameExW.argtypes = [wintypes.HANDLE, wintypes.HMODULE, wintypes.LPWSTR, wintypes.DWORD]
    process = kernel32.OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, False, pid)
    if not process:
        return []
    try:
        modules = (wintypes.HMODULE * 8192)()
        needed = wintypes.DWORD()
        psapi.EnumProcessModulesEx(process, modules, ctypes.sizeof(modules), ctypes.byref(needed), 3)
        names = []
        for i in range(needed.value // ctypes.sizeof(wintypes.HMODULE)):
            buffer = ctypes.create_unicode_buffer(1024)
            if psapi.GetModuleFileNameExW(process, modules[i], buffer, 1024):
                if os.path.normcase(buffer.value).startswith(os.path.normcase(root)):
                    names.append(buffer.value)
        return names
    finally:
        kernel32.CloseHandle(process)
