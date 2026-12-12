using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;

namespace TelegramMediaRecovery.Core.Media;

/// <summary>
/// Identifies a cached value from its first bytes.
/// </summary>
/// <remarks>
/// The binlog retains a key, category tag, size and XXH32 checksum, but no original
/// filename or MIME type. Container detection therefore reads magic bytes;
/// cache-role classification is a separate concern. This class carries a wide
/// table &mdash; Telegram caches
/// whatever a user receives, not only photos and videos.
/// <para>
/// Magic numbers are written as byte lists rather than as <c>"..."u8</c> string
/// literals on purpose: in C# a <c>\xFF</c> escape denotes the Unicode code point
/// U+00FF, which UTF-8 encodes as <i>two</i> bytes, so <c>"\xff\xd8\xff"u8</c> is
/// six bytes long and silently never matches. ASCII magics such as
/// <c>"RIFF"u8</c> are unaffected and kept as literals.
/// </para>
/// </remarks>
public static class MediaSniffer
{
    private const int HeadBytes = 512;
    private const int MaximumStickerDeflateBytes = 64 * 1024;
    private const int InitialStickerJsonBytes = 1024;
    private const int MaximumStickerJsonBytes = 16 * 1024 * 1024;
    private const int Id3HeaderLength = 10;
    private const int RiffHeaderLength = 12;
    private const int RiffWithChildHeaderLength = 20;
    internal const int MaximumAviExtensions = StreamExtentEvidence.PrefixLimit / RiffWithChildHeaderLength;

    private static readonly MediaFormat Jpeg = new("jpg", MediaKind.Image, "image/jpeg");
    private static readonly MediaFormat Png = new("png", MediaKind.Image, "image/png");
    private static readonly MediaFormat Gif = new("gif", MediaKind.Image, "image/gif");
    private static readonly MediaFormat Bmp = new("bmp", MediaKind.Image, "image/bmp");
    private static readonly MediaFormat Webp = new("webp", MediaKind.Image, "image/webp");
    private static readonly MediaFormat Svg = new("svg", MediaKind.Image, "image/svg+xml");
    private static readonly MediaFormat Ico = new("ico", MediaKind.Image, "image/x-icon");
    private static readonly MediaFormat Tiff = new("tiff", MediaKind.Image, "image/tiff");
    private static readonly MediaFormat Avi = new("avi", MediaKind.Video, "video/x-msvideo");
    private static readonly MediaFormat Ogg = new("ogg", MediaKind.Audio, "audio/ogg");
    private static readonly MediaFormat Opus = new("opus", MediaKind.Audio, "audio/opus");
    private static readonly MediaFormat Mp3 = new("mp3", MediaKind.Audio, "audio/mpeg");
    private static readonly MediaFormat Flac = new("flac", MediaKind.Audio, "audio/flac");
    private static readonly MediaFormat Wav = new("wav", MediaKind.Audio, "audio/wav");
    private static readonly MediaFormat Aac = new("aac", MediaKind.Audio, "audio/aac");
    private static readonly MediaFormat Tgs = new("tgs", MediaKind.Animation, "application/x-tgsticker");
    private static readonly MediaFormat Gz = new("gz", MediaKind.Document, "application/gzip");
    private static readonly MediaFormat Zip = new("zip", MediaKind.Document, "application/zip");
    private static readonly MediaFormat Pdf = new("pdf", MediaKind.Document, "application/pdf");
    private static readonly MediaFormat Ttf = new("ttf", MediaKind.Document, "font/ttf");
    private static readonly MediaFormat Otf = new("otf", MediaKind.Document, "font/otf");
    private static readonly MediaFormat Woff = new("woff", MediaKind.Document, "font/woff");
    private static readonly MediaFormat Woff2 = new("woff2", MediaKind.Document, "font/woff2");
    private static readonly MediaFormat SevenZ = new("7z", MediaKind.Document, "application/x-7z-compressed");
    private static readonly MediaFormat Rar = new("rar", MediaKind.Document, "application/vnd.rar");

