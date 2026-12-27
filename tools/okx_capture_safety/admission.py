"""Offline DATA-001 proposal, not an app setting, socket guard or coverage proof.
One synthetic BTC swap session. Times are elapsed monotonic milliseconds.
IP evidence means an independently bounded maximum of competing connection
attempts for *every* sliding second containing our attempt, not a PID count.
Growth bound includes concurrent writes, FS overhead and shutdown latency.
"""
from dataclasses import dataclass

MIB = 1 << 20
RESERVE, CAP, BUFFER = 5120*MIB, MIB, 128*MIB
END = 30_000
SYMBOL = "BTC-USDT-SWAP"
ACKS = frozenset((c, SYMBOL) for c in ("books", "trades", "mark-price")) | {
    ("liquidation-orders", "SWAP")}


@dataclass(frozen=True)
class Event:
    ms: int
    kind: str
    free: int
    channel: str = ""
    scope: str = ""
    size: int = 0  # incremental logical bytes including footer + summary
    lost: int | None = None  # measured losses in the simulated trace at close


def natural(x):
    return type(x) is int and x >= 0


def simulate(events, *, competing, growth):
    """Replay a bounded trace. Only exact 'smoke-only' passes the model."""
    if not natural(competing) or competing > 2:
        return "ip-budget"
    if not natural(growth):
        return "growth-unknown"
    floor = RESERVE + max(BUFFER, growth)
    state, last, written = "start", 0, 0
    pending = set(ACKS)
    seen = False
    for e in events:
        if state == "closed":
            return "after-close"
        if not natural(e.ms) or not last <= e.ms <= END:
            return "clock"
        last = e.ms
        if not natural(e.free) or e.free < floor + CAP - written:
            return "disk"
        if not natural(e.size) or written + e.size > CAP:
            return "quota"
        if e.kind != "close" and e.ms == END:
            return "deadline"
        if e.kind == "connect" and state == "start" and e.ms == 0:
            state = "connected"
        elif e.kind == "subscribe" and state == "connected":
            state = "subscribed"
        elif e.kind == "ack" and state == "subscribed":
            key = (e.channel, e.scope)
            if key not in pending:
                return "bad-ack"
            pending.remove(key)
        elif e.kind == "record" and state == "subscribed":
            key = (e.channel, "SWAP" if e.channel == "liquidation-orders" else e.scope)
            if key not in ACKS or key in pending or e.scope != SYMBOL or not e.size:
                return "bad-record"
            seen = True
        elif e.kind == "close" and state == "subscribed":
            if e.ms != END or pending or not seen or not e.size:
                return "incomplete"
            if not natural(e.lost) or e.lost:
                return "loss"
            state = "closed"
        else:
            return "unexpected-event"  # reconnect, server error, gap, unknown
        written += e.size
    return "smoke-only" if state == "closed" else "incomplete"
