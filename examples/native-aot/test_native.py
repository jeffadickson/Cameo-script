"""Exercise the published shared library from CPython, including the failure ABI."""
import ctypes as ct
from concurrent.futures import ThreadPoolExecutor
import random
import sys
import unittest
from pathlib import Path

from cameo_native import Cameo, CameoError


class NativeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.host = Cameo(library)

    def test_prepared_power(self):
        source = Path(__file__).with_name("power.cameo").read_bytes()
        with self.host.compile(source) as program:
            for _ in range(25):
                self.assertEqual(program(), 9.0)
            with self.assertRaises(CameoError) as error:
                program(4)
            self.assertEqual(error.exception.status, 1)
        program.close()
        with self.assertRaises(CameoError) as error:
            program()
        self.assertEqual(error.exception.status, 6)

    def test_varying_inputs(self):
        source = Path(__file__).with_name("watts.cameo").read_bytes()
        rng = random.Random(15122026)
        with self.host.compile(source, function=True) as watts:
            for _ in range(128):
                v, ma = rng.randrange(1, 51), rng.randrange(5000)
                self.assertAlmostEqual(watts(v, ma), v * ma / 1000, delta=1e-12)
            with self.assertRaises(CameoError) as error:
                watts(12)
            self.assertEqual(error.exception.status, 1)
            self.assertEqual(watts(12, 250), 3)

    def test_recovery_and_step_limit(self):
        with self.host.compile("""
            fn apply(x: number) -> number {
                if x < 0 { error("negative") }
                if x == 0 { while true {} }
                return x * 2
            }
            return apply
        """, function=True) as apply:
            for x in (-1, 0, 0):
                with self.assertRaises(CameoError) as error:
                    apply(x)
                self.assertEqual(error.exception.status, 3)
                self.assertEqual(apply(21), 42)

    def test_reject_bad_preparation(self):
        for source, status in [(b"\xff", 1), ("return (", 2), ('error("oops")', 3),
                               ("return 1", 4), ("fn text(s: string) -> number { return 1 } return text", 4),
                               ("return (12V + 1A).value", 2)]:
            with self.subTest(source=source):
                with self.assertRaises(CameoError) as error:
                    self.host.compile(source, function=True)
                self.assertEqual(error.exception.status, status)

    def test_captured_state_is_private(self):
        source = """
            var n = 0
            fn next(x: number) -> number {
                n = n + 1
                return x + n
            }
            return next
        """
        with self.host.compile(source, function=True) as a, self.host.compile(source, function=True) as b:
            self.assertEqual([a(3), a(3), b(3)], [4, 5, 4])

    def test_independent_owners(self):
        def worker(foreign):
            with self.assertRaises(CameoError) as error:
                foreign()
            self.assertEqual(error.exception.status, 6)
            with self.assertRaises(CameoError):
                foreign.close()
            with self.host.compile("return 99") as local:
                return local()

        with self.host.compile("return 42") as program, ThreadPoolExecutor(2) as pool:
            self.assertEqual(list(pool.map(worker, [program, program])), [99, 99])
            self.assertEqual(program(), 42)

    def test_power(self):
        self.assertEqual(self.host.run('return (12V * 250mA).in_unit("W").value'), 3.0)
        self.assertEqual(self.host.run(Path(__file__).with_name("power.cameo").read_bytes()), 9.0)
        self.assertEqual(self.host.run('return (12V / 2kOhm).in_unit("mA").value'), 6.0)
        self.assertAlmostEqual(self.host.run('return (2kOhm * 5nF).in_unit("s").value'),
                               1e-5, delta=1e-17)

    def test_scaled_products(self):
        # Independent SI reference. Integer inputs keep the source formatting unambiguous.
        rng = random.Random(12152026)
        for _ in range(64):
            v, ma = rng.randrange(1, 1000), rng.randrange(0, 5000)
            with self.subTest(volts=v, milliamperes=ma):
                self.assertAlmostEqual(self.host.run(
                    f'return ({v}V * {ma}mA).in_unit("W").value'), v * ma / 1000, delta=1e-11)

    def test_typed_json(self):
        # Reflection-based schema encoding failed only after trimming the native library.
        self.assertEqual(self.host.run("""
            record Reading { volts: number }
            let rec = json.decodeAs<Reading>('{"volts":3}').value()
            return rec.volts
        """), 3.0)

    def test_typed_enum_schema(self):
        self.assertEqual(self.host.run("""
            enum Role { "admin", "user" }
            enum Flag : integer { Enabled = 1, Ready = 2 }
            record Config { role: Role, flag: Flag, volts: number }
            let cfg = json.decodeAs<Config>('{"role":"admin","flag":1,"volts":3}').value()
            return cfg.volts
        """), 3.0)

    def test_unicode(self):
        self.assertEqual(self.host.run('return utf8.new("🌍").utf16Length()'), 2.0)

    def test_errors_and_recovery(self):
        cases = [(b"return 1\xff", 1), ("return (", 2),
                 ("return (12V + 250mA).value", 2),
                 ('return (1V).in_unit("s").value', 2),
                 ('error("bad")', 3), ("while true {}", 3),
                 ("return 1V", 4), ("return 1, 2", 4), ("", 4)]
        for source, status in cases:
            with self.subTest(source=source):
                with self.assertRaises(CameoError) as raised:
                    self.host.run(source)
                self.assertEqual(raised.exception.status, status)
                self.assertTrue(str(raised.exception))
                self.assertEqual(self.host.run("return 42"), 42.0)
        with self.assertRaises(TypeError):
            self.host.run(1)

    def test_malformed_bytes(self):
        rng = random.Random(12152027)
        for _ in range(64):
            # 0xff cannot occur in a valid UTF-8 sequence, even after an embedded NUL.
            with self.assertRaises(CameoError) as raised:
                self.host.run(b"return 1\x00" + rng.randbytes(rng.randrange(32)) + b"\xff")
            self.assertEqual(raised.exception.status, 1)

    def test_diagnostic_buffer(self):
        source = 'error("🌍🌍🌍")'.encode()
        number = ct.c_double(-17.25)
        for capacity in range(1, 48):
            buffer = ct.create_string_buffer(b"x" * 64)
            status = self.host._eval(source, len(source), ct.byref(number), buffer, capacity)
            self.assertEqual(status, 3)
            self.assertEqual(number.value, -17.25)
            self.assertLess(len(buffer.value), capacity)
            buffer.value.decode("utf-8", errors="strict")
            self.assertEqual(buffer.raw[capacity:64], b"x" * (64 - capacity))


if __name__ == "__main__":
    library = sys.argv.pop(1)
    unittest.main()
