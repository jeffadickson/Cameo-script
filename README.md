# Cameo

**Cameo** is a statically typed, deterministic, embeddable scripting language and toolchain on .NET 11 — with a companion zero-heap freestanding C++20 embedded target (**`Cameo.Embed`**) designed for hardware bring-up, register/AXI bus debugging, and real-time firmware (such as [NexRT](https://github.com/jeffadickson/rtos)).

[Python Native AOT example](examples/native-aot/README.md) · [Unicode and binary data](docs/language.md#strings) · [Runnable Unicode example](examples/31-unicode.cameo) · [Library guide](docs/libraries.md) · [Cookbook](docs/cookbook.md) · [Report API](docs/report-api.md)

## Cameo-config

For .NET batch processing, [compile a schema once](docs/cameo-config.md#repeated-documents-in-net)
and [render multiple captures](docs/cookbook.md#process-a-batch-with-one-schema-and-one-template)
with the same checked template.

[Check a configuration](docs/cameo-config.md), combine layered settings, convert
engineering units and render [Cameo Templates](docs/templates.md) with
expressions like `{1000000000.0 / channel.hz:.1f} ns`. See the
[timing report](examples/config/timing.cameot) for typed partials and layout
inheritance. Generate final text at build time or emit a
[standalone C# view](docs/templates.md#deploy-a-standalone-c-view) for new
data at runtime. The [template survey](docs/template-survey.md) compares
42 tools and describes open gaps. The [acquisition example](examples/config/)
uses the same schema for a Cameo record and a YAML mapping. An optional
[RegForge bridge](src/Cameo.RegForge/) expands reusable register layouts.

## Start with a recipe

The [engineering cookbook](docs/cookbook.md) includes recipes, from building
large tables to publishing a regression report. Run its checked companion
from the repository root with `dotnet run --project src/Cameo.Cli -- run --hermetic examples/cookbook.cameo`.

```cameo
let readings = snapshot([3.0, 3.25])
let samples = [...readings, 3.5]
print($"{samples[1]:.3f} V")
```

See [formatting and ownership](docs/language.md#formatting-engineering-values),
[report composition](docs/report.md), [profiling](docs/jit.md#profile-a-run)
and [verification evidence](docs/reliability-verification.md).

For asynchronous code, start with the [file pipeline](examples/08-file-futures.cameo)
and [report batch](examples/30-async-reports.cameo). Compose work with
`map` and `andThen`, propagate a typed failure with `try job.result()`,
and use `TaskScope.joinAll` to collect failures from every child.
See [recipe 11](docs/cookbook.md#11-build-a-batch-of-reports).

## Allocation budgets

The [managed allocation suite](benchmarks/allocations/README.md) checks
per-operation byte ceilings for the compiler, runtime, tooling, configuration,
templates and engineering adapters. Capture EventPipe allocation stacks in
a separate run to investigate regressions. The embedded C++ runtime retains
its independent zero-heap checks.

## Highlights

- **Cameo 1.0 typed & functional surface**: `fn` (with default parameters and compile-time named arguments), `let`/`var`, braced blocks, immutable-by-default `record` (with structural equality/hashing, auto-freeze, `expr with { ... }` copy-update, and explicit `mut record` opt-in), algebraic discriminated `union` types, structural & nominal `interface`, `enum`, expression-position `if`, exhaustive `match` (unions, enums, `Result<T, E>`, booleans, `a..=b`/`a..b` ranges, record destructuring, OR-patterns, `is Type(binding)`, `if` guards), pipelines `|>` with `_` placeholder, forward composition `>>`, complete `Result<T, E>` and `List<T>` functional combinators, `try`/`catch`, `using`, `??`, `?.`, `/regex/flags`, `export`/`import`, 0-based `List<T>` / `FloatArray` / tuples / half-open slicing `x[a:b]`, `Dict<K, V>` (`#{...}`), `Set<T>` (`#[...]`), multi-clause comprehensions, `in`/`!in`, `cameo fmt [--check]`, and built-in `cameo lsp`.
- **Starlark-grade determinism & safety by design**:
  - Strictly deterministic `--hermetic` profile (`CameoEngine.CreateHermetic`): frozen stdlib modules & global stdlib keys, zero object-hash leaks in `tostring()`, mutation-during-iteration guards, cycle-safe deep `freeze()`, deterministic `parallel.map`, and explicit-seed `math.rng(seed)`.
  - Hosted safety: `FilePolicy`, socket-level IP-validated `NetworkPolicy`, deterministic `MaxSteps` budgets, `BytecodeValidator`, and `Sandboxed` profile.
- **Scientific & engineering standard libraries**:
  - Native physical unit literals (`2.5V`, `100nF`, `4.7kOhm`, `40mm`) and ISO 80000 compile-time dimension/affine safety (`Cameo.Units` / [SharpUnits](https://github.com/jeffadickson/SharpUnits), including `units.range` and `units.tol`).
  - Checked/saturating/wrapping integers, SIMD batch ops, Q32.32 `Fixed64`, and IEEE 754 `Decimal64`/`Decimal128` (`Cameo.SafeNumerics` / [SharpSafeNumerics](https://github.com/jeffadickson/SharpSafeNumerics)).
  - `FloatArray` (SIMD `System.Numerics.Tensors.TensorPrimitives` vector math, activations, `fma`, `cosineSimilarity`, `distance`, `norm`, stats, quantiles, 1D interpolation, freeze), HDF5 (`Cameo.Hdf5`), GTKWave `.fst` waveforms (`Cameo.Fst`), and IL JIT tiering (`Cameo.Jit`).
- **Hardware & formal verification core (`CAMEO-HL-001..005`)**:
  - Signed arithmetic right shift `>>>` / `>>>=` (across .NET VM, IL JIT, C++20 `Cameo.Embed`/NexRT, and Rust), first-class compile-time-checked arbitrary-width bitvectors `Bv<N>` / `SInt<N>`, hermetic `bit.*` intrinsics (`bv`, `sint`, `bits`, `concat`, `rep`, `zext`, `sext`, `popcnt`, `ashr`, `clz`, `ctz`, `rotl`, `rotr`, `bswap`, `reverse`), declaration `@attributes`, canonical type-checked JSON AST export (`cameo ast [--no-check]`, schema [`docs/schemas/cameo.ast.v1.schema.json`](docs/schemas/cameo.ast.v1.schema.json)), [`formal.d.tl`](src/Cameo.Runtime/Types/prelude/formal.d.tl) temporal/verification prelude, and synchronized Rust crate [`rust/cameo-parser`](rust/cameo-parser) with differential conformance tests.
- **Structured file I/O & everyday stdlib**:
  - Policy-checked railway one-call `fs.read`/`write`/`append`/`readLines`/`writeLines`, `json.load`/`save`, `csv.load`/`save`, `hex.load`/`save`, and IEEE 1800 Verilog `$readmemh`/`$readmemb` `hex.readmem`/`writemem` (plus hermetic `hex.parseMem`/`formatMem`), `Dict.pop`/`setDefault`/`update`, `math.clamp`/`lerp`/`gcd`/`lcm`, `string.padStart`/`padEnd`/`indexOf`/`lastIndexOf`, and hermetic `crypto.sha256`/`sha512`/`hmac`.
- **Typed .NET host interop**: `Register`, `Expose` (`[Expose]`/`[Hide]`), `DefineValue`, and `DeclareGlobal` wired directly into the static type checker (including compile-time named arguments).
- **`Cameo.Embed` — static C++20 embedded VM & hardware debugger**:
  - Compiles a strict zero-heap subset (including immutable/`mut` records, non-recursive scalar-payload `union`s, `>>>`, and `math.clamp`/`gcd`/`lcm`; no units, no dynamic dictionaries/maps, no heap strings, integer-only by default) to 8-byte-aligned Castagnoli CRC-32C `CEMB` v1 packages, freestanding C++20 `.rodata` headers, UART hex streams, and `.cemb.map.json` source-line debug maps.
  - Standalone zero-heap, zero-exceptions, zero-RTTI, zero-constructor C++20 `StaticVm` (`embed/cameo_embed/include/cameo_embed_vm.hpp`) with optional 8-byte `CAMEO_EMBED_COMPACT_32=1` mode (~50% SRAM reduction on 32-bit MCUs).
  - First-class `Ptr` values & zero-overhead struct/bitfield overlays (`read/write*_at`, `bits32_at`, `rmw_bits32_at`), CMSIS-SVD / board register-map generator (`--gen-regmap`), explicit `axi.*` MMIO/burst/watchpoints/`BusTraceRing` → GTKWave `.fst` (`--trace-to-fst`), `dbg.*` bitfields/hexdump/trace, `rtos.*` task/queue/DMA/HWSched inspection, on-target PC breakpoints & resumable single-stepping, power-fail-atomic `JournalFsScriptStore` flash slots, and live UART hot-loading (`--upload`) verified on QEMU ARM Cortex-M3 (`mps2-an385`).

## Repository Layout

| Path | Description |
| --- | --- |
| `src/Cameo.Runtime` | Core bytecode VM, parser, static type checker, compiler, stdlib, host interop, security policies |
| `src/Cameo` | Managed `CameoEngine`, formatter (`CameoFormatter`), Language Server (`CameoLspServer`), canonical AST serializer (`CameoAstSerializer`), and command layer |
| `src/Cameo.Cli` | `cameo` CLI (`run`, `check`, `ast`, `test`, `fmt`, `lsp`, `dump`, `repl`, `embed`, `-e`/`-n`/`-p`) |
| `src/Cameo.Embed` | Embedded profile compiler, `CEMB` v1 emitter, SVD regmap generator, FST exporter, uploader & remote debugger |
| `src/Cameo.Jit` | .NET IL JIT compiler (`IlCompiler`, `JitLibrary`) |
| `src/Cameo.Fst` | GTKWave `.fst` waveform reader/writer |
| `src/Cameo.Hdf5` | HDF5 scientific data I/O |
| `src/Cameo.Units` | Physical units bridge (`external/SharpUnits`) |
| `src/Cameo.SafeNumerics` | Safe integers, `Fixed64`, `Decimal64`/`128` bridge (`external/SharpSafeNumerics`) |
| `src/Cameo.Jaq` | Optional `jaq` bridge (adjacent `JAQNET_DIR` / `JaqNet` package; kept outside `Cameo.slnx`) exposing compiled filters, `JaqShaper`, `JaqNet.Formats`, and `JaqLibraries.Linq`/`Tensor` |
| `src/Cameo.Netlist` | Zero-dependency hierarchical `.spicenet` (`spice.netlist.v3`) IR, dual SHA-256 provenance, polyglot `.spice.svg`, `velosim.netlist.v1`/`rtl.v1`, Circuit JSON & PCB DRC |
| `src/Cameo.Cosim` | Target-agnostic co-simulation contracts (`ICosimModel`, `CosimHub`, checkpoint/rollback, TCP/NDJSON listeners, DRAM/SPI/I2C/AXI4 behavioral mocks) |
| `src/Cameo.Netlist.Scripting` | Hermetic Cameo 1.0 + ISO 80000 `SharpUnits` netlist scripting frontend (`net.*`) and `CameoScriptMockModel` |
| `embed/cameo_embed` | Standalone freestanding C++20 `StaticVm` + NexRT adapter (`cameo_embed_vm.hpp`, `cameo_embed_nexrt.hpp`) |
| `rust/cameo-parser` | Zero-dependency Rust lexer, parser, and canonical `cameo.ast.v1` JSON AST crate with C# differential conformance tests |
| `examples/` | 33 numbered Cameo 1.0 programs (all `fmt --check` verified) + managed `CameoHost` sample |
| `editors/vscode/` | VS Code syntax highlighting (`source.cameo`), save-time diagnostics, and built-in `cameo lsp` integration |
| `docs/` | Cameo 1.0 specification (`spec-v1.md`), StrictDoc specs (`requirements/`), JSON Schemas (`schemas/`), language guide (`language.md`), embedded VM guide (`embed.md`) |
| `tests/Cameo.Tests` | xUnit, CsCheck, and Hedgehog test suite |

## Reports and performance

See the [report cookbook](docs/report.md) for typed metrics, reusable
builders, self-contained SVG, saved baselines and runnable tools for
`cameo test --json` evidence and `test.bench` timings.

## Quick Start

Clone with submodules (`SharpUnits`, `SharpSafeNumerics` and `LogForge`):

```bash
git clone --recurse-submodules https://github.com/jeffadickson/Cameo-script.git
cd Cameo-script
./check.sh
```

[CI](https://github.com/jeffadickson/Cameo-script/actions/workflows/ci.yml) runs the Release build, managed tests, examples (including JIT and async reports), and native C++20 VM tests on Linux, Windows, and macOS. Linux also checks ELF objects, Rust parser conformance, and the VS Code extension. To run just the three native VM test configurations, use `bash embed/cameo_embed/run.sh --host-only`.

Run hermetic examples or compile an embedded hardware diagnostic image:

```bash
dotnet run --project src/Cameo.Cli -- run --hermetic examples/16-hermetic-engineering.cameo
dotnet run --project src/Cameo.Cli -- run --hermetic examples/19-hermetic-build-graph.cameo
dotnet run --project src/Cameo.Cli -- run --hermetic examples/20-algebraic-expr-eval.cameo
dotnet run --project src/Cameo.Cli -- run --hermetic examples/23-scientific-monte-carlo.cameo
dotnet run --project src/Cameo.Cli -- embed --boot-only-closures --out-header diag.hpp --out-hex diag.hex --out-map diag.map.json examples/17-embed-axi-debug.cameo
```

See [docs/spec-v1.md](docs/spec-v1.md), [docs/language.md](docs/language.md), and [docs/embed.md](docs/embed.md) for full documentation.

### Reusable Cameo libraries

Use `use report`, `use engineering.waveform as wf` or
`use acquisition { Acquisition, bench }`. The [library guide](docs/libraries.md)
covers search order, static embedded imports, exact dependency pins and
offline distribution. Try `cameo lib list examples`,
`cameo lib check report examples` or `cameo lib docs report examples`.
The [cookbook](docs/cookbook.md) loads a typed acquisition configuration.

## Try a browser report

Open the [offline clock report](examples/config/browser.html) from a local
checkout. Toggle a channel and save the updated text. The generated
[JavaScript view](examples/config/browser.generated.js) runs locally.
See the [browser target guide](docs/templates.md#render-live-data-in-a-browser).

### Configuration and template examples

Try the [port selection rules](examples/config/port.schema.json),
[Polish plural labels](examples/config/plurals.cameot) and
[streaming cookbook](docs/cookbook.md#write-a-report-without-buffering-its-complete-output).
The [render benchmark](benchmarks/templates/README.md) compares identical
register text across five engines.

## License

Cameo is under the [MIT license](LICENSE). Two type files come from the Teal compiler, also MIT;
see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
