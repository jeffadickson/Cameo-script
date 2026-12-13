# Cameo-config

Use one schema for authored data, computed Cameo records and generated artifacts. The
[runnable acquisition example](../examples/config/capture.cameo) has 960 samples at
48 kHz. Its schema computes a duration of 20 ms. A 96 kHz override reduces that to
10 ms.

## Entry points

Run from the Cameo root with a Release CLI on PATH. See the
[cookbook](cookbook.md) for a worked migration.

```sh
test -d examples/config || exit 1
cfg=examples/config
schema="$cfg/capture.schema.json"
cameo config check "$schema" "$cfg/capture.cameo"
cameo config export "$schema" "$cfg/bench.yaml" --override "$cfg/fast.toml"
cameo config explain "$schema" "$cfg/bench.yaml" /hz --override "$cfg/fast.toml"
cameo config diff "$schema" "$cfg/capture.cameo" "$cfg/bench.yaml"
cameo config schema "$schema"
cameo config convert "$schema" "$cfg/bench.yaml" toml
cameo template check "$cfg/capture.cameot" "$schema"
cameo template render "$cfg/capture.cameot" "$schema" "$cfg/bench.yaml" --html
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
cameo config generate "$cfg/batch.json" "$out"
```

The CLI and .NET entry points share the same validation path. Use
`CameoConfig.Load(schema, input, "--override", layer)` and then `.Json`,
`.Bind<T>()`, `.Explain("/field")` or `.Diff(other)`. Choose a DTO with
unambiguous JSON names and matching numeric ranges. Binding uses System.Text.Json
web defaults. A configuration error carries a list of `ConfigIssue` values.
JSON locations are one-based UTF-8 byte columns. Cameo compile errors refer to the
program. After evaluating a record or converting YAML/TOML, positions refer to
the normalized JSON. Array elements can inherit their containing assignment.
Diff reports added, removed or changed paths without printing values. Protect
diagnostics and output like source data.

## Contracts and composition

* Each schema is a JSON object. Every node needs a single type from object,
  array, string, integer, number, boolean or null. Declare object properties,
  required names and array items explicitly. Objects are closed by default.
  Set `additionalProperties: true` for an extension map.
* Supported constraints include enum, const, minimum, maximum, exclusive bounds,
  multipleOf, minLength, maxLength, minItems, maxItems and uniqueItems.
  Title and description are annotations. This profile omits references, unions
  and arbitrary JSON Schema vocabularies. `config schema` exports the portable
  subset, including closure, without Cameo extensions.
* Check, export and explain accept pairs of flags and paths. Repeat `--with`
  for independent facts. Nested objects merge. Equal values agree, conflicting
  values fail and arrays are atomic. All `--override` layers follow facts in
  argument order. Mark each changeable leaf with `"x-override":true`.
  Defaults fill absent fields only. An explicit null, zero or false stays explicit.
  Repeat `--policy` for extra schemas applied to the result. Allow additional
  properties when a policy covers only part of the model. Use constraints only
  in policies. Policy defaults never modify the exported snapshot.
* Declare `"x-unit":"Hz"` on a numeric field. Bare numbers and schema defaults
  use that unit. SharpUnits parses quantity strings and checks dimensions before
  composition. Conversions use binary64. Integer conversions reject fractional
  results and magnitudes above 2^53 − 1. Use JSON integers for exact large counts.
* `"x-derived":{"left":"samples","op":"/","right":"hz","scale":1000}`
  computes milliseconds using decimal arithmetic on normalized sibling numbers.
  Supported operations are +, −, * and /. Use an ASCII minus in files. Authors
  cannot set derived values. Cycles, missing operands and division by zero fail.
  The schema author is responsible for dimensional consistency of arithmetic.
* An object's `"x-checks":[{"id":"range","left":"low","right":"high"}]`
  enforces low ≤ high when both are present. Require both to enforce presence.
* A .cameo input returns one JSON-compatible record from a fresh hermetic engine.
  Use explicit data and pure expressions. The default budget is one million VM
  steps. There is no ambient module search path. File inputs are capped at
  4 MiB each. This execution profile does not provide OS-level isolation.

## Templates and builds

New `.cameot` files can use Cameo interpolation directly. Run the
[channels example](../examples/config/channels.cameot) with the command below.

```sh
test -d examples/config || exit 1
cfg=examples/config
cameo template render "$cfg/channels.cameot" "$cfg/channels.schema.json" "$cfg/channels.config.json" --html
```

| Write | Meaning |
| --- | --- |
| `{title}`, `{sample.name}` | Print a scalar field |
| `{n:,}` | Group integer digits |
| `{v:7.3f}`, `{hz:.4e}`, `{ratio:.2%}` | Width, precision, exponent and percentage |
| `{hz:.2si}Hz`, `{v:.2eng} V` | SI prefix or engineering exponent |
| `{for item in items}...{end}` | Iterate an array in input order |
| `{if enabled}...{else if ready}...{else}...{end}` | Choose by boolean fields. Prefix a field with ! to negate |
| `{include "duration"}` | Expand the sibling duration.partial.cameot with current loop bindings |
| `{{` and `}}` | Print literal braces in Cameo mode |

Start a file with `#!cameo` on its own line when it contains doubled braces.
Unmarked files containing `{{` or `{%` select legacy Liquid automatically.
Use `#!liquid` to force that dialect. Each partial selects its own dialect.
For Liquid use `{{ name }}`, `{% for row in rows %}` with `endfor`,
`{% if enabled %}` with `elsif`, `else`, `endif`, or `unless` with
`endunless`. Supported text filters are upcase, downcase, strip and escape.

