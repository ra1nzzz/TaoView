namespace TaoView.Models;

public sealed class MagicWidgetsSettings
{
    /// <summary>
    /// "auto" | "agy" | "codex" | "claude" | "gemini" | "opencode" | "kimi"
    /// </summary>
    public string PreferredProvider { get; set; } = "auto";
    public List<string> DisabledProviders { get; set; } = new();
}
