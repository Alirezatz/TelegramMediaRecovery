using System.Buffers.Binary;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Tests;

public sealed partial class StreamTailTests
{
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
}
