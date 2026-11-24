using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TaoView.Services.Magic;

namespace TaoView.Native.Magic;

/// <summary>
/// Direct Hardened Local Process Runner behind IMagicProcessRunner:
/// - Executes CLI in an isolated empty temp directory (%TEMP%\TaoView\magic-gen\<guid>\work)
/// - Attaches process to a Windows Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE (no ActiveProcessLimit=1 or low commit cap!)
/// - Uses ProcessStartInfo.ArgumentList (zero cmd.exe shell injection surface)
/// - Preserves user login &amp; proxy env vars while stripping injection hooks (NODE_OPTIONS, DOTNET_STARTUP_HOOKS, etc.)
/// - Bounded concurrent stdout/stderr draining + Kill(entireProcessTree: true) on cancel/timeout/overflow
/// </summary>
internal sealed class MagicJobProcessRunner : IMagicProcessRunner
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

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

        var psi = new ProcessStartInfo
        {
            FileName = spec.FileName,
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (string arg in spec.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        // Preserve user auth & proxy env vars; strip injection hooks & isolate TEMP/TMP
        foreach (string key in StrippedEnvVars)
        {
            psi.Environment.Remove(key);
        }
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

        // Start stdout/stderr drain tasks BEFORE writing stdin to eliminate any pipe-buffer deadlock!
        var stdoutTask = ReadBoundedUtf8Async(proc.StandardOutput.BaseStream, spec.MaxStdoutBytes, overflowCts, null, null, ioCts.Token);
        var stderrTask = ReadBoundedUtf8Async(proc.StandardError.BaseStream, spec.MaxStderrBytes, overflowCts, spec.AbortOnStderrTokens, abortTokenCts, ioCts.Token);

        // Write optional UTF-8 stdin and close immediately so CLIs never hang waiting for EOF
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
            if (abortTokenCts.IsCancellationRequested)
                abortedByToken = true;
            else if (overflowCts.IsCancellationRequested)
                overflowed = true;
            else if (ct.IsCancellationRequested)
                cancelled = true;
            else
                timedOut = true;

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
        try
        {
            if (proc.HasExited) exitCode = proc.ExitCode;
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
