using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class RecoverySessionTests
{
    [Fact]
    public void BatchAndSelectedRecoveryKeepTheSameStreamReadFailure()
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x10000);
        fixture.Add("media_cache", key, RecoveryFixture.Wave(32));
        fixture.Commit();

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        fixture.WritePlace("media_cache", PlaceId.FromHex("01020304050607"), RecoveryFixture.Wave(33));

        var batch = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = false })
            .RunWithPasscode(fixture.Source, "");
        var selected = session.Export([item], Path.Combine(fixture.Root, "selected")).Report;

        Assert.Empty(batch.Items);
        Assert.Empty(selected.Items);
        Assert.Equal(SkipReason.ChecksumMismatch, Assert.Single(batch.Skipped).Reason);
        Assert.Equal(SkipReason.ChecksumMismatch, Assert.Single(selected.Skipped).Reason);
    }

    [Fact]
    public void SelectionManifestReportsSelectionCountsSeparatelyFromBinlogCounts()
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x10000);
        var wave = RecoveryFixture.Wave(32, 11 * 1024 * 1024);
        fixture.Add("media_cache", key, wave[..StreamingLayout.PartSize]);
        fixture.Add("media_cache", key.WithLowDelta(2), wave[StreamingLayout.InSlice..]);
        fixture.Commit();

        var batch = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            WriteJsonManifest = true,
            ScanOrphans = false,
        }).RunWithPasscode(fixture.Source, "");
        using var session = new RecoverySession(fixture.Source);
        var selected = session.Export([Assert.Single(session.Scan().Items)], Path.Combine(fixture.Root, "selected")).Report;

        Assert.Equal(Assert.Single(batch.Items).Sha256, Assert.Single(selected.Items).Sha256);
        Assert.Equal(new RecoveryRunCounts(1, 2, null), batch.RunCounts);
        Assert.Equal(new RecoveryRunCounts(1, null, 1), selected.RunCounts);
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(selected.OutputDirectory, "manifest.json")));
        var summary = manifest.RootElement.GetProperty("Summary");
        Assert.Equal(1, summary.GetProperty("Databases").GetInt32());
        Assert.Equal(1, summary.GetProperty("SelectedItems").GetInt32());
        Assert.False(summary.TryGetProperty("BinlogEntries", out _));
    }

    [Theory]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 2)]
    public void AnOpenCatalogRevalidatesTheSameValueAfterGenerationChanges(bool placeChanged, bool contentsMatch, int markedVersion)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10001, 0x10000);
        var original = RecoveryFixture.Bitmap(42);
        fixture.Add("cache", key, original);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);

        var place = placeChanged ? new PlaceId([2, 3, 4, 5, 6, 7, 8]) : new PlaceId([1, 2, 3, 4, 5, 6, 7]);
        var bytes = contentsMatch ? original : RecoveryFixture.Bitmap(43);
        var oldGeneration = Path.Combine(fixture.Source, "user_data", "cache", "0");
        var database = Path.GetDirectoryName(oldGeneration)!;
        var relocatedVersion = markedVersion == 0 ? 0 : 1;
        File.Delete(fixture.Place(key));
        if (markedVersion == 0) { Directory.Move(oldGeneration, Path.Combine(fixture.Root, "retired")); }
        WriteGeneration(relocatedVersion, place, bytes);
        if (markedVersion == 2)
        {
            WriteGeneration(2, new PlaceId([3, 3, 4, 5, 6, 7, 8]), RecoveryFixture.Bitmap(44));
        }
        File.WriteAllBytes(Path.Combine(database, "version"), [(byte)markedVersion, 0, 0, 0]);

        if (!contentsMatch)
        {
            Assert.Throws<InvalidDataException>(() => session.ReadPreviewBytes(item));
            Assert.Empty(session.Export([item], fixture.Output).Report.Items);
            return;
        }

        Assert.Equal(original, session.ReadPreviewBytes(item));
        using var preview = session.CreatePreview(item);
        Assert.Equal(original, File.ReadAllBytes(preview.Path));
        var exported = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(relocatedVersion, exported.Version);
        Assert.Equal(place.ToRelativePath(), exported.Place);
        Assert.Equal(original, File.ReadAllBytes(exported.OutputPath!));

        void WriteGeneration(int version, PlaceId location, byte[] value)
        {
            var stored = fixture.WritePlace("cache", location, value);
            fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(false),
                .. BinlogBuilder.CompactStore(key, value.Length, XxHash32.Compute(value), location, withTime: false)]);
            if (version == 0) { return; }
            var generation = Path.Combine(database, version.ToString());
            var target = Path.Combine(generation, location.ToRelativePath());
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(stored, target);
            File.Move(Path.Combine(oldGeneration, "binlog"), Path.Combine(generation, "binlog"));
        }
    }

    [Fact]
    public void StandardLayoutIsDetectedAndAllRecordsAreFramed()
    {
        var first = BinlogBuilder.CompactStore(new CacheKey(10, 1), 1234, 22, new PlaceId([1, 2, 3, 4, 5, 6, 7]));
        var second = BinlogBuilder.CompactStore(new CacheKey(20, 1), 2345, 33, new PlaceId([8, 7, 6, 5, 4, 3, 2]));
        var parsed = CacheBinlogReader.Parse([.. BinlogBuilder.Header(true), .. first, .. second], 0);
        Assert.Equal(CacheRecordFormat.TelegramDesktop, parsed.RecordFormat);
        Assert.Equal(2, parsed.Entries.Count);
        Assert.False(parsed.Truncated);
        Assert.Equal(1234, parsed.Entries[new CacheKey(10, 1)].Size);
    }

    [Fact]
    public void ScanFindsMediaWithoutWritingOrChangingSourceFiles()
    {
        using var fixture = Images();
        var before = fixture.SourceHashes();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        Assert.Equal(2, catalog.Items.Count);
        Assert.False(Directory.Exists(fixture.Output));
        Assert.Equal(before.OrderBy(p => p.Key), fixture.SourceHashes().OrderBy(p => p.Key));
        Assert.All(catalog.Items, item => Assert.False(item.IsStream));
    }

    [Theory]
    [InlineData("key_data", false)]
    [InlineData("key_custom", true)]
    public void AnExplicitDataDirectoryWinsOverItsTdataChild(string keyName, bool nestedBackup)
    {
        using var fixture = Images();
        File.Move(Path.Combine(fixture.Source, "key_datas"), Path.Combine(fixture.Source, keyName));
        var nested = Path.Combine(fixture.Source, "tdata");
        if (nestedBackup)
        {
            using var backup = new RecoveryFixture();
            backup.Add("cache", new CacheKey(55, 1), RecoveryFixture.Bitmap(55));
            backup.Commit();
            Directory.Move(backup.Source, nested);
        }
        else { Directory.CreateDirectory(nested); }

        Assert.Equal(fixture.Source, LocalKeyLoader.FindDataDirectory(fixture.Root));
        using var session = new RecoverySession(fixture.Source);
        Assert.Equal(fixture.Source, session.SourcePath);
        Assert.Equal(new ulong[] { 10, 20 }, session.Scan().Items.Select(item => item.Key.High));
    }

    [Theory]
    [InlineData("key_notes.txt", false)]
    [InlineData("key_data", true)]
    public void OnlyAKeyContainerCanTakePrecedenceOverTheTdataChild(string name, bool tdf)
    {
        using var fixture = Images();
        var path = Path.Combine(fixture.Root, name);
        File.WriteAllBytes(path, tdf ? TdfContainer.Write(1_002_000, "Archive metadata"u8) : "Archive notes"u8.ToArray());

        Assert.False(LocalKeyLoader.HasKeyFile(fixture.Root));
        Assert.Equal(fixture.Source, LocalKeyLoader.FindDataDirectory(fixture.Root));
        using var session = new RecoverySession(fixture.Root);
        Assert.Equal(fixture.Source, session.SourcePath);
        Assert.Equal(new ulong[] { 10, 20 }, session.Scan().Items.Select(item => item.Key.High));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyAChecksumVerifiedParentKeyCanTakePrecedenceOverItsTdataChild(bool valid)
    {
        using var fixture = Images();
        using var parent = new RecoveryFixture("parent-only");
        var bytes = File.ReadAllBytes(Path.Combine(parent.Source, "key_datas"));
        if (!valid) { bytes[^1] ^= 1; }
        File.WriteAllBytes(Path.Combine(fixture.Root, "key_custom"), bytes);

        Assert.Equal(valid ? fixture.Root : fixture.Source, LocalKeyLoader.FindDataDirectory(fixture.Root));
        if (valid)
        {
            Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => new RecoverySession(fixture.Root));
        }
        else
        {
            using var session = new RecoverySession(fixture.Root);
            Assert.Equal(fixture.Source, session.SourcePath);
            Assert.Equal(2, session.Scan().Items.Count);
        }
    }

    [Fact]
    public void AnUnlistableParentCanStillOpenItsReadableTdataChild()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = Images();
        var parent = new DirectoryInfo(fixture.Root);
        var security = parent.GetAccessControl();
        var denyListing = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.ListDirectory, AccessControlType.Deny);
        security.AddAccessRule(denyListing);
        parent.SetAccessControl(security);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(fixture.Root));
            Assert.Equal(fixture.Source, LocalKeyLoader.FindDataDirectory(fixture.Root));
            using var recovery = new RecoverySession(fixture.Root);
            Assert.Equal(fixture.Source, recovery.SourcePath);
            Assert.Equal(2, recovery.Scan().Items.Count);
        }
        finally
        {
            security.RemoveAccessRuleSpecific(denyListing);
            parent.SetAccessControl(security);
        }
    }

    [Fact]
    public void AContainerWithoutAWrappedLocalKeyDoesNotBlockTheNextKeyFile()
    {
        using var fixture = Images();
        var preferred = Path.Combine(fixture.Source, "key_datas");
        File.Move(preferred, Path.Combine(fixture.Source, "key_custom"));
        var salt = SHA256.HashData("settings fixture"u8);
        var settings = LocalBlobCipher.Encrypt("settings"u8, PasscodeKeyDerivation.DeriveModern("settings-only", salt));
        File.WriteAllBytes(preferred, TdfContainer.Write(1_002_000,
            [.. RecoveryFixture.QtArray(salt), .. RecoveryFixture.QtArray(settings), .. RecoveryFixture.QtArray([])]));

        using var session = new RecoverySession(fixture.Source);
        Assert.Equal(2, session.Scan().Items.Count);
    }

    [Fact]
    public void PreviewReadsOnlyTheRequestedIdentityAndDoesNotExportIt()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        File.Delete(fixture.Place(new CacheKey(20, 1)));
        Assert.Equal(RecoveryFixture.Bitmap(11), session.ReadPreviewBytes(catalog.Items.Single(i => i.Entries[0].Key.High == 10)));
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Fact]
    public void StreamPreviewsMatchTheVerifiedBytesAndExportStillHashesTheFile()
    {
        using var fixture = new RecoveryFixture();
        var bitmap = RecoveryFixture.Bitmap(11);
        var baseKey = new CacheKey(0x10000, 0x10000);
        var bodyKey = new CacheKey(0x10000, 0x10001);
        fixture.Add("media_cache", baseKey, bitmap[..54]);
        fixture.Add("media_cache", bodyKey, bitmap);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var image = Assert.Single(session.Scan().Items);

        Assert.Equal(bitmap, session.ReadPreviewBytes(image));
        using var preview = session.CreatePreview(image);
        Assert.Equal(bitmap, File.ReadAllBytes(preview.Path));

        var export = session.Export([image], fixture.Output);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bitmap)), Assert.Single(export.Report.Items).Sha256);

        File.Delete(fixture.Place(bodyKey));
        Assert.Equal(bitmap[..54], session.ReadPreviewBytes(image));
    }

    [Fact]
    public void ExportWritesOnlySelectedFilesAndCsvColumnsMatch()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        var result = session.Export([catalog.Items[0]], fixture.Output);
        Assert.Single(result.Report.Items);
        Assert.Empty(result.Failures);
        Assert.Equal(RecoveryFixture.Bitmap(11), File.ReadAllBytes(result.Report.Items[0].OutputPath!));
        var csv = File.ReadAllLines(Path.Combine(result.Report.OutputDirectory, "manifest.csv"));
        Assert.Equal(csv[0].Split(',').Length, csv[1].Split(',').Length);
    }

    [Fact]
    public void DistinctStreamsWithIdenticalLayoutsAreBothExported()
    {
        using var fixture = new RecoveryFixture();
        var first = RecoveryFixture.Wave(11);
        var second = RecoveryFixture.Wave(22);
        fixture.Add("media_cache", new CacheKey(10, 0x10000), first);
        fixture.Add("media_cache", new CacheKey(10, 0x20000), second);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        var result = session.Export(catalog.Items, fixture.Output);
        Assert.Equal(2, result.Report.Items.Count);
        Assert.Equal(2, result.Report.Items.Select(i => i.Sha256).Distinct().Count());
        Assert.Contains(result.Report.Items, i => File.ReadAllBytes(i.OutputPath!).SequenceEqual(first));
        Assert.Contains(result.Report.Items, i => File.ReadAllBytes(i.OutputPath!).SequenceEqual(second));
    }

    [Fact]
    public void StreamIdentitySurvivesRemovalOfARedundantIndexRecord()
    {
        using var fixture = new RecoveryFixture();
        var wave = RecoveryFixture.Wave(11);
        var bodyKey = new CacheKey(0x10000, 0x10001);
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), wave[..128]);
        fixture.Add("media_cache", bodyKey, wave);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var before = Assert.Single(session.Scan().Items);

        var bodyRecord = BinlogBuilder.CompactStore(bodyKey, wave.Length, XxHash32.Compute(wave), new PlaceId([2, 2, 3, 4, 5, 6, 7]));
        fixture.WriteBinlog("media_cache", [.. BinlogBuilder.Header(trackEstimatedTime: true), .. bodyRecord]);
        var after = Assert.Single(session.Scan().Items);

        Assert.Equal(2, before.Fragments);
        Assert.Equal(1, after.Fragments);
        Assert.Equal(before.Size, after.Size);
        Assert.Equal(before.Id, after.Id);
    }

    [Fact]
    public void RepeatedExportsUseSeparateFoldersAndPreserveEarlierBytes()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var items = session.Scan().Items;
        var first = session.Export([items[0]], fixture.Output);
        var second = session.Export([items[1]], fixture.Output);
        Assert.NotEqual(first.Report.OutputDirectory, second.Report.OutputDirectory);
        Assert.Equal(RecoveryFixture.Bitmap(11), File.ReadAllBytes(first.Report.Items[0].OutputPath!));
        Assert.Equal(RecoveryFixture.Bitmap(22, 86), File.ReadAllBytes(second.Report.Items[0].OutputPath!));
    }

    [Fact]
    public void ExportInsideTheSourceIsRejectedBeforeAnyFileIsWritten()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        var forbidden = Path.Combine(fixture.Source, "export");
        Assert.Throws<ArgumentException>(() => session.Export(catalog.Items, forbidden));
        Assert.False(Directory.Exists(forbidden));
        Assert.Throws<ArgumentException>(() => session.Export(catalog.Items, fixture.Source));
    }

    [Fact]
    public void CancellationBeforeExportCreatesNoOutput()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => session.Export(catalog.Items, fixture.Output, cancellationToken: cancellation.Token));
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public void CancellationDuringExportKeepsAReportForCompletedFiles(bool throwInProgress, int count)
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        using var cancellation = new CancellationTokenSource();
        var progress = new ImmediateProgress(_ =>
        {
            cancellation.Cancel();
            if (throwInProgress) { cancellation.Token.ThrowIfCancellationRequested(); }
        });
        var result = session.Export(catalog.Items.Take(count), fixture.Output, progress, cancellation.Token);
        Assert.Equal(count > 1, result.Cancelled);
        var exported = Assert.Single(result.Report.Items);
        Assert.Equal(RecoveryFixture.Bitmap(11), File.ReadAllBytes(exported.OutputPath!));
        foreach (var report in new[] { "manifest.csv", "manifest.json", "index.html" })
        {
            Assert.True(File.Exists(Path.Combine(result.Report.OutputDirectory, report)));
        }
        Assert.Empty(Directory.GetFiles(result.Report.OutputDirectory, "*.tmp-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void FinalExportProgressObservesThePublishedReports()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        using var cancellation = new CancellationTokenSource();
        var item = session.Scan().Items[0];
        var completed = false;
        var progress = new ImmediateProgress(update =>
        {
            Assert.Equal(update.Total, update.Completed);
            var run = Assert.Single(Directory.GetDirectories(fixture.Output));
            Assert.True(File.Exists(Path.Combine(run, "manifest.csv")));
            Assert.True(File.Exists(Path.Combine(run, "manifest.json")));
            Assert.True(File.Exists(Path.Combine(run, "index.html")));
            completed = true;
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        });

        var result = session.Export([item], fixture.Output, progress, cancellation.Token);
        Assert.True(completed);
        Assert.False(result.Cancelled);
    }

    [Theory]
    [InlineData("manifest.csv")]
    [InlineData("manifest.json")]
    [InlineData("index.html")]
    public void AnUnavailableReportKeepsTheExportResultAndOtherReports(string blockedReport)
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        var result = session.Export(catalog.Items, fixture.Output, new ImmediateProgress(_ =>
        {
            var run = Directory.GetDirectories(fixture.Output).Single();
            Directory.CreateDirectory(Path.Combine(run, blockedReport));
        }));

        Assert.Equal(catalog.Items.Count, result.Report.Items.Count);
        Assert.All(result.Report.Items, item => Assert.True(File.Exists(item.OutputPath)));
        Assert.Equal(blockedReport, Assert.Single(result.Report.ReportFailures).FileName);
        foreach (var report in new[] { "manifest.csv", "skipped.csv", "manifest.json", "index.html" }.Where(name => name != blockedReport))
        {
            Assert.True(File.Exists(Path.Combine(result.Report.OutputDirectory, report)));
        }
        Assert.Empty(Directory.GetFiles(result.Report.OutputDirectory, "*.tmp-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ChangedCacheEntriesAreReportedInsteadOfExportingWrongBytes()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        File.Delete(fixture.Place(new CacheKey(10, 1)));
        var result = session.Export([catalog.Items[0]], fixture.Output);
        Assert.Empty(result.Report.Items);
        Assert.Single(result.Failures);
        Assert.Empty(Directory.GetFiles(result.Report.OutputDirectory, "*.tmp-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ANewScanInvalidatesOldSelections()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var old = session.Scan().Items;
        session.Scan();
        Assert.Throws<ArgumentException>(() => session.Export(old, fixture.Output));
    }

    [Fact]
    public void OlderScanCannotReplaceAnAlreadyPublishedNewerCatalog()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        RecoveryCatalog? latest = null;
        var progress = new ImmediateProgress(_ => latest = session.Scan());

        Assert.Throws<InvalidOperationException>(() => session.Scan(progress));
        Assert.NotNull(latest);
        Assert.Equal(RecoveryFixture.Bitmap(11), session.ReadPreviewBytes(latest.Items[0]));
    }

    [Fact]
    public void DisposingDuringScanPreventsCatalogPublication()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var progress = new ImmediateProgress(_ => session.Dispose());
        Assert.Throws<ObjectDisposedException>(() => session.Scan(progress));
    }

    [Fact]
    public void RescanDuringSelectionEnumerationIsRejectedBeforeOpeningOutput()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var initial = session.Scan();
        Assert.Throws<ArgumentException>(() => session.Export(Selection(), fixture.Output));
        Assert.False(Directory.Exists(fixture.Output));

        IEnumerable<RecoveryItem> Selection()
        {
            yield return initial.Items[0];
            yield return session.Scan().Items[1];
        }
    }

    [Fact]
    public void CancelledScanDoesNotExpireTheCurrentCatalog()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var initial = session.Scan();
        using var cancellation = new CancellationTokenSource();
        var progress = new ImmediateProgress(_ => cancellation.Cancel());
        Assert.ThrowsAny<OperationCanceledException>(() => session.Scan(progress, cancellation.Token));
        Assert.Equal(RecoveryFixture.Bitmap(11), session.ReadPreviewBytes(initial.Items[0]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExportValidatesEverySelectedItemBeforeCoalescingDuplicates(bool currentFirst)
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var previous = session.Scan().Items[0];
        var current = session.Scan().Items[0];

        Assert.Throws<ArgumentException>(() => session.Export(currentFirst ? [current, previous] : [previous, current], fixture.Output));
        Assert.False(Directory.Exists(fixture.Output));
        Assert.Single(session.Export([current, current], fixture.Output).Report.Items);
    }

    [Fact]
    public void ReadingAReturningSliceUpdatesTheKnownExtentForSubsequentExports()
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Bitmap(3, StreamingLayout.MaxOnlyInHeader + 2);
        var first = new CacheKey(0x10000, 0x10001);
        var body = new CacheKey(0x10000, 0x10002);
        fixture.Add("media_cache", first, bytes[..StreamingLayout.InSlice]);
        fixture.Add("media_cache", body, bytes[StreamingLayout.InSlice..]);
        fixture.Commit();
        var held = Path.Combine(fixture.Root, "held");
        File.Move(fixture.Place(body), held);
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        var changes = new List<RecoveryObservation>();
        session.Observed += changes.Add;
        File.Move(held, fixture.Place(body));

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var preview = session.ReadPreviewBytes(item);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(bytes, preview);
        Assert.True(allocated < 8L * bytes.Length, $"Allocated {allocated:N0} bytes for an {bytes.Length:N0}-byte preview.");
        File.Move(fixture.Place(body), held);
        var skipped = session.Export([item], fixture.Output, null, default, UiLanguage.English, skipPartialFiles: true);
        Assert.Equal(SkipReason.MissingFragments, Assert.Single(skipped.Report.Skipped).Reason);
        File.Move(held, fixture.Place(body));
        var recovered = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.False(recovered.IsPartial);
        Assert.Equal(bytes.Length, recovered.Size);
        Assert.Equal(new long[] { bytes.Length, StreamingLayout.InSlice, bytes.Length }, changes.Select(c => c.CachedBytes));
        Assert.All(changes, c => Assert.Equal(bytes.Length, c.Size));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(7, false)]
    [InlineData(9, true)]
    public void StreamDetectionUsesAdjacentVerifiedPartsOfTheHeader(int split, bool tailFirst)
    {
        using var fixture = new RecoveryFixture();
        var image = RecoveryFixture.Bitmap(23);
        var file = new CacheKey(0x10000, 0x10000);
        var head = HeaderPart(0, image[..split]);
        var tail = HeaderPart(split, image[split..]);
        fixture.Add("media_cache", file, tailFirst ? tail : head);
        fixture.Add("media_cache", new CacheKey(file.High, file.Low + 1), tailFirst ? head : tail);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var result = Assert.Single(session.Scan().Items);
        Assert.Equal("bmp", result.Format.Extension);
        Assert.Equal(image, session.ReadPreviewBytes(result));
        // The two values intentionally cover only a tiny prefix of a body-indexed stream.
        Assert.True(result.HasGaps);
        var cli = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = false, MinimumCoverage = 0 });
        Assert.Equal(image, File.ReadAllBytes(Assert.Single(cli.Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, "")).Items).OutputPath!));
    }

    [Fact]
    public void StreamDetectionStopsAtTheFirstMissingHeaderByte()
    {
        using var fixture = new RecoveryFixture();
        var image = RecoveryFixture.Bitmap(24);
        var file = new CacheKey(0x10000, 0x10000);
        fixture.Add("media_cache", file, HeaderPart(0, image[..2]));
        fixture.Add("media_cache", new CacheKey(file.High, file.Low + 1), HeaderPart(6, image[6..]));
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        Assert.Empty(catalog.Items);
        Assert.Equal(1, catalog.UnknownValues);
    }

    private static byte[] HeaderPart(int offset, byte[] bytes)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(1);
        writer.Write(offset);
        writer.Write(bytes.Length);
        writer.Write(bytes);
        return data.ToArray();
    }

    [Fact]
    public void ASlowerReadCanExtendTheKnownSpanWithoutRestoringEvictedBytes()
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), RecoveryFixture.Wave(1));
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        // A newer request saw the short file. An earlier request finishes with proof of a longer extent.
        Assert.Null(item.RecordRead(2, item.Size, item.CachedBytes).Observation);
        var (observation, contentRevision) = item.RecordRead(1, 2 * item.Size, 2 * item.CachedBytes);
        var late = Assert.IsType<RecoveryObservation>(observation);
        Assert.Equal(-1, contentRevision);
        Assert.Equal(2 * item.Size, late.Size);
        Assert.Equal(item.CachedBytes, late.CachedBytes);
        var restored = Assert.IsType<RecoveryObservation>(item.RecordRead(3, late.Size, late.Size).Observation);
        Assert.True(restored.Revision > late.Revision);
        Assert.Equal(restored.Size, restored.CachedBytes);
    }

    [Fact]
    public void DestinationFailureDoesNotInvalidateAReadableItem()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var item = session.Scan().Items[0];
        var changes = new List<RecoveryObservation>();
        session.Observed += changes.Add;
        File.WriteAllText(fixture.Output, "occupied");
        Assert.ThrowsAny<IOException>(() => session.Export([item], fixture.Output));
        Assert.Empty(changes);
        Assert.NotEmpty(session.ReadPreviewBytes(item));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARemovedOrTruncatedPreviewCannotBeReusedOrHandedOff(bool truncate)
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var item = session.Scan().Items[0];
        using var preview = session.CreatePreview(item);
        Assert.True(preview.IsCurrent);
        if (truncate) { File.WriteAllBytes(preview.Path, [1]); }
        else { File.Delete(preview.Path); }

        Assert.False(preview.IsCurrent);
        Assert.False(preview.TryRetainForExternalOpen());
        using var replacement = session.CreatePreview(item);
        Assert.True(replacement.IsCurrent);
        Assert.Equal(RecoveryFixture.Bitmap(11), File.ReadAllBytes(replacement.Path));
    }

    [Fact]
    public void APreviewLeaseDeletesItsTemporaryFile()
    {
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        var item = session.Scan().Items[0];
        var preview = session.CreatePreview(item);
        Assert.True(File.Exists(preview.Path));
        Assert.Equal(RecoveryFixture.Bitmap(11), File.ReadAllBytes(preview.Path));
        preview.Dispose();
        Assert.False(File.Exists(preview.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleasedPreviewIsDeletedWhenThePlayerUnlocksIt(bool closeSessionWhileLocked)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = Images();
        using var session = new RecoverySession(fixture.Source);
        using var preview = session.CreatePreview(session.Scan().Items[0]);
        var directory = Path.GetDirectoryName(preview.Path)!;
        try
        {
            using (File.Open(preview.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                preview.Dispose();
                if (closeSessionWhileLocked) { session.Dispose(); }
                Assert.True(File.Exists(preview.Path));
            }

            if (closeSessionWhileLocked)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                while (Directory.Exists(directory))
                {
                    await Task.Delay(50, timeout.Token);
                }
            }
            else
            {
                session.Dispose();
            }

            Assert.False(File.Exists(preview.Path));
            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            try { File.Delete(preview.Path); }
            catch (DirectoryNotFoundException) { }
            try { Directory.Delete(directory); }
            catch (DirectoryNotFoundException) { }
        }
    }

    [Fact]
    public void TheLocalPasscodeIsRequiredWhenTheSourceUsesOne()
    {
        using var fixture = new RecoveryFixture("test-passcode");
        fixture.Add("cache", new CacheKey(10, 1), RecoveryFixture.Bitmap(11));
        fixture.Commit();
        using var backup = Images();
        Directory.Move(backup.Source, Path.Combine(fixture.Source, "tdata"));
        Assert.Equal(fixture.Source, LocalKeyLoader.FindDataDirectory(fixture.Source));
        Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => new RecoverySession(fixture.Source));
        using var session = new RecoverySession(fixture.Source, "test-passcode");
        Assert.Single(session.Scan().Items);
    }

    private static RecoveryFixture Images()
    {
        var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(10, 1), RecoveryFixture.Bitmap(11));
        fixture.Add("cache", new CacheKey(20, 1), RecoveryFixture.Bitmap(22, 86));
        fixture.Commit();
        return fixture;
    }

    [Fact]
    public void MissingMetadataHeaderDoesNotShiftOrDiscardSurvivingBodySlices()
    {
        var first = new byte[StreamingLayout.InSlice];
        var second = new byte[StreamingLayout.InSlice];
        RecoveryFixture.Wave(11).CopyTo(first, 0);
        second.AsSpan().Fill(22);
        var entries = new[]
        {
            new CacheEntry(new CacheKey(10, 0x10001), PlaceId.Empty, first.Length, XxHash32.Compute(first), 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0),
            new CacheEntry(new CacheKey(10, 0x10002), PlaceId.Empty, second.Length, XxHash32.Compute(second), 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0),
        };
        var plan = StreamedFilePlanner.BuildPlan(entries, e => e.Key.Low == 0x10001 ? first : second);
        Assert.False(plan.HasHeader);
        Assert.Equal(2L * StreamingLayout.InSlice, plan.FileSize);
        Assert.Equal(plan.FileSize, plan.CachedBytes);
        Assert.False(plan.HasGaps);
        Assert.Equal(2L * StreamingLayout.InSlice, plan.AllParts().Max(p => p.Offset + p.Length));
    }
    private sealed class ImmediateProgress(Action<RecoveryProgress> report) : IProgress<RecoveryProgress>
    {
        public void Report(RecoveryProgress value) => report(value);
    }

    [Fact]
    public void ScanProgressCountsOnlyCompletedCandidatesInSourceOrder()
    {
        using var fixture = new RecoveryFixture();
        for (ulong index = 1; index <= 67; index++)
        {
            fixture.Add("cache", new CacheKey(index, 1), RecoveryFixture.Bitmap((byte)index));
        }
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var updates = new List<RecoveryProgress>();
        var catalog = session.Scan(new ImmediateProgress(updates.Add));

        Assert.Equal(67, catalog.Items.Count);
        Assert.Equal([32, 64, 67], updates.Select(update => update.Completed));
        Assert.All(updates, update => Assert.Equal(update.Completed, update.Files));
    }

    [Fact]
    public void ScanProgressReachesCompletionOnlyAfterAllDatabases()
    {
        using var fixture = Images();
        fixture.Add("media_cache", new CacheKey(0x10000, 0x10000), RecoveryFixture.Wave(11));
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var updates = new List<RecoveryProgress>();
        session.Scan(new ImmediateProgress(update => { lock (updates) { updates.Add(update); } }));
        Assert.True(updates.Count >= 2);
        Assert.All(updates.SkipLast(1), update => Assert.True(update.Completed < update.Total));
        Assert.Equal(updates[^1].Total, updates[^1].Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ContiguousStreamExportReportsThatTheOriginalLengthIsUnknown(bool useExtractionEngine)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(20, 1), RecoveryFixture.Bitmap(11));
        fixture.Add("media_cache", new CacheKey(10, 0x10000), RecoveryFixture.Wave(22));
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var report = useExtractionEngine
            ? new ExtractionEngine(new ExtractionOptions
            {
                OutputDirectory = fixture.Output,
                ScanOrphans = false,
                WriteHtmlReport = true,
                WriteJsonManifest = true,
            }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, string.Empty))
            : session.Export(session.Scan().Items, fixture.Output).Report;

        var image = Assert.Single(report.Items, item => item.Database == "cache");
        var stream = Assert.Single(report.Items, item => item.Database == "media_cache");
        Assert.False(image.OriginalLengthUnknown);
        Assert.True(stream.OriginalLengthUnknown);
        Assert.False(stream.IsPartial);
        Assert.Equal(1, stream.Coverage);

        var csv = File.ReadAllLines(Path.Combine(report.OutputDirectory, "manifest.csv"));
        var lengthColumn = Array.IndexOf(csv[0].Split(','), "original_length_unknown");
        Assert.Equal("1", Assert.Single(csv.Skip(1), row => row.StartsWith("user_data,media_cache,")).Split(',')[lengthColumn]);
        Assert.Equal("0", Assert.Single(csv.Skip(1), row => row.StartsWith("user_data,cache,")).Split(',')[lengthColumn]);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
        foreach (var file in json.RootElement.GetProperty("Files").EnumerateArray())
        {
            Assert.Equal(file.GetProperty("Database").GetString() == "media_cache", file.GetProperty("OriginalLengthUnknown").GetBoolean());
            Assert.False(file.GetProperty("Partial").GetBoolean());
            var cached = Assert.Single(file.GetProperty("CachedRanges").EnumerateArray());
            Assert.Equal(0, cached.GetProperty("Offset").GetInt64());
            Assert.Equal(file.GetProperty("Size").GetInt64(), cached.GetProperty("Length").GetInt64());
            Assert.Empty(file.GetProperty("MissingRanges").EnumerateArray());
            Assert.Empty(file.GetProperty("UnverifiedRanges").EnumerateArray());
        }

        var html = File.ReadAllText(Path.Combine(report.OutputDirectory, "index.html"));
        const string coverageNote = "The end of the original file is unconfirmed.";
        Assert.Equal(2, html.Split(coverageNote, StringSplitOptions.None).Length);
        Assert.DoesNotContain("Gaps detected", html);
    }

    [Fact]
    public void ExportGalleryNamesFilesAndReportsSkippedFilesAndNearlyFullCoverage()
    {
        using var fixture = new RecoveryFixture();
        var missing = new CacheKey(20, 2);
        fixture.Add("cache", new CacheKey(20, 1), RecoveryFixture.Bitmap(11));
        fixture.Add("cache", missing, RecoveryFixture.Bitmap(22));
        fixture.Add("media_cache", new CacheKey(10, 0x10000), RecoveryFixture.WaveWithGap(33, 1));
        fixture.Add("media_cache", new CacheKey(10, 0x20000), RecoveryFixture.Wave(44));
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan();
        File.Delete(fixture.Place(missing));
        var report = session.Export(catalog.Items, fixture.Output).Report;

        Assert.Equal(3, report.Items.Count);
        Assert.Single(report.Skipped);
        var partial = Assert.Single(report.Items, item => item.IsPartial);
        Assert.Equal(16383d / 16384, partial.Coverage);
        var html = File.ReadAllText(Path.Combine(report.OutputDirectory, "index.html"));
        Assert.Contains("<dt>Files saved</dt><dd>3</dd>", html);
        Assert.Contains("<dt>Skipped</dt><dd>1</dd>", html);
        Assert.Contains("<dt>Files with gaps</dt><dd>1</dd>", html);
        Assert.Contains("href=\"skipped.csv\"", html);
        Assert.Contains("href=\"manifest.csv\"", html);
        Assert.DoesNotContain("<table>", html);
        Assert.Contains("&lt;100% of the known span cached. Original length unknown.", html);
        Assert.Contains("<span class=\"gap\">Gaps detected</span>", html);
        Assert.Contains("<span class=\"filename\">000001.bmp</span>", html);
        Assert.Contains($"aria-label=\"{Path.GetFileName(partial.OutputPath)}\"", html);

        var csv = File.ReadAllLines(Path.Combine(report.OutputDirectory, "manifest.csv"));
        var coverageColumn = Array.IndexOf(csv[0].Split(','), "coverage");
        var row = Assert.Single(csv.Skip(1), line => line.Contains(partial.RelativePath, StringComparison.Ordinal));
        Assert.Equal(partial.Coverage, double.Parse(row.Split(',')[coverageColumn], System.Globalization.CultureInfo.InvariantCulture));
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
        var partialRow = Assert.Single(json.RootElement.GetProperty("Files").EnumerateArray(), file => file.GetProperty("Partial").GetBoolean());
        Assert.Equal(partial.Coverage, partialRow.GetProperty("Coverage").GetDouble());
        var skipped = Assert.Single(json.RootElement.GetProperty("Skipped").EnumerateArray());
        Assert.Equal(missing.ToString(), skipped.GetProperty("Key").GetString());
        Assert.Equal("PlaceFileMissing", skipped.GetProperty("Reason").GetString());
        Assert.False(skipped.TryGetProperty("CachedRanges", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExportReportsKeepDatesUnknownWhenTheCacheDoesNotTrackTime(bool useExtractionEngine)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(20, 1), RecoveryFixture.Bitmap(11));
        fixture.Commit(trackEstimatedTime: false);
        using var session = new RecoverySession(fixture.Source);
        var report = useExtractionEngine
            ? new ExtractionEngine(new ExtractionOptions
            {
                OutputDirectory = fixture.Output,
                ScanOrphans = false,
                WriteHtmlReport = true,
                WriteJsonManifest = true,
                DatedFileNames = true,
                ReportLanguage = UiLanguage.SimplifiedChinese,
            }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, string.Empty))
            : session.Export(session.Scan().Items, fixture.Output, reportLanguage: UiLanguage.SimplifiedChinese).Report;

        var csv = File.ReadAllLines(Path.Combine(report.OutputDirectory, "manifest.csv"));
        var dateColumn = Array.IndexOf(csv[0].Split(','), "date");
        Assert.Equal(string.Empty, csv[1].Split(',')[dateColumn]);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
        var file = Assert.Single(json.RootElement.GetProperty("Files").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, file.GetProperty("Date").ValueKind);
        var html = System.Net.WebUtility.HtmlDecode(File.ReadAllText(Path.Combine(report.OutputDirectory, "index.html")));
        Assert.Contains("日期未知", html);
        var written = Assert.Single(report.Items);
        Assert.Equal("000001.bmp", Path.GetFileName(written.OutputPath));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void ExportUsesCurrentStreamGapsWhenASliceWasEvictedAfterScanning(int lostSlice)
    {
        using var fixture = new RecoveryFixture();
        for (var n = 1; n <= 3; n++)
        {
            var slice = new byte[StreamingLayout.InSlice];
            slice.AsSpan().Fill((byte)n);
            if (n == 1) { RecoveryFixture.Wave(11).CopyTo(slice, 0); }
            fixture.Add("media_cache", new CacheKey(0x10000, 0x10000UL + (ulong)n), slice);
        }
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var scanned = Assert.Single(session.Scan().Items);
        Assert.False(scanned.HasGaps);
        File.Delete(fixture.Place(new CacheKey(0x10000, 0x10000UL + (ulong)lostSlice)));
        var export = session.Export([scanned], fixture.Output);
        var written = Assert.Single(export.Report.Items);
        Assert.Empty(export.Failures);
        Assert.True(written.IsPartial);
        Assert.True(written.OriginalLengthUnknown);
        Assert.Equal(2d / 3d, written.Coverage, 5);
        var gap = Assert.Single(Assert.IsType<RecoveryCoverage>(written.CoverageEvidence).MissingRanges);
        Assert.Equal(new RecoveryByteRange((lostSlice - 1L) * StreamingLayout.InSlice, StreamingLayout.InSlice), gap);
        var html = File.ReadAllText(Path.Combine(export.Report.OutputDirectory, "index.html"));
        Assert.Contains("of the known span cached. Original length unknown.", html);
        Assert.Contains("Gaps detected", html);
        Assert.Contains(".partial.", written.OutputPath!);
        Assert.Equal(2, written.FragmentCount);
    }
}
