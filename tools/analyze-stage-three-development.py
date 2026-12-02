"""Offline development-only audit. No network, credentials, new price data or first-view writes."""
import argparse
import collections
import datetime as dt
import hashlib
import json
import math
from pathlib import Path
import random

ROOT = Path(__file__).resolve().parents[1]
SEED = 20261202
SYMBOLS = ("BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT")
PRIMARY = (("baseline-FailedBreakoutReclaim-v1", "30m"),
           ("baseline-DonchianFlowBreakout-v1", "30m"),
           ("baseline-DonchianFlowBreakout-v1", "1h"))
SECONDARY = (("baseline-BoundaryRejection-v1", "30m"), ("baseline-BoundaryRejection-v1", "1h"),
             ("baseline-FlowStochasticRecovery-v1", "30m"), ("baseline-FlowAtrRecovery-v1", "15m"),
             ("baseline-FlowAtrRecovery-v1", "30m"))


def load(path):
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def stamp(value):
    return dt.datetime.fromisoformat(value["value"] if isinstance(value, dict) else value)


def quantile(sorted_values, p):
    index = (len(sorted_values) - 1) * p
    low = math.floor(index)
    return sorted_values[low] + (sorted_values[math.ceil(index)] - sorted_values[low]) * (index - low)


def block_start(at, weeks):
    epoch = dt.datetime(1970, 1, 5, tzinfo=dt.timezone.utc)
    return epoch + dt.timedelta(days=((at - epoch).days // (7 * weeks)) * 7 * weeks)


def interval_components(intervals):
    merged = []
    for start, end in sorted(intervals):
        if merged and start < merged[-1][1]:
            merged[-1][1] = max(end, merged[-1][1]); merged[-1][2] += 1
        else:
            merged.append([start, end, 1])
    return merged


def pilot(samples):
    results = []
    for trial, timeframe in PRIMARY + SECONDARY:
        selected = [row for row in samples if row["trial"] == trial and row["timeframe"] == timeframe]
        unique = {row["opportunityId"]: row for row in selected}
        if len(unique) != len(selected):
            raise ValueError("Duplicate nonduplicated opportunity identity")
        intervals = []
        closed = []
        states = collections.Counter()
        for row in selected:
            start = stamp(row["detectedAt"])
            label_end = max([stamp(h["exitedAt"]) for h in row["outcomes"] if h["exitedAt"]] + [stamp(row["confirmedAt"])])
            intervals.append((block_start(start, 1), max(label_end, block_start(start, 1) + dt.timedelta(days=7))))
            outcome = next((h for h in row["outcomes"] if h["exit"] == "ohlc-reference-FixedTarget-v1"), None)
            states[outcome["state"] if outcome else "missing"] += 1
            if outcome and outcome["state"] == "closed" and outcome["modeledNet"][0] is not None:
                closed.append((row, outcome, label_end))
        components = interval_components(intervals)
        for weeks in (1, 2):
            blocks = collections.defaultdict(list)
            purged = 0
            for row, outcome, label_end in closed:
                cut = stamp(row["confirmedAt"]); start = block_start(cut, weeks)
                # Fixed prospective label guard, not an outcome-dependent choice of block length.
                horizon = dt.timedelta(hours=96 + {"15m": 6.25, "30m": 12.5, "1h": 25}[timeframe])
                if max(label_end, cut + horizon) > start + dt.timedelta(days=7 * weeks):
                    purged += 1; continue
                blocks[start].append(outcome["modeledNet"][0])
            aggregates = [(sum(values), len(values)) for _, values in sorted(blocks.items())]
            lower = upper = half = projected = None
            if len(aggregates) >= 2:
                rng = random.Random(SEED)
                draws = []
                for _ in range(10000):
                    numerator = denominator = 0
                    for _ in aggregates:
                        total, count = aggregates[rng.randrange(len(aggregates))]
                        numerator += total; denominator += count
                    draws.append(numerator / denominator)
                draws.sort(); lower = quantile(draws, .025); upper = quantile(draws, .975); half = (upper - lower) / 2
                projected = max(30, math.ceil(len(aggregates) * (half / .1) ** 2))
            results.append(dict(trial=trial, timeframe=timeframe, opportunities=len(selected), states=dict(states),
                                temporalWeeks=weeks, blocks=len(blocks), purgedClosed=purged,
                                retainedClosed=sum(count for _, count in aggregates), percentile95=[lower, upper],
                                halfWidthPercentagePoints=half, roughRequiredBlocks=projected,
                                components=len(components), largestComponentCount=max((c[2] for c in components), default=0),
                                largestComponentFraction=max((c[2] for c in components), default=0) / max(1, len(selected)),
                                verdict="INCONCLUSIVE", independenceGuaranteed=False, simultaneousCi=False))
    return results


def solve(matrix, right):
    n = len(right)
    a = [row[:] + [right[i]] for i, row in enumerate(matrix)]
    for k in range(n):
        pivot = max(range(k, n), key=lambda i: abs(a[i][k]))
        a[k], a[pivot] = a[pivot], a[k]
        divisor = a[k][k]
        if abs(divisor) < 1e-14:
            raise ValueError("Singular regularized kernel")
        a[k] = [v / divisor for v in a[k]]
        for i in range(n):
            if i == k:
                continue
            factor = a[i][k]
            a[i] = [v - factor * p for v, p in zip(a[i], a[k])]
    return [row[-1] for row in a]


def math_probe():
    n, forecast, sigma = 16, 3, .43
    def kernel(i, j):
        return math.exp(-(i - j) ** 2 / (2 * n * n)) * (1 + .5 * math.exp(-abs(i - j) / (n * .5)))
    matrix = [[kernel(i, j) + (sigma * sigma if i == j else 0) for j in range(n)] for i in range(n)]
    coefficients = solve(matrix, [kernel(i, n + forecast - 1) for i in range(n)])
    gain = (math.sqrt(.35 ** 2 + 4 * .35 * 24) - .35) / (2 * 24)
    return dict(kalmanGain=gain, kalmanEquivalentSpan=2 / gain - 1,
                cascadeLowFrequencyLagBars=(1 - gain) / gain + 6.5,
                matchedEmaSpan=2 * ((1 - gain) / gain + 6.5) + 1,
                mlmaKernelOldest=coefficients[0], mlmaKernelNewest=coefficients[-1],
                mlmaWeightedOldest=coefficients[0] * (1 + .5 * 15 / 16), mlmaWeightedNewest=coefficients[-1],
                numericalTolerance=1e-6, fullImpulseResponse=False, matrixDependency="none;regularized-positive-definite-linear-solve")


def history_audit():
    availability = load(ROOT / "artifacts/signal-stage-three/dataset-availability.json")
    receipts = availability["monthlyReceipts"]
    rows = []
    for receipt in receipts:
        if receipt["symbol"] not in SYMBOLS:
            continue
        name = receipt["file"]; month = name.split("-")[-2] + "-" + name.split("-")[-1][:2]
        rows.append(dict(symbol=receipt["symbol"], source=name, month=month,
                         status="DEVELOPMENT_CONTAMINATED_WHOLE_CACHED_MONTH", sha256=receipt["sha256"],
                         availability="MODELED_NOT_OBSERVED_PIT", metadata="PIT_TICK_UNIVERSE_UNKNOWN"))
    partitions = [("development", "2024-01-01", "2025-01-01"), ("validation", "2025-01-01", "2025-07-01"),
                  ("walk-forward", "2025-07-01", "2026-01-01"), ("confirmation", "2026-01-01", "2026-11-01")]
    matrix = []
    for label, start, end in partitions:
        for symbol in SYMBOLS:
            seen = sorted({row["month"] for row in rows if row["symbol"] == symbol and start[:7] <= row["month"] < end[:7]})
            for timeframe in ("15m", "30m", "1h"):
                matrix.append(dict(partition=label, symbol=symbol, timeframe=timeframe, start=start, end=end,
                                   knownContaminatedMonths=seen, continuousCoverage=False,
                                   untouched="NOT_CERTIFIED_NO_GLOBAL_ACCESS_LEDGER", pricesOpened=False,
                                   warmup="7-day-original-seed-plus-recursive-state;new-warmup-must-be-frozen",
                                   labelGuard="96h-max-hold-plus-availability-and-pivot-right-window"))
    return dict(receipts=rows, partitions=matrix, firstViewsReset=False, newDataFetched=False,
                absenceOfReceiptIsNotProofOfNoAccess=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--study", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    samples_path = args.study / "precision-samples.json"
    samples = load(samples_path)
    destination = args.output; destination.mkdir(parents=True, exist_ok=False)
    def write(name, value):
        (destination / name).write_text(json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False), encoding="utf8")
    write("primary-trial-registry.json", dict(version="candidate-primary-v1-NOT-APPROVED", primary=PRIMARY, secondary=SECONDARY,
          primaryExit="ohlc-reference-FixedTarget-v1", allDonchianExitsExploratory=True, seed=SEED, resamples=10000,
          confidence=.95, targetHalfWidthPercentagePoints=.1, fwer="Holm-.05;pilot-intervals-marginal-only",
          samplesSha256=hashlib.sha256(samples_path.read_bytes()).hexdigest(), noTradingPermission=True))
    write("history-contamination.json", history_audit())
    write("precision-pilot.json", pilot(samples))
    probe = math_probe()
    if abs(probe["mlmaKernelNewest"] - .480683) > 1e-6 or abs(probe["mlmaKernelOldest"] + .022702) > 1e-6:
        raise ValueError("Independent original-kernel coefficients disagree with stated tolerance")
    write("mathematical-probe.json", probe)
    raw = (ROOT / "Bober.txt").read_bytes()
    lf = raw.replace(b"\r\n", b"\n")
    write("bober-source-provenance.json", dict(bytes=len(raw), lines=len(raw.splitlines()), sha256=hashlib.sha256(raw).hexdigest(),
          lfBytes=len(lf), lfSha256=hashlib.sha256(lf).hexdigest(), originalUnchanged=True,
          license="MPL-2.0", attribution=["Cryptobeat / buble_lab", "QuantumResearch (KEMAD)"],
          source="https://ru.tradingview.com/script/D2W19Otx-Bober-XM-v2-0/", onlineRevisionParity="UNVERIFIED"))
    print("development audit: history, registry, precision and independent mathematics saved; confirmation NOT opened")


if __name__ == "__main__":
    main()
