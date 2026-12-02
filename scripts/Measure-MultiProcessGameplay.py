#!/usr/bin/env python3
"""Run the normal full-world fixture concurrently in isolated local processes."""

import argparse
import datetime
import json
import os
import pathlib
import subprocess


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server-root", type=pathlib.Path, required=True)
    parser.add_argument("--world", type=pathlib.Path, required=True)
    parser.add_argument("--plugin", type=pathlib.Path, required=True)
    parser.add_argument("--output", type=pathlib.Path, required=True)
    parser.add_argument("--processes", type=int, default=3, choices=range(2, 5))
    parser.add_argument("--players-per-process", type=int, default=85, choices=range(1, 256))
    parser.add_argument("--ticks", type=int, default=600)
    args = parser.parse_args()
    if args.ticks < 120 or args.ticks > 3600 or args.ticks % 120:
        parser.error("--ticks must be a multiple of 120 in [120, 3600]")
    root = args.output.resolve()
    root.mkdir(exist_ok=False)
    script = pathlib.Path(__file__).resolve().with_name("Measure-MixedGameplay.ps1")
    shell = ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass"] if os.name == "nt" else ["pwsh", "-NoProfile"]
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    workers = []
    try:
        for index in range(args.processes):
            output = root / f"world-{index}"
            log = (root / f"world-{index}.log").open("wb")
            process = subprocess.Popen(
                [*shell, "-File", str(script), "-ServerRoot", str(args.server_root.resolve(strict=True)),
                 "-WorldFile", str(args.world.resolve(strict=True)), "-OutputDirectory", str(output),
                 "-BenchmarkPlugin", str(args.plugin.resolve(strict=True)), "-Ticks", str(args.ticks),
                 "-PlayerCount", str(args.players_per_process), "-Modes", "optimized",
                 "-TransportModes", "ordered", "-ServerTransportDefaults", "-FullWorld", "-TimeoutSeconds", "180"],
                stdout=log, stderr=subprocess.STDOUT, creationflags=flags)
            workers.append((process, log, output))
        reports = []
        for process, _, output in workers:
            # The owned runner has its own timeout and finally block to stop
            # its disposable server. No unrelated process is interrupted.
            if process.wait() != 0:
                raise RuntimeError(f"Process fixture failed: {output}")
            files = list(output.rglob("fullworld-optimized.json"))
            if len(files) != 1:
                raise RuntimeError(f"Missing or ambiguous result: {output}")
            report = json.loads(files[0].read_text(encoding="utf-8-sig"))
            if (report["VerifiedWorldUpdates"] != args.ticks or
                    report["Players"] != args.players_per_process or
                    not report["Loopback"]["PayloadHashVerified"]):
                raise RuntimeError(f"Incomplete native or transport qualification: {output}")
            reports.append(report)
        starts = [datetime.datetime.fromisoformat(r["MeasurementStartedUtc"]) for r in reports]
        ends = [datetime.datetime.fromisoformat(r["MeasurementFinishedUtc"]) for r in reports]
        overlap = max(0, (min(ends) - max(starts)).total_seconds() * 1000)
        if overlap < 0.5 * min(r["WallMs"] for r in reports):
            raise RuntimeError("Less than half of the measured windows overlapped.")
        result = {
            "Processes": args.processes,
            "PlayersTotal": args.players_per_process * args.processes,
            "OverlappingMeasurementMs": overlap,
            "TotalCpuMs": sum(r["CpuMs"] for r in reports),
            "TotalAllocatedBytes": sum(r["AllocatedBytes"] for r in reports),
            "TotalGcPauseMs": sum(r["GcPauseMs"] for r in reports),
            "SummedPrivateBytesSamples": sum(r["PrivateBytes"] for r in reports),
            "SummedWorkingSetBytesSamples": sum(r["WorkingSetBytes"] for r in reports),
            "TotalBusyBudgetOverruns": sum(r["BusyOverruns"] for r in reports),
            "WorstProcessP99Ms": max(r["Busy"]["P99Ms"] for r in reports),
            "Worlds": reports,
        }
        (root / "multiprocess.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
        print(json.dumps({k: v for k, v in result.items() if k != "Worlds"}, indent=2))
    finally:
        # Let any remaining owned runners perform their normal cleanup, even
        # if another member failed; all have bounded native readiness/result timeouts.
        for process, log, _ in workers:
            process.wait()
            log.close()


if __name__ == "__main__":
    main()
