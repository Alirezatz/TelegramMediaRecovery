using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class LiveExtractionTests
{
    [Fact]
    public void OrphanScanExcludesASupersededIndexedPlaceAndRecoversAGenuinelyUnindexedPlace()
    {
        using var cache = new RecoveryFixture();
        var key = new CacheKey(1, 8);
        var live = PlaceId.FromHex("01020304050607");
        var retired = PlaceId.FromHex("02020304050607");
        var orphan = PlaceId.FromHex("03020304050607");
        var current = RecoveryFixture.Bitmap(22);
        var expectedOld = RecoveryFixture.Bitmap(33);
        var independent = RecoveryFixture.Bitmap(55, 80);
        byte[] Index(PlaceId place, byte[] data) => [.. BinlogBuilder.Header(false),
            .. BinlogBuilder.CompactStore(key, data.Length, XxHash32.Compute(data), place, withTime: false)];

        var db = Path.Combine(cache.Source, "user_data", "cache");
        cache.WriteBinlog("cache", Index(live, current));
        cache.WritePlace("cache", live, current);
        Directory.Move(Path.Combine(db, "0"), Path.Combine(db, "1"));
        File.WriteAllBytes(Path.Combine(db, "version"), [1, 0, 0, 0]);
        cache.WriteBinlog("cache", Index(retired, expectedOld));
        cache.WritePlace("cache", retired, RecoveryFixture.Bitmap(44));
        cache.WritePlace("cache", orphan, independent);
        var before = cache.SourceHashes();

        var report = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output });

        Assert.Equal(2, report.Items.Count);
        Assert.Equal(1, report.Counters.OrphanCandidates);
        Assert.Equal(current, File.ReadAllBytes(Assert.Single(report.Items, item => item.Source == "binlog").OutputPath!));
        Assert.Equal(independent, File.ReadAllBytes(Assert.Single(report.Items, item => item.Source == "orphan").OutputPath!));
        Assert.Equal(before.OrderBy(p => p.Key), cache.SourceHashes().OrderBy(p => p.Key));

        // When the older generation is actually selected, its own logical length and checksum are binding.
        File.WriteAllBytes(Path.Combine(db, "version"), [0, 0, 0, 0]);
        foreach (var scanOrphans in new[] { false, true })
        {
            var older = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, IncludeOldVersions = false, ScanOrphans = scanOrphans });
            var rejected = Assert.Single(older.Skipped, skip => skip.Place == retired.ToRelativePath());
            Assert.Equal(SkipReason.ChecksumMismatch, rejected.Reason);
            Assert.DoesNotContain(older.Items, item => item.Place == retired.ToRelativePath());
        }
    }

    [Theory]
    [InlineData(12288, 1.0, SkipReason.MostlyMissing)]
    [InlineData(12288, 0.75, SkipReason.InspectionIncomplete)]
    [InlineData(12288, 0.74, null)]
    [InlineData(16384, 1.0, SkipReason.InspectionIncomplete)]
    [InlineData(16384, 0.99, null)]
    public void UnindexedStreamsStillRespectDeclaredLengthsAndTheCoverageFilter(int length, double threshold, SkipReason? rejected)
    {
        using var cache = new RecoveryFixture();
        var value = RecoveryFixture.Wave(71)[..length];
        cache.WriteBinlog("media_cache", BinlogBuilder.Header(false));
        cache.WritePlace("media_cache", PlaceId.FromHex("02020304050607"), value);
        var report = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MinimumCoverage = threshold, WriteJsonManifest = true });
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
        var row = Assert.Single(manifest.RootElement.GetProperty(rejected.HasValue ? "Skipped" : "Files").EnumerateArray());
        var cached = Assert.Single(row.GetProperty("CachedRanges").EnumerateArray());
        Assert.Equal(0, cached.GetProperty("Offset").GetInt64());
        Assert.Equal(length - 15, cached.GetProperty("Length").GetInt64());
        var unverified = Assert.Single(row.GetProperty("UnverifiedRanges").EnumerateArray());
        Assert.Equal(length - 15, unverified.GetProperty("Offset").GetInt64());
        Assert.Equal(15, unverified.GetProperty("Length").GetInt64());
        var missing = row.GetProperty("MissingRanges").EnumerateArray();
        if (length < 16384)
        {
            var tail = Assert.Single(missing);
            Assert.Equal(length, tail.GetProperty("Offset").GetInt64());
            Assert.Equal(16384 - length, tail.GetProperty("Length").GetInt64());
        }
        else { Assert.Empty(missing); }
        if (rejected is { } reason)
        {
            Assert.Empty(report.Items);
            Assert.Equal(reason, Assert.Single(report.Skipped).Reason);
            Assert.Equal(reason.ToString(), row.GetProperty("Reason").GetString());
            return;
        }
        var item = Assert.Single(report.Items);
        Assert.Equal(16384, item.MinimumExpectedSize);
        Assert.Equal((length - 15d) / 16384, item.Coverage);
        Assert.Equal(length < 16384, item.IsPartial);
        Assert.True(item.OriginalLengthUnknown);
        Assert.Equal(item.IsPartial, item.OutputPath!.EndsWith(".partial", StringComparison.Ordinal));
        Assert.Equal(value, File.ReadAllBytes(item.OutputPath));
    }

    [Theory]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    public void OrphanPaddingCannotInvalidateARecognizedRiffLength(int retained)
    {
        using var cache = new RecoveryFixture();
        const int declared = 32044;
        var physical = Enumerable.Repeat((byte)0xa5, retained <= 16 ? 16 : 32).ToArray();
        RecoveryFixture.Wave(61, declared).AsSpan(0, retained).CopyTo(physical);
        cache.WriteBinlog("media_cache", BinlogBuilder.Header(false));
        cache.WritePlace("media_cache", PlaceId.FromHex("02020304050607"), physical);

        var strict = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MinimumCoverage = 1 });
        Assert.Empty(strict.Items);
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(strict.Skipped).Reason);
        var item = Assert.Single(Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MinimumCoverage = 0 }).Items);
        Assert.True(item.IsPartial);
        Assert.Equal(declared, item.MinimumExpectedSize);
        Assert.Equal((physical.Length - 15d) / declared, item.Coverage);
        Assert.Equal(physical, File.ReadAllBytes(item.OutputPath!));
    }

    [Fact]
    public void OpenEndedUnindexedMediaReportsUnknownLengthAndCannotProveAnIndexedHeaderSurvived()
    {
        using var cache = new RecoveryFixture();
        byte[] media = [0, 0, 0, 16, .. "ftypisom"u8, 0, 0, 0, 0, 0, 0, 0, 0, .. "mdat"u8, .. new byte[8]];
        cache.WriteBinlog("media_cache", BinlogBuilder.Header(false));
        cache.WritePlace("media_cache", PlaceId.FromHex("02020304050607"), media);
        var item = Assert.Single(Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MinimumCoverage = 1 }).Items);
        Assert.True(item.OriginalLengthUnknown);
        Assert.False(item.IsPartial);
        Assert.Equal(media, File.ReadAllBytes(item.OutputPath!));
        var strict = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, RequireStreamHeader = true });
        Assert.Empty(strict.Items);
        Assert.Equal(SkipReason.PlaceFileMissing, Assert.Single(strict.Skipped).Reason);
    }

    [Fact]
    public void AClassicQuickTimeMediaAtomAlsoProvesThatAnUnindexedTailIsMissing()
    {
        using var cache = new RecoveryFixture();
        byte[] media = [0, 0, 0, 8, .. "wide"u8, 0, 0, 0, 120, .. "mdat"u8, .. new byte[48]];
        cache.WriteBinlog("media_cache", BinlogBuilder.Header(false));
        cache.WritePlace("media_cache", PlaceId.FromHex("12020304050607"), media);
        var loose = Assert.Single(Run(cache, new ExtractionOptions { OutputDirectory = cache.Output }).Items);
        Assert.Equal("mov", loose.Format.Extension);
        Assert.Equal(128, loose.MinimumExpectedSize);
        Assert.Equal(49d / 128, loose.Coverage);
        Assert.Equal(media, File.ReadAllBytes(loose.OutputPath!));
        var strict = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MinimumCoverage = 1 });
        Assert.Empty(strict.Items);
        Assert.Equal(SkipReason.MostlyMissing, Assert.Single(strict.Skipped).Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOrphanPreservesItsFinalStorageBlockWithoutCountingPaddingAsProvenMedia(bool hasTrailingBytes)
    {
        using var cache = new RecoveryFixture();
        var media = RecoveryFixture.Wave(71)[..70];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(media.AsSpan(4), media.Length - 8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(media.AsSpan(40), media.Length - 44);
        byte[] value = hasTrailingBytes ? [.. media, .. "later data"u8] : media;
        cache.WriteBinlog("media_cache", BinlogBuilder.Header(false));
        cache.WritePlace("media_cache", PlaceId.FromHex("02020304050607"), value);
        var permissive = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MinimumCoverage = 0.9, WriteHtmlReport = true });
        var item = Assert.Single(permissive.Items);
        Assert.True(item.OriginalLengthUnknown);
        Assert.False(item.IsPartial);
        Assert.Equal(70, item.MinimumExpectedSize);
        Assert.Equal(80, item.Size);
        Assert.Equal(65d / 70, item.Coverage);
        var saved = File.ReadAllBytes(item.OutputPath!);
        Assert.Equal(value, saved[..value.Length]);
        Assert.Equal(item.Size, saved.LongLength);
        Assert.Contains("At least 92.8% of the known span cached.", File.ReadAllText(Path.Combine(permissive.OutputDirectory, "index.html")));

        var strict = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MinimumCoverage = 1 });
        Assert.Empty(strict.Items);
        Assert.Equal(SkipReason.InspectionIncomplete, Assert.Single(strict.Skipped).Reason);
    }

    [Theory]
    [InlineData(88, false)]
    [InlineData(96, false)]
    [InlineData(112, true)]
    public void StrictOrphanRecoveryRequiresTheDeclaredSpanToFitBeforePossiblePadding(int cachedLength, bool accepted)
    {
        using var cache = new RecoveryFixture();
        var original = RecoveryFixture.Wave(71, 96);
        var value = cachedLength <= original.Length ? original[..cachedLength] : [.. original, .. new byte[16]];
        cache.WriteBinlog("media_cache", BinlogBuilder.Header(false));
        cache.WritePlace("media_cache", PlaceId.FromHex("02020304050607"), value);
        var report = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MinimumCoverage = 1 });

        if (accepted)
        {
            var item = Assert.Single(report.Items);
            Assert.Equal(1, item.Coverage);
            Assert.Equal(value, File.ReadAllBytes(item.OutputPath!));
        }
        else
        {
            Assert.Empty(report.Items);
            Assert.Equal(SkipReason.InspectionIncomplete, Assert.Single(report.Skipped).Reason);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResumeChecksPreviousBytesWhenTheCurrentCandidateIsConsidered(bool recordHashes)
    {
        using var cache = new RecoveryFixture();
        var bytes = RecoveryFixture.Bitmap(66);
        cache.Add("cache", new CacheKey(2, 1), bytes);
        cache.Commit();
        var previous = Assert.Single(Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, ComputeHashes = recordHashes }).Items);
        var moved = false;
        var resumed = Run(cache, new ExtractionOptions
        {
            OutputDirectory = cache.Output,
            Resume = true,
            Log = line =>
            {
                if (moved || !line.StartsWith("Reading ", StringComparison.Ordinal)) { return; }
                File.Move(previous.OutputPath!, Path.Combine(cache.Root, "retired"));
                moved = true;
            },
        });
        Assert.True(moved);
        Assert.Empty(resumed.Skipped);
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(resumed.Items).OutputPath!));
        var repeat = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, Resume = true });
        Assert.Empty(repeat.Items);
        Assert.Equal(SkipReason.AlreadyExtracted, Assert.Single(repeat.Skipped).Reason);
    }

    [Fact]
    public void ADiscoveredDigestInAHashlessManifestStillNeedsASurvivingCopy()
    {
        using var cache = new RecoveryFixture();
        Directory.CreateDirectory(cache.Output);
        var first = RecoveryFixture.Bitmap(12);
        var second = RecoveryFixture.Bitmap(23);
        var firstPath = Path.Combine(cache.Output, "first.bmp");
        File.WriteAllBytes(firstPath, first);
        File.WriteAllBytes(Path.Combine(cache.Output, "second.bmp"), second);
        File.WriteAllLines(Path.Combine(cache.Output, "manifest.csv"), ["output,size", "offline.bmp,70", "first.bmp,70", "second.bmp,70"]);
        var previous = Reporting.PreviousExports.Read(cache.Output, Path.Combine(cache.Output, "next"), null, default);
        var firstHash = Convert.ToHexStringLower(SHA256.HashData(first));
        var secondHash = Convert.ToHexStringLower(SHA256.HashData(second));
        Assert.True(previous.ContainsVerified(secondHash, second.Length));
        File.Delete(firstPath);
        Assert.False(previous.ContainsVerified(firstHash, first.Length));
        File.WriteAllBytes(Path.Combine(cache.Output, "offline.bmp"), first);
        Assert.True(previous.ContainsVerified(firstHash, first.Length));
        Assert.True(previous.ContainsVerified(secondHash, second.Length));
    }

    [Fact]
    public void EditingAHistoricalFileInPlaceRefreshesItsDigestWithoutADirectoryChange()
    {
        using var cache = new RecoveryFixture();
        Directory.CreateDirectory(cache.Output);
        var original = RecoveryFixture.Bitmap(12);
        var changed = RecoveryFixture.Bitmap(23);
        var path = Path.Combine(cache.Output, "image.bmp");
        File.WriteAllBytes(path, changed);
        File.WriteAllLines(Path.Combine(cache.Output, "manifest.csv"), ["output,size", "image.bmp,70"]);
        var earlier = DateTime.UtcNow.AddMinutes(-2);
        File.SetLastWriteTimeUtc(path, earlier);
        var directoryStamp = Directory.GetLastWriteTimeUtc(cache.Output);
        var previous = Reporting.PreviousExports.Read(cache.Output, Path.Combine(cache.Output, "next"), null, default);
        var originalHash = Convert.ToHexStringLower(SHA256.HashData(original));
        var changedHash = Convert.ToHexStringLower(SHA256.HashData(changed));
        Assert.False(previous.ContainsVerified(originalHash, original.Length));

        File.WriteAllBytes(path, original);
        File.SetLastWriteTimeUtc(path, earlier.AddMinutes(1));
        Assert.Equal(directoryStamp, Directory.GetLastWriteTimeUtc(cache.Output));
        Assert.True(previous.ContainsVerified(originalHash, original.Length));
        Assert.False(previous.ContainsVerified(changedHash, changed.Length));

        var knownStamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(path, changed);
        File.SetLastWriteTimeUtc(path, knownStamp);
        Assert.False(previous.ContainsVerified(originalHash, original.Length));
        Assert.True(previous.ContainsVerified(changedHash, changed.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecordedOutputSharedByBothManifestsGetsOneVerification(bool differentRuns)
    {
        using var cache = new RecoveryFixture();
        var folder = Directory.CreateDirectory(Path.Combine(cache.Output, differentRuns ? "recovery-old" : "images"));
        var path = Path.Combine(folder.FullName, "image.bmp");
        var bytes = RecoveryFixture.Bitmap(12);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        File.WriteAllBytes(path, bytes);
        File.WriteAllLines(Path.Combine(cache.Output, "manifest.csv"), ["output,sha256", $@"{folder.Name}\image.bmp,{digest}"]);
        File.WriteAllText(Path.Combine(differentRuns ? folder.FullName : cache.Output, "manifest.json"), JsonSerializer.Serialize(new
        {
            Files = new[] { new { Output = differentRuns ? "image.bmp" : "images/image.bmp", Sha256 = digest.ToUpperInvariant(), Size = bytes.Length } },
        }));
        var logs = new List<string>();
        var previous = Reporting.PreviousExports.Read(cache.Output, string.Empty, logs.Add, default);

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(previous.ContainsVerified(digest, bytes.Length));
            Assert.Single(logs);
        }
        Assert.True(previous.ContainsVerified(digest, bytes.Length));
    }

    [Fact]
    public void RepeatedHashlessMissesDoNotAllocateAnObjectForEveryHistoricalFile()
    {
        using var cache = new RecoveryFixture();
        Directory.CreateDirectory(cache.Output);
        var content = RecoveryFixture.Bitmap(12);
        using (var writer = File.CreateText(Path.Combine(cache.Output, "manifest.csv")))
        {
            writer.WriteLine("output,size");
            for (var index = 0; index < 256; index++)
            {
                var name = $"{index}.bmp";
                File.WriteAllBytes(Path.Combine(cache.Output, name), content);
                writer.WriteLine($"{name},{content.Length}");
            }
        }
        var history = Reporting.PreviousExports.Read(cache.Output, string.Empty, null, default);
        var missing = Convert.ToHexStringLower(SHA256.HashData(RecoveryFixture.Bitmap(99)));
        Assert.False(history.ContainsVerified(missing, content.Length));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var found = false;
        for (var attempt = 0; attempt < 16; attempt++) { found |= history.ContainsVerified(missing, content.Length); }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.False(found);
        Assert.InRange(allocated, 0, 512 * 1024);
    }

    [Fact]
    public void AHashlessMissDoesNotOpenAnUnchangedCandidateAgain()
    {
        using var cache = new RecoveryFixture();
        Directory.CreateDirectory(cache.Output);
        var content = RecoveryFixture.Bitmap(12);
        var path = Path.Combine(cache.Output, "first.bmp");
        File.WriteAllBytes(path, content);
        File.WriteAllBytes(Path.Combine(cache.Output, "second.bmp"), RecoveryFixture.Bitmap(23));
        File.WriteAllLines(Path.Combine(cache.Output, "manifest.csv"), ["output,size", "first.bmp,70", "second.bmp,70"]);
        var logs = new List<string>();
        var history = Reporting.PreviousExports.Read(cache.Output, string.Empty, logs.Add, default);
        var missing = Convert.ToHexStringLower(SHA256.HashData(RecoveryFixture.Bitmap(99)));
        Assert.False(history.ContainsVerified(missing, content.Length));

        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.False(history.ContainsVerified(missing, content.Length));
        Assert.Empty(logs);
    }

    [Fact]
    public void AHashlessLookupDoesNotAllocateCandidatesForUnrequestedSizes()
    {
        using var cache = new RecoveryFixture();
        Directory.CreateDirectory(cache.Output);
        using (var writer = File.CreateText(Path.Combine(cache.Output, "manifest.csv")))
        {
            writer.WriteLine("output,size");
            for (var length = 1; length <= 256; length++)
            {
                var name = $"{length}.bin";
                File.WriteAllBytes(Path.Combine(cache.Output, name), new byte[length]);
                writer.WriteLine($"{name},{length}");
            }
        }
        var digest = Convert.ToHexStringLower(SHA256.HashData(new byte[128]));
        // Warm the shared hash buffer on this thread. The measured history still starts empty.
        var warmup = Reporting.PreviousExports.Read(cache.Output, string.Empty, null, default);
        Assert.True(warmup.ContainsVerified(digest, 128));
        var history = Reporting.PreviousExports.Read(cache.Output, string.Empty, null, default);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var found = history.ContainsVerified(digest, 128);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(found);
        Assert.InRange(allocated, 0, 48 * 1024);
    }

    [Fact]
    public void AHashlessLookupRetriesAReleasedFileWithoutADirectoryChange()
    {
        using var cache = new RecoveryFixture();
        Directory.CreateDirectory(cache.Output);
        var previous = RecoveryFixture.Bitmap(12);
        var different = RecoveryFixture.Bitmap(23);
        var path = Path.Combine(cache.Output, "prior.bmp");
        File.WriteAllBytes(path, previous);
        File.WriteAllLines(Path.Combine(cache.Output, "manifest.csv"), ["output,size", "prior.bmp,70"]);
        var stamp = Directory.GetLastWriteTimeUtc(cache.Output);
        var history = Reporting.PreviousExports.Read(cache.Output, Path.Combine(cache.Output, "next"), null, default);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(history.ContainsVerified(Convert.ToHexStringLower(SHA256.HashData(different)), different.Length));
        }

        Assert.Equal(stamp, Directory.GetLastWriteTimeUtc(cache.Output));
        Assert.True(history.ContainsVerified(Convert.ToHexStringLower(SHA256.HashData(previous)), previous.Length));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHashlessLookupCanReadKnownPathsInAnUnlistableDirectory(bool matchBeforeRestricting)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var cache = new RecoveryFixture();
        var directory = Directory.CreateDirectory(Path.Combine(cache.Output, "previous"));
        using (var manifest = File.CreateText(Path.Combine(cache.Output, "manifest.csv")))
        {
            manifest.WriteLine("output,size");
            for (var index = 0; index < 20; index++)
            {
                var name = $"{index:D2}.bmp";
                var bytes = RecoveryFixture.Bitmap((byte)index);
                File.WriteAllBytes(Path.Combine(directory.FullName, name), bytes);
                manifest.WriteLine($"previous/{name},{bytes.Length}");
            }
        }
        var history = Reporting.PreviousExports.Read(cache.Output, string.Empty, null, default);
        if (matchBeforeRestricting) { AssertMatches(RecoveryFixture.Bitmap(0)); }
        var security = directory.GetAccessControl();
        var denyListing = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.ListDirectory, AccessControlType.Deny);
        security.AddAccessRule(denyListing);
        directory.SetAccessControl(security);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => Directory.GetFileSystemEntries(directory.FullName));
            var expected = RecoveryFixture.Bitmap(19);
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(directory.FullName, "19.bmp")));
            AssertMatches(expected);
        }
        finally
        {
            security.RemoveAccessRuleSpecific(denyListing);
            directory.SetAccessControl(security);
        }

        void AssertMatches(byte[] bytes) =>
            Assert.True(history.ContainsVerified(Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(40)]
    public void AHashlessLookupFindsARestoredOutputAfterAnEarlierMatch(int count)
    {
        using var cache = new RecoveryFixture();
        Directory.CreateDirectory(cache.Output);
        using (var manifest = File.CreateText(Path.Combine(cache.Output, "manifest.csv")))
        {
            manifest.WriteLine("output,size");
            for (var index = 0; index < count; index++)
            {
                var name = $"{index:D2}.bmp";
                var bytes = RecoveryFixture.Bitmap((byte)index);
                File.WriteAllBytes(Path.Combine(cache.Output, name), bytes);
                manifest.WriteLine($"{name},{bytes.Length}");
            }
            manifest.WriteLine("restored.bmp,70");
        }
        var firstMatches = Directory.EnumerateFiles(cache.Output, "*.bmp").Take(2).Select(File.ReadAllBytes).ToArray();
        Directory.SetLastWriteTimeUtc(cache.Output, DateTime.UtcNow.AddMinutes(-2));
        var stamp = Directory.GetLastWriteTimeUtc(cache.Output);
        var prior = Reporting.PreviousExports.Read(cache.Output, Path.Combine(cache.Output, "next"), null, default);
        foreach (var bytes in firstMatches)
        {
            Assert.True(prior.ContainsVerified(Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length));
        }

        var restored = RecoveryFixture.Bitmap(49);
        File.WriteAllBytes(Path.Combine(cache.Output, "restored.bmp"), restored);
        Directory.SetLastWriteTimeUtc(cache.Output, stamp);
        Assert.True(prior.ContainsVerified(Convert.ToHexStringLower(SHA256.HashData(restored)), restored.Length));
    }

    [Fact]
    public void GroupsWithNoIndexedHeaderDoNotStageBodyBytesOrConsumeAFileSlot()
    {
        using var cache = new RecoveryFixture();
        var body = new CacheKey(3, 513);
        var damaged = new CacheKey(3, 514);
        var healthy = new CacheKey(3, 1024);
        cache.Add("media_cache", body, RecoveryFixture.Wave(4));
        cache.Add("media_cache", damaged, RecoveryFixture.Wave(5));
        cache.Add("media_cache", healthy, RecoveryFixture.Wave(6));
        cache.Commit();
        File.WriteAllBytes(cache.Place(damaged), "TDEF"u8.ToArray());
        bool? stagingExisted = null;
        var report = Run(cache, new ExtractionOptions
        {
            OutputDirectory = cache.Output,
            RequireStreamHeader = true,
            MaxFilesPerDatabase = 1,
            Log = line =>
            {
                if (line.Contains("could not be decrypted", StringComparison.Ordinal))
                {
                    stagingExisted = Directory.EnumerateFiles(cache.Output, "*.tmp-*", SearchOption.AllDirectories).Any();
                }
            },
        });
        Assert.False(stagingExisted);
        Assert.Equal(healthy, Assert.Single(report.Items).Key);
        Assert.Equal(SkipReason.PlaceFileMissing, Assert.Single(report.Skipped).Reason);
    }

    [Fact]
    public void SkippedCsvDistinguishesAnEmptyPayloadFromAnUnreadableSize()
    {
        using var cache = new RecoveryFixture();
        cache.WriteBinlog("cache", BinlogBuilder.Header(false));
        var empty = PlaceId.FromHex("D0030405060708");
        var incomplete = PlaceId.FromHex("E0030405060708");
        cache.WritePlace("cache", empty, []);
        var path = cache.WritePlace("cache", incomplete, []);
        File.WriteAllBytes(path, "TDEF"u8.ToArray());

        var report = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, WriteJsonManifest = true });
        Assert.True(Assert.Single(report.Skipped, item => item.Place == empty.ToRelativePath()).HasKnownSize);
        Assert.False(Assert.Single(report.Skipped, item => item.Place == incomplete.ToRelativePath()).HasKnownSize);
        var sizes = File.ReadLines(Path.Combine(report.OutputDirectory, "skipped.csv")).Skip(1)
            .Select(line => line.Split(',')).ToDictionary(fields => fields[4], fields => fields[5]);
        Assert.Equal("0", sizes[empty.ToRelativePath()]);
        Assert.Equal("", sizes[incomplete.ToRelativePath()]);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
        var skipped = manifest.RootElement.GetProperty("Skipped").EnumerateArray()
            .ToDictionary(row => row.GetProperty("Place").GetString()!);
        Assert.Equal(0, skipped[empty.ToRelativePath()].GetProperty("Size").GetInt64());
        Assert.Equal(JsonValueKind.Null, skipped[incomplete.ToRelativePath()].GetProperty("Size").ValueKind);
        Assert.All(skipped.Values, row => Assert.False(row.TryGetProperty("MissingRanges", out _)));
    }

    [Fact]
    public void OrphanLimitRetainsTheFirstObservedFailureAndItsSize()
    {
        using var cache = new RecoveryFixture();
        cache.WriteBinlog("cache", BinlogBuilder.Header(false));
        var small = PlaceId.FromHex("D0030405060708");
        var eligible = PlaceId.FromHex("E0030405060708");
        var oldest = Path.Combine(cache.Source, "user_data", "cache", "0");
        var db = Path.GetDirectoryName(oldest)!;
        var smallFile = cache.WritePlace("cache", small, RecoveryFixture.Bitmap(61, 96));
        var other = cache.WritePlace("cache", eligible, RecoveryFixture.Bitmap(62, 128));
        var firstCopy = Path.Combine(db, "2", small.ToRelativePath());
        var middle = Path.Combine(db, "1", eligible.ToRelativePath());
        Directory.CreateDirectory(Path.GetDirectoryName(firstCopy)!);
        Directory.CreateDirectory(Path.GetDirectoryName(middle)!);
        File.Copy(smallFile, firstCopy);
        File.Move(other, middle);
        File.WriteAllBytes(Path.Combine(db, "version"), BitConverter.GetBytes(2));

        var report = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MinimumSize = 128, MaxFilesPerDatabase = 1 });

        Assert.Equal(eligible.ToRelativePath(), Assert.Single(report.Items).Place);
        var failure = Assert.Single(report.Skipped);
        Assert.Equal(small.ToRelativePath(), failure.Place);
        Assert.Equal(SkipReason.TooSmall, failure.Reason);
        Assert.Equal(96, failure.Size);
    }

    [Fact]
    public void OrphanSkippedAtCapacityReportsItsPhysicalPayloadSize()
    {
        using var cache = new RecoveryFixture();
        cache.Add("cache", new CacheKey(3, 7), RecoveryFixture.Bitmap(25, 96));
        cache.Commit();
        cache.WritePlace("cache", PlaceId.FromHex("F0030405060708"), RecoveryFixture.Bitmap(30, 128));

        var report = Run(cache, new ExtractionOptions { OutputDirectory = cache.Output, MaxFilesPerDatabase = 1 });

        var failure = Assert.Single(report.Skipped);
        Assert.Equal(SkipReason.LimitReached, failure.Reason);
        Assert.Equal(128, failure.Size);
    }

    [Fact]
    public void AnExclusivelyHeldOrphanCanBeReportedAndRecoveredFromAnOlderGeneration()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var cache = new RecoveryFixture();
        var place = PlaceId.FromHex("F0030405060708");
        var media = RecoveryFixture.Bitmap(30, 128);
        var oldFile = cache.WritePlace("cache", place, media);
        cache.WriteBinlog("cache", BinlogBuilder.Header(false));
        var db = Path.Combine(cache.Source, "user_data", "cache");
        var current = Path.Combine(db, "1", place.ToRelativePath());
        Directory.CreateDirectory(Path.GetDirectoryName(current)!);
        File.Move(oldFile, current);
        File.WriteAllBytes(Path.Combine(db, "version"), BitConverter.GetBytes(1));
        using var holder = new FileStream(current, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var options = new ExtractionOptions { OutputDirectory = cache.Output };

        var blocked = Run(cache, options);
        Assert.Equal(1, blocked.Counters.OrphanCandidates);
        var failure = Assert.Single(blocked.Skipped);
        Assert.Equal(SkipReason.PlaceFileUnreadable, failure.Reason);
        Assert.Equal(place.ToRelativePath(), failure.Place);

        cache.WritePlace("cache", place, media);
        var rescued = Run(cache, options);
        Assert.Equal(1, rescued.Counters.OrphanCandidates);
        Assert.Empty(rescued.Skipped);
        Assert.Equal(media, File.ReadAllBytes(Assert.Single(rescued.Items).OutputPath!));
    }

    [Fact]
    public void RotatingAnOrphanBucketKeepsPublishedFilesReportsAndLaterDatabases()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var cache = new RecoveryFixture();
        var first = new CacheKey(3, 7);
        cache.Add("cache", first, RecoveryFixture.Bitmap(73, 96));
        cache.Add("media_cache", new CacheKey(0x10001, 512), RecoveryFixture.Wave(66));
        cache.Commit();
        var db = Path.Combine(cache.Source, "user_data", "cache");
        var generation = Path.Combine(db, "1");
        File.WriteAllBytes(Path.Combine(db, "version"), BitConverter.GetBytes(0));
        Directory.CreateDirectory(Path.Combine(generation, "11"));
        Directory.CreateDirectory(Path.Combine(generation, "22"));
        var buckets = Directory.GetDirectories(generation);
        var held = Path.Combine(buckets[0], "101112131415");
        File.Copy(cache.Place(first), held);
        File.Copy(cache.Place(first), Path.Combine(buckets[1], "202122232425"));
        var moved = false;
        using var holder = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        holder.Lock(0, 120);
        try
        {
            var report = Run(cache, new ExtractionOptions
            {
                OutputDirectory = cache.Output,
                Log = line =>
                {
                    if (moved || !line.Contains("could not be decrypted", StringComparison.Ordinal)) { return; }
                    Directory.Move(buckets[1], Path.Combine(cache.Root, "retired-bucket"));
                    moved = true;
                },
            });

            Assert.True(moved);
            Assert.Equal(2, report.Items.Count);
            Assert.Contains(report.Items, i => i.Database == "media_cache");
            Assert.Contains(report.Databases.Single(d => d.Database == "cache").Warnings, w => w.Contains(Path.GetFileName(buckets[1]), StringComparison.Ordinal));
            Assert.True(File.Exists(Path.Combine(report.OutputDirectory, "manifest.csv")));
        }
        finally { holder.Unlock(0, 120); }
    }

    [Fact]
    public void ADatabaseRemovedAfterDiscoveryProducesAWarningAndTheNextDatabaseStillRuns()
    {
        using var cache = new RecoveryFixture();
        cache.Add("cache", new CacheKey(3, 7), RecoveryFixture.Bitmap(73, 96));
        cache.Add("media_cache", new CacheKey(0x10001, 512), RecoveryFixture.Wave(66));
        cache.Commit();
        var db = Path.Combine(cache.Source, "user_data", "cache");
        var rotated = Path.Combine(cache.Root, "retired-database");
        var moved = false;
        var report = Run(cache, new ExtractionOptions
        {
            OutputDirectory = cache.Output,
            Log = line =>
            {
                if (moved || !line.Contains("Reading user_data/cache ", StringComparison.Ordinal)) { return; }
                Directory.Move(db, rotated);
                moved = true;
            },
        });

        Assert.True(moved);
        Assert.Equal("media_cache", Assert.Single(report.Items).Database);
        Assert.Contains(report.Databases.Single(d => d.Database == "cache").Warnings, w => w.Contains(db, StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(report.OutputDirectory, "manifest.csv")));
    }

    [Fact]
    public void PublishingAStreamUsesEachVerifiedSourceOnceAndPreservesItsTail()
    {
        using var cache = new RecoveryFixture();
        var first = new CacheKey(0x10001, 513);
        var tail = new CacheKey(0x10001, 514);
        var prefix = RecoveryFixture.Wave(8);
        var last = Enumerable.Repeat((byte)71, 128 * 1024).ToArray();
        cache.Add("media_cache", first, prefix);
        cache.Add("media_cache", tail, last);
        cache.Commit();
        var db = Path.Combine(cache.Source, "user_data", "media_cache");
        var oldDirectory = Path.Combine(db, "0");
        var current = Directory.CreateDirectory(Path.Combine(db, "1")).FullName;
        File.Copy(Path.Combine(oldDirectory, "binlog"), Path.Combine(current, "binlog"));
        var stale = cache.WritePlace("media_cache", PlaceId.FromHex("F0030405060708"), RecoveryFixture.Bitmap(5, 96));
        var currentPlace = Path.Combine(current, Path.GetRelativePath(oldDirectory, cache.Place(first)));
        Directory.CreateDirectory(Path.GetDirectoryName(currentPlace)!);
        File.Move(stale, currentPlace);
        File.WriteAllBytes(Path.Combine(db, "version"), BitConverter.GetBytes(1));
        var reads = 0;

        var report = Run(cache, new ExtractionOptions
        {
            OutputDirectory = cache.Output,
            MinimumCoverage = 0.01,
            ScanOrphans = false,
            Log = line =>
            {
                if (line.Contains("is shorter than its binlog entry", StringComparison.Ordinal) && ++reads == 2) { File.Delete(cache.Place(tail)); }
            },
        });

        var written = Assert.Single(report.Items);
        Assert.Equal(1, reads);
        Assert.True(written.IsPartial);
        Assert.Equal(2, written.FragmentCount);
        var bytes = File.ReadAllBytes(written.OutputPath!);
        Assert.Equal((long)StreamingLayout.InSlice + last.Length, bytes.LongLength);
        Assert.Equal(prefix, bytes[..prefix.Length]);
        Assert.Equal(last, bytes[^last.Length..]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), written.Sha256);
    }

    [Fact]
    public void AStreamThatCannotMeetCoverageDoesNotExtendStagingOrUseTheFileLimit()
    {
        using var cache = new RecoveryFixture();
        var prefix = RecoveryFixture.Wave(5);
        var farKey = new CacheKey(0x10001, 512);
        var nextKey = new CacheKey(0x10001, 1024);
        using var map = new MemoryStream();
        using (var writer = new BinaryWriter(map, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(2);
            writer.Write(0);
            writer.Write(prefix.Length);
            writer.Write(prefix);
            writer.Write(64 * 1024 * 1024);
            writer.Write(16);
            writer.Write(new byte[16]);
        }
        cache.Add("media_cache", farKey, map.ToArray());
        cache.Add("media_cache", nextKey, RecoveryFixture.Wave(6));
        cache.Commit();
        long observedStaging = -1;
        var report = Run(cache, new ExtractionOptions
        {
            OutputDirectory = cache.Output,
            MaximumSize = 0,
            MinimumCoverage = 0.5,
            MaxFilesPerDatabase = 1,
            Log = detail =>
            {
                if (!detail.Contains("skipping.", StringComparison.Ordinal)) { return; }
                observedStaging = Directory.EnumerateFiles(cache.Output, "*.tmp-*", SearchOption.AllDirectories)
                    .Select(path => new FileInfo(path).Length).DefaultIfEmpty().Max();
            },
        });

        Assert.Equal(nextKey, Assert.Single(report.Items).Key);
        var skipped = Assert.Single(report.Skipped);
        Assert.Equal(SkipReason.MostlyMissing, skipped.Reason);
        Assert.Equal(64L * 1024 * 1024 + 16, skipped.Size);
        Assert.InRange(observedStaging, 0, prefix.Length);
        Assert.Empty(Directory.EnumerateFiles(report.OutputDirectory, "*.tmp-*", SearchOption.AllDirectories));
    }

    private static ExtractionReport Run(RecoveryFixture cache, ExtractionOptions options) =>
        new ExtractionEngine(options).Run(cache.Source, LocalKeyLoader.Load(cache.Source, ""));
}
