using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaoView.Models;

namespace TaoView.Services.Magic;

/// <summary>
/// Provider-specific CLI invocation vectors and output decoders hardened per #205:
/// - UsesTransportSchema = false for all providers (eliminates agy num_turns:2 latency &amp; double-escape issues).
/// - agy: --effort low --output-format json --disable-slash-commands --print-timeout 32s --settings {strict deny all tools} -p &lt;prompt&gt;
/// - codex: exec -s read-only --skip-git-repo-check --ephemeral -c model_reasoning_effort="low" -c web_search="disabled" -c mcp_servers={} -c project_doc_max_bytes=0 --disable shell_tool/hooks/plugins/apps/skill_search --color never -o &lt;outFile&gt; -C &lt;workDir&gt; -
/// - claude: -p --output-format json --permission-mode plan --tools "" --strict-mcp-config --mcp-config {"mcpServers":{}} --settings {"disableAllHooks":true} --max-turns 1 --effort low (stdin prompt)
/// - kimi: --output-format text -p &lt;prompt&gt; (excluded from Auto chain; manual selection only when logged in).
/// </summary>
internal static class MagicProviderAdapters
{
    private const string AgyDenyToolsSettingsJson =
        "{\"toolPermission\":\"strict\",\"enableTerminalSandbox\":false,\"permissions\":{\"deny\":[\"command(*)\",\"write_file(*)\",\"read_file(*)\",\"read_url(*)\",\"execute_url(*)\",\"download_url(*)\",\"mcp(*)\"]}}";

    private static readonly string[] CodexAbortStderrTokens =
    {
        "web search:",
        "PreToolUse",
        "orchestrator_helper"
    };

    private static readonly Regex CodexMcpHeaderRegex = new(
        @"^\[mcp_servers\.(?<name>[A-Za-z0-9_\-]+)\]\s*$",
        RegexOptions.Compiled);

