using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Desktop.ViewModels;

/// <summary>A selection value with a display label that follows the window language.</summary>
public class LocalizedOption<T>(T value, string labelKey, UiText text) : ObservableObject
{
    private UiText _text = text;
    public T Value { get; } = value;
    public string Label => _text[labelKey];
    internal void SetLanguage(UiText text) => Set(ref _text, text, nameof(Label));
}

public sealed class MediaCategoryOption(MediaCategory value, string labelKey, UiText text, Action<MediaCategory, bool> onCheckChanged)
    : LocalizedOption<MediaCategory>(value, labelKey, text)
{
    private bool _isChecked;

    public bool IsChecked
    {
        get => _isChecked;
        set { if (value != _isChecked) { onCheckChanged(Value, value); } }
    }

    internal void UpdateCheck(MediaCategory categories) => Set(ref _isChecked, (categories & Value) != 0, nameof(IsChecked));
}
