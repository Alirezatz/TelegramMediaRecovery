using TelegramMediaRecovery.Core.Browsing;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class ExtractionBehaviorTests
{
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidCoverageCannotStartAnExtraction(double coverage)
    {
        using var fixture = new RecoveryFixture();
        var options = new ExtractionOptions { OutputDirectory = fixture.Output, MinimumCoverage = coverage };

        Assert.Throws<ArgumentOutOfRangeException>(nameof(ExtractionOptions.MinimumCoverage),
            () => new ExtractionEngine(options).RunWithPasscode(fixture.Source, ""));
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Theory]
    [InlineData(nameof(ExtractionOptions.MaxFilesPerDatabase))]
    [InlineData(nameof(ExtractionOptions.MaxDegreeOfParallelism))]
    [InlineData(nameof(ExtractionOptions.MaxEntrySize))]
    public void NegativeLimitsCannotStartAnExtraction(string setting)
    {
        using var fixture = new RecoveryFixture();
        var options = new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MaxFilesPerDatabase = setting == nameof(ExtractionOptions.MaxFilesPerDatabase) ? -1 : 0,
            MaxDegreeOfParallelism = setting == nameof(ExtractionOptions.MaxDegreeOfParallelism) ? -1 : 0,
            MaxEntrySize = setting == nameof(ExtractionOptions.MaxEntrySize) ? -1 : CacheRecordLayout.MaxEntrySize,
        };

        Assert.Throws<ArgumentOutOfRangeException>(setting, () => new ExtractionEngine(options));
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("media_cache")]
    public void CancellingFromProgressStopsWithinTheDatabaseAndReportsOnlyCompletedWork(string database)
    {
        using var fixture = new RecoveryFixture();
        const int count = 80;
        for (var i = 1; i <= count; i++)
        {
            fixture.Add(database, new CacheKey(1, (ulong)i << 16), RecoveryFixture.Bitmap((byte)i, i % 2 == 0 ? 70 : 96));
        }
        fixture.Commit();
        using var cancellation = new CancellationTokenSource();
        var snapshots = new List<ExtractionProgress>();
        var engine = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumSize = 80,
            MaxDegreeOfParallelism = 1,
            CancellationToken = cancellation.Token,
            Progress = new CallbackProgress(snapshot =>
            {
                snapshots.Add(snapshot);
                cancellation.Cancel();
            }),
        });

        var stopped = Assert.Throws<ExtractionCancelledException>(() => engine.RunWithPasscode(fixture.Source, ""));
        var progress = Assert.Single(snapshots);
        Assert.Equal(0, progress.DatabasesDone);
        Assert.InRange(progress.FilesWritten + progress.Skipped, 1, count - 1);
        Assert.Equal((double)(progress.FilesWritten + progress.Skipped) / count, progress.CurrentDatabaseFraction);
        var report = stopped.Report;
        Assert.Equal(progress.FilesWritten, report.Items.Count);
        Assert.Equal(progress.BytesWritten, report.Counters.BytesWritten);
        Assert.Equal(progress.Skipped, report.Skipped.Count);
        Assert.All(report.Skipped, item => Assert.Equal(SkipReason.TooSmall, item.Reason));
        Assert.Equal(report.Items.Count + 1, File.ReadLines(Path.Combine(report.OutputDirectory, "manifest.csv")).Count());
        Assert.Equal(report.Skipped.Count + 1, File.ReadLines(Path.Combine(report.OutputDirectory, "skipped.csv")).Count());
        Assert.Empty(Directory.EnumerateFiles(report.OutputDirectory, "*.tmp-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ParallelProgressCountsFilteredAndDuplicateCandidatesThroughTheFileLimit()
    {
        using var fixture = new RecoveryFixture();
        const int count = 160;
        for (var i = 0; i < count; i++)
        {
            fixture.Add("cache", new CacheKey(1, (ulong)i + 1), RecoveryFixture.Bitmap((byte)(i / 16), i % 2 == 0 ? 70 : 96));
        }
        fixture.Commit();
        var progress = new List<ExtractionProgress>();
        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MaxFilesPerDatabase = 6,
            MinimumSize = 80,
            MaxDegreeOfParallelism = 4,
            Progress = new CallbackProgress(progress.Add),
        }).RunWithPasscode(fixture.Source, "");

        Assert.True(progress.Count >= 3);
        var previous = 0.0;
        foreach (var snapshot in progress)
        {
            var fraction = snapshot.DatabasesDone + snapshot.CurrentDatabaseFraction;
            Assert.True(fraction > previous);
            Assert.Equal((double)(snapshot.FilesWritten + snapshot.Skipped) / count, fraction);
            Assert.Equal(96 * snapshot.FilesWritten, snapshot.BytesWritten);
            previous = fraction;
        }
        Assert.Equal(1, previous);
        Assert.Equal(6, report.Items.Count);
        Assert.Equal(80, report.Counters.Skipped[SkipReason.TooSmall]);
        Assert.Equal(35, report.Counters.Duplicates);
        Assert.Equal(39, report.Counters.Skipped[SkipReason.LimitReached]);
        Assert.Equal(count, report.Skipped.Count + report.Items.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFullBatchReportsCompletionOnlyOnceAndCanCancelBeforeOrphanRecovery(bool scanOrphans)
    {
        using var fixture = new RecoveryFixture();
        const int count = 128;
        for (var i = 1; i <= count; i++)
        {
            fixture.Add("cache", new CacheKey(1, (ulong)i), RecoveryFixture.Bitmap((byte)i));
        }
        fixture.Commit();
        fixture.WritePlace("cache", PlaceId.FromHex("ff020304050607"), RecoveryFixture.Wave(1));
        using var cancellation = new CancellationTokenSource();
        var progress = new List<ExtractionProgress>();
        var engine = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MinimumSize = 80,
            ScanOrphans = scanOrphans,
            CancellationToken = cancellation.Token,
            Progress = new CallbackProgress(snapshot =>
            {
                progress.Add(snapshot);
                if (scanOrphans && snapshot.Skipped == count) { cancellation.Cancel(); }
            }),
        });

        if (scanOrphans)
        {
            var stopped = Assert.Throws<ExtractionCancelledException>(() => engine.RunWithPasscode(fixture.Source, ""));
            Assert.Equal(0, stopped.Report.Counters.OrphanCandidates);
            Assert.Equal(count, stopped.Report.Skipped.Count);
        }
        else
        {
            engine.RunWithPasscode(fixture.Source, "");
            Assert.Equal(1, progress[^1].DatabasesDone);
        }
        Assert.All(progress, snapshot => Assert.True(snapshot.CurrentDatabaseFraction < 1));
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 0)]
    public void AllRecoveryPathsRespectTheUnknownKindFilter(bool includeUnknownKind, int expected)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x12100, 1), new byte[70]);
        fixture.Add("media_cache", new CacheKey(0x12100, 0x10000), new byte[70]);
        fixture.Commit();
        fixture.WritePlace("cache", new PlaceId([3, 2, 3, 4, 5, 6, 7]), new byte[70]);
        var options = new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            KeepUnknownContent = true,
            IncludeUnknownKind = includeUnknownKind,
            MinimumCoverage = 0,
            ComputeHashes = false,
        };

        var report = new ExtractionEngine(options).RunWithPasscode(fixture.Source, "");
        Assert.Equal(expected, report.Items.Count);
        Assert.All(report.Items, item => Assert.Equal("bin", item.Format.Extension));
        Assert.Equal(3 - expected, report.Skipped.Count);
        Assert.All(report.Skipped, item => Assert.Equal(SkipReason.FilteredKind, item.Reason));
    }

    [Theory]
    [InlineData("")]
    [InlineData("recovered")]
    public void CliOutputCannotOverlapTheSource(string childDirectory)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(1, 1), RecoveryFixture.Bitmap(11));
        fixture.Commit();
        var before = fixture.SourceHashes();
        var output = Path.Combine(fixture.Source, childDirectory);
        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = output });

        Assert.Throws<ArgumentException>(() => engine.Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, string.Empty)));

        Assert.Equal(before.OrderBy(p => p.Key), fixture.SourceHashes().OrderBy(p => p.Key));
        if (childDirectory.Length > 0) { Assert.False(Directory.Exists(output)); }
    }

    [Fact]
    public void WindowsExtendedPathsStillIdentifyTheSameSource()
    {
        if (!OperatingSystem.IsWindows()) { return; }

        using var fixture = new RecoveryFixture();
        var extendedSource = fixture.Source.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fixture.Source[2..] : @"\\?\" + fixture.Source;
        Assert.Throws<ArgumentException>(() => RecoveryOutput.EnsureOutsideSource(fixture.Source, Path.Combine(extendedSource, "recovered")));
        Assert.Throws<ArgumentException>(() => RecoveryOutput.EnsureOutsideSource(extendedSource, fixture.Source));
    }

    [Fact]
    public void ReusingAnOutputDirectoryPreservesEarlierFilesAndReports()
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Bitmap(11);
        fixture.Add("cache", new CacheKey(1, 1), bytes);
        fixture.Commit();
        var oldMedia = Path.Combine(fixture.Output, "user_data", "cache", "images", "000001.bmp");
        Directory.CreateDirectory(Path.GetDirectoryName(oldMedia)!);
        File.WriteAllText(oldMedia, "Earlier media");
        var oldManifest = Path.Combine(fixture.Output, "manifest.csv");
        File.WriteAllText(oldManifest, "Earlier manifest");

        var report = Extract(fixture);

        Assert.Equal("Earlier media", File.ReadAllText(oldMedia));
        Assert.Equal("Earlier manifest", File.ReadAllText(oldManifest));
        Assert.Equal(fixture.Output, Path.GetDirectoryName(report.OutputDirectory));
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(report.Items).OutputPath!));
        Assert.True(File.Exists(Path.Combine(report.OutputDirectory, "manifest.csv")));
    }

    [Fact]
    public void OverlappingRunsKeepSeparateReports()
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(1, 1), RecoveryFixture.Bitmap(11));
        fixture.Commit();
        ExtractionReport? concurrent = null;
        var engine = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            Log = message =>
            {
                if (message.StartsWith("Reading ", StringComparison.Ordinal))
                {
                    concurrent ??= Extract(fixture);
                }
            },
        });
        var original = engine.Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, string.Empty));

        Assert.NotNull(concurrent);
        Assert.Equal(fixture.Output, original.OutputDirectory);
        Assert.Equal(fixture.Output, Path.GetDirectoryName(concurrent.OutputDirectory));
        Assert.All(new[] { original, concurrent }, report =>
        {
            Assert.True(File.Exists(Assert.Single(report.Items).OutputPath!));
            Assert.True(File.Exists(Path.Combine(report.OutputDirectory, "manifest.csv")));
        });
        Assert.False(File.Exists(Path.Combine(fixture.Output, ".tmr-export")));
    }

    [Fact]
    public void FailedPublicationLeavesTheDigestAvailableForAnotherFile()
    {
        using var fixture = new RecoveryFixture();
        var dedup = new OutputDeduplicator().BeginRun();
        using var staging = new StagedFile(Path.Combine(fixture.Root, "staged.bmp"));
        var occupied = Path.Combine(fixture.Root, "occupied.bmp");
        var available = Path.Combine(fixture.Root, "available.bmp");
        var bytes = RecoveryFixture.Bitmap(11);
        using (var stream = staging.Create()) { stream.Write(bytes); }
        File.WriteAllText(occupied, "Earlier media");

        Assert.Throws<IOException>(() => dedup.TryPublish("digest", staging, occupied));
        Assert.Equal(0, dedup.Unique);
        Assert.Null(dedup.FindDuplicate("digest", null));
        Assert.True(dedup.TryPublish("digest", staging, available));

        Assert.Equal("Earlier media", File.ReadAllText(occupied));
        Assert.Equal(bytes, File.ReadAllBytes(available));
        Assert.Equal(1, dedup.Unique);
    }

    [Theory]
    [InlineData("cache", false)]
    [InlineData("media_cache", false)]
    [InlineData("cache", true)]
    public void DocumentFilteringKeepsKnownPdfFiles(string database, bool orphan)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 1UL << 16);
        var bytes = "%PDF-1.7\n1 0 obj <<>> endobj\n%%EOF"u8.ToArray();
        fixture.Add(database, key, bytes);
        fixture.Commit();
        if (orphan) { MakeOrphan(fixture, key, 1); }

        var engine = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            Kinds = [MediaKind.Document],
            ScanOrphans = orphan,
        });
        var report = engine.Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, string.Empty));

        var item = Assert.Single(report.Items);
        Assert.Equal("pdf", item.Format.Extension);
        Assert.Equal(orphan ? "orphan" : "binlog", item.Source);
        Assert.True(File.ReadAllBytes(item.OutputPath!).AsSpan().StartsWith(bytes));
    }

    [Fact]
    public void ParallelDeduplicationCountsEveryDuplicate()
    {
        var dedup = new OutputDeduplicator();
        const int attempts = 100_000;
        var workers = new ParallelOptions { MaxDegreeOfParallelism = 8 };

        Parallel.For(0, attempts, workers, index => { dedup.TryAdd(index % 2 == 0 ? "first" : "second"); });

        Assert.Equal(2, dedup.Unique);
        Assert.Equal(attempts - 2, dedup.Duplicates);
    }

    [Fact]
    public void ParallelExtractionCountsAgreeWithTheWrittenItems()
    {
        using var fixture = new RecoveryFixture();
        for (var i = 1; i <= 64; i++)
        {
            var color = (byte)(i % 32);
            fixture.Add("cache", new CacheKey(0x780804, (ulong)i), RecoveryFixture.Bitmap(color));
            AddStream(fixture, i, RecoveryFixture.Wave(color));
        }
        fixture.Commit();

        var report = Extract(fixture, threads: 8, scanOrphans: false);

        Assert.Equal(64, report.Items.Count);
        Assert.Equal(32, report.ByCategory[nameof(MediaKind.Image)]);
        Assert.Equal(32, report.ByCategory[nameof(MediaKind.Audio)]);
        Assert.Equal(32 * 70, report.BytesByCategory[nameof(MediaKind.Image)]);
        Assert.Equal(32 * 16_384, report.BytesByCategory[nameof(MediaKind.Audio)]);
        Assert.Equal(report.Items.Count, report.Counters.FilesWritten);
        Assert.Equal(report.Items.Sum(item => item.Size), report.Counters.BytesWritten);
        Assert.Equal(64, report.Counters.Duplicates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OrphanScanRecoversUnreferencedPlaceFiles(bool computeHashes)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x780804, 1);
        var bytes = RecoveryFixture.Bitmap(31);
        fixture.Add("cache", key, bytes);
        fixture.Commit();
        var orphan = MakeOrphan(fixture, key, 1);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(orphan)!, "0000000000FF"), "Not a TDEF file.");
        var before = fixture.SourceHashes();

        var report = Extract(fixture, computeHashes: computeHashes);

        var item = Assert.Single(report.Items);
        Assert.Equal("orphan", item.Source);
        Assert.True(File.ReadAllBytes(item.OutputPath!).AsSpan().StartsWith(bytes));
        Assert.Equal(1, Assert.Single(report.Databases).OrphanFilesRecovered);
        Assert.Equal(1, report.Counters.OrphanCandidates);
        Assert.Equal(before.OrderBy(p => p.Key), fixture.SourceHashes().OrderBy(p => p.Key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OrphanScanDoesNotRepeatIndexedFiles(bool computeHashes)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(11));
        fixture.Add("cache", new CacheKey(0x780804, 2), RecoveryFixture.Bitmap(22));
        fixture.Commit();

        var report = Extract(fixture, computeHashes: computeHashes);

        Assert.Equal(2, report.Items.Count);
        Assert.All(report.Items, item => Assert.Equal("binlog", item.Source));
        Assert.Equal(0, Assert.Single(report.Databases).OrphanFilesRecovered);
        Assert.Equal(0, report.Counters.OrphanCandidates);
    }

    [Fact]
    public void FilteredIndexedFilesDoNotBecomeOrphans()
    {
        using var fixture = new RecoveryFixture();
        var small = new CacheKey(0x780804, 1);
        var large = new CacheKey(0x780804, 2);
        fixture.Add("cache", small, RecoveryFixture.Bitmap(11));
        fixture.Add("cache", large, RecoveryFixture.Bitmap(22, 86));
        fixture.Commit();

        var report = Extract(fixture, computeHashes: false, minimumSize: 80);

        var item = Assert.Single(report.Items);
        Assert.Equal(large, item.Key);
        Assert.Equal("binlog", item.Source);
        Assert.Contains(report.Skipped, item => item.Key == small && item.Reason == SkipReason.TooSmall);
        Assert.Equal(0, report.Counters.OrphanCandidates);
    }

    [Theory]
    [InlineData(1024, 4096)]
    [InlineData(1024, 1024)]
    [InlineData(0, 1024)]
    public void SizeLimitsApplyToTheWholeOrphanPayload(long maximumSize, int maxEntrySize)
    {
        using var fixture = new RecoveryFixture();
        const int limit = 1024;
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(11, limit));
        fixture.Commit();
        var allowed = RecoveryFixture.Bitmap(22, limit);
        var oversized = new PlaceId([0xFE, 0, 0, 0, 0, 0, 2]);
        fixture.WritePlace("cache", new PlaceId([0xFE, 0, 0, 0, 0, 0, 1]), allowed);
        fixture.WritePlace("cache", oversized, RecoveryFixture.Bitmap(33, 4096));

        var report = Extract(fixture, maximumSize: maximumSize, maxEntrySize: maxEntrySize);

        Assert.Single(report.Items, item => item.Source == "binlog");
        var orphan = Assert.Single(report.Items, item => item.Source == "orphan");
        Assert.Equal(allowed, File.ReadAllBytes(orphan.OutputPath!));
        var skipped = Assert.Single(report.Skipped);
        Assert.Equal(SkipReason.TooLarge, skipped.Reason);
        Assert.Equal(oversized.ToRelativePath(), skipped.Place);
        Assert.Equal(4096, skipped.Size);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void SkippedCsvReportsTheReadFailureForEachEntry(int threads)
    {
        using var fixture = new RecoveryFixture();
        var corrupt = new CacheKey(0x780804, 1);
        var missing = new CacheKey(0x780804, 2);
        var truncated = new CacheKey(0x780804, 3);
        fixture.Add("cache", corrupt, RecoveryFixture.Bitmap(11));
        fixture.Add("cache", missing, RecoveryFixture.Bitmap(22));
        fixture.Add("cache", truncated, RecoveryFixture.Bitmap(33));
        fixture.Commit();
        File.Move(fixture.Place(missing), fixture.Place(corrupt), overwrite: true);
        File.WriteAllBytes(fixture.Place(truncated), [0]);

        var report = Extract(fixture, threads: threads, scanOrphans: false);

        Assert.Empty(report.Items);
        var csv = File.ReadAllText(Path.Combine(fixture.Output, "skipped.csv"));
        Assert.Contains($"ChecksumMismatch,user_data,cache,{corrupt},", csv);
        Assert.Contains($"PlaceFileMissing,user_data,cache,{missing},", csv);
        Assert.Contains($"PlaceFileUnreadable,user_data,cache,{truncated},", csv);
    }

    [Fact]
    public void VersionFallbackUsesVerifiedBytesOrReportsTheFirstAvailableFailure()
    {
        using var fixture = new RecoveryFixture();
        var recoverable = new CacheKey(0x780804, 1);
        var damaged = new CacheKey(0x780804, 2);
        var original = RecoveryFixture.Bitmap(11);
        fixture.Add("cache", recoverable, original);
        fixture.Add("cache", damaged, RecoveryFixture.Bitmap(22));
        fixture.Commit();

        var database = Path.Combine(fixture.Source, "user_data", "cache");
        var older = Path.Combine(database, "0");
        var current = Path.Combine(database, "1");
        foreach (var key in new[] { recoverable, damaged })
        {
            var currentPlace = Path.Combine(current, Path.GetRelativePath(older, fixture.Place(key)));
            Directory.CreateDirectory(Path.GetDirectoryName(currentPlace)!);
            File.WriteAllBytes(currentPlace, [0]);
        }
        File.Copy(Path.Combine(older, "binlog"), Path.Combine(current, "binlog"));
        File.Copy(fixture.Place(recoverable), fixture.Place(damaged), overwrite: true);

        var report = Extract(fixture, scanOrphans: false);

        Assert.Equal(original, File.ReadAllBytes(Assert.Single(report.Items).OutputPath!));
        var skipped = Assert.Single(report.Skipped);
        Assert.Equal(damaged, skipped.Key);
        Assert.Equal(SkipReason.PlaceFileUnreadable, skipped.Reason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void StreamingLimitCountsFilesRatherThanSlices(int threads)
    {
        using var fixture = new RecoveryFixture();
        var originals = Enumerable.Range(1, 3).Select(n => RecoveryFixture.Wave((byte)n, StreamingLayout.MaxOnlyInHeader + 2)).ToArray();
        for (var index = 0; index < originals.Length; index++)
        {
            var key = new CacheKey(0x10000, (ulong)(index + 1) << 16);
            fixture.Add("media_cache", key.WithLowDelta(1), originals[index][..StreamingLayout.InSlice]);
            fixture.Add("media_cache", key.WithLowDelta(2), originals[index][StreamingLayout.InSlice..]);
        }
        fixture.Commit();

        var report = Extract(fixture, limit: 1, threads: threads, computeHashes: false);

        var item = Assert.Single(report.Items);
        Assert.Equal(2, item.FragmentCount);
        Assert.Contains(originals, bytes => File.ReadAllBytes(item.OutputPath!).SequenceEqual(bytes));
        Assert.Equal(2, report.Skipped.Count(item => item.Reason == SkipReason.LimitReached));
        Assert.Equal(0, report.Counters.OrphanCandidates);
    }

    [Theory]
    [InlineData(SkipReason.TooLarge)]
    [InlineData(SkipReason.ChecksumMismatch)]
    [InlineData(SkipReason.PlaceFileUnreadable)]
    [InlineData(SkipReason.PlaceFileMissing)]
    public void RequiredHeaderReportsItsOwnFailureEvenWhenTheBodyIsReadable(SkipReason reason)
    {
        using var fixture = new RecoveryFixture();
        var header = new CacheKey(0x10000, 1UL << 16);
        var body = header.WithLowDelta(1);
        var valid = header.WithLowDelta(512);
        var bytes = RecoveryFixture.Wave(1, 1024);
        fixture.Add("media_cache", header, RecoveryFixture.Wave(2, reason == SkipReason.TooLarge ? 2048 : 1024));
        fixture.Add("media_cache", body, bytes);
        fixture.Add("media_cache", valid, bytes);
        fixture.Commit();
        var path = fixture.Place(header);
        var place = Path.GetFileName(Path.GetDirectoryName(path)) + "/" + Path.GetFileName(path);
        switch (reason)
        {
            case SkipReason.ChecksumMismatch: File.Copy(fixture.Place(body), path, overwrite: true); break;
            case SkipReason.PlaceFileUnreadable: File.WriteAllBytes(path, [0]); break;
            case SkipReason.PlaceFileMissing: File.Delete(path); break;
        }

        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            RequireStreamHeader = true,
            MaxEntrySize = 1024,
            MaxFilesPerDatabase = 1,
        }).RunWithPasscode(fixture.Source, "");

        var skip = Assert.Single(report.Skipped);
        Assert.Equal(header, skip.Key);
        Assert.Equal(reason, skip.Reason);
        Assert.Equal(place, skip.Place);
        Assert.Equal(1, report.Counters.Skipped[reason]);
        Assert.Equal(bytes.Length, skip.Size);
        Assert.Equal(valid, Assert.Single(report.Items).Key);
    }

    [Theory]
    [InlineData(SkipReason.TooSmall, 1)]
    [InlineData(SkipReason.TooLarge, 1)]
    [InlineData(SkipReason.MostlyMissing, 1)]
    [InlineData(SkipReason.PlaceFileMissing, 1)]
    [InlineData(SkipReason.MostlyMissing, 2)]
    public void StreamingLimitSkipsIneligibleGroupsBeforeCountingRecoveredFiles(SkipReason reason, int limit)
    {
        using var fixture = new RecoveryFixture();
        var rejected = new CacheKey(0x10000, 1UL << 16);
        var wave = RecoveryFixture.Wave(1);
        switch (reason)
        {
            case SkipReason.TooSmall:
                fixture.Add("media_cache", rejected, wave[..128]);
                break;
            case SkipReason.PlaceFileMissing:
                fixture.Add("media_cache", new CacheKey(rejected.High, rejected.Low + 1), wave);
                break;
            default:
                AddStream(fixture, 1, wave);
                fixture.Add("media_cache", new CacheKey(rejected.High, rejected.Low + 2), wave);
                break;
        }
        for (var number = 2; number <= limit + 2; number++)
        {
            AddStream(fixture, number, RecoveryFixture.Wave((byte)number));
        }
        fixture.Commit();

        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MaxFilesPerDatabase = limit,
            MaxDegreeOfParallelism = 4,
            MinimumSize = reason == SkipReason.TooSmall ? 1024 : 0,
            MaximumSize = reason == SkipReason.TooLarge ? wave.Length : 0,
            MinimumCoverage = reason == SkipReason.MostlyMissing ? 0.5 : 0,
            RequireStreamHeader = reason == SkipReason.PlaceFileMissing,
            ScanOrphans = false,
        }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, string.Empty));

        Assert.Equal(limit, report.Items.Count);
        for (var number = 2; number < limit + 2; number++)
        {
            var key = new CacheKey(0x10000, (ulong)number << 16);
            var item = Assert.Single(report.Items, item => item.Key == key);
            Assert.Equal(RecoveryFixture.Wave((byte)number), File.ReadAllBytes(item.OutputPath!));
        }
        var firstSkip = Assert.Single(report.Skipped, item => item.Key == rejected);
        Assert.Equal(reason, firstSkip.Reason);
        if (reason == SkipReason.PlaceFileMissing)
        {
            Assert.Contains("the header slice is gone", firstSkip.Detail);
        }
        var beyondLimit = new CacheKey(0x10000, (ulong)(limit + 2) << 16);
        Assert.Equal(SkipReason.LimitReached, Assert.Single(report.Skipped, item => item.Key == beyondLimit).Reason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void PlainLimitCountsSuccessfulWritesAfterMissingAndDuplicateEntries(int threads)
    {
        using var fixture = new RecoveryFixture();
        for (var number = 1; number <= 5; number++)
        {
            fixture.Add("cache", new CacheKey(0x780804, (ulong)number), RecoveryFixture.Bitmap((byte)(number == 3 ? 2 : number)));
        }
        fixture.Commit();
        File.Delete(fixture.Place(new CacheKey(0x780804, 1)));

        var report = Extract(fixture, limit: 2, threads: threads, scanOrphans: false);

        Assert.Equal(new[] { 2UL, 4UL }, report.Items.Select(item => item.Key.Low).Order());
        Assert.Contains(report.Skipped, item => item.Key.Low == 1 && item.Reason == SkipReason.PlaceFileMissing);
        Assert.Contains(report.Skipped, item => item.Key.Low == 3 && item.Reason == SkipReason.Duplicate);
        Assert.Contains(report.Skipped, item => item.Key.Low == 5 && item.Reason == SkipReason.LimitReached);
    }

    [Fact]
    public void EntrySizeLimitSkipsTheValueWithoutDiscardingLaterRecords()
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1, size: 4096));
        fixture.Add("cache", new CacheKey(0x780804, 2), RecoveryFixture.Bitmap(2, size: 1024));
        fixture.Commit();

        var report = Extract(fixture, maxEntrySize: 1024, scanOrphans: false);

        Assert.Equal(2UL, Assert.Single(report.Items).Key.Low);
        Assert.Equal(SkipReason.TooLarge, Assert.Single(report.Skipped).Reason);
        Assert.Equal(2, Assert.Single(report.Databases).RecordsRead);
    }

    [Fact]
    public void IndexCanVerifyAPlaceInAGenerationWithoutABinlog()
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x780804, 1);
        var expected = RecoveryFixture.Bitmap(17);
        fixture.Add("cache", key, expected);
        fixture.Commit();
        var database = Path.Combine(fixture.Source, "user_data", "cache");
        var newerIndex = Path.Combine(database, "1");
        Directory.CreateDirectory(newerIndex);
        File.Move(Path.Combine(database, "0", "binlog"), Path.Combine(newerIndex, "binlog"));

        using var session = new RecoverySession(fixture.Source);
        Assert.Equal(expected, session.ReadPreviewBytes(Assert.Single(session.Scan().Items)));
        var recovered = Assert.Single(Extract(fixture).Items);
        Assert.Equal("binlog", recovered.Source);
        Assert.Equal(expected, File.ReadAllBytes(recovered.OutputPath!));
    }

    [Fact]
    public void LiveOnlyUsesTheMarkedDirectoryForBothIndexesAndOrphans()
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1));
        fixture.Commit();
        var orphan = fixture.WritePlace("cache", new PlaceId([3, 2, 3, 4, 5, 6, 7]), RecoveryFixture.Wave(3));
        var database = Path.Combine(fixture.Source, "user_data", "cache");
        var current = Path.Combine(database, "1", Path.GetRelativePath(Path.Combine(database, "0"), orphan));
        Directory.CreateDirectory(Path.GetDirectoryName(current)!);
        File.Move(orphan, current);
        File.WriteAllBytes(Path.Combine(database, "version"), [1, 0, 0, 0]);

        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, IncludeOldVersions = false });
        var report = engine.Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, string.Empty));

        Assert.Equal("orphan", Assert.Single(report.Items).Source);
        Assert.Equal(0, report.Counters.EntriesSeen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothModesAgreeOnTheCurrentGenerationWhenTheMarkerCannotSelectOne(bool staleMarker)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1));
        fixture.Commit();
        var database = Path.Combine(fixture.Source, "user_data", "cache");
        Directory.CreateDirectory(Path.Combine(database, "1"));
        if (staleMarker) { File.WriteAllBytes(Path.Combine(database, "version"), [9, 0, 0, 0]); }
        var cache = Assert.Single(CacheDatabaseLocator.Discover(fixture.Source));
        var key = LocalKeyLoader.Load(fixture.Source, string.Empty);

        var liveOnly = CacheIndexReader.Read(cache, key, includeOldVersions: false);
        var all = CacheIndexReader.Read(cache, key);

        Assert.Equal(0, liveOnly.LiveVersion);
        Assert.Equal(liveOnly.LiveVersion, all.LiveVersion);
        Assert.Equal(liveOnly.LiveEntryCount, all.LiveEntryCount);
        Assert.Equal(liveOnly.VersionDirectories[0], all.VersionDirectories[0]);
        Assert.Equal(2, all.VersionDirectories.Count);
    }

    [Fact]
    public void UnreadableNewerOrphanDoesNotHideAnOlderCopy()
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Wave(3);
        var older = fixture.WritePlace("cache", new PlaceId([3, 2, 3, 4, 5, 6, 7]), bytes);
        var database = Path.Combine(fixture.Source, "user_data", "cache");
        var newer = Path.Combine(database, "1", Path.GetRelativePath(Path.Combine(database, "0"), older));
        Directory.CreateDirectory(Path.GetDirectoryName(newer)!);
        File.WriteAllBytes(newer, "TDEF"u8.ToArray());

        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(Extract(fixture).Items).OutputPath!)[..bytes.Length]);
    }

    [Fact]
    public void OrphanScanFindsValuesInAGenerationWithoutABinlog()
    {
        using var fixture = new RecoveryFixture();
        fixture.WritePlace("cache", new PlaceId([1, 2, 3, 4, 5, 6, 7]), RecoveryFixture.Wave(1));
        var before = fixture.SourceHashes();

        var report = Extract(fixture);

        Assert.Equal("orphan", Assert.Single(report.Items).Source);
        Assert.Equal(1, report.Counters.OrphanCandidates);
        Assert.Equal(before.OrderBy(pair => pair.Key), fixture.SourceHashes().OrderBy(pair => pair.Key));
    }

    [Fact]
    public void OrphanScanCanReadAValueHeldOpenWithSharedWriteAccess()
    {
        using var fixture = new RecoveryFixture();
        var path = fixture.WritePlace("cache", new PlaceId([1, 2, 3, 4, 5, 6, 7]), RecoveryFixture.Wave(1));
        fixture.WriteBinlog("cache", BinlogBuilder.Header(trackEstimatedTime: false));
        using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        var report = Extract(fixture);

        Assert.Equal("orphan", Assert.Single(report.Items).Source);
    }

    [Fact]
    public void OrphanScanIgnoresUnrelatedFilesAndRecoversAValueWithLockedMagic()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Wave(4);
        var path = fixture.WritePlace("cache", new PlaceId([1, 2, 3, 4, 5, 6, 7]), bytes);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "000000000001"), "unrelated");
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        writer.Lock(0, 4);

        var report = Extract(fixture);

        Assert.Equal(1, report.Counters.OrphanCandidates);
        Assert.Empty(report.Skipped);
        Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(report.Items).OutputPath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelAfterPublishingCarriesTheCompletedFilesAndReportStatus(bool blockManifest)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1));
        AddStream(fixture, 2, RecoveryFixture.Wave(2));
        fixture.Commit();
        using var cancellation = new CancellationTokenSource();
        Directory.CreateDirectory(fixture.Output);
        File.WriteAllText(Path.Combine(fixture.Output, "previous-run.txt"), "previous run");
        var engine = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            ScanOrphans = false,
            WriteJsonManifest = true,
            Progress = new CallbackProgress(_ =>
            {
                if (blockManifest)
                {
                    var output = Assert.Single(Directory.GetDirectories(fixture.Output, "recovery-*"));
                    Directory.CreateDirectory(Path.Combine(output, "manifest.csv"));
                }
                cancellation.Cancel();
            }),
            CancellationToken = cancellation.Token,
        });

        var cancelled = Assert.Throws<ExtractionCancelledException>(() =>
            engine.Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, string.Empty)));

        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
        var run = Assert.Single(Directory.GetDirectories(fixture.Output, "recovery-*"));
        Assert.Equal(run, cancelled.Report.OutputDirectory);
        var written = Assert.Single(Directory.EnumerateFiles(run, "*.bmp", SearchOption.AllDirectories));
        Assert.Equal(written, Assert.Single(cancelled.Report.Items).OutputPath);
        if (blockManifest) { Assert.Equal("manifest.csv", Assert.Single(cancelled.Report.ReportFailures).FileName); }
        else
        {
            Assert.Empty(cancelled.Report.ReportFailures);
            Assert.Contains(Path.GetFileName(written), File.ReadAllText(Path.Combine(run, "manifest.csv")));
        }
        Assert.True(File.Exists(Path.Combine(run, "manifest.json")));
        Assert.Empty(Directory.EnumerateFiles(fixture.Output, "*.wav", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(fixture.Output, "*.tmp-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReusingAnEngineDoesNotInheritThePreviousRunsDigests(bool uppercaseSeed)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(1));
        fixture.Commit();
        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = false });
        var key = LocalKeyLoader.Load(fixture.Source, string.Empty);

        var handle = engine.Deduplicator;
        var first = engine.Run(fixture.Source, key);
        var second = engine.Run(fixture.Source, key);

        Assert.Single(first.Items);
        Assert.Single(second.Items);
        Assert.NotEqual(first.OutputDirectory, second.OutputDirectory);
        Assert.Equal(0, second.Counters.Duplicates);
        Assert.Same(handle, engine.Deduplicator);
        var digest = Assert.Single(first.Items).Sha256!;
        handle.Seed([uppercaseSeed ? digest.ToUpperInvariant() : digest]);
        Assert.Empty(engine.Run(fixture.Source, key).Items);
        Assert.Equal(1, handle.Duplicates);
    }

    private sealed class CallbackProgress(Action<ExtractionProgress> report) : IProgress<ExtractionProgress>
    {
        public void Report(ExtractionProgress value) => report(value);
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    public void FileLimitIsAppliedSeparatelyToEachDatabase(int limit, int expectedPerDatabase)
    {
        using var fixture = new RecoveryFixture();
        for (var n = 1; n <= 3; n++)
        {
            fixture.Add("cache", new CacheKey(0x780804, (ulong)n), RecoveryFixture.Bitmap((byte)n));
            AddStream(fixture, n, RecoveryFixture.Wave((byte)n));
        }
        fixture.Commit();

        var report = Extract(fixture, limit: limit, computeHashes: false);

        Assert.Equal(2 * expectedPerDatabase, report.Items.Count);
        Assert.Equal(2, report.Databases.Count);
        Assert.All(report.Items.GroupBy(item => item.Database), items => Assert.Equal(expectedPerDatabase, items.Count()));
        Assert.All(report.Items, item => Assert.Equal("binlog", item.Source));
    }

    [Fact]
    public void OrphansShareTheDatabaseFileLimit()
    {
        using var fixture = new RecoveryFixture();
        for (var n = 1; n <= 3; n++)
        {
            fixture.Add("cache", new CacheKey(0x780804, (ulong)n), RecoveryFixture.Bitmap((byte)n));
        }
        fixture.Commit();
        MakeOrphan(fixture, new CacheKey(0x780804, 2), 2);
        MakeOrphan(fixture, new CacheKey(0x780804, 3), 3);

        var report = Extract(fixture, limit: 2, computeHashes: false);

        Assert.Equal(2, report.Items.Count);
        Assert.Single(report.Items, item => item.Source == "binlog");
        Assert.Single(report.Items, item => item.Source == "orphan");
        Assert.Equal(1, Assert.Single(report.Databases).OrphanFilesRecovered);
        Assert.Contains(report.Skipped, item => item.Reason == SkipReason.LimitReached);
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("media_cache")]
    public void OrphanOnlyExtractionHonorsTheFileLimit(string database)
    {
        using var fixture = new RecoveryFixture();
        for (var n = 1; n <= 3; n++)
        {
            fixture.Add(database, new CacheKey(0x10000, (ulong)n << 16), RecoveryFixture.Wave((byte)n));
        }
        fixture.Commit();
        for (var n = 1; n <= 3; n++)
        {
            MakeOrphan(fixture, new CacheKey(0x10000, (ulong)n << 16), n);
        }

        var report = Extract(fixture, limit: 1, computeHashes: false);

        Assert.Equal("orphan", Assert.Single(report.Items).Source);
        Assert.Equal(1, Assert.Single(report.Databases).OrphanFilesRecovered);
        Assert.Equal(2, report.Skipped.Count(item => item.Reason == SkipReason.LimitReached && item.Key == default));
    }

    [Fact]
    public void DisablingOrphanScanKeepsIndexedOnlyBehavior()
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x780804, 1), RecoveryFixture.Bitmap(11));
        fixture.Add("cache", new CacheKey(0x780804, 2), RecoveryFixture.Bitmap(22));
        fixture.Commit();
        MakeOrphan(fixture, new CacheKey(0x780804, 2), 2);

        var report = Extract(fixture, scanOrphans: false);

        Assert.Equal("binlog", Assert.Single(report.Items).Source);
        Assert.Equal(0, report.Counters.OrphanCandidates);
    }

    private static ExtractionReport Extract(RecoveryFixture fixture, int limit = 0, int threads = 4,
        bool computeHashes = true, long minimumSize = 0, bool scanOrphans = true,
        long maximumSize = 0, int maxEntrySize = CacheRecordLayout.MaxEntrySize) =>
        new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MaxFilesPerDatabase = limit,
            MaxDegreeOfParallelism = threads,
            ComputeHashes = computeHashes,
            MinimumSize = minimumSize,
            MaximumSize = maximumSize,
            MaxEntrySize = maxEntrySize,
            ScanOrphans = scanOrphans,
        }).Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, string.Empty));

    private static void AddStream(RecoveryFixture fixture, int number, byte[] bytes)
    {
        var low = (ulong)number << 16;
        fixture.Add("media_cache", new CacheKey(0x10000, low), bytes);
    }

    private static string MakeOrphan(RecoveryFixture fixture, CacheKey key, int number)
    {
        var source = fixture.Place(key);
        var version = Path.GetDirectoryName(Path.GetDirectoryName(source)!)!;
        var destination = Path.Combine(version, "FE", number.ToString("X12"));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Move(source, destination);
        return destination;
    }
}
