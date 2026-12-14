using TelegramMediaRecovery.Core.Browsing;

namespace TelegramMediaRecovery.Core.Tests;

/// <summary>
/// Tests for the streaming (sliced) media cache reconstruction.
/// </summary>
public sealed class StreamingTests
{
    [Fact]
    public void PartRoundingRejectsAnUnrepresentableResult()
    {
        const int lastBoundary = int.MaxValue / StreamingLayout.PartSize * StreamingLayout.PartSize;
        Assert.Equal(lastBoundary, StreamingLayout.RoundUpToPart(lastBoundary - 1L));
        Assert.Throws<OverflowException>(() => StreamingLayout.RoundUpToPart(lastBoundary + 1L));
        Assert.Throws<OverflowException>(() => StreamingLayout.RoundUpToPart(long.MaxValue));
    }

    [Fact]
    public void ContiguousSerializationIsDetectedByPartAlignment()
    {
        Assert.True(StreamingLayout.IsContiguousSerialization(StreamingLayout.PartSize, long.MaxValue));
        Assert.True(StreamingLayout.IsContiguousSerialization(StreamingLayout.InSlice, long.MaxValue));
        Assert.False(StreamingLayout.IsContiguousSerialization(1234, long.MaxValue));

        // The second condition is "the value exactly fills its slice".
        Assert.True(StreamingLayout.IsContiguousSerialization(1000, 1000));
    }

    [Fact]
    public void MaxSliceSizeMatchesTheClient()
    {
        const long Total = (2 * StreamingLayout.InSlice) + 1234;

        Assert.Equal(Total, StreamingLayout.MaxSliceSize(0, Total));
        Assert.Equal(StreamingLayout.InSlice, StreamingLayout.MaxSliceSize(1, Total));
        Assert.Equal(StreamingLayout.InSlice, StreamingLayout.MaxSliceSize(2, Total));
        Assert.Equal(1234, StreamingLayout.MaxSliceSize(3, Total));
    }

    [Fact]
    public void ComplexMapRoundTrips()
    {
        var first = RandomBytes(100);
        var second = RandomBytes(50);
        var payload = SerializeMap([Part(0, first), Part(128 * 1024, second)]);

        Assert.True(PartMap.TryParse(payload, long.MaxValue, out var map));

        Assert.Equal(2, map.Parts.Count);
        Assert.Equal(0, map.Parts[0].Offset);
        Assert.Equal(100, map.Parts[0].Length);
        Assert.Equal(128 * 1024, map.Parts[1].Offset);
        Assert.Equal(first, map.Parts[0].Data.ToArray());
        Assert.Equal(second, map.Parts[1].Data.ToArray());
    }

    [Fact]
    public void CombiningMapsCountsAnOverlappingPartOnce()
    {
        var bytes = new byte[StreamingLayout.LargePartSize];
        Array.Fill(bytes, (byte)1);
        var wide = PartMap.Create([new PartMap.Part(0, bytes.Length, bytes)], bytes.Length);
        var small = PartMap.FromContiguous(new byte[StreamingLayout.PartSize], StreamingLayout.PartSize);

        var combined = PartMap.Combine(wide, small);

        Assert.Equal(bytes.Length, combined.TotalBytes);
        var offset = 0;
        foreach (var part in combined.Parts)
        {
            Assert.Equal(offset, part.Offset);
            Assert.True(part.Data.Span.SequenceEqual(bytes.AsSpan(offset, part.Length)));
            offset += part.Length;
        }
        Assert.Equal(bytes.Length, offset);
    }

    [Fact]
    public void LosingAFullyOverlappedBodyDoesNotChangeThePreviewSignature()
    {
        var media = BuildJpeg(StreamingLayout.LargePartSize);
        var header = SerializeMap([Part(0, media)]);
        var body = media[..StreamingLayout.PartSize];
        var entries = new[] { Entry(1, 0, header), Entry(1, 1, body) };
        var both = StreamedFilePlanner.BuildPlan(entries, entry => entry.Key.Low == 0 ? header : body);
        var remaining = StreamedFilePlanner.BuildPlan(entries, entry => entry.Key.Low == 0 ? header : null);

        Assert.Equal(2, both.Fragments.Count);
        Assert.Single(remaining.Fragments);
        Assert.Equal(both.CachedBytes, remaining.CachedBytes);
        Assert.Equal(VerifiedStreamRead.FromPlan(both, MediaFormat.Binary).ContentSignature,
            VerifiedStreamRead.FromPlan(remaining, MediaFormat.Binary).ContentSignature);
    }

