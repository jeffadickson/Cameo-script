# Reliability and reporting verification

Each numbered entry tracks CAMEO-RR-NNN at the commit introducing it.
Requirements remain draft pending acceptance. Reproduce from the repository
root using .NET SDK 11.0.100 and `NEXRT_DIR=../rtos ./check.sh` on Linux.
Local verification used an isolated WSL snapshot with the same adjacent
NexRT checkout supplied by absolute path and StrictDoc 0.33.1. Full checks
include examples, C++20, Rust, StrictDoc and editor tests where installed.
Windows targeted runs use `dotnet test tests/Cameo.Tests -c Release --no-restore --collect "XPlat Code Coverage" --filter FullyQualifiedName~NAME`.
Coverage percentages below are whole instrumented assembly totals (line,
branch) for those filters. Coverlet cannot measure Cameo script branches.

## 001

NativeNestingIsBounded crashed the Windows host before the change and
with stack probes alone. With probes and a default depth of 64 it passed
1/1 both plain and instrumented (9.67%, 3.97%). Five callback paths check
recovery. A configured lower limit of 20 is still honored. Host stack sizes
vary. Embedders raising the limit must qualify their stacks.

Linux check.sh passed 1421 tests, 29 examples, native audits including RV32IM,
two Rust tests, StrictDoc and editor checks. For steps 1 and 2 the local CXX
wrapper selects GCC 14 with -std=c++23 only for nexrt_compat_probe.cpp.
First attempt found a separate CSV property failure (seed 8IkKL4pYQqn3).

## 002

CameoCommandTests passed 38/38 on Windows (17.93%, 10.19%). All three new
tests failed before binding was shared. Cases cover Unicode, spaces,
hermetic eval, ordinary eval and line mode with an input file.

## 003

CameoEmbedTests passed 12/12 on Windows with MSYS2 UCRT64 g++ 16.2.0
on PATH (24.03%, 16.58%). The old Linux ELF remained in the build root.
After adding a differential subdirectory, all 12 passed again alongside
LimitsTests and JitTests in the combined Windows check described in 004.
The WSL integration probe uses NEXRT_CXX=g++-14 from this step onward.

## 004

LimitsTests passed 44/44 on Windows. The combined filter
FullyQualifiedName~LimitsTests|FullyQualifiedName~CameoEmbedTests|FullyQualifiedName~JitTests
passed 116/116 with Coverlet (31.53%, 22.27%). The new subtraction case
checks reassociation and aliasing. Only pure parsing retries once on a 2 MiB
thread when the host stack probe refuses further recursion. Logical levels
remain capped at 200. Macro expansion stays on the original thread.

## 005

ReportTests plus CsvKeepsSingleEmptyCell and Fuzz_CsvRoundTrip_ArbitraryCells
passed 3/3, Windows Coverlet 20.56%, 14.56%, CsCheck_Seed=8IkKL4pYQqn3.
A single empty field reduced the previous CSV failure to zero decoded rows
instead of one. Quote only the otherwise blank record. Report examples
exercise 235/253 module line numbers. Use dotnet test tests/Cameo.Tests
-c Release --filter FullyQualifiedName~ReportTests --logger "console;verbosity=detailed".
These counts use distinct positive line numbers in compiled bytecode,
including generated returns. They are conservative debugger observations,
not branch coverage. check.sh also executes strict, hermetic and JIT modes.

## 006

ReportTests passed 1/1 on Windows with 272/292 module line numbers observed.
The library regression script passed strict, hermetic and JIT checks.
Snapshot equality, mutable input aliases, reuse and 1000 appends exercised.

## 007

ReportTests passed 1/1 on Windows with 310/334 module line numbers observed.
The library regression script passed strict, hermetic and JIT checks.
Cases include a nested triple fence, injected language newline, empty and uneven rows, pipes, carriage returns and levels 0 and 7.

## 008

