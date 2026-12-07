"""Run exact model variants serially; keep raw outputs and any failures."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]


def powershell_json(command):
    completed = subprocess.run(
        ["powershell.exe", "-NoProfile", "-Command", command],
        capture_output=True, text=True, check=True, encoding="utf-8", errors="replace")
    return json.loads(completed.stdout)


def hardware():
    return powershell_json("""
$system=Get-CimInstance Win32_ComputerSystem
$cpu=Get-CimInstance Win32_Processor
$os=Get-CimInstance Win32_OperatingSystem
$smi=Get-Command nvidia-smi.exe -ErrorAction SilentlyContinue
[ordered]@{
    manufacturer=$system.Manufacturer; model=$system.Model
    cpu=($cpu.Name -join '; '); cpu_cores=($cpu.NumberOfCores | Measure-Object -Sum).Sum
    logical_processors=$system.NumberOfLogicalProcessors
    host_ram_bytes=$system.TotalPhysicalMemory; available_ram_bytes=[long]$os.FreePhysicalMemory*1024
    architecture=[Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    os=$os.Caption; os_version=$os.Version; build=$os.BuildNumber
    gpu=@(Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion)
    nvidia_reported_name_memory_mib_driver=if($smi) {
        (& $smi.Source --query-gpu=name,memory.total,driver_version --format=csv,noheader,nounits | Out-String).Trim()
    } else { 'nvidia-smi unavailable; GPU budget not measured' }
    power_plan=(powercfg.exe /GETACTIVESCHEME | Out-String).Trim()
} | ConvertTo-Json -Depth 5 -Compress
""")


def stop_owned_worker(process, output):
    if output.is_file():
        result = json.loads(output.read_text(encoding="utf-8"))
        worker_pid = result.get("process_id")
        # A fresh per-model report is written by the worker before loading a model.
        # Validate its full command before stopping a possible Windows venv child.
        if isinstance(worker_pid, int):
            command = (
                f"$p=Get-CimInstance Win32_Process -Filter 'ProcessId={worker_pid}'; "
                f"if($p -and $p.CommandLine.Contains('benchmark_worker.py') "
                f"-and $p.CommandLine.Contains('{str(output).replace(chr(39), chr(39)*2)}')) "
                f"{{ Stop-Process -Id {worker_pid} -Force -ErrorAction Stop }}"
            )
            subprocess.run(["powershell.exe", "-NoProfile", "-Command", command], check=True)
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=10)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--python", default=sys.executable)
    parser.add_argument("--app-data", type=Path, default=Path(os.environ["LOCALAPPDATA"]) / "ZavaDiscoveryCoach")
    parser.add_argument("--model-cache", type=Path)
    parser.add_argument("--gpu-runtime", type=Path)
    parser.add_argument("--context-limit", type=int, choices=(2048, 4096, 8192, 16384))
    parser.add_argument("--output", type=Path, default=ROOT / ".runtime" / "benchmarks")
    parser.add_argument("--repeats", type=int, default=2)
    parser.add_argument("--timeout", type=int, default=900)
    parser.add_argument("--prepare", action="store_true")
    parser.add_argument("--prepare-provider", action="store_true")
    parser.add_argument("--resume", action="store_true")
    parser.add_argument("--models", nargs="+", help="Exact model IDs to select from model-plan.json")
    args = parser.parse_args()
    if args.model_cache is None:
        args.model_cache = args.app_data / "models"
    args.output.mkdir(parents=True, exist_ok=True)
    plan = json.loads((ROOT / "benchmarks" / "model-plan.json").read_text(encoding="utf-8"))["models"]
    if args.models:
        unknown = set(args.models) - {model["id"] for model in plan}
        if unknown:
            parser.error("Unknown exact model IDs: " + ", ".join(sorted(unknown)))
        plan = [model for model in plan if model["id"] in args.models]
    if args.context_limit is None and any(model["kind"] == "reasoning" for model in plan):
        parser.error("Pass --context-limit and an already prepared, bounded --model-cache for reasoning comparisons.")
    if not 1 <= args.repeats <= 5:
        parser.error("--repeats must be between 1 and 5")
    suite_hash = hashlib.sha256(b"".join(
        (ROOT / "benchmarks" / name).read_bytes()
        for name in ("cases.json", "benchmark_worker.py", "metrics.py", "memory_monitor.py", "gpu_runtime.py",
                     "audio\\CASE-01.wav", "audio\\CASE-02.wav", "audio\\CASE-03.wav", "audio\\CASE-04.wav")
    )).hexdigest()
    summary = {"schema": 1, "benchmark_suite_sha256": suite_hash,
               "started_at": datetime.now(timezone.utc).isoformat(),
               "hardware": hardware(), "repeats": args.repeats, "required_context_limit": args.context_limit,
               "method": "Serial isolated model processes; one warm-up excluded; four fixed synthetic English TTS cases.",
               "limitations": [
                   "Measured only on the physical host identified in this report; selecting a profile does not emulate its silicon or RAM.",
                   "More RAM is capacity, not a measured latency speedup.",
                   "Synthetic clean TTS is not noisy real-meeting accuracy; tiny fixture sample, not a benchmark certification.",
                   "Python SDK model microbenchmarks are not WinUI end-to-end UI latency.",
                   "Process private bytes and GPU counters are different metrics; do not add them as physical RAM.",
                   "OS/background workloads and thermal conditions are not controlled."
               ], "models": []}
    host = summary["hardware"]
    host_config = {key: host[key] for key in ("model", "cpu", "host_ram_bytes", "architecture", "build", "gpu", "power_plan")}
    for spec in plan:
        safe = spec["id"].replace(":", "-").replace(".", "_")
        output = args.output / (safe + ".json")
        reusable = False
        if args.resume and output.is_file():
            previous = json.loads(output.read_text(encoding="utf-8"))
            reusable = (previous.get("status") == "completed" and
                        previous.get("benchmark_suite_sha256") == suite_hash and
                        previous.get("required_context_limit") == args.context_limit and
                        previous.get("host_configuration") == host_config and
                        len(previous.get("records", [])) == 4 * args.repeats)
        if reusable:
            result = previous
            print("REUSE " + spec["id"], flush=True)
        else:
            command = [args.python, str(ROOT / "benchmarks" / "benchmark_worker.py"),
                       "--model", spec["id"], "--kind", spec["kind"], "--provider", spec["provider"],
                       "--app-data", str(args.app_data), "--model-cache", str(args.model_cache),
                       "--output", str(output), "--repeats", str(args.repeats)]
            if args.prepare:
                command.append("--prepare")
            if args.prepare_provider:
                command.append("--prepare-provider")
            if args.gpu_runtime:
                command.extend(["--gpu-runtime", str(args.gpu_runtime)])
            if args.context_limit:
                command.extend(["--context-limit", str(args.context_limit)])
            print("RUN " + spec["id"], flush=True)
            started = time.monotonic()
            output.unlink(missing_ok=True)
            with output.with_suffix(".log").open("w", encoding="utf-8") as log:
                process = subprocess.Popen(command, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT)
                try:
                    returncode = process.wait(timeout=args.timeout)
                    result = json.loads(output.read_text(encoding="utf-8")) if output.is_file() else {
                        "status": "failed", "error": f"Worker exited {returncode} without a result."}
                    if returncode and result.get("status") == "completed":
                        result.update(status="failed", error=f"Worker exit code {returncode}; inspect its log.")
                except subprocess.TimeoutExpired:
                    stop_owned_worker(process, output)
                    result = json.loads(output.read_text(encoding="utf-8")) if output.is_file() else {}
                    result.update(status="timeout", error=f"Exceeded {args.timeout}s; only the verified worker was stopped.")
            result["wall_seconds"] = time.monotonic() - started
            result["benchmark_suite_sha256"] = suite_hash
            result["host_configuration"] = host_config
            output.write_text(json.dumps(result, indent=2), encoding="utf-8")
        summary["models"].append({**spec, **result})
        summary["finished_at"] = datetime.now(timezone.utc).isoformat()
        (args.output / "comparison.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print(f"{result['status'].upper()} {spec['id']}", flush=True)
    completed = sum(model["status"] == "completed" for model in summary["models"])
    print(f"Completed {completed}/{len(summary['models'])} exact model experiments. Results: {args.output}", flush=True)
    raise SystemExit(0 if completed == len(summary["models"]) else 1)


if __name__ == "__main__":
    main()
