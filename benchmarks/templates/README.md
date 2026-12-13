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
Handlebars 4.7.10 measured 444 µs in their native runtimes. Cameo still
constructs a hermetic VM and decodes typed JSON on each call. Reuse the
validated snapshot when possible. The other engines do no schema checking.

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
