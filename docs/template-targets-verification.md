# Template targets verification

Local work on 2026-12-12. The [survey](template-survey.md) is a design
comparison. The results here come from executing Cameo and a standalone
.NET consumer. Draft StrictDoc requirements CTPL-013, CTPL-014 and CTPL-015
link the implementation and tests. No formal qualification is implied.

## Reproduce

Use a Linux checkout with the dependencies in AGENTS.md. Local runs used
WSL Ubuntu 24.04, .NET SDK 11.0.100, g++-14, Node 18.19.1 and StrictDoc
0.33.1. The NexRT checkout was available separately. Set NEXRT_DIR to an
absolute path when the checkout is elsewhere. The full gate includes
the standalone .NET project in examples/run.sh.

```sh
test -d src/Cameo && test -d tests/Cameo.Tests && test -d ../rtos || exit 1
export NEXRT_DIR="$(realpath ../rtos)" NEXRT_CXX=g++-14 DOTNET_PROCESSOR_COUNT=6
./check.sh || exit 1
export DOTNET_PROCESSOR_COUNT=2
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
dotnet test tests/Cameo.Tests/Cameo.Tests.csproj -c Release --no-build --no-restore -m:2 \
  --filter "FullyQualifiedName~TemplateEngineTests|FullyQualifiedName~NativeTemplateTests|FullyQualifiedName~ConfigTests|FullyQualifiedName~CameoLspTests|FullyQualifiedName~CameoCommandTests" \
  --collect:"XPlat Code Coverage" --results-directory "$out" -v quiet
```

## Tests and boundaries

* 5d45918 introduced the indexed loop, separator, empty branch, comments
  and literal regions. The filtered TemplateEngineTests and CameoCommandTests
  run passed 54 tests. The first test expected an unescaped accented letter
  and was corrected to reflect HtmlEncoder.Default.
* 1225fd0 added C# emission and the survey. The full run passed 1,550 .NET
  tests with zero skips, 30 standard examples, template checks, embedded
  and Rust checks, StrictDoc and editor tests. The coverage selection passed
  108 tests with zero skips.
* CsCheck 5.0.1 ran 128 bounded cases with one thread and seed
  `0000KOIPe0C6`. Nested directives, variable marker offsets, truncation,
  brace escapes, literal boundaries and unfinished comments were exercised.
  This is seeded input testing, not continuous coverage-guided fuzzing.
* The example builds a temporary .NET 11 project with warnings as errors
  and no package or Cameo references. One generated class renders three
  normalized inputs covering zero, one and two rows. HTML output is checked
  byte for byte against the native VM on Linux. A separate assertion checks
  that exceeding the visit or output limit raises InvalidDataException.
  VM agreement is not an independent proof of format semantics. The unit
  tests also use fixed expectations and JSON decoding.
* No native Windows full gate, macOS build, interactive editor or CI run.
  The generated view was run on .NET 11, not Native AOT. There is no speed
  or deployment size claim. The original cache measurements in the
  [VM record](templates-verification.md) apply only to those VM paths.

## Final release gate

The tested working tree had Git tree ID
`a3586673b5695539245010d24b7a17838f8fa0d0` before tightening the diagnostic
assertions. Key source blobs follow.

| Input | Git blob |
| --- | --- |
| TemplateProgram.cs | 68dd8cb20759607412cfa2828a7cfc9d33c1d2d5 |
| TemplateCSharp.cs | eca8256bea057559e87a46f0b58a5597d8081a59 |
| examples/run.sh | 6843be9fed388689b8f171f2acd46792297ae1f5 |
| TemplateEngineTests.cs at full gate | 31a2177d64963182cff72e0453dfb24a4e460b2d |
| TemplateEngineTests.cs with additional assertions | bb352f9379568229ee9a05d383056bb690b07341 |

The full Release gate passed 1,551 .NET tests, zero failures, zero skips.
The build reported six warnings including missing XML comments on the LSP
host provider. All 30 numbered examples, the standalone C# comparison,
Cameo.Embed and NexRT integration, two Rust tests, StrictDoc export and
editor checks passed. The standalone example build had zero warnings.
A redundant copy operation for a separate quick check was stopped. The
release binaries from the full gate were used for the focused checks.

