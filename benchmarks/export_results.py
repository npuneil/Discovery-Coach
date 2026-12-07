"""Export shareable, path-free tables from this edition's synthetic acceptance runs."""
import argparse
import csv
import json
from pathlib import Path
from statistics import median


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def table(path, fields, rows):
    with path.open("w", newline="", encoding="utf-8") as file:
        writer = csv.DictWriter(file, fieldnames=fields.split(), extrasaction="ignore")
        writer.writeheader()
        writer.writerows(rows)


def models(reports):
    for path in reports:
        report = read(path)
        for model in report["models"]:
            row = {key: model[key] for key in ("id", "kind", "provider", "status")}
            row.update(cpu=report["hardware"]["cpu"], context_bound=report["required_context_limit"],
                       suite_sha256=report["benchmark_suite_sha256"])
            if model["status"] == "completed":
                records = model["records"]
                row.update(observations=len(records), cases=len({r["case"] for r in records}),
                           median_ms=round(median(r["elapsed_ms"] for r in records), 2),
                           load_ms=round(model["load_ms"], 2),
                           peak_private_gib=round(model["memory"]["private_bytes"] / 2**30, 3))
                if model["kind"] == "speech":
                    row.update(word_errors=sum(r["quality"]["errors"] for r in records),
                               reference_words=sum(r["quality"]["reference_words"] for r in records))
                else:
                    row.update(all_checks_passed=sum(r["quality"]["all_passed"] for r in records),
                               valid_json=sum(r["quality"]["json_valid"] for r in records))
            elif model.get("error", "").startswith("RuntimeError: Host RAM guard:"):
                row["status"] = "guarded"
            yield row


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--comparison", nargs="+", required=True, type=Path)
    parser.add_argument("--physical", nargs="+", required=True, type=Path)
    parser.add_argument("--matrix", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    table(args.output / "model-comparison.csv",
          "id kind provider cpu status context_bound cases observations load_ms median_ms peak_private_gib "
          "word_errors reference_words valid_json all_checks_passed suite_sha256", models(args.comparison))
    runs = []
    for path in args.physical:
        for row in read(path):
            if "status" not in row:
                # The initial native harness emitted a summary only after both modes passed.
                if not row.get("second_turn_ms") or row["tool_calls"] != int(row["crm"] == "mock"):
                    raise ValueError(f"Unverified native observation in {path}")
                row["status"] = "passed"
            runs.append(row)
    table(args.output / "native-runs.csv",
          "profile crm status actual_cpu installed_gib actual_host_gib reasoning speech context_tokens sequential "
          "captions tool_calls mock_lookup_ms second_turn_ms stt_ms reasoning_ms process_peak_private_gib "
          "process_peak_working_set_gib bridge_permission introduction_permission reason", runs)
    matrix = read(args.matrix)
    table(args.output / "device-matrix.csv",
          "profile package scenarios replays turns none_mock_parity partitioned_cuda live_host_guard", matrix["profiles"])


if __name__ == "__main__":
    main()
