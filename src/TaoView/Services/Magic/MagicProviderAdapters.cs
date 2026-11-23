using System.IO;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services.Magic;

/// <summary>
/// Provider-specific CLI invocation vectors and output decoders verified empirically in #131/#133:
/// - agy: --effort medium --output-format json --disable-slash-commands --sandbox --print-timeout 60s --json-schema <S> -p <P>
///   and FIRST-PRIORITY decode of top-level "structured_output" before falling back to "response"!
/// - codex: exec -s read-only --skip-git-repo-check --ephemeral --output-schema <S> -o <OutFile> -C <WorkDir> - (stdin prompt)
/// - claude / gemini / opencode / kimi: safe non-interactive flags + single outer ```json fence stripping.
/// </summary>
internal static class MagicProviderAdapters
{
    public static bool UsesTransportSchema(MagicProvider provider) =>
        provider is MagicProvider.Agy or MagicProvider.Codex;

    public static (MagicProcessSpec Spec, string? OutputFilePath) BuildProcessSpec(
        MagicCliExecutable cli,
        string prompt,
        string attemptRootDir)
    {
        string workDir = Path.Combine(attemptRootDir, "work");
        string schemaDir = Path.Combine(attemptRootDir, "schema");
        string outDir = Path.Combine(attemptRootDir, "out");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(schemaDir);
        Directory.CreateDirectory(outDir);

        string schemaFile = Path.Combine(schemaDir, "transport.json");
        string? outFile = null;
        string? stdin = null;
        var cliArgs = new List<string>(16);

        switch (cli.Provider)
        {
            case MagicProvider.Agy:
                File.WriteAllText(schemaFile, MagicSchema.TransportSchemaJson, new UTF8Encoding(false));
                cliArgs.Add("--effort");
                cliArgs.Add("medium");
                cliArgs.Add("--output-format");
                cliArgs.Add("json");
                cliArgs.Add("--disable-slash-commands");
                cliArgs.Add("--sandbox");
                cliArgs.Add("--print-timeout");
                cliArgs.Add("60s");
                cliArgs.Add("--json-schema");
                cliArgs.Add(schemaFile);
                cliArgs.Add("-p");
                cliArgs.Add(prompt);
                break;

            case MagicProvider.Codex:
                File.WriteAllText(schemaFile, MagicSchema.TransportSchemaJson, new UTF8Encoding(false));
                outFile = Path.Combine(outDir, "result.json");
                cliArgs.Add("exec");
                cliArgs.Add("-s");
                cliArgs.Add("read-only");
                cliArgs.Add("--skip-git-repo-check");
                cliArgs.Add("--ephemeral");
                cliArgs.Add("--output-schema");
                cliArgs.Add(schemaFile);
                cliArgs.Add("-o");
                cliArgs.Add(outFile);
                cliArgs.Add("-C");
                cliArgs.Add(workDir);
                cliArgs.Add("-");
                stdin = prompt;
                break;

            case MagicProvider.Claude:
                cliArgs.Add("-p");
                cliArgs.Add(prompt);
                cliArgs.Add("--output-format");
                cliArgs.Add("json");
                cliArgs.Add("--permission-mode");
                cliArgs.Add("plan");
                cliArgs.Add("--tools");
                cliArgs.Add(string.Empty);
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
                cliArgs.Add("--plan");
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
        var finalArgs = new List<string>(cliArgs.Count + 2);
        if (!string.IsNullOrEmpty(cli.UnwrappedNodeExe) && !string.IsNullOrEmpty(cli.UnwrappedNodeEntryScript))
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
            TimeoutMs: 75_000,
            MaxStdoutBytes: 393_216,
            MaxStderrBytes: 16_384);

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

        string extracted = provider switch
        {
            MagicProvider.Agy => DecodeAgyEnvelope(rawPayload),
            MagicProvider.Codex => DecodeTransportOrRaw(rawPayload),
            MagicProvider.Claude => DecodeClaudeEnvelope(rawPayload),
            MagicProvider.Gemini => DecodeGeminiEnvelope(rawPayload),
            MagicProvider.OpenCode => DecodeOpenCodeNdjson(rawPayload),
            MagicProvider.Kimi => rawPayload.Trim(),
            _ => rawPayload.Trim()
        };

        string cleaned = StripSingleOuterCodeFence(extracted);
        if (string.IsNullOrWhiteSpace(cleaned))
            return (false, string.Empty, false, "未提取到有效 JSON 内容");

        // Unwrap one extra layer if model still wrapped in {"manifestJson": "..."}
        cleaned = UnwrapManifestJsonIfNeeded(cleaned);
        cleaned = StripSingleOuterCodeFence(cleaned);

        if (IsUnsupportedPayload(cleaned))
            return (false, cleaned, true, "该需求超出安全桌面小组件边界");

        return (true, cleaned, false, string.Empty);
    }

    private static string DecodeAgyEnvelope(string stdout)
    {
        string trimmed = stdout.Trim();
        if (TryParseJsonObject(trimmed, out var doc))
        {
            using (doc)
            {
                var root = doc.RootElement;
                // #131 CRITICAL RULE: First priority = top-level structured_output!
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

                // Fallback to response field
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
