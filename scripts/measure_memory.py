"""Read-only Windows working-set profiler. Run with 64-bit Python.

Example: py -3 scripts/measure_memory.py 1234 --scenario tray-idle --seconds 10 --output report.json
All category totals count distinct resident virtual pages reported by QueryWorkingSet exactly once.
"""
import argparse
import collections
import ctypes as C
from ctypes import wintypes as W
import datetime
import hashlib
import json
import mmap
import os
import platform
from pathlib import Path
import time

kernel = C.WinDLL("kernel32", use_last_error=True)
user = C.WinDLL("user32", use_last_error=True)
size = C.c_size_t
P = C.POINTER
PAGE = mmap.PAGESIZE
IMAGE, MAPPED, PRIVATE = 0x1000000, 0x40000, 0x20000
EXECUTE = 0xf0


class Region(C.Structure):
    _fields_ = [("base", C.c_void_p), ("allocation", C.c_void_p), ("allocation_protection", W.DWORD),
                ("partition_id", W.WORD), ("length", size), ("state", W.DWORD),
                ("protection", W.DWORD), ("kind", W.DWORD)]


class Counters(C.Structure):
    _fields_ = [("cb", W.DWORD), ("page_faults", W.DWORD), ("peak_ws", size), ("ws", size),
                ("peak_paged", size), ("paged", size), ("peak_nonpaged", size), ("nonpaged", size),
                ("pagefile", size), ("peak_pagefile", size), ("private_commit", size),
                ("private_ws", size), ("shared_commit", C.c_uint64)]


def bind(dll, name, result, *args):
    func = getattr(dll, name)
    func.restype, func.argtypes = result, args
    return func


open_process = bind(kernel, "OpenProcess", W.HANDLE, W.DWORD, W.BOOL, W.DWORD)
close = bind(kernel, "CloseHandle", W.BOOL, W.HANDLE)
query_counters = bind(kernel, "K32GetProcessMemoryInfo", W.BOOL, W.HANDLE, P(Counters), W.DWORD)
query_ws = bind(kernel, "K32QueryWorkingSet", W.BOOL, W.HANDLE, C.c_void_p, W.DWORD)
query_region = bind(kernel, "VirtualQueryEx", size, W.HANDLE, C.c_void_p, P(Region), size)
mapped_file = bind(kernel, "K32GetMappedFileNameW", W.DWORD, W.HANDLE, C.c_void_p, W.LPWSTR, W.DWORD)
image_path = bind(kernel, "QueryFullProcessImageNameW", W.BOOL, W.HANDLE, W.DWORD, W.LPWSTR, P(W.DWORD))
process_times = bind(kernel, "GetProcessTimes", W.BOOL, W.HANDLE, P(C.c_uint64), P(C.c_uint64),
                     P(C.c_uint64), P(C.c_uint64))
enum_callback = C.WINFUNCTYPE(W.BOOL, W.HWND, W.LPARAM)
enum_windows = bind(user, "EnumWindows", W.BOOL, enum_callback, W.LPARAM)
owner_pid = bind(user, "GetWindowThreadProcessId", W.DWORD, W.HWND, P(W.DWORD))
visible = bind(user, "IsWindowVisible", W.BOOL, W.HWND)
class_name = bind(user, "GetClassNameW", C.c_int, W.HWND, W.LPWSTR, C.c_int)
window_title = bind(user, "GetWindowTextW", C.c_int, W.HWND, W.LPWSTR, C.c_int)

GRAPHICS = set(("dcomp dcompi dwmcorei wuceffectsi d2d1 d3d11 d3d12 dxgi dxcore dxva2 "
                "dwrite dwritecore d3dcompiler_47 d3d10warp d3d12core dwmapi gdiplus "
                "gdi32 gdi32full windowscodecs windows.internal.graphics.display.displaycolormanagement").split())
