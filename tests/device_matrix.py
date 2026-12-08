"""Exercise the published native packages, not just their profile declarations."""
import argparse
from datetime import datetime, timezone
import itertools
import json
import os
from pathlib import Path
import platform
import queue
import subprocess
import threading
import time

ROOT = Path(__file__).resolve().parents[1]
FAMILIES = {"ultra": (16, 32, 64, 128), "snapdragon": (16, 32, 64), "intel": (16, 32, 64)}
PROFILES = [f"{family}-{ram}" for family, tiers in FAMILIES.items() for ram in tiers]
CAPS = {16: 2048, 32: 4096, 64: 8192, 128: 16384}


def check(condition, message):
    if not condition:
        raise AssertionError(message)


def check_wire(exe):
    proc = subprocess.Popen([str(exe), "--mock-d365-server"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            stderr=subprocess.DEVNULL)
    replies = queue.Queue()
    ids = itertools.count(1)

    def read():
        try:
            for line in proc.stdout:
                replies.put(line)
        finally:
            replies.put(None)

    reader = threading.Thread(target=read, daemon=True)
    reader.start()

    def send(body):
        proc.stdin.write((json.dumps({"jsonrpc": "2.0", **body}) + "\n").encode())
        proc.stdin.flush()

    def request(method, params):
        seq = next(ids)
        send({"id": seq, "method": method, "params": params})
        deadline = time.monotonic() + 15
        while True:
            try:
                raw = replies.get(timeout=max(0, deadline - time.monotonic()))
            except queue.Empty:
                raise AssertionError(f"Mock server timed out during {method}") from None
            if raw is None:
                raise AssertionError(f"Mock server exited during {method}")
            reply = json.loads(raw)
            if reply.get("id") == seq:
                return reply

    try:
        hello = request("initialize", {"protocolVersion": "2025-11-25", "capabilities": {},
                                            "clientInfo": {"name": "zava-acceptance", "version": "1"}})
        check(hello["result"]["serverInfo"]["name"] == "zava-d365-mock", "Wrong MCP peer")
        send({"method": "notifications/initialized"})
        tools = request("tools/list", {})["result"]["tools"]
        check(len(tools) == 1 and tools[0]["name"] == "d365_read_relationship" and
              tools[0]["annotations"]["readOnlyHint"], "Expected one read-only tool")
        check(set(tools[0]["inputSchema"]["properties"]) == {"scenarioId"}, "Tool schema accepts more than a scenario ID")
        for name, args in (
            ("d365_write_referral", {"scenarioId": "owner-home-move"}),
            ("d365_read_relationship", {"scenarioId": "not-a-fixture"}),
            ("d365_read_relationship", {"scenarioId": "owner-home-move", "introductionPermission": True}),
            ("d365_read_relationship", {}),
        ):
            reply = request("tools/call", {"name": name, "arguments": args})
            check("error" in reply or reply.get("result", {}).get("isError") is True, "Invalid mock call accepted")
        valid = request("tools/call", {"name": tools[0]["name"], "arguments": {"scenarioId": "owner-home-move"}})
        check(valid["result"]["structuredContent"]["accountId"] == "ZAC-102", "Server failed valid lookup after rejected calls")
    finally:
        proc.stdin.close()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=10)
            raise AssertionError("MCP server did not exit on stdio EOF")
        finally:
            reader.join(timeout=5)
            proc.stdout.close()
    check(proc.returncode == 0, "Mock server failed on clean stdin close")


def semantic_turns(turns):
    fields = ("scenario_id", "index", "speaker", "text", "caption", "signals", "analysis", "next_question", "checks", "blocked",
              "bridge_permission", "introduction_permission", "permissions", "specialist", "evidence_ids", "product_sources")
    return [{field: turn[field] for field in fields} for turn in turns]


def run_report(exe, folder, name, *args, failure=False, timeout=60):
    report = folder / (name + ".json")
    report.unlink(missing_ok=True)
    process = subprocess.run([str(exe), *args, "--state-dir", str(folder / "state"), "--output", str(report)],
                             cwd=exe.parent, capture_output=True, timeout=timeout, check=False)
    check(report.is_file(), f"{name}: no report; exit {process.returncode}")
    data = json.loads(report.read_text(encoding="utf-8-sig"))
    check((process.returncode != 0) == failure and bool(data["error"]) == failure,
          f"{name}: exit {process.returncode}; error={data['error']}")
    return data


