namespace TelegramMediaRecovery.Core.Media;

/// <summary>Interprets one verified slice and resolves alternate layouts against independent length evidence.</summary>
internal static class SliceLayoutReader
{
    private const long HeaderMapLimit = 1L << 40;

    internal enum Encoding { Contiguous, Table, FoldedTable }

    internal readonly record struct Layout(IReadOnlyList<PartMap.Range> Parts, Encoding Kind, int FoldedRawLength = 0)
    {
        public bool IsContiguous => Kind == Encoding.Contiguous;
        public bool IncludesFirstSlice => Kind == Encoding.FoldedTable;
        // Chunks generated from raw bytes describe output ranges only. They do not identify the writer's part size.
        public int MappedPartCount => IsContiguous ? 0 : Parts.Count - FoldedRawLength / StreamingLayout.PartSize;
    }

    internal readonly record struct Candidates(Layout Preferred, Layout? Alternate = null);
    internal readonly record struct Resolution(Layout Layout, bool RawTailConfirmed = false, VerifiedStreamExtent? CommonExtent = null);

    internal static Candidates Read(ReadOnlyMemory<byte> value, int sliceNumber, bool isLastBody)
    {
        var preferred = ReadDefault(value.Span, sliceNumber);
        if (preferred.IsContiguous)
        {
            if (sliceNumber == 0 && ReadAlignedPreloadHeader(value) is { } preloaded)
            {
                return new(new(preloaded, Encoding.Table));
            }
            if (sliceNumber == 0 || isLastBody)
            {
                return new(preferred, ReadAlignedLargeTable(value.Span, sliceNumber));
            }
        }
        else if (isLastBody && value.Length <= StreamingLayout.InSlice)
        {
            return new(preferred, ReadContiguous(value.Length, StreamingLayout.SliceOffset(sliceNumber)));
        }
        return new(preferred);
    }

    internal static Resolution Resolve(Layout preferred, Layout alternate, ReadOnlyMemory<byte> value,
        bool isHeader, VerifiedStreamExtent extent, long declaredEnd, HeaderTail? headerTail,
        bool previouslyConfirmedRaw, bool sawLargeParts)
    {
        var raw = preferred.IsContiguous ? preferred : alternate;
        var table = preferred.IsContiguous ? alternate : preferred;
        var rawEnd = raw.Parts[^1].Offset + raw.Parts[^1].Length;
        var tableEnd = table.Parts.Max(part => part.Offset + part.Length);
        var canBeRaw = preferred.IsContiguous || rawEnd >= extent.Minimum;
        var canBeTable = !preferred.IsContiguous || tableEnd >= extent.Minimum;
        var rawConfirmed = !isHeader && (previouslyConfirmedRaw || canBeRaw && (headerTail?.Matches(rawEnd, value.Span)
            ?? (!preferred.IsContiguous && TableContradictsExtent(table.Parts, extent.Minimum, declaredEnd == rawEnd))));
        if (rawConfirmed)
        {
            return new(raw, RawTailConfirmed: true);
        }
        if (!canBeRaw || !canBeTable) { return new(preferred); }

        var preferTable = preferred.IsContiguous && (isHeader
            ? IdentifyAlignedMap(value, table.Parts) != MediaFormat.Binary
            : sawLargeParts || HasLargeParts(table.Parts) || extent.Minimum == tableEnd && tableEnd > rawEnd);
        // Only the end shared by both layouts can be carried into a later read.
        var commonEnd = Math.Max(extent.Written, Math.Min(rawEnd, tableEnd));
        return new(preferTable ? table : preferred, CommonExtent: new(commonEnd, Math.Max(commonEnd, extent.Minimum)));
    }

    internal static bool HasLargeParts(IEnumerable<PartMap.Range> parts) =>
        parts.Any(static part => part.Length == StreamingLayout.LargePartSize && part.Offset % StreamingLayout.LargePartSize == 0);

