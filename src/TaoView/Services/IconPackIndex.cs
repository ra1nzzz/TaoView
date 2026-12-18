using System.Collections.Frozen;
using System.Collections.Immutable;
using System.IO;
using System.Windows.Media.Imaging;
using TaoView.Models;
using TaoView.Native;

namespace TaoView.Services;

/// <summary>
/// Immutable compiled rule index for <see cref="IconPackService"/>.
/// Uses <see cref="FrozenDictionary{TKey,TValue}"/> for O(1) exact lookups,
/// a case-insensitive prefix trie preserving exact manifest rule ordering and
/// <c>ExcludeStandalonePwa</c> semantics, and pre-indexed enabled native-tool fallback maps.
/// </summary>
internal sealed class IconPackIndex
{
    private static readonly string DownloadsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static readonly string DocsDir =
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static readonly int MaxPinnedKindEnum = ComputeMaxPinnedKindEnum();

    internal sealed class CompiledRule
    {
        public required string IconFullPath { get; init; }
        public required bool ExcludeStandalonePwa { get; init; }
        public required int RuleOrder { get; init; }
    }

    private sealed class AumidTrieNode
    {
        public Dictionary<char, AumidTrieNode>? Children;
        public CompiledRule? BestAny;
        public CompiledRule? BestNonPwa;
    }

    internal sealed class AumidPrefixTrie
    {
        public static readonly AumidPrefixTrie Empty = new(null);

        private readonly AumidTrieNode? _root;

        private AumidPrefixTrie(AumidTrieNode? root) => _root = root;

        public bool IsEmpty => _root is null;

        public static AumidPrefixTrie Build(IReadOnlyList<(string Prefix, CompiledRule Rule)> entries)
        {
            if (entries.Count == 0) return Empty;

            var root = new AumidTrieNode();
            for (int i = 0; i < entries.Count; i++)
            {
                var (prefix, rule) = entries[i];
                if (string.IsNullOrEmpty(prefix)) continue;

                var node = root;
                for (int c = 0; c < prefix.Length; c++)
                {
                    char ch = char.ToUpperInvariant(prefix[c]);
                    node.Children ??= new Dictionary<char, AumidTrieNode>(4);
                    if (!node.Children.TryGetValue(ch, out var next))
                    {
                        next = new AumidTrieNode();
                        node.Children[ch] = next;
                    }
                    node = next;
                }

                if (!rule.ExcludeStandalonePwa)
                {
                    if (node.BestAny is null || rule.RuleOrder < node.BestAny.RuleOrder)
                        node.BestAny = rule;
                }
                else
                {
                    if (node.BestNonPwa is null || rule.RuleOrder < node.BestNonPwa.RuleOrder)
                        node.BestNonPwa = rule;
                }
            }

            return new AumidPrefixTrie(root);
        }

        public CompiledRule? Match(ReadOnlySpan<char> aumid, bool isStandaloneApp)
        {
            var node = _root;
            if (node is null || aumid.IsEmpty) return null;

            CompiledRule? best = null;
            int bestOrder = int.MaxValue;

            for (int i = 0; i < aumid.Length; i++)
            {
                if (node.Children is null) break;
                char ch = char.ToUpperInvariant(aumid[i]);
                if (!node.Children.TryGetValue(ch, out node))
                    break;

                if (node.BestAny is { } anyRule && anyRule.RuleOrder < bestOrder)
                {
                    best = anyRule;
                    bestOrder = anyRule.RuleOrder;
                }

                if (!isStandaloneApp && node.BestNonPwa is { } nonPwaRule && nonPwaRule.RuleOrder < bestOrder)
                {
                    best = nonPwaRule;
                    bestOrder = nonPwaRule.RuleOrder;
                }
            }

            return best;
        }
    }

    public InstalledExtensionInfo? ActivePackInfo { get; init; }
    public bool CompositeWithGlassTile { get; init; }
    public string? FallbackStyle { get; init; }
    public BitmapSource? FallbackFrameImage { get; init; }
    public string? FallbackFramePath { get; init; }

    public CompiledRule?[] ByKindEnum { get; init; } = Array.Empty<CompiledRule?>();
    public FrozenDictionary<string, CompiledRule> ByKind { get; init; } = FrozenDictionary<string, CompiledRule>.Empty;
    public FrozenDictionary<string, CompiledRule> ByUri { get; init; } = FrozenDictionary<string, CompiledRule>.Empty;
    public FrozenDictionary<string, CompiledRule> ByExe { get; init; } = FrozenDictionary<string, CompiledRule>.Empty;
    public FrozenDictionary<string, CompiledRule> ByExt { get; init; } = FrozenDictionary<string, CompiledRule>.Empty;
    public FrozenDictionary<string, CompiledRule> ByDisplayName { get; init; } = FrozenDictionary<string, CompiledRule>.Empty;
    public AumidPrefixTrie ByAumidPrefix { get; init; } = AumidPrefixTrie.Empty;

