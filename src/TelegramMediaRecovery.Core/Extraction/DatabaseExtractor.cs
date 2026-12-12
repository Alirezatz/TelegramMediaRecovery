using System.Collections.Concurrent;
using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Containers;
using TelegramMediaRecovery.Core.Crypto;
using TelegramMediaRecovery.Core.Localization;
using TelegramMediaRecovery.Core.Media;

namespace TelegramMediaRecovery.Core.Extraction;

/// <summary>
/// Runs the actual extraction for one cache database.
/// </summary>
/// <remarks>
/// <para>
/// Two shapes exist and they need different strategies:
/// </para>
/// <list type="bullet">
///   <item><description>
///     <b><c>cache</c></b> &mdash; every entry is one self-contained file (a photo,
///     a GIF, a sticker, a small video). Handled value by value, in parallel.
///   </description></item>
///   <item><description>
///     <b><c>media_cache</c></b> &mdash; one file is spread over many entries:
///     a header slice plus up to 511 data slices. Entries that share a base file key are
///     stitched back together with <see cref="StreamedFilePlanner"/> and written
///     with <see cref="StreamedFileWriter"/>, which never materialises a whole
///     video in memory.
///   </description></item>
/// </list>
/// <para>
/// Both paths verify the XXH32 checksum of every value before it is used, so a
/// wrong version folder can never inject garbage into the output.
/// </para>
/// </remarks>
internal sealed class DatabaseExtractor(
    ExtractionOptions options,
    OutputNamer namer,
    CacheValueReader reader,
    ExtractionCounters counters,
    ConcurrentBag<ExtractedItem> items,
    ConcurrentBag<SkippedItem> skipped,
    OutputDeduplicator.Run dedup,
    CacheDatabase database,
    CancellationToken token)
{
    private readonly long _maximumFileSize = options.MaximumSize > 0 ? options.MaximumSize : long.MaxValue;
    private int _writtenThisDatabase;
    private int AvailableSlots => options.MaxFilesPerDatabase > 0 ? options.MaxFilesPerDatabase - _writtenThisDatabase : int.MaxValue;
    private string FileLimitDetail => $"the per-database limit is {options.MaxFilesPerDatabase}";

    /// <summary>Files recovered by the orphan scan for this database.</summary>
    public int OrphansRecovered { get; private set; }

    /// <summary>Source directories that disappeared or became unreadable during the orphan scan.</summary>
    public List<string> Warnings { get; } = [];

    public void Run(CacheIndexSnapshot index, Action<double>? reportProgress)
    {
        token.ThrowIfCancellationRequested();
        if (database.IsMediaCache)
        {
            RunCandidates(StreamedFilePlanner.GroupByFile(index.Entries), ProcessGroup, reportProgress);
        }
        else
        {
            RunCandidates(index.Entries, ProcessEntry, reportProgress);
        }

        if (options.ScanOrphans) { RunOrphanScan(index); }

        void ProcessGroup(IGrouping<CacheKey, CacheEntry> group, bool atLimit)
        {
            if (atLimit) { Skip(SkipReason.LimitReached, group.Key, string.Empty, null, FileLimitDetail); }
            else { WriteStream(group); }
        }
    }

    private void RunCandidates<T>(IReadOnlyList<T> candidates, Action<T, bool> process, Action<double>? reportProgress)
    {
        const int progressInterval = 64;
        var next = 0;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Degree(),
            CancellationToken = token,
        };

        while (next < candidates.Count)
        {
            // Each candidate can write one file at most. Wait for the batch to finish
            // before using slots left by missing values, filters, or duplicate content.
            var slots = AvailableSlots;
            var batchSize = candidates.Count - next;
            if (slots > 0) { batchSize = Math.Min(batchSize, slots); }
            if (reportProgress is not null) { batchSize = Math.Min(batchSize, progressInterval - next % progressInterval); }
            var end = next + batchSize;
            if (slots == 0 || batchSize == 1 || parallelOptions.MaxDegreeOfParallelism == 1)
            {
                for (var index = next; index < end; index++) { ProcessAt(index, slots == 0); }
            }
            else { Parallel.For(next, end, parallelOptions, ProcessAvailable); }
            next = end;

            // No worker is updating counters while the caller observes or cancels this batch.
            if (reportProgress is not null && next % progressInterval == 0)
            {
                // The engine reports completion. Keep the last cancellation point when
                // an orphan scan is still pending, counting that scan as one remaining step.
                var indexedDone = next == candidates.Count;
                if (indexedDone && !options.ScanOrphans) { break; }
                reportProgress((double)next / (indexedDone ? next + 1L : candidates.Count));
                token.ThrowIfCancellationRequested();
            }
        }

        void ProcessAvailable(int index) => ProcessAt(index, atLimit: false);

        void ProcessAt(int index, bool atLimit)
        {
            token.ThrowIfCancellationRequested();
            process(candidates[index], atLimit);
        }
    }

    /// <summary>
    /// Recovers TDEF files that exist on disk but are no longer referenced by any
    /// live binlog entry.
    /// </summary>
    /// <remarks>
    /// This is not paranoia: the client deletes a place file lazily, deletes the
    /// binlog record immediately, and can be killed in between, so an account can
    /// accumulate hundreds of files that are perfectly readable and not in any
    /// index. They are exactly the ones a user who "lost" a photo still has on
    /// disk.
    /// </remarks>
    private void RunOrphanScan(CacheIndexSnapshot index)
    {
        var maximumSize = (int)Math.Min(options.MaxEntrySize, _maximumFileSize);
        var claimed = new HashSet<PlaceId>();
        var unresolved = new Dictionary<PlaceId, SkippedItem>();
        try
        {
            foreach (var directory in index.VersionDirectories)
            {
                token.ThrowIfCancellationRequested();

                var version = CacheVersionStore.NumberFromDirectory(directory) ?? -1;
                foreach (var file in EnumeratePlaceFiles(directory))
                {
                    token.ThrowIfCancellationRequested();
                    var relativePath = Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/');
                    if (!PlaceId.TryParseRelativePath(relativePath, out var place)
                        || index.IndexedPlaces.Contains(place) || claimed.Contains(place)) { continue; }
                    var hasSlot = AvailableSlots > 0;
                    if (reader.ReadOrphan(file, maximumSize, token, readPayload: hasSlot) is not { } raw) { continue; }

                    if (!unresolved.ContainsKey(place)) { counters.OrphanCandidates++; }
                    var failure = RecoverOrphan(raw, relativePath, version, maximumSize, hasSlot);
                    if (failure is { Reason: not (SkipReason.Duplicate or SkipReason.AlreadyExtracted or SkipReason.LimitReached) } retryable)
                    {
                        // Another generation may hold an intact or usable copy of this place.
                        // Keep a write failure visible when no copy can ultimately be published.
                        if (!unresolved.TryGetValue(place, out var first)
                            || first.Reason != SkipReason.OutputWriteFailed && retryable.Reason == SkipReason.OutputWriteFailed)
                        {
                            unresolved[place] = retryable;
                        }
                        continue;
                    }

                    claimed.Add(place);
                    var hadFailure = unresolved.Remove(place, out var previousFailure);
                    if (failure is { } final)
                    {
                        RecordSkip(hadFailure && final.Reason == SkipReason.LimitReached ? previousFailure : final);
                    }
                }
            }
        }
        finally
        {
            foreach (var failure in unresolved.Values) { RecordSkip(failure); }
        }
    }

    private SkippedItem? RecoverOrphan(RawCacheValue raw, string place, int version, int maximumSize, bool hasSlot)
    {
        RecoveryCoverage? coverage = null;
        SkippedItem Failure(SkipReason reason, long? size, string? detail = "orphan file") =>
            new(reason, Account, Database, default, place, size, detail) { CoverageEvidence = coverage };

        var (value, payloadSize, date, readFailure) = raw;
        if (!hasSlot && readFailure is null)
        {
            return payloadSize < options.MinimumSize ? Failure(SkipReason.TooSmall, payloadSize)
                : Failure(SkipReason.LimitReached, payloadSize, FileLimitDetail);
        }
        if (value is null)
        {
            return Failure(readFailure ?? SkipReason.PlaceFileUnreadable, payloadSize,
                readFailure == SkipReason.TooLarge ? $"larger than {maximumSize} bytes" : "orphan file");
        }

        var verifiedLength = TdefFile.MinimumUnpaddedLength(value.Length);
        var (format, containerMinimum, inspectionLimited) = MediaSniffer.InspectOrphan(value, (int)verifiedLength);
        var minimumExpectedSize = Math.Max(verifiedLength, containerMinimum);
        coverage = RecoveryCoverage.ForOrphan(value.Length, verifiedLength, minimumExpectedSize, inspectionLimited);
        if (ExcludedFormat(format) is { } excluded) { return Failure(excluded, value.Length); }
        if (value.Length < options.MinimumSize) { return Failure(SkipReason.TooSmall, value.Length); }

        if (database.IsMediaCache && options.RequireStreamHeader)
        {
            return Failure(SkipReason.PlaceFileMissing, value.Length, "no index identifies this orphan as a header slice");
        }
        if (database.IsMediaCache && coverage.Coverage < options.MinimumCoverage)
        {
            // The padded length is an upper bound. It can establish a shortfall but cannot prove coverage.
            if ((double)value.Length / minimumExpectedSize < options.MinimumCoverage)
            {
                return Failure(SkipReason.MostlyMissing, value.Length, $"at most {value.Length} of at least {minimumExpectedSize} bytes are cached");
            }
            return Failure(SkipReason.InspectionIncomplete, value.Length,
                UiText.For(options.ReportLanguage).Format("OrphanCoverageUnverified", verifiedLength, minimumExpectedSize));
        }
        if (database.IsMediaCache && options.MinimumCoverage >= 1 && inspectionLimited)
        {
            return Failure(SkipReason.InspectionIncomplete, value.Length, "some cached container headers could not be checked");
        }

        var digest = Hash(value);
        string? path;
        SkipReason duplicate;
        try { path = WriteValueFile(value, format, digest, date, coverage, out duplicate); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(SkipReason.OutputWriteFailed, value.Length, ex.Message);
        }
        if (path is null) { return Failure(duplicate, value.Length, digest); }

        Track(new ExtractedItem
        {
            Account = Account,
            Database = Database,
            Source = "orphan",
            Key = default,
            Place = place,
            Version = version,
            StoredSize = value.Length,
            Size = value.Length,
            CoverageEvidence = coverage,
            Format = format,
            OutputPath = path,
            Sha256 = options.ComputeHashes ? digest : null,
            Date = date,
            FragmentCount = 1,
            RelativeRoot = namer.Root,
        });
        OrphansRecovered++;
        return null;
    }

    private IEnumerable<string> EnumeratePlaceFiles(string directory)
    {
        foreach (var bucket in EnumerateAvailable(directory, Directory.EnumerateDirectories))
        {
            foreach (var file in EnumerateAvailable(bucket, Directory.EnumerateFiles))
            {
                yield return file;
            }
        }
    }

    private IEnumerable<string> EnumerateAvailable(string directory, Func<string, IEnumerable<string>> enumerate)
    {
        IEnumerator<string>? entries = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    entries ??= enumerate(directory).GetEnumerator();
                    if (!entries.MoveNext()) { break; }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    var warning = $"Could not enumerate {directory}: {error.Message}";
                    Warnings.Add(warning);
                    options.Log?.Invoke(warning);
                    break;
                }
                yield return entries.Current;
            }
        }
        finally { entries?.Dispose(); }
    }

    private int Degree() =>
        options.MaxDegreeOfParallelism > 0 ? options.MaxDegreeOfParallelism : Math.Clamp(Environment.ProcessorCount, 1, 4);

    private void ProcessEntry(CacheEntry entry, bool atLimit)
    {
        var maximumSize = Math.Min(_maximumFileSize, options.MaxEntrySize);
        if (entry.Size > maximumSize)
        {
            Skip(SkipReason.TooLarge, entry, $"larger than {maximumSize} bytes");
            return;
        }
        if (entry.Size < options.MinimumSize)
        {
            Skip(SkipReason.TooSmall, entry, $"smaller than {options.MinimumSize} bytes");
            return;
        }
        if (atLimit)
        {
            Skip(SkipReason.LimitReached, entry, FileLimitDetail);
            return;
        }

        using var value = reader.Open(entry, token, out var failure);
        if (value is null)
        {
            Skip(failure.Reason, entry.Key, (failure.Place ?? entry.Place).ToRelativePath(), entry.Size);
            return;
        }
        WriteValue(value.SourceOf(entry), value.Memory.Span);
    }

    private void WriteValue(CacheValueSource source, ReadOnlySpan<byte> value)
    {
        var entry = source.Entry;
        var format = MediaSniffer.DetectPrefix(value);
        var coverage = RecoveryCoverage.ForIndexedValue(value.Length);

        if (ExcludedFormat(format) is { } excluded)
        {
            var detail = excluded == SkipReason.NotRecognisedMedia ? $"first bytes {MediaSniffer.Describe(value)}"
                : $"kind {format.Kind} is filtered out";
            Skip(excluded, entry.Key, source.Place.ToRelativePath(), entry.Size, detail, coverage);
            return;
        }

        var digest = Hash(value);
        string? path;
        SkipReason duplicate;
        try { path = WriteValueFile(value, format, digest, entry.EstimatedLastUse, coverage, out duplicate); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Skip(SkipReason.OutputWriteFailed, entry.Key, source.Place.ToRelativePath(), entry.Size, ex.Message, coverage);
            return;
        }
        if (path is null)
        {
            Skip(duplicate, entry.Key, source.Place.ToRelativePath(), entry.Size, digest, coverage);
            return;
        }

        Track(new ExtractedItem(database, source, entry.Key, format, entry.FromFallbackIndex)
        {
            Size = value.Length,
            CoverageEvidence = coverage,
            OutputPath = path,
            Sha256 = options.ComputeHashes ? digest : null,
            Date = entry.EstimatedLastUse,
            RelativeRoot = namer.Root,
        });
    }

    private void WriteStream(IGrouping<CacheKey, CacheEntry> group)
    {
        var slices = new StreamSliceReader(reader, token, options.MaxEntrySize);
        SkippedItem? rejected = null;
        StreamedFilePlan? evaluated = null;
        RecoveryCoverage? coverage = null;
        using var staging = new StagedFile(Path.Combine(namer.Root, "stream"));
        try
        {
            var actual = StreamedFileWriter.Recover(group, slices.Open, () => staging.Create(FileAccess.ReadWrite), minimumSize: 0, skipPartialFiles: false,
                options.NeedsContentHash, token, AcceptPlan, MaximumStreamStagingExtent(group));
            if (rejected is { } skip)
            {
                RecordSkip(skip);
                if (skip.Reason == SkipReason.MostlyMissing) { options.Trace($"{skip.Key}: {skip.Detail}, skipping."); }
                return;
            }

            var plan = actual.Plan;
            var source = plan.FirstSource;
            var format = plan.Format;
            token.ThrowIfCancellationRequested();
            coverage = RecoveryCoverage.ForStream(plan);
            var evidence = coverage?.Evidence;
            if (dedup.FindDuplicate(actual.Sha256, plan.FileSize, evidence) is { } duplicate)
            {
                Skip(duplicate, plan.BaseKey, source.Place.ToRelativePath(), plan.FileSize, actual.Sha256, coverage);
                return;
            }
            var path = namer.NextPath(Account, Database, format.Kind, format.Extension, plan.LatestUse,
                options.DatedFileNames, options.MarkPartialFiles && plan.HasGaps);
            if (!dedup.TryPublish(actual.Sha256, staging, path, token, evidence))
            {
                Skip(SkipReason.Duplicate, plan.BaseKey, source.Place.ToRelativePath(), plan.FileSize, actual.Sha256, coverage);
                return;
            }
            Track(new ExtractedItem(database, source, plan.BaseKey, format, plan.UsesFallbackIndex)
            {
                Size = plan.FileSize,
                CoverageEvidence = coverage,
                OutputPath = path,
                Sha256 = options.ComputeHashes ? actual.Sha256 : null,
                Date = plan.LatestUse,
                FragmentCount = plan.Fragments.Count,
                RelativeRoot = namer.Root,
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            var place = evaluated is { Ranges.Count: > 0 } plan ? plan.FirstSource.Place.ToRelativePath() : string.Empty;
            if (coverage is null && evaluated is not null) { coverage = RecoveryCoverage.ForStream(evaluated); }
            var reason = ex is IOException or UnauthorizedAccessException ? SkipReason.OutputWriteFailed : SkipReason.Unknown;
            Skip(reason, group.Key, place, evaluated is { Ranges.Count: > 0 } ? evaluated.FileSize : null, ex.Message, coverage);
            options.Log?.Invoke($"{group.Key}: could not write output: {ex.Message}");
        }

        bool AcceptPlan(StreamedFilePlan plan)
        {
            evaluated = plan;
            rejected = StreamRejection(plan, slices);
            return rejected is null;
        }
    }

    private long MaximumStreamStagingExtent(IGrouping<CacheKey, CacheEntry> entries)
    {
        if (options.RequireStreamHeader && !entries.Any(e => e.Key == entries.Key && e.Size <= options.MaxEntrySize)) { return 0; }
        if (!(options.MinimumCoverage > 0)) { return _maximumFileSize; }
        // Even a fully recovered group cannot cover more bytes than its indexed values contain.
        // Offsets beyond this bound cannot pass the final coverage check. Round the bound upwards.
        var available = entries.Where(e => e.Size <= options.MaxEntrySize).Sum(e => (long)e.Size);
        var limit = Math.Ceiling(Math.BitIncrement(available / options.MinimumCoverage));
        return limit < _maximumFileSize ? (long)limit : _maximumFileSize;
    }

    private string? WriteValueFile(ReadOnlySpan<byte> value, MediaFormat format, string? digest, DateTimeOffset date,
        RecoveryCoverage coverage, out SkipReason duplicate)
    {
        duplicate = SkipReason.Duplicate;
        var evidence = coverage.Evidence;
        if (dedup.FindDuplicate(digest, value.Length, evidence) is { } reason) { duplicate = reason; return null; }

        var path = namer.NextPath(Account, Database, format.Kind, format.Extension, date, options.DatedFileNames,
            options.MarkPartialFiles && evidence.IsPartial);
        using var staging = new StagedFile(path);
        token.ThrowIfCancellationRequested();
        using (var stream = staging.Create()) { stream.Write(value); }
        token.ThrowIfCancellationRequested();
        return dedup.TryPublish(digest, staging, path, token, evidence) ? path : null;
    }

    private SkippedItem? StreamRejection(StreamedFilePlan plan, StreamSliceReader slices)
    {
        SkippedItem Reject(SkipReason reason, string detail, PlaceId? failedPlace = null) => new(reason, Account, Database, plan.BaseKey,
            failedPlace?.ToRelativePath() ?? (plan.Ranges.Count == 0 ? string.Empty : plan.FirstSource.Place.ToRelativePath()),
            plan.Ranges.Count == 0 ? null : plan.FileSize, detail)
        {
            CoverageEvidence = RecoveryCoverage.ForStream(plan),
        };

        if (plan.CachedBytes == 0)
        {
            return Reject(slices.Failure.Reason, "no cached slices could be read and verified", slices.Failure.Place);
        }
        if (options.RequireStreamHeader && !plan.HasHeader)
        {
            var failure = slices.HeaderFailure ?? new CacheReadFailure(SkipReason.PlaceFileMissing);
            var detail = failure.Reason switch
            {
                SkipReason.PlaceFileMissing => "the header slice is gone",
                SkipReason.TooLarge => $"the header slice is larger than {options.MaxEntrySize} bytes",
                _ => "the header slice could not be read and verified",
            };
            return Reject(failure.Reason, detail, failure.Place);
        }
        if (plan.FileSize > _maximumFileSize)
        {
            return Reject(SkipReason.TooLarge, $"larger than {_maximumFileSize} bytes");
        }
        if (plan.CachedBytes < options.MinimumSize)
        {
            return Reject(SkipReason.TooSmall, $"only {plan.CachedBytes} cached bytes");
        }
        if (plan.Coverage < options.MinimumCoverage)
        {
            return Reject(SkipReason.MostlyMissing, $"only {plan.CachedBytes} of at least {plan.MinimumExpectedSize} bytes are cached");
        }
        if (options.MinimumCoverage >= 1 && plan.InspectionLimited)
        {
            return Reject(SkipReason.InspectionIncomplete, "some cached container headers could not be checked");
        }
        if (ExcludedFormat(plan.Format) is { } excluded)
        {
            var detail = excluded == SkipReason.NotRecognisedMedia ? $"reconstructed file starts with {MediaSniffer.Describe(plan.Head.Span)}"
                : $"kind {plan.Format.Kind} is filtered out";
            return Reject(excluded, detail);
        }
        return null;
    }

    private SkipReason? ExcludedFormat(MediaFormat format)
    {
        var unidentified = format == MediaFormat.Binary;
        if (unidentified && !options.KeepUnknownContent) { return SkipReason.NotRecognisedMedia; }
        if ((unidentified || format.Kind == MediaKind.Unknown) && !options.IncludeUnknownKind
            || options.Kinds.Count != 0 && !options.Kinds.Contains(format.Kind))
        {
            return SkipReason.FilteredKind;
        }
        return null;
    }

    private void Track(ExtractedItem item)
    {
        items.Add(item);
        counters.RecordWrite(item.Size);
        Interlocked.Increment(ref _writtenThisDatabase);
    }

    private string? Hash(ReadOnlySpan<byte> value) =>
        options.NeedsContentHash ? ContentDigest.Compute(value) : null;

    /// <summary>
    /// Records why a value did not become a file. Both the aggregate counter and
    /// the per-item row matter: the counter drives the summary, the row lets a
    /// user look up the exact cache entry of a photo they cannot find.
    /// </summary>
    private void Skip(SkipReason reason, CacheEntry entry, string? detail = null) =>
        Skip(reason, entry.Key, entry.Place.ToRelativePath(), entry.Size, detail);

    private void Skip(SkipReason reason, CacheKey key, string place, long? size, string? detail = null, RecoveryCoverage? coverage = null) =>
        RecordSkip(new SkippedItem(reason, Account, Database, key, place, size, detail) { CoverageEvidence = coverage });

    private void RecordSkip(SkippedItem item)
    {
        counters.Skip(item.Reason);
        skipped.Add(item);
    }

    private string Account => database.Account;

    private string Database => database.Name;
}
