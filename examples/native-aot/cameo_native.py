"""Small ctypes host for trusted scripts using the Cameo Native AOT proof of concept."""
import ctypes as ct
from pathlib import Path


class CameoError(Exception):
    """A nonzero status returned by the native library."""

    def __init__(self, status, detail):
        super().__init__(detail or f"Cameo failed with status {status}")
        self.status = status


class Cameo:
    """Keep the library loaded for the process lifetime. Each call gets a new VM."""

    def __init__(self, library):
        self._lib = ct.CDLL(str(Path(library).resolve(strict=True)))
        self._eval = self._lib.cameo_eval_v1
        self._eval.restype = ct.c_int32
        self._eval.argtypes = (ct.c_char_p, ct.c_int32, ct.POINTER(ct.c_double),
                               ct.POINTER(ct.c_char), ct.c_int32)
        self.allocated = self._lib.cameo_allocated_v1
        self.allocated.restype = ct.c_int64
        self.allocated.argtypes = ()

    def run(self, source):
        """Evaluate str or UTF-8 bytes and return one double in the script's chosen unit."""
        if isinstance(source, str):
            source = source.encode("utf-8")
        if not isinstance(source, bytes):
            raise TypeError("Expected Cameo source as str or bytes")
        if len(source) > 0x7fffffff:
            raise OverflowError("Source exceeds the ABI length limit")
        result = ct.c_double()
        diagnostic = ct.create_string_buffer(4096)
        status = self._eval(source, len(source), ct.byref(result), diagnostic, len(diagnostic))
        if status:
            raise CameoError(status, diagnostic.value.decode("utf-8"))
        return result.value


if __name__ == "__main__":
    import sys
    cameo = Cameo(sys.argv[1])
    watts = cameo.run('return (12V * 250mA).in_unit("W").value')
    print(f"{watts:g} W")
