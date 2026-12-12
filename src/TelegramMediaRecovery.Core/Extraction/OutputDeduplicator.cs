using TelegramMediaRecovery.Core.Reporting;

namespace TelegramMediaRecovery.Core.Extraction;

/// <summary>
/// Thread-safe de-duplication of recovered content.
/// </summary>
/// <remarks>
/// Identical bytes appear many times in a cache: a photo cached at several sizes,
/// a sticker re-downloaded, a video stored in both <c>cache</c> and
/// <c>media_cache</c>. A matching SHA-256 is reusable when the published result
/// already carries the recovery evidence of the new result.
/// </remarks>
public sealed class OutputDeduplicator
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _seeds = new(StringComparer.OrdinalIgnoreCase);
    private volatile Run _current = new([]);

    /// <summary>Number of duplicates suppressed so far.</summary>
    public int Duplicates => _current.Duplicates;

    /// <summary>Number of distinct contents written.</summary>
    public int Unique => _current.Unique;

    /// <summary>Returns <c>true</c> the first time a digest is seen.</summary>
    public bool TryAdd(string? digest) => _current.TryAdd(digest);

    /// <summary>Pre-loads digests for the current and subsequent runs.</summary>
    public void Seed(IEnumerable<string> digests)
    {
        lock (_gate)
        {
            foreach (var digest in digests)
            {
                if (!string.IsNullOrEmpty(digest) && _seeds.Add(digest)) { _current.Seed(digest); }
            }
        }
    }

    internal Run BeginRun(PreviousExports? previousOutputs = null, bool deduplicateNew = true)
    {
        lock (_gate) { return _current = new Run(_seeds, previousOutputs, deduplicateNew); }
    }

    internal sealed class Run(IEnumerable<string> seeds, PreviousExports? previousOutputs = null, bool deduplicateNew = true)
    {
        private readonly Lock _gate = new();
        // A null value denotes a digest registered without recovery evidence.
        private readonly Dictionary<string, List<RecoveryEvidence>?> _seen =
            seeds.ToDictionary(digest => digest, static _ => (List<RecoveryEvidence>?)null, StringComparer.OrdinalIgnoreCase);
        private int _duplicates;
        private int _unique;
        public int Duplicates => Volatile.Read(ref _duplicates);
        public int Unique => Volatile.Read(ref _unique);

        public void Seed(string digest) { lock (_gate) { _seen[digest] = null; } }
        public bool TryAdd(string? digest)
        {
            if (string.IsNullOrEmpty(digest)) { return true; }
            if (FindDuplicate(digest, null).HasValue) { return false; }
            lock (_gate)
            {
                if (CountSeen(digest, null)) { return false; }
                RecordDigest(digest, null);
                return true;
            }
        }

        public SkipReason? FindDuplicate(string? digest, long? size, RecoveryEvidence? evidence = null)
        {
            if (string.IsNullOrEmpty(digest)) { return null; }
            lock (_gate) { if (CountSeen(digest, evidence)) { return SkipReason.Duplicate; } }
            // Checking a prior file may read a large volume. Other publications can proceed meanwhile.
            if (previousOutputs?.ContainsVerified(digest, size, evidence) != true) { return null; }
            Interlocked.Increment(ref _duplicates);
            return SkipReason.AlreadyExtracted;
        }

        /// <summary>After checking prior outputs, atomically publish or defer to another worker in this run.</summary>
        public bool TryPublish(string? digest, StagedFile staging, string destination, CancellationToken token = default,
            RecoveryEvidence? evidence = null)
        {
            if (string.IsNullOrEmpty(digest))
            {
                staging.Publish(destination, token);
                return true;
            }
            lock (_gate)
            {
                if (CountSeen(digest, evidence)) { return false; }
                staging.Publish(destination, token);
                RecordDigest(digest, evidence);
                return true;
            }
        }

        private bool CountSeen(string digest, RecoveryEvidence? evidence)
        {
            if (!_seen.TryGetValue(digest, out var published)) { return false; }
            if (published is not null && evidence is { } required && !published.Any(saved => saved.Covers(required))) { return false; }
            Interlocked.Increment(ref _duplicates);
            return true;
        }

        private void RecordDigest(string digest, RecoveryEvidence? evidence)
        {
            if (!deduplicateNew) { return; }
            if (_seen.TryGetValue(digest, out var published) && published is not null && evidence is { } additional)
            {
                published.RemoveAll(additional.Covers);
                published.Add(additional);
                return;
            }
            _seen.Add(digest, evidence is { } recovered ? [recovered] : null);
            _unique++;
        }
    }
}