    private static ReadOnlySpan<byte> JpegMagic => [(byte)0xFF, (byte)0xD8, (byte)0xFF];
    private static ReadOnlySpan<byte> PngMagic => [(byte)0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> TiffLeMagic => [0x49, 0x49, 0x2A, 0x00];
    private static ReadOnlySpan<byte> TiffBeMagic => [0x4D, 0x4D, 0x00, 0x2A];
    private static ReadOnlySpan<byte> IcoMagic => [0x00, 0x00, 0x01, 0x00];
    private static ReadOnlySpan<byte> SevenZMagic => [0x37, 0x7A, (byte)0xBC, (byte)0xAF, 0x27, 0x1C];
    private static ReadOnlySpan<byte> TrueTypeMagic => [0x00, 0x01, 0x00, 0x00];
    private static ReadOnlySpan<byte> GzipMagic => [0x1F, (byte)0x8B];
    private static ReadOnlySpan<byte> MpegPsMagic => [0x00, 0x00, 0x01, (byte)0xBA];
    private static ReadOnlySpan<byte> MpegVideoMagic => [0x00, 0x00, 0x01, (byte)0xB3];

    /// <summary>
    /// Returns the detected format, or <see cref="MediaFormat.Binary"/> when the
    /// head matches nothing known.
    /// </summary>
    /// <param name="head">
    /// The first bytes of the value. Gzip sticker detection needs the beginning of
    /// the compressed body after any optional member header fields.
    /// </param>
    public static MediaFormat Detect(ReadOnlySpan<byte> head) => DetectPrefix(head);

    internal static MediaFormat DetectPrefix(ReadOnlySpan<byte> value) =>
        Inspect(value, null, null, null, measureExtent: false).Format;

    internal static MediaInspection InspectStream(ReadOnlySpan<byte> prefix,
        ReadMediaHeader? read = null, Func<long, long, bool>? covers = null, MediaFormat? extendedHeaderFormat = null) =>
        Inspect(prefix, read, covers, extendedHeaderFormat, measureExtent: true);

    internal static MediaInspection InspectOrphan(ReadOnlySpan<byte> payload, int verifiedLength)
    {
        var inspection = InspectStream(payload);
        if (inspection.HasAdtsFrame && verifiedLength > inspection.MinimumSize)
        {
            var chain = new AdtsFrameChain(inspection.MinimumSize);
            return inspection with { MinimumSize = chain.Advance(new(payload[..verifiedLength], null)) };
        }
        // Padding can resemble a contradictory first child. Keep the recognized form's
        // declaration even in a single storage block, without counting the padding as cached.
        if (payload.Length >= RiffHeaderLength && verifiedLength < payload.Length && payload.StartsWith("RIFF"u8))
        {
            var prefix = InspectStream(payload[..Math.Max(verifiedLength, RiffHeaderLength)]);
            if (prefix.MinimumSize > inspection.MinimumSize) { return prefix; }
        }
        return inspection;
    }

    internal static bool CanFollowHeaders(ReadOnlySpan<byte> prefix) =>
        (prefix.Length >= RiffHeaderLength && prefix.StartsWith("RIFF"u8) && IsAviForm(prefix.Slice(8, 4)))
        || EbmlMediaProbe.CanStart(prefix) || prefix.StartsWith("ID3"u8) || AdtsFrameChain.HasSync(prefix) || IsoMediaProbe.CanStart(prefix);

    internal static MediaFormat? DetectVariableHeader(ReadOnlySpan<byte> bytes)
    {
        if (EbmlMediaProbe.CanStart(bytes)) { return EbmlMediaProbe.Detect(bytes); }
        return bytes.StartsWith(GzipMagic) ? DetectGzip(bytes) : null;
    }

    private static MediaInspection Inspect(ReadOnlySpan<byte> bytes,
        ReadMediaHeader? read, Func<long, long, bool>? covers, MediaFormat? extendedHeaderFormat, bool measureExtent)
    {
        if (bytes.Length < 4) { return new(MediaFormat.Binary, 0, false); }

        if (EbmlMediaProbe.CanStart(bytes))
        {
            return EbmlMediaProbe.Inspect(bytes, read, extendedHeaderFormat, measureExtent);
        }

        // --- RIFF containers: WebP, WAV, AVI -------------------------------
        if (bytes.Length >= RiffHeaderLength && bytes.StartsWith("RIFF"u8))
        {
            var format = bytes.Slice(8, 4) switch
            {
                var form when form.SequenceEqual("WEBP"u8) => Webp,
                var form when form.SequenceEqual("WAVE"u8) => Wav,
                var form when IsAviForm(form) => Avi,
                _ => new MediaFormat("riff", MediaKind.Document, "application/octet-stream"),
            };
            var riffMinimum = measureExtent && format.Extension != "riff" ? StreamExtentEvidence.MinimumFromRiff(bytes) : 0;
            if (format == Avi && riffMinimum > 0)
            {
                var extension = InspectAviExtensions(new MediaHeaderReader(bytes, read), riffMinimum);
                return new(format, extension.MinimumSize, extension.InspectionLimited);
            }
            return new(format, riffMinimum, false);
        }

        var (iso, minimumSize, limited, isProvisionalMp4) = IsoMediaProbe.Inspect(bytes, read, covers, measureExtent);
        if (iso is { } formatFromBoxes) { return new(formatFromBoxes, minimumSize, limited) { IsProvisionalFormat = isProvisionalMp4 }; }

        if (DetectXml(bytes) is { } xml) { return new(xml, 0, false); }
        if (bytes.StartsWith("ID3"u8)) { return InspectTaggedAudio(bytes, read); }
        if (AdtsFrameChain.HasSync(bytes))
        {
            Span<byte> frame = stackalloc byte[AdtsFrameChain.HeaderLength];
            var reader = new MediaHeaderReader(bytes, read);
            var frameLength = measureExtent ? AdtsFrameChain.FrameLength(frame[..reader.Read(0, frame)]) : 0;
            return new(Aac, frameLength, false);
        }
        var head = bytes[..Math.Min(bytes.Length, HeadBytes)];
        var simple = DetectSimple(head) ?? extendedHeaderFormat ?? DetectVariableHeader(bytes);
        if (simple is { } formatFromSignature) { return new(formatFromSignature, 0, false); }
        if (StartsWith(head, MpegPsMagic) || StartsWith(head, MpegVideoMagic))
        {
            return new(new MediaFormat("mpg", MediaKind.Video, "video/mpeg"), 0, false);
        }

        return new(MediaFormat.Binary, 0, false);
    }

    // OpenDML AVI 1.02, section 2.0: subsequent top-level RIFF chunks have the AVIX form.
    private static (long MinimumSize, bool InspectionLimited) InspectAviExtensions(MediaHeaderReader reader, long minimumSize)
    {
        const long maximumExtent = StreamingLayout.MaximumStreamSize;
        Span<byte> header = stackalloc byte[RiffWithChildHeaderLength];
        for (var extension = 0; extension <= MaximumAviExtensions; extension++)
        {
            // RIFF chunk sizes omit the pad byte that aligns the next chunk to a word boundary.
            var offset = minimumSize + (minimumSize & 1);
            if (offset > maximumExtent - header.Length) { break; }
            var available = reader.Read(offset, header);
            if (available < RiffHeaderLength || !header.StartsWith("RIFF"u8)
                || !header.Slice(8, 4).SequenceEqual("AVIX"u8)) { break; }
            // The form header declares the boundary. Cross-check the first child when its header is available.
            var length = available == header.Length ? StreamExtentEvidence.MinimumFromRiff(header)
                : 8L + BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            if (length < RiffWithChildHeaderLength || length > maximumExtent - offset) { break; }
            minimumSize = offset + length;
            if (extension == MaximumAviExtensions) { return (minimumSize, true); }
        }
        return (minimumSize, false);
    }

    private static bool IsAviForm(ReadOnlySpan<byte> form) => form.SequenceEqual("AVI "u8);

    private static MediaFormat? DetectSimple(ReadOnlySpan<byte> head)
    {
        if (StartsWith(head, JpegMagic))
        {
            return Jpeg;
        }

        if (StartsWith(head, PngMagic))
        {
            return Png;
        }

        if (StartsWith(head, "GIF87a"u8) || StartsWith(head, "GIF89a"u8))
        {
            return Gif;
        }

        // BITMAPFILEHEADER stores the file size at 2–5 and the reserved fields at 6–9.
        if (StartsWith(head, [0x42, 0x4D]) && Matches(head, 6, [0, 0, 0, 0]))
        {
            return Bmp;
        }

        if (StartsWith(head, TiffLeMagic) || StartsWith(head, TiffBeMagic))
        {
            return Tiff;
        }

        if (StartsWith(head, IcoMagic))
        {
            return Ico;
        }

        if (StartsWith(head, "OggS"u8))
        {
            return HasOpusIdentificationPacket(head) ? Opus : Ogg;
        }

        if (StartsWith(head, "fLaC"u8))
        {
            return Flac;
        }

        if (StartsWith(head, SevenZMagic))
        {
            return SevenZ;
        }

        if (StartsWith(head, "Rar!"u8))
        {
            return Rar;
        }

        if (StartsWith(head, "%PDF"u8))
        {
            return Pdf;
        }

        if (StartsWith(head, "PK\x03\x04"u8) || StartsWith(head, "PK\x05\x06"u8))
        {
            return Zip;
        }

        if (StartsWith(head, "OTTO"u8))
        {
            return Otf;
        }

        if (StartsWith(head, "wOFF"u8))
        {
            return Woff;
        }

        if (StartsWith(head, "wOF2"u8))
        {
            return Woff2;
        }

        if (head.Length >= 5 && StartsWith(head, TrueTypeMagic) && head[4] == 0)
        {
            return Ttf;
        }

        if (HasMpegAudioSync(head)) { return Mp3; }

        return null;
    }

    // ID3v2.2–2.4 store the tag body size as four synchsafe bytes. The v2.4 footer
    // has its own ten bytes (id3v2.40-structure.txt, sections 3.1 and 3.4).
    private static MediaInspection InspectTaggedAudio(ReadOnlySpan<byte> prefix, ReadMediaHeader? read)
    {
        var signatureOnly = new MediaInspection(Mp3, 0, false) { IsProvisionalFormat = true };
        if (prefix.Length < Id3HeaderLength || prefix[3] is < 2 or > 4 || prefix[4] == 0xff) { return signatureOnly; }
        var reservedFlags = prefix[3] switch { 2 => 0x3f, 3 => 0x1f, _ => 0x0f };
        var size = prefix.Slice(6, 4);
        if ((prefix[5] & reservedFlags) != 0 || size.ContainsAnyInRange((byte)0x80, byte.MaxValue)) { return signatureOnly; }
        var bodyEnd = Id3HeaderLength + ((size[0] << 21) | (size[1] << 14) | (size[2] << 7) | size[3]);
        var hasFooter = prefix[3] == 4 && (prefix[5] & 0x10) != 0;
        var audioOffset = bodyEnd + (hasFooter ? Id3HeaderLength : 0);
        var tagged = signatureOnly with { MinimumSize = audioOffset };
        var reader = new MediaHeaderReader(prefix, read);
        if (hasFooter)
        {
            Span<byte> footer = stackalloc byte[Id3HeaderLength];
            if (reader.Read(bodyEnd, footer) != footer.Length || !footer.StartsWith("3DI"u8)
                || !footer[3..].SequenceEqual(prefix[3..Id3HeaderLength])) { return tagged; }
        }

        Span<byte> frame = stackalloc byte[AdtsFrameChain.HeaderLength];
        var available = frame[..reader.Read(audioOffset, frame)];
        var frameLength = AdtsFrameChain.FrameLength(available);
        if (frameLength > 0) { return new(Aac, audioOffset + (long)frameLength, false); }
        return tagged with { IsProvisionalFormat = !HasMpegAudioSync(available) };
    }

    // MPEG audio frame sync: 11 set bits, layer bits not zero.
    private static bool HasMpegAudioSync(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 2 && bytes[0] == 0xff && (bytes[1] & 0xe0) == 0xe0 && (bytes[1] & 0x06) != 0;

    private static bool HasOpusIdentificationPacket(ReadOnlySpan<byte> head)
    {
        // The first packet begins after the BOS page's segment table. Comments and later pages may contain the same text.
        if (head.Length < 28 || head[4] != 0 || (head[5] & 3) != 2 || head[26] == 0 || head[27] < 19) { return false; }
        var start = 27 + head[26];
        return head.Length >= start + 19 && Matches(head, start, "OpusHead"u8)
            && head[start + 8] < 16 && head[start + 9] > 0;
    }

    /// <summary>
    /// Distinguishes gzipped Lottie JSON from ordinary gzip members.
    /// </summary>
    private static MediaFormat DetectGzip(ReadOnlySpan<byte> head)
    {
        var offset = SkipGzipHeader(head);
        if (offset < 0) { return Gz; }

        var compressed = head.Slice(offset, Math.Min(head.Length - offset, MaximumStickerDeflateBytes));
        var payload = ArrayPool<byte>.Shared.Rent(compressed.Length);
        var json = ArrayPool<byte>.Shared.Rent(InitialStickerJsonBytes);
        try
        {
            compressed.CopyTo(payload);
            using var input = new MemoryStream(payload, 0, compressed.Length, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            var length = 0;
            for (var capacity = InitialStickerJsonBytes; ; capacity = Math.Min(capacity * 2, MaximumStickerJsonBytes))
            {
                if (capacity > json.Length)
                {
                    var expanded = ArrayPool<byte>.Shared.Rent(capacity);
                    json.AsSpan(0, length).CopyTo(expanded);
                    ArrayPool<byte>.Shared.Return(json);
                    json = expanded;
                }
                var buffer = json.AsSpan(length, capacity - length);
                var read = deflate.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                length += read;
                if (DetectLottie(json.AsSpan(0, length)) is { } format) { return format; }
                if (read < buffer.Length || length == MaximumStickerJsonBytes) { return Gz; }
            }
        }
        catch (InvalidDataException) { return Gz; }
        finally
        {
            ArrayPool<byte>.Shared.Return(json);
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    // An incomplete JSON object may declare its animation fields after a large layers array.
    private static MediaFormat? DetectLottie(ReadOnlySpan<byte> json)
    {
        if (StartsWith(json, [0xEF, 0xBB, 0xBF])) { json = json[3..]; }
        try
        {
            var reader = new Utf8JsonReader(json, isFinalBlock: false, state: default);
            if (!reader.Read()) { return null; }
            if (reader.TokenType != JsonTokenType.StartObject) { return Gz; }
            var hasFrameRate = false;
            var width = false;
            var height = false;
            var hasLayers = false;
            var hasVersion = false;
            var telegramSticker = false;
            double? inPoint = null, outPoint = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0) { return Gz; }
                if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName) { continue; }
                var property = reader;
                if (!reader.Read()) { break; }
                if (reader.TokenType == JsonTokenType.StartArray && property.ValueTextEquals("layers"u8)) { hasLayers = true; }
                else if (reader.TokenType == JsonTokenType.String && property.ValueTextEquals("v"u8))
                {
                    var version = reader.ValueSpan;
                    hasVersion = !version.IsEmpty && version[0] is >= (byte)'0' and <= (byte)'9' && version.Contains((byte)'.');
                }
                else if (reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var n) && double.IsFinite(n))
                {
                    if (property.ValueTextEquals("fr"u8)) { hasFrameRate = n > 0; }
                    else if (property.ValueTextEquals("ip"u8)) { inPoint = n; }
                    else if (property.ValueTextEquals("op"u8)) { outPoint = n; }
                    else if (property.ValueTextEquals("w"u8)) { width = n > 0; }
                    else if (property.ValueTextEquals("h"u8)) { height = n > 0; }
                    else if (property.ValueTextEquals("tgs"u8)) { telegramSticker = n == 1; }
                }
                if (hasFrameRate && outPoint > inPoint && (hasLayers || (hasVersion && width && height) || telegramSticker)) { return Tgs; }
            }
        }
        catch (JsonException) { return Gz; }
        return null;
    }

    /// <summary>Finds the deflate body following RFC 1952 section 2.3.1 (FEXTRA, FNAME, FCOMMENT, FHCRC).</summary>
    private static int SkipGzipHeader(ReadOnlySpan<byte> head)
    {
        if (head.Length <= 10 || head[0] != 0x1F || head[1] != 0x8B || head[2] != 0x08)
        {
            return -1;
        }

        var flags = head[3];
        if ((flags & 0xE0) != 0) { return -1; }
        var offset = 10;

        if ((flags & 0x04) != 0)
        {
            if (offset + 2 > head.Length)
            {
                return -1;
            }

            var extra = BinaryPrimitives.ReadUInt16LittleEndian(head[offset..]);
            offset += 2;
            if (extra > head.Length - offset) { return -1; }
            offset += extra;
        }

        for (var mask = 0x08; mask <= 0x10; mask <<= 1)
        {
            if ((flags & mask) == 0)
            {
                continue;
            }

            var end = head[offset..].IndexOf((byte)0);
            if (end < 0) { return -1; }
            offset += end + 1;
        }

        if ((flags & 0x02) != 0)
        {
            if (head.Length - offset < 2) { return -1; }
            offset += 2;
        }
        return offset < head.Length ? offset : -1;
    }

    private static MediaFormat? DetectXml(ReadOnlySpan<byte> bytes)
    {
        var prefix = bytes[..Math.Min(bytes.Length, StreamExtentEvidence.PrefixLimit)];
        if (!StartsWithUtf16Xml(prefix))
        {
            var start = StartsWith(prefix, [0xEF, 0xBB, 0xBF]) ? 3 : 0;
            while (start < prefix.Length && IsXmlWhitespace(prefix[start])) { start++; }
            if (start == prefix.Length || prefix[start] != (byte)'<') { return null; }
        }

        try
        {
            using var input = new MemoryStream(prefix.ToArray(), writable: false);
            using var xml = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            return xml.MoveToContent() == XmlNodeType.Element && xml.LocalName == "svg"
                && xml.NamespaceURI is "" or "http://www.w3.org/2000/svg" ? Svg : MediaFormat.Binary;
        }
        catch (XmlException) { return MediaFormat.Binary; }
    }

    private static bool StartsWithUtf16Xml(ReadOnlySpan<byte> prefix)
    {
        var littleEndian = StartsWith(prefix, [0xFF, 0xFE]);
        if (!littleEndian && !StartsWith(prefix, [0xFE, 0xFF])) { return false; }
        for (var index = 2; index + 1 < prefix.Length; index += 2)
        {
            var unit = littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(prefix[index..])
                : BinaryPrimitives.ReadUInt16BigEndian(prefix[index..]);
            if (!IsXmlWhitespace(unit)) { return unit == '<'; }
        }
        return false;
    }

    private static bool IsXmlWhitespace(int value) => value is ' ' or '\t' or '\r' or '\n';

    private static bool StartsWith(ReadOnlySpan<byte> head, ReadOnlySpan<byte> magic) => Matches(head, 0, magic);

    private static bool Matches(ReadOnlySpan<byte> head, int offset, ReadOnlySpan<byte> magic) =>
        head.Length >= offset + magic.Length && head.Slice(offset, magic.Length).SequenceEqual(magic);

    /// <summary>Hex dump of the first bytes, used in the manifest for unknowns.</summary>
    public static string Describe(ReadOnlySpan<byte> head)
    {
        if (head.Length == 0)
        {
            return "empty";
        }

        return Convert.ToHexString(head[..Math.Min(head.Length, 16)]).ToLowerInvariant();
    }

    /// <summary>True when the head begins with something that is clearly media.</summary>
    public static bool LooksLikeMedia(ReadOnlySpan<byte> head) => Detect(head).Kind != MediaKind.Document;
}
