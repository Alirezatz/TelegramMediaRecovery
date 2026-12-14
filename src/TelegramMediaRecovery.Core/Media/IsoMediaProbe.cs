namespace TelegramMediaRecovery.Core.Media;

/// <summary>Walks top-level atoms using only verified headers at their logical offsets.</summary>
internal static class IsoMediaProbe
{
    internal const int MaximumBoxes = StreamExtentEvidence.PrefixLimit / 8;
    internal const int MaximumMovieChildren = 32;
    private const int MaximumTrackChildren = MaximumMovieChildren * 4;
    // Reserve one sample per box including the limit checks, the compatible-brand list,
    // and the nested track boxes and handler fields of a movie with all audio tracks.
    internal const int MaximumHeaderSamples = (MaximumBoxes + 1) + (MaximumMovieChildren + 1)
        + 1 + MaximumTrackChildren + MaximumMovieChildren;
    private const int MaximumCompatibleBrandBytes = 512;
    private const long MaximumExtent = StreamingLayout.MaximumStreamSize;
    private static readonly MediaFormat Mov = new("mov", MediaKind.Video, "video/quicktime");
    private static readonly MediaFormat Mp4 = new("mp4", MediaKind.Video, "video/mp4");
    private static readonly MediaFormat M4a = new("m4a", MediaKind.Audio, "audio/mp4");
    private static readonly MediaFormat Heif = new("heif", MediaKind.Image, "image/heif");
    private static readonly MediaFormat Heic = new("heic", MediaKind.Image, "image/heic");
    private enum TrackKind { Unknown, Audio, Video }
    // ITU-T T.800, Annex I, JPEG 2000 Signature box.
    private static ReadOnlySpan<byte> Jpeg2000Signature => [0, 0, 0, 12, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A];
    private static ReadOnlySpan<byte> XmpUuid =>
        [0xBE, 0x7A, 0xCF, 0xCB, 0x97, 0xA9, 0x42, 0xE8, 0x9C, 0x71, 0x99, 0x94, 0x91, 0xE3, 0xAF, 0xAC];

