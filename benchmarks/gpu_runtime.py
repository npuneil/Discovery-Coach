"""Preload an explicitly supplied, prepared NVIDIA ARM64 supplement."""
import ctypes
import json
import os
from pathlib import Path

LIBRARIES = (
    "nvrtc64_130_0.dll", "nvrtc-builtins64_134.dll", "cudnn64_9.dll", "cudnn_graph64_9.dll",
    "cudnn_engines_tensor_ir64_9.dll", "cudnn_engines_precompiled64_9.dll",
    "cudnn_engines_runtime_compiled64_9.dll", "cudnn_heuristic64_9.dll", "cudnn_ops64_9.dll",
    "cudnn_cnn64_9.dll", "cudnn_adv64_9.dll", "cudnn_ext64_9.dll",
)
_handles = []


def preload(directory):
    directory = Path(directory).resolve(strict=True)
    manifest = json.loads((directory / "manifest.json").read_text(encoding="utf-8-sig"))
    binaries = directory / "bin"
    missing = [name for name in LIBRARIES if not (binaries / name).is_file()]
    if missing:
        raise FileNotFoundError("Incomplete NVIDIA supplement: " + ", ".join(missing))
    _handles.append(os.add_dll_directory(str(binaries)))
    for name in LIBRARIES:
        _handles.append(ctypes.WinDLL(str(binaries / name), winmode=0x1100))
    return {"tag": manifest["tag"], "libraries": list(LIBRARIES)}
