# Calling Cameo from Python

[Benchmark results and verification](measurements.md)

This proof of concept runs **trusted scripts** in a checked hermetic
Cameo VM. Use `run` for fresh state or `compile` for repeated work. The native library includes the source compiler,
bytecode interpreter and SharpUnits. Python needs only [ctypes](https://docs.python.org/3/library/ctypes.html)
and the platform library. The managed reference program needs .NET 11.

```python
from cameo_native import Cameo

cameo = Cameo(library)  # Path to the native library for this OS and CPU
watts = cameo.run('return (12V * 250mA).in_unit("W").value')
print(f"{watts:g} W")  # 3 W
```

Read [power.cameo](power.cameo) as UTF-8 bytes and pass them to `run` for
a 9 W calculation. It uses a function, zero-based list and a Unicode check.
Each `run` includes parsing, checking, bytecode compilation, execution and disposal.
The IL JIT is disabled. Assembly loading, arbitrary .NET host registration,
HDF5, async I/O, general object exchange and untrusted execution are outside
this experiment. The VM step limit is one million. It does not bound parsing,
native functions, allocations or elapsed time.

## Compile once for repeated calls

```python
from pathlib import Path

with cameo.compile(Path("power.cameo").read_bytes()) as power:
    print(power(), power())  # 9.0 9.0

with cameo.compile(Path("watts.cameo").read_bytes(), function=True) as watts:
    print(watts(12, 250), watts(12, 500))  # 3.0 6.0
```

The first form checks and compiles the script once. Each call runs the chunk
with new locals in the same VM. The second form runs the module once and
keeps its returned function. Use fixed-arity `number` parameters and supply
all arguments as binary64 numbers. [watts.cameo](watts.cameo) attaches
volts and milliamperes inside the script so SharpUnits checks the equation.
Both forms require exactly one numeric result per call.

Use a separate context per thread. Always exit the context or call `close()`
on its creating thread. Closing twice from Python is harmless. Each prepared
program has its own VM. Globals and captured state can persist across calls,
including mutations made before a runtime error. Each invocation resets the
step budget. Close and prepare again to discard state. No implicit script
cache or cross-thread VM sharing is used.

Add `--prepared` to the benchmark commands below to measure all four modes.
The first result includes preparation. See [the native profile](profile.md)
for measured allocation, latency and instruction counts.

## Build and run

Start in the repository root with the pinned submodules, Python 3.9+,
.NET 11 SDK and the [Native AOT toolchain](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/).
Use a new output directory outside the checkout. The build is opt-in.

Windows x64 with Visual Studio C++ build tools, in PowerShell

```powershell
if (!(Test-Path -LiteralPath 'examples/native-aot' -PathType Container)) { throw 'Start at the Cameo root' }
if (!(Test-Path -LiteralPath $env:TEMP -PathType Container)) { throw 'Missing TEMP' }
$out = (New-Item -ItemType Directory -Path (Join-Path $env:TEMP ([guid]::NewGuid().ToString()))).FullName
if (!(Test-Path -LiteralPath $out -PathType Container)) { throw 'Missing output directory' }
dotnet publish examples/native-aot/CameoNative.csproj -c Release -r win-x64 -o "$out/native"
if ($LASTEXITCODE -or !(Test-Path -LiteralPath "$out/native" -PathType Container)) { throw 'Publish failed' }
py -B examples/native-aot/cameo_native.py "$out/native/CameoNative.dll"
py -B examples/native-aot/test_native.py "$out/native/CameoNative.dll"
dotnet publish examples/native-aot/baseline/Managed.csproj -c Release --no-self-contained -o "$out/managed"
if ($LASTEXITCODE -or !(Test-Path -LiteralPath "$out/managed" -PathType Container)) { throw 'Publish failed' }
py -B examples/native-aot/benchmark.py "$out/native/CameoNative.dll" "$out/managed/Managed.dll"
```

Linux x64 with clang and zlib development headers

```bash
test -d examples/native-aot && test -d /tmp || exit 1
out=$(mktemp -d) && test -d "$out" || exit 1
dotnet publish examples/native-aot/CameoNative.csproj -c Release -r linux-x64 -o "$out/native" || exit 1
test -d "$out/native" || exit 1
python3 -B examples/native-aot/cameo_native.py "$out/native/libCameoNative.so"
python3 -B examples/native-aot/test_native.py "$out/native/libCameoNative.so" || exit 1
dotnet publish examples/native-aot/baseline/Managed.csproj -c Release --no-self-contained -o "$out/managed" || exit 1
test -d "$out/managed" || exit 1
python3 -B examples/native-aot/benchmark.py "$out/native/libCameoNative.so" "$out/managed/Managed.dll"
```

## ABI and limitations

The [shared library](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/libraries)
must stay loaded for the process lifetime. All functions use cdecl.

```c
#include <stdint.h>
int32_t cameo_eval_v1(const uint8_t *source, int32_t length, double *result,
                      uint8_t *error, int32_t capacity);
int64_t cameo_allocated_v1(void);
int32_t cameo_prepare_v1(const uint8_t *source, int32_t length, int32_t function,
                         int64_t *handle, uint8_t *error, int32_t capacity);
int32_t cameo_invoke_v1(int64_t handle, const double *arguments, int32_t count,
                        double *result, uint8_t *error, int32_t capacity);
int32_t cameo_close_v1(int64_t handle);
```

Use function mode 0 for a chunk or 1 for a returned function. A successful
prepare writes a new opaque handle. Invoke and close it only on that thread.
The argument pointer may be null when count is zero. Status 6 indicates
an unknown, closed or foreign-thread handle. Close releases the VM.

Pass distinct, valid, caller-owned buffers for the whole call. Source lengths
are in bytes. The non-null error buffer must have at least one byte and receives
a NUL-terminated UTF-8 diagnostic, truncated at a scalar boundary if needed.
The numeric output changes only on success. Status 0 means success, 1 invalid
argument or UTF-8, 2 compilation failure, 3 runtime failure or abort, 4 unexpected
result shape and 5 unexpected host failure. The Python wrapper raises
`CameoError` with a `status` attribute. Return one number. Integer values beyond
the binary64 exact integer range can lose precision. A quantity must first be
converted to the desired unit and reduced to its numeric value. The allocation
export measures managed bytes allocated on the current thread for benchmarking.

The compiler emits typed JSON and CSV schemas using `JsonEncodedText` because
reflection-based string serialization lost metadata after Native AOT trimming.
PureHDF still emits IL2104 and IL3053 warnings during publish. The hermetic
entry point does not enable that library. macOS remains unverified.
