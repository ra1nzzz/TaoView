using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using TaoView.Models;
using TaoView.Native.Magic;
using TaoView.Services.Magic;

namespace TaoView.Services;

public sealed record QuickNotesChatTurn(
    bool IsUser,
    string Text,
    MagicProvider? Provider = null,
    string? ProposedContent = null,
    string? ProposalSummary = null,
    int AddedLines = 0,
    int RemovedLines = 0,
    int? AppliedVersionNumber = null,
    long ElapsedMs = 0,
    bool IsError = false);

public sealed record QuickNotesAiChatResult(
    bool Succeeded,
    MagicProvider UsedProvider,
    string ReplyText,
    string? ProposedContent,
    string? ProposalSummary,
    int AddedLines,
    int RemovedLines,
    long ElapsedMs,
    string? ErrorMessage = null);

/// <summary>
/// Reuses TaoView's unified AgentCliService + MagicProviderAdapters + MagicJobProcessRunner
/// to let users discuss and propose versioned edits to QuickNotes using agy / codex / stepcode / etc.
/// Zero flash (runs inside hidden Win32 desktop) and read-only CLI flags (never writes disk directly).
/// </summary>
public sealed class QuickNotesAiChatService
{
    private const string ProposalStartPrefix = "<<<TAOVIEW_NOTE_PROPOSAL";
    private const string ProposalEndMarker = "<<<END_TAOVIEW_NOTE_PROPOSAL>>>";

    private static readonly Regex ProposalRegex = new(
        @"<<<TAOVIEW_NOTE_PROPOSAL(?:\s+summary=""(?<summary>[^""]*)"")?\s*>>>\r?\n?(?<body>[\s\S]*?)\r?\n?<<<END_TAOVIEW_NOTE_PROPOSAL>>>",
        RegexOptions.Compiled);

    private readonly IAgentCliService _agentClis;
    private readonly IMagicProcessRunner _runner;
    private volatile bool _agyEffortUnsupported;

    public QuickNotesAiChatService(IAgentCliService agentClis)
        : this(agentClis, new MagicJobProcessRunner())
    {
    }

    internal QuickNotesAiChatService(IAgentCliService agentClis, IMagicProcessRunner runner)
    {
        _agentClis = agentClis;
        _runner = runner;
    }

    public async Task<QuickNotesAiChatResult> SendMessageAsync(
        MagicProvider requestedProvider,
        QuickNoteEntry activeNote,
        IReadOnlyList<QuickNotesChatTurn> recentHistory,
        string userMessage,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(userMessage))
        {
            return new QuickNotesAiChatResult(false, requestedProvider, string.Empty, null, null, 0, 0, 0, "请输入问题或修改要求");
        }

        // Ensure AgentCliService has probed local CLIs
        var clis = await _agentClis.DetectAsync(forceRefresh: false, ct).ConfigureAwait(false);
        var resolved = ResolveExecutable(requestedProvider, clis, out string? resolveErr);
        if (resolved is null)
        {
            sw.Stop();
            return new QuickNotesAiChatResult(false, requestedProvider, string.Empty, null, null, 0, 0, sw.ElapsedMilliseconds, resolveErr ?? "未检测到可用的本地 AI CLI 引擎");
        }

