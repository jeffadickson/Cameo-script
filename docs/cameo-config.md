# Cameo-config

Use one schema for authored data, computed Cameo records and generated artifacts. The
[runnable acquisition example](../examples/config/capture.cameo) has 960 samples at
48 kHz. Its schema computes a duration of 20 ms. A 96 kHz override reduces that to
10 ms.

When rendering changing data, compile the template once and resolve each
input against the same schema. Compose still checks units, layer permissions,
defaults, derivations and policies on each call. It owns the merged tree,
so applying defaults leaves the input layers untouched. Public
`ConfigSchema.Validate` also returns an independent tree. See
[the benchmark](../benchmarks/templates/README.md#fresh-inputs) for when a
template can reuse the completed schema check.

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
program. YAML and TOML positions refer to the original file. After evaluating a
`.cameo` record they refer to the program. Array elements can inherit their containing assignment.
Diff reports added, removed or changed paths without printing values. Protect
diagnostics and output like source data.

## Contracts and composition

* Each schema is a JSON object. Every node needs a single type from object,
  array, string, integer, number, boolean or null. Declare object properties,
  required names and array items explicitly. Objects are closed by default.
  Set `additionalProperties: true` for an extension map.
* Supported constraints include enum, const, minimum, maximum, exclusive bounds,
  multipleOf, minLength, maxLength, pattern, minItems, maxItems and uniqueItems.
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

Choose `template render` for a single text result, `config generate` for
managed output files or [template emit-csharp](templates.md#deploy-a-standalone-c-view)
for a reusable .NET view. Generated files require no template runtime.
The view expects normalized data and supports a subset of native templates.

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
| `{n:,}`, `{x:,.2f}` | Group integer digits, with decimals if needed |
| `{v:7.3f}`, `{hz:.4e}`, `{ratio:.2%}` | Width, precision, exponent and percentage |
| `{hz:.2si}Hz`, `{v:.2eng} V` | SI prefix or engineering exponent |
| `{for item in items}...{end}` | Iterate an array in input order |
| `{if enabled}...{else if ready}...{else}...{end}` | Choose by boolean fields. Prefix a field with ! to negate |
| `{include "duration"}` | Expand the sibling duration.partial.cameot with current loop bindings |
| `{{` and `}}` | Print literal braces in Cameo mode |

Start a file with `#!cameo` on its own line when it contains doubled braces.
Unmarked files containing `{{` or `{%` select legacy Liquid automatically.
Use `#!liquid` to force that dialect.
For a native template, use Cameo syntax in every partial and layout.
See [Cameo Templates](templates.md) for locals, conditionals, expressions,
typed parameters, whitespace control, layout inheritance, streaming and
runtime limits. The native compiler checks expression types and emits Cameo
bytecode. The CLI, editor and generator share the same file selection.

The legacy Liquid path still supports dot paths, string filters, boolean
conditions, loops and named partials. It uses Fluid's strict variable and
filter checking with a fixed Unix epoch in UTC. The older .NET Check,
CheckFile and Render methods retain their compatibility behavior. Use
TemplateDocument.Load for file-based checking and dialect selection.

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

## Preview and incremental rendering

Use `cameo config plan manifest.json output` to compute a JSON list
without publishing files. A true changed flag means generation will write
the named output. A true reused flag means the engine skipped rendering.
Set `"incremental": true` in a trusted manifest to persist a managed
`.cameo-dependencies.json` beside the outputs. Keep that name reserved.
The internal sidecar joins the staged publication transaction. It is absent
from the list of changed user files. Removing it requests a fresh render.
Unrecognized sidecars are rejected. Outputs removed from the manifest
are left in place.

Only enable reuse for deterministic native templates on stable inputs.
The key includes the entry, reachable static template dependencies,
schema, raw and normalized input, encoding policy and engine module ID.
Output content must still match its recorded digest. Liquid entries always
render. Plan paths are relative to the manifest. Serialize writers for a
given destination. Rollback handles ordinary publication failures while
the process is alive. The .NET Generate overload accepts a cancellation token
and an optional synchronous callback for provisional writes. Cancellation
after a rename rolls back the batch. There is no crash journal or concurrent-edit lock.

## Presence constraints on composed records

Use [port.schema.json](../examples/config/port.schema.json) to select
exactly one of a direct pin and an addressed bus. Standard JSON Schema
[dependentRequired](https://json-schema.org/understanding-json-schema/reference/conditionals)
is directional. List both directions to require a pair. A trigger and all
its dependencies must be declared siblings. Lists are nonempty and unique.

For object fields, `oneOf` accepts exactly one matching branch and
`anyOf` accepts one or more. Each branch must contain only a nonempty
`required` array of distinct declared names. A branch containing two names
matches when both are present. The underlying JsonSchema.Net evaluator
checks the final object, including defaults. Zero, false and a permitted
null all count as present. These constraints survive standard schema export.
They do not alter merge precedence or the types used in templates.

## Allocation behavior

Parsing scans source locations before constructing one shared JSON document.
The input tree still belongs to the caller. Compiled plans can check simple
top-level arrays of strings, booleans or nulls directly on the serialized
values. JsonSchema.Net checks the remaining constraints. An item mismatch or
additional item constraint uses the complete schema for that check.
See the [measurements](../benchmarks/allocations/README.md) for the setup
cost, per-document savings and supported workloads.

## Repeated documents in .NET

Use `var plan = ConfigSchema.Compile(schema);` once, then call
`plan.Resolve(input)` with each new `ConfigSource`. Compilation captures
a private copy. Editing the original schema affects only future compilations.
Each resolved snapshot has independent data and origins. One-off callers can
continue using `CameoConfig.Resolve(schema, input)`.

A plan builds the standard validator once. For schemas with `x-unit`, it
also reuses the SharpUnits environment and resolves declared target units
on first use. Invalid quantities retain the input file and JSON pointer.
Input documents still undergo validation on every call.

A plan can be shared by concurrent callers. Keep each input stable until
resolution finishes. Merging, defaults, derivations and origins are local
to each call. Unit conversion and validator evaluation each have their own
short critical section per plan, so throughput need not scale linearly.

For layered inputs, use
`plan.Compose([new(baseline), new(change, Override: true)], [policy])`,
where `policy` is another compiled schema. Facts merge before overrides.
Only fields marked `x-override` can change. Each policy validates an
independent copy, so its defaults never appear in the result. Use
`snapshot.Explain("/hz")` to inspect assignment history.

Use `plan.CompileTemplate(text)` to type-check a report against the same
schema snapshot. The [template guide](templates.md#a-stable-schema-and-a-changing-report)
shows the compile-once workflow.

For a complete example, see the [batch recipe](cookbook.md#process-a-batch-with-one-schema-and-one-template).
Measure your workload with the [paired benchmark](../benchmarks/templates/README.md#compiled-configuration-plans).
Plan construction has a one-time cost. Keep a plan for the lifetime of a
stable schema and replace it when that schema changes.
