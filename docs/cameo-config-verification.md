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

## Native template follow-up (CCFG-016, draft)

The frontend check adds a bounded Cameo-to-Liquid translation step in front
of the existing [Fluid engine](https://github.com/sebastienros/fluid). Fluid.Core
3.0.1 already supports custom filters and typed JSON inputs. Its built-in
Liquid expressions lack Cameo format suffixes, scope-aware schema diagnostics
and a shared closing directive. Reusing Fluid avoids maintaining another
evaluator. The frontend only emits checked paths, format options and control
tags. Numeric rendering shares NumberPresentation with runtime interpolation.
No dependency was added. The embedded compiler and VM are unchanged.

Tested from d499a47 plus these Git blobs on 2026-12-12.

| File | Blob |
| --- | --- |
| NativeTemplate.cs | d03e5671a81c01818c56d275473008074e25c662 |
| CameoTemplate.cs | 1ea9ac1aeb05e47247a8010f2f72ecc3fc3f6c51 |
| TemplateContract.cs | 974c7172a1156c17fc64a3453a68f389baf9a48b |
| NativeTemplateTests.cs | 30091c34abf81e14125333c0c943cea7970f841b |

Use the Linux commands above with the following Coverlet filter.

```text
FullyQualifiedName~NativeTemplateTests|FullyQualifiedName~ConfigTests|FullyQualifiedName~PresentationTests|FullyQualifiedName~CameoLspTests
```

The 17 new xUnit cases include a CsCheck run of 64 truncated nested blocks,
seed 0000KOIPe0C6. The channel HTML matched channels.expected byte for byte.
Replacing `{else}off` with `{else}{channel.typo}` produced CCT002 at 4:102
during checking. The acquisition batch wrote two files then skipped both.
This verifies the CLI and generated output. VS Code was tested through Node
and JSON-RPC only. No interactive UI or macOS validation was performed.

The Linux gate passed all 1,529 .NET tests with zero skips, 30 original
examples, both configuration and native template examples, C++ embedded
checks, two Rust tests, StrictDoc traceability export and Node checks
covering 66 grammar patterns. Six build warnings remained.
All 55 focused tests passed. Counting Coverlet line entries and branch
conditions for NativeTemplate.cs, CameoTemplate.cs and TemplateContract.cs
gave 122/127 lines (96.06%) and 146/179 branches (81.56%). Across the full
set of assemblies instrumented in that same focused run, the counts were
9,919/48,027 lines and 5,523/42,292 branches. No full-suite coverage run.

For a bounded Windows mutation run, the isolated scratch project copied
src/Cameo and used the Release CLI output DLL references (except cameo.dll
and Cameo.Language.dll) in place of the package and project references.
Checks copied NativeTemplateTests.cs with the same literal seed and used
the test project's package versions. With DOTNET_PROCESSOR_COUNT=2 and the
Checks directory as working directory, Stryker.NET 5.2.0 ran
`dotnet stryker -p Cameo.csproj -m '**/NativeTemplate.cs{1647..2550}' -c 2 --configuration Release -r Json -r ClearText`.
The offsets cover the Print helper only. The initial simulated build warned
and Stryker removed uncompilable mutations elsewhere in the assembly.
Stryker reported 78.12% (25 killed, six survivors and one uncovered).
Survivors affected diagnostic strings and comparisons of the colon position
with zero. Follow-up tests assert guidance for arrays, objects, invalid
formats, mismatched types and an empty path. The comparison at line 46
can only differ for an empty path, already rejected by Field. No formal
equivalence is claimed.

Only the test source changed after the gate and coverage run. With test blob
4ba6ec4c8c4a0cf840a5930e80e3d90ac1ac88e4 all 60 focused tests passed using
the filter above with `dotnet test tests/Cameo.Tests/Cameo.Tests.csproj -c Release -m:4 -p:RunAnalyzers=false --no-restore`.
The full gate and mutation and coverage metrics predate these five additional
diagnostic cases.
