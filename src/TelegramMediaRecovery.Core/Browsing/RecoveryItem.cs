using System.Buffers.Binary;
using System.Security.Cryptography;
using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Browsing;

/// <summary>The current metadata and winning verified ranges of one readable stream.</summary>
internal sealed record VerifiedStreamRead(MediaFormat Format, DateTimeOffset Date, byte Tag, byte[] ContentSignature)
{
    public string? ContentHash { get; init; }
    public static VerifiedStreamRead FromPlan(StreamedFilePlan plan, MediaFormat fallback)
    {
        // Each checksum and logical length identify the verified value, independently of its physical
        // generation. Include the mapping into that value so equal-sized gaps or overlaps can move.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> range = stackalloc byte[24];
        foreach (var part in plan.Ranges)
        {
            BinaryPrimitives.WriteInt64LittleEndian(range, part.Offset);
            BinaryPrimitives.WriteInt32LittleEndian(range[8..], part.Length);
            BinaryPrimitives.WriteInt32LittleEndian(range[12..], part.ValueOffset);
            BinaryPrimitives.WriteInt32LittleEndian(range[16..], part.Fragment.Entry.Size);
            BinaryPrimitives.WriteUInt32LittleEndian(range[20..], part.Fragment.Entry.Checksum);
            hash.AppendData(range);
        }
        // Losing the track type, first audio frame or EBML DocType leaves only a generic signature.
        var keepSpecificFormat = plan.IsProvisionalFormat && (plan.Format.Extension, fallback.Extension) is
            ("mp4", "m4a") or ("mp3", "aac") or ("mkv", "webm");
        var format = plan.Format == MediaFormat.Binary || keepSpecificFormat ? fallback : plan.Format;
        return new(format, plan.LatestUse, plan.FirstSource.Entry.Tag, hash.GetHashAndReset());
    }
}

/// <summary>A verified cache candidate. It holds metadata and source references, never decrypted media buffers.</summary>
public sealed class RecoveryItem
{
    private readonly Lock _observationLock = new();
    private long _lastRead;
    private long _stateRevision;
    private long _contentRevision;
    private RecoveryObservation? _lastObservation;
    private byte[]? _contentSignature;
    private string? _contentHash;
    private VerifiedStreamExtent _verifiedExtent;
    private long _knownSize;
    private long _knownCachedBytes;
    private long _minimumExpectedSize;
    private bool _tailLayoutUncertain;
    private bool _inspectionLimited;
    private CacheEntry? _confirmedRawTail;
    internal RecoveryItem(ScanIdentity scan, CacheDatabase database, IReadOnlyList<string> versions,
        IReadOnlyList<CacheEntry> entries, ScannedMedia media, int sequence)
    {
        Scan = scan;
        Database = database;
        Versions = versions;
        Entries = entries;
        FirstSource = media.FirstSource;
        Fragments = media.Fragments;
        Format = media.Format;
        var entry = FirstSource.Entry;
        Key = database.IsMediaCache ? StreamedFilePlanner.BaseKey(entry.Key) : entry.Key;
        Usage = CacheUsageClassifier.Classify(Key, entry.Tag, database.IsMediaCache, Format);
        CacheMessageType = MediaMessageTypes.FromCacheTag(Usage, Format, entry.Tag);
        Size = media.Size;
        CachedBytes = media.CachedBytes;
        _knownSize = Size;
        _knownCachedBytes = CachedBytes;
        _minimumExpectedSize = MinimumExpectedSize = Math.Max(Size, media.MinimumExpectedSize);
        _verifiedExtent = media.VerifiedExtent ?? new(Size, MinimumExpectedSize);
        _tailLayoutUncertain = TailLayoutUncertain = media.TailLayoutUncertain;
        _inspectionLimited = InspectionLimited = media.InspectionLimited;
        _confirmedRawTail = media.ConfirmedRawTail;
        HasGaps = media.HasGaps;
        HasHeader = media.HasHeader;
        Name = $"{sequence:D6}.{Format.Extension}";
        Id = $"{Source}/{Key}";
        Date = media.LatestUse;
    }

    internal ScanIdentity Scan { get; }
    internal CacheDatabase Database { get; }
    internal IReadOnlyList<string> Versions { get; }
    internal IReadOnlyList<CacheEntry> Entries { get; }
    internal CacheValueSource FirstSource { get; }
    internal CacheKey Key { get; }
    internal long KnownExtent => Volatile.Read(ref _knownSize);
    internal VerifiedStreamExtent VerifiedExtent { get { lock (_observationLock) { return _verifiedExtent; } } }
    internal MediaFormat KnownFormat { get { lock (_observationLock) { return _lastObservation?.Format ?? Format; } } }
    /// <summary>The latest verified preview bytes or availability state. Read results can be older than this revision.</summary>
    public long PreviewContentRevision { get { lock (_observationLock) { return _contentRevision; } } }