    public FrozenDictionary<string, string> ToolIconByExePath { get; init; } = FrozenDictionary<string, string>.Empty;
    public FrozenDictionary<string, string> ToolIconByExeName { get; init; } = FrozenDictionary<string, string>.Empty;

    public static IconPackIndex Empty { get; } = new();

    public bool HasActivePack => ActivePackInfo is not null;

    public static (FrozenDictionary<string, string> ByPath, FrozenDictionary<string, string> ByName) BuildToolIndex(
        ImmutableArray<InstalledExtensionInfo> installed)
    {
        if (installed.IsDefaultOrEmpty)
            return (FrozenDictionary<string, string>.Empty, FrozenDictionary<string, string>.Empty);

        Dictionary<string, string>? byPath = null;
        Dictionary<string, string>? byName = null;

        for (int i = 0; i < installed.Length; i++)
        {
            var ext = installed[i];
            if (!ext.IsEnabled ||
                !string.Equals(ext.Manifest.Kind, ExtensionKinds.NativeTool, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(ext.Manifest.IconPath) ||
                string.IsNullOrWhiteSpace(ext.ResolvedEntryPointPath))
            {
                continue;
            }

            if (!ExtensionManagerService.TryResolveContainedPath(ext.InstallDirectory, ext.Manifest.IconPath, out string fullIconPath) ||
                !File.Exists(fullIconPath))
            {
                continue;
            }

            byPath ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            byPath.TryAdd(ext.ResolvedEntryPointPath, fullIconPath);

            string toolExeName = Path.GetFileName(ext.ResolvedEntryPointPath);
            if (!string.IsNullOrEmpty(toolExeName))
            {
                byName ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                byName.TryAdd(toolExeName, fullIconPath);
            }
        }

        return (
            byPath is not null ? byPath.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase) : FrozenDictionary<string, string>.Empty,
            byName is not null ? byName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase) : FrozenDictionary<string, string>.Empty);
    }

    public static CompiledRule?[] BuildKindEnumTable(Dictionary<string, CompiledRule> byKind)
    {
        var table = new CompiledRule?[MaxPinnedKindEnum + 1];
        foreach (PinnedItemKind k in Enum.GetValues<PinnedItemKind>())
        {
            int idx = (int)k;
            if (idx >= 0 && idx < table.Length && byKind.TryGetValue(k.ToString(), out var rule))
            {
                table[idx] = rule;
            }
        }
        return table;
    }

    public bool TryResolveIconPath(IconPackLookupRequest request, out string? iconFullPath, out bool compositeWithGlassTile)
    {
        if (HasActivePack)
        {
            CompiledRule? matched = MatchPackRules(request);
            if (matched is not null)
            {
                iconFullPath = matched.IconFullPath;
                compositeWithGlassTile = CompositeWithGlassTile;
                return true;
            }
        }

        if (TryResolveToolIconPath(request, out string? toolPath))
        {
            iconFullPath = toolPath;
            compositeWithGlassTile = true;
            return true;
        }

        iconFullPath = null;
        compositeWithGlassTile = false;
        return false;
    }

    private CompiledRule? MatchPackRules(IconPackLookupRequest request)
    {
        CompiledRule? matched = null;

        // 1. Dynamic RecycleBin empty vs full probe
        if (request.Kind == PinnedItemKind.RecycleBin)
        {
            var rb = DiskCleaner.QueryRecycleBin();
            string rbKey = rb.Available && rb.ItemCount == 0 ? "RecycleBinEmpty" : "RecycleBinFull";
            if (!ByKind.TryGetValue(rbKey, out matched))
                ByKind.TryGetValue("RecycleBin", out matched);
        }

        // 2. Explicit Kind match (O(1) array index, zero enum.ToString allocation)
        if (matched is null && request.Kind.HasValue)
        {
            int kindIdx = (int)request.Kind.Value;
            if ((uint)kindIdx < (uint)ByKindEnum.Length)
                matched = ByKindEnum[kindIdx];
        }

        // 3. URI match
        if (matched is null && !string.IsNullOrWhiteSpace(request.Uri))
        {
            string trimmedUri = TrimIfNeeded(request.Uri);
            if (trimmedUri.Equals("shell:RecycleBinFolder", StringComparison.OrdinalIgnoreCase))
            {
                var rb = DiskCleaner.QueryRecycleBin();
                string rbKey = rb.Available && rb.ItemCount == 0 ? "RecycleBinEmpty" : "RecycleBinFull";
                ByKind.TryGetValue(rbKey, out matched);
            }
            if (matched is null && ByUri.Count > 0)
                ByUri.TryGetValue(trimmedUri, out matched);
        }

        // 4. AUMID prefix match via case-insensitive Trie (O(len), preserves exact manifest rule order)
        if (matched is null && !ByAumidPrefix.IsEmpty && !string.IsNullOrWhiteSpace(request.AppUserModelId))
        {
            matched = ByAumidPrefix.Match(request.AppUserModelId.AsSpan().Trim(), request.IsStandaloneApp);
        }

        // 5. Exe file name match
        if (matched is null && ByExe.Count > 0 && !string.IsNullOrWhiteSpace(request.ExePath))
        {
            string exeName = ExtractFileName(TrimIfNeeded(request.ExePath));
            if (exeName.Length > 0 &&
                ByExe.TryGetValue(exeName, out var exeRule) &&
                (!exeRule.ExcludeStandalonePwa || !request.IsStandaloneApp))
            {
                matched = exeRule;
            }
        }

        // 6. Display name match
        if (matched is null && ByDisplayName.Count > 0 && !string.IsNullOrWhiteSpace(request.DisplayName) && !request.IsStandaloneApp)
        {
            bool eligibleForDisplayMatch = request.IsDirectory ||
                string.IsNullOrWhiteSpace(request.Extension) ||
                request.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                request.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                request.Extension.Equals(".url", StringComparison.OrdinalIgnoreCase);
            if (eligibleForDisplayMatch)
            {
                ByDisplayName.TryGetValue(TrimIfNeeded(request.DisplayName), out matched);
            }
        }

        // 7. Directory or special Desktop/User folders
        if (matched is null && request.IsDirectory)
        {
            if (!string.IsNullOrWhiteSpace(request.Uri))
            {
                ReadOnlySpan<char> normDir = request.Uri.AsSpan().Trim()
                    .TrimEnd(Path.DirectorySeparatorChar).TrimEnd(Path.AltDirectorySeparatorChar);
                if (normDir.Equals(DownloadsDir.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    ByKind.TryGetValue("DownloadsFolder", out matched);
                else if (normDir.Equals(DocsDir.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    ByKind.TryGetValue("DocumentsFolder", out matched);
            }
            if (matched is null) ByKind.TryGetValue("Directory", out matched);
            if (matched is null) ByKind.TryGetValue("Folder", out matched);
        }

        // 8. File extension match
        if (matched is null && ByExt.Count > 0 && !request.IsDirectory && !string.IsNullOrWhiteSpace(request.Extension))
        {
            string ext = TrimIfNeeded(request.Extension);
            if (ext[0] != '.') ext = "." + ext;
            ByExt.TryGetValue(ext, out matched);
        }

        return matched;
    }

    private bool TryResolveToolIconPath(IconPackLookupRequest request, out string? iconPath)
    {
        iconPath = null;
        if (ToolIconByExePath.Count == 0 && ToolIconByExeName.Count == 0)
            return false;
        if (string.IsNullOrWhiteSpace(request.ExePath))
            return false;

        string reqExePath = TrimIfNeeded(request.ExePath);
        if (ToolIconByExePath.TryGetValue(reqExePath, out iconPath))
            return true;

        string reqExeName = ExtractFileName(reqExePath);
        if (reqExeName.Length > 0 && ToolIconByExeName.TryGetValue(reqExeName, out iconPath))
            return true;

        return false;
    }

    private static string TrimIfNeeded(string value)
    {
        if (value.Length == 0) return value;
        if (!char.IsWhiteSpace(value[0]) && !char.IsWhiteSpace(value[^1]))
            return value;
        return value.Trim();
    }

    private static string ExtractFileName(string path)
    {
        int slash = path.LastIndexOfAny(new[] { '\\', '/' });
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    private static int ComputeMaxPinnedKindEnum()
    {
        int max = 0;
        foreach (PinnedItemKind k in Enum.GetValues<PinnedItemKind>())
        {
            if ((int)k > max) max = (int)k;
        }
        return max;
    }
}
