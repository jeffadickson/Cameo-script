# Profiling repeated calls to Cameo from Python

Use `run` for a fresh VM and `with cameo.compile(source) as script` when
reusing a script. Preparing once avoids repeated library setup and type
checking. It does not remove the first compilation or the allocations made
by the script itself. The [calling guide](README.md) explains lifetime and state.

## Timings

On 2026-12-15, [power.cameo](power.cameo) computed 9 W in all four modes.
The workload includes a typed function, two loads, a list, a Unicode check
and SharpUnits conversions. Medians below use five processes per mode, 50
warmups and 3,000 measured calls per process. Each process checks the first
result and the sum of all timed results. The repeated column is the median
of the five per-process means, including the host loop. Times are wall clock
with alternating order under variable workstation load. No profiling tools
were attached during timing.

| Host | Mode | Launch through first result (ms) | First evaluation (ms) | Repeated (µs) | Managed B/call | Peak MiB |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Windows Python AOT | fresh | 136.61 | 21.98 | 619.02 | 472167 | 33.86 |
| Windows Python AOT | prepared | 140.83 | 19.49 | 29.65 | 11776 | 31.64 |
| Windows .NET | fresh | 427.66 | 314.46 | 1122.48 | 470914 | 59.29 |
| Windows .NET | prepared | 395.34 | 309.17 | 49.54 | 10496 | 47.77 |
| Linux Python AOT | fresh | 51.37 | 11.54 | 686.56 | 472167 | 39.34 |
| Linux Python AOT | prepared | 51.31 | 9.35 | 32.07 | 11776 | 37.18 |
| Linux .NET | fresh | 421.18 | 390.64 | 1186.97 | 470894 | 65.36 |
| Linux .NET | prepared | 439.68 | 403.85 | 64.33 | 10496 | 57.20 |

First evaluation includes preparation but excludes file and DLL loading.
Allocation counters cover the current managed thread only. Peak memory
includes the whole process. Prepared Python means ranged from 21.3 to
30.7 µs on Windows and 25.4 to 54.4 µs on Linux. Relative to fresh Python
calls the medians improved by 20.9× and 21.4× respectively, with 97.5%
less managed allocation. The comparison measures reuse, not a universal
AOT speed advantage. In particular the .NET baseline can continue tiering
during longer runs. No improvement to isolated one-shot execution is claimed.

## Native instruction profile

Valgrind Callgrind 3.22.0 on WSL2 Linux x64, using the AOT shared library and
matching debug symbols, recorded the entire Python process. For 551 calls
(1 first, 50 warmup, 500 timed) the fresh process executed 2,197,985,209
instructions and the prepared process 224,473,131. These counts include
startup and Python. Inclusive counts overlap and do not represent wall time.

| Selected inclusive function | Instruction count |
| --- | ---: |
| Fresh Evaluation.Run | 2,056,844,804 |
| Fresh ScriptEngine.CompileBytes | 1,425,875,868 |
| Fresh ScriptEngine.CheckChunk | 1,262,300,971 |
| Fresh PreludeImage.ReadGlobal | 1,113,431,272 |
| Fresh CameoEngine.CreateHermetic | 354,824,074 |
| Fresh ScriptEngine.RunWatched | 272,704,426 |
| Prepared ScriptEngine.CompileBytes | 8,842,818 |
| Prepared Prepared.Invoke | 76,902,206 |
| Prepared SymbolicUnit.FormatFactors | 32,662,369 |
| Prepared LuaUnitsBridge.Parse | 25,389,503 |

The first profile of the prior binary (SHA-256 starting e7a4fbc2, 151 calls)
also showed checking dominating execution. The table uses the final binaries
for both modes. Repeated quantity construction and symbolic formatting remain
visible after preparation. The next experiment moved invariant literals out
of the loop without changing SharpUnits itself.

## Changing numeric arguments

[sweep.py](sweep.py) calls [watts.cameo](watts.cameo) with 12 V and 0–999 mA.
Each 1,000-point sweep must sum to 5,994 W within 1e-9 W. One warmup sweep
precedes 100 measured sweeps. With `1V` and `1mA` inside the function,
the median costs were 15.16 µs on Windows and 17.53 µs on Linux. Resolving
the two constants at module initialization reduced those to 12.01 µs and
15.40 µs in the corresponding runs. Managed allocations fell from 6,189
to 3,696 B/call. This is a different workload from the two-load table.

## Reproduction and scope

Base commit `63e861a`, implementation and tests in Git tree
`5749c5bac665e0ccec58ed317370da829be777b0` before this note.
Windows 11 x64 used Python 3.13.15 and SDK 11.0.101. Ubuntu 24.04 on WSL2
used Python 3.12.3 and SDK 11.0.100 with DOTNET_PROCESSOR_COUNT=4.
Both used Release, NuGetAudit=false, and the pinned submodules.
The opt-in host still has PureHDF IL2104/IL3053 warnings. No macOS test.

Follow the [build commands](README.md), adding
`--prepared --rounds 5 --iterations 3000` to benchmark.py. Run sweep.py
with the same library path. From the Linux repo root, using the output
directory from the build, reproduce each profile as follows.

```bash
test -d examples/native-aot && test -d "$out/native" || exit 1
for mode in fresh prepared; do
    args=()
    if [ "$mode" = prepared ]; then args=(--prepared); fi
    valgrind --tool=callgrind --callgrind-out-file="$out/$mode.callgrind" \
        python3 -B examples/native-aot/worker.py "$out/native/libCameoNative.so" \
        examples/native-aot/power.cameo "${args[@]}" 500 || exit 1
    callgrind_annotate --inclusive=yes --auto=no "$out/$mode.callgrind"
done
```

Tested binary SHA-256 values

- Windows DLL (13,003,264 bytes) `783196e840ea9db4c0735203971ac741a4159de12236797070ba6eb44ff072ce`
- Linux SO (13,684,664 bytes) `3da85b33afaeebb64a2592b385d721789b14d67b4c40ee2ee949c82f7a8ef50a`

Both binaries passed 14 Python tests, including 128 changing numeric input
pairs (seed 15122026, tolerance 1e-12 W), malformed input, wrong dimensions,
thread ownership, private closure state and recovery after step aborts.
The Windows managed ABI suite passed 20 tests with zero skips via
`dotnet test examples/native-aot/tests/Abi.Tests.csproj -c Release -m:3 --collect:"XPlat Code Coverage" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.IncludeTestAssembly=true`.
Coverlet 10.1.0 measured 86/96 lines and 95/98 branches in Evaluation.cs
and Exports.cs. Windows coverage.py measured 80/83 statements and 17/20
branches in cameo_native.py across test_native.py and the demo. No instrumented
AOT binary or benchmark harness coverage. Exceptional host failures and
some argument guards remain untested.

Stryker.NET 5.2.0 used the [isolated boundary setup](measurements.md)
with `--mutate "**/Evaluation.cs"`. Additional assertions improved the
score from 60.87% to 78.26%. The last run killed 18 mutants, with three
survivors (preamble flag and two cleanup mutations), two uncovered,
27 compile errors and no timeouts. These tests do not demonstrate cleanup
under every failure. Explicitly close prepared programs on their owner thread.
The score excludes Python, the unmanaged exports and the general runtime.
