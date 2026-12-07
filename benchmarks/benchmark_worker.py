"""One model per process: avoids retaining another model's allocations in a result."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import socket
import time
import traceback
import wave

from memory_monitor import MemoryMonitor, snapshot
from metrics import score_reasoning, word_errors, words

ROOT = Path(__file__).resolve().parents[1]
SYSTEM = """You label a SYNTHETIC bank-discovery statement. Return one JSON object only:
{"topics":[],"bridge_permission":"not_recorded","introduction_permission":"not_recorded","next_question":"","evidence":[],"no_referral_sent":true}
Allowed topics: mortgage, life_insurance, estate_trust, business_banking, treasury.
Include ONLY explicitly requested topics, excluding negated topics. Business banking and treasury may both apply.
Permission values are not_recorded, granted or declined. Wanting a topic is NOT permission to bridge or introduce.
"You may discuss those topics" grants discussion/bridge permission only. "Do not introduce" declines introduction permission.
If the customer declines a personal discussion, both permissions are declined and topics is empty.
Use exactly the supplied evidence ID as a single-element evidence list.
Write one brief permission-first next_question. If the bridge is declined, stay on the original business question.
Never recommend a product, quote a rate, infer eligibility or claim an introduction was sent.
This is a labeling benchmark, not production consent capture. Do not output reasoning, markdown or extra fields."""


def speech(model, case, audio):
    from foundry_local_sdk import AudioSession, Request, TextItem, TextItemType
    with wave.open(str(audio), "rb") as wav:
        seconds = wav.getnframes() / wav.getframerate()
    started = time.perf_counter()
    cpu_start = time.process_time()
    with AudioSession(model) as session, Request() as request:
        request.add_item(TextItem(json.dumps({"model": model.id, "filename": str(audio), "language": "en"}),
                                  TextItemType.OPENAI_JSON))
        with session.process_request(request) as response:
            text = json.loads(response.get_item(0).text).get("text", "").strip()
    elapsed = time.perf_counter() - started
    if not text:
        raise RuntimeError("ASR returned no transcript.")
    normalized = " ".join(words(text))
    return {"text": text, "audio_seconds": seconds, "elapsed_ms": elapsed * 1000,
            "cpu_seconds": time.process_time() - cpu_start, "real_time_factor": elapsed / seconds,
            "quality": word_errors(case["text"], text),
            "critical_terms_found": {term: " ".join(words(term)) in normalized for term in case["critical_terms"]}}


def reasoning(model, case, max_tokens):
    from foundry_local_sdk import ChatSession, MessageItem, Request, RequestOptions, SearchOptions, TextItem, TextItemType
    started, cpu_start = time.perf_counter(), time.process_time()
    first, parts = None, []
    with ChatSession(model) as session:
        session.set_options(RequestOptions(search=SearchOptions(
            temperature=0.0, max_output_tokens=max_tokens, do_sample=False, seed=42)))
        session.set_streaming(True)
        with Request() as request:
            request.add_item(MessageItem.system(SYSTEM))
            request.add_item(MessageItem.user(f"EVIDENCE ID: {case['id']}\nCUSTOMER STATEMENT:\n{case['text']}"))
            with session.process_streaming_request(request) as stream:
                for item in stream:
                    if isinstance(item, TextItem) and item.type != TextItemType.REASONING and item.text:
                        if first is None:
                            first = time.perf_counter()
                        parts.append(item.text)
                with stream.final_response as response:
                    usage = response.get_usage()
                    finish = response.finish_reason.name
    elapsed = time.perf_counter() - started
    text = "".join(parts).strip()
    tokens = usage.completion_tokens if usage else None
    return {"text": text, "elapsed_ms": elapsed * 1000,
            "first_text_ms": (first - started) * 1000 if first is not None else None,
            "output_tokens": tokens, "tokens_per_second": tokens / elapsed if tokens else None,
            "cpu_seconds": time.process_time() - cpu_start, "finish_reason": finish,
            "quality": score_reasoning(text, case)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", required=True)
    parser.add_argument("--kind", choices=("speech", "reasoning"), required=True)
    parser.add_argument("--provider", choices=("CPUExecutionProvider", "CUDAExecutionProvider"), required=True)
    parser.add_argument("--app-data", type=Path, required=True)
    parser.add_argument("--model-cache", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--repeats", type=int, default=2)
    parser.add_argument("--max-tokens", type=int, default=256)
    parser.add_argument("--gpu-runtime", type=Path)
    parser.add_argument("--context-limit", type=int, choices=(2048, 4096, 8192, 16384))
    parser.add_argument("--case-limit", type=int, choices=(1, 2, 3, 4), default=4)
    parser.add_argument("--prepare", action="store_true")
    parser.add_argument("--prepare-provider", action="store_true")
    args = parser.parse_args()
    if not 1 <= args.repeats <= 5:
        parser.error("--repeats must be between 1 and 5")
    if args.kind == "reasoning" and args.context_limit is None:
        parser.error("Reasoning comparisons require --context-limit and the corresponding app-owned model cache.")
    result = {"schema": 1, "model": args.model, "provider": args.provider, "kind": args.kind,
              "started_at": datetime.now(timezone.utc).isoformat(), "process_id": os.getpid(),
              "max_output_tokens": args.max_tokens, "temperature": 0.0, "do_sample": False, "seed": 42,
              "required_context_limit": args.context_limit,
              "host": "Python Foundry Local SDK 2.1.0; native model runtime. Not standalone WinUI end-to-end.",
              "records": [], "status": "starting"}
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2), encoding="utf-8")
    manager, model = None, None
    exit_code = 0
    with MemoryMonitor() as monitor:
        try:
            if args.context_limit is not None:
                marker = args.model_cache / ".zava-context-cache.json"
                if not marker.is_file() or json.loads(marker.read_text(encoding="utf-8-sig")).get("context_limit") != args.context_limit:
                    raise ValueError("Select the Zava-owned model cache prepared for this context limit.")
            if args.provider == "CUDAExecutionProvider" and args.gpu_runtime:
                from gpu_runtime import preload
                result["gpu_runtime"] = preload(args.gpu_runtime)
            result["baseline"] = snapshot()
            from foundry_local_sdk import Configuration, FoundryLocalManager
            args.app_data.mkdir(parents=True, exist_ok=True)
            sdk_started = time.perf_counter()
            web = None
            if not args.prepare:
                # SDK 2.1 selects its disk-only catalog when an external URL is supplied. No server is used.
                with socket.socket() as port:
                    port.bind(("127.0.0.1", 0))
                    web = Configuration.WebService(external_url=f"http://127.0.0.1:{port.getsockname()[1]}")
            FoundryLocalManager.initialize(Configuration(
                app_name="zava-discovery-benchmark",
                app_data_dir=str(args.app_data), model_cache_dir=str(args.model_cache),
                logs_dir=str(args.output.parent / "sdk-logs"), disable_nonessential_telemetry=True,
                web=web, additional_settings={"DisableRegionFallback": "true"}))
            manager = FoundryLocalManager.instance
            if args.provider == "CUDAExecutionProvider" and not any(
                    ep.is_registered and ep.name == args.provider for ep in manager.discover_eps()):
                if not (args.prepare or args.prepare_provider):
                    raise RuntimeError("CUDA provider is not registered; rerun with --prepare-provider to permit setup.")
                registration = manager.download_and_register_eps(names=[args.provider])
                if not registration.success:
                    raise RuntimeError(f"CUDA provider registration failed: {registration.status}")
            model = manager.catalog.get_model_variant(args.model)
            if model is None or model.info.runtime.execution_provider != args.provider:
                raise RuntimeError("Exact model/provider variant unavailable; no substitution.")
            result["catalog_package_mb"] = model.info.file_size_mb
            available = snapshot()["available_system_ram_bytes"] / 2**30
            required = 2.5 + max(0.7, model.info.file_size_mb / 1024 * 1.5) + max(0, (args.context_limit or 0) - 4096) / 2048
            result["preload_host_ram_gib"] = {"available": available, "estimated_minimum": required}
            if available < required:
                raise RuntimeError(f"Host RAM guard: {available:.2f} GiB available; this model needs an estimated "
                                   f"{required:.2f} GiB including headroom. No inference was attempted.")
            result["model_context_limit"] = model.context_length
            result["was_cached"] = model.is_cached
            if not model.is_cached:
                if args.context_limit:
                    raise RuntimeError("The bounded cache is not prepared. Prepare the source model and rebuild "
                                       "the app-owned view first; never download over linked weights.")
                if not args.prepare:
                    raise RuntimeError("Model is not cached; rerun with --prepare to explicitly permit download.")
                download_started = time.perf_counter()
                model.download()
                result["download_ms"] = (time.perf_counter() - download_started) * 1000
            if args.kind == "reasoning":
                model_path = Path(model.get_path())
                configs = list(model_path.rglob("genai_config.json")) if model_path.is_dir() else []
                if len(configs) != 1:
                    raise RuntimeError("Expected one generation configuration in the exact cached model folder.")
                config_bytes = configs[0].read_bytes()
                config = json.loads(config_bytes.decode("utf-8-sig"))
                maximum = config.get("search", {}).get("max_length")
                structural = config.get("model", {}).get("context_length")
                result["generation_config_sha256"] = hashlib.sha256(config_bytes).hexdigest()
                result["configured_max_length"] = maximum
                result["configured_structural_context"] = structural
                if maximum != args.context_limit or structural != args.context_limit:
                    raise RuntimeError("Both search.max_length and model.context_length must match the requested bound.")
            result["sdk_and_catalog_ms"] = (time.perf_counter() - sdk_started) * 1000
            load_started = time.perf_counter()
            model.load()
            result["load_ms"] = (time.perf_counter() - load_started) * 1000
            result["loaded_memory"] = snapshot()
            cases = json.loads((ROOT / "benchmarks" / "cases.json").read_text(encoding="utf-8"))["cases"]
            cases = cases[:args.case_limit]
            invoke = (lambda case: speech(model, case, ROOT / "benchmarks" / "audio" / (case["id"] + ".wav"))) \
                if args.kind == "speech" else (lambda case: reasoning(model, case, args.max_tokens))
            warmup = invoke(cases[0])
            result["warmup"] = {"case": cases[0]["id"], **warmup}
            for repeat in range(args.repeats):
                for case in cases:
                    record = {"case": case["id"], "repeat": repeat + 1, **invoke(case)}
                    result["records"].append(record)
                    print(json.dumps({"model": args.model, "case": case["id"], "repeat": repeat + 1,
                                      "ms": round(record["elapsed_ms"]),
                                      "quality": record["quality"]}), flush=True)
                    args.output.write_text(json.dumps(result, indent=2), encoding="utf-8")
            result["status"] = "completed"
        except Exception as error:
            # Benchmark failures remain failed rows with their diagnostic, never fabricated timings.
            result["status"] = "failed"
            result["error"] = f"{type(error).__name__}: {error}"
            result["traceback"] = traceback.format_exc()
            exit_code = 1
        finally:
            if model is not None and model.is_loaded:
                try:
                    model.unload()
                except RuntimeError as error:
                    result["unload_error"] = str(error)
                    result["status"] = "failed"
                    exit_code = 1
            result["memory"] = monitor.summary()
            result["finished_at"] = datetime.now(timezone.utc).isoformat()
            args.output.write_text(json.dumps(result, indent=2), encoding="utf-8")
    if exit_code:
        print(result.get("error", result.get("unload_error")), flush=True)
    raise SystemExit(exit_code)


if __name__ == "__main__":
    main()
