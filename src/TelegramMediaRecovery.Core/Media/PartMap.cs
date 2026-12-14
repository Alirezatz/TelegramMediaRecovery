using System.Buffers.Binary;

namespace TelegramMediaRecovery.Core.Media;

/// <summary>
/// The "complex serialization" of a partially downloaded slice or of a file
/// header: a little list of already-fetched parts.
/// </summary>
/// <remarks>
/// Reference: <c>media_streaming_reader.cpp</c> &rarr;
/// <c>SerializeComplexPartsMap()</c> and <c>ParseComplexCachedMap()</c>:
/// <code>
/// uint32 count
/// repeat count times:
///     uint32 offset        // part-aligned, relative to the slice (header: to the file)
///     uint32 size
///     byte   data[size]
/// </code>
/// The count is bounded by <c>kMaxOnlyInHeader / kPartSize = 80</c> and every
/// <c>(offset, size)</c> pair must fit inside <c>maxSize</c>, which is how a
/// corrupt value is rejected instead of producing a gigabyte of garbage.
/// </remarks>
public sealed class PartMap
{
    private const int MaximumPartCount = StreamingLayout.MaxOnlyInHeader / StreamingLayout.PartSize;
    internal const int MaximumPaddingBytes = 2;
    internal const int MaximumFramingBytes = sizeof(uint) + MaximumPartCount * (2 * sizeof(uint)) + MaximumPaddingBytes;
    private readonly IReadOnlyList<PartExtent>? _combinedExtents;

    /// <summary>A cached part's output extent and offset inside its source value, without retaining bytes.</summary>
    public readonly record struct Range(long Offset, int Length, int ValueOffset);
    /// <summary>A part of the reconstructed file.</summary>
    /// <param name="Offset">File-absolute offset of the part.</param>
    /// <param name="Length">Length in bytes.</param>
    /// <param name="Data">The bytes themselves.</param>
    public readonly record struct Part(long Offset, int Length, ReadOnlyMemory<byte> Data);

    private readonly record struct PartExtent(Part Part, long OriginOffset, int OriginLength) : IStreamExtent<PartExtent>
    {
        public long Offset => Part.Offset;
        public long End => checked(Part.Offset + Part.Length);

        public PartExtent Slice(long start, long end)
        {
            var length = checked((int)(end - start));
            var offset = checked((int)(start - Part.Offset));
            return this with { Part = new(start, length, Part.Data.Slice(offset, length)) };
        }
    }

    private PartMap(List<Part> parts, int consumed, IReadOnlyList<PartExtent>? combinedExtents = null)
    {
        Parts = parts;
        Consumed = consumed;
        _combinedExtents = combinedExtents;
    }

    /// <summary>Builds a map from an explicit part list (used when merging maps).</summary>
    public static PartMap Create(IEnumerable<Part> parts, int consumed) => new([.. parts], consumed);

    /// <summary>
    /// Merges a header and a folded-in slice using recovery's overlap priorities.
    /// Earlier parts keep shared bytes. Parts at the same offset prefer the longer one.
    /// </summary>
    public static PartMap Combine(PartMap first, PartMap? second)
    {
        if (second is null)
        {
            return first;
        }

        var merged = new StreamExtentMap<PartExtent>();
        foreach (var part in first.Extents) { merged.Add(part); }
        foreach (var part in second.Extents) { merged.Add(part); }
        return new(merged.Ranges.Select(static range => range.Part).ToList(),
            first.Consumed + second.Consumed, merged.Ranges);
    }

    // A clipped part keeps its original priority if the result is merged again.
    private IEnumerable<PartExtent> Extents =>
        _combinedExtents ?? Parts.Select(static part => new PartExtent(part, part.Offset, part.Length));

    /// <summary>Appends raw bytes at <paramref name="fileOffset"/> and merges them in.</summary>
    public static PartMap CombineWithRaw(PartMap first, ReadOnlySpan<byte> raw, long fileOffset) =>
        Combine(first, FromContiguous(raw, fileOffset));

    /// <summary>The parts in this map. Combined maps contain sorted, non-overlapping ranges.</summary>
    public IReadOnlyList<Part> Parts { get; }

    /// <summary>Number of bytes of the source value this map covers.</summary>
    public int Consumed { get; }

    /// <summary>Sum of the part lengths.</summary>
    public long TotalBytes => Parts.Sum(p => (long)p.Length);

    /// <summary>Offsets of the parts, used by <see cref="StreamingLayout.ComputeIsGoodHeader"/>.</summary>
    public IEnumerable<long> Offsets => Parts.Select(p => p.Offset);

    /// <summary>An empty map.</summary>
    public static PartMap Empty { get; } = new([], 0);

    /// <summary>
    /// Tries to parse a complex map from <paramref name="data"/>.
    /// </summary>
    /// <param name="data">The decrypted cached value.</param>
    /// <param name="maxSize">
    /// Upper bound for offsets and lengths. Pass the file size for a header and
    /// <see cref="StreamingLayout.InSlice"/> for an ordinary slice.
    /// </param>
    /// <param name="map">The parsed map when the method returns <c>true</c>.</param>
    /// <returns><c>false</c> when the value is not a well-formed map.</returns>
    public static bool TryParse(ReadOnlySpan<byte> data, long maxSize, out PartMap map)
    {
        map = Empty;
        if (!TryReadRanges(data, maxSize, out var ranges, out var consumed)) { return false; }
        var parts = new List<Part>(ranges.Count);
        foreach (var part in ranges) { parts.Add(new Part(part.Offset, part.Length, data.Slice(part.ValueOffset, part.Length).ToArray())); }
        map = new PartMap(parts, consumed);
        return true;
    }

    internal static bool TryReadRanges(ReadOnlySpan<byte> data, long maxSize, out List<Range> ranges, out int consumed,
        bool allowEmpty = false)
    {
        ranges = [];
        consumed = 0;

        if (data.Length < 4)
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if ((!allowEmpty && count == 0) || count > MaximumPartCount)
        {
            return false;
        }

        var parts = new List<Range>((int)count);
        var offset = 4;

        for (var i = 0; i < count; i++)
        {
            if (offset + 8 > data.Length)
            {
                return false;
            }

            var partOffset = (long)BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            offset += 4;
            var partSize = BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
            offset += 4;

            if (partSize <= 0
                || partOffset < 0
                || partOffset >= maxSize
                || partSize > maxSize
                || partOffset + (long)partSize > maxSize
                || partSize > data.Length - offset)
            {
                return false;
            }

            parts.Add(new Range(partOffset, partSize, offset));
            offset += partSize;
        }

        parts.Sort(static (left, right) => left.Offset.CompareTo(right.Offset));
        ranges = parts;
        consumed = offset;
        return true;
    }

    /// <summary>
    /// Splits a contiguously serialised value into part-aligned chunks, mirroring
    /// the loop in <c>ParseCachedMap()</c>.
    /// </summary>
    public static PartMap FromContiguous(ReadOnlySpan<byte> data, long fileOffset)
    {
        var parts = new List<Part>();
        for (var offset = 0; offset < data.Length; offset += StreamingLayout.PartSize)
        {
            var length = Math.Min(StreamingLayout.PartSize, data.Length - offset);
            parts.Add(new Part(
                fileOffset + offset,
                length,
                data.Slice(offset, length).ToArray()));
        }

        return new PartMap(parts, data.Length);
    }
}
