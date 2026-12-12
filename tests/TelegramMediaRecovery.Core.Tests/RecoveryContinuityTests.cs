using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TelegramMediaRecovery.Core.Browsing;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class RecoveryContinuityTests
{
    [Theory]
    [InlineData("cache", false)]
    [InlineData("cache", true)]
    [InlineData("media_cache", false)]
    [InlineData("media_cache", true)]
    public void RelocatedVerifiedCopyKeepsItsLogicalSizeAndPhysicalProvenance(string database, bool currentExists)
    {
        using var fixture = new RecoveryFixture();
        var data = database == "cache" ? RecoveryFixture.Bitmap(68) : RecoveryFixture.Wave(68);
        var key = new CacheKey(0x10000, 0x10000);
        var oldPlace = PlaceId.FromHex("01020304050607");
        var livePlace = PlaceId.FromHex("02020304050607");
        var root = Path.Combine(fixture.Source, "user_data", database);
        fixture.WriteBinlog(database, Index(key, data, livePlace));
        if (currentExists)
        {
            var changed = data.ToArray();
            changed[^1]++;
            fixture.WritePlace(database, livePlace, changed);
        }
        Directory.Move(Path.Combine(root, "0"), Path.Combine(root, "1"));
        File.WriteAllBytes(Path.Combine(root, "version"), [1, 0, 0, 0]);
        fixture.WriteBinlog(database, Index(key, data, oldPlace));
        fixture.WritePlace(database, oldPlace, data);

        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal(data, session.ReadPreviewBytes(item));
        var desktop = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        var cli = Assert.Single(new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output })
            .Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, "")).Items);
        foreach (var saved in new[] { desktop, cli })
        {
            Assert.Equal("user_data", saved.Account);
            Assert.Equal(database, saved.Database);
            Assert.Equal("binlog", saved.Source);
            Assert.Equal(key, saved.Key);
            Assert.Equal(oldPlace.ToRelativePath(), saved.Place);
            Assert.Equal(0, saved.Version);
            Assert.Equal(data.Length, saved.StoredSize);
            Assert.Equal(data.Length, saved.Size);
            var coverage = Assert.IsType<RecoveryCoverage>(saved.CoverageEvidence);
            Assert.Equal(new RecoveryByteRange(0, data.Length), Assert.Single(coverage.CachedRanges));
            Assert.Empty(coverage.MissingRanges);
            Assert.Equal(data, File.ReadAllBytes(saved.OutputPath!));
        }
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("media_cache")]
    public void FailedAlternateCopyIsNamedInBatchAndSelectedReports(string database)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x10000);
        var primary = PlaceId.FromHex("01020304050607");
        var alternate = PlaceId.FromHex("02020304050607");
        var data = database == "cache" ? RecoveryFixture.Bitmap(68) : RecoveryFixture.Wave(68);
        var root = Path.Combine(fixture.Source, "user_data", database);
        fixture.WriteBinlog(database, Index(key, data, primary));
        fixture.WritePlace(database, primary, data);
        Directory.Move(Path.Combine(root, "0"), Path.Combine(root, "1"));
        File.WriteAllBytes(Path.Combine(root, "version"), [1, 0, 0, 0]);
        fixture.WriteBinlog(database, Index(key, data, alternate));
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        File.Delete(Path.Combine(root, "1", primary.ToRelativePath()));
        data[^1]++;
        fixture.WritePlace(database, alternate, data);

        var batch = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, WriteJsonManifest = true })
            .RunWithPasscode(fixture.Source, "");
        var selected = session.Export([item], fixture.Output).Report;
        foreach (var report in new[] { batch, selected })
        {
            Assert.Empty(report.Items);
            var skip = Assert.Single(report.Skipped);
            Assert.Equal(SkipReason.ChecksumMismatch, skip.Reason);
            Assert.Equal(alternate.ToRelativePath(), skip.Place);
            var csv = File.ReadAllLines(Path.Combine(report.OutputDirectory, "skipped.csv"));
            var column = Array.IndexOf(csv[0].Split(','), "place");
            Assert.Equal(skip.Place, Reporting.JsonManifestWriter.SplitCsvLine(csv[1])[column]);
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
            Assert.Equal(skip.Place, Assert.Single(json.RootElement.GetProperty("Skipped").EnumerateArray()).GetProperty("Place").GetString());
        }
    }

    [Theory]
    [InlineData(SkipReason.PlaceFileMissing)]
    [InlineData(SkipReason.ChecksumMismatch)]
    public void PreviewAndExportFollowAVerifiedCopyAcrossIndexRewrites(SkipReason temporaryFailure)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(1, 1);
        var bytes = RecoveryFixture.Bitmap(68);
        fixture.Add("cache", key, bytes);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);

        var firstPlace = PlaceId.FromHex("02020304050607");
        var relocatedPath = fixture.WritePlace("cache", firstPlace, bytes);
        fixture.WriteBinlog("cache", Index(key, bytes, firstPlace));
        File.Delete(fixture.Place(key));
        Assert.Equal(bytes, session.ReadPreviewBytes(item));

        // The most recent index can be temporarily unavailable while the verified place survives.
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        Assert.Equal(bytes, session.ReadPreviewBytes(item));

        if (temporaryFailure == SkipReason.PlaceFileMissing) { File.Delete(relocatedPath); }
        else { fixture.WritePlace("cache", firstPlace, RecoveryFixture.Bitmap(69)); }
        var failed = session.Export([item], fixture.Output).Report;
        Assert.Empty(failed.Items);
        Assert.Equal(temporaryFailure, Assert.Single(failed.Skipped).Reason);

        fixture.WritePlace("cache", firstPlace, bytes);
        Assert.Equal(bytes, session.ReadPreviewBytes(item));
        var retained = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(firstPlace.ToRelativePath(), retained.Place);
        Assert.Equal(bytes, File.ReadAllBytes(retained.OutputPath!));

        var secondPlace = PlaceId.FromHex("03020304050607");
        fixture.WritePlace("cache", firstPlace, RecoveryFixture.Bitmap(69));
        fixture.WritePlace("cache", secondPlace, bytes);
        fixture.WriteBinlog("cache", Index(key, bytes, secondPlace));
        var relocated = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(secondPlace.ToRelativePath(), relocated.Place);
        Assert.Equal(bytes, File.ReadAllBytes(relocated.OutputPath!));
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        Assert.Equal(bytes, session.ReadPreviewBytes(item));
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("media_cache")]
    public void ARememberedPlaceSurvivesGenerationRotationWithoutALiveIndexEntry(string database)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x10000);
        var bytes = database == "cache" ? RecoveryFixture.Bitmap(42) : RecoveryFixture.Wave(42);
        fixture.Add(database, key, bytes);
        fixture.Commit();
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);

        var place = PlaceId.FromHex("02020304050607");
        var relocated = fixture.WritePlace(database, place, bytes);
        fixture.WriteBinlog(database, Index(key, bytes, place));
        File.Delete(fixture.Place(key));
        Assert.Equal(bytes, session.ReadPreviewBytes(item));

        fixture.WriteBinlog(database, BinlogBuilder.Header(false));
        var rotated = Path.Combine(fixture.Source, "user_data", database, "1", place.ToRelativePath());
        Directory.CreateDirectory(Path.GetDirectoryName(rotated)!);
        File.Move(relocated, rotated);
        var saved = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(1, saved.Version);
        Assert.Equal(place.ToRelativePath(), saved.Place);
        Assert.Equal(bytes, File.ReadAllBytes(saved.OutputPath!));

        bytes[^1]++;
        File.Move(fixture.WritePlace(database, place, bytes), rotated, overwrite: true);
        var failed = session.Export([item], fixture.Output).Report;
        Assert.Empty(failed.Items);
        Assert.Equal(SkipReason.ChecksumMismatch, Assert.Single(failed.Skipped).Reason);
    }

    [Fact]
    public void AnOlderDifferentDigestCannotSubstituteForTheCurrentValue()
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(1, 1);
        var oldPlace = PlaceId.FromHex("01020304050607");
        var currentPlace = PlaceId.FromHex("02020304050607");
        var older = RecoveryFixture.Bitmap(1);
        var current = RecoveryFixture.Bitmap(2);
        var root = Path.Combine(fixture.Source, "user_data", "cache");
        fixture.WriteBinlog("cache", Index(key, current, currentPlace));
        Directory.Move(Path.Combine(root, "0"), Path.Combine(root, "1"));
        fixture.WriteBinlog("cache", Index(key, older, oldPlace));
        fixture.WritePlace("cache", oldPlace, older);
        File.WriteAllBytes(Path.Combine(root, "version"), [1, 0, 0, 0]);

        using var session = new RecoverySession(fixture.Source);
        Assert.Empty(session.Scan().Items);
        var export = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = false })
            .Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));
        Assert.Empty(export.Items);
    }

    [Fact]
    public void RestoredStreamUsesTheVerifiedFormatForPreviewPathAndExport()
    {
        using var fixture = new RecoveryFixture();
        using var compressed = new MemoryStream();
        using (var zip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zip.Write("""{"v":"5.7.0","w":64,"h":64,"fr":30,"ip":0,"op":30,"layers":[]}"""u8);
        }
        var bytes = compressed.ToArray();
        var body = new CacheKey(0x10000, 0x10001);
        fixture.Add("media_cache", new CacheKey(body.High, body.Low - 1), bytes[..10]);
        fixture.Add("media_cache", body, bytes);
        fixture.Commit();
        var path = fixture.Place(body);
        var waiting = Path.Combine(fixture.Root, "waiting");
        File.Move(path, waiting);
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal("gz", item.Format.Extension);
        File.Move(waiting, path);

        using var preview = session.CreatePreview(item);
        var row = Assert.Single(session.Export([item], fixture.Output).Report.Items);
        Assert.Equal(".tgs", Path.GetExtension(preview.Path));
        Assert.Equal(bytes, File.ReadAllBytes(preview.Path));
        Assert.Equal("tgs", row.Format.Extension);
        Assert.Equal(MediaKind.Animation, row.Format.Kind);
        Assert.Equal("animations", Path.GetFileName(Path.GetDirectoryName(row.OutputPath)));
        Assert.Equal(".tgs", Path.GetExtension(row.OutputPath));
        Assert.Equal(bytes, File.ReadAllBytes(row.OutputPath!));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ResumeUsesSurvivingPublishedContentFromEarlierRuns(bool csv, bool json)
    {
        using var fixture = new RecoveryFixture();
        var data = RecoveryFixture.Bitmap(11);
        fixture.Add("cache", new CacheKey(1, 1), data);
        fixture.Commit();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        ExtractionReport Run(bool resume, bool hashes = true) => new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            Resume = resume,
            WriteManifest = csv,
            WriteJsonManifest = json,
            ComputeHashes = hashes,
        }).Run(fixture.Source, key);
        var first = Assert.Single(Run(false).Items);
        var second = Run(true, hashes: false);
        Assert.Empty(second.Items);
        Assert.Equal(SkipReason.AlreadyExtracted, Assert.Single(second.Skipped).Reason);
        File.WriteAllBytes(first.OutputPath!, RecoveryFixture.Bitmap(12));
        var replaced = Assert.Single(Run(true).Items);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), replaced.Sha256);
        Assert.Empty(Run(true).Items);
        File.Delete(replaced.OutputPath!);
        Assert.Equal(data, File.ReadAllBytes(Assert.Single(Run(true).Items).OutputPath!));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ResumePublishesNewlyVerifiedBytesEvenWhenTheDigestIsUnchanged(bool csv, bool recordHash)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x10000);
        fixture.Add("media_cache", key, RecoveryFixture.WaveWithGap(0, 1024));
        fixture.Commit(trackEstimatedTime: false);
        using var session = new RecoverySession(fixture.Source);
        var selected = Assert.Single(session.Scan().Items);
        var first = session.Export([selected], fixture.Output).Report;
        var partial = Assert.Single(first.Items);
        Assert.True(partial.IsPartial);
        Assert.Contains(".partial.", partial.OutputPath);
        var complete = RecoveryFixture.Wave(0);
        Assert.Equal(complete, File.ReadAllBytes(partial.OutputPath!));

        var manifest = Path.Combine(first.OutputDirectory, csv ? "manifest.csv" : "manifest.json");
        File.Delete(Path.Combine(first.OutputDirectory, csv ? "manifest.json" : "manifest.csv"));
        if (!recordHash)
        {
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(partial.Sha256!, "", StringComparison.Ordinal));
        }

        ExtractionReport Resume(double minimumCoverage) => new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            Resume = true,
            ScanOrphans = false,
            MinimumCoverage = minimumCoverage,
            WriteManifest = csv,
            WriteJsonManifest = !csv,
        }).RunWithPasscode(fixture.Source, "");

        var unchanged = Resume(0);
        Assert.Empty(unchanged.Items);
        Assert.Equal(SkipReason.AlreadyExtracted, Assert.Single(unchanged.Skipped).Reason);

        var place = PlaceId.FromHex("01020304050607");
        fixture.WritePlace("media_cache", place, complete);
        fixture.WriteBinlog("media_cache", Index(key, complete, place));
        var improved = Assert.Single(Resume(1).Items);
        Assert.False(improved.IsPartial);
        Assert.Equal(partial.Sha256, improved.Sha256);
        Assert.Equal(new RecoveryByteRange(0, complete.Length), Assert.Single(improved.CoverageEvidence!.CachedRanges));
        Assert.True(File.Exists(partial.OutputPath));

        var repeated = Resume(1);
        Assert.Empty(repeated.Items);
        Assert.Equal(SkipReason.AlreadyExtracted, Assert.Single(repeated.Skipped).Reason);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"unknown\"")]
    [InlineData("2")]
    public void AnInvalidJsonPartialFlagCannotSuppressRecoveryOfThatFile(string flag)
    {
        using var fixture = new RecoveryFixture();
        var first = RecoveryFixture.Bitmap(7);
        var second = RecoveryFixture.Bitmap(8);
        fixture.Add("cache", new CacheKey(1, 1), first);
        fixture.Add("cache", new CacheKey(1, 2), second);
        fixture.Commit();
        Directory.CreateDirectory(fixture.Output);
        File.WriteAllBytes(Path.Combine(fixture.Output, "first.bmp"), first);
        File.WriteAllBytes(Path.Combine(fixture.Output, "second.bmp"), second);
        File.WriteAllText(Path.Combine(fixture.Output, "manifest.json"), $$"""
            {"Files":[
              {"Output":"first.bmp","Size":{{first.Length}},"Partial":{{flag}}},
              {"Output":"second.bmp","Size":{{second.Length}}}
            ]}
            """);

        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, Resume = true });
        var report = engine.RunWithPasscode(fixture.Source, "");
        Assert.Equal(new CacheKey(1, 1), Assert.Single(report.Items).Key);
        Assert.Equal(SkipReason.AlreadyExtracted, Assert.Single(report.Skipped).Reason);
    }

    [Theory]
    [InlineData("\"first line, \"\"quoted\"\"\r\nsecond line\",1")]
    [InlineData("\"unfinished")]
    [InlineData("interrupted")]
    [InlineData("interrupted,")]
    [InlineData("corrupt,?")]
    [InlineData("corrupt,0\"\"")]
    [InlineData("corrupt,\"\"0")]
    public void ResumeDoesNotTreatAnInterruptedOrMultilinePartialRowAsComplete(string rowEnd)
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Wave(0);
        fixture.Add("media_cache", new CacheKey(1, 0), bytes);
        fixture.Commit();
        Directory.CreateDirectory(fixture.Output);
        // A previous gap filled with zeros can be byte-identical to a fully verified silent WAV.
        File.WriteAllBytes(Path.Combine(fixture.Output, "prior.wav"), bytes);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var manifest = Path.Combine(fixture.Output, "manifest.csv");
        File.WriteAllText(manifest, $"output,sha256,note,partial\r\nprior.wav,{digest},{rowEnd}");

        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, Resume = true });
        var report = engine.RunWithPasscode(fixture.Source, "");
        Assert.False(Assert.Single(report.Items).IsPartial);
        Assert.Empty(report.Skipped);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ResumeRecognizesBothPartialNameConventionsInLegacyManifests(bool json, bool desktop)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x10000);
        var complete = RecoveryFixture.Wave(0);
        fixture.Add("media_cache", key, complete);
        fixture.Commit();

        var directory = Directory.CreateDirectory(fixture.Output).FullName;
        var output = desktop ? "000001.partial.wav" : "000001.wav.partial";
        // A zero-filled gap can have exactly the same digest as the original silence.
        File.WriteAllBytes(Path.Combine(directory, output), complete);
        var digest = Convert.ToHexStringLower(SHA256.HashData(complete));
        if (json)
        {
            var row = new { Output = output, Size = complete.Length, Sha256 = digest };
            File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(new { Files = new[] { row } }));
        }
        else
        {
            File.WriteAllLines(Path.Combine(directory, "manifest.csv"),
                ["output,size,sha256", FormattableString.Invariant($"{output},{complete.Length},{digest}")]);
        }

        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, Resume = true, MinimumCoverage = 1 });
        var verified = Assert.Single(engine.RunWithPasscode(fixture.Source, "").Items);
        Assert.False(verified.IsPartial);
        Assert.Equal(digest, verified.Sha256);
        Assert.Equal(SkipReason.AlreadyExtracted, Assert.Single(engine.RunWithPasscode(fixture.Source, "").Skipped).Reason);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DamagedRowRequiresIndependentCoverageBeforeReusingTheSameOutput(bool damagedCsv, bool otherHasRanges)
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Wave(0);
        fixture.Add("media_cache", new CacheKey(1, 0), bytes);
        fixture.Commit();
        Directory.CreateDirectory(fixture.Output);
        File.WriteAllBytes(Path.Combine(fixture.Output, "prior.wav"), bytes);
        // Legacy size-only evidence cannot distinguish silence from a zero-filled gap.
        var length = bytes.Length;
        var csv = damagedCsv ? $"output,size,partial,note\nprior.wav,{length},1"
            : otherHasRanges ? $"output,size,cached_ranges\nprior.wav,{length},0:{length}"
            : $"output,size\nprior.wav,{length}";
        var jsonRow = !damagedCsv ? $$"""{"Output":"prior.wav","Size":{{length}},"Partial":null,"Coverage":0.5}"""
            : otherHasRanges ? $$"""{"Output":"prior.wav","Size":{{length}},"CachedRanges":[{"Offset":0,"Length":{{length}}}]}"""
            : $$"""{"Output":"prior.wav","Size":{{length}}}""";
        File.WriteAllText(Path.Combine(fixture.Output, "manifest.csv"), csv);
        File.WriteAllText(Path.Combine(fixture.Output, "manifest.json"), $$"""{"Files":[{{jsonRow}}]}""");

        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, Resume = true });
        var report = engine.RunWithPasscode(fixture.Source, "");
        if (otherHasRanges)
        {
            Assert.Equal(SkipReason.AlreadyExtracted, Assert.Single(report.Skipped).Reason);
            Assert.Empty(report.Items);
        }
        else
        {
            Assert.False(Assert.Single(report.Items).IsPartial);
            Assert.Empty(report.Skipped);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResumeHonorsHistoricalGapEvidenceEvenWhenTheFileNameHasNoMarker(bool jsonHasEvidence)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10000, 0x10000);
        fixture.Add("media_cache", key, RecoveryFixture.WaveWithGap(0, 1024));
        fixture.Commit(trackEstimatedTime: false);
        var first = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            ScanOrphans = false,
            ComputeHashes = false,
            MarkPartialFiles = false,
            WriteJsonManifest = jsonHasEvidence,
        }).RunWithPasscode(fixture.Source, "");
        var partial = Assert.Single(first.Items);
        Assert.True(partial.IsPartial);
        Assert.DoesNotContain(".partial.", partial.RelativePath);

        var legacyRow = FormattableString.Invariant($"{partial.RelativePath},{partial.Size}");
        File.WriteAllLines(Path.Combine(first.OutputDirectory, "manifest.csv"),
            jsonHasEvidence ? ["output,size", legacyRow] : ["output,size,partial", legacyRow + ",1"]);

        var complete = RecoveryFixture.Wave(0);
        var place = PlaceId.FromHex("01020304050607");
        fixture.WritePlace("media_cache", place, complete);
        fixture.WriteBinlog("media_cache", Index(key, complete, place));

        var resumed = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            ScanOrphans = false,
            Resume = true,
            MinimumCoverage = 1,
        }).RunWithPasscode(fixture.Source, "");
        var verified = Assert.Single(resumed.Items);
        Assert.False(verified.IsPartial);
        Assert.Equal(complete, File.ReadAllBytes(verified.OutputPath!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BatchDeduplicationKeepsTheStrongerRecoveryInEitherOrder(bool partialFirst)
    {
        using var fixture = new RecoveryFixture();
        var first = new CacheKey(0x10000, 0x10000);
        var second = new CacheKey(0x10000, 0x20000);
        var partial = RecoveryFixture.WaveWithGap(0, 1024);
        var complete = RecoveryFixture.Wave(0);
        fixture.Add("media_cache", first, partialFirst ? partial : complete);
        fixture.Add("media_cache", second, partialFirst ? complete : partial);
        fixture.Commit(trackEstimatedTime: false);

        var engine = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MaxDegreeOfParallelism = 1,
            ScanOrphans = false,
        });
        var report = engine.RunWithPasscode(fixture.Source, "");
        var verified = Assert.Single(report.Items, item => !item.IsPartial);
        Assert.Equal(partialFirst ? second : first, verified.Key);
        Assert.Equal(complete, File.ReadAllBytes(verified.OutputPath!));
        Assert.Equal(1, engine.Deduplicator.Unique);
        if (partialFirst)
        {
            Assert.Equal(verified.Sha256, Assert.Single(report.Items, item => item.IsPartial).Sha256);
            Assert.Empty(report.Skipped);
        }
        else
        {
            Assert.Equal(SkipReason.Duplicate, Assert.Single(report.Skipped).Reason);
        }
    }

    [Fact]
    public void BatchDeduplicationRetainsDifferentVerifiedRangesWithTheSameCoverage()
    {
        using var fixture = new RecoveryFixture();
        var first = new CacheKey(0x10000, 0x10000);
        var second = new CacheKey(0x10000, 0x20000);
        var repeated = new CacheKey(0x10000, 0x30000);
        fixture.Add("media_cache", first, RecoveryFixture.WaveWithGap(0, 1024, split: 4096));
        fixture.Add("media_cache", second, RecoveryFixture.WaveWithGap(0, 1024));
        fixture.Add("media_cache", repeated, RecoveryFixture.WaveWithGap(0, 1024, split: 4096));
        fixture.Commit(trackEstimatedTime: false);

        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            MaxDegreeOfParallelism = 1,
            ScanOrphans = false,
        }).RunWithPasscode(fixture.Source, "");
        Assert.Collection(report.Items.OrderBy(item => item.Key),
            item => Assert.Equal(new RecoveryByteRange(4096, 1024), Assert.Single(item.CoverageEvidence!.MissingRanges)),
            item => Assert.Equal(new RecoveryByteRange(8192, 1024), Assert.Single(item.CoverageEvidence!.MissingRanges)));
        Assert.Equal(report.Items[0].Sha256, report.Items[1].Sha256);
        Assert.Equal(report.Items[0].Coverage, report.Items[1].Coverage);
        var skipped = Assert.Single(report.Skipped);
        Assert.Equal(repeated, skipped.Key);
        Assert.Equal(SkipReason.Duplicate, skipped.Reason);
    }

    [Fact]
    public void HashlessResumeKeepsNewDuplicatesAndCanReuseItsOwnManifest()
    {
        using var fixture = new RecoveryFixture();
        var data = RecoveryFixture.Bitmap(31);
        fixture.Add("cache", new CacheKey(1, 1), data);
        fixture.Add("cache", new CacheKey(1, 2), data);
        fixture.Commit();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, Resume = true, ComputeHashes = false });
        var first = engine.Run(fixture.Source, key);
        Assert.Equal(2, first.Items.Count);
        Assert.All(first.Items, item => Assert.Null(item.Sha256));
        var resumed = engine.Run(fixture.Source, key);
        Assert.Empty(resumed.Items);
        Assert.Equal(2, resumed.Counters.Skipped[SkipReason.AlreadyExtracted]);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void ResumeUsesJsonToFillInMissingCsvRecords(int survivingRows, bool computeHashes)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(1, 1), RecoveryFixture.Bitmap(11));
        fixture.Add("cache", new CacheKey(1, 2), RecoveryFixture.Bitmap(22));
        fixture.Commit();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        ExtractionReport Run(bool resume) => new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            ScanOrphans = false,
            Resume = resume,
            ComputeHashes = computeHashes,
            WriteJsonManifest = true,
        }).Run(fixture.Source, key);

        var prior = Run(false);
        Assert.Equal(2, prior.Items.Count);
        var csv = Path.Combine(prior.OutputDirectory, "manifest.csv");
        File.WriteAllLines(csv, File.ReadAllLines(csv).Take(survivingRows + 1));

        var resumed = Run(true);
        Assert.Empty(resumed.Items);
        Assert.Equal(2, resumed.Counters.Skipped[SkipReason.AlreadyExtracted]);
    }

    [Theory]
    [InlineData("""{"Output":"\uD800"}""", "")]
    [InlineData("""{"Output":"unused.bmp","Sha256":"\uD800"}""", "")]
    [InlineData("""{"Outpu\uD800":"unused.bmp"}""", "")]
    [InlineData("""{"Output":"unused.bmp","Siz\uD800":70}""", "")]
    [InlineData("", ""","File\uD800":0""")]
    public void UndecodableJsonDoesNotDiscardOtherwiseValidHistory(string damagedRow, string extraRootProperty)
    {
        using var fixture = new RecoveryFixture();
        var first = new CacheKey(1, 1);
        var second = new CacheKey(1, 2);
        var fresh = new CacheKey(1, 3);
        fixture.Add("cache", first, RecoveryFixture.Bitmap(11));
        fixture.Add("cache", second, RecoveryFixture.Bitmap(22));
        fixture.Commit();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        ExtractionReport Run(bool resume) => new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            ScanOrphans = false,
            Resume = resume,
            WriteJsonManifest = true,
        }).Run(fixture.Source, key);

        var prior = Run(false);
        var csv = Path.Combine(prior.OutputDirectory, "manifest.csv");
        File.WriteAllLines(csv, File.ReadAllLines(csv).Take(2));
        var json = Path.Combine(prior.OutputDirectory, "manifest.json");
        using var document = JsonDocument.Parse(File.ReadAllText(json));
        var validRows = document.RootElement.GetProperty("Files").EnumerateArray().Select(row => row.GetRawText());
        var rows = damagedRow.Length > 0 ? validRows.Prepend(damagedRow) : validRows;
        File.WriteAllText(json, "{\"Files\":[" + string.Join(',', rows) + "]" + extraRootProperty + "}");
        fixture.Add("cache", fresh, RecoveryFixture.Bitmap(33));
        fixture.Commit();

        var resumed = Run(true);
        Assert.Equal(fresh, Assert.Single(resumed.Items).Key);
        Assert.Equal(2, resumed.Counters.Skipped[SkipReason.AlreadyExtracted]);
    }

    private static byte[] Index(CacheKey key, byte[] data, PlaceId place) =>
        [.. BinlogBuilder.Header(false), .. BinlogBuilder.CompactStore(key, data.Length, XxHash32.Compute(data), place, withTime: false)];
}
