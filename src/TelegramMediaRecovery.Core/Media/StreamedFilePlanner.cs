using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Crypto;

namespace TelegramMediaRecovery.Core.Media;

/// <summary>Groups full file identities and inspects one source value at a time.</summary>
public static class StreamedFilePlanner
{
    internal delegate bool ReadWrittenRange(long offset, Span<byte> destination);
    internal readonly record struct Staging(Func<StreamedPart, ReadOnlyMemory<byte>, bool> Write, ReadWrittenRange Read);

    public static IReadOnlyList<IGrouping<CacheKey, CacheEntry>> GroupByFile(IEnumerable<CacheEntry> entries) => entries
        .Where(e => e.Key.IsValid).GroupBy(e => BaseKey(e.Key)).ToList();

    /// <summary>
    /// Checks each callback result against the indexed size and XXH32 on every read.
    /// Unavailable or invalid values are skipped during planning. Reopening a lost fragment fails.
    /// </summary>
    public static StreamedFilePlan BuildPlan(IEnumerable<CacheEntry> group, Func<CacheEntry, ReadOnlyMemory<byte>?> readValue)
    {
        return BuildVerifiedPlan(group, OpenVerified);

        CacheValueLease? OpenVerified(CacheEntry entry)
        {
            if (readValue(entry) is not { } bytes || bytes.IsEmpty || bytes.Length != entry.Size
                || XxHash32.Compute(bytes.Span) != entry.Checksum) { return null; }
            return new CacheValueLease(bytes);
        }
    }

