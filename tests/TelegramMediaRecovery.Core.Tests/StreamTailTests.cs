using System.Buffers.Binary;
using System.Text.Json;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class StreamTailTests
{
    [Fact]
    public void AShortOrphanWaveStillCountsItsDeclaredLength()
    {
        using var fixture = new RecoveryFixture();
        const int originalSize = 32_044;
        var complete = RecoveryFixture.Wave(61, originalSize);
        fixture.WriteBinlog("media_cache", BinlogBuilder.Header(false));
        fixture.WritePlace("media_cache", PlaceId.FromHex("01020304050607"), complete[..16]);
        var localKey = LocalKeyLoader.Load(fixture.Source, "");
        var permissive = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, MinimumCoverage = 0 })
            .Run(fixture.Source, localKey);
        var orphan = Assert.Single(permissive.Items);
        Assert.True(orphan.IsPartial);
        Assert.Equal(originalSize, orphan.MinimumExpectedSize);
        Assert.Equal(1d / originalSize, orphan.Coverage);
        Assert.Equal(complete[..16], File.ReadAllBytes(orphan.OutputPath!));

        var strict = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, MinimumCoverage = 1 })
            .Run(fixture.Source, localKey);
        Assert.Empty(strict.Items);
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(strict.Skipped).Reason);
    }

    [Theory]
    [InlineData(128 * 1024, 512 * 1024)]
    [InlineData(1024 * 1024, 512 * 1024)]
    [InlineData(1024 * 1024, 1024 * 1024)]
    public void AnAlignedContinuousPreloadTableRecoversTheExactMediaBytes(int partSize, int serializedSize)
    {
        using var fixture = new RecoveryFixture();
        var count = (serializedSize + partSize - 1) / partSize;
        var bytes = Movie(serializedSize - sizeof(uint) - 2 * sizeof(uint) * count);
        var table = Parts(Enumerable.Range(0, count).Select(index =>
        {
            var offset = index * partSize;
            return (offset, bytes[offset..Math.Min(offset + partSize, bytes.Length)]);
        }));
        Assert.Equal(serializedSize, table.Length);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), table);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("mp4", item.Format.Extension);
        Assert.Equal(bytes, session.ReadPreviewBytes(item));
        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            Kinds = [MediaKind.Video],
            MinimumCoverage = 1,
        }).RunWithPasscode(fixture.Source, "");
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(report.Items).OutputPath!));
    }

    [Theory]
    [InlineData("wave")]
    [InlineData("id3")]
    [InlineData("mp4")]
    [InlineData("mp4-large")]
    [InlineData("mp4-sony")]
    [InlineData("mov-free")]
    [InlineData("mov-skip")]
    [InlineData("mov-long-free")]
    [InlineData("mp4-many-small-boxes")]
    [InlineData("mp4-many-late-boxes")]
    [InlineData("mov-many-late-boxes")]
    [InlineData("webp")]
    [InlineData("avi")]
    [InlineData("webm")]
    [InlineData("matroska")]
    [InlineData("webm-large-header")]
    public void DeclaredMissingTailIsFilteredWithoutPaddingTheOutput(string kind)
    {
        using var fixture = new RecoveryFixture();
        const int original = 16_384, cached = 12_288;
        var bytes = kind switch
        {
            "mp4" or "mp4-large" or "mp4-sony" => Movie(original, kind == "mp4-large"),
            "mov-free" or "mov-skip" => ClassicMovie(original, kind == "mov-free" ? "free"u8 : "skip"u8),
            "mov-long-free" => ClassicMovie(original, "free"u8, padding: 8192),
            "mp4-many-small-boxes" => MovieWithSmallBoxes(original),
            "mp4-many-late-boxes" or "mov-many-late-boxes" => MovieWithLateBoxes(original, 160, kind.StartsWith("mp4", StringComparison.Ordinal)),
            "webm" or "webm-large-header" or "matroska" => EbmlMovie(original,
                kind == "matroska" ? "matroska"u8 : "webm"u8, kind == "webm-large-header" ? 8192 : 0),
            "id3" => new byte[original],
            _ => RecoveryFixture.Wave(61),
        };
        if (kind == "webp") { "WEBPVP8L"u8.CopyTo(bytes.AsSpan(8)); }
        if (kind == "avi") { "AVI LIST"u8.CopyTo(bytes.AsSpan(8)); }
        if (kind == "id3")
        {
            // ID3v2.3 declares a 16,374-byte tag body after its ten-byte header.
            byte[] titleTag = [.. "ID3"u8, 3, 0, 0, 0, 0, 0x7f, 0x76, .. "TIT2"u8, 0, 0, 0, 2, 0, 0, 0, (byte)'A'];
            titleTag.CopyTo(bytes, 0);
        }
        if (kind == "mp4-sony")
        {
            byte[] fileType = [0, 0, 0, 28, .. "ftypMSNV"u8, 0, 0, 0, 0, .. "MSNVisomiso2"u8];
            fileType.CopyTo(bytes, 0);
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(fileType.Length), original - fileType.Length);
            "mdat"u8.CopyTo(bytes.AsSpan(fileType.Length + 4));
        }
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), bytes[..cached]);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.True(item.HasGaps);
        Assert.Equal(bytes[..cached], session.ReadPreviewBytes(item));
        using var preview = session.CreatePreview(item);
        Assert.Equal(cached, new FileInfo(preview.Path).Length);
        var strict = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true);
        Assert.Equal(SkipReason.MissingFragments, Assert.Single(strict.Report.Skipped).Reason);
        var loose = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.True(loose.IsPartial);
        Assert.Equal(original, loose.MinimumExpectedSize);
        Assert.Equal(0.75, loose.Coverage);
        Assert.Equal(bytes[..cached], File.ReadAllBytes(loose.OutputPath!));
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumCoverage = 1,
            ScanOrphans = false,
        }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(cli.Skipped).Reason);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 8192)]
    [InlineData(false, 0)]
    public void ConcatenatedMatroskaIncludesTheSecondSegmentsDeclaredExtent(bool truncated, int headerPadding)
    {
        using var fixture = new RecoveryFixture();
        var first = EbmlMovie(8192, "matroska"u8, 0);
        var second = EbmlMovie(12_288, "matroska"u8, headerPadding);
        byte[] cached = [.. first, .. second.AsSpan(0, truncated ? headerPadding + 1024 : second.Length)];
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), cached);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal(first.Length + second.Length, item.MinimumExpectedSize);
        var desktop = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report;
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumCoverage = 1,
            ScanOrphans = false,
        }).RunWithPasscode(fixture.Source, "");

        if (truncated)
        {
            Assert.Empty(desktop.Items);
            Assert.Equal(SkipReason.MissingFragments, Assert.Single(desktop.Skipped).Reason);
            Assert.Empty(cli.Items);
            Assert.Equal(SkipReason.MostlyMissing, Assert.Single(cli.Skipped).Reason);
        }
        else
        {
            Assert.Equal(cached, File.ReadAllBytes(Assert.Single(desktop.Items).OutputPath!));
            Assert.Equal(cached, File.ReadAllBytes(Assert.Single(cli.Items).OutputPath!));
        }
    }

    [Fact]
    public void StrictExportUsesTheWebmDocumentTypeBeyondTheFirstCachedRange()
    {
        using var fixture = new RecoveryFixture();
        var first = EbmlMovie(160 * 1024, "webm"u8, 140 * 1024, docTypeAfterPadding: true);
        var second = EbmlMovie(16 * 1024, "webm"u8, 0);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), [.. first, .. second.AsSpan(0, 512)]);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("webm", item.Format.Extension);
        Assert.Equal(first.Length + second.Length, item.MinimumExpectedSize);
        var desktop = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report;
        Assert.Equal(SkipReason.MissingFragments, Assert.Single(desktop.Skipped).Reason);
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumCoverage = 1,
            ScanOrphans = false,
        }).RunWithPasscode(fixture.Source, "");
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(cli.Skipped).Reason);
    }

    [Theory]
    [InlineData(1)] // Only the beginning of the next EBML ID survived.
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(13)] // The DocType value ends partway through its declared payload.
    [InlineData(15)] // The next document has a complete EBML header but no Segment.
    [InlineData(20)] // The Segment size field ends mid-read.
    public void StrictExportRejectsAnIncompleteWebmSuccessor(int successorBytes)
    {
        var first = EbmlMovie(160 * 1024, "webm"u8, 140 * 1024, docTypeAfterPadding: true);
        var second = EbmlMovie(16 * 1024, "webm"u8, 0);
        var (item, desktop, cli) = StrictEbmlExport([.. first, .. second.AsSpan(0, successorBytes)]);

        Assert.Equal("webm", item.Format.Extension);
        Assert.True(item.InspectionLimited);
        Assert.Equal(SkipReason.InspectionIncomplete, Assert.Single(desktop.Skipped).Reason);
        Assert.Equal(SkipReason.InspectionIncomplete, Assert.Single(cli.Skipped).Reason);
    }

    [Fact]
    public void StrictExportKeepsWebmWhenTrailingBytesAreNotAnEbmlId()
    {
        var first = EbmlMovie(1024, "webm"u8, 0);
        var (item, desktop, cli) = StrictEbmlExport([.. first, 0x1A, 0x45, 0x00]);

        Assert.False(item.InspectionLimited);
        Assert.Single(desktop.Items);
        Assert.Single(cli.Items);
    }

    [Fact]
    public void TheLastInspectedEbmlSegmentStillContributesItsDeclaredEnd()
    {
        var movie = EbmlMovie(4096, "webm"u8, 0);
        const int headerSize = 15; // Four-byte ID, four-byte size, seven-byte WebM DocType.
        var voids = Enumerable.Repeat<byte[]>([0xEC, 0x80], EbmlMediaProbe.MaximumElements).SelectMany(v => v).ToArray();
        var (item, desktop, cli) = StrictEbmlExport([.. movie.AsSpan(0, headerSize), .. voids, .. movie.AsSpan(headerSize, 64)]);

        Assert.True(item.InspectionLimited);
        Assert.Equal(movie.Length + voids.Length, item.MinimumExpectedSize);
        Assert.Equal(SkipReason.MissingFragments, Assert.Single(desktop.Skipped).Reason);
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(cli.Skipped).Reason);
    }

    [Fact]
    public void AnIncompleteFirstDocTypeKeepsTheGenericFormatAndIsNotFullyInspected()
    {
        var first = EbmlMovie(1024, "webm"u8, 0);
        var (item, desktop, cli) = StrictEbmlExport(first[..13]);

        Assert.Equal("mkv", item.Format.Extension);
        Assert.True(item.InspectionLimited);
        Assert.Empty(desktop.Items);
        Assert.Empty(cli.Items);
    }

    [Fact]
    public void AnOpenSessionKeepsVerifiedWebmWhenTheDocTypeSliceIsEvicted()
    {
        using var fixture = new RecoveryFixture();
        const int split = StreamingLayout.InSlice;
        var movie = EbmlMovie(StreamingLayout.MaxOnlyInHeader + 1024, "webm"u8, split, docTypeAfterPadding: true);
        var first = new CacheKey(0x10000, 0x10001);
        var last = first.WithLowDelta(1);
        fixture.Add("media_cache", first, movie[..split]);
        fixture.Add("media_cache", last, movie[split..]);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("webm", item.Format.Extension);
        RecoveryObservation? latest = null;
        session.Observed += observation => latest = observation;
        var held = Path.Combine(fixture.Root, "held");
        File.Move(fixture.Place(last), held);
        using var fresh = new RecoverySession(fixture.Source);
        Assert.Equal("mkv", Assert.Single(fresh.Scan().Items).Format.Extension);

        using var preview = session.CreatePreview(item);
        Assert.Equal(".webm", Path.GetExtension(preview.Path));
        Assert.Equal(item.Format, latest?.Format);
        Assert.True(latest?.InspectionLimited);
        var partial = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.EndsWith(".partial.webm", partial.OutputPath);
        Assert.True(partial.IsPartial);
        Assert.Equal(movie.Length, partial.MinimumExpectedSize);

        File.Move(held, fixture.Place(last));
        var restored = Assert.Single(session.Export([item], fixture.Output, null, default, UiLanguage.English, true).Report.Items);
        Assert.Equal(item.Format, restored.Format);
        Assert.False(latest?.InspectionLimited);
        Assert.Equal(movie, File.ReadAllBytes(restored.OutputPath!));
    }

    [Fact]
    public void AVerifiedMatroskaDocTypeOverridesEarlierWebmEvenWithoutItsSegment()
    {
        var webm = MediaSniffer.Detect(EbmlMovie(1024, "webm"u8, 0));
        var header = EbmlMovie(1024, "matroska"u8, 0)[..19];
        var plan = StreamedFilePlanner.BuildPlan([Entry(0, header)], _ => header);

        Assert.True(plan.InspectionLimited);
        Assert.Equal("mkv", VerifiedStreamRead.FromPlan(plan, webm).Format.Extension);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StrictExportPreservesVerifiedWebmWithManyHeaderElements(bool unknownSegmentSize)
    {
        const int voidCount = 32;
        var movie = EbmlMovie(1024, "webm"u8, 0, leadingEmptyVoids: voidCount);
        if (unknownSegmentSize)
        {
            const int segmentSizeOffset = 8 + voidCount * 2 + 7 + 4;
            BinaryPrimitives.WriteUInt32BigEndian(movie.AsSpan(segmentSizeOffset), 0x1FFFFFFF);
        }
        var (item, desktop, cli) = StrictEbmlExport(movie);

        Assert.Equal("webm", item.Format.Extension);
        Assert.False(item.InspectionLimited);
        Assert.Equal(movie.Length, Assert.Single(desktop.Items).Size);
        Assert.Equal(movie.Length, Assert.Single(cli.Items).Size);
    }

    private static (RecoveryItem Item, ExtractionReport Desktop, ExtractionReport Cli) StrictEbmlExport(byte[] bytes)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), bytes);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        var desktop = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report;
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumCoverage = 1,
            ScanOrphans = false,
        }).RunWithPasscode(fixture.Source, "");
        return (item, desktop, cli);
    }

    private static byte[] EbmlMovie(int size, ReadOnlySpan<byte> docType, int padding, bool docTypeAfterPadding = false,
        int leadingEmptyVoids = 0)
    {
        var bytes = new byte[size];
        byte[] type = [0x42, 0x82, (byte)(0x80 | docType.Length), .. docType];
        var voidLength = padding == 0 ? 0 : 5 + padding;
        var headerLength = leadingEmptyVoids * 2 + type.Length + voidLength;
        BinaryPrimitives.WriteUInt32BigEndian(bytes, 0x1A45DFA3);
        WriteSize(bytes.AsSpan(4), headerLength);
        var header = bytes.AsSpan(8, headerLength);
        for (var index = 0; index < leadingEmptyVoids; index++)
        {
            header[0] = 0xEC;
            header[1] = 0x80;
            header = header[2..];
        }
        type.CopyTo(docTypeAfterPadding ? header[voidLength..] : header);
        if (padding != 0)
        {
            // A Void element brings the Segment past the prefix retained by the catalog.
            var gap = docTypeAfterPadding ? header : header[type.Length..];
            gap[0] = 0xEC;
            WriteSize(gap[1..], padding);
        }
        var segment = bytes.AsSpan(8 + headerLength);
        BinaryPrimitives.WriteUInt32BigEndian(segment, 0x18538067);
        WriteSize(segment[4..], segment.Length - 8);
        return bytes;

        static void WriteSize(Span<byte> destination, int length) =>
            BinaryPrimitives.WriteUInt32BigEndian(destination, (uint)length | 0x10000000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportsMergeCachedPartsAndDescribeBothInteriorAndTrailingGaps(bool useExtractionEngine)
    {
        using var fixture = new RecoveryFixture();
        var media = RecoveryFixture.Wave(71);
        var parts = Parts([(0, media[..4096]), (2048, media[2048..6144]), (8192, media[8192..12288])]);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), parts);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var scanned = Assert.Single(session.Scan().Items);

        foreach (var rejectGaps in new[] { false, true })
        {
            var report = useExtractionEngine
                ? new ExtractionEngine(new ExtractionOptions
                {
                    OutputDirectory = fixture.Output,
                    MinimumCoverage = rejectGaps ? 1 : 0.05,
                    WriteJsonManifest = true,
                }).RunWithPasscode(fixture.Source, "")
                : session.Export([scanned], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: rejectGaps).Report;

            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
            var row = Assert.Single(manifest.RootElement.GetProperty(rejectGaps ? "Skipped" : "Files").EnumerateArray());
            Assert.Equal(16384, row.GetProperty("MinimumExpectedSize").GetInt64());
            Assert.Equal(0.625, row.GetProperty("Coverage").GetDouble());
            Assert.Equal([(0L, 6144L), (8192L, 4096L)], ReadRanges(row, "CachedRanges"));
            Assert.Equal([(6144L, 2048L), (12288L, 4096L)], ReadRanges(row, "MissingRanges"));
            Assert.Empty(ReadRanges(row, "UnverifiedRanges"));
            Assert.True(row.GetProperty("OriginalLengthUnknown").GetBoolean());

            var csv = File.ReadAllLines(Path.Combine(report.OutputDirectory, rejectGaps ? "skipped.csv" : "manifest.csv"));
            var values = Reporting.JsonManifestWriter.SplitCsvLine(Assert.Single(csv.Skip(1)));
            var columns = csv[0].Split(',');
            Assert.Equal(columns.Length, values.Count);
            Assert.Equal("0:6144|8192:4096", values[Array.IndexOf(columns, "cached_ranges")]);
            Assert.Equal("6144:2048|12288:4096", values[Array.IndexOf(columns, "missing_ranges")]);
            Assert.Equal("[]", values[Array.IndexOf(columns, "unverified_ranges")]);
            if (rejectGaps)
            {
                Assert.Empty(report.Items);
                Assert.Equal(useExtractionEngine ? "MostlyMissing" : "MissingFragments", row.GetProperty("Reason").GetString());
                Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("Detail").GetString()));
            }
            else
            {
                Assert.Empty(report.Skipped);
                var output = File.ReadAllBytes(Assert.Single(report.Items).OutputPath!);
                Assert.Equal(media[..6144], output[..6144]);
                Assert.Equal(new byte[2048], output[6144..8192]);
                Assert.Equal(media[8192..12288], output[8192..]);
            }
        }

        static (long Offset, long Length)[] ReadRanges(JsonElement row, string name) =>
            row.GetProperty(name).EnumerateArray()
                .Select(range => (range.GetProperty("Offset").GetInt64(), range.GetProperty("Length").GetInt64())).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AVerifiedOpenDmlExtensionContributesItsDeclaredEnd(bool onlyFormHeaderCached)
    {
        using var fixture = new RecoveryFixture();
        const int part = StreamingLayout.PartSize;
        const int cachedSize = 2 * part, expectedSize = 4 * part;
        var extensionOffset = onlyFormHeaderCached ? cachedSize - 12 : part;
        var original = new byte[expectedSize];
        WriteRiffHeader(original, "AVI "u8, "hdrl"u8, extensionOffset);
        WriteRiffHeader(original.AsSpan(extensionOffset), "AVIX"u8, "movi"u8, expectedSize - extensionOffset);
        var cached = original[..cachedSize];
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), cached);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.True(item.HasGaps);
        Assert.Equal(expectedSize, item.MinimumExpectedSize);
        var strict = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true);
        Assert.Equal(SkipReason.MissingFragments, Assert.Single(strict.Report.Skipped).Reason);
        var loose = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(0.5, loose.Coverage);
        Assert.Equal(cached, File.ReadAllBytes(loose.OutputPath!));
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumCoverage = 1,
            ScanOrphans = false,
        }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(cli.Skipped).Reason);

        // A different form at the same offset does not extend an AVI file.
        "WAVE"u8.CopyTo(cached.AsSpan(extensionOffset + 8));
        Assert.Equal(extensionOffset, MediaSniffer.InspectStream(cached).MinimumSize);
    }

    [Fact]
    public void A64GramTailTableAlignedTo128KiBUsesItsNativeOffsets()
    {
        using var fixture = new RecoveryFixture();
        const int largePart = 1024 * 1024;
        const int part = StreamingLayout.PartSize;
        const int tailOffset = StreamingLayout.InSlice + 3 * largePart;
        var original = RecoveryFixture.Wave(0x73, tailOffset + part - 12);
        byte[] header = [.. Map(0, original[..largePart]), 0, 0, 0, 0];
        var tail = Map(3 * largePart, original[tailOffset..]);
        Assert.Equal(part, tail.Length);
        var key = new CacheKey(0x10000, 0x10000);
        fixture.Add("media_cache", key, header);
        fixture.Add("media_cache", key.WithLowDelta(2), tail);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        var output = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            ScanOrphans = false,
        }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        foreach (var export in new[] { output, Assert.Single(cli.Items) })
        {
            var bytes = File.ReadAllBytes(export.OutputPath!);
            Assert.Equal(original.Length, bytes.Length);
            Assert.Equal(original[tailOffset..], bytes[tailOffset..]);
            Assert.Equal(0, bytes[StreamingLayout.InSlice]);
            Assert.Equal((double)(largePart + part - 12) / original.Length, export.Coverage);
        }
    }

    [Fact]
    public void AnAligned64GramHeaderTableIdentifiesMediaAtItsMappedOffset()
    {
        const int largePart = 1024 * 1024;
        const int tailOffset = 2 * largePart;
        var original = RecoveryFixture.Wave(0x73, tailOffset + StreamingLayout.PartSize - 20);
        var value = Parts([(0, original[..largePart]), (tailOffset, original[tailOffset..])]);
        Assert.Equal(0, value.Length % StreamingLayout.PartSize);

        var plan = StreamedFilePlanner.BuildPlan([Entry(0, value)], _ => value);

        Assert.True(plan.LooksLikeHeaderMap);
        Assert.Equal("wav", plan.Format.Extension);
        Assert.Equal(original.Length, plan.FileSize);
        Assert.Equal(new long[] { 0, tailOffset }, plan.AllParts().Select(part => part.Offset));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void A64GramHeaderTableCanIdentifyQuickTimeFromALaterMappedPart(int extraTailBytes)
    {
        using var fixture = new RecoveryFixture();
        const int largePart = 1024 * 1024, tailOffset = 12 * largePart, tableOverhead = 24;
        var prefix = new byte[largePart];
        BinaryPrimitives.WriteInt32BigEndian(prefix, tailOffset);
        "mdat"u8.CopyTo(prefix.AsSpan(4));
        var tail = new byte[StreamingLayout.PartSize - tableOverhead + extraTailBytes];
        byte[] movie = [0, 0, 0, 16, .. "moov"u8, 0, 0, 0, 8, .. "mvhd"u8];
        movie.CopyTo(tail, 0);
        BinaryPrimitives.WriteInt32BigEndian(tail.AsSpan(movie.Length), tail.Length - movie.Length);
        "free"u8.CopyTo(tail.AsSpan(movie.Length + 4));
        byte[] table = [.. Parts([(0, prefix), (tailOffset, tail)]), 0, 0, 0, 0];
        Assert.Equal(extraTailBytes, table.Length % StreamingLayout.PartSize);
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(prefix));
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), table);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("mov", item.Format.Extension);
        Assert.Equal(tailOffset + tail.Length, item.MinimumExpectedSize);
        var desktop = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        var cli = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = false })
            .Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        foreach (var output in new[] { desktop, Assert.Single(cli.Items) })
        {
            var bytes = File.ReadAllBytes(output.OutputPath!);
            Assert.Equal("mov", output.Format.Extension);
            Assert.Equal(tailOffset + tail.Length, bytes.Length);
            Assert.True(bytes.AsSpan(tailOffset).SequenceEqual(tail));
        }
    }

    [Fact]
    public void AnAlignedTableShapedValueCanStillBeANativeRawPart()
    {
        const int part = StreamingLayout.PartSize;
        var bytes = Map(3 * 1024 * 1024, new byte[part - 12]);
        var plan = StreamedFilePlanner.BuildPlan([Entry(2, bytes)], _ => bytes);

        Assert.True(Assert.Single(plan.Fragments).IsContiguous);
        var raw = Assert.Single(plan.AllParts());
        Assert.Equal(StreamingLayout.InSlice, raw.Offset);
        Assert.Equal(bytes, raw.Data.ToArray());
        Assert.True(plan.TailLayoutUncertain);
    }

    [Fact]
    public void StrictRecoveryReportsWhenAvailableHeadersExceedTheInspectionLimit()
    {
        using var fixture = new RecoveryFixture();
        const int part = StreamingLayout.PartSize;
        var movie = MovieWithLateBoxes(3 * part, IsoMediaProbe.MaximumBoxes, branded: true);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), movie[..part]);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.False(item.HasGaps);
        Assert.True(item.InspectionLimited);

        var report = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report;
        Assert.Empty(report.Items);
        Assert.Equal(SkipReason.InspectionIncomplete, Assert.Single(report.Skipped).Reason);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
        var skipped = Assert.Single(json.RootElement.GetProperty("Skipped").EnumerateArray());
        Assert.True(skipped.GetProperty("InspectionLimited").GetBoolean());
        Assert.Equal(1, skipped.GetProperty("Coverage").GetDouble());
        Assert.Empty(skipped.GetProperty("MissingRanges").EnumerateArray());
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumCoverage = 1,
            ScanOrphans = false,
        }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        Assert.Empty(cli.Items);
        Assert.Equal(SkipReason.InspectionIncomplete, Assert.Single(cli.Skipped).Reason);

        var permissive = session.Export([item], fixture.Output).Report;
        var loose = Assert.Single(permissive.Items);
        Assert.Equal(movie[..part], File.ReadAllBytes(loose.OutputPath!));
        using var looseJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(permissive.OutputDirectory, "manifest.json")));
        Assert.True(looseJson.RootElement.GetProperty("Files")[0].GetProperty("InspectionLimited").GetBoolean());
        Assert.Contains(UiText.English["StreamInspectionIncomplete"], File.ReadAllText(Path.Combine(permissive.OutputDirectory, "index.html")));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void TheLastInspectedHeaderStillContributesItsDeclaredEnd(bool insideMovie, bool branded)
    {
        using var fixture = new RecoveryFixture();
        const int cached = StreamingLayout.PartSize;
        const int lastHeader = cached - 8;
        var missing = insideMovie ? 100 : cached / 2;
        var bytes = new byte[cached];
        var offset = 0;
        if (branded)
        {
            byte[] fileType = [0, 0, 0, 16, .. "ftypqt  "u8, 0, 0, 0, 0];
            fileType.CopyTo(bytes, 0);
            offset = fileType.Length;
        }
        if (insideMovie)
        {
            byte[] movie = [0, 0, 0, 0, .. "moov"u8, 0, 0, 0, 8, .. "free"u8];
            movie.CopyTo(bytes, offset);
            offset += movie.Length;
        }
        var limit = insideMovie ? IsoMediaProbe.MaximumMovieChildren : IsoMediaProbe.MaximumBoxes;
        for (var box = 0; box < limit - 2; box++, offset += 8)
        {
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), 8);
            "free"u8.CopyTo(bytes.AsSpan(offset + 4));
        }
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), lastHeader - offset);
        "free"u8.CopyTo(bytes.AsSpan(offset + 4));
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(lastHeader), missing + 8);
        (insideMovie ? "mvhd"u8 : "free"u8).CopyTo(bytes.AsSpan(lastHeader + 4));

        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), bytes);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("mov", item.Format.Extension);
        Assert.True(item.InspectionLimited);
        Assert.True(item.HasGaps);
        Assert.Equal(cached + missing, item.MinimumExpectedSize);
        var loose = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.True(loose.IsPartial);
        Assert.Equal(bytes, File.ReadAllBytes(loose.OutputPath!));
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumCoverage = 0.5,
            ScanOrphans = false,
        }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        var exported = Assert.Single(cli.Items);
        Assert.True(exported.IsPartial);
        Assert.Equal(cached + missing, exported.MinimumExpectedSize);
        Assert.Equal(bytes, File.ReadAllBytes(exported.OutputPath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOpenMovieAtomStillProvesTheEndOfItsFiniteTrack(bool branded)
    {
        const int cached = StreamingLayout.PartSize, missing = 512;
        var bytes = new byte[cached];
        var start = branded ? 16 : 0;
        if (branded)
        {
            byte[] fileType = [0, 0, 0, 16, .. "ftypqt  "u8, 0, 0, 0, 0];
            fileType.CopyTo(bytes, 0);
        }
        const int movie = cached - 24;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(start), movie - start);
        "mdat"u8.CopyTo(bytes.AsSpan(start + 4));
        "moov"u8.CopyTo(bytes.AsSpan(movie + 4));
        byte[] movieHeader = [0, 0, 0, 8, .. "mvhd"u8];
        movieHeader.CopyTo(bytes, movie + 8);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(cached - 8), missing + 8);
        "trak"u8.CopyTo(bytes.AsSpan(cached - 4));

        using var fixture = new RecoveryFixture();
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), bytes);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("mov", item.Format.Extension);
        Assert.Equal(cached + missing, item.MinimumExpectedSize);
        Assert.True(item.HasGaps);
        var report = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report;
        Assert.Empty(report.Items);
        Assert.Equal(SkipReason.MissingFragments, Assert.Single(report.Skipped).Reason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void APartialExtendedHeaderEstablishesTheMissingHeaderBytes(bool atBoxLimit, bool uuid)
    {
        using var fixture = new RecoveryFixture();
        const int cached = StreamingLayout.PartSize;
        const int lastAtom = cached - 8;
        var movie = Movie(2 * cached);
        "qt  "u8.CopyTo(movie.AsSpan(8));
        var offset = 16;
        for (var box = 0; box < (atBoxLimit ? IsoMediaProbe.MaximumBoxes - 2 : 0); box++, offset += 8)
        {
            BinaryPrimitives.WriteInt32BigEndian(movie.AsSpan(offset), 8);
            "free"u8.CopyTo(movie.AsSpan(offset + 4));
        }
        BinaryPrimitives.WriteInt32BigEndian(movie.AsSpan(offset), lastAtom - offset);
        "mdat"u8.CopyTo(movie.AsSpan(offset + 4));
        BinaryPrimitives.WriteInt32BigEndian(movie.AsSpan(lastAtom), 1);
        (uuid ? "uuid"u8 : "free"u8).CopyTo(movie.AsSpan(lastAtom + 4));
        BinaryPrimitives.WriteUInt64BigEndian(movie.AsSpan(cached), (ulong)(movie.Length - lastAtom));

        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), movie[..cached]);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.True(item.HasGaps);
        Assert.False(item.InspectionLimited);
        Assert.Equal(cached + (uuid ? 24 : 8), item.MinimumExpectedSize);

        var strict = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report;
        Assert.Empty(strict.Items);
        Assert.Equal(SkipReason.MissingFragments, Assert.Single(strict.Skipped).Reason);
        var loose = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(movie[..cached], File.ReadAllBytes(loose.OutputPath!));
        var cli = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumCoverage = 1,
            ScanOrphans = false,
        }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        Assert.Empty(cli.Items);
        var skipped = Assert.Single(cli.Skipped);
        Assert.Equal(SkipReason.MostlyMissing, skipped.Reason);
        Assert.Contains($"{cached} of at least {item.MinimumExpectedSize} bytes", skipped.Detail);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(8192)]
    public void AVerifiedUuidAtomCanPrecedeTheMovieAtomInABrandlessQuickTimeFile(int extensionOffset)
    {
        using var fixture = new RecoveryFixture();
        const int extensionSize = 32;
        byte[] movieAtom = [0, 0, 0, 16, .. "moov"u8, 0, 0, 0, 8, .. "mvhd"u8];
        var movie = new byte[extensionOffset + extensionSize + movieAtom.Length];
        BinaryPrimitives.WriteInt32BigEndian(movie, extensionOffset);
        "mdat"u8.CopyTo(movie.AsSpan(4));
        BinaryPrimitives.WriteInt32BigEndian(movie.AsSpan(extensionOffset), extensionSize);
        "uuid"u8.CopyTo(movie.AsSpan(extensionOffset + 4));
        movieAtom.CopyTo(movie, extensionOffset + extensionSize);

        Assert.Equal("mov", MediaSniffer.Detect(movie).Extension);
        Assert.Equal(MediaFormat.Binary, MediaSniffer.Detect(movie.AsSpan(0, extensionOffset + extensionSize)));
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), movie);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("mov", item.Format.Extension);
        Assert.False(item.HasGaps);
        var export = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report;
        Assert.Equal(movie, File.ReadAllBytes(Assert.Single(export.Items).OutputPath!));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4096)]
    public void UnstagedInspectionSamplesHeadersBeforeReleasingEachValue(int maximumSize)
    {
        using var fixture = new RecoveryFixture();
        const int offset = 8192;
        var first = Movie(2 * offset);
        BinaryPrimitives.WriteInt32BigEndian(first.AsSpan(16), offset - 16);
        "free"u8.CopyTo(first.AsSpan(20));
        const int expected = 2 * StreamingLayout.InSlice;
        BinaryPrimitives.WriteInt32BigEndian(first.AsSpan(offset), expected - offset);
        "mdat"u8.CopyTo(first.AsSpan(offset + 4));
        byte[] last = [0, 0, 0, 8, .. "free"u8];
        var opens = new List<ulong>();
        var path = Path.Combine(fixture.Root, "staging");

        var result = StreamedFileWriter.Recover([Entry(1, first), Entry(2, last)], entry =>
        {
            opens.Add(entry.Key.Low);
            if (entry.Key.Low == 2) { return new CacheValueLease(last); }
            return opens.Count == 1 ? new CacheValueLease(first) : null;
        }, () => StagedFile.CreateNew(path, FileAccess.ReadWrite), minimumSize: 0, skipPartialFiles: false, computeHash: false,
            cancellationToken: default, maximumSize: maximumSize);

        Assert.Equal(new ulong[] { 1, 2 }, opens);
        Assert.Equal("mp4", result.Plan.Format.Extension);
        Assert.Equal(expected, result.Plan.MinimumExpectedSize);
        Assert.Equal(first.Length + last.Length, result.Plan.CachedBytes);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClassicMovieIsRecognizedWhenItsMovieAtomStartsInAnotherBodySlice(bool childPadding)
    {
        using var fixture = new RecoveryFixture();
        const int movieOffset = StreamingLayout.MaxOnlyInHeader + 128;
        byte[] movie = childPadding ? [0, 0, 0, 24, .. "moov"u8, 0, 0, 0, 8, .. "free"u8, 0, 0, 0, 8, .. "mvhd"u8]
            : [0, 0, 0, 16, .. "moov"u8, 0, 0, 0, 8, .. "mvhd"u8];
        var bytes = new byte[movieOffset + movie.Length];
        BinaryPrimitives.WriteInt32BigEndian(bytes, movieOffset);
        "mdat"u8.CopyTo(bytes.AsSpan(4));
        movie.CopyTo(bytes, movieOffset);
        var header = new CacheKey(0x10000, 0x10000);
        fixture.Add("media_cache", header, bytes[..128]);
        fixture.Add("media_cache", header.WithLowDelta(1), bytes[..StreamingLayout.InSlice]);
        fixture.Add("media_cache", header.WithLowDelta(2), bytes[StreamingLayout.InSlice..]);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("mov", item.Format.Extension);
        Assert.False(item.HasGaps);
        var exported = Assert.Single(session.Export([item], fixture.Output, null, default, UiLanguage.English, true).Report.Items);
        Assert.Equal(bytes, File.ReadAllBytes(exported.OutputPath!));
    }

    [Fact]
    public void AnUnavailableVerifiedHeaderIsNotTreatedAsTheEndOfTheFile()
    {
        var first = MovieWithLateBoxes(StreamingLayout.InSlice, 0, branded: true);
        var last = new byte[3 * 1024 * 1024];
        var opened = new HashSet<CacheKey>();
        // The late mdat lies beyond the retained prefix. Simulate both a short staging
        // read and eviction of the original value before the planner can check it.
        var staging = new StreamedFilePlanner.Staging((_, _) => true, (long _, Span<byte> _) => false);
        var plan = StreamedFilePlanner.BuildVerifiedPlan([Entry(1, first), Entry(2, last)], entry =>
            opened.Add(entry.Key) ? new CacheValueLease(entry.Key.Low == 1 ? first : last) : null, staging);

        Assert.False(plan.HasGaps);
        Assert.True(plan.InspectionLimited);
    }

    [Fact]
    public void TheDeclaredExtentSurvivesEvictionOfAValueVerifiedEarlierInTheScan()
    {
        const int padding = 8192, original = 12 * 1024 * 1024;
        var first = ClassicMovie(StreamingLayout.InSlice, "free"u8, padding);
        BinaryPrimitives.WriteInt32BigEndian(first.AsSpan(padding + 8), original - padding - 8);
        var second = new byte[3 * 1024 * 1024];
        var firstOpened = false;
        var plan = StreamedFilePlanner.BuildPlan([Entry(1, first), Entry(2, second)], entry =>
        {
            if (entry.Key.Low == 2) { return second; }
            if (firstOpened) { return null; }
            firstOpened = true;
            return first;
        });

        Assert.Equal(first.Length + second.Length, plan.CachedBytes);
        Assert.Equal(original, plan.MinimumExpectedSize);
        Assert.True(plan.HasGaps);
    }

    [Fact]
    public void ABodySliceCanReachAnUnvisitedAtomInTheAlreadyVerifiedHeader()
    {
        const int part = StreamingLayout.PartSize, slice = StreamingLayout.InSlice;
        const int movieOffset = slice + 4 * 1024 * 1024;
        var first = new byte[part];
        BinaryPrimitives.WriteInt32BigEndian(first, slice);
        "mdat"u8.CopyTo(first.AsSpan(4));
        byte[] movie = [0, 0, 0, 16, .. "moov"u8, 0, 0, 0, 8, .. "mvhd"u8];
        byte[] header = [.. Map(movieOffset, movie), .. Map(0, first)];
        var body = new byte[part];
        BinaryPrimitives.WriteInt32BigEndian(body, movieOffset - slice);
        "free"u8.CopyTo(body.AsSpan(4));
        var reads = new List<ulong>();
        var bodyOpened = false;
        var released = false;

        var plan = StreamedFilePlanner.BuildVerifiedPlan([Entry(0, header), Entry(2, body)], entry =>
        {
            reads.Add(entry.Key.Low);
            if (entry.Key.Low == 0) { return bodyOpened ? null : new CacheValueLease(header, () => released = true); }
            bodyOpened = true;
            return new CacheValueLease(body);
        });

        Assert.Equal("mov", plan.Format.Extension);
        Assert.Equal(2L * part + movie.Length, plan.CachedBytes);
        Assert.Equal(movieOffset + movie.Length, plan.MinimumExpectedSize);
        Assert.True(plan.HasGaps);
        Assert.Equal(new ulong[] { 0, 2 }, reads);
        Assert.True(released);
    }

    [Fact]
    public void ReplacingPartOfAHeaderSampleKeepsItsPreviouslyVerifiedBytes()
    {
        const int part = StreamingLayout.PartSize, atomOffset = part - 4, original = 12 * 1024 * 1024;
        var first = Movie(part);
        BinaryPrimitives.WriteInt32BigEndian(first.AsSpan(16), atomOffset - 16);
        BinaryPrimitives.WriteInt32BigEndian(first.AsSpan(atomOffset), original - atomOffset);
        var shortPart = new byte[64];
        "junk"u8.CopyTo(shortPart);
        var header = Parts([(0, first), (part, shortPart)]);
        var body = new byte[2 * part];
        "skip"u8.CopyTo(body.AsSpan(part));
        var headerOpened = false;
        var plan = StreamedFilePlanner.BuildPlan([Entry(0, header), Entry(1, body)], entry =>
        {
            if (entry.Key.Low == 1) { return body; }
            if (headerOpened) { return null; }
            headerOpened = true;
            return header;
        });

        Assert.Equal(original, plan.MinimumExpectedSize);
        Assert.True(plan.HasGaps);
    }

    [Fact]
    public void ACompleteUnknownBoxInASparseRangePreservesTheFollowingLengthEvidence()
    {
        const int part = StreamingLayout.PartSize, nextBox = 2 * part, uuidSize = 24, expected = 5 * part;
        var start = Movie(part);
        BinaryPrimitives.WriteInt32BigEndian(start.AsSpan(16), nextBox - 16);
        var later = new byte[part];
        BinaryPrimitives.WriteInt32BigEndian(later, uuidSize);
        "uuid"u8.CopyTo(later.AsSpan(4));
        BinaryPrimitives.WriteInt32BigEndian(later.AsSpan(uuidSize), expected - nextBox - uuidSize);
        "free"u8.CopyTo(later.AsSpan(uuidSize + 4));
        var value = Parts([(0, start), (nextBox, later)]);

        var plan = StreamedFilePlanner.BuildPlan([Entry(0, value)], _ => value);
        Assert.Equal(expected, plan.MinimumExpectedSize);
        Assert.Equal(2L * part, plan.CachedBytes);
        Assert.True(plan.HasGaps);
    }

    [Fact]
    public void AnUnreadableLaterIndexedSliceProvesTheFileExtendsBeyondItsPrefix()
    {
        using var fixture = new RecoveryFixture();
        var tail = new CacheKey(0x10000, 0x10002);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), Movie(256, openEnded: true));
        fixture.Add("media_cache", tail, new byte[16]);
        fixture.Commit();
        File.Delete(fixture.Place(tail));
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.True(item.HasGaps);
        var exported = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(256, exported.Size);
        Assert.InRange(exported.Coverage, 0, 256.0 / (StreamingLayout.InSlice + 1));
        var defaultCli = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output })
            .Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(defaultCli.Skipped).Reason);
    }

    [Fact]
    public void IndependentFinalPartResolvesRawBytesThatAreAlsoACompleteTable()
    {
        var tail = AmbiguousTail();
        var header = Map(2 * StreamingLayout.InSlice + StreamingLayout.PartSize, tail[^64..]);
        var entries = new[] { Entry(0, header), Entry(3, tail) };
        var plan = StreamedFilePlanner.BuildPlan(entries, entry => entry.Key.Low == 0 ? header : tail);
        var actual = plan.AllParts().OrderBy(p => p.Offset).SelectMany(p => p.Data.ToArray()).ToArray();
        Assert.Equal(tail, actual);
        Assert.False(plan.TailLayoutUncertain);
        header[^1] ^= 1;
        entries[0] = Entry(0, header);
        var conflicting = StreamedFilePlanner.BuildPlan(entries, entry => entry.Key.Low == 0 ? header : tail);
        Assert.True(conflicting.TailLayoutUncertain);
        Assert.False(conflicting.Fragments.Single(fragment => fragment.SliceNumber == 3).IsContiguous);
    }

    [Theory]
    [InlineData(false, 200_000)]
    [InlineData(true, 200_000)]
    [InlineData(false, 2 * StreamingLayout.PartSize - 12)] // The entire header value is 128 KiB aligned.
    public void LargeTerminalPartConfirmsRaw64GramTailWithEitherFoldedFirstSlice(bool foldedTable, int tailLength)
    {
        using var fixture = new RecoveryFixture();
        const int slice = StreamingLayout.InSlice, part = StreamingLayout.LargePartSize;
        // PCM samples that also form a legal sparse table at an unrelated offset.
        var tail = Map(part, new byte[tailLength - 12]);
        var original = RecoveryFixture.Wave(34, 2 * slice + tail.Length);
        tail.CopyTo(original, 2 * slice);
        var first = foldedTable
            ? Parts(Enumerable.Range(0, slice / part).Select(i => (i * part, original[(i * part)..((i + 1) * part)])))
            : original[..slice];
        var key = new CacheKey(42, 512);
        fixture.Add("media_cache", key, [.. Map(2 * slice, tail), .. first]);
        fixture.Add("media_cache", key.WithLowDelta(2), original[slice..(2 * slice)]);
        fixture.Add("media_cache", key.WithLowDelta(3), tail);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.False(item.TailLayoutUncertain);
        Assert.False(item.HasGaps);
        Assert.Equal(original.Length, item.CachedBytes);
        Assert.True(session.ReadPreviewBytes(item).AsSpan().SequenceEqual(original));
        var export = session.Export([item], fixture.Output, null, default, UiLanguage.English, true);
        var written = Assert.Single(export.Report.Items);
        Assert.True(File.ReadAllBytes(written.OutputPath!).AsSpan().SequenceEqual(original));
    }

    [Fact]
    public void AlignedHeaderThatLooksFoldedStaysRawWithoutMappedMediaEvidence()
    {
        var map = Map(2 * StreamingLayout.InSlice, new byte[2 * StreamingLayout.PartSize - 12]);
        byte[] bytes = [.. map, .. new byte[StreamingLayout.LargePartSize]];

        var plan = StreamedFilePlanner.BuildPlan([Entry(0, bytes)], _ => bytes);

        Assert.False(plan.LooksLikeHeaderMap);
        Assert.Equal(bytes.Length, plan.FileSize);
        Assert.Equal(bytes.Length, plan.CachedBytes);
    }

    [Theory]
    [InlineData(StreamingLayout.PartSize, true)] // A full native 128 KiB part cannot prove EOF.
    [InlineData(2 * StreamingLayout.PartSize, false)] // Only a short 1 MiB part fits.
    public void LargeTerminalPartMustBeShortInEveryCompatibleLayout(int terminalLength, bool uncertain)
    {
        var tail = Map(StreamingLayout.LargePartSize, new byte[terminalLength - 12]);
        var header = Map(2 * StreamingLayout.InSlice, tail);
        var plan = StreamedFilePlanner.BuildPlan([Entry(0, header), Entry(3, tail)],
            entry => entry.Key.Low == 0 ? header : tail);

        Assert.Equal(uncertain, plan.TailLayoutUncertain);
        Assert.Equal(2L * StreamingLayout.InSlice + terminalLength, plan.FileSize);
        Assert.Equal(terminalLength, plan.CachedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncompatibleFoldedFirstSliceCannotConfirmALargeTerminalPart(bool foldedTable)
    {
        var tail = Map(StreamingLayout.LargePartSize, new byte[200_000 - 12]);
        var first = new byte[StreamingLayout.PartSize];
        var folded = foldedTable ? Map(0, first) : first;
        byte[] header = [.. Map(2 * StreamingLayout.InSlice, tail), .. folded];

        var plan = StreamedFilePlanner.BuildPlan([Entry(0, header), Entry(3, tail)],
            entry => entry.Key.Low == 0 ? header : tail);

        Assert.True(plan.TailLayoutUncertain);
        Assert.False(plan.Fragments.Single(fragment => fragment.SliceNumber == 3).IsContiguous);
    }

    [Theory]
    [InlineData(StreamingLayout.PartSize)]
    [InlineData(1024 * 1024)]
    public void AVerifiedTailKeepsItsInterpretationAfterTheHeaderIsEvicted(int partSize)
    {
        using var fixture = new RecoveryFixture();
        var tail = partSize == StreamingLayout.PartSize ? AmbiguousTail()
            : Parts([(0, new byte[partSize]), (3 * partSize, new byte[StreamingLayout.PartSize - 20])]);
        var terminal = tail.Length % partSize;
        var prefix = Movie(partSize, openEnded: true);
        var headerMap = Parts([(0, prefix), (2 * StreamingLayout.InSlice + tail.Length - terminal, tail[^terminal..])]);
        var header = new CacheKey(0x10000, 0x10000);
        fixture.Add("media_cache", header, headerMap);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10003), tail);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        File.Delete(fixture.Place(header));
        Assert.Equal(tail, session.ReadPreviewBytes(item).AsSpan(2 * StreamingLayout.InSlice).ToArray());
        var result = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.False(result.TailLayoutUncertain);
        Assert.Equal(2L * StreamingLayout.InSlice + tail.Length, result.Size);
        Assert.Equal(tail, File.ReadAllBytes(result.OutputPath!)[(2 * StreamingLayout.InSlice)..]);
    }

    [Theory]
    [InlineData(0, 244, true, false)]
    [InlineData(-1, 244, true, false)]
    [InlineData(-8, 244, true, false)]
    [InlineData(-12, 244, false, true)]
    [InlineData(1, 244, false, false)]
    [InlineData(0, StreamingLayout.PartSize, false, true)] // A complete 128 KiB part need not end the file.
    public void AnIndependentContainerBoundaryCanResolveATableShapedTail(int adjustment, int payloadLength, bool confirmed, bool uncertain)
    {
        var raw = Map(0, new byte[payloadLength]);
        if (adjustment == -8)
        {
            BinaryPrimitives.WriteUInt32BigEndian(raw.AsSpan(raw.Length - 8), 8);
            "free"u8.CopyTo(raw.AsSpan(raw.Length - 4));
        }
        var prefix = Movie(64);
        var declared = 2 * StreamingLayout.InSlice + raw.Length + adjustment;
        BinaryPrimitives.WriteUInt32BigEndian(prefix.AsSpan(16), (uint)(declared - 16));
        var plan = StreamedFilePlanner.BuildPlan([Entry(0, prefix), Entry(3, raw)], entry => entry.Key.Low == 0 ? prefix : raw);
        Assert.Equal(confirmed, plan.Fragments.Single(f => f.SliceNumber == 3).IsContiguous);
        Assert.Equal(uncertain, plan.TailLayoutUncertain);
        if (confirmed) { Assert.Equal(raw, plan.AllParts()[^1].Data.ToArray()); }
    }

    [Fact]
    public void ADeclaredMissingTailCanBecomeEligibleAgainWithinTheSameScan()
    {
        using var fixture = new RecoveryFixture();
        var full = RecoveryFixture.Wave(17, StreamingLayout.MaxOnlyInHeader + 2);
        var body = new CacheKey(0x10000, 0x10002);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10001), full[..StreamingLayout.InSlice]);
        fixture.Add("media_cache", body, full[StreamingLayout.InSlice..]);
        fixture.Commit();
        var held = Path.Combine(fixture.Root, "body");
        File.Move(fixture.Place(body), held);
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.True(item.HasGaps);
        File.Move(held, fixture.Place(body));
        var result = session.Export([item], fixture.Output, null, default, UiLanguage.English, true);
        var written = Assert.Single(result.Report.Items);
        Assert.False(written.IsPartial);
        Assert.Equal(full, File.ReadAllBytes(written.OutputPath!));
    }

    [Theory]
    [InlineData("open")]
    [InlineData("short-box")]
    [InlineData("overflow")]
    [InlineData("beyond-cache-address-space")]
    [InlineData("streaming-wave")]
    [InlineData("trailing-bytes")]
    public void ContainersWithoutALargerDefensibleExtentKeepTheObservedBytes(string kind)
    {
        var bytes = kind == "streaming-wave" ? RecoveryFixture.Wave(31)
            : Movie(128, extended: kind is "overflow" or "beyond-cache-address-space", openEnded: kind == "open");
        if (kind == "short-box") { BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 6); }
        if (kind == "overflow") { BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(24), ulong.MaxValue); }
        if (kind == "beyond-cache-address-space") { BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(24), 1UL << 60); }
        if (kind == "streaming-wave") { BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), uint.MaxValue); }
        if (kind == "trailing-bytes") { bytes = [.. bytes, .. "further bytes"u8]; }
        var plan = StreamedFilePlanner.BuildPlan([Entry(0, bytes)], _ => bytes);
        Assert.Equal(bytes.Length, plan.MinimumExpectedSize);
        Assert.Equal(bytes.Length, plan.FileSize);
        Assert.False(plan.HasGaps);
    }

    [Fact]
    public void UnresolvedTableIsDisclosedInEveryManifestAndDoesNotChangeTheSource()
    {
        using var fixture = new RecoveryFixture();
        var body = Map(StreamingLayout.PartSize, [1, 2, 3, 4]);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), Movie(256, openEnded: true));
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10003), body);
        fixture.Commit();
        var before = fixture.SourceHashes();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.True(item.TailLayoutUncertain);
        var report = session.Export([item], fixture.Output).Report;
        Assert.True(Assert.Single(report.Items).TailLayoutUncertain);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
        Assert.True(json.RootElement.GetProperty("Files")[0].GetProperty("TailLayoutUncertain").GetBoolean());
        var csv = File.ReadAllLines(Path.Combine(report.OutputDirectory, "manifest.csv"));
        Assert.Equal("1", csv[1].Split(',')[Array.IndexOf(csv[0].Split(','), "tail_layout_uncertain")]);
        Assert.Contains("two possible layouts", File.ReadAllText(Path.Combine(report.OutputDirectory, "index.html")));
        Assert.Equal(before, fixture.SourceHashes());
    }

    [Theory]
    [InlineData("small", StreamingLayout.PartSize)]
    [InlineData("folded", StreamingLayout.MaxOnlyInHeader + 1)]
    [InlineData("body", StreamingLayout.MaxOnlyInHeader + 1)]
    public void ABodySlotOrFoldedHeaderEstablishesTheLargeFileLowerBound(string layout, long minimum)
    {
        var prefix = Movie(StreamingLayout.PartSize, openEnded: true);
        byte[] value = layout == "folded" ? [.. Map(0, prefix), 0, 0, 0, 0] : prefix;
        var plan = StreamedFilePlanner.BuildPlan([Entry(layout == "body" ? 1UL : 0, value)], _ => value);
        Assert.Equal(prefix.Length, plan.CachedBytes);
        Assert.Equal(minimum, plan.MinimumExpectedSize);
        Assert.Equal(minimum > prefix.Length, plan.HasGaps);
    }

    [Theory]
    [InlineData(StreamingLayout.PartSize, StreamingLayout.PartSize)]
    [InlineData(StreamingLayout.InSlice, StreamingLayout.InSlice)]
    [InlineData(StreamingLayout.PartSize + 12, StreamingLayout.PartSize + 12 - 646)]
    [InlineData(16, 1)]
    public void MissingBodyPromisesOnlyAnExtentSupportedByItsEncoding(int storedSize, int guaranteedBytes)
    {
        var entry = new CacheEntry(new CacheKey(1, 3), PlaceId.Empty, storedSize, 0, 0, default, default, 0);
        var plan = StreamedFilePlanner.BuildPlan([entry], _ => null);
        Assert.Equal(0, plan.FileSize);
        Assert.Equal(2L * StreamingLayout.InSlice + guaranteedBytes, plan.MinimumExpectedSize);
    }

    [Fact]
    public void AClassicQuickTimePrefixNeedsCorroboratingStructureForItsBoxSize()
    {
        byte[] wideAndMedia = [0, 0, 0, 8, .. "wide"u8, 0, 2, 0, 0, .. "mdat"u8, .. new byte[64]];
        Assert.Equal(8 + StreamingLayout.PartSize, MediaSniffer.InspectStream(wideAndMedia).MinimumSize);
        Assert.Equal(0, MediaSniffer.InspectStream(wideAndMedia.AsSpan(8)).MinimumSize);
        "data"u8.CopyTo(wideAndMedia.AsSpan(12));
        Assert.Equal(0, MediaSniffer.InspectStream(wideAndMedia).MinimumSize);
    }

    [Fact]
    public void EvictedAlignedBodyProvesItsFullExtentUntilItReturns()
    {
        using var fixture = new RecoveryFixture();
        const int slice = StreamingLayout.InSlice, part = StreamingLayout.PartSize;
        var movie = Movie(2 * slice, openEnded: true);
        var headerParts = Parts([(0, movie[..part]), (slice, movie[slice..(slice + part)])]);
        var folded = Parts(Enumerable.Range(1, 63).Select(i => (i * part, movie[(i * part)..((i + 1) * part)])));
        var header = new CacheKey(0x10000, 0x10000);
        var body = header.WithLowDelta(2);
        fixture.Add("media_cache", header, [.. headerParts, .. folded]);
        fixture.Add("media_cache", body, movie[slice..]);
        fixture.Commit();
        var held = Path.Combine(fixture.Root, "held");
        File.Move(fixture.Place(body), held);
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal(movie.Length, item.MinimumExpectedSize);
        Assert.Equal(slice + part, item.CachedBytes);
        Assert.True(item.HasGaps);
        var strict = session.Export([item], fixture.Output, null, default, UiLanguage.English, true);
        Assert.Equal(SkipReason.MissingFragments, Assert.Single(strict.Report.Skipped).Reason);
        var cli = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, MinimumCoverage = 1 });
        var key = LocalKeyLoader.Load(fixture.Source, "");
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(cli.Run(fixture.Source, key).Skipped).Reason);
        File.Move(held, fixture.Place(body));
        Assert.Equal(movie, File.ReadAllBytes(Assert.Single(session.Export([item], fixture.Output, null, default, UiLanguage.English, true).Report.Items).OutputPath!));
        Assert.Equal(movie, File.ReadAllBytes(Assert.Single(cli.Run(fixture.Source, key).Items).OutputPath!));
    }

    [Fact]
    public void AnEvictedUnalignedTailCannotBeHiddenByTheFirstPartInTheHeader()
    {
        using var fixture = new RecoveryFixture();
        const int slice = StreamingLayout.InSlice, part = StreamingLayout.PartSize;
        const int tailLength = 6 * part + 64;
        var movie = Movie(2 * slice + tailLength, openEnded: true);
        var header = new CacheKey(0x10000, 0x10000);
        var tail = header.WithLowDelta(3);
        var headerParts = Parts([(0, movie[..part]), (2 * slice, movie.AsSpan(2 * slice, part).ToArray())]);
        var firstSlice = Parts(Enumerable.Range(1, 63).Select(i => (i * part, movie.AsSpan(i * part, part).ToArray())));
        fixture.Add("media_cache", header, [.. headerParts, .. firstSlice]);
        fixture.Add("media_cache", header.WithLowDelta(2), movie[slice..(2 * slice)]);
        fixture.Add("media_cache", tail, movie[(2 * slice)..]);
        fixture.Commit();
        var held = Path.Combine(fixture.Root, "held");
        File.Move(fixture.Place(tail), held);

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal(2L * slice + part, item.CachedBytes);
        Assert.InRange(item.MinimumExpectedSize, movie.Length - 646L, movie.LongLength);
        Assert.True(item.HasGaps);
        var strict = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true);
        Assert.Equal(SkipReason.MissingFragments, Assert.Single(strict.Report.Skipped).Reason);
        var cli = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, MinimumCoverage = 1 });
        var key = LocalKeyLoader.Load(fixture.Source, "");
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(cli.Run(fixture.Source, key).Skipped).Reason);

        File.Move(held, fixture.Place(tail));
        var recovered = Assert.Single(session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report.Items);
        Assert.Equal(movie, File.ReadAllBytes(recovered.OutputPath!));
    }

    [Theory]
    [InlineData(16, 244)] // An unaligned offset fits neither native layout.
    [InlineData(0, 200_000)] // Only the 1 MiB layout fits, and its short part ends before the RIFF boundary.
    public void RiffBoundaryAndNativeAlignmentResolveATableShapedPcmTail(int offset, int payloadLength)
    {
        using var fixture = new RecoveryFixture();
        const int slice = StreamingLayout.InSlice;
        var wave = RecoveryFixture.Wave(0x39, 2 * slice + 12 + payloadLength);
        // Ordinary sample words happen to frame a one-part table.
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(2 * slice), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(2 * slice + 4), offset);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(2 * slice + 8), payloadLength);
        var key = new CacheKey(0x10000, 0x10000);
        fixture.Add("media_cache", key.WithLowDelta(1), wave[..slice]);
        fixture.Add("media_cache", key.WithLowDelta(2), wave[slice..(2 * slice)]);
        fixture.Add("media_cache", key.WithLowDelta(3), wave[(2 * slice)..]);
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.False(item.HasGaps);
        Assert.False(item.TailLayoutUncertain);
        Assert.Equal(wave, session.ReadPreviewBytes(item));
        var selected = Assert.Single(session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true).Report.Items);
        Assert.Equal(wave, File.ReadAllBytes(selected.OutputPath!));
        var cli = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, MinimumCoverage = 1 });
        var extracted = Assert.Single(cli.Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, "")).Items);
        Assert.Equal(wave, File.ReadAllBytes(extracted.OutputPath!));
    }

    [Theory]
    [InlineData(false, true, 2 * StreamingLayout.PartSize)]
    [InlineData(true, true, 2 * StreamingLayout.PartSize)]
    [InlineData(false, false, StreamingLayout.PartSize)]
    [InlineData(true, false, StreamingLayout.PartSize)]
    public void OnlyRegisteredCompleteUuidHeadersDeclareAMissingExtent(bool extended, bool xmp, long minimum)
    {
        var bytes = Movie(StreamingLayout.PartSize, extended);
        "uuid"u8.CopyTo(bytes.AsSpan(20));
        var userType = extended ? 32 : 24;
        if (extended) { BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(24), 2 * StreamingLayout.PartSize - 16); }
        else { BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 2 * StreamingLayout.PartSize - 16); }
        Convert.FromHexString("BE7ACFCB97A942E89C71999491E3AFAC").CopyTo(bytes, userType);
        if (!xmp) { bytes[userType + 15] ^= 1; }
        var plan = StreamedFilePlanner.BuildPlan([Entry(0, bytes)], _ => bytes);
        Assert.Equal(minimum, plan.MinimumExpectedSize);
        Assert.Equal(xmp, plan.HasGaps);
        Assert.Equal(bytes.Length, plan.FileSize);
        Assert.Equal(userType + 16, MediaSniffer.InspectStream(bytes.AsSpan(0, userType + 15)).MinimumSize);
    }

    [Fact]
    public void ReturningHeaderRetractsTheTentativeExtentAcrossEveryPreviewAndExport()
    {
        using var fixture = new RecoveryFixture();
        const int slice = StreamingLayout.InSlice, part = StreamingLayout.PartSize;
        var tail = AmbiguousTail();
        var movie = Movie(2 * slice + tail.Length, openEnded: true);
        tail.CopyTo(movie, 2 * slice);
        // Nine parts outside slice one form a non-folded header. The final short native part
        // has a separate checksum and identifies which interpretation of the body is possible.
        var header = Parts(Enumerable.Range(0, 9).Select(i =>
            (slice + i * part, movie[(slice + i * part)..(slice + (i + 1) * part)]))
            .Append((2 * slice + part, movie[^64..])));
        var key = new CacheKey(0x10000, 0x10000);
        fixture.Add("media_cache", key, header);
        fixture.Add("media_cache", key.WithLowDelta(1), movie[..slice]);
        fixture.Add("media_cache", key.WithLowDelta(2), movie[slice..(2 * slice)]);
        fixture.Add("media_cache", key.WithLowDelta(3), tail);
        fixture.Commit();
        var held = Path.Combine(fixture.Root, "held");
        File.Move(fixture.Place(key), held);
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.True(item.TailLayoutUncertain);
        Assert.True(item.Size > movie.Length);
        File.Move(held, fixture.Place(key));
        Assert.Equal(movie, session.ReadPreviewBytes(item));
        using var preview = session.CreatePreview(item);
        Assert.Equal(movie, File.ReadAllBytes(preview.Path));
        foreach (var strict in new[] { true, false })
        {
            var file = Assert.Single(session.Export([item], fixture.Output, null, default, UiLanguage.English, strict).Report.Items);
            Assert.Equal(movie.Length, file.MinimumExpectedSize);
            Assert.False(file.IsPartial);
            Assert.False(file.TailLayoutUncertain);
            Assert.Equal(movie, File.ReadAllBytes(file.OutputPath!));
        }
    }

    private static byte[] AmbiguousTail()
    {
        var tail = new byte[StreamingLayout.PartSize + 64];
        new Random(913).NextBytes(tail);
        BinaryPrimitives.WriteInt32LittleEndian(tail, 2);
        BinaryPrimitives.WriteInt32LittleEndian(tail.AsSpan(4), StreamingLayout.PartSize);
        BinaryPrimitives.WriteInt32LittleEndian(tail.AsSpan(8), StreamingLayout.PartSize);
        BinaryPrimitives.WriteInt32LittleEndian(tail.AsSpan(12 + StreamingLayout.PartSize), 3 * StreamingLayout.PartSize);
        BinaryPrimitives.WriteInt32LittleEndian(tail.AsSpan(16 + StreamingLayout.PartSize), 44);
        return tail;
    }

    private static byte[] Movie(int length, bool extended = false, bool openEnded = false)
    {
        var bytes = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, 16);
        "ftypisom"u8.CopyTo(bytes.AsSpan(4));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), openEnded ? 0u : extended ? 1u : (uint)(length - 16));
        "mdat"u8.CopyTo(bytes.AsSpan(20));
        if (extended) { BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(24), (ulong)(length - 16)); }
        return bytes;
    }

    private static byte[] ClassicMovie(int length, ReadOnlySpan<byte> paddingType, int padding = 32)
    {
        var bytes = new byte[length];
        BinaryPrimitives.WriteInt32BigEndian(bytes, padding);
        paddingType.CopyTo(bytes.AsSpan(4));
        byte[] wide = [0, 0, 0, 8, .. "wide"u8];
        wide.CopyTo(bytes, padding);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(padding + wide.Length), length - padding - wide.Length);
        "mdat"u8.CopyTo(bytes.AsSpan(padding + wide.Length + 4));
        return bytes;
    }

    private static byte[] MovieWithSmallBoxes(int length)
    {
        var bytes = Movie(length);
        const int mediaOffset = 16 + 192 * 8;
        for (var offset = 16; offset < mediaOffset; offset += 8)
        {
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), 8);
            "free"u8.CopyTo(bytes.AsSpan(offset + 4));
        }
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(mediaOffset), bytes.Length - mediaOffset);
        "mdat"u8.CopyTo(bytes.AsSpan(mediaOffset + 4));
        return bytes;
    }

    private static byte[] MovieWithLateBoxes(int length, int smallBoxes, bool branded)
    {
        var bytes = Movie(length);
        const int paddingEnd = 8192;
        var paddingStart = branded ? 16 : 0;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(paddingStart), paddingEnd - paddingStart);
        "free"u8.CopyTo(bytes.AsSpan(paddingStart + 4));
        var offset = paddingEnd;
        if (!branded)
        {
            byte[] movie = [0, 0, 0, 16, .. "moov"u8, 0, 0, 0, 8, .. "mvhd"u8];
            movie.CopyTo(bytes, offset);
            offset += movie.Length;
        }
        for (var i = 0; i < smallBoxes; i++, offset += 8)
        {
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), 8);
            "free"u8.CopyTo(bytes.AsSpan(offset + 4));
        }
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), length - offset);
        "mdat"u8.CopyTo(bytes.AsSpan(offset + 4));
        return bytes;
    }

    private static byte[] Map(int offset, byte[] content)
    {
        var bytes = new byte[12 + content.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), offset);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), content.Length);
        content.CopyTo(bytes, 12);
        return bytes;
    }

    private static void WriteRiffHeader(Span<byte> bytes, ReadOnlySpan<byte> form, ReadOnlySpan<byte> list, int size)
    {
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[4..], size - 8);
        form.CopyTo(bytes[8..]);
        "LIST"u8.CopyTo(bytes[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[16..], size - 20);
        list.CopyTo(bytes[20..]);
    }

    private static byte[] Parts(IEnumerable<(int Offset, byte[] Bytes)> ranges)
    {
        var parts = ranges.ToArray();
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(parts.Length);
        foreach (var (offset, bytes) in parts) { writer.Write(offset); writer.Write(bytes.Length); writer.Write(bytes); }
        return data.ToArray();
    }

    private static CacheEntry Entry(ulong slice, byte[] bytes) =>
        new(new CacheKey(0x10000, slice), PlaceId.FromHex("01020304050607"), bytes.Length, XxHash32.Compute(bytes), 0, default, default, 0);
}