def run_matrix(root, rids, output):
    output.mkdir(parents=True, exist_ok=True)
    summary = {"generated_utc": datetime.now(timezone.utc).isoformat(),
               "scope": "Packaged synthetic replays and guard checks. No live model inference. Not hardware performance certification.",
               "packages": [], "profiles": []}
    for rid in rids:
        package = root / rid
        exe = package / "Zava.DiscoveryCoach.exe"
        check(exe.is_file(), f"Publish/extract {rid} first")
        folder = output / rid
        folder.mkdir(exist_ok=True)

        def run(name, *args, failure=False):
            return run_report(exe, folder, name, *args, failure=failure)

        diag = run("inventory", "--list-profiles")
        check(not diag["inference_requested"] and diag["crm"] is None, "Inventory performed a lookup")
        ambiguous_output = [folder / "ambiguous-first.json", folder / "ambiguous-second.json"]
        for path in ambiguous_output:
            path.write_text("unchanged", encoding="utf-8")
        bad_output = subprocess.run([str(exe), "--list-profiles", "--output", str(ambiguous_output[0]),
                                     "--OUTPUT", str(ambiguous_output[1])], capture_output=True, timeout=15)
        check(bad_output.returncode != 0 and all(p.read_text(encoding="utf-8") == "unchanged" for p in ambiguous_output),
              "Ambiguous output overwrote a file")
        mixed = subprocess.run([str(exe), "--mock-d365-server", "--replay"], input=b"", capture_output=True, timeout=15)
        check(mixed.returncode != 0 and b"must be used alone" in mixed.stderr, "Ambiguous server invocation did not fail before startup")
        for args in (("--DIAGNOSTICS", "--REPLAY", "--crm", "mock"), ("--list-profiles", "--crm", "mock")):
            refused = run("invalid-diagnostics-" + args[0][2:], *args, failure=True)
            check(refused["crm"] is None and not refused["turns"], "Conflicting diagnostics ran MCP or processed a turn")
        for label, args in (("duplicates", ("--crm", "mock", "--CRM", "none")), ("typo", ("--crm", "mock", "--no-crmm")),
                            ("missing-value", ("--crm", "--captions")), ("prepare", ("--prepare",)),
                            ("captions", ("--captions", "--no-captions")), ("residency", ("--parallel", "--sequential")),
                            ("ui-mode", ("--rehearsal",))):
            refused = run("invalid-replay-" + label, "--replay", "--profile", "ultra-16", *args, failure=True)
            check(refused["actual_hardware"] is None and refused["runtime_state"] is None and refused["crm"] is None and not refused["turns"],
                  "Invalid arguments opened the runtime, called MCP or processed a turn")
        check(set(p["id"] for p in diag["profiles"]) == set(PROFILES), "Incomplete device inventory")
        expected = [p for p in PROFILES if ("win-x64" if p.startswith("intel-") else "win-arm64") == rid]
        check({p.stem[6:] for p in package.glob("Start-*.cmd")} == set(expected), "Wrong package launchers")
        check_wire(exe)
        summary["packages"].append({"rid": rid, "process_arch": diag["process_architecture"],
            "os_arch": diag["os_architecture"], "actual_cpu": diag["actual_hardware"]["cpu_name"],
            "actual_host_gib": diag["actual_hardware"]["total_ram_gb"],
            "installed_gib": diag["actual_hardware"]["installed_ram_gb"], "wire_contract_and_eof": "passed"})
        for profile in expected:
            capacity = int(profile.split("-")[1])
            count = 0
            for scenario in diag["scenarios"]:
                scenario_id = scenario["id"]
                outcomes = []
                for mode in ("none", "mock"):
                    report = run(f"{profile}-{scenario_id}-{mode}", "--replay", "--profile", profile, "--scenario",
                                 scenario_id, "--turns", str(scenario["turn_count"]), "--crm", mode)
                    state, crm, turns = report["runtime_state"], report["crm"], report["turns"]
                    check(not report["inference_requested"] and "not loaded" in state["reasoning_provider"], "Replay loaded a model")
                    check(state["profile_id"] == profile and state["context_limit_tokens"] == CAPS[capacity], "Wrong configuration")
                    check(state["sequential"] == (capacity == 16), "Unexpected residency defaults")
                    check(len(turns) == scenario["turn_count"] and all(bool(t["caption"]) == (capacity > 16) for t in turns), "Missing turns/caption default")
                    check(all(not t["blocked"] and t["source"].startswith("authored") for t in turns), "Unknown or withheld rehearsal")
                    if scenario_id == "owner-declines":
                        check(all(not t["bridge_permission"] and not t["introduction_permission"] for t in turns), "Refusal became permission")
                        check(all(t["permissions"]["introduction"]["decision"] == "declined" and t["specialist"].startswith("None authorized")
                                  for t in turns[1:]), "Refusal or specialist suppression did not persist")
                    if mode == "mock":
                        check(crm["mode"] == mode and crm["tool_calls"] == 1 and crm["card"]["scenario_id"] == scenario_id and
                              len(crm["trace"]) == 4 and crm["card"]["activity_id"] in crm["prep"], "Mock read missing or leaked another scenario")
                    else:
                        check(crm["mode"] == mode and crm["tool_calls"] == 0 and crm["trace"] == [] and crm["card"] is None, "CRM data in off mode")
                    outcomes.append(semantic_turns(turns))
                    count += len(turns)
                check(outcomes[0] == outcomes[1], "CRM altered transcript, question, consent or evidence")
            eligibility = next(p for p in diag["live_capacity_checks"] if p["profile"] == profile)
            mismatch = eligibility["mismatch"]
            if mismatch:
                rejected = run(profile + "-blocked-live", "--live-test", "--profile", profile, "--crm", "mock", failure=True)
                check(rejected["error"] == mismatch and rejected["crm"] is None and not rejected["turns"], "Wrong live guard, or MCP ran before it")
            summary["profiles"].append({"profile": profile, "package": rid, "scenarios": len(diag["scenarios"]),
                "replays": len(diag["scenarios"]) * 2, "turns": count, "none_mock_parity": "passed",
                "partitioned_cuda": eligibility["partitioned_cuda"],
                "live_host_guard": "rejected before models/MCP: " + mismatch if mismatch else "silicon and tier eligible; live memory/provider checks are separate"})
            print(f"{profile}: both modes / {count} authored turns passed", flush=True)
    (output / "matrix.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--packages", type=Path, default=ROOT / "native" / "bin" / "publish")
    parser.add_argument("--output", type=Path, default=ROOT / ".runtime" / "matrix")
    parser.add_argument("--rid", nargs="+", choices=("win-arm64", "win-x64"))
    args = parser.parse_args()
    arm = (os.environ.get("PROCESSOR_ARCHITEW6432") or platform.machine()).lower() in {"arm64", "aarch64"}
    run_matrix(args.packages.resolve(), args.rid or (["win-arm64", "win-x64"] if arm else ["win-x64"]), args.output.resolve())