    internal bool NeedsContentHash(byte[] signature)
    {
        lock (_observationLock) { return _contentHash is null || !signature.AsSpan().SequenceEqual(_contentSignature); }
    }

    internal bool IsCurrentContent(long size, long cachedBytes, byte[]? signature, string? hash)
    {
        lock (_observationLock)
        {
            return size == _knownSize && cachedBytes == _knownCachedBytes
                && (signature.AsSpan().SequenceEqual(_contentSignature) || hash is not null && hash == _contentHash);
        }
    }
    internal CacheEntry? ConfirmedRawTail => Volatile.Read(ref _confirmedRawTail);

    internal void RememberRawTail(CacheEntry? entry)
    {
        if (entry is not null) { Volatile.Write(ref _confirmedRawTail, entry); }
    }

    internal (RecoveryObservation? Observation, long ContentRevision) RecordRead(long revision, long size, long cachedBytes, long minimumExpectedSize = 0,
        bool tailLayoutUncertain = false, VerifiedStreamRead? stream = null, VerifiedStreamExtent? verifiedExtent = null,
        bool inspectionLimited = false)
    {
        lock (_observationLock)
        {
            // An older read can prove a longer file once existed. Only the newest read
            // can say how many bytes are still available.
            var format = _lastObservation?.Format ?? Format;
            var date = _lastObservation?.Date ?? Date;
            var usage = _lastObservation?.Usage ?? Usage;
            var messageType = _lastObservation?.CacheMessageType ?? CacheMessageType;
            var mediaChanged = false;
            var contentChanged = false;
            var newestRead = revision > _lastRead;
            var sameBytes = stream?.ContentHash is { } hash && hash == _contentHash;
            var matchesCurrent = newestRead || (cachedBytes == _knownCachedBytes
                && (sameBytes || (stream?.ContentSignature).AsSpan().SequenceEqual(_contentSignature)));
            _verifiedExtent = _verifiedExtent.Include(verifiedExtent ?? new(size, Math.Max(size, minimumExpectedSize)));
            if (newestRead)
            {
                _lastRead = revision;
                contentChanged = (cachedBytes == 0) != (_knownCachedBytes == 0);
                if (stream is not null)
                {
                    var newUsage = CacheUsageClassifier.Classify(Key, stream.Tag, IsStream, stream.Format);
                    var newType = MediaMessageTypes.FromCacheTag(newUsage, stream.Format, stream.Tag);
                    var mappingChanged = _contentSignature is not null && !_contentSignature.AsSpan().SequenceEqual(stream.ContentSignature);
                    contentChanged |= mappingChanged && !sameBytes;
                    mediaChanged = format != stream.Format || date != stream.Date || usage != newUsage || messageType != newType;
                    (format, date, usage, messageType) = (stream.Format, stream.Date, newUsage, newType);
                    _contentSignature = stream.ContentSignature;
                    _contentHash = stream.ContentHash ?? (mappingChanged ? null : _contentHash);
                }
                else if (cachedBytes == 0) { _contentSignature = null; _contentHash = null; }
            }
            else
            {
                size = _knownSize;
                minimumExpectedSize = _minimumExpectedSize;
                cachedBytes = _knownCachedBytes;
                tailLayoutUncertain = _tailLayoutUncertain;
                inspectionLimited = _inspectionLimited;
            }
            size = Math.Max(_verifiedExtent.Written, size);
            minimumExpectedSize = Math.Max(Math.Max(size, minimumExpectedSize), _verifiedExtent.Minimum);
            if (contentChanged) { _contentRevision++; }
            var readContentRevision = matchesCurrent ? _contentRevision : -1;
            if (!mediaChanged && !contentChanged && _knownSize == size && _knownCachedBytes == cachedBytes
                && _minimumExpectedSize == minimumExpectedSize && _tailLayoutUncertain == tailLayoutUncertain
                && _inspectionLimited == inspectionLimited) { return (null, readContentRevision); }
            Volatile.Write(ref _knownSize, size);
            Volatile.Write(ref _minimumExpectedSize, minimumExpectedSize);
            _knownCachedBytes = cachedBytes;
            _tailLayoutUncertain = tailLayoutUncertain;
            _inspectionLimited = inspectionLimited;
            _lastObservation = new RecoveryObservation(this, size, cachedBytes, ++_stateRevision)
            {
                Format = format,
                Date = date,
                Usage = usage,
                CacheMessageType = messageType,
                MinimumExpectedSize = minimumExpectedSize,
                TailLayoutUncertain = tailLayoutUncertain,
                InspectionLimited = inspectionLimited,
                ContentRevision = _contentRevision,
            };
            return (_lastObservation, readContentRevision);
        }
    }

