using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TelegramMediaRecovery.Core.Cache;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Core.Extraction;

/// <summary>Opens a validated run directory and holds the reservation for a reused destination.</summary>
internal sealed class RecoveryOutput : IDisposable
{
    private const uint NtVolumeName = 2; // VOLUME_NAME_NT with FILE_NAME_NORMALIZED
    private readonly FileStream? _reservation;
    public string DestinationPath { get; }
    public string DirectoryPath { get; }

    private RecoveryOutput(string destination, string directory, FileStream? reservation = null)
    {
        DestinationPath = destination;
        DirectoryPath = directory;
        _reservation = reservation;
    }

    public static RecoveryOutput Open(string sourcePath, string destination, CancellationToken token, bool reuseEmptyDestination = false)
    {
        var directory = ResolveOutsideSource(sourcePath, destination, token);
        token.ThrowIfCancellationRequested();
        if (!reuseEmptyDestination) { return OpenNewRun(directory); }

        directory = Directory.CreateDirectory(directory).FullName;
        if (!Directory.EnumerateFileSystemEntries(directory).Any())
        {
            var marker = Path.Combine(directory, ".tmr-export");
            var claim = TryReserve(marker);
            if (claim is not null)
            {
                try
                {
                    // A different run may have finished between the empty check and reservation.
                    if (!Directory.EnumerateFileSystemEntries(directory).Any(entry => entry != marker))
                    {
                        return new RecoveryOutput(directory, directory, claim);
                    }
                }
                catch
                {
                    claim.Dispose();
                    throw;
                }
                claim.Dispose();
            }
        }

        return OpenNewRun(directory);
    }

    public static RecoveryOutput? TryOpenExisting(string sourcePath, string destination, CancellationToken token,
        out Exception? validationError)
    {
        validationError = null;
        if (!Directory.Exists(destination)) { return null; }
        try
        {
            var directory = ResolveOutsideSource(sourcePath, destination, token);
            token.ThrowIfCancellationRequested();
            return Directory.Exists(directory) ? OpenNewRun(directory) : null;
        }
        catch (Exception error) when (error is not SourceLayoutUnverifiedException
            && error is (ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException))
        {
            validationError = error;
            return null;
        }
    }

    private static RecoveryOutput OpenNewRun(string destination) => new(destination,
        Directory.CreateDirectory(Path.Combine(destination, $"recovery-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}")).FullName);

    public static void EnsureOutsideSource(string sourcePath, string destination, CancellationToken cancellationToken = default) =>
        _ = ResolveOutsideSource(sourcePath, destination, cancellationToken);

