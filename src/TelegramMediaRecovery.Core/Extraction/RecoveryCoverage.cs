using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Extraction;

/// <summary>A byte range in the reconstructed layout, with a zero-based offset and a length.</summary>
public readonly record struct RecoveryByteRange(long Offset, long Length)
{
    internal long End => Offset + Length;
}

/// <summary>Byte coverage observed during this export attempt, independent of whether a file was written.</summary>
public sealed record RecoveryCoverage(
    long MinimumExpectedSize,
    double Coverage,
    bool OriginalLengthUnknown,
    bool TailLayoutUncertain,
    bool InspectionLimited,
    IReadOnlyList<RecoveryByteRange> CachedRanges,
    IReadOnlyList<RecoveryByteRange> MissingRanges,
    IReadOnlyList<RecoveryByteRange> UnverifiedRanges)
{
    internal RecoveryEvidence Evidence => new(MinimumExpectedSize, CachedRanges, MissingRanges.Count > 0,
        OriginalLengthUnknown, TailLayoutUncertain, InspectionLimited);

    internal static RecoveryCoverage ForIndexedValue(long size) => new(size, 1, OriginalLengthUnknown: false,
        TailLayoutUncertain: false, InspectionLimited: false, Between(0, size), [], []);

    internal static RecoveryCoverage ForOrphan(long size, long verifiedLength, long minimumExpectedSize, bool inspectionLimited) =>
        new(minimumExpectedSize, (double)verifiedLength / minimumExpectedSize, OriginalLengthUnknown: true,
            TailLayoutUncertain: false, inspectionLimited, Between(0, verifiedLength),
            Between(size, minimumExpectedSize), Between(verifiedLength, size));

    internal static RecoveryCoverage? ForStream(StreamedFilePlan plan, long minimumExpectedSize = 0)
    {
        var minimum = Math.Max(plan.MinimumExpectedSize, minimumExpectedSize);
        if (minimum == 0) { return null; }
        var cached = new List<RecoveryByteRange>();
        var missing = new List<RecoveryByteRange>();
        long end = 0;
        // The plan has already resolved overlaps. Merge consecutive parts and record the holes.
        foreach (var part in plan.Ranges)
        {
            if (part.Offset > end) { missing.Add(new(end, part.Offset - end)); }
            if (part.Offset == end && cached.Count > 0)
            {
                var previous = cached[^1];
                cached[^1] = new(previous.Offset, part.End - previous.Offset);
            }
            else { cached.Add(new(part.Offset, part.Length)); }
            end = part.End;
        }
        if (end < minimum) { missing.Add(new(end, minimum - end)); }

        return new(minimum, (double)plan.CachedBytes / minimum, OriginalLengthUnknown: true,
            plan.TailLayoutUncertain, plan.InspectionLimited, cached.AsReadOnly(), missing.AsReadOnly(), []);
    }

    private static IReadOnlyList<RecoveryByteRange> Between(long start, long end) =>
        end > start ? [new(start, end - start)] : [];
}

// The digest establishes the written bytes. Only their verified ranges establish recovery coverage.
internal readonly record struct RecoveryEvidence(long MinimumExpectedSize, IReadOnlyList<RecoveryByteRange> CachedRanges,
    bool IsPartial, bool OriginalLengthUnknown, bool TailLayoutUncertain, bool InspectionLimited)
{
    public bool Covers(RecoveryEvidence required)
    {
        if (MinimumExpectedSize < required.MinimumExpectedSize
            || IsPartial && !required.IsPartial
            || OriginalLengthUnknown && !required.OriginalLengthUnknown
            || TailLayoutUncertain && !required.TailLayoutUncertain
            || InspectionLimited && !required.InspectionLimited)
        {
            return false;
        }

        var index = 0;
        foreach (var range in required.CachedRanges)
        {
            while (index < CachedRanges.Count && CachedRanges[index].End <= range.Offset) { index++; }
            if (index == CachedRanges.Count || CachedRanges[index].Offset > range.Offset || CachedRanges[index].End < range.End)
            {
                return false;
            }
        }
        return true;
    }
}
