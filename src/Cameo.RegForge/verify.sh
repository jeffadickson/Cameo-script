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
dotnet "$adapter" "$root/components.json" > "$tmp/out"
for word in counter interrupt_pending interrupt_enable fifo_data fifo_level gpio_direction timer_ticks telemetry_1 version scratch statistics_errors; do
    grep -q "channel_$word" "$tmp/out"
done
sed 's/"component": "telemetry"/"component": "gpio"/' "$root/components.json" > "$tmp/bad.json"
if dotnet "$adapter" "$tmp/bad.json" > "$tmp/out" 2> "$tmp/err"; then exit 1; fi
grep -q 'stride overlaps' "$tmp/err"
test ! -s "$tmp/out"
dotnet "$adapter" "$root/block.json" --template "$root/register-map.cameot" > "$tmp/out"
grep -Fq '| sample_1 | 20 | 32 | Standard |' "$tmp/out"
grep -Fq '48.00 MHz' "$tmp/out"
if dotnet "$adapter" "$tmp/bad.json" --template "$root/register-map.cameot" > "$tmp/out" 2> "$tmp/err"; then exit 1; fi
test ! -s "$tmp/out"
echo VERIFIED-RegForge-components-and-native-template