Cameo directives fit on a single line. Whitespace outside braces is preserved.
Every block must close in its own file. Nest at most 24 levels. Paths use
ASCII identifiers. There are no method calls or general expressions in these
files. Compute values in a checked Cameo record or schema first. The templates
use the ordinary Cameo number formatter on normalized input. SI inputs are in
base units. Checking validates both branches. Missing optional fields can
still fail when rendered. Use HTML mode for HTML text and a serializer for
structured data.

The checker translates the supported syntax into bounded Fluid Liquid. Use
`CameoTemplate.CheckFile` and `RenderFile` for it. The lower level `Render`
accepts Fluid syntax directly without the schema path check. Each render has a
100,000 step budget, a 10,000 item collection limit and a 4 Mi character output
limit. Expanded source is limited to 1 Mi characters, 64 sibling partials and
16 active files. The clock is fixed to the Unix epoch in UTC.

A [manifest](../examples/config/batch.json) names its schema, input and
up to 64 outputs relative to the manifest. Use trusted manifests and template
directories. Destinations are simple filenames under a caller-selected output
directory. The batch limit is 32 MiB. The generator renders each output, skips
byte-identical files, stages changes and renames them individually. An ordinary
publication failure triggers rollback. A failed rollback retains scratch data.
Use a single writer. There is no crash-atomic batch transaction or stale file
deletion.

## Formats and embedded systems

JSON is the canonical exchange format. Object keys sort ordinally and arrays
retain order. YAML accepts one mapping with scalar keys, no anchors or custom
tags and JSON-style scalar spellings. Quote numeric-looking strings. TOML uses
Tomlyn's type mappings. Keep dates as quoted strings for portable data. TOML
has no null. YAML/TOML export reads its output back and refuses changes to the
JSON tree. Comments and original layout are discarded.

Use `config convert SCHEMA INPUT header` on flat integer and boolean data.
The header contains CAMEO_ macros and uses stdint.h constants. Include it at
compile time. No parser, templates or runtime allocation are needed on target.
The acquisition example contains text and a derived duration, so it is
intentionally unsuitable for this restricted format.

## Structural templates and RegForge

`StructuralTemplate<TOptions,TNode>` maps typed options and an `Instance`
to a node. Expand uses byte addresses and an explicit stride for repeated
instances. The first instance in an array has suffix _0. Keep factories pure.

The optional [adapter](../src/Cameo.RegForge/Program.cs) builds separately,
using a sibling RegForge checkout or an explicit MSBuild RegForgeRoot.
It binds the validated bank, constructs native register and field objects,
then invokes RegForge elaboration, design rules and JSON map generation.

```sh
test -d src/Cameo.RegForge && test -d ../RegForge/src/RegForge.Core || exit 1
bash src/Cameo.RegForge/verify.sh
dotnet run -c Release --no-build --project src/Cameo.RegForge -- src/Cameo.RegForge/components.json
```

The initial [bank schema](../src/Cameo.RegForge/block.schema.json) supports
32-bit words at aligned byte offsets 0 through 4092, up to 1024 words,
one full-width field per word and explicit clock frequency. Auto health
registers are off. Plain registers support rw, ro and w1c. Omit access on
components. Repeated layouts require stride ≥ four bytes per word of layout.

| Component | Consecutive words |
| --- | --- |
| counter | Native counter |
| interrupt | Write-one-to-clear pending, enable |
| fifo | Native receive data, level |
| gpio | Input, output, direction |
| timer | Period, enable, tick counter |
| telemetry | Hardware-written sample |
| version | Read-only reset constant |
| scratch | Read/write storage |
| statistics | Total and error counters |

Version and scratch accept nonzero reset values. These layouts describe a
register interface. Connect the peripheral logic and verify its behavior in
the consuming design. The example tests map generation and design rules only.

## Library choices

* [JsonSchema.Net 9.5.0](https://www.nuget.org/packages/JsonSchema.Net/9.5.0)
  supplies schema evaluation over System.Text.Json. Cameo adds composition,
  diagnostics and engineering rules. Review the package's OSMFEULA.txt and
  the [maintainer's announcement](https://blog.json-everything.net/posts/expensive/)
  before commercial use of the published binaries. The package terms cover
  certain revenue-generating uses. Upstream describes self-compilation of
  MIT source as an alternative. This build uses the published package.
* [Fluid.Core 3.0.1](https://github.com/sebastienros/fluid) (MIT) handles Liquid
  parsing and rendering, including bounded iteration and encoding. Its JsonNode
  support keeps host reflection out of the data model. Unlike general scripting
  templates, the checked profile can resolve a small set of paths statically.
* [YamlDotNet 18.1.1](https://github.com/aaubry/YamlDotNet) (MIT) exposes parser
  events so the adapter can reject aliases and duplicates before materialization.
  [Tomlyn 2.11.2](https://github.com/xoofx/Tomlyn) (BSD-2-Clause) provides a TOML
  serializer and native table and array types. The CLI verifies round trips.
* Existing SharpUnits and the hermetic Cameo engine supply conversions and
  computation. RegForge remains a separate optional project reference.
  Retain applicable third-party notices when packaging dependencies.

See the [verification record](cameo-config-verification.md) for scope, results and remaining gaps.
