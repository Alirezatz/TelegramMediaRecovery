using System.IO.Enumeration;
using System.Text.Json;
using TelegramMediaRecovery.Core.Extraction;

namespace TelegramMediaRecovery.Core.Reporting;

/// <summary>Locates previous outputs and verifies their bytes when a matching recovery would be skipped.</summary>
internal sealed class PreviousExports(Action<string>? log, CancellationToken token)
{
    private readonly record struct Output(string Directory, string RelativePath)
    {
        public string FullPath => Path.Combine(Directory, RelativePath);
    }

    private readonly record struct ManifestEntry(string RelativePath, string? Digest, long? Size)
    {
        public bool Equals(ManifestEntry other) => FileNames.Equals(RelativePath, other.RelativePath)
            && StringComparer.OrdinalIgnoreCase.Equals(Digest, other.Digest) && Size == other.Size;

        public override int GetHashCode() => HashCode.Combine(FileNames.GetHashCode(RelativePath),
            Digest is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(Digest), Size);
    }

    private readonly record struct ManifestEvidence(string? Digest, long? Size, RecoveryEvidence Recovery);
    private readonly record struct FileStamp(long Size, DateTime Modified, DateTime Created);
    private readonly record struct Candidate(Output Path, FileStamp? Stamp);
    private readonly record struct HashRead(string? Digest, FileStamp Stamp);
    private enum DirectoryMatch { NoMatch, Found, Incomplete }

