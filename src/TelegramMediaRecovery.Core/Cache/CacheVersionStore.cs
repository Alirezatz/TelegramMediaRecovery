using System.Buffers.Binary;
using System.Globalization;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Cache;

/// <summary>
/// One versioned generation of a cache database: a folder named with a number
/// that holds a binlog and the two-character bucket directories of place files.
/// </summary>
/// <param name="databasePath">The database folder that owns this version.</param>
/// <param name="number">Version number, i.e. the folder name.</param>
/// <param name="binlogPath">Full path of the binlog file.</param>
public sealed class CacheVersion(string databasePath, int number, string binlogPath)
{
    /// <summary>Folder that contains this version.</summary>
    public string VersionPath { get; internal init; } = System.IO.Path.Combine(databasePath, number.ToString(CultureInfo.InvariantCulture));

    /// <summary>The database folder that owns this version.</summary>
    public string DatabasePath { get; } = databasePath;

    /// <summary>Version number, i.e. the folder name.</summary>
    public int Number { get; } = number;

    /// <summary>Full path of the binlog file.</summary>
    public string BinlogPath { get; } = binlogPath;

    /// <inheritdoc />
    public override string ToString() => $"{System.IO.Path.GetFileName(DatabasePath)}/{Number}";
}

/// <summary>
/// Reads the <c>version</c> marker and enumerates the version folders of a cache
/// database.
/// </summary>
/// <remarks>
/// Reference: lib_storage <c>storage/cache/storage_cache_types.cpp</c> &rarr;
/// <c>ReadVersionValue()</c> (a little-endian <c>int32</c> in a file literally
/// named <c>version</c>) and <c>storage/cache/storage_cache_database_object.cpp</c>
/// &rarr; <c>computePath()</c> (<c>base + QString::number(version) + '/'</c>).
/// <para>
/// An existing marked folder takes precedence. Telegram reuses unused version
/// numbers, so filesystem timestamps estimate the age of unmarked folders.
/// </para>
/// </remarks>
public static class CacheVersionStore
{
    // DatabaseObject::openBinlog adopts the completed compaction before opening the regular index.
    private static readonly string[] IndexFileNames = ["binlog-ready", "binlog"];

    /// <summary>A snapshot of the recognized index names in discovery order.</summary>
    public static readonly string[] BinlogFileNames = [.. IndexFileNames];

    /// <summary>Name of the version marker file.</summary>
    public const string VersionFileName = "version";

