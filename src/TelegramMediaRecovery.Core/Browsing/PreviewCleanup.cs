using System.Globalization;
using System.Text;

namespace TelegramMediaRecovery.Core.Browsing;

/// <summary>Retires preview files and resumes deletion of owned previews left by an earlier process.</summary>
internal static class PreviewCleanup
{
    private const string JournalName = ".preview-owner";
    private const string JournalHeader = "TelegramMediaRecovery previews 1";
    private const string DirectoryPrefix = "preview-";
    private static readonly Lock Gate = new();
    private static readonly HashSet<Deletion> Pending = [];
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);
    private static Timer? _timer;

    public static string Root => Path.Combine(Path.GetTempPath(), "TelegramMediaRecovery");
    public static string DirectoryPath(string root, Guid id) => Path.Combine(root, DirectoryPrefix + id.ToString("N"));

    public static DirectoryLease OpenDirectory(string root, Guid id)
    {
        Directory.CreateDirectory(root);
        if (!IsDirectory(root)) { throw new IOException("The preview root must be a local directory rather than a link."); }
        var path = DirectoryPath(root, id);
        Directory.CreateDirectory(path);
        if (!IsDirectory(path)) { throw new IOException("The preview directory must not be a link."); }
        // A live session keeps the journal exclusively open. The same file records exact paths before they are written.
        var journal = new FileStream(Path.Combine(path, JournalName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            Append(journal, JournalHeader);
            return new DirectoryLease(path, journal);
        }
        catch
        {
            journal.Dispose();
            throw;
        }
    }

    public static void Resume(string root)
    {
        try
        {
            if (!IsDirectory(root)) { return; }
            foreach (var directory in Directory.EnumerateDirectories(root, DirectoryPrefix + "*"))
            {
                var name = Path.GetFileName(directory);
                if (name.StartsWith(DirectoryPrefix, StringComparison.Ordinal)
                    && Guid.TryParseExact(name.AsSpan(DirectoryPrefix.Length), "N", out _))
                {
                    DeleteOrRetry(new Deletion(directory));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void RetryPending()
    {
        lock (Gate)
        {
            Pending.RemoveWhere(static deletion => deletion.TryDelete());
            if (Pending.Count == 0)
            {
                _timer?.Dispose();
                _timer = null;
            }
        }
    }

    private static void DeleteOrRetry(Deletion deletion)
    {
        if (deletion.TryDelete()) { return; }
        lock (Gate)
        {
            Pending.Add(deletion);
            _timer ??= new Timer(static _ => RetryPending(), null, RetryInterval, RetryInterval);
        }
    }

    private static bool TryDeleteFile(string directory, string name, long retainUntil)
    {
        try
        {
            if (!IsDirectory(Path.GetDirectoryName(directory)!) || !IsDirectory(directory)) { return true; }
            var path = Path.Combine(directory, name);
            if (!IsFile(path)) { return true; }
            if (retainUntil > DateTime.UtcNow.Ticks) { return false; }
            // A player may permit deletion while it is still reading. Exclude existing and new readers before unlinking.
            using var guard = retainUntil != 0 && OperatingSystem.IsWindows()
                ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete) : null;
            File.Delete(path);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool TryDeleteDirectory(string directory)
    {
        try
        {
            if (!IsDirectory(Path.GetDirectoryName(directory)!) || !IsDirectory(directory)) { return true; }
            var journalPath = Path.Combine(directory, JournalName);
            if (!IsFile(journalPath)) { return true; }
            using (var journal = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.Delete))
            using (var reader = new StreamReader(journal, Encoding.ASCII))
            {
                if (reader.ReadLine() != JournalHeader) { return true; }
                var files = new Dictionary<string, long>(StringComparer.Ordinal);
                while (reader.ReadLine() is { } line)
                {
                    var separator = line.IndexOf('\t');
                    if (separator <= 0 || !long.TryParse(line.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                        || ticks > DateTime.MaxValue.Ticks) { continue; }
                    var name = line[..separator];
                    if (!IsPreviewName(name)) { continue; }
                    if (ticks == 0) { files.TryAdd(name, 0); }
                    else if (files.TryGetValue(name, out var previous)) { files[name] = Math.Max(ticks, previous); }
                }

                // Use directory entries to avoid probing retired files. Open only the registered path
                // so the filesystem decides whether a different spelling names the same file.
                var present = Directory.EnumerateFileSystemEntries(directory)
                    .Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var finished = true;
                foreach (var (name, retainUntil) in files)
                {
                    if (present.Contains(name)) { finished &= TryDeleteFile(directory, name, retainUntil); }
                }
                if (!finished) { return false; }

                // An unexpected file or directory is not ours. Leave it and the containing directory untouched.
                if (Directory.EnumerateFileSystemEntries(directory).Any(path => Path.GetFileName(path) != JournalName)) { return true; }
                File.Delete(journalPath);
            }
            Directory.Delete(directory);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsDirectory(string path) =>
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static bool IsFile(string path) =>
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    private static bool IsPreviewName(string name)
    {
        if (name.Length <= 33 || name[32] != '.' || !Guid.TryParseExact(name.AsSpan(0, 32), "N", out _)) { return false; }
        foreach (var character in name.AsSpan(33))
        {
            if (!char.IsAsciiLetterOrDigit(character)) { return false; }
        }
        return true;
    }

    private static void Append(FileStream journal, string line)
    {
        // Separate a new record from a preceding interrupted write as well as from complete records.
        var separator = journal.Seek(0, SeekOrigin.End) == 0 ? string.Empty : "\n";
        journal.Write(Encoding.ASCII.GetBytes(separator + line + "\n"));
        journal.Flush(flushToDisk: true);
    }

    private readonly record struct Deletion(string Directory, string? File = null, long RetainUntil = 0)
    {
        public bool TryDelete() => File is { } file
            ? TryDeleteFile(Directory, file, RetainUntil)
            : TryDeleteDirectory(Directory);
    }

    internal sealed class DirectoryLease(string path, FileStream journal) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, long> _files = new(StringComparer.Ordinal);
        private int _writers;
        private bool _closed;

        public string Path { get; } = path;

        public void BeginWrite() { lock (_gate) { _writers++; } }

        public void EndWrite()
        {
            bool retire;
            lock (_gate) { retire = --_writers == 0 && _closed; }
            if (retire) { Retire(); }
        }

        public string Register(string name)
        {
            if (!IsPreviewName(name)) { throw new ArgumentException("Invalid preview filename.", nameof(name)); }
            lock (_gate)
            {
                Append(journal, name + "\t0");
                _files.Add(name, 0);
            }
            return System.IO.Path.Combine(Path, name);
        }

        public bool RetainForExternalOpen(string fullPath, DateTimeOffset retainUntil)
        {
            var name = System.IO.Path.GetFileName(fullPath);
            lock (_gate)
            {
                if (!_files.TryGetValue(name, out var previous)) { return false; }
                var ticks = retainUntil.UtcTicks;
                if (ticks > previous)
                {
                    Append(journal, string.Create(CultureInfo.InvariantCulture, $"{name}\t{ticks}"));
                    _files[name] = ticks;
                }
                return true;
            }
        }

        public void Release(string fullPath)
        {
            var name = System.IO.Path.GetFileName(fullPath);
            long retainUntil;
            lock (_gate) { if (!_files.Remove(name, out retainUntil)) { return; } }
            DeleteOrRetry(new Deletion(Path, name, retainUntil));
        }

        public void Dispose()
        {
            bool retire;
            lock (_gate)
            {
                if (_closed) { return; }
                _closed = true;
                retire = _writers == 0;
            }
            if (retire) { Retire(); }
        }

        private void Retire()
        {
            journal.Dispose();
            DeleteOrRetry(new Deletion(Path));
        }
    }
}
