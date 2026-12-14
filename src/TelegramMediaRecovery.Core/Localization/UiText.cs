using System.Globalization;
using System.Resources;

namespace TelegramMediaRecovery.Core.Localization;

public enum UiLanguage { English, SimplifiedChinese }

/// <summary>Application text, independent of the culture used for cache data and command-line parsing.</summary>
public sealed class UiText
{
    private const string ErrorKey = "TelegramMediaRecovery.MessageKey";
    private readonly ResourceManager _resources;

    private UiText(UiLanguage language, string resource)
    {
        Language = language;
        // Both catalogs are embedded directly so the invariant CLI and single-file builds can read them.
        _resources = new ResourceManager($"{typeof(UiText).Namespace}.{resource}", typeof(UiText).Assembly);
    }

    public static UiText English { get; } = new(UiLanguage.English, "UiEnglish");
    public static UiText SimplifiedChinese { get; } = new(UiLanguage.SimplifiedChinese, "UiSimplifiedChinese");
    public static UiText For(UiLanguage language) => language == UiLanguage.SimplifiedChinese ? SimplifiedChinese : English;
    public UiLanguage Language { get; }
    public string LanguageTag => Language == UiLanguage.SimplifiedChinese ? "zh-CN" : "en-US";

    public string this[string key] => Find(key) ?? English.Find(key) ?? key;

    public string Format(string key, params object[] arguments) =>
        string.Format(CultureInfo.InvariantCulture, this[key], arguments);

    public string Describe(Exception error, string? fallbackKey = null)
    {
        if (error.Data[ErrorKey] is UiMessage[] messages) { return RenderLines(messages); }
        if (Language == UiLanguage.English) { return error.Message; }
        var key = error.Data[ErrorKey] as string ?? fallbackKey;
        return key is null ? error.Message : this[key];
    }

    /// <summary>Creates a data error whose message follows the display language when rendered.</summary>
    public static InvalidDataException InvalidData(string key, Exception? inner = null) =>
        WithMessageKey(new InvalidDataException(English[key], inner), key);

    internal InvalidDataException InvalidData(string key, IReadOnlyList<UiMessage> details)
    {
        UiMessage[] messages = [new(key), .. details];
        var error = new InvalidDataException(RenderLines(messages));
        error.Data[ErrorKey] = messages;
        return error;
    }

    internal static T WithMessageKey<T>(T error, string key) where T : Exception
    {
        error.Data[ErrorKey] = key;
        return error;
    }

    private string RenderLines(UiMessage[] messages) =>
        string.Join(Environment.NewLine, messages.Select(message => message.Render(this)));

    private string? Find(string key) => _resources.GetString(key, CultureInfo.InvariantCulture);
}

/// <summary>Text arguments retained until a status message is displayed in the current language.</summary>
public readonly struct UiMessage(string key, params object[] arguments)
{
    public string Render(UiText text) => key is null ? string.Empty : arguments switch
    {
        [] => text[key],
        [Exception error] => text.Format(key, text.Describe(error)),
        _ => text.Format(key, arguments),
    };
}
