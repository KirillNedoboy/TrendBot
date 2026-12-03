using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalOnlyRuntimeDiagnosticsTests
{
    [Fact]
    public void CompleteExceptionChainKeepsStageAndStackButRedactsCredentials()
    {
        string path = Path.GetTempFileName();
        const string token = "123456:synthetic-secret-not-a-real-credential";
        const string chat = "-1000000000";
        try
        {
            using StringWriter output = new();
            SignalOnlyRuntimeDiagnostics diagnostics = new(path, output, token, chat);
            SignalOnlyProcessingContext context = new("SOLUSDT", "30m", "signal-provenance", "synthetic-input", 42, new string('a', 64));
            try
            {
                ThrowSyntheticFault(token, chat);
            }
            catch (ArgumentException exception)
            {
                SignalOnlyRuntimeDiagnostics.Attach(exception, context);
                SignalOnlyRuntimeFault fault = diagnostics.Report(exception, new("*", null, "fallback"), "instrument-quarantined");
                Assert.Equal(context, fault.Context);
                Assert.Equal(2, fault.Exceptions.Count);
                Assert.Contains(nameof(ThrowSyntheticFault), fault.Exceptions[0].StackTrace, StringComparison.Ordinal);
            }
            string saved = File.ReadAllText(path);
            Assert.DoesNotContain(token, saved, StringComparison.Ordinal);
            Assert.DoesNotContain(chat, saved, StringComparison.Ordinal);
            Assert.DoesNotContain(token, output.ToString(), StringComparison.Ordinal);
            using JsonDocument json = JsonDocument.Parse(saved);
            Assert.Equal("SOLUSDT", json.RootElement.GetProperty("context").GetProperty("symbol").GetString());
            Assert.Equal(new string('a', 64), json.RootElement.GetProperty("context").GetProperty("signalId").GetString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task LocalInstrumentFailureDoesNotCancelAnotherInstrumentOrTheRuntime()
    {
        string path = Path.GetTempFileName();
        try
        {
            using StringWriter output = new();
            using CancellationTokenSource stop = new();
            SignalOnlyRuntimeDiagnostics diagnostics = new(path, output);
            TaskCompletionSource active = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource nextBar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int accepted = 0;
            Task healthy = SignalOnlyRuntimeDiagnostics.SuperviseAsync(async local =>
            {
                Interlocked.Increment(ref accepted);
                active.SetResult();
                await nextBar.Task.WaitAsync(local.Token);
                Interlocked.Increment(ref accepted);
            }, new("BTCUSDT", "1h", "closed-input"), stop, diagnostics);
            await active.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await SignalOnlyRuntimeDiagnostics.SuperviseAsync(_ => throw new ArgumentException("synthetic local geometry failure"),
                new("SOLUSDT", "30m", "geometry"), stop, diagnostics);
            Assert.False(stop.IsCancellationRequested);
            nextBar.SetResult();
            await healthy;
            Assert.Equal(2, accepted);
            using JsonDocument fault = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("instrument-quarantined", fault.RootElement.GetProperty("disposition").GetString());
            Assert.Equal("SOLUSDT", fault.RootElement.GetProperty("context").GetProperty("symbol").GetString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SharedJournalFailureStopsTheRuntimeInsteadOfBeingHiddenAsLocal()
    {
        string path = Path.GetTempFileName();
        try
        {
            using StringWriter output = new();
            using CancellationTokenSource stop = new();
            SignalOnlyRuntimeDiagnostics diagnostics = new(path, output);
            await Assert.ThrowsAsync<SqliteException>(() => SignalOnlyRuntimeDiagnostics.SuperviseAsync(
                _ => throw new SqliteException("synthetic integrity failure", 11),
                new("BTCUSDT", "1h", "journal-commit"), stop, diagnostics));
            Assert.True(stop.IsCancellationRequested);
            using JsonDocument fault = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal("runtime-stopped", fault.RootElement.GetProperty("disposition").GetString());
        }
        finally { File.Delete(path); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowSyntheticFault(string token, string chat) =>
        throw new ArgumentException("token=" + token + "; destination=" + chat,
            new InvalidOperationException("synthetic inner failure, authorization=" + token));
}