    private static Layout ReadDefault(ReadOnlySpan<byte> value, int sliceNumber)
    {
        var offset = StreamingLayout.SliceOffset(sliceNumber);
        var isHeader = sliceNumber == 0;
        var maxSize = isHeader ? HeaderMapLimit : StreamingLayout.InSlice;
        // An unaligned value can be a table or a raw final slice. Keep a table only after checking its framing.
        if (value.Length % StreamingLayout.PartSize != 0 && PartMap.TryReadRanges(value, maxSize, out var parts, out var consumed))
        {
            if (AtSerializationEnd(value, consumed, maxSize, parts))
            {
                return new(AtFileOffsets(parts, offset), Encoding.Table);
            }
            if (isHeader && AppendFirstSlice(value, consumed, parts) is { } folded) { return folded; }
        }
        return ReadContiguous(value.Length, offset);
    }

    private static Layout? AppendFirstSlice(ReadOnlySpan<byte> value, int consumed, List<PartMap.Range> header)
    {
        var remaining = value[consumed..];
        if (PartMap.TryReadRanges(remaining, StreamingLayout.InSlice, out var included, out var read, allowEmpty: true)
            && AtSerializationEnd(value, consumed + read, HeaderMapLimit, header, included))
        {
            header.AddRange(included.Select(part => part with { ValueOffset = part.ValueOffset + consumed }));
            return new(header, Encoding.FoldedTable);
        }
        // A folded raw first slice consists of full parts because a good header implies a file larger than 10 MiB.
        if (remaining.Length > StreamingLayout.InSlice || remaining.Length % StreamingLayout.PartSize != 0) { return null; }
        return AppendRawFirstSlice(header, consumed, remaining.Length);
    }

    private static Layout AppendRawFirstSlice(List<PartMap.Range> header, int consumed, int length)
    {
        header.AddRange(ReadContiguous(length, 0, consumed).Parts);
        return new(header, Encoding.FoldedTable, length);
    }

    private static List<PartMap.Range>? ReadAlignedPreloadHeader(ReadOnlyMemory<byte> value)
    {
        // VideoPreload writes a table even for consecutive parts.
        if (value.Length % StreamingLayout.PartSize != 0
            || !PartMap.TryReadRanges(value.Span, StreamingLayout.MaximumStreamSize, out var parts, out var consumed)
            || consumed != value.Length) { return null; }

        foreach (var partSize in StreamingLayout.NativePartSizes)
        {
            if (IsContiguousPreload(parts, partSize))
            {
                return IdentifyAlignedMap(value, parts).Kind is MediaKind.Video or MediaKind.Audio ? parts : null;
            }
        }
        return null;
    }

