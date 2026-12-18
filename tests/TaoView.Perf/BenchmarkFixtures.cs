using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TaoView.Controls;
using TaoView.Models;
using TaoView.Models.Wallpaper;
using TaoView.Services;
using TaoView.Services.Magic;

namespace TaoView.Perf;

internal static class BenchmarkFixtures
{
    public static TaoViewConfig CreateLargeConfig(int seed, int pinCount = 100, int cardCount = 64, int gridPosCount = 1000)
    {
        var rng = new Random(seed);
        var cfg = DefaultConfigFactory.CreateDefault();

        cfg.Dock.PinnedApps = new List<PinnedAppItem>(pinCount);
        cfg.Dock.PinnedApps.Add(new PinnedAppItem
        {
            Id = "pin-win-settings",
            Name = "Windows Settings",
            ExecutablePath = "ms-settings:",
            Kind = PinnedItemKind.WindowsSettings
        });

        for (int i = 1; i < pinCount; i++)
        {
            int mod = i % 5;
            if (mod == 0)
            {
                cfg.Dock.PinnedApps.Add(new PinnedAppItem
                {
                    Id = $"pin-pwa-{i}",
                    Name = $"WebApp {i}",
                    ExecutablePath = $@"shell:AppsFolder\app.pwa{i}_x86!App",
                    AppUserModelId = $"app.pwa{i}_x86!App",
                    Kind = PinnedItemKind.App
                });
            }
            else if (mod == 1)
            {
                cfg.Dock.PinnedApps.Add(new PinnedAppItem
                {
                    Id = $"pin-crx-{i}",
                    Name = $"CrxApp {i}",
                    ExecutablePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge_proxy.exe",
                    Arguments = $"--profile-directory=Default --app-id=crxappid{i:D6}",
                    Kind = PinnedItemKind.App
                });
            }
            else
            {
                cfg.Dock.PinnedApps.Add(new PinnedAppItem
                {
                    Id = $"pin-app-{i}",
                    Name = $"App {i}",
                    ExecutablePath = $@"C:\Apps\Suite{i % 10}\app{i}.exe",
                    Kind = PinnedItemKind.App
                });
            }
        }

        cfg.Widgets.Cards = new List<DesktopCardConfig>(cardCount);
        for (int i = 0; i < cardCount; i++)
        {
            cfg.Widgets.Cards.Add(new DesktopCardConfig
            {
                Id = $"card-{i:D3}",
                Type = i < 6 ? WidgetCardType.WeatherClock : WidgetCardType.MagicWidget,
                Enabled = i % 2 == 0,
                PageId = i / 16,
                Col = -19 - (i % 2) * 20,
                Row = (i % 8) * 10,
                SpanCols = 19,
                SpanRows = 9,
                Width = 304,
                Height = 144,
                Opacity = 0.80,
                MagicWidgetId = i >= 6 ? DeterministicGuid(seed, 1000 + i).ToString("N") : null
            });
        }

        cfg.DesktopZones.Zones = CreateZones(32);
        cfg.DesktopZones.IconGridPositions = new Dictionary<string, DesktopIconGridPosition>(gridPosCount, StringComparer.OrdinalIgnoreCase);
        cfg.DesktopZones.ItemZoneAssignments = new Dictionary<string, string>(gridPosCount, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < gridPosCount; i++)
        {
            string p = $@"C:\Users\Bench\Desktop\Item_{i:D4}.lnk";
            cfg.DesktopZones.IconGridPositions[p] = new DesktopIconGridPosition
            {
                PageId = i / 35,
                Col = (i % 7) * 5,
                Row = ((i / 7) % 5) * 6
            };
            cfg.DesktopZones.ItemZoneAssignments[p] = $"zone-{rng.Next(32):D2}";
        }

        for (int c = 0; c < 4; c++)
        {
            var fc = new DesktopFileCardConfig
            {
                Id = $"fcard-{c}",
                Title = $"Folder Card {c}",
                PageId = 0,
                Col = 20 + c * 10,
                Row = 30
            };
            for (int f = 0; f < 10; f++)
            {
                fc.FilePaths.Add($@"C:\Users\Bench\Desktop\CardFile_{c}_{f}.pdf");
            }
            cfg.DesktopZones.FileCards.Add(fc);
        }

        cfg.NotesSync.Enabled = true;
        cfg.NotesSync.Repository = "bench/notes-private";
        cfg.NotesSync.LastSyncUtc = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        cfg.NotesSync.LastSyncMessage = "Synced cleanly";
        return cfg;
    }

