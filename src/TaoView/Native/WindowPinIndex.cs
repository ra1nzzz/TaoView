using System.IO;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Indexed O(1) expected-time pinned-application matcher that reproduces the exact first-match
/// precedence of <see cref="WindowIdentityHelper.IsPinnedAppMatch"/> across Windows Settings,
/// exact AUMIDs, Chromium --app-id= shortcuts, and Win32 executable paths/process names.
/// </summary>
internal sealed class WindowPinIndex
{
    private readonly struct AppIdEntry
    {
        public readonly int PinIndex;
        public readonly bool HasPinAumid;

        public AppIdEntry(int pinIndex, bool hasPinAumid)
        {
            PinIndex = pinIndex;
            HasPinAumid = hasPinAumid;
        }
    }

    private readonly IReadOnlyList<PinnedAppItem> _pins;
    private readonly int _windowsSettingsIndex;
    private readonly Dictionary<string, int>? _byAumid;
    private readonly Dictionary<string, List<AppIdEntry>>? _byAppId;
    private readonly Dictionary<string, int>? _byExePath;
    private readonly Dictionary<string, int>? _byProcessName;

    public int Count => _pins.Count;

    private WindowPinIndex(
        IReadOnlyList<PinnedAppItem> pins,
        int windowsSettingsIndex,
        Dictionary<string, int>? byAumid,
        Dictionary<string, List<AppIdEntry>>? byAppId,
        Dictionary<string, int>? byExePath,
        Dictionary<string, int>? byProcessName)
    {
        _pins = pins;
        _windowsSettingsIndex = windowsSettingsIndex;
        _byAumid = byAumid;
        _byAppId = byAppId;
        _byExePath = byExePath;
        _byProcessName = byProcessName;
    }

    public static WindowPinIndex Empty { get; } = new(
        Array.Empty<PinnedAppItem>(),
        int.MaxValue,
        null,
        null,
        null,
        null);

    public static WindowPinIndex Build(IReadOnlyList<PinnedAppItem>? pinnedApps)
    {
        if (pinnedApps is null || pinnedApps.Count == 0)
            return Empty;

        int winSettingsIdx = int.MaxValue;
        Dictionary<string, int>? byAumid = null;
        Dictionary<string, List<AppIdEntry>>? byAppId = null;
        Dictionary<string, int>? byExePath = null;
        Dictionary<string, int>? byProcName = null;

        for (int i = 0; i < pinnedApps.Count; i++)
        {
            var pin = pinnedApps[i];
            if (pin is null) continue;

            if (pin.Kind == PinnedItemKind.WindowsSettings)
            {
                if (i < winSettingsIdx) winSettingsIdx = i;
                continue;
            }

            if (pin.Kind != PinnedItemKind.App)
                continue;

            string? pinAumid = WindowIdentityHelper.GetEffectivePinAumid(pin);
            bool hasPinAumid = !string.IsNullOrEmpty(pinAumid);
            if (hasPinAumid)
            {
                byAumid ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                byAumid.TryAdd(pinAumid!, i);
            }

            string? pinAppId = WindowIdentityHelper.ExtractChromiumAppId(pin.Arguments);
            bool hasPinAppId = !string.IsNullOrEmpty(pinAppId);
            if (hasPinAppId)
            {
                byAppId ??= new Dictionary<string, List<AppIdEntry>>(StringComparer.OrdinalIgnoreCase);
                if (!byAppId.TryGetValue(pinAppId!, out var list))
                {
                    list = new List<AppIdEntry>(2);
                    byAppId[pinAppId!] = list;
                }
                list.Add(new AppIdEntry(i, hasPinAumid));
            }

            // Standard Win32 pins only match non-standalone windows when neither pinAumid nor pinAppId is set
            if (!hasPinAumid && !hasPinAppId && !string.IsNullOrWhiteSpace(pin.ExecutablePath))
            {
                byExePath ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                byExePath.TryAdd(pin.ExecutablePath, i);

                string exeName = Path.GetFileNameWithoutExtension(pin.ExecutablePath);
                if (!string.IsNullOrEmpty(exeName))
                {
                    byProcName ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    byProcName.TryAdd(exeName, i);
                }
            }
        }

        return new WindowPinIndex(pinnedApps, winSettingsIdx, byAumid, byAppId, byExePath, byProcName);
    }

    public string? FindFirstMatchingPinId(
        string processName,
        string executablePath,
        string? appUserModelId,
        string? relaunchCommand,
        bool isStandaloneApp)
    {
        var pin = FindFirstMatchingPin(processName, executablePath, appUserModelId, relaunchCommand, isStandaloneApp);
        return pin?.Id;
    }

    public PinnedAppItem? FindFirstMatchingPin(WindowItem win)
    {
        if (win is null) return null;
        return FindFirstMatchingPin(
            win.ProcessName,
            win.ExecutablePath,
            win.AppUserModelId,
            win.RelaunchCommand,
            win.IsStandaloneApp);
    }

    public PinnedAppItem? FindFirstMatchingPin(
        string processName,
        string executablePath,
        string? appUserModelId,
        string? relaunchCommand,
        bool isStandaloneApp)
    {
        if (_pins.Count == 0) return null;

        int bestIdx = int.MaxValue;

        if (_windowsSettingsIndex < bestIdx &&
            string.Equals(processName, "SystemSettings", StringComparison.OrdinalIgnoreCase))
        {
            bestIdx = _windowsSettingsIndex;
        }

        bool hasWinAumid = !string.IsNullOrEmpty(appUserModelId);
        if (hasWinAumid && _byAumid is not null &&
            _byAumid.TryGetValue(appUserModelId!, out int aumidIdx) &&
            aumidIdx < bestIdx)
        {
            bestIdx = aumidIdx;
        }

        bool hasWinAppId = WindowIdentityHelper.TryExtractChromiumAppIdSpan(
            relaunchCommand.AsSpan(), out ReadOnlySpan<char> winAppIdSpan);
        if (hasWinAppId && _byAppId is not null)
        {
            string winAppId = new string(winAppIdSpan);
            if (_byAppId.TryGetValue(winAppId, out var appIdEntries))
            {
                for (int i = 0; i < appIdEntries.Count; i++)
                {
                    var entry = appIdEntries[i];
                    if (entry.PinIndex >= bestIdx) break;
                    // If both pin and window have AUMIDs, Rule 1 already decided equality/inequality.
                    if (hasWinAumid && entry.HasPinAumid) continue;
                    bestIdx = entry.PinIndex;
                    break;
                }
            }
        }

        if (!isStandaloneApp && !hasWinAppId)
        {
            if (_byExePath is not null &&
                !string.IsNullOrEmpty(executablePath) &&
                _byExePath.TryGetValue(executablePath, out int exeIdx) &&
                exeIdx < bestIdx)
            {
                bestIdx = exeIdx;
            }

            if (_byProcessName is not null &&
                !string.IsNullOrEmpty(processName) &&
                _byProcessName.TryGetValue(processName, out int procIdx) &&
                procIdx < bestIdx)
            {
                bestIdx = procIdx;
            }
        }

        return bestIdx < _pins.Count ? _pins[bestIdx] : null;
    }
}
