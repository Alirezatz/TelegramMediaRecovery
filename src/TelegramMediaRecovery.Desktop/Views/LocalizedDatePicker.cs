using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace TelegramMediaRecovery.Desktop.Views;

/// <summary>Uses the window language for the empty date text.</summary>
public sealed class LocalizedDatePicker : DatePicker
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.Register(
        nameof(Placeholder), typeof(string), typeof(LocalizedDatePicker), new PropertyMetadata(string.Empty));

    public string Placeholder
    {
        get => (string)GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_TextBox") is not DatePickerTextBox editor) { return; }
        editor.ApplyTemplate();
        if (editor.Template.FindName("PART_Watermark", editor) is ContentControl watermark)
        {
            watermark.SetBinding(ContentControl.ContentProperty, new Binding(nameof(Placeholder)) { Source = this });
        }
    }
}
