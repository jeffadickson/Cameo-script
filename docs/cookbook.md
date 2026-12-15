# Cameo cookbook

Start in the repository root with the Release CLI on your path. The [companion script](../examples/cookbook.cameo) runs without files, network or a clock. Its [expected output](../examples/cookbook.expected) is the same under both modes.

```sh
cameo check --strict examples/cookbook.cameo
cameo run --hermetic examples/cookbook.cameo
cameo run --jit examples/cookbook.cameo
```

## 1. Assemble a large table

Reserve once with `let rows: List<integer> = List.new(1000)`, then push each value. Capacity creates no elements. Use `let before = snapshot(rows)` to preserve an independent version. The page `[-1, ...before, 1000]` has 1,002 rows. Adding to the original leaves the snapshot alone. Pushing into the snapshot throws.

For many appends, avoid repeatedly copying a growing prefix with `rows = rows + [i]`. Run [list-bench](../examples/list-bench.cameo) with ordinary `run` and `run --jit`. It checks equal JSON before timing each strategy at 10, 250, 1,000 and 10,000 rows. Read the iteration count alongside ns/op. A single iteration is a sample, not a stable estimate.

## 2. Check telemetry before calculating

Decode CSV and JSON into the same Reading schema. Check each Result before extracting values from external input. The companion uses known good fixtures and separately checks that an invalid current reports the amps path. The two powers are 3 V × 2 A and 5 V × 4 A. Their mean is 13 W. Conversion to watts precedes extracting the scalar.

For a batch pipeline, run `cameo run examples/27-structured-telemetry-pipeline.cameo examples/fixtures`. This hosted example also exercises cancellation and cleanup.

## 3. Compose and compare reports

```cameo
import { report, section, ReportBuilder, renderMarkdown } from "lib.report"
let doc = report("Regression Results", (d: ReportBuilder) => {
    d.heading("Overview")
    d.metric("Passed", "1410")
    section(d, "Performance", (s: ReportBuilder) => {
        s.paragraph("Release configuration")
        s.barChart("Time", ["A", "B"], [1.0, 2.0], "ms")
    })
})
print(renderMarkdown(doc))
```

Save alongside the other examples so the imports resolve. Use a Measurement for numerical comparisons. A metric absent from the previous document is ADDED. Keep metrics at document scope. The [presentation tests](../examples/presentation-tests.cameo) demonstrate section errors, a rejected writer and voltage formatting. See [reporting](report.md) for baseline files, snapshots, charts and themes.

## 4. Diagnose a slow script

Run `cameo run --profile --jit examples/profile-kernel.cameo` and repeat without `--jit`. Both print 5000150000. Inspect the separate JSON on stderr. A function with zero tiered calls never entered the automatic tier through the observed path. Check attempts and failure before attributing costs to generated code. Separate process startup from in-process timing. [JIT notes](jit.md) describe the scope.

## 5. Traverse a dependency graph

Run `cameo run --hermetic examples/19-hermetic-build-graph.cameo`. The diamond shares the math target. The expected order visits it once and sums 350 ms of modeled work. Track active visits separately from completed visits to distinguish cycles from sharing. The second graph reports a cycle at `//cycle:a`. This is a planner. For bounded execution and sibling failure handling, see the task group in recipe 2.

## 6. Read chunked logs

Retain the suffix after the last newline. The companion splits ERR across chunks, uses anchored regular expressions and counts one error and one malformed line. For production choose a maximum pending line size and a policy for a final unterminated line. This fixture ends at a newline.

## 7. Check register bits before deployment

The companion masks bit 2 in two synthetic words. Only 0x05 is ready. For the static profile, run `cameo embed --boot-only-closures examples/17-embed-axi-debug.cameo`. That generates a module. The [embedded guide](embed.md) describes host differential testing and target constraints. A passing host check cannot establish board wiring or peripheral timing.

## 8. Check a circuit time constant

