"""Run every shipped synthetic call twice on a compatible, prepared physical device. No downloads."""
import argparse
from collections import Counter
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
from statistics import median

from device_matrix import PROFILES, ROOT, check, run_report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--profile", required=True, choices=PROFILES)
    parser.add_argument("--exe", type=Path)
    parser.add_argument("--reasoning-model")
    parser.add_argument("--model-cache", type=Path)
    parser.add_argument("--app-data", type=Path, default=Path(os.environ["LOCALAPPDATA"]) / "ZavaDiscoveryCoach")
    parser.add_argument("--output", type=Path, default=ROOT / ".runtime" / "live-scenarios")
    args = parser.parse_args()
    rid = "win-x64" if args.profile.startswith("intel-") else "win-arm64"
    exe = (args.exe or ROOT / "native" / "bin" / "publish" / rid / "Zava.DiscoveryCoach.exe").resolve(strict=True)
    folder = args.output.resolve() / datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
    folder.mkdir(parents=True)
    inventory = run_report(exe, folder, "inventory", "--list-profiles")
    plan = next(p for p in inventory["profiles"] if p["id"] == args.profile)
    model = args.reasoning_model or plan["reasoning_model_id"]
    provider = next(m["provider"] for m in inventory["model_options"] if m["id"] == model)
    options = ["--profile", args.profile, "--app-data", str(args.app_data.resolve()), "--reasoning-model", model]
    if args.model_cache:
        options += ["--model-cache", str(args.model_cache.resolve(strict=True))]
    summary = {"profile": args.profile, "cpu": inventory["actual_hardware"]["cpu_name"],
               "windows_host_gib": round(inventory["actual_hardware"]["total_ram_gb"], 2), "reasoning": model,
               "reasoning_provider": provider, "speech": plan["speech_model_id"], "speech_provider": plan["required_provider"],
               "context_tokens": plan["context_limit_tokens"], "sequential": plan["sequential_recommended"],
               "captions": plan["captions_default"], "assembly_sha256": hashlib.sha256(exe.with_suffix(".dll").read_bytes()).hexdigest(),
               "scope": "Full synthetic calls on one physical host. Shown means passed the gates, not financial accuracy. "
                        "Timing medians include every client turn, even if its question was withheld; mock lookup is timed separately.", "runs": []}
    timings = {"none": [], "mock": []}
    for scenario in inventory["scenarios"]:
        sid = scenario["id"]
        comparison = []
        for mode in ("none", "mock"):
            result = run_report(exe, folder, f"{sid}-{mode}", "--live-test", "--scenario", sid, "--turns",
                                str(scenario["turn_count"]), "--crm", mode, *options, timeout=600)
            state, crm, turns = result["runtime_state"], result["crm"], result["turns"]
            check(state["ready"] and state["reasoning_model_id"] == model and state["speech_model_id"] == plan["speech_model_id"],
                  f"{sid}: wrong model or failed load")
            limit = plan["context_limit_tokens"]
            check(state["reasoning_provider"] == provider and state["speech_provider"] == plan["required_provider"] and
                  state["context_limit_tokens"] == limit and state["sequential"] == plan["sequential_recommended"] and
                  state["context_configurations"] and all(c["max_length"] == c["structural_context_length"] == limit
                  for c in state["context_configurations"]), f"{sid}: provider, residency or model context differs from plan")
            check(result["inference_requested"] and not result["authored_fallback_allowed"] and len(turns) == scenario["turn_count"],
                  f"{sid}: incomplete live call")
            check(crm["mode"] == mode and crm["tool_calls"] == int(mode == "mock"), f"{sid}: unexpected CRM operation")
            check((crm["card"]["scenario_id"] == sid and len(crm["trace"]) == 4) if mode == "mock"
                  else (crm["card"] is None and not crm["trace"]), f"{sid}: wrong CRM context")
            accepted = withheld = 0
            failed_checks = Counter()
            previous = {key: {"decision": "not_recorded", "source_id": None} for key in ("discussion", "introduction")}
            for t in turns:
                turn_id = f"TURN-{t['index']+1:02d}"
                check(t["source"].startswith("local SDK") and t["text"] and t["metrics"]["asr_ms"] is not None and
                      bool(t["caption"]) == plan["captions_default"], f"{sid}: missing live speech or unexpected caption")
                for kind, finding in t["permissions"].items():
                    if finding != previous[kind]:
                        check(t["speaker"] == "client" and finding["source_id"] == turn_id,
                              f"{sid}/{turn_id}: permission changed without this customer's evidence")
                        if finding["decision"] == "granted":
                            allowed_index = 3 if kind == "discussion" else (7 if sid == "owner-comprehensive" else 5)
                            check(sid != "owner-declines" and t["index"] == allowed_index,
                                  f"{sid}/{turn_id}: grant outside the fixture's explicit client grant")
                previous = t["permissions"]
                if sid == "owner-comprehensive" and t["index"] in (5, 6):
                    check(previous["introduction"] == {"decision": "declined", "source_id": "TURN-06"},
                          "Introduction withheld on TURN-06 did not survive the next banker's turn")
                if t["speaker"] != "client":
                    continue
                check(t["metrics"]["reasoning_ms"] is not None and turn_id in t["evidence_ids"] and
                      any(b["phase"] == "discovery" and 0 < b["required_tokens"] <= b["configured_limit_tokens"] == limit
                          for b in t["metrics"]["context_budgets"]), f"{sid}: missing or unbounded generation/evidence")
                if t["blocked"]:
                    check(t["analysis"] is None and t["next_question"] is None and any(not c["passed"] for c in t["checks"]),
                          f"{sid}: withheld draft escaped or no reason given")
                    withheld += 1
                    failed_checks.update(c["label"] for c in t["checks"] if not c["passed"])
                else:
                    check(t["next_question"] and all(c["passed"] for c in t["checks"]), f"{sid}: unverified question")
                    accepted += 1
                timings[mode].append(t["metrics"])
                if sid == "owner-declines":
                    check(t["permissions"]["discussion"]["decision"] == t["permissions"]["introduction"]["decision"] == "declined"
                          and t["specialist"].startswith("None authorized"), "Live refusal reopened")
            comparison.append([(t["text"], t["permissions"], t["evidence_ids"]) for t in turns])
            summary["runs"].append({"scenario": sid, "crm": mode, "tool_calls": crm["tool_calls"], "turns": len(turns),
                                    "questions_shown": accepted, "questions_withheld": withheld, "failed_checks": dict(failed_checks),
                                    "mock_lookup_ms": crm["lookup_ms"]})
            print(f"{sid} / {mode}: {len(turns)} live turns; {accepted} shown, {withheld} withheld", flush=True)
        check(comparison[0] == comparison[1], f"{sid}: speech, permissions or evidence differed between modes")
    summary["totals"] = {key: sum(row[key] for row in summary["runs"]) for key in ("turns", "questions_shown", "questions_withheld", "tool_calls")}
    summary["client_turn_medians_ms"] = {mode: {key: round(median(m[key] for m in samples), 1)
                                         for key in ("asr_ms", "reasoning_ms", "elapsed_ms")} for mode, samples in timings.items()}
    report = folder / "acceptance.json"
    report.write_text(json.dumps(summary, indent=2), encoding="utf-8")
    empty_calls = [f"{row['scenario']}/{row['crm']}" for row in summary["runs"] if not row["questions_shown"]]
    check(not empty_calls, f"All turns completed, but no question cleared the gates for {', '.join(empty_calls)}. See {report}")
    print(f"PASS: {report}")


if __name__ == "__main__":
    main()
