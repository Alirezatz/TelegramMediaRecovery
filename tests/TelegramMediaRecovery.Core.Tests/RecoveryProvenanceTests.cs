using System.Globalization;
using System.Text.Json;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Reporting;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class RecoveryProvenanceTests
{
    [Theory]
    [InlineData("coverage", "NaN", "Coverage", "1e999")]
    [InlineData("coverage", "1.1", "Coverage", "-1")]
    [InlineData("minimum_expected_size", "unknown", "MinimumExpectedSize", "-1")]
    [InlineData("tail_layout_uncertain", "?", "TailLayoutUncertain", "2")]
    [InlineData("original_length_unknown", "?", "OriginalLengthUnknown", "\"false\"")]
    [InlineData("inspection_limited", "?", "InspectionLimited", "\"true\"")]
    public void InvalidRecoveryEvidenceCannotBecomeADigestOnlyMatch(string csvField, string csvValue, string jsonField, string jsonValue)
    {
        using var fixture = new RecoveryFixture();
        File.WriteAllText(Path.Combine(fixture.Root, "manifest.csv"),
            $"output,size,{csvField}\nfirst.wav,8,{csvValue}");
        File.WriteAllText(Path.Combine(fixture.Root, "manifest.json"),
            $$"""{"Files":[{"Output":"second.wav","Size":8,"{{jsonField}}":{{jsonValue}}}]}""");
        byte[] bytes = [1, 2, 3, 4, 0, 0, 0, 0];
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var required = new RecoveryEvidence(bytes.Length, [new(0, bytes.Length)], false, false, false, false);
        var history = PreviousExports.Read(fixture.Root, Path.Combine(fixture.Root, "new"), null, default);
        foreach (var file in new[] { "first.wav", "second.wav" })
        {
            var path = Path.Combine(fixture.Root, file);
            File.WriteAllBytes(path, bytes);
            Assert.False(history.ContainsVerified(hash, bytes.Length, required), file);
            File.Delete(path);
        }
    }

    [Fact]
    public void CsvReadersKeepMultilineFieldsTogetherAndDiscardAnInterruptedFinalRow()
    {
        using var fixture = new RecoveryFixture();
        var csv = Path.Combine(fixture.Root, "manifest.csv");
        var hash = new string('a', 64);
        var damagedHash = new string('b', 64);
        File.WriteAllText(csv, "note,output,sha256,partial\r\n"
            + $"\"line one\r\nline \"\"two\"\"\",\"a,b.wav\",{hash},0\r\n"
            + $"other,unfinished.wav,{damagedHash},\"0");

        Assert.Equal([hash], JsonManifestWriter.ReadHashes(csv));
        var file = Assert.Single(PreviousExportManifest.ReadCsv(fixture.Root, default));
        Assert.Equal("a,b.wav", file.Path);
        Assert.Equal(hash, file.Digest);
    }

    [Fact]
    public void ManifestHashesFollowTheColumnInTheInputHeader()
    {
        using var fixture = new RecoveryFixture();
        var manifest = Path.Combine(fixture.Root, "manifest.csv");
        var hash = new string('c', 64);
        File.WriteAllLines(manifest, ["output,sha256", $"\"archive, 1.bmp\",{hash}"]);
        Assert.Equal(new[] { hash }, JsonManifestWriter.ReadHashes(manifest));
        File.WriteAllLines(manifest, ["output,size", "file.bmp,70"]);
        Assert.Empty(JsonManifestWriter.ReadHashes(manifest));
    }

    [Theory]
    [InlineData("news", "user_news")]
    [InlineData("news0", "user_news0")]
    [InlineData("news1", "user_news1#2")]
    [InlineData("data0", "user_data0")]
    [InlineData("data1", "user_data1#2")]
    [InlineData("datas", "user_datas")]
    public void BareModernKeyUsesTheOnlyMatchingAccount(string profile, string account)
    {
        using var fixture = new RecoveryFixture();
        var value = RecoveryFixture.Bitmap(40);
        fixture.Add("cache", new CacheKey(1, 2), value);
        fixture.Commit();
        var expected = LocalKeyLoader.Load(fixture.Source, "");
        if (profile != "datas") { File.Move(Path.Combine(fixture.Source, "key_datas"), Path.Combine(fixture.Source, $"key_{profile}")); }
        Directory.Move(Path.Combine(fixture.Source, "user_data"), Path.Combine(fixture.Source, account));
        var before = fixture.SourceHashes();

        Assert.Equal(expected.ToArray(), LocalKeyLoader.LoadProfile(fixture.Source, profile, "").ToArray());
        Assert.Throws<InvalidDataException>(() => LocalKeyLoader.LoadProfile(fixture.Source, "new", ""));
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal(account, item.Account);
        Assert.Equal(value, session.ReadPreviewBytes(item));
        Assert.Equal(before.OrderBy(x => x.Key), fixture.SourceHashes().OrderBy(x => x.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALockedBareKeyReportsPasscodeFailureOnlyForItsProfile(bool hasNumberedSlot)
    {
        const string passcode = "fixture passcode";
        using var fixture = new RecoveryFixture(passcode);
        var bareKey = LocalKeyLoader.Load(fixture.Source, passcode);
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        File.Move(Path.Combine(fixture.Source, "key_datas"), Path.Combine(fixture.Source, "key_news"));
        Directory.Move(Path.Combine(fixture.Source, "user_data"), Path.Combine(fixture.Source, "user_news"));

        if (hasNumberedSlot)
        {
            var slotKey = new LocalKey(new byte[LocalKey.LegacyKeySize]);
            using var numbered = new RecoveryFixture(key: slotKey);
            File.Copy(Path.Combine(numbered.Source, "key_datas"), Path.Combine(fixture.Source, "key_new0"));
            Assert.Equal(slotKey.ToArray(), LocalKeyLoader.LoadProfile(fixture.Source, "new", "").ToArray());
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => LocalKeyLoader.LoadProfile(fixture.Source, "new", ""));
        }
        Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => LocalKeyLoader.LoadProfile(fixture.Source, "news", ""));
        Assert.Equal(bareKey.ToArray(), LocalKeyLoader.LoadProfile(fixture.Source, "news", passcode).ToArray());
    }

    [Theory]
    [InlineData("new", "")]
    [InlineData("new", "fixture passcode")]
    [InlineData("data", "fixture passcode")]
    public void TwoVerifiedBareNamesRequireAnExplicitProfile(string slot, string passcode)
    {
        using var fixture = new RecoveryFixture(passcode);
        using var other = new RecoveryFixture(key: new LocalKey(new byte[LocalKey.LegacyKeySize]));
        fixture.Add("cache", new CacheKey(1, 2), RecoveryFixture.Bitmap(40));
        other.Add("cache", new CacheKey(1, 3), RecoveryFixture.Bitmap(41));
        fixture.Commit();
        other.Commit();
        var safe = slot + "s";
        var numbered = slot + "0";
        if (slot != "data") { File.Move(Path.Combine(fixture.Source, "key_datas"), Path.Combine(fixture.Source, $"key_{safe}")); }
        Directory.Move(Path.Combine(fixture.Source, "user_data"), Path.Combine(fixture.Source, $"user_{safe}"));
        File.Copy(Path.Combine(other.Source, "key_datas"), Path.Combine(fixture.Source, $"key_{numbered}"));
        Directory.Move(Path.Combine(other.Source, "user_data"), Path.Combine(fixture.Source, $"user_{numbered}"));

        Assert.NotEqual(LocalKeyLoader.LoadProfile(fixture.Source, safe, passcode).ToArray(),
            LocalKeyLoader.LoadProfile(fixture.Source, numbered, "").ToArray());
        Assert.Throws<InvalidDataException>(() => LocalKeyLoader.Load(fixture.Source, passcode));
        using var session = new RecoverySession(fixture.Source, passcode);
        Assert.Equal(new[] { $"user_{numbered}", $"user_{safe}" }, session.Scan().Items.Select(item => item.Account));
    }

    [Fact]
    public void AStandardSlotKeepsItsOwnerEvenWhenBothAccountIndexesAcceptTheKey()
    {
        using var fixture = new RecoveryFixture();
        using var other = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(1, 2), RecoveryFixture.Bitmap(40));
        other.Add("cache", new CacheKey(1, 3), RecoveryFixture.Bitmap(41));
        fixture.Commit();
        other.Commit();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        File.Move(Path.Combine(fixture.Source, "key_datas"), Path.Combine(fixture.Source, "key_news"));
        Directory.Move(Path.Combine(fixture.Source, "user_data"), Path.Combine(fixture.Source, "user_new"));
        Directory.Move(Path.Combine(other.Source, "user_data"), Path.Combine(fixture.Source, "user_news"));

        Assert.Equal(key.ToArray(), LocalKeyLoader.LoadProfile(fixture.Source, "new", "").ToArray());
        Assert.Throws<InvalidDataException>(() => LocalKeyLoader.LoadProfile(fixture.Source, "news", ""));
        using var session = new RecoverySession(fixture.Source);
        Assert.Equal("user_new", Assert.Single(session.Scan().Items).Account);
    }

    [Fact]
    public void BareModernKeyMustOpenTheTargetAccountIndex()
    {
        using var fixture = new RecoveryFixture();
        using var unrelated = new RecoveryFixture(key: new LocalKey(new byte[LocalKey.LegacyKeySize]));
        fixture.Add("cache", new CacheKey(1, 2), RecoveryFixture.Bitmap(40));
        fixture.Commit();
        File.Delete(Path.Combine(fixture.Source, "key_datas"));
        File.Copy(Path.Combine(unrelated.Source, "key_datas"), Path.Combine(fixture.Source, "key_news"));
        Directory.Move(Path.Combine(fixture.Source, "user_data"), Path.Combine(fixture.Source, "user_news"));

        Assert.Throws<InvalidDataException>(() => LocalKeyLoader.LoadProfile(fixture.Source, "news", ""));
        using var session = new RecoverySession(fixture.Source);
        Assert.Throws<InvalidDataException>(() => session.Scan());
    }

    [Fact]
    public void BareModernKeyDoesNotBypassALockedStandardSlot()
    {
        using var fixture = new RecoveryFixture();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        using var locked = new RecoveryFixture("fixture passcode", key);
        fixture.Add("cache", new CacheKey(1, 2), RecoveryFixture.Bitmap(40));
        fixture.Commit();
        File.Move(Path.Combine(fixture.Source, "key_datas"), Path.Combine(fixture.Source, "key_news"));
        File.Copy(Path.Combine(locked.Source, "key_datas"), Path.Combine(fixture.Source, "key_newss"));
        Directory.Move(Path.Combine(fixture.Source, "user_data"), Path.Combine(fixture.Source, "user_news"));

        Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => LocalKeyLoader.LoadProfile(fixture.Source, "news", ""));
        Assert.Equal(key.ToArray(), LocalKeyLoader.LoadProfile(fixture.Source, "news", "fixture passcode").ToArray());
        using var session = new RecoverySession(fixture.Source);
        Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => session.Scan());
    }

    [Fact]
    public void KeyFileCanBeReadWhileTheClientHasWriteAccess()
    {
        using var fixture = new RecoveryFixture();
        var expected = LocalKeyLoader.Load(fixture.Source, "");
        using var writer = new FileStream(Path.Combine(fixture.Source, "key_datas"), FileMode.Open, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);

        Assert.True(LocalKeyLoader.HasKeyFile(fixture.Source));
        Assert.Equal(expected.Span.ToArray(), LocalKeyLoader.Load(fixture.Source, "").Span.ToArray());
    }

    [Theory]
    [InlineData(false, LocalKey.ShortKeySize)]
    [InlineData(true, LocalKey.ShortKeySize)]
    [InlineData(true, LocalKey.LegacyKeySize)]
    public void SourceDiscoveryAcceptsShortKeysAndLegacyMapFiles(bool legacy, int keySize)
    {
        using var fixture = new RecoveryFixture();
        File.Delete(Path.Combine(fixture.Source, "key_datas"));
        var path = legacy ? Path.Combine(fixture.Source, "1234567890abcdef", "map0") : Path.Combine(fixture.Source, "key_custom");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var key = new byte[keySize];
        var salt = new byte[PasscodeKeyDerivation.SaltSize];
        var passcodeKey = legacy ? PasscodeKeyDerivation.DeriveLegacy("", salt) : PasscodeKeyDerivation.DeriveModern("", salt);
        File.WriteAllBytes(path, TdfContainer.Write(1_002_000,
            [.. RecoveryFixture.QtArray(salt), .. RecoveryFixture.QtArray(LocalBlobCipher.Encrypt(key, passcodeKey)), .. RecoveryFixture.QtArray([])]));

        Assert.Equal(fixture.Source, LocalKeyLoader.FindDataDirectory(fixture.Root));
        Assert.Equal(key, LocalKeyLoader.Load(fixture.Source, "").ToArray());
    }

    [Fact]
    public void LegacyMapUsesItsSafeSlotThenTheNewestNumberedSlot()
    {
        using var fixture = new RecoveryFixture();
        File.Delete(Path.Combine(fixture.Source, "key_datas"));
        var directory = Directory.CreateDirectory(Path.Combine(fixture.Source, "1234567890abcdef")).FullName;
        var newerKey = Enumerable.Repeat((byte)4, LocalKey.LegacyKeySize).ToArray();
        var safeKey = Enumerable.Repeat((byte)5, LocalKey.LegacyKeySize).ToArray();
        var time = new DateTime(2025, 3, 2, 0, 0, 0, DateTimeKind.Utc);
        WriteMap("map0", new byte[LocalKey.LegacyKeySize], "old fixture", time);
        WriteMap("map1", newerKey, "new fixture", time.AddHours(1));
        Assert.Equal(newerKey, LocalKeyLoader.Load(fixture.Source, "new fixture").ToArray());

        WriteMap("maps", safeKey, "safe fixture", time.AddHours(-1));
        Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => LocalKeyLoader.Load(fixture.Source, "new fixture"));
        Assert.Equal(safeKey, LocalKeyLoader.Load(fixture.Source, "safe fixture").ToArray());
        File.WriteAllBytes(Path.Combine(fixture.Source, "key_datas"), "TDF$"u8.ToArray());
        Assert.Equal(safeKey, LocalKeyLoader.LoadProfile(fixture.Source, "data", "safe fixture").ToArray());

        var other = Directory.CreateDirectory(Path.Combine(fixture.Source, "FEDCBA0987654321")).FullName;
        File.Copy(Path.Combine(directory, "map1"), Path.Combine(other, "maps"));
        Assert.Throws<InvalidDataException>(() => LocalKeyLoader.Load(fixture.Source, "safe fixture"));

        void WriteMap(string name, byte[] localKey, string passcode, DateTime modified)
        {
            var salt = new byte[PasscodeKeyDerivation.SaltSize];
            var derivation = PasscodeKeyDerivation.DeriveLegacy(passcode, salt);
            var path = Path.Combine(directory, name);
            File.WriteAllBytes(path, TdfContainer.Write(1_002_000,
                [.. RecoveryFixture.QtArray(salt), .. RecoveryFixture.QtArray(LocalBlobCipher.Encrypt(localKey, derivation)),
                    .. RecoveryFixture.QtArray([])]));
            File.SetLastWriteTimeUtc(path, modified);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProfileNameStillOwnsItsLegacyMapWithoutAnIndexedDatabase(bool hasAccountDirectory)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x101, 7), RecoveryFixture.Bitmap(41));
        fixture.Commit();
        var key = LocalKeyLoader.Load(fixture.Source, "").ToArray();
        File.Delete(Path.Combine(fixture.Source, "key_datas"));
        if (hasAccountDirectory) { Directory.CreateDirectory(Path.Combine(fixture.Source, "user_custom")); }
        else { File.WriteAllBytes(Path.Combine(fixture.Source, "key_customs"), "TDF$"u8.ToArray()); }

        var directory = Directory.CreateDirectory(Path.Combine(fixture.Source, "B809530887244A4E"));
        var salt = new byte[PasscodeKeyDerivation.SaltSize];
        var wrapped = LocalBlobCipher.Encrypt(key, PasscodeKeyDerivation.DeriveLegacy("", salt));
        File.WriteAllBytes(Path.Combine(directory.FullName, "maps"), TdfContainer.Write(2_000_001,
            [.. RecoveryFixture.QtArray(salt), .. RecoveryFixture.QtArray(wrapped), .. RecoveryFixture.QtArray([])]));

        Assert.Equal(key, LocalKeyLoader.LoadProfile(fixture.Source, "custom", "").ToArray());
        Assert.Throws<InvalidDataException>(() => LocalKeyLoader.LoadProfile(fixture.Source, "data", ""));
        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = false });
        Assert.Throws<InvalidOperationException>(() => engine.RunWithPasscode(fixture.Source, ""));
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Theory]
    [InlineData("data", "user_data", "D877F783D5D3EF8C")]
    [InlineData("custom", "user_custom#2", "B809530887244A4E")]
    public void AnIdentifiedLegacyMapUnlocksItsOwnCacheProfile(string profile, string account, string mapFolder)
    {
        using var fixture = new RecoveryFixture();
        var image = RecoveryFixture.Bitmap(41);
        fixture.Add("cache", new CacheKey(0x101, 7), image);
        fixture.Commit();
        var expected = LocalKeyLoader.Load(fixture.Source, "").ToArray();
        File.Delete(Path.Combine(fixture.Source, "key_datas"));
        if (account != "user_data")
        {
            Directory.Move(Path.Combine(fixture.Source, "user_data"), Path.Combine(fixture.Source, account));
        }

        WriteMap("0000000000000001", new byte[LocalKey.LegacyKeySize]);
        WriteMap(mapFolder, expected);

        Assert.Equal(expected, LocalKeyLoader.Load(fixture.Source, "").ToArray());
        Assert.Equal(expected, LocalKeyLoader.LoadProfile(fixture.Source, profile, "").ToArray());
        using var session = new RecoverySession(fixture.Source);
        var item = Assert.Single(session.Scan().Items);
        Assert.Equal(account, item.Account);
        Assert.Equal(image, session.ReadPreviewBytes(item));
        var result = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, ScanOrphans = false })
            .RunWithPasscode(fixture.Source, "");
        Assert.Equal(image, File.ReadAllBytes(Assert.Single(result.Items).OutputPath!));

        void WriteMap(string folder, byte[] key)
        {
            var map = Directory.CreateDirectory(Path.Combine(fixture.Source, folder));
            var salt = new byte[PasscodeKeyDerivation.SaltSize];
            var wrapped = LocalBlobCipher.Encrypt(key, PasscodeKeyDerivation.DeriveLegacy("", salt));
            File.WriteAllBytes(Path.Combine(map.FullName, "maps"), TdfContainer.Write(2_000_001,
                [.. RecoveryFixture.QtArray(salt), .. RecoveryFixture.QtArray(wrapped), .. RecoveryFixture.QtArray([])]));
        }
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("media_cache")]
    public void ManifestsIdentifyTheGenerationThatSuppliedTheBytes(string database)
    {
        using var fixture = new RecoveryFixture();
        var key = new CacheKey(0x10001, 0x10001);
        var bytes = RecoveryFixture.Wave(11);
        fixture.Add(database, key, bytes);
        fixture.Commit();
        var older = Path.Combine(fixture.Source, "user_data", database, "0");
        var current = Path.Combine(Path.GetDirectoryName(older)!, "1");
        Directory.CreateDirectory(current);
        File.Copy(Path.Combine(older, "binlog"), Path.Combine(current, "binlog"));

        var cli = Extract(fixture);
        var first = Assert.Single(cli.Items);
        Assert.Equal(0, first.Version);
        Assert.Equal(bytes, File.ReadAllBytes(first.OutputPath!));
        AssertManifestSource(cli, first, 0);

        using var session = new RecoverySession(fixture.Source);
        var candidate = Assert.Single(session.Scan().Items);
        Assert.Equal(0, candidate.FirstSource.Version);
        var firstExport = session.Export([candidate], fixture.Output).Report;
        AssertManifestSource(firstExport, Assert.Single(firstExport.Items), 0);

        var previousFile = fixture.Place(key);
        var currentFile = Path.Combine(current, Path.GetRelativePath(older, previousFile));
        Directory.CreateDirectory(Path.GetDirectoryName(currentFile)!);
        File.Move(previousFile, currentFile);
        var nextExport = session.Export([candidate], fixture.Output).Report;
        var next = Assert.Single(nextExport.Items);
        AssertManifestSource(nextExport, next, 1);
        Assert.Equal(first.Sha256, next.Sha256);
    }

    [Fact]
    public void StreamKeepsItsFileKeyAndReportsOnlyVerifiedFragments()
    {
        using var fixture = new RecoveryFixture();
        var baseKey = new CacheKey(0x10001, 0x10000);
        var firstBody = new CacheKey(baseKey.High, baseKey.Low + 1);
        var secondBody = new CacheKey(baseKey.High, baseKey.Low + 2);
        fixture.Add("media_cache", secondBody, RecoveryFixture.Wave(2));
        var firstBytes = RecoveryFixture.Wave(1);
        fixture.Add("media_cache", firstBody, firstBytes);
        fixture.Commit();
        var missingPath = fixture.Place(secondBody);
        var savedCopy = File.ReadAllBytes(missingPath);
        File.Delete(missingPath);

        using var session = new RecoverySession(fixture.Source);
        var candidate = Assert.Single(session.Scan().Items);
        Assert.Equal(1, candidate.Fragments);
        Assert.EndsWith(baseKey.ToString(), candidate.Id);
        Assert.Equal(2, candidate.Entries.Count);
        var exported = Assert.Single(session.Export([candidate], fixture.Output).Report.Items);
        var cli = Assert.Single(Extract(fixture).Items);
        var relative = Path.GetRelativePath(Path.Combine(fixture.Source, "user_data", "media_cache", "0"), fixture.Place(firstBody)).Replace('\\', '/');
        foreach (var item in new[] { exported, cli })
        {
            Assert.Equal(baseKey, item.Key);
            Assert.Equal(relative, item.Place);
            Assert.Equal(1, item.FragmentCount);
            Assert.Equal(firstBytes, File.ReadAllBytes(item.OutputPath!));
        }

        File.WriteAllBytes(missingPath, savedCopy);
        var later = Assert.Single(session.Export([candidate], fixture.Output).Report.Items);
        Assert.Equal(2, later.FragmentCount);
        Assert.True(later.IsPartial);
        Assert.Equal(relative, later.Place);
    }

    [Fact]
    public void StreamDateUsesTheLatestVerifiedAccessIndependentlyOfTheFirstOutputByte()
    {
        using var fixture = new RecoveryFixture();
        var header = new CacheKey(8, 512);
        var body = new CacheKey(8, 513);
        var missing = new CacheKey(8, 514);
        var sample = RecoveryFixture.Wave(1);
        var headerPart = new byte[] { 1, 0, 0, 0, 0, 0, 2, 0, 4, 0, 0, 0, 1, 2, 3, 4 };
        var firstPlace = PlaceId.FromHex("01020304050607");
        var headerPlace = PlaceId.FromHex("02020304050607");
        var missingPlace = PlaceId.FromHex("03020304050607");
        const uint latestVerified = 1_700_000_001;
        fixture.WritePlace("media_cache", firstPlace, sample);
        fixture.WritePlace("media_cache", headerPlace, headerPart);
        fixture.WriteBinlog("media_cache",
        [
            .. BinlogBuilder.Header(true),
            .. BinlogBuilder.StoreWithTime(missing, 1, sample.Length, XxHash32.Compute(sample), missingPlace, latestVerified + 1, 50),
            .. BinlogBuilder.StoreWithTime(body, 1, sample.Length, XxHash32.Compute(sample), firstPlace, latestVerified - 1, 50),
            .. BinlogBuilder.StoreWithTime(header, 1, headerPart.Length, XxHash32.Compute(headerPart), headerPlace, latestVerified, 50),
        ]);

        using var session = new RecoverySession(fixture.Source);
        var candidate = Assert.Single(session.Scan().Items);
        var expected = DateTimeOffset.FromUnixTimeSeconds(latestVerified);
        Assert.Equal(expected, candidate.Date);
        Assert.Equal(body, candidate.FirstSource.Entry.Key);
        var selected = Assert.Single(session.Export([candidate], fixture.Output).Report.Items);
        var cli = Assert.Single(Extract(fixture).Items);
        Assert.Equal(expected, selected.Date);
        Assert.Equal(expected, cli.Date);
        Assert.Equal(firstPlace.ToRelativePath(), selected.Place);
        Assert.Equal(firstPlace.ToRelativePath(), cli.Place);
    }

    [Fact]
    public void StreamingWriterReportsTheGenerationReopenedForPublication()
    {
        using var fixture = new RecoveryFixture();
        var entry = new CacheEntry(new CacheKey(3, 512), default, 16, 0, 0, default, default, 1);
        var generation = 7;
        var plan = StreamedFilePlanner.BuildVerifiedPlan([entry], _ => new CacheValueLease(new byte[16], sourceVersion: generation));
        Assert.Equal(7, plan.FirstSource.Version);
        generation = 8;
        StreamedFileWriter.Write(plan, Path.Combine(fixture.Root, "stream.bin"), out var writtenSource, default, computeHash: false);
        Assert.Equal(8, writtenSource?.Version);
    }

    [Fact]
    public void OrphanCopiesReportOneOutcomeAndUseTheSourceFileDate()
    {
        using var fixture = new RecoveryFixture();
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        var rescued = PlaceId.FromHex("01020304050607");
        var unreadable = PlaceId.FromHex("02020304050607");
        var content = RecoveryFixture.Bitmap(41, 96);
        var oldGood = fixture.WritePlace("cache", rescued, content);
        var oldBad = fixture.WritePlace("cache", unreadable, content);
        var older = Path.Combine(fixture.Source, "user_data", "cache", "0");
        var newer = Path.Combine(Path.GetDirectoryName(older)!, "1");
        foreach (var file in new[] { oldGood, oldBad })
        {
            var copy = Path.Combine(newer, Path.GetRelativePath(older, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.WriteAllBytes(copy, "TDEF"u8.ToArray());
        }
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(older)!, "version"), BitConverter.GetBytes(1));
        File.WriteAllBytes(oldBad, "TDEF"u8.ToArray());
        var sourceDate = new DateTime(2016, 5, 17, 5, 19, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(oldGood, sourceDate);

        var report = Extract(fixture);
        var item = Assert.Single(report.Items);
        Assert.Equal(2, report.Counters.OrphanCandidates);
        Assert.Equal(1, Assert.Single(report.Databases).OrphanFilesRecovered);
        Assert.Equal("orphan", item.Source);
        Assert.Equal(rescued.ToRelativePath(), item.Place);
        Assert.Equal(0, item.Version);
        Assert.Equal(sourceDate, item.Date.UtcDateTime);
        Assert.StartsWith(sourceDate.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture), Path.GetFileName(item.OutputPath));
        Assert.Equal(content, File.ReadAllBytes(item.OutputPath!));
        var skipped = Assert.Single(report.Skipped);
        Assert.Equal(unreadable.ToRelativePath(), skipped.Place);
        Assert.Equal(SkipReason.PlaceFileUnreadable, skipped.Reason);
        Assert.Equal(1, report.Counters.SkippedTotal);
        Assert.Contains(unreadable.ToRelativePath(), File.ReadAllText(Path.Combine(report.OutputDirectory, "skipped.csv")));
    }

    private static ExtractionReport Extract(RecoveryFixture fixture) =>
        new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output, WriteJsonManifest = true, DatedFileNames = true, MinimumCoverage = 0 })
            .Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, ""));

    private static void AssertManifestSource(ExtractionReport report, ExtractedItem item, int version)
    {
        Assert.Equal(version, item.Version);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
        var row = Assert.Single(manifest.RootElement.GetProperty("Files").EnumerateArray());
        Assert.Equal(version, row.GetProperty("Version").GetInt32());
        var csv = File.ReadAllLines(Path.Combine(report.OutputDirectory, "manifest.csv"));
        Assert.Equal(version.ToString(CultureInfo.InvariantCulture),
            JsonManifestWriter.SplitCsvLine(csv[1])[Array.IndexOf(csv[0].Split(','), "version")]);
    }
}
