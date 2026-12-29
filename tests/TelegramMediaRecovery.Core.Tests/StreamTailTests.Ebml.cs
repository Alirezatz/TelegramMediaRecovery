using System.Buffers.Binary;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Tests;

public sealed partial class StreamTailTests
{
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
}
