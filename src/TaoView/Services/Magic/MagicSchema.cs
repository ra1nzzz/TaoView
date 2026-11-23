using System.Text;
using TaoView.Models;

namespace TaoView.Services.Magic;

/// <summary>
/// Transport schema &amp; ultra-concise system/repair prompts for magic-widget-v1 generation.
/// Strictly follows #135: data/interaction first, minimalist short labels, zero Emoji, zero filler text.
/// </summary>
internal static class MagicSchema
{
    public const string TransportSchemaJson = """
    {
      "type": "object",
      "properties": {
        "manifestJson": { "type": "string" }
      },
      "required": ["manifestJson"],
      "additionalProperties": false
    }
    """;

    public static string BuildGenerationPrompt(
        string userRequirement,
        MagicSize? requestedSize,
        string? existingManifestJson,
        bool wrapInTransportObject)
    {
        var sb = new StringBuilder(3200);
        sb.AppendLine("You are TaoView Magic Widget generator. Output ONLY valid JSON — no prose, no explanations.");
        if (wrapInTransportObject)
        {
            sb.AppendLine("Return JSON matching {\"manifestJson\":\"<escaped-magic-widget-v1-json>\"}.");
        }
        else
        {
            sb.AppendLine("Return a single raw JSON object for schemaVersion \"magic-widget-v1\" (or {\"unsupported\":true} if request requires OS/shell/file/script access).");
        }

        sb.AppendLine();
        sb.AppendLine("AESTHETIC & UX RULES (STRICT):");
        sb.AppendLine("- Native Windows 11 dark frosted glass desktop card. Data & interaction first.");
        sb.AppendLine("- ULTRA-CONCISE Chinese labels (2-6 chars). ZERO filler sentences, ZERO verbose descriptions, ZERO Emoji.");
        sb.AppendLine("- Use MorphIcon names only (e.g. timer, clock, flame, droplet, heart, star, bell, trendingup, trendingdown, coins, copy, rotateccw, listtodo, plus, play, pause, check, refreshcw, Sparkles, calendar, sun).");
        sb.AppendLine("- Keep layout tight for chosen sizePreset: 8x8 (139x139 DIP), 17x8 (295x139 DIP), 17x17 (295x295 DIP), 8x17 (139x295 DIP).");
        if (requestedSize.HasValue)
        {
            sb.AppendLine($"- MUST use sizePreset: \"{requestedSize.Value.ToPresetString()}\".");
        }

        sb.AppendLine();
        sb.AppendLine("DSL SPEC (magic-widget-v1):");
        sb.AppendLine("- Top-level: schemaVersion:\"magic-widget-v1\", title(1..48), subtitle?(0..96), icon, sizePreset(\"8x8\"|\"17x8\"|\"17x17\"|\"8x17\"), accentColor(\"#RRGGBB\"), capabilities?([\"clock\"|\"network\"|\"clipboardWrite\"|\"openHttps\"]), state?, dataSources?, root.");
        sb.AppendLine("- state (<=24 keys, ^[A-Za-z][A-Za-z0-9_]{0,23}$):");
        sb.AppendLine("  string: {\"type\":\"string\",\"default\":\"\"} | number: {\"type\":\"number\",\"default\":0} | boolean: {\"type\":\"boolean\",\"default\":false}");
        sb.AppendLine("  object: {\"type\":\"object\",\"default\":{\"k\":0}} (1..8 scalar fields)");
        sb.AppendLine("  list: {\"type\":\"list\",\"of\":{\"label\":\"\",\"done\":false},\"default\":[]} (scalar or record <=8 fields, <=100 items)");
        sb.AppendLine("  timer: {\"type\":\"timer\",\"mode\":\"countdown\"|\"stopwatch\",\"durationSeconds\":1500}");
        sb.AppendLine("- dataSources (<=2, literal https:// public API JSON only, refreshSeconds 30..86400):");
        sb.AppendLine("  {\"id\":\"src\",\"url\":\"https://...\",\"refreshSeconds\":120,\"fields\":{\"price\":{\"path\":\"$.bitcoin.usd\",\"type\":\"number\",\"default\":0}},\"seriesPath\"?:\"$.prices\"}");
        sb.AppendLine("  Read in expr via source.<id>.<field> or source.<id>.series.");
        sb.AppendLine("- Nodes (<=80 nodes, depth <=8; interactive nodes MUST have unique id; optional grow:0|1):");
        sb.AppendLine("  vstack/hstack: gap(0..16), padding(0..16), align(\"start\"|\"center\"|\"end\"|\"stretch\"|\"spaceBetween\"), children(1..16)");
        sb.AppendLine("  grid: columns(1..4), gap, children | card: padding, child | spacer(size?,grow?) | divider");
        sb.AppendLine("  icon: icon, size(10..36), tone | text: text, role(\"caption\"|\"body\"|\"heading\"|\"title\"), tone, lines(1..4), align");
        sb.AppendLine("  badge: text, tone, icon? | metric: label, value, unit?, subtext?, tone");
        sb.AppendLine("  progressBar: value, max, tone | progressRing: value, max, size(36..108), tone, centerText?, subtext?");
        sb.AppendLine("  button: id, label, icon?, variant(\"glass\"|\"primary\"|\"subtle\"|\"danger\"), onClick:[actions]");
        sb.AppendLine("  iconButton: id, icon, label, variant?, onClick:[actions] | toggle: id, label, checked, onChange:[actions]");
        sb.AppendLine("  textInput: id, placeholder?, value?, clearOnSubmit?, onSubmit:[actions] (uses event.text)");
        sb.AppendLine("  checklist: id, items:\"<stateListKey>\", emptyText?, onToggle:[actions], onRemove?:[actions]");
        sb.AppendLine("  list: id, items:\"<stateListKey>\", rowText, rightText?, emptyText?, onRemove?:[actions] (uses item / item.<field>)");
        sb.AppendLine("  sparkline: values:{\"expr\":\"source.src.series\"}, height(24..80), tone");
        sb.AppendLine("- tones: primary|muted|accent|success|warning|danger (supports literal or {\"expr\":\"...\"}).");
        sb.AppendLine("- Expressions {\"expr\":\"...\"}: ?:, ||, &&, == != < <= > >=, + - * / %, !, state.<k>, source.<id>.<f>, item.<f>, event.text, event.checked.");
        sb.AppendLine("- Functions: now(), formatTime(pattern,tzOffset?), formatDuration(sec), daysUntil(yyyy-MM-dd), daysSince(yyyy-MM-dd), elapsed(state.t), remaining(state.t), duration(state.t), isRunning(state.t), formatNumber(n,dec?), fixed(n,dec?), clamp(n,lo,hi), round(n), abs(n), min(a,b), max(a,b), length(x), string(x), countWhere(state.list,\"field\",val).");
        sb.AppendLine("- Actions (1..6/trigger): set(target,value), increment(target,by), toggle(target), cycleChoice(target,choices), randomPick(target,choices), appendItem(target,fields|value), toggleItem(target), removeItem(target), clearCompleted(target), timerStart(target), timerPause(target), timerToggle(target), timerReset(target), timerSet(target,seconds), refreshSource(source), copyText(text), openUrl(url).");
        sb.AppendLine();
        sb.AppendLine("EXAMPLE (8x8 Pomodoro):");
        sb.AppendLine("""{"schemaVersion":"magic-widget-v1","title":"番茄专注","icon":"timer","sizePreset":"8x8","accentColor":"#3D7FFF","capabilities":["clock"],"state":{"pomo":{"type":"timer","mode":"countdown","durationSeconds":1500},"done":{"type":"number","default":0}},"root":{"type":"vstack","gap":6,"align":"stretch","children":[{"type":"hstack","align":"spaceBetween","children":[{"type":"text","text":"番茄钟","role":"caption","tone":"muted"},{"type":"badge","text":{"expr":"state.done + \" 轮\""},"tone":"accent"}]},{"type":"vstack","grow":1,"align":"center","children":[{"type":"progressRing","size":64,"value":{"expr":"duration(state.pomo) - remaining(state.pomo)"},"max":{"expr":"duration(state.pomo)"},"tone":{"expr":"remaining(state.pomo) == 0 ? \"success\" : \"accent\""},"centerText":{"expr":"formatDuration(remaining(state.pomo))"}}]},{"type":"hstack","gap":6,"align":"center","children":[{"id":"btnToggle","type":"button","variant":"primary","label":{"expr":"isRunning(state.pomo) ? \"暂停\" : (remaining(state.pomo) == 0 ? \"再来一轮\" : \"开始\")"},"onClick":[{"op":"timerToggle","target":"pomo"}]},{"id":"btnReset","type":"iconButton","icon":"rotateccw","label":"重置","onClick":[{"op":"increment","target":"done","by":{"expr":"remaining(state.pomo) == 0 ? 1 : 0"}},{"op":"timerReset","target":"pomo"}]}]}]}}""");

        if (!string.IsNullOrWhiteSpace(existingManifestJson))
        {
            sb.AppendLine();
            sb.AppendLine("EXISTING WIDGET MANIFEST TO REFINE (preserve compatible state keys whenever possible):");
            sb.AppendLine(existingManifestJson.Length > 8000 ? existingManifestJson[..8000] : existingManifestJson);
        }

        sb.AppendLine();
        sb.AppendLine("USER REQUEST:");
        sb.AppendLine(userRequirement.Trim());
        return sb.ToString();
    }

