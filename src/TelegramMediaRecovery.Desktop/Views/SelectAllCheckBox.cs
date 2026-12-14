using System.Windows.Controls;

namespace TelegramMediaRecovery.Desktop.Views;

/// <summary>Displays a mixed state but only lets the user check or uncheck the visible rows.</summary>
public sealed class SelectAllCheckBox : CheckBox
{
    protected override void OnToggle() => SetCurrentValue(IsCheckedProperty, IsChecked != true);
}
