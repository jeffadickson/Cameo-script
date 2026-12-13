# Cameo-config verification

Local run on 2026-12-12, based on Cameo 60612f6. CCFG-001 through CCFG-015
remain draft. The implementation through editor integration is d9d25d1.
The final example and test run used these Git objects.

| Input | Object |
| --- | --- |
| src/Cameo/Config tree | 57a3432fa4a660b040c2e67f01bb0c81081cbb96 |
| src/Cameo/CameoCommands.Parse.cs | b7d8b3f1666ebd8a8e925929d505c8a24fdb30a3 |
| tests/Cameo.Tests/ConfigTests.cs | 5bcfe6c95e74db54f88f94834abe0f4002626b76 |
| examples/run.sh | 148ff1354cc2952891a3ab330ca9a4a7c6e756b8 |

## Reproduction

Use a Linux checkout with the dependencies in AGENTS.md, a valid NEXRT_DIR
and the two submodules initialized. The local WSL run used .NET 11.0.100,
StrictDoc 0.33.1, Node 18.19.1 and NEXRT_CXX=g++-14. The focused builds
disabled analyzers for iteration. The final gate used the repository defaults.

```sh
test -d src/Cameo && test -d tests/Cameo.Tests && test -d "$NEXRT_DIR" || exit 1
export NEXRT_CXX=g++-14 DOTNET_PROCESSOR_COUNT=6
./check.sh
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
dotnet test tests/Cameo.Tests/Cameo.Tests.csproj -c Release --no-build --no-restore -m:2 \
  --filter "FullyQualifiedName~ConfigTests|FullyQualifiedName~CameoLspTests|FullyQualifiedName~CameoCommandTests" \
  --collect:"XPlat Code Coverage" --results-directory "$out" -v quiet
```

The seeded CsCheck property uses 128 samples with seed `0000KOIPe0C6` and
one thread. Each sample exercises pointer escaping, a JSON round trip, a
truncated object and a duplicate property. This is a bounded malformed-input
campaign. No continuous coverage-guided fuzzer ran.

## Independent consumers

* CCFG-011 at 116835b used `config convert` with YAML `hz: 48000` and an
  integer hz schema. Compiled a test of `CAMEO_hz != 48000` with
  `gcc -std=c11 -Wall -Werror` and `g++ -std=c++17 -Wall -Werror`. Both
  executables returned 0 on Linux. No target board was involved.
* CCFG-012 and CCFG-013 used `bash src/Cameo.RegForge/verify.sh -p:RunAnalyzers=false`
  with a separate copy of the working RegForge.Core tree. Its checkout was
  dirty at 216ddf4bf55d2826298fc6ce862d65553f078ec5. Before build the SHA-256
  of the sorted source checksum listing from the RegForge root was
  `adc6a1368bd0972fd296f1b32886ba3e578895e30db4c3842f6ee2187a17036c`
  (`find src -name "*.cs" -print0 | sort -z | xargs -0 sha256sum | sha256sum`).
  The native checker and map backend accepted the example banks. Address
  collision and insufficient instance stride produced errors and no map.
  No peripheral simulation or RegForge repository change was made.
* CCFG-014 used in-memory JSON-RPC frames and Node tests. No interactive
  VS Code session, macOS run or remote CI was exercised.

## Results

The Linux gate exited 0. Release build recorded six warnings and no errors.
All 1,512 .NET tests passed with zero skips. All 30 existing examples and the
new configuration example passed, along with embedded C++ unit tests,
RV32IM static contract audits, two Rust tests, StrictDoc HTML/ReqIF export
and traceability validation, and Node diagnostics plus 59 grammar patterns.
The [guide](cameo-config.md) commands also returned 10.00 ms for the override,
attributed hz to the YAML input and the TOML override, and reported
`["report.html","summary.txt"]` then `[]` on consecutive batch runs.

Coverlet 10.1.0 ran 70 focused tests, all passing. Counting class line entries
and condition coverage in Cobertura for src/Cameo/Config gives 519/581 lines
(89.33%) and 584/820 branches (71.22%). Across all instrumented assemblies
in this focused run it reported 10,981/47,984 lines and 6,426/42,206 branches.
These are different scopes. Full-suite, RegForge, native, editor JavaScript and
macOS coverage were not measured.

## Parser mutation scope

An initial Windows scratch copy overlapped edits and mixed two revisions,
so the project did not build. No score was taken from it. The isolated retry
used a net11.0 library named Parser containing the unchanged ConfigSource.cs
and a net11.0 xUnit project named Checks with the package references from
Cameo.Tests.csproj and one project reference to Parser. The selected
ConfigTests members were SeededPointerAndTruncationCases (seed literal
`0000KOIPe0C6`), the Schema fixture, KeysAndDuplicatesHavePreciseLocations
and InvalidInputsFail. Seven cases ran at baseline. The initial range filter
excluded all runnable mutants and was removed.

From Checks, with DOTNET_PROCESSOR_COUNT=2, the final command was
`dotnet stryker -p Parser.csproj -c 2 --configuration Release -r Json -r ClearText`
using Stryker.NET 5.2.0 on Windows. Scope is the parser only.

The first unfiltered run killed 41 mutants, left 27 surviving and had 11
uncovered. It scored 51.90%. Added ParserDiagnosticsPreserveByteColumnsAndPaths
and FileLimitIsInclusiveAndMeasuredInUtf8Bytes to ConfigTests and repeated
the projection with those methods included. Nine baseline cases. The same
parser and Stryker options produced 102 mutants, with 12 compile errors,
11 ignored, 2 uncovered, 74 killed and 3 surviving. Stryker reported 93.67%.
Survivors modify the message separator at line 11, the file size diagnostic
at line 39 or the cursor bound at line 49. The two uncovered statement changes
are on lines 64 and 81. These remain open. The score only describes that file
and test selection.
