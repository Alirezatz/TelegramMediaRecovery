using System.Buffers.Binary;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class CacheIndexRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BackupPlaceNamesRetainTheirIndexedSizeAndChecksum(bool damaged)
    {
        using var fixture = new RecoveryFixture();
        var place = PlaceId.FromHex("AB01CD02EF0304");
        var expected = RecoveryFixture.Bitmap(40);
        var record = BinlogBuilder.CompactStore(ReadyKey, expected.Length, XxHash32.Compute(expected), place, withTime: false);
        fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(false), .. record]);
        var canonical = fixture.WritePlace("cache", place, damaged ? RecoveryFixture.Bitmap(41) : expected);
        var held = Path.Combine(fixture.Root, "held");
        File.Move(canonical, held);
        var generation = Directory.GetParent(Path.GetDirectoryName(canonical)!)!.FullName;
        var bucket = Directory.CreateDirectory(Path.Combine(generation, "bA"));
        var reader = new CacheValueReader(LocalKeyLoader.Load(fixture.Source, ""), [generation]);
        var entry = new CacheEntry(ReadyKey, place, expected.Length, XxHash32.Compute(expected), 0, default, default, 0);
        Assert.Null(reader.Read(entry));
        File.Move(held, Path.Combine(bucket.FullName, Path.GetFileName(canonical).ToLowerInvariant()));

        var report = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output }).RunWithPasscode(fixture.Source, "");
        Assert.Equal(0, report.Counters.OrphanCandidates);
        if (damaged)
        {
            Assert.Empty(report.Items);
            Assert.Equal(SkipReason.ChecksumMismatch, Assert.Single(report.Skipped).Reason);
        }
        else
        {
            Assert.Equal(expected, reader.Read(entry)!.Value.ToArray());
            var item = Assert.Single(report.Items);
            Assert.Equal("binlog", item.Source);
            Assert.Equal(expected, File.ReadAllBytes(item.OutputPath!));
        }
    }

    private static readonly CacheKey ReadyKey = new(0x101, 70);
    private static readonly CacheKey RegularKey = new(0x101, 71);

    [Fact]
    public void AValidCaseVariantRecoversAfterTheCanonicalCopyFailsVerification()
    {
        using var fixture = new RecoveryFixture();
        var place = PlaceId.FromHex("AB01CD02EF0304");
        var bytes = RecoveryFixture.Bitmap(40);
        var checksum = XxHash32.Compute(bytes);
        var canonical = fixture.WritePlace("cache", place, bytes);
        var generation = Path.GetDirectoryName(Path.GetDirectoryName(canonical)!)!;
        var variant = Path.Combine(generation, place.ToRelativePath().ToLowerInvariant());
        if (File.Exists(variant)) { return; } // These spellings can coexist on a case-sensitive filesystem.

        Directory.CreateDirectory(Path.GetDirectoryName(variant)!);
        File.Copy(canonical, variant);
        fixture.WritePlace("cache", place, RecoveryFixture.Bitmap(41));
        var record = BinlogBuilder.CompactStore(ReadyKey, bytes.Length, checksum, place, withTime: false);
        fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(false), .. record]);

        var report = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output })
            .RunWithPasscode(fixture.Source, "");

        Assert.Empty(report.Skipped);
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(report.Items).OutputPath!));
    }

    [Theory]
    [InlineData("complete", "complete", "ready", 0)]
    [InlineData("empty", "complete", "empty", 0)]
    [InlineData("complete", "corrupt", "ready", 0)]
    [InlineData("complete", "prefix", "ready", 0)]
    [InlineData("corrupt", "complete", "regular", 1)]
    [InlineData("zero-prefix", "complete", "regular", 1)]
    [InlineData("prefix", "complete", "regular", 1)]
    [InlineData("prefix", "corrupt", "ready", 2)]
    [InlineData("zero-prefix", "prefix", "regular", 2)]
    [InlineData("torn-block", "complete", "regular", 1)]
    [InlineData("torn-block", "corrupt", "ready", 2)]
    public void CompactedAndRegularFilesSupplyOneGeneration(string ready, string regular, string selected, int warnings)
    {
        using var fixture = new RecoveryFixture();
        var directory = Path.Combine(fixture.Source, "user_data", "cache", "0");
        var regularPath = Path.Combine(directory, "binlog");
        Write(ready, ReadyKey);
        File.Move(regularPath, Path.Combine(directory, "binlog-ready"));
        Write(regular, RegularKey);
        var before = fixture.SourceHashes();

        var database = Assert.Single(CacheDatabaseLocator.Discover(fixture.Source));
        var result = CacheIndexReader.Read(database, LocalKeyLoader.Load(fixture.Source, ""));
        Assert.True(result.HasReadableIndex);
        Assert.Equal(warnings, result.Warnings.Count);
        if (selected == "empty") { Assert.Empty(result.Entries); }
        else { Assert.Equal(selected == "ready" ? ReadyKey : RegularKey, Assert.Single(result.Entries).Key); }
        Assert.Equal(result.Entries.Count, result.LiveEntryCount);
        Assert.Equal(before.OrderBy(x => x.Key), fixture.SourceHashes().OrderBy(x => x.Key));

        void Write(string state, CacheKey key)
        {
            var header = BinlogBuilder.Header(false);
            var store = BinlogBuilder.CompactStore(key, 70, 42, PlaceId.FromHex("01020304050607"), withTime: false);
            var tail = new byte[16]; tail[0] = 0x7F;
            fixture.WriteBinlog("cache", state switch
            {
                "empty" => header,
                "zero-prefix" => [.. header, .. tail],
                "prefix" => [.. header, .. store, .. tail],
                "torn-block" => [.. header, .. store, .. tail],
                _ => [.. header, .. store],
            });
            if (state == "corrupt") { File.WriteAllBytes(regularPath, [0, 0, 0, 0]); }
            if (state == "torn-block")
            {
                using var index = File.OpenWrite(regularPath);
                index.SetLength(index.Length - 15);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheFirstRejectedWideStoreRetainsItsPlaceEvenWhenTheReadyIndexIsEmpty(bool hasReadyIndex)
    {
        using var fixture = new RecoveryFixture();
        var header = BinlogBuilder.Header(false);
        if (hasReadyIndex)
        {
            fixture.WriteBinlog("cache", header);
            var path = Path.Combine(fixture.Source, "user_data", "cache", "0", "binlog");
            File.Move(path, path + "-ready");
        }
        var place = PlaceId.FromHex("01020304050607");
        var invalid = BinlogBuilder.Store(ReadyKey, 1, 0, 123, place);
        fixture.WriteBinlog("cache", [.. header, .. invalid]);

        var database = Assert.Single(CacheDatabaseLocator.Discover(fixture.Source));
        var index = CacheIndexReader.Read(database, LocalKeyLoader.Load(fixture.Source, ""));

        Assert.Empty(index.Entries);
        Assert.Equal(place, Assert.Single(index.IndexedPlaces));
        if (hasReadyIndex) { Assert.Empty(index.Warnings); }
        else { Assert.Contains("Store.size=0", Assert.Single(index.Warnings)); }
    }

    [Theory]
    [InlineData(CacheRecordFormat.TelegramDesktop, false, false)]
    [InlineData(CacheRecordFormat.TelegramDesktop, true, false)]
    [InlineData(CacheRecordFormat.TelegramDesktop, true, true)]
    [InlineData(CacheRecordFormat.WideEntrySize, false, false)]
    [InlineData(CacheRecordFormat.WideEntrySize, true, false)]
    [InlineData(CacheRecordFormat.WideEntrySize, true, true)]
    public void ARejectedStoreReportsTheFaultAndCannotBeExportedAsAnOrphan(CacheRecordFormat layout, bool bundled, bool wrongType)
    {
        using var fixture = new RecoveryFixture();
        var rejected = RecoveryFixture.Bitmap(40);
        var place = PlaceId.FromHex("01020304050607");
        var orphan = PlaceId.FromHex("02020304050607");
        var key = wrongType ? ReadyKey : default;
        var checksum = XxHash32.Compute(rejected);
        var store = layout == CacheRecordFormat.TelegramDesktop
            ? BinlogBuilder.CompactStore(key, rejected.Length, checksum, place, withTime: false)
            : BinlogBuilder.Store(key, 1, rejected.Length, checksum, place);
        if (wrongType) { store[0] = 0x7F; }
        byte[] bundle = bundled ? [0x02, 1, .. new byte[14]] : [];
        fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(false), .. bundle, .. store]);
        fixture.WritePlace("cache", place, rejected);
        fixture.WritePlace("cache", orphan, RecoveryFixture.Bitmap(41));

        var report = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = true })
            .RunWithPasscode(fixture.Source, "");

        var database = Assert.Single(report.Databases);
        Assert.Equal(0, database.RecordsRead);
        Assert.Equal(0, database.LiveEntries);
        Assert.Equal(1, report.Counters.OrphanCandidates);
        Assert.Equal(orphan.ToRelativePath(), Assert.Single(report.Items).Place);
        var warning = Assert.Single(database.Warnings);
        Assert.Contains(wrongType ? "Store.type=0x7F" : "Store.key=0", warning);
        Assert.Contains(bundled ? "@32" : "@16", warning);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DualTruncatedIndexesRecoverCompanionEntriesAsHistory(bool scanOrphans, bool mismatchedCompanion)
    {
        using var fixture = new RecoveryFixture();
        var first = RecoveryFixture.Bitmap(40);
        var second = RecoveryFixture.Bitmap(41);
        var firstPlace = PlaceId.FromHex("01020304050607");
        var secondPlace = PlaceId.FromHex("02020304050607");
        fixture.WritePlace("cache", firstPlace, first);
        fixture.WritePlace("cache", secondPlace, mismatchedCompanion ? RecoveryFixture.Bitmap(99) : second);
        var firstStore = BinlogBuilder.CompactStore(ReadyKey, first.Length, XxHash32.Compute(first), firstPlace, withTime: false);
        var secondStore = BinlogBuilder.CompactStore(RegularKey, second.Length, XxHash32.Compute(second), secondPlace, withTime: false);
        WriteInterruptedPair(fixture, firstStore, [.. firstStore, .. secondStore]);
        var before = fixture.SourceHashes();

        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = scanOrphans });
        var report = engine.RunWithPasscode(fixture.Source, "");
        var database = Assert.Single(report.Databases);
        Assert.Equal(1, database.LiveEntries);
        Assert.Equal(0, database.OlderVersionEntries);
        Assert.Equal(0, report.Counters.OrphanCandidates);
        if (mismatchedCompanion)
        {
            Assert.Equal(ReadyKey, Assert.Single(report.Items).Key);
            Assert.Contains(report.Skipped, skipped => skipped.Key == RegularKey && skipped.Reason == SkipReason.ChecksumMismatch);
        }
        else
        {
            Assert.Equal(2, report.Items.Count);
            var recovered = Assert.Single(report.Items, item => item.Key == RegularKey);
            Assert.Equal("binlog-fallback", recovered.Source);
            Assert.Equal(second.Length, recovered.Size);
            Assert.Equal(second, File.ReadAllBytes(recovered.OutputPath!));
        }

        using var session = new TelegramMediaRecovery.Core.Browsing.RecoverySession(fixture.Source);
        var catalog = session.Scan();
        Assert.Equal(mismatchedCompanion ? 1 : 2, catalog.Items.Count);
        if (!mismatchedCompanion)
        {
            var item = Assert.Single(catalog.Items, item => item.Key == RegularKey);
            Assert.Equal(second, session.ReadPreviewBytes(item));
            var exported = Assert.Single(session.Export([item], Path.Combine(fixture.Root, "selection")).Report.Items);
            Assert.Equal("binlog-fallback", exported.Source);
            Assert.Equal(second, File.ReadAllBytes(exported.OutputPath!));
        }

        var liveOnly = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = Path.Combine(fixture.Root, "live"),
            IncludeOldVersions = false,
            ScanOrphans = false,
        }).RunWithPasscode(fixture.Source, "");
        Assert.Equal(ReadyKey, Assert.Single(liveOnly.Items).Key);
        Assert.Equal(before.OrderBy(x => x.Key), fixture.SourceHashes().OrderBy(x => x.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveOnlyOrphanScanExcludesPlacesNamedByTheInterruptedCompanion(bool mismatchedCompanion)
    {
        using var fixture = new RecoveryFixture();
        var primary = RecoveryFixture.Bitmap(40);
        var companion = RecoveryFixture.Bitmap(41);
        var orphan = RecoveryFixture.Bitmap(42, size: 80);
        var primaryPlace = PlaceId.FromHex("01020304050607");
        var companionPlace = PlaceId.FromHex("02020304050607");
        var orphanPlace = PlaceId.FromHex("03020304050607");
        fixture.WritePlace("cache", primaryPlace, primary);
        fixture.WritePlace("cache", companionPlace, mismatchedCompanion ? RecoveryFixture.Bitmap(99) : companion);
        fixture.WritePlace("cache", orphanPlace, orphan);
        var primaryStore = BinlogBuilder.CompactStore(ReadyKey, primary.Length, XxHash32.Compute(primary), primaryPlace, withTime: false);
        var companionStore = BinlogBuilder.CompactStore(RegularKey, companion.Length, XxHash32.Compute(companion), companionPlace, withTime: false);
        WriteInterruptedPair(fixture, primaryStore, [.. primaryStore, .. companionStore]);

        var engine = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            IncludeOldVersions = false,
            ScanOrphans = true,
        });
        var report = engine.RunWithPasscode(fixture.Source, "");

        Assert.Equal(1, report.Counters.OrphanCandidates);
        Assert.Equal(2, report.Items.Count);
        var indexed = Assert.Single(report.Items, item => item.Source == "binlog");
        Assert.Equal(ReadyKey, indexed.Key);
        Assert.Equal(primary, File.ReadAllBytes(indexed.OutputPath!));
        var unindexed = Assert.Single(report.Items, item => item.Source == "orphan");
        Assert.Equal(orphanPlace.ToRelativePath(), unindexed.Place);
        Assert.Equal(orphan, File.ReadAllBytes(unindexed.OutputPath!));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ACompleteReadyIndexCanUseTheRegularCopyWithoutRevivingRemovedKeys(bool includeOldVersions, bool damagedCopy)
    {
        using var fixture = new RecoveryFixture();
        var expected = RecoveryFixture.Bitmap(40);
        var removed = RecoveryFixture.Bitmap(41);
        var mainPlace = PlaceId.FromHex("01020304050607");
        var copyPlace = PlaceId.FromHex("02020304050607");
        var removedPlace = PlaceId.FromHex("03020304050607");
        var header = BinlogBuilder.Header(false);
        byte[] Store(CacheKey key, PlaceId place, byte[] value) =>
            BinlogBuilder.CompactStore(key, value.Length, XxHash32.Compute(value), place, withTime: false);

        var obsolete = Store(RegularKey, removedPlace, removed);
        fixture.WriteBinlog("cache", [.. header, .. Store(ReadyKey, mainPlace, expected), .. obsolete, .. BinlogBuilder.MultiRemove(RegularKey)]);
        var binlog = Path.Combine(fixture.Source, "user_data", "cache", "0", "binlog");
        File.Move(binlog, binlog + "-ready");
        fixture.WriteBinlog("cache", [.. header, .. Store(ReadyKey, copyPlace, expected), .. obsolete]);
        fixture.WritePlace("cache", copyPlace, damagedCopy ? RecoveryFixture.Bitmap(99) : expected);
        fixture.WritePlace("cache", removedPlace, removed);

        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            IncludeOldVersions = includeOldVersions,
            ScanOrphans = true,
        }).RunWithPasscode(fixture.Source, "");

        var database = Assert.Single(report.Databases);
        Assert.Empty(database.Warnings);
        Assert.Equal(3, database.RecordsRead);
        Assert.Equal(1, database.LiveEntries);
        Assert.Equal(1, report.Counters.EntriesSeen);
        Assert.Equal(0, report.Counters.OrphanCandidates);
        if (damagedCopy)
        {
            Assert.Empty(report.Items);
            Assert.Equal(SkipReason.ChecksumMismatch, Assert.Single(report.Skipped).Reason);
        }
        else
        {
            Assert.Empty(report.Skipped);
            var item = Assert.Single(report.Items);
            Assert.Equal(ReadyKey, item.Key);
            Assert.Equal("binlog", item.Source);
            Assert.Equal(copyPlace.ToRelativePath(), item.Place);
            Assert.Equal(expected, File.ReadAllBytes(item.OutputPath!));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CompleteRegularIndexUsesTheReadyPrefixOnlyToExcludeOrphans(bool includeOldVersions, bool changedValue)
    {
        using var fixture = new RecoveryFixture();
        var expected = RecoveryFixture.Bitmap(41);
        var readyPlace = PlaceId.FromHex("02020304050607");
        fixture.WritePlace("cache", readyPlace, changedValue ? RecoveryFixture.Bitmap(99) : expected);
        var record = BinlogBuilder.CompactStore(ReadyKey, expected.Length, XxHash32.Compute(expected), readyPlace, withTime: false);
        fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(false), .. record, 0x7F, .. new byte[15]]);
        var binlog = Path.Combine(fixture.Source, "user_data", "cache", "0", "binlog");
        File.Move(binlog, binlog + "-ready");

        var active = RecoveryFixture.Bitmap(40);
        fixture.Add("cache", RegularKey, active);
        fixture.Commit(trackEstimatedTime: false);
        var orphan = RecoveryFixture.Bitmap(42, size: 80);
        var orphanPlace = PlaceId.FromHex("03020304050607");
        fixture.WritePlace("cache", orphanPlace, orphan);

        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            IncludeOldVersions = includeOldVersions,
            ScanOrphans = true,
        }).RunWithPasscode(fixture.Source, "");

        Assert.Equal(1, report.Counters.EntriesSeen);
        Assert.Equal(1, report.Counters.OrphanCandidates);
        Assert.Empty(report.Skipped);
        Assert.Equal(2, report.Items.Count);
        var indexed = Assert.Single(report.Items, item => item.Source == "binlog");
        Assert.Equal(RegularKey, indexed.Key);
        Assert.Equal(active, File.ReadAllBytes(indexed.OutputPath!));
        var recoveredOrphan = Assert.Single(report.Items, item => item.Source == "orphan");
        Assert.Equal(orphanPlace.ToRelativePath(), recoveredOrphan.Place);
        Assert.Equal(orphan, File.ReadAllBytes(recoveredOrphan.OutputPath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadyPrefixCanSupplyAVerifiedCopyOfAKeyFromTheCompleteRegularIndex(bool includeOldVersions)
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Bitmap(40);
        var checksum = XxHash32.Compute(bytes);
        var mainPlace = PlaceId.FromHex("01020304050607");
        var copyPlace = PlaceId.FromHex("02020304050607");
        fixture.WritePlace("cache", copyPlace, bytes);
        var copy = BinlogBuilder.CompactStore(ReadyKey, bytes.Length, checksum, copyPlace, withTime: false);
        var primary = BinlogBuilder.CompactStore(ReadyKey, bytes.Length, checksum, mainPlace, withTime: false);
        WriteInterruptedPair(fixture, copy, primary);
        fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(false), .. primary]);

        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            IncludeOldVersions = includeOldVersions,
            ScanOrphans = true,
        }).RunWithPasscode(fixture.Source, "");

        Assert.Empty(report.Skipped);
        Assert.Equal(0, report.Counters.OrphanCandidates);
        var item = Assert.Single(report.Items);
        Assert.Equal("binlog", item.Source);
        Assert.Equal(copyPlace.ToRelativePath(), item.Place);
        Assert.Equal(bytes, File.ReadAllBytes(item.OutputPath!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedCompanionSuppliesOnlyMatchingLocationsForExistingKeys(bool matchesPrimary)
    {
        using var fixture = new RecoveryFixture();
        var expected = RecoveryFixture.Bitmap(40);
        var available = matchesPrimary ? expected : RecoveryFixture.Bitmap(41);
        var firstPlace = PlaceId.FromHex("01020304050607");
        var alternatePlace = PlaceId.FromHex("02020304050607");
        fixture.WritePlace("cache", alternatePlace, available);
        var primary = BinlogBuilder.CompactStore(ReadyKey, expected.Length, XxHash32.Compute(expected), firstPlace, withTime: false);
        var alternate = BinlogBuilder.CompactStore(ReadyKey, available.Length, XxHash32.Compute(available), alternatePlace, withTime: false);
        WriteInterruptedPair(fixture, primary, alternate);

        var report = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = true })
            .RunWithPasscode(fixture.Source, "");
        Assert.Equal(0, report.Counters.OrphanCandidates);
        if (matchesPrimary)
        {
            var item = Assert.Single(report.Items);
            Assert.Equal(alternatePlace.ToRelativePath(), item.Place);
            Assert.Equal("binlog", item.Source);
            Assert.Equal(expected, File.ReadAllBytes(item.OutputPath!));
        }
        else
        {
            Assert.Empty(report.Items);
            Assert.Equal(ReadyKey, Assert.Single(report.Skipped).Key);
        }
    }

    [Theory]
    [InlineData(1)] // Entirely covered by the header, but the slice proves a larger minimum length.
    [InlineData(3)]
    public void StreamReportsFallbackWhenABodySliceUsesTheCompanionIndex(int slice)
    {
        using var fixture = new RecoveryFixture();
        const string database = "media_cache";
        var key = new CacheKey(1, 512);
        var header = RecoveryFixture.Wave(42, StreamingLayout.PartSize);
        var body = slice == 1 ? header : Enumerable.Repeat((byte)77, StreamingLayout.PartSize).ToArray();
        var offset = (slice - 1) * StreamingLayout.InSlice;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), offset + body.Length - 8);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40), offset + body.Length - 44);
        var headerPlace = PlaceId.FromHex("01020304050607");
        var bodyPlace = PlaceId.FromHex("02020304050607");
        fixture.WritePlace(database, headerPlace, header);
        fixture.WritePlace(database, bodyPlace, body);
        var primary = BinlogBuilder.CompactStore(key, header.Length, XxHash32.Compute(header), headerPlace, withTime: false);
        var companion = BinlogBuilder.CompactStore(key.WithLowDelta((ulong)slice), body.Length,
            XxHash32.Compute(body), bodyPlace, withTime: false);
        WriteInterruptedPair(fixture, primary, [.. primary, .. companion], database);

        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, MinimumCoverage = 0, ScanOrphans = false });
        var item = Assert.Single(engine.RunWithPasscode(fixture.Source, "").Items);
        using var session = new TelegramMediaRecovery.Core.Browsing.RecoverySession(fixture.Source);
        var selected = Assert.Single(session.Scan().Items);
        var exported = Assert.Single(session.Export([selected], Path.Combine(fixture.Root, "selection")).Report.Items);
        foreach (var recovered in new[] { item, exported })
        {
            Assert.Equal("binlog-fallback", recovered.Source);
            Assert.Equal(key, recovered.Key);
            Assert.Equal(2, recovered.FragmentCount);
            Assert.Equal(Math.Max(StreamingLayout.MaxOnlyInHeader + 1, offset + body.Length), recovered.MinimumExpectedSize);
            using var output = File.OpenRead(recovered.OutputPath!);
            output.Position = offset;
            Assert.Equal(body[0], output.ReadByte());
        }
    }

    private static void WriteInterruptedPair(RecoveryFixture fixture, byte[] ready, byte[] regular, string database = "cache")
    {
        var path = Path.Combine(fixture.Source, "user_data", database, "0", "binlog");
        WriteInterrupted(ready);
        File.Move(path, path + "-ready");
        WriteInterrupted(regular);

        void WriteInterrupted(byte[] records)
        {
            fixture.WriteBinlog(database, [.. BinlogBuilder.Header(false), .. records, .. new byte[16]]);
            using var index = File.OpenWrite(path);
            index.SetLength(index.Length - 1);
        }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 16)]
    [InlineData(true, 1)]
    public void InterruptedIndexRetainsTheCompleteRecordAndItsVerifiedValue(bool bundled, int missingBytes)
    {
        using var fixture = new RecoveryFixture();
        var first = RecoveryFixture.Bitmap(40);
        var second = RecoveryFixture.Bitmap(41);
        var firstPlace = PlaceId.FromHex("01020304050607");
        var secondPlace = PlaceId.FromHex("02020304050607");
        fixture.WritePlace("cache", firstPlace, first);
        fixture.WritePlace("cache", secondPlace, second);
        var firstStore = BinlogBuilder.CompactStore(ReadyKey, first.Length, XxHash32.Compute(first), firstPlace, withTime: false);
        var secondStore = BinlogBuilder.CompactStore(RegularKey, second.Length, XxHash32.Compute(second), secondPlace, withTime: false);
        byte[] bundle = [2, 2, .. new byte[14]];
        fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(false), .. (bundled ? bundle : []), .. firstStore, .. secondStore]);
        var path = Path.Combine(fixture.Source, "user_data", "cache", "0", "binlog");
        using (var index = File.OpenWrite(path))
        {
            index.SetLength(index.Length - missingBytes);
        }
        var before = fixture.SourceHashes();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var parsed = CacheBinlogReader.ReadFile(path, key, 0);
        Assert.True(parsed.Truncated);
        Assert.Equal(ReadyKey, Assert.Single(parsed.Entries).Key);
        if (missingBytes % 16 != 0) { Assert.Throws<InvalidDataException>(() => TdefFile.Open(path, key)); }

        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            ScanOrphans = false,
            WriteHtmlReport = true,
            ReportLanguage = UiLanguage.SimplifiedChinese,
        }).Run(fixture.Source, key);
        var warning = Assert.Single(Assert.Single(report.Databases).Warnings);
        Assert.Contains("索引在第", warning);
        Assert.Contains(warning, System.Net.WebUtility.HtmlDecode(File.ReadAllText(Path.Combine(report.OutputDirectory, "index.html"))));
        Assert.Equal(first, File.ReadAllBytes(Assert.Single(report.Items).OutputPath!));
        using var session = new TelegramMediaRecovery.Core.Browsing.RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal(first, session.ReadPreviewBytes(item));
        Assert.Equal(before.OrderBy(x => x.Key), fixture.SourceHashes().OrderBy(x => x.Key));
    }

    [Fact]
    public void VersionPathUsesThePhysicalFolderThatContainsTheIndexedGeneration()
    {
        using var fixture = new RecoveryFixture();
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        var database = Path.Combine(fixture.Source, "user_data", "cache");
        var alias = Path.Combine(database, "00");
        Directory.Move(Path.Combine(database, "0"), alias);
        Directory.CreateDirectory(Path.Combine(database, "0"));

        var version = Assert.Single(CacheVersionStore.EnumerateVersions(database));

        Assert.Equal(0, version.Number);
        Assert.Equal(alias, version.VersionPath);
        Assert.Equal(version.VersionPath, Path.GetDirectoryName(version.BinlogPath));
    }

    [Fact]
    public void ReusedGenerationNumbersUseAvailableAgeEvidenceWhileTheMarkerRemainsAuthoritative()
    {
        using var fixture = new RecoveryFixture();
        var oldValue = RecoveryFixture.Bitmap(51);
        var newValue = RecoveryFixture.Bitmap(52);
        var oldPlace = PlaceId.FromHex("01020304050607");
        var newPlace = PlaceId.FromHex("02020304050607");
        var databasePath = Path.Combine(fixture.Source, "user_data", "cache");
        var versionZero = Path.Combine(databasePath, "0");
        var versionTwo = Path.Combine(databasePath, "2");
        byte[] Index(PlaceId place, byte[] value) => [.. BinlogBuilder.Header(false, 0),
            .. BinlogBuilder.CompactStore(ReadyKey, value.Length, XxHash32.Compute(value), place, withTime: false)];

        fixture.WritePlace("cache", oldPlace, oldValue);
        fixture.WriteBinlog("cache", Index(oldPlace, oldValue));
        Directory.Move(versionZero, versionTwo);
        fixture.WritePlace("cache", newPlace, newValue);
        fixture.WriteBinlog("cache", Index(newPlace, newValue));
        var oldBinlog = Path.Combine(versionTwo, "binlog");
        var newBinlog = Path.Combine(versionZero, "binlog");
        var olderWrite = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(oldBinlog, olderWrite);
        File.SetLastWriteTimeUtc(newBinlog, olderWrite.AddDays(1));

        var database = Assert.Single(CacheDatabaseLocator.Discover(fixture.Source));
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var unmarked = CacheIndexReader.Read(database, key);
        Assert.Equal(new[] { versionZero, versionTwo }, unmarked.VersionDirectories);
        Assert.Equal(0, unmarked.LiveVersion);
        Assert.Equal(newValue, SelectedValue(unmarked));
        Assert.Contains(unmarked.Warnings, warning => warning.Contains("estimated", StringComparison.Ordinal));
        Assert.Equal(0, CacheIndexReader.Read(database, key, includeOldVersions: false).LiveVersion);

        File.SetLastWriteTimeUtc(oldBinlog, File.GetLastWriteTimeUtc(newBinlog));
        Assert.Equal(2, CacheIndexReader.Read(database, key, includeOldVersions: false).LiveVersion);
        File.SetLastWriteTimeUtc(oldBinlog, olderWrite);

        var versionOne = Path.Combine(databasePath, "1");
        Directory.CreateDirectory(versionOne);
        File.WriteAllBytes(Path.Combine(databasePath, "version"), [1, 0, 0, 0]);
        var marked = CacheIndexReader.Read(database, key);
        Assert.Equal(new[] { versionOne, versionZero, versionTwo }, marked.VersionDirectories);
        Assert.Equal(newValue, SelectedValue(marked));
        var liveOnly = CacheIndexReader.Read(database, key, includeOldVersions: false);
        Assert.Equal(versionOne, Assert.Single(liveOnly.VersionDirectories));
        Assert.Empty(liveOnly.Entries);

        byte[] SelectedValue(CacheIndexSnapshot snapshot)
        {
            var reader = new CacheValueReader(key, snapshot.VersionDirectories);
            var entry = Assert.Single(snapshot.Entries);
            Assert.Equal(0, entry.Version);
            using var value = reader.Open(entry);
            Assert.NotNull(value);
            return value.Memory.ToArray();
        }
    }

    [Fact]
    public void AnIndexedPhysicalFolderPrecedesAMovedCopyWhenVersionNumbersCoincide()
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Bitmap(45);
        fixture.Add("cache", ReadyKey, bytes);
        fixture.Commit(trackEstimatedTime: false);
        var cache = Path.Combine(fixture.Source, "user_data", "cache");
        var marked = Path.Combine(cache, "0");
        var indexed = Path.Combine(cache, "00");
        var moved = Path.Combine(cache, "2");
        var relativePlace = Path.GetRelativePath(marked, fixture.Place(ReadyKey));
        Directory.Move(marked, indexed);
        var movedPlace = Path.Combine(moved, relativePlace);
        Directory.CreateDirectory(Path.GetDirectoryName(movedPlace)!);
        var indexedPlace = Path.Combine(indexed, relativePlace);
        File.Copy(indexedPlace, movedPlace);
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        File.WriteAllBytes(Path.Combine(cache, "version"), [0, 0, 0, 0]);
        var earlier = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(indexed, "binlog"), earlier);
        Directory.SetLastWriteTimeUtc(moved, earlier.AddDays(1));

        var key = LocalKeyLoader.Load(fixture.Source, "");
        var snapshot = CacheIndexReader.Read(Assert.Single(CacheDatabaseLocator.Discover(fixture.Source)), key);
        Assert.Equal(new[] { marked, moved, indexed }, snapshot.VersionDirectories);
        var entry = Assert.Single(snapshot.Entries);
        var reader = new CacheValueReader(key, snapshot.VersionDirectories);

        using (var original = reader.Open(entry))
        {
            Assert.NotNull(original);
            Assert.Equal(0, original.SourceVersion);
            Assert.Equal(bytes, original.Memory.ToArray());
            Assert.Equal(0, reader.FallbackHits);
        }

        File.Delete(indexedPlace);
        using var fallback = reader.Open(entry);
        Assert.NotNull(fallback);
        Assert.Equal(2, fallback.SourceVersion);
        Assert.Equal(bytes, fallback.Memory.ToArray());
        Assert.Equal(1, reader.FallbackHits);
    }

    [Fact]
    public void IndexedAlternateCanStillBeFoundAfterMovingToAnotherSelectedGeneration()
    {
        using var fixture = new RecoveryFixture();
        var mainPlace = PlaceId.FromHex("01020304050607");
        var otherPlace = PlaceId.FromHex("02020304050607");
        var bytes = RecoveryFixture.Bitmap(46);
        var checksum = XxHash32.Compute(bytes);
        var originalPath = fixture.WritePlace("cache", otherPlace, bytes);
        var oldDirectory = Path.Combine(fixture.Source, "user_data", "cache", "0");
        var newDirectory = Path.Combine(Path.GetDirectoryName(oldDirectory)!, "1");
        Directory.CreateDirectory(newDirectory);
        byte[] Index(PlaceId place) => [.. BinlogBuilder.Header(false),
            .. BinlogBuilder.CompactStore(ReadyKey, bytes.Length, checksum, place, withTime: false)];
        fixture.WriteBinlog("cache", Index(mainPlace));
        File.Move(Path.Combine(oldDirectory, "binlog"), Path.Combine(newDirectory, "binlog"));
        fixture.WriteBinlog("cache", Index(otherPlace));
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(oldDirectory)!, "version"), [1, 0, 0, 0]);

        var key = LocalKeyLoader.Load(fixture.Source, "");
        var snapshot = CacheIndexReader.Read(Assert.Single(CacheDatabaseLocator.Discover(fixture.Source)), key);
        var entry = Assert.Single(snapshot.Entries);
        Assert.Equal(new IndexedPlace(0, otherPlace, oldDirectory), Assert.Single(entry.AlternateLocations));
        var reader = new CacheValueReader(key, snapshot.VersionDirectories);
        using (var indexed = reader.Open(entry))
        {
            Assert.NotNull(indexed);
            Assert.Equal(0, indexed.SourceVersion);
        }

        var movedPath = Path.Combine(newDirectory, otherPlace.ToRelativePath());
        Directory.CreateDirectory(Path.GetDirectoryName(movedPath)!);
        File.Move(originalPath, movedPath);
        using var moved = reader.Open(entry);
        Assert.NotNull(moved);
        Assert.Equal(1, moved.SourceVersion);
        Assert.Equal(bytes, moved.Memory.ToArray());
        Assert.Equal(otherPlace, moved.SourceOf(entry).Place);
    }

    [Fact]
    public void IndexedPlacesRecordEachGenerationsSurvivingLocationsBeforeMergingKeys()
    {
        using var fixture = new RecoveryFixture();
        var dbPath = Path.Combine(fixture.Source, "user_data", "cache");
        var live = PlaceId.FromHex("01020304050601");
        var obsolete = PlaceId.FromHex("01020304050602");
        var equivalent = PlaceId.FromHex("01020304050603");
        var removed = PlaceId.FromHex("01020304050604");
        var replaced = PlaceId.FromHex("01020304050605");
        var replacement = PlaceId.FromHex("01020304050606");
        var header = BinlogBuilder.Header(false);
        byte[] Store(CacheKey key, uint checksum, PlaceId place) => BinlogBuilder.CompactStore(key, 70, checksum, place, withTime: false);

        fixture.WriteBinlog("cache", [.. header, .. Store(ReadyKey, 20, live)]);
        Directory.Move(Path.Combine(dbPath, "0"), Path.Combine(dbPath, "2"));
        fixture.WriteBinlog("cache", [.. header, .. Store(ReadyKey, 10, obsolete), .. Store(RegularKey, 30, removed),
            .. BinlogBuilder.MultiRemove(RegularKey)]);
        Directory.Move(Path.Combine(dbPath, "0"), Path.Combine(dbPath, "1"));
        fixture.WriteBinlog("cache", [.. header, .. Store(ReadyKey, 20, equivalent), .. Store(RegularKey, 40, replaced),
            .. Store(RegularKey, 50, replacement)]);
        File.WriteAllBytes(Path.Combine(dbPath, "version"), BitConverter.GetBytes(2));

        var db = Assert.Single(CacheDatabaseLocator.Discover(fixture.Source));
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var all = CacheIndexReader.Read(db, key);
        Assert.True(all.IndexedPlaces.SetEquals([live, obsolete, equivalent, replacement]));
        var winning = Assert.Single(all.Entries, e => e.Key == ReadyKey);
        Assert.Equal(live, winning.Place);
        Assert.Equal(new IndexedPlace(0, equivalent, Path.Combine(dbPath, "0")), Assert.Single(winning.AlternateLocations));
        Assert.True(CacheIndexReader.Read(db, key, includeOldVersions: false).IndexedPlaces.SetEquals([live]));
    }
}
