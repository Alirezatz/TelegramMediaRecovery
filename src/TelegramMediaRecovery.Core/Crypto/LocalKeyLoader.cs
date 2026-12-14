using System.Security.Cryptography;
using System.Text;
using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Containers;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Crypto;

/// <summary>
/// Locates and unwraps the local key of a <c>tdata</c> folder.
/// </summary>
/// <remarks>
/// Two on-disk shapes are supported:
/// <list type="bullet">
///   <item><description>
///     <b>Modern (multi-account)</b> &mdash; <c>tdata/key_datas</c> is a
///     <c>TDF$</c> container holding three length-prefixed blobs:
///     <c>salt(32) || keyEncrypted || infoEncrypted</c>. <c>keyEncrypted</c> is a
///     local blob wrapped with the modern passcode key and decrypts to the
///     256-byte (or 64-byte) local key. Extended files can carry the committed
///     passcode wrapper in a trailer.
///   </description></item>
///   <item><description>
///     <b>Legacy (pre multi-account)</b> &mdash; the key lives inside the map file
///     of a <c>tdata/&lt;16 hex chars&gt;/</c> directory
///     (<c>maps</c>, <c>map0</c>, <c>map1</c> or <c>map</c>), which holds
///     <c>legacySalt(32) || legacyKeyEncrypted || mapEncrypted</c> and is wrapped
///     with the legacy (PBKDF2-HMAC-SHA1) passcode key.
///   </description></item>
/// </list>
/// Reference: lib_storage <c>storage/storage_domain.cpp</c> &rarr;
/// <c>Storage::Domain::startModern()</c>, and
/// <c>storage/storage_account.cpp</c> &rarr;
/// <c>Storage::Account::readMapWith()</c>.
/// </remarks>
public static class LocalKeyLoader
{
    /// <summary>Names tried for the modern key container.</summary>
    private static readonly string[] ModernKeyFileNames = ["key_datas", "key_data"];

    /// <summary>Checks for a valid wrapped key container without deriving a passcode key.</summary>
    public static bool HasKeyFile(string tdataPath) => HasKeyFile(tdataPath, default);