UI_PREFIXES = ("microsoft.ui.", "microsoft.windowsappsdk", "microsoft.interactiveexperiences",
               "microsoft.windowsappruntime", "microsoft.windows.applicationmodel",
               "microsoft.internal.frameworkudk", "microsoft.directmanipulation", "microsoft.inputstate",
               "microsoft.internal.warppal", "microsoft.winui", "microsoft.windowing", "winui",
               "windows.ui", "microsoft.textinput", "microsoft.graphics", "microsoft.windows.appnotifications")
CLR = {"coreclr", "clrjit", "clrgc", "hostfxr", "hostpolicy", "mscordaccore",
       "mscorrc", "mscorlib", "mscoree", "mscoreei", "netstandard", "clrcompression", "clretwrc"}


def classify(kind, filename, protection, app_folder):
    if kind == PRIVATE:
        return "private_executable" if protection & EXECUTE else "private_unattributed"
    if not filename:
        if kind == MAPPED:
            return "anonymous_section_executable" if protection & EXECUTE else "anonymous_section"
        return "unknown"
    path = Path(filename)
    name = path.stem.casefold()
    full = str(path).casefold()
    # Apply the module taxonomy only to executable images/assemblies. Fonts and PRI data stay separate.
    if path.suffix.casefold() not in {".dll", ".exe", ".sys", ".winmd"}:
        return "mapped_resource_or_data"
    if name in GRAPHICS:
        return "graphics_and_composition"
    if name.startswith(UI_PREFIXES) or name in {"mrmcorer", "coremessagingxp", "coremessaging"}:
        return "winui_xaml_and_appsdk"
    if name in CLR or name.startswith("system."):
        return "clr_jit_and_bcl"
    if "\\driverstore\\" in full or name.startswith(("nvwgf", "nvldum", "atidxx", "igd10", "igd12")):
        return "graphics_driver"
    if "\\windows\\" in full:
        return "windows_other_modules"
    if str(path.parent).casefold().endswith(app_folder) or name.startswith("lumapaper"):
        return "application_and_dependencies"
    return "other_modules"


def counters(handle):
    c = Counters()
    c.cb = C.sizeof(c)
    if not query_counters(handle, C.byref(c), c.cb):
        # Older Windows versions only implement PROCESS_MEMORY_COUNTERS_EX.
        c.cb = Counters.private_ws.offset
        if not query_counters(handle, C.byref(c), c.cb):
            raise C.WinError(C.get_last_error())
    return {"working_set": c.ws, "private_commit": c.private_commit,
            "private_working_set": c.private_ws if c.cb == C.sizeof(c) else None}


def cpu_seconds(handle):
    values = [C.c_uint64() for _ in range(4)]
    if not process_times(handle, *(C.byref(v) for v in values)):
        raise C.WinError(C.get_last_error())
    return (values[2].value + values[3].value) / 10_000_000


def visible_windows(pid):
    result = []

    @enum_callback
    def inspect(hwnd, _):
        owner = W.DWORD()
        owner_pid(hwnd, C.byref(owner))
        if owner.value == pid and visible(hwnd):
            name, title = C.create_unicode_buffer(256), C.create_unicode_buffer(512)
            class_name(hwnd, name, len(name))
            window_title(hwnd, title, len(title))
            result.append({"class": name.value, "title": title.value})
        return True

    if not enum_windows(inspect, 0):
        raise C.WinError(C.get_last_error())
    return result