    internal static StreamedFilePlan BuildVerifiedPlan(IEnumerable<CacheEntry> group, Func<CacheEntry, CacheValueLease?> open,
        Staging? staging = null, CancellationToken cancellationToken = default,
        CacheEntry? priorRawTail = null, long priorMinimum = 0)
    {
        var ordered = group.OrderBy(e => e.Key.Low).ToArray();
        if (ordered.Length == 0) { throw new ArgumentException("A streamed file needs at least one entry.", nameof(group)); }
        var baseKey = BaseKey(ordered[0].Key);
        var lastEntry = ordered.Last(entry => BaseKey(entry.Key) == baseKey);
        var lastSlice = (int)(lastEntry.Key.Low - baseKey.Low);
        var lastSliceStart = StreamingLayout.SliceOffset(lastSlice);
        var layoutMinimum = Math.Max(priorMinimum, StreamExtentEvidence.MinimumFromBodyIndex(lastSlice, lastEntry.Size));
        var unavailableTailMinimum = 0L;
        HeaderTail? headerTail = null;
        CacheEntry? confirmedRawTail = null;
        VerifiedStreamExtent? ambiguousExtent = null;
        var fragments = new List<SliceFragment>();
        var extents = new StreamExtentMap<StreamedPart>();
        using var headers = new StreamHeaderProbe(extents, staging?.Read, cancellationToken);
        var looksLikeHeaderMap = false;
        var sawLargeParts = false;
        MediaInspection? media = null;
        foreach (var entry in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var delta = entry.Key.Low - baseKey.Low;
            if (entry.Key.High != baseKey.High || delta > StreamingLayout.MaxSlices) { continue; }
            var isLastEntry = ReferenceEquals(entry, lastEntry);
            var value = open(entry);
            if (value is null)
            {
                if (isLastEntry)
                {
                    unavailableTailMinimum = StreamExtentEvidence.MinimumFromBodyIndex(lastSlice, entry.Size, valueUnavailable: true);
                }
                continue;
            }
            try
            {
                if (value.Memory.IsEmpty) { continue; }
                var sliceNumber = (int)delta;
                var isHeader = sliceNumber == 0;
                var candidates = SliceLayoutReader.Read(value.Memory, sliceNumber, !isHeader && isLastEntry);
                var layout = candidates.Preferred;
                if (candidates.Alternate is { } alternate)
                {
                    var previousEnd = extents.Ranges.Count == 0 ? 0 : extents.Ranges[^1].End;
                    var declaredEnd = (media ?? headers.Inspect()).MinimumSize;
                    var extent = new VerifiedStreamExtent(previousEnd, Math.Max(Math.Max(previousEnd, layoutMinimum), declaredEnd));
                    var resolved = SliceLayoutReader.Resolve(layout, alternate, value.Memory, isHeader, extent,
                        declaredEnd, headerTail, ReferenceEquals(priorRawTail, entry), sawLargeParts);
                    layout = resolved.Layout;
                    if (resolved.RawTailConfirmed) { confirmedRawTail = entry; }
                    if (isLastEntry) { ambiguousExtent = resolved.CommonExtent; }
                }
                if (layout.IncludesFirstSlice) { layoutMinimum = Math.Max(layoutMinimum, StreamingLayout.MaxOnlyInHeader + 1L); }
                var parts = layout.Parts;
                var headerMap = isHeader && !layout.IsContiguous;
                var hasLargeParts = !layout.IsContiguous && SliceLayoutReader.HasLargeParts(parts);
                if (headerMap && lastSlice > 0)
                {
                    headerTail = HeaderTail.Find(layout, value.Memory.Span, lastSliceStart, lastEntry.Size);
                }
                looksLikeHeaderMap |= headerMap;
                sawLargeParts |= hasLargeParts;
                var fragment = new SliceFragment(value.SourceOf(entry), sliceNumber, parts, layout.IsContiguous, open);
                fragments.Add(fragment);
                var needsLiveInspection = false;
                var sourceBytes = value.Memory;
                Func<StreamedPart, StreamedPart> acceptRange = AcceptRange;
                foreach (var part in parts)
                {
                    var candidate = new StreamedPart(fragment, part.Offset, part.Length, part.ValueOffset, part.Offset, part.Length);
                    extents.Add(candidate, acceptRange);
                }
                // A header map can contain distant parts that later body slices make reachable.
                // Sample unstaged body bytes while their verified source value is still available.
                media = isLastEntry || (needsLiveInspection && MediaSniffer.CanFollowHeaders(headers.Prefix.Span))
                    ? headers.Inspect(fragment, value.Memory) : null;
                if (headerMap && lastSlice > 0 && needsLiveInspection && headers.TryKeepHeader(fragment, value)) { value = null; }

                StreamedPart AcceptRange(StreamedPart range)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytes = sourceBytes.Slice(range.ValueOffset, range.Length);
                    headers.Include(range, bytes.Span);
                    var staged = staging?.Write(range, bytes) == true;
                    needsLiveInspection |= !staged && range.End > StreamExtentEvidence.PrefixLimit;
                    return range with { IsStaged = staged };
                }
            }
            finally { value?.Dispose(); }
        }
        var ranges = extents.Ranges.ToArray();
        var prefix = headers.Prefix;
        var fileSize = ranges.Length == 0 ? 0 : ranges[^1].End;
        var inspection = media ?? headers.Inspect();
        var verifiedMinimum = Math.Max(layoutMinimum, inspection.MinimumSize);
        // If the value returns, its actual layout can replace the estimate from its serialized size.
        var minimumExpectedSize = Math.Max(verifiedMinimum, unavailableTailMinimum);
        return new StreamedFilePlan(baseKey, fragments, ranges, fileSize,
            minimumExpectedSize, ambiguousExtent.HasValue, fragments.Any(f => f.IsHeader), looksLikeHeaderMap, prefix,
            inspection.Format,
            ambiguousExtent ?? new(fileSize, Math.Max(fileSize, verifiedMinimum)))
        {
            ConfirmedRawTail = confirmedRawTail,
            InspectionLimited = inspection.InspectionLimited,
            IsProvisionalFormat = inspection.IsProvisionalFormat,
        };
    }

    internal static CacheKey BaseKey(CacheKey key) => new(key.High, key.Low & ~0x1FFUL);
}
