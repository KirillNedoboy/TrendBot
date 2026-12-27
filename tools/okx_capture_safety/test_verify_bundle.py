"""Adversarial checks for the independent C# synthetic fixture reader."""
from hashlib import sha256
from pathlib import Path
from tempfile import TemporaryDirectory
import gzip
import json
import os
import unittest
import verify_bundle as v


class Bundle(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.path = self.root / "sealed"
        self.path.mkdir()
        self.summary = self.path / v.SUMMARY
        self.events = self.path / v.EVENTS
        self.data = b'{"sequence":17}\r\n{"sequence":18}\r\n'
        self.s = dict(kind="okx-microstructure-capture-summary-v1", execution="none",
                      synthetic=True, hasRecords=True, coverageVerified=False,
                      marketRecordsWritten=2, marketData="synthetic", symbol="SOLUSDT",
                      instId="SOL-USDT-SWAP", startedUtc="2026-12-17T00:00:00.0000000+00:00",
                      endedUtc="2026-12-17T00:00:00.0140000+00:00", elapsedSeconds=0.01,
                      stopReason="completed", topN=10, windowSeconds=60, sampleIntervalSeconds=5,
                      bookIntervalMs=500, maxMegabytes=1, eventsFile="events.jsonl.gz",
                      counts=dict(bookEvents=0, bookSnapshotsWritten=0, tradeEvents=0, markEvents=0,
                                  liquidationEvents=0, laneCSamples=0, laneCReadySamples=0,
                                  absorptionCandidates=0))
        self.emit(self.data)

    def seal(self, content=None):
        if content is None:
            content = json.dumps(self.s, indent=2).replace("+", r"\u002B").encode()
        self.summary.write_bytes(content)
        self.pin = sha256(content).hexdigest().upper()

    def emit(self, data, compressed=None):
        raw = gzip.compress(data, mtime=0) if compressed is None else compressed
        self.events.write_bytes(raw)
        self.s.update(compressedBytes=len(raw), eventsSha256=sha256(raw).hexdigest().upper(),
                      uncompressedBytes=len(data))
        self.seal()

    def valid(self):
        return v.verify_bundle(self.path, self.pin)

    def test_both_fixture_lengths_and_newlines_no_writes(self):
        for n in (1, 2):
            self.s["marketRecordsWritten"] = n
            for newline in (b"\r\n", b"\n"):
                self.emit(newline.join(self.data.splitlines()[:n]) + newline)
                before = {p.name: p.read_bytes() for p in self.path.iterdir()}
                self.assertTrue(self.valid())
                self.assertEqual(before, {p.name: p.read_bytes() for p in self.path.iterdir()})

    def test_missing_pending_extra(self):
        for extra in ("capture-summary.json.pending", "other"):
            (self.path / extra).touch()
            self.assertFalse(self.valid())
            (self.path / extra).unlink()
        self.summary.rename(self.path / "capture-summary.json.pending")
        self.assertFalse(self.valid())
        (self.path / "capture-summary.json.pending").unlink()
        self.assertFalse(self.valid())
        self.seal()
        self.events.unlink()
        self.assertFalse(self.valid())

    def test_hardlink(self):
        os.link(self.events, self.root / "alias")
        self.assertFalse(self.valid())

    def test_pinned_digest_blocks_joint_rewrite(self):
        old = self.pin
        self.emit(self.data.replace(b"\r\n", b"\n"))
        self.assertTrue(self.valid())
        for pin in (old, "", None, "0" * 64):
            self.assertFalse(v.verify_bundle(self.path, pin))

    def test_manifest_invariants_even_when_repinned(self):
        for name, value in dict(synthetic=False, coverageVerified=True, execution="trade",
                                marketData="okx-usdt-swap", hasRecords=1, stopReason="cancelled",
                                marketRecordsWritten=1, eventsFile="../events.jsonl.gz",
                                counts={}, symbol="BTCUSDT", elapsedSeconds=float("inf"),
                                maxMegabytes=True, compressedBytes=3, uncompressedBytes=33,
                                eventsSha256="0"*64, endedUtc="2025-12-17T00:00:00.0000000+00:00").items():
            with self.subTest(name=name):
                self.seal(json.dumps({**self.s, name: value}).encode())
                self.assertFalse(self.valid())
        self.s["counts"]["tradeEvents"] = False
        self.seal()
        self.assertFalse(self.valid())

    def test_dotnet_ticks_and_elapsed_precision(self):
        self.s.update(startedUtc="2026-12-17T00:00:00.0000002+00:00",
                      endedUtc="2026-12-17T00:00:00.0000001+00:00", elapsedSeconds=0)
        self.seal()
        self.assertFalse(self.valid())
        self.s.update(endedUtc="2026-12-17T00:00:00.0000003+00:00", elapsedSeconds=0.004)
        self.seal()
        self.assertFalse(self.valid())
        self.s["elapsedSeconds"] = 0
        self.seal()
        self.assertTrue(self.valid())

    def test_duplicate_keys_malformed_and_oversize(self):
        text = self.summary.read_bytes()
        for raw in (text[:-1], b'{"execution":"none",' + text[1:],
                    text.replace(b'"bookEvents": 0', b'"bookEvents":0,"bookEvents":0'),
                    text + b" "*16384, b"\xff"):
            self.seal(raw)
            self.assertFalse(self.valid())

    def test_bad_records_even_when_resealed(self):
        for data in (self.data.rstrip(), self.data + b"\n", self.data.replace(b"18", b"17"),
                     self.data.replace(b"17", b"19"), self.data.replace(b"17", b"17,\"sequence\":17")):
            self.emit(data)
            self.assertFalse(self.valid())

    def test_truncation_crc_extra_members_even_when_resealed(self):
        raw = self.events.read_bytes()
        for mutated in (raw[:-1], raw[:-8]+b"\0"*8, raw+b"\0", raw+gzip.compress(b"")):
            self.emit(self.data, mutated)
            self.assertFalse(self.valid())

    def test_bounded_expansion_and_oversize_input(self):
        self.emit(self.data, gzip.compress(self.data + b" "*65536))
        self.assertFalse(self.valid())
        self.emit(self.data, b"\0"*(v.CAP - v.RESERVE + 1))
        self.assertFalse(self.valid())


if __name__ == "__main__":
    unittest.main()

