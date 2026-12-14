using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using TelegramMediaRecovery.Cli;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Tests;

public sealed class CommandSelectionTests
{
    [Theory]
    [InlineData("all")]
    [InlineData("image, any")]
    public void WildcardIncludesEveryMediaKind(string kinds)
    {
        var arguments = CommandLineArguments.Parse(["--kind", kinds, "--kind", "video"]);
        Assert.Empty(arguments.Kinds);
    }

    [Fact]
    public async Task GifAliasIncludesImagesAndDoesNotSelectOtherKinds()
    {
        using var fixture = new RecoveryFixture();
        var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        fixture.Add("cache", new CacheKey(1, 1), gif);
        fixture.Add("cache", new CacheKey(1, 2), RecoveryFixture.Bitmap(12));
        fixture.Add("cache", new CacheKey(1, 3), RecoveryFixture.Wave(13));
        fixture.Commit();

        var result = await RunCli(fixture.Root, typeof(CommandLineArguments).Assembly.Location,
            ["--tdata", fixture.Source, "--out", fixture.Output, "--kind", "gif"]);

        Assert.Equal(0, result.ExitCode);
        var files = Directory.GetFiles(fixture.Output, "*", SearchOption.AllDirectories);
        Assert.Equal(gif, File.ReadAllBytes(Assert.Single(files, path => Path.GetExtension(path) == ".gif")));
        Assert.Single(files, path => Path.GetExtension(path) == ".bmp");
        Assert.DoesNotContain(files, path => Path.GetExtension(path) == ".wav");
    }

    [Theory]
    [InlineData("en", false)]
    [InlineData("en", true)]
    [InlineData("zh-CN", true)]
    public async Task VerboseLoggingIdentifiesEachWrittenAndSkippedFileOnStderr(string language, bool verbose)
    {
        using var fixture = new RecoveryFixture();
        var filtered = new CacheKey(1, 4);
        fixture.Add("cache", new CacheKey(1, 1), RecoveryFixture.Bitmap(1));
        fixture.Add("cache", new CacheKey(1, 2), RecoveryFixture.Bitmap(2));
        fixture.Add("cache", new CacheKey(1, 3), RecoveryFixture.Wave(3));
        fixture.Add("cache", filtered, RecoveryFixture.Wave(4, 16_385));
        fixture.Commit();

        var result = await RunCli(fixture.Root, typeof(CommandLineArguments).Assembly.Location,
            ["--tdata", fixture.Source, "--out", fixture.Output, "--max-size", "16KB", "--lang", language], verbose: verbose);

        Assert.Equal(0, result.ExitCode);
        var text = language == "en" ? UiText.English : UiText.SimplifiedChinese;
        Assert.Contains(text.Format("CliSummaryCategory", text["CategoryImage"], 2, "140 B"), result.Output);
        Assert.Contains(text.Format("CliSummaryCategory", text["CategoryAudio"], 1, "16 KB"), result.Output);
        var lines = result.Diagnostics.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var files = Directory.GetFiles(Path.Combine(fixture.Output, "user_data"), "*", SearchOption.AllDirectories);
        Assert.Equal(3, files.Length);
        foreach (var file in files)
        {
            var path = Path.GetRelativePath(fixture.Output, file).Replace('\\', '/');
            CheckLog(path, text.Format("CliVerboseSaved", path, ByteSize.Format(new FileInfo(file).Length)));
        }
        CheckLog(filtered.ToString(), text.Format("CliVerboseSkipped", "user_data", "cache", filtered, text["CliSkipTooLarge"]));

        void CheckLog(string reference, string message)
        {
            Assert.DoesNotContain(reference, result.Output);
            var matching = lines.Where(line => line.Contains(reference, StringComparison.Ordinal));
            if (verbose) { Assert.Equal(message, Assert.Single(matching).Trim()); }
            else { Assert.Empty(matching); }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" , , ")]
    public void AnExplicitKindFilterMustContainAValue(string value)
    {
        Assert.Throws<CommandLineException>(() => CommandLineArguments.Parse([$"--kind={value}"]));
        Assert.Throws<CommandLineException>(() => CommandLineArguments.Parse(["--kind", value]));
    }