    [Fact]
    public void MappedAndStagedOverlapsAgreeWithPerBytePriority()
    {
        using var fixture = new RecoveryFixture();
        var random = new Random(931);
        var header = Ranges();
        var body = Ranges();
        var values = new[] { Encode(header), Encode(body) };
        var entries = new[] { Entry(1, 0, values[0]), Entry(1, 1, values[1]) };
        var path = Path.Combine(fixture.Root, "staged");
        var result = StreamedFileWriter.Recover(entries, entry => new CacheValueLease(values[entry.Key.Low]),
            () => StagedFile.CreateNew(path, FileAccess.ReadWrite), 0, false, true, default);

        // Compare each byte independently of how the range merger partitions the winning runs.
        var parts = header.Concat(body).OrderBy(p => p.Offset).ThenByDescending(p => p.Bytes.Length).ToArray();
        var expected = new byte[parts.Max(p => p.Offset + p.Bytes.Length)];
        var cached = 0;
        for (var offset = 0; offset < expected.Length; offset++)
        {
            foreach (var part in parts)
            {
                var index = offset - part.Offset;
                if (index < 0 || index >= part.Bytes.Length) { continue; }
                expected[offset] = part.Bytes[index];
                cached++;
                break;
            }
        }

        Assert.Equal(cached, result.Plan.CachedBytes);
        Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.Equal(ContentDigest.Compute(expected), result.Sha256);
        var replay = Path.Combine(fixture.Root, "reopened");
        Assert.Equal(result.Sha256, StreamedFileWriter.Write(result.Plan, replay));
        Assert.Equal(expected, File.ReadAllBytes(replay));

        (int Offset, byte[] Bytes)[] Ranges() => Enumerable.Range(0, 40)
            .Select(i => (i * 32, Enumerable.Repeat((byte)random.Next(1, 256), random.Next(1, 100)).ToArray())).ToArray();
        static byte[] Encode((int Offset, byte[] Bytes)[] ranges) =>
            SerializeMap(ranges.Select(p => Part(p.Offset, p.Bytes)).ToArray());
    }

    [Fact]
    public void AClippedPartKeepsItsPriorityInASubsequentMerge()
    {
        var original = PartMap.FromContiguous([1, 2, 3, 4], fileOffset: 2);
        var earlier = PartMap.FromContiguous([5, 6, 7, 8], fileOffset: 0);
        var later = PartMap.FromContiguous([9, 10, 11, 12], fileOffset: 3);

        var combined = PartMap.Combine(PartMap.Combine(original, earlier), later);

        Assert.Equal(7, combined.TotalBytes);
        Assert.Equal(new byte[] { 5, 6, 7, 8, 3, 4, 12 },
            combined.Parts.SelectMany(static part => part.Data.ToArray()).ToArray());
    }

    [Fact]
    public void ComplexMapIsRejectedWhenAPartRunsPastTheBound()
    {
        var payload = SerializeMap([Part(0, RandomBytes(10))]);
        Assert.False(PartMap.TryParse(payload, maxSize: 4, out _));
    }

    [Fact]
    public void ComplexMapIsRejectedForAnImplausibleCount()
    {
        var data = new byte[8];
        BitConverter.TryWriteBytes(data, 1000);      // far beyond the 80-part limit

        Assert.False(PartMap.TryParse(data, long.MaxValue, out _));
    }

    [Fact]
    public void ContiguousDataIsSplitIntoPartAlignedChunks()
    {
        var data = new byte[(2 * StreamingLayout.PartSize) + 100];
        Random.Shared.NextBytes(data);

        var map = PartMap.FromContiguous(data, fileOffset: 512);

        Assert.Equal(3, map.Parts.Count);
        Assert.Equal(512, map.Parts[0].Offset);
        Assert.Equal(StreamingLayout.PartSize, map.Parts[0].Length);
        Assert.Equal(512 + StreamingLayout.PartSize, map.Parts[1].Offset);
        Assert.Equal(100, map.Parts[2].Length);
    }

