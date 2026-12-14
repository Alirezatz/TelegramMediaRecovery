namespace TelegramMediaRecovery.Core.Media;

/// <summary>Identifies WebM and Matroska and follows verified EBML document boundaries.</summary>
internal static class EbmlMediaProbe
{
    internal const int MaximumElements = 32;
    private const uint HeaderId = 0x1A45DFA3;
    private const uint SegmentId = 0x18538067;
    private const uint DocTypeId = 0x4282;
    private const uint VoidId = 0xEC;
    private static readonly MediaFormat Webm = new("webm", MediaKind.Video, "video/webm");
    private static readonly MediaFormat Mkv = new("mkv", MediaKind.Video, "video/x-matroska");
    private static ReadOnlySpan<byte> Signature => [(byte)0x1A, 0x45, (byte)0xDF, (byte)0xA3];

    private readonly record struct Element(ulong Id, long PayloadOffset, long? End, bool UnknownSize)
    {
        public bool IsHeaderPrefix { get; init; }
    }

    public static bool CanStart(ReadOnlySpan<byte> prefix) => prefix.StartsWith(Signature);

    // RFC 8794 §§6, 9, 11.3.2 and RFC 9559 §4.5: a stream can contain several
    // EBML documents. Each has a header and a root Segment, with optional Void elements.
    public static MediaInspection Inspect(ReadOnlySpan<byte> bytes, ReadMediaHeader? read, MediaFormat? confirmedFormat, bool measureExtent)
    {
        if (!measureExtent) { return new(Detect(bytes) ?? Mkv, 0, false); }
        var reader = new MediaHeaderReader(bytes, read);
        if (ReadElement(reader, 0) is not { End: { } offset } header) { return Result(0, true); }
        // The format from a larger contiguous sample is already backed by verified bytes.
        confirmedFormat ??= InspectDocumentType(reader, header.PayloadOffset, offset);
        if (confirmedFormat == MediaFormat.Binary) { return Result(0, false); }
        var inspectionLimited = confirmedFormat is null;
        var expected = SegmentId;
        for (var index = 0; ; index++)
        {
            var element = ReadElement(reader, offset);
            if (element.Id != expected && element.Id != VoidId)
            {
                return Result(offset, inspectionLimited || expected == SegmentId || element.IsHeaderPrefix);
            }
            if (index == MaximumElements)
            {
                // Retain the last verified bound. A new document still needs a matching DocType.
                var minimum = element.Id == HeaderId ? offset : element.End ?? element.PayloadOffset;
                return Result(minimum, true);
            }

            if (element.End is not { } end)
            {
                return Result(element.PayloadOffset, inspectionLimited || element.Id != SegmentId || !element.UnknownSize);
            }
            if (element.Id == HeaderId)
            {
                var documentFormat = InspectDocumentType(reader, element.PayloadOffset, end);
                if (confirmedFormat is null || documentFormat is null) { return Result(offset, true); }
                if (documentFormat != confirmedFormat) { return Result(offset, inspectionLimited); }
                expected = SegmentId;
            }
            else if (element.Id == SegmentId) { expected = HeaderId; }
            offset = end;
        }

        // A missing Segment can limit inspection even when the first DocType was conclusive.
        MediaInspection Result(long minimumSize, bool limited) =>
            new(confirmedFormat ?? Mkv, minimumSize, limited) { IsProvisionalFormat = confirmedFormat is null };
    }

    // Only the immediate DocType child of a document header establishes its type.
    private static MediaFormat? InspectDocumentType(MediaHeaderReader reader, long offset, long end)
    {
        Span<byte> type = stackalloc byte[StreamExtentEvidence.PrefixLimit];
        var extraElements = 0;
        while (offset < end)
        {
            if (offset >= reader.Prefix.Length && extraElements++ == MaximumElements) { return null; }
            if (ReadElement(reader, offset) is not { End: { } next } field || next > end) { return null; }
            if (field.Id == DocTypeId)
            {
                var length = next - field.PayloadOffset;
                if (next <= reader.Prefix.Length)
                {
                    return DocumentFormat(reader.Prefix.Slice((int)field.PayloadOffset, (int)length));
                }
                if (length > type.Length) { return null; }
                var value = type[..(int)length];
                return reader.Read(field.PayloadOffset, value) == value.Length ? DocumentFormat(value) : null;
            }
            offset = next;
        }
        return null;
    }

    private static Element ReadElement(MediaHeaderReader reader, long offset)
    {
        Span<byte> buffer = stackalloc byte[12]; // Up to four ID bytes and eight size bytes.
        var available = reader.Read(offset, buffer);
        ReadOnlySpan<byte> header = buffer[..available];
        if (!TryReadInteger(ref header, 4, identifier: true, out var id))
        {
            // A partial signature at a document boundary warrants an incomplete inspection,
            // but cannot establish a new document length or type.
            return new Element { IsHeaderPrefix = !header.IsEmpty && Signature.StartsWith(header) };
        }
        var remaining = header.Length;
        var finite = TryReadInteger(ref header, 8, identifier: false, out var size);
        // The sentinel consumes a whole size field. A short or invalid size leaves it unread.
        var unknownSize = !finite && header.Length < remaining;
        var payloadOffset = offset + available - header.Length;
        return new(id, payloadOffset, finite ? payloadOffset + (long)size : null, unknownSize);
    }

    public static MediaFormat? Detect(ReadOnlySpan<byte> bytes)
    {
        var reader = new MediaHeaderReader(bytes, null);
        return ReadElement(reader, 0) is { End: { } end } header
            ? InspectDocumentType(reader, header.PayloadOffset, end) : null;
    }

    private static MediaFormat DocumentFormat(ReadOnlySpan<byte> docType)
    {
        var type = docType.TrimEnd((byte)0);
        if (type.SequenceEqual("webm"u8)) { return Webm; }
        return type.SequenceEqual("matroska"u8) ? Mkv : MediaFormat.Binary;
    }

    private static bool TryReadInteger(ref ReadOnlySpan<byte> data, int maxWidth, bool identifier, out ulong value)
    {
        value = 0;
        if (data.IsEmpty || data[0] == 0) { return false; }
        var marker = 0x80;
        var width = 1;
        while ((data[0] & marker) == 0) { marker >>= 1; width++; }
        if (width > maxWidth || width > data.Length) { return false; }
        value = (uint)(identifier ? data[0] : data[0] & (marker - 1));
        for (var i = 1; i < width; i++) { value = (value << 8) | data[i]; }
        data = data[width..];
        return identifier || value != (1UL << (7 * width)) - 1;
    }
}
