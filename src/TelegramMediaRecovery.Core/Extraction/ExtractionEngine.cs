using System.Collections.Concurrent;
using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Containers;
using TelegramMediaRecovery.Core.Crypto;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;
using TelegramMediaRecovery.Core.Reporting;

namespace TelegramMediaRecovery.Core.Extraction;

/// <summary>Counts for the scope of a run. A null count means that measurement is unavailable or does not apply.</summary>
public readonly record struct RecoveryRunCounts(int Databases, long? BinlogEntries, int? SelectedItems);

/// <summary>
/// Everything a completed run produced: the recovered files, the skips and the
/// per-database statistics.
/// </summary>
public sealed class ExtractionReport
{
    private RecoveryRunCounts? _runCounts;

    /// <summary>The recovered files.</summary>
    public required IReadOnlyList<ExtractedItem> Items { get; init; }

    /// <summary>The values that were considered but not written.</summary>
    public required IReadOnlyList<SkippedItem> Skipped { get; init; }

    /// <summary>Aggregate counters.</summary>
    public required ExtractionCounters Counters { get; init; }

    /// <summary>Per-database binlog statistics, in discovery order.</summary>
    public required IReadOnlyList<DatabaseReport> Databases { get; init; }

    /// <summary>Database, index-entry and selection counts for this run.</summary>
    public RecoveryRunCounts RunCounts
    {
        get => _runCounts ?? new(Databases.Count, Counters.EntriesSeen, SelectedItems: null);
        internal init => _runCounts = value;
    }

    /// <summary>Diagnostics for matching cache profiles that could not be unlocked.</summary>
    public IReadOnlyList<string> SourceWarnings { get; init; } = [];

    internal bool HasReadableIndex { get; init; }
    internal LocalBlobCipher.WrongPasscodeException? LockedProfile { get; init; }

    /// <summary>Output folder that received the files.</summary>
    public required string OutputDirectory { get; init; }

    /// <summary>Wall-clock duration of the run.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Reports that could not be written after the media was published.</summary>
    public IReadOnlyList<ReportWriteFailure> ReportFailures { get; internal set; } = [];

    /// <summary>Whether any media could not be published to the output folder.</summary>
    public bool HasMediaWriteFailures => Skipped.Any(item => item.Reason == SkipReason.OutputWriteFailed);

    /// <summary>Whether any media or report could not be written.</summary>
    public bool HasWriteFailures => ReportFailures.Count != 0 || HasMediaWriteFailures;

    /// <summary>Whether cancellation was observed by the time report publication completed.</summary>
    public bool Cancelled { get; internal set; }

    // Aggregate both values together so rendering a summary takes one pass over the results.
    internal IEnumerable<KeyValuePair<MediaKind, (int Count, long Bytes)>> CategoryTotals =>
        Items.AggregateBy(static item => item.Format.Kind, (Count: 0, Bytes: 0L),
            static (total, item) => (total.Count + 1, checked(total.Bytes + item.Size)));

    /// <summary>Files written, by category.</summary>
    public IReadOnlyDictionary<string, int> ByCategory =>
        CategoryTotals.ToDictionary(static group => group.Key.ToString(), static group => group.Value.Count);

    /// <summary>Bytes written, by category.</summary>
    public IReadOnlyDictionary<string, long> BytesByCategory =>
        CategoryTotals.ToDictionary(static group => group.Key.ToString(), static group => group.Value.Bytes);
}

/// <summary>A cancelled recovery that produced a report for the work completed so far.</summary>
public sealed class ExtractionCancelledException : OperationCanceledException
{
    internal ExtractionCancelledException(ExtractionReport report, OperationCanceledException cause, CancellationToken token)
        : base(cause.Message, cause, token) => Report = report;

    /// <summary>The output and report status available at cancellation.</summary>
    public ExtractionReport Report { get; }
}