The reference for an ideal 2 kΩ and 5 nF network is 10 µs. The script checks absolute error below 1e-15 seconds and calls `tau.format("eng:F2")` on the SharpUnits quantity. That call chooses the prefix, rounds to two places and includes the unit. Both `tostring(tau)` and `$"{tau}"` use the default quantity format. For a plain, untyped number, `$"{0.00001:.2si}s"` supplies only the numeric formatting and prefix. The caller owns the unit suffix in that form. When comparing exported SPICE data, convert the measured time to seconds and document the crossing and tolerances. Keep absent crossings unknown. This example calculates an analytical reference only.

## 9. Present coverage without hiding gaps

The fixture distinguishes 0 of 2 (0.00%) from 0 of 0 (unknown), rejects impossible counts and checks 3 of 4 (75.00%). Carry the tested revision, instrumentation and filter with both line and branch counts. Use separate metrics per scope. See [verification evidence](reliability-verification.md) for actual measurements.

## 10. Trace a mutation result

The final record round-trips a requirement ID, source revision, replay seed and synthetic outcomes through typed JSON. A 75% score for three killed and one surviving mutant says nothing about untested locations. Keep timeouts and invalid mutants separate. Look up [CAMEO-RR-017](requirements/cameo-reliability.sdoc) and its verification entry for the actual formatting campaign.

The repository gate runs the deterministic companion and checks the benchmark scripts. Machine-dependent list timings stay outside the golden output.

## 11. Build a batch of reports

Run the [async reports example](../examples/30-async-reports.cameo) in the
ordinary managed profile. It needs the scheduler and uses no external service.

```sh
cameo check --strict examples/30-async-reports.cameo
cameo run examples/30-async-reports.cameo
cameo run --jit examples/30-async-reports.cameo
```

For one input, transform the future before waiting. The callback to `map`
returns a plain value. The callback to `andThen` starts another operation.

```cameo
fn lookup(name: string) -> Future<string> {
    return Future.ready($"Report for {name}")
}
fn preview(raw: string) -> Result<string, FutureError> {
    let title = try Future.ready(raw)
        .map((s: string) => s.trim())
        .andThen(lookup)
        .result()
    return ok(title)
}
print(preview(" Timing ").value())
```

For a batch, start the children inside `TaskScope.joinAll`. Gather pages
with `Future.all(jobs)` so the titles keep their input order. In the example,
`unwrapOr([])` supplies a temporary body value on failure. The scope still
reports failed children, so the outer caller cannot publish a partial batch
as a success. The three pages are Timing, Coverage and Power.

A separate preview uses `Future.any`. The cached value is already ready.
A failed future could also win, and the other job keeps running. Use
`recover` only when every error kind warrants the fallback. To handle
only a timeout, use [example 12](../examples/12-recover-deadline.cameo).

The last block discards two handles deliberately. The scope returns both
errors, timing first and power second. Compare the four output lines with
[the golden file](../examples/30-async-reports.expected). For sibling
cancellation instead, use the [telemetry task group](../examples/27-structured-telemetry-pipeline.cameo).

## Reuse a library from another directory

Place `wave.cameo` in `lib/` next to the calling script and write
`use wave`. Run `cameo run --hermetic examples/cookbook.cameo` to see
the same convention with `use report { ... }`. Resolution starts at the
entry file even when the shell starts in another directory.

## Distribute a waveform library

Use an existing, separate project directory called `demo`. From the
repository root, package the source modules and install the dependency first.

```sh
cameo lib pack scaling scaling.cameopkg examples
cameo lib pack engineering.waveform waveform.cameopkg examples
cameo lib install scaling.cameopkg demo
cameo lib install waveform.cameopkg demo
cameo lib check engineering.waveform demo
```

In `demo/main.cameo`, calibrate samples without changing the input list.

```swift
use engineering.waveform as wf
let raw = [-2, 0, 3]
let calibrated = wf.calibrated(raw, 4)
test.expectEq(calibrated[0], -8)
test.expectEq(raw[0], -2)
```

Run `cameo run --hermetic demo/main.cameo`. Installing the waveform
package first reports a missing dependency. Existing installations and
archive files are preserved on retries.