    [Fact]
    public void ASmallFileStoredAsOneRawHeaderValueIsReassembledWhole()
    {
        var jpeg = BuildJpeg(2048);
        var plan = StreamedFilePlanner.BuildPlan(Group([Entry(1_000, 0, jpeg)]), _ => jpeg);

        Assert.True(plan.HasHeader);
        Assert.False(plan.LooksLikeHeaderMap);
        Assert.Equal(jpeg.Length, plan.FileSize);
        Assert.Equal(1.0, plan.Coverage, 3);
        Assert.Equal(MediaKind.Image, MediaSniffer.Detect(plan.AllParts()[0].Data.Span[..512]).Kind);
    }

    [Fact]
    public void OverlappingHeaderAndBodyKeepTheLongestAvailableParts()
    {
        // The base value is neither recognisable media nor a valid part map, so it
        // is treated as raw bytes at offset 0; slice 1 lands at kInSlice.
        var baseValue = BuildJpeg(64);
        var slice = new byte[StreamingLayout.InSlice];
        baseValue.CopyTo(slice, 0);

        var entries = new[] { Entry(0x42, 0, baseValue), Entry(0x42, 1, slice) };
        var plan = StreamedFilePlanner.BuildPlan(
            Group(entries),
            entry => entry.Key.Low == 0 ? baseValue : slice);

        Assert.Equal(StreamingLayout.InSlice, plan.FileSize);
        Assert.Equal(2, plan.Fragments.Count);
        Assert.Contains(plan.AllParts(), p => p.Offset == 0 && p.Length == StreamingLayout.PartSize);
        Assert.Equal(baseValue, plan.AllParts()[0].Data.Span[..baseValue.Length].ToArray());
        Assert.Equal(StreamingLayout.InSlice, plan.CachedBytes);
        Assert.Contains(plan.AllParts(), p => p.Offset + p.Length == StreamingLayout.InSlice);
    }

    [Fact]
    public void AGoodHeaderCarriesTheFirstSliceAsASecondMap()
    {
        // Header map: one part at kInSlice + 4096 (the index at the end of the
        // file), followed by the folded-in first slice: parts at 0 and 128 KiB.
        var header = SerializeMap([Part(StreamingLayout.InSlice + 4096, RandomBytes(32))])
            .Concat(SerializeMap(
            [
                Part(0, RandomBytes(16)),
                Part(StreamingLayout.PartSize, RandomBytes(16)),
            ]))
            .ToArray();

        var plan = StreamedFilePlanner.BuildPlan(Group([Entry(1, 0, header)]), _ => header);

        Assert.True(plan.LooksLikeHeaderMap);
        Assert.Equal(
            [0, StreamingLayout.PartSize, StreamingLayout.InSlice + 4096],
            plan.AllParts().Select(static p => p.Offset).Order().ToArray());
    }

    [Fact]
    public void SvgTextInsideAComplexMapDoesNotTurnItsFramingIntoFileBytes()
    {
        var first = Enumerable.Repeat((byte)' ', StreamingLayout.PartSize).ToArray();
        "<svg xmlns='http://www.w3.org/2000/svg'><!--"u8.CopyTo(first);
        var last = "--></svg>"u8.ToArray();
        var lastOffset = 2 * StreamingLayout.PartSize;
        var value = SerializeMap([Part(0, first), Part(lastOffset, last)]);
        var plan = StreamedFilePlanner.BuildPlan([Entry(1, 0, value)], _ => value);

        Assert.True(plan.HasGaps);
        Assert.Equal(lastOffset + last.Length, plan.FileSize);
        Assert.Equal(first.Length + last.Length, plan.CachedBytes);
        Assert.Equal("svg", plan.Format.Extension);
        Assert.Collection(plan.AllParts(),
            part => Assert.Equal(first, part.Data.ToArray()),
            part => Assert.Equal(last, part.Data.ToArray()));
    }

