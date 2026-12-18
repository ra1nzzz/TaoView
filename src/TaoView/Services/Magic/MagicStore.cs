using System.IO;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services.Magic;

/// <summary>
/// Self-contained per-widget atomic storage under &lt;Config.DataDirectory&gt;\magic-widgets\&lt;widgetId&gt;\
/// storing manifest.json, state.json (&lt;=32 KiB), and meta.json via .tmp -> File.Move(overwrite: true).
/// Corrupted state.json is backed up to state.corrupt.bak and safely falls back to defaults.
/// </summary>
internal sealed class MagicStore
{
    public const int MaxStateBytes = 32_768;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _rootDir;

    public MagicStore(string dataDirectory)
    {
        _rootDir = Path.Combine(dataDirectory, "magic-widgets");
        Directory.CreateDirectory(_rootDir);
    }

    public string GetWidgetDir(Guid widgetId) => Path.Combine(_rootDir, widgetId.ToString("N"));

    public IEnumerable<Guid> EnumerateStoredWidgetIds()
    {
        if (!Directory.Exists(_rootDir)) yield break;
        foreach (string dir in Directory.EnumerateDirectories(_rootDir))
        {
            string name = Path.GetFileName(dir);
            if (name.StartsWith(".stage-", StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteDirSafe(dir);
                continue;
            }
            if (name.StartsWith(".bak-", StringComparison.OrdinalIgnoreCase) && name.Length >= 38)
            {
                string idPart = name.Substring(5, 32);
                if (Guid.TryParseExact(idPart, "N", out var bakId))
                {
                    string target = GetWidgetDir(bakId);
                    if (!Directory.Exists(target))
                    {
                        try { Directory.Move(dir, target); } catch { }
                    }
                    else
                    {
                        TryDeleteDirSafe(dir);
                    }
                }
                continue;
            }
            if (Guid.TryParseExact(name, "N", out var id))
                yield return id;
        }
    }

    public bool TryLoadWidget(Guid widgetId, out string manifestJson, out MagicWidgetMeta meta)
    {
        manifestJson = string.Empty;
        meta = new MagicWidgetMeta();
        string dir = GetWidgetDir(widgetId);
        string manifestPath = Path.Combine(dir, "manifest.json");
        string metaPath = Path.Combine(dir, "meta.json");

        try
        {
            if (!File.Exists(manifestPath) || !File.Exists(metaPath)) return false;
            manifestJson = File.ReadAllText(manifestPath, Encoding.UTF8);
            string metaJson = File.ReadAllText(metaPath, Encoding.UTF8);
            var loadedMeta = JsonSerializer.Deserialize<MagicWidgetMeta>(metaJson, JsonOptions);
            if (loadedMeta is null) return false;
            meta = loadedMeta;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TrySaveWidgetBundle(
        Guid widgetId,
        string formattedManifestJson,
        MagicWidgetMeta meta,
        MagicCompiledPlan plan,
        MagicWidgetStateBag state,
        out string error)
    {
        error = string.Empty;
        string idHex = widgetId.ToString("N");
        string nonce = Guid.NewGuid().ToString("N")[..8];
        string targetDir = GetWidgetDir(widgetId);
        string stageDir = Path.Combine(_rootDir, $".stage-{idHex}-{nonce}");
        string bakDir = Path.Combine(_rootDir, $".bak-{idHex}-{nonce}");

        try
        {
            if (!TrySerializeStateJson(plan, state, out string stateJson, out error))
                return false;

            Directory.CreateDirectory(stageDir);
            if (Directory.Exists(targetDir))
            {
                foreach (string existingFile in Directory.EnumerateFiles(targetDir))
                {
                    string fn = Path.GetFileName(existingFile);
                    if (fn.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
                        fn.Equals("meta.json", StringComparison.OrdinalIgnoreCase) ||
                        fn.Equals("state.json", StringComparison.OrdinalIgnoreCase) ||
                        fn.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    File.Copy(existingFile, Path.Combine(stageDir, fn), overwrite: true);
                }
            }

            string manifestPath = Path.Combine(stageDir, "manifest.json");
            string metaPath = Path.Combine(stageDir, "meta.json");
            string statePath = Path.Combine(stageDir, "state.json");

            File.WriteAllText(manifestPath, formattedManifestJson, Utf8NoBom);
            File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, JsonOptions), Utf8NoBom);
            File.WriteAllText(statePath, stateJson, Utf8NoBom);

            if (!File.Exists(manifestPath) || !File.Exists(metaPath) || !File.Exists(statePath))
            {
                error = "小组件暂存目录文件校验失败";
                return false;
            }

            if (Directory.Exists(targetDir))
                Directory.Move(targetDir, bakDir);

            Directory.Move(stageDir, targetDir);
            TryDeleteDirSafe(bakDir);
            return true;
        }
        catch (Exception ex)
        {
            if (!Directory.Exists(targetDir) && Directory.Exists(bakDir))
            {
                try { Directory.Move(bakDir, targetDir); } catch { }
            }
            error = ex.Message;
            return false;
        }
        finally
        {
            TryDeleteDirSafe(stageDir);
        }
    }

    private static void TryDeleteDirSafe(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    public void SaveMetaSafe(Guid widgetId, MagicWidgetMeta meta)
    {
        try
        {
            string dir = GetWidgetDir(widgetId);
            Directory.CreateDirectory(dir);
            AtomicWriteUtf8(Path.Combine(dir, "meta.json"), JsonSerializer.Serialize(meta, JsonOptions));
        }
        catch { }
    }

    public MagicWidgetStateBag LoadStateOrDefault(Guid widgetId, MagicCompiledPlan plan, DateTimeOffset nowUtc)
    {
        string statePath = Path.Combine(GetWidgetDir(widgetId), "state.json");
        if (!File.Exists(statePath))
            return MagicReducer.CreateDefaultState(plan, nowUtc);

        try
        {
            var fi = new FileInfo(statePath);
            if (fi.Length > MaxStateBytes)
                throw new InvalidDataException("state.json exceeds 32 KiB limit");

            string json = File.ReadAllText(statePath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("state.json root is not object");

            var bag = MagicReducer.CreateDefaultState(plan, nowUtc);
            foreach (var (key, spec) in plan.StateSpecs)
            {
                if (!doc.RootElement.TryGetProperty(key, out var valEl)) continue;
                bag.Values[key] = DeserializeStateValue(spec, valEl, nowUtc);
            }

            if (doc.RootElement.TryGetProperty("__pinnedFeedItems", out var pinArr) && pinArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var pEl in pinArr.EnumerateArray())
                {
                    if (pEl.ValueKind != JsonValueKind.Object) continue;
                    string sid = pEl.TryGetProperty("sourceId", out var sEl) && sEl.ValueKind == JsonValueKind.String ? (sEl.GetString() ?? string.Empty) : string.Empty;
                    string ik = pEl.TryGetProperty("itemKey", out var kEl) && kEl.ValueKind == JsonValueKind.String ? (kEl.GetString() ?? string.Empty) : string.Empty;
                    string title = pEl.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? string.Empty) : string.Empty;
                    string? url = pEl.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() : null;
                    string? srcName = pEl.TryGetProperty("sourceName", out var snEl) && snEl.ValueKind == JsonValueKind.String ? snEl.GetString() : null;
                    DateTimeOffset? pubUtc = pEl.TryGetProperty("publishedUtc", out var pubEl) && pubEl.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(pubEl.GetString(), out var pdt) ? pdt : null;
                    DateTimeOffset pinUtc = pEl.TryGetProperty("pinnedAtUtc", out var patEl) && patEl.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(patEl.GetString(), out var patDt) ? patDt : nowUtc;
                    if (!string.IsNullOrWhiteSpace(sid) && !string.IsNullOrWhiteSpace(ik) && !string.IsNullOrWhiteSpace(title))
                    {
                        bag.PinnedFeedItems.Add(new MagicPinnedFeedItem(sid, ik, title, url, pubUtc, srcName, pinUtc));
                    }
                }
            }
            return bag;
        }
        catch
        {
            try
            {
                File.Copy(statePath, Path.Combine(GetWidgetDir(widgetId), "state.corrupt.bak"), overwrite: true);
            }
            catch { }
            return MagicReducer.CreateDefaultState(plan, nowUtc);
        }
    }

    public bool TrySaveState(Guid widgetId, MagicCompiledPlan plan, MagicWidgetStateBag state, out string error)
    {
        error = string.Empty;
        try
        {
            if (!TrySerializeStateJson(plan, state, out string json, out error))
                return false;

            string dir = GetWidgetDir(widgetId);
            Directory.CreateDirectory(dir);
            AtomicWriteUtf8(Path.Combine(dir, "state.json"), json);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TrySerializeStateJson(MagicCompiledPlan plan, MagicWidgetStateBag state, out string json, out string error)
    {
        error = string.Empty;
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, spec) in plan.StateSpecs)
        {
            if (!state.Values.TryGetValue(key, out var val)) continue;
            payload[key] = SerializeStateValue(spec, val);
        }
        if (state.PinnedFeedItems.Count > 0)
        {
            payload["__pinnedFeedItems"] = state.PinnedFeedItems.Take(20).Select(p => new Dictionary<string, object?>
            {
                ["sourceId"] = p.SourceId,
                ["itemKey"] = p.ItemKey,
                ["title"] = p.Title,
                ["url"] = p.Url,
                ["sourceName"] = p.SourceName,
                ["publishedUtc"] = p.PublishedUtc?.ToString("O"),
                ["pinnedAtUtc"] = p.PinnedAtUtc.ToString("O")
            }).ToList();
        }

        json = JsonSerializer.Serialize(payload, JsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaxStateBytes)
        {
            error = $"小组件状态超出 {MaxStateBytes} 字节上限";
            return false;
        }
        return true;
    }

    public void DeleteWidgetDirectorySafe(Guid widgetId)
    {
        try
        {
            string dir = GetWidgetDir(widgetId);
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    private static object SerializeStateValue(MagicStateKeySpec spec, object val) => spec.Kind switch
    {
        MagicValueKind.Timer when val is MagicTimerValue t => new Dictionary<string, object?>
        {
            ["mode"] = t.Mode == MagicTimerMode.Stopwatch ? "stopwatch" : "countdown",
            ["durationSeconds"] = t.DurationSeconds,
            ["accumulatedSeconds"] = Math.Round(t.AccumulatedSeconds, 3),
            ["isRunning"] = t.IsRunning,
            ["startedUtcUnixMs"] = t.StartedUtcUnixMs
        },
        MagicValueKind.List when val is List<MagicListRow> rows => rows.Take(MagicValidator.MaxListItems).Select(r =>
            spec.ListElementKind == MagicValueKind.Object
                ? new Dictionary<string, object?>
                {
                    ["rowId"] = r.RowId.ToString("N"),
                    ["fields"] = r.Fields ?? new Dictionary<string, object>()
                }
                : new Dictionary<string, object?>
                {
                    ["rowId"] = r.RowId.ToString("N"),
                    ["value"] = r.ScalarValue
                }).ToList(),
        _ => val
    };

    private static object DeserializeStateValue(MagicStateKeySpec spec, JsonElement el, DateTimeOffset nowUtc)
    {
        switch (spec.Kind)
        {
            case MagicValueKind.String:
                return el.ValueKind == JsonValueKind.String
                    ? MagicValidator.CoerceScalar(el.GetString() ?? string.Empty, MagicValueKind.String)
                    : spec.DefaultValue;

            case MagicValueKind.Number:
                return el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && double.IsFinite(d)
                    ? Math.Clamp(d, -1e12, 1e12)
                    : spec.DefaultValue;

            case MagicValueKind.Boolean:
                return el.ValueKind == JsonValueKind.True || (el.ValueKind != JsonValueKind.False && (bool)spec.DefaultValue);

            case MagicValueKind.Object:
            {
                var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var f in spec.RecordFields)
                {
                    if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(f.Name, out var fv))
                        dict[f.Name] = DeserializeScalar(fv, f.Kind, f.DefaultValue);
                    else
                        dict[f.Name] = f.DefaultValue;
                }
                return dict;
            }

            case MagicValueKind.List:
            {
                var rows = new List<MagicListRow>();
                if (el.ValueKind != JsonValueKind.Array) return rows;
                foreach (var item in el.EnumerateArray().Take(MagicValidator.MaxListItems))
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    Guid rowId = item.TryGetProperty("rowId", out var idEl) && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out var parsedId)
                        ? parsedId
                        : Guid.NewGuid();

                    if (spec.ListElementKind == MagicValueKind.Object)
                    {
                        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
                        var srcObj = item.TryGetProperty("fields", out var fe) && fe.ValueKind == JsonValueKind.Object ? fe : item;
                        foreach (var f in spec.RecordFields)
                        {
                            fields[f.Name] = srcObj.TryGetProperty(f.Name, out var fv)
                                ? DeserializeScalar(fv, f.Kind, f.DefaultValue)
                                : f.DefaultValue;
                        }
                        rows.Add(new MagicListRow { RowId = rowId, Fields = fields });
                    }
                    else
                    {
                        object sv = item.TryGetProperty("value", out var ve)
                            ? DeserializeScalar(ve, spec.ListElementKind ?? MagicValueKind.String, MagicValidator.DefaultFor(spec.ListElementKind ?? MagicValueKind.String))
                            : MagicValidator.DefaultFor(spec.ListElementKind ?? MagicValueKind.String);
                        rows.Add(new MagicListRow { RowId = rowId, ScalarValue = sv });
                    }
                }
                return rows;
            }

            case MagicValueKind.Timer:
            {
                var timer = new MagicTimerValue
                {
                    Mode = spec.TimerMode,
                    DurationSeconds = spec.TimerDurationSeconds
                };
                if (el.ValueKind == JsonValueKind.Object)
                {
                    if (el.TryGetProperty("durationSeconds", out var ds) && ds.TryGetInt32(out var dur))
                        timer.DurationSeconds = Math.Clamp(dur, 1, 86_400);
                    if (el.TryGetProperty("accumulatedSeconds", out var acc) && acc.TryGetDouble(out var accVal) && double.IsFinite(accVal))
                        timer.AccumulatedSeconds = Math.Max(0, accVal);
                    if (el.TryGetProperty("isRunning", out var ir) && ir.ValueKind == JsonValueKind.True)
                        timer.IsRunning = true;
                    if (el.TryGetProperty("startedUtcUnixMs", out var st) && st.ValueKind == JsonValueKind.Number && st.TryGetInt64(out var stMs))
                        timer.StartedUtcUnixMs = stMs;
                    timer.CheckCountdownCompletion(nowUtc);
                }
                return timer;
            }

            default:
                return spec.DefaultValue;
        }
    }

    private static object DeserializeScalar(JsonElement el, MagicValueKind kind, object fallback) => el.ValueKind switch
    {
        JsonValueKind.String => MagicValidator.CoerceScalar(el.GetString() ?? string.Empty, kind),
        JsonValueKind.Number when el.TryGetDouble(out var d) && double.IsFinite(d) => MagicValidator.CoerceScalar(d, kind),
        JsonValueKind.True => MagicValidator.CoerceScalar(true, kind),
        JsonValueKind.False => MagicValidator.CoerceScalar(false, kind),
        _ => fallback
    };

    private static void AtomicWriteUtf8(string path, string content)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content, Utf8NoBom);
        File.Move(tmp, path, overwrite: true);
    }
}
