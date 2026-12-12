using System.Diagnostics.CodeAnalysis;
using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Containers;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Extraction;

/// <summary>
/// One recovered file, as recorded in the manifest and the HTML report.
/// </summary>
public sealed class ExtractedItem
{
    public ExtractedItem() { }

    [SetsRequiredMembers]
    internal ExtractedItem(CacheDatabase database, CacheValueSource source, CacheKey key, MediaFormat format, bool fromFallbackIndex)
    {
        Account = database.Account;
        Database = database.Name;
        Source = fromFallbackIndex ? "binlog-fallback" : "binlog";
        Key = key;
        Place = source.Place.ToRelativePath();
        Version = source.Version;
        StoredSize = source.Entry.Size;
        Format = format;
        CacheUsage = CacheUsageClassifier.Classify(key, source.Entry.Tag, database.IsMediaCache, format);
    }

    /// <summary>Account folder the value came from, e.g. <c>user_data#3</c>.</summary>
    public required string Account { get; init; }

    /// <summary>Database folder, <c>cache</c> or <c>media_cache</c>.</summary>
    public required string Database { get; init; }

    /// <summary>How the file was found: <c>binlog</c>, <c>binlog-fallback</c> or <c>orphan</c>.</summary>
    public required string Source { get; init; }

    /// <summary>Cache key for an indexed value, or the base file key for a reconstructed stream.</summary>
    public required CacheKey Key { get; init; }

    /// <summary>Place id inside the version folder. For a stream this identifies the earliest recovered output byte.</summary>
    public required string Place { get; init; }

    /// <summary>Cache version folder the bytes were read from.</summary>
    public int Version { get; init; }

    /// <summary>Logical size of the cached value.</summary>
    public int StoredSize { get; init; }

    /// <summary>Size of the reconstructed file (streamed files may be larger).</summary>
    public long Size { get; init; }

    /// <summary>Minimum original length supported by the cache index, recovered bytes and media header.</summary>
    public long MinimumExpectedSize
    {
        get => CoverageEvidence?.MinimumExpectedSize ?? Math.Max(Source == "orphan" ? TdefFile.MinimumUnpaddedLength(Size) : Size, field);
        init;
    }

    /// <summary>The selected interpretation of the final slice could not be independently confirmed.</summary>
    public bool TailLayoutUncertain { get => CoverageEvidence?.TailLayoutUncertain ?? field; init; }

    /// <summary>Share of the minimum expected size backed by cached bytes, 0..1. For orphans this is a verified lower bound.</summary>
    public double Coverage { get => CoverageEvidence?.Coverage ?? field; init; } = 1.0;

    /// <summary>Detected container.</summary>
    public required MediaFormat Format { get; init; }
    /// <summary>Role inferred from recognized Telegram cache namespaces; unknown for orphan values.</summary>
    public CacheUsage CacheUsage { get; init; }

    /// <summary>Absolute path of the written file, or <c>null</c> when nothing was written.</summary>
    public string? OutputPath { get; init; }

    /// <summary>Lowercase hex SHA-256 of the written bytes, when hashing was enabled.</summary>
    public string? Sha256 { get; init; }

    /// <summary>Best-effort date of the cached value.</summary>
    public DateTimeOffset Date { get; init; }
    /// <summary>Best-effort date of the cached value when a usable timestamp is available.</summary>
    public DateTimeOffset? CacheDate => CacheDates.Known(Date);

    /// <summary>True when the available bytes leave a known gap or end before the minimum expected size.</summary>
    public bool IsPartial { get => CoverageEvidence is { } evidence ? evidence.MissingRanges.Count > 0 : field; init; }

    /// <summary>True when the cache does not establish the original length, including unindexed place files.</summary>
    public bool OriginalLengthUnknown { get => CoverageEvidence?.OriginalLengthUnknown ?? field; init; }

    /// <summary>Byte ranges from the actual reads that produced this file, when available.</summary>
    public RecoveryCoverage? CoverageEvidence { get; internal init; }

    /// <summary>Number of verified values available for an indexed file; one for a recovered orphan.</summary>
    public int FragmentCount { get; init; } = 1;

    /// <summary>Path relative to the output directory, with forward slashes.</summary>
    public string RelativePath =>
        OutputPath is null
            ? string.Empty
            : Path.GetRelativePath(RelativeRoot, OutputPath).Replace('\\', '/');

    /// <summary>Root the relative paths are computed against; set by the engine.</summary>
    public string RelativeRoot { get; init; } = string.Empty;
}

/// <summary>
/// A value that was considered but not written.
/// </summary>
/// <param name="Reason">Why it was skipped.</param>
/// <param name="Account">Account folder it came from.</param>
/// <param name="Database">Database folder it came from.</param>
/// <param name="Key">Cache key.</param>
/// <param name="Place">Place id, for manual inspection.</param>
/// <param name="Size">Logical size in bytes when known, otherwise zero.</param>
/// <param name="Detail">Extra context for the log.</param>
public readonly record struct SkippedItem(
    SkipReason Reason,
    string Account,
    string Database,
    CacheKey Key,
    string Place,
    long Size,
    string? Detail = null)
{
    /// <summary>Whether the recorded size could be determined.</summary>
    public bool HasKnownSize { get; init; } = true;

    /// <summary>Byte ranges observed before rejection, when coverage could be evaluated.</summary>
    public RecoveryCoverage? CoverageEvidence { get; internal init; }

    internal SkippedItem(SkipReason reason, string account, string database, CacheKey key, string place, long? size, string? detail)
        : this(reason, account, database, key, place, size.GetValueOrDefault(), detail) => HasKnownSize = size.HasValue;
}

/// <summary>
/// Periodic progress snapshot handed to <see cref="IProgress{T}"/>.
/// </summary>
/// <param name="CurrentDatabase">Database currently being processed.</param>
/// <param name="EntriesSeen">Binlog entries read so far.</param>
/// <param name="FilesWritten">Files written so far.</param>
/// <param name="BytesWritten">Bytes written so far.</param>
/// <param name="Skipped">Values skipped so far.</param>
/// <param name="DatabasesDone">Databases finished so far.</param>
/// <param name="DatabasesTotal">Databases to process.</param>
public readonly record struct ExtractionProgress(
    string CurrentDatabase,
    long EntriesSeen,
    long FilesWritten,
    long BytesWritten,
    long Skipped,
    int DatabasesDone,
    int DatabasesTotal)
{
    /// <summary>Share of indexed files considered in the current database, counting each stream as one file.</summary>
    public double CurrentDatabaseFraction { get; init; }
}
