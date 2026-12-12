# Reporting with Cameo

Import from `"lib.report"` in a script beside example 29. Build a document
with `create(title)` then call `renderText`, `renderMarkdown`, `renderHtml`
or `renderJson`. Keep I/O in the caller. All four work in hermetic mode.

Tables use nested lists. The JSON renderer delegates escaping of entire
arrays to the existing runtime codec. The largest table is still temporarily
materialized as JSON. Example 29 checks the golden output. The companion
`examples/report-tests.cameo` checks adversarial inputs independently.
