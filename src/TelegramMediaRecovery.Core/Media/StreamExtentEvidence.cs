using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TelegramMediaRecovery.Core.Media;

/// <summary>Observed output extent and minimum original size supported independently of a tentative tail layout.</summary>
internal readonly record struct VerifiedStreamExtent(long Written, long Minimum)
{
    public VerifiedStreamExtent Include(VerifiedStreamExtent other) =>
        new(Math.Max(Written, other.Written), Math.Max(Minimum, other.Minimum));
}

/// <summary>Independent length evidence from the native slice layout and a verified container prefix.</summary>
internal static class StreamExtentEvidence
{
    internal const int PrefixLimit = 4096;

    public static long MinimumFromBodyIndex(int slice, int storedSize, bool valueUnavailable = false)
    {
        if (slice == 0) { return 0; }
        // A part-aligned body is raw in Telegram's 128 KiB mode. In 64Gram's 1 MiB mode it can
        // also be a sparse table: its skipped slot is at least 1 MiB, larger than all table headers
        // and padding combined. Either layout therefore reaches at least this far into the slice.
        var aligned = storedSize is > 0 and <= StreamingLayout.InSlice && storedSize % StreamingLayout.PartSize == 0;
        var length = aligned ? storedSize : 1;
        if (valueUnavailable && storedSize is > 0 and <= StreamingLayout.InSlice + PartMap.MaximumFramingBytes)
        {
            // Native table parts occupy distinct slots. Even a table with the largest framing
            // overhead must reach far enough to hold all of its payload within this slice.
            length = Math.Max(length, storedSize - PartMap.MaximumFramingBytes);
        }
        return Math.Max(StreamingLayout.MaxOnlyInHeader + 1L, StreamingLayout.SliceOffset(slice) + length);
    }

    public static long MinimumFromRiff(ReadOnlySpan<byte> head)
    {
        if (head.Length < 12 || head.Length >= 16 && !IsoMediaProbe.IsFourCc(head.Slice(12, 4))) { return 0; }
        var size = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
        var end = 8L + size;
        if (size < 4 || end > StreamingLayout.MaximumStreamSize) { return 0; }
        // The form header declares an extent even if the first child's length has not survived.
        if (head.Length < 20) { return end; }
        var firstChunk = BinaryPrimitives.ReadUInt32LittleEndian(head[16..]);
        return 12L + firstChunk + (firstChunk & 1) <= size ? end : 0;
    }

}

/// <summary>The native loader accepts a short part only at EOF. Keep its digest across the two cache reads.</summary>
internal sealed record HeaderTail(long End, int Length, byte[] Digest)
{
    public static HeaderTail? Find(SliceLayoutReader.Layout header, ReadOnlySpan<byte> value, long sliceStart, int bodyLength)
    {
        if (bodyLength is <= 0 or > StreamingLayout.InSlice) { return null; }
        var end = sliceStart + bodyLength;
        PartMap.Range? terminal = null;
        foreach (var partSize in StreamingLayout.NativePartSizes)
        {
            if (header.FoldedRawLength % partSize != 0 || FindLastPart(header, end, partSize) is not { } part) { continue; }
            // A complete part in any compatible layout cannot independently establish EOF.
            if (part.Length == partSize || part.Offset < sliceStart) { return null; }
            terminal = part;
        }
        return terminal is { } tail ? new(end, tail.Length, SHA256.HashData(value.Slice(tail.ValueOffset, tail.Length))) : null;
    }

    private static PartMap.Range? FindLastPart(SliceLayoutReader.Layout header, long end, int partSize)
    {
        PartMap.Range? terminal = null;
        for (var index = 0; index < header.MappedPartCount; index++)
        {
            var part = header.Parts[index];
            var partEnd = part.Offset + part.Length;
            if (part.Offset % partSize != 0 || part.Length > partSize || partEnd > end) { return null; }
            if (partEnd == end)
            {
                if (terminal.HasValue) { return null; }
                terminal = part;
            }
            else if (part.Length < partSize) { return null; }
        }
        return terminal;
    }

    public bool Matches(long end, ReadOnlySpan<byte> value) => end == End && value.Length >= Length
        && SHA256.HashData(value[^Length..]).AsSpan().SequenceEqual(Digest);
}
