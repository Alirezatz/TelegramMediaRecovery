using System.Buffers.Binary;
using System.Text;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Tests;

/// <summary>
/// Tests for container sniffing and the small format readers.
/// </summary>
public sealed class FormatTests
{
    private static ReadOnlySpan<byte> AdtsFrame =>
        [0xff, 0xf1, 0x50, 0x80, 0x01, 0xbf, 0xfc, 0x21, 0x10, 0x04, 0x60, 0x8c, 0x1c];

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 }, "jpg", MediaKind.Image)]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "png", MediaKind.Image)]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }, "gif", MediaKind.Image)]
    [InlineData(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x01, 0x00 }, "mkv", MediaKind.Video)]
    [InlineData(new byte[] { 0x66, 0x4C, 0x61, 0x43, 0x00, 0x00 }, "flac", MediaKind.Audio)]
    [InlineData(new byte[] { 0x49, 0x44, 0x33, 0x04, 0x00 }, "mp3", MediaKind.Audio)]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D }, "pdf", MediaKind.Document)]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14 }, "zip", MediaKind.Document)]
    [InlineData(new byte[] { 0x4F, 0x67, 0x67, 0x53, 0x00 }, "ogg", MediaKind.Audio)]
    [InlineData(new byte[] { 0x4F, 0x54, 0x54, 0x4F, 0x00 }, "otf", MediaKind.Document)]
    public void KnownMagicsAreRecognised(byte[] head, string extension, MediaKind kind)
    {
        var format = MediaSniffer.Detect(head);

        Assert.Equal(extension, format.Extension);
        Assert.Equal(kind, format.Kind);
    }

    [Theory]
    [InlineData(2, false, 1)]
    [InlineData(3, false, 32)]
    [InlineData(4, true, 4128)]
    public void AdtsAfterAnId3TagIsRecognisedFromTheAudioFrame(int version, bool hasFooter, int textLength)
    {
        var frameHeaderLength = version == 2 ? 6 : 10;
        var titleSize = 1 + textLength;
        var tagSize = frameHeaderLength + titleSize;
        var tag = new byte[10 + tagSize + (hasFooter ? 10 : 0)];
        "ID3"u8.CopyTo(tag);
        tag[3] = (byte)version;
        tag[5] = hasFooter ? (byte)0x10 : (byte)0;
        WriteSynchsafe(tag.AsSpan(6, 4), tagSize);
        if (version == 2)
        {
            "TT2"u8.CopyTo(tag.AsSpan(10));
            tag[15] = (byte)titleSize;
        }
        else
        {
            "TIT2"u8.CopyTo(tag.AsSpan(10));
            if (version == 3) { BinaryPrimitives.WriteInt32BigEndian(tag.AsSpan(14), titleSize); }
            else { WriteSynchsafe(tag.AsSpan(14, 4), titleSize); }
        }
        tag.AsSpan(11 + frameHeaderLength, textLength).Fill((byte)'A');
        if (hasFooter)
        {
            "3DI"u8.CopyTo(tag.AsSpan(tag.Length - 10));
            tag.AsSpan(3, 7).CopyTo(tag.AsSpan(tag.Length - 7));
        }
        byte[] audio = [.. tag, .. AdtsFrame, .. AdtsFrame];

        Assert.Equal("aac", MediaSniffer.Detect(audio).Extension);
        var inspection = MediaSniffer.InspectStream(audio.AsSpan(0, Math.Min(4096, audio.Length)), Read);
        Assert.Equal("aac", inspection.Format.Extension);
        Assert.Equal(tag.Length + AdtsFrame.Length, inspection.MinimumSize);
        Assert.Equal("mp3", MediaSniffer.Detect(audio.AsSpan(0, tag.Length)).Extension);

        int Read(long offset, Span<byte> destination)
        {
            if (offset >= audio.Length) { return 0; }
            var length = Math.Min(destination.Length, audio.Length - (int)offset);
            audio.AsSpan((int)offset, length).CopyTo(destination);
            return length;
        }

        static void WriteSynchsafe(Span<byte> destination, int value)
        {
            destination[0] = (byte)(value >> 21);
            destination[1] = (byte)((value >> 14) & 0x7f);
            destination[2] = (byte)((value >> 7) & 0x7f);
            destination[3] = (byte)(value & 0x7f);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADeclaredAdtsFrameMarksItsMissingTailInPreviewAndExport(bool tagged)
    {
        using var fixture = new RecoveryFixture();
        byte[] id3 = [.. "ID3"u8, 3, 0, 0, 0, 0, 0, 12, .. "TIT2"u8, 0, 0, 0, 2, 0, 0, 0, (byte)'A'];
        const int cachedFrameBytes = 9;
        byte[] cached = tagged ? [.. id3, .. AdtsFrame[..cachedFrameBytes]] : AdtsFrame[..cachedFrameBytes].ToArray();
        var missingBytes = AdtsFrame.Length - cachedFrameBytes;
        var expectedSize = cached.Length + missingBytes;
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), cached);
        fixture.Commit(trackEstimatedTime: false);

        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumCoverage = 1,
            ScanOrphans = false,
        }).RunWithPasscode(fixture.Source, "");
        Assert.Empty(cli.Items);
        var skipped = Assert.Single(cli.Skipped);
        Assert.Equal(SkipReason.MostlyMissing, skipped.Reason);
        Assert.NotNull(skipped.CoverageEvidence);
        Assert.Equal(expectedSize, skipped.CoverageEvidence.MinimumExpectedSize);
        Assert.Equal(new RecoveryByteRange(cached.Length, missingBytes), Assert.Single(skipped.CoverageEvidence.MissingRanges));

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("aac", item.Format.Extension);
        Assert.True(item.HasGaps);
        Assert.Equal(expectedSize, item.MinimumExpectedSize);
        Assert.Equal(cached, session.ReadPreviewBytes(item));

        var desktop = session.Export([item], Path.Combine(fixture.Root, "selected"), null, default, UiLanguage.English,
            skipPartialFiles: true).Report;
        Assert.Empty(desktop.Items);
        Assert.Single(desktop.Skipped);
    }

    [Theory]
    [InlineData(2, false, 1)]
    [InlineData(2, true, 1)]
    [InlineData(20165, false, 1)]
    [InlineData(20165, false, 0)]
    [InlineData(20165, true, 1)]
    public void LaterAdtsHeadersProveATruncatedFinalFrame(int frames, bool tagged, int missing)
    {
        using var fixture = new RecoveryFixture();
        byte[] tag = tagged ? [.. "ID3"u8, 3, 0, 0, 0, 0, 0, 0] : [];
        var expected = tag.Length + frames * AdtsFrame.Length;
        var bytes = new byte[expected];
        tag.CopyTo(bytes, 0);
        for (var offset = tag.Length; offset < bytes.Length; offset += AdtsFrame.Length)
        {
            AdtsFrame.CopyTo(bytes.AsSpan(offset));
        }
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), bytes[..^missing]);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("aac", item.Format.Extension);
        Assert.Equal(expected, item.MinimumExpectedSize);
        Assert.Equal(missing > 0, item.HasGaps);
        var selected = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report;
        var batch = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, MinimumCoverage = 1 })
            .RunWithPasscode(fixture.Source, "");
        Assert.Equal(missing == 0, selected.Items.Any());
        Assert.Equal(missing == 0, batch.Items.Any());
    }

    [Fact]
    public void AFrameSignatureAfterAnInvalidBoundaryDoesNotExtendTheAudio()
    {
        byte[] bytes = [.. AdtsFrame, 0, .. AdtsFrame[..^1]];
        var entry = new CacheEntry(new CacheKey(0x10000, 0x10000), PlaceId.Empty, bytes.Length,
            XxHash32.Compute(bytes), 0, default, default, 0);
        var plan = StreamedFilePlanner.BuildPlan([entry], _ => bytes);
        Assert.Equal("aac", plan.Format.Extension);
        Assert.Equal(bytes.Length, plan.MinimumExpectedSize);
        Assert.False(plan.HasGaps);
    }

    [Fact]
    public void AnId3TagAloneCannotOverrideVerifiedAacAfterFrameEviction()
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x10000);
        var bodyKey = key.WithLowDelta(1);
        var header = new byte[StreamingLayout.PartSize];
        // ID3v2.3 body size is one part minus the ten-byte tag header, encoded as synchsafe bytes.
        byte[] tag = [.. "ID3"u8, 3, 0, 0, 0, 7, 0x7f, 0x76];
        tag.CopyTo(header, 0);
        var body = new byte[header.Length * 2];
        header.CopyTo(body, 0);
        AdtsFrame.CopyTo(body.AsSpan(header.Length));
        fixture.Add("media_cache", key, header);
        fixture.Add("media_cache", bodyKey, body);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("aac", item.Format.Extension);
        using (File.Open(fixture.Place(bodyKey), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            using var preview = session.CreatePreview(item);
            Assert.Equal(".aac", Path.GetExtension(preview.Path));
            var saved = Assert.Single(session.Export([item], fixture.Output).Report.Items);
            Assert.Equal(item.Format, saved.Format);
            Assert.True(saved.IsPartial);
            Assert.EndsWith(".partial.aac", saved.OutputPath);
            Assert.Equal(new RecoveryByteRange(0, header.Length), Assert.Single(saved.CoverageEvidence!.CachedRanges));
            Assert.Equal(header, File.ReadAllBytes(saved.OutputPath!)[..header.Length]);
        }
        var restored = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(item.Format, restored.Format);
        Assert.Equal(body, File.ReadAllBytes(restored.OutputPath!));
    }

    [Fact]
    public void InvalidId3HeaderFieldsDoNotDeclareAMinimumSize()
    {
        byte[] reservedFlag = [.. "ID3"u8, 3, 0, 1, 0, 0, 1, 0];
        byte[] invalidSize = [.. "ID3"u8, 4, 0, 0, 0, 0, 0x80, 0];
        Assert.Equal(0, MediaSniffer.InspectStream(reservedFlag).MinimumSize);
        Assert.Equal(0, MediaSniffer.InspectStream(invalidSize).MinimumSize);
    }

    [Fact]
    public void AnAdtsSignatureInsideId3MetadataDoesNotChangeTheAudioType()
    {
        byte[] audio = [.. "ID3"u8, 4, 0, 0, 0, 0, 0, (byte)AdtsFrame.Length, .. AdtsFrame, 0xff, 0xfb, 0x90, 0x64];
        Assert.Equal("mp3", MediaSniffer.Detect(audio).Extension);
        Assert.False(MediaSniffer.InspectStream(audio).IsProvisionalFormat);
    }

    [Fact]
    public void BmpRecognitionAllowsFileSizesAbove64KiB()
    {
        const int width = 256;
        const int height = 100;
        var image = RecoveryFixture.Bitmap(42, 54 + width * height * 3);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(18), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(22), height);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(34), width * height * 3);

        Assert.Equal("bmp", MediaSniffer.Detect(image.AsSpan(0, 512)).Extension);
    }

    [Fact]
    public void WebpWavAndAviShareTheRiffSignature()
    {
        Assert.Equal("webp", MediaSniffer.Detect(BuildRiff("WEBP")).Extension);
        Assert.Equal("wav", MediaSniffer.Detect(BuildRiff("WAVE")).Extension);
        Assert.Equal("avi", MediaSniffer.Detect(BuildRiff("AVI ")).Extension);
    }

    [Fact]
    public void OpenDmlAviFollowsVerifiedSiblingHeaders()
    {
        const int firstEnd = 8192, secondEnd = 3 * firstEnd, thirdEnd = 5 * firstEnd;
        var first = AviRiffHeader("AVI "u8, firstEnd);
        var second = AviRiffHeader("AVIX"u8, secondEnd - firstEnd);
        var third = AviRiffHeader("AVIX"u8, thirdEnd - secondEnd);
        var available = new Dictionary<long, byte[]> { [firstEnd] = second, [secondEnd] = third };

        Assert.Equal(firstEnd, MediaSniffer.InspectStream(first).MinimumSize);
        Assert.Equal(thirdEnd, MediaSniffer.InspectStream(first, ReadAvailable).MinimumSize);

        available[secondEnd] = third[..11];
        Assert.Equal(secondEnd, MediaSniffer.InspectStream(first, ReadAvailable).MinimumSize);
        available[secondEnd] = third[..12];
        Assert.Equal(thirdEnd, MediaSniffer.InspectStream(first, ReadAvailable).MinimumSize);
        available[secondEnd] = third[..19];
        Assert.Equal(thirdEnd, MediaSniffer.InspectStream(first, ReadAvailable).MinimumSize);

        BinaryPrimitives.WriteUInt32LittleEndian(third.AsSpan(16), uint.MaxValue);
        available[secondEnd] = third;
        Assert.Equal(secondEnd, MediaSniffer.InspectStream(first, ReadAvailable).MinimumSize);

        int ReadAvailable(long offset, Span<byte> destination)
        {
            if (!available.TryGetValue(offset, out var bytes)) { return 0; }
            var length = Math.Min(bytes.Length, destination.Length);
            bytes.AsSpan(0, length).CopyTo(destination);
            return length;
        }
    }

    [Fact]
    public void OpenDmlAviInspectionKeepsTheLastVerifiedBoundAtItsLimit()
    {
        var first = AviRiffHeader("AVI "u8, 24);
        var extension = AviRiffHeader("AVIX"u8, 24);
        var cachedExtensions = MediaSniffer.MaximumAviExtensions;
        byte[] full = [.. first, .. Enumerable.Repeat(extension, cachedExtensions + 1).SelectMany(header => header)];

        var withinLimit = MediaSniffer.InspectStream(full.AsSpan(0, full.Length - extension.Length));
        Assert.False(withinLimit.InspectionLimited);
        Assert.Equal(full.Length - extension.Length, withinLimit.MinimumSize);
        var atLimit = MediaSniffer.InspectStream(full);
        Assert.True(atLimit.InspectionLimited);
        Assert.Equal(full.Length, atLimit.MinimumSize);
    }

    private static byte[] AviRiffHeader(ReadOnlySpan<byte> form, int declaredSize)
    {
        byte[] header = [.. "RIFF"u8, 0, 0, 0, 0, .. form, .. "LIST"u8, 0, 0, 0, 0, .. "movi"u8];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), declaredSize - 8);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), declaredSize - 20);
        if (form.SequenceEqual("AVI "u8)) { "hdrl"u8.CopyTo(header.AsSpan(20)); }
        return header;
    }

    [Theory]
    [InlineData("isom", "mp4")]
    [InlineData("M4A ", "m4a")]
    [InlineData("qt  ", "mov")]
    [InlineData("3gp4", "3gp")]
    [InlineData("avif", "avif")]
    [InlineData("heic", "heic")]
    public void IsoBaseMediaBrandsPickTheExtension(string brand, string extension)
    {
        Assert.Equal(extension, MediaSniffer.Detect(BuildIso(brand)).Extension);
    }

    [Theory]
    [InlineData("jp2 ", "jp2 ", true)]
    [InlineData("isob", "jp2 ", true)]
    [InlineData("isod", "jp2 ", true)]
    [InlineData("isom", "jp2 ", true)]
    [InlineData("isob", "isob", true)]
    [InlineData("isob", "jp2 ", false)]
    public void WalkingJpeg2000BoxesDoesNotClassifyTheImageAsVideo(string major, string compatible, bool hasSignature)
    {
        var fileType = BuildIso(major, compatible);
        byte[] prefix = hasSignature ? [0, 0, 0, 12, .. "jP  "u8, 0x0d, 0x0a, 0x87, 0x0a, .. fileType] : fileType;
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(prefix));
        Assert.Equal(MediaFormat.Binary, MediaSniffer.InspectStream(prefix).Format);
    }

    [Fact]
    public void AVerifiedCompatibleBrandCanIdentifyAnUnfamiliarMajorBrand()
    {
        byte[] prefix = [0, 0, 0, 40, .. "ftypvend"u8, 0, 0, 0, 0,
            .. "isomvendvendvendvendM4A "u8];
        Assert.Equal("m4a", MediaSniffer.Detect(prefix).Extension);

        // A signature in the next box cannot serve as a compatible brand of this one.
        prefix[3] = 36;
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(prefix));
    }

    [Theory]
    [InlineData("MA1B", "mif1avifmiafMA1B")]
    [InlineData("MA1B", "avifmif1miafMA1B")]
    [InlineData("mif1", "mif1avifmiafMA1B")]
    [InlineData("vend", "mif1avifmiafMA1B")]
    public void AvifBrandTakesPrecedenceOverTheGenericHeifStructure(string major, string compatible)
    {
        Assert.Equal(new MediaFormat("avif", MediaKind.Image, "image/avif"), MediaSniffer.Detect(BuildIso(major, compatible)));
    }

    [Theory]
    [InlineData("mif1", "mif1jpeg")]
    [InlineData("mif1", "isom")]
    [InlineData("jpeg", "mif1")]
    public void GenericAndJpegHeifBrandsIdentifyTheContainer(string major, string compatible)
    {
        var expected = new MediaFormat("heif", MediaKind.Image, "image/heif");
        var bytes = BuildIso(major, compatible);
        Assert.Equal(expected, MediaSniffer.Detect(bytes));
        Assert.Equal(expected, MediaSniffer.InspectStream(bytes).Format);
    }

    [Theory]
    [InlineData("XAVC", "isomiso2isobXAVC")]
    [InlineData("XFVC", "isomiso2isobXFVC")]
    [InlineData("isob", "isomiso2isob")]
    public void KnownIsoBrandsPreserveMp4RecoveryWithoutTheMovieIndex(string major, string compatible)
    {
        Assert.Equal("mp4", MediaSniffer.InspectStream(BuildIso(major, compatible)).Format.Extension);
    }

    [Theory]
    [InlineData("isom", "", "", "m4a")]
    [InlineData("mp42", "isom", "", "m4a")]
    [InlineData("isom", "M4A mp42", "", "m4a")]
    [InlineData("isom", "mp42M4A ", "", "m4a")]
    [InlineData("mp42", "M4A ", "", "m4a")]
    [InlineData("iso6", "mp41", "soun", "m4a")]
    [InlineData("isom", "", "vide", "mp4")]
    [InlineData("mp42", "", "unconfirmed", "mp4")]
    [InlineData("mp42", "isomavc1", "", "mp4")]
    [InlineData("XAVC", "", "", "mp4")]
    [InlineData("avif", "", "", "avif")]
    [InlineData("isom", "avif", "", "avif")]
    [InlineData("mif1", "", "", "heif")]
    public void NeutralIsoBrandsCanBeRefinedByVerifiedTrackTypes(string brand, string compatible, string secondTrack, string extension)
    {
        var first = IsoTrack("soun");
        var other = secondTrack switch
        {
            "" => [],
            "unconfirmed" => IsoBox("trak"u8, IsoBox("mdia"u8, [])),
            _ => IsoTrack(secondTrack),
        };
        byte[] bytes = [.. BuildIso(brand, compatible), .. IsoBox("moov"u8, [.. first, .. other])];

        Assert.Equal(extension, MediaSniffer.Detect(bytes).Extension);
        Assert.Equal(extension, MediaSniffer.InspectStream(bytes).Format.Extension);
        if (extension == "m4a") { Assert.Equal("audio/mp4", MediaSniffer.Detect(bytes).MimeType); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AVerifiedAudioTrackDoesNotResolveAnIncompleteMovieTrackList(bool exceedsChildLimit)
    {
        var audio = IsoTrack("soun");
        var video = IsoTrack("vide");
        var padding = exceedsChildLimit
            ? Enumerable.Repeat(IsoBox("free"u8, []), IsoMediaProbe.MaximumMovieChildren).SelectMany(box => box).ToArray()
            : [];
        byte[] movie = [.. BuildIso("isom"), .. IsoBox("moov"u8, [.. audio, .. padding, .. video])];
        var available = movie.AsSpan(0, exceedsChildLimit ? movie.Length : movie.Length - video.Length + 4);

        Assert.Equal("mp4", MediaSniffer.Detect(available).Extension);
        var measured = MediaSniffer.InspectStream(available);
        Assert.Equal("mp4", measured.Format.Extension);
        Assert.Equal(movie.Length, measured.MinimumSize);
        Assert.False(measured.InspectionLimited);
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("media_cache")]
    public void AudioFilterRecoversNeutralMp4WithAConfirmedAudioTrack(string database)
    {
        using var fixture = new RecoveryFixture();
        // Place the movie metadata outside the streamed prefix to exercise the verified header reader.
        byte[] audio = [.. BuildIso("mp42", "isom"), .. IsoBox("free"u8, new byte[8192]),
            .. IsoBox("moov"u8, IsoTrack("soun"))];
        fixture.Add(database, new CacheKey(0x10000, 0x10000), audio);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        Assert.Equal(MediaKind.Audio, Assert.Single(session.Scan().Items).Format.Kind);
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            Kinds = [MediaKind.Audio],
            ScanOrphans = false,
        }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        var file = Assert.Single(cli.Items);
        Assert.Equal("m4a", file.Format.Extension);
        Assert.Equal(audio, File.ReadAllBytes(file.OutputPath!));
    }

    [Theory]
    [InlineData(12, 0)]
    [InlineData(12, StreamingLayout.PartSize - 12)]
    [InlineData(15, 0)]
    [InlineData(16, 0)]
    [InlineData(24, 0)]
    public void ARecognizedMajorBrandPreservesTheDeclaredFileTypeBoxSize(int retained, int offset)
    {
        using var fixture = new RecoveryFixture();
        var bytes = new byte[offset + retained];
        if (offset > 0)
        {
            BinaryPrimitives.WriteInt32BigEndian(bytes, offset);
            "free"u8.CopyTo(bytes.AsSpan(4));
        }
        var ftyp = BuildIso("isom", "isommp42");
        ftyp.AsSpan(0, retained).CopyTo(bytes.AsSpan(offset));
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), bytes);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("mp4", item.Format.Extension);
        Assert.Equal(offset + ftyp.Length, item.MinimumExpectedSize);
        var selected = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report;
        var batch = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, MinimumCoverage = 1 })
            .RunWithPasscode(fixture.Source, "");
        Assert.Equal(retained == ftyp.Length, selected.Items.Any());
        Assert.Equal(retained == ftyp.Length, batch.Items.Any());
    }

    [Fact]
    public void NestedTrackSamplesCannotDisplaceTopLevelExtentEvidenceWhenASliceIsEvicted()
    {
        const int declaredSize = 12 * 1024 * 1024;
        var first = new byte[StreamingLayout.InSlice];
        var second = new byte[3 * 1024 * 1024];
        var tracks = Enumerable.Repeat(IsoTrack("soun"), 12).SelectMany(track => track).ToArray();
        byte[] head = [.. BuildIso("isom"), .. IsoBox("free"u8, new byte[8192]), .. IsoBox("moov"u8, tracks)];
        head.CopyTo(first, 0);
        var offset = head.Length;
        var padding = IsoBox("free"u8, []);
        // Keep the final mdat inside the top-level box budget, after the nested track reads.
        for (var index = 3; index < IsoMediaProbe.MaximumBoxes - 1; index++, offset += padding.Length)
        {
            padding.CopyTo(first, offset);
        }
        BinaryPrimitives.WriteInt32BigEndian(first.AsSpan(offset), declaredSize - offset);
        "mdat"u8.CopyTo(first.AsSpan(offset + 4));
        var opened = new HashSet<CacheKey>();
        var plan = StreamedFilePlanner.BuildPlan([Entry(1, first), Entry(2, second)], entry =>
            opened.Add(entry.Key) ? entry.Key.Low == 1 ? first : second : null);

        Assert.Equal("m4a", plan.Format.Extension);
        Assert.Equal(declaredSize, plan.MinimumExpectedSize);
        Assert.True(plan.HasGaps);
        Assert.False(plan.InspectionLimited);

        static CacheEntry Entry(ulong slice, byte[] bytes) => new(new CacheKey(0x10000, slice), PlaceId.Empty,
            bytes.Length, XxHash32.Compute(bytes), 0, default, default, 0);
    }

    [Fact]
    public void AnOpenSessionKeepsConfirmedAudioWhenItsMovieMetadataIsEvicted()
    {
        using var fixture = new RecoveryFixture();
        const int movieOffset = 2 * StreamingLayout.InSlice;
        var first = new byte[StreamingLayout.InSlice];
        var fileType = BuildIso("mp42", "isom");
        fileType.CopyTo(first, 0);
        BinaryPrimitives.WriteInt32BigEndian(first.AsSpan(fileType.Length), movieOffset - fileType.Length);
        "mdat"u8.CopyTo(first.AsSpan(fileType.Length + 4));
        var movie = IsoBox("moov"u8, IsoTrack("soun"));
        var key = new CacheKey(0x10000, 0x10000);
        var lastKey = key.WithLowDelta(3);
        fixture.Add("media_cache", key.WithLowDelta(1), first);
        fixture.Add("media_cache", key.WithLowDelta(2), new byte[StreamingLayout.InSlice]);
        fixture.Add("media_cache", lastKey, movie);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal(MediaKind.Audio, item.Format.Kind);
        RecoveryObservation? latest = null;
        session.Observed += observation => latest = observation;
        File.Move(fixture.Place(lastKey), Path.Combine(fixture.Root, "evicted-movie"));

        using var fresh = new RecoverySession(fixture.Source);
        Assert.Equal("mp4", Assert.Single(fresh.Scan().Items).Format.Extension);
        using var preview = session.CreatePreview(item);
        Assert.Equal(".m4a", Path.GetExtension(preview.Path));
        Assert.Equal(MediaKind.Audio, latest?.Format.Kind);
        Assert.Equal(movieOffset, latest?.CachedBytes);
        var exported = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(item.Format, exported.Format);
        Assert.True(exported.IsPartial);
        Assert.EndsWith(".partial.m4a", exported.OutputPath);
    }

    [Theory]
    [InlineData("isom")]
    [InlineData("XAVC")]
    public void VerifiedVideoCanReplacePriorAudioEvidence(string brand)
    {
        var incomplete = IsoBox("trak"u8, IsoBox("mdia"u8, []));
        byte[] bytes = [.. BuildIso(brand), .. IsoBox("moov"u8, [.. incomplete, .. IsoTrack("vide")])];
        var entry = new CacheEntry(new CacheKey(0x10000, 0x10000), new PlaceId([1, 2, 3, 4, 5, 6, 7]),
            bytes.Length, XxHash32.Compute(bytes), 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0);
        var plan = StreamedFilePlanner.BuildPlan([entry], _ => bytes);

        Assert.Equal("mp4", VerifiedStreamRead.FromPlan(plan, MediaSniffer.Detect(BuildIso("M4A "))).Format.Extension);
    }

    [Theory]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'><circle r='4'/></svg>", "svg")]
    [InlineData("\uFEFF<?xml version='1.0'?><!-- drawing --><s:svg xmlns:s='http://www.w3.org/2000/svg'/>", "svg")]
    [InlineData("<svg><!-- audio visualizer begins", "svg")]
    [InlineData("<!doctype html><html><body><svg xmlns='http://www.w3.org/2000/svg'/></body></html>", "bin")]
    [InlineData("<?xml version='1.0'?><receipt><format>svg</format></receipt>", "bin")]
    [InlineData("<svg-document/>", "bin")]
    [InlineData("<svg xmlns='urn:other-document'/>", "bin")]
    public void SvgDetectionUsesTheDocumentRoot(string document, string extension)
    {
        var bytes = Encoding.UTF8.GetBytes(document);
        Assert.Equal(extension, MediaSniffer.Detect(bytes).Extension);
        Assert.Equal(extension, MediaSniffer.InspectStream(bytes).Format.Extension);
    }

    private static byte[] IsoTrack(string handler)
    {
        var body = new byte[25];
        Encoding.ASCII.GetBytes(handler, body.AsSpan(8));
        return IsoBox("trak"u8, IsoBox("mdia"u8, IsoBox("hdlr"u8, body)));
    }

    private static byte[] IsoBox(ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        var result = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, result.Length);
        type.CopyTo(result.AsSpan(4));
        body.CopyTo(result.AsSpan(8));
        return result;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Utf16XmlRecognizesOnlyAStandaloneSvgRoot(bool bigEndian)
    {
        var encoding = new System.Text.UnicodeEncoding(bigEndian, byteOrderMark: true);
        byte[] svg = [.. encoding.GetPreamble(), .. encoding.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'/>")];
        byte[] html = [.. encoding.GetPreamble(), .. encoding.GetBytes("<html><svg/></html>")];
        Assert.Equal(MediaKind.Image, MediaSniffer.Detect(svg).Kind);
        Assert.Equal("svg", MediaSniffer.Detect(svg).Extension);
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(html));
    }

    [Fact]
    public void ContainerVerificationObservesCancellationBetweenBlocks()
    {
        const int version = 1_002_000, size = 256 * 1024;
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelAfterRead(TdfContainer.Write(version, new byte[size]), cancellation) { Position = 8 };
        var error = Assert.Throws<OperationCanceledException>(() => TdfContainer.VerifySignature(stream, version, size, [], cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, stream.Reads);
        Assert.InRange(stream.Position, 9L, size - 1L);
    }

    private sealed class CancelAfterRead(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes)
    {
        public int Reads { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            Reads++;
            var length = base.Read(buffer);
            cancellation.Cancel();
            return length;
        }
    }

    [Fact]
    public void ExtendedSizeAndBrandlessQuickTimeAtomsAreRecognisedFromAPrefix()
    {
        byte[] extended = [0, 0, 0, 1, .. "ftyp"u8, 0, 0, 0, 0, 0, 0, 0, 28, .. "qt  "u8, 0, 0, 0, 0];
        byte[] classic = [0, 0, 0, 8, .. "wide"u8, 0, 1, 0, 8, .. "mdat"u8, 42];
        byte[] movie = [0, 0, 0, 64, .. "moov"u8, 0, 0, 0, 56, .. "mvhd"u8];
        Assert.All(new[] { extended, classic, movie }, bytes =>
        {
            Assert.Equal("mov", MediaSniffer.Detect(bytes).Extension);
            Assert.Equal("mov", MediaSniffer.DetectPrefix(bytes).Extension);
        });
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(extended[..15]));
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(classic[..12]));
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect("moov in ordinary text"u8));
        movie[11] = 88; // The child atom would extend beyond the movie atom.
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(movie));
    }

    [Theory]
    [InlineData("mdat")]
    [InlineData("free")]
    public void CompleteQuickTimeCanIdentifyItsMovieAtomBeyondTheOrdinarySignatureWindow(string firstAtom)
    {
        const int leadingSize = 1024;
        var bytes = new byte[leadingSize + 16];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, leadingSize);
        System.Text.Encoding.ASCII.GetBytes(firstAtom, bytes.AsSpan(4, 4));
        byte[] movie = [0, 0, 0, 16, .. "moov"u8, 0, 0, 0, 8, .. "mvhd"u8];
        movie.CopyTo(bytes, leadingSize);

        Assert.Equal("mov", MediaSniffer.Detect(bytes).Extension);
        Assert.Equal("mov", MediaSniffer.DetectPrefix(bytes).Extension);
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(bytes.AsSpan(0, 512)));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ClassicQuickTimeWalksOpaqueAtomsBeforeItsMovieAndHeader(bool leadingUuid, bool leadingUserData)
    {
        byte[] leading = leadingUuid ? [0, 0, 0, 24, .. "uuid"u8, .. new byte[16]] : [];
        byte[] userData = leadingUserData ? [0, 0, 0, 8, .. "udta"u8] : [];
        byte[] movie = [0, 0, 0, (byte)(16 + userData.Length), .. "moov"u8, .. userData, 0, 0, 0, 8, .. "mvhd"u8];
        byte[] bytes = [.. leading, .. movie, 0, 0, 0, 9, .. "mdat"u8, 7];
        Assert.Equal("mov", MediaSniffer.Detect(bytes).Extension);
        var inspection = MediaSniffer.InspectStream(bytes);
        Assert.Equal("mov", inspection.Format.Extension);
        Assert.Equal(bytes.Length, inspection.MinimumSize);

        bytes[leading.Length + movie.Length - 5] = 9; // The movie-header child crosses the parent boundary.
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(bytes));
    }

    [Fact]
    public void OpusRequiresAnIdentificationPacketAtTheStartOfTheFirstOggPage()
    {
        var page = new byte[1400];
        "OggS"u8.CopyTo(page);
        page[5] = 2;
        page[26] = 1;
        page[27] = 19;
        "OpusHead"u8.CopyTo(page.AsSpan(28));
        page[36] = 1;
        page[37] = 2;
        Assert.Equal("opus", MediaSniffer.DetectPrefix(page).Extension);
        Assert.Equal("ogg", MediaSniffer.Detect(page.AsSpan(0, 35)).Extension);
        page[5] = 1;
        Assert.Equal("ogg", MediaSniffer.Detect(page).Extension);
        page[5] = 2;
        page[27] = 7; // The magic cannot extend into the next packet.
        Assert.Equal("ogg", MediaSniffer.Detect(page).Extension);
        page[27] = 30;
        "\u0001vorbis"u8.CopyTo(page.AsSpan(28));
        "OpusHead"u8.CopyTo(page.AsSpan(1040));
        Assert.Equal("ogg", MediaSniffer.Detect(page).Extension);
        Assert.Equal("ogg", MediaSniffer.DetectPrefix(page).Extension);
    }

    [Fact]
    public void AGzippedLottieStickerBecomesTgs()
    {
        const string json = """{"v":"5.7.4","fr":30,"ip":0,"op":60,"w":512,"h":512,"layers":[]}""";
        var format = MediaSniffer.Detect(Gzip(json));

        Assert.Equal("tgs", format.Extension);
        Assert.Equal(MediaKind.Animation, format.Kind);
    }

    [Fact]
    public void ARealGzipArchiveStaysGz()
    {
        const string payload = "just some text, not lottie, definitely not a sticker payload";

        Assert.Equal("gz", MediaSniffer.Detect(Gzip(payload)).Extension);
    }

    [Theory]
    [InlineData("matroska", "mkv")]
    [InlineData("webm", "webm")]
    [InlineData("other", "bin")]
    public void EbmlReadsOnlyTheHeaderDocTypeEvenAfterALongVoid(string docType, string expected)
    {
        var type = System.Text.Encoding.ASCII.GetBytes(docType);
        // An EBML Void can move DocType outside the generic 512-byte signature window.
        byte[] children = [0xec, 0x44, 0, .. new byte[1024], 0x42, 0x82, (byte)(0x80 | type.Length), .. type];
        byte[] data = [0x1a, 0x45, 0xdf, 0xa3, (byte)(0x40 | children.Length >> 8), (byte)children.Length,
            .. children, .. "webm"u8];
        Assert.Equal(expected, MediaSniffer.Detect(data).Extension);
        Assert.Equal(expected, MediaSniffer.DetectPrefix(data).Extension);
    }

    [Fact]
    public void UnknownBytesAreReportedAsBinary()
    {
        var head = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x11, 0x22, 0x33 };

        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(head));
        Assert.False(MediaSniffer.LooksLikeMedia(head));
    }

    [Fact]
    public void VeryShortInputIsNeverMisidentified()
    {
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect([]));
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect([0xFF]));
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect([0xFF, 0xD8]));
    }

    [Fact]
    public void ByteSizeParsesTheUsualSuffixes()
    {
        Assert.True(ByteSize.TryParse("512", out var plain));
        Assert.Equal(512, plain);

        Assert.True(ByteSize.TryParse("4KB", out var kb));
        Assert.Equal(4096, kb);

        Assert.True(ByteSize.TryParse("2 MB", out var mb));
        Assert.Equal(2 * 1024 * 1024, mb);

        Assert.True(ByteSize.TryParse("1g", out var gb));
        Assert.Equal(1024L * 1024 * 1024, gb);

        Assert.True(ByteSize.TryParse("1.5MB", out var fractional));
        Assert.Equal(1_572_864, fractional);
        Assert.True(ByteSize.TryParse("0 B", out var zero));
        Assert.Equal(0, zero);
        Assert.True(ByteSize.TryParse("9223372036854775807B", out var maximum));
        Assert.Equal(long.MaxValue, maximum);

        Assert.False(ByteSize.TryParse("8589934592GB", out _));
        Assert.False(ByteSize.TryParse("-0.5B", out _));
        Assert.False(ByteSize.TryParse("banana", out _));
        Assert.Equal("1.5 MB", ByteSize.Format(1_572_864));

        const long terabyte = 1L << 40;
        Assert.Equal("1 TB", ByteSize.Format(terabyte));
        Assert.True(ByteSize.TryParse(ByteSize.Format(terabyte), out var formatted));
        Assert.Equal(terabyte, formatted);
        Assert.True(ByteSize.TryParse("1.5t", out var fractionalTerabytes));
        Assert.Equal(terabyte + terabyte / 2, fractionalTerabytes);
    }

    [Fact]
    public void TdfContainerDetectsATamperedPayload()
    {
        var payload = new byte[] { 0, 0, 0, 1, 42, 0, 0, 0, 2 };
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        try
        {
            var container = TdfContainer.Write(1234, payload);
            File.WriteAllBytes(path, container);

            var read = TdfContainer.Read(path);
            Assert.Equal(1234, read.Version);
            Assert.Equal(payload, read.Payload);

            container[10] ^= 0xFF;
            File.WriteAllBytes(path, container);
            Assert.Throws<InvalidDataException>(() => TdfContainer.Read(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void QtDataStreamReadsBigEndianByteArrays()
    {
        var stream = new byte[] { 0, 0, 0, 3, 1, 2, 3, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 1, 9 };
        var reader = new QtDataStreamReader(stream);

        Assert.Equal(new byte[] { 1, 2, 3 }, reader.ReadByteArray());
        Assert.Empty(reader.ReadByteArray());   // 0xFFFFFFFF means null
        Assert.Equal(new byte[] { 9 }, reader.ReadByteArray());
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void QtDataStreamRejectsATruncatedArray()
    {
        // A ref struct cannot be captured by a lambda or a method group, so the
        // expected exception is checked by hand.
        var truncated = new QtDataStreamReader([0, 0, 0, 10, 1, 2]);
        try
        {
            _ = truncated.ReadByteArray();
            Assert.Fail("expected an InvalidDataException for a truncated QByteArray");
        }
        catch (InvalidDataException)
        {
            Assert.Equal(0, truncated.Position);
            Assert.Equal(6, truncated.Remaining);
        }
    }

    private static byte[] BuildRiff(string form)
    {
        var result = new byte[16];
        "RIFF"u8.CopyTo(result.AsSpan(0, 4));
        System.Text.Encoding.ASCII.GetBytes(form).CopyTo(result.AsSpan(8, 4));
        return result;
    }

    private static byte[] BuildIso(string brand, string compatible = "")
    {
        var result = new byte[16 + compatible.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, result.Length);
        "ftyp"u8.CopyTo(result.AsSpan(4, 4));
        System.Text.Encoding.ASCII.GetBytes(brand).CopyTo(result.AsSpan(8, 4));
        System.Text.Encoding.ASCII.GetBytes(compatible, result.AsSpan(16));
        return result;
    }

    private static byte[] Gzip(string payload)
    {
        using var output = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(
                   output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(payload);
            gzip.Write(bytes, 0, bytes.Length);
        }

        return output.ToArray();
    }
}
