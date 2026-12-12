using System.IO;

namespace TelegramMediaRecovery.Desktop;

internal sealed class ExportFolderPreference(string path)
{
    public static ExportFolderPreference Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TelegramMediaRecovery", "export-folder.txt"));

    public string Load()
    {
        try
        {
            var folder = File.ReadAllText(path);
            return Path.IsPathFullyQualified(folder) ? folder : string.Empty;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return string.Empty; }
    }

    public void Save(string folder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(staging, folder);
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
