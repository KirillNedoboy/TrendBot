"""Offline only. Single synthetic stream, starting at sequence 1."""
from hashlib import sha256
from pathlib import Path
from tempfile import TemporaryDirectory
import os
import shutil
import struct
import time

FRAME = struct.Struct(">QQ")  # synthetic sequence, synthetic integer observation
SEAL = struct.Struct(">8sQQ32s")
MAGIC = b"SYNTH001"
LIMIT = 16 * 1024 * 1024


def free_bytes(path):
    return shutil.disk_usage(path).free


def write_exact(stream, data):
    if stream.write(data) != len(data):
        raise OSError("short write")


def capture(folder, samples, *, budget=LIMIT, reserve=5 * 1024**3,
            seconds=30, free=free_bytes, clock=time.monotonic):
    """Trusted parent directory, finite nonblocking synthetic producer only."""
    if (type(budget) is not int or not SEAL.size + FRAME.size <= budget <= LIMIT
            or type(reserve) is not int or reserve < 0 or not 0 < seconds <= 30):
        raise ValueError("invalid limits")
    deadline = clock() + seconds
    folder = Path(folder)

    def guard(path, pending):
        if free(path) < reserve + pending:
            raise OSError("disk reserve")
        if clock() >= deadline:
            raise TimeoutError("deadline")

    guard(folder.parent, FRAME.size + SEAL.size)
    folder.mkdir(exist_ok=False)
    digest = sha256()
    count = 0
    guard(folder, FRAME.size + SEAL.size)
    with (folder / "events.bin").open("xb", buffering=0) as stream:
        for seq, value in samples:
            if type(seq) is not int or seq != count + 1:
                raise ValueError("gap, duplicate or out-of-order")
            if seq * FRAME.size + SEAL.size > budget:
                raise BufferError("session quota")
            frame = FRAME.pack(seq, value)
            guard(folder, FRAME.size + SEAL.size)
            write_exact(stream, frame)
            digest.update(frame)
            count += 1
        if not count:
            raise ValueError("empty input")
        os.fsync(stream.fileno())
    marker = SEAL.pack(MAGIC, count, budget, digest.digest())
    guard(folder, SEAL.size)
    pending = folder / 'pending.bin'
    with pending.open('xb', buffering=0) as stream:
        guard(folder, SEAL.size)
        write_exact(stream, marker)
        os.fsync(stream.fileno())
    guard(folder, 0)
    pending.rename(folder / 'complete.bin')
    return count


def validate(folder, *, budget=LIMIT):
    """Read only after producer exits. No implicit repair/reuse."""
    folder = Path(folder)
    try:
        if type(budget) is not int or not 0 < budget <= LIMIT:
            return False
        if {p.name for p in folder.iterdir()} != {"events.bin", "complete.bin"}:
            return False
        seal, data = folder / "complete.bin", folder / "events.bin"
        if any(p.is_symlink() or not p.is_file() for p in (seal, data)):
            return False
        with seal.open("rb") as stream:
            magic, count, cap, expected = SEAL.unpack(stream.read(SEAL.size + 1))
        if magic != MAGIC or not count or cap != budget or count * FRAME.size + SEAL.size > cap:
            return False
        digest = sha256()
        with data.open("rb") as stream:
            for seq in range(1, count + 1):
                frame = stream.read(FRAME.size)
                if FRAME.unpack(frame)[0] != seq:
                    return False
                digest.update(frame)
            return not stream.read(1) and digest.digest() == expected
    except (OSError, struct.error):
        return False


if __name__ == "__main__":
    with TemporaryDirectory() as root:
        path = Path(root) / "synthetic"
        cap = 3 * FRAME.size + SEAL.size
        # Demo uses simulated free space, tiny synthetic samples, no market API.
        n = capture(path, [(1, 110), (2, 112), (3, 109)], budget=cap, free=lambda _: 10**10)
        if not validate(path, budget=cap):
            raise SystemExit("invalid")
        print(f"SYNTHETIC ONLY: {n} frames, {cap} logical bytes, seal valid")
