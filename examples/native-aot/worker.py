"""Single-process measurement worker. The parent measures launch through first output."""
import sys
import time
from pathlib import Path

from cameo_native import Cameo


def peak_bytes():
    """Maximum resident set of this Python process including the native VM."""
    if sys.platform == "win32":
        import ctypes as ct

        class Counters(ct.Structure):
            _fields_ = [("size", ct.c_uint32), ("faults", ct.c_uint32),
                        ("peak", ct.c_size_t), ("rest", ct.c_size_t * 7)]

        counters = Counters()
        handle = ct.windll.kernel32.GetCurrentProcess
        handle.restype = ct.c_void_p
        if not ct.windll.psapi.GetProcessMemoryInfo(ct.c_void_p(handle()), ct.byref(counters),
                                                   ct.sizeof(counters)):
            raise ct.WinError()
        return counters.peak
    import resource
    return resource.getrusage(resource.RUSAGE_SELF).ru_maxrss * (1 if sys.platform == "darwin" else 1024)


if __name__ == "__main__":
    library, script, *options, count = sys.argv[1:]
    iterations = int(count)
    source = Path(script).read_bytes()
    # Include the shared-library load in launch latency, outside first evaluation.
    cameo = Cameo(library)
    start = time.perf_counter_ns()
    program = cameo.compile(source) if "--prepared" in options else None
    first = program() if program else cameo.run(source)
    print(first, (time.perf_counter_ns() - start) / 1e6, flush=True)
    if iterations:
        for _ in range(50):
            program() if program else cameo.run(source)
        total = 0.0
        before = cameo.allocated()
        start = time.perf_counter_ns()
        for _ in range(iterations):
            total += program() if program else cameo.run(source)
        elapsed = time.perf_counter_ns() - start
        allocated = cameo.allocated() - before
        print(total, elapsed / iterations / 1e3, allocated / iterations, peak_bytes())
    if program:
        program.close()
