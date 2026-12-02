using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TaoView.Services;

/// <summary>
/// Lightweight, zero-dependency, thread-safe rotating file logger under &lt;DataDirectory&gt;\logs\taoview-yyyyMMdd.log.
/// </summary>
public static class TaoLog
{
    public const long MaxFileBytes = 2 * 1024 * 1024;
    public const int RetentionDays = 7;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Regex RedactSecretRegex = new(
        @"(sk-[A-Za-z0-9_\-]{8,}|Bearer\s+[A-Za-z0-9._\-]+|eyJ[A-Za-z0-9_.\-]{16,}|gh[pousr]_[A-Za-z0-9_]{10,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly object _lock = new();
    private static string? _logDir;
    private static DateOnly? _lastPruneDate;

    public static string CurrentLogDirectory
    {
        get
        {
            lock (_lock)
            {
                return EnsureLogDirLocked();
            }
        }
    }

    public static string GetLogFilePath(DateTimeOffset? now = null)
    {
        var ts = now ?? DateTimeOffset.Now;
        return Path.Combine(CurrentLogDirectory, $"taoview-{ts:yyyyMMdd}.log");
    }

    public static void Initialize(string dataDirectory)
    {
        try
        {
            lock (_lock)
            {
                _logDir = Path.Combine(dataDirectory, "logs");
                Directory.CreateDirectory(_logDir);
                _lastPruneDate = null;
                var now = DateTimeOffset.Now;
                PruneOldLogsLocked(now.Date);
                _lastPruneDate = DateOnly.FromDateTime(now.Date);
            }
        }
        catch { }
    }

    public static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return RedactSecretRegex.Replace(text, "***");
    }

    public static void Info(string category, string message)
        => WriteEntry("INFO", category, message);

    public static void Warn(string category, string message)
        => WriteEntry("WARN", category, message);

    public static void Error(string category, string message, Exception? ex = null)
        => WriteEntry("ERROR", category, message, ex);

    internal static void WriteEntry(
        string level,
        string category,
        string message,
        Exception? ex = null,
        long maxFileBytes = MaxFileBytes)
    {
        var now = DateTimeOffset.Now;
        string sanitizedMsg = RedactSecrets(message).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        string header = $"[{now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{level}] [{category}] {sanitizedMsg}";
        string entry = ex is null
            ? header
            : $"{header}{Environment.NewLine}{RedactSecrets(ex.ToString())}";

        try
        {
            System.Diagnostics.Debug.WriteLine(entry);
        }
        catch { }

        try
        {
            lock (_lock)
            {
                string dir = EnsureLogDirLocked();
                Directory.CreateDirectory(dir);

                var today = DateOnly.FromDateTime(now.Date);
                if (_lastPruneDate != today)
                {
                    PruneOldLogsLocked(now.Date);
                    _lastPruneDate = today;
                }

                string path = Path.Combine(dir, $"taoview-{now:yyyyMMdd}.log");
                if (maxFileBytes > 0 && File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    if (fi.Length >= maxFileBytes)
                    {
                        string prevPath = Path.Combine(dir, $"taoview-{now:yyyyMMdd}.prev.log");
                        File.Move(path, prevPath, overwrite: true);
                    }
                }

                File.AppendAllText(path, entry + Environment.NewLine, Utf8NoBom);
            }
        }
        catch { }
    }

    private static string EnsureLogDirLocked()
    {
        _logDir ??= Path.Combine(ConfigService.ResolveDefaultDataDirectory(), "logs");
        return _logDir;
    }

    private static void PruneOldLogsLocked(DateTime todayLocalDate)
    {
        if (string.IsNullOrEmpty(_logDir) || !Directory.Exists(_logDir)) return;

        DateTime cutoffLocalDate = todayLocalDate.AddDays(-RetentionDays);
        foreach (string file in Directory.EnumerateFiles(_logDir, "taoview-*.log"))
        {
            try
            {
                string name = Path.GetFileName(file);
                if (TryParseLogDatePrefix(name, out DateTime fileDate))
                {
                    if (fileDate < cutoffLocalDate)
                    {
                        File.Delete(file);
                    }
                    continue;
                }

                if (File.GetLastWriteTime(file).Date < cutoffLocalDate)
                {
                    File.Delete(file);
                }
            }
            catch { }
        }
    }

    private static bool TryParseLogDatePrefix(string fileName, out DateTime date)
    {
        date = default;
        if (!fileName.StartsWith("taoview-", StringComparison.OrdinalIgnoreCase) || fileName.Length < 16)
            return false;
        return DateTime.TryParseExact(
            fileName.AsSpan(8, 8),
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);
    }
}
