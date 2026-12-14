using System.IO;

namespace TelegramMediaRecovery.Desktop;

public enum LanguageSelection { System, English, SimplifiedChinese }

internal sealed class LanguagePreference(string path)
{
    public static LanguagePreference Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TelegramMediaRecovery", "language.txt"));

    public LanguageSelection Load()
    {
        try
        {
            return File.ReadAllText(path).Trim() switch
            {
                "en-US" => LanguageSelection.English,
                "zh-CN" => LanguageSelection.SimplifiedChinese,
                _ => LanguageSelection.System,
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return LanguageSelection.System; }
    }

    public void Save(LanguageSelection language)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, language switch
            {
                LanguageSelection.English => "en-US",
                LanguageSelection.SimplifiedChinese => "zh-CN",
                _ => "system",
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
