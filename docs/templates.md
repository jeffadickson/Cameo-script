# Cameo Templates

A `.cameot` file combines literal output and checked Cameo expressions. The
native path compiles once to Cameo bytecode. Plain string projections
can run directly. Expressions run in a fresh hermetic engine. Use this for reports, documentation, configuration and code
generation. For JSON or TOML data exchange, prefer [config convert](cameo-config.md).

## Generate a timing report

From the repository root with the Release CLI on PATH, try the
[child template](../examples/config/timing.cameot), its
[layout](../examples/config/page.layout.cameot) and
[typed partial](../examples/config/rate.partial.cameot).

```sh
test -d examples/config || exit 1
cfg=examples/config
cameo template check "$cfg/timing.cameot" "$cfg/channels.schema.json"
cameo template render "$cfg/timing.cameot" "$cfg/channels.schema.json" "$cfg/channels.config.json" --html
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
cameo config generate "$cfg/timing.json" "$out"
```

```text
#!cameo
{extends "page"}
{block body ~}
{for clock in channels ~}
{if clock.enabled && clock.hz > 0 ~}
{include "rate" with label = clock.name, frequency = clock.hz ~}
{else ~}
<p>{clock.name}: inactive</p>
{end ~}
{end ~}
{end}
```

The schema normalizes the reference to 1,250,000 Hz. The partial computes
the period in nanoseconds, yielding 800.0 ns. An inactive row never divides
by zero. The derived quantity uses ordinary numeric arithmetic on Hz.

## Syntax

* Put `#!cameo` on the first line for unambiguous native syntax. The header is
  removed. Use `{{` or `}}` to print a brace. Without a header any file
  containing `{{` or `{%` selects the compatibility reader. Use `#!liquid`
  to explicitly request the existing checked Liquid subset.
* `{title}`, `{rows[0].value}`, `{1000.0 / hz:.3f}` and
  `{frequency:.2si}Hz` use Cameo expressions, zero-based indexing and the
  usual numeric formats. Unformatted values use tostring. Expressions may
  call functions available in the hermetic standard library. Source must fit
  on one line. Keep general declarations in Cameo programs.
* `{let period = 1.0 / hz}` introduces a local. Loop with
  `{for row in rows}...{end}`. Boolean branches use `{if condition}`,
  `{else if condition}`, `{else}`, and `{end}`. The compiler checks
  unselected branches too. Locals disappear when their block ends.
* Literal whitespace is preserved. `{~ title ~}` removes whitespace on
  both sides of the directive. A single tilde trims just that side.
* HTML mode encodes dynamic insertions using HtmlEncoder.Default. The static
  markup remains literal. It is the author's responsibility to use the
  correct encoding for JavaScript, URLs, CSS or other contexts.
* Place `{param label: string}` declarations first in a named partial.
  Supported parameter types are string, boolean, number and integer.
  `{include "rate" with label = clock.name, frequency = clock.hz}` evaluates
  arguments in the caller, checks the names and types, and opens a child
  scope. A partial can also refer to enclosing loop variables directly.
  Calls without parameters use `{include "name"}`.
* Layouts define top-level `{block body}default{end}` slots. Begin a child
  with `{extends "page"}` and supply only named overrides and whitespace.
  Omitted blocks keep their defaults. Layouts may extend other layouts.
  Each source file closes its own directives. Partial and layout names are
  sibling identifiers with suffixes .partial.cameot and .layout.cameot.
  Keep a dependency family in one dialect.

Use a schema with explicit properties and Cameo identifiers. The native
binding model consists of records, arrays and primitive fields. Supply all
declared fields or defaults before decoding, including those referenced only
from optional sections. Use closed objects. Avoid null, dynamic keys,
reserved words and names beginning with __ct. The expression parser reserves
__ct and // in expressions. A schema is the input contract, so changing it
may require updating the template. Diagnostics identify the original template
tag, including a partial or layout filename for compilation errors. Runtime
failures can also include generated program line numbers.

## Typst documents

