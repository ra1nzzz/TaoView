using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using TaoView.Models;
using TaoView.Models.Wallpaper;

namespace TaoView.Services.Wallpaper;

public interface IParallaxWallpaperService
{
    bool UpdateLayerAdjustment(string id, int layerIndex, double scale, double offsetX, double offsetY);
    string LibraryDirectory { get; }
    ImmutableArray<ParallaxWallpaperInfo> Entries { get; }
    event Action<ImmutableArray<ParallaxWallpaperInfo>>? EntriesChanged;

    void Reload();
    ParallaxWallpaperInfo? Find(string? id);
    string AllocateWallpaperDirectory();
    /// <summary>Registers a freshly crafted wallpaper directory into the library (writes meta.json + preview).</summary>
    ParallaxWallpaperInfo? Register(string dir, ParallaxWallpaperMeta meta);
    bool Delete(string id);
    ParallaxScene? LoadScene(string id);
    string GetWallpaperDirectory(string id);
    /// <summary>Applies a library wallpaper as the active desktop wallpaper (flips config preset + id atomically).</summary>
    bool Apply(string id);
}

/// <summary>
/// Library manager for crafted 2.5D parallax wallpapers.
/// Layout: {DataDirectory}/ParallaxWallpapers/{id}/ with meta.json, scene.json, original.png, layers/L1..LN.png, preview.png.
/// JSON IO is atomic (tmp + replace) mirroring MagicStore conventions.
/// </summary>
public sealed class ParallaxWallpaperService : IParallaxWallpaperService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IConfigService _config;
    private readonly object _lock = new();
    private ImmutableArray<ParallaxWallpaperInfo> _entries = ImmutableArray<ParallaxWallpaperInfo>.Empty;

    public string LibraryDirectory { get; }
    public ImmutableArray<ParallaxWallpaperInfo> Entries => _entries;
    public event Action<ImmutableArray<ParallaxWallpaperInfo>>? EntriesChanged;

    public ParallaxWallpaperService(IConfigService config)
    {
        _config = config;
        LibraryDirectory = Path.Combine(config.DataDirectory, "ParallaxWallpapers");
        Directory.CreateDirectory(LibraryDirectory);
        Reload();
    }

    public void Reload()
    {
        var list = new List<ParallaxWallpaperInfo>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(LibraryDirectory))
            {
                var meta = ReadMeta(dir);
                if (meta == null) continue;
                string scenePath = Path.Combine(dir, "scene.json");
                if (!File.Exists(scenePath)) continue;
                string preview = Path.Combine(dir, "preview.png");
                list.Add(new ParallaxWallpaperInfo(
                    Id: meta.Id,
                    Title: meta.Title,
                    Prompt: meta.Prompt,
                    SourceKind: meta.SourceKind,
                    CreatedUtc: meta.CreatedUtc,
                    Width: meta.Width,
                    Height: meta.Height,
                    LayerCount: meta.LayerCount,
                    DirectoryPath: dir,
                    PreviewImagePath: File.Exists(preview) ? preview : null));
            }
        }
        catch { }

        var sorted = list.OrderByDescending(e => e.CreatedUtc).ToImmutableArray();
        lock (_lock)
        {
            _entries = sorted;
        }
        EntriesChanged?.Invoke(sorted);
    }

    public ParallaxWallpaperInfo? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public string AllocateWallpaperDirectory()
    {
        string id = "wp-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        string dir = Path.Combine(LibraryDirectory, id);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "layers"));
        return dir;
    }

    public ParallaxWallpaperInfo? Register(string dir, ParallaxWallpaperMeta meta)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(meta.Id))
            {
                meta.Id = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar));
            }
            WriteJsonAtomic(Path.Combine(dir, "meta.json"), meta);
            Reload();
            return Find(meta.Id);
        }
        catch
        {
            return null;
        }
    }

    public bool Delete(string id)
    {
        var entry = Find(id);
        if (entry == null) return false;
        try
        {
            // If the deleted wallpaper is active, fall back to Orbit Wave atomically.
            if (string.Equals(_config.Current.Wallpaper.ParallaxWallpaperId, id, StringComparison.OrdinalIgnoreCase)
                && _config.Current.Wallpaper.PresetId == WallpaperPresets.Parallax)
            {
                _config.Update(cfg =>
                {
                    cfg.Wallpaper.PresetId = WallpaperPresets.OrbitWave;
                    cfg.Wallpaper.ParallaxWallpaperId = null;
                });
            }
            Directory.Delete(entry.DirectoryPath, recursive: true);
            Reload();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Persists user per-layer tuning (scale / offsets) into scene.json. The live wallpaper
    /// host picks up the change automatically via the scene-file timestamp in its cache key.
    /// </summary>
    public bool UpdateLayerAdjustment(string id, int layerIndex, double scale, double offsetX, double offsetY)
    {
        try
        {
            var entry = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return false;
            string scenePath = Path.Combine(entry.DirectoryPath, "scene.json");
            if (!File.Exists(scenePath)) return false;
            var scene = JsonSerializer.Deserialize<ParallaxScene>(File.ReadAllText(scenePath), JsonOptions);
            if (scene == null || layerIndex < 0 || layerIndex >= scene.Layers.Count) return false;
            var layer = scene.Layers[layerIndex];
            layer.UserScale = scale;
            layer.UserOffsetX = offsetX;
            layer.UserOffsetY = offsetY;
            string tmp = scenePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(scene, JsonOptions));
            File.Copy(tmp, scenePath, overwrite: true);
            File.Delete(tmp);
            return true;
        }
        catch (Exception ex)
        {
            TaoLog.Warn("parallaxlib", $"update layer adjustment failed: {ex.Message}");
            return false;
        }
    }

    public ParallaxScene? LoadScene(string id)
    {
        var entry = Find(id);
        if (entry == null) return null;
        try
        {
            string json = File.ReadAllText(Path.Combine(entry.DirectoryPath, "scene.json"));
            var scene = JsonSerializer.Deserialize<ParallaxScene>(json, JsonOptions);
            if (scene == null || scene.Layers.Count == 0) return null;
            return scene;
        }
        catch
        {
            return null;
        }
    }

    public string GetWallpaperDirectory(string id)
    {
        var entry = Find(id);
        return entry?.DirectoryPath ?? Path.Combine(LibraryDirectory, id);
    }

    public bool Apply(string id)
    {
        var entry = Find(id);
        if (entry == null) return false;
        try
        {
            _config.Update(cfg =>
            {
                cfg.Wallpaper.Enabled = true;
                cfg.Wallpaper.PresetId = WallpaperPresets.Parallax;
                cfg.Wallpaper.ParallaxWallpaperId = entry.Id;
                // Parallax is inherently mouse-reactive; ensure the cursor channel is on.
                cfg.Wallpaper.InteractiveMouse = true;
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ParallaxWallpaperMeta? ReadMeta(string dir)
    {
        try
        {
            string path = Path.Combine(dir, "meta.json");
            if (!File.Exists(path)) return null;
            var meta = JsonSerializer.Deserialize<ParallaxWallpaperMeta>(File.ReadAllText(path), JsonOptions);
            if (meta == null || string.IsNullOrWhiteSpace(meta.Id)) return null;
            return meta;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteJsonAtomic(string path, object payload)
    {
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        if (File.Exists(path)) File.Delete(path);
        File.Move(tmp, path);
    }
}