    private static bool IsContiguousPreload(IReadOnlyList<PartMap.Range> parts, int partSize)
    {
        var previousValueEnd = sizeof(uint);
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            if (part.Offset != (long)index * partSize || part.ValueOffset != previousValueEnd + 2 * sizeof(uint)
                || part.Length > partSize || index < parts.Count - 1 && part.Length != partSize) { return false; }
            previousValueEnd = part.ValueOffset + part.Length;
        }
        return true;
    }

    private static Layout? ReadAlignedLargeTable(ReadOnlySpan<byte> value, int sliceNumber)
    {
        const int partSize = StreamingLayout.LargePartSize;
        if (value.Length % StreamingLayout.PartSize != 0 || value.Length % partSize == 0) { return null; }
        var isHeader = sliceNumber == 0;
        var maximum = isHeader ? StreamingLayout.MaximumStreamSize : StreamingLayout.InSlice;
        if (!PartMap.TryReadRanges(value, maximum, out var parts, out var consumed)
            || !IsNativePartMap(parts, partSize, out var gap) || parts[^1].Length == partSize) { return null; }

        if (consumed == value.Length)
        {
            // Consecutive parts from offset zero are serialized raw.
            return gap ? new(AtFileOffsets(parts, StreamingLayout.SliceOffset(sliceNumber)), Encoding.Table) : null;
        }

        var end = parts[^1].Offset + parts[^1].Length;
        if (!isHeader || end <= StreamingLayout.MaxOnlyInHeader) { return null; }
        var remaining = value[consumed..];
        // As with a folded table, require complete 1 MiB parts disjoint from the header map.
        if (remaining.Length <= StreamingLayout.InSlice && remaining.Length % partSize == 0 && parts[0].Offset >= remaining.Length)
        {
            return AppendRawFirstSlice(parts, consumed, remaining.Length);
        }
        if (!PartMap.TryReadRanges(remaining, StreamingLayout.InSlice, out var included, out var extra, allowEmpty: true)
            || consumed + extra != value.Length || !IsNativePartMap(included, partSize, out _)
            || included.Any(part => part.Length != partSize || parts.Any(header => header.Offset == part.Offset))) { return null; }
        parts.AddRange(included.Select(part => part with { ValueOffset = part.ValueOffset + consumed }));
        return new(parts, Encoding.FoldedTable);
    }

    private static bool TableContradictsExtent(IReadOnlyList<PartMap.Range> parts, long minimumEnd, bool rawEndsAtContainerBoundary)
    {
        var last = parts[^1];
        var fitsNativeLayout = false;
        foreach (var partSize in StreamingLayout.NativePartSizes)
        {
            if (!IsNativePartMap(parts, partSize, out _)) { continue; }
            fitsNativeLayout = true;
            // The last part proves EOF only when it is short in every matching layout.
            if (last.Length == partSize) { return false; }
        }
        return fitsNativeLayout ? last.Offset + last.Length < minimumEnd : rawEndsAtContainerBoundary;
    }

    private static bool IsNativePartMap(IReadOnlyList<PartMap.Range> parts, int partSize, out bool gap)
    {
        gap = false;
        long end = 0;
        var valueEnd = 0;
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            if (part.Offset % partSize != 0 || part.Offset < end || part.ValueOffset < valueEnd
                || part.Length > partSize || (part.Length < partSize && index != parts.Count - 1)) { return false; }
            gap |= part.Offset > end;
            end = part.Offset + part.Length;
            valueEnd = part.ValueOffset + part.Length;
        }
        return true;
    }

    private static MediaFormat IdentifyAlignedMap(ReadOnlyMemory<byte> value, IReadOnlyList<PartMap.Range> parts)
    {
        var ordered = parts.OrderBy(part => part.Offset).ToArray();
        var first = ordered[0];
        if (first.Offset != 0 || MediaSniffer.DetectPrefix(value.Span) != MediaFormat.Binary) { return MediaFormat.Binary; }
        var prefix = value.Span.Slice(first.ValueOffset, first.Length);
        return MediaSniffer.InspectStream(prefix, ReadMappedHeader).Format;

        int ReadMappedHeader(long offset, Span<byte> destination)
        {
            var read = 0;
            foreach (var part in ordered)
            {
                var relative = offset - part.Offset;
                if (relative < 0 || read == destination.Length) { break; }
                if (relative >= part.Length) { continue; }
                var length = Math.Min(destination.Length - read, part.Length - (int)relative);
                value.Span.Slice(part.ValueOffset + (int)relative, length).CopyTo(destination[read..]);
                read += length;
                offset += length;
            }
            return read;
        }
    }

    private static bool AtSerializationEnd(ReadOnlySpan<byte> value, int consumed, long maximumSize,
        List<PartMap.Range> parts, List<PartMap.Range>? included = null)
    {
        // serializeAndUnloadSlice can pad past a part boundary and the original slice size.
        var tail = value[consumed..];
        if (tail.IsEmpty) { return true; }
        if (tail.Length > PartMap.MaximumPaddingBytes || tail.ContainsAnyExcept((byte)0)) { return false; }
        var usedOriginalSize = false;
        var minimumSize = parts.Max(part => part.Offset + part.Length);
        if (included is { Count: > 0 }) { minimumSize = Math.Max(minimumSize, included.Max(part => part.Offset + part.Length)); }
        for (var length = consumed; length < value.Length; length++)
        {
            if (length % StreamingLayout.PartSize == 0) { continue; }
            if (usedOriginalSize || length < minimumSize || length > maximumSize) { return false; }
            usedOriginalSize = true;
        }
        return true;
    }

    private static Layout ReadContiguous(int length, long fileOffset, int valueOffset = 0)
    {
        var ranges = new List<PartMap.Range>();
        for (var index = 0; index < length; index += StreamingLayout.PartSize)
        {
            ranges.Add(new(fileOffset + index, Math.Min(StreamingLayout.PartSize, length - index), valueOffset + index));
        }
        return new(ranges, Encoding.Contiguous);
    }

    private static List<PartMap.Range> AtFileOffsets(List<PartMap.Range> parts, long fileOffset)
    {
        if (fileOffset == 0) { return parts; }
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            parts[index] = part with { Offset = part.Offset + fileOffset };
        }
        return parts;
    }
}
