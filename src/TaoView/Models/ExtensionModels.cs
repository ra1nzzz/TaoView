using System.Text.Json.Serialization;
using System.Windows.Media;

namespace TaoView.Models;

public static class ExtensionKinds
{
    public const string IconPack = "icon-pack";
    public const string NativeTool = "native-tool";
}

public static class ExtensionCapabilities
{
    public const string IconPack = "icon-pack";
    public const string FileManager = "file-manager";
    public const string TaskManager = "task-manager";
}

public sealed class ExtensionManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = ExtensionKinds.IconPack;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public string Author { get; set; } = string.Empty;
    public string RepositoryUrl { get; set; } = string.Empty;
    public string License { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string MinAppVersion { get; set; } = "2.4.14";
    public string Arch { get; set; } = "any";
    public List<string> Capabilities { get; set; } = new();
    public string? IconPackManifestPath { get; set; }
    public string? EntryPoint { get; set; }
    public List<string> DefaultArgs { get; set; } = new();
}

public sealed class IconPackManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public string Author { get; set; } = string.Empty;
    public bool CompositeWithGlassTile { get; set; } = true;
    public List<string> PreviewIcons { get; set; } = new();
    public List<IconPackRule> Rules { get; set; } = new();
}

public sealed class IconPackRule
{
    public string IconFile { get; set; } = string.Empty;
    public List<string> Kinds { get; set; } = new();
    public List<string> Uris { get; set; } = new();
    public List<string> ExeNames { get; set; } = new();
    public List<string> AumidPrefixes { get; set; } = new();
    public List<string> Extensions { get; set; } = new();
    public List<string> DisplayNames { get; set; } = new();
    public bool ExcludeStandalonePwa { get; set; }
}

public sealed class ExtensionCatalogDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string UpdatedAtUtc { get; set; } = string.Empty;
    public List<ExtensionCatalogItem> Extensions { get; set; } = new();
}

public sealed class ExtensionCatalogItem
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = ExtensionKinds.IconPack;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public string Author { get; set; } = string.Empty;
    public string RepositoryUrl { get; set; } = string.Empty;
    public string License { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string MinAppVersion { get; set; } = "2.4.14";
    public string Arch { get; set; } = "any";
    public List<string> Capabilities { get; set; } = new();
    public string AssetName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public int IconCount { get; set; }
    public string SourceRepository { get; set; } = string.Empty;
    public string AssetPattern { get; set; } = string.Empty;
    public string InstallFormat { get; set; } = "zip";
    public string TargetExecutableName { get; set; } = string.Empty;

    [JsonIgnore]
    public string? DownloadUrl { get; set; }
    [JsonIgnore]
    public string? ApiAssetPath { get; set; }
}

public sealed class InstalledExtensionInfo
{
    public required ExtensionManifest Manifest { get; init; }
    public required string InstallDirectory { get; init; }
    public required bool IsEnabled { get; init; }
    public string? ResolvedEntryPointPath { get; init; }
    public int IconCount { get; init; }
    public long DiskSizeBytes { get; init; }
}

public enum ExtensionOperationState
{
    Idle,
    RefreshingCatalog,
    Downloading,
    Verifying,
    Installing,
    Ready,
    Error
}

public sealed record ExtensionStatusSnapshot(
    ExtensionOperationState State,
    string StatusMessage = "",
    double Progress = 0.0,
    string? ActiveExtensionId = null,
    string? RouteDisplayName = null,
    DateTimeOffset? UpdatedAtUtc = null);

public sealed record ExtensionOperationResult(
    bool Succeeded,
    string Message,
    InstalledExtensionInfo? Extension = null);

public sealed record IconPackLookupRequest(
    PinnedItemKind? Kind = null,
    string? Uri = null,
    string? ExePath = null,
    string? AppUserModelId = null,
    string? Extension = null,
    string? DisplayName = null,
    bool IsDirectory = false,
    bool IsStandaloneApp = false);

public sealed record IconPackResolvedIcon(
    ImageSource Image,
    bool CompositeWithGlassTile);