    public static List<DesktopZoneConfig> CreateZones(int zoneCount)
    {
        var cats = new[]
        {
            DesktopItemCategory.App,
            DesktopItemCategory.Document,
            DesktopItemCategory.Folder,
            DesktopItemCategory.Media,
            DesktopItemCategory.Other
        };
        var zones = new List<DesktopZoneConfig>(zoneCount);
        for (int i = 0; i < zoneCount; i++)
        {
            zones.Add(new DesktopZoneConfig
            {
                Id = $"zone-{i:D2}",
                Title = $"Zone {i:D2}",
                DefaultCategory = cats[i % cats.Length],
                X = 100 + (i % 4) * 320,
                Y = 60 + (i / 4) * 200
            });
        }
        return zones;
    }

    public static (List<WindowItem> Windows, List<PinnedAppItem> Pins) CreateWindowsAndPins(
        int seed,
        int windowCount,
        int pinCount)
    {
        var rng = new Random(seed + windowCount * 31 + pinCount);
        var pins = new List<PinnedAppItem>(pinCount);
        pins.Add(new PinnedAppItem
        {
            Id = "pin-settings",
            Name = "Windows Settings",
            ExecutablePath = "ms-settings:",
            Kind = PinnedItemKind.WindowsSettings
        });

        for (int i = 1; i < pinCount; i++)
        {
            int kindMod = i % 4;
            if (kindMod == 0)
            {
                pins.Add(new PinnedAppItem
                {
                    Id = $"pin-aumid-{i}",
                    Name = $"PWA {i}",
                    ExecutablePath = $@"shell:AppsFolder\Contoso.WebApp{i}_abc!App",
                    AppUserModelId = $"Contoso.WebApp{i}_abc!App",
                    Kind = PinnedItemKind.App
                });
            }
            else if (kindMod == 1)
            {
                pins.Add(new PinnedAppItem
                {
                    Id = $"pin-crx-{i}",
                    Name = $"Crx {i}",
                    ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome_proxy.exe",
                    Arguments = $"--app-id=crxpin{i:D5}",
                    Kind = PinnedItemKind.App
                });
            }
            else
            {
                pins.Add(new PinnedAppItem
                {
                    Id = $"pin-exe-{i}",
                    Name = $"App {i}",
                    ExecutablePath = $@"C:\Program Files\Vendor{i % 12}\tool{i}.exe",
                    Kind = PinnedItemKind.App
                });
            }
        }

        var windows = new List<WindowItem>(windowCount);
        for (int w = 0; w < windowCount; w++)
        {
            bool shouldMatch = w % 3 != 0 && pinCount > 1;
            int pIdx = shouldMatch ? rng.Next(pinCount) : -1;
            string procName;
            string exePath;
            string? aumid = null;
            string? relaunch = null;
            bool standalone = false;
            string? pinnedId = null;

            if (pIdx == 0)
            {
                procName = "SystemSettings";
                exePath = @"C:\Windows\ImmersiveControlPanel\SystemSettings.exe";
                pinnedId = pins[0].Id;
            }
            else if (pIdx > 0)
            {
                var p = pins[pIdx];
                pinnedId = p.Id;
                if (!string.IsNullOrEmpty(p.AppUserModelId))
                {
                    procName = "msedge";
                    exePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
                    aumid = p.AppUserModelId;
                    standalone = true;
                }
                else if (!string.IsNullOrEmpty(p.Arguments))
                {
                    procName = "chrome_proxy";
                    exePath = p.ExecutablePath;
                    relaunch = $"\"{p.ExecutablePath}\" {p.Arguments}";
                    standalone = true;
                }
                else
                {
                    procName = Path.GetFileNameWithoutExtension(p.ExecutablePath);
                    exePath = p.ExecutablePath;
                }
            }
            else
            {
                procName = $"unpinned_{w % 40}";
                exePath = $@"D:\Tools\Unpinned\{procName}.exe";
            }

            windows.Add(new WindowItem
            {
                Hwnd = (nint)(0x10000 + w * 16),
                ProcessId = 2000 + w,
                Title = $"Window Title #{w:D4} - Workspace Document",
                ProcessName = procName,
                ExecutablePath = exePath,
                AppUserModelId = aumid,
                AppDisplayName = $"Display {procName}",
                RelaunchCommand = relaunch,
                IsStandaloneApp = standalone,
                AppGroupKey = standalone && aumid is not null ? "aumid:" + aumid : "exe:" + procName + ".exe",
                IsActive = w == 0,
                IsMinimized = w % 7 == 0,
                IsMaximized = w % 5 == 0,
                IsPinned = pinnedId is not null,
                PinnedId = pinnedId
            });
        }

        return (windows, pins);
    }

