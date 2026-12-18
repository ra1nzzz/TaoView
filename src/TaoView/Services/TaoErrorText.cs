using System.IO;
using System.Net.Http;
using System.Net.Sockets;

namespace TaoView.Services;

/// <summary>
/// Turns an exception into a short, user-facing reason so failure messages can say why something
/// failed and what to check next, instead of hiding the detail in a tooltip.
/// </summary>
public static class TaoErrorText
{
    private const int MaxDetailLength = 80;

    public static string Describe(Exception? ex)
    {
        Exception? root = ex is AggregateException agg ? agg.GetBaseException() : ex;
        return root switch
        {
            null => "原因未知",
            UnauthorizedAccessException => "没有写入权限，请检查文件是否只读或被安全软件拦截",
            DirectoryNotFoundException or FileNotFoundException => "找不到所需的文件或目录",
            IOException => "文件正被占用或磁盘不可写",
            HttpRequestException or SocketException => "网络不可用，请检查连接或代理",
            TimeoutException or TaskCanceledException => "操作超时",
            OperationCanceledException => "操作已取消",
            _ => FirstLine(root.Message)
        };
    }

    /// <summary>Appends the reason to a summary, e.g. "保存失败：文件正被占用或磁盘不可写".</summary>
    public static string Compose(string summary, Exception? ex) => Compose(summary, Describe(ex));

    public static string Compose(string summary, string? reason)
    {
        string trimmed = summary.TrimEnd('。', '.', ' ');
        return string.IsNullOrWhiteSpace(reason) ? trimmed : $"{trimmed}：{FirstLine(reason)}";
    }

    private static string FirstLine(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "原因未知";
        string line = message.Split('\n', 2)[0].Trim();
        return line.Length <= MaxDetailLength ? line : line[..MaxDetailLength] + "…";
    }
}
