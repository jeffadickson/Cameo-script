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
