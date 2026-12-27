using System.IO;

namespace TradingBot.App;

// Read-only package 04 assessment, not authorization or a socket factory.
// Current environmental readings cannot prove exclusive access or a wire cap.
internal static class SignalOkxS1ProbePreflight
{
    internal readonly record struct StorageEvidence(string Destination, long FreeBytes, long RequiredFreeBytes,
        DateTimeOffset ObservedUtc);

    internal static StorageEvidence ObserveStorage(string directory, string storageRoot, long externalGrowthBytes,
        TimeProvider clock)
    {
        long required = RequiredFreeSpace(externalGrowthBytes);
        string target = SignalOkxS1Storage.ValidateDestination(directory, storageRoot);
        if (!Directory.Exists(storageRoot))
            throw new IOException("probe-storage-root-missing");
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException("probe-destination-not-new");
        var drive = new DriveInfo(Path.GetPathRoot(target)!);
        return new(target, drive.AvailableFreeSpace, required, clock.GetUtcNow());
    }

    internal static long RequiredFreeSpace(long externalGrowthBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(externalGrowthBytes);
        long margin = Math.Max(SignalOkxOfflineAdmission.MinimumMarginBytes, externalGrowthBytes);
        return checked(SignalOkxOfflineAdmission.ReserveBytes + SignalOkxOfflineAdmission.SessionCapBytes + margin);
    }

    // A positive result only describes this instantaneous sample, not disk reservation.
    internal static bool IsStorageSampleSufficient(StorageEvidence evidence, string approvedDestination,
        long approvedExternalGrowthBytes, DateTimeOffset decisionUtc, TimeSpan maximumAge)
    {
        if (approvedExternalGrowthBytes < 0 ||
            approvedExternalGrowthBytes > long.MaxValue - RequiredFreeSpace(0) + SignalOkxOfflineAdmission.MinimumMarginBytes ||
            !Path.IsPathFullyQualified(approvedDestination) || !Path.IsPathFullyQualified(evidence.Destination) ||
            decisionUtc == default || evidence.ObservedUtc == default ||
            decisionUtc.Offset != TimeSpan.Zero || evidence.ObservedUtc.Offset != TimeSpan.Zero ||
            maximumAge <= TimeSpan.Zero || evidence.ObservedUtc > decisionUtc ||
            decisionUtc - evidence.ObservedUtc > maximumAge)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(approvedDestination), Path.GetFullPath(evidence.Destination), comparison) &&
            evidence.RequiredFreeBytes == RequiredFreeSpace(approvedExternalGrowthBytes) &&
            evidence.FreeBytes >= evidence.RequiredFreeBytes;
    }
}
