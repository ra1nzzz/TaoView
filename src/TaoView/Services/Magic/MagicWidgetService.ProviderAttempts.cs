using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TaoView.Models;
using TaoView.Native.Magic;
using TaoView.Services.Magic;

namespace TaoView.Services;

public sealed partial class MagicWidgetService
{
    private enum AttemptFailureKind { None, AuthFail, IncompatibleCli, EffortUnsupported, ToolLoop, Timeout, ExtractFail, ValidationFail, Other }

    private sealed record AttemptDiagRecord(
        string Provider,
        string? Version,
        int AttemptNumber,
        bool IsRepair,
        long ElapsedMs,
        int? ExitCode,
        string OutcomeCode,
        int IssuesCount,
        string Summary,
        string? StderrTail,
        string? DetailTail = null);

    private sealed record SingleAttemptResult(
        bool Ok,
        MagicCompiledPlan? Plan,
        bool Unsupported,
        string? CandidateJson,
        ImmutableArray<MagicIssue> Issues,
        string Error,
        AttemptFailureKind FailureKind,
        long ElapsedMs);

    private void HandleProviderFailureTracking(MagicProvider provider, AttemptFailureKind kind)
    {
        lock (_lock)
        {
            if (kind is AttemptFailureKind.AuthFail or AttemptFailureKind.IncompatibleCli)
            {
                _sessionUnavailableProviders.Add(provider);
            }
            else if (kind == AttemptFailureKind.Timeout)
            {
                int count = _consecutiveTimeouts.TryGetValue(provider, out var prev) ? prev + 1 : 1;
                _consecutiveTimeouts[provider] = count;
                if (count >= 2)
                {
                    _demotedUntilUtc[provider] = DateTimeOffset.UtcNow.Add(TimeoutDemoteDuration);
                }
            }
        }
    }