    public static string BuildRepairPrompt(
        string userRequirement,
        MagicSize? requestedSize,
        string previousCandidateJson,
        IReadOnlyList<MagicIssue> issues,
        bool wrapInTransportObject)
    {
        var sb = new StringBuilder(3000);
        sb.AppendLine("Fix the magic-widget-v1 JSON below to resolve ALL validation errors. Output ONLY valid JSON.");
        if (wrapInTransportObject)
            sb.AppendLine("Return {\"manifestJson\":\"<escaped-fixed-json>\"}.");
        if (requestedSize.HasValue)
            sb.AppendLine($"MUST keep sizePreset: \"{requestedSize.Value.ToPresetString()}\".");

        sb.AppendLine();
        sb.AppendLine("VALIDATION ERRORS:");
        foreach (var issue in issues.Take(12))
        {
            sb.AppendLine($"- [{issue.Code}] {issue.Pointer}: {issue.Message}");
        }

        sb.AppendLine();
        sb.AppendLine("ORIGINAL USER REQUEST:");
        sb.AppendLine(userRequirement.Trim());

        sb.AppendLine();
        sb.AppendLine("PREVIOUS CANDIDATE JSON:");
        sb.AppendLine(previousCandidateJson.Length > 12_000 ? previousCandidateJson[..12_000] : previousCandidateJson);
        return sb.ToString();
    }
}
