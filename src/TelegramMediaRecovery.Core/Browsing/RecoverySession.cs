using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Crypto;
using TelegramMediaRecovery.Core.Extraction;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;
using TelegramMediaRecovery.Core.Reporting;

namespace TelegramMediaRecovery.Core.Browsing;

/// <summary>
/// Owns a read-only cache session: scan metadata, read an on-demand preview, export selected items.
/// Source checksums are checked again when an item is previewed or exported, since a live client can evict it.
/// </summary>
public sealed class RecoverySession : IDisposable
{
    private const int MaximumPreviewBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan ExternalOpenGrace = TimeSpan.FromMinutes(1);
    private static readonly object SourceFailureKey = new();
    private readonly CacheSource _source;
    private readonly Guid _id = Guid.NewGuid();
    private readonly ConcurrentDictionary<string, RecoveryPreview> _previews = new(StringComparer.Ordinal);
    // A scan owns its entry instances. A remembered location does not keep an expired entry alive.
    private readonly ConditionalWeakTable<CacheEntry, CacheValueReader.VerifiedLocation> _verifiedLocations = new();
    private readonly Lock _lifetime = new();
    private volatile ScanIdentity? _currentScan;
    private long _nextScan;
    private PreviewCleanup.DirectoryLease? _previewDirectory;
    private volatile bool _disposed;
    private long _nextRead;

    /// <summary>Raised on the reading thread when verified coverage, content mapping or catalog metadata changes.</summary>
    public event Action<RecoveryObservation>? Observed;

    public RecoverySession(string source, string passcode = "") : this(source, passcode, default) { }

    public RecoverySession(string source, string passcode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SourcePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        try
        {
            if ((File.GetAttributes(SourcePath) & FileAttributes.Directory) == 0)
            {
                throw UiText.WithMessageKey(new ArgumentException(UiText.English["SourcePathInvalid"], nameof(source)), "SourcePathInvalid");
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw UiText.WithMessageKey(new DirectoryNotFoundException(UiText.English["SourceMissing"], error), "SourceMissing");
        }
        _source = LocalKeyLoader.LoadFromSource(SourcePath, passcode, cancellationToken);
        SourcePath = _source.Directory;
    }

    public string SourcePath { get; }

    /// <summary>Checks that the destination is outside this cache before work starts or the path is saved.</summary>
    public void ValidateExportDestination(string destination) => ValidateExportDestination(destination, CancellationToken.None);

    internal void ValidateExportDestination(string destination, CancellationToken cancellationToken)
        => RecoveryOutput.EnsureOutsideSource(SourcePath, destination, cancellationToken);

    public RecoveryCatalog Scan(IProgress<RecoveryProgress>? progress = null, CancellationToken cancellationToken = default)
        => Scan(progress, cancellationToken, UiLanguage.English);

    /// <summary>Scans the readable cache databases and reports profile warnings in the selected language.</summary>
    public RecoveryCatalog Scan(IProgress<RecoveryProgress>? progress, CancellationToken cancellationToken, UiLanguage warningLanguage)
    {
        ThrowIfDisposed();
        var scan = new ScanIdentity(Interlocked.Increment(ref _nextScan));
        var catalog = CatalogScanner.Scan(_source, scan, progress, cancellationToken, warningLanguage);
        lock (_lifetime)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (_currentScan is { } current && current.Sequence > scan.Sequence)
            {
                throw new InvalidOperationException("A newer scan has already replaced this catalog.");
            }
            _currentScan = scan;
        }
        return catalog;
    }

    /// <summary>Refreshes availability and coverage without materializing a preview file or a contiguous stream.</summary>
    internal void Revalidate(RecoveryItem item, CancellationToken cancellationToken = default) =>
        ReadInMemory(item, out _, cancellationToken, collectBytes: false);

    /// <summary>Reads at most 64 MiB for a bitmap or sticker preview. Nothing is written to disk.</summary>
    public byte[] ReadPreviewBytes(RecoveryItem item, CancellationToken cancellationToken = default) =>
        ReadPreviewBytes(item, out _, cancellationToken);

