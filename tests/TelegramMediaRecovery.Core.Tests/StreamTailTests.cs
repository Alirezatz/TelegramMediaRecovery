using System.Buffers.Binary;
using System.Text.Json;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Tests;

public sealed partial class StreamTailTests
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
