# Template roadmap verification

Local Linux Release checks under Ubuntu 24.04 on WSL, .NET 11.0.100.
The numbered entries refer to the Git tree before adding each evidence
entry. CTPL-016 through CTPL-021 are draft requirements. Each step used
the full gate and focused coverage command in the [target record](template-targets-verification.md#reproduce).
NexRT was available with NEXRT_CXX=g++-14. Coverage counts Cobertura class
entries in src/Cameo/Templates only. It excludes generated renderers, CLI
processes and ConfigGeneration. Full-suite coverage was not collected.
The input tests use CsCheck seed 0000KOIPe0C6, 128 cases.
No native Windows or macOS full suite was run.

## 1. check HTML fragments and encode script and CSS strings

Git tree 06ffb909c2052006c9ace1a88b2e08d481f6430d. The full gate passed 1552 .NET tests and the coverage selection passed 110, with zero failures and skips. Template lines 646/675 and branch outcomes 628/770.
The checked contexts example rendered identical HTML via CLI and a fresh standalone .NET project with html set to false. The SHA-256 digest was 5a27981c35e1a9bc67e3e4a85d790399438e0ac6f14fd93e364911045789f447. This is a constrained grammar, not a general HTML sanitizer.

## 2. compose typed component slots and inherited block content

Git tree 78c6c6d63c6ce4bb12b0ce3d5b639f99f22707af. The full gate passed 1553 .NET tests and the coverage selection passed 111, with zero failures and skips. Template lines 689/720 and branch outcomes 679/828.
The component CLI example preserved the inherited heading and typed slot. The LSP test sent an unsaved component with an unused block and checked the diagnostic.

## 3. compile typed partials and arithmetic into standalone C#

Git tree 0a4b6bf371cd05526391204564d2040b45e57fc4. The full gate passed 1554 .NET tests and the coverage selection passed 112, with zero failures and skips. Template lines 762/805 and branch outcomes 754/948.
The isolated C# consumer matched VM output on four fixtures including zero and fractional Hz and the rounding case. An abbreviated shell run omitted the output variable required by a later check. The complete example script passed.

Stryker.NET 5.2.0 on Windows tested the Field routine in TemplateHtml at b72822d. The isolated archive used the [previous procedure](template-targets-verification.md#mutation-experiment) with 18 tests and the fixed seed literal. Command from Checks was `dotnet stryker -p Cameo.csproj -m '**/TemplateHtml.cs{1942..2502}' -c 2 --configuration Release -r Json -r ClearText`. The simulated build retried with restore. Stryker discarded uncompilable changes outside the selected scope. Of 22 selected mutants 17 were killed and five survived (77.27%). Four changed strings at lines 53 and 58 and one deleted the early return at line 54. This is a scoped result, not a whole-engine score. Step 4 adds diagnostic assertions without claiming a new score.

## 4. preview and reuse generation outputs with tracked dependencies

Git tree 5816d6b4a572888660e925049445baaf4390de1f. The full gate passed 1556 .NET tests and the coverage selection passed 114, with zero failures and skips. Template lines 807/855 and branch outcomes 787/982.
The ConfigGeneration and GenerationState files additionally measured 136/140 lines and 93/120 branches. A scratch copy of incremental.json returned both outputs on first generation, then an empty list. Appending a line to line.partial.cameot regenerated only clocks.txt. The report hash remained unchanged. A cancellation after the first rename restored both files and the dependency sidecar and a retry passed.

The first 1,555-test run preceded a backup namespace correction. On the revised source an HTTP failure classification test failed once and passed in isolation. A subsequent build ended without results. A fresh gate then passed on the revised source. Remote push CI for step 1 had one Windows network policy test failure, and steps 2 and 3 passed on all three platforms.

## 5. preview localized reports with editor target diagnostics

Git tree 61171073cd8550e6ec807d7a8edfc0e9759af047. The full gate passed 1557 .NET tests and the coverage selection passed 115, with zero failures and skips. Template lines 843/895 and branch outcomes 839/1042.
Saved-sample preview passed via the CLI and Node editor adapter. VS Code 1.145.2 in a separate extension host also opened the actual saved localized.cameot and displayed "2 channels at 1.234,50 Hz" as plain text in editor column 2. The test selected de-DE programmatically, used a separate command ID, and redirected the CLI call to the WSL build. Unsaved target diagnostics were tested with JSON-RPC. Step 4 CI passed on Windows, macOS and Ubuntu.