        string prompt = BuildPrompt(activeNote, recentHistory, userMessage);
        string attemptDir = Path.Combine(MagicJobProcessRunner.GetTempBaseRoot(), "notes-ai-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(attemptDir);

        try
        {
            bool omitEffort = resolved.Provider == MagicProvider.Agy && _agyEffortUnsupported;
            var (spec, outFile) = MagicProviderAdapters.BuildProcessSpec(resolved, prompt, attemptDir, timeoutMs: 65_000, omitEffortFlag: omitEffort);
            var procRes = await _runner.RunAsync(spec, ct).ConfigureAwait(false);

            if (resolved.Provider == MagicProvider.Agy &&
                !omitEffort &&
                procRes.Started &&
                !procRes.Cancelled &&
                !procRes.TimedOut &&
                procRes.ExitCode != 0 &&
                MagicProviderAdapters.IsEffortUnsupportedError(procRes.Stderr, procRes.Stdout))
            {
                _agyEffortUnsupported = true;
                TaoLog.Warn("QuickNotesAi", $"Agy rejected --effort flag ({procRes.ElapsedMs}ms); retrying without --effort.");
                string retryDir = Path.Combine(attemptDir, "retry");
                var (retrySpec, retryOutFile) = MagicProviderAdapters.BuildProcessSpec(resolved, prompt, retryDir, timeoutMs: 65_000, omitEffortFlag: true);
                outFile = retryOutFile;
                procRes = await _runner.RunAsync(retrySpec, ct).ConfigureAwait(false);
            }

            sw.Stop();

            if (procRes.Cancelled || ct.IsCancellationRequested)
            {
                return new QuickNotesAiChatResult(false, resolved.Provider, string.Empty, null, null, 0, 0, sw.ElapsedMilliseconds, "已停止本次生成");
            }
            if (!procRes.Started)
            {
                TaoLog.Warn("QuickNotesAi", $"Start failed ({resolved.Provider}): {procRes.StartError ?? "unknown"}");
                return new QuickNotesAiChatResult(false, resolved.Provider, string.Empty, null, null, 0, 0, sw.ElapsedMilliseconds,
                    $"无法启动 {resolved.DisplayName}：{procRes.StartError ?? "启动失败"}");
            }
            if (procRes.TimedOut)
            {
                TaoLog.Warn("QuickNotesAi", $"Timed out ({resolved.Provider}, {sw.ElapsedMilliseconds}ms)");
                return new QuickNotesAiChatResult(false, resolved.Provider, string.Empty, null, null, 0, 0, sw.ElapsedMilliseconds,
                    $"{resolved.DisplayName} 响应超时（>65s），请重试或切换其他 CLI");
            }

            var (ok, rawReply, extractErr) = MagicProviderAdapters.ExtractPlainTextReply(resolved.Provider, procRes.Stdout, outFile);
            if (!ok)
            {
                string detail = !string.IsNullOrWhiteSpace(extractErr)
                    ? extractErr
                    : (!string.IsNullOrWhiteSpace(procRes.Stderr) ? TrimShort(procRes.Stderr, 160) : $"退出码 {procRes.ExitCode}");
                TaoLog.Warn("QuickNotesAi", $"Call failed ({resolved.Provider}, exit={procRes.ExitCode}): {detail}");
                return new QuickNotesAiChatResult(false, resolved.Provider, string.Empty, null, null, 0, 0, sw.ElapsedMilliseconds,
                    $"{resolved.DisplayName} 调用失败：{detail}");
            }

            var parsed = ParseReply(rawReply, activeNote.Content ?? string.Empty);
            return new QuickNotesAiChatResult(
                Succeeded: true,
                UsedProvider: resolved.Provider,
                ReplyText: parsed.ReplyText,
                ProposedContent: parsed.ProposedContent,
                ProposalSummary: parsed.ProposalSummary,
                AddedLines: parsed.AddedLines,
                RemovedLines: parsed.RemovedLines,
                ElapsedMs: sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new QuickNotesAiChatResult(false, resolved.Provider, string.Empty, null, null, 0, 0, sw.ElapsedMilliseconds, "已停止本次生成");
        }
        catch (Exception ex)
        {
            sw.Stop();
            TaoLog.Error("QuickNotesAi", $"SendMessageAsync error ({resolved.Provider})", ex);
            return new QuickNotesAiChatResult(false, resolved.Provider, string.Empty, null, null, 0, 0, sw.ElapsedMilliseconds, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(attemptDir)) Directory.Delete(attemptDir, recursive: true); } catch { }
        }
    }

    private MagicCliExecutable? ResolveExecutable(
        MagicProvider requested,
        IReadOnlyList<AgentCliInfo> clis,
        out string? error)
    {
        error = null;
        if (_agentClis is not AgentCliService concrete)
        {
            error = "Agent CLI 服务不可用";
            return null;
        }

        if (requested != MagicProvider.Auto)
        {
            var exec = concrete.GetExecutable(requested);
            if (exec is not null) return exec;

            var info = clis.FirstOrDefault(c => c.Provider == requested);
            error = info is not null
                ? $"{info.DisplayName} 当前不可用（{info.StatusText}）"
                : $"未检测到 {requested} CLI";
            return null;
        }

        // Auto order matches Magic Panel priority: Agy -> Codex -> StepCode -> Claude -> Gemini -> Kimi
        MagicProvider[] autoOrder =
        {
            MagicProvider.Agy,
            MagicProvider.Codex,
            MagicProvider.StepCode,
            MagicProvider.Claude,
            MagicProvider.Gemini,
            MagicProvider.Kimi
        };
        foreach (var p in autoOrder)
        {
            var info = clis.FirstOrDefault(c => c.Provider == p && c.Availability == MagicAvailability.Ready);
            if (info is not null)
            {
                var exec = concrete.GetExecutable(p);
                if (exec is not null) return exec;
            }
        }

        error = "未检测到已就绪的本地 CLI（请先安装或登录 agy / codex / stepcode）";
        return null;
    }