    /// <summary>Reads the version marker, returning <c>null</c> when it is absent.</summary>
    public static int? ReadVersion(string databasePath)
    {
        var path = Path.Combine(databasePath, VersionFileName);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> raw = stackalloc byte[sizeof(int)];
            return stream.ReadAtLeast(raw, raw.Length, throwOnEndOfStream: false) == raw.Length
                ? BinaryPrimitives.ReadInt32LittleEndian(raw) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lists indexed generations in recovery order, starting with the marked generation when indexed.
    /// </summary>
    public static IReadOnlyList<CacheVersion> EnumerateVersions(string databasePath) => EnumerateVersions(databasePath, includeOldVersions: true);

    internal static IReadOnlyList<CacheVersion> EnumerateVersions(string databasePath, bool includeOldVersions) =>
        SelectGenerations(databasePath, includeOldVersions).Where(v => v.BinlogPath is not null)
            .Select(v => new CacheVersion(databasePath, v.Number, v.BinlogPath!) { VersionPath = v.Path }).ToArray();

    /// <summary>A physical version folder and its index, when one survives.</summary>
    public sealed record Generation(int Number, string Path, string? BinlogPath);

    internal static int? NumberFromDirectory(string directory) =>
        int.TryParse(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory.AsSpan())), out var number) ? number : null;

    /// <summary>Selects the physical generations used for index replay, value lookup and orphan recovery.</summary>
    public static IReadOnlyList<Generation> SelectGenerations(string databasePath, bool includeOldVersions) =>
        SelectGenerations(databasePath, includeOldVersions, null);

    /// <summary>Selects generations and reports discovery problems or estimated precedence.</summary>
    public static IReadOnlyList<Generation> SelectGenerations(string databasePath, bool includeOldVersions, Action<string>? warn) =>
        SelectGenerations(databasePath, includeOldVersions, warn, CancellationToken.None);

    /// <summary>Selects generations with cancellation during enumeration and metadata lookup.</summary>
    public static IReadOnlyList<Generation> SelectGenerations(string databasePath, bool includeOldVersions, Action<string>? warn,
        CancellationToken cancellationToken) => SelectGenerations(databasePath, includeOldVersions, warn, cancellationToken, UiText.English);

    internal static IReadOnlyList<Generation> SelectGenerations(string databasePath, bool includeOldVersions, Action<string>? warn,
        CancellationToken cancellationToken, UiText text)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var marked = ReadVersion(databasePath);
        cancellationToken.ThrowIfCancellationRequested();
        var folders = new List<Generation>();
        try
        {
            folders.AddRange(EnumerateGenerationDirectories(Directory.EnumerateDirectories(databasePath), cancellationToken));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            warn?.Invoke(text.Format("CacheGenerationEnumerationFailed", databasePath, error.Message));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (folders.Count == 0) { return []; }

        // An existing marker selects a physical generation even during index rotation.
        var current = folders.Where(folder => folder.Number == marked)
            .OrderByDescending(folder => Path.GetFileName(folder.Path) == folder.Number.ToString(CultureInfo.InvariantCulture))
            .ThenBy(folder => folder.Path, StringComparer.Ordinal)
            .FirstOrDefault();
        if (current is not null && !includeOldVersions) { return [current]; }

        var ordered = folders.Where(folder => folder != current)
            .Select(folder => (Folder: folder, Times: ReadGenerationTimes(folder, cancellationToken)))
            .OrderByDescending(candidate => candidate.Times.Start)
            .ThenByDescending(candidate => candidate.Times.LastWrite)
            .ThenByDescending(candidate => candidate.Folder.Number)
            .ThenBy(candidate => candidate.Folder.Path, StringComparer.Ordinal)
            .Select(candidate => candidate.Folder)
            .ToList();
        cancellationToken.ThrowIfCancellationRequested();

        var indexed = ordered.Count(folder => folder.BinlogPath is not null);
        if (indexed > 1 || current is null && indexed == 0 && ordered.Count > 1)
        {
            warn?.Invoke(text["CacheGenerationPrecedenceEstimated"]);
        }
        cancellationToken.ThrowIfCancellationRequested();

        if (current is null)
        {
            var index = Math.Max(0, ordered.FindIndex(folder => folder.BinlogPath is not null));
            current = ordered[index];
            ordered.RemoveAt(index);
        }
        if (!includeOldVersions) { return [current]; }
        ordered.Insert(0, current);
        return ordered;
    }

    internal static IEnumerable<Generation> EnumerateGenerationDirectories(IEnumerable<string> directories, CancellationToken cancellationToken)
    {
        foreach (var path in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NumberFromDirectory(path) is not { } number) { continue; }
            var binlog = EnumerateIndexPaths(path, discoveredPath: null, cancellationToken).FirstOrDefault();
            yield return new Generation(number, path, binlog);
        }
    }

    internal static IEnumerable<string> EnumerateIndexPaths(string directory, string? discoveredPath,
        CancellationToken cancellationToken)
    {
        foreach (var name in IndexFileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(directory, name);
            if (path == discoveredPath || File.Exists(path)) { yield return path; }
        }
    }

    private static (DateTime Start, DateTime LastWrite) ReadGenerationTimes(Generation generation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lastWrite = default(DateTime);
        try
        {
            var directory = new DirectoryInfo(generation.Path);
            lastWrite = generation.BinlogPath is { } path ? File.GetLastWriteTimeUtc(path) : directory.LastWriteTimeUtc;
            if (lastWrite <= DateTime.UnixEpoch) { lastWrite = directory.LastWriteTimeUtc; }
            cancellationToken.ThrowIfCancellationRequested();
            var creation = directory.CreationTimeUtc;
            // A copied directory can have a new creation time and a preserved index modification time.
            if (creation > DateTime.UnixEpoch && (lastWrite <= DateTime.UnixEpoch || creation <= lastWrite))
            {
                return (creation, lastWrite > DateTime.UnixEpoch ? lastWrite : default);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The generation can move during discovery. Keep any timestamp already read.
        }
        return lastWrite > DateTime.UnixEpoch ? (lastWrite, lastWrite) : default;
    }
}
