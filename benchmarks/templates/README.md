# Register rendering benchmark

CTPL-022 uses 512 register assignments. All drivers check every render against
independently constructed text, including the trailing LF. Each precompiles,
warms for 40 calls and measures nine batches of 20, including string comparison.
Elapsed microseconds per render, WSL Ubuntu 24.04, .NET 11.0.100 Release,
Python 3.12.3 and Node 18.19.1, base 9cd7717. Two consecutive trials on a
shared machine gave the following medians (min to max batch means).

| Engine | First | Repeat |
|---|---:|---:|
| Cameo VM | 17708 (14829–22660) | 26474 (18077–29632) |
| [Fluid Liquid](https://github.com/sebastienros/fluid) 3.0.1 | 654 (602–923) | 992 (948–1257) |
| [Scriban](https://github.com/scriban/scriban) 7.6.1 | 2614 (1909–3071) | 2406 (1920–2855) |
| [Jinja](https://jinja.palletsprojects.com/en/stable/api/) 3.1.6 | 96 (54–103) | 122 (105–140) |
| [Handlebars](https://handlebarsjs.com/guide/) 4.7.10 | 130 (67–350) | 267 (191–503) |

Reproduce from this directory with `dotnet run -c Release`, `python3 jinja.py`
in a Jinja 3.1.6 environment, then `node handlebars.cjs /absolute/path/to/dist/handlebars.js`
using the npm release. Repeat with `dotnet run -c Release --no-build`.
The external engines are benchmark-only. Use the official Jinja runtime
and Handlebars distribution to avoid port-specific interpretation.

The historical comparison measured warm renders of plain ASCII strings.
At 9cd7717 Cameo revalidated the schema and materialized VM data on each
call. Other engines used native prebuilt models with no schema check. Startup, generation, HTML,
large writes and allocations are outside scope. Profile validation and binding
before optimizing the loop. Neither run isolates the cost of a particular stage.
No driver coverage was collected.

## Render profile

The CTPL-022 table above is historical. CTPL-028 additionally measures
allocations and distinguishes warm calls from resolving a new configuration.
Run from the checkout root with the .NET 11 SDK and submodules present.

```sh
test -d benchmarks/templates && test -d src/Cameo || exit 1
export DOTNET_PROCESSOR_COUNT=4
dotnet run -c Release --project benchmarks/templates -- profile
dotnet run -c Release --project benchmarks/templates --no-build
```

For a baseline use ef2dfab plus the same two driver files (Program.cs and
RenderProfile.cs) from this change in a separate checkout. Run the profile
in order baseline, optimized, optimized, baseline. Run each in its own
process, serially. The original comparison without arguments still checks
the same oracle for the three .NET engines. Use the Jinja and Handlebars
commands above to complete it. Keep runtimes, host load and CPU settings
comparable. No CI thresholds are derived from these measurements.

### Results

WSL Ubuntu 24.04, SDK 11.0.100, runtime 11.0.0, Release, 2026-12-13.
Each cell contains the two medians in chronological order for that build.
Times are microseconds per call, including the output comparison. Allocations
are median bytes per call on the calling thread for the first trial of each
build. These do not measure peak memory, worker allocations or retained heap.

| Workload | Before µs | After µs | Before B | After B |
|---|---:|---:|---:|---:|
| Empty loop | 4,881 / 3,252 | 6,203 / 2,105 | 417,238 | 385,272 |
| 512 registers | 27,289 / 22,802 | 11,221 / 7,181 | 1,926,581 | 499,296 |
| Alternating two 512-row snapshots | 24,054 / 17,510 | 5,135 / 3,136 | 1,896,901 | 511,584 |
| Resolve and render 512 rows | 46,930 / 41,786 | 47,612 / 23,066 | 3,184,344 | 2,301,002 |
| 4,096 registers | 183,292 / 130,554 | 21,810 / 18,645 | 12,676,628 | 1,266,880 |
| Conditional report, 128 records | 14,832 / 16,249 | 4,784 / 2,196 | 1,681,197 | 544,952 |
| Parse and validate only, 512 rows | 23,618 / 11,983 | 17,249 / 10,087 | 1,059,128 | 807,056 |

Two warmup batches precede seven measured batches of ten calls, or two
calls per batch at 4,096 rows. The profile checks every rendered string
against independently constructed text. The validation probe checks the
array length and includes parsing. The fresh path includes parsing,
composition and rendering but excludes compilation. The report exercises
record access, arithmetic, guards, separators and both branches.

The machine was shared. For example, the first optimized 512-row run
ranged from 11,067 to 17,781 µs per batch mean and the second ranged
from 5,910 to 7,506 µs. The reduction in repeated-render allocations
was consistent. Empty and fresh paths show mixed timings. No reliable
speedup is claimed for those paths. Do not subtract timings across
different workloads to estimate time spent in individual functions.

In a separate rerun of the original 512-row comparison the medians were
29,843 µs before and 5,312 µs after for Cameo, 1,327 and 1,500 for Fluid,
and 3,038 and 2,781 for Scriban. Jinja 3.1.6 measured 125 µs and
Handlebars 4.7.10 measured 444 µs in their native runtimes. At that revision
Cameo constructed a hermetic VM and decoded typed JSON on each call.
See [the follow-up trial](#direct-projection-results) for current behavior.

### Design and verification

The profile extends the existing comparison using
[Stopwatch and thread allocations](https://learn.microsoft.com/en-us/dotnet/api/system.gc.getallocatedbytesforcurrentthread).
[BenchmarkDotNet](https://benchmarkdotnet.org/articles/overview.html)
would be useful for process isolation and statistical analysis on a dedicated
host. This paired experiment uses the existing driver with explicit checks.
No production dependency was added.

* A program-local [ConditionalWeakTable](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.compilerservices.conditionalweaktable-2)
  associates successful checks with immutable snapshot identity. No values
  from a failed validation are installed. No global model or result cache
  is needed. A validation-only prototype reduced the 512-row render from
  1,926,581 to 867,338 bytes per call in exploratory measurements.
* Native VM callbacks keep host declarations at compilation and avoid
  allocating general interop arguments for each fragment. This brought
  the same measurement to 499,296 bytes before the schema change.
* JsonSchema.Net 9.5.0 uses [flag output](https://docs.json-everything.net/api/JsonSchema.Net/OutputFormat/)
  for a successful check. Invalid standard constraints can require a second
  evaluation to retain list diagnostics. Existing key and extension errors
  always take the detailed path. Invalid-input throughput was not measured.

### Reproduction record

The tested tree before adding these measurement notes was
`c87e90b6b9492c2c938b642762d3599e3e894b74`. The baseline was the
ef2dfab Release library with this profile driver. After building the
solution, each candidate used `dotnet build src/Cameo/Cameo.csproj -c Release --no-restore -p:BuildProjectReferences=false`
with existing dependencies, followed by
`dotnet publish benchmarks/templates/Compare.csproj -c Release --no-restore -p:BuildProjectReferences=false -o "$out"`
with separate output paths in an existing scratch directory. Check
`test -d "$out" || exit 1` before running `dotnet "$out/Compare.dll" profile`
and `dotnet "$out/Compare.dll"`. The compared Cameo.Language.dll SHA-256 values were

* baseline `121f940adbba1d4e07f5d0241e5983d431aa2fc947fbf239dc0a22e3e778b24a`
* optimized `c2f9e312860d98950c935c4d7a52e24bd1025d23cd32d0bf233f281586ade6a8`

[Full Linux gate and focused coverage commands](../../docs/template-targets-verification.md#reproduce)
used NexRT and g++-14. All 1,566 .NET tests and 30 standard examples
passed with StrictDoc, Rust, VS Code and embedded checks. The focused run
passed 124 tests. Both .NET runs had zero failures and skips. Summing
Coverlet Cobertura class entries gave the following counts.

| Scope | Lines | Branches |
|---|---:|---:|
| Templates | 1022/1083 | 1009/1230 |
| TemplateProgram.cs within Templates | 288/293 | 239/285 |
| ConfigSchema.cs | 124/138 | 289/399 |

Benchmark drivers, generated renderers and CLI subprocesses were not measured
for coverage. The focused suite used CsCheck seed `0000KOIPe0C6`, including
48 Unicode draws (surrogate code points skipped), 512 grammar cases and
128 malformed branch cases. No new continuous fuzz run was performed.
Eight concurrent requests checked rendering isolation, not scaling.

Stryker.NET 5.2.0 on Windows SDK 11.0.101 used the
[isolated archive procedure](../../docs/template-targets-verification.md#mutation-experiment)
with 31 TemplateEngineTests, prior reference assemblies and the same
seed literal in the temporary source. From Checks run
`dotnet stryker -p Cameo.csproj -m '**/TemplateProgram.cs{6164..6260}' -c 2 --configuration Release -r Json -r ClearText`.
Both selected mutations on line 123 were killed (removing the negation
or dropping validation). This covers only that decision. Stryker excluded
other code, including uncompilable mutations. No full Windows or macOS
suite was run for this change.

## Direct projection results

2026-12-13, WSL Ubuntu 24.04, .NET SDK 11.0.100, runtime 11.0.0,
Release, DOTNET_PROCESSOR_COUNT=4. The baseline is 2ec9b1b with the updated
driver, the candidate is source tree a5a4f12b45d733627f8c2005aa78a37d355cae5e.
Use the render profile commands above. Run the baseline and candidate
in separate checkouts, once in each order. For both builds use the same
RenderProfile.cs. The probes reuse the existing stopwatch harness. Each
reported pair is in chronological order for that build. Time is the median
batch mean in microseconds. Allocations are median calling-thread bytes
per operation in the first process of each pair.

| Workload | Before µs | After µs | Before B | After B |
|---|---:|---:|---:|---:|
| Create and dispose hermetic VM | 849 / 758 | 552 / 604 | 369,368 | 259,648 |
| Decode empty string list | 5.52 / 3.72 | 3.55 / 4.85 | 392 | 496 |
| Decode 512 strings | 411 / 347 | 237 / 223 | 81,528 | 33,240 |
| Decode 4,096 strings | 6,195 / 7,264 | 2,449 / 2,502 | 655,040 | 262,616 |
| Render 512 registers | 2,204 / 1,936 | 25.21 / 24.88 | 499,296 | 11,072 |
| Render 4,096 registers | 14,412 / 13,054 | 152 / 118 | 1,266,880 | 96,112 |
| Alternate two 512-row inputs | 2,843 / 2,717 | 31.18 / 23.52 | 499,296 | 11,072 |
| Resolve and render 512 rows | 9,254 / 10,558 | 8,427 / 8,278 | 2,300,047 | 1,849,703 |
| VM conditional report, 128 rows | 3,569 / 2,812 | 3,204 / 2,366 | 545,072 | 409,456 |

The startup probe checks that the JSON global exists. The decoder probe
runs a precompiled chunk in one VM and checks the decoded length. Render
probes compare complete text, including separators and newlines. The
optimized 512-row render had batch means of 22.71–40.90 and 23.67–38.21 µs
in the two runs. The fresh path includes parsing, resolution and validation.
Its first trial spanned 6.22–9.73 ms, overlapping the original 8.53–10.46 ms.
The timing gain is clearest on reused projections. The path buffer adds
104 bytes to empty list decoding. This is a finite trial on a shared host.

In the separate CTPL-022 rerun the 512-row medians in µs were Cameo 24.11,
Jinja 3.1.6 90.44, Handlebars 4.7.10 110.45, Fluid 376.29 and Scriban 903.80.
Only Cameo specializes the fixture against the exact immutable input.
It retains decoded values and the successful plain string length. No
renderer is given pre-rendered output. This comparison cannot predict
performance for cold starts, other languages' compiled output, dynamic
expressions or unrelated templates.

### What changed

* A single standard-library indexing pass follows prelude installation.
  Existing worker dictionaries use [EnsureCapacity](https://learn.microsoft.com/en-us/dotnet/api/system.collections.generic.dictionary-2.ensurecapacity).
  Nothing mutable is pooled between VMs.
* Typed JSON uses one diagnostic path buffer per call and reads the list
  element type once per list. Eager list capacity is capped at 4,096.
* A small plan walks the existing checked tree. It binds plain string
  slots from [JsonDocument](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsondocument)
  and uses [String.Create](https://learn.microsoft.com/en-us/dotnet/api/system.string.create)
  after a successful invariant render establishes the size. This keeps
  the existing parser and writer contract. No new dependency is needed.
  The warm path uses more retained input memory while a snapshot is alive.
  Peak process memory and retained bytes were not measured.

For this comparison the solution was already built. Each candidate rebuilt
src/Cameo.Runtime/Cameo.Runtime.csproj then src/Cameo/Cameo.csproj with
`dotnet build <project> -c Release --no-restore -p:BuildProjectReferences=false`.
Use the publish and run commands in the reproduction record. SHA-256
fingerprints for the measured binaries follow.

| Build | Assembly | SHA-256 |
|---|---|---|
| Base | Cameo.Language | e282d8a5849f81daa65bc938274dd1ab0b4d06bbb1fa8c96d708431fff19bb3f |
| Base | Cameo.Runtime | 6fba7bc426ac6c00c85c1260d840aae1394514576eabee6a33b47e8f134f28ce |
| Candidate | Cameo.Language | f1d32ce666addf5e05839edac779712ac58aed917050a3703bdf5f94d05dd92f |
| Candidate | Cameo.Runtime | 2b113ef829be396b4d217c4ae9db545e455b1db04b16ffcfad90258b2c5f204f |

### Verification of CTPL-029 and CTPL-030

Tree 6622b21c7b9f52b29152f66197dee65e91c95bf3 includes the tested sources
and documentation before final measurement notes. Use the
[Linux gate and Coverlet commands](../../docs/template-targets-verification.md#reproduce)
with `|FullyQualifiedName~CameoGoAndEmbedPolishTests` appended inside the
filter. The first targeted run expected Future.result in the hermetic
profile. The test now checks its absence there and its presence in the
sandboxed and full engines.

The full gate passed 1,574 .NET tests with six existing build warnings.
All 30 examples, the NexRT parity check, embedded checks, Rust tests,
StrictDoc export and editor tests passed. The focused run passed 155.
Both runs had zero failures and skips. The CLI produced the expected
assignments and empty case from the cookbook. No Windows or macOS full
suite was run.

| Focused Coverlet class entries | Lines | Branches |
|---|---:|---:|
| Templates directory | 1125/1187 | 1113/1338 |
| TemplateProjection.cs | 87/88 | 72/76 |
| TemplateProgram.cs | 304/309 | 271/317 |
| SchemaDecoderLib.cs | 168/272 | 130/253 |
| StdlibRegistry.cs | 51/52 | 23/28 |
| ScriptEngine.cs | 146/280 | 52/122 |

The two template files are subsets of the directory. These are sums of
Cobertura class entries. Coverage excludes benchmark processes and
other assemblies in the full gate. The selected tests include 96 generated
list cases with CsCheck seed `0000KOIPe0C6`, plus 48 Unicode draws and
640 grammar cases. No additional continuous fuzz campaign ran. Six
concurrent calls checked shared projection output. Concurrency scaling
and performance on other operating systems are unmeasured.

The targeted Stryker.NET 5.2.0 run used Windows SDK 11.0.101 and the
[isolated archive procedure](../../docs/template-targets-verification.md#mutation-experiment)
with 35 TemplateEngineTests, the default seed literal and the candidate
Cameo.Runtime.dll. The initial range {6644..7147} produced no score because
a mutation of the preceding pattern binding made the worker code fail to
compile. In the temporary source only, insert
`// Stryker disable once all : pattern binding is required for definite assignment`
immediately above `if (op.Repeat is not { } loop)`, with matching indentation.
Select from `if (rows.Length == 0)` to just before the final length check.
The command from Checks was
`dotnet stryker -p Cameo.csproj -m '**/TemplateProjection.cs{6743..7246}' -c 2 --configuration Release -r Json -r ClearText`.

Eight of ten mutations were killed initially. A new test cancels at the last
visible fragment before a silent loop. The rerun killed nine of ten (90%),
including the removed cancellation check. The survivor changes the placeholder
string for the empty branch, which cannot access a loop item in this plan.
That explanation is based on inspection. This score covers the loop only.

After the gate, the additional assertion and a public XML comment were
included in tree 1d2aaf95ff6c62ed689d48da4ca3cf6faca18118. The two projects
src/Cameo/Cameo.csproj and tests/Cameo.Tests/Cameo.Tests.csproj were rebuilt
in dependency order using the Release command above. The focused coverage
rerun again passed 155/155, with unchanged counts. No executable production
logic changed after the full gate.

## Fresh inputs

CTPL-031 compares base `1b96f1b` with candidate Git tree
`660750c90e4182b97de97f728188a639f1a78b3e` (before this evidence update).
Run `dotnet run -c Release --project benchmarks/templates/Compare.csproj -- fresh`
from the root. For the baseline, apply just the two benchmark C# files from
this change. We built Release with SDK 11.0.100 on WSL Ubuntu 24.04 and ran
`DOTNET_PROCESSOR_COUNT=4 dotnet Compare.dll fresh` in separate publish
directories in A B B A order. Each process measures seven batches of ten
different inputs after two warm-up batches. Times below are medians of batch
means in microseconds per call. Allocations use the current managed thread.
This shared host has variable load. A single byte count means both runs agreed.

| Workload | Base µs (two runs) | Candidate µs (two runs) | Base B/call | Candidate B/call |
|---|---:|---:|---:|---:|
| Parse 512 | 661 / 330 | 778 / 439 | 211680 | 211680 |
| Validate 512 | 6818 / 3944 | 6275 / 4256 | 591440 | 534304 |
| Resolve 512 | 6608 / 4886 | 4809 / 4187 | 776688 / 772464 | 529784 |
| Fresh 512 | 15907 / 13583 | 7241 / 4775 | 1833746 / 1838269 | 792842 |
| Fresh report 128 | 28102 / 22342 | 11441 / 10555 | 2280098 / 2275813 | 1227638 / 1248269 |

Parse checks origin count. Public validation includes a tree equality check.
Resolve starts with a parsed source and checks canonical JSON. Fresh runs
include parsing, resolving, rendering and exact text comparison against an
independent oracle. The 512 strings use direct projection. The 128 records
use VM expressions, a minimum constraint and a default on every record.
Timings exclude file I/O, schema input parsing and template compilation.
The rows are independent measurements and cannot be added together.

Composition avoids copying unit-free layers before merging and applies
defaults directly to its private data. It still runs the existing
[JsonSchema.Net validator](https://docs.json-everything.net/api/JsonSchema.Net/OutputFormat/).
For already ordered documents, [JsonElement.GetRawText](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsonelement.getrawtext)
supplies the evaluated JSON directly. First render can reuse this check
under the [documented limits](../../docs/templates.md). Unordered input,
large schemas, constrained failures and layered workloads do not have
separate performance measurements here. No new dependency or global cache.

### Verification

* WSL `NEXRT_DIR=/mnt/c/dev/rtos NEXRT_CXX=g++-14 DOTNET_PROCESSOR_COUNT=6 ./check.sh`
  passed 1,576 managed tests (zero failures or skips), 30 examples,
  StrictDoc export and traceability, native and browser checks. Six build
  warnings occurred in unrelated LSP documentation and test code.
* `dotnet test tests/Cameo.Tests/Cameo.Tests.csproj -c Release --no-build --no-restore -m:2 --filter "FullyQualifiedName~TemplateEngineTests|FullyQualifiedName~NativeTemplateTests|FullyQualifiedName~ConfigTests|FullyQualifiedName~CameoLspTests|FullyQualifiedName~CameoCommandTests" --collect:"XPlat Code Coverage"`
  passed 130/130. Coverlet Cobertura class-line entries and branches across
  the five changed config files were 336/368 and 485/633. TemplateProgram.cs
  reached 306/311 and 273/319. Benchmark code was outside coverage.
  CsCheck seed `0000KOIPe0C6` covered 64 nested default and constraint
  cases plus 128 pointer, truncation and duplicate-name cases.
* Windows .NET SDK 11.0.101, Stryker.NET 5.2, isolated Release copy of
  Cameo with 37 TemplateEngineTests and the same literal CsCheck seed.
  Run `dotnet stryker -p Cameo.csproj -m "**/CameoConfig.cs{LO..HI}" -c 2 --configuration Release -r Json -r ClearText`
  in the test project with LO at `if (contract.Length` and HI immediately
  after `validatedContract = contract;` (character offsets). Three of six
  targeted mutants were killed. Reversing the schema length condition and
  making either upper bound exclusive survived. Those change reuse or
  retention, which output assertions cannot distinguish from a successful
  fallback. Mutations elsewhere were excluded or failed instrumentation.
  No Windows full-suite or macOS run. CTPL-031 remains draft.

## Compiled configuration plans

CCFG-PLAN-001 through CCFG-PLAN-006 cover the .NET plan API.
[The batch recipe](../../docs/cookbook.md#process-a-batch-with-one-schema-and-one-template)
shows setup, template compilation and authorized overrides.

Production code at `b8c923b`, driver and focused tests in tree
`5bf2c7fdd5df907ea9b9370f80f0d64226adc232`. WSL Ubuntu 24.04,
SDK 11.0.100, runtime 11.0.0, Release, four logical processors exposed.
Use the repository root and a fresh output directory. Run after a Release
build of Cameo and restore of the benchmark project.

```bash
test -d benchmarks/templates && test -d examples/config || exit 1
export DOTNET_PROCESSOR_COUNT=4
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
dotnet publish benchmarks/templates/Compare.csproj -c Release --no-restore -p:BuildProjectReferences=false -o "$out" || exit 1
for order in normal reverse reverse normal; do
  if [ "$order" = normal ]; then
    dotnet "$out/Compare.dll" plans || exit 1
  else
    dotnet "$out/Compare.dll" plans reverse || exit 1
  fi
done
```

Each cell shows one-shot / compiled microseconds per input. The last row
is standalone compilation. Each process takes the median of seven batch
means after two warm-ups, changing inputs within each batch. Reversal
measures compiled first. Every result is checked against expected text.

| Workload | Normal | Reverse | Reverse | Normal |
|---|---:|---:|---:|---:|
| Capture | 1805 / 467 | 1875 / 414 | 1717 / 326 | 1180 / 316 |
| 512 strings | 12085 / 9290 | 5745 / 6967 | 6301 / 7458 | 5940 / 4990 |
| 128 records | 19531 / 13527 | 12734 / 13869 | 10132 / 13513 | 12890 / 10654 |
| Compile capture | 1578 | 995 | 878 | 608 |

The capture batch includes 100 parses, unit conversions from kHz to Hz,
defaults, duration calculations and canonical JSON comparisons. It excludes
file I/O and rendering. Reuse was 3.7–5.3 times faster per
document and reduced current-thread allocations from 78,577–83,257 B to
15,038 B. Compilation cost 66,992–71,672 B once. The plan reuses the
[JsonSchema.Net validator](https://docs.json-everything.net/schema/basics/)
and the SharpUnits bridge. It has no global document cache.

The two larger workloads include ten parses, resolutions and renders per
batch using the same precompiled template for both paths. Each path won
twice, always when measured second. Load varied considerably. There is no
reliable elapsed-time win for those reports. Allocations fell from
792,522–792,858 B to 777,738–777,754 B for strings and from
1,247,461–1,248,301 B to 1,201,362–1,222,989 B for records.
No concurrent throughput or native AOT benchmark was run.

### Plan checks

The focused Release command under Fresh inputs also matches
CompiledConfigTests. With DOTNET_PROCESSOR_COUNT=3 it passed 137/137,
including eight concurrent workers and 256 CsCheck cases with seed
`0000KOIPe0C6`. Coverlet class-line entries and branches were 17/17 and
2/2 in CompiledConfigSchema.cs, 230/246 and 445/547 across ConfigSchema,
ConfigUnits and ConfigLayers, and 310/315 and 277/323 in TemplateProgram.
Examples and the benchmark driver are outside this coverage scope.
The template host checked two datasets. The batch recipe ran as a managed
file-based app with PublishAot=false and produced both expected durations
and the override filename. The default file-based settings failed with
CC010 on this SDK.