    private const int DirectLookupLimit = 16;
    private const int SmallDirectoryEntryLimit = 64;
    private const int DirectoryMetadataBufferSize = 16 * 1024;
    private static readonly StringComparer FileNames = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly CancellationToken _token = token;
    private readonly Dictionary<string, List<Output>> _byHash = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, HashlessGroup> _bySize = [];
    private readonly List<Output> _withoutSize = [];
    private readonly Dictionary<string, List<ManifestEvidence>> _evidence = new(FileNames);
    public static PreviousExports Read(string resolvedDestination, string resolvedCurrentRun, Action<string>? log, CancellationToken token)
    {
        // The export already opened these paths. Check manifest-relative paths separately below.
        var root = Path.TrimEndingDirectorySeparator(resolvedDestination);
        var current = Path.TrimEndingDirectorySeparator(resolvedCurrentRun);
        var previous = new PreviousExports(log, token);
        var seen = new HashSet<ManifestEntry>();
        var folders = new Dictionary<string, Dictionary<long, FolderCandidates>>(FileNames);
        ReadDirectory(root);
        try
        {
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            foreach (var directory in Directory.EnumerateDirectories(root, "recovery-*", options))
            {
                token.ThrowIfCancellationRequested();
                if (!FileNames.Equals(directory, current)) { ReadDirectory(directory); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log?.Invoke(ex.Message); }
        return previous;

        void ReadDirectory(string directory)
        {
            var run = FileNames.Equals(directory, root) ? string.Empty : Path.GetFileName(directory);
            // A readable manifest can still be incomplete. Either file can contribute verified candidates.
            var manifests = new[]
            {
                PreviousExportManifest.ReadCsv(directory, token, RequireEvidence),
                PreviousExportManifest.ReadJson(directory, log, token, RequireEvidence),
            };
            foreach (var manifest in manifests)
            {
                try
                {
                    foreach (var (path, recorded, size, evidence) in manifest)
                    {
                        token.ThrowIfCancellationRequested();
                        if (Resolve(path) is not { } output) { continue; }
                        var digest = string.IsNullOrEmpty(recorded) ? null : recorded;
                        if (evidence is { } recovery)
                        {
                            Add(previous._evidence, output.RelativePath, new(digest, size, recovery));
                        }
                        // Share byte verification across both manifests while retaining their recorded evidence.
                        if (!seen.Add(new(output.RelativePath, digest, digest is null ? size : null))) { continue; }
                        if (digest is not null) { Add(previous._byHash, digest, output); }
                        else if (size is { } length) { TrackHashless(output, length); }
                        else { previous._withoutSize.Add(output); }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { log?.Invoke(ex.Message); }
            }

            Output? Resolve(string path)
            {
                var segments = path.Split('/', '\\');
                if (segments.Any(segment => segment is "" or "." or ".." || Path.IsPathRooted(segment))) { return null; }
                return new Output(root, Path.Combine(run, string.Join(Path.DirectorySeparatorChar, segments)));
            }

            void RequireEvidence(string path)
            {
                // An empty list blocks legacy digest-only reuse. Valid coverage from either manifest still counts.
                if (Resolve(path) is { } output) { previous._evidence.TryAdd(output.RelativePath, []); }
            }
        }

        void TrackHashless(Output output, long size)
        {
            var relative = Path.GetDirectoryName(output.RelativePath) ?? string.Empty;
            if (!folders.TryGetValue(relative, out var sizes)) { folders.Add(relative, sizes = []); }
            if (!sizes.TryGetValue(size, out var folder)) { sizes.Add(size, folder = new(new(output.Directory, relative), size)); }
            folder.Outputs.TryAdd(Path.GetFileName(output.RelativePath), output);
            if (!previous._bySize.TryGetValue(size, out var group)) { previous._bySize.Add(size, group = new()); }
            group.Track(folder);
        }
    }

    private static void Add<T>(Dictionary<string, List<T>> index, string key, T item)
    {
        if (!index.TryGetValue(key, out var outputs)) { index.Add(key, outputs = []); }
        outputs.Add(item);
    }

    public bool ContainsVerified(string digest, long? size, RecoveryEvidence? evidence = null)
    {
        if (_byHash.TryGetValue(digest, out var recorded) && recorded.Any(Matches)) { return true; }
        if (size is { } length)
        {
            if (_bySize.TryGetValue(length, out var group) && group.Matches(this, digest, length, CanReuse)) { return true; }
        }
        else if (_bySize.Any(pair => pair.Value.Matches(this, digest, pair.Key, CanReuse))) { return true; }
        return _withoutSize.Any(Matches);

        bool Matches(Output output) =>
            CanReuse(output) && digest.Equals(ReadFileHash(output, size).Digest, StringComparison.OrdinalIgnoreCase);

        bool CanReuse(Output output)
        {
            if (evidence is not { } required || !_evidence.TryGetValue(output.RelativePath, out var published)) { return true; }
            // Use recorded evidence from either manifest for this output.
            return published.Any(saved => (saved.Digest is null || digest.Equals(saved.Digest, StringComparison.OrdinalIgnoreCase))
                && (size is null || saved.Size is null || size == saved.Size) && saved.Recovery.Covers(required));
        }
    }

    // Legacy manifests can contain thousands of same-sized files without digests. Discover each digest
    // once on demand. A discovered match still needs live bytes before it can suppress another export.
    private sealed class HashlessGroup
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, List<Output>> _identified = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Output, (string Digest, FileStamp Stamp)> _digestByOutput = [];
        private readonly HashSet<FolderCandidates> _folders = [];

        public void Track(FolderCandidates folder) => _folders.Add(folder);

        public bool Matches(PreviousExports previous, string digest, long size, Func<Output, bool> canReuse)
        {
            lock (_gate)
            {
                HashSet<Output>? attempted = null;
                if (_identified.TryGetValue(digest, out var paths))
                {
                    for (var i = paths.Count - 1; i >= 0; i--)
                    {
                        var output = paths[i];
                        if (Verify(output)) { return true; }
                        (attempted ??= []).Add(output);
                    }
                }

                // An in-place edit can leave the directory timestamp unchanged. Recheck metadata
                // against the existing history index, and hash only new or changed candidates.
                foreach (var folder in _folders)
                {
                    if (folder.Matches(previous, CandidateMatches)) { return true; }
                }
                return false;

                bool CandidateMatches(Candidate candidate) => attempted?.Contains(candidate.Path) != true
                    && (candidate.Stamp is null || !_digestByOutput.TryGetValue(candidate.Path, out var known) || candidate.Stamp != known.Stamp)
                    && Verify(candidate.Path);

                bool Verify(Output path)
                {
                    if (!canReuse(path)) { return false; }
                    var actual = previous.ReadFileHash(path, size, trackStamp: true);
                    // Missing or locked files remain eligible for a fresh lookup on the next query.
                    if (actual.Digest is null) { (attempted ??= []).Add(path); }
                    Remember(path, actual);
                    return digest.Equals(actual.Digest, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        private void Remember(Output output, HashRead actual)
        {
            if (_digestByOutput.TryGetValue(output, out var prior))
            {
                if (prior.Digest == actual.Digest)
                {
                    _digestByOutput[output] = (prior.Digest, actual.Stamp);
                    return;
                }
                var paths = _identified[prior.Digest];
                paths.Remove(output);
                if (paths.Count == 0) { _identified.Remove(prior.Digest); }
                _digestByOutput.Remove(output);
            }
            if (actual.Digest is not { } digest) { return; }
            _digestByOutput.Add(output, (digest, actual.Stamp));
            Add(_identified, digest, output);
        }
    }

    // Each instance belongs to one size group. That group's lock guards its search progress.
    private sealed class FolderCandidates(Output directory, long size)
    {
        private bool _lookedUpByPath;
        private bool _keepRemainingOnNextSearch;
        private Queue<Candidate>? _pending;

        public Output Directory { get; } = directory;
        public long Size { get; } = size;
        public Dictionary<string, Output> Outputs { get; } = new(FileNames);

        public bool Matches(PreviousExports previous, Func<Candidate, bool> matches)
        {
            if (Outputs.Count <= DirectLookupLimit) { return MatchSmallGroup(previous, matches); }
            if (_pending is { } pending)
            {
                while (pending.TryDequeue(out var candidate))
                {
                    previous._token.ThrowIfCancellationRequested();
                    if (!matches(candidate)) { continue; }
                    if (pending.Count == 0) { _pending = null; }
                    return true;
                }
                _pending = null;
            }

            if (_keepRemainingOnNextSearch) { return MatchAndKeepRemaining(previous, matches); }
            // Let the first hit return immediately. Only a subsequent search pays for a list of remaining candidates.
            var result = previous.MatchDirectory(this, matches);
            _keepRemainingOnNextSearch = result == DirectoryMatch.Found;
            return _keepRemainingOnNextSearch
                || result == DirectoryMatch.Incomplete && previous.MatchPaths(this, matches, inspectMetadata: true);
        }

        private bool MatchSmallGroup(PreviousExports previous, Func<Candidate, bool> matches)
        {
            if (!_lookedUpByPath)
            {
                _lookedUpByPath = true;
                return previous.MatchPaths(this, matches, inspectMetadata: false);
            }

            return previous.MatchDirectory(this, matches, SmallDirectoryEntryLimit) switch
            {
                DirectoryMatch.Found => true,
                DirectoryMatch.NoMatch => false,
                _ => previous.MatchPaths(this, matches, inspectMetadata: true),
            };
        }

        private bool MatchAndKeepRemaining(PreviousExports previous, Func<Candidate, bool> matches)
        {
            _keepRemainingOnNextSearch = false;
            var found = false;
            Queue<Candidate>? remaining = null;
            var result = previous.MatchDirectory(this, Visit);
            _pending = remaining;
            return found || result == DirectoryMatch.Incomplete && previous.MatchPaths(this, matches, inspectMetadata: true);

            bool Visit(Candidate candidate)
            {
                if (found) { (remaining ??= new()).Enqueue(candidate); }
                else { found = matches(candidate); }
                return false;
            }
        }
    }

    private HashRead ReadFileHash(Output output, long? size, bool trackStamp = false)
    {
        _token.ThrowIfCancellationRequested();
        try
        {
            if (!IsUnlinked(output)) { return default; }
            using var file = new FileStream(output.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (size.HasValue && file.Length != size.Value) { return default; }
            var stamp = trackStamp
                ? new FileStamp(file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle), File.GetCreationTimeUtc(file.SafeFileHandle))
                : default;
            return new(ContentDigest.Compute(file, _token), stamp);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return default; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            log?.Invoke(ex.Message);
            return default;
        }
    }

    private DirectoryMatch MatchDirectory(FolderCandidates folder, Func<Candidate, bool> matches, int entryLimit = int.MaxValue)
    {
        _token.ThrowIfCancellationRequested();
        try
        {
            var directory = folder.Directory.FullPath;
            if (!IsUnlinked(folder.Directory)) { return DirectoryMatch.NoMatch; }
            var lookup = folder.Outputs.GetAlternateLookup<ReadOnlySpan<char>>();
            var options = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false,
                BufferSize = DirectoryMetadataBufferSize,
            };
            var files = new FileSystemEnumerable<Candidate?>(directory, CandidateOf, options);
            foreach (var file in files)
            {
                _token.ThrowIfCancellationRequested();
                if (entryLimit-- == 0) { return DirectoryMatch.Incomplete; }
                if (file is { } candidate && matches(candidate)) { return DirectoryMatch.Found; }
            }

            Candidate? CandidateOf(ref FileSystemEntry file)
            {
                if (file.IsDirectory) { return null; }
                return lookup.TryGetValue(file.FileName, out var output) && file.Length == folder.Size
                    ? new Candidate(output, new FileStamp(folder.Size, file.LastWriteTimeUtc.UtcDateTime, file.CreationTimeUtc.UtcDateTime))
                    : null;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            log?.Invoke(ex.Message);
            return DirectoryMatch.Incomplete;
        }
        return DirectoryMatch.NoMatch;
    }

    private bool MatchPaths(FolderCandidates folder, Func<Candidate, bool> matches, bool inspectMetadata)
    {
        foreach (var output in folder.Outputs.Values)
        {
            _token.ThrowIfCancellationRequested();
            if (!inspectMetadata)
            {
                if (matches(new(output, null))) { return true; }
            }
            else if (ReadFileStamp(output, folder.Size) is { } stamp && matches(new(output, stamp))) { return true; }
        }
        return false;
    }

    private FileStamp? ReadFileStamp(Output output, long size)
    {
        try
        {
            // Only a later hash verification can match a digest, including its link and size checks.
            var file = new FileInfo(output.FullPath);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length == size
                ? new(size, file.LastWriteTimeUtc, file.CreationTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            log?.Invoke(ex.Message);
            return null;
        }
    }

    private static bool IsUnlinked(Output output)
    {
        var path = output.Directory;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) { return false; }
        foreach (var segment in output.RelativePath.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            path = Path.Combine(path, segment);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) { return false; }
        }
        return true;
    }
}