    public static (List<DesktopFileItem> Items, DesktopZonesSettings Settings) CreateDesktopItemsAndSettings(
        int seed,
        int fileCount,
        int zoneCount)
    {
        var rng = new Random(seed + fileCount);
        var settings = new DesktopZonesSettings
        {
            SortMode = DesktopSortMode.Default,
            Zones = CreateZones(zoneCount)
        };
        var cats = new[]
        {
            DesktopItemCategory.App,
            DesktopItemCategory.Document,
            DesktopItemCategory.Folder,
            DesktopItemCategory.Media,
            DesktopItemCategory.Other
        };
        var exts = new[] { ".lnk", ".pdf", "", ".png", ".bin" };
        var baseTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var items = new List<DesktopFileItem>(fileCount);

        for (int i = 0; i < fileCount; i++)
        {
            int cIdx = i % cats.Length;
            string ext = exts[cIdx];
            string name = cIdx == 2 ? $"Folder_{i:D4}" : $"DesktopItem_{i:D4}{ext}";
            string fullPath = $@"C:\Users\Bench\Desktop\{name}";
            bool pinnedGrid = i < fileCount / 4;
            int col = pinnedGrid ? (i % 8) * 5 : -1;
            int row = pinnedGrid ? (i / 8) * 6 : -1;
            if (pinnedGrid)
            {
                settings.IconGridPositions[fullPath] = new DesktopIconGridPosition { PageId = 0, Col = col, Row = row };
            }
            string zoneId = $"zone-{i % zoneCount:D2}";
            settings.ItemZoneAssignments[fullPath] = zoneId;

            items.Add(new DesktopFileItem
            {
                FullPath = fullPath,
                Name = name,
                DisplayName = Path.GetFileNameWithoutExtension(name),
                Extension = ext,
                IsDirectory = cIdx == 2,
                Category = cats[cIdx],
                ZoneId = zoneId,
                GridCol = col,
                GridRow = row,
                LastModified = baseTime.AddMinutes(-rng.Next(100_000))
            });
        }

        return (items, settings);
    }

