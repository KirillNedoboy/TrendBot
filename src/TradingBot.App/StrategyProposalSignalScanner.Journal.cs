namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // Single writer: call under the observer lease. This is a rolling list of local
    // candidates, not a delivery outbox, execution ledger or recovery replay.
    internal sealed class CandidateJournal
    {
        internal const string FileName = "candidates.json";
        internal const int Capacity = 512;
        internal const int MaximumBytes = 1_048_576;
        private const int MaximumIdentityLength = 128;
        internal const string StageSuffix = ".publish-v1.pending";
        internal const string IntentSuffix = ".intent-v1.pending";
        private const string IntentOwner = "trendbot-proposal-candidate-journal-v1";
        private const string Absent = "absent";
        private const int MaximumIntentBytes = (MaximumBytes + 2) / 3 * 4 + 512;
        private readonly string _path;
        private readonly Action<bool>? _publicationCheckpoint;
        private ProposalHit[] _hits;

        private CandidateJournal(string path, ProposalHit[] hits, Action<bool>? publicationCheckpoint)
        {
            _path = path;
            _hits = hits;
            _publicationCheckpoint = publicationCheckpoint;
        }

        private sealed record Page(int Version, ProposalHit[] Candidates);
        private sealed record Intent(string Owner, string PreviousSha256, string TargetSha256, byte[] Page);

        internal int Count => _hits.Length;

        internal static CandidateJournal Open(string directory, Action<bool>? publicationCheckpoint = null)
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Candidate journal directory cannot be a reparse point.");
            string path = Path.Combine(directory, FileName);
            Recover(path);
            byte[]? data = ReadBounded(path, MaximumBytes);
            var existing = data is null ? [] : ParsePage(data);
            CandidateArchive.Store(directory, existing, "retained-v1-page");
            var authoritative = CandidateArchive.Read(directory, recentOnly: true).Select(r => r.Hit).ToArray();
            var journal = new CandidateJournal(path, existing, publicationCheckpoint);
            journal.Project(authoritative);
            return journal;
        }

        private static void Recover(string path)
        {
            string intentPath = path + IntentSuffix, stagePath = path + StageSuffix;
            byte[]? intentBytes = ReadBounded(intentPath, MaximumIntentBytes);
            byte[]? stage = ReadBounded(stagePath, MaximumBytes);
            if (intentBytes is null)
            {
                if (stage is not null)
                    throw new InvalidDataException("Candidate journal has unexplained staging bytes; preserved.");
                return;
            }
            RejectLegacyPending(path);
            var pending = System.Text.Json.JsonSerializer.Deserialize<Intent>(intentBytes, Json);
            if (pending is not { Owner: IntentOwner, Page.Length: > 0 and <= MaximumBytes }
                || (pending.PreviousSha256 != Absent && !IsSha(pending.PreviousSha256))
                || pending.TargetSha256 != Digest(pending.Page)
                || stage is not null && !stage.AsSpan().SequenceEqual(pending.Page))
                throw new InvalidDataException("Invalid candidate journal intent or stage; preserved.");
            var target = ParsePage(pending.Page);
            byte[]? previous = ReadBounded(path, MaximumBytes);
            string current = Digest(previous);
            if (current == pending.TargetSha256 && stage is null)
            {
                // Publication already committed; only remove the verified own intent.
                File.Delete(intentPath);
                return;
            }
            if (current != pending.PreviousSha256 || current == pending.TargetSha256
                || !IsSuccessor(previous is null ? [] : ParsePage(previous), target))
                throw new InvalidDataException("Conflicting candidate journal recovery chain; preserved.");
            // A valid legacy intent can evict the last row still present in the old
            // page. Preserve those surviving bytes before replacing the projection.
            if (previous is not null)
                CandidateArchive.Store(Path.GetDirectoryName(path)!, ParsePage(previous), "retained-v1-page");
            if (stage is null) WriteNew(stagePath, pending.Page);
            Publish(path, pending);
            File.Delete(intentPath);
        }

        internal int Record(IEnumerable<ProposalHit> hits)
        {
            var next = _hits.ToDictionary(Identity);
            var offered = new List<ProposalHit>();
            foreach (ProposalHit hit in hits)
            {
                if (offered.Count >= Capacity || !IsValid(hit))
                    throw new InvalidDataException("Invalid candidate journal batch.");
                offered.Add(hit);
                if (!next.TryAdd(Identity(hit), hit) && next[Identity(hit)] != hit)
                    throw new InvalidDataException("A candidate identity has conflicting observations.");
            }

            var kept = Order(next.Values).Take(Capacity).ToArray();
            if (offered.Count == 0) return 0;
            RejectLegacyPending(_path);
            if (HasFile(_path + StageSuffix) || HasFile(_path + IntentSuffix))
                throw new IOException("Existing candidate publication artifacts; reopen before retry.");
            if (kept.Length > 0 && System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Page(1, kept), Json).Length > MaximumBytes)
                throw new InvalidDataException("Candidate journal exceeds its byte limit.");
            // Commit *all* offered candidates first, even when none belongs to the newest 512.
            // On interruption Open rebuilds the projection from the durable archive.
            CandidateArchive.Store(Path.GetDirectoryName(_path)!, offered, "observer");
            return Project(kept);
        }

        private int Project(ProposalHit[] kept)
        {
            if (kept.SequenceEqual(_hits)) return 0;
            int added = kept.Count(hit => !_hits.Contains(hit));
            byte[] data = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Page(1, kept), Json);
            if (data.Length > MaximumBytes)
                throw new InvalidDataException("Candidate journal exceeds its byte limit.");

            RejectLegacyPending(_path);
            if (HasFile(_path + StageSuffix))
                throw new IOException("Existing candidate journal staging artifact; preserved.");
            byte[]? previous = ReadBounded(_path, MaximumBytes);
            var current = previous is null ? [] : ParsePage(previous);
            if (!current.SequenceEqual(_hits))
                throw new InvalidDataException("Candidate journal changed since open.");
            var intent = new Intent(IntentOwner, Digest(previous), Digest(data), data);
            byte[] intentBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(intent, Json);
            if (intentBytes.Length > MaximumIntentBytes)
                throw new InvalidDataException("Candidate journal intent exceeds its byte limit.");
            WriteNew(_path + IntentSuffix, intentBytes);
            WriteNew(_path + StageSuffix, data);
            _publicationCheckpoint?.Invoke(false);
            Publish(_path, intent);
            _publicationCheckpoint?.Invoke(true);
            File.Delete(_path + IntentSuffix);
            _hits = kept;
            return added;
        }

        private static void RejectLegacyPending(string path)
        {
            // Former plain pages and arbitrary user files cannot opt into recovery.
            if (HasFile(path + ".pending"))
                throw new IOException("Unrecognized legacy candidate journal pending artifact; preserved.");
        }

        private static void Publish(string path, Intent intent)
        {
            if (Digest(ReadBounded(path, MaximumBytes)) != intent.PreviousSha256)
                throw new InvalidDataException("Candidate journal base changed before publication.");
            if (Digest(ReadBounded(path + StageSuffix, MaximumBytes)) != intent.TargetSha256)
                throw new InvalidDataException("Candidate journal staging bytes changed before publication.");
            File.Move(path + StageSuffix, path, overwrite: intent.PreviousSha256 != Absent);
        }

        private static bool IsSuccessor(ProposalHit[] previous, ProposalHit[] target)
        {
            var union = previous.ToDictionary(Identity);
            foreach (var hit in target)
            {
                if (!union.TryAdd(Identity(hit), hit) && union[Identity(hit)] != hit)
                    return false;
            }
            return target.Length > 0 && !target.SequenceEqual(previous) && Order(union.Values).Take(Capacity).SequenceEqual(target);
        }

        private static ProposalHit[] ParsePage(byte[] data)
        {
            var page = System.Text.Json.JsonSerializer.Deserialize<Page>(data, Json);
            if (page is not { Version: 1, Candidates.Length: <= Capacity }
                || page.Candidates.Any(hit => !IsValid(hit))
                || page.Candidates.DistinctBy(Identity).Count() != page.Candidates.Length
                || !Order(page.Candidates).SequenceEqual(page.Candidates))
                throw new InvalidDataException("Invalid candidate journal.");
            return page.Candidates;
        }

        private static bool HasFile(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new InvalidDataException("Candidate journal artifact must be a regular file.");
                return true;
            }
            catch (FileNotFoundException) { return false; }
        }

        internal static byte[]? ReadBounded(string path, int limit)
        {
            if (!HasFile(path)) return null;
            byte[] data = new byte[limit + 1];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            int byteCount = stream.ReadAtLeast(data, data.Length, false);
            if (byteCount > limit)
                throw new InvalidDataException("Candidate journal artifact exceeds its byte limit.");
            return data.AsSpan(0, byteCount).ToArray();
        }

        internal static void WriteNew(string path, byte[] data)
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }

        private static bool IsSha(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

        internal static string Digest(byte[]? bytes) => bytes is null ? Absent
            : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

        internal IReadOnlyList<ProposalHit> Recent(int limit) =>
            _hits.Take(Math.Clamp(limit, 0, Capacity)).ToArray();

        private static (string Strategy, string Variant, string Symbol, string Timeframe, DateTimeOffset Anchor,
            DateTimeOffset Close, TradingBot.Core.Direction Side) Identity(ProposalHit hit) =>
            (hit.Strategy, hit.Variant, hit.Symbol, hit.Timeframe, hit.AnchorUtc, hit.CloseUtc, hit.Side);

        private static IOrderedEnumerable<ProposalHit> Order(IEnumerable<ProposalHit> hits) =>
            hits.OrderByDescending(hit => hit.CloseUtc).ThenBy(hit => hit.Symbol, StringComparer.Ordinal)
                .ThenBy(hit => hit.Timeframe, StringComparer.Ordinal).ThenBy(hit => hit.Strategy, StringComparer.Ordinal)
                .ThenBy(hit => hit.Variant, StringComparer.Ordinal).ThenBy(hit => hit.AnchorUtc).ThenBy(hit => hit.Side);

        internal static bool IsValid(ProposalHit? hit) =>
            hit is not null && ValidIdentity(hit.Strategy) && ValidIdentity(hit.Variant) && ValidIdentity(hit.Symbol)
            && hit.Timeframe is "1H" or "4H" && hit.AnchorUtc <= hit.CloseUtc && hit.CloseUtc <= hit.AvailableUtc
            && hit.Side is TradingBot.Core.Direction.Long or TradingBot.Core.Direction.Short;

        private static bool ValidIdentity(string? value) => value is { Length: > 0 and <= MaximumIdentityLength }
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ' ' or '/');
    }
}

