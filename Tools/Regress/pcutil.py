"""Process helpers for the Surgeo PC scripts, without PowerShell or WMI (both can hang on this PC when Defender is
degraded). Windows only: Toolhelp32 for the process list, NtQueryInformationProcess (class 60) for command lines.

Used by regress_run.py and the Surgeo MCP server (Tools/Harness).
"""
import ctypes, ctypes.wintypes as w, glob, os, time

_k = ctypes.windll.kernel32
_nt = ctypes.windll.ntdll
_k.CreateToolhelp32Snapshot.restype = w.HANDLE
_k.OpenProcess.restype = w.HANDLE

TEST = r"C:\Users\jeffr\SurgeoTest"   # where the pc_busy_*.txt locks live (shared by every Surgeo thread)
UNITY = r"C:\Program Files\Unity\Hub\Editor\6000.0.80f1\Editor\Unity.exe"


class _PE(ctypes.Structure):
    _fields_ = [("dwSize", w.DWORD), ("cntUsage", w.DWORD), ("th32ProcessID", w.DWORD),
                ("th32DefaultHeapID", ctypes.c_void_p), ("th32ModuleID", w.DWORD), ("cntThreads", w.DWORD),
                ("th32ParentProcessID", w.DWORD), ("pcPriClassBase", ctypes.c_long), ("dwFlags", w.DWORD),
                ("szExeFile", ctypes.c_wchar * 260)]


def processes():
    """[(pid, parent pid, exe name)] of every process."""
    h = _k.CreateToolhelp32Snapshot(2, 0)
    pe = _PE(); pe.dwSize = ctypes.sizeof(_PE)
    out = []
    ok = _k.Process32FirstW(h, ctypes.byref(pe))
    while ok:
        out.append((pe.th32ProcessID, pe.th32ParentProcessID, pe.szExeFile))
        ok = _k.Process32NextW(h, ctypes.byref(pe))
    _k.CloseHandle(h)
    return out


def image(pid):
    """Full path of a process's exe, or None."""
    h = _k.OpenProcess(0x1000, False, pid)
    if not h:
        return None
    buf = ctypes.create_unicode_buffer(1024); n = w.DWORD(1024)
    r = _k.QueryFullProcessImageNameW(h, 0, buf, ctypes.byref(n))
    _k.CloseHandle(h)
    return buf.value if r else None


class _US(ctypes.Structure):
    _fields_ = [("Length", w.USHORT), ("MaximumLength", w.USHORT), ("Buffer", ctypes.c_void_p)]


def cmdline(pid):
    """A process's command line (Windows 8.1 and later), or None."""
    h = _k.OpenProcess(0x1000, False, pid)
    if not h:
        return None
    try:
        size = 65536
        buf = ctypes.create_string_buffer(size); ret = w.ULONG(0)
        st = _nt.NtQueryInformationProcess(h, 60, buf, size, ctypes.byref(ret))
        if st != 0:
            return None
        us = _US.from_buffer(buf)
        if not us.Buffer or not us.Length:
            return ""
        return ctypes.wstring_at(us.Buffer, us.Length // 2)
    finally:
        _k.CloseHandle(h)


def named(name):
    """Pids of processes whose exe name is NAME (case-insensitive)."""
    n = name.lower()
    return [p for p, _, e in processes() if e.lower() == n]


def kill(pid):
    """Stop one process by exact pid."""
    h = _k.OpenProcess(0x0001, False, pid)
    if not h:
        return False
    r = _k.TerminateProcess(h, 1)
    _k.CloseHandle(h)
    return bool(r)


def busy(own=None):
    """Why the PC's GPU is taken, or "" if free: another pc_busy_*.txt, a Surgeo player, or a batch Unity."""
    for f in glob.glob(os.path.join(TEST, "pc_busy_*.txt")):
        if own and os.path.basename(f).lower() == own.lower():
            continue
        return "lock " + os.path.basename(f)
    if named("Surgeo.exe"):
        return "Surgeo.exe running"
    for p in named("Unity.exe"):
        c = cmdline(p) or ""
        if "-batchmode" in c:
            return "batch Unity %d" % p
    return ""


def wait_free(own=None, log=None):
    """Wait until busy() is clear twice, 5 s apart (as regress.ps1 did)."""
    while True:
        why = busy(own)
        if not why:
            time.sleep(5)
            if not busy(own):
                return
            continue
        if log:
            log("waiting: " + why)
        time.sleep(30)
