# Cameo.Netlist, Cameo.Cosim & Cameo.Netlist.Scripting

Standalone, `.NET 11` libraries implementing the **Cameo Flagship Netlist & Cross-Target Co-Simulation** ecosystem:

- **`Cameo.Netlist`** *(zero dependencies — pure .NET 11 BCL)*
  - Topology-first, Git-diffable hierarchical `.spicenet` (`spice.netlist.v3`) parser, canonical formatter, and elaborator (`module`, `use`, `$param`, `chain`, `model`, `rtl`, `bridge`, `mock`, `layout`, `pcb`, `verify`).
  - Independent dual SHA-256 provenance hashes: `electrical_sha256` (strictly invariant across schematic/PCB layout edits) and `layout_sha256` (schematic placements + PCB geometry).
  - Deterministic left-to-right signal-flow auto-placer + polyglot `.spice.svg` codec.
  - Mixed-signal **`velosim.netlist.v1` + `velosim.rtl.v1`** export & fail-closed importer (4 MiB / JSON depth 64 / pinned model SHA-256 verification).
  - Derived **`tscircuit` / `FieldworkPCB`**-aligned **Circuit JSON** emitter (`pcb_board`, `pcb_component`, `pcb_smtpad`, `pcb_plated_hole`, `pcb_trace`, `pcb_via`, `pcb_ratsnest`) + deterministic `FlagshipNetlist.CheckPcbDrc(...)`.
- **`Cameo.Cosim`** *(zero `Spice.*` / zero `SharpTestBench` dependencies — references only `Cameo.Netlist`)*
  - Target-agnostic `ICosimModel`, `CosimHub`, `MockModelRegistry`, atomic binary checkpoint/rollback, in-process filtered `ICosimListener`, and out-of-process `TcpCosimEventServer` / `NdjsonStreamCosimListener`.
  - Built-in behavioral mock library: `DramMockModel` (`cameo.dram.sdram`/`ddr`), `SpiFlashMockModel` (`cameo.flash.spi`), `I2cSensorMockModel` (`cameo.i2c.sensor`), and `Axi4MemorySlaveMock` (`cameo.axi4.ram`).
- **`Cameo.Netlist.Scripting`** *(zero `Spice.*` dependencies)*
  - Hermetic [`Cameo-script`](https://github.com/jeffadickson/Cameo-script) (`CameoEngine.CreateHermetic`) + ISO 80000 **`SharpUnits`** (`Cameo.Units`) scripting host (`net.*`, including `net.mock*`) and `CameoScriptMockModel` (`cameo.mock.script`) for custom behavioral peripherals written directly in `.cameo`.

## Cross-Repo Consumption (`Spice`, `VeloSim`, `SharpTestBench`, `FieldworkPCB`, etc.)

### Option A: Direct Project Reference via the `Cameo-script` Submodule (Recommended)

```xml
<ProjectReference Include="../external/Cameo-script/src/Cameo.Netlist/Cameo.Netlist.csproj" />
<ProjectReference Include="../external/Cameo-script/src/Cameo.Cosim/Cameo.Cosim.csproj" />
<ProjectReference Include="../external/Cameo-script/src/Cameo.Netlist.Scripting/Cameo.Netlist.Scripting.csproj" />
```

### Option B: Pack Local NuGet Packages (`.nupkg`)

```bash
dotnet pack src/Cameo.Netlist/Cameo.Netlist.csproj -c Release -o ./nupkgs
dotnet pack src/Cameo.Cosim/Cameo.Cosim.csproj -c Release -o ./nupkgs
dotnet pack src/Cameo.Netlist.Scripting/Cameo.Netlist.Scripting.csproj -c Release -o ./nupkgs
```

```xml
<PackageReference Include="Cameo.Netlist" Version="1.0.0" />
<PackageReference Include="Cameo.Cosim" Version="1.0.0" />
<PackageReference Include="Cameo.Netlist.Scripting" Version="1.0.0" />
```

### Option C: Browser / TypeScript (`FieldworkPCB`)

Export derived `Circuit JSON` via `VeloSimIngestion.ExportCircuitJson(doc)` to consume `pcb_board`, `pcb_component`, `pcb_smtpad`, `pcb_plated_hole`, `pcb_trace`, `pcb_via`, and `pcb_ratsnest` directly in TypeScript/Web tooling.
