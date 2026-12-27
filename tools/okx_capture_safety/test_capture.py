from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
import capture as c


class Safety(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.path = Path(temp.name) / "synthetic"
        self.cap = 2 * c.FRAME.size + c.SEAL.size

    def run_case(self, seq=(1, 2), **kw):
        kw.setdefault("free", lambda _: 10**10)
        c.capture(self.path, ((i, i * 3) for i in seq), budget=self.cap, **kw)

    def valid(self):
        return c.validate(self.path, budget=self.cap)

    def test_exact(self):
        self.run_case()
        self.assertTrue(self.valid())
        self.assertEqual(sum(p.stat().st_size for p in self.path.iterdir()), self.cap)

    def test_quota(self):
        with self.assertRaises(BufferError):
            self.run_case([1, 2, 3])
        self.assertFalse(self.valid())
        self.assertEqual((self.path / "events.bin").stat().st_size, 2 * c.FRAME.size)

    def test_no_overwrite(self):
        self.run_case()
        before = {p.name: p.read_bytes() for p in self.path.iterdir()}
        with self.assertRaises(FileExistsError):
            self.run_case([1])
        self.assertEqual(before, {p.name: p.read_bytes() for p in self.path.iterdir()})

    def test_low_space(self):
        with self.assertRaises(OSError):
            self.run_case(free=lambda _: 0)
        self.assertFalse(self.path.exists())

    def test_reserve_before_second_write(self):
        values = iter([10**10] * 3 + [100 + c.FRAME.size + c.SEAL.size - 1])
        with self.assertRaises(OSError):
            self.run_case(reserve=100, free=lambda _: next(values))
        self.assertEqual((self.path / "events.bin").stat().st_size, c.FRAME.size)
        self.assertFalse(self.valid())

    def test_gap(self):
        with self.assertRaises(ValueError):
            self.run_case([1, 3])
        self.assertFalse(self.valid())

    def test_duplicate(self):
        with self.assertRaises(ValueError):
            self.run_case([1, 1])
        self.assertFalse(self.valid())

    def test_interrupted(self):
        def broken():
            yield 1
            raise InterruptedError()
        with self.assertRaises(InterruptedError):
            self.run_case(broken())
        self.assertFalse(self.valid())

    def test_corrupt(self):
        self.run_case()
        with (self.path / "events.bin").open("r+b") as f:
            f.seek(15)
            f.write(bytes([7]))
        self.assertFalse(self.valid())

    def test_short_seal(self):
        self.run_case()
        with (self.path / "complete.bin").open("r+b") as f:
            f.truncate(c.SEAL.size - 1)
        self.assertFalse(self.valid())

    def test_empty(self):
        with self.assertRaises(ValueError):
            self.run_case([])
        self.assertFalse(self.valid())

    def test_failed_seal_sync(self):
        from unittest.mock import patch
        with patch.object(c.os, "fsync", side_effect=[None, OSError("synthetic")]):
            with self.assertRaises(OSError):
                self.run_case()
        self.assertTrue((self.path / "pending.bin").is_file())
        self.assertFalse((self.path / "complete.bin").exists())
        self.assertFalse(self.valid())

    def test_timeout(self):
        ticks = iter([0, 0, 0, 0, 30])
        with self.assertRaises(TimeoutError):
            self.run_case(clock=lambda: next(ticks))
        self.assertFalse(self.valid())


if __name__ == "__main__":
    unittest.main()
