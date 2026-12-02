using TradingBot.Core;

namespace TradingBot.App;

public static partial class SignalStatisticsCommand
{
    private static Dictionary<string, SignalQualityDecision> ReadQuality(ImmutableValueList<string>? paths)
    {
        Dictionary<string, SignalQualityDecision> result = new(StringComparer.Ordinal);
        if (paths is null) return result;
        if (paths.Count > 1000) throw new InvalidDataException("Saved quality evidence count exceeds its bound.");
        long bytes = 0;
        foreach (string path in paths)
        {
            long length = new FileInfo(path).Length;
            bytes = checked(bytes + length);
            if (length > 16L * 1024 * 1024 || bytes > 64L * 1024 * 1024)
                throw new InvalidDataException("Saved quality evidence exceeds its byte budget.");
            SignalQualityDecision decision = CoreJsonSerializer.Deserialize<SignalQualityDecision>(File.ReadAllText(path));
            if (!result.TryAdd(decision.Evidence.Baseline.Identity.SignalId, decision))
                throw new InvalidDataException("Select one original saved quality plan per signal; arbitrary variant selection is forbidden.");
        }
        return result;
    }
}