ReportTests passed 1/1 on Windows with 314/338 module line numbers observed.
The library regression script passed strict, hermetic and JIT checks.
A rejecting sink received only one call. All four buffer comparisons passed.

## 009

ReportTests passed 1/1 on Windows with 342/372 module line numbers observed.
The library regression script passed strict, hermetic and JIT checks.
Threshold equality, a failure concealed by rounding, and reversed bounds are covered.

## 010

ReportTests passed 1/1 on Windows with 408/447 module line numbers observed.
The library regression script passed strict, hermetic and JIT checks.
Inspected an Edge screenshot of negative, zero and positive bars and a flat zero line. Parsed the bar SVG as XML. Mismatched counts are rejected.

## 011

ReportTests passed 1/1 on Windows with 505/556 module line numbers observed.
The library regression script passed strict, hermetic and JIT checks.
Tested nested sections, typed baseline round trips, missing and duplicate names, opposite direction, different units and four theme paths.

## 012

Linux NEXRT_DIR=../rtos ./check.sh passed the full 1426-test suite (0 skips),
29 examples, the new tool checks, native host and RV32IM probes, NexRT parity,
two Rust differential tests, StrictDoc and editor checks. ARM cross-compiler
unavailable. Standalone CLI checks produced HTML for 12 real cases and
performance results, inspected in headless Edge. The CLI exit status matrix
covered success, failure and invalid evidence. No timing is a golden file.

Windows dotnet test Cameo.slnx -c Release --no-build --collect "XPlat Code Coverage"
--logger "console;verbosity=detailed" ran concurrently with Linux checks.
1420 passed, six failed (three process-policy, one host scheduler and two
network tests). Aggregate Coverlet 10.1.0 measured 31543/45350 lines (69.55%)
and 23470/40484 branches (57.97%) on that run. ReportTests recorded 505/556 bytecode-mapped lines in
report.cameo. Entry scripts and script branches have no line instrumentation.

Hermetic fuzz cases use math.rng(20261212) for 64 mixed control character,
Unicode, escape, padding and nested fence trials. Five independent local
source substitutions were tried one at a time against report-tests.cameo.
Changing > to >= for the maximum and reversing the percent-unit test initially
survived. Adding exact equality and 2 pp checks caught both. Dropping the
extra fence tick, inverting writer rejection and swapping improved/regressed
were also detected. All five repeat probes failed as intended.

Separate Windows Stryker.NET 5.2.0 trial in a disposable copy during step 007
used -p Cameo.Runtime.csproj -m '**/TextToolsLib.cs{194..194}{246..246}'
--test-case-filter 'FullyQualifiedName~CsvKeepsSingleEmptyCell|FullyQualifiedName~Fuzz_CsvRoundTrip_ArbitraryCells'
-c 2 --configuration Release -r Json -r ClearText. Of 43643 candidates,
37455 were filtered and 6188 excluded for compilation or injection errors.
Zero ran. No .NET mutation score is available.

The separate uninstrumented Windows rerun of dotnet test Cameo.slnx -c
Release --no-build passed 1426/1426 with no skips in 70 seconds. Both
instrumentation and concurrent workload differed. The timeout cause has
not been isolated.

## 013

