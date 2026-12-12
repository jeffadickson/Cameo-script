# Cameo libraries

Choose one of these equivalent ways to refer to a module or its exports.

```swift
use engineering.waveform
use engineering.waveform as wf
use engineering.waveform { rms, frequency as hz }
```

The first form binds `waveform`. The second binds `wf`. The third binds only
`rms` and `hz`. Omit the file extension. Existing `import wf from "engineering.waveform"`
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
