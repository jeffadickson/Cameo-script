# Cameo libraries

Choose one import form per binding. Try these with the shipped
[waveform module](../examples/lib/engineering/waveform.cameo).

```swift
use engineering.waveform
use engineering.waveform as wf
use engineering.waveform { calibrated as applyGain }
```

The first form binds `waveform`. The second binds `wf`. The third binds only
`applyGain`. Omit the file extension. Existing `import wf from "engineering.waveform"`
works unchanged. Both forms share the same checker and module cache.

## Search order

For file entry points the script directory wins, then its `lib/`, then
`.cameo/lib/`, followed by host-provided `ModulePaths`. Standard execution
retains a final current-directory fallback. Sandboxed and hermetic callers
must provide explicit roots for in-memory source. Use a fresh engine for an
independent project. Modules are cached for the life of an engine.

## Namespaces and discovery

Run `cameo lib list examples` to list direct project scripts and nested
modules in its two library roots. For `use engineering.waveform`, each root
is searched for `engineering/waveform.cameo` before
`engineering/waveform/init.cameo`. Put nested namespaces under `lib/` for
discovery. The index omits hidden and linked entries and stops at 32 levels.

## Public API

Use `export` on public declarations. Helpers stay private. Run
`cameo lib exports report examples` for machine-readable names, locations
and runtime-value flags. This reads the parser's export table without
evaluating any top-level code. Type-only aliases participate in checking.

## Dependencies

Use project-root names inside libraries too. A file in `lib/eng/` can
`use baseRate` from `lib/baseRate.cameo`. Managed checking resolves nested
imports and diagnoses circular typed imports. Dynamic `require` is separate.

For `cameo embed`, use a direct, checked, named import such as
`use scaling { scaleCounts }` beside `examples/lib/scaling.cameo`.
Place imports first and select every function exactly once without aliases. Static modules can
only contain exported functions. Their bodies must meet the normal VM
profile. The compiler links declarations into the entry scope at build
time. No module tables or dynamic loading are needed on the device.

## Manifests

`cameo lib manifest scaling examples` reads `examples/lib/scaling.cameo.json`.
Plain source imports need no manifest. For distribution, put JSON next to
each source file, using the full dotted module name and exact three-part
nonnegative integer versions (no ranges, prefixes or leading zeroes).

```json
{"name":"eng.gain","version":"1.0.0","description":"Calibrated gain","dependencies":{"scaling":"1.0.0"}}
```

The runtime never fetches dependencies. Versions are checked by library tools.

### Example with a pinned dependency

Try `cameo lib check engineering.waveform examples`. The shipped
[waveform library](../examples/lib/engineering/waveform.cameo) uses the same
integer scaling function as embedded code. Its manifest pins `scaling` to
`1.0.0`. From a script beside `examples/lib/`:

```swift
use engineering.waveform as wf
let values = wf.calibrated([-2, 0, 3], 4)
test.expectEq(values[0], -8)
```

## Check before use

`cameo lib check report examples` requires an explicit export and checks
the source with the hermetic type checker. For manifested modules, declare
each top-level source import exactly once in `dependencies`. The checker
walks exact pins up to 64 levels, including shared dependencies. Missing
sources, cycles, name mismatches and version conflicts fail. Built-in units
and safe numerics need no package. Dynamic loads are outside this graph.

## Generate documentation

`cameo lib docs report examples > report-api.md` emits Markdown from public
declarations and preceding `//` comments. Include parameter types, units,
assumptions and failure conditions in the source comments. Generated output
includes the module version and description when present. It omits bodies.

## Package and install

From the repository root, with an existing consumer project named `demo`:

```sh
cameo lib pack scaling scaling.cameopkg examples
cameo lib install scaling.cameopkg demo
cameo lib check scaling demo
```

A package is a ZIP containing `library.json` (up to 64 KiB) and UTF-8
`source.cameo` (up to 8 MiB). Install exact dependencies first. Installation
checks the staged source against the target project and publishes it as
`.cameo/lib/scaling/init.cameo` with adjacent metadata. The CLI refuses
to overwrite archives or installed modules. For removal, review dependencies
and remove only the installed module directory you own. There is no
automatic undo, network registry, signature verification or dependency
download. Treat packages as source code and review their origin before use.

## Editor support

Use a language client connected to `cameo lsp`. Begin a line with `use `
to complete visible modules, including dotted names, or type a module
alias followed by a dot for checked members. Go to Definition opens
the library on disk for a module name and the exported declaration for
a selected binding or qualified member. Save library edits before rechecking
the calling document. The bundled TextMate grammar also highlights `use`.

## Tooling choices

The parser lowers `use` into the existing import AST. The command registry,
checker and [language server](https://microsoft.github.io/language-server-protocol/specifications/lsp/3.17/specification/)
provide the existing integration points. The CLI uses .NET 11
[System.Text.Json](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsonserializer?view=net-11.0)
and [ZipArchive](https://learn.microsoft.com/en-us/dotnet/api/system.io.compression.ziparchive?view=net-11.0).
A source-only package is intentionally smaller in scope than
[NuGet version resolution](https://learn.microsoft.com/en-us/nuget/concepts/package-versioning).
The current tools accept a single version per module, with no range solver
or machine-wide dependency cache. MCP transport remains a separate capability.