    internal static string BuildPrompt(
        QuickNoteEntry activeNote,
        IReadOnlyList<QuickNotesChatTurn> recentHistory,
        string userMessage)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("你是 TaoView 随手便签的 AI 助手。请用简洁自然的中文协助用户讨论、整理、润色、翻译或修改当前便签。");
        sb.AppendLine();
        sb.AppendLine("【重要协作规则】");
        sb.AppendLine("1. 如果用户只是提问、讨论、头脑风暴或分析便签内容，直接用清晰简洁的中文回答即可，不要输出改稿块。");
        sb.AppendLine("2. 如果用户要求修改、润色、重写、补充、整理、精简、翻译或排版便签内容，请先用 1~2 句话简要说明改动点，然后在回复末尾附上如下严格格式的完整新便签内容（不要直接丢弃用户要求保留的原文信息）：");
        sb.AppendLine("<<<TAOVIEW_NOTE_PROPOSAL summary=\"简短改动说明（15字以内）\">>>");
        sb.AppendLine("修改后的完整便签正文");
        sb.AppendLine("<<<END_TAOVIEW_NOTE_PROPOSAL>>>");
        sb.AppendLine("3. 提案块内只放最终可直接写入便签的纯文本/Markdown 正文，不要在提案块外层再包额外的说明文字或三重反引号。");
        sb.AppendLine();
        sb.AppendLine($"【当前便签】标题：{activeNote.Title}（当前版本 v{Math.Max(1, activeNote.CurrentVersionNumber)}）");
        sb.AppendLine("--- 便签原文开始 ---");
        sb.AppendLine(string.IsNullOrEmpty(activeNote.Content) ? "（当前便签为空）" : activeNote.Content);
        sb.AppendLine("--- 便签原文结束 ---");

        if (recentHistory.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("【最近对话上下文】");
            foreach (var turn in recentHistory.TakeLast(6))
            {
                if (turn.IsError || string.IsNullOrWhiteSpace(turn.Text)) continue;
                string role = turn.IsUser ? "用户" : "助手";
                sb.AppendLine($"{role}：{TrimShort(turn.Text.Replace('\r', ' ').Replace('\n', ' '), 320)}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("【用户本轮消息】");
        sb.AppendLine(userMessage.Trim());
        return sb.ToString();
    }

    internal static (string ReplyText, string? ProposedContent, string? ProposalSummary, int AddedLines, int RemovedLines) ParseReply(
        string rawReply,
        string originalContent)
    {
        string text = (rawReply ?? string.Empty).Trim();
        var match = ProposalRegex.Match(text);
        if (!match.Success)
        {
            // Fallback: handle unclosed marker gracefully if model truncated right at end
            int startIdx = text.IndexOf(ProposalStartPrefix, StringComparison.Ordinal);
            if (startIdx >= 0)
            {
                int headerEnd = text.IndexOf(">>>", startIdx, StringComparison.Ordinal);
                if (headerEnd > startIdx)
                {
                    string before = text[..startIdx].Trim();
                    string body = text[(headerEnd + 3)..].Trim();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        var (a, r) = ComputeLineDiffCounts(originalContent, body);
                        return (string.IsNullOrWhiteSpace(before) ? "已生成修改建议，可预览后一键应用为新版本。" : before, body, "AI 修改建议", a, r);
                    }
                }
            }
            return (text, null, null, 0, 0);
        }

        string summary = match.Groups["summary"].Value.Trim();
        if (string.IsNullOrWhiteSpace(summary)) summary = "AI 修改建议";

        string proposed = match.Groups["body"].Value.Trim('\r', '\n');
        string proseBefore = text[..match.Index].Trim();
        string proseAfter = text[(match.Index + match.Length)..].Trim();
        string combinedProse = string.Join("\n\n", new[] { proseBefore, proseAfter }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(combinedProse))
            combinedProse = $"已生成「{summary}」，确认后可一键应用为新版本。";

        var (added, removed) = ComputeLineDiffCounts(originalContent, proposed);
        return (combinedProse, proposed, summary, added, removed);
    }

    internal static (int AddedLines, int RemovedLines) ComputeLineDiffCounts(string oldContent, string newContent)
    {
        static List<string> SplitLines(string s) =>
            string.IsNullOrEmpty(s)
                ? new List<string>()
                : s.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

        var oldLines = SplitLines(oldContent);
        var newLines = SplitLines(newContent);

        // Fast multiset diff count for concise +N / -M summary
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string l in oldLines)
            counts[l] = counts.TryGetValue(l, out int c) ? c + 1 : 1;

        int added = 0;
        foreach (string l in newLines)
        {
            if (counts.TryGetValue(l, out int c) && c > 0)
                counts[l] = c - 1;
            else
                added++;
        }

        int removed = counts.Values.Sum();
        return (added, removed);
    }

    private static string TrimShort(string s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        string t = s.Trim();
        return t.Length > maxLen ? t[..maxLen] + "…" : t;
    }
}