def resident_pages(handle, expected_bytes):
    capacity = max(4096, expected_bytes // PAGE + 4096)
    while capacity * C.sizeof(size) < 2**32:
        words = (size * (capacity + 1))()
        if query_ws(handle, words, C.sizeof(words)):
            count = words[0]
            if count > capacity:
                raise RuntimeError("Invalid working-set response")
            return sorted(words[1:count + 1], key=lambda n: n >> 12)
        error = C.get_last_error()
        if error != 24:  # ERROR_BAD_LENGTH on a short PSAPI_WORKING_SET_INFORMATION buffer
            raise C.WinError(error)
        capacity = max(capacity * 2, words[0] + 4096)
    raise OverflowError("Working set too large for the QueryWorkingSet buffer size")


def snapshot(handle, pid, executable):
    start = time.monotonic()
    sampled = datetime.datetime.now().astimezone().isoformat()
    before = counters(handle)
    words = resident_pages(handle, before["working_set"])
    app_folder = str(executable.parent).casefold().removeprefix(executable.drive.casefold())
    regions = Region()
    end = -1
    allocations, groups, files = {}, collections.defaultdict(lambda: [0, 0, 0]), collections.Counter()
    last_page = None
    for entry in words:
        page = entry >> 12
        if page == last_page:
            raise RuntimeError("Duplicate virtual page in working-set snapshot")
        last_page = page
        addr = page * PAGE
        if addr >= end:
            region_ok = query_region(handle, addr, C.byref(regions), C.sizeof(regions))
            if not region_ok or regions.state != 0x1000:
                group, filename, end = "unknown", "", addr + PAGE
            else:
                end = regions.base + regions.length
                allocation = regions.allocation
                if allocation not in allocations:
                    filename = ""
                    if regions.kind in {IMAGE, MAPPED}:
                        path = C.create_unicode_buffer(32768)
                        if mapped_file(handle, addr, path, len(path)):
                            filename = path.value
                    allocations[allocation] = filename
                filename = allocations[allocation]
                group = classify(regions.kind, filename, regions.protection, app_folder)
        result = groups[group]
        result[0] += PAGE
        result[1 if not (entry & 0x100) else 2] += PAGE
        if filename:
            files[(group, filename)] += PAGE
    return {"timestamp": sampled, "capture_seconds": round(time.monotonic() - start, 3),
            "counter_before": before, "counter_after": counters(handle),
            "resident_page_count": len(words), "resident_bytes": len(words) * PAGE,
            "visible_top_level_windows": visible_windows(pid),
            "categories": {k: dict(zip(("resident", "nonshareable", "shareable"), v))
                           for k, v in sorted(groups.items(), key=lambda item: -item[1][0])},
            "resident_files": [{"category": g, "file": f, "resident": b} for (g, f), b in files.most_common()]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pid", type=int)
    parser.add_argument("--scenario", required=True)
    parser.add_argument("--seconds", type=float, default=0)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    if C.sizeof(size) != 8 or PAGE != 4096 or args.seconds < 0:
        parser.error("Use 64-bit Windows/Python with 4 KiB pages and a nonnegative interval.")
    handle = open_process(0x0400 | 0x0010, False, args.pid)  # PROCESS_QUERY_INFORMATION | PROCESS_VM_READ
    if not handle:
        raise C.WinError(C.get_last_error())
    try:
        buf = C.create_unicode_buffer(32768)
        length = W.DWORD(len(buf))
        if not image_path(handle, 0, buf, C.byref(length)):
            raise C.WinError(C.get_last_error())
        exe = Path(buf.value)
        processor_count = os.cpu_count() or 1
        report = {"windows_version": platform.version(), "pid": args.pid, "executable": str(exe), "executable_sha256": hashlib.sha256(exe.read_bytes()).hexdigest(),
                  "scenario": args.scenario, "page_size": PAGE, "units": "bytes", "logical_processors": processor_count}
        first = snapshot(handle, args.pid, exe)
        report["snapshots"] = [first]
        if args.seconds:
            t0, cpu0 = time.monotonic(), cpu_seconds(handle)
            time.sleep(args.seconds)
            cpu_delta, elapsed = cpu_seconds(handle) - cpu0, time.monotonic() - t0
            report["cpu"] = {"elapsed_seconds": elapsed, "process_cpu_seconds": cpu_delta,
                             "percent_one_core": 100 * cpu_delta / elapsed,
                             "percent_machine": 100 * cpu_delta / (elapsed * processor_count)}
            report["snapshots"].append(snapshot(handle, args.pid, exe))
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps([s["counter_after"] for s in report["snapshots"]]))
    finally:
        close(handle)


if __name__ == "__main__":
    main()
