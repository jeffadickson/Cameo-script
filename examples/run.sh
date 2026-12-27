#!/usr/bin/env bash
# Exercise the same CLI, formatter, hermetic, embedded, and host entry points a user invokes.
set -euo pipefail
cd "$(dirname "$0")/.."
# Native Windows console output uses CRLF even with LF fixtures.
diff_flags=(-u)
if [[ ${OS:-} == Windows_NT ]]; then diff_flags+=(--strip-trailing-cr); chcp.com 65001 >/dev/null || true; fi # UTF-8 between programs
output=$(mktemp)
trap 'rm -f "$output"' EXIT
cli=src/Cameo.Cli/bin/Release/net11.0/cameo.dll

# Every shipped Cameo 1.0 example must satisfy canonical formatting.
dotnet "$cli" fmt --check examples/*.cameo examples/lib/*.cameo examples/lib/engineering/*.cameo
dotnet "$cli" lib check engineering.waveform examples
dotnet "$cli" lib docs report examples > "$output"
diff "${diff_flags[@]}" docs/report-api.md "$output"

# Library contracts must fail the process when an expectation fails.
dotnet "$cli" check --strict examples/report-tests.cameo
dotnet "$cli" run --hermetic examples/report-tests.cameo
dotnet "$cli" run --jit examples/report-tests.cameo
dotnet "$cli" check --strict examples/presentation-tests.cameo
dotnet "$cli" run --hermetic examples/presentation-tests.cameo
dotnet "$cli" run --jit examples/presentation-tests.cameo

# Test a real CLI result document plus malformed and unsuccessful evidence.
dotnet "$cli" check --strict examples/verification.cameo examples/report-bench.cameo
dotnet "$cli" test --json examples/report-tests.cameo > "$output"
dotnet "$cli" run examples/verification.cameo "$output" text | grep -F '100.00 %' >/dev/null
printf '%s\n' '[{"file":"failed","outcome":"RuntimeFailed","passed":false}]' > "$output"
status=0
result=$(dotnet "$cli" run examples/verification.cameo "$output" markdown) || status=$?
[[ $status == 1 && $result == *RuntimeFailed* ]]
for bad in '[]' 'null' '[{}]' '[{"file":"a","outcome":"Completed","passed":false}]'; do
  printf '%s\n' "$bad" > "$output"
  status=0
  dotnet "$cli" run examples/verification.cameo "$output" text 2>/dev/null || status=$?
  [[ $status == 2 ]]
done
dotnet "$cli" run examples/report-bench.cameo json > "$output"
dotnet "$cli" run examples/report-bench.cameo html "$output" | grep -F 'Regression comparison' >/dev/null

dotnet "$cli" check --strict examples/31-unicode.cameo examples/cookbook.cameo examples/profile-kernel.cameo examples/list-bench.cameo
for mode in --hermetic --jit; do
  dotnet "$cli" run "$mode" examples/31-unicode.cameo > "$output"
  diff "${diff_flags[@]}" examples/31-unicode.expected "$output"
  dotnet "$cli" run "$mode" examples/cookbook.cameo > "$output"
  diff "${diff_flags[@]}" examples/cookbook.expected "$output"
  [[ $(dotnet "$cli" run "$mode" examples/profile-kernel.cameo | tr -d '\r') == 5000150000 ]]
done

# What a script logs must not mix with what it prints.
dotnet "$cli" check --strict examples/33-logging.cameo
dotnet "$cli" run --hermetic --log examples/33-logging.cameo > "$output" 2> "$output.log"
diff "${diff_flags[@]}" examples/33-logging.expected "$output"
grep -q "warn  examples/33-logging.cameo:.*: no price  count=3  item=ink" "$output.log"
rm -f "$output.log"

# Scheduling is deliberately outside the hermetic profile. The fixture
# coordinates with futures, without relying on a timing race.
dotnet "$cli" check --strict examples/30-async-reports.cameo
dotnet "$cli" run examples/30-async-reports.cameo > "$output"
diff "${diff_flags[@]}" examples/30-async-reports.expected "$output"
dotnet "$cli" run --jit examples/30-async-reports.cameo > "$output"
diff "${diff_flags[@]}" examples/30-async-reports.expected "$output"

for name in 01-file-organizer 02-csv-report 03-json-client 04-async-workflow 06-stock-report 07-recursion-and-captures 08-file-futures 09-explicit-recovery 10-cancellation-deadlines 11-tagged-results 12-recover-deadline 13-using-resource 14-pipelines-and-results 15-interfaces 27-structured-telemetry-pipeline; do
  dotnet "$cli" check --strict "examples/$name.cameo"
  dotnet "$cli" run "examples/$name.cameo" examples/fixtures > "$output"
  diff "${diff_flags[@]}" "examples/$name.expected" "$output"
done

for name in 16-hermetic-engineering 18-functional-modeling 19-hermetic-build-graph 20-algebraic-expr-eval 21-state-machine-protocol 22-railway-etl-pipeline 23-scientific-monte-carlo 24-tail-recursive-algorithms 25-board-bringup-config 28-protocol-frame-codec 29-report-generation 32-tagged-templates; do
  dotnet "$cli" check --strict "examples/$name.cameo"
  dotnet "$cli" run --hermetic "examples/$name.cameo" > "$output"
  diff "${diff_flags[@]}" "examples/$name.expected" "$output"
done

for name in 07-recursion-and-captures 18-functional-modeling 20-algebraic-expr-eval 21-state-machine-protocol 22-railway-etl-pipeline 23-scientific-monte-carlo 24-tail-recursive-algorithms 28-protocol-frame-codec 32-tagged-templates; do
  dotnet "$cli" run --jit "examples/$name.cameo" > "$output"
  diff "${diff_flags[@]}" "examples/$name.expected" "$output"
done

dotnet "$cli" embed --boot-only-closures examples/17-embed-axi-debug.cameo > /dev/null
dotnet "$cli" embed --boot-only-closures examples/26-rtos-dma-supervisor.cameo > /dev/null
dotnet examples/host/bin/Release/net11.0/CameoHost.dll examples/05-embedded-events.cameo > "$output"
diff "${diff_flags[@]}" examples/05-embedded-events.expected "$output"
echo 'Cameo examples: 32 passed (fmt --check, check --strict, CLI, --hermetic, --jit, Cameo.Embed static compiler, and managed host)'

# Exercise configuration and template commands through the same CLI as users.
cfg=examples/config
test -d "$cfg"
schema="$cfg/capture.schema.json"
dotnet "$cli" config check "$schema" "$cfg/capture.cameo"
dotnet "$cli" config diff "$schema" "$cfg/capture.cameo" "$cfg/bench.yaml" > "$output"
grep -Eq '^\[\][[:space:]]*$' "$output"
dotnet "$cli" config export "$schema" "$cfg/bench.yaml" --override "$cfg/fast.toml" > "$output"
grep -Eq '"hz":[ ]*96000' "$output"
dotnet "$cli" template check "$cfg/capture.cameot" "$schema"
dotnet "$cli" template render "$cfg/capture.cameot" "$schema" "$cfg/bench.yaml" --html > "$output"
grep -q '960 samples at 48000 Hz take 20' "$output"
dotnet "$cli" config export "$cfg/port.schema.json" "$cfg/port.config.json" > "$output"
grep -Fq '"address":0' "$output"
dotnet "$cli" template preview "$cfg/plurals.cameot" "$cfg/localized.schema.json" "$cfg/localized.config.json" --locale pl-PL > "$output"
grep -Fq '2 kanały' "$output"
echo 'Cameo-config example passed'

# Exercise the native template frontend, SI formatting, HTML encoding and both branches.
dotnet "$cli" template render "$cfg/channels.cameot" "$cfg/channels.schema.json" "$cfg/channels.config.json" --html > "$output"
diff "${diff_flags[@]}" "$cfg/channels.expected" "$output"
echo 'Native Cameo template example passed'

# Verify typed partials, inheritance and per-row arithmetic in the native VM.
dotnet "$cli" template check "$cfg/timing.cameot" "$cfg/channels.schema.json"
dotnet "$cli" template render "$cfg/timing.cameot" "$cfg/channels.schema.json" "$cfg/channels.config.json" --html > "$output"
grep -Fq '<h1>Clock &amp; acquisition</h1>' "$output"
grep -Fq '<p>Reference: 1.25 MHz (800.0 ns)</p>' "$output"
grep -Fq '<p>Auxiliary: inactive</p>' "$output"
echo 'Cameo Templates VM example passed'

# Compile the emitted renderer in an isolated SDK project with no Cameo reference.
(
    test -d "$cfg" && test -d "$(dirname "$cli")" || exit 1
    view=$(mktemp -d ./cameo-view.XXXXXXXX)
    test -d "$view" && [[ "$view" == ./cameo-view.???????? ]] || exit 1
    trap 'rm -rf -- "$view"' EXIT
    # Project the same fields as HTML and as separate string encodings.
    { printf '%s\n' '#!cameo' '{title:csv}|{title:jsonstr}|{title:url}'; tail -n +2 "$cfg/portable.cameot"; } > "$view/compare.cameot"
    cp "$cfg/line.partial.cameot" "$view/"
    tail -n +2 "$cfg/indented.cameot" >> "$view/compare.cameot"
    cp "$cfg/measure.partial.cameot" "$view/"
    tail -n +2 "$cfg/math-view.cameot" >> "$view/compare.cameot"
    printf '%s\n' '{for i, c in channels}{plural i}one{else}other{end}{end}' >> "$view/compare.cameot"
    template="$view/compare.cameot"
    contract="$cfg/channels.schema.json"
    dotnet "$cli" template emit-csharp "$template" "$contract" > "$view/CameoView.g.cs"
    cat > "$view/Standalone.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
</Project>
PROJECT
    cat > "$view/Program.cs" <<'CS'
using System;
using System.IO;
using System.Text.Json;

// Reuse one compiled view with new data. Validate limits independently
// from the CLI comparison, including empty-list iteration semantics.
using var model = JsonDocument.Parse(Console.In.ReadToEnd());
var root = model.RootElement;
var rows = root.GetProperty("channels").GetArrayLength();
CameoView.Write(root, Console.Out, html: true, maxIterations: 4 * rows);
try
{
    CameoView.Write(root, TextWriter.Null, maxCharacters: 0);
    throw new Exception("Expected output limit");
}
catch (InvalidDataException) { }
if (rows != 0)
{
    try
    {
        CameoView.Write(root, TextWriter.Null, maxIterations: rows - 1);
        throw new Exception("Expected iteration limit");
    }
    catch (InvalidDataException) { }
}
CS
    dotnet build "$view/Standalone.csproj" -c Release -v quiet
    test -d "$view/bin/Release/net11.0" || exit 1
    printf '%s\n' '{"title":"Empty","channels":[]}' > "$view/empty.json"
    printf '%s\n' '{"title":"<café>","channels":[{"name":"{quoted} & \"ok\"","enabled":false,"hz":2}]}' > "$view/one.json"
    printf '%s\n' '{"title":"Edges","channels":[{"name":"zero","enabled":true,"hz":0},{"name":"round","enabled":true,"hz":3000000},{"name":"small","enabled":true,"hz":0.125},{"name":"large","enabled":true,"hz":1e12}]}' > "$view/edges.json"
    for input in "$cfg/channels.config.json" "$view/empty.json" "$view/one.json" "$view/edges.json"; do
        dotnet "$cli" config export "$contract" "$input" > "$view/data.json"
        dotnet "$cli" template render "$template" "$contract" "$input" --html > "$view/expected"
        dotnet "$view/bin/Release/net11.0/Standalone.dll" < "$view/data.json" > "$view/actual"
        diff -u "$view/expected" "$view/actual"
    done
    # Compare the published UTF-8 file with the ordinary CLI path in this isolated directory.
    dotnet "$cli" template stream "$cfg/browser.cameot" "$cfg/browser.schema.json" "$cfg/browser.config.json" "$view/report.txt"
    dotnet "$cli" template render "$cfg/browser.cameot" "$cfg/browser.schema.json" "$cfg/browser.config.json" > "$view/expected.txt"
    diff -u "$view/expected.txt" "$view/report.txt"
    echo 'Cameo Templates standalone C# parity passed'
)

# Resolve inherited content and a typed slot through the public file workflow.
dotnet "$cli" template render "$cfg/component.cameot" "$cfg/channels.schema.json" "$cfg/channels.config.json" > "$output"
grep -Fq '<h1>Clock &amp; acquisition overview</h1>' "$output"
grep -Fq '<p>Clock &amp; acquisition</p>' "$output"
echo 'Cameo component example passed'

# Exercise the incremental workflow without modifying the sample tree.
(
    work=$(mktemp -d)
    test -d "$work" || exit 1
    trap 'rm -f "$work"/{clocks.txt,report.html,.cameo-dependencies.json}; rmdir "$work"' EXIT
    dotnet "$cli" config plan "$cfg/incremental.json" "$work" > "$output"
    test ! -f "$work/clocks.txt"
    dotnet "$cli" config generate "$cfg/incremental.json" "$work" > "$output"
    grep -Fq '    - Reference' "$work/clocks.txt"
    dotnet "$cli" config plan "$cfg/incremental.json" "$work" > "$output"
    grep -Fq '"reused":true' "$output"
    echo 'Cameo incremental generation passed'
)

dotnet "$cli" template preview "$cfg/localized.cameot" "$cfg/localized.schema.json" "$cfg/localized.config.json" --locale de-DE > "$output"
grep -Fq '2 channels at 1.234,50 Hz' "$output"
echo 'Cameo locale preview passed'

if command -v node >/dev/null 2>&1; then
    node "$cfg/browser.test.cjs" "$cli"
else
    echo 'Browser comparison skipped (Node unavailable)'
fi
