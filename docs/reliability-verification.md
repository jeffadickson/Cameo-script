# Reliability and reporting verification

Each numbered entry tracks CAMEO-RR-NNN at the commit introducing it.
Requirements remain draft pending acceptance. Reproduce from the repository
root using .NET SDK 11.0.100 and `NEXRT_DIR=../rtos ./check.sh` on Linux.
Local verification used an isolated WSL snapshot with the same adjacent
NexRT checkout supplied by absolute path and StrictDoc 0.33.1. Full checks
include examples, C++20, Rust, StrictDoc and editor tests where installed.
Windows targeted runs use `dotnet test tests/Cameo.Tests -c Release --no-restore --collect "XPlat Code Coverage" --filter FullyQualifiedName~NAME`.
Coverage percentages below are whole instrumented assembly totals (line,
branch) for those filters. Coverlet cannot measure Cameo script branches.

## 001

NativeNestingIsBounded crashed the Windows host before the change and
with stack probes alone. With probes and a default depth of 64 it passed
1/1 both plain and instrumented (9.67%, 3.97%). Five callback paths check
recovery. A configured lower limit of 20 is still honored. Host stack sizes
vary. Embedders raising the limit must qualify their stacks.

Linux check.sh passed 1421 tests, 29 examples, native audits including RV32IM,
two Rust tests, StrictDoc and editor checks. For steps 1 and 2 the local CXX
wrapper selects GCC 14 with -std=c++23 only for nexrt_compat_probe.cpp.
First attempt found a separate CSV property failure (seed 8IkKL4pYQqn3).

## 002

CameoCommandTests passed 38/38 on Windows (17.93%, 10.19%). All three new
tests failed before binding was shared. Cases cover Unicode, spaces,
hermetic eval, ordinary eval and line mode with an input file.
