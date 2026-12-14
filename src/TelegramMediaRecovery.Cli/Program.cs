using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Crypto;
using TelegramMediaRecovery.Core.Extraction;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;


namespace TelegramMediaRecovery.Cli;

/// <summary>
/// Headless front end. The WPF app is the friendly one; this exists for scripting,
/// for CI and for running on a machine where you would rather not open a window.
/// </summary>
public static class Program
{
    /// <summary>Entry point.</summary>
    public static int Main(string[] args)
    {
        var console = new SystemConsole();
        try
        {
            return Run(args, console);
        }
        catch (CommandLineException ex)
        {
            console.Error(console.Text.Format("CliError", ex.Describe(console.Text)));
            console.Error(console.Text["CliHelpHint"]);
            return 2;
        }
        catch (LocalBlobCipher.WrongPasscodeException ex)
        {
            console.Error(console.Text.Format("CliError", console.Text.Describe(ex, "CliWrongPasscode")));
            return 3;
        }
        catch (OperationCanceledException)
        {
            return ReportCancellation(console);
        }
        catch (Exception ex)
        {
            console.Error(console.Text.Format("CliError", console.Text.Describe(ex)));
            return 1;
        }
    }

    private static int Run(string[] args, SystemConsole console)
    {
        var arguments = CommandLineArguments.Parse(args, console.UseLanguage);
        if (arguments.ShowHelp)
        {
            CommandLineArguments.WriteHelp(console);
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += OnCancel;
        try { return Run(arguments, console, cancellation.Token); }
        finally { Console.CancelKeyPress -= OnCancel; }

        void OnCancel(object? sender, ConsoleCancelEventArgs e)
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { return; }
            e.Cancel = true;
            console.Warn(console.Text["CliCancelling"]);
        }
    }

    internal static int Run(CommandLineArguments arguments, SystemConsole console, CancellationToken token)
    {
        var text = console.Text;
        var tdata = arguments.TdataPath ?? DefaultTdataPath(token);
        if (!Directory.Exists(tdata))
        {
            throw new CommandLineException(new UiMessage("CliInvalidTdata", tdata));
        }

        var passcode = arguments.Passcode ?? ReadPasscode(console, token);

        var source = Path.GetFullPath(tdata);
        console.Info(text.Format("CliTdata", source));
        var cacheSource = LocalKeyLoader.LoadProfiles(source, passcode, text.Language == UiLanguage.English ? console.Info : console.Debug, token);
        if (cacheSource.FirstKeyLength is { } length) { console.Info(text.Format("CliLocalKey", length)); }

        if (arguments.ListOnly)
        {
            return Inventory(cacheSource, arguments, console, token);
        }

        var options = new ExtractionOptions
        {
            OutputDirectory = arguments.OutputDirectory,
            Accounts = arguments.Accounts,
            Databases = arguments.Databases,
            MinimumSize = arguments.MinimumSize,
            MaximumSize = arguments.MaximumSize,
            KeepUnknownContent = arguments.KeepUnknown,
            Kinds = arguments.Kinds,
            MinimumCoverage = arguments.MinimumCoverage,
            RequireStreamHeader = arguments.RequireStreamHeader,
            MaxFilesPerDatabase = arguments.Limit,
            MaxDegreeOfParallelism = arguments.Threads,
            ScanOrphans = !arguments.NoOrphans,
            ComputeHashes = !arguments.NoHash,
            DatedFileNames = arguments.DatedNames,
            MarkPartialFiles = !arguments.NoPartialSuffix,
            IncludeOldVersions = !arguments.LiveVersionOnly,
            WriteManifest = true,
            WriteJsonManifest = arguments.JsonManifest,
            WriteHtmlReport = arguments.HtmlReport,
            ReportLanguage = text.Language,
            Log = console.IsVerbose ? console.Debug : null,
            Progress = new ConsoleProgress(text),
            CancellationToken = token,
        };

        // The engine writes manifest.csv, skipped.csv and, when asked,
        // manifest.json and index.html next to the recovered files.
        try
        {
            var report = new ExtractionEngine(options).Run(cacheSource, console.Warn);
            PrintReport(report);
            if (report.HasWriteFailures) { return 1; }
            if (!report.HasReadableIndex && report.Items.Count == 0)
            {
                return ReportUnreadableIndexes(console, report.LockedProfile);
            }
            return 0;
        }
        catch (ExtractionCancelledException error)
        {
            PrintReport(error.Report);
            return ReportCancellation(console);
        }

        void PrintReport(ExtractionReport report)
        {
            if (console.IsVerbose) { PrintFileLog(report, console); }
            ConsoleSummary.Print(report, console, source);
            foreach (var failure in report.ReportFailures)
            {
                console.Warn(text.Format("ExportReportFileFailed", failure.FileName, text.Describe(failure.Error)));
            }
        }
    }

