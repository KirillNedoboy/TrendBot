using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;

namespace TradingBot.App;

internal sealed class SignalQualityArtifactIndex
{
    private const long MaximumArtifactBytes = 32L * 1024 * 1024;
    private readonly Dictionary<string, (string Path, string Hash)> _ready = new(StringComparer.Ordinal);
    public string DirectoryPath { get; }
    public SignalQualityStudySummary Summary { get; }
    public int ReadyCount => _ready.Count;

    public SignalQualityArtifactIndex(string directory, string variant, InstrumentId? instrument = null,
        SetupType? family = null, string? setupTimeframe = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(variant);
        DirectoryPath = Path.GetFullPath(directory);
        Summary = CoreJsonSerializer.Deserialize<SignalQualityStudySummary>(ReadBounded(Path.Combine(DirectoryPath, "study.json")));
        if (Summary.Decisions < 0 || Summary.Decisions > 100000 || Summary.DecisionHashes is null
            || Summary.DecisionHashes.Count != Summary.Decisions || Summary.AutomaticExecutionAllowed)
            throw new InvalidDataException("Invalid detached study manifest.");
        HashSet<string> expected = new(Summary.DecisionHashes, StringComparer.Ordinal);
        if (expected.Count != Summary.Decisions) throw new InvalidDataException("Repeated study decision hash.");
        int count = 0;
        foreach (string file in Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly))
        {
            if (Path.GetFileName(file) == "study.json") continue;
            if (++count > Summary.Decisions) throw new InvalidDataException("Unlisted study artifact.");
            SignalQualityDecision decision = CoreJsonSerializer.Deserialize<SignalQualityDecision>(ReadBounded(file));
            if (Path.GetFileNameWithoutExtension(file) != decision.DecisionId || !expected.Remove(decision.ContentHash))
                throw new InvalidDataException("The study artifact does not match its manifest.");
            if (decision.Evidence.Variant.Version != variant || decision.Evidence.State != TradePlanState.Ready) continue;
            if (instrument is { } selectedInstrument && decision.Evidence.Baseline.Identity.InstrumentId != selectedInstrument
                || family is { } selectedFamily && decision.Evidence.Baseline.Identity.Family != selectedFamily
                || setupTimeframe is not null && decision.Evidence.Baseline.Identity.SetupTimeframe != setupTimeframe) continue;
            Revalidate(decision);
            if (!_ready.TryAdd(decision.Evidence.Baseline.RecordHash, (file, decision.ContentHash)))
                throw new InvalidDataException("A publication variant has multiple cards for one baseline opportunity.");
        }
        if (count != Summary.Decisions || expected.Count != 0)
            throw new InvalidDataException("The study is incomplete.");
    }

    public SignalQualityDecision? ReadReady(SignalRecord source)
    {
        if (!_ready.TryGetValue(source.RecordHash, out var artifact)) return null;
        SignalQualityDecision decision = CoreJsonSerializer.Deserialize<SignalQualityDecision>(ReadBounded(artifact.Path));
        if (decision.ContentHash != artifact.Hash || decision.Evidence.Baseline.RecordHash != source.RecordHash)
            throw new InvalidDataException("Publication evidence changed after indexing.");
        Revalidate(decision);
        return decision;
    }

    public byte[] ReadChart(SignalQualityDecision decision)
    {
        string expected = SignalDecisionChartRenderer.Render(decision);
        string actual = ReadBounded(Path.Combine(DirectoryPath, decision.DecisionId + ".svg"));
        if (actual != expected) throw new InvalidDataException("The chart differs from saved Core evidence.");
        return Encoding.UTF8.GetBytes(actual);
    }

    public void Bind(string outboxId, string decisionHash, string caption, byte[]? chart, string destinationFingerprint)
    {
        string binding = CoreJsonSerializer.Serialize(new
        {
            FormatVersion = 1,
            OutboxId = outboxId,
            DecisionHash = decisionHash,
            CaptionHash = Hash(Encoding.UTF8.GetBytes(caption)),
            ChartHash = chart is null ? null : Hash(chart),
            DestinationFingerprint = destinationFingerprint
        });
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(DirectoryPath, ".delivery-bindings", outboxId + ".json"), binding);
    }

    private static void Revalidate(SignalQualityDecision decision)
    {
        SignalQualityDecisionMaterial data = decision.Evidence;
        SignalQualityDecision expected = SignalQualityEvaluator.Evaluate(data.Variant, data.Baseline,
            data.BaselineEvidence, data.Local, data.Higher, data.LocalRegime, data.HigherRegime,
            data.IndicatorTrace, data.Plan.Policy, data.Plan.VenueRules, data.InputQualityReasons, true, data.SetupDetection, data.RevisedSetup, data.MarketQuality, data.VisibleWindow);
        if (expected.ContentHash != decision.ContentHash || expected.Evidence.State != TradePlanState.Ready)
            throw new InvalidDataException("Saved publication admission cannot be reproduced.");
    }

    private static string ReadBounded(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumArtifactBytes) throw new InvalidDataException("Research artifact exceeds the read bound.");
        using StreamReader reader = new(stream, new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static string DestinationFingerprint(string botToken, string chatId) =>
        Hash(Encoding.UTF8.GetBytes(botToken + "\n" + chatId));
}
