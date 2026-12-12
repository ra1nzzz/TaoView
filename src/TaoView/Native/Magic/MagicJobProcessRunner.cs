using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TaoView.Services.Magic;

namespace TaoView.Native.Magic;

/// <summary>
/// Direct Hardened Local Process Runner behind IMagicProcessRunner:
/// - Runs CLI inside an isolated empty temp directory (%TEMP%\TaoView\magic-gen\&lt;guid&gt;\work)
/// - Isolates process + ALL descendants on an invisible Win32 desktop (CreateDesktopW) with
///   CREATE_NO_WINDOW + STARTF_USESHOWWINDOW(SW_HIDE) so even grandchildren (agy sub-workers,
///   conhost.exe, cmd.exe, python/node helpers) can NEVER flash a visible console window!
/// - Starts process CREATE_SUSPENDED, attaches to a JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE Job Object
///   BEFORE ResumeThread (zero race window), and terminates the entire job tree on cancel/timeout/abort.
/// - Preserves user login &amp; proxy env vars while stripping injection hooks (NODE_OPTIONS, DOTNET_STARTUP_HOOKS, etc.)
/// - Bounded concurrent stdout/stderr draining + real-time AbortOnStderrTokens kill.
/// </summary>
internal sealed class MagicJobProcessRunner : IMagicProcessRunner
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    private const uint HANDLE_FLAG_INHERIT = 0x00000001;
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private const short SW_HIDE = 0;

    // DESKTOP_READOBJECTS | DESKTOP_CREATEWINDOW | DESKTOP_CREATEMENU | DESKTOP_HOOKCONTROL | DESKTOP_WRITEOBJECTS | STANDARD_RIGHTS_REQUIRED
    private const uint HiddenDesktopAccess = 0x000F01FF;

    private static readonly string[] StrippedEnvVars =
    {
        "NODE_OPTIONS",
        "DOTNET_STARTUP_HOOKS",
        "COR_ENABLE_PROFILING",
        "CORECLR_ENABLE_PROFILING",
        "PYTHONPATH",
        "PYTHONSTARTUP"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public nint lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle hJob,
        int infoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle hJob, uint uExitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktopW(
        string lpszDesktop,
        nint lpszDevice,
        nint pDevmode,
        uint dwFlags,
        uint dwDesiredAccess,
        nint lpsa);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(nint hDesktop);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(
        out SafeFileHandle hReadPipe,
        out SafeFileHandle hWritePipe,
        ref SECURITY_ATTRIBUTES lpPipeAttributes,
        uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafeFileHandle hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    public static string GetTempBaseRoot() => Path.Combine(Path.GetTempPath(), "TaoView", "magic-gen");

    public static void SweepStaleTempDirectoriesAsync()
    {
        _ = Task.Run(() =>
        {
            try
            {
                string root = GetTempBaseRoot();
                if (!Directory.Exists(root)) return;
                DateTime cutoff = DateTime.UtcNow.AddHours(-1);
                foreach (string dir in Directory.EnumerateDirectories(root))
                {
                    try
                    {
                        var info = new DirectoryInfo(dir);
                        if (info.LastWriteTimeUtc < cutoff)
                        {
                            info.Delete(recursive: true);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        });
    }

    public async Task<MagicProcessResult> RunAsync(MagicProcessSpec spec, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(spec.WorkingDirectory);
        string tmpSubDir = Path.Combine(spec.TempRootDirectory, "tmp");
        Directory.CreateDirectory(tmpSubDir);

        // Create an invisible Win32 desktop inside WinSta0 so NEITHER the CLI NOR any
        // grandchild (agy sub-workers, conhost.exe, cmd.exe, python/node helpers) can ever
        // render or flash a visible console window on the user's active desktop.
        string desktopName = "TaoView_MagicBg_" + Guid.NewGuid().ToString("N")[..12];
        nint hDesktop = CreateDesktopW(desktopName, nint.Zero, nint.Zero, 0, HiddenDesktopAccess, nint.Zero);

        if (hDesktop != nint.Zero)
        {
            try
            {
                return await RunOnHiddenDesktopAsync(spec, tmpSubDir, desktopName, sw, ct).ConfigureAwait(false);
            }
            finally
            {
                try { CloseDesktop(hDesktop); } catch { }
            }
        }

        // Safe fallback if CreateDesktopW is unavailable in a restricted host environment
        return await RunWithStandardProcessAsync(spec, tmpSubDir, sw, ct).ConfigureAwait(false);
    }

    private static async Task<MagicProcessResult> RunOnHiddenDesktopAsync(
        MagicProcessSpec spec,
        string tmpSubDir,
        string desktopName,
        Stopwatch sw,
        CancellationToken ct)
    {
        var sa = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            lpSecurityDescriptor = nint.Zero,
            bInheritHandle = true
        };

        SafeFileHandle? stdinRead = null, stdinWrite = null;
        SafeFileHandle? stdoutRead = null, stdoutWrite = null;
        SafeFileHandle? stderrRead = null, stderrWrite = null;

        try
        {
            if (!CreatePipe(out stdinRead, out stdinWrite, ref sa, 0) ||
                !CreatePipe(out stdoutRead, out stdoutWrite, ref sa, 0) ||
                !CreatePipe(out stderrRead, out stderrWrite, ref sa, 0))
            {
                sw.Stop();
                return new MagicProcessResult(false, false, false, false, null, string.Empty, string.Empty, sw.ElapsedMilliseconds, "创建进程管道失败");
            }

            // Parent ends must NOT be inherited by child processes (otherwise EOF never arrives!)
            SetHandleInformation(stdinWrite, HANDLE_FLAG_INHERIT, 0);
            SetHandleInformation(stdoutRead, HANDLE_FLAG_INHERIT, 0);
            SetHandleInformation(stderrRead, HANDLE_FLAG_INHERIT, 0);

            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = desktopName,
                dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE,
                hStdInput = stdinRead.DangerousGetHandle(),
                hStdOutput = stdoutWrite.DangerousGetHandle(),
                hStdError = stderrWrite.DangerousGetHandle()
            };

            string cmdLineText = BuildCommandLine(spec.FileName, spec.Arguments);
            var cmdLineBuf = new StringBuilder(cmdLineText);
            byte[] envBytes = BuildUnicodeEnvironmentBlock(tmpSubDir);

            using SafeFileHandle jobHandle = CreateKillOnCloseJob();
            PROCESS_INFORMATION pi;
            bool created;
            int createErr = 0;

            GCHandle envPin = GCHandle.Alloc(envBytes, GCHandleType.Pinned);
            try
            {
                uint flags = CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED;
                created = CreateProcessW(
                    lpApplicationName: null,
                    lpCommandLine: cmdLineBuf,
                    lpProcessAttributes: nint.Zero,
                    lpThreadAttributes: nint.Zero,
                    bInheritHandles: true,
                    dwCreationFlags: flags,
                    lpEnvironment: envPin.AddrOfPinnedObject(),
                    lpCurrentDirectory: spec.WorkingDirectory,
                    lpStartupInfo: ref si,
                    lpProcessInformation: out pi);
                if (!created) createErr = Marshal.GetLastWin32Error();
            }
            finally
            {
                envPin.Free();
            }

            // Close child ends in parent immediately
            stdinRead.Dispose(); stdinRead = null;
            stdoutWrite.Dispose(); stdoutWrite = null;
            stderrWrite.Dispose(); stderrWrite = null;

            if (!created)
            {
                sw.Stop();
                return new MagicProcessResult(false, false, false, false, null, string.Empty, string.Empty, sw.ElapsedMilliseconds,
                    $"无法启动 CLI 进程 (Win32={createErr})");
            }

            using var procHandle = new SafeFileHandle(pi.hProcess, ownsHandle: true);
            try
            {
                if (!jobHandle.IsInvalid)
                {
                    try { AssignProcessToJobObject(jobHandle, pi.hProcess); } catch { }
                }
                ResumeThread(pi.hThread);
            }
            finally
            {
                CloseHandle(pi.hThread);
            }

            using var stdinStream = new FileStream(stdinWrite, FileAccess.Write, 4096, isAsync: false);
            stdinWrite = null;
            using var stdoutStream = new FileStream(stdoutRead, FileAccess.Read, 4096, isAsync: false);
            stdoutRead = null;
            using var stderrStream = new FileStream(stderrRead, FileAccess.Read, 4096, isAsync: false);
            stderrRead = null;

            using var timeoutCts = new CancellationTokenSource(Math.Max(1000, spec.TimeoutMs));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            using var overflowCts = new CancellationTokenSource();
            using var abortTokenCts = new CancellationTokenSource();
            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token, overflowCts.Token, abortTokenCts.Token);

            // Drain stdout & stderr concurrently on ThreadPool BEFORE writing stdin to eliminate pipe deadlocks!
            var stdoutTask = Task.Run(() => ReadBoundedUtf8Sync(stdoutStream, spec.MaxStdoutBytes, overflowCts, null, null, ioCts.Token));
            var stderrTask = Task.Run(() => ReadBoundedUtf8Sync(stderrStream, spec.MaxStderrBytes, overflowCts, spec.AbortOnStderrTokens, abortTokenCts, ioCts.Token));

            // Write optional UTF-8 stdin and close immediately so CLIs never hang waiting for EOF
            try
            {
                if (spec.StdinUtf8 is not null)
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(spec.StdinUtf8);
                    await stdinStream.WriteAsync(utf8, ioCts.Token).ConfigureAwait(false);
                    await stdinStream.FlushAsync(ioCts.Token).ConfigureAwait(false);
                }
                stdinStream.Dispose();
            }
            catch
            {
                try { stdinStream.Dispose(); } catch { }
            }

            bool timedOut = false;
            bool cancelled = false;
            bool overflowed = false;
            bool abortedByToken = false;

            try
            {
                await WaitHandleAsync(procHandle, ioCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (abortTokenCts.IsCancellationRequested)
                    abortedByToken = true;
                else if (overflowCts.IsCancellationRequested)
                    overflowed = true;
                else if (ct.IsCancellationRequested)
                    cancelled = true;
                else
                    timedOut = true;

                await TerminateJobAndWaitAsync(jobHandle, procHandle).ConfigureAwait(false);
            }

            int? exitCode = null;
            if (!timedOut && !cancelled && !abortedByToken && GetExitCodeProcess(procHandle, out uint rawExit) && rawExit != 259 /* STILL_ACTIVE */)
            {
                exitCode = unchecked((int)rawExit);
            }

            // Ensure any lingering background children in the job (e.g. conhost/mcp) are terminated so pipes close cleanly
            if (!jobHandle.IsInvalid)
            {
                try { TerminateJobObject(jobHandle, 0); } catch { }
            }

            string stdout = string.Empty;
            string stderr = string.Empty;
            string? matchedAbortToken = null;

            try
            {
                var completedOut = await Task.WhenAny(stdoutTask, Task.Delay(500)).ConfigureAwait(false);
                if (completedOut == stdoutTask)
                {
                    var (outText, outOver, _) = await stdoutTask.ConfigureAwait(false);
                    stdout = outText;
                    if (outOver) overflowed = true;
                }
            }
            catch { }

            try
            {
                var completedErr = await Task.WhenAny(stderrTask, Task.Delay(500)).ConfigureAwait(false);
                if (completedErr == stderrTask)
                {
                    var (errText, errOver, errAbortTok) = await stderrTask.ConfigureAwait(false);
                    stderr = errText;
                    if (errAbortTok is not null)
                    {
                        abortedByToken = true;
                        matchedAbortToken = errAbortTok;
                    }
                    if (errOver && !timedOut && !cancelled && !abortedByToken) overflowed = true;
                }
            }
            catch { }

            sw.Stop();
            return new MagicProcessResult(
                Started: true,
                TimedOut: timedOut,
                Cancelled: cancelled,
                OutputLimitExceeded: overflowed,
                ExitCode: exitCode,
                Stdout: stdout,
                Stderr: stderr,
                ElapsedMs: sw.ElapsedMilliseconds,
                StartError: null,
                AbortedByStderrToken: abortedByToken,
                MatchedAbortToken: matchedAbortToken);
        }
        finally
        {
            stdinRead?.Dispose();
            stdinWrite?.Dispose();
            stdoutRead?.Dispose();
            stdoutWrite?.Dispose();
            stderrRead?.Dispose();
            stderrWrite?.Dispose();
        }
    }

    private static async Task<MagicProcessResult> RunWithStandardProcessAsync(
        MagicProcessSpec spec,
        string tmpSubDir,
        Stopwatch sw,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = spec.FileName,
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (string arg in spec.Arguments) psi.ArgumentList.Add(arg);
        foreach (string key in StrippedEnvVars) psi.Environment.Remove(key);
        psi.Environment["TEMP"] = tmpSubDir;
        psi.Environment["TMP"] = tmpSubDir;
        psi.Environment["CI"] = "1";
        psi.Environment["NO_COLOR"] = "1";

        using SafeFileHandle jobHandle = CreateKillOnCloseJob();
        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

        try
        {
            if (!proc.Start())
            {
                sw.Stop();
                return new MagicProcessResult(false, false, false, false, null, string.Empty, string.Empty, sw.ElapsedMilliseconds, "无法启动 CLI 进程");
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new MagicProcessResult(false, false, false, false, null, string.Empty, string.Empty, sw.ElapsedMilliseconds, ex.Message);
        }

        if (!jobHandle.IsInvalid)
        {
            try { AssignProcessToJobObject(jobHandle, proc.Handle); } catch { }
        }

        using var timeoutCts = new CancellationTokenSource(Math.Max(1000, spec.TimeoutMs));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var overflowCts = new CancellationTokenSource();
        using var abortTokenCts = new CancellationTokenSource();
        using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token, overflowCts.Token, abortTokenCts.Token);

        var stdoutTask = ReadBoundedUtf8Async(proc.StandardOutput.BaseStream, spec.MaxStdoutBytes, overflowCts, null, null, ioCts.Token);
        var stderrTask = ReadBoundedUtf8Async(proc.StandardError.BaseStream, spec.MaxStderrBytes, overflowCts, spec.AbortOnStderrTokens, abortTokenCts, ioCts.Token);

        try
        {
            if (spec.StdinUtf8 is not null)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(spec.StdinUtf8);
                await proc.StandardInput.BaseStream.WriteAsync(utf8, ioCts.Token).ConfigureAwait(false);
                await proc.StandardInput.BaseStream.FlushAsync(ioCts.Token).ConfigureAwait(false);
            }
            proc.StandardInput.Close();
        }
        catch
        {
            try { proc.StandardInput.Close(); } catch { }
        }

        bool timedOut = false;
        bool cancelled = false;
        bool overflowed = false;
        bool abortedByToken = false;

        try
        {
            await proc.WaitForExitAsync(ioCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (abortTokenCts.IsCancellationRequested) abortedByToken = true;
            else if (overflowCts.IsCancellationRequested) overflowed = true;
            else if (ct.IsCancellationRequested) cancelled = true;
            else timedOut = true;

            await KillTreeAndWaitAsync(proc).ConfigureAwait(false);
        }

        string stdout = string.Empty;
        string stderr = string.Empty;
        string? matchedAbortToken = null;
        try
        {
            var (outText, outOver, _) = await stdoutTask.ConfigureAwait(false);
            stdout = outText;
            if (outOver) overflowed = true;
        }
        catch { }

        try
        {
            var (errText, errOver, errAbortTok) = await stderrTask.ConfigureAwait(false);
            stderr = errText;
            if (errAbortTok is not null)
            {
                abortedByToken = true;
                matchedAbortToken = errAbortTok;
            }
            if (errOver && !timedOut && !cancelled && !abortedByToken) overflowed = true;
        }
        catch { }

        int? exitCode = null;
        try { if (proc.HasExited) exitCode = proc.ExitCode; } catch { }

        sw.Stop();
        return new MagicProcessResult(
            Started: true,
            TimedOut: timedOut,
            Cancelled: cancelled,
            OutputLimitExceeded: overflowed,
            ExitCode: exitCode,
            Stdout: stdout,
            Stderr: stderr,
            ElapsedMs: sw.ElapsedMilliseconds,
            StartError: null,
            AbortedByStderrToken: abortedByToken,
            MatchedAbortToken: matchedAbortToken);
    }

    internal static string BuildCommandLine(string fileName, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder(256);
        AppendWindowsArgument(sb, fileName, forceQuote: true);
        foreach (string arg in arguments)
        {
            sb.Append(' ');
            AppendWindowsArgument(sb, arg, forceQuote: false);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Exact Microsoft CRT CommandLineToArgvW quoting rules (matching .NET PasteArguments.AppendArgument).
    /// </summary>
    internal static void AppendWindowsArgument(StringBuilder sb, string argument, bool forceQuote = false)
    {
        if (!forceQuote && argument.Length > 0 && !ContainsWhitespaceOrQuote(argument))
        {
            sb.Append(argument);
            return;
        }

        sb.Append('"');
        int idx = 0;
        while (idx < argument.Length)
        {
            char c = argument[idx++];
            if (c == '\\')
            {
                int numBackslash = 1;
                while (idx < argument.Length && argument[idx] == '\\')
                {
                    idx++;
                    numBackslash++;
                }

                if (idx == argument.Length)
                {
                    // Trailing backslashes before closing quote must be doubled
                    sb.Append('\\', numBackslash * 2);
                }
                else if (argument[idx] == '"')
                {
                    // Backslashes preceding an embedded quote must be doubled, then escape the quote
                    sb.Append('\\', numBackslash * 2 + 1);
                    sb.Append('"');
                    idx++;
                }
                else
                {
                    sb.Append('\\', numBackslash);
                }
            }
            else if (c == '"')
            {
                sb.Append('\\');
                sb.Append('"');
            }
            else
            {
                sb.Append(c);
            }
        }
        sb.Append('"');
    }

    private static bool ContainsWhitespaceOrQuote(string s)
    {
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c) || c == '"') return true;
        }
        return false;
    }

    /// <summary>
    /// Go/Rust CLI children (agy, codex) ignore the Windows WinINet system proxy stored in the
    /// registry — they only honor HTTP(S)_PROCESS env vars, which desktop apps never carry.
    /// Direct egress to model endpoints gets intermittently RST/EOF'd on censored networks while
    /// the local proxy tunnel encapsulates TLS reliably, so we bridge the gap: when the user has
    /// a system proxy enabled, inject it as standard proxy env vars (unless already set).
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> ProxyProbeCache = new();

    private static void InjectSystemProxyEnv(SortedDictionary<string, string> env)
    {
        try
        {
            if (env.ContainsKey("HTTPS_PROXY") || env.ContainsKey("https_proxy")) return;
            string? server = ReadRegistrySystemProxy();
            if (string.IsNullOrEmpty(server))
            {
                server = ProbeLocalProxyPort();
            }
            if (string.IsNullOrEmpty(server)) return;
            if (!server.Contains("://", StringComparison.Ordinal)) server = "http://" + server;

            env["HTTPS_PROXY"] = server;
            env["https_proxy"] = server;
            env["HTTP_PROXY"] = server;
            env["http_proxy"] = server;
            env["NO_PROXY"] = "localhost,127.0.0.1,::1";
        }
        catch { }
    }

    private static string? ReadRegistrySystemProxy()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if (key == null) return null;
            if (key.GetValue("ProxyEnable") is not int enabled || enabled == 0) return null;
            if (key.GetValue("ProxyServer") is not string server || string.IsNullOrWhiteSpace(server)) return null;

            // ProxyServer formats: "host:port" (flat) or "http=h:1;https=h:2;..." (per-protocol).
            if (!server.Contains('=')) return server.Trim();
            string? https = null;
            foreach (var part in server.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                var proto = part[..eq].Trim();
                var val = part[(eq + 1)..].Trim();
                if (proto.Equals("https", StringComparison.OrdinalIgnoreCase)) https = val;
                else if (proto.Equals("http", StringComparison.OrdinalIgnoreCase) && https == null) https = val;
            }
            return https;
        }
        catch { return null; }
    }

    /// <summary>
    /// When the WinINet system proxy is disabled (typical for TUN-mode setups), probe well-known
    /// localhost proxy ports (mihomo/clash/v2ray conventions). Probing is cached process-wide.
    /// A live local CONNECT proxy tunnels TLS end-to-end, bypassing direct-egress fingerprint resets.
    /// </summary>
    private static readonly int[] WellKnownProxyPorts = { 7897, 7890, 10809, 10808, 2080, 8080 };

    private static string? ProbeLocalProxyPort()
    {
        return ProxyProbeCache.GetOrAdd("probe", static _ =>
        {
            foreach (int port in WellKnownProxyPorts)
            {
                try
                {
                    using var client = new System.Net.Sockets.TcpClient();
                    var connect = client.BeginConnect("127.0.0.1", port, null, null);
                    if (connect.AsyncWaitHandle.WaitOne(180) && client.Connected)
                    {
                        return "127.0.0.1:" + port;
                    }
                }
                catch { }
            }
            return null;
        });
    }

    private static byte[] BuildUnicodeEnvironmentBlock(string tmpSubDir)
    {
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry de in Environment.GetEnvironmentVariables())
        {
            if (de.Key is string k && !string.IsNullOrEmpty(k) && de.Value is string v)
            {
                env[k] = v;
            }
        }

        foreach (string stripped in StrippedEnvVars)
        {
            env.Remove(stripped);
        }

        env["TEMP"] = tmpSubDir;
        env["TMP"] = tmpSubDir;
        env["CI"] = "1";
        env["NO_COLOR"] = "1";

        InjectSystemProxyEnv(env);

        var sb = new StringBuilder(4096);
        foreach (var (k, v) in env)
        {
            sb.Append(k).Append('=').Append(v).Append('\0');
        }
        sb.Append('\0');
        return Encoding.Unicode.GetBytes(sb.ToString());
    }

    private static Task WaitHandleAsync(SafeFileHandle handle, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitHandle = new ProcessWaitHandle(handle);

        RegisteredWaitHandle? regWait = null;
        CancellationTokenRegistration ctReg = default;

        void Cleanup()
        {
            try { regWait?.Unregister(null); } catch { }
            try { ctReg.Dispose(); } catch { }
            try { waitHandle.Dispose(); } catch { }
        }

        regWait = ThreadPool.RegisterWaitForSingleObject(
            waitHandle,
            (_, _) =>
            {
                Cleanup();
                tcs.TrySetResult(true);
            },
            null,
            Timeout.Infinite,
            executeOnlyOnce: true);

        if (ct.CanBeCanceled)
        {
            ctReg = ct.Register(() =>
            {
                Cleanup();
                tcs.TrySetCanceled(ct);
            });
        }

        return tcs.Task;
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        public ProcessWaitHandle(SafeFileHandle procHandle)
        {
            SafeWaitHandle = new SafeWaitHandle(procHandle.DangerousGetHandle(), ownsHandle: false);
        }
    }

    private static async Task TerminateJobAndWaitAsync(SafeFileHandle jobHandle, SafeFileHandle procHandle)
    {
        if (!jobHandle.IsInvalid)
        {
            try { TerminateJobObject(jobHandle, 1); } catch { }
        }
        try
        {
            using var waitCts = new CancellationTokenSource(150);
            await WaitHandleAsync(procHandle, waitCts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private static SafeFileHandle CreateKillOnCloseJob()
    {
        try
        {
            var handle = CreateJobObjectW(nint.Zero, null);
            if (handle.IsInvalid) return handle;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            SetInformationJobObject(
                handle,
                JobObjectExtendedLimitInformation,
                ref info,
                (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
            return handle;
        }
        catch
        {
            return new SafeFileHandle(nint.Zero, ownsHandle: false);
        }
    }

    private static async Task KillTreeAndWaitAsync(Process proc)
    {
        KillTreeSafe(proc);
        try
        {
            if (!proc.HasExited)
            {
                using var waitCts = new CancellationTokenSource(150);
                await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private static void KillTreeSafe(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static (string Text, bool Overflowed, string? MatchedAbortToken) ReadBoundedUtf8Sync(
        Stream stream,
        int maxBytes,
        CancellationTokenSource overflowCts,
        IReadOnlyList<string>? abortTokens,
        CancellationTokenSource? abortTokenCts,
        CancellationToken ct)
    {
        using var ms = new MemoryStream(Math.Min(maxBytes, 16384));
        byte[] buffer = new byte[4096];
        bool overflowed = false;
        string? matchedAbortToken = null;
        bool checkTokens = abortTokens is { Count: > 0 } && abortTokenCts is not null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;

                int remaining = maxBytes - (int)ms.Length;
                if (read > remaining)
                {
                    if (remaining > 0) ms.Write(buffer, 0, remaining);
                    overflowed = true;
                    overflowCts.Cancel();
                    break;
                }
                ms.Write(buffer, 0, read);

                if (checkTokens)
                {
                    string current = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    foreach (string tok in abortTokens!)
                    {
                        if (!string.IsNullOrEmpty(tok) && current.Contains(tok, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedAbortToken = tok;
                            abortTokenCts!.Cancel();
                            break;
                        }
                    }
                    if (matchedAbortToken is not null) break;
                }
            }
        }
        catch { }

        string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        return (text, overflowed, matchedAbortToken);
    }

    private static async Task<(string Text, bool Overflowed, string? MatchedAbortToken)> ReadBoundedUtf8Async(
        Stream stream,
        int maxBytes,
        CancellationTokenSource overflowCts,
        IReadOnlyList<string>? abortTokens,
        CancellationTokenSource? abortTokenCts,
        CancellationToken ct)
    {
        using var ms = new MemoryStream(Math.Min(maxBytes, 16384));
        byte[] buffer = new byte[4096];
        bool overflowed = false;
        string? matchedAbortToken = null;
        bool checkTokens = abortTokens is { Count: > 0 } && abortTokenCts is not null;

        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0) break;

                int remaining = maxBytes - (int)ms.Length;
                if (read > remaining)
                {
                    if (remaining > 0) ms.Write(buffer, 0, remaining);
                    overflowed = true;
                    overflowCts.Cancel();
                    break;
                }
                ms.Write(buffer, 0, read);

                if (checkTokens)
                {
                    string current = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    foreach (string tok in abortTokens!)
                    {
                        if (!string.IsNullOrEmpty(tok) && current.Contains(tok, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedAbortToken = tok;
                            abortTokenCts!.Cancel();
                            break;
                        }
                    }
                    if (matchedAbortToken is not null) break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }

        string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        return (text, overflowed, matchedAbortToken);
    }
}
