# Unicode and binary value verification

CAMEO-TEXT-001 remains draft. The tested Git tree was
`9340b5eea76992bf9ecc36662ba36e400ac8809a` on top of `27b3004`, before this
evidence note. The implementation reuses the existing strict UTF-8 decoder
and .NET Rune validation. It preserves byte-oriented string operations.
No external buffer borrowing, normalization, grapheme segmentation, C++
text runtime or new package dependency is included.

## Reproduction

Use an LF checkout with the pinned submodules. On Ubuntu 24.04 under
WSL the SDK was 11.0.100. The adjacent NexRT headers were exported with
LF from RTOS commit `9b715c15f0eddc824ac8f37284f767ed0f62e555`. A comparison
against its Windows checkout failed because that copy used CRLF. The Git
blob IDs matched for both headers. Use StrictDoc 0.33.1 on PATH.

```bash
test -d tests/Cameo.Tests && test -d ../rtos/include && test -d benchmarks/allocations || exit 1
export NEXRT_DIR=../rtos NEXRT_CXX=g++-14 NuGetAudit=false
export DOTNET_PROCESSOR_COUNT=3 CsCheck_Seed=0000KOIPe0C6
bash check.sh || exit 1
cov=$(mktemp -d) && test -d "$cov" || exit 1
dotnet test tests/Cameo.Tests -c Release --filter "FullyQualifiedName~TextValueTests" \
  --collect:"XPlat Code Coverage" --results-directory "$cov" -m:3 || exit 1
results=$(mktemp -d) && test -d "$results" || exit 1
export DOTNET_PROCESSOR_COUNT=4
dotnet build benchmarks/allocations/Allocations.csproj -c Release -m:3 || exit 1
dotnet benchmarks/allocations/bin/Release/net11.0/Allocations.dll check "$results" startup standard first-check first-library
```

## Results

The full Linux check passed. All 1,624 managed tests passed with zero skips.
The example suite (31 numbered programs plus cookbook and other checks),
C++ static audits and NexRT parity, two Rust differential tests, StrictDoc
export and VS Code tests passed. Existing compiler and analyzer warnings
remain in ICameoLspHostProvider.cs and ParallelAndAioTests.cs.

The focused Linux run passed 20 tests without skips. Coverlet 10.1.0
covered 66/69 executable lines and 18/20 branches in TextValues.cs.
Across the C# lines added by this change, the same focused run covered
86/95 lines and 20/24 branches, intersecting Cobertura file and line
numbers with the zero-context Git diff. This excludes noninstrumented
declarations and scripts. The focused tests did not execute the embedded
compiler's new exclusions or every profile registration branch.

Seed 12142026 exercised 128 byte sequences against the strict .NET UTF-8
decoder, including arbitrary octets and re-encoded text. Separate fixtures
cover overlong input, truncated sequences, invalid continuations, surrogate
encodings, non-scalars, embedded NUL, combining marks, receiver mismatches
and worker transfer. No differential mismatch was found.

In a separate Linux copy, changing `scalar > 0xffff` to `scalar >= 0xffff`
in TextValues.cs and repeating the focused test command without collection
failed ScalarBoundariesAndExactEquality only (1 failed, 19 passed). U+FFFF
counted as two code units instead of one. Stryker.NET 5.2.0 was stopped
after eight minutes of instrumentation and compile errors in other files.
No mutation score is available. The Windows attempt used the earlier
19-test snapshot from tests/Cameo.Tests with `dotnet stryker --project
Cameo.Runtime.csproj --configuration Release --mutate "**/TextValues.cs"
--test-case-filter "FullyQualifiedName~TextValueTests" --concurrency 2
--reporter JSON --reporter progress --output "$out/mutation"` with a
checked external artifact directory.

Windows SDK 11.0.101 passed 19 focused tests on the earlier snapshot
before the last scalar boundary case and capacity tuning. No macOS run.

## Allocation checks

Bytes per operation on Linux with the same four checks before and after
resizing library tables and the standard binding snapshot. The initial
columns already include the new types. Existing budgets were left intact.

| Operation | Initial | Sized | Budget |
| --- | ---: | ---: | ---: |
| Hermetic startup | 162568 | 137120 | 150000 |
| Default startup | 229520 | 194856 | 215000 |
| First check | 180240 | 154792 | 165000 |
| First library | 439216 | 413768 | 450000 |
