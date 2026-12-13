# Managed allocation budgets

Use `check` to detect a regression in a named public operation. Use `trace`
separately to investigate its callers. Run from the repository root with
the repository SDK and submodules. Choose a fresh, writable artifact
directory for each trace run. Traces contain runtime metadata and should
stay local. The driver creates a temporary waveform in that directory.

```bash
test -d benchmarks/allocations && test -d examples/config && test -d tests/data || exit 1
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
export DOTNET_PROCESSOR_COUNT=4
project=benchmarks/allocations/Allocations.csproj
dotnet build "$project" -c Release || exit 1
app=benchmarks/allocations/bin/Release/net11.0/Allocations.dll
dotnet "$app" check "$out" || exit 1
dotnet "$app" measure "$out" fresh resolve
dotnet "$app" trace "$out" fresh resolve
```

Windows hosts can point the same commands at a verified run directory under
`CODEX_ARTIFACT_ROOT`. For WSL on this host the runs used a separate
directory on the mounted E drive. NuGet dependencies for profiling belong
only to this development project. Run on a managed .NET runtime with
diagnostics enabled. No production package or hosted CI settings change.

## How to read the numbers

Output columns are workload, median bytes per operation, ceiling in bytes,
and median microseconds per operation. The driver checks the result on
every call, including warm-up. Three warm-ups and a sizing call precede
five timed batches of 3–128 calls, targeting about 1 MB per batch and
limiting waveform file traffic. The median is rounded up to whole bytes.
`check` fails if an operation exceeds its limit or returns the wrong result.
Unrecognized names and missing limits fail too. `measure` reports the same
counters without enforcing the ceilings.

Budgets count **allocated managed bytes**, including any result comparison
inside the operation. They do not measure retained heap, native allocations,
file sizes, or peak RSS. The async case includes the whole process during a
joined call, so unrelated runtime activity can affect it. Other cases use
the current managed thread. Trace runs only count samples with the batch
marker on the stack. Workers without that frame are outside the attribution.
The reported wall times are diagnostic only on this shared host.

The reference is Release on WSL Ubuntu 24.04, SDK 11.0.100 and runtime
11.0.0, using four logical processors. The table uses the first pair of a baseline, candidate, candidate,
baseline sequence. Build the same driver against `e9c5f8a` and the
candidate. Use `measure` on the reference and `check` on the candidate,
running both in the same repository root with identical fixtures. The limits live in [Program.cs](Program.cs). They allow
headroom for run-to-run variation, especially for I/O, dynamic compilation
and asynchronous work. Keep them fixed when diagnosing a regression.
Review the allocation stacks, outputs and repeated measurements before
changing a limit. These are local regression thresholds for specific
fixtures, not universal bounds for larger inputs or other platforms.

| Operation | Baseline B | Candidate B | Ceiling B |
|---|---:|---:|---:|
| Tokenize | 2696 | 2000 | 2304 |
| Parse | 5456 | 4712 | 5300 |
| Format | 15272 | 13088 | 14500 |
| Check | 9848 | 8976 | 10240 |
| Failed check | 3432 | 3408 | 4000 |
| Compile bytecode | 14904 | 14032 | 16000 |
| Compile embedded program | 3384608 | 2730360 | 2900000 |
| Compile JIT function | 17472 | 17472 | 21000 |
| Hermetic startup | 261592 | 227440 | 245000 |
| Standard host startup | 415272 | 317120 | 350000 |
| Execute VM square | 128 | 128 | 160 |
| Library manifest | 1280 | 1280 | 1536 |
| Append 512 table entries | 24776 | 24776 | 26000 |
| CLI argument parsing | 336 | 336 | 416 |
| Host callback | 456 | 456 | 552 |
| Completed future | 184 | 184 | 256 |
| Async supply, delay and join | 2296 | 2296 | 4096 |
| Convert units | 2152 | 2152 | 2700 |
| Checked integer addition | 184 | 184 | 256 |
| Render Markdown report | 5488 | 5488 | 6600 |
| HDF5 scalar read | 14694 | 14694 | 19000 |
| Typed JSON decode | 33240 | 33240 | 36000 |
| Parse JSON and index origins | 215488 | 81112 | 95000 |
| Compile array schema | 17873 | 26526 | 32000 |
| Resolve parsed input | 516232 | 26304 | 30000 |
| Emit C# template | 3060464 | 2506440 | 2700000 |
| Emit JavaScript template | 3051840 | 2497920 | 2700000 |
| Fresh acquisition | 15032 | 14728 | 17000 |
| Layered acquisition | 16056 | 16160 | 20000 |
| Compile template | 3031872 | 2477952 | 2650000 |
| Fresh parse + resolve + render | 784800 | 160871 | 180000 |
| Repeated projection | 11072 | 11072 | 12500 |
| Expression VM render | 338376 | 304224 | 320000 |
| Schedule and drain 128 events | 6360 | 6360 | 7400 |
| Parse circuit netlist | 9416 | 9416 | 11000 |
| Write FST, read signal metadata | 17656 | 17656 | 21000 |
| LSP initialize, shutdown and exit | 11264 | 11216 | 14000 |

