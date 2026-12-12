namespace TelegramMediaRecovery.Core;

/// <summary>Owns an exclusively created temporary file until it is published or discarded.</summary>
internal sealed class StagedFile(string basePath) : IDisposable
{
    private bool _created;
    public string Path { get; } = TemporaryPath(basePath);

    private static string TemporaryPath(string target)
    {
        // Keep staging in the same directory even when the destination fills a filename component.
        var suffix = ".tmp-" + Guid.NewGuid().ToString("N");
        var name = System.IO.Path.GetFileName(target.AsSpan());
        return System.Text.Encoding.UTF8.GetByteCount(name) + suffix.Length <= 255
            ? target + suffix
            : target[..^name.Length] + suffix;
    }

    /// <summary>Keep an existing file intact until its replacement is fully written and closed.</summary>
    public static void Replace(string destination, Action<Stream> write)
    {
        var target = System.IO.Path.GetFullPath(destination);
        using var staging = new StagedFile(target);
        using (var output = staging.Create()) { write(output); }
        staging.Publish(target, overwrite: true);
    }

    public FileStream Create(FileAccess access = FileAccess.Write)
    {
        var stream = CreateNew(Path, access);
        _created = true;
        return stream;
    }

    internal static FileStream CreateNew(string path, FileAccess access) => access == FileAccess.ReadWrite
        ? new(path, FileMode.CreateNew, access, FileShare.None, 64 * 1024, FileOptions.RandomAccess)
        : new(path, FileMode.CreateNew, access, FileShare.None);

    public void Publish(string destination, CancellationToken token = default, bool overwrite = false)
    {
        token.ThrowIfCancellationRequested();
        File.Move(Path, destination, overwrite);
        _created = false;
    }

    public void Dispose()
    {
        if (!_created) { return; }
        _created = false;
        try { File.Delete(Path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