The filtered coverage run passed 109 tests with zero failures or skips.
Counting Cobertura class line entries under src/Cameo/Templates gave
551/577 lines (95.5%) and 484/600 branch outcomes (80.7%). The overall
filtered run measured 12,400/48,621 lines and 7,756/42,920 branches.
Full-suite coverage and coverage inside the generated view, CLI subprocesses
and native executables were not measured. The separate standalone test
executes generated code but does not instrument it.

After adding the diagnostic assertions the same test filter was rebuilt
and run with `DOTNET_PROCESSOR_COUNT=5`, omitting `--no-build`, the collector
and results directory from the above command. All 109 passed with zero
skips. The rebuild also reported xUnit1031 in ParallelAndAioTests.cs.
The full gate and coverage
figures refer to the preceding version of the test file.

## Cross-engine check

One common projection rendered the clock fixture through native bytecode,
Fluid's checked Liquid path, and the standalone .NET view. All three
matched an independently supplied expected line, including the trailing
LF. All three SHA-256 digests were
`9dc9faa0ad3329e3c56d92dbea409f85185ee8a56fc5b32d812c31c569c9b993`.
This does not establish general dialect compatibility.

```sh
set -eo pipefail
test -d src/Cameo.Cli/bin/Release/net11.0 && test -d examples/config || exit 1
cli=src/Cameo.Cli/bin/Release/net11.0/cameo.dll
cfg=examples/config
schema="$cfg/channels.schema.json"
data="$cfg/channels.config.json"
work=$(mktemp -d) || exit 1
test -d "$work" || exit 1
printf '%s\n' '#!cameo' '{title}|{for c in channels}{c.name}={if c.enabled}Y{else}N{end};{end}' > "$work/a.cameot"
printf '%s\n' '#!liquid' '{{ title }}|{% for c in channels %}{{ c.name }}={% if c.enabled %}Y{% else %}N{% endif %};{% endfor %}' > "$work/b.cameot"
printf '%s\n' 'Clock &amp; acquisition|Reference=Y;Auxiliary=N;' > "$work/expected"
for target in a b; do
    dotnet "$cli" template render "$work/$target.cameot" "$schema" "$data" --html > "$work/$target.html"
    diff -u "$work/expected" "$work/$target.html"
done
dotnet "$cli" template emit-csharp "$work/a.cameot" "$schema" > "$work/CameoView.g.cs"
dotnet "$cli" config export "$schema" "$data" > "$work/input.json"
printf '%s\n' '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>' > "$work/Test.csproj"
printf '%s\n' 'using var json = System.Text.Json.JsonDocument.Parse(System.Console.In.ReadToEnd());' 'CameoView.Write(json.RootElement, System.Console.Out, html: true);' > "$work/Program.cs"
dotnet build -c Release "$work/Test.csproj" -v quiet
test -d "$work/bin/Release/net11.0" || exit 1
dotnet "$work/bin/Release/net11.0/Test.dll" < "$work/input.json" > "$work/c.html"
diff -u "$work/expected" "$work/c.html"
sha256sum "$work/"*.html
```

## Mutation experiment

Stryker.NET 5.2.0 ran on Windows on the scanner at 5d45918. The isolated
test project used the [previous archive procedure](templates-verification.md#mutation-scope)
with the same package references and the 15 TemplateEngineTests cases
at this commit. The first isolated build failed because that archive
did not contain the repository seed helper. The rerun substituted its
default string literal `"0000KOIPe0C6"` for `Properties.Prop.Seeds.CsCheckSeed`
in the scratch test file. No seed override was added to the repository.
The archived source range begins at `bool raw =` and ends before
`int start = at, depth`. The run is confined to handling opaque regions,
excluding later code generation, encoding and the rest of the compiler.

```powershell
if (!(Test-Path -LiteralPath . -PathType Container)) { throw 'Checks directory required' }
$env:DOTNET_PROCESSOR_COUNT = 2
dotnet stryker -p Cameo.csproj -m '**/TemplateSyntax.cs{2576..3156}' -c 2 --configuration Release -r Json -r ClearText
```

Stryker reported 91.30% for this selected range, with 20 killed, two
surviving and one timeout among 23 selected mutations. The timeout removed
the advancing call from the delimiter scan. It is counted separately
from assertion failures here. Stryker discarded uncompilable mutations
including changes outside the selected range. One survivor changed
`stop < 0` to `stop <= 0`. A match cannot be at zero because the search
starts after an opening marker. This is a source-level observation.
The second removed diagnostic text. Follow-up tests check the exact
missing delimiter in both errors. The mutation score was not recomputed.