    /// <summary>Checks for a valid wrapped key container with cancellation during lookup and verification.</summary>
    public static bool HasKeyFile(string tdataPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool found;
        try { found = EnumerateKeyCandidates(tdataPath, cancellationToken).Any(candidate => TryReadKeyFile(candidate, cancellationToken) is not null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { found = false; }
        cancellationToken.ThrowIfCancellationRequested();
        return found;
    }

    /// <summary>Finds a data directory at the given path or in its immediate tdata child.</summary>
    public static string? FindDataDirectory(string path) => FindDataDirectory(path, default);

    /// <summary>Finds a data directory with cancellation during key lookup and verification.</summary>
    public static string? FindDataDirectory(string path, CancellationToken cancellationToken) =>
        DataDirectories(path).FirstOrDefault(directory => HasKeyFile(directory, cancellationToken));

    internal static CacheSource LoadFromSource(string path, string passcode, CancellationToken cancellationToken)
    {
        foreach (var directory in DataDirectories(path))
        {
            try
            {
                if (TryLoadProfiles(directory, passcode, null, cancellationToken) is { } source)
                {
                    source.RequireUnlockedProfile();
                    return source;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Listing a parent may be denied while its known tdata child is still accessible.
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw NoReadableKey();
    }

    internal static CacheSource LoadProfiles(string tdataPath, string passcode, Action<string>? diagnostics, CancellationToken cancellationToken) =>
        TryLoadProfiles(tdataPath, passcode, diagnostics, cancellationToken) ?? throw NoReadableKey();

    private static CacheSource? TryLoadProfiles(string tdataPath, string passcode, Action<string>? diagnostics,
        CancellationToken cancellationToken)
    {
        var keys = new Dictionary<string, LocalKey>(StringComparer.Ordinal);
        var locked = new Dictionary<string, LocalBlobCipher.WrongPasscodeException>(StringComparer.Ordinal);
        var hasModernKey = false;
        var candidates = OrderedKeyCandidates(tdataPath, cancellationToken).ToArray();
        foreach (var result in ReadProfileKeys(tdataPath, candidates, passcode, diagnostics, cancellationToken, allowUnprotected: true))
        {
            if (result.Key is { } key)
            {
                keys.Add(result.Profile, key);
                hasModernKey |= !result.Legacy;
            }
            else if (result.Error is { } error) { locked.Add(result.Profile, error); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (keys.Count == 0 && locked.Count == 0)
        {
            var fallback = TryLoadLegacyFallback(candidates, passcode, diagnostics, cancellationToken);
            if (fallback is null) { return null; }
            keys.Add(CacheDatabaseLocator.DefaultProfile, fallback);
        }
        return new CacheSource(tdataPath, keys, locked, hasModernKey);
    }

    private readonly record struct KeyCandidate(string Path, bool Legacy, string? Profile, int Priority, DateTime Modified = default);
    private readonly record struct ProfileKey(string Profile, LocalKey? Key, LocalBlobCipher.WrongPasscodeException? Error, bool Legacy);
    private sealed record BareProfile(string Name, string[] Accounts);

    private static IEnumerable<ProfileKey> ReadProfileKeys(string tdataPath, KeyCandidate[] candidates, string passcode,
        Action<string>? diagnostics, CancellationToken cancellationToken, bool allowUnprotected = false)
    {
        var bareProfiles = FindBareProfiles(tdataPath, candidates, cancellationToken);
        // Two bare names can share a slot-based profile name while their account directories differ.
        var tryUnprotected = allowUnprotected && passcode.Length != 0 && candidates
            .Select(candidate => bareProfiles.TryGetValue(candidate.Path, out var bare) ? bare.Name : candidate.Profile)
            .OfType<string>().Distinct(StringComparer.Ordinal).Skip(1).Any();
        var reportedProfiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate.Profile is not { } slotProfile) { continue; }
            bareProfiles.TryGetValue(candidate.Path, out var bare);
            if (bare is null && reportedProfiles.Contains(slotProfile)) { continue; }
            ProfileKey result;
            try
            {
                if (TryLoadKey(candidate, passcode, diagnostics, cancellationToken, tryUnprotected) is not { } key) { continue; }
                var owner = ResolveProfile(tdataPath, slotProfile, bare, key, cancellationToken);
                result = new(owner, key, null, candidate.Legacy);
            }
            catch (LocalBlobCipher.WrongPasscodeException failure)
            {
                var diagnosticProfile = bare?.Name ?? slotProfile;
                result = new(diagnosticProfile, null, failure, candidate.Legacy);
            }
            if (reportedProfiles.Add(result.Profile))
            {
                yield return result;
            }
        }
    }

    private static Dictionary<string, BareProfile> FindBareProfiles(string tdataPath, KeyCandidate[] candidates,
        CancellationToken cancellationToken, string? requestedProfile = null)
    {
        var possible = candidates.Where(candidate => candidate.Priority is 0 or 2)
            .Select(candidate => (Candidate: candidate, Name: Path.GetFileName(candidate.Path)["key_".Length..]))
            .Where(file => requestedProfile is null || file.Name == requestedProfile || file.Candidate.Profile == requestedProfile)
            .ToArray();
        var bareProfiles = new Dictionary<string, BareProfile>(StringComparer.Ordinal);
        if (possible.Length == 0) { return bareProfiles; }

        ILookup<string, string> accounts;
        try
        {
            accounts = CacheDatabaseLocator.AccountFolders(tdataPath, cancellationToken)
                .ToLookup(CacheDatabaseLocator.ProfileName, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return bareProfiles; }

        // A known slot owner or a candidate already assigned to the bare name takes precedence.
        var profilesWithCandidates = candidates.Select(candidate => candidate.Profile).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var (candidate, name) in possible)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (accounts.Contains(name) && !accounts.Contains(candidate.Profile!) && !profilesWithCandidates.Contains(name))
            {
                bareProfiles.Add(candidate.Path, new(name, [.. accounts[name]]));
            }
        }
        return bareProfiles;
    }

    private static string ResolveProfile(string tdataPath, string slotProfile, BareProfile? bare, LocalKey key,
        CancellationToken cancellationToken) => bare is not null && OpensAccountIndex(tdataPath, bare.Accounts, key, cancellationToken)
            ? bare.Name : slotProfile;

    private static bool OpensAccountIndex(string tdataPath, string[] accounts, LocalKey key, CancellationToken cancellationToken)
    {
        IReadOnlyList<CacheDatabase> databases;
        try { databases = CacheDatabaseLocator.Discover(tdataPath, accounts, [], cancellationToken); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }

        foreach (var database in databases)
        {
            var generations = CacheVersionStore.SelectGenerations(database.Path, includeOldVersions: true, warn: null, cancellationToken);
            foreach (var generation in generations)
            {
                foreach (var path in CacheVersionStore.EnumerateIndexPaths(generation.Path, generation.BinlogPath, cancellationToken))
                {
                    try
                    {
                        // The encrypted header verifies the key without replaying an index or reading cached values.
                        using var index = TdefFile.OpenIndex(path, key);
                        cancellationToken.ThrowIfCancellationRequested();
                        return true;
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or WrongKeyException
                        or UnauthorizedAccessException or CryptographicException)
                    {
                        // An unreadable index cannot confirm the bare key's owner.
                    }
                }
            }
        }
        return false;
    }
    private static IOrderedEnumerable<KeyCandidate> OrderedKeyCandidates(string tdataPath, CancellationToken cancellationToken,
        string? requestedProfile = null)
    {
        var candidates = new List<KeyCandidate>();
        try
        {
            foreach (var candidate in EnumerateKeyCandidates(tdataPath, cancellationToken, requestedProfile))
            {
                candidates.Add(candidate.Priority == 2 ? candidate with { Modified = SlotModified(candidate.Path) } : candidate);
            }
        }
        catch (Exception error) when (candidates.Count != 0 && error is (IOException or UnauthorizedAccessException))
        {
            // Known key files can be readable even when listing the directory is denied.
        }

        cancellationToken.ThrowIfCancellationRequested();
        return candidates.OrderBy(candidate => candidate.Priority).ThenByDescending(candidate => candidate.Modified);
    }

    private static IEnumerable<string> DataDirectories(string path)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        yield return root;
        yield return Path.Combine(root, "tdata");
    }

    /// <summary>Loads the default profile key, or the key of the only named profile if the default is absent.</summary>
    /// <param name="tdataPath">The <c>tdata</c> folder.</param>
    /// <param name="passcode">The local passcode, or an empty string when none is set.</param>
    /// <param name="diagnostics">Optional sink for human-readable notes.</param>
    /// <exception cref="LocalBlobCipher.WrongPasscodeException">The passcode is wrong.</exception>
    /// <exception cref="InvalidDataException">No key file could be read, or there are several named profiles and no default.</exception>
    public static LocalKey Load(string tdataPath, string passcode, Action<string>? diagnostics = null) =>
        Load(tdataPath, passcode, diagnostics, default);

    /// <summary>Loads the local key with cancellation during lookup and container verification.</summary>
    public static LocalKey Load(string tdataPath, string passcode, Action<string>? diagnostics, CancellationToken cancellationToken) =>
        TryLoad(tdataPath, passcode, diagnostics, cancellationToken) ?? throw NoReadableKey();

    /// <summary>Loads the local key of one named profile, such as <c>custom</c> for <c>user_custom#2</c>.</summary>
    public static LocalKey LoadProfile(string tdataPath, string profile, string passcode, Action<string>? diagnostics = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);
        var name = profile.ToLowerInvariant();
        if (!CacheDatabaseLocator.IsProfileName(name)) { throw new ArgumentException("Invalid cache profile name.", nameof(profile)); }
        var candidates = OrderedKeyCandidates(tdataPath, cancellationToken, name).ToArray();
        var key = TryLoadRequestedProfile(tdataPath, candidates, name, passcode, diagnostics, cancellationToken);
        if (key is null && name == CacheDatabaseLocator.DefaultProfile
            && !candidates.Any(candidate => candidate.Profile is not null && candidate.Profile != name
                && TryReadKeyFile(candidate, cancellationToken) is not null))
        {
            key = TryLoadLegacyFallback(candidates, passcode, diagnostics, cancellationToken);
        }
        return key ?? throw NoReadableKey();
    }

    private static LocalKey? TryLoadRequestedProfile(string tdataPath, KeyCandidate[] candidates, string name, string passcode,
        Action<string>? diagnostics, CancellationToken cancellationToken)
    {
        var bareProfiles = FindBareProfiles(tdataPath, candidates, cancellationToken, name);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate.Profile is not { } slotProfile) { continue; }
            bareProfiles.TryGetValue(candidate.Path, out var bare);
            if (slotProfile != name && bare?.Name != name) { continue; }
            var diagnosticProfile = bare?.Name ?? slotProfile;
            LocalKey? key;
            try { key = TryLoadKey(candidate, passcode, bare is null ? diagnostics : null, cancellationToken); }
            catch (LocalBlobCipher.WrongPasscodeException) when (diagnosticProfile != name) { continue; }
            if (key is null || ResolveProfile(tdataPath, slotProfile, bare, key, cancellationToken) != name) { continue; }
            if (bare is not null) { ReportLoadedKey(candidate, diagnostics); }
            return key;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    private static LocalKey? TryLoad(string tdataPath, string passcode, Action<string>? diagnostics, CancellationToken cancellationToken)
    {
        var candidates = OrderedKeyCandidates(tdataPath, cancellationToken)
            .OrderByDescending(candidate => candidate.Profile == CacheDatabaseLocator.DefaultProfile).ToArray();
        ProfileKey? named = null;
        var multipleNamed = false;
        foreach (var result in ReadProfileKeys(tdataPath, candidates, passcode, diagnostics, cancellationToken))
        {
            if (result.Profile == CacheDatabaseLocator.DefaultProfile) { return result.Key ?? throw result.Error!; }
            multipleNamed |= named.HasValue;
            named ??= result;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (multipleNamed) { throw UiText.InvalidData("ChooseCacheKeyProfile"); }
        if (named?.Error is { } locked) { throw locked; }
        return named?.Key ?? TryLoadLegacyFallback(candidates, passcode, diagnostics, cancellationToken);
    }

    private static LocalKey? TryLoadLegacyFallback(KeyCandidate[] candidates, string passcode, Action<string>? diagnostics,
        CancellationToken cancellationToken)
    {
        // A standalone legacy backup can lack a recognized profile name. Its slots still
        // belong to one directory. Check for ambiguity before trying any verified slot.
        var verified = new List<(KeyCandidate Candidate, LocalKeyFile File)>();
        string? directory = null;
        foreach (var candidate in candidates)
        {
            if (candidate.Profile is not null || TryReadKeyFile(candidate, cancellationToken) is not { } file) { continue; }
            var candidateDirectory = Path.GetDirectoryName(candidate.Path);
            if (directory is not null && !string.Equals(directory, candidateDirectory, StringComparison.Ordinal))
            {
                throw UiText.InvalidData("ChooseLegacyMapDirectory");
            }
            directory = candidateDirectory;
            verified.Add((candidate, file));
        }

        foreach (var (candidate, file) in verified)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryLoadKey(candidate, passcode, diagnostics, cancellationToken, verifiedFile: file) is { } key) { return key; }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    private static LocalKey? TryLoadKey(KeyCandidate candidate, string passcode, Action<string>? diagnostics,
        CancellationToken cancellationToken, bool tryUnprotected = false, LocalKeyFile? verifiedFile = null)
    {
        var path = candidate.Path;
        var legacy = candidate.Legacy;
        try
        {
            var file = verifiedFile ?? LocalKeyFile.Read(path, legacy, cancellationToken);
            LocalKey localKey;
            try { localKey = file.Unlock(passcode, cancellationToken); }
            catch (LocalBlobCipher.WrongPasscodeException) when (tryUnprotected && !file.HasCommittedPasscodeWrap)
            {
                // Other profiles may be open. Check the same slot without substituting an older key or a committed passcode wrap.
                localKey = file.Unlock(string.Empty, cancellationToken);
            }
            ReportLoadedKey(candidate, diagnostics);
            return localKey;
        }
        catch (LocalBlobCipher.WrongPasscodeException)
        {
            throw new LocalBlobCipher.WrongPasscodeException(
                legacy ? $"Wrong passcode: the legacy map file {Path.GetFileName(path)} did not decrypt."
                    : $"Wrong passcode: {Path.GetFileName(path)} did not decrypt.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            diagnostics?.Invoke($"Skipped {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    private static void ReportLoadedKey(KeyCandidate candidate, Action<string>? diagnostics) =>
        diagnostics?.Invoke(candidate.Legacy ? $"Local key loaded from the legacy map file {Path.GetFileName(candidate.Path)}."
            : $"Local key loaded from {Path.GetFileName(candidate.Path)}.");

    private static InvalidDataException NoReadableKey() =>
        UiText.WithMessageKey(new InvalidDataException(UiText.English["NoReadableKey"]), "NoReadableKey");

    private static LocalKeyFile? TryReadKeyFile(KeyCandidate candidate, CancellationToken cancellationToken)
    {
        try { return LocalKeyFile.Read(candidate.Path, candidate.Legacy, cancellationToken); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private static IEnumerable<KeyCandidate> EnumerateKeyCandidates(string tdataPath, CancellationToken cancellationToken,
        string? requestedProfile = null)
    {
        var namedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in EnumerateModernKeyFiles(tdataPath, cancellationToken))
        {
            // Telegram uses key_<profile>s, with older copies in the 0 and 1 slots.
            var profile = Path.GetFileName(path).AsSpan("key_".Length);
            var suffix = profile.Length > 1 ? profile[^1] : '\0';
            var priority = suffix switch { 's' => 0, '0' or '1' => 2, _ => 1 };
            if (priority != 1) { profile = profile[..^1]; }
            if (!CacheDatabaseLocator.IsProfileName(profile)) { continue; }
            var name = profile.ToString();
            namedKeys.Add(name);
            yield return new(path, false, name, priority);
        }
        Dictionary<string, string>? legacyProfiles = null;
        foreach (var path in EnumerateLegacyMapFiles(tdataPath, cancellationToken))
        {
            legacyProfiles ??= LegacyProfiles(tdataPath, requestedProfile, namedKeys, cancellationToken);
            var folder = Path.GetFileName(Path.GetDirectoryName(path)!);
            if (legacyProfiles.TryGetValue(folder, out var profile)) { yield return new(path, true, profile, 3); }
            else { yield return new(path, true, null, 4); }
        }
    }

    private static Dictionary<string, string> LegacyProfiles(string tdataPath, string? requestedProfile,
        IEnumerable<string> namedKeys, CancellationToken token)
    {
        var names = CacheDatabaseLocator.AccountFolders(tdataPath, token)
            .Select(CacheDatabaseLocator.ProfileName)
            .Concat(namedKeys)
            .Prepend(CacheDatabaseLocator.DefaultProfile);
        if (requestedProfile is not null) { names = names.Append(requestedProfile); }

        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            // Telegram Desktop v2.0.1, storage/localstorage.cpp, _readMap() and toFilePart():
            // the initial 64 bits of the profile name's MD5 form the map directory, low nibble first.
            var hex = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 8));
            var folder = string.Create(hex.Length, hex, static (chars, source) =>
            {
                for (var index = 0; index < chars.Length; index += 2)
                {
                    chars[index] = source[index + 1];
                    chars[index + 1] = source[index];
                }
            });
            folders.TryAdd(folder, name);
        }
        return folders;
    }

    private static IEnumerable<string> EnumerateModernKeyFiles(string tdataPath, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in ModernKeyFileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(tdataPath, name);
            if (File.Exists(path) && seen.Add(path))
            {
                yield return path;
            }
        }

        // A custom -key=<name> launch argument produces e.g. "key_custom".
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(tdataPath))
        {
            yield break;
        }

        foreach (var entry in InNameOrder(Directory.EnumerateFiles(tdataPath, "key_*"), cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seen.Add(entry))
            {
                yield return entry;
            }
        }
    }

    internal static IEnumerable<string> EnumerateLegacyMapFiles(string tdataPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(tdataPath))
        {
            yield break;
        }

        foreach (var directory in InNameOrder(Directory.EnumerateDirectories(tdataPath), cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(directory);
            if (!IsLegacyMapDirectoryName(name))
            {
                continue;
            }

            var safe = Path.Combine(directory, "maps");
            if (File.Exists(safe)) { yield return safe; }
            cancellationToken.ThrowIfCancellationRequested();
            var first = Path.Combine(directory, "map0");
            var second = Path.Combine(directory, "map1");
            var hasFirst = File.Exists(first);
            var hasSecond = File.Exists(second);
            if (hasFirst && hasSecond && SlotModified(second) > SlotModified(first)) { (first, second) = (second, first); }
            if (hasFirst) { yield return first; }
            cancellationToken.ThrowIfCancellationRequested();
            if (hasSecond) { yield return second; }
            var bare = Path.Combine(directory, "map");
            if (File.Exists(bare)) { yield return bare; }
        }
    }

    private static DateTime SlotModified(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return default; }
    }

    private static List<string> InNameOrder(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var ordered = new List<string>();
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ordered.Add(path);
        }
        cancellationToken.ThrowIfCancellationRequested();
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    internal static bool IsLegacyMapDirectoryName(string value)
    {
        if (value.Length != 16) { return false; }
        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Cheap sanity probe: does <paramref name="localKey"/> open the given file?
    /// </summary>
    public static bool CanOpen(string path, LocalKey localKey)
    {
        try
        {
            using var file = TdefFile.Open(path, localKey);
            return file.PayloadSize >= 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or WrongKeyException
                                       or CryptographicException)
        {
            return false;
        }
    }
}
