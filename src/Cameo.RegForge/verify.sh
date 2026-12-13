#!/usr/bin/env bash
# Run from the Cameo root with an adjacent RegForge checkout or an explicit MSBuild root.
set -euo pipefail
root=src/Cameo.RegForge
test -d "$root"
dotnet build "$root" -c Release -m:3 "$@"
adapter="$root/bin/Release/net11.0/Cameo.RegForge.dll"
tmp=$(mktemp -d)
test -d "$tmp"
trap 'rm -f "$tmp/bad.json" "$tmp/out" "$tmp/err"; rmdir "$tmp"' EXIT
dotnet "$adapter" "$root/block.json" > "$tmp/out"
grep -q 'sample_1' "$tmp/out"
sed 's/"offset": 16/"offset": 0/' "$root/block.json" > "$tmp/bad.json"
if dotnet "$adapter" "$tmp/bad.json" > "$tmp/out" 2> "$tmp/err"; then exit 1; fi
test ! -s "$tmp/out"
grep -Ei 'overlap|collision|offset|address' "$tmp/err"
echo VERIFIED-RegForge