    private static string ResolveOutsideSource(string sourcePath, string destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsAtOrBelow(Path.GetFullPath(destination), Path.GetFullPath(sourcePath)))
        {
            ThrowOverlap();
        }
        var target = ResolveDirectory(destination);
        string? windowsAncestor = null;
        HashSet<UnixDirectoryIdentity>? unixAncestors = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var parent = ExistingAncestor(target, cancellationToken);
                windowsAncestor = WindowsFinalPath(parent, NtVolumeName) ?? throw new IOException($"Could not resolve {parent} by handle.");
            }
            else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                var parent = ExistingAncestor(target, cancellationToken);
                var resolvedParent = UnixDirectoryIdentity.Resolve(parent);
                target = parent == target ? resolvedParent : Path.Combine(resolvedParent, Path.GetRelativePath(parent, target));
                unixAncestors = [];
                for (DirectoryInfo? directory = new(resolvedParent); directory is not null; directory = directory.Parent)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    unixAncestors.Add(UnixDirectoryIdentity.Read(directory.FullName));
                }
            }
        }
        catch (Exception error) when (IsVerificationError(error))
        {
            const string key = "OutputSourceUnverified";
            throw UiText.WithMessageKey(new IOException(UiText.English[key], error), key);
        }

        bool overlaps;
        try { overlaps = OverlapsSource(); }
        catch (Exception error) when (IsVerificationError(error))
        {
            throw UiText.WithMessageKey(new SourceLayoutUnverifiedException(error), SourceLayoutUnverifiedException.MessageKey);
        }
        if (overlaps) { ThrowOverlap(); }
        return target;

        bool OverlapsSource()
        {
            foreach (var path in CacheSource.EnumerateReadDirectories(sourcePath, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resolved = ResolveDirectory(path);
                if (IsAtOrBelow(target, resolved)) { return true; }
                if (windowsAncestor is not null)
                {
                    var windowsSource = WindowsFinalPath(resolved, NtVolumeName) ?? throw new IOException($"Could not resolve {resolved} by handle.");
                    if (WindowsNamesOverlap(windowsAncestor, windowsSource)) { return true; }
                }
                if (unixAncestors?.Contains(UnixDirectoryIdentity.Read(resolved)) == true) { return true; }
            }
            return false;
        }

        static void ThrowOverlap()
        {
            throw UiText.WithMessageKey(new ArgumentException(UiText.English["OutputOverlapsSource"], nameof(destination)), "OutputOverlapsSource");
        }
    }

    private static bool IsVerificationError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException;

    private static bool IsAtOrBelow(string path, string directory, StringComparison comparison = StringComparison.Ordinal)
    {
        var separator = Path.DirectorySeparatorChar;
        return (path.TrimEnd(separator) + separator).StartsWith(directory.TrimEnd(separator) + separator, comparison);
    }

    private static bool WindowsNamesOverlap(string ancestor, string source)
    {
        if (!IsAtOrBelow(ancestor, source, StringComparison.OrdinalIgnoreCase)) { return false; }
        source = source.TrimEnd(Path.DirectorySeparatorChar);
        if (ancestor.StartsWith(source, StringComparison.Ordinal)) { return true; }

        // Both names are normalized NT paths from open handles. On a case-sensitive NTFS
        // directory, the component at the same depth can identify a different directory.
        return ReadWindowsDirectoryId(ancestor[..source.Length]) == ReadWindowsDirectoryId(source);
    }

    private static WindowsFileId ReadWindowsDirectoryId(string ntPath)
    {
        const int fileIdInfo = 18; // FILE_ID_INFO in winbase.h
        using var handle = OpenWindowsDirectory(@"\\?\GLOBALROOT" + ntPath);
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, fileIdInfo, out var id, (uint)Marshal.SizeOf<WindowsFileId>()))
        {
            throw new IOException($"Could not read the directory identity of {ntPath} (error {Marshal.GetLastPInvokeError()}).");
        }
        return id;
    }

    public void Dispose() => _reservation?.Dispose();

    private static FileStream? TryReserve(string marker)
    {
        try { return new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { return null; }
    }

    private static string ResolveDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Directory.Exists(current) && new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true) is { } link)
            {
                current = OperatingSystem.IsWindows() ? ResolveWindowsDirectoryLink(current, link.FullName) : link.FullName;
            }
        }
        // An extended Windows path can name a different directory from its unprefixed spelling.
        return current;
    }

    private static string ResolveWindowsDirectoryLink(string path, string candidate)
    {
        const uint dosVolumeName = 0; // VOLUME_NAME_DOS with FILE_NAME_NORMALIZED
        var exact = WindowsFinalPath(path, dosVolumeName);
        if (exact is null) { return path; }

        // ResolveLinkTarget can discard extended syntax even when it changes which directory opens.
        return string.Equals(exact, candidate, StringComparison.Ordinal)
            || string.Equals(exact, WindowsFinalPath(candidate, dosVolumeName), StringComparison.Ordinal)
            ? candidate : exact;
    }

    private static string ExistingAncestor(string path, CancellationToken cancellationToken)
    {
        // Only a confirmed missing component can be skipped when resolving a new destination.
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(directory.FullName) & FileAttributes.Directory) != 0) { return directory.FullName; }
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { continue; }
            throw new IOException($"{directory.FullName} is not a directory.");
        }
        throw new DirectoryNotFoundException($"No existing directory was found for {path}.");
    }

    private static string? WindowsFinalPath(string path, uint flags)
    {
        using var handle = OpenWindowsDirectory(path);
        if (handle.IsInvalid) { return null; }

        var name = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, flags);
        if (length >= name.Capacity)
        {
            name.EnsureCapacity(checked((int)length));
            length = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, flags);
        }
        return length == 0 || length >= name.Capacity ? null : name.ToString();
    }

    private static SafeFileHandle OpenWindowsDirectory(string path)
    {
        const uint openDirectory = 0x02000000; // FILE_FLAG_BACKUP_SEMANTICS
        return CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, openDirectory, IntPtr.Zero);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct WindowsFileId(ulong Volume, ulong Low, ulong High);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out WindowsFileId id, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare sharing, IntPtr security,
        FileMode creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
}

internal sealed class SourceLayoutUnverifiedException(Exception cause) : IOException(UiText.English[MessageKey], cause)
{
    internal const string MessageKey = "SourceLayoutUnverified";
}
