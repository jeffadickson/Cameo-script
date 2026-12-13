# Configuration and template checks, 2026-12-13

Draft CTPL-022 to CTPL-027 cover this series. The comparison starts at
9cd7717. Use [the benchmark instructions](../benchmarks/templates/README.md)
for the five-engine trial and [the Linux commands](template-targets-verification.md#reproduce)
for the full gate and focused coverage with NexRT. These runs used WSL
Ubuntu 24.04, .NET SDK 11.0.100, g++-14 and Node 18.19.1.

| Commit | Exercise | Result |
|---|---|---|
| ce8ea0c | 512 assignments, two trials per engine | All five produced expected text. Cameo had the highest median in both trials. |
| c00c2a7 | Standalone C# and Node against native rendering | 116 focused tests passed. Four C# inputs and 10,000 repeated browser renders matched. |
| c7204ad | Port schema, layers and defaults | 117 focused tests passed. The CLI exported address 0. |
| 2aa27c8 | UTF-8 publication and rollback | 118 focused tests passed. 4,480,064 characters, 4,480,128 bytes. One character under budget left no file. |
| 82b54af | Named plural branches and preview | 119 focused tests passed. Polish preview printed 2 kanały. Editor grammar and diagnostic checks passed. |

All focused counts have zero skips. An abbreviated extraction of the C# example
initially omitted its last parenthesis. Repeating the complete block passed.
The first streaming test used a byte-stream method on a text reader. It now
uses ReadBlock and checks every returned character. No power-loss, concurrent
filesystem race or sustained large-input memory study was performed.

## Grammar replay

The normal test run includes 512 generated category, truncation and duplicate
cases in addition to the existing 128 malformed branch cases. CsCheck 5.0.1,
one thread, default seed `0000KOIPe0C6`. No minimized failure was observed.

[SharpFuzz](https://github.com/Metalnem/sharpfuzz) 2.2.0 with its CLI 2.3.0
and [AFL++](https://aflplus.plus/docs/env_variables/) 4.09c ran a dedicated
parser target on a disposable Linux publish. This keeps existing corpus
dispatch unchanged. Input is limited to 8192 characters. The 40-second
trial completed 58,446 executions and retained 206 entries. No crashes or
hangs were saved. WSL uses piped core reporting and the .NET host loads
the instrumented DLL. The local flags below permit that combination.
This limited run cannot establish absence of defects. Corpus evolution
and throughput can vary. No system-wide settings are required.

```sh
# Start in the checkout after a Release build. Put sharpfuzz and afl-fuzz on PATH.
set -e
test -d tests/Cameo.Fuzz && test -d examples/config || exit 1
run=$(mktemp -d)
test -d "$run"
mkdir "$run/in"
test -d "$run/in"
cp examples/config/plurals.cameot examples/config/browser.cameot examples/config/localized.cameot "$run/in/"
dotnet publish tests/Cameo.Fuzz/Cameo.Fuzz.csproj -c Release --no-restore -p:BuildProjectReferences=false -o "$run/bin"
test -d "$run/bin"
sharpfuzz "$run/bin/Cameo.Language.dll" Cameo.Templates.TemplateSyntax
AFL_SKIP_BIN_CHECK=1 AFL_I_DONT_CARE_ABOUT_MISSING_CRASHES=1 AFL_NO_UI=1 AFL_SKIP_CPUFREQ=1 AFL_NO_AFFINITY=1 \
  afl-fuzz -s 1213 -V 40 -t 10000 -i "$run/in" -o "$run/out" -- "$(command -v dotnet)" "$run/bin/Cameo.Fuzz.dll" template
```

## Mutation experiment

[Stryker.NET](https://stryker-mutator.io/docs/stryker-net/introduction/) 5.2.0,
Windows .NET 11.0.101, isolated [archive procedure](template-targets-verification.md#mutation-experiment).
The step 5 source tree 3a8e05ba668447f32a216254b3dd7af5826142ad included
the implementation and tests later committed at 82b54af. The scratch test
project used the same seed literal and the previously built reference
assemblies. From Checks run
`dotnet stryker -p Cameo.csproj -m '**/TemplateLocale.cs' -c 2 --configuration Release -r Json -r ClearText`.
The initial simulated build warned and retried. The actual build and
baseline succeeded with 26 tests. A comment scan timed out outside the
target. Stryker discarded uncompilable mutations and retried a runner.
In TemplateLocale.cs the JSON report shows 80 killed, eight surviving,
two without coverage, eight compile errors and four ignored. The score
was 80/90 (88.89%). The two uncovered changes affect the exception for a
host missing an allowed culture.

Step 6 extends the signed and interval boundaries (including -1 and 4)
and checks rejection of a valid but unsupported culture and its message.
The three remaining string replacements at lines 32, 38 and 45 change
the internal label other to an empty string. Both fall through to the
same unnamed fallback in the current public grammar. This is an inspection
finding. No equivalence proof or second mutation score is claimed.

## Gate and coverage

The first Linux gate passed 1,562 .NET tests but failed source traceability.
StrictDoc needed the benchmark and editor sources included in its file list.
After correcting strictdoc_config.py the export and full gate passed on
tree 2b4559231a811c8882fdbdeb0e401b3da335f898. All 1,562 .NET tests passed,
zero failures and skips, with all 30 standard examples, standalone comparisons,
streamed CLI parity, C++ checks, NexRT header parity, Rust checks, editor
tests and StrictDoc. The first build reported six existing warnings. The
incremental rerun reported none. No new Windows or macOS full suite ran.

Coverlet collector 10.1.0 with the five-class filter above passed 120 tests
with no failures or skips. Summing Cobertura class lines and condition counts,
the Templates directory covered 1,007/1,068 lines and 1,005/1,226 branches.
ConfigSchema.cs covered 122/135 lines and 286/395 branches. This excludes
generated views, external benchmark drivers, the fuzz harness and CLI
processes. No whole-suite coverage was collected.

After mutation review the only source change was extra assertions in
IntegerCardinalsUseExplicitLocaleAndFallback. At tree
153e94de6bc7a824ad094bbdc14e202211bc1fd3 we rebuilt with
`dotnet build tests/Cameo.Tests/Cameo.Tests.csproj -c Release -m:4 --no-restore -p:BuildProjectReferences=false`
against the gate binaries. The same focused test command passed 120/120
with no skips. Template and ConfigSchema coverage counts stayed the same.
The full gate was not repeated after this test-only change.
