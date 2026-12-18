using System.Windows;
using System.Windows.Threading;

namespace TaoView.Controls.Motion;

/// <summary>
/// F18 shared close. The first close cancels, plays a 120 ms exit, then closes for real.
/// A second close is ignored. Shutdown skips the animation. Activation aborts and replays enter.
/// </summary>
public static partial class TaoMotion
{
    private sealed class WindowExitState
    {
        public bool Closing;
        public bool Bypass;
        public FrameworkElement? Surface;
    }

    private static readonly DependencyProperty WindowExitStateProperty =
        DependencyProperty.RegisterAttached("WindowExitState", typeof(WindowExitState), typeof(TaoMotion), new PropertyMetadata(null));

    public static void EnableWindowExit(Window window, FrameworkElement surface)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(surface);
        if (window.GetValue(WindowExitStateProperty) is WindowExitState) return;

        var state = new WindowExitState { Surface = surface };
        window.SetValue(WindowExitStateProperty, state);
        window.Closing += (_, e) => OnWindowExitClosing(window, state, e);
        window.Activated += (_, _) => AbortWindowExit(window, state);
    }

    /// <summary>Closes immediately. Used by shutdown and by tests that assert the bypass.</summary>
    public static void CloseWindowImmediate(Window window)
    {
        if (window.GetValue(WindowExitStateProperty) is WindowExitState state)
            state.Bypass = true;
        window.Close();
    }

    private static void OnWindowExitClosing(Window window, WindowExitState state, System.ComponentModel.CancelEventArgs e)
    {
        if (state.Bypass || IsDispatcherShuttingDown(window.Dispatcher))
        {
            state.Bypass = true;
            return;
        }
        if (state.Closing)
        {
            e.Cancel = true;
            return;
        }

        FrameworkElement? surface = state.Surface;
        if (surface is null || !window.IsLoaded)
            return;

        state.Closing = true;
        e.Cancel = true;
        window.IsHitTestVisible = false;
        PlayExit(surface, () => FinishWindowExit(window, state), toOffsetY: -4, toScale: 0.98);
    }

    private static void FinishWindowExit(Window window, WindowExitState state)
    {
        if (!state.Closing) return;
        state.Bypass = true;
        try
        {
            window.Close();
        }
        catch
        {
            state.Bypass = false;
            state.Closing = false;
            window.IsHitTestVisible = true;
        }
    }

    private static void AbortWindowExit(Window window, WindowExitState state)
    {
        if (!state.Closing || state.Bypass || state.Surface is null) return;
        state.Closing = false;
        window.IsHitTestVisible = true;
        NextToken(state.Surface, StageTokenProperty);
        PlayEnter(state.Surface, fromOffsetX: 0, fromOffsetY: -4, fromScale: 0.98, duration: TaoDuration.Micro);
    }

    private static bool IsDispatcherShuttingDown(Dispatcher dispatcher) =>
        dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished;
}