    [Theory]
    [InlineData("70.5B", 71)]
    [InlineData("0.5B", 1)]
    [InlineData("1.1KB", 1127)]
    [InlineData("1.5KB", 1536)]
    public void MinimumSizeKeepsOnlyWholeBytesAtOrAboveTheThreshold(string threshold, long expected)
    {
        var parsed = CommandLineArguments.Parse(["--min-size", threshold]);
        Assert.Equal(expected, parsed.MinimumSize);
    }

    [Fact]
    public void OnlyAnExplicitZeroCanDisableTheMaximumSizeFilter()
    {
        Assert.True(ByteSize.TryParse("0.5B", out var bytes));
        Assert.Equal(0, bytes);
        Assert.Equal(0, CommandLineArguments.ParseSize("0.5B"));
        Assert.Equal(0, CommandLineArguments.Parse(["--max-size", "0.0B"]).MaximumSize);
        Assert.Throws<CommandLineException>(() => CommandLineArguments.Parse(["--max-size", "0.5B"]));
    }

    [Theory]
    [InlineData("--min-coverage", "1.5")]
    [InlineData("--min-coverage", "NaN")]
    [InlineData("--min-coverage", "-0.1")]
    [InlineData("--limit", "-2")]
    [InlineData("--threads", "-1")]
    [InlineData("--min-size", "-2KB")]
    [InlineData("--max-size", "-3")]
    public void NumericFiltersRejectInvalidRanges(string option, string value)
    {
        Assert.Throws<CommandLineException>(() => CommandLineArguments.Parse([option, value]));
    }

