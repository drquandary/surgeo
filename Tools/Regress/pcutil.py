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


RAM_MIN_GB = 16.0   # RAM preflight default (RECOVERY_PLAN.md 0.1): runs were killed for low memory at 6.3 GB free
RAM_EXIT = 4        # regress_run.py's exit code when the preflight refuses (regress.py uses 0, 1 and 2)
_GB = 1024.0 ** 3


class _MS(ctypes.Structure):
    _fields_ = [("dwLength", w.DWORD), ("dwMemoryLoad", w.DWORD), ("ullTotalPhys", ctypes.c_ulonglong),
                ("ullAvailPhys", ctypes.c_ulonglong), ("ullTotalPageFile", ctypes.c_ulonglong),
                ("ullAvailPageFile", ctypes.c_ulonglong), ("ullTotalVirtual", ctypes.c_ulonglong),
                ("ullAvailVirtual", ctypes.c_ulonglong), ("ullAvailExtendedVirtual", ctypes.c_ulonglong)]


class _PMC(ctypes.Structure):
    _fields_ = [("cb", w.DWORD), ("PageFaultCount", w.DWORD)] + [(n, ctypes.c_size_t) for n in (
        "PeakWorkingSetSize", "WorkingSetSize", "QuotaPeakPagedPoolUsage", "QuotaPagedPoolUsage",
        "QuotaPeakNonPagedPoolUsage", "QuotaNonPagedPoolUsage", "PagefileUsage", "PeakPagefileUsage")]


_k.K32GetProcessMemoryInfo.argtypes = [w.HANDLE, ctypes.POINTER(_PMC), w.DWORD]


def memory():
    """(free physical, total physical, commit charge, commit limit) in GB, from GlobalMemoryStatusEx."""
    m = _MS(); m.dwLength = ctypes.sizeof(_MS)
    if not _k.GlobalMemoryStatusEx(ctypes.byref(m)):
        raise OSError("GlobalMemoryStatusEx failed")
    return (m.ullAvailPhys / _GB, m.ullTotalPhys / _GB, (m.ullTotalPageFile - m.ullAvailPageFile) / _GB,
            m.ullTotalPageFile / _GB)


def process_memory(pid):
    """(working set, private commit) of a process in bytes, or None when it cannot be opened."""
    h = _k.OpenProcess(0x1000, False, pid)        # query limited information: enough for the counters since Windows 8.1
    if not h:
        return None
    try:
        c = _PMC(); c.cb = ctypes.sizeof(_PMC)
        if not _k.K32GetProcessMemoryInfo(h, ctypes.byref(c), c.cb):
            return None
        return c.WorkingSetSize, c.PagefileUsage
    finally:
        _k.CloseHandle(h)


def ram_check(min_gb=RAM_MIN_GB, log=print):
    """RAM preflight before a run: "" when at least min_gb GB of physical memory is free (or min_gb <= 0: off), else
    why not. Under the limit it logs the free and committed amounts, the ten largest processes by working set and the
    five largest exe names summed. It only reads; it never stops a process."""
    if min_gb is None or min_gb <= 0:
        log("RAM preflight off (--ram-min 0)")
        return ""
    free, total, commit, limit = memory()
    line = "RAM: %.1f GB free of %.1f GB, %.1f GB committed of %.1f GB (limit %g GB free)" % (free, total, commit, limit, min_gb)
    if free >= min_gb:
        log(line + ": ok")
        return ""
    log(line + ": REFUSED, nothing launched, nothing stopped")
    rows, by_name = [], {}
    for pid, _, exe in processes():
        mm = process_memory(pid)
        if mm is None:
            continue
        rows.append((mm[0], mm[1], pid, exe))
        n = by_name.setdefault(exe.lower(), [0, 0, 0])
        n[0] += 1; n[1] += mm[0]; n[2] += mm[1]
    rows.sort(reverse=True)
    log("  the ten largest processes by working set (pid, working set, private commit):")
    for ws, pf, pid, exe in rows[:10]:
        log("    %6d  %6.2f GB  %6.2f GB  %s" % (pid, ws / _GB, pf / _GB, exe))
    top = sorted(by_name.items(), key=lambda kv: -kv[1][1])[:5]
    log("  by exe name, summed: " + "; ".join("%s x%d %.1f GB (commit %.1f GB)" % (k, v[0], v[1] / _GB, v[2] / _GB) for k, v in top))
    return "%.1f GB free, under the %g GB limit" % (free, min_gb)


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
