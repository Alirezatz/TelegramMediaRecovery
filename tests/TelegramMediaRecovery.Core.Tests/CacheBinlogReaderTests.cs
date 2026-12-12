namespace TelegramMediaRecovery.Core.Tests;

/// <summary>
/// Tests for the binlog record framing, which is the single most important thing
/// this project has to get right.
/// </summary>
public sealed class CacheBinlogReaderTests
{
    private static PlaceId Place(int seed) => new([(byte)seed, 0xDE, 0xDB, 0x9A, 0x6F, 0xF5, 0x19]);

    private static byte[] StorePart(CacheRecordFormat layout, bool withTime, CacheKey key, int size, PlaceId place) =>
        layout == CacheRecordFormat.TelegramDesktop ? BinlogBuilder.CompactStore(key, size, 123, place, withTime: withTime)
            : withTime ? BinlogBuilder.StoreWithTime(key, 1, size, 123, place, 1_700_000_000, 1000)
                : BinlogBuilder.Store(key, 1, size, 123, place);

    [Fact]
    public void HeaderFlagsSelectTheTimestampedRecordSize()
    {
        var header = CacheBasicHeader.Parse(BinlogBuilder.Header(trackEstimatedTime: true));

        Assert.Equal(0, header.Format);
        Assert.True(header.TrackEstimatedTime);
        Assert.Equal(0x000001u, header.Flags);
        Assert.Equal(1_700_000_000u, header.SystemTime);
        Assert.False(CacheBasicHeader.Parse(BinlogBuilder.Header(trackEstimatedTime: false)).TrackEstimatedTime);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1481)]
    [InlineData(4096)]
    [InlineData(0x0F_FFFF)]      // 16 MiB - 1, the classic client maximum
    [InlineData(0x7F_FFFE)]      // just under the 128 MiB hard limit
    public void EntrySizeSpansAllThreeBytesOfTheTwentyFourByteField(int size)
    {
        var key = new CacheKey(0x1234, 0x5678);
        var binlog = Concat(
            BinlogBuilder.Header(trackEstimatedTime: false),
            BinlogBuilder.Store(key, 1, size, 0xDEAD_BEEF, Place(0x21)));

        var result = CacheBinlogReader.Parse(binlog, version: 0);

        var entry = Assert.Single(result.Entries).Value;
        Assert.Equal(size, entry.Size);
        Assert.Equal(0xDEAD_BEEFu, entry.Checksum);
        Assert.Equal(1, entry.Tag);
    }

    [Fact]
    public void StoreWithTimeRecordsAreEightyBytes()
    {
        var key = new CacheKey(0x15201, 0x440200001b6100f8);
        var binlog = Concat(
            BinlogBuilder.Header(trackEstimatedTime: true),
            BinlogBuilder.StoreWithTime(key, 1, 1481, 0x983578A5, Place(0x12), 0x6AAA9B23, 0x6AAA9B23));

        var result = CacheBinlogReader.Parse(binlog, version: 0);

        var entry = Assert.Single(result.Entries).Value;
        Assert.Equal(1481, entry.Size);
        Assert.Equal(key, entry.Key);
        Assert.Equal("21/EDBDA9F65F91", entry.Place.ToRelativePath());
        Assert.False(result.Truncated);
    }

    [Fact]
    public void MultiRemoveErasesKeys()
    {
        var keep = new CacheKey(1, 10);
        var drop = new CacheKey(2, 20);

        var binlog = Concat(
            BinlogBuilder.Header(trackEstimatedTime: false),
            BinlogBuilder.Store(keep, 1, 100, 1, Place(1)),
            BinlogBuilder.Store(drop, 1, 200, 2, Place(2)),
            BinlogBuilder.MultiRemove(drop));

        var result = CacheBinlogReader.Parse(binlog, version: 0);

        Assert.Single(result.Entries);
        Assert.True(result.Entries.ContainsKey(keep));
        Assert.False(result.Entries.ContainsKey(drop));
    }

    [Fact]
    public void MultiAccessUpdatesOnlyTheAccessedKeysWallTime()
    {
        var key = new CacheKey(7, 7);
        var untouched = new CacheKey(7, 8);
        var binlog = Concat(
            BinlogBuilder.Header(trackEstimatedTime: true),
            BinlogBuilder.StoreWithTime(key, 1, 100, 1, Place(1), 1_700_000_000, 1_000),
            BinlogBuilder.StoreWithTime(untouched, 1, 100, 1, Place(2), 1_700_000_000, 1_000),
            BinlogBuilder.MultiAccess(relative: 1_500, systemTime: 1_700_000_500, key));

        var result = CacheBinlogReader.Parse(binlog, version: 0);

        var entry = result.Entries[key];
        Assert.Equal(100, entry.Size);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeSeconds(1_700_000_000),
            entry.StoreTime.ToUniversalTime());

        Assert.Equal(1_700_000_000, result.Entries[untouched].EstimatedLastUse.ToUnixTimeSeconds());
        Assert.Equal(
            DateTimeOffset.FromUnixTimeSeconds(1_700_000_500),
            entry.EstimatedLastUse.ToUniversalTime());
    }

    [Fact]
    public void CompactedEntriesWithOneWallTimeKeepTheirRelativeAges()
    {
        const uint dayOne = 1_700_000_000, dayTwo = dayOne + 86_400;
        var first = new CacheKey(1, 1);
        var second = new CacheKey(1, 2);
        var later = new CacheKey(1, 3);
        var result = CacheBinlogReader.Parse(Concat(
            BinlogBuilder.Header(true, dayOne),
            BinlogBuilder.MultiStore(true,
                BinlogBuilder.StoreWithTime(second, 1, 8, 1, Place(2), dayTwo, dayTwo),
                BinlogBuilder.StoreWithTime(first, 1, 8, 1, Place(1), dayTwo, dayOne)),
            BinlogBuilder.MultiAccess(dayTwo + 60, dayTwo + 60),
            BinlogBuilder.StoreWithTime(later, 1, 8, 1, Place(3), dayTwo + 120, dayTwo + 120)), 0);

        Assert.False(result.Truncated);
        Assert.Equal(dayOne, result.Entries[first].EstimatedLastUse.ToUnixTimeSeconds());
        Assert.Equal(dayTwo, result.Entries[second].EstimatedLastUse.ToUnixTimeSeconds());
        Assert.Equal(dayTwo + 120, result.Entries[later].EstimatedLastUse.ToUnixTimeSeconds());
    }

    [Fact]
    public void CompactionWithoutALaterEventDoesNotMoveTheSurvivingKeysToCompactionTime()
    {
        const uint origin = 1_700_000_000, compaction = origin + 86_400;
        var older = new CacheKey(1, 1);
        var newer = new CacheKey(1, 2);
        var result = CacheBinlogReader.Parse(Concat(
            BinlogBuilder.Header(true, origin),
            BinlogBuilder.MultiStore(true,
                BinlogBuilder.StoreWithTime(older, 1, 8, 1, Place(1), compaction, origin + 2),
                BinlogBuilder.StoreWithTime(newer, 1, 8, 1, Place(2), compaction, origin + 3))), 0);

        Assert.Equal(origin + 2, result.Entries[older].EstimatedLastUse.ToUnixTimeSeconds());
        Assert.Equal(origin + 3, result.Entries[newer].EstimatedLastUse.ToUnixTimeSeconds());
    }

    [Fact]
    public void ClockCorrectionAndNamedAccessLeaveOtherCompactedTimestampsIntact()
    {
        const uint origin = 1_700_000_000, adjusted = origin - 3500;
        var untouched = new CacheKey(1, 1);
        var accessed = new CacheKey(1, 2);
        var result = CacheBinlogReader.Parse(Concat(
            BinlogBuilder.Header(true, origin),
            BinlogBuilder.MultiStore(true,
                BinlogBuilder.StoreWithTime(untouched, 1, 8, 1, Place(1), origin + 100, origin + 20),
                BinlogBuilder.StoreWithTime(accessed, 1, 8, 1, Place(2), origin + 100, origin + 30)),
            BinlogBuilder.MultiAccess(origin + 30, adjusted),
            BinlogBuilder.MultiAccess(origin + 40, adjusted + 10, accessed)), 0);

        Assert.Equal(origin + 20, result.Entries[untouched].EstimatedLastUse.ToUnixTimeSeconds());
        Assert.Equal(adjusted + 10, result.Entries[accessed].EstimatedLastUse.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData(false, 0u, true)]
    [InlineData(true, 0u, false)]
    [InlineData(false, 60u, false)]
    public void OnlyAnAdjacentMatchingStoreCanDateTheNewestCompactedEntries(bool hasInterveningRemove, uint wallTimeDifference, bool confirmsDate)
    {
        const uint origin = 1_785_000_000, day = 86_400;
        const uint compactionWall = origin + 20 * day, newestRelative = origin + 6 * day;
        var appendedWall = compactionWall - wallTimeDifference;
        var older = new CacheKey(1, 1);
        var newer = new CacheKey(1, 2);
        var appended = new CacheKey(1, 3);
        var result = CacheBinlogReader.Parse(Concat(
            BinlogBuilder.Header(true, origin),
            BinlogBuilder.MultiStore(true,
                BinlogBuilder.StoreWithTime(older, 1, 8, 1, Place(1), compactionWall, origin + 2 * day),
                BinlogBuilder.StoreWithTime(newer, 1, 8, 1, Place(2), compactionWall, newestRelative)),
            hasInterveningRemove ? BinlogBuilder.MultiRemove(new CacheKey(1, 4)) : [],
            BinlogBuilder.StoreWithTime(appended, 1, 8, 1, Place(3), appendedWall, newestRelative),
            BinlogBuilder.MultiAccess(newestRelative, compactionWall - 2 * day)), 0);

        Assert.False(result.Truncated);
        Assert.Equal(origin + 2 * day, result.Entries[older].EstimatedLastUse.ToUnixTimeSeconds());
        Assert.Equal(confirmsDate ? compactionWall : newestRelative, result.Entries[newer].EstimatedLastUse.ToUnixTimeSeconds());
        Assert.Equal(appendedWall, result.Entries[appended].EstimatedLastUse.ToUnixTimeSeconds());
    }

    [Fact]
    public void MultiStorePartsAreAllApplied()
    {
        var first = new CacheKey(1, 1);
        var second = new CacheKey(1, 2);

        var binlog = Concat(
            BinlogBuilder.Header(trackEstimatedTime: false),
            BinlogBuilder.MultiStore(
                withTime: false,
                BinlogBuilder.Store(first, 1, 10, 0xAA, Place(1)),
                BinlogBuilder.Store(second, 2, 20, 0xBB, Place(2))));

        var result = CacheBinlogReader.Parse(binlog, version: 0);

        Assert.Equal(2, result.Entries.Count);
        Assert.Equal(10, result.Entries[first].Size);
        Assert.Equal(2, result.Entries[second].Tag);
        Assert.False(result.Truncated);
    }

    [Fact]
    public void AStoreAfterARemoveBringsTheKeyBack()
    {
        var key = new CacheKey(9, 9);
        var binlog = Concat(
            BinlogBuilder.Header(trackEstimatedTime: false),
            BinlogBuilder.Store(key, 1, 100, 1, Place(1)),
            BinlogBuilder.MultiRemove(key),
            BinlogBuilder.Store(key, 1, 300, 3, Place(2)));

        var result = CacheBinlogReader.Parse(binlog, version: 0);

        Assert.Equal(300, Assert.Single(result.Entries).Value.Size);
    }

    [Fact]
    public void ACompactStoreWithoutTimeIsFramedAndAutoDetected()
    {
        var key = new CacheKey(0x12345678, 0x98765432);
        var place = Place(2);
        var record = BinlogBuilder.CompactStore(key, 0x010203, 0x12345678, place, tag: 5, withTime: false);
        var result = CacheBinlogReader.Parse(Concat(BinlogBuilder.Header(false), record), 0);
        var entry = Assert.Single(result.Entries).Value;
        Assert.Equal(CacheRecordFormat.TelegramDesktop, result.RecordFormat);
        Assert.Equal(key, entry.Key);
        Assert.Equal(place, entry.Place);
        Assert.Equal(0x010203, entry.Size);
        Assert.Equal(0x12345678u, entry.Checksum);
        Assert.Equal(5, entry.Tag);
        Assert.False(result.Truncated);
    }

    [Fact]
    public void ACompactStoreWithSizeZeroStopsBeforeLaterRecords()
    {
        var good = BinlogBuilder.CompactStore(new CacheKey(1, 1), 100, 1, Place(1));
        var bad = BinlogBuilder.CompactStore(new CacheKey(2, 1), 0, 1, Place(2));
        var later = BinlogBuilder.CompactStore(new CacheKey(3, 1), 100, 1, Place(3));
        var result = CacheBinlogReader.Parse(Concat(BinlogBuilder.Header(true), good, bad, later), 0,
            format: CacheRecordFormat.TelegramDesktop);
        Assert.Single(result.Entries);
        Assert.Equal(1, result.RejectedRecords);
        Assert.True(result.Truncated);
    }

    [Theory]
    [InlineData(CacheRecordFormat.TelegramDesktop)]
    [InlineData(CacheRecordFormat.WideEntrySize)]
    public void AnInvalidMultiStorePartStopsBeforeLaterParts(CacheRecordFormat format)
    {
        byte[] Store(int index, int size) => format == CacheRecordFormat.TelegramDesktop
            ? BinlogBuilder.CompactStore(new CacheKey((ulong)index, 1), size, 1, Place((byte)index))
            : BinlogBuilder.StoreWithTime(new CacheKey((ulong)index, 1), 1, size, 1, Place((byte)index), 1_700_000_000, 1000);
        var parts = new[] { Store(1, 100), Store(2, 0), Store(3, 100) };
        var head = new byte[16]; head[0] = 2; head[1] = 3;
        var result = CacheBinlogReader.Parse(Concat([BinlogBuilder.Header(true), head, .. parts]), 0, format: format);
        Assert.Single(result.Entries);
        Assert.Equal(1, result.RejectedRecords);
        Assert.True(result.Truncated);
    }

    [Theory]
    [InlineData(CacheRecordFormat.TelegramDesktop, false)]
    [InlineData(CacheRecordFormat.TelegramDesktop, true)]
    [InlineData(CacheRecordFormat.WideEntrySize, false)]
    [InlineData(CacheRecordFormat.WideEntrySize, true)]
    public void AWrongBundlePartTypeStopsBeforeItCanReplaceAValidatedStore(CacheRecordFormat layout, bool withTime)
    {
        var key = new CacheKey(0, 700);
        var first = StorePart(layout, withTime, key, 70, Place(1));
        var bad = StorePart(layout, withTime, key, 70, Place(2));
        var later = StorePart(layout, withTime, new CacheKey(1, 0), 70, Place(3));
        bad[0] = 0x7F;
        byte[] head = [0x02, 3, .. new byte[14]];
        var result = CacheBinlogReader.Parse(Concat(BinlogBuilder.Header(withTime), head, first, bad, later), 0);

        Assert.Equal(layout, result.RecordFormat);
        Assert.Equal(Place(1), Assert.Single(result.Entries).Value.Place);
        Assert.Equal(0, result.RecordsRead);
        Assert.Equal(CacheBasicHeader.Size, result.StoppedAtOffset);
        Assert.Equal(1, result.RejectedRecords);
        Assert.True(result.Truncated);
    }

    [Theory]
    [InlineData(CacheRecordFormat.TelegramDesktop, false)]
    [InlineData(CacheRecordFormat.TelegramDesktop, true)]
    [InlineData(CacheRecordFormat.WideEntrySize, false)]
    [InlineData(CacheRecordFormat.WideEntrySize, true)]
    public void AutoDetectionRetainsTheValidatedPartsOfTheFirstDamagedBundle(CacheRecordFormat layout, bool withTime)
    {
        byte[] Store(CacheKey key, int size) => StorePart(layout, withTime, key, size, Place(1));

        var first = new CacheKey(0x101, 700);
        var head = new byte[16]; head[0] = 2; head[1] = 3;
        var result = CacheBinlogReader.Parse(Concat(BinlogBuilder.Header(withTime), head, Store(first, 256),
            Store(new CacheKey(0x101, 701), 0), Store(new CacheKey(0x101, 702), 256)), 0);

        Assert.Equal(layout, result.RecordFormat);
        Assert.Equal(first, Assert.Single(result.Entries).Key);
        Assert.Equal(CacheBasicHeader.Size, result.StoppedAtOffset);
        Assert.Equal(0, result.RecordsRead);
        Assert.Equal(1, result.RejectedRecords);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void AStoreWithSizeZeroIsRejected()
    {
        var record = BinlogBuilder.Store(new CacheKey(1, 1), 1, 100, 1, Place(1));
        record[8] = 0x00;
        record[16] = 0x00;
        record[24] = 0x00;

        var result = CacheBinlogReader.Parse(
            Concat(BinlogBuilder.Header(trackEstimatedTime: false), record),
            version: 0);

        Assert.Empty(result.Entries);
        Assert.Equal(1, result.RejectedRecords);
        Assert.True(result.Truncated);
    }

    [Theory]
    [InlineData(0x05)]
    [InlineData(0x09)]
    public void AnUnknownRecordTypeStopsTheScanWithoutLosingEarlierEntries(byte type)
    {
        var binlog = Concat(
            BinlogBuilder.Header(trackEstimatedTime: false),
            BinlogBuilder.Store(new CacheKey(1, 1), 1, 100, 1, Place(1)),
            [type, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);

        var result = CacheBinlogReader.Parse(binlog, version: 0);

        Assert.Single(result.Entries);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void ATruncatedTailIsIgnoredButEarlierRecordsSurvive()
    {
        var key = new CacheKey(1, 1);
        var full = Concat(
            BinlogBuilder.Header(trackEstimatedTime: false),
            BinlogBuilder.Store(key, 1, 100, 1, Place(1)),
            BinlogBuilder.Store(key, 2, 200, 2, Place(2)));

        // Cut the last record in half: the parser must not invent an entry from it.
        var result = CacheBinlogReader.Parse(full[..(full.Length - 20)], version: 0);

        Assert.Single(result.Entries);
        Assert.Equal(100, Assert.Single(result.Entries).Value.Size);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void ALogWithoutTimeTrackingStopsBeforeAnAccessBundle()
    {
        var key = new CacheKey(1, 10);
        var header = BinlogBuilder.Header(trackEstimatedTime: false);
        var store = BinlogBuilder.CompactStore(key, 256, 1, Place(1), withTime: false);
        var access = BinlogBuilder.MultiAccess(1_700_000_000, 1_700_000_000, key);

        var result = CacheBinlogReader.Parse(Concat(header, store, access), version: 0);

        Assert.True(result.Truncated);
        Assert.Equal(header.Length + store.Length, result.StoppedAtOffset);
        Assert.Equal(0, result.MultiAccessRecords);
        Assert.Equal(DateTimeOffset.UnixEpoch, Assert.Single(result.Entries).Value.EstimatedLastUse);
    }

    [Fact]
    public void AnUnsupportedFormatIsRejected()
    {
        var header = BinlogBuilder.Header(trackEstimatedTime: false);
        header[0] = 9;

        Assert.Throws<InvalidDataException>(() => CacheBinlogReader.Parse(header, version: 0));
    }

    [Fact]
    public void APayloadShorterThanTheHeaderIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => CacheBinlogReader.Parse(new byte[8], version: 0));
    }

    /// <summary>
    /// Each byte of a place id is written low nibble first, so a rendered path is
    /// the nibble-swapped form of the raw bytes.
    /// </summary>
    [Theory]
    [InlineData("21/EDBDA9F65F91", "12DEDB9A6FF519")]
    [InlineData("00/000000000000", "00000000000000")]
    [InlineData("FF/FFFFFFFFFFFF", "FFFFFFFFFFFFFF")]
    [InlineData("1A/4F97510D3D99", "A1F47915D0D399")]
    public void PlaceIdRendersTheBucketFolderAndFileName(string expected, string rawHex)
    {
        var place = PlaceId.FromHex(rawHex);

        Assert.Equal(expected, place.ToRelativePath());
        Assert.Equal(rawHex, place.ToHex());
        Assert.Equal(place, PlaceId.FromHex(place.ToHex()));
    }

    [Fact]
    public void PlaceIdOwnsItsBytesWhileUsedAsASetKey()
    {
        byte[] input = [1, 2, 3, 4, 5, 6, 7];
        var place = new PlaceId(input);
        var places = new HashSet<PlaceId> { place };

        input[0] = 10;

        Assert.Equal("01020304050607", place.ToHex());
        Assert.Contains(place, places);
    }

    [Fact]
    public void AccountFolderNamesAreRecognised()
    {
        Assert.True(CacheDatabaseLocator.IsAccountFolder("user_data"));
        Assert.True(CacheDatabaseLocator.IsAccountFolder("user_data#2"));
        Assert.True(CacheDatabaseLocator.IsAccountFolder("user_data#12"));
        Assert.False(CacheDatabaseLocator.IsAccountFolder("user_data#"));
        Assert.False(CacheDatabaseLocator.IsAccountFolder("user_dataX"));
        Assert.False(CacheDatabaseLocator.IsAccountFolder("temp"));
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(static p => p.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }
}