    /// <summary>Reads the preview and reports the revision of the returned bytes, or a negative revision when superseded.</summary>
    public byte[] ReadPreviewBytes(RecoveryItem item, out long contentRevision, CancellationToken cancellationToken = default) =>
        ReadInMemory(item, out contentRevision, cancellationToken, collectBytes: true);

    private byte[] ReadInMemory(RecoveryItem item, out long contentRevision, CancellationToken cancellationToken, bool collectBytes)
    {
        Validate(item);
        cancellationToken.ThrowIfCancellationRequested();
        var revision = Interlocked.Increment(ref _nextRead);
        var priorExtent = item.VerifiedExtent;
        var knownSize = priorExtent.Written;
        if (collectBytes) { CheckPreviewSize(knownSize); }
        var reader = new CacheValueReader(item.Database, item.Versions, item.Entries, _verifiedLocations, cancellationToken);
        if (!item.IsStream)
        {
            using var value = OpenRequired(reader, item, revision, cancellationToken, out contentRevision);
            return collectBytes ? value.Memory.ToArray() : [];
        }
        var slices = new StreamSliceReader(reader, cancellationToken);
        using var stream = collectBytes ? new MemoryStream((int)knownSize) : null;
        StreamedFilePlanner.Staging? staging = stream is null ? null : StagePreview(stream);
        var plan = StreamedFilePlanner.BuildVerifiedPlan(item.Entries, slices.Open, staging,
            cancellationToken, item.ConfirmedRawTail, priorExtent.Minimum);
        cancellationToken.ThrowIfCancellationRequested();
        ObserveStream(item, revision, plan, cancellationToken, out contentRevision, bytes: stream);
        EnsureReadable(plan.CachedBytes, slices.Failure);
        if (stream is null) { return []; }
        return stream.Length == stream.Capacity ? stream.GetBuffer() : stream.ToArray();
    }

    private static StreamedFilePlanner.Staging StagePreview(MemoryStream stream)
    {
        return new(WriteRange, (offset, bytes) => StreamedFileWriter.TryReadWritten(stream, offset, bytes));

        bool WriteRange(StreamedPart part, ReadOnlyMemory<byte> bytes)
        {
            CheckPreviewSize(part.End);
            if (part.End > stream.Capacity)
            {
                stream.Capacity = (int)Math.Min(MaximumPreviewBytes, Math.Max(part.End, 2L * stream.Capacity));
            }
            stream.Position = part.Offset;
            stream.Write(bytes.Span);
            return true;
        }
    }

    /// <summary>Materializes just the selected media into a disposable temporary file for a local player.</summary>
    public RecoveryPreview CreatePreview(RecoveryItem item, CancellationToken cancellationToken = default) =>
        CreatePreview(item, out _, cancellationToken);

    /// <summary>Materializes a media preview and records the content revision observed by the read.</summary>
    public RecoveryPreview CreatePreview(RecoveryItem item, out long contentRevision, CancellationToken cancellationToken = default)
    {
        Validate(item);
        contentRevision = item.PreviewContentRevision;
        cancellationToken.ThrowIfCancellationRequested();
        var directory = BeginPreviewWrite();
        string? path = null;
        try
        {
            var id = Guid.NewGuid();
            var previewFile = directory.Register($"{id:N}.{item.Format.Extension}");
            path = previewFile;
            var reader = new CacheValueReader(item.Database, item.Versions, item.Entries, _verifiedLocations, cancellationToken);
            var actual = WriteItem(item, reader, previewFile, access => StagedFile.CreateNew(previewFile, access),
                cancellationToken, out contentRevision, out _, computeHash: false);
            cancellationToken.ThrowIfCancellationRequested();
            if (actual.Format.Extension != item.Format.Extension)
            {
                var corrected = directory.Register($"{id:N}.{actual.Format.Extension}");
                try { File.Move(path, corrected); }
                catch { directory.Release(corrected); throw; }
                directory.Release(path);
                path = corrected;
            }
            var previewPath = path;
            var preview = new RecoveryPreview(previewPath, actual.Size, actual.CachedBytes, item, actual.ContentSignature,
                () => ReleasePreview(previewPath),
                () => directory.RetainForExternalOpen(previewPath, DateTimeOffset.UtcNow + ExternalOpenGrace));
            lock (_lifetime)
            {
                ThrowIfDisposed();
                _previews.TryAdd(previewPath, preview);
            }
            return preview;
        }
        catch
        {
            if (path is not null) { directory.Release(path); }
            throw;
        }
        finally { directory.EndWrite(); }
    }

