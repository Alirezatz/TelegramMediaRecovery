using TelegramMediaRecovery.Core.Crypto;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Cache;

/// <summary>Local keys belonging to the profile names in one tdata directory.</summary>
internal sealed class CacheSource(string directory, IReadOnlyDictionary<string, LocalKey> keys,
    IReadOnlyDictionary<string, LocalBlobCipher.WrongPasscodeException> lockedProfiles, bool hasModernKey)
{
    public string Directory { get; } = directory;
    public int? FirstKeyLength => keys.Values.FirstOrDefault()?.Length;

    public void RequireUnlockedProfile()
    {
        if (keys.Count == 0) { throw lockedProfiles.Values.First(); }
    }

    /// <summary>Returns source directory roots, including aliases outside the tdata tree.</summary>
    internal static IEnumerable<string> EnumerateReadDirectories(string tdataPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        yield return tdataPath;
        foreach (var account in Subdirectories(tdataPath, cancellationToken))
        {
            if (LocalKeyLoader.IsLegacyMapDirectoryName(account.Name))
            {
                yield return account.FullName;
                continue;
            }
            if (!CacheDatabaseLocator.IsAccountFolder(account.Name)) { continue; }
            yield return account.FullName;
            foreach (var name in CacheDatabaseLocator.DatabaseNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var database = Path.Combine(account.FullName, name);
                if (!IsExistingDirectory(database)) { continue; }
                yield return database;
                foreach (var generation in Subdirectories(database, cancellationToken))
                {
                    if (CacheVersionStore.NumberFromDirectory(generation.FullName) is null) { continue; }
                    if (NeedsOwnIdentity(generation)) { yield return generation.FullName; }
                    foreach (var bucket in Subdirectories(generation.FullName, cancellationToken))
                    {
                        if (PlaceId.IsBucketName(bucket.Name) && NeedsOwnIdentity(bucket)) { yield return bucket.FullName; }
                    }
                }
            }
        }
    }

    // Linux bind mounts can alias ordinary cache directories without a symbolic-link attribute.
    private static bool NeedsOwnIdentity(DirectoryInfo directory) => OperatingSystem.IsLinux()
        || (directory.Attributes & FileAttributes.ReparsePoint) != 0;

    private static bool IsExistingDirectory(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static IEnumerable<DirectoryInfo> Subdirectories(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var child in new DirectoryInfo(directory).EnumerateDirectories("*", options))
        {
            token.ThrowIfCancellationRequested();
            yield return child;
        }
    }

    public CacheDiscovery Discover(IReadOnlyCollection<string> accounts, IReadOnlyCollection<string> databaseNames,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (accounts.Count == 0 && databaseNames.Count == 0) { RequireUnlockedProfile(); }
        var discovered = CacheDatabaseLocator.DiscoverAllProfiles(Directory, cancellationToken);
        // Some snapshots rename their sole modern key file and keep the original user_data folders.
        // A legacy map's hashed directory binds the key to its profile even without a surviving database.
        var fallback = hasModernKey && keys.Count == 1 && lockedProfiles.Count == 0 && !keys.ContainsKey(CacheDatabaseLocator.DefaultProfile)
            && !discovered.Any(database => keys.ContainsKey(CacheDatabaseLocator.ProfileName(database.Account)))
                ? keys.Values.First() : null;
        var result = new List<CacheDatabase>();
        var warnings = new List<UiMessage>();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        LocalBlobCipher.WrongPasscodeException? locked = null;
        foreach (var database in discovered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CacheDatabaseLocator.Includes(accounts, database.Account) || !CacheDatabaseLocator.Includes(databaseNames, database.Name)) { continue; }
            var profile = CacheDatabaseLocator.ProfileName(database.Account);
            if (keys.TryGetValue(profile, out var key)) { result.Add(new CacheDatabase(database, key)); }
            else if (profile == CacheDatabaseLocator.DefaultProfile && fallback is not null) { result.Add(new CacheDatabase(database, fallback)); }
            else if (reported.Add(profile))
            {
                if (lockedProfiles.TryGetValue(profile, out var error))
                {
                    locked ??= error;
                    warnings.Add(new UiMessage("CacheProfileLocked", profile));
                }
                else { warnings.Add(new UiMessage("CacheProfileKeyUnavailable", profile)); }
            }
        }
        return new CacheDiscovery(result, warnings, locked);
    }
}

internal sealed record CacheDiscovery(IReadOnlyList<CacheDatabase> Databases, IReadOnlyList<UiMessage> Warnings,
    LocalBlobCipher.WrongPasscodeException? LockedProfile);
