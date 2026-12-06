using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace TradingBot.Infrastructure.History;

public sealed partial class BinanceHistoryArchiveImporter
{
    private long? lastRequest;
    private int requests, artifacts;
    private long networkBytes;

    public HistoryArchiveMetrics Metrics => new(requests, networkBytes, artifacts);

    private async Task<HttpResponseMessage> GetAsync(HistoryArchiveKey key, bool checksum, CancellationToken token)
    {
        ValidateAccess(key, token);
        if (requests == options.MaximumRequests) throw new InvalidOperationException("Archive HTTP request budget exhausted; explicit resume needs a new bounded run.");
        if (lastRequest is { } last)
        {
            TimeSpan delay = options.MinimumRequestInterval - clock.GetElapsedTime(last);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        Uri uri = new("https://data.binance.vision/" + key.RelativePath + (checksum ? ".CHECKSUM" : ""));
        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        requests++; lastRequest = clock.GetTimestamp();
        HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri != uri || (int)response.StatusCode is >= 300 and < 400)
        {
            response.Dispose(); throw new InvalidDataException("Archive redirects/alternate hosts are forbidden.");
        }
        if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.NotFound)
        {
            HttpStatusCode status = response.StatusCode; response.Dispose();
            throw new HttpRequestException("Official archive request stopped at HTTP " + ((int)status).ToString(CultureInfo.InvariantCulture) + "; no retry, fallback or access bypass.", null, status);
        }
        return response;
    }

    private async Task<string?> FetchChecksumAsync(HistoryArchiveKey key, CancellationToken token)
    {
        using HttpResponseMessage response = await GetAsync(key, checksum: true, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using MemoryStream bytes = new();
        await CopyResponseAsync(response, bytes, 4096, token).ConfigureAwait(false);
        return new UTF8Encoding(false, true).GetString(bytes.GetBuffer(), 0, checked((int)bytes.Length));
    }

    private static string ChecksumHash(string text, HistoryArchiveKey key)
    {
        string[] fields = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 2 || fields[0].Length != 64 || fields[0].Any(static c => !char.IsAsciiHexDigit(c))
            || (fields[1] != key.ArchiveName && fields[1] != "*" + key.ArchiveName))
            throw new InvalidDataException("Official archive checksum declaration does not match the requested file.");
        return fields[0].ToLowerInvariant();
    }

    private async Task<bool> DownloadAsync(HistoryArchiveKey key, string temporary, string hash, CancellationToken token)
    {
        using HttpResponseMessage response = await GetAsync(key, checksum: false, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        await using (FileStream destination = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
        {
            await CopyResponseAsync(response, destination, options.MaximumZipBytes, token).ConfigureAwait(false);
            await destination.FlushAsync(token).ConfigureAwait(false); destination.Flush(true);
        }
        await RequireCacheHashAsync(temporary, hash, token).ConfigureAwait(false);
        return true;
    }

    private async Task CopyResponseAsync(HttpResponseMessage response, Stream destination, long maximumBytes, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength is { } declared && (declared > maximumBytes || declared > options.MaximumNetworkBytes - networkBytes))
            throw new InvalidDataException("Declared archive response exceeds its file/run byte budget.");
        await using Stream input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[65536];
        long copied = 0;
        while (true)
        {
            long allowance = Math.Min(maximumBytes - copied, options.MaximumNetworkBytes - networkBytes);
            int take = allowance >= buffer.Length ? buffer.Length : checked((int)allowance + 1);
            int read = await input.ReadAsync(buffer.AsMemory(0, take), token).ConfigureAwait(false);
            if (read == 0) break;
            copied = checked(copied + read); networkBytes = checked(networkBytes + read);
            if (copied > maximumBytes || networkBytes > options.MaximumNetworkBytes)
                throw new InvalidDataException("Archive response exceeds its file/run byte budget.");
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
    }

    private async Task RequireCacheHashAsync(string path, string expected, CancellationToken token)
    {
        HistoryPaths.EnsureNoLinks(path);
        await using FileStream input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        if (input.Length > options.MaximumZipBytes) throw new InvalidDataException("Cached archive exceeds its byte budget.");
        string actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
        if (actual != expected) throw new InvalidDataException("Archive SHA-256 mismatch; existing evidence is not replaced.");
    }

    private string CacheFolder()
    {
        HistoryPaths paths = store.ArchivePaths;
        paths.ValidateManagedFiles();
        string folder = Path.Combine(paths.Options.DataRoot, "archive-cache");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private void PrepareCache(HistoryArchiveKey key)
    {
        string folder = CacheFolder();
        int files = 0; long bytes = 0;
        foreach (string path in Directory.EnumerateFileSystemEntries(folder))
        {
            if (++files > options.MaximumCacheFiles) throw new IOException("Archive cache file budget exhausted.");
            HistoryPaths.EnsureNoLinks(path);
            if (Directory.Exists(path)) throw new IOException("Archive cache must be flat and owned.");
            string name = Path.GetFileName(path);
            // Only our unpublished per-key staging files may be discarded after a killed importer.
            if (name.StartsWith(key.Identity + ".", StringComparison.Ordinal) && name.EndsWith(".part", StringComparison.Ordinal)
                && name.Length == 64 + 1 + 32 + 5 && Guid.TryParseExact(name.AsSpan(65, 32), "N", out _))
            {
                File.Delete(path); files--; continue;
            }
            bytes = checked(bytes + new FileInfo(path).Length);
        }
        if (files >= options.MaximumCacheFiles || bytes > options.MaximumCacheBytes - options.MaximumZipBytes)
            throw new IOException("Archive cache byte/file budget exhausted; retained revisions are not evicted.");
        HistoryStorageOptions storage = store.ArchivePaths.Options;
        store.ArchivePaths.RequireSpace(checked(storage.MaximumDatabaseBytes * 3 + options.MaximumZipBytes));
    }
}