    public static BitmapSource CreateSyntheticIconBitmap(int seed, int size, bool hardSquare)
    {
        var rng = new Random(seed + size * 17 + (hardSquare ? 1 : 0));
        int stride = size * 4;
        byte[] pixels = new byte[stride * size];
        int margin = hardSquare ? size / 12 : size / 6;
        double cx = size * 0.5;
        double cy = size * 0.5;
        double radius = (size * 0.5) - margin;
        byte baseR = (byte)(80 + rng.Next(150));
        byte baseG = (byte)(80 + rng.Next(150));
        byte baseB = (byte)(120 + rng.Next(130));

        for (int y = 0; y < size; y++)
        {
            int row = y * stride;
            for (int x = 0; x < size; x++)
            {
                bool inside;
                byte alpha;
                if (hardSquare)
                {
                    inside = x >= margin && x < size - margin && y >= margin && y < size - margin;
                    alpha = inside ? (byte)255 : (byte)0;
                }
                else
                {
                    double dx = x - cx;
                    double dy = y - cy;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    double cov = Math.Clamp(radius - dist + 0.5, 0.0, 1.0);
                    inside = cov > 0.0;
                    alpha = (byte)Math.Round(cov * 255.0);
                }

                if (!inside) continue;
                int idx = row + x * 4;
                pixels[idx] = (byte)Math.Clamp(baseB + ((x + y) & 31) - 16, 0, 255);
                pixels[idx + 1] = (byte)Math.Clamp(baseG + ((x ^ y) & 31) - 16, 0, 255);
                pixels[idx + 2] = (byte)Math.Clamp(baseR + (y * 40 / size), 0, 255);
                pixels[idx + 3] = alpha;
            }
        }

        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    public static void SaveBitmapAsPng(BitmapSource bitmap, string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
    }

    public static ParallaxLayerPixels CreateParallaxLayerPixels(
        int seed,
        int width,
        int height,
        bool isOpaquePlate,
        double alphaCoverage,
        double z,
        ParallaxLayerMotion? motion = null)
    {
        uint[] pixels = new uint[width * height];
        uint state = (uint)(seed ^ (width * 73856093) ^ (height * 19349663) ^ (int)z);

        int rectW = isOpaquePlate ? width : Math.Max(8, (int)(width * Math.Sqrt(Math.Clamp(alphaCoverage, 0.01, 1.0))));
        int rectH = isOpaquePlate ? height : Math.Max(8, (int)(height * Math.Sqrt(Math.Clamp(alphaCoverage, 0.01, 1.0))));
        int startX = (width - rectW) / 2;
        int startY = (height - rectH) / 2;
        int endX = startX + rectW;
        int endY = startY + rectH;

        for (int y = startY; y < endY; y++)
        {
            int row = y * width;
            bool edgeY = !isOpaquePlate && (y < startY + 4 || y >= endY - 4);
            for (int x = startX; x < endX; x++)
            {
                state = state * 1664525u + 1013904223u;
                bool edgeX = !isOpaquePlate && (x < startX + 4 || x >= endX - 4);
                uint a = isOpaquePlate ? 255u : (edgeX || edgeY ? 128u : 224u);
                uint r = (((uint)(x * 255 / Math.Max(1, width)) + (state & 15)) * a) / 255u;
                uint g = (((uint)(y * 255 / Math.Max(1, height)) + ((state >> 8) & 15)) * a) / 255u;
                uint b = ((160u + ((state >> 16) & 63)) * a) / 255u;
                pixels[row + x] = (b & 0xFF) | ((g & 0xFF) << 8) | ((r & 0xFF) << 16) | ((a & 0xFF) << 24);
            }
        }

        var layer = new ParallaxLayerPixels
        {
            Pixels = pixels,
            Width = width,
            Height = height,
            Z = z,
            Motion = motion,
            IsOpaquePlate = isOpaquePlate
        };
        layer.ComputeAlphaBounds();
        return layer;
    }

    public static string CreateLrcText(int seed, int lineCount)
    {
        var rng = new Random(seed + lineCount);
        var sb = new StringBuilder(lineCount * 48);
        sb.AppendLine("[ti:TaoView Benchmark Track]");
        sb.AppendLine("[ar:Benchmark Artist]");
        double t = 1.25;
        for (int i = 0; i < lineCount; i++)
        {
            t += 1.2 + rng.NextDouble() * 1.6;
            int mins = (int)(t / 60.0);
            double secs = t - mins * 60.0;
            if (i % 15 == 0)
            {
                double t2 = t + 120.0;
                int mins2 = (int)(t2 / 60.0);
                double secs2 = t2 - mins2 * 60.0;
                sb.AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                    "[{0:D2}:{1:00.00}][{2:D2}:{3:00.00}]Chorus lyric line number {4}\n",
                    mins, secs, mins2, secs2, i);
            }
            else
            {
                sb.AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                    "[{0:D2}:{1:00.00}]Verse lyric line number {2} with calm melody\n",
                    mins, secs, i);
            }
        }
        return sb.ToString();
    }

    public static (MagicCompiledPlan Plan, MagicWidgetStateBag State, Dictionary<string, MagicSourceDataSnapshot> Sources)
        CreateMagicProjectionFixture(int seed)
    {
        var sb = new StringBuilder(4096);
        sb.Append("""
        {
          "schemaVersion": "magic-widget-v1",
          "title": "Perf Dashboard",
          "subtitle": "Benchmark",
          "icon": "gauge",
          "sizePreset": "17x17",
          "accentColor": "#3D7FFF",
          "capabilities": ["network", "openHttps", "clock"],
          "state": {
            "count": { "type": "number", "default": 42 },
            "limit": { "type": "number", "default": 100 },
            "active": { "type": "boolean", "default": true },
            "status": { "type": "string", "default": "Running" },
            "timer": { "type": "timer", "mode": "countdown", "durationSeconds": 1500 }
          },
          "dataSources": [
            {
              "id": "feedA",
              "url": "https://example.com/feed-a.json",
              "refreshSeconds": 300,
              "itemsPath": "$.items",
              "itemFields": { "title": "$.title", "url": "$.url", "time": "$.published" }
            },
            {
              "id": "feedB",
              "url": "https://example.com/feed-b.json",
              "refreshSeconds": 300,
              "itemsPath": "$.items",
              "itemFields": { "title": "$.title", "url": "$.url", "time": "$.published" }
            }
          ],
          "root": {
            "type": "vstack",
            "gap": 6,
            "children": [
        """);

        // 12 rows x 4 children + root + 12 row containers + 1 feed = 62 nodes (within MaxNodes=80 & MaxChildren=16)
        for (int r = 0; r < 12; r++)
        {
            if (r > 0) sb.Append(',');
            string txtVal = (r % 2 == 0)
                ? "{\"expr\":\"state.status + ' #' + string(" + r + ")\"}"
                : $"\"Static Row {r}\"";
            sb.Append($$"""
              {
                "type": "hstack",
                "gap": 6,
                "children": [
                  { "type": "text", "text": {{txtVal}}, "role": "body", "tone": "primary" },
                  { "type": "metric", "label": "M{{r}}", "value": { "expr": "clamp(state.count + {{r}} * 3, 0, state.limit)" }, "tone": "accent" },
                  { "type": "progressBar", "value": { "expr": "min(state.count + {{r}} * 2, state.limit)" }, "max": { "expr": "state.limit" }, "tone": "accent" },
                  { "type": "badge", "text": { "expr": "state.active ? 'ON' : 'OFF'" }, "tone": { "expr": "state.active ? 'success' : 'muted'" } }
                ]
              }
            """);
        }

        sb.Append("""
            , { "id": "feedMain", "type": "feed", "sources": ["feedA", "feedB"], "maxItems": 20, "rotateSeconds": 8 }
            ]
          }
        }
        """);

        Guid widgetId = DeterministicGuid(seed, 5001);
        var res = MagicValidator.ValidateAndCompile(sb.ToString(), widgetId);
        if (res.Outcome != MagicOutcome.Ok || res.Value is null)
        {
            string details = string.Join("; ", res.Issues.Select(i => $"{i.Code}:{i.Pointer}:{i.Message}"));
            throw new InvalidOperationException($"Failed to compile benchmark Magic manifest: {res.ErrorMessage} ({details})");
        }

        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var state = MagicReducer.CreateDefaultState(res.Value, now);
        var sources = CreateMagicFeedSources(seed, itemsPerSource: 20, now);
        return (res.Value, state, sources);
    }

    public static Dictionary<string, MagicSourceDataSnapshot> CreateMagicFeedSources(int seed, int itemsPerSource, DateTimeOffset nowUtc)
    {
        var rng = new Random(seed + 777);
        var dict = new Dictionary<string, MagicSourceDataSnapshot>(StringComparer.Ordinal);
        foreach (string srcId in new[] { "feedA", "feedB" })
        {
            var builder = ImmutableArray.CreateBuilder<MagicFeedItemRecord>(itemsPerSource);
            for (int i = 0; i < itemsPerSource; i++)
            {
                // Overlap 4 items between sources to exercise deduplication
                int logicalId = (srcId == "feedB" && i < 4) ? i : (srcId == "feedA" ? i : 100 + i);
                builder.Add(new MagicFeedItemRecord(
                    SourceId: srcId,
                    ItemKey: $"item-{logicalId:D3}",
                    Title: $"  TaoView Release Update #{logicalId:D3} — Performance & Architecture  ",
                    ValidatedUrl: new Uri($"https://example.com/news/{logicalId}"),
                    PublishedUtc: nowUtc.AddMinutes(-rng.Next(5, 1440)),
                    SourceName: srcId == "feedA" ? "Source A" : "Source B"));
            }
            dict[srcId] = new MagicSourceDataSnapshot
            {
                SourceId = srcId,
                Items = builder.ToImmutable(),
                LastSuccessUtc = nowUtc
            };
        }
        return dict;
    }

    public static string CreateNotesStoreDirectory(int seed, int noteCount, int versionsPerNote)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"TaoViewPerf_Notes_{seed}_{noteCount}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var baseTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var notes = new List<QuickNoteEntry>(noteCount);
        for (int i = 0; i < noteCount; i++)
        {
            var versions = new List<QuickNoteVersion>(versionsPerNote);
            for (int v = 1; v <= versionsPerNote; v++)
            {
                versions.Add(new QuickNoteVersion
                {
                    VersionId = $"v{i:D4}_{v:D2}",
                    VersionNumber = v,
                    Title = $"Note {i:D4} v{v}",
                    Content = $"# Note {i:D4} Version {v}\nDeterministic content payload for benchmark run {seed}.",
                    CreatedAtUtc = baseTime.AddMinutes(i * 10 + v),
                    Source = "manual",
                    Summary = $"Checkpoint {v}"
                });
            }

            notes.Add(new QuickNoteEntry
            {
                Id = $"note-{i:D4}",
                Title = $"Note {i:D4}",
                Content = $"# Note {i:D4}\nLatest content body for benchmark note {i}.",
                CreatedAtUtc = baseTime.AddMinutes(i * 10),
                UpdatedAtUtc = baseTime.AddMinutes(i * 10 + versionsPerNote),
                IsDeleted = false,
                CurrentVersionNumber = versionsPerNote,
                Revision = versionsPerNote,
                Versions = versions
            });
        }

        var store = new
        {
            Version = 1,
            ActiveNoteId = notes[0].Id,
            Notes = notes
        };
        string json = JsonSerializer.Serialize(store, new JsonSerializerOptions { WriteIndented = false });
        File.WriteAllText(Path.Combine(dir, "notes.json"), json, new UTF8Encoding(false));
        return dir;
    }

    public static string CreateLongNoteText(int seed, int charCount)
    {
        var sb = new StringBuilder(charCount + 128);
        sb.Append("\r\n   \r\n  ###  ***  \r\n   \r\n## TaoView 2.6 Architecture Notes & Benchmark Plan\r\n");
        var rng = new Random(seed + charCount);
        const string lineChunk = "Performance optimization eliminates redundant work before micro-tuning kernels.\r\n";
        while (sb.Length < charCount)
        {
            sb.Append(lineChunk);
            if ((rng.Next() & 7) == 0) sb.Append("Section detail line ").Append(sb.Length).Append("\r\n");
        }
        return sb.ToString(0, Math.Min(sb.Length, charCount));
    }

    public static Guid DeterministicGuid(int seed, int index)
    {
        Span<byte> bytes = stackalloc byte[16];
        uint s = (uint)(seed * 397 ^ index * 1000003);
        for (int i = 0; i < 16; i++)
        {
            s = s * 1664525u + 1013904223u;
            bytes[i] = (byte)(s >> 24);
        }
        return new Guid(bytes);
    }

    public static void SafeDeleteDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}
