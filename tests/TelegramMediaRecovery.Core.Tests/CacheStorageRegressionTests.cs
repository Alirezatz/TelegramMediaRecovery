using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using TelegramMediaRecovery.Cli;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class CacheStorageRegressionTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 4)]
    [InlineData(1, 32)]
    [InlineData(15, 1)]
    [InlineData(15, 32)]
    [InlineData(16, 17)]
    [InlineData(17, 32)]
    [InlineData(15, 256 * 1024 + 13)]
    public void TdefReadOverloadsReturnTheSameByteRange(int offset, int length)
    {
        using var fixture = new RecoveryFixture();
        var value = RecoveryFixture.Bitmap(34, Math.Max(70, offset + length));
        var place = fixture.WritePlace("cache", PlaceId.FromHex("01020304050607"), value);
        using var file = TdefFile.Open(place, LocalKeyLoader.Load(fixture.Source, ""));
        var expected = value.AsSpan(offset, length).ToArray();
        var array = new byte[length];
        var spanBuffer = new byte[length];

        file.Read(offset, array);
        file.Read(offset, spanBuffer.AsSpan());

        Assert.Equal(expected, array);
        Assert.Equal(expected, spanBuffer);
        Assert.Equal(expected, file.Read(offset, length));
    }

    [Fact]
    public void TdefAllocatedReadsStopAtTheEndOfTheStoredPayload()
    {
        using var fixture = new RecoveryFixture();
        var value = RecoveryFixture.Bitmap(34);
        var place = fixture.WritePlace("cache", PlaceId.FromHex("01020304050607"), value);
        using var file = TdefFile.Open(place, LocalKeyLoader.Load(fixture.Source, ""));
        byte[] stored = [.. value, .. new byte[10]];

        Assert.Equal(stored.Length, file.PayloadSize);
        Assert.Equal(stored, file.ReadAll());
        Assert.Equal(stored[68..], file.Read(68, 20));
        Assert.Empty(file.Read(file.PayloadSize + 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>("offset", () => file.Read(68, new byte[20]));
        Assert.Throws<ArgumentOutOfRangeException>("offset", () => file.Read(68, new byte[20].AsSpan()));
    }

    [Fact]
    public void TdefChecksTheFormatByteSeparatelyFromReservedBits()
    {
        using var fixture = new RecoveryFixture();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var value = RecoveryFixture.Bitmap(34);
        var place = PlaceId.FromHex("01020304050607");

        var path = fixture.WritePlace("cache", place, value, headerFormatAndReserved: 0x100);
        using (var file = TdefFile.Open(path, key))
        {
            Assert.Equal(value, file.Read(0, value.Length));
        }

        fixture.WritePlace("cache", place, value, headerFormatAndReserved: 0x101);
        var error = Assert.Throws<InvalidDataException>(() => { using var file = TdefFile.Open(path, key); });
        Assert.Contains("Unsupported TDEF format 1", error.Message);
    }

    [Fact]
    public void TdefMagicReadPropagatesAnOrdinaryIoFailure()
    {
        using var fixture = new RecoveryFixture();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var path = fixture.WritePlace("cache", PlaceId.FromHex("01020304050607"), RecoveryFixture.Bitmap(34));
        var readFault = new IOException("Synthetic read fault", unchecked((int)0x8007001E));
        using var stream = new MagicReadFaultStream(path, readFault);

        var error = Assert.Throws<IOException>(() => { using var file = TdefFile.Open(stream, key, path); });

        Assert.Same(readFault, error);
    }

    private sealed class MagicReadFaultStream(string path, IOException readFault)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
    {
        private bool _failed;

        public override int Read(Span<byte> buffer)
        {
            if (!_failed)
            {
                _failed = true;
                throw readFault;
            }
            return base.Read(buffer);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void TheCommittedPasscodeWrapOpensTheCache(bool argon2, bool hasOpenWrap)
    {
        using var fixture = new RecoveryFixture();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var image = RecoveryFixture.Bitmap(88);
        fixture.Add("cache", new CacheKey(0x101, 88), image);
        fixture.Commit();
        var salt = Enumerable.Repeat((byte)33, 32).ToArray();
        var open = hasOpenWrap
            ? RecoveryFixture.QtArray(LocalBlobCipher.Encrypt(key.Span, PasscodeKeyDerivation.DeriveModern("", salt)))
            : Number(uint.MaxValue);
        var selected = LocalBlobCipher.Encrypt(key.Span, Convert.FromHexString(argon2 ? Argon2FixtureKey : ScryptFixtureKey));
        var staged = LocalBlobCipher.Encrypt(key.Span, new byte[256]);
        var info = LocalBlobCipher.Encrypt([.. Number(1), .. Number(0), .. Number(0)], key.Span);
        byte[] trailer = [.. Number(0x4B443200), .. Number(2), .. Number(5), .. Number(2),
            .. Wrap(6, staged), .. Wrap(5, selected)];
        File.WriteAllBytes(Path.Combine(fixture.Source, "key_datas"), TdfContainer.Write(7_003_001,
            [.. RecoveryFixture.QtArray(salt), .. open, .. RecoveryFixture.QtArray(info), .. RecoveryFixture.QtArray(trailer)]));

        Assert.True(LocalKeyLoader.HasKeyFile(fixture.Source));
        Assert.Equal(fixture.Source, LocalKeyLoader.FindDataDirectory(fixture.Root));
        Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => LocalKeyLoader.Load(fixture.Source, "wrong"));
        if (hasOpenWrap) { Assert.Equal(key.ToArray(), LocalKeyLoader.Load(fixture.Source, "").ToArray()); }
        else { Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => LocalKeyLoader.Load(fixture.Source, "")); }

        using var session = new RecoverySession(fixture.Source, "cache-fixture");
        Assert.Equal(image, session.ReadPreviewBytes(Assert.Single(session.Scan().Items)));

        if (hasOpenWrap)
        {
            WriteNamedProfile(fixture.Source, RecoveryFixture.Bitmap(89), "");
            using var mixed = new RecoverySession(fixture.Source, "wrong");
            var catalog = mixed.Scan();
            Assert.Equal("user_custom#2", Assert.Single(catalog.Items).Account);
            Assert.Equal(UiText.English.Format("CacheProfileLocked", "data"), Assert.Single(catalog.Warnings));
        }

        byte[] Wrap(uint generation, byte[] blob) => [.. Number(argon2 ? 1u : 2u), .. Number(generation),
            .. Number(1024), .. Number(argon2 ? 2u : 8u), .. Number(2),
            .. RecoveryFixture.QtArray(salt), .. RecoveryFixture.QtArray(blob)];
    }

    [Theory]
    [InlineData("")]
    [InlineData("locked-test-profile")]
    public void NamedAndDefaultProfilesUseTheirOwnKeysInTheBrowserAndCli(string passcode)
    {
        using var fixture = new RecoveryFixture();
        var defaultImage = RecoveryFixture.Bitmap(15);
        var namedImage = RecoveryFixture.Bitmap(18);
        fixture.Add("cache", new CacheKey(0x101, 22), defaultImage);
        fixture.Commit();
        WriteNamedProfile(fixture.Source, namedImage, passcode);

        using var session = new RecoverySession(fixture.Source, passcode);
        var catalog = session.Scan();
        Assert.Equal(2, catalog.Items.Count);
        Assert.Empty(catalog.Warnings);
        Assert.Equal(defaultImage, session.ReadPreviewBytes(catalog.Items.Single(item => item.Account == "user_data")));
        Assert.Equal(namedImage, session.ReadPreviewBytes(catalog.Items.Single(item => item.Account == "user_custom#2")));

        var command = CommandLineArguments.Parse(["--tdata", fixture.Source, "--passcode", passcode, "--out", fixture.Output,
            "--no-orphans", "--account", "user_custom#2"]);
        Assert.Equal(0, Program.Run(command, new SystemConsole(), default));
        Assert.Equal(namedImage, File.ReadAllBytes(Assert.Single(Directory.GetFiles(fixture.Output, "*.bmp", SearchOption.AllDirectories))));
    }

    [Fact]
    public void SelectingALockedCustomAccountDoesNotUseTheDefaultKey()
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x101, 22), RecoveryFixture.Bitmap(15));
        fixture.Commit();
        WriteNamedProfile(fixture.Source, RecoveryFixture.Bitmap(18), "locked-test-profile");

        var command = CommandLineArguments.Parse(["--tdata", fixture.Source, "--passcode", "", "--out", fixture.Output,
            "--no-orphans", "--account", "user_custom#2"]);
        var error = Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => Program.Run(command, new SystemConsole(), default));
        Assert.Contains("key_customs", error.Message);
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Theory]
    [InlineData("news")]
    [InlineData("news1")]
    public void AProtectedBareKeyReportsThePasscodeFailureForItsCandidateProfile(string profile)
    {
        const string passcode = "locked-test-profile";
        var account = $"user_{profile}#2";
        using var fixture = new RecoveryFixture();
        var namedImage = RecoveryFixture.Bitmap(18);
        fixture.Add("cache", new CacheKey(0x101, 22), RecoveryFixture.Bitmap(15));
        fixture.Commit();
        WriteNamedProfile(fixture.Source, namedImage, passcode);
        File.Move(Path.Combine(fixture.Source, "key_customs"), Path.Combine(fixture.Source, $"key_{profile}"));
        Directory.Move(Path.Combine(fixture.Source, "user_custom#2"), Path.Combine(fixture.Source, account));

        Assert.Equal(3, Program.Main(["--list", "--tdata", fixture.Source, "--passcode=", "--account", account]));

        using var locked = new RecoverySession(fixture.Source);
        var partial = locked.Scan();
        Assert.Equal("user_data", Assert.Single(partial.Items).Account);
        Assert.Equal(UiText.English.Format("CacheProfileLocked", profile), Assert.Single(partial.Warnings));

        using var unlocked = new RecoverySession(fixture.Source, passcode);
        var complete = unlocked.Scan();
        Assert.Empty(complete.Warnings);
        Assert.Equal(2, complete.Items.Count);
        Assert.Equal(namedImage, unlocked.ReadPreviewBytes(Assert.Single(complete.Items, item => item.Account == account)));
    }

    [Fact]
    public void AnEmptyDefaultCacheDoesNotMaskTheNamedProfilePasscode()
    {
        using var fixture = new RecoveryFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Source, "user_data", "cache"));
        var image = RecoveryFixture.Bitmap(18);
        WriteNamedProfile(fixture.Source, image, "locked-test-profile");

        using var locked = new RecoverySession(fixture.Source);
        var error = Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => locked.Scan());
        Assert.Contains("key_customs", error.Message);

        using var unlocked = new RecoverySession(fixture.Source, "locked-test-profile");
        Assert.Equal(image, unlocked.ReadPreviewBytes(Assert.Single(unlocked.Scan().Items)));
    }

    [Fact]
    public void CliReportsAWriteFailureWhenAnotherProfileIsLocked()
    {
        using var fixture = new RecoveryFixture();
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        File.WriteAllBytes(Path.Combine(fixture.Source, "user_data", "cache", "0", "binlog"), "TDEF"u8.ToArray());
        WriteNamedProfile(fixture.Source, RecoveryFixture.Bitmap(81), "locked fixture");

        var manifest = Path.Combine(fixture.Output, "manifest.csv");
        var original = Console.Error;
        int status;
        try
        {
            Console.SetError(new ProgressWriter(original, () => Directory.CreateDirectory(manifest)));
            status = Program.Main(["--tdata", fixture.Source, "--passcode=", "--out", fixture.Output, "--no-orphans", "--json"]);
        }
        finally { Console.SetError(original); }

        Assert.True(Directory.Exists(manifest));
        Assert.True(File.Exists(Path.Combine(fixture.Output, "manifest.json")));
        Assert.Equal(1, status);
    }

    [Fact]
    public void AKeyWithoutACacheDoesNotMaskTheUnreadableIndexError()
    {
        using var fixture = new RecoveryFixture();
        Directory.CreateDirectory(Path.Combine(fixture.Source, "user_data", "cache"));
        using var other = new RecoveryFixture("locked-test-profile");
        File.Copy(Path.Combine(other.Source, "key_datas"), Path.Combine(fixture.Source, "key_customs"));

        using var session = new RecoverySession(fixture.Source);
        var error = Assert.Throws<InvalidDataException>(() => session.Scan());
        Assert.Equal(UiText.English["UnreadableIndexes"], error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkipsAnUnavailableProfileWithOneLocalizedWarning(bool corruptKey)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x101, 22), RecoveryFixture.Bitmap(15));
        fixture.Commit();
        WriteNamedProfile(fixture.Source, RecoveryFixture.Bitmap(18), "");
        Directory.CreateDirectory(Path.Combine(fixture.Source, "user_custom#2", "media_cache"));
        var keyPath = Path.Combine(fixture.Source, "key_customs");
        if (corruptKey) { File.WriteAllText(keyPath, "damaged"); }
        else { File.Delete(keyPath); }

        using var session = new RecoverySession(fixture.Source);
        var catalog = session.Scan(null, default, UiLanguage.SimplifiedChinese);
        Assert.Equal("user_data", Assert.Single(catalog.Items).Account);
        var warning = UiText.SimplifiedChinese.Format("CacheProfileKeyUnavailable", "custom");
        Assert.Equal(warning, Assert.Single(catalog.Warnings));

        var report = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            ReportLanguage = UiLanguage.SimplifiedChinese,
            WriteJsonManifest = true,
            WriteHtmlReport = true,
        }).RunWithPasscode(fixture.Source, "");
        Assert.Equal(warning, Assert.Single(report.SourceWarnings));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(report.OutputDirectory, "manifest.json")));
        Assert.Equal(warning, Assert.Single(manifest.RootElement.GetProperty("SourceWarnings").EnumerateArray()).GetString());
        var html = System.Net.WebUtility.HtmlDecode(File.ReadAllText(Path.Combine(report.OutputDirectory, "index.html")));
        Assert.Contains(warning, html);
    }

    [Fact]
    public void ExplainsWhenDiscoveredCachesHaveNoReadableProfileKey()
    {
        using var fixture = new RecoveryFixture();
        WriteNamedProfile(fixture.Source, RecoveryFixture.Bitmap(18), "");
        File.Delete(Path.Combine(fixture.Source, "key_customs"));

        using var session = new RecoverySession(fixture.Source);
        var error = Assert.Throws<InvalidDataException>(() => session.Scan());
        Assert.StartsWith(UiText.English["NoUsableCacheProfiles"], error.Message);
        Assert.Contains(UiText.English.Format("CacheProfileKeyUnavailable", "custom"), error.Message);
    }

    [Fact]
    public void PublicSdkCanSelectNamedAccountsWithoutMixingAStandaloneKey()
    {
        using var fixture = new RecoveryFixture();
        var defaultImage = RecoveryFixture.Bitmap(15);
        var namedImage = RecoveryFixture.Bitmap(18);
        fixture.Add("cache", new CacheKey(0x101, 22), defaultImage);
        fixture.Commit();
        WriteNamedProfile(fixture.Source, namedImage, "");

        Assert.Equal(new[] { "user_custom#2", "user_data" }, CacheDatabaseLocator.Discover(fixture.Source).Select(database => database.Account));
        var namedKey = LocalKeyLoader.LoadProfile(fixture.Source, "custom", "");
        var named = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = Path.Combine(fixture.Root, "named"),
            Accounts = ["USER_CUSTOM#2"],
            ScanOrphans = false,
        }).Run(fixture.Source, namedKey);
        Assert.Equal(namedImage, File.ReadAllBytes(Assert.Single(named.Items).OutputPath!));

        var defaultKey = LocalKeyLoader.Load(fixture.Source, "");
        var defaults = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = Path.Combine(fixture.Root, "default"),
            ScanOrphans = false,
        }).Run(fixture.Source, defaultKey);
        Assert.Equal(defaultImage, File.ReadAllBytes(Assert.Single(defaults.Items).OutputPath!));

        var mixed = new ExtractionEngine(new ExtractionOptions
        {
            OutputDirectory = fixture.Output,
            Accounts = ["user_data", "USER_CUSTOM#2"],
            ScanOrphans = false,
        });
        Assert.Throws<ArgumentException>(() => mixed.Run(fixture.Source, defaultKey));
        Assert.False(Directory.Exists(fixture.Output));
        var both = mixed.RunWithPasscode(fixture.Source, "");
        Assert.Equal(2, both.Items.Count);
        Assert.Equal(defaultImage, File.ReadAllBytes(both.Items.Single(item => item.Account == "user_data").OutputPath!));
        Assert.Equal(namedImage, File.ReadAllBytes(both.Items.Single(item => item.Account == "user_custom#2").OutputPath!));
    }

    [Fact]
    public void PublicKeyLoadingUsesTheSafeSlotThenTheNewestLegacySlot()
    {
        using var fixture = new RecoveryFixture();
        using var older = new RecoveryFixture(key: new LocalKey(Enumerable.Repeat((byte)48, 256).ToArray()));
        var expected = LocalKeyLoader.Load(fixture.Source, "").ToArray();
        var safe = Path.Combine(fixture.Source, "key_customs");
        var slotZero = Path.Combine(fixture.Source, "key_custom0");
        var slotOne = Path.Combine(fixture.Source, "key_custom1");
        File.Move(Path.Combine(fixture.Source, "key_datas"), safe);
        File.Copy(Path.Combine(older.Source, "key_datas"), slotZero);

        Assert.Equal(expected, LocalKeyLoader.Load(fixture.Source, "").ToArray());
        Assert.Equal(expected, LocalKeyLoader.LoadProfile(fixture.Source, "custom", "").ToArray());
        File.Move(safe, slotOne);
        File.SetLastWriteTimeUtc(slotZero, DateTime.UnixEpoch.AddDays(1));
        File.SetLastWriteTimeUtc(slotOne, DateTime.UnixEpoch.AddDays(2));
        Assert.Equal(expected, LocalKeyLoader.Load(fixture.Source, "").ToArray());

        using var protectedProfile = new RecoveryFixture("locked-test-profile");
        File.Copy(Path.Combine(protectedProfile.Source, "key_datas"), safe);
        Assert.Throws<LocalBlobCipher.WrongPasscodeException>(() => LocalKeyLoader.Load(fixture.Source, ""));
    }

    [Fact]
    public void PublicKeyLoadingRequiresAnExplicitChoiceAmongNamedProfilesWithoutADefault()
    {
        using var fixture = new RecoveryFixture();
        using var other = new RecoveryFixture(key: new LocalKey(Enumerable.Repeat((byte)49, 256).ToArray()));
        var first = LocalKeyLoader.Load(fixture.Source, "").ToArray();
        var second = LocalKeyLoader.Load(other.Source, "").ToArray();
        File.Move(Path.Combine(fixture.Source, "key_datas"), Path.Combine(fixture.Source, "key_customs"));
        File.Copy(Path.Combine(other.Source, "key_datas"), Path.Combine(fixture.Source, "key_others"));

        var error = Assert.Throws<InvalidDataException>(() => LocalKeyLoader.Load(fixture.Source, ""));
        Assert.Equal(UiText.English["ChooseCacheKeyProfile"], error.Message);
        Assert.Equal(first, LocalKeyLoader.LoadProfile(fixture.Source, "custom", "").ToArray());
        Assert.Equal(second, LocalKeyLoader.LoadProfile(fixture.Source, "other", "").ToArray());
    }

    [Theory]
    [InlineData("database")]
    [InlineData("generation")]
    [InlineData("bucket")]
    public void BothExportPathsProtectLinkedCacheDirectoriesEvenIfFilteredOut(string level)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x101, 24), RecoveryFixture.Bitmap(46));
        fixture.Commit();
        fixture.WriteBinlog("media_cache", BinlogBuilder.Header(false));
        var place = fixture.WritePlace("media_cache", PlaceId.FromHex("01020304050607"), RecoveryFixture.Bitmap(47));
        var bucket = Path.GetDirectoryName(place)!;
        var generation = Path.GetDirectoryName(bucket)!;
        var link = level switch { "database" => Path.GetDirectoryName(generation)!, "generation" => generation, _ => bucket };
        var real = Path.Combine(fixture.Root, "relocated");
        Directory.Move(link, real);
        CreateDirectoryLink(fixture.Root, link, real);
        try
        {
            var output = Path.Combine(real, "export");
            var viaLink = Path.Combine(link, "export");
            using var session = new RecoverySession(fixture.Source);
            var catalog = session.Scan();
            Assert.Single(catalog.Items);
            Assert.Throws<ArgumentException>(() => session.ValidateExportDestination(viaLink));
            Assert.Throws<ArgumentException>(() => session.Export(catalog.Items, output));
            var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = output, Databases = ["cache"] });
            Assert.Throws<ArgumentException>(() => engine.Run(fixture.Source, LocalKeyLoader.Load(fixture.Source, "")));
            Assert.False(Directory.Exists(output));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void CliStopsBeforeCreatingOutputWhenSourceLayoutCannotBeRead()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x101, 24), RecoveryFixture.Bitmap(46));
        fixture.Commit();
        var generation = new DirectoryInfo(Path.Combine(fixture.Source, "user_data", "cache", "0"));
        var acl = generation.GetAccessControl();
        var deny = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.ListDirectory, AccessControlType.Deny);
        acl.AddAccessRule(deny);
        generation.SetAccessControl(acl);
        try
        {
            var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output });
            var failure = Assert.ThrowsAny<IOException>(() => engine.RunWithPasscode(fixture.Source, ""));
            Assert.Equal(UiText.English["SourceLayoutUnverified"], failure.Message);
            Assert.False(Directory.Exists(fixture.Output));
        }
        finally
        {
            acl.RemoveAccessRuleSpecific(deny);
            generation.SetAccessControl(acl);
        }
    }

    [Fact]
    public void ExportValidationUsesTheVolumeIdentityForCaseVariants()
    {
        using var fixture = new RecoveryFixture();
        var alias = Path.Combine(fixture.Root, "TDATA");
        using var session = new RecoverySession(fixture.Source);
        if (Directory.Exists(alias))
        {
            Assert.Throws<ArgumentException>(() => session.ValidateExportDestination(Path.Combine(alias, "export")));
        }
        else
        {
            Directory.CreateDirectory(alias);
            session.ValidateExportDestination(Path.Combine(alias, "export"));
        }
        session.ValidateExportDestination(fixture.Output);
    }

    [Fact]
    public void ExportValidationProtectsTheResolvedLegacyMapDirectory()
    {
        using var fixture = new RecoveryFixture();
        var key = LocalKeyLoader.Load(fixture.Source, "");
        var legacyDirectory = Directory.CreateDirectory(Path.Combine(fixture.Root, "relocated")).FullName;
        var salt = new byte[PasscodeKeyDerivation.SaltSize];
        var wrapped = LocalBlobCipher.Encrypt(key.Span, PasscodeKeyDerivation.DeriveLegacy("", salt));
        File.WriteAllBytes(Path.Combine(legacyDirectory, "maps"), TdfContainer.Write(2_000_001,
            [.. RecoveryFixture.QtArray(salt), .. RecoveryFixture.QtArray(wrapped), .. RecoveryFixture.QtArray([])]));
        File.Delete(Path.Combine(fixture.Source, "key_datas"));

        var alias = Path.Combine(fixture.Source, "D877F783D5D3EF8C");
        CreateDirectoryLink(fixture.Root, alias, legacyDirectory);
        try
        {
            using var session = new RecoverySession(fixture.Source);
            Assert.Throws<ArgumentException>(() => session.ValidateExportDestination(Path.Combine(legacyDirectory, "export")));
            session.ValidateExportDestination(fixture.Output);
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public void BothExportPathsPublishToTheResolvedDestination()
    {
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Bitmap(46);
        fixture.Add("cache", new CacheKey(0x101, 24), bytes);
        fixture.Commit();
        var destination = Directory.CreateDirectory(Path.Combine(fixture.Root, "relocated")).FullName;
        CreateDirectoryLink(fixture.Root, fixture.Output, destination);
        try
        {
            var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output });
            var batch = engine.RunWithPasscode(fixture.Source, "");
            Assert.Equal(destination, batch.OutputDirectory);
            Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(batch.Items).OutputPath!));

            using var session = new RecoverySession(fixture.Source);
            var selected = session.Export(session.Scan().Items, fixture.Output).Report;
            Assert.Equal(destination, Path.GetDirectoryName(selected.OutputDirectory));
            Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(selected.Items).OutputPath!));
            Assert.True(File.Exists(Path.Combine(batch.OutputDirectory, "manifest.csv")));
            Assert.True(File.Exists(Path.Combine(selected.OutputDirectory, "manifest.csv")));
        }
        finally { Directory.Delete(fixture.Output); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExportAndResumeKeepTheExactWindowsDestination(bool throughLink)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new RecoveryFixture();
        var bytes = RecoveryFixture.Bitmap(46);
        fixture.Add("cache", new CacheKey(0x101, 24), bytes);
        fixture.Commit();

        var ordinary = new ExtractionEngine(new ExtractionOptions { OutputDirectory = fixture.Output })
            .RunWithPasscode(fixture.Source, "");
        Assert.Single(ordinary.Items);
        var exact = @"\\?\" + fixture.Output + ".";
        var alias = Path.Combine(fixture.Root, "chosen-exports");
        var aliasCreated = false;
        Directory.CreateDirectory(exact);
        try
        {
            if (throughLink)
            {
                try { Directory.CreateSymbolicLink(alias, exact); }
                catch (IOException error) when (error.HResult == unchecked((int)0x80070522)) { return; }
                aliasCreated = true;
            }
            var destination = throughLink ? alias : exact;
            var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = destination, Resume = true });
            var first = engine.RunWithPasscode(fixture.Source, "");
            Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(first.Items).OutputPath!));
            var second = engine.RunWithPasscode(fixture.Source, "");
            Assert.Empty(second.Items);
            Assert.Equal(SkipReason.AlreadyExtracted, Assert.Single(second.Skipped).Reason);

            using var session = new RecoverySession(fixture.Source);
            var selected = session.Export(session.Scan().Items, destination).Report;
            Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(selected.Items).OutputPath!));
            Assert.Equal(2, Directory.GetFiles(exact, "*.bmp", SearchOption.AllDirectories).Length);
            Assert.Single(Directory.GetFiles(fixture.Output, "*.bmp", SearchOption.AllDirectories));
        }
        finally
        {
            if (aliasCreated) { Directory.Delete(alias); }
            Directory.Delete(exact, recursive: true);
        }
    }

    [Fact]
    public void WindowsExportValidationRejectsAnUnresolvedVolume()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new RecoveryFixture();
        using var session = new RecoverySession(fixture.Source);
        var unavailable = @"\\?\Volume{" + Guid.NewGuid() + @"}\exports";
        Assert.Throws<IOException>(() => session.ValidateExportDestination(unavailable));
    }

    [Fact]
    public void BothExportPathsProtectTheSourceAcrossWindowsVolumeNames()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x101, 24), RecoveryFixture.Bitmap(46));
        fixture.Commit();
        var drive = Path.GetPathRoot(fixture.Source)!;
        var volume = new StringBuilder(256);
        Assert.True(GetVolumeNameForVolumeMountPointW(drive, volume, volume.Capacity));
        var alias = Path.Combine(volume.ToString(), fixture.Source[drive.Length..]);
        Assert.True(Directory.Exists(alias));
        var output = Path.Combine(alias, "inside", "export");

        using var session = new RecoverySession(fixture.Source);
        Assert.Throws<ArgumentException>(() => session.ValidateExportDestination(output));
        Assert.Throws<ArgumentException>(() => session.Export(session.Scan().Items, output));
        var engine = new ExtractionEngine(new ExtractionOptions { OutputDirectory = output });
        Assert.Throws<ArgumentException>(() => engine.RunWithPasscode(fixture.Source, ""));
        Assert.False(Directory.Exists(Path.Combine(fixture.Source, "inside")));
        session.ValidateExportDestination(Path.Combine(volume.ToString(), fixture.Output[drive.Length..]));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volume, int capacity);

    private static void WriteNamedProfile(string destination, byte[] image, string passcode)
    {
        using var alternate = new RecoveryFixture(passcode, new LocalKey(Enumerable.Repeat((byte)49, 256).ToArray()));
        alternate.Add("cache", new CacheKey(0x101, 22), image);
        alternate.Commit();
        File.Copy(Path.Combine(alternate.Source, "key_datas"), Path.Combine(destination, "key_customs"));
        var account = Path.Combine(alternate.Source, "user_data");
        foreach (var path in Directory.GetFiles(account, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(destination, "user_custom#2", Path.GetRelativePath(account, path));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(path, copy);
        }
    }

    private static void CreateDirectoryLink(string workingDirectory, string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // NTFS junctions work without the developer-mode privilege needed by directory symlinks.
        var launch = new ProcessStartInfo("cmd.exe")
        {
            WorkingDirectory = workingDirectory,
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/j", Path.GetRelativePath(workingDirectory, link), "relocated" })
        {
            launch.ArgumentList.Add(argument);
        }
        using var process = Process.Start(launch)!;
        Assert.True(process.WaitForExit(5000));
        Assert.Equal(0, process.ExitCode);
    }

    private sealed class ProgressWriter(TextWriter writer, Action onProgress) : TextWriter
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        public override Encoding Encoding => writer.Encoding;
        public override void Write(char value) => writer.Write(value);
        public override void WriteLine(string? value) => writer.WriteLine(value);
        public override void WriteLine() => writer.WriteLine();

        public override void Write(string? value)
        {
            if (Environment.CurrentManagedThreadId == _thread && value?.StartsWith('\r') == true) { onProgress(); }
            writer.Write(value);
        }
    }

    private static byte[] Number(uint value)
    {
        var bytes = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    // Independent OpenSSL-backed Node 24 vectors for the known synthetic passcode and salt above.
    private const string Argon2FixtureKey =
        "7cb97d4cf39500f51dbefa0654f86525aec0f283d9c1f938270b16e9f1e4ec92e673eabbf5f6c343ea1db3d4a9d5cb8300b107245bfe9f9746f12322fdc888759d65" +
        "1afcf71245a0f301450d565cd6e73450c467abdeab90c74cabc4fef0f0dbe2979b7d55c371eb2dcaa980e75b3da5f748a4cf75280c69675f7eb9f0c28c2061c526" +
        "3c95c4c7b6691342e03d9e7ed70ad6b782a8c85489af10a1cd31a833bc8d21d750698caa8ae91ea7ade28901e813213bf23f75dc4b3bd737b4b3daf590af9002" +
        "de9448895803215b2962fc8d56a1caa5cf5abbcb0ec66d12fe386d573a45668a2dd73b49827c6ae5a67df4b19dec1926df58a01b8eef14b93748305e66";
    private const string ScryptFixtureKey =
        "db5df3e856ffd444fdf12bd45ab8ff2cade6fb005c1a1715cc3a0115807dbd60ae82eee98dc71b0be415bac6a71bcd738d3b63fcf3a0fc6366cf582f4497ce5ab80f" +
        "ae27d2b677ee80b19fcd410ba8783796c2ce27f5d3236922a592e742fe49451eed0584d98cd4614f57117358787ef6f0ef6f421502b4235e00b03eac508004138f" +
        "d27b278f7dedfa54b62b0c3229508bd0ed819b8c7f45e61b9957802a8bcc11450499ab96d9ae74fc2373aeb1cec91284715e8a41ced3826291d6c8e0ffd959d22" +
        "e19279731fe7c04bca714be9a56c27737e3d89c5b55fe6daa5fe29ca733f70f21ade3d37d48625037ff4e2ca87b219a5c1421a22b1b941291de1937fe";
}
