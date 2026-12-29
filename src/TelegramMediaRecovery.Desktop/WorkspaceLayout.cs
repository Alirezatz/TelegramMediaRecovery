using System.IO;
using System.Text.Json;

namespace TelegramMediaRecovery.Desktop;

/// <summary>Only deliberate layout choices persist. A narrow window can temporarily shrink either pane.</summary>
internal sealed record WorkspaceLayout(double FilterWidth = 213, double? PreviewWidth = null, bool CompactRows = false)
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TelegramMediaRecovery", "workspace.json");

    public double PreferredPreviewWidth(double windowWidth) =>
        PreviewWidth ?? Math.Clamp(Math.Round((windowWidth - 280) * 0.36), 326, 480);

    public static WorkspaceLayout Load(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            var layout = JsonSerializer.Deserialize<WorkspaceLayout>(input);
            if (layout is { FilterWidth: >= 190 and <= 350, PreviewWidth: null or (>= 285 and <= 560) }) { return layout; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