/// <summary>Statistics for one cache database.</summary>
/// <param name="Account">Account folder.</param>
/// <param name="Database">Database folder name.</param>
/// <param name="Version">Version folder the live binlog came from, or -1.</param>
/// <param name="TrackEstimatedTime">Whether the binlog carried timestamps.</param>
/// <param name="RecordsRead">Records framed by the binlog parser.</param>
/// <param name="LiveEntries">Keys that survived to the end of the live binlog.</param>
/// <param name="OlderVersionEntries">Entries contributed only by stale version folders.</param>
/// <param name="OrphanFilesRecovered">Place files recovered that no entry referenced.</param>
/// <param name="Warnings">Human-readable notes collected while parsing.</param>
public readonly record struct DatabaseReport(
    string Account,
    string Database,
    int Version,
    bool TrackEstimatedTime,
    int RecordsRead,
    int LiveEntries,
    int OlderVersionEntries,
    int OrphanFilesRecovered,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Recovers cached media from a <c>tdata</c> folder.
/// </summary>
/// <remarks>
/// The pipeline is split so that the sequential part stays cheap and only the I/O
/// is parallelised:
/// <list type="number">
///   <item><description>discover the account and cache-database folders;</description></item>
///   <item><description>
///     parse every binlog (one big, sequentially read file each) into live entries;
///   </description></item>
///   <item><description>decrypt and write values on a thread pool.</description></item>
/// </list>
/// Reading older version folders as a fallback is cheap and occasionally rescues
/// files whose place file was written just before a compaction.
/// </remarks>
public sealed class ExtractionEngine
{
    private readonly ExtractionOptions _options;

    public ExtractionEngine(ExtractionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
    }

    /// <summary>De-duplicator for the most recent run. Seeded digests carry over to subsequent runs.</summary>
    public OutputDeduplicator Deduplicator { get; } = new();

    /// <summary>Recovers the default profile or explicitly selected accounts from a single profile with its local key.</summary>
    public ExtractionReport Run(string tdataPath, LocalKey localKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tdataPath);
        ArgumentNullException.ThrowIfNull(localKey);
        return Run(tdataPath, () => new CacheDiscovery(
            CacheDatabaseLocator.DiscoverSingleProfile(tdataPath, _options.Accounts, _options.Databases, _options.CancellationToken)
                .Select(database => new CacheDatabase(database, localKey)).ToArray(),
            [], null));
    }

    /// <summary>Unlocks a <c>tdata</c> folder and recovers matching accounts with the key for each profile.</summary>
    public ExtractionReport RunWithPasscode(string tdataPath, string passcode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tdataPath);
        ArgumentNullException.ThrowIfNull(passcode);
        var source = LocalKeyLoader.LoadProfiles(Path.GetFullPath(tdataPath), passcode, _options.Log, _options.CancellationToken);
        return Run(source);
    }

    internal ExtractionReport Run(CacheSource source, Action<string>? warn = null) => Run(source.Directory,
        () => source.Discover(_options.Accounts, _options.Databases, _options.CancellationToken), warn);

    private ExtractionReport Run(string tdataPath, Func<CacheDiscovery> discover, Action<string>? warn = null)
    {
        var token = _options.CancellationToken;
        token.ThrowIfCancellationRequested();
        var started = DateTimeOffset.Now;
        var discovery = discover();
        var databases = discovery.Databases;
        var text = UiText.For(_options.ReportLanguage);
        var sourceWarnings = discovery.Warnings.Select(warning => warning.Render(text)).ToArray();
        foreach (var warning in sourceWarnings) { (warn ?? _options.Log)?.Invoke(warning); }

        if (databases.Count == 0)
        {
            if (discovery.LockedProfile is { } locked) { throw locked; }
            if (sourceWarnings.Length != 0)
            {
                throw UiText.WithMessageKey(new InvalidOperationException(UiText.English["NoUsableCacheProfiles"]), "NoUsableCacheProfiles");
            }
            throw UiText.WithMessageKey(new InvalidOperationException(
                $"No cache databases (tdata/user_data*/cache|media_cache) were found under {tdataPath}."), "NoCacheDatabases");
        }

        token.ThrowIfCancellationRequested();
        using var output = RecoveryOutput.Open(tdataPath, _options.OutputDirectory, token, reuseEmptyDestination: true);
        var previous = _options.Resume ? PreviousExports.Read(output.DestinationPath, output.DirectoryPath, _options.Log, token) : null;
        var dedup = Deduplicator.BeginRun(previous, deduplicateNew: !_options.Resume || _options.ComputeHashes);
        var namer = new OutputNamer(output.DirectoryPath);
        var counters = new ExtractionCounters();
        var items = new ConcurrentBag<ExtractedItem>();
        var skipped = new ConcurrentBag<SkippedItem>();
        var reports = new List<DatabaseReport>(databases.Count);
        var hasReadableIndex = false;
        OperationCanceledException? interrupted = null;

        try
        {
            for (var index = 0; index < databases.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var database = databases[index];
                var label = database.ToString();
                _options.Trace($"Reading {label} ...");

                var scan = CacheIndexReader.Read(database, database.LocalKey, text, _options.IncludeOldVersions, cancellationToken: token);
                hasReadableIndex |= scan.HasReadableIndex;
                counters.EntriesSeen += scan.Entries.Count;
                var reader = new CacheValueReader(database.LocalKey, scan.VersionDirectories, _options.Log);
                var extractor = new DatabaseExtractor(_options, namer, reader, counters, items, skipped, dedup, database, token);

                try
                {
                    extractor.Run(scan, _options.Progress is null ? null : fraction => ReportProgress(label, index, fraction));
                }
                finally
                {
                    reports.Add(new DatabaseReport(
                        database.Account, database.Name, scan.LiveVersion, scan.TrackEstimatedTime,
                        scan.RecordsRead, scan.LiveEntryCount, scan.OlderVersionEntryCount,
                        extractor.OrphansRecovered, [.. scan.Warnings, .. extractor.Warnings]));
                }

                ReportProgress(label, index + 1);
            }
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            if (items.IsEmpty && skipped.IsEmpty) { throw; }
            interrupted = error;
        }

        return Publish(BuildReport(), interrupted);

        ExtractionReport BuildReport()
        {
            counters.Duplicates = dedup.Duplicates;
            return new ExtractionReport
            {
                Items = [.. items.OrderByDescending(static i => i.Date)],
                Skipped = [.. skipped],
                Counters = counters,
                Databases = reports,
                RunCounts = new(reports.Count, counters.EntriesSeen, SelectedItems: null),
                SourceWarnings = sourceWarnings,
                HasReadableIndex = hasReadableIndex,
                LockedProfile = discovery.LockedProfile,
                OutputDirectory = output.DirectoryPath,
                Duration = DateTimeOffset.Now - started,
            };
        }

        void ReportProgress(string label, int databasesDone, double currentDatabaseFraction = 0) =>
            _options.Progress?.Report(new ExtractionProgress(label, counters.EntriesSeen, Interlocked.Read(ref counters.FilesWritten),
                Interlocked.Read(ref counters.BytesWritten), counters.SkippedTotal, databasesDone, databases.Count)
            {
                CurrentDatabaseFraction = currentDatabaseFraction,
            });
    }

    /// <summary>Finish publishing completed work before surfacing cancellation, even when it arrives during a write.</summary>
    internal ExtractionReport Publish(ExtractionReport report, OperationCanceledException? interrupted = null)
    {
        var token = _options.CancellationToken;
        RecoveryReportWriter.WriteCompletedRun(report, token, _options.WriteManifest,
            _options.WriteJsonManifest, _options.WriteHtmlReport, _options.ReportLanguage);
        if (report.Cancelled)
        {
            throw new ExtractionCancelledException(report, interrupted ?? new OperationCanceledException(token), token);
        }
        return report;
    }
}
