"""Small ctypes host for trusted scripts using the Cameo Native AOT proof of concept."""
import ctypes as ct
from pathlib import Path
from threading import current_thread


class CameoError(Exception):
    """A nonzero status returned by the native library."""

    def __init__(self, status, detail):
        super().__init__(detail or f"Cameo failed with status {status}")
        self.status = status


class Cameo:
    """Keep the library loaded for the process lifetime. run() gets a fresh VM."""

    def __init__(self, library):
        self._lib = ct.CDLL(str(Path(library).resolve(strict=True)))
        self._eval = self._lib.cameo_eval_v1
        self._eval.restype = ct.c_int32
        self._eval.argtypes = (ct.c_char_p, ct.c_int32, ct.POINTER(ct.c_double),
                               ct.POINTER(ct.c_char), ct.c_int32)
        self._prepare = self._lib.cameo_prepare_v1
        self._prepare.restype = ct.c_int32
        self._prepare.argtypes = (ct.c_char_p, ct.c_int32, ct.c_int32, ct.POINTER(ct.c_int64),
                                  ct.POINTER(ct.c_char), ct.c_int32)
        self._invoke = self._lib.cameo_invoke_v1
        self._invoke.restype = ct.c_int32
        self._invoke.argtypes = (ct.c_int64, ct.POINTER(ct.c_double), ct.c_int32,
                                 ct.POINTER(ct.c_double), ct.POINTER(ct.c_char), ct.c_int32)
        self._close = self._lib.cameo_close_v1
        self._close.restype = ct.c_int32
        self._close.argtypes = (ct.c_int64,)
        self.allocated = self._lib.cameo_allocated_v1
        self.allocated.restype = ct.c_int64
        self.allocated.argtypes = ()

    @staticmethod
    def _source(source):
        if isinstance(source, str):
            source = source.encode("utf-8")
        if not isinstance(source, bytes):
            raise TypeError("Expected Cameo source as str or bytes")
        if len(source) > 0x7fffffff:
            raise OverflowError("Source exceeds the ABI length limit")
        return source

    def compile(self, source, *, function=False):
        """Prepare a chunk, or evaluate a module once to capture its numeric function."""
        return Program(self, self._source(source), function)

    def run(self, source):
        """Evaluate str or UTF-8 bytes and return one double in the script's chosen unit."""
        source = self._source(source)
        result = ct.c_double()
        diagnostic = ct.create_string_buffer(4096)
        status = self._eval(source, len(source), ct.byref(result), diagnostic, len(diagnostic))
        if status:
            raise CameoError(status, diagnostic.value.decode("utf-8"))
        return result.value


class Program:
    """A thread-affine VM. Use with to release the native handle deterministically."""

    def __init__(self, host, source, function):
        self._host = host
        self._owner = current_thread()
        self._diagnostic = ct.create_string_buffer(4096)
        self._result = ct.c_double()
        self._handle = ct.c_int64()
        self._check(host._prepare(source, len(source), int(function), ct.byref(self._handle),
                                  self._diagnostic, len(self._diagnostic)))

    def _check(self, status):
        if status:
            raise CameoError(status, self._diagnostic.value.decode("utf-8"))

    def _ensure_open(self):
        if not self._handle.value or current_thread() is not self._owner:
            raise CameoError(6, "Closed or foreign-thread program")

    def __call__(self, *numbers):
        """Invoke the checked chunk or function with binary64 inputs."""
        args = (ct.c_double * len(numbers))(*numbers) if numbers else None
        self._ensure_open()
        self._check(self._host._invoke(self._handle, args, len(numbers), ct.byref(self._result),
                                       self._diagnostic, len(self._diagnostic)))
        return self._result.value

    def close(self):
        if self._handle.value:
            self._ensure_open()
            status = self._host._close(self._handle)
            self._handle.value = 0
            if status:
                raise CameoError(status, "Program close failed")

    def __enter__(self):
        self._ensure_open()
        return self

    def __exit__(self, *exc):
        self.close()

    def __del__(self):
        # Never finalize a VM from a foreign thread. Prefer explicit context management.
        if getattr(self, "_handle", None) and current_thread() is self._owner:
            self.close()


if __name__ == "__main__":
    import sys
    cameo = Cameo(sys.argv[1])
    watts = cameo.run('return (12V * 250mA).in_unit("W").value')
    print(f"{watts:g} W")