The array cases use 512 register names. The fresh case includes exact
text comparison. The compiler cases use a small square function, so fixed
declaration costs dominate. The compiler's managed allocations do not run
on the embedded device. Keep the native zero-heap, symbol and static-data
checks in `embed/cameo_embed/run.sh`. CLI parsing excludes process launch.
The optional external RegForge host, Rust reference parser, browser runtime
and external services are outside this managed suite.

## Profile findings

[Profile.cs](Profile.cs) uses the
[.NET diagnostics client](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/diagnostics-client-library)
and [TraceEvent](https://github.com/microsoft/perfview/blob/main/documentation/TraceEvent/TraceEventProgrammersGuide.md).
A new EventPipe session captures verbose GC allocation ticks for each named
operation. Read the raw nettrace and ETLX with a compatible viewer for
full call chains. The summary groups by allocated type and the nearest
two Cameo or Json.Schema frames. Counts are samples, not exact object
counts or fractions of the heap. A missing stack sample or dropped event
fails that trace. A first short VM run yielded no attributed samples.
Increasing the small-operation cap gave 240 ticks with no lost events.

* In hermetic startup, Table.Rehash entry arrays accounted for 95 of 262
  baseline ticks and 41 of 261 after reserving module and global capacity.
  Observed global counts were 105 and 125, with 494 and 679 worker lookup
  entries in the two host profiles. Tables still grow on demand.
* Template compilation showed declaration token copies, per-name lists
  and capturing resolver closures. Built-in declarations now borrow token
  lists until mutation, size common names and signatures directly and
  resolve type lists without per-call closure objects. Checked syntax and
  type graphs remain private. Rebuilding those graphs still dominates
  compilation. Reuse compiled programs for stable templates.
* Per-scalar payload buffers and JsonValueOfElement wrappers appeared
  under ConfigSource.Parse. A location scan now precedes one lazy JSON
  document. After that change, the origin index dominated the input trace.
  A bounded estimate after 32 entries lowered this fixture from 112488
  to 81112 bytes, preserving duplicate diagnostics and byte columns.
* Json.Schema nested evaluation objects and iterators dominated array
  resolution. Compiled plans check only type-only string, boolean and null
  items directly, then run the remaining schema. Failures use the full
  validator. This adds about 8.6 KB to array plan construction. It avoids
  repeating that work per element. The final fresh trace still samples
  origin storage and projection strings. The projection output itself,
  public source locations and caller-owned mutable inputs remain intact.
* Table append growth accounted for 254 of 258 samples in the collection
  workload. That case deliberately starts without a size hint. When the
  length is known, use a capacity constructor. A blanket reserve on tiny
  tables would increase memory elsewhere.

## Verification

Candidate source tree `ca0953006e06c74ee6c1493f8a44eb41a0205ff1` before
the last evidence update. All 37 budgets passed. A temporary MSBuild overlay
lowering the lexer ceiling to 1 B produced exit 1 with a 1999 B overrun.
Restoring the real 2304 B limit passed. These development-only changes
use Microsoft.Diagnostics.NETCore.Client 0.2.510501 and TraceEvent 3.1.21.
The tracing tool uses runtime diagnostics and was run as managed code.

The focused Linux run passed 178 tests, with zero skips and failures.
CsCheck seed `0000KOIPe0C6` included 256 primitive-array comparisons
against one-shot resolution plus 256 seeded document cases and existing
128-case pointer, truncation and duplicate-name checks. Replay after a
Release build from the repository root with a verified output directory.

```bash
test -d tests/Cameo.Tests && test -d "$out" || exit 1
dotnet test tests/Cameo.Tests/Cameo.Tests.csproj -c Release --no-build --no-restore -m:2 \
  --filter "FullyQualifiedName~AllocationRegressionTests|FullyQualifiedName~CompiledConfigTests|FullyQualifiedName~ConfigTests|FullyQualifiedName~TemplateEngineTests|FullyQualifiedName~JitTests|FullyQualifiedName~CameoEmbedTests|FullyQualifiedName~CameoGoAndEmbedPolishTests" \
  --collect:"XPlat Code Coverage" --results-directory "$out/coverage"
```

Coverlet Cobertura entries across the changed source files, including
untouched methods within those files. These are focused class-line and
branch counts. Benchmark code and native code are outside this scope.

| Group | Lines | Branches |
|---|---:|---:|
| Configuration | 238/252 | 435/531 |
| Lexer, Parser and Ast | 1335/2018 | 1411/2355 |
| TypeChecker.cs | 798/1202 | 871/1770 |
| Table.cs | 188/268 | 148/276 |
| Nine standard library files | 1574/4206 | 358/2741 |

On both candidate launches fresh rendering allocated 160871 B versus
784800 B. Median times were 1.39 and 2.09 ms versus 5.93 and 6.63 ms.
Both layered acquisitions cost 104 B more than baseline. The small LSP
difference disappeared in the second pair. No general speed claim follows
from these wall times. Initial profiles were collected separately from the
paired measurements.

The first full run had a 150 ms watchdog recovery timeout in LimitsTests.
All 16 watchdog cases passed in three isolated repeats without a timeout
change. The initial Stryker.NET run on the compiled schema killed 5 of 11
tested mutations. The survivors prompted additional single-field negative
cases and comparisons against the full evaluator on 512-element arrays
with optional fields absent.
