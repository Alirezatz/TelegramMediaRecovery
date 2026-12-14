using TelegramMediaRecovery.Core.Cache;

namespace TelegramMediaRecovery.Core.Media;

/// <summary>One verified cached value. Only offsets and source references are retained.</summary>
public sealed class SliceFragment
{
    private readonly Func<CacheEntry, CacheValueLease?> _open;
    internal SliceFragment(CacheValueSource source, int sliceNumber, IReadOnlyList<PartMap.Range> parts,
        bool isContiguous, Func<CacheEntry, CacheValueLease?> open)
    {
        Source = source;
        SliceNumber = sliceNumber;
        Parts = parts;
        IsContiguous = isContiguous;
        _open = open;
    }
    internal CacheValueSource Source { get; }
    public CacheEntry Entry => Source.Entry;
    public int SliceNumber { get; }
    public IReadOnlyList<PartMap.Range> Parts { get; }
    public bool IsContiguous { get; }
    public bool IsHeader => SliceNumber == 0;
    internal CacheValueLease? TryOpen() => _open(Entry);
    internal CacheValueLease Open() => TryOpen()
        ?? throw new InvalidDataException("A cached fragment changed. Scan the data source again.");

    /// <summary>Compatibility accessor that explicitly materializes this value. Use Parts for metadata.</summary>
    public PartMap Map
    {
        get
        {
            using var value = Open();
            var bytes = value.Memory.ToArray();
            return PartMap.Create(Parts.Select(p => new PartMap.Part(p.Offset, p.Length, bytes.AsMemory(p.ValueOffset, p.Length))), bytes.Length);
        }
    }
}

/// <summary>A non-overlapping output range pointing into one source value.</summary>
public readonly record struct StreamedPart(SliceFragment Fragment, long Offset, int Length, int ValueOffset,
    long OriginOffset, int OriginLength) : IStreamExtent<StreamedPart>
{
    public long End => Offset + Length;
    internal bool IsStaged { get; init; }
    StreamedPart IStreamExtent<StreamedPart>.Slice(long start, long end) => this with
    {
        Offset = start,
        Length = checked((int)(end - start)),
        ValueOffset = ValueOffset + checked((int)(start - Offset)),
    };
}

/// <summary>A small metadata plan. Media bytes are read only while scanning or writing a fragment.</summary>
public sealed class StreamedFilePlan
{
    internal StreamedFilePlan(CacheKey baseKey, IReadOnlyList<SliceFragment> fragments, IReadOnlyList<StreamedPart> ranges,
        long fileSize, long minimumExpectedSize, bool tailLayoutUncertain, bool hasHeader, bool looksLikeHeaderMap,
        ReadOnlyMemory<byte> head, MediaFormat format, VerifiedStreamExtent verifiedExtent)
    {
        BaseKey = baseKey;
        Fragments = fragments;
        Ranges = ranges;
        FileSize = fileSize;
        MinimumExpectedSize = Math.Max(fileSize, minimumExpectedSize);
        VerifiedExtent = verifiedExtent;
        TailLayoutUncertain = tailLayoutUncertain;
        CachedBytes = ranges.Sum(p => (long)p.Length);
        LatestUse = fragments.Count == 0 ? default : fragments.Max(fragment => fragment.Entry.EstimatedLastUse);
        HasHeader = hasHeader;
        LooksLikeHeaderMap = looksLikeHeaderMap;
        Head = head;
        Format = format;
    }
    public CacheKey BaseKey { get; }
    public IReadOnlyList<SliceFragment> Fragments { get; }
    public IReadOnlyList<StreamedPart> Ranges { get; }
    /// <summary>The fragment that supplied the first recovered byte in output order.</summary>
    internal CacheValueSource FirstSource => Ranges[0].Fragment.Source;
    // A fully overlapped fragment still contributes its timestamp and evidence about the original length.
    internal bool UsesFallbackIndex => Fragments.Any(fragment => fragment.Entry.FromFallbackIndex);
    internal DateTimeOffset LatestUse { get; }
    public ReadOnlyMemory<byte> Head { get; }
    internal MediaFormat Format { get; }
    public long FileSize { get; }
    /// <summary>Minimum length for the selected layout, including independent index and container bounds.</summary>
    public long MinimumExpectedSize { get; }
    /// <summary>A final cache value admits multiple layouts without conclusive evidence to resolve them.</summary>
    public bool TailLayoutUncertain { get; }
    internal CacheEntry? ConfirmedRawTail { get; init; }
    internal VerifiedStreamExtent VerifiedExtent { get; }
    public long CachedBytes { get; }
    public bool HasHeader { get; }
    public bool LooksLikeHeaderMap { get; }
    public double Coverage => MinimumExpectedSize == 0 ? 0 : (double)CachedBytes / MinimumExpectedSize;
    public bool HasGaps => CachedBytes < MinimumExpectedSize;
    internal bool InspectionLimited { get; init; }
    internal bool IsProvisionalFormat { get; init; }
    public StreamedFilePlan WithMinimumSize(long minimumSize) => WithPriorExtent(minimumSize, 0);

    internal StreamedFilePlan WithPriorExtent(long writtenExtent, long expectedSize) =>
        writtenExtent <= VerifiedExtent.Written && expectedSize <= VerifiedExtent.Minimum ? this
            : new StreamedFilePlan(BaseKey, Fragments, Ranges, Math.Max(FileSize, writtenExtent), Math.Max(MinimumExpectedSize, expectedSize),
                TailLayoutUncertain, HasHeader, LooksLikeHeaderMap, Head, Format,
                VerifiedExtent.Include(new(writtenExtent, Math.Max(writtenExtent, expectedSize))))
            { ConfirmedRawTail = this.ConfirmedRawTail, InspectionLimited = this.InspectionLimited, IsProvisionalFormat = this.IsProvisionalFormat };

    /// <summary>Explicitly materializes all parts for callers that need bytes. Recovery uses Ranges instead.</summary>
    public IReadOnlyList<PartMap.Part> AllParts()
    {
        var result = new List<PartMap.Part>(Ranges.Count);
        foreach (var group in Ranges.GroupBy(p => p.Fragment))
        {
            using var value = group.Key.Open();
            var bytes = value.Memory.ToArray();
            foreach (var part in group) { result.Add(new PartMap.Part(part.Offset, part.Length, bytes.AsMemory(part.ValueOffset, part.Length))); }
        }
        result.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        return result;
    }
    public override string ToString() => $"{BaseKey}: {CachedBytes}/{FileSize} bytes ({Coverage:P1}) in {Fragments.Count} fragments";
}
