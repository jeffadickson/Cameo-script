"""Compare real Python/ctypes and managed console entry points with identical checked source."""
import argparse
import json
import platform
import statistics
import subprocess
import sys
import time
from pathlib import Path


def sample(command, iterations):
    """Wait for the flushed first result separately from the warmed loop."""
    start = time.perf_counter_ns()
    with subprocess.Popen([*command, str(iterations)], stdout=subprocess.PIPE, text=True) as child:
        line = child.stdout.readline()
        launch_ms = (time.perf_counter_ns() - start) / 1e6
        rest, _ = child.communicate(timeout=120)
        if child.returncode:
            raise RuntimeError(f"{command} exited with {child.returncode}")
    result, first_ms = map(float, line.split())
    total, warm_us, allocated, peak = map(float, rest.split())
    if result != 9.0 or total != 9.0 * iterations:
        raise ValueError(f"Expected 9 W per call, got {result}, total {total}")
    return dict(launch_ms=launch_ms, first_ms=first_ms, warm_us=warm_us,
                managed_bytes_per_call=allocated, peak_mib=peak / 2**20)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library", type=Path)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("--prepared", action="store_true",
                        help="also run both hosts with one checked program per process")
    parser.add_argument("--rounds", type=int, default=7)
    parser.add_argument("--iterations", type=int, default=500)
    args = parser.parse_args()
    if min(args.rounds, args.iterations) < 1:
        parser.error("positive rounds and iterations required")
    root = Path(__file__).resolve().parent
    script = root / "power.cameo"
    commands = {
        "python_aot": [sys.executable, "-B", root / "worker.py", args.library, script],
        "managed": ["dotnet", args.baseline, script],
    }
    if args.prepared:
        commands.update({name + "_prepared": [*command, "--prepared"]
                         for name, command in list(commands.items())})
    samples = {name: [] for name in commands}
    for trial in range(args.rounds):
        # Reverse the order on alternating rounds to spread cache and load effects.
        for name in (reversed(commands) if trial % 2 else commands):
            samples[name].append(sample(commands[name], args.iterations))
    medians = {name: {key: statistics.median(row[key] for row in rows)
                      for key in rows[0]} for name, rows in samples.items()}
    print(json.dumps(dict(platform=platform.platform(), python=platform.python_version(),
                          rounds=args.rounds, iterations=args.iterations, watts=9,
                          library_bytes=args.library.stat().st_size,
                          median=medians, samples=samples), indent=2))


if __name__ == "__main__":
    main()
