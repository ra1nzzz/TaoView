using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TaoView.Native;

public sealed record SilentRunSpec(
    string Execute,
    string Arguments,
    string? WorkingDirectory = null,
    bool WaitForExit = true);

/// <summary>
/// Zero-flash physical invisible Win32 Desktop launcher for `TaoView.exe --silent-run --b64 &lt;spec&gt;`.
/// Runs BEFORE WPF Application initialization (&lt;15ms startup) and spawns the target command + all its
/// child/grandchild processes inside CreateDesktopW("TaoView_Silent") with CREATE_NO_WINDOW + SW_HIDE.
/// </summary>
public static class SilentRunnerHost
{
    private const string HiddenDesktopName = "TaoView_Silent";
    private const uint HiddenDesktopAccess = 0x000F01FF;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const short SW_HIDE = 0;
    private const uint INFINITE = 0xFFFFFFFF;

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    public static string EncodeSpec(SilentRunSpec spec)
    {
        string json = JsonSerializer.Serialize(spec);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    public static bool TryDecodeSpec(string base64, out SilentRunSpec? spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(base64)) return false;
        try
        {
            byte[] bytes = Convert.FromBase64String(base64.Trim());
            string json = Encoding.UTF8.GetString(bytes);
            var parsed = JsonSerializer.Deserialize<SilentRunSpec>(json);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Execute))
                return false;
            spec = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Checks process command-line args for `--silent-run`. If matched, executes target inside
    /// CreateDesktopW("TaoView_Silent") and returns true with exitCode.
    /// </summary>
    public static bool TryHandleSilentRunArgs(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args is null || args.Length == 0) return false;

        int idx = Array.FindIndex(args, a => string.Equals(a, "--silent-run", StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;

        SilentRunSpec? spec = null;
        if (idx + 2 < args.Length && string.Equals(args[idx + 1], "--b64", StringComparison.OrdinalIgnoreCase))
        {
            TryDecodeSpec(args[idx + 2], out spec);
        }
        else if (idx + 1 < args.Length)
        {
            string exe = args[idx + 1];
            string rest = idx + 2 < args.Length ? string.Join(" ", args[(idx + 2)..]) : string.Empty;
            spec = new SilentRunSpec(exe, rest, null, WaitForExit: true);
        }

        if (spec is null || string.IsNullOrWhiteSpace(spec.Execute))
        {
            exitCode = 2;
            return true;
        }

        exitCode = ExecuteOnHiddenDesktop(spec);
        return true;
    }

    public static int ExecuteOnHiddenDesktop(SilentRunSpec spec)
    {
        string rawExec = Environment.ExpandEnvironmentVariables(spec.Execute.Trim().Trim('"'));
        string args = Environment.ExpandEnvironmentVariables(spec.Arguments ?? string.Empty);
        string? workDir = string.IsNullOrWhiteSpace(spec.WorkingDirectory)
            ? null
            : Environment.ExpandEnvironmentVariables(spec.WorkingDirectory.Trim().Trim('"'));

        if (!string.IsNullOrEmpty(workDir) && !Directory.Exists(workDir))
            workDir = null;

        string commandLine;
        string ext = Path.GetExtension(rawExec);
        if (ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) || ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            commandLine = string.IsNullOrWhiteSpace(args)
                ? $"\"{cmdExe}\" /d /c \"\"{rawExec}\"\" "
                : $"\"{cmdExe}\" /d /c \"\"{rawExec}\" {args}\"";
        }
        else if (ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            commandLine = $"\"{psExe}\" -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{rawExec}\" {args}".TrimEnd();
        }
        else
        {
            string resolvedExe = ResolveExecutablePath(rawExec);
            commandLine = string.IsNullOrWhiteSpace(args)
                ? $"\"{resolvedExe}\""
                : $"\"{resolvedExe}\" {args}";
        }

        nint hDesk = CreateDesktopW(HiddenDesktopName, 0, 0, 0, HiddenDesktopAccess, 0);
        try
        {
            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = hDesk != 0 ? HiddenDesktopName : null,
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE
            };

            var cmdBuilder = new StringBuilder(commandLine, Math.Max(commandLine.Length + 64, 512));
            uint flags = CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT;

            bool ok = CreateProcessW(
                null,
                cmdBuilder,
                0,
                0,
                false,
                flags,
                0,
                workDir,
                ref si,
                out PROCESS_INFORMATION pi);

            if (!ok)
            {
                // Fallback without lpDesktop if session privilege prevented custom desktop assignment
                si.lpDesktop = null;
                cmdBuilder = new StringBuilder(commandLine, Math.Max(commandLine.Length + 64, 512));
                ok = CreateProcessW(null, cmdBuilder, 0, 0, false, flags, 0, workDir, ref si, out pi);
                if (!ok) return Marshal.GetLastWin32Error();
            }

            try
            {
                if (spec.WaitForExit)
                {
                    WaitForSingleObject(pi.hProcess, INFINITE);
                    return GetExitCodeProcess(pi.hProcess, out uint code) ? unchecked((int)code) : 0;
                }
                return 0;
            }
            finally
            {
                if (pi.hThread != 0) CloseHandle(pi.hThread);
                if (pi.hProcess != 0) CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            if (hDesk != 0) CloseDesktop(hDesk);
        }
    }

    private static string ResolveExecutablePath(string exe)
    {
        if (Path.IsPathRooted(exe) && File.Exists(exe)) return exe;
        string lower = exe.ToLowerInvariant();
        if (lower is "cmd" or "cmd.exe")
            return Path.Combine(Environment.SystemDirectory, "cmd.exe");
        if (lower is "powershell" or "powershell.exe")
            return Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        return exe;
    }
}
