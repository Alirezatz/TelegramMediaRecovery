using System.Buffers.Binary;
using System.Text.Json;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Tests;

public sealed partial class StreamTailTests
{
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
    public void AClassicQuickTimePrefixNeedsCorroboratingStructureForItsBoxSize()
    {
        byte[] wideAndMedia = [0, 0, 0, 8, .. "wide"u8, 0, 2, 0, 0, .. "mdat"u8, .. new byte[64]];
        Assert.Equal(8 + StreamingLayout.PartSize, MediaSniffer.InspectStream(wideAndMedia).MinimumSize);
        Assert.Equal(0, MediaSniffer.InspectStream(wideAndMedia.AsSpan(8)).MinimumSize);
        "data"u8.CopyTo(wideAndMedia.AsSpan(12));
        Assert.Equal(0, MediaSniffer.InspectStream(wideAndMedia).MinimumSize);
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
}
