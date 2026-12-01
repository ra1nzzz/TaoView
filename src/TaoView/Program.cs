using System;
using TaoView.Native;

namespace TaoView;

/// <summary>
/// Explicit application entry point so `--silent-run` completes before initializing WPF BAML/Dispatcher.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (SilentRunnerHost.TryHandleSilentRunArgs(args, out int silentExitCode))
        {
            return silentExitCode;
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
