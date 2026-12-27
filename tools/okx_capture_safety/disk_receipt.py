"""Read-only DATA-001 local C: evidence; no socket, config or capture invocation.

Run python -B tools/okx_capture_safety/disk_receipt.py. Exit 2 = NO-GO.
A single disk observation cannot bound concurrent growth or prove egress.
The command never accepts simulated inputs; they are for unit tests only.
"""
from datetime import datetime, timezone
import json
import os
import shutil

import admission as a


def local_free():
    if os.name != "nt":
        raise OSError("Windows only")
    from ctypes import WinDLL, c_uint, c_wchar_p
    drive_type = WinDLL("kernel32", use_last_error=True).GetDriveTypeW
    drive_type.argtypes = (c_wchar_p,)
    drive_type.restype = c_uint
    drive = "C:\\"
    if drive_type(drive) != 3:  # DRIVE_FIXED only; no UNC or remote volume
        raise OSError("fixed C: required")
    return shutil.disk_usage(drive).free


def model(free, *, growth=None, competing=None, approved=False):
    # A prefix only. Reuse admission.py for exact IP/growth and byte limits.
    bound = growth if a.natural(growth) else None
    free = free if a.natural(free) else None
    ip = competing if a.natural(competing) and approved is True else None
    need = a.RESERVE + a.CAP + max(a.BUFFER, bound or 0)
    reasons = []
    if ip is None or ip > 2:
        reasons.append("ip-budget")
    if bound is None:
        reasons.append("growth-unknown")
    if free is None:
        reasons.append("disk-unavailable")
    elif free < need:
        reasons.append("disk")
    first = a.simulate([a.Event(0, "connect", free)], competing=ip, growth=bound)
    # Incomplete is expected even on a successful prefix; no trace is played.
    return {
        "reserveBytes": a.RESERVE, "captureCapBytes": a.CAP,
        "minBufferBytes": a.BUFFER, "growthBoundBytes": bound,
        "freeBytes": free, "minimumBytes": need,
        "deficitBytes": None if free is None else max(0, need - free),
        "competingAttemptsPerSlidingSecond": ip, "firstModelResult": first,
        "blockers": reasons + ["unverified-runtime-guards-and-coverage"],
        "plannedLimits": {"connect": 1, "subscribe": 1, "reconnect": 0,
                          "rest": 0, "durationMs": a.END},
        "status": "NO-GO", "networkAttempts": 0, "coverageVerified": False,
    }


def receipt():
    try:
        free = local_free()
    except OSError:
        free = None
    return dict(model(free), volume="C:", kind="data001-local-disk-v1",
                observedUtc=datetime.now(timezone.utc).isoformat())


if __name__ == "__main__":
    print(json.dumps(receipt(), sort_keys=True))
    raise SystemExit(2)