    // Log the final outcomes, after the engine has tried any alternate copies.
    private static void PrintFileLog(ExtractionReport report, SystemConsole console)
    {
        var text = console.Text;
        foreach (var item in report.Items)
        {
            console.Debug(text.Format("CliVerboseSaved", item.RelativePath, Format.Bytes(item.Size)));
        }
        foreach (var item in report.Skipped)
        {
            var reference = item.Key.IsValid ? item.Key.ToString() : item.Place;
            console.Debug(text.Format("CliVerboseSkipped", item.Account, item.Database, reference, text["CliSkip" + item.Reason]));
        }
    }

    private static int ReportCancellation(SystemConsole console)
    {
        console.Error(console.Text["CliCancelled"]);
        return 130;
    }

    private static int Inventory(CacheSource source, CommandLineArguments arguments, SystemConsole console, CancellationToken token)
    {
        var text = console.Text;
        var discovery = source.Discover(arguments.Accounts, arguments.Databases, token);
        foreach (var warning in discovery.Warnings) { console.Warn(warning.Render(text)); }
        if (discovery.Databases.Count == 0)
        {
            if (discovery.LockedProfile is { } locked) { throw locked; }
            if (discovery.Warnings.Count == 0) { return 0; }
            console.Error(text.Format("CliError", text["NoUsableCacheProfiles"]));
            return 1;
        }
        var hasReadableIndex = false;
        foreach (var database in discovery.Databases)
        {
            token.ThrowIfCancellationRequested();
            var versions = CacheVersionStore.SelectGenerations(database.Path, !arguments.LiveVersionOnly, console.Warn, token, text);
            console.Info(text.Format("CliInventoryDatabase", database, versions.Count));
            foreach (var version in versions)
            {
                token.ThrowIfCancellationRequested();
                if (version.BinlogPath is null)
                {
                    console.Info(text.Format("CliInventoryNoIndex", version.Number));
                    continue;
                }
                var parsed = CacheIndexReader.ReplayGeneration(version, database.LocalKey, CacheRecordLayout.MaxEntrySize, token,
                    warning => console.Warn(warning.Render(text)), reportFallback: !arguments.LiveVersionOnly)?.Primary;
                token.ThrowIfCancellationRequested();
                if (parsed is not null)
                {
                    hasReadableIndex |= parsed.HasReadableIndex;
                    console.Info(text.Format("CliInventoryVersion", version.Number, parsed.Entries.Count,
                        parsed.RecordsRead, parsed.Header.TrackEstimatedTime));
                }
            }
        }

        token.ThrowIfCancellationRequested();
        return hasReadableIndex ? 0 : ReportUnreadableIndexes(console, discovery.LockedProfile);
    }

    private static int ReportUnreadableIndexes(SystemConsole console, LocalBlobCipher.WrongPasscodeException? locked)
    {
        if (locked is not null) { throw locked; }
        console.Error(console.Text.Format("CliError", console.Text["UnreadableIndexes"]));
        return 1;
    }

    private static string DefaultTdataPath(CancellationToken cancellationToken)
    {
        var workingSource = Path.Combine(Environment.CurrentDirectory, "tdata");
        if (LocalKeyLoader.HasKeyFile(workingSource, cancellationToken)) { return workingSource; }

        var probe = new DirectoryInfo(AppContext.BaseDirectory);
        for (var level = 0; level < 4 && probe is not null; level++, probe = probe.Parent)
        {
            var candidate = Path.Combine(probe.FullName, "tdata");
            if (LocalKeyLoader.HasKeyFile(candidate, cancellationToken)) { return candidate; }
        }

        return workingSource;
    }

    private static string ReadPasscode(SystemConsole console, CancellationToken token)
    {
        var supplied = Environment.GetEnvironmentVariable("TMR_PASSCODE");
        if (!string.IsNullOrEmpty(supplied)) { return supplied; }

        console.Info(console.Text["CliPasscodePrompt"]);
        return console.ReadPasscode(token);
    }
}

/// <summary>Raised for bad command-line input.</summary>
public sealed class CommandLineException : Exception
{
    private readonly UiMessage? _message;

    public CommandLineException(string message) : base(message) { }

    internal CommandLineException(UiMessage message) : base(message.Render(UiText.English)) => _message = message;

    internal string Describe(UiText text) => _message?.Render(text) ?? Message;
}