    /// <summary>Generated name; the cache does not provide the original filename.</summary>
    public string Name { get; }
    public string Account => Database.Account;
    public string DatabaseName => Database.Name;
    public string Source => Database.ToString();
    public string Id { get; }
    public MediaFormat Format { get; }
    /// <summary>Matching document thumbnails from the same account and data center, largest first.</summary>
    public IReadOnlyList<RecoveryItem> VideoThumbnails { get; internal set; } = [];
    /// <summary>The preferred matching document thumbnail from the scan.</summary>
    public RecoveryItem? VideoThumbnail => VideoThumbnails.Count > 0 ? VideoThumbnails[0] : null;
    /// <summary>Role inferred from recognized cache key namespaces and sticker tags, not from image appearance.</summary>
    public CacheUsage Usage { get; }
    /// <summary>A known profile picture, thumbnail, or album cover.</summary>
    public bool IsAuxiliary => Usage is CacheUsage.ProfilePhoto or CacheUsage.DocumentThumbnail
        or CacheUsage.StickerSetThumbnail or CacheUsage.AudioAlbumCover;
    /// <summary>Message type supported by a known document cache role, its tag, and its format.</summary>
    public MediaMessageType CacheMessageType { get; }
    /// <summary>Known output extent. A stream's true original length may be larger.</summary>
    public long Size { get; }
    public long CachedBytes { get; }
    /// <summary>Minimum original length supported by the scan. A declared tail can exceed the recovered output.</summary>
    public long MinimumExpectedSize { get; }
    public bool TailLayoutUncertain { get; }
    /// <summary>Container headers remaining beyond the inspection limit in the scanned bytes.</summary>
    public bool InspectionLimited { get; }
    public bool IsStream => Database.IsMediaCache;
    public bool HasGaps { get; }
    public bool HasHeader { get; }
    /// <summary>Number of cache values verified for this item during the scan.</summary>
    public int Fragments { get; }
    /// <summary>Estimated cache access time, not message time.</summary>
    public DateTimeOffset Date { get; }
    /// <summary>Estimated cache access time when the cache provides a usable timestamp.</summary>
    public DateTimeOffset? CacheDate => CacheDates.Known(Date);
}

/// <summary>Read-only discovery results. Scanning does not create an output or preview directory.</summary>
public sealed record RecoveryCatalog(IReadOnlyList<RecoveryItem> Items, int Databases,
    int UnreadableValues, int UnknownValues, IReadOnlyList<string> Warnings);

/// <summary>Progress for scanning and selected export.</summary>
public sealed record RecoveryProgress(string Phase, int Completed, int Total, int Files);

/// <summary>Selected export results, including any completed files when cancellation was requested.</summary>
public sealed record RecoveryExport(Extraction.ExtractionReport Report, IReadOnlyList<string> Failures, bool Cancelled)
{
    /// <summary>Live stream gaps found during the export, including streams skipped by the cache filter.</summary>
    public IReadOnlyList<RecoveryGapObservation> GapObservations { get; init; } = [];
}

/// <summary>The known extent and the bytes still cached for a stream found to have gaps.</summary>
public sealed record RecoveryGapObservation(RecoveryItem Item, long Size, long CachedBytes);

/// <summary>The latest verified coverage, media classification and cache date for a catalog item.</summary>
public sealed record RecoveryObservation(RecoveryItem Item, long Size, long CachedBytes, long Revision)
{
    /// <summary>Changes when a read observes different winning bytes or a change in availability.</summary>
    public long ContentRevision { get; init; }
    public MediaFormat Format { get; init; } = Item.Format;
    public DateTimeOffset Date { get; init; } = Item.Date;
    public DateTimeOffset? CacheDate => CacheDates.Known(Date);
    public CacheUsage Usage { get; init; } = Item.Usage;
    public MediaMessageType CacheMessageType { get; init; } = Item.CacheMessageType;
    public long MinimumExpectedSize { get; init; } = Size;
    public bool TailLayoutUncertain { get; init; }
    public bool InspectionLimited { get; init; } = Item.InspectionLimited;
}
