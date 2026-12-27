using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Services;

internal static partial class ProposalStatusView
{
    private const int MaximumJournalBytes = 1_048_576;
    private const int JournalCapacity = 512;
    private const int HistoryDisplayLimit = 10;
    private const string HistoryTitle = "\n\nНедавние кандидаты из локального журнала";
    private static readonly string[] JournalKeys =
        ["strategy", "variant", "symbol", "timeframe", "anchorUtc", "closeUtc", "availableUtc", "side", "reference", "stop"];

    private readonly record struct CandidateKey(
        string Strategy, string Variant, string Symbol, string Timeframe,
        DateTimeOffset Anchor, DateTimeOffset Close, string Side);

    private static string HistorySection(string repository, DateTimeOffset now)
    {
        var result = ReadHistory(repository, now);
        var rows = result.Rows.Take(HistoryDisplayLimit).ToArray();
        string status = result.IsAvailable
            ? $"{rows.Length} из {result.Rows.Count}. Это история наблюдений, не уведомления и не заявки." : result.Status;
        return $"{HistoryTitle}: {status}"
            + (rows.Length == 0 ? "" : "\n" + string.Join("\n", rows.Select(row =>
                $"{row.DecisionAt?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC · {row.Symbol} {row.Direction} · {ExplainCandidateStrategy(row.Mode)} · {row.Variant} · {row.Timeframe.ToUpperInvariant()}"
                + (row.SignalPrice == DisplayText.Unknown ? "" : $" · ориентир: {row.SignalPrice}")
                + (row.Stop == DisplayText.Unknown ? "" : $" · стоп: {row.Stop}"))));
    }

    internal static CandidateReadResult ReadHistory(string repository, DateTimeOffset now)
    {
        try
        {
            string directory = Path.Combine(repository, "artifacts", "strategy-proposal-observer-v1");
            string path = Path.Combine(directory, "candidates.json");
            Require((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0
                && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long size = stream.Length;
            Require(size is > 0 and <= MaximumJournalBytes);
            var bytes = new byte[(int)size];
            stream.ReadExactly(bytes);
            Require(stream.ReadByte() < 0);
            using var document = JsonDocument.Parse(bytes, Options);
            var root = document.RootElement;
            Require(root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 2
                && root.GetProperty("version").GetInt32() == 1);
            var candidates = root.GetProperty("candidates");
            Require(candidates.GetArrayLength() <= JournalCapacity);

            var keys = new HashSet<CandidateKey>();
            var result = new List<SignalRow>();
            CandidateKey? previous = null;
            foreach (var row in candidates.EnumerateArray())
            {
                Require(row.ValueKind == JsonValueKind.Object
                    && JournalKeys.All(key => row.TryGetProperty(key, out _))
                    && row.EnumerateObject().All(p => JournalKeys.Contains(p.Name, StringComparer.Ordinal) || p.Name == "prizrakEvidence"));
                string side = JournalLabel(row, "side");
                string timeframe = JournalLabel(row, "timeframe");
                var anchor = row.GetProperty("anchorUtc").GetDateTimeOffset();
                var close = row.GetProperty("closeUtc").GetDateTimeOffset();
                var available = row.GetProperty("availableUtc").GetDateTimeOffset();
                Require(side is "long" or "short" && timeframe is "1H" or "4H"
                    && anchor <= close && close <= available && available <= now);
                var key = new CandidateKey(JournalLabel(row, "strategy"), JournalLabel(row, "variant"),
                    JournalLabel(row, "symbol"), timeframe, anchor, close, side);
                Require(keys.Add(key) && (previous is null || CompareJournalOrder(previous.Value, key) < 0));
                previous = key;
                _ = CandidateLevel(row, "reference", "ориентир");
                _ = CandidateLevel(row, "stop", "стоп");
                if (row.TryGetProperty("prizrakEvidence", out var evidence) && evidence.ValueKind != JsonValueKind.Null)
                {
                    Require(evidence.GetProperty("level").GetDecimal() > 0 && evidence.GetProperty("ema34Center").GetDecimal() > 0);
                    var retest = evidence.GetProperty("retestCloseUtc").GetDateTimeOffset();
                    var observed = evidence.GetProperty("retestAvailableUtc").GetDateTimeOffset();
                    Require(anchor <= retest && retest <= close && retest <= observed && observed <= available);
                }
                string value(string field) => row.GetProperty(field).ValueKind == JsonValueKind.Null
                    ? DisplayText.Unknown : row.GetProperty(field).GetDecimal().ToString("G29", CultureInfo.InvariantCulture);
                string identity = FormattableString.Invariant($"{key.Strategy}|{key.Variant}|{key.Symbol}|{key.Timeframe}|{anchor.UtcTicks}|{close.UtcTicks}|{side}");
                string id = "candidate:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
                string family = key.Strategy.StartsWith("Prizrak", StringComparison.Ordinal) ? "Prizrak C 1+3+4"
                    : key.Strategy.StartsWith("Retest", StringComparison.Ordinal) ? "Retest"
                    : key.Strategy.StartsWith("Compression", StringComparison.Ordinal) ? "Compression / Expansion"
                    : key.Strategy.StartsWith("Donchian", StringComparison.Ordinal) ? "Donchian" : key.Strategy;
                result.Add(new(id, DisplayText.Utc(close), family, side.ToUpperInvariant(),
                    DisplayText.Unknown, value("stop"), DisplayText.Unknown, "Кандидат · без исполнения")
                {
                    IsCandidate = true,
                    EntityKind = "Кандидат",
                    Variant = key.Variant,
                    Mode = key.Strategy,
                    Version = "candidate-journal-v1 · algorithm Unknown",
                    Symbol = key.Symbol,
                    Timeframe = timeframe.ToLowerInvariant(),
                    StatusKey = "Candidate",
                    DecisionAt = close,
                    AvailableAt = available,
                    SignalPrice = value("reference"),
                    DisplayStop = value("stop"),
                    Sample = "Кандидаты · происхождение Unknown",
                    Source = "OKX observer · retained page",
                    Reason = "Нет утверждённого профиля исполнения и полного сопровождения; SL/TP/размер/выходы не дополняются."
                });
            }
            return new(result, $"Сохранённых кандидатов: {result.Count}. Ограниченная страница наблюдений; заявки и позиции не создаются.") { IsAvailable = true };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new([], "журнал ещё не создан.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or FormatException or KeyNotFoundException or InvalidDataException)
        {
            return new([], "журнал недоступен или не прошёл проверку; состояние Unknown.");
        }
    }

    private static string JournalLabel(JsonElement row, string property)
    {
        string? value = row.GetProperty(property).GetString();
        Require(value is { Length: > 0 and <= 128 }
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ' ' or '/'));
        return value!;
    }

    private static int CompareJournalOrder(CandidateKey left, CandidateKey right)
    {
        int comparison = right.Close.CompareTo(left.Close);
        if (comparison == 0) comparison = StringComparer.Ordinal.Compare(left.Symbol, right.Symbol);
        if (comparison == 0) comparison = StringComparer.Ordinal.Compare(left.Timeframe, right.Timeframe);
        if (comparison == 0) comparison = StringComparer.Ordinal.Compare(left.Strategy, right.Strategy);
        if (comparison == 0) comparison = StringComparer.Ordinal.Compare(left.Variant, right.Variant);
        if (comparison == 0) comparison = left.Anchor.CompareTo(right.Anchor);
        if (comparison == 0) comparison = StringComparer.Ordinal.Compare(left.Side, right.Side);
        return comparison;
    }
}