CameoCommandTests passed 39/39, 18.98% lines and 11.23% branches.
ProfileCapturesTieringWithoutChangingProgramOutput checks 75 calls, automatic tier on/off and disabled collection. Use `cameo run --profile --jit file.cameo` for one JSON record on stderr. Time covers TryRunFile including compilation and loading. Bytes include collector overhead, exclude other threads and native memory. Growth counts push resizes. Counts exclude explicit jit.compile, native calls and frame reuse. Compile time includes automatic eligibility and emission, not CLR native code generation. No new dependencies. See [elapsed time](https://learn.microsoft.com/dotnet/api/system.diagnostics.stopwatch.getelapsedtime) and [thread allocation](https://learn.microsoft.com/dotnet/api/system.gc.getallocatedbytesforcurrentthread).

## 014

CameoSyntaxTests passed 36/36, 17.46% lines and 10.40% branches. The alias/side-effect test failed before lowering. Malformed, scalar and wrong-element spreads are rejected. Rust treats balanced lists as opaque nodes. The compiler uses existing List.new, push and extend operations. The normal + operator retains its copies because alias escape through calls prevents a general ownership assumption.
Windows Release, one process per case, run --profile, 50 repetitions combining four references to one frozen 0-based range list. Each checked length and last element. For 10/250/1000/10000 source items, spread allocated 5063040/7097160/13402832/89242416 owner bytes vs chained + at 5112760/7698192/15816208/113272176. Logical source copies per repetition were 4n vs 9n excluding capacity growth. Preallocated nested push at 10000 used 53360088 bytes. Timings at 10000 were 290/221/772 ms respectively including startup, insufficient for a speedup claim.

## 015

Jit and MaxSteps filters passed 130/130, 25.30% lines and 18.02% branches. Includes the repository CsCheck seed (600 arithmetic programs), callback, vararg, timeout, recovery and budget checks.
Windows Release run --profile examples/profile-kernel.cameo, alternating --jit/default three times. Baseline e32e628 vs this change including spread. All 12 outputs were 5000150000. Automatic tier entries were 99951 inc and 51 fill. Median owner bytes fell from 65552304 to 26464208 with JIT. Default remained 7398264. Elapsed medians rose from 464 to 570 ms JIT and 296 to 492 ms default while other builds ran. This is an allocation improvement only. Callback argument and result arrays remain.

## 016

SnapshotTests and FunctionalCoreTests passed 15/15, 26.06% lines and 18.17% branches. Includes shared children, list cycle, rejected write and executable field, and nested record method access. Record type metadata remains shared. Worker transfer can copy executable state and map globals, so is unsuitable for frozen data. A Windows Release 150 ms test.bench sample on a frozen list of integers 0..999 measured 2720 ns/op for another freeze and 24461 ns/op for snapshot. No cache added because an immutable wrapper can contain mutable children.

## 017

PresentationTests and Interpolat filters passed 9/9, 17.64% lines and 9.99% branches, including 60 grouping/malformed pairs with CsCheck seed 0000KOIPe0C6. Checked fr-FR, integer precision, rounding rollover, doubled braces, raw backslashes, mixed tabs, whitespace and dynamic formatting. Rust differential corpus covers simple holes and spread, nested constructs may still be opaque. VS Code recognizes the suffix. Includes a nullable annotation correction for the JIT unwind loop.

## 018

ReportTests 2/2, 22.49% lines and 16.63% branches. Debugger line tables measured 520/568 report and 15/18 presentation executable lines across 29-report-generation, report-tests and presentation-tests. Strict hermetic and JIT runs cover malformed JSON, null, false, rejected writes, normal encoding, explicit and structural satisfaction and failed section attachment. Validation buffers one complete JSON value. A destination can still fail after receiving bytes. No implicit custom dispatch or special document grammar.

## 019

PreludeIsolationTests 2/2, 14.42% lines and 6.64% branches. Windows uninstrumented Release filter, before and after with 12 parallel initializations (degree three) and 20 sequential fresh engines running a checked list. Mean owner bytes 5225890 to 3096416 and mean elapsed 29.60 to 12.05 ms. Concurrent load makes those timings indicative only. MeasureRepeatedEngineStartup alone after change measured 5746728 bytes and 830 ms first, 3096417 bytes and 11.87 ms warm. The cache retains assembly tokens until unload. No single-process cold speedup claimed.
Fresh run --hermetic entry.cameo importing mid importing leaf returned 1 then 2, rejected a malformed leaf at exit 1 and recovered to 3 after repair. Existing engines still memoize module identity. Fresh engines are required for reload. Sharing mutable checked ASTs, prototypes, JIT metadata or loaded values would require transitive content, language version, host declarations, capability and profile isolation. No cross-engine script cache added.

## 020

ReportTests 3/3, 23.97% lines and 17.77% branches. Debugger lines 74/76 cookbook, 520/568 report and 15/18 presentation. Five one-at-a-time script mutations run --hermetic in isolated copies were detected. Replace snapshot with identity, ready mask 4 with 1, division with multiplication, 2kOhm with 3kOhm and tail accumulation with overwrite. The division mutant initially survived the script alone, prompting a direct 3/4 assertion. This was a focused manual check, not a Stryker score.
Windows list-bench.cameo completed in both modes. At 10000 items, repeated +, push and reserved push measured 197.08/1.37/1.21 ms default and 234.32/4.84/3.23 ms automatic JIT requested. Concatenation had one iteration per mode. These are illustrative samples.

## 021

Documentation spans README, authoring, language, spec-v1, cookbook, proposal gallery, report, JIT, typed errors, embedding, static target, editor and repository verification instructions. The new README, multiline and builder snippets passed check --strict and run --hermetic alongside the example modules. With SharpUnits ffac95c, the RC fixture exercises default interpolation, tostring and quantity.format("eng:F2") with expected 10.00 µs. No SharpUnits change.
At b9cd494 the full Windows Release suite passed 1446/1446 with no skips using dotnet test Cameo.slnx -c Release --no-build --collect "XPlat Code Coverage" --logger "console;verbosity=detailed" (MSYS2 UCRT64 g++ 16.2). Coverlet reported 31877/45645 lines (69.83%) and 23756/40732 branches (58.32%). This predates the documentation and RC recipe correction. The final Linux gate exercises the revised script. Coverlet does not measure Cameo, C++, Rust or editor branches. No full .NET mutation score, physical target run, Cortex-M3 build or proof is claimed. Requirements remain draft.

| Change | Introducing revision | Linux managed passes |
|---|---|---:|
| 013 profile | e32e628 | 1427 |
| 014 spread | e99b760 | 1431 |
| 015 JIT | 8e7c947 | 1432 |
| 016 snapshot | 3c6c565 | 1435 |
| 017 formatting | e70abf8 | 1442 |
| 018 presentation | 37e907c | 1443 |
| 019 prelude | f97dd21 | 1445 |
| 020 cookbook | b9cd494 | 1446 |

## 022

Windows Release filter FullyQualifiedName~Future|FullyQualifiedName~CameoAwaitDeadlineTests passed 118/118 with 23.12% lines and 15.15% branches. Five of the first seven tests failed before implementation. Includes CsCheck seed 0000KOIPe0C6, 60 reverse-completion cases, malformed arguments, false successes, cancellation, delayed and immediate results, checker errors and aliases. Existing scheduler, callback and deadline paths are reused. No extra future or scheduler turn is required to wrap a ready result. Examples 04, 08 and 12 retain their output.

## 023

At 02bf3a5 the first async gate passed 1456 managed tests and 29 numbered examples. The new scope initially failed checking with an unknown member. Reuse the existing TaskScope scheduler and context, with private completion tracking for joinAll. The ordinary and JIT runs of example 30 match its four-line golden. The cookbook preview passed strict checking and printed Report for Timing.
Windows filter FullyQualifiedName~ReportTests|FullyQualifiedName~JoinedScopeTests|FullyQualifiedName~TaskScope|FullyQualifiedName~FutureErgonomicsTests passed 20/20, 27.06% lines and 19.11% branches across instrumented assemblies. The debugger observed 41/45 bytecode-mapped lines for example 30 in sandboxed mode. Script branches are unmeasured.
Isolated WSL Release dotnet test tests/Cameo.Tests -c Release --no-restore --filter "FullyQualifiedName~JoinedScopeTests|FullyQualifiedName~FutureErgonomicsTests" passed 15/15 on the control. Each manual mutant produced 14 passes and one failure. Reversing list assembly in FutureLib exposed [3,1] instead of [1,3] after four shrinks, CsCheck replay 15MLr9H-h7c1. Reading only the public handle in ContextLib failed SettlingAnExposedHandleCannotConcealALateFailure. These are two targeted probes, not a Stryker score. Additional checks cover invalid arguments, deadlock, pre-cancellation, nested spawn, typed propagation and cooperative suspension. No guarantee of external work termination.

### Library work · worker and static audit regressions

During CAMEO-RR-028 verification, the worker counter sometimes read one
after every result was available. Future publication now follows worker
deregistration. The worker queue test checks that ordering. A concurrency
test also failed at 1,512 ms for six requests against a 1,500 ms cutoff.
It now requires all six arrivals before the first success. Timeout yields
503, so a sequential client cannot pass. The RV32 compact object had 66
defined symbols despite a negative pipeline result. The object audit now
checks complete tool output under pipefail to avoid early pipe closure.

The parallel map regression also exposed an earlier chunk's induced cancellation
masking a later chunk's error. The collector checks parent cancellation first
and defers sibling cancellation until it has checked concrete causes in chunk
order. A slow first chunk and failing second chunk exercise that case.

## CAMEO-RR-024 through CAMEO-RR-033 · source libraries

Requirements remain draft. The source and test Git trees used for focused
coverage are `345356bd2c920d87ad843a90f13b06f118cee1e8` and
`9c5befd7bd38e36c7505470611c18beb292fe63e`. Ubuntu WSL used .NET 11.0.100,
GCC 13.3.0, Cargo 1.99.1, Node 18.19.1 and StrictDoc 0.33.1.

```sh
NEXRT_DIR=../rtos NEXRT_CXX=g++-14 ./check.sh
dotnet test tests/Cameo.Tests/Cameo.Tests.csproj -c Release --no-restore -m:2 \
  --filter "FullyQualifiedName~LibraryTests|FullyQualifiedName~CameoLspTests|FullyQualifiedName~CameoMatchAndModulesTests|FullyQualifiedName~CameoCommandTests" \
  --collect:"XPlat Code Coverage" --results-directory "$results"
```

The full check used an explicit path to the adjacent RTOS checkout and
separate Linux outputs. Set `results` to a dedicated output directory.
Coverlet 10.1.0 recorded 72 passed, zero failed or skipped. Across instrumented
assemblies these selected tests exercised 12,233/46,042 lines (26.56%) and
7,553/41,220 branches (18.32%). Counting Cobertura class line entries for
`Library*.cs` and `StaticLibraries.cs` gives 206/213 lines and 158/194 branches.
The narrower scope excludes parser, checker, command dispatch and LSP edits.
Neither figure measures Rust, C++, shell or the VS Code extension. The LSP
and extension checks used framed messages and a mocked completion adapter,
without a graphical editor session.

LibraryTests uses CsCheck 5.0.1 with default replay `0000KOIPe0C6`, one
thread and 128 iterations for exact pins, truncated JSON and bad identifier
segments. Other cases exercise cycle detection, missing dependencies,
embedded import restrictions, duplicate publication and malformed archives.

Windows Stryker.NET 5.2.0 ran in an isolated copy of the catalog at
`c6d4f78` with step 5 library tests and then the two additional namespace
tests from step 7. From the test project directory the command was
`dotnet stryker -p Cameo.csproj -m '**/LibraryCatalog.cs' --test-case-filter 'FullyQualifiedName~LibraryTests' -c 1 --configuration Release -r Json -r ClearText`.
First run killed 18, missed four and left two uncovered (75%). Second run
killed 24/24 (100% of scored mutants). Both excluded four compilation
errors and four ignored mutants in this file. This is a catalog-only score.

The first step 7 hosted Ubuntu run classified a reset as a generic failure
in Http_failures_are_typed. The unchanged job passed on rerun. The cause
of that intermittent classification remains unconfirmed.
