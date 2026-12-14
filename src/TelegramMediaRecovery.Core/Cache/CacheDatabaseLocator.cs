using System.IO.Enumeration;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Cache;

/// <summary>
/// Finds the account folders and cache databases inside a <c>tdata</c> folder.
/// </summary>
/// <remarks>
/// Each account owns a <c>tdata/user_&lt;profile&gt;</c> folder, with a numbered suffix
/// for additional accounts. The default profile is <c>data</c>. An account can
/// contain a <c>cache</c> database, a <c>media_cache</c> database, or both.
/// Discovery lists account metadata. Reading a database requires the local key of its profile.
/// </remarks>
public static class CacheDatabaseLocator
{
    private const string AccountPrefix = "user_";
    internal const string DefaultProfile = "data";
    internal static IReadOnlyList<string> DatabaseNames { get; } = ["cache", "media_cache"];

    /// <summary>Enumerates all databases of all accounts in <paramref name="tdataPath"/>.</summary>
    public static IReadOnlyList<CacheDatabase> Discover(string tdataPath) => Discover(tdataPath, [], []);

    /// <summary>Enumerates databases matching the requested account and database names. Empty filters include all names.</summary>
    public static IReadOnlyList<CacheDatabase> Discover(string tdataPath,
        IReadOnlyCollection<string> accounts, IReadOnlyCollection<string> databaseNames) => Discover(tdataPath, accounts, databaseNames, default);

    /// <summary>Finds matching databases while observing cancellation during directory enumeration.</summary>
    public static IReadOnlyList<CacheDatabase> Discover(string tdataPath,
        IReadOnlyCollection<string> accounts, IReadOnlyCollection<string> databaseNames, CancellationToken cancellationToken) =>
        Discover(tdataPath, accounts, databaseNames, cancellationToken, includeNamedProfiles: true);

    internal static IReadOnlyList<CacheDatabase> DiscoverAllProfiles(string tdataPath, CancellationToken cancellationToken = default) =>
        Discover(tdataPath, [], [], cancellationToken);

    internal static IReadOnlyList<CacheDatabase> DiscoverSingleProfile(string tdataPath,
        IReadOnlyCollection<string> accounts, IReadOnlyCollection<string> databaseNames, CancellationToken cancellationToken)
    {
        string? selectedProfile = null;
        foreach (var account in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(account)) { continue; }
            var profile = ProfileName(account.ToLowerInvariant());
            if (profile.Length == 0) { continue; }
            if (selectedProfile is not null && selectedProfile != profile)
            {
                throw UiText.WithMessageKey(new ArgumentException(UiText.English["SingleKeyMultipleProfiles"], nameof(accounts)),
                    "SingleKeyMultipleProfiles");
            }
            selectedProfile = profile;
        }
        return Discover(tdataPath, accounts, databaseNames, cancellationToken, includeNamedProfiles: selectedProfile is not null);
    }

    private static IReadOnlyList<CacheDatabase> Discover(string tdataPath,
        IReadOnlyCollection<string> accounts, IReadOnlyCollection<string> databaseNames, CancellationToken cancellationToken,
        bool includeNamedProfiles)
    {
        var databases = new List<CacheDatabase>();
        foreach (var name in AccountFolders(tdataPath, cancellationToken, includeNamedProfiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Includes(accounts, name)) { continue; }
            var directory = Path.Combine(tdataPath, name);
            foreach (var databaseName in DatabaseNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Includes(databaseNames, databaseName)) { continue; }
                var path = Path.Combine(directory, databaseName);
                if (Directory.Exists(path))
                {
                    databases.Add(new CacheDatabase(name, databaseName, path));
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return databases;
    }

    internal static IReadOnlyList<string> AccountFolders(string tdataPath, CancellationToken cancellationToken,
        bool includeNamedProfiles = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var exists = Directory.Exists(tdataPath);
        cancellationToken.ThrowIfCancellationRequested();
        if (!exists) { return []; }

        var directories = new FileSystemEnumerable<string>(tdataPath, static (ref FileSystemEntry entry) => entry.FileName.ToString(),
            new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entry.IsDirectory) { return false; }
                var profile = ProfileName(entry.FileName);
                return includeNamedProfiles ? !profile.IsEmpty : profile.SequenceEqual(DefaultProfile);
            },
        };
        var accountFolders = directories.ToList();
        cancellationToken.ThrowIfCancellationRequested();
        accountFolders.Sort(StringComparer.Ordinal);
        return accountFolders;
    }

    internal static bool Includes(IReadOnlyCollection<string> names, string name) =>
        names.Count == 0 || names.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal static bool IsDatabaseName(string name) => DatabaseNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>True for the default and named account folder patterns, including numbered accounts.</summary>
    public static bool IsAccountFolder(string name) => !ProfileName(name.AsSpan()).IsEmpty;

    internal static string ProfileName(string name) => ProfileName(name.AsSpan()).ToString();

    private static ReadOnlySpan<char> ProfileName(ReadOnlySpan<char> name)
    {
        if (!name.StartsWith(AccountPrefix, StringComparison.Ordinal)) { return default; }
        var profile = name[AccountPrefix.Length..];
        var hash = profile.IndexOf('#');
        if (hash >= 0)
        {
            var suffix = profile[(hash + 1)..];
            if (suffix.IsEmpty || suffix.ContainsAnyExceptInRange('0', '9')) { return default; }
            profile = profile[..hash];
        }
        return IsProfileName(profile) ? profile : default;
    }

    internal static bool IsProfileName(ReadOnlySpan<char> name)
    {
        foreach (var c in name)
        {
            if (c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) { return false; }
        }
        return !name.IsEmpty;
    }
}
