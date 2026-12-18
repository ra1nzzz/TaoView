using System.ComponentModel;
using TaoView.Controls.Motion;

namespace TaoView.Views;

/// <summary>
/// F18 unified window exit choreography for SettingsWindow.
/// </summary>
public partial class SettingsWindow
{
    private void InitializeSettingsMotion()
    {
        Closing += OnSettingsBeforeExit;
        TaoMotion.EnableWindowExit(this, SettingsRootBorder);
    }

    private void OnSettingsBeforeExit(object? sender, CancelEventArgs e)
    {
        AboutFluidOrb.IsAnimating = false;
        CancelHotkeyRecording();
    }
}