    private static readonly Regex EffortUnsupportedRegex = new(
        @"--effort\s+is\s+not\s+supported|(?:unknown|unrecognized)\s+option[^\r\n]*--effort|invalid\s+model\s+selection[^\r\n]*--effort",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static Func<string?>? AgySettingsPathProviderForTests { get; set; }

    internal static bool IsEffortUnsupportedError(string? stderr, string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stderr) && string.IsNullOrWhiteSpace(stdout))
            return false;
        return EffortUnsupportedRegex.IsMatch($"{stderr}\n{stdout}");
    }

    internal static bool ShouldOmitAgyEffortFlag(string? settingsPathOverride = null)
    {
        try
        {
            string? path = settingsPathOverride
                ?? AgySettingsPathProviderForTests?.Invoke()
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    @".gemini\antigravity-cli\settings.json");

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            var fi = new FileInfo(path);
            if (fi.Length > 65_536)
                return false;

            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("model", out var modelEl) &&
                modelEl.ValueKind == JsonValueKind.String)
            {
                string? model = modelEl.GetString();
                if (!string.IsNullOrWhiteSpace(model) &&
                    model.Contains("orchestrator", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    internal static IReadOnlyList<string> DiscoverCodexUserMcpServers(string? configPathOverride = null)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string cfgPath = configPathOverride ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                @".codex\config.toml");
            if (!File.Exists(cfgPath)) return names;
            var fi = new FileInfo(cfgPath);
            if (fi.Length > 262_144) return names;

            foreach (string rawLine in File.ReadLines(cfgPath))
            {
                string line = rawLine.Trim();
                var m = CodexMcpHeaderRegex.Match(line);
                if (m.Success)
                {
                    string name = m.Groups["name"].Value;
                    if (seen.Add(name))
                    {
                        names.Add(name);
                        if (names.Count >= 32) break;
                    }
                }
            }
        }
        catch { }
        return names;
    }

    public static bool UsesTransportSchema(MagicProvider provider) => false;

    public static (MagicProcessSpec Spec, string? OutputFilePath) BuildProcessSpec(
        MagicCliExecutable cli,
        string prompt,
        string attemptRootDir,
        int timeoutMs = 38_000,
        bool omitEffortFlag = false)
    {
        string workDir = Path.Combine(attemptRootDir, "work");
        string outDir = Path.Combine(attemptRootDir, "out");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(outDir);

        string? outFile = null;
        string? stdin = null;
        IReadOnlyList<string>? abortTokens = null;
        var cliArgs = new List<string>(24);

        switch (cli.Provider)
        {
            case MagicProvider.Agy:
            {
                int printTimeoutSec = Math.Clamp((timeoutMs - 6000) / 1000, 15, 32);
                if (!omitEffortFlag && !ShouldOmitAgyEffortFlag())
                {
                    cliArgs.Add("--effort");
                    cliArgs.Add("low");
                }
                cliArgs.Add("--output-format");
                cliArgs.Add("json");
                cliArgs.Add("--disable-slash-commands");
                cliArgs.Add("--print-timeout");
                cliArgs.Add($"{printTimeoutSec}s");
                cliArgs.Add("--settings");
                cliArgs.Add(AgyDenyToolsSettingsJson);
                cliArgs.Add("-p");
                cliArgs.Add(prompt);
                break;
            }

            case MagicProvider.Codex:
                outFile = Path.Combine(outDir, "result.json");
                cliArgs.Add("exec");
                cliArgs.Add("-s");
                cliArgs.Add("read-only");
                cliArgs.Add("--skip-git-repo-check");
                cliArgs.Add("--ephemeral");
                cliArgs.Add("-c");
                cliArgs.Add("model_reasoning_effort=\"low\"");
                cliArgs.Add("-c");
                cliArgs.Add("web_search=\"disabled\"");
                cliArgs.Add("-c");
                cliArgs.Add("mcp_servers={}");
                foreach (string mcpName in DiscoverCodexUserMcpServers())
                {
                    cliArgs.Add("-c");
                    cliArgs.Add($"mcp_servers.{mcpName}.enabled=false");
                }
                cliArgs.Add("-c");
                cliArgs.Add("project_doc_max_bytes=0");
                cliArgs.Add("--disable");
                cliArgs.Add("shell_tool");
                cliArgs.Add("--disable");
                cliArgs.Add("hooks");
                cliArgs.Add("--disable");
                cliArgs.Add("plugins");
                cliArgs.Add("--disable");
                cliArgs.Add("apps");
                cliArgs.Add("--disable");
                cliArgs.Add("skill_search");
                cliArgs.Add("--color");
                cliArgs.Add("never");
                cliArgs.Add("-o");
                cliArgs.Add(outFile);
                cliArgs.Add("-C");
                cliArgs.Add(workDir);
                cliArgs.Add("-");
                stdin = prompt;
                abortTokens = CodexAbortStderrTokens;
                break;

            case MagicProvider.StepCode:
                cliArgs.Add("--print");
                cliArgs.Add("--mode");
                cliArgs.Add("text");
                cliArgs.Add("--no-session");
                cliArgs.Add("--no-tools");
                cliArgs.Add("--no-extensions");
                cliArgs.Add("--no-update-check");
                cliArgs.Add("--non-interactive-approval");
                cliArgs.Add("deny");
                cliArgs.Add("--thinking");
                cliArgs.Add("low");
                cliArgs.Add("--");
                cliArgs.Add(prompt);
                break;

            case MagicProvider.Claude:
                cliArgs.Add("-p");
                cliArgs.Add("--output-format");
                cliArgs.Add("json");
                cliArgs.Add("--permission-mode");
                cliArgs.Add("plan");
                cliArgs.Add("--tools");
                cliArgs.Add(string.Empty);
                cliArgs.Add("--strict-mcp-config");
                cliArgs.Add("--mcp-config");
                cliArgs.Add("{\"mcpServers\":{}}");
                cliArgs.Add("--settings");
                cliArgs.Add("{\"disableAllHooks\":true}");
                cliArgs.Add("--max-turns");
                cliArgs.Add("1");
                cliArgs.Add("--effort");
                cliArgs.Add("low");
                stdin = prompt;
                break;

            case MagicProvider.Gemini:
                cliArgs.Add("-p");
                cliArgs.Add(prompt);
                cliArgs.Add("--output-format");
                cliArgs.Add("json");
                break;

            case MagicProvider.OpenCode:
                cliArgs.Add("run");
                cliArgs.Add("--format");
                cliArgs.Add("json");
                cliArgs.Add(prompt);
                break;

            case MagicProvider.Kimi:
                cliArgs.Add("--output-format");
                cliArgs.Add("text");
                cliArgs.Add("-p");
                cliArgs.Add(prompt);
                break;

            default:
                cliArgs.Add("-p");
                cliArgs.Add(prompt);
                break;
        }

        string fileName;
        var finalArgs = new List<string>(cliArgs.Count + 4);
        if (cli.IsWslWrapped && !string.IsNullOrEmpty(cli.WslLinuxPath))
        {
            fileName = cli.ExecutablePath;
            finalArgs.Add("--");
            finalArgs.Add(cli.WslLinuxPath);
            finalArgs.AddRange(cliArgs);
        }
        else if (!string.IsNullOrEmpty(cli.UnwrappedNodeExe) && !string.IsNullOrEmpty(cli.UnwrappedNodeEntryScript))
        {
            fileName = cli.UnwrappedNodeExe;
            finalArgs.Add(cli.UnwrappedNodeEntryScript);
            finalArgs.AddRange(cliArgs);
        }
        else
        {
            fileName = cli.ExecutablePath;
            finalArgs.AddRange(cliArgs);
        }

        var spec = new MagicProcessSpec(
            FileName: fileName,
            Arguments: finalArgs,
            WorkingDirectory: workDir,
            TempRootDirectory: attemptRootDir,
            StdinUtf8: stdin,
            TimeoutMs: Math.Max(5_000, timeoutMs),
            MaxStdoutBytes: 393_216,
            MaxStderrBytes: 16_384,
            AbortOnStderrTokens: abortTokens);

        return (spec, outFile);
    }

    public static (bool Ok, string CandidateJson, bool IsUnsupported, string Error) ExtractCandidateJson(
        MagicProvider provider,
        string stdout,
        string? outputFilePath)
    {
        string rawPayload = string.Empty;

        if (provider == MagicProvider.Codex && !string.IsNullOrEmpty(outputFilePath))
        {
            try
            {
                var fi = new FileInfo(outputFilePath);
                if (!fi.Exists)
                    return (false, string.Empty, false, "Codex 未写入输出文件");
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return (false, string.Empty, false, "输出文件非法（拒绝重解析点）");
                if (fi.Length > 393_216)
                    return (false, string.Empty, false, "输出超出 384 KiB 上限");
                rawPayload = File.ReadAllText(outputFilePath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                return (false, string.Empty, false, $"读取输出失败：{ex.Message}");
            }
        }
        else
        {
            rawPayload = stdout ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(rawPayload))
            return (false, string.Empty, false, "CLI 返回内容为空");

        string? envelopeError = null;
        string extracted = provider switch
        {
            MagicProvider.Agy => DecodeAgyEnvelope(rawPayload, out envelopeError),
            MagicProvider.Codex => DecodeTransportOrRaw(rawPayload),
            MagicProvider.StepCode => rawPayload.Trim(),
            MagicProvider.Claude => DecodeClaudeEnvelope(rawPayload),
            MagicProvider.Gemini => DecodeGeminiEnvelope(rawPayload),
            MagicProvider.OpenCode => DecodeOpenCodeNdjson(rawPayload),
            MagicProvider.Kimi => rawPayload.Trim(),
            _ => rawPayload.Trim()
        };

        if (!string.IsNullOrWhiteSpace(envelopeError))
            return (false, string.Empty, false, envelopeError);

        string cleaned = StripSingleOuterCodeFence(extracted);
        if (string.IsNullOrWhiteSpace(cleaned))
            return (false, string.Empty, false, "未提取到有效 JSON 内容");

        // Unwrap one extra layer if model still wrapped in {"manifestJson": "..."}
        cleaned = UnwrapManifestJsonIfNeeded(cleaned);
        cleaned = StripSingleOuterCodeFence(cleaned);

        // Balanced-brace scanner fallback if leading/trailing prose surrounds the JSON object
        if (!TryParseJsonObject(cleaned, out _) && TryExtractFirstBalancedJsonObject(cleaned, out string balanced))
        {
            cleaned = UnwrapManifestJsonIfNeeded(balanced);
            cleaned = StripSingleOuterCodeFence(cleaned);
        }

        if (string.IsNullOrWhiteSpace(cleaned) || !TryParseJsonObject(cleaned, out _))
            return (false, string.Empty, false, "未提取到有效 JSON 对象");

        if (IsUnsupportedPayload(cleaned))
            return (false, cleaned, true, "该需求超出安全桌面小组件边界");

        return (true, cleaned, false, string.Empty);
    }

    public static (bool Ok, string ReplyText, string Error) ExtractPlainTextReply(
        MagicProvider provider,
        string stdout,
        string? outputFilePath)
    {
        string rawPayload = string.Empty;

        if (provider == MagicProvider.Codex && !string.IsNullOrEmpty(outputFilePath))
        {
            try
            {
                var fi = new FileInfo(outputFilePath);
                if (fi.Exists && !fi.Attributes.HasFlag(FileAttributes.ReparsePoint) && fi.Length <= 393_216)
                    rawPayload = File.ReadAllText(outputFilePath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                return (false, string.Empty, $"读取输出失败：{ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(rawPayload))
            rawPayload = stdout ?? string.Empty;

        if (string.IsNullOrWhiteSpace(rawPayload))
            return (false, string.Empty, "CLI 返回内容为空");

        string? envelopeError = null;
        string extracted = provider switch
        {
            MagicProvider.Agy => DecodeAgyEnvelope(rawPayload, out envelopeError),
            MagicProvider.Codex => DecodeTransportOrRaw(rawPayload),
            MagicProvider.StepCode => rawPayload.Trim(),
            MagicProvider.Claude => DecodeClaudeEnvelope(rawPayload),
            MagicProvider.Gemini => DecodeGeminiEnvelope(rawPayload),
            MagicProvider.OpenCode => DecodeOpenCodeNdjson(rawPayload),
            MagicProvider.Kimi => rawPayload.Trim(),
            _ => rawPayload.Trim()
        };

        if (!string.IsNullOrWhiteSpace(envelopeError))
            return (false, string.Empty, envelopeError);

        string trimmed = (extracted ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return (false, string.Empty, "未能解析出回复内容");

        return (true, trimmed, string.Empty);
    }

    private static string DecodeAgyEnvelope(string stdout, out string? envelopeError)
    {
        envelopeError = null;
        string trimmed = stdout.Trim();
        if (TryParseJsonObject(trimmed, out var doc))
        {
            using (doc)
            {
                var root = doc.RootElement;

                // Check top-level agy envelope status first
                if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                {
                    string statusVal = st.GetString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(statusVal) &&
                        !statusVal.Equals("SUCCESS", StringComparison.OrdinalIgnoreCase))
                    {
                        envelopeError = ExtractEnvelopeError(root) ?? $"agy 返回状态 {statusVal}";
                        return string.Empty;
                    }
                }

                // Three-way extraction priority: structured_output -> response -> result -> manifestJson
                if (root.TryGetProperty("structured_output", out var so))
                {
                    if (so.ValueKind == JsonValueKind.Object)
                    {
                        if (so.TryGetProperty("manifestJson", out var mj) && mj.ValueKind == JsonValueKind.String)
                            return mj.GetString() ?? string.Empty;
                        if (so.TryGetProperty("schemaVersion", out _) || so.TryGetProperty("unsupported", out _))
                            return so.GetRawText();
                    }
                    else if (so.ValueKind == JsonValueKind.String)
                    {
                        return so.GetString() ?? string.Empty;
                    }
                }

                if (root.TryGetProperty("response", out var resp) && resp.ValueKind == JsonValueKind.String)
                    return resp.GetString() ?? string.Empty;
                if (root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.String)
                    return res.GetString() ?? string.Empty;
                if (root.TryGetProperty("manifestJson", out var topMj) && topMj.ValueKind == JsonValueKind.String)
                    return topMj.GetString() ?? string.Empty;
            }
        }
        return trimmed;
    }

    private static string? ExtractEnvelopeError(JsonElement root)
    {
        if (root.TryGetProperty("error", out var errEl))
        {
            if (errEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(errEl.GetString()))
                return errEl.GetString();
            if (errEl.ValueKind == JsonValueKind.Object &&
                errEl.TryGetProperty("message", out var msgEl) &&
                msgEl.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(msgEl.GetString()))
                return msgEl.GetString();
        }
        if (root.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(mEl.GetString()))
            return mEl.GetString();
        return null;
    }

    internal static bool TryExtractFirstBalancedJsonObject(string input, out string extracted)
    {
        extracted = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;

        int searchFrom = 0;
        while (searchFrom < input.Length)
        {
            int start = input.IndexOf('{', searchFrom);
            if (start < 0) return false;

            int depth = 0;
            bool inString = false;
            bool escaped = false;
            int end = -1;

            for (int i = start; i < input.Length; i++)
            {
                char c = input[i];
                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (c == '\\')
                    {
                        escaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (c == '"')
                {
                    inString = true;
                }
                else if (c == '{')
                {
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        end = i;
                        break;
                    }
                }
            }

            if (end < 0) return false;

            string candidate = input[start..(end + 1)];
            if (TryParseJsonObject(candidate, out var parsedDoc))
            {
                parsedDoc.Dispose();
                extracted = candidate;
                return true;
            }

            searchFrom = start + 1;
        }
        return false;
    }

    private static string DecodeTransportOrRaw(string text)
    {
        string trimmed = text.Trim();
        if (TryParseJsonObject(trimmed, out var doc))
        {
            using (doc)
            {
                if (doc.RootElement.TryGetProperty("manifestJson", out var mj) && mj.ValueKind == JsonValueKind.String)
                    return mj.GetString() ?? string.Empty;
            }
        }
        return trimmed;
    }

    private static string DecodeClaudeEnvelope(string stdout)
    {
        string trimmed = stdout.Trim();
        if (TryParseJsonObject(trimmed, out var doc))
        {
            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("structured_output", out var so))
                {
                    if (so.ValueKind == JsonValueKind.Object)
                    {
                        if (so.TryGetProperty("manifestJson", out var mj) && mj.ValueKind == JsonValueKind.String)
                            return mj.GetString() ?? string.Empty;
                        return so.GetRawText();
                    }
                    if (so.ValueKind == JsonValueKind.String)
                        return so.GetString() ?? string.Empty;
                }
                if (root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.String)
                    return res.GetString() ?? string.Empty;
            }
        }
        return trimmed;
    }

    private static string DecodeGeminiEnvelope(string stdout)
    {
        string trimmed = stdout.Trim();
        if (TryParseJsonObject(trimmed, out var doc))
        {
            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("response", out var resp) && resp.ValueKind == JsonValueKind.String)
                    return resp.GetString() ?? string.Empty;
            }
        }
        return trimmed;
    }

    private static string DecodeOpenCodeNdjson(string stdout)
    {
        var sb = new StringBuilder();
        foreach (string rawLine in stdout.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString() ?? string.Empty
                    : string.Empty;

                if (type.Equals("text", StringComparison.OrdinalIgnoreCase))
                {
                    if (root.TryGetProperty("part", out var part) &&
                        part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("text", out var pt) &&
                        pt.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(pt.GetString());
                    }
                    else if (root.TryGetProperty("text", out var tt) && tt.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(tt.GetString());
                    }
                }
            }
            catch { }
        }
        string assembled = sb.ToString().Trim();
        return assembled.Length > 0 ? assembled : stdout.Trim();
    }

    internal static string StripSingleOuterCodeFence(string input)
    {
        string s = (input ?? string.Empty).Trim();
        if (!s.StartsWith("```", StringComparison.Ordinal)) return s;

        int firstNewLine = s.IndexOf('\n');
        if (firstNewLine < 0) return s;

        string afterHeader = s[(firstNewLine + 1)..];
        int closingIdx = afterHeader.LastIndexOf("```", StringComparison.Ordinal);
        if (closingIdx < 0) return s;

        string trailing = afterHeader[(closingIdx + 3)..].Trim();
        if (trailing.Length > 0) return s;

        return afterHeader[..closingIdx].Trim();
    }

    private static string UnwrapManifestJsonIfNeeded(string json)
    {
        if (!TryParseJsonObject(json, out var doc)) return json;
        using (doc)
        {
            if (doc.RootElement.TryGetProperty("manifestJson", out var mj) &&
                mj.ValueKind == JsonValueKind.String &&
                !doc.RootElement.TryGetProperty("schemaVersion", out _))
            {
                return mj.GetString() ?? json;
            }
        }
        return json;
    }

    private static bool IsUnsupportedPayload(string json)
    {
        if (!TryParseJsonObject(json, out var doc)) return false;
        using (doc)
        {
            return doc.RootElement.TryGetProperty("unsupported", out var u) &&
                   u.ValueKind == JsonValueKind.True &&
                   !doc.RootElement.TryGetProperty("schemaVersion", out _);
        }
    }

    private static bool TryParseJsonObject(string text, out JsonDocument doc)
    {
        doc = null!;
        if (string.IsNullOrWhiteSpace(text) || text[0] != '{') return false;
        try
        {
            var parsed = JsonDocument.Parse(text);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                parsed.Dispose();
                return false;
            }
            doc = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
