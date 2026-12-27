"""Offline integrity check for the two SOLUSDT RunCoreAsync synthetic fixtures.

Use only after the producer exits, in a private stable local directory with
trusted parents. Supply the summary hash from independent trusted evidence,
not from the bundle being checked. The hash binds bytes, not signer identity.
True never means complete exchange coverage, an atomic write history, live
readiness, or permission to admit the sample as market observations.
"""
from datetime import datetime
from hashlib import sha256
import json
import math
from pathlib import Path
import re
import stat
import zlib

SUMMARY = "capture-summary.json"
EVENTS = "events.jsonl.gz"
CAP = 1024 * 1024
RESERVE = 16 * 1024
# Exactly the one-/two-row sequence-only samples from the safety/publication
# tests. A larger output is never necessary, regardless of the claimed size.
EXPANDED = 128
FIELDS = set("""kind execution synthetic hasRecords coverageVerified
marketRecordsWritten marketData symbol instId startedUtc endedUtc elapsedSeconds
stopReason topN windowSeconds sampleIntervalSeconds bookIntervalMs maxMegabytes
counts eventsSha256 compressedBytes uncompressedBytes eventsFile""".split())
COUNTERS = set("""bookEvents bookSnapshotsWritten tradeEvents markEvents
liquidationEvents laneCSamples laneCReadySamples absorptionCandidates""".split())


def _require(ok):
    if not ok:
        raise ValueError("invalid synthetic bundle")


def _unique(pairs):
    result = {}
    for key, value in pairs:
        _require(key not in result)
        result[key] = value
    return result


def _read(path, limit):
    info = path.lstat()
    _require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1
             and not getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
             and 0 < info.st_size <= limit)
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    _require(len(data) == info.st_size)
    return data


def _utc(value):
    _require(isinstance(value, str) and re.fullmatch(
        r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}\+00:00", value))
    return datetime.fromisoformat(value), int(value[-7])


def _check(summary, raw):
    s = json.loads(summary.decode("utf-8"), object_pairs_hook=_unique)
    _require(type(s) is dict and s.keys() == FIELDS)
    _require(s["kind"] == "okx-microstructure-capture-summary-v1"
             and s["execution"] == "none" and s["synthetic"] is True
             and s["hasRecords"] is True and s["coverageVerified"] is False
             and s["marketData"] == "synthetic" and s["symbol"] == "SOLUSDT"
             and s["instId"] == "SOL-USDT-SWAP" and s["stopReason"] == "completed"
             and s["eventsFile"] == EVENTS and s["eventsSha256"] == sha256(raw).hexdigest().upper())
    elapsed = s["elapsedSeconds"]
    start, low_start = _utc(s["startedUtc"])
    end, low_end = _utc(s["endedUtc"])
    delta = end - start
    ticks = ((delta.days * 86400 + delta.seconds) * 10_000_000
             + delta.microseconds * 10 + low_end - low_start)
    _require(type(elapsed) in (int, float) and math.isfinite(elapsed)
             and 0 <= ticks <= 300_000_000 and 0 <= elapsed <= 30
             and elapsed == round(elapsed, 2)
             and abs(ticks - round(elapsed * 100) * 100_000) <= 50_000)
    counts = s["counts"]
    _require(type(counts) is dict and counts.keys() == COUNTERS
             and all(type(n) is int and n == 0 for n in counts.values()))
    for field, expected in (("topN", 10), ("windowSeconds", 60),
                            ("sampleIntervalSeconds", 5), ("bookIntervalMs", 500),
                            ("maxMegabytes", 1), ("compressedBytes", len(raw))):
        _require(type(s[field]) is int and s[field] == expected)
    n, size = s["marketRecordsWritten"], s["uncompressedBytes"]
    _require(type(n) is int and n in (1, 2) and type(size) is int and 0 < size <= EXPANDED)
    decoder = zlib.decompressobj(16 + zlib.MAX_WBITS)
    data = decoder.decompress(raw, EXPANDED + 1)
    _require(decoder.eof and not decoder.unused_data and not decoder.unconsumed_tail
             and len(data) == size)
    # Exact compact JSON, no BOM, additional keys, ambiguous values or blank lines.
    rows = (b'{"sequence":17}', b'{"sequence":18}')[:n]
    _require(any(data == sep.join(rows) + sep for sep in (b"\r\n", b"\n")))


def verify_bundle(folder, expected_summary_sha256):
    """Return integrity only, never a market-data admission decision."""
    try:
        _require(isinstance(expected_summary_sha256, str)
                 and re.fullmatch(r"[a-fA-F0-9]{64}", expected_summary_sha256))
        folder = Path(folder)
        info = folder.lstat()
        _require(stat.S_ISDIR(info.st_mode) and not
                 getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)
        required = {SUMMARY, EVENTS}
        for entry in folder.iterdir():
            required.remove(entry.name)
        _require(not required)
        summary = _read(folder / SUMMARY, RESERVE)
        _require(sha256(summary).hexdigest() == expected_summary_sha256.lower())
        _check(summary, _read(folder / EVENTS, CAP - RESERVE))
        return True
    except (OSError, ValueError, TypeError, OverflowError, KeyError, RecursionError, zlib.error):
        return False

