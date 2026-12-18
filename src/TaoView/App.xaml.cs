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
    private string _backupFilePath = string.Empty;
    private bool _startupCompleted;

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
            Views.TaoMessageDialog.Inform(null, "TaoView", "TaoView 已在运行中，请在系统托盘查看图标。");
            Shutdown(0);
            return;
        }

        // Register crash / session-ending hooks BEFORE touching any OS state
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        SessionEnding += OnSessionEnding;

        string dataDir = ConfigService.ResolveDefaultDataDirectory();
        _backupFilePath = Path.Combine(dataDir, "backup.json");
        TaoLog.Initialize(dataDir);
        TaoLog.Info("App", $"TaoView starting (v{typeof(App).Assembly.GetName().Version}, pid={Environment.ProcessId})");

        try
        {
            _services = new TaoViewServices();
            _services.Start();
            _startupCompleted = true;
        }
        catch (Exception ex)
        {
            LogExceptionSafe("StartupFailure", ex);
            SafeRestoreAndDispose();
            Views.TaoMessageDialog.Inform(
                null,
                "TaoView 启动失败",
                $"TaoView 初始化过程中发生异常，已自动恢复 Windows 原生桌面状态。\n\n详情：{ex.Message}");
            Shutdown(1);
        }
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
        // Never swallow exceptions during startup or fatal OOM/AV; always restore native desktop state
        if (!_startupCompleted || e.Exception is OutOfMemoryException or AccessViolationException)
        {
            SafeRestoreAndDispose();
            if (!_startupCompleted)
            {
                e.Handled = true;
                Shutdown(1);
            }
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
        if (!string.IsNullOrWhiteSpace(_backupFilePath))
        {
            try { TaoView.Native.NativeStateRecovery.RestoreFromBackupSafe(_backupFilePath); } catch { }
        }

        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
    }
}
