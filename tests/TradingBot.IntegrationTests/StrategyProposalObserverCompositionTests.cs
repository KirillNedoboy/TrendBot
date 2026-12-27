using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.App;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalObserverCompositionTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 1, 0, TimeSpan.Zero);
    private static readonly string[] Controls = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("proposal-observer-composition-");

    [Fact]
    public async Task LocalCheckpointAloneDoesNotEnrollNewInstrumentAndLeavesControlsUnchanged()
    {
        SeedLedger();
        var status = await Observe(null);
        Assert.Equal(Controls, Symbols(status));
        Assert.All(status.GetProperty("symbols").EnumerateArray(), row =>
            Assert.Equal(1, row.GetProperty("verified1H").GetInt32()));
        var doge = ReadEntry(status, "DOGE-USDT-SWAP");
        Assert.Equal(1, doge.GetProperty("local1HIntakeSequence").GetInt64());
        Assert.False(doge.GetProperty("enrolled").GetBoolean());
        Assert.Contains("verified-qualification-provider-unavailable", doge.GetProperty("blockers").EnumerateArray().Select(b => b.GetString()));
    }

    [Fact]
    public async Task QualifiedExtraIsActuallyScannedButCannotEmitOnObserverStartup()
    {
        SeedLedger();
        var status = await Observe(new Evidence(Now, "DOGE-USDT-SWAP", "ADA-USDT-SWAP", "FOREIGN-USDT-SWAP"));
        Assert.Equal(Controls.Concat(["DOGEUSDT"]), Symbols(status));
        Assert.All(status.GetProperty("symbols").EnumerateArray(), row =>
        {
            Assert.Equal(1, row.GetProperty("verified1H").GetInt32());
            Assert.Empty(row.GetProperty("candidates").EnumerateArray());
        });
        Assert.True(ReadEntry(status, "DOGE-USDT-SWAP").GetProperty("enrolled").GetBoolean());
        Assert.False(ReadEntry(status, "ADA-USDT-SWAP").GetProperty("enrolled").GetBoolean());
        Assert.DoesNotContain(status.GetProperty("currentUniverse").EnumerateArray(),
            row => StringComparer.Ordinal.Equals("FOREIGN-USDT-SWAP", row.GetProperty("instrumentId").GetString()));
        Assert.Equal("local-candidates-no-orders", status.GetProperty("mode").GetString());
        Assert.Equal(0, status.GetProperty("persistedCandidates").GetInt32());
    }

    [Fact]
    public async Task PublicCliOnceUsesRealRoutingWithoutEnrollmentOrArtifacts()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SeedLedger(new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero));
        string runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        string host = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new(host)
            {
                WorkingDirectory = _root.FullName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { typeof(StrategyProposalSignalScanner).Assembly.Location, "strategy-proposal-observer", "once" }
            },
        };
        var cancellation = TestContext.Current.CancellationToken;
        Assert.True(process.Start());
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(cancellation);
            Task<string> error = process.StandardError.ReadToEndAsync(cancellation);
            await process.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(15), cancellation);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await error);
            var status = JsonSerializer.Deserialize<JsonElement>(await output);
            Assert.Equal(Controls, Symbols(status));
            Assert.False(ReadEntry(status, "DOGE-USDT-SWAP").GetProperty("enrolled").GetBoolean());
            Assert.Equal(0, status.GetProperty("persistedCandidates").GetInt32());
            Assert.False(Directory.Exists(Path.Combine(_root.FullName, StrategyProposalSignalScanner.OutputDirectory)));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task ObserverCliArgumentsCannotDeclareAdmission()
    {
        SeedLedger();
        using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var error = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        int exitCode = await StrategyProposalSignalScanner.RunAtRootAsync(
            [StrategyProposalSignalScanner.CommandName, "once", "--instruments", "DOGEUSDT"],
            output, error, _root.FullName, new Clock(), null, TestContext.Current.CancellationToken);
        Assert.Equal(2, exitCode);
        Assert.Contains("Usage:", error.ToString(), StringComparison.Ordinal);
        Assert.Empty(output.ToString());
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, StrategyProposalSignalScanner.OutputDirectory)));
    }

    private static IEnumerable<string?> Symbols(JsonElement status) => status.GetProperty("symbols").EnumerateArray()
        .Select(row => row.GetProperty("symbol").GetString());

    private static JsonElement ReadEntry(JsonElement status, string instrument) =>
        Assert.Single(status.GetProperty("currentUniverse").EnumerateArray(),
            row => StringComparer.Ordinal.Equals(instrument, row.GetProperty("instrumentId").GetString()));

    private async Task<JsonElement> Observe(StrategyProposalSignalScanner.IVerifiedObserverInputs? inputs)
    {
        using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var error = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        int exitCode = await StrategyProposalSignalScanner.RunAtRootAsync(
            [StrategyProposalSignalScanner.CommandName, "once"],
            output, error, _root.FullName, new Clock(), inputs, TestContext.Current.CancellationToken);
        Assert.Equal(0, exitCode);
        Assert.Empty(error.ToString());
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, StrategyProposalSignalScanner.OutputDirectory)));
        return JsonSerializer.Deserialize<JsonElement>(output.ToString());
    }

    private void SeedLedger(DateTimeOffset? observedClose = null)
    {
        string source = Path.Combine(_root.FullName, ConfirmedBreakoutObserver.SourceDirectory);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "launch.json"),
            """{"kind":"desktop-isolated-public-signal-only-launch","marketData":"okx","execution":"none"}""");
        using var ledger = SqliteNativeBarInputLedger.Open(Path.Combine(source, "native-bars.sqlite"));
        DateTimeOffset close = observedClose ?? Now.AddMinutes(-1);
        foreach (string symbol in Controls.Concat(["DOGEUSDT", "FOREIGNUSDT"]))
        {
            string channel = BinanceSubscription.Kline(symbol, "1h").StreamName;
            long closeMs = close.ToUnixTimeMilliseconds() - 1;
            var kline = new BinanceKline(close.AddHours(-1).ToUnixTimeMilliseconds(), 100m, 101m, 99m, 100m,
                12m, closeMs, 1200m, 1, 0m, 0m, "0", "1h", true);
            var metadata = new BinanceKlineSourceMetadata(BinanceKlineSourceKind.WebSocket,
                $"{channel}:okx-business-{symbol}-1", closeMs, new(close), new(close), 1);
            var revision = BinanceKlineIngestionBoundary.Evaluate(symbol, kline, metadata);
            Assert.NotNull(revision.CoreBar);
            string payload = JsonSerializer.Serialize(new { formatVersion = 1, symbol, kline, sourceMetadata = metadata }, Wire);
            Assert.True(ledger.Append(SignalOnlyStreamId.For(symbol, "1h"),
                new(1, revision.Identity.EventId, revision.RevisionHash,
                    NativeBarInputReceiptStatus.Accepted, payload, null, null, revision.Identity.EventId, new(close))));
        }
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Evidence(DateTimeOffset knownAt, params string[] instruments)
        : StrategyProposalSignalScanner.IVerifiedObserverInputs
    {
        public bool IsQualified(string instrumentId, DateTimeOffset decisionUtc) =>
            decisionUtc >= knownAt && instruments.Contains(instrumentId, StringComparer.Ordinal);

        public decimal? ReadTick(string symbol, DateTimeOffset windowOpenUtc, DateTimeOffset windowCloseUtc,
            DateTimeOffset decisionUtc) => null;
    }
}
