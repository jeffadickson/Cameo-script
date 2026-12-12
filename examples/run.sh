#!/usr/bin/env bash
# Exercise the same CLI, formatter, hermetic, embedded, and host entry points a user invokes.
set -euo pipefail
cd "$(dirname "$0")/.."
output=$(mktemp)
trap 'rm -f "$output"' EXIT
cli=src/Cameo.Cli/bin/Release/net11.0/cameo.dll

# Every shipped Cameo 1.0 example must satisfy canonical formatting.
dotnet "$cli" fmt --check examples/*.cameo examples/lib/*.cameo

# Library contracts must fail the process when an expectation fails.
dotnet "$cli" check --strict examples/report-tests.cameo
dotnet "$cli" run --hermetic examples/report-tests.cameo
dotnet "$cli" run --jit examples/report-tests.cameo

for name in 01-file-organizer 02-csv-report 03-json-client 04-async-workflow 06-stock-report 07-recursion-and-captures 08-file-futures 09-explicit-recovery 10-cancellation-deadlines 11-tagged-results 12-recover-deadline 13-using-resource 14-pipelines-and-results 15-interfaces 27-structured-telemetry-pipeline; do
  dotnet "$cli" check --strict "examples/$name.cameo"
  dotnet "$cli" run "examples/$name.cameo" examples/fixtures > "$output"
  diff -u "examples/$name.expected" "$output"
done

for name in 16-hermetic-engineering 18-functional-modeling 19-hermetic-build-graph 20-algebraic-expr-eval 21-state-machine-protocol 22-railway-etl-pipeline 23-scientific-monte-carlo 24-tail-recursive-algorithms 25-board-bringup-config 28-protocol-frame-codec 29-report-generation; do
  dotnet "$cli" check --strict "examples/$name.cameo"
  dotnet "$cli" run --hermetic "examples/$name.cameo" > "$output"
  diff -u "examples/$name.expected" "$output"
done

for name in 07-recursion-and-captures 18-functional-modeling 20-algebraic-expr-eval 21-state-machine-protocol 22-railway-etl-pipeline 23-scientific-monte-carlo 24-tail-recursive-algorithms 28-protocol-frame-codec; do
  dotnet "$cli" run --jit "examples/$name.cameo" > "$output"
  diff -u "examples/$name.expected" "$output"
done

dotnet "$cli" embed --boot-only-closures examples/17-embed-axi-debug.cameo > /dev/null
dotnet "$cli" embed --boot-only-closures examples/26-rtos-dma-supervisor.cameo > /dev/null
dotnet examples/host/bin/Release/net11.0/CameoHost.dll examples/05-embedded-events.cameo > "$output"
diff -u examples/05-embedded-events.expected "$output"
echo 'Cameo examples: 29 passed (fmt --check, check --strict, CLI, --hermetic, --jit, Cameo.Embed static compiler, and managed host)'