    [Theory]
    [InlineData(false, "--out needs a value")]
    [InlineData(true, "Minimum size cannot exceed maximum size.")]
    public async Task InvalidOutputAndSizeArgumentsFailBeforeRecovery(bool invertedSizeRange, string message)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(1, 512), RecoveryFixture.Bitmap(41));
        fixture.Commit();
        string[] invalid = invertedSizeRange ? ["--min-size", "100", "--max-size", "10"] : ["--out="];

        var result = await RunCli(fixture.Root, typeof(CommandLineArguments).Assembly.Location,
            ["--tdata", fixture.Source, "--out", fixture.Output, .. invalid]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(message, result.Diagnostics, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Theory]
    [InlineData("0", 0.0)]
    [InlineData("1", 1.0)]
    public void NumericFiltersKeepTheirBoundaryValues(string coverage, double expected)
    {
        var parsed = CommandLineArguments.Parse(["--min-coverage", coverage, "--limit", "0", "--threads", "0", "--max-size", "0"]);
        Assert.Equal(expected, parsed.MinimumCoverage);
        Assert.Equal(0, parsed.Limit);
        Assert.Equal(0, parsed.Threads);
        Assert.Equal(0, parsed.MaximumSize);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("0.05", 1)]
    [InlineData("1", 0)]
    public async Task CliWritesSkipReasonsAndKeepsTheFivePercentDefault(string? threshold, int recovered)
    {
        using var fixture = new RecoveryFixture();
        var atThreshold = new CacheKey(1, 0x10000);
        var belowThreshold = new CacheKey(1, 0x20000);
        var missing = new CacheKey(1, 0x30000);
        fixture.Add("media_cache", atThreshold, RecoveryFixture.Wave(11, 20_000)[..1000]);
        fixture.Add("media_cache", belowThreshold, RecoveryFixture.Wave(22, 20_000)[..999]);
        fixture.Add("media_cache", missing, RecoveryFixture.Wave(33));
        fixture.Commit();
        File.Delete(fixture.Place(missing));
        var arguments = new List<string> { "--tdata", fixture.Source, "--out", fixture.Output, "--no-orphans", "--json" };
        if (threshold is not null) { arguments.AddRange(["--min-coverage", threshold]); }

        var result = await RunCli(fixture.Root, typeof(CommandLineArguments).Assembly.Location, arguments);

        Assert.Equal(0, result.ExitCode);
        var path = Assert.Single(Directory.EnumerateFiles(fixture.Output, "manifest.json", SearchOption.AllDirectories));
        using var manifest = JsonDocument.Parse(File.ReadAllText(path));
        var root = manifest.RootElement;
        var files = root.GetProperty("Files");
        var skipped = root.GetProperty("Skipped").EnumerateArray().ToArray();
        Assert.Equal(recovered, files.GetArrayLength());
        Assert.Equal(3 - recovered, skipped.Length);
        Assert.Equal(skipped.Length, root.GetProperty("Summary").GetProperty("Skipped").GetInt64());
        var unreadable = Assert.Single(skipped, row => row.GetProperty("Key").GetString() == missing.ToString());
        Assert.Equal("PlaceFileMissing", unreadable.GetProperty("Reason").GetString());
        Assert.False(unreadable.TryGetProperty("CachedRanges", out _));
        var tooSparse = Assert.Single(skipped, row => row.GetProperty("Key").GetString() == belowThreshold.ToString());
        Assert.Equal("MostlyMissing", tooSparse.GetProperty("Reason").GetString());
        if (recovered > 0)
        {
            Assert.Equal(atThreshold.ToString(), files[0].GetProperty("Key").GetString());
            Assert.Equal(0.05, files[0].GetProperty("Coverage").GetDouble());
        }
    }

    [Theory]
    [InlineData("--out", "--list")]
    [InlineData("--out", "--htlm")]
    [InlineData("--output", "-h")]
    [InlineData("--account", "--db=cache")]
    public void AnOptionCannotSilentlyConsumeAnotherOptionAsItsValue(string option, string next)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLineArguments.Parse([option, next]));
        Assert.Equal($"{option} needs a value", error.Message);
    }

    [Fact]
    public void AttachedValuesCanUseOptionSpellingsAndKeepOtherSwitches()
    {
        var parsed = CommandLineArguments.Parse(["--out=--help", "--passcode=--list", "--list", "--min-size=512K"]);

        Assert.Equal("--help", parsed.OutputDirectory);
        Assert.Equal("--list", parsed.Passcode);
        Assert.True(parsed.ListOnly);
        Assert.False(parsed.ShowHelp);
        Assert.Equal(512 * 1024, parsed.MinimumSize);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CliFailsWhenMediaCannotBeWrittenEvenIfTheReportsSucceed(bool orphanAfterOtherCopy)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(0x101, 7), RecoveryFixture.Bitmap(41));
        fixture.Commit();
        if (orphanAfterOtherCopy)
        {
            fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
            var database = Path.Combine(fixture.Source, "user_data", "cache");
            var unrecognised = fixture.WritePlace("cache", new PlaceId([2, 2, 3, 4, 5, 6, 7]), new byte[70]);
            var earlierCopy = Path.Combine(database, "1", new PlaceId([1, 2, 3, 4, 5, 6, 7]).ToRelativePath());
            Directory.CreateDirectory(Path.GetDirectoryName(earlierCopy)!);
            File.Move(unrecognised, earlierCopy);
            File.WriteAllBytes(Path.Combine(database, "version"), [1, 0, 0, 0]);
        }
        var output = Directory.CreateDirectory(fixture.Output);
        var security = output.GetAccessControl();
        var denySubdirectories = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.CreateDirectories, AccessControlType.Deny);
        security.AddAccessRule(denySubdirectories);
        output.SetAccessControl(security);
        try
        {
            var arguments = new List<string> { "--tdata", fixture.Source, "--out", fixture.Output, "--json" };
            if (!orphanAfterOtherCopy) { arguments.Add("--no-orphans"); }
            var result = await RunCli(fixture.Root, typeof(CommandLineArguments).Assembly.Location,
                arguments);

            Assert.Equal(1, result.ExitCode);
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Output, "manifest.json")));
            Assert.Empty(manifest.RootElement.GetProperty("Files").EnumerateArray());
            var failed = Assert.Single(manifest.RootElement.GetProperty("Skipped").EnumerateArray());
            Assert.Equal("OutputWriteFailed", failed.GetProperty("Reason").GetString());
        }
        finally
        {
            security.RemoveAccessRuleSpecific(denySubdirectories);
            output.SetAccessControl(security);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADatabaseTypoFailsBeforeInventoryOrExtraction(bool inventory)
    {
        using var fixture = new RecoveryFixture();
        fixture.Add("cache", new CacheKey(1, 2), RecoveryFixture.Bitmap(42));
        fixture.Commit();
        var arguments = new List<string> { "--tdata", fixture.Source, "--out", fixture.Output };
        if (inventory) { arguments.Add("--list"); }
        else { arguments.AddRange(["--db", "CACHE"]); }
        arguments.AddRange(["--db", "meida_cache"]);

        var result = await RunCli(fixture.Root, typeof(CommandLineArguments).Assembly.Location, arguments);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("meida_cache", result.Diagnostics);
        Assert.Empty(result.Output);
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InventoryUsesTheRequestedAccountDatabaseAndGeneration(bool liveIndexExists)
    {
        using var fixture = new RecoveryFixture();
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        fixture.WriteBinlog("media_cache", BinlogBuilder.Header(false));
        var selected = Path.Combine(fixture.Source, "user_data#2", "cache");
        var binlog = Path.Combine(fixture.Source, "user_data", "cache", "0", "binlog");
        foreach (var generation in new[] { "0", "1" })
        {
            var directory = Path.Combine(selected, generation);
            Directory.CreateDirectory(directory);
            if (generation != "0" || liveIndexExists) { File.Copy(binlog, Path.Combine(directory, "binlog")); }
        }
        File.WriteAllBytes(Path.Combine(selected, "version"), BitConverter.GetBytes(0));
        Directory.CreateDirectory(Path.Combine(fixture.Source, "user_data#2", "media_cache"));

        var status = await RunCli(fixture.Root, typeof(CommandLineArguments).Assembly.Location,
            ["--list", "--tdata", fixture.Source, "--account", "USER_DATA#2", "--db", "CACHE", "--live-version-only"]);
        var transcript = status.Output;
        Assert.Equal(liveIndexExists ? 0 : 1, status.ExitCode);
        Assert.Contains("user_data#2/cache: 1 version folder(s)", transcript);
        Assert.Contains("version 0:", transcript);
        Assert.Equal(!liveIndexExists, transcript.Contains("no binlog", StringComparison.Ordinal));
        Assert.DoesNotContain("version 1:", transcript);
        Assert.DoesNotContain("user_data/cache", transcript);
        Assert.DoesNotContain("media_cache", transcript);
        Assert.False(Directory.Exists(fixture.Output));
    }

    [Theory]
    [InlineData("en", "live entries", "index stopped at")]
    [InlineData("zh-CN", "个有效条目", "字节处停止")]
    public async Task InventoryReportsPartialReplayAndLeavesCleanEmptyIndexesQuiet(string language, string entries, string stopped)
    {
        using var fixture = new RecoveryFixture();
        var db = Path.Combine(fixture.Source, "user_data", "cache");
        var header = BinlogBuilder.Header(false);
        var store = BinlogBuilder.CompactStore(new CacheKey(1, 2), 70, 42, PlaceId.FromHex("01020304050607"), withTime: false);
        var tail = new byte[16]; tail[0] = 0x7F;
        fixture.WriteBinlog("cache", header);
        Directory.Move(Path.Combine(db, "0"), Path.Combine(db, "2"));
        fixture.WriteBinlog("cache", [.. header, .. store, .. tail]);
        Directory.Move(Path.Combine(db, "0"), Path.Combine(db, "1"));
        fixture.WriteBinlog("cache", [.. header, .. tail]);

        var (output, diagnostics) = await List(fixture.Root, typeof(CommandLineArguments).Assembly.Location,
            "--tdata", fixture.Source, "--lang", language);
        Assert.Contains($"1 {entries}", output);
        Assert.Equal(2, output.Split($"0 {entries}").Length - 1);
        var warnings = diagnostics.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains(stopped, StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Contains(warnings, w => w.Contains("16/32", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("48/64", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("key_datas")]
    [InlineData("key_custom")]
    public async Task PortableCliPrefersAWorkingDirectorySourceAndFallsBackWhenItHasNoKey(string keyFile)
    {
        using var working = new RecoveryFixture();
        working.WriteBinlog("cache", BinlogBuilder.Header(false));
        if (keyFile != "key_datas") { File.Move(Path.Combine(working.Source, "key_datas"), Path.Combine(working.Source, keyFile)); }
        using var portable = new RecoveryFixture();
        portable.WriteBinlog("cache", BinlogBuilder.Header(false));
        Directory.Move(Path.Combine(portable.Source, "user_data"), Path.Combine(portable.Source, "user_data#4"));
        var cli = Path.Combine(portable.Root, "tmr.dll");
        File.Copy(typeof(CommandLineArguments).Assembly.Location, cli);
        File.Copy(typeof(CacheIndexReader).Assembly.Location, Path.Combine(portable.Root, "TelegramMediaRecovery.Core.dll"));

        var (local, _) = await List(working.Root, cli);
        Assert.Contains(working.Source, local);
        Assert.Contains("user_data/cache", local);
        var emptyWorking = Path.Combine(working.Root, "empty");
        Directory.CreateDirectory(Path.Combine(emptyWorking, "tdata"));
        File.WriteAllText(Path.Combine(emptyWorking, "tdata", "key_notes.txt"), "Archive notes.");
        File.Copy(Path.Combine(working.Source, keyFile), Path.Combine(emptyWorking, "tdata", "key_datas.bak"));
        var (nearExecutable, _) = await List(emptyWorking, cli);
        Assert.Contains(portable.Source, nearExecutable);
        Assert.Contains("user_data#4/cache", nearExecutable);
        var (explicitSource, _) = await List(working.Root, cli, "--tdata", portable.Source);
        Assert.Contains(portable.Source, explicitSource);
    }

    [Fact]
    public async Task InventoryUsesTheSameCompactionAndFallbackAsExtraction()
    {
        using var fixture = new RecoveryFixture();
        var db = Path.Combine(fixture.Source, "user_data", "cache", "0");
        var ready = Path.Combine(db, "binlog-ready");
        fixture.WriteBinlog("cache", [.. BinlogBuilder.Header(true), .. BinlogBuilder.CompactStore(
            new CacheKey(1, 2), 70, 42, PlaceId.FromHex("01020304050607"))]);
        File.Move(Path.Combine(db, "binlog"), ready);
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));

        var cli = typeof(CommandLineArguments).Assembly.Location;
        var (compacted, clean) = await List(fixture.Root, cli, "--tdata", fixture.Source);
        Assert.Contains("1 live entries, 1 records, trackTime=True", compacted);
        Assert.Empty(clean);
        File.WriteAllBytes(ready, [0, 0, 0, 0]);
        var (regular, warning) = await List(fixture.Root, cli, "--tdata", fixture.Source);
        Assert.Contains("0 live entries, 0 records, trackTime=False", regular);
        Assert.Contains("binlog-ready", warning);
    }

    [Theory]
    [InlineData(true, false, false, 1)]
    [InlineData(false, false, false, 1)]
    [InlineData(true, true, false, 0)]
    [InlineData(false, true, false, 0)]
    [InlineData(false, false, true, 0)]
    public async Task CliReportsFailureWhenNoIndexCanBeReadAndNoOrphanIsRecovered(
        bool inventory, bool hasReadableIndex, bool scanOrphans, int expectedExit)
    {
        using var fixture = new RecoveryFixture();
        // Orphans have no indexed length, so use a value with no encrypted-block padding.
        var image = RecoveryFixture.Bitmap(74, size: 80);
        fixture.Add("cache", new CacheKey(1, 1), image);
        fixture.Commit();
        File.WriteAllBytes(Path.Combine(fixture.Source, "user_data", "cache", "0", "binlog"), "TDEF"u8.ToArray());
        if (hasReadableIndex) { fixture.WriteBinlog("media_cache", BinlogBuilder.Header(false)); }

        var options = new List<string> { "--tdata", fixture.Source, "--out", fixture.Output };
        if (inventory) { options.Add("--list"); }
        if (!scanOrphans) { options.Add("--no-orphans"); }
        var status = await RunCli(fixture.Root, typeof(CommandLineArguments).Assembly.Location, options);
        Assert.Equal(expectedExit, status.ExitCode);
        Assert.Equal(expectedExit == 1, status.Diagnostics.Contains("No cache indexes could be read", StringComparison.Ordinal));
        if (scanOrphans)
        {
            var output = Assert.Single(Directory.EnumerateFiles(fixture.Output, "*.bmp", SearchOption.AllDirectories));
            Assert.Equal(image, File.ReadAllBytes(output));
        }
    }

    [Fact]
    public async Task ThePasscodePromptAcceptsRedirectedInput()
    {
        const string testPasscode = "sample console input";
        using var fixture = new RecoveryFixture(testPasscode);
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        var status = await RunCli(fixture.Root, typeof(CommandLineArguments).Assembly.Location,
            ["--list", "--tdata", fixture.Source], testPasscode);
        Assert.Equal(0, status.ExitCode);
        Assert.Contains("0 live entries, 0 records", status.Output);
        Assert.DoesNotContain(testPasscode, status.Output + status.Diagnostics);
    }

    [Fact]
    public async Task CancellingARedirectedPromptReleasesTheWaitBeforeTheInputCloses()
    {
        using var cancellation = new CancellationTokenSource();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endOfInput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(5);
        var prompt = Task.Run(() => SystemConsole.ReadRedirectedLine(() =>
        {
            reading.SetResult();
            endOfInput.Task.GetAwaiter().GetResult();
            return null;
        }, cancellation.Token));
        try
        {
            await reading.Task.WaitAsync(limit);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prompt.WaitAsync(limit));
            Assert.False(endOfInput.Task.IsCompleted);
        }
        finally { endOfInput.SetResult(); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("fixture passcode")]
    public async Task AnInventoryFilterThatSelectsNoDatabaseSucceeds(string passcode)
    {
        using var fixture = new RecoveryFixture(passcode);
        fixture.WriteBinlog("cache", BinlogBuilder.Header(false));
        var (output, diagnostics) = await List(fixture.Root, typeof(CommandLineArguments).Assembly.Location,
            "--tdata", fixture.Source, "--db", "media_cache");
        Assert.DoesNotContain("version folder", output);
        Assert.Empty(diagnostics);
    }

    private static async Task<(string Output, string Diagnostics)> List(string workingDirectory, string cli, params string[] arguments)
    {
        var result = await RunCli(workingDirectory, cli, ["--list", .. arguments]);
        Assert.True(result.ExitCode == 0, result.Diagnostics);
        return (result.Output, result.Diagnostics);
    }

    private static async Task<(int ExitCode, string Output, string Diagnostics)> RunCli(
        string workingDirectory, string cli, IReadOnlyList<string> arguments, string? redirectedPasscode = null, bool verbose = false)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = redirectedPasscode is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (arguments.Contains("zh-CN", StringComparer.OrdinalIgnoreCase))
        {
            start.StandardOutputEncoding = System.Text.Encoding.UTF8;
            start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        }
        foreach (var argument in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(typeof(CommandSelectionTests).Assembly.Location, "runtimeconfig.json"),
            cli }.Concat(redirectedPasscode is null ? ["--passcode", ""] : Array.Empty<string>()).Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment.Remove("TMR_PASSCODE");
        if (verbose) { start.Environment["TMR_VERBOSE"] = "1"; }
        else { start.Environment.Remove("TMR_VERBOSE"); }
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (redirectedPasscode is not null)
        {
            await process.StandardInput.WriteLineAsync(redirectedPasscode);
            process.StandardInput.Close();
        }
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout, await stderr);
    }
}
