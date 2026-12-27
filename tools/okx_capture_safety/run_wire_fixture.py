"""Offline-only .NET mini-compile + independently pinned two-trade, uncompressed fixture."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
APP = HERE.parents[1] / "src" / "TradingBot.App"
SDK = Path.home() / ".dotnet"
DOTNET = SDK / "dotnet.exe"
FLOOR = 5503975424


def encode(obj):
    return json.dumps(obj, separators=(",", ":")).encode("ascii")


def sha(b):
    return hashlib.sha256(b).hexdigest().upper()


RAW = encode(dict(arg=dict(channel="trades", instId="BTC-USDT-SWAP"), data=[
    dict(tradeId="17", ts="1700000000000", px="100", sz="2", side="buy"),
    dict(tradeId="18", ts="1700000000001", px="101", sz="3", side="sell")]))
SUMMARY = encode(dict(
    format="synthetic-wire-v1", coverageVerified=False, session="test1",
    connects=1, subscribes=1, channels=["books", "mark-price", "liquidation-orders", "trades"],
    early=0, messages=1, rows=2, intake=1, lane="trades", instrument="BTC-USDT-SWAP",
    receiptMs=1700000000100, monotonicMs=100, availableMs=1700000000101,
    wireSha256=sha(RAW), decoded=[
        dict(id="17", exchangeMs=1700000000000, price=100, contracts=2),
        dict(id="18", exchangeMs=1700000000001, price=101, contracts=3)]))
PIN = sha(SUMMARY)


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def verify(folder):
    require({p.name for p in folder.iterdir()} == {"message.raw", "receipt.json"}, "unexpected paths")
    for name, expected in (("receipt.json", SUMMARY), ("message.raw", RAW)):
        path = folder / name
        info = path.lstat()
        require(path.is_file() and not (getattr(info, "st_file_attributes", 0) & 1024)
                and info.st_nlink == 1 and info.st_size == len(expected), "unsafe file")
        with path.open("rb") as handle:
            data = handle.read(4097)
        require(data == expected and json.loads(data) == json.loads(expected), "fixture mismatch")


def space(folder):
    require(shutil.disk_usage(folder).free >= FLOOR + 2**20, "disk gate")


def run():
    base = Path(tempfile.gettempdir())
    space(base)
    folder = Path(tempfile.mkdtemp(prefix="TrendBot-wire-v1-", dir=base))
    print(folder, flush=True)
    compiler = SDK / "sdk/10.0.401/Roslyn/bincore/csc.dll"
    refs = SDK / "packs/Microsoft.NETCore.App.Ref/10.0.12/ref/net10.0"
    dll = folder / "fixture.dll"
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1")
    space(folder)
    subprocess.run([DOTNET, compiler, "-nologo", "-noconfig", "-nostdlib", "-nullable:enable",
                    "-warnaserror", "-out:fixture.dll", *["-r:" + str(p) for p in refs.glob("*.dll")],
                    HERE / "WireFixture.cs", APP / "SignalOkxOfflineAdmission.cs",
                    APP / "SignalOkxSyntheticFrames.cs"], cwd=folder, check=True, env=env, timeout=30)
    space(folder)
    (folder / "fixture.runtimeconfig.json").write_bytes(encode(dict(runtimeOptions=dict(
        tfm="net10.0", framework=dict(name="Microsoft.NETCore.App", version="10.0.12")))))
    cases = dict(ok="PublishedSynthetic", disk="DiskBudgetInsufficient", egress="IpBudgetUnverified",
                 duplicate="InvalidTrace", missing="InvalidTrace", late="MissingAck",
                 otherSession="InvalidTrace", early="InvalidTrace", gap="DataLoss",
                 unknownLoss="DataLoss", mutate="Mismatch", cap="Cap", cancel="Cancelled",
                 diskAtSeal="Disk")
    for case, expected in cases.items():
        space(folder)
        target = folder / case
        target.mkdir()
        actual = subprocess.check_output([DOTNET, dll, case, PIN], cwd=target,
                                         env=env, timeout=10, text=True).strip()
        attempts = "0:0" if case in ("disk", "egress") else "1:1"
        require(actual == f"{expected}:{attempts}:{int(case == 'early')}", (case, actual))
        if case == "ok":
            verify(target)
        else:
            require(not (target / "receipt.json").exists(), "published failed fixture")
        print(case, actual)
    print("PASS", len(cases), PIN)


if __name__ == "__main__":
    run()
