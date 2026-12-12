# Reporting with Cameo

Import from `"lib.report"` in a script beside example 29. Build a document
with `create(title)` then call `renderText`, `renderMarkdown`, `renderHtml`
or `renderJson`. Keep I/O in the caller. All four work in hermetic mode.

Tables use nested lists. The JSON renderer delegates escaping of entire
arrays to the existing runtime codec. The largest table is still temporarily
materialized as JSON. Example 29 checks the golden output. The companion
`examples/report-tests.cameo` checks adversarial inputs independently.

## Build large reports

Use `let b = builder("Run")`, call `b.paragraph("...")` in a loop, then
`let doc = b.build()`. Each build copies the outer lists once. Reuse the
builder for subsequent snapshots. Both table methods copy caller headers
and each row at insertion. Constructing a raw immutable record directly
still freezes its nested lists.

## Normalize tables and headings

The table methods synthesize Column N headers for blanks or wider rows,
supply at least one column and pad missing cells with empty strings. Use
these methods when importing data. Raw Block.Table literals must already
be rectangular. Text and Markdown use single-line cells. JSON preserves
original line breaks. Markdown code fences exceed the longest contained
backtick run. Invalid info strings are omitted. Prose is trusted Markdown
and may contain markup. See the [GFM specification](https://github.github.com/gfm/).

## Write to a synchronous sink

Use `writeText(doc, sink)`, `writeMarkdown`, `writeHtml` or `writeJson`.
A sink can return false or throw to abort. Bytes written before failure are
not rolled back. Close or flush in the caller. Streaming preserves terminal
line breaks. Convenience renderers trim trailing whitespace. The table JSON
encoder still holds one encoded table at a time.

## Typed measurements

Import `Measurement` and use `doc.measure(Measurement { name = "Latency",
value = 80.004, maximum = 80, unit = "ms", decimals = 2 })`. The display
rounds to 80.00 ms but the status is FAIL. Precision defaults to two and
accepts 0 through 12 places. Units label values and bounds, with no implicit
conversion. Supply 98.5 for 98.5 percent. JSON adds number, decimals,
status and supplied limits to numeric entries. String metrics keep the
original schema.

## Inline charts

Both APIs support `barChart("Duration", ["A", "B"], [-1.0, 2.0], "ms")`
and `lineChart` with equally spaced categories. HTML uses inline SVG with
a zero axis and symmetric range. Other formats retain the labels and
numbers. Use short category labels for the fixed layout. Long series
scroll horizontally. Empty series and mismatched lengths are errors.

The current [PlotForge](https://github.com/jeffadickson/PlotForge) .NET 11
host is a candidate for general scientific plotting. Its README blob
f2e49b94077834ae2c9240ee245beee23c9d9d27 describes the native C# stack.
Embedding [Vega-Lite](https://vega.github.io/vega-lite/usage/embed.html)
in the browser would introduce script dependencies. Neither host is
required for these two simple, offline plots. The implementation emits
[SVG 2 shapes](https://www.w3.org/TR/SVG2/shapes.html) through the existing
Writer. No external scripts, fonts, plotting libraries or assets are bundled.

## Themes, sections and comparisons

Use `themedHtml(doc, "engineering")` or `writeThemedHtml(doc, sink, "print")`.
The other themes are classic and dark. `doc.section("Data", child.blocks, 2)`
preserves nested blocks. The caller chooses heading levels.

`compare(current, readBaseline(savedJson))` returns a report. Baseline
loading reads only title and metrics. Unique metric names are the keys.
Use `higherIsBetter = false` for latency or true for throughput. When
direction is absent, different numeric values are CHANGED. Missing metrics
are ADDED or REMOVED, and incompatible units have no delta. A percent
difference is in percentage points. No statistical significance is implied.

## Cookbook • publish a verification run and compare timings

From a built checkout, these Bash examples use the existing CLI. The
verification adapter accepts the array emitted by `cameo test --json`.
It counts script files, excludes captured streams, and checks file names,
outcomes, explicit exit codes and pass flags. It exits 0 when all scripts
pass, 1 after reporting failures, and 2 for invalid input. Preserve the
original test command status when automating this workflow.

```bash
test -d examples && test -d src/Cameo.Cli/bin/Release/net11.0 || exit 2
cli=src/Cameo.Cli/bin/Release/net11.0/cameo.dll
test -d . || exit 2
results=$(mktemp -d) || exit 2
test -d "$results" || exit 2
test_status=0
dotnet "$cli" test --json examples/report-tests.cameo > "$results/cases.json" || test_status=$?
report_status=0
dotnet "$cli" run examples/verification.cameo "$results/cases.json" html > "$results/checks.html" || report_status=$?
printf 'Reports saved in %s\n' "$results"
if (( test_status || report_status )); then exit 1; fi
dotnet "$cli" run examples/report-bench.cameo json > "$results/before.json" || exit 2
dotnet "$cli" run examples/report-bench.cameo html "$results/before.json" > "$results/after.html"
```

Both tools accept html (default), json, markdown or text, followed by an
optional JSON baseline from the same tool. HTML is self-contained. Markdown
is intended for trusted input. Choose HTML for externally supplied filenames.

The benchmark checks equal outputs for 500 paragraphs before measuring
construction, then measures JSON rendering on a fixed 1000 by 4 table.
Each result includes the adaptive iteration count and elapsed milliseconds.
Use the same machine, SDK, CLI options and workload when comparing. These
are in-process wall times including a length check. A single change in a
timing is not evidence of a regression. The benchmark requires an ordinary
run because the hermetic profile deliberately excludes wall-clock timing.

## Typed presentation and document callbacks

The [cookbook](cookbook.md) builds a document with `report(title, compose)`.
Its callback gets a ReportBuilder. Use `section(parent, title, compose, level)`
for child blocks. Level defaults to two. Section metadata or metrics cause
an error before attachment. A callback can still change objects it captures.
Use `d.metric` for display strings and `d.measure` for typed comparisons.
For SharpUnits, keep the original quantity through conversion and choose
`q.format("eng:F2")` for a display label. Use consistent units and raw
values for comparisons.

Import `Display`, `JsonSerializable`, `display`, `serialized` and
`publishJson` from `"lib.presentation"`. The required methods are
`fn display() -> string` and `fn writeJson(w: Writer)`. Both explicit
implementation and structural satisfaction work. See
[presentation-tests.cameo](../examples/presentation-tests.cameo).

The adapters are opt-in. Plain interpolation still uses the normal display
conversion, and `json.encode` keeps its ordinary schema. `serialized`
buffers and checks one JSON value, examining the decoder error independently
of the payload so `false` and `null` are valid. `publishJson` sends the validated
bytes in one write and raises on false. An external writer may already have
consumed bytes when it fails. For large report streams use the existing
`writeJson(report, writer)` renderer directly.

## Asynchronous batches

The [batch recipe](cookbook.md#11-build-a-batch-of-reports) renders each
document separately, joins the children, then checks the Result before
publication. Keep the final writer in the caller so concurrent callbacks
cannot interleave output. Individual renderers remain synchronous.

The [generated report API](report-api.md) lists public declarations and
source lines. Refresh it with `cameo lib docs report examples > docs/report-api.md`
after editing the report library. The examples suite checks for drift.

### Library discovery

From the repository root use `cameo lib docs report examples` to generate
the public API. A file beside `examples/lib/` can write
`use report { create, renderMarkdown }`.