    [Fact]
    public void ShortRawBodyWhoseFirstSamplesResembleAMapKeepsItsEntireTail()
    {
        var raw = RandomBytes(256);
        SerializeMap([Part(0, new byte[8])]).CopyTo(raw, 0);
        var plan = StreamedFilePlanner.BuildPlan([Entry(1, 3, raw)], _ => raw);

        var part = Assert.Single(plan.AllParts());
        Assert.Equal(2L * StreamingLayout.InSlice, part.Offset);
        Assert.Equal(raw, part.Data.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EmptyFoldedMapAndSerializationPaddingContributeNoFileBytes(bool folded)
    {
        var bytes = new byte[folded ? 8192 : StreamingLayout.PartSize - 12];
        var offset = (folded ? 100 : 3) * StreamingLayout.PartSize;
        var map = SerializeMap([Part(offset, bytes)]);
        byte[] value = [.. map, .. new byte[folded ? 4 : 1]];
        var plan = StreamedFilePlanner.BuildPlan([Entry(1, 0, value)], _ => value);

        Assert.True(plan.Head.IsEmpty);
        Assert.Equal(bytes.Length, plan.CachedBytes);
        Assert.Equal(offset, Assert.Single(plan.Ranges).Offset);
    }

    [Fact]
    public void ACompleteSingleValueHasFullCoverage()
    {
        var jpeg = BuildJpeg(1024);
        var plan = StreamedFilePlanner.BuildPlan(Group([Entry(9, 0, jpeg)]), _ => jpeg);

        Assert.Equal(1.0, plan.Coverage, 3);
        Assert.False(plan.HasGaps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlanningSkipsValuesThatDisagreeWithTheIndex(bool wrongSize)
    {
        var bytes = RecoveryFixture.Wave(11);
        var checksum = XxHash32.Compute(bytes);
        var entry = new CacheEntry(new CacheKey(1, 0), PlaceId.Empty, wrongSize ? bytes.Length + 1 : bytes.Length,
            wrongSize ? checksum : checksum ^ 1, 0, default, default, 0);

        var plan = StreamedFilePlanner.BuildPlan([entry], _ => bytes);

        Assert.Empty(plan.Fragments);
        Assert.True(plan.Head.IsEmpty);
        Assert.Equal(0, plan.CachedBytes);
    }

    [Fact]
    public void ReopeningAPlanRejectsChangedBytesAndRemovesTheIncompleteOutput()
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Wave(11);
        var plan = StreamedFilePlanner.BuildPlan([Entry(1, 0, bytes)], _ => bytes);
        var fragment = Assert.Single(plan.Fragments);
        var output = Path.Combine(fixture.Root, "changed.wav");

        bytes = RecoveryFixture.Wave(44);

        Assert.Throws<InvalidDataException>(() => StreamedFileWriter.Write(plan, output));
        Assert.False(File.Exists(output));
        Assert.Throws<InvalidDataException>(() => plan.AllParts());
        Assert.Throws<InvalidDataException>(() => fragment.Map);
    }

    [Fact]
    public void AMissingMiddleSliceLeavesAGap()
    {
        var header = BuildJpeg(1024);
        var slice = new byte[StreamingLayout.InSlice];
        var entries = new[] { Entry(5, 0, header), Entry(5, 2, slice) };

        var plan = StreamedFilePlanner.BuildPlan(
            Group(entries),
            entry => entry.Key.Low == 0 ? header : slice);

        Assert.True(plan.HasGaps);
        Assert.Equal(2 * StreamingLayout.InSlice, plan.FileSize);
        Assert.InRange(plan.Coverage, 0.5, 0.7);
    }

    // ----------------------------------------------------------------- helpers

    private static IGrouping<ulong, CacheEntry> Group(IEnumerable<CacheEntry> entries) =>
        entries.GroupBy(static e => e.Key.High).Single();

    private static CacheEntry Entry(ulong high, ulong low, byte[] value) => new(
        new CacheKey(high, low),
        new PlaceId([1, 2, 3, 4, 5, 6, 7]),
        value.Length,
        XxHash32.Compute(value),
        0,
        DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch,
        0);

    private static byte[] BuildJpeg(int length)
    {
        var data = new byte[length];
        data[0] = 0xFF;
        data[1] = 0xD8;
        data[2] = 0xFF;
        data[3] = 0xE0;
        Random.Shared.NextBytes(data.AsSpan(4));
        return data;
    }

    /// <summary>One serialised part: offset, size, then the bytes.</summary>
    private static byte[] Part(int offset, byte[] data)
    {
        var result = new List<byte>(8 + data.Length);
        result.AddRange(Int32(offset));
        result.AddRange(Int32(data.Length));
        result.AddRange(data);
        return [.. result];
    }

    private static byte[] SerializeMap(IReadOnlyList<byte[]> parts)
    {
        var result = new List<byte>();
        result.AddRange(Int32(parts.Count));
        foreach (var part in parts)
        {
            result.AddRange(part);
        }

        return [.. result];
    }

    private static byte[] Int32(int value)
    {
        var bytes = new byte[4];
        BitConverter.TryWriteBytes(bytes, value);
        return bytes;
    }

    private static byte[] RandomBytes(int length)
    {
        var data = new byte[length];
        Random.Shared.NextBytes(data);
        return data;
    }
}
