using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Services;

/// <summary>Reads a committed journal and its independent heartbeat. Called under the journal reader's gate.</summary>
internal sealed class FourHourBookReader(string repositoryRoot)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly string _directory = Path.Combine(DesktopPaths.Workspace(repositoryRoot, DesktopScope.Local),
        "artifacts", "trendbot-four-hour-local");
    private FourHourBook? _cached;
    private UnifiedVariantBook? _cachedVariants;
    private string? _cachedVariantWarning;
    private (string Hash, DateTime Modified, long Length, long CompanionModified, long CompanionLength) _identity;
    private (string Hash, long VariantsModified, long VariantsLength, long SqliteModified, long SqliteLength, long SqliteWalModified, long SqliteWalLength) _variantIdentity;

    public DesktopJournalState Attach(DesktopJournalState journal)
    {
        if (journal.Scope != DesktopScope.Local) return journal;
        DesktopJournalState Result(string? issue) => journal with
        {
            FourHour = _cached,
            FourHourError = issue,
            VariantModels = _cachedVariants
        };

        try
        {
            var status = JsonSerializer.Deserialize<FourHourHeartbeat>(Read("status.json", 4096), Json);
            if (status is not
                {
                    Version: 1, Pid: > 0, Execution: "none",
                    State: "running" or "degraded" or "completed" or "stopped", JournalSha256.Length: 64
                }
                || !status.JournalSha256.All(char.IsAsciiHexDigitUpper)
                || status.UpdatedUtc > journal.ReadAt.AddSeconds(2))
                return Result("Ошибка статуса 4h");

            var sqliteInfo = new FileInfo(Path.Combine(_directory, SqliteFourHourJournalStore.FileName));
            var sqliteWalInfo = new FileInfo(Path.Combine(_directory, SqliteFourHourJournalStore.FileName + "-wal"));
            var file = new FileInfo(Path.Combine(_directory, "journal.json"));
            var optional = new FileInfo(Path.Combine(_directory, FourHourExitCompanion.FileName));
            var identity = (status.JournalSha256, file.LastWriteTimeUtc, file.Length,
                optional.Exists ? optional.LastWriteTimeUtc.Ticks : 0L, optional.Exists ? optional.Length : -1L);
            bool bookRefreshed = _cached is null || _identity != identity;
            if (bookRefreshed)
            {
                byte[] json = Read("journal.json", 64 * 1024 * 1024);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(json)), status.JournalSha256, StringComparison.Ordinal))
                    return Result("Снимок 4h не подтверждён");

                var book = JsonSerializer.Deserialize<FourHourBook>(json, Json) ?? throw new InvalidDataException();
                FourHourBookValidation.Validate(book);
                if (book.UpdatedUtc > status.UpdatedUtc) return Result("Ошибка времени 4h");
                _identity = identity;
                _cached = book;
            }
            if (_cached is not { } currentBook) return Result("Нет данных 4h");
            var variantInfo = new FileInfo(Path.Combine(_directory, UnifiedVariantBook.FileName));
            var vIdentity = (status.JournalSha256,
                variantInfo.Exists ? variantInfo.LastWriteTimeUtc.Ticks : 0L,
                variantInfo.Exists ? variantInfo.Length : -1L,
                sqliteInfo.Exists ? sqliteInfo.LastWriteTimeUtc.Ticks : 0L,
                sqliteInfo.Exists ? sqliteInfo.Length : -1L,
                sqliteWalInfo.Exists ? sqliteWalInfo.LastWriteTimeUtc.Ticks : 0L,
                sqliteWalInfo.Exists ? sqliteWalInfo.Length : -1L);
            if (bookRefreshed || _variantIdentity != vIdentity)
            {
                _variantIdentity = vIdentity;
                bool loadedFromSqlite = false;
                bool loadedVariants = false;
                bool variantReadFailed = false;
                if (sqliteInfo.Exists)
                {
                    try
                    {
                        using var sqliteStore = SqliteFourHourJournalStore.OpenReadOnly(sqliteInfo.FullName, 1);
                        var hashes = sqliteStore.ReadMetaHashes();
                        if (hashes is { } meta && StringComparer.Ordinal.Equals(meta.JournalSha256, status.JournalSha256))
                        {
                            var snap = sqliteStore.ReadSnapshot();
                            if (snap is not null && StringComparer.Ordinal.Equals(snap.JournalSha256, status.JournalSha256))
                            {
                                if (snap.Companion is not null)
                                {
                                    currentBook = snap.Companion.Bind(currentBook, status.JournalSha256);
                                    _cached = currentBook;
                                }
                                if (snap.Variants is not null)
                                {
                                    snap.Variants.Validate(currentBook, status.JournalSha256);
                                    _cachedVariants = snap.Variants;
                                    loadedVariants = true;
                                }
                                loadedFromSqlite = true;
                            }
                            else
                            {
                                variantReadFailed = true;
                            }
                        }
                        else
                        {
                            variantReadFailed = true;
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                        or ArgumentException or OverflowException or JsonException or SqliteException)
                    {
                        loadedFromSqlite = false;
                        variantReadFailed = true;
                    }
                }
                if (!loadedFromSqlite && bookRefreshed)
                {
                    try
                    {
                        var companion = JsonSerializer.Deserialize<FourHourExitCompanion>(
                            Read(FourHourExitCompanion.FileName, FourHourExitCompanion.MaxBytes), Json);
                        if (companion is not null)
                        {
                            currentBook = companion.Bind(currentBook, status.JournalSha256);
                            _cached = currentBook;
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                        or ArgumentException or OverflowException or JsonException)
                    {
                        // No valid companion; no alternative outcomes are exposed.
                    }
                }
                if (!loadedVariants && variantInfo.Exists)
                {
                    try
                    {
                        var variants = JsonSerializer.Deserialize<UnifiedVariantBook>(
                            Read(UnifiedVariantBook.FileName, UnifiedVariantBook.MaxBytes), Json);
                        if (variants is not null)
                        {
                            variants.Validate(currentBook, status.JournalSha256);
                            _cachedVariants = variants;
                            loadedVariants = true;
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                        or ArgumentException or OverflowException or JsonException)
                    {
                        variantReadFailed = true;
                    }
                }
                if (bookRefreshed && !loadedVariants && !variantReadFailed)
                {
                    _cachedVariants = null;
                }
                _cachedVariantWarning = !loadedVariants && variantReadFailed
                    ? _cachedVariants is not null
                        ? "Модели 4h: ошибка обновления; показан предыдущий подтверждённый срез"
                        : "Модели 4h: ошибка чтения"
                    : null;
            }
            if (status.State is "stopped" or "completed") return Result("Наблюдатель 4h остановлен");
            if (journal.ReadAt - status.UpdatedUtc > TimeSpan.FromSeconds(75)) return Result("Нет связи с наблюдателем 4h");
            if (currentBook.UpdatedUtc > status.UpdatedUtc || currentBook.State != status.State)
                return Result("Снимок 4h не подтверждён");
            return Result(_cachedVariantWarning);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Result("Нет данных 4h");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or ArgumentException or OverflowException)
        {
            return Result("Ошибка чтения 4h");
        }
    }

    private byte[] Read(string name, int limit)
    {
        using var file = new FileStream(Path.Combine(_directory, name), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (file.Length is <= 0 || file.Length > limit) throw new InvalidDataException();
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }
}