Put `#!cameo-typst` on the first line to generate [Typst](https://typst.app) source. Typst
uses `{ }` and `#`, so this mode writes directives with two braces and leaves everything
else alone:

```text
#!cameo-typst
= Invoice {{number}}

#table(columns: 2,
{{for l in lines}}
  [{{l.title}}], [{{fmt.money(dec(l.qty) * dec(l.price), currency)}}],
{{end}}
)
```

* Data is escaped for the place it lands in: markup, code, a string or maths. In markup a
  value is always text, so `#`, `*` or `[` in a customer name print as they are. In code a
  value becomes a Typst literal: `#f({{lines}})` passes an array of dictionaries.
* `{{x:typst}}` inserts Typst source without escaping. Use it only for text you wrote.
* A line that holds only a directive disappears. `{{~ x ~}}` trims further. `{{#-- --#}}` is
  a comment and `{{#raw}}...{{/raw}}` copies text. An expression may span lines.
* `if`, `for`, `let`, `include`, `component`, `extends` and `block` work as above. Each
  file of a family needs the header. The brackets opened in one branch or loop body must be
  closed in it.
* `dec(x)` makes an exact decimal. `fmt` has `money`, `amount`, `number`, `percent`, `date`,
  `addDays`, `sum`, `running` and `round`. The locale is the argument, else the field `locale`
  of the data, else `en-US`. Rounding is half away from zero.
* Checking collects every error of the template. `TemplateProgram.RenderTypst` returns the
  text with a map from each position to the template line, so that a Typst compiler can report
  its errors there. TypeForge does this.

## .NET hosting

```csharp
using Cameo;
using Cameo.Templates;

var cache = new TemplateCache(capacity: 8);
var program = cache.GetFile("timing.cameot", "channels.schema.json");
var model = CameoConfig.Load("channels.schema.json", "channels.config.json");
program.Write(model, Console.Out, html: true, maxCharacters: 65536, maxSteps: 100000);
```

Resolve paths relative to the directory containing those files. For in-memory
templates use TemplateProgram.Compile or cache.Get with a JsonObject schema
and optional partial and layout dictionaries. Use Render for a string.
TemplateDocument.Load chooses the file dialect automatically. The older
CameoTemplate.Check, CheckFile and Render APIs retain their Liquid translation
and rendering behavior for existing host code. Use RenderFile or TemplateDocument
to select the native backend for file templates.

The LRU stores checked programs by content including the filename, schema and
named dependencies. It never stores rendered output or keeps old snapshots alive. File
lookups reread siblings to detect edits. Compilation of identical requests
is shared. One program serializes VM execution to protect prototype metadata.
Use separate compiled programs for concurrent slow output sinks. The default
file cache holds 16 programs. A failed compilation can be retried.

A caller owns the TextWriter. Output arrives incrementally and a failure may
leave a prefix. Use config generate for staged file publication. Cancellation
is cooperative. The default output limit is 4,194,304 UTF-16 units after
encoding. The default step budget is 100,000 VM calls and loop back edges.
These budgets do not limit all intermediate allocations or time spent in host
functions. Use trusted templates and appropriate host isolation.

Other bounds include 1 Mi characters per source, 2,048 characters per tag,
24 nested source blocks, 16 active partials, 1,000 includes and 8 layout
ancestors. File discovery accepts 64 dependencies totaling 4 Mi characters.
Generated code has its own size budget. Ordinary compiler limits also apply.

## RegForge and verification

The optional bridge renders an elaborated bank after design-rule validation.

```sh
test -d src/Cameo.RegForge && test -d ../RegForge/src/RegForge.Core || exit 1
bash src/Cameo.RegForge/verify.sh
dotnet run --project src/Cameo.RegForge -c Release --no-build -- src/Cameo.RegForge/block.json --template src/Cameo.RegForge/register-map.cameot
```

Each register exposes name, offset in bytes, width in bits and kind. The
map is expanded, so the second sample register has byte offset 20. Keep the
existing one-argument invocation to emit RegForge's JSON map.

To compare repeated compilation with cached rendering, run the
[host example](../examples/template-host/Program.cs) from the repository root.

```sh
test -d examples/template-host || exit 1
dotnet run -c Release --project examples/template-host
```

See the [verification notes](templates-verification.md) for the measured scope.

## Lists and literal text

```text
#!cameo
{#-- One line per list. The index starts at zero. --#}
{#raw}<style>p { color: navy; }</style>{/raw}
<p>{for i, clock in channels}{i}. {clock.name}{#between}, {else}No clocks{end}</p>
```

The collection is evaluated once. Each optional separator runs before the
second and subsequent items, with the upcoming index and item in scope.
It has no access to locals declared inside the previous iteration. The
optional final `{else}` runs once for an empty collection, outside the item
scope. Ordinary `{for clock in channels}` also supports both branches.

A comment extends to the first `--#}`. A literal region copies everything
up to the first `{/raw}` unchanged. Neither nests. Both allow newlines.
A raw block only quotes template source. It cannot turn off HTML encoding
for a model value. Put the native header first when quoting Liquid syntax.

## Deploy a standalone C# view

Use `template render` or `config generate` when the build has all the data.
The resulting text carries no VM or library. When a .NET application must
render new data later, generate a C# view once at build time.

```sh
test -d examples/config || exit 1
cfg=examples/config
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
cameo template emit-csharp "$cfg/portable.cameot" "$cfg/channels.schema.json" > "$out/CameoView.g.cs" || exit 1
cameo config export "$cfg/channels.schema.json" "$cfg/channels.config.json" > "$out/data.json" || exit 1
```

Compile CameoView.g.cs in a .NET 11 application. It only uses the .NET
standard libraries. For example, pass the JSON filename as argument zero.

```csharp
using var model = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(args[0]));
CameoView.Write(model.RootElement, System.Console.Out, html: true);
```

The generated public class has the fixed name `CameoView`. Use one per
assembly. The API `TemplateCSharp.EmitFile(template, schema)` returns
the same source as the CLI. In-memory callers can use `TemplateCSharp.Emit`.
The CLI operation `cameo.template.emit-csharp` returns source on stdout.
Use a fresh file or staging directory since shell redirection opens a file
before the CLI can validate the template. The command does not publish
files itself. MCP transport remains outside the current command registry.

| Feature | Native runtime | Standalone C# |
| --- | --- | --- |
| Literal text, comments, whitespace and layouts | Yes | Yes |
| Property access | Cameo expressions | Simple dotted paths, up to 64 names |
| Lists, indexes, separators and empty branches | Yes | JSON arrays |
| Conditions | Boolean expressions | Boolean paths |
| Output fields | Cameo values | Strings, booleans, signed 64-bit integers and fixed-point numbers |
| Typed partials, slots, locals, arithmetic | Yes | Supported subset below |
| Input | Validated CameoConfig | Already validated and normalized JsonElement |
| Limits | Output, VM steps and cancellation | Output and total loop visits |

Emission requires native syntax. The portable target checks every branch
using the native compiler before generating code. Unsupported
constructs yield a source diagnostic. There is no implicit switch to the VM.
There is a 4 Mi character generated source limit. Each view call defaults to
4,194,304 output UTF-16 units after escaping and 100,000 total item visits
including nested loops. The caller owns the writer and can receive a prefix
on failure. Provide validated, complete input with integral JSON tokens for
integer fields. The view reads only accessed fields. It does not load schemas,
apply defaults, convert units, or perform full input validation.

See [the comparison and roadmap](template-survey.md) and the
[standalone verification record](template-targets-verification.md).

## Choose a field encoding

| Insertion | Meaning |
| --- | --- |
| `{name:csv}` | One quoted CSV field with each embedded quote doubled |
| `{name:jsonstr}` | One JSON string including its surrounding quotes |
| `{name:url}` | One percent-encoded UTF-8 URI component |
| `{count:,}` | Invariant integer grouping |
| `{frequency:10.2f}` | Invariant fixed-point value with two decimal places and minimum width ten |

All three string encoders require a string. HTML mode then encodes the
result for HTML text. Use plain output to generate a CSV or JSON file.
CSV quoting preserves commas, quotes and newlines. It does not prevent
a spreadsheet from interpreting formulas. For a URL, leave the fixed
scheme and path syntax in the template and encode only each value.
The general `--html` flag alone does not analyze script, CSS or URL contexts.
For explicit checking use [checked HTML](#check-html-contexts).
Use the config serializer for complete structured documents.

The portable target accepts `,` for integer fields and indexes and
`f` for finite numeric fields and indexes. Floating-point fields need an
explicit fixed-point format. Prefer grouped or plain integer formatting
for exact large integers, since fixed-point presentation converts to
binary64. Use the VM for SI, engineering, scientific and percent formats.

## Check HTML contexts

Start a native file with `#!cameo-html`. The compiler checks every arm,
layout block and partial as a balanced fragment. This mode always escapes
data in text and quoted attributes, even without `--html`. Existing
`#!cameo` and Liquid behavior is unchanged. Use trusted static markup.

```text
#!cameo-html
<h1 title="{title}">{title}</h1>
{for c in channels}<a href="/clock/{c.name:url}">{c.name}</a>{end}
<script>const heading = {title:jsstr};</script>
<style>:root {{ --heading: {title:cssstr}; }}</style>
```

This conservative grammar accepts lower-case report markup and simple
quoted attributes. Dynamic href, src and action require a fixed local path
such as `/clock/` before a `:url` component. A script accepts one constant
string assignment, or one string in a script of type application/json.
A style insertion must be one quoted CSS custom-property value on :root.
The compiler rejects event attributes, markup split across branches,
unknown tags, dynamic tag names, unquoted attributes and ambiguous code.
It does not parse arbitrary HTML or sanitize author-provided static code.
Use config export for whole structured documents.

## Compose typed slots and inherited content

A component uses a sibling partial with normal typed parameters.
Declare a required top-level position using `{slot body}`, or pass one
value to its block with `{slot body with caption}`. The caller names
the binding and its scalar type. Supplied blocks run in the component's
scope. A missing, repeated or unused slot fails before rendering.
Use `{#parent}` once directly inside an override to retain its inherited
content. The inherited block has its own lexical scope.

```text
#!cameo-html
{extends "page"}
{block heading}{#parent} overview{end}
{block body}
{component "panel" with caption = title}
{block body label: string}<p>{label}</p>{end}
{end}
{end}
```

## Calculate periods in a standalone view

The standalone C# emitter walks the Cameo expression tree for numeric
literals, dotted fields, parentheses, unary minus, arithmetic (+, -, *, /),
numeric comparisons and boolean logic. It also supports scalar partial
arguments, component slots and local bindings. General calls remain VM-only.
Use finite operands and results. Integer operations use unchecked signed
64-bit arithmetic, division uses binary64, and non-finite arithmetic results
fail in the generated view. Comparisons of mixed numbers convert to double,
so keep integer operands within the exact range when mixing types.

```text
#!cameo
{for clock in channels ~}
{if clock.enabled && clock.hz > 0 ~}
{include "measure" with label = clock.name, frequency = clock.hz ~}
{else ~}
{clock.name}: inactive
{end ~}
{end}
```

## Preview incremental generation

Use `{indent 4 "line" with label = c.name}` at the start of a line
to add four spaces to every nonempty line of a partial. Nested widths
add together. Each width must be 1 through 64. Spaces count against the
output budget. This works with the VM and the standalone C# view.

See the [incremental workflow](cameo-config.md#preview-and-incremental-rendering)
for dependency manifests and read-only output previews.

## Preview local data and choose a locale

Use `template preview file.cameot file.schema.json file.config.json --locale de-DE`.
The preview uses the native runtime and never writes output files. The
.NET entry point is `TemplateProgram.RenderLocalized`. Ordinary rendering
and omitted locales default to invariant culture. Use n0 through n9 for
localized grouped numbers with that many decimals. The existing f, e, si,
eng and % formats remain invariant. The locale never changes static text.

Choose invariant, en-US, de-DE, fr-FR, es-ES, it-IT, ja-JP, ar-EG,
pl-PL or ru-RU. Numeric separators follow host .NET culture data.
Plural blocks use [CLDR integer cardinals](https://unicode.org/cldr/charts/latest/supplemental/language_plural_rules.html).
The first arm is one. Add optional `{else zero}`, `{else two}`,
`{else few}` and `{else many}` once each in any order. The final
`{else}` handles other and all omitted categories. Without a final
fallback unmatched counts print nothing. Categories use the absolute
value. For example, 21 selects one in Russian and many in Polish.
Japanese always selects other. Static labels require your translations.
Named categories are VM-only. Fractional and ordinal rules are unsupported.
Both standalone targets accept invariant one/other plural blocks.
The browser count must be an integer field or loop index. C# accepts
supported integer expressions. Non-invariant formatting requires the VM. A file named name.csharp.cameot
requests C# target diagnostics against name.schema.json on edits.

## Render live data in a browser

Run `cameo template emit-js file.cameot file.schema.json` to generate
a classic ES2022 script. The equivalent .NET entry point is
`TemplateJavaScript.EmitFile`. Use one script per page. The script exposes
`CameoView.render(model, { maxIterations, maxCharacters })`. It has no
network or VM dependency. Defaults are 100,000 total loop visits and
4,194,304 output UTF-16 units. Pass complete normalized JSON. Each
accessed field is checked, but schema validation and normalization belong
upstream. Use ordinary JSON records with booleans, strings and signed
safe integers (excluding negative zero). Numbers outside the exact
JavaScript range require a different target or upstream formatting.

Use plain text with dotted field paths, simple boolean guards, lists,
indexes, separators, empty branches and layouts. Use let for scalar path
aliases and the comma format for grouped integers (en-US). Expressions, includes,
localized formatting and checked HTML require another target. Assign the
result to textContent. Never evaluate template data as code. For editor
target diagnostics, name a file report.browser.cameot with report.schema.json.

The [clock demo](../examples/config/browser.html) is an offline consumer
with live channel controls. [The comparison](../examples/config/browser.test.cjs)
measures CLI invocation, source bytes, script load, first render and
10,000 repeated renders including output equality checks. Node timings
are specific to that host. No change to Cameo.Embed is required.

## Stream a large native document

`cameo template stream <template> <schema> <input> <new-file> [--limit characters]`
writes UTF-8 without a BOM to a sibling temporary file and publishes after
close. The output directory must exist and the destination must be new.
On an ordinary failure the temporary file is removed. A crash may leave it
behind. The caller owns the new file and any later removal. There is no
automatic undo. The command registry exposes `cameo.template.stream`.
MCP transport remains a separate project gap.

The default output ceiling is 67,108,864 UTF-16 code units after escaping,
with 1,000,000 VM steps. Choose a nonnegative Int32 limit. Native templates
including checked HTML use the same renderer as preview. Liquid is excluded.
Use `TemplateDocument.WriteNewFile` for cancellation and step control,
or `TemplateProgram.Write` for a caller-owned writer where a prefix is
acceptable on failure. The synchronous [StreamWriter](https://learn.microsoft.com/en-us/dotnet/api/system.io.streamwriter)
applies backpressure at the file boundary. Input, VM state and individual
formatted fields still consume memory.

## Repeated rendering

Keep the compiled program and resolved `CameoConfig` snapshot when printing
the same data several times. Each program remembers successful contract checks
by snapshot identity using a weak key. Fresh snapshots can also carry the
exact standard schema text that passed during composition. First render
can reuse that check when the text matches the compiled contract, is at
most 4,096 UTF-16 code units, and the validated JSON was already in ordinal
key order and within the 4 MiB input limit. Other cases follow the normal
parse and validation path. Different key ordering in equivalent schemas can
therefore cost an extra check. Concurrent first calls can repeat validation.
Failed validation is never cached. See the [fresh-input benchmark](../benchmarks/templates/README.md#fresh-inputs).

Expression templates run bytecode in fresh hermetic state and decode
the data again. Each call applies its own output policy.
Compilation still checks the private host signatures. At execution, native
VM callbacks read the checked arguments directly and convert VM byte strings
at the host boundary. This avoids reflective calls on each emitted fragment.
See the [render profile](../benchmarks/templates/README.md#render-profile)
for the workloads and limits.

### Direct string projections

The compiler first checks the entire template. When the schema has only
strings and lists of strings, a plain template can copy literal text,
print string fields and loop over a named list. An unindexed loop can
include `{#between}` and `{else}`. Nested loops, computed expressions,
formats, partials, checked HTML, non-string schemas and other directives
continue through the VM. This choice is automatic.

A successful binding can hold decoded strings for the lifetime of the
program and snapshot pair. This trades retained input memory for faster
repeat calls. Snapshots above 262,144 UTF-16 units of canonical JSON and
records missing declared fields go to the VM. A conservative estimate of
decode, loop and output steps keeps tight budgets on the VM path.

After the first successful plain invariant string render, the program
knows the exact output length. It fills a new string directly on repeat
calls. It never stores the completed report. Escaped output and streaming
use the same per-fragment emitter as bytecode, preserving limits, cancellation
and source positions. See [paired measurements](../benchmarks/templates/README.md#direct-projection-results).

## A stable schema and a changing report

In a .NET host, call `var plan = ConfigSchema.Compile(schema);` and
`var view = plan.CompileTemplate(text);` before the input loop. For each
document, call `view.Render(plan.Resolve(ConfigSource.Parse(json)))`.
The template uses the captured contract even if the original schema
object changes. Ordinary snapshot checks still apply to data from other
plans. The [host example](../examples/template-host/Program.cs) checks two
different datasets and compares reuse with recompilation and cache lookup.