## 12. Share a typed acquisition configuration

The [acquisition module](../examples/lib/acquisition.cameo) exports one
immutable record and a named preset. In [the runnable cookbook](../examples/cookbook.cameo)
the caller checks positive counts and a positive rate before computing
the duration. At 48,000 samples per second, 960 samples span 20 ms.

```swift
use acquisition { Acquisition, bench, validAcquisition }
test.expect(validAcquisition(bench))
test.expect(!validAcquisition(bench with { sampleRateHz = 0 }))
test.expect(!validAcquisition(bench with { samples = -1 }))
```

Run `cameo run --hermetic examples/cookbook.cameo`. A misspelled field
or a string in an integer field fails checking. Numeric bounds remain
application rules. Hermetic code can still compute or loop. For untrusted
inputs prefer data decoding and enforce host resource limits.

To distribute a reusable function, run `cameo lib check scaling examples`,
then `cameo lib pack scaling scaling.cameopkg examples`. Install the archive
into a separate project following the [library guide](libraries.md).

## 13. Move a configuration into Cameo-config

Keep the old exporter available during migration. Start with one known-good
configuration, such as a 960-sample capture at 48 kHz. Save the resolved data
as JSON, removing any values that will become derived fields. Translate the
required keys, ranges and defaults into a [schema](../examples/config/capture.schema.json).
Move equations into x-derived and mark only the fields that local operators
can change with x-override.

```sh
test -d examples/config || exit 1
cfg=examples/config
s="$cfg/capture.schema.json"
cameo config diff "$s" "$cfg/bench.yaml" "$cfg/capture.cameo"
cameo config export "$s" "$cfg/bench.yaml" --override "$cfg/fast.toml"
cameo config explain "$s" "$cfg/bench.yaml" /hz --override "$cfg/fast.toml"
cameo template render "$cfg/capture.cameot" "$s" "$cfg/capture.cameo" --html
```

Expect an empty difference array, then 96,000 Hz and 10 ms for the overridden
capture. The last command uses the original record and produces a 20 ms report.
Try changing the YAML frequency to `48 V`. Validation should stop the render.
Restore the frequency and try an override of samples. The schema authorizes
only hz.

For CUE migrations, keep evaluating any disjunctions, comprehensions or
constraints outside the supported subset in CUE until you have an equivalent
checked rule. For IKL, export resolved values and preserve units and override
precedence explicitly. Neither file syntax is imported directly. Compare
successful exports and rejected fixtures before changing the consuming
application. See the [configuration guide](cameo-config.md) for policies,
batch generation, embedded constants and reusable RegForge components.

### Process a batch with one schema and one template

For a .NET host that reads many captures, prepare the schema and template
once. Run this from the repository root with a reference to Cameo.
For a .NET 11 file-based app saved in the root, prepend
`#:property PublishAot=false` and `#:project src/Cameo/Cameo.csproj` on
separate lines. This example uses the managed JSON serialization path.

```csharp
using Cameo;
using System.Text.Json.Nodes;

const string directory = "examples/config";
if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
var schema = JsonNode.Parse(File.ReadAllText(
    Path.Combine(directory, "capture.schema.json")))!.AsObject();
var plan = ConfigSchema.Compile(schema);
var report = plan.CompileTemplate("{title} {ms:.1f} ms");

var baseline = ConfigSource.Parse("""{"samples":960,"hz":"48 kHz"}""", "base.json");
var fast = ConfigSource.Parse("""{"hz":"96 kHz"}""", "fast.json");
Console.WriteLine(report.Render(plan.Resolve(baseline)));
var changed = plan.Compose([new(baseline), new(fast, Override: true)]);
Console.WriteLine(report.Render(changed));
Console.WriteLine(changed.Explain("/hz").Last().File);
```

Expect `Acquisition 20.0 ms`, `Acquisition 10.0 ms` and `fast.json`.
The override applies only to the second snapshot. Catch `ConfigException`
per document and inspect `Issues` to continue after a bad input. Compile a
new plan and report when the schema changes. The [runnable host](../examples/template-host/Program.cs)
also compares cached and compiled rendering with a changing list of values.