    private async Task<SingleAttemptResult> ExecuteSingleAttemptAsync(
        AgentCliInfo cliInfo,
        MagicCliExecutable cliExec,
        string prompt,
        Guid widgetId,
        MagicSize? requestedSize,
        MagicSurface requestedSurface,
        MagicTopBarSlot requestedTopBarSlot,
        int attemptNum,
        bool isRepair,
        int timeoutMs,
        ImmutableArray<MagicAttempt>.Builder attempts,
        List<AttemptDiagRecord> diagAttempts,
        Action<MagicProvider?, int, MagicPhase, bool, string> report,
        CancellationToken ct,
        bool omitEffortFlag = false)
    {
        string attemptDir = Path.Combine(MagicJobProcessRunner.GetTempBaseRoot(), Guid.NewGuid().ToString("N"));
        try
        {
            report(cliInfo.Provider, attemptNum, isRepair ? MagicPhase.Repairing : MagicPhase.Starting, isRepair,
                isRepair ? $"正在用 {cliInfo.Provider} 修复结构…" : $"正在用 {cliInfo.Provider} 生成…");

            var (spec, outFile) = MagicProviderAdapters.BuildProcessSpec(cliExec, prompt, attemptDir, timeoutMs, omitEffortFlag);
            report(cliInfo.Provider, attemptNum, isRepair ? MagicPhase.Repairing : MagicPhase.Generating, isRepair,
                isRepair ? $"{cliInfo.Provider} 修复中…" : $"{cliInfo.Provider} 生成中…");

            var procRes = await _runner.RunAsync(spec, ct).ConfigureAwait(false);
            string? redactedStderrTail = RedactTail(procRes.Stderr, 512);

            if (!procRes.Started)
            {
                string err = procRes.StartError ?? "启动失败";
                RecordAttempt(cliInfo, attemptNum, isRepair, "START_FAILED", null, procRes.ElapsedMs, 0, err, redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, err, AttemptFailureKind.Other, procRes.ElapsedMs);
            }
            if (procRes.Cancelled)
            {
                RecordAttempt(cliInfo, attemptNum, isRepair, "CANCELLED", procRes.ExitCode, procRes.ElapsedMs, 0, "已取消", redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, "已取消", AttemptFailureKind.Other, procRes.ElapsedMs);
            }
            if (procRes.AbortedByStderrToken)
            {
                string reason = $"检测到工具调用循环（{procRes.MatchedAbortToken ?? "ToolLoop"}），已中止";
                RecordAttempt(cliInfo, attemptNum, isRepair, "TOOL_LOOP", procRes.ExitCode, procRes.ElapsedMs, 0, reason, redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 触发工具循环", AttemptFailureKind.ToolLoop, procRes.ElapsedMs);
            }
            if (procRes.TimedOut)
            {
                RecordAttempt(cliInfo, attemptNum, isRepair, "TIMED_OUT", procRes.ExitCode, procRes.ElapsedMs, 0, "响应超时", redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 响应超时", AttemptFailureKind.Timeout, procRes.ElapsedMs);
            }
            if (procRes.OutputLimitExceeded)
            {
                RecordAttempt(cliInfo, attemptNum, isRepair, "OUTPUT_LIMIT", procRes.ExitCode, procRes.ElapsedMs, 0, "输出超限", redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, "CLI 输出超出安全上限", AttemptFailureKind.Other, procRes.ElapsedMs);
            }

            if (procRes.ExitCode != 0)
            {
                string combined = $"{procRes.Stderr}\n{procRes.Stdout}";
                string errSnippet = FirstLine(procRes.Stderr, procRes.Stdout, $"退出码 {procRes.ExitCode}");
                if (AuthFailRegex.IsMatch(combined))
                {
                    RecordAttempt(cliInfo, attemptNum, isRepair, "AUTH_FAILED", procRes.ExitCode, procRes.ElapsedMs, 0, errSnippet, redactedStderrTail, null, attempts, diagAttempts);
                    return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 未登录或凭据无效", AttemptFailureKind.AuthFail, procRes.ElapsedMs);
                }
                if (cliInfo.Provider == MagicProvider.Agy &&
                    !omitEffortFlag &&
                    MagicProviderAdapters.IsEffortUnsupportedError(procRes.Stderr, procRes.Stdout))
                {
                    RecordAttempt(cliInfo, attemptNum, isRepair, "EFFORT_UNSUPPORTED", procRes.ExitCode, procRes.ElapsedMs, 0, errSnippet, redactedStderrTail, null, attempts, diagAttempts);
                    return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 当前模型不支持 --effort，将移除该参数重试", AttemptFailureKind.EffortUnsupported, procRes.ElapsedMs);
                }
                if (procRes.ElapsedMs < 3_000 && IncompatibleCliRegex.IsMatch(combined))
                {
                    RecordAttempt(cliInfo, attemptNum, isRepair, "INCOMPATIBLE_CLI", procRes.ExitCode, procRes.ElapsedMs, 0, errSnippet, redactedStderrTail, null, attempts, diagAttempts);
                    return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 参数不兼容", AttemptFailureKind.IncompatibleCli, procRes.ElapsedMs);
                }

                RecordAttempt(cliInfo, attemptNum, isRepair, "NON_ZERO_EXIT", procRes.ExitCode, procRes.ElapsedMs, 0, errSnippet, redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 调用失败：{errSnippet}", AttemptFailureKind.Other, procRes.ElapsedMs);
            }

            report(cliInfo.Provider, attemptNum, MagicPhase.Extracting, isRepair, "解析生成结果…");
            var (extractedOk, candidateJson, isUnsupported, extractErr) =
                MagicProviderAdapters.ExtractCandidateJson(cliInfo.Provider, procRes.Stdout, outFile);

            if (isUnsupported)
            {
                RecordAttempt(cliInfo, attemptNum, isRepair, "UNSUPPORTED", 0, procRes.ElapsedMs, 0, "需求超出安全边界", redactedStderrTail, null, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, true, candidateJson, ImmutableArray<MagicIssue>.Empty, "该需求超出安全桌面小组件边界", AttemptFailureKind.Other, procRes.ElapsedMs);
            }
            if (!extractedOk)
            {
                if (AuthFailRegex.IsMatch(extractErr))
                {
                    RecordAttempt(cliInfo, attemptNum, isRepair, "AUTH_FAILED", 0, procRes.ElapsedMs, 0, extractErr, redactedStderrTail, null, attempts, diagAttempts);
                    return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, $"{cliInfo.Provider} 未登录或额度不足", AttemptFailureKind.AuthFail, procRes.ElapsedMs);
                }
                string? stdoutTail = RedactTail(procRes.Stdout, 512);
                RecordAttempt(cliInfo, attemptNum, isRepair, "EXTRACT_FAILED", 0, procRes.ElapsedMs, 0, extractErr, redactedStderrTail, stdoutTail, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, null, ImmutableArray<MagicIssue>.Empty, extractErr, AttemptFailureKind.ExtractFail, procRes.ElapsedMs);
            }

            report(cliInfo.Provider, attemptNum, MagicPhase.Validating, isRepair, "校验安全边界…");
            var validated = MagicValidator.ValidateAndCompile(
                candidateJson, widgetId, requestedSize, requestedSurface, requestedTopBarSlot, _config.Current.LocalApi.Port);
            if (validated.Outcome != MagicOutcome.Ok || validated.Value is null)
            {
                string vErr = validated.ErrorMessage ?? "结构校验失败";
                string? issuesDetail = validated.Issues.IsDefaultOrEmpty
                    ? null
                    : RedactTail(string.Join("; ", validated.Issues.Take(5).Select(i => $"{i.Code}@{i.Pointer}: {i.Message}")), 512);
                RecordAttempt(cliInfo, attemptNum, isRepair, "VALIDATION_FAILED", 0, procRes.ElapsedMs, validated.Issues.Length, vErr, redactedStderrTail, issuesDetail, attempts, diagAttempts);
                return new SingleAttemptResult(false, null, false, candidateJson, validated.Issues, vErr, AttemptFailureKind.ValidationFail, procRes.ElapsedMs);
            }

            RecordAttempt(cliInfo, attemptNum, isRepair, "OK", 0, procRes.ElapsedMs, 0, "生成成功", redactedStderrTail, null, attempts, diagAttempts);
            return new SingleAttemptResult(true, validated.Value, false, candidateJson, ImmutableArray<MagicIssue>.Empty, string.Empty, AttemptFailureKind.None, procRes.ElapsedMs);
        }
        finally
        {
            TryDeleteDir(attemptDir);
        }
    }

    private static void RecordAttempt(
        AgentCliInfo cliInfo,
        int attemptNum,
        bool isRepair,
        string outcomeCode,
        int? exitCode,
        long elapsedMs,
        int issuesCount,
        string summary,
        string? stderrTail,
        string? detailTail,
        ImmutableArray<MagicAttempt>.Builder attempts,
        List<AttemptDiagRecord> diagAttempts)
    {
        attempts.Add(new MagicAttempt(cliInfo.Provider, cliInfo.Version, attemptNum, isRepair, outcomeCode, exitCode, elapsedMs, summary));
        diagAttempts.Add(new AttemptDiagRecord(
            cliInfo.Provider.ToString(),
            cliInfo.Version,
            attemptNum,
            isRepair,
            elapsedMs,
            exitCode,
            outcomeCode,
            issuesCount,
            summary.Length > 240 ? summary[..240] : summary,
            stderrTail,
            detailTail));
    }

    private void WriteLastGenerationDiagnosticsSafe(
        string requirement,
        MagicProvider requestedProvider,
        MagicSize? requestedSize,
        MagicSurface surface,
        MagicOutcome outcome,
        string? errorMessage,
        long totalElapsedMs,
        List<AttemptDiagRecord> attempts)
    {
        try
        {
            string dir = Path.Combine(_config.DataDirectory, "magic-widgets");
            Directory.CreateDirectory(dir);
            string targetPath = Path.Combine(dir, "last-generation.json");
            string tmpPath = targetPath + ".tmp";

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(requirement));
            string sha8 = Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
            var nowUtc = DateTimeOffset.UtcNow;
            string? redactedError = RedactTail(errorMessage, 300);

            var payload = new
            {
                timestampUtc = nowUtc,
                outcome = outcome.ToString(),
                requestedProvider = requestedProvider.ToString(),
                requestedSize = requestedSize?.ToPresetString(),
                surface = surface.ToString(),
                errorMessage = redactedError,
                promptLen = requirement.Length,
                promptSha8 = sha8,
                totalElapsedMs,
                attempts
            };

            var utf8NoBom = new UTF8Encoding(false);
            string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            if (Encoding.UTF8.GetByteCount(json) > 16_384)
            {
                var trimmedPayload = new
                {
                    timestampUtc = nowUtc,
                    outcome = outcome.ToString(),
                    requestedProvider = requestedProvider.ToString(),
                    requestedSize = requestedSize?.ToPresetString(),
                    surface = surface.ToString(),
                    errorMessage = redactedError,
                    promptLen = requirement.Length,
                    promptSha8 = sha8,
                    totalElapsedMs,
                    attempts = attempts.Select(a => a with { StderrTail = null, DetailTail = null }).ToList()
                };
                json = JsonSerializer.Serialize(trimmedPayload, new JsonSerializerOptions { WriteIndented = true });
            }

            File.WriteAllText(tmpPath, json, utf8NoBom);
            File.Move(tmpPath, targetPath, overwrite: true);

            string historyPath = Path.Combine(dir, "generation-history.jsonl");
            if (File.Exists(historyPath) && new FileInfo(historyPath).Length > 524_288)
            {
                string[] existingLines = File.ReadAllLines(historyPath, Encoding.UTF8);
                int keepStart = Math.Max(0, existingLines.Length - 100);
                string historyTmp = historyPath + ".tmp";
                File.WriteAllLines(historyTmp, existingLines.Skip(keepStart), utf8NoBom);
                File.Move(historyTmp, historyPath, overwrite: true);
            }

            string jsonLine = JsonSerializer.Serialize(payload);
            if (Encoding.UTF8.GetByteCount(jsonLine) > 16_384)
            {
                var trimmedLinePayload = new
                {
                    timestampUtc = nowUtc,
                    outcome = outcome.ToString(),
                    requestedProvider = requestedProvider.ToString(),
                    requestedSize = requestedSize?.ToPresetString(),
                    surface = surface.ToString(),
                    errorMessage = redactedError,
                    promptLen = requirement.Length,
                    promptSha8 = sha8,
                    totalElapsedMs,
                    attempts = attempts.Select(a => a with { StderrTail = null, DetailTail = null }).ToList()
                };
                jsonLine = JsonSerializer.Serialize(trimmedLinePayload);
            }

            File.AppendAllText(historyPath, jsonLine + Environment.NewLine, utf8NoBom);

            string attemptCodes = attempts.Count == 0
                ? "none"
                : string.Join(" -> ", attempts.Select(a => $"{a.Provider}:{a.OutcomeCode}"));
            string logMsg = $"Generation {outcome} (provider={requestedProvider}, surface={surface}, elapsed={totalElapsedMs}ms, attempts=[{attemptCodes}])";
            if (!string.IsNullOrWhiteSpace(redactedError))
                logMsg += $" err={redactedError}";

            if (outcome == MagicOutcome.Ok)
                TaoLog.Info("MagicWidget", logMsg);
            else
                TaoLog.Warn("MagicWidget", logMsg);
        }
        catch { }
    }
}