    /// <summary>Preserves the export signature used by callers compiled before report localization.</summary>
    public RecoveryExport Export(IEnumerable<RecoveryItem> selection, string destination,
        IProgress<RecoveryProgress>? progress, CancellationToken cancellationToken) =>
        Export(selection, destination, progress, cancellationToken, UiLanguage.English);

    /// <summary>Exports exactly the selected identities into a new run folder. Existing files are never overwritten.</summary>
    public RecoveryExport Export(IEnumerable<RecoveryItem> selection, string destination,
        IProgress<RecoveryProgress>? progress = null, CancellationToken cancellationToken = default,
        UiLanguage reportLanguage = UiLanguage.English) =>
        Export(selection, destination, progress, cancellationToken, reportLanguage, skipPartialFiles: false);

    /// <summary>Exports selected files, optionally skipping streams with gaps found while reading the current cache.</summary>
    public RecoveryExport Export(IEnumerable<RecoveryItem> selection, string destination,
        IProgress<RecoveryProgress>? progress, CancellationToken cancellationToken, UiLanguage reportLanguage, bool skipPartialFiles) =>
        Export(selection, destination, progress, cancellationToken, reportLanguage, skipPartialFiles, requireExistingFolder: false, out _)!;

    // The desktop can ask for a replacement before any writes if a saved folder is missing or unsafe.
    internal RecoveryExport? TryExportToExistingFolder(IEnumerable<RecoveryItem> selection, string destination,
        IProgress<RecoveryProgress>? progress, CancellationToken cancellationToken, UiLanguage reportLanguage, bool skipPartialFiles,
        out Exception? validationError) =>
        Export(selection, destination, progress, cancellationToken, reportLanguage, skipPartialFiles, requireExistingFolder: true, out validationError);