## 14. Render a channel report with Cameo templates

The [channel schema](../examples/config/channels.schema.json) normalizes input
frequencies to Hz. Inside a loop, each channel has its own boolean flag.

```text
{for channel in channels}{channel.name}: {if channel.enabled}{channel.hz:.2si}Hz{else}off{end}
{end}
```

Run the [HTML version](../examples/config/channels.cameot) from the project root.

```sh
test -d examples/config || exit 1
cfg=examples/config
cameo template check "$cfg/channels.cameot" "$cfg/channels.schema.json"
cameo template render "$cfg/channels.cameot" "$cfg/channels.schema.json" "$cfg/channels.config.json" --html
```

Expect 1.25 MHz and an inactive auxiliary row. Try misspelling `channel.hz`
in the disabled branch and run check again. You get a source location before
any data is rendered. See the [syntax guide](cameo-config.md#templates-and-builds)
for partials, literal braces, formatting and legacy Liquid files.

## 15. Share a layout and calculate periods in the report

The [timing template](../examples/config/timing.cameot) inherits the title
from [page](../examples/config/page.layout.cameot) and fills its body.
Use named arguments to make the units clear at the call site.

```text
{include "rate" with label = clock.name, frequency = clock.hz}
```

The [rate partial](../examples/config/rate.partial.cameot) accepts a string
and a number. The caller has already checked that frequency is positive and
the schema has normalized it to Hz.

```text
{param label: string}
{param frequency: number}
{let periodNs = 1000000000.0 / frequency ~}
<p>{label}: {frequency:.2si}Hz ({periodNs:.1f} ns)</p>
```

```sh
test -d examples/config || exit 1
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
cameo config generate examples/config/timing.json "$out"
cat "$out/timing.html"
```

The reference clock has an 800.0 ns period. The auxiliary channel is inactive.
Run the same generation command again to see an empty list of changed files.
For a .NET host, keep a [TemplateCache](templates.md) and stream each checked
model to a TextWriter.

## 16. Ship a .NET view without a template runtime

A build that knows the data can publish the rendered text directly.
For a desktop application receiving new clock data, start with
[portable.cameot](../examples/config/portable.cameot). It renders an
indexed list, preserves CSS verbatim and supplies an empty state.

```sh
test -d examples/config || exit 1
cfg=examples/config
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
cameo template emit-csharp "$cfg/portable.cameot" "$cfg/channels.schema.json" > "$out/CameoView.g.cs" || exit 1
cameo config export "$cfg/channels.schema.json" "$cfg/channels.config.json" > "$out/data.json" || exit 1
```

Compile the generated file into the application. Call
`CameoView.Write(model.RootElement, writer, html: true)` with a JsonDocument
containing normalized data. The reference and auxiliary clocks are numbered
0 and 1. An empty array produces “No clocks”. The
[portable profile](templates.md#deploy-a-standalone-c-view) explains the
limits. The [example suite](../examples/run.sh) builds a separate .NET
project with no Cameo dependency and compares all three input shapes.

## 17. Quote fields for their destination

Given a string field called `title` with the value `Clock & acquisition`,
these plain-text insertions produce different representations.

| Template | Output |
| --- | --- |
| `{title:csv}` | `"Clock & acquisition"` |
| `{title:url}` | `Clock%20%26%20acquisition` |

For a list of names, this compact example quotes each name once and
leaves no trailing comma. An empty collection writes no fields.

```text
#!cameo
{for clock in channels}{clock.name:csv}{#between},{end}
```

For JSON string values use `{title:jsonstr}`. Use the config export
command to serialize an entire document.

## 18. Check HTML contexts

Render the [context example](../examples/config/contexts.cameot) without a flag.

```sh
test -d examples/config || exit 1
cfg=examples/config
cameo template render "$cfg/contexts.cameot" "$cfg/channels.schema.json" "$cfg/channels.config.json"
```

Notice the encoded ampersand in the heading. Remove `:url` from a copy
of the link and run `template check` to see the context diagnostic.

## 19. Compose typed slots and inherited content

The [component view](../examples/config/component.cameot) adds a suffix
to its inherited heading. Its [panel](../examples/config/panel.partial.cameot)
passes the caption to a typed caller block.

```sh
test -d examples/config || exit 1
cfg=examples/config
cameo template render "$cfg/component.cameot" "$cfg/channels.schema.json" "$cfg/channels.config.json"
```

Change the slot type in a copy from string to integer to check the mismatch.

## 20. Calculate periods in a standalone view

The [clock view](../examples/config/math-view.cameot) guards zero
frequencies. Its [partial](../examples/config/measure.partial.cameot)
divides one billion nanoseconds per second by the rate in Hz.

```sh
test -d examples/config || exit 1
cfg=examples/config
cameo template render "$cfg/math-view.cameot" "$cfg/channels.schema.json" "$cfg/channels.config.json"
cameo template emit-csharp "$cfg/math-view.cameot" "$cfg/channels.schema.json"
```

Expect 800.00 ns for the reference clock. The example suite also compares
zero, fractional, high-frequency and rounding cases against the VM.

## 21. Preview incremental generation

The [sample manifest](../examples/config/incremental.json) generates an
[indented list](../examples/config/indented.cameot) and a separate report.

```sh
test -d examples/config || exit 1
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
plan=examples/config/incremental.json
cameo config plan "$plan" "$out"
cameo config generate "$plan" "$out"
cameo config plan "$plan" "$out"
```

Both outputs should show reuse in the second plan. In a scratch copy
of the example directory, edit line.partial.cameot and check that only
clocks.txt needs rendering.

## 22. Preview local data and choose a locale

Open [localized.cameot](../examples/config/localized.cameot) in VS Code
and choose **Cameo: Preview Template**. Save first. The adjacent sample
and schema supply data. Compare the same data from a terminal.

```sh
test -d examples/config || exit 1
p=examples/config/localized
cameo template preview "$p.cameot" "$p.schema.json" "$p.config.json" --locale en-US
cameo template preview "$p.cameot" "$p.schema.json" "$p.config.json" --locale de-DE
```

The rate displays as 1,234.50 and 1.234,50 respectively.

## 23. Render live data in a browser

Open [browser.html](../examples/config/browser.html) in a local checkout.
Switch off the reference channel. The report changes immediately. Select
**Reset** to restore the five inputs or **Save .txt** to download the text.
The page uses [this template](../examples/config/browser.cameot).

```sh
test -d examples/config || exit 1
cfg=examples/config
cameo template emit-js "$cfg/browser.cameot" "$cfg/browser.schema.json"
```

Load the generated script as a separate script file in your own page. Pass a
normalized model to `CameoView.render` and assign the result to a text node.

### Share a frequency report across runtimes

In [the browser view](../examples/config/browser.cameot), try a channel
with hz set to 1. The expression `{c.hz:,} {plural c.hz}cycle{else}cycles{end}/s`
prints **1 cycle/s** or **1,250,000 cycles/s**. Use a signed safe integer
for all three targets. A local `{let label = title}` lasts until its block ends.

### Choose a direct pin or an addressed bus

Run `cameo config export examples/config/port.schema.json examples/config/port.config.json`.
The address 0 is present. Remove the address to see a dependency failure.
Replace the entire input with `{"pin":0}` for the direct connection. Supplying
both alternatives fails even if they came from different layers.

### Write a report without buffering its complete output

From the repository root choose a fresh output filename and run
`cameo template stream examples/config/browser.cameot examples/config/browser.schema.json examples/config/browser.config.json clocks.txt --limit 10000000`.
Repeating the command leaves the first file intact and returns an error.
Use `template render` when you need the result on standard output.

### Choose a translated label by count

Run `cameo template preview examples/config/plurals.cameot examples/config/localized.schema.json examples/config/localized.config.json --locale pl-PL`.
The sample prints **2 kanały**. Compare 1 (kanał), 12 (kanałów)
and 22 (kanały). Locale selects grammatical categories and number formatting.
Supply the words for each language in your template.

### Print two views of one snapshot

With `Cameo` and `Cameo.Templates` imported, run from the repository root
with the sample directory present. Keep both objects for repeated rendering.
Load a new snapshot when the input changes.

```csharp
const string dir = "examples/config/";
var program = new TemplateCache().GetFile(dir + "localized.cameot", dir + "localized.schema.json");
var snapshot = CameoConfig.Load(dir + "localized.schema.json", dir + "localized.config.json");
string english = program.RenderLocalized(snapshot, "en-US");
string german = program.RenderLocalized(snapshot, "de-DE");
```

The two calls share the successful input check. They separately format
the rate as **1,234.50** and **1.234,50**. Text labels stay as authored.

### Generate register assignments from names

For a schema declaring a required `rows` array of strings, use this template
with the input `{"rows":["clock","status","control"]}`.

```text
#!cameo
{for row in rows}{row}=0;{#between}
{else}// No registers{end}
```

The result contains one assignment per line. The separator appears only
between rows. Reuse the same compiled template and snapshot to print the
same input again. A new snapshot binds its own names. Validate names as
identifiers in your application before using the output as source code.

## 24. Count text and preserve binary data

A wire format may limit bytes while a .NET API measures UTF-16 units.
Validate the incoming packet once and use the count each consumer expects.

```cameo
// Count the same message in three coordinate systems.
let greeting = "Hello 🌍"
let packet: bytes = bytes.new(greeting)
let validated: utf8 = packet.decode()
let globe: rune = rune.new(127757)
test.expectEq(validated.tostring(), "Hello " .. globe.tostring())
test.expectEq(validated.utf16Length(), utf16.new(greeting).len())
print($"text: {packet.byteLength()} bytes, {validated.runeLength()} scalars, {validated.utf16Length()} UTF-16 units")
```

The output is `text: 10 bytes, 7 scalars, 8 UTF-16 units`. The globe takes
four UTF-8 bytes and two UTF-16 units. The six ASCII characters use one of each.

For binary data, keep the original bytes until you know their encoding.

```cameo
let payload = bytes.new(string.char(0, 255, 65))
test.expectEq(payload.byteLength(), 3)
test.expectEq(string.byte(payload.tostring(), 2), 255)
```

Calling `payload.decode()` here would fail at byte 2. Use `BytesBuffer` when
you need a writable stream. Use `bytes` for an immutable payload.

Run [the complete example](../examples/31-unicode.cameo) with
`cameo run --hermetic examples/31-unicode.cameo` or
`cameo run --jit examples/31-unicode.cameo`.

## 25. Calculate power from Python with SharpUnits

Build [the Native AOT example](../examples/native-aot/README.md) and start
Python in `examples/native-aot`. Set `library` to the full path of the
published `CameoNative.dll` or `libCameoNative.so`.

```python
from cameo_native import Cameo, CameoError

cameo = Cameo(library)
watts = cameo.run('return (12V * 250mA).in_unit("W").value')
print(f"{watts:g} W")  # 3 W

try:
    cameo.run('return (12V + 250mA).value')
except CameoError as error:
    print(error.status, error)  # 2, incompatible dimensions
```

Cameo checks the units before Python receives a float. Keep the quantity
intact through the calculation and choose the output unit in the script.
[The two-load script](../examples/native-aot/power.cameo) returns 9 W.

When many measurements use the same calculation, check and compile once.
[watts.cameo](../examples/native-aot/watts.cameo) accepts volts and
milliamperes and returns watts.

```python
from pathlib import Path

with cameo.compile(Path("watts.cameo").read_bytes(), function=True) as watts:
    for current_ma in (125, 250, 500):
        print(watts(12, current_ma))  # 1.5, 3.0, 6.0
```

The context owns a private VM. Use it on the creating thread. Captured
variables persist until the context closes.
