"""Measure changing host inputs, including unit conversion and Python calls."""
import argparse
import math
from pathlib import Path
from statistics import median
from time import perf_counter_ns

from cameo_native import Cameo


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("library")
    args = parser.parse_args()
    host = Cameo(args.library)
    # Each 1,000-point sweep covers 0..999 mA at 12 V. Check the analytical sum.
    expected = 12 * (999 * 1000 // 2) / 1000
    samples = []
    with host.compile(Path(__file__).with_name("watts.cameo").read_bytes(), function=True) as watts:
        for batch in range(101):
            before = host.allocated()
            start = perf_counter_ns()
            total = sum(watts(12, ma) for ma in range(1000))
            elapsed = perf_counter_ns() - start
            allocated = host.allocated() - before
            if not math.isclose(total, expected, rel_tol=0, abs_tol=1e-9):
                raise ValueError(f"Expected {expected} W sum per sweep, got {total}")
            if batch:  # discard one complete sweep for warmup
                samples.append((elapsed / 1e6, allocated / 1000))
    times, sizes = zip(*samples)
    print(f"100000 calls, median {median(times):.3f} us/call, "
          f"{median(sizes):.1f} managed B/call, sum {total:.3f} W per sweep")


if __name__ == "__main__":
    main()
