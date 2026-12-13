# Cameo Templates verification

Local run on 2026-12-12 against Cameo base 4c440ba. CTPL-001 through CTPL-012
are draft requirements. See [Cameo Templates](templates.md) for the public
contracts and limits. Source identities used for the run are Git objects.

| Input | Revision or blob |
| --- | --- |
| Last implementation commit before examples | 55a5906 |
| src/Cameo/Templates tree | 5182dbddc108ca029a0ed850724ca60086ef9d4e |
| TemplateEngineTests.cs for the full gate | 1942ff6baf66be1b9cc8c72be010696db34714f8 |
| TemplateEngineTests.cs for the follow-up | 1e31b11185fe445afd34d71ef23d639a561c5896 |
| examples/template-host/Program.cs | 786d1c2ec2ba0d2c788dee051f5fd26bf9bc1c70 |

## Reuse decision

The existing [Fluid.Core 3.0.1](https://github.com/sebastienros/fluid) MIT
dependency handles the Liquid compatibility path. [Scriban](https://github.com/scriban/scriban)
offers another expression and template language, with a separate parser
and runtime. It was reviewed as an alternative only. Neither provides
Cameo's own record typing, function resolution or bytecode. The chosen
compiler uses the existing Cameo expression parser, type checker, hermetic
VM and formatter, and the platform HtmlEncoder. No new runtime dependency
or repository was introduced. The checked expression and Unicode test
was the initial bounded execution trial. The existing public Fluid helpers
remain available for host compatibility.

## Reproduction

Use a Linux checkout with the prerequisites in AGENTS.md and the adjacent
NexRT checkout. The local WSL environment uses .NET SDK 11.0.100,
StrictDoc 0.33.1 and Node 18.19.1. Iteration tests disabled analyzers.
The final gate uses normal build settings.

```sh
test -d src/Cameo && test -d tests/Cameo.Tests && test -d ../rtos || exit 1
export DOTNET_PROCESSOR_COUNT=6 NEXRT_DIR=../rtos NEXRT_CXX=g++-14
./check.sh
out=$(mktemp -d) || exit 1
test -d "$out" || exit 1
dotnet test tests/Cameo.Tests/Cameo.Tests.csproj -c Release --no-build --no-restore -m:2 \
  --filter "FullyQualifiedName~TemplateEngineTests|FullyQualifiedName~NativeTemplateTests|FullyQualifiedName~ConfigTests|FullyQualifiedName~CameoLspTests|FullyQualifiedName~CameoCommandTests" \
  --collect:"XPlat Code Coverage" --results-directory "$out" -v quiet
test -d examples/template-host || exit 1
export DOTNET_PROCESSOR_COUNT=2
dotnet run --project examples/template-host -c Release
cameo=src/Cameo.Cli/bin/Release/net11.0/cameo.dll
test -d examples/config || exit 1
dotnet "$cameo" config generate examples/config/timing.json "$out"
dotnet "$cameo" config generate examples/config/timing.json "$out"
```

With the separate RegForge.Core snapshot described in
[the configuration verification record](cameo-config-verification.md),
the integration command was `bash src/Cameo.RegForge/verify.sh --no-restore -p:RunAnalyzers=false`
after the previous restore. The native design checks rejected a collision and
an insufficient stride. Successful report checks used the expanded register
sample_1 at byte offset 20, 32 bits wide, and a 48.00 MHz clock. No HDL simulation
was involved. The original RegForge checkout was left unchanged.

Seeded input checks use CsCheck 5.0.1, one thread, seed 0000KOIPe0C6,
128 cases exercising nested pairing, truncation and brace escapes. These are
bounded checks. No sustained coverage-guided fuzz campaign was run.
The concurrency case shares a cache entry between four callers and compares
each independent render. Editor checks are JSON-RPC and Node tests only.
No interactive VS Code, macOS, or remote CI run was performed.

## Mutation scope

Stryker.NET 5.2.0 on Windows used an isolated git archive of src/Cameo and
the six TemplateEngineTests cases at 0146dcf. The scratch Cameo project
referenced the Linux Release CLI dependency DLLs, excluding cameo.dll and
Cameo.Language.dll. The separate net11.0 Checks project reused Cameo.Tests
package versions. With DOTNET_PROCESSOR_COUNT=2 the command from Checks was
`dotnet stryker -p Cameo.csproj -m '**/TemplateProgram.cs{9094..10056}' -c 2 --configuration Release -r Json -r ClearText`.
The character range selects Expression and Display at that revision.
The simulated build warned and Stryker discarded uncompilable mutations
elsewhere. The mutation run does not cover the whole engine or later steps.

Stryker recorded 14 killed, five surviving and two uncovered mutations
(66.67%). The survivors involved reserved expressions, parser mode, the
syntax error handler and two format suffix conditions. The uncovered changes
were in the reserved expression diagnostic. Follow-up assertions exercise
each reservation independently and check a quoted colon. The original
mutation score stands. Stryker was not rerun against the additional assertions.

## Results

The local Linux Release gate passed with six warnings, 1,547 .NET tests
passed, zero failed and zero skipped. All 30 standard examples and the config,
template frontend and template VM examples passed. The gate also passed
Cameo.Embed checks, two Rust integration tests, editor checks and StrictDoc.
The follow-up changed only assertions and documentation. To repeat its
focused coverage run, omit `--no-build` from the coverage command above.

The rebuilt focused suite passed 105/105 with zero skips. The analyzer also
reported xUnit1031 in ParallelAndAioTests.cs. Counting Cobertura class line
entries for files under src/Cameo/Templates gave 364/381 lines (95.5%)
and 329/426 branch outcomes (77.2%). Across all files instrumented by
this focused run the totals were 11,996/47,149 lines and 7,470/42,712
branches. These figures exclude the standalone benchmark, CLI subprocesses
and RegForge smoke run. Full-suite coverage was not collected.

## Timing sample

On the shared WSL host, one warm-up per path preceded ten measured renders
of 1,000 rows each. Each output matched the independently calculated 10,436
characters. Compilation plus rendering averaged 214.534 ms per render.
Cache lookup plus rendering averaged 77.038 ms. Both include VM startup
and output comparison. This single run under shared load does not estimate
performance on other machines or workloads.

The first config generation reported `["timing.html"]`, with the escaped
heading and 1.25 MHz (800.0 ns) reference. The second reported `[]`.
