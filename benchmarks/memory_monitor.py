"""Windows process RAM and per-process GPU counters, sampled without UI input."""
import ctypes
from ctypes import wintypes
import os
import threading
import time


class ProcessMemory(ctypes.Structure):
    _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD)] + [
        (name, ctypes.c_size_t) for name in (
            "PeakWorkingSetSize", "WorkingSetSize", "QuotaPeakPagedPoolUsage", "QuotaPagedPoolUsage",
            "QuotaPeakNonPagedPoolUsage", "QuotaNonPagedPoolUsage", "PagefileUsage",
            "PeakPagefileUsage", "PrivateUsage"
        )
    ]


class MemoryStatus(ctypes.Structure):
    _fields_ = [("length", wintypes.DWORD), ("load", wintypes.DWORD)] + [
        (name, ctypes.c_ulonglong) for name in (
            "total_physical", "available_physical", "total_pagefile", "available_pagefile",
            "total_virtual", "available_virtual", "available_extended"
        )
    ]

ctypes.windll.kernel32.GetCurrentProcess.restype = wintypes.HANDLE
ctypes.windll.psapi.GetProcessMemoryInfo.argtypes = [
    wintypes.HANDLE, ctypes.POINTER(ProcessMemory), wintypes.DWORD
]
ctypes.windll.kernel32.GlobalMemoryStatusEx.argtypes = [ctypes.POINTER(MemoryStatus)]


class CounterUnion(ctypes.Union):
    _fields_ = [("longValue", wintypes.LONG), ("doubleValue", ctypes.c_double),
                ("largeValue", ctypes.c_longlong), ("stringValue", wintypes.LPWSTR)]


class CounterValue(ctypes.Structure):
    _fields_ = [("status", wintypes.DWORD), ("value", CounterUnion)]


class CounterItem(ctypes.Structure):
    _fields_ = [("name", wintypes.LPWSTR), ("formatted", CounterValue)]


class GpuCounters:
    def __init__(self):
        self.api = ctypes.WinDLL("pdh")
        self.query = wintypes.HANDLE()
        self.handles = {}
        self.error = None
        if self.api.PdhOpenQueryW(None, 0, ctypes.byref(self.query)):
            self.error = "Windows PDH GPU counters could not be opened."
            return
        for label, path in (
            ("gpu_dedicated_bytes", r"\GPU Process Memory(*)\Dedicated Usage"),
            ("gpu_shared_bytes", r"\GPU Process Memory(*)\Shared Usage"),
        ):
            handle = wintypes.HANDLE()
            status = self.api.PdhAddEnglishCounterW(self.query, path, 0, ctypes.byref(handle))
            if status == 0:
                self.handles[label] = handle
            else:
                self.error = f"GPU counter unavailable (PDH 0x{status & 0xffffffff:08x})."

    def read(self):
        result = dict.fromkeys(("gpu_dedicated_bytes", "gpu_shared_bytes"))
        if not self.handles:
            return result
        if self.api.PdhCollectQueryData(self.query):
            return result
        for label, handle in self.handles.items():
            size, count = wintypes.DWORD(), wintypes.DWORD()
            status = self.api.PdhGetFormattedCounterArrayW(
                handle, 0x400, ctypes.byref(size), ctypes.byref(count), None)
            if status & 0xffffffff != 0x800007d2 or size.value == 0:
                continue
            buffer = ctypes.create_string_buffer(size.value)
            status = self.api.PdhGetFormattedCounterArrayW(
                handle, 0x400, ctypes.byref(size), ctypes.byref(count), buffer)
            if status:
                continue
            items = ctypes.cast(buffer, ctypes.POINTER(CounterItem))
            values = [items[i].formatted.value.largeValue for i in range(count.value)
                      if f"pid_{os.getpid()}_" in (items[i].name or "")
                      and items[i].formatted.status in (0, 1)]
            # No instance means the process has no allocation reported by this counter.
            result[label] = sum(values)
        return result

    def close(self):
        if self.query:
            self.api.PdhCloseQuery(self.query)
            self.query = wintypes.HANDLE()


def snapshot():
    process = ProcessMemory()
    process.cb = ctypes.sizeof(process)
    if not ctypes.windll.psapi.GetProcessMemoryInfo(
            ctypes.windll.kernel32.GetCurrentProcess(), ctypes.byref(process), process.cb):
        raise ctypes.WinError()
    system = MemoryStatus()
    system.length = ctypes.sizeof(system)
    if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(system)):
        raise ctypes.WinError()
    return {
        "working_set_bytes": process.WorkingSetSize,
        "os_peak_working_set_bytes": process.PeakWorkingSetSize,
        "private_bytes": process.PrivateUsage,
        "available_system_ram_bytes": system.available_physical,
        "total_system_ram_bytes": system.total_physical,
    }


class MemoryMonitor:
    def __init__(self, interval=.1):
        self.interval = interval
        self.stop_event = threading.Event()
        self.lock = threading.Lock()
        self.peaks = {}
        self.lowest_available = None
        self.samples = 0
        self.gpu = GpuCounters()
        self.thread = threading.Thread(target=self._run, daemon=True)
        self.failure = None

    def __enter__(self):
        self.thread.start()
        return self

    def _run(self):
        last_gpu, gpu_values = 0, {}
        while not self.stop_event.is_set():
            try:
                current = snapshot()
                now = time.monotonic()
                if now - last_gpu >= .5:
                    gpu_values = self.gpu.read()
                    last_gpu = now
                with self.lock:
                    for key, value in (current | gpu_values).items():
                        if value is not None and key != "available_system_ram_bytes":
                            self.peaks[key] = max(self.peaks.get(key, 0), value)
                    available = current["available_system_ram_bytes"]
                    self.lowest_available = available if self.lowest_available is None else min(self.lowest_available, available)
                    self.samples += 1
            except (OSError, ValueError) as error:
                self.failure = f"Memory sampling failed: {error}"
                self.stop_event.set()
            self.stop_event.wait(self.interval)

    def summary(self):
        with self.lock:
            return {**self.peaks, "minimum_available_system_ram_bytes": self.lowest_available,
                    "samples": self.samples, "sample_interval_ms": self.interval * 1000,
                    "gpu_counter_note": self.gpu.error,
                    "sampling_error": self.failure}

    def __exit__(self, *_):
        self.stop_event.set()
        self.thread.join(timeout=3)
        self.gpu.close()
