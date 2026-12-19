#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT"

echo "== build"
dotnet build Cameo.slnx -c Release -v quiet

echo "== tests"
# The differential runner now has its own output directory. These three
# consumers can share the read-only Release binaries. Reap every job even
# on failure so the next build never races a previous check.
dotnet test Cameo.slnx -c Release --no-build --verbosity minimal &
managed=$!
echo "== Cameo examples"
bash examples/run.sh &
examples=$!

(
echo "== Cameo.Embed static C++20 VM"
if command -v g++ >/dev/null 2>&1; then
  bash embed/cameo_embed/run.sh
else
  echo "skipped (g++ not installed)"
fi

echo "== Rust cameo-parser & differential conformance"
if command -v cargo >/dev/null 2>&1; then
  CAMEO_BIN="$ROOT/src/Cameo.Cli/bin/Release/net11.0/cameo" \
    cargo test --manifest-path rust/cameo-parser/Cargo.toml
else
  echo "skipped (cargo not installed)"
fi

echo "== StrictDoc requirements"
if command -v strictdoc >/dev/null 2>&1; then
  SDOC_TMP="$(mktemp -d)"
  trap 'rm -rf "$SDOC_TMP"' EXIT
  strictdoc export --formats=html,reqif-sdoc --output-dir "$SDOC_TMP" .
  echo "StrictDoc export & traceability validation passed"
else
  echo "skipped (strictdoc not installed)"
fi

echo "== vscode extension"
if command -v node >/dev/null 2>&1; then
  CAMEO_BIN="$ROOT/src/Cameo.Cli/bin/Release/net11.0/cameo"
  if [ -x "$CAMEO_BIN" ]; then
    node editors/vscode/test.js "$CAMEO_BIN"
  else
    node editors/vscode/test.js
  fi
else
  echo "skipped (node not installed)"
fi

) &
other=$!
status=0
for job in "$managed" "$examples" "$other"; do
  wait "$job" || status=1
done
if (( status )); then exit "$status"; fi

echo "== Cameo.Jaq optional bridge"
JAQNET_PATH="${JAQNET_DIR:-$ROOT/../JaqNet}"
if [ -f "$JAQNET_PATH/src/JaqNet/JaqNet.csproj" ]; then
  dotnet test "$ROOT/tests/Cameo.Jaq.Tests/Cameo.Jaq.Tests.csproj" -c Release -p:JaqNetDir="$JAQNET_PATH" --verbosity minimal
else
  echo "skipped (JaqNet not found at $JAQNET_PATH)"
fi

echo "all checks passed"