    private RecoveryExport? Export(IEnumerable<RecoveryItem> selection, string destination, IProgress<RecoveryProgress>? progress,
        CancellationToken cancellationToken, UiLanguage reportLanguage, bool skipPartialFiles, bool requireExistingFolder,
        out Exception? validationError)
    {
        ThrowIfDisposed();
        validationError = null;
        var selected = new List<RecoveryItem>();
        var seen = new HashSet<RecoveryItem>();
        foreach (var item in selection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Validate(item);
            if (seen.Add(item)) { selected.Add(item); }
        }
        if (selected.Count == 0)
        {
            throw new ArgumentException("Select at least one file to export.", nameof(selection));
        }
        // Enumerating a lazy selection can itself trigger a rescan. The first item must still be current.
        Validate(selected[0]);
        using var run = requireExistingFolder
            ? RecoveryOutput.TryOpenExisting(SourcePath, destination, cancellationToken, out validationError)
            : RecoveryOutput.Open(SourcePath, destination, cancellationToken);
        if (run is null) { return null; }
        var output = run.DirectoryPath;
        var started = Stopwatch.StartNew();
        var written = new List<ExtractedItem>();
        var failures = new List<string>();
        var skipped = new List<SkippedItem>();
        var readers = new Dictionary<CacheDatabase, CacheValueReader>();
        var entriesByDatabase = selected.ToLookup(item => item.Database, item => item.Entries);
        var gapObservations = new List<RecoveryGapObservation>();
        try
        {
            foreach (var item in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RecoveryGapObservation? observation = null;
                var source = item.FirstSource;
                RecoveryCoverage? coverage = null;
                try
                {
                    if (!readers.TryGetValue(item.Database, out var reader))
                    {
                        var entries = entriesByDatabase[item.Database].SelectMany(group => group);
                        readers.Add(item.Database, reader = new CacheValueReader(item.Database, item.Versions, entries, _verifiedLocations, cancellationToken));
                    }
                    var file = WriteExportItem(item, reader, output, skipPartialFiles, cancellationToken, out observation, out source, out coverage);
                    if (file is not null) { written.Add(file); }
                    else
                    {
                        skipped.Add(DescribeSkippedItem(item, source.Place, SkipReason.MissingFragments,
                            UiText.For(reportLanguage)["ExportMissingFragments"], coverage));
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    var detail = UiText.For(reportLanguage).Describe(ex);
                    failures.Add($"{item.Name}: {detail}");
                    var failure = ex.Data[SourceFailureKey] is CacheReadFailure readFailure ? readFailure
                        : new CacheReadFailure(ex is IOException or UnauthorizedAccessException ? SkipReason.OutputWriteFailed : SkipReason.Unknown);
                    skipped.Add(DescribeSkippedItem(item, failure.Place ?? source.Place, failure.Reason, detail, coverage));
                }
                if (observation is not null) { gapObservations.Add(observation); }
                var completed = written.Count + skipped.Count;
                if (completed < selected.Count)
                {
                    progress?.Report(new RecoveryProgress("export", completed, selected.Count, written.Count));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Publish reports for the work already completed.
        }
        var counters = new ExtractionCounters
        {
            FilesWritten = written.Count,
            BytesWritten = written.Sum(i => i.Size),
        };
        var report = new ExtractionReport
        {
            Items = written,
            Skipped = skipped,
            Counters = counters,
            Databases = [],
            RunCounts = new(entriesByDatabase.Count, BinlogEntries: null, SelectedItems: selected.Count),
            OutputDirectory = output,
            Duration = started.Elapsed,
        };
        foreach (var item in skipped) { counters.Skip(item.Reason); }
        RecoveryReportWriter.WriteCompletedRun(report, cancellationToken, language: reportLanguage);
        if (progress is not null && written.Count + skipped.Count == selected.Count)
        {
            try { progress.Report(new RecoveryProgress("export", selected.Count, selected.Count, written.Count)); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The completion notification follows publication and cannot change the result.
            }
        }
        return new RecoveryExport(report, failures, report.Cancelled) { GapObservations = gapObservations };
    }

    private static SkippedItem DescribeSkippedItem(RecoveryItem item, PlaceId place, SkipReason reason, string detail,
        RecoveryCoverage? coverage) =>
        new(reason, item.Account, item.DatabaseName, item.Key, place.ToRelativePath(), item.KnownExtent, detail) { CoverageEvidence = coverage };

    private ExtractedItem? WriteExportItem(RecoveryItem item, CacheValueReader reader, string output, bool skipPartialFiles, CancellationToken token,
        out RecoveryGapObservation? observation, out CacheValueSource source, out RecoveryCoverage? coverage)
    {
        observation = null;
        source = item.FirstSource;
        coverage = null;
        using var staging = new StagedFile(Path.Combine(output, "media"));
        var actual = WriteItem(item, reader, staging.Path, staging.Create, token, out _, out coverage, skipPartialFiles, collectCoverage: true);
        source = actual.Source;
        token.ThrowIfCancellationRequested();
        if (actual.HasGaps)
        {
            observation = new RecoveryGapObservation(item, actual.MinimumExpectedSize, actual.CachedBytes);
            if (skipPartialFiles) { return null; }
        }
        if (skipPartialFiles && actual.InspectionLimited)
        {
            throw SourceUnavailable(new(SkipReason.InspectionIncomplete, source.Place), "StreamInspectionIncomplete");
        }
        var directory = Path.Combine(output, item.Account, item.DatabaseName, OutputNamer.FolderFor(actual.Format.Kind));
        Directory.CreateDirectory(directory);
        var extension = actual.HasGaps ? $"partial.{actual.Format.Extension}" : actual.Format.Extension;
        var path = Path.Combine(directory, Path.ChangeExtension(item.Name, extension));
        staging.Publish(path, token);
        return new ExtractedItem(item.Database, source, item.Key, actual.Format, actual.UsesFallbackIndex)
        {
            Size = actual.Size,
            CoverageEvidence = coverage,
            OutputPath = path,
            Sha256 = actual.Sha256,
            Date = actual.LatestUse,
            FragmentCount = actual.Fragments,
            RelativeRoot = output,
        };
    }

    private sealed record WrittenMedia(CacheValueSource Source, MediaFormat Format, DateTimeOffset LatestUse, string Sha256,
        long Size, long CachedBytes, int Fragments, bool HasGaps, byte[]? ContentSignature)
    {
        public long MinimumExpectedSize { get; init; } = Size;
        public bool InspectionLimited { get; init; }
        public bool UsesFallbackIndex { get; init; } = Source.Entry.FromFallbackIndex;
    }

    private WrittenMedia WriteItem(RecoveryItem item, CacheValueReader reader, string path, Func<FileAccess, FileStream> createOutput,
        CancellationToken token, out long contentRevision, out RecoveryCoverage? coverage, bool skipPartialFiles = false,
        bool computeHash = true, bool collectCoverage = false)
    {
        contentRevision = item.PreviewContentRevision;
        coverage = null;
        token.ThrowIfCancellationRequested();
        var revision = Interlocked.Increment(ref _nextRead);
        if (item.IsStream)
        {
            var priorExtent = item.VerifiedExtent;
            var slices = new StreamSliceReader(reader, token);
            var actual = StreamedFileWriter.Recover(item.Entries, slices.Open, () => createOutput(FileAccess.ReadWrite),
                priorExtent.Written, skipPartialFiles, computeHash, token, minimumExpectedSize: priorExtent.Minimum, priorRawTail: item.ConfirmedRawTail);
            var plan = actual.Plan;
            var media = ObserveStream(item, revision, plan, token, out contentRevision, path: path, hash: actual.Sha256);
            var minimumExpectedSize = Math.Max(plan.MinimumExpectedSize, item.VerifiedExtent.Minimum);
            if (collectCoverage) { coverage = RecoveryCoverage.ForStream(plan, minimumExpectedSize); }
            EnsureReadable(plan.CachedBytes, slices.Failure);
            return new WrittenMedia(plan.FirstSource, media!.Format, plan.LatestUse, actual.Sha256, plan.FileSize, plan.CachedBytes,
                plan.Fragments.Count, plan.CachedBytes < minimumExpectedSize, media.ContentSignature)
            {
                MinimumExpectedSize = minimumExpectedSize,
                InspectionLimited = plan.InspectionLimited,
                UsesFallbackIndex = plan.UsesFallbackIndex,
            };
        }
        using var value = OpenRequired(reader, item, revision, token, out contentRevision);
        var bytes = value.Memory;
        if (collectCoverage) { coverage = RecoveryCoverage.ForIndexedValue(bytes.Length); }
        token.ThrowIfCancellationRequested();
        using var output = createOutput(FileAccess.Write);
        output.Write(bytes.Span);
        var sha256 = computeHash ? ContentDigest.Compute(bytes.Span) : string.Empty;
        var source = value.SourceOf(item.FirstSource.Entry);
        return new WrittenMedia(source, item.Format, source.Entry.EstimatedLastUse, sha256, bytes.Length, bytes.Length, 1, false, null);
    }

    private CacheValueLease OpenRequired(CacheValueReader reader, RecoveryItem item, long revision, CancellationToken token, out long contentRevision)
    {
        var value = reader.Open(item.Entries[0], token, out var failure);
        try
        {
            contentRevision = Observe(item, revision, item.Size, value?.Memory.Length ?? 0);
            return value ?? throw SourceUnavailable(failure, "CacheEntryUnavailable");
        }
        catch
        {
            value?.Dispose();
            throw;
        }
    }

    private VerifiedStreamRead? ObserveStream(RecoveryItem item, long revision, StreamedFilePlan plan, CancellationToken token,
        out long contentRevision, Stream? bytes = null, string? path = null, string? hash = null)
    {
        item.RememberRawTail(plan.ConfirmedRawTail);
        var stream = plan.CachedBytes == 0 ? null : VerifiedStreamRead.FromPlan(plan, item.KnownFormat);
        if (stream is null)
        {
            contentRevision = Observe(item, revision, plan.FileSize, 0, plan.MinimumExpectedSize, plan.TailLayoutUncertain,
                verifiedExtent: plan.VerifiedExtent);
            return null;
        }
        if (string.IsNullOrEmpty(hash) && bytes?.Length == plan.FileSize && stream.Format.Kind is (MediaKind.Image or MediaKind.Animation)
            && item.NeedsContentHash(stream.ContentSignature))
        {
            hash = ContentDigest.Compute(bytes, token);
        }
        if (!_previews.IsEmpty)
        {
            // A different winning fragment can still contain identical output bytes. Compare the actual
            // materializations on the reading thread only when the inexpensive range comparison differs.
            foreach (var (_, preview) in _previews)
            {
                if (!preview.NeedsContentComparison(item, plan, stream.ContentSignature)) { continue; }
                if (string.IsNullOrEmpty(hash))
                {
                    hash = bytes?.Length == plan.FileSize ? ContentDigest.Compute(bytes, token)
                        : path is null ? null : RecoveryPreview.TryHashFile(path, plan.FileSize, token);
                    if (hash is null) { break; }
                }
                preview.RememberContentHash(token);
            }
        }
        if (!string.IsNullOrEmpty(hash)) { stream = stream with { ContentHash = hash }; }
        contentRevision = Observe(item, revision, plan.FileSize, plan.CachedBytes, plan.MinimumExpectedSize, plan.TailLayoutUncertain,
            stream: stream, verifiedExtent: plan.VerifiedExtent, inspectionLimited: plan.InspectionLimited);
        return stream;
    }

    private long Observe(RecoveryItem item, long revision, long size, long cachedBytes, long minimumExpectedSize = 0,
        bool tailLayoutUncertain = false, VerifiedStreamRead? stream = null, VerifiedStreamExtent? verifiedExtent = null,
        bool inspectionLimited = false)
    {
        var (change, contentRevision) = item.RecordRead(revision, size, cachedBytes, minimumExpectedSize, tailLayoutUncertain, stream,
            verifiedExtent, inspectionLimited);
        if (change is not null) { Observed?.Invoke(change); }
        return contentRevision;
    }

    private static InvalidDataException SourceUnavailable(CacheReadFailure failure, string messageKey)
    {
        var error = UiText.WithMessageKey(new InvalidDataException(UiText.English[messageKey]), messageKey);
        error.Data[SourceFailureKey] = failure;
        return error;
    }

    private static void EnsureReadable(long cachedBytes, CacheReadFailure failure)
    {
        if (cachedBytes == 0)
        {
            if (failure.Reason == SkipReason.PlaceFileMissing) { failure = failure with { Reason = SkipReason.MissingFragments }; }
            throw SourceUnavailable(failure, "CachedFragmentsUnavailable");
        }
    }

    private static void CheckPreviewSize(long size)
    {
        if (size > MaximumPreviewBytes)
        {
            throw UiText.InvalidData("PreviewImageTooLarge");
        }
    }

    /// <summary>Resumes deletion of owned preview files left by previous processes.</summary>
    public static void CleanupAbandonedPreviews() => PreviewCleanup.Resume(PreviewCleanup.Root);

    private PreviewCleanup.DirectoryLease BeginPreviewWrite()
    {
        lock (_lifetime)
        {
            ThrowIfDisposed();
            if (_previewDirectory is null)
            {
                var root = PreviewCleanup.Root;
                RecoveryOutput.EnsureOutsideSource(SourcePath, PreviewCleanup.DirectoryPath(root, _id));
                _previewDirectory = PreviewCleanup.OpenDirectory(root, _id);
            }
            _previewDirectory.BeginWrite();
            return _previewDirectory;
        }
    }

    private void Validate(RecoveryItem item)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(item);
        if (item.Scan != _currentScan)
        {
            throw new ArgumentException("This item belongs to a different or expired scan.", nameof(item));
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private void ReleasePreview(string path)
    {
        if (_previews.TryRemove(path, out _))
        {
            _previewDirectory!.Release(path);
        }
    }

    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed) { return; }
            _disposed = true;
        }
        foreach (var path in _previews.Keys) { ReleasePreview(path); }
        _previewDirectory?.Dispose();
    }
}
