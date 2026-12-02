using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using TaoView.Services;

namespace TaoView;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\TaoView_DesktopSuite_SingleInstance";
    private Mutex? _singleInstanceMutex;
    private TaoViewServices? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Fast zero-flash silent runner mode (`TaoView.exe --silent-run --b64 <spec>`):
        // executes BEFORE single-instance mutex & WPF windows so scheduled tasks launch on CreateDesktopW("TaoView_Silent") with 0-frame flash!
        if (TaoView.Native.SilentRunnerHost.TryHandleSilentRunArgs(e.Args, out int silentExitCode))
        {
            Environment.Exit(silentExitCode);
            return;
        }

        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "TaoView 已在运行中，请在系统托盘查看图标。",
                "TaoView",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        // Register crash / session-ending hooks BEFORE touching any OS state
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        SessionEnding += OnSessionEnding;

        TaoLog.Initialize(ConfigService.ResolveDefaultDataDirectory());
        TaoLog.Info("App", $"TaoView starting (v{typeof(App).Assembly.GetName().Version}, pid={Environment.ProcessId})");

        _services = new TaoViewServices();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        TaoLog.Info("App", $"TaoView exiting (code={e.ApplicationExitCode})");
        SafeRestoreAndDispose();
        base.OnExit(e);
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        TaoLog.Info("App", $"Windows session ending (reason={e.ReasonSessionEnding})");
        SafeRestoreAndDispose();
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        LogExceptionSafe("UnhandledException", e.ExceptionObject as Exception);
        SafeRestoreAndDispose();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogExceptionSafe("DispatcherUnhandledException", e.Exception);
        // Keep app alive on minor UI exceptions; restore native OS state if fatal
        if (e.Exception is OutOfMemoryException or AccessViolationException)
        {
            SafeRestoreAndDispose();
            return;
        }
        e.Handled = true;
    }

    private static void LogExceptionSafe(string tag, Exception? ex)
    {
        if (ex is null) return;
        TaoLog.Error("App", tag, ex);
        try
        {
            string dir = ConfigService.ResolveDefaultDataDirectory();
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "last-error.log");
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 262_144)
            {
                File.WriteAllText(logPath, string.Empty);
            }
            string entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] [{tag}] {ex}\n\n";
            File.AppendAllText(logPath, entry);
        }
        catch { }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        TaoLog.Error("App", "UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private void SafeRestoreAndDispose()
    {
        try { _services?.RestoreAllNativeStateSafe(); } catch { }
        try { _services?.Dispose(); } catch { }
        _services = null;

        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
    }
}
