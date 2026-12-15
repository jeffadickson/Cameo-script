# Native AOT measurements for CAMEO-AOT-001

Tested on 2026-12-15. The draft requirement covers a trusted single-number
Python host. The final focused test tree was
`72ff86ebd60cadd2f962dbbbf159c0d193df7f86` on base `ff70411`, before this
evidence note. The benchmark used the same implementation and fixture.
The enum and diagnostic boundary tests were strengthened after measurement. SharpUnits was
`ffac95c530666933dfedba25deb2d4949b21513c`, SharpSafeNumerics
`520b5074461a4dfc28ed073e956f8bdc7995cb76`.

## Findings

Python called the native library through CPython ctypes on Windows 11 x64
(Python 3.13.15, SDK 11.0.101) and Ubuntu 24.04 x64 in WSL2 (Python 3.12.3,
SDK 11.0.100). This approach reuses the C# parser, static checker, VM and
SharpUnits. It avoids installing a Python CLR bridge. The existing C++ static
profile accepts a narrower language and excludes SharpUnits. The native
library ships a runtime and garbage collector. No zero-heap claim is implied.

Both hosts evaluated [power.cameo](power.cameo) as
12 V × (0.250 A + 0.500 A) = 9 W. The benchmark checks the first result
and the sum over every timed loop. Run the [build and benchmark commands](README.md)
with default arguments, then append `--rounds 3 --iterations 5000` to each
benchmark invocation. Each launch evaluates UTF-8 bytes from the same file.
The Python host includes ctypes marshaling and a 4 KiB diagnostics buffer.
The managed console calls the same Evaluation.Run directly. Processes alternate
order, use default runtime optimizations and perform 50 warmups after first
output. Filesystem caches were not flushed. These are local wall-clock
measurements under variable workstation load.

### Short scripts and startup

Medians over seven processes per row, 500 measured calls per process.
Launch runs from process creation to the first flushed result. First evaluation
starts inside the host after source loading, after CDLL loading for Python.
It is included in launch. Warm time is the median of per-process loop means.
Peak is process high-water resident memory at loop end, including the host.

| Platform and host | Launch ms | First evaluation ms | Warm µs/call | Peak MiB | Managed B/call |
| --- | ---: | ---: | ---: | ---: | ---: |
| Windows Python AOT | 152.28 | 21.61 | 648 | 33.41 | 472171 |
| Windows managed | 486.51 | 379.46 | 2192 | 55.63 | 470914 |
| Linux Python AOT | 43.28 | 9.44 | 700 | 39.24 | 472171 |
| Linux managed | 435.39 | 400.61 | 2544 | 61.66 | 470914 |

Managed allocation counts come from GC.GetAllocatedBytesForCurrentThread.
They exclude Python allocations, unmanaged memory and other threads. Native AOT
showed lower process peaks here with essentially unchanged managed allocation
per fresh evaluation. Launch samples varied, particularly the Windows managed
host (437–2095 ms).

### Longer loops

Three fresh processes per row, 5,000 measured calls each. The managed host
improved substantially over the short loops. Use these results for repeated
work. They still include a fresh engine and compilation on every call.

| Platform and host | Median µs/call | Range µs/call | Peak MiB |
| --- | ---: | ---: | ---: |
| Windows Python AOT | 711 | 611–887 | 33.49 |
| Windows managed | 1019 | 766–1096 | 64.76 |
| Linux Python AOT | 685 | 633–716 | 39.23 |
| Linux managed | 954 | 940–1238 | 69.97 |

The Windows ranges overlap. The experiment compares end-to-end hosts and
cannot isolate a compiler speedup or predict cached-bytecode throughput.

### Footprint

| Platform | Native shared library bytes | Framework-dependent managed publish bytes |
| --- | ---: | ---: |
| Windows | 12989952 | 6546835 |
| Linux | 13676216 | 6502801 |

The native column counts the one loadable library. The managed column sums
the published directory excluding PDB and XML files and requires a separately
installed runtime. Neither column includes Python, build tools or debug symbols.

SHA-256 for the tested native artifacts

- Windows `c81058c90acd52c902ada4e51596d2129676d4544c1397e24f427a437d11b661`
- Linux `e7a4fbc2b33397330fa8414e0247b849aa9da088337ec9c489a243706a86656b`

## Verification

Each published library passed eight Python tests with zero skips. The two
standalone demos returned 3 W. Linux repeated these checks with DOTNET_ROOT
unset and PATH limited to /usr/bin and /bin. The Linux library linked libc,
libm and the platform loader. Python tests include 64 generated SI products
(seed 12152026, absolute tolerance 1e-11 W), a 10 µs RC check (tolerance
1e-17 s), 64 malformed byte streams (seed 12152027), invalid dimensions,
step abort, UTF-8 buffer limits, recovery, records and enums. The initial
Windows build failed the record test with a missing schema argument.
Replacing reflection-based JSON string serialization fixed it and removed
eight IL2026/IL3050 warnings. PureHDF still gives IL2104 and IL3053.

Windows managed ABI checks used the same C# boundary sources and
`dotnet test examples/native-aot/tests/Abi.Tests.csproj -c Release -m:3 --collect:"XPlat Code Coverage" --results-directory "$out/coverage4" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.IncludeTestAssembly=true`
with an existing writable output root. Twelve passed, zero failed or skipped.
Coverlet 10.1.0 measured 28/34 lines and 29/32 branches across Evaluation
and Exports, plus 5/5 changed executable lines and 1/2 branches in the type
checker. Unexpected host exceptions, exit and fallback paths lack coverage.
Windows coverage.py 7.17.0 across test_native.py and the direct demo
(`coverage run --branch` followed by `coverage run -a --branch`) measured
32/33 statements and 9/10 branches in cameo_native.py. No binary AOT,
benchmark harness or macOS coverage was collected.

Stryker.NET 5.2.0 tested the two boundary sources in a disposable Windows
library referencing the managed publish DLLs. The scratch net11.0 library
used unsafe code, nullable types, implicit usings and InternalsVisibleTo
for Abi.Tests. The test project replaced its linked sources and Cameo
reference with a reference to that library. From the checked scratch test
directory the command was `dotnet stryker --project Boundary.csproj
--configuration Release --concurrency 2 --reporter JSON --reporter progress
--output "$out/stryker-last"`. The first run killed 18 of 24 tested mutants.
After adding empty-input, terminator and Unicode truncation assertions the
final result was 23 killed, one survived, four uncovered, two compile errors,
seven ignored, no timeouts or run errors (82.14%). Changing the UTF-8
preamble flag survived. This code only decodes source and never requests
an encoding preamble. No mutation score is claimed for the whole runtime.

On Linux the initial suite exposed a missing StrictDoc source path for
the new example. After registering it, `bash check.sh` passed on tree
`1c8852c804617f1511acad77015ecc4d30429862` (before the final standalone
truncation test). The 1,624 managed tests passed with no failures or skips.
Example checks, C++ static audits, NexRT header parity, both Rust differential
tests, StrictDoc 0.33.1 export and VS Code checks passed. The separate native
build and focused suites above are opt-in. The Linux gate used LF archives
of the repository and submodules, NEXRT_DIR pointing to the include tree
exported from RTOS `1ff954af68c3331c1ed02c774c765db4c720cbde`,
NEXRT_CXX=g++-14, DOTNET_PROCESSOR_COUNT=4, NuGetAudit=false and
CsCheck_Seed=0000KOIPe0C6. Pre-existing C# documentation and test analyzer
warnings remain. No CI was dispatched.