    internal static bool CanStart(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < IsoBoxHeader.MinimumLength) { return false; }
        var status = IsoBoxHeader.Read(prefix, 0, MaximumExtent, out var box);
        return status == IsoBoxHeader.Status.Incomplete || status == IsoBoxHeader.Status.Complete
            && (box.End.HasValue || prefix.Slice(4, 4).SequenceEqual("ftyp"u8) || prefix.Slice(4, 4).SequenceEqual("moov"u8));
    }

    public static (MediaFormat? Format, long MinimumSize, bool InspectionLimited, bool IsProvisionalMp4) Inspect(
        ReadOnlySpan<byte> prefix, ReadMediaHeader? read, Func<long, long, bool>? covers, bool measureExtent)
    {
        if (prefix.Length < IsoBoxHeader.MinimumLength) { return (null, 0, false, false); }
        MediaFormat? format = null;
        var sawWide = false;
        var sawFileType = false;
        var provisionalMp4 = false;
        var canRefineMp4 = false;
        bool? onlyAudioTracks = null;
        var sawVideoTrack = false;
        var reader = new MediaHeaderReader(prefix, read);
        long offset = 0, minimumSize = 0;
        Span<byte> header = stackalloc byte[IsoBoxHeader.MaximumLength];
        var limited = false;
        for (var index = 0; index <= MaximumBoxes; index++)
        {
            var atLimit = index == MaximumBoxes;
            if (atLimit && (format is null
                || (offset + IsoBoxHeader.MinimumLength > prefix.Length
                    && covers?.Invoke(offset, offset + IsoBoxHeader.MinimumLength) != true))) { break; }

            var bytes = header[..reader.Read(offset, header)];
            var status = IsoBoxHeader.Read(bytes, offset, MaximumExtent, out var box);
            if (status != IsoBoxHeader.Status.Complete)
            {
                // A verified base header in an identified container proves the required header width.
                if (measureExtent && format is not null && status == IsoBoxHeader.Status.Incomplete && box.Length > 0)
                {
                    minimumSize = offset + box.Length;
                }
                break;
            }
            var type = bytes.Slice(4, 4);
            var body = bytes[box.Length..];
            var ftyp = type.SequenceEqual("ftyp"u8);
            var moov = type.SequenceEqual("moov"u8);
            var mdat = type.SequenceEqual("mdat"u8);
            var boxLength = box.End - offset;
            var brandHeader = ftyp && body.Length >= 4 && IsFourCc(body[..4])
                && (boxLength is null || boxLength >= box.Length + 8);

            // An opaque atom can supply a sibling offset without proving that its payload was cached.
            // Keep extent evidence from supported or covered atoms even at the inspection limit.
            if (measureExtent && box.End is { } end && (ftyp ? brandHeader && (end - offset - box.Length) % 4 == 0
                : moov || mdat || IsPadding(type) || IsTopLevelBox(type)
                    || (IsoBoxHeader.IsUuid(type) && bytes.Slice(box.Length - IsoBoxHeader.UserTypeLength, IsoBoxHeader.UserTypeLength).SequenceEqual(XmpUuid))
                    || end <= prefix.Length || covers?.Invoke(offset, end) == true))
            {
                minimumSize = end;
            }
            if (atLimit)
            {
                limited = box.End.HasValue || moov;
                if (moov) { onlyAudioTracks = false; }
                break;
            }

            sawWide |= type.SequenceEqual("wide"u8) && boxLength == IsoBoxHeader.MinimumLength;
            sawFileType |= brandHeader;

            if (format is null)
            {
                if (brandHeader)
                {
                    (format, provisionalMp4, canRefineMp4) = DetectFileType(reader, offset + box.Length, box.End, body,
                        prefix.StartsWith(Jpeg2000Signature));
                }
                else if (mdat && sawWide)
                {
                    format = Mov;
                }
            }

            if (moov && provisionalMp4 && !sawVideoTrack)
            {
                var tracks = InspectMovieTracks(reader, offset + box.Length, box.End ?? MaximumExtent);
                sawVideoTrack = tracks.HasVideo;
                onlyAudioTracks = onlyAudioTracks is null && canRefineMp4 && box.End.HasValue && tracks.OnlyAudio;
            }

            var measureMovie = measureExtent && box.End is null;
            if (moov && (format is null || measureMovie))
            {
                var movie = InspectMovie(reader, offset + box.Length, box.End ?? MaximumExtent, body, measureMovie);
                if (movie.Identified) { format ??= sawFileType ? Mp4 : Mov; }
                if (format is not null && measureMovie)
                {
                    minimumSize = Math.Max(minimumSize, movie.MinimumSize);
                    limited |= movie.InspectionLimited;
                }
            }

            if (!measureExtent && format is not null && (!canRefineMp4 || onlyAudioTracks == false)) { break; }
            if (box.End is not { } next) { break; }
            offset = next;
        }
        if (onlyAudioTracks == true) { format = M4a; }
        return (format, format is null ? 0 : minimumSize, measureExtent && limited, format == Mp4 && provisionalMp4 && !sawVideoTrack);
    }

    private static (bool OnlyAudio, bool HasVideo) InspectMovieTracks(MediaHeaderReader reader, long offset, long end)
    {
        var sawAudio = false;
        var allTracksAreAudio = true;
        var remainingTrackChildren = MaximumTrackChildren;
        Span<byte> header = stackalloc byte[IsoBoxHeader.MaximumLength];
        for (var child = 0; child < MaximumMovieChildren && offset < end; child++)
        {
            if (ReadChildBox(reader, offset, end, header, out var box) != IsoBoxHeader.Status.Complete
                || box.End is not { } next) { break; }
            if (header.Slice(4, 4).SequenceEqual("trak"u8))
            {
                var kind = TryFindUniqueChild(reader, offset + box.Length, next, "mdia"u8, ref remainingTrackChildren, out var media)
                    && TryFindUniqueChild(reader, media.Body, media.End, "hdlr"u8, ref remainingTrackChildren, out var handler)
                    ? ReadTrackKind(reader, handler.Body, handler.End) : TrackKind.Unknown;
                if (kind == TrackKind.Video) { return (false, true); }
                sawAudio |= kind == TrackKind.Audio;
                allTracksAreAudio &= kind == TrackKind.Audio;
            }
            offset = next;
        }
        return (sawAudio && allTracksAreAudio && offset == end, false);
    }

    private static bool TryFindUniqueChild(MediaHeaderReader reader, long offset, long end, ReadOnlySpan<byte> type,
        ref int remainingChildren, out (long Body, long End) child)
    {
        child = default;
        Span<byte> header = stackalloc byte[IsoBoxHeader.MaximumLength];
        while (offset < end && remainingChildren > 0)
        {
            remainingChildren--;
            if (ReadChildBox(reader, offset, end, header, out var box) != IsoBoxHeader.Status.Complete
                || box.End is not { } next) { return false; }
            if (header.Slice(4, 4).SequenceEqual(type))
            {
                if (child != default) { return false; }
                child = (offset + box.Length, next);
            }
            offset = next;
        }
        return offset == end && child != default;
    }

    private static IsoBoxHeader.Status ReadChildBox(MediaHeaderReader reader, long offset, long end,
        scoped Span<byte> header, out IsoBoxHeader box)
    {
        var bytesRead = reader.Read(offset, header[..(int)Math.Min(header.Length, end - offset)]);
        return IsoBoxHeader.Read(header[..bytesRead], offset, end, out box);
    }

    private static TrackKind ReadTrackKind(MediaHeaderReader reader, long offset, long end)
    {
        // ISO/IEC 14496-12, section 8.4.3: the FullBox fields and pre_defined precede handler_type.
        Span<byte> fields = stackalloc byte[24];
        if (end - offset < fields.Length || reader.Read(offset, fields) != fields.Length
            || fields[..4].ContainsAnyExcept((byte)0)) { return TrackKind.Unknown; }
        var handler = fields.Slice(8, 4);
        if (handler.SequenceEqual("soun"u8)) { return TrackKind.Audio; }
        return handler.SequenceEqual("vide"u8) ? TrackKind.Video : TrackKind.Unknown;
    }

    private static (bool Identified, long MinimumSize, bool InspectionLimited) InspectMovie(MediaHeaderReader reader,
        long offset, long end, scoped ReadOnlySpan<byte> body, bool measureExtent)
    {
        var identified = false;
        long minimumSize = 0;
        Span<byte> header = stackalloc byte[IsoBoxHeader.MaximumLength];
        for (var child = 0; child <= MaximumMovieChildren && end - offset >= IsoBoxHeader.MinimumLength; child++)
        {
            scoped ReadOnlySpan<byte> bytes = body;
            var status = IsoBoxHeader.Read(bytes, offset, end, out var box);
            if (status == IsoBoxHeader.Status.Incomplete)
            {
                bytes = header[..reader.Read(offset, header[..(int)Math.Min(header.Length, end - offset)])];
                status = IsoBoxHeader.Read(bytes, offset, end, out box);
            }
            if (status == IsoBoxHeader.Status.Incomplete)
            {
                if (measureExtent && box.Length > 0) { minimumSize = offset + box.Length; }
                break;
            }
            if (status != IsoBoxHeader.Status.Complete || box.End is not { } next) { break; }
            minimumSize = next;
            var type = bytes.Slice(4, 4);
            identified |= type.SequenceEqual("mvhd"u8) || type.SequenceEqual("cmov"u8) || type.SequenceEqual("trak"u8)
                || type.SequenceEqual("rmra"u8);
            if (child == MaximumMovieChildren) { return (identified, minimumSize, true); }
            if (identified && !measureExtent) { break; }
            offset = next;
            body = default;
        }
        return (identified, minimumSize, false);
    }

    // ISO/IEC 14496-12 FileTypeBox lists the major brand, minor version, then compatible brands.
    // Structural HEIF brands are also compatible with AVIF (AOM AVIF, Brands and Baseline Profile).
    private static (MediaFormat? Format, bool IsProvisionalMp4, bool CanRefineMp4) DetectFileType(
        MediaHeaderReader reader, long offset, long? end, scoped ReadOnlySpan<byte> body, bool jpeg2000)
    {
        var major = body[..4];
        var recognized = DetectSpecificBrand(major);
        var neutralMajor = IsNeutralMp4Brand(major);
        if (recognized is not null && !neutralMajor) { return (recognized, false, false); }
        var heif = IsGenericHeifBrand(major);
        jpeg2000 |= IsJpeg2000ImageBrand(major);
        const int fields = 8;
        var declaredCompatibleLength = end - offset - fields;
        var allBrandsAvailable = declaredCompatibleLength is >= 0 and <= MaximumCompatibleBrandBytes && declaredCompatibleLength % 4 == 0;
        var compatibleLength = end is { } boxEnd ? (int)Math.Min(MaximumCompatibleBrandBytes, boxEnd - offset - fields)
            : Math.Max(0, body.Length - fields);
        if (compatibleLength >= 4)
        {
            Span<byte> buffer = stackalloc byte[MaximumCompatibleBrandBytes];
            scoped ReadOnlySpan<byte> brands = body.Length - fields >= compatibleLength ? body.Slice(fields, compatibleLength)
                : buffer[..reader.Read(offset + fields, buffer[..compatibleLength])];
            allBrandsAvailable &= brands.Length == compatibleLength;
            for (; brands.Length >= 4; brands = brands[4..])
            {
                var brand = brands[..4];
                if (DetectSpecificBrand(brand) is { } compatible)
                {
                    if (!IsNeutralMp4Brand(brand)) { return (compatible, false, false); }
                    recognized ??= compatible;
                }
                heif |= IsGenericHeifBrand(brand);
                jpeg2000 |= IsJpeg2000ImageBrand(brand);
            }
        }
        if (heif) { return (Heif, false, false); }
        // JPEG 2000 also uses this box structure. A movie atom can still identify a movie later.
        if (jpeg2000) { return (recognized, false, false); }
        // Preserve the generic ISO major-brand fallback. A generic compatible brand is insufficient on its own.
        var format = recognized ?? (IsGenericIsoBrand(major) ? Mp4 : null);
        return (format, format == Mp4, format == Mp4 && neutralMajor && allBrandsAvailable);
    }

    private static bool IsGenericIsoBrand(ReadOnlySpan<byte> brand) => brand.SequenceEqual("isom"u8) || brand.StartsWith("iso"u8)
        && brand[3] is >= (byte)'2' and <= (byte)'9' or >= (byte)'a' and <= (byte)'d';

    private static bool IsNeutralMp4Brand(ReadOnlySpan<byte> brand) => IsGenericIsoBrand(brand) || brand.SequenceEqual("mp41"u8)
        || brand.SequenceEqual("mp42"u8) || brand.SequenceEqual("dash"u8);

    // The structural and JPEG image brands identify a HEIF container without declaring HEVC.
    private static bool IsGenericHeifBrand(ReadOnlySpan<byte> brand) => brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8)
        || brand.SequenceEqual("jpeg"u8) || brand.SequenceEqual("jpgs"u8);

    private static bool IsJpeg2000ImageBrand(ReadOnlySpan<byte> brand) =>
        brand.SequenceEqual("jp2 "u8) || brand.SequenceEqual("jpx "u8) || brand.SequenceEqual("jpm "u8);

    // Registered file brands: https://mp4ra.org/registered-types/brands
    private static MediaFormat? DetectSpecificBrand(ReadOnlySpan<byte> brand)
    {
        if (brand.SequenceEqual("M4A "u8) || brand.SequenceEqual("M4B "u8) || brand.SequenceEqual("F4A "u8))
        {
            return M4a;
        }
        if (brand.SequenceEqual("qt  "u8)) { return Mov; }
        if (brand.StartsWith("3gp"u8) || brand.StartsWith("3g2"u8)) { return new("3gp", MediaKind.Video, "video/3gpp"); }
        if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)
            || brand.SequenceEqual("MA1A"u8) || brand.SequenceEqual("MA1B"u8))
        {
            return new("avif", MediaKind.Image, "image/avif");
        }
        if (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("heim"u8)
            || brand.SequenceEqual("heis"u8) || brand.SequenceEqual("hevc"u8))
        {
            return Heic;
        }
        if (brand.StartsWith("M4V"u8)) { return new("m4v", MediaKind.Video, "video/x-m4v"); }
        return brand.SequenceEqual("mp41"u8) || brand.SequenceEqual("mp42"u8) || brand.SequenceEqual("avc1"u8)
            || brand.SequenceEqual("dash"u8) || brand.SequenceEqual("MSNV"u8) || brand.SequenceEqual("XAVC"u8)
            || brand.SequenceEqual("XFVC"u8) ? Mp4 : null;
    }

    internal static bool IsFourCc(ReadOnlySpan<byte> bytes) => !bytes.ContainsAnyExceptInRange((byte)0x20, (byte)0x7e);

    private static bool IsPadding(ReadOnlySpan<byte> type) => type.SequenceEqual("free"u8) || type.SequenceEqual("skip"u8);

    private static bool IsTopLevelBox(ReadOnlySpan<byte> type) =>
        type.SequenceEqual("moof"u8) || type.SequenceEqual("mfra"u8) || type.SequenceEqual("sidx"u8)
        || type.SequenceEqual("styp"u8) || type.SequenceEqual("meta"u8) || type.SequenceEqual("wide"u8);
}
