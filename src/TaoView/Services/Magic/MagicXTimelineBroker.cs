using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using TaoView.Native;
using TaoView.Views.Magic;

namespace TaoView.Services.Magic;

/// <summary>
/// Built-in X (Twitter) Timeline data source (`builtin://x-timeline`):
/// - Uses a dedicated persistent Edge WebView2 user-data profile (`%LocalAppData%\TaoView\WebView2XProfile`)
///   so the user signs in ONCE normally (supports 2FA, passkey, Clash/system proxy — ZERO cookie theft or CAPTCHA bypass!).
/// - Refreshes silently on an offscreen hidden WebView2 host every 30 min (or on demand), extracts up to 20 latest
///   home timeline tweets, caches them on disk for instant cold start, and disposes WebView2 immediately (0% idle CPU/RAM).
/// </summary>
internal sealed class MagicXTimelineBroker : IDisposable
{
    public const string BuiltinUrl = "builtin://x-timeline";
    private const int MaxTweetsPerFetch = 20;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed record CachedXTweet(
        string Id,
        string Handle,
        string Title,
        string Url,
        DateTimeOffset? PublishedUtc);

    private sealed record CachedXTimelineFile(
        bool LoggedIn,
        DateTimeOffset FetchedUtc,
        List<CachedXTweet> Items);

    private readonly string _profileDir;
    private readonly string _cachePath;
    private readonly SemaphoreSlim _fetchGate = new(1, 1);
    private bool _disposed;

    public string ProfileDirectory => _profileDir;

    public MagicXTimelineBroker(string dataDirectory)
    {
        _profileDir = Path.Combine(dataDirectory, "WebView2XProfile");
        _cachePath = Path.Combine(dataDirectory, "x-timeline-cache.json");
    }

    /// <summary>
    /// JS snippet executed inside https://x.com/home to read visible timeline tweet articles safely.
    /// </summary>
    internal const string ExtractTweetsScript = """
    (() => {
      const href = String(location.href || '');
      const onLogin = href.includes('/login') || href.includes('/i/flow/login') || !!document.querySelector('input[autocomplete="username"]');
      const articles = Array.from(document.querySelectorAll('article[data-testid="tweet"]'));
      const seen = new Set();
      const items = [];
      for (const art of articles) {
        const timeEl = art.querySelector('time');
        const linkEl = timeEl ? timeEl.closest('a[href*="/status/"]') : art.querySelector('a[href*="/status/"]');
        const relHref = linkEl ? (linkEl.getAttribute('href') || '') : '';
        const m = relHref.match(/^\/([^\/?#]+)\/status\/(\d+)/);
        if (!m) continue;
        const handle = m[1];
        const id = m[2];
        if (seen.has(id)) continue;
        seen.add(id);

        const textEl = art.querySelector('[data-testid="tweetText"]');
        let rawText = textEl ? (textEl.innerText || '') : '';
        rawText = rawText.replace(/\s+/g, ' ').trim();
        if (!rawText) {
          const cardEl = art.querySelector('[data-testid="card.wrapper"]');
          rawText = cardEl ? (cardEl.innerText || '').replace(/\s+/g, ' ').trim() : '[媒体/转发动态]';
        }
        if (rawText.length > 140) rawText = rawText.slice(0, 140) + '…';

        items.push({
          id,
          handle: '@' + handle,
          text: rawText,
          url: 'https://x.com/' + handle + '/status/' + id,
          time: timeEl ? (timeEl.getAttribute('datetime') || '') : ''
        });
        if (items.length >= 20) break;
      }
      return JSON.stringify({ loggedIn: !onLogin && (items.length > 0 || href.includes('/home')), needsLogin: onLogin, items });
    })();
    """;

    public async Task<MagicSourceDataSnapshot> FetchAsync(
        MagicDataSourceSpec spec,
        MagicSourceDataSnapshot? previous,
        bool forceLiveFetch,
        CancellationToken ct)
    {
        if (_disposed)
            return BuildStatusSnapshot(spec.Id, previous, loggedIn: false, statusText: "服务已关闭");

        // Instant startup path: serve recent disk cache (< 25 min old) if not explicitly forcing refresh
        if (!forceLiveFetch && previous is null)
        {
            var disk = TryLoadCache();
            if (disk is not null && disk.Items.Count > 0 && DateTimeOffset.UtcNow - disk.FetchedUtc < TimeSpan.FromMinutes(25))
            {
                return BuildFromCache(spec.Id, disk);
            }
        }

        await _fetchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                // Headless / self-test environment: serve disk cache if present
                var disk = TryLoadCache();
                return disk is not null
                    ? BuildFromCache(spec.Id, disk)
                    : BuildStatusSnapshot(spec.Id, previous, loggedIn: false, statusText: "点击登录 X 账号");
            }

            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

            _ = dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    string? rawJson = await ScrapeHomeTimelineOffscreenAsync(_profileDir, ct);
                    tcs.TrySetResult(rawJson);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            string? extractedJson;
            try
            {
                extractedJson = await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return BuildStatusSnapshot(spec.Id, previous, loggedIn: false, statusText: $"刷新失败：{ex.Message}", isError: true);
            }

            if (string.IsNullOrWhiteSpace(extractedJson))
            {
                var disk = TryLoadCache();
                return disk is not null && disk.Items.Count > 0
                    ? BuildFromCache(spec.Id, disk, isStale: true)
                    : BuildStatusSnapshot(spec.Id, previous, loggedIn: false, statusText: "点击登录 X 账号");
            }

            var parsed = ParseExtractedTweetsJson(extractedJson, spec.Id);
            if (parsed.NeedsLogin)
            {
                return BuildStatusSnapshot(spec.Id, previous, loggedIn: false, statusText: "请点击右上角登录 X");
            }

            if (parsed.Items.Length > 0)
            {
                SaveCache(new CachedXTimelineFile(
                    LoggedIn: true,
                    FetchedUtc: DateTimeOffset.UtcNow,
                    Items: parsed.Items.Select(i => new CachedXTweet(
                        i.ItemKey,
                        i.SourceName ?? "X",
                        i.Title,
                        i.ValidatedUrl?.AbsoluteUri ?? string.Empty,
                        i.PublishedUtc)).ToList()));

                return new MagicSourceDataSnapshot
                {
                    SourceId = spec.Id,
                    Fields = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["loggedIn"] = true,
                        ["count"] = (double)parsed.Items.Length,
                        ["statusText"] = $"已同步 {parsed.Items.Length} 条"
                    },
                    Items = parsed.Items,
                    IsLoading = false,
                    IsStale = false,
                    LastSuccessUtc = DateTimeOffset.UtcNow,
                    LastError = null,
                    ConsecutiveFailures = 0
                };
            }

            var fallbackCache = TryLoadCache();
            if (fallbackCache is not null && fallbackCache.Items.Count > 0)
            {
                return BuildFromCache(spec.Id, fallbackCache, isStale: true);
            }

            return BuildStatusSnapshot(spec.Id, previous, loggedIn: parsed.LoggedIn, statusText: parsed.LoggedIn ? "时间线暂空，请稍后刷新" : "请点击右上角登录 X");
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    public void OpenInteractiveLogin(Action<string?> onCompletedWithOptionalJson)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        dispatcher.BeginInvoke(() =>
        {
            try
            {
                var win = new XLoginWindow(_profileDir, json =>
                {
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var parsed = ParseExtractedTweetsJson(json, "x");
                        if (parsed.Items.Length > 0)
                        {
                            SaveCache(new CachedXTimelineFile(
                                LoggedIn: true,
                                FetchedUtc: DateTimeOffset.UtcNow,
                                Items: parsed.Items.Select(i => new CachedXTweet(
                                    i.ItemKey,
                                    i.SourceName ?? "X",
                                    i.Title,
                                    i.ValidatedUrl?.AbsoluteUri ?? string.Empty,
                                    i.PublishedUtc)).ToList()));
                        }
                    }
                    onCompletedWithOptionalJson(json);
                });
                win.Show();
                win.Activate();
            }
            catch { }
        });
    }

    internal static (bool LoggedIn, bool NeedsLogin, ImmutableArray<MagicFeedItemRecord> Items) ParseExtractedTweetsJson(string rawScriptResult, string sourceId)
    {
        if (string.IsNullOrWhiteSpace(rawScriptResult))
            return (false, false, ImmutableArray<MagicFeedItemRecord>.Empty);

        try
        {
            // WebView2 ExecuteScriptAsync returns a JSON-encoded string literal; unwrap once if quoted
            string json = rawScriptResult.Trim();
            if (json.StartsWith('"') && json.EndsWith('"'))
            {
                json = JsonSerializer.Deserialize<string>(json) ?? string.Empty;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            bool loggedIn = root.TryGetProperty("loggedIn", out var liEl) && liEl.ValueKind == JsonValueKind.True;
            bool needsLogin = root.TryGetProperty("needsLogin", out var nlEl) && nlEl.ValueKind == JsonValueKind.True;

            var builder = ImmutableArray.CreateBuilder<MagicFeedItemRecord>();
            if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    string id = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? (idEl.GetString() ?? string.Empty).Trim()
                        : string.Empty;
                    string handle = el.TryGetProperty("handle", out var hEl) && hEl.ValueKind == JsonValueKind.String
                        ? (hEl.GetString() ?? string.Empty).Trim()
                        : string.Empty;
                    string text = el.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String
                        ? MagicValidator.StripControlChars(tEl.GetString() ?? string.Empty).Trim()
                        : string.Empty;
                    string rawUrl = el.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String
                        ? (uEl.GetString() ?? string.Empty).Trim()
                        : string.Empty;
                    string rawTime = el.TryGetProperty("time", out var tmEl) && tmEl.ValueKind == JsonValueKind.String
                        ? (tmEl.GetString() ?? string.Empty).Trim()
                        : string.Empty;

                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(text)) continue;

                    Uri? validUrl = null;
                    if (MagicValidator.TryValidatePublicHttpsUri(rawUrl, out var parsedUri, out _))
                    {
                        validUrl = parsedUri;
                    }

                    DateTimeOffset? pubUtc = DateTimeOffset.TryParse(rawTime, out var dt) ? dt.ToUniversalTime() : null;
                    string displayTitle = string.IsNullOrWhiteSpace(handle) ? text : $"{handle}: {text}";
                    if (displayTitle.Length > 150) displayTitle = displayTitle[..150] + "…";

                    builder.Add(new MagicFeedItemRecord(
                        SourceId: sourceId,
                        ItemKey: $"x:{id}",
                        Title: displayTitle,
                        ValidatedUrl: validUrl,
                        PublishedUtc: pubUtc,
                        SourceName: string.IsNullOrWhiteSpace(handle) ? "X" : handle));

                    if (builder.Count >= MaxTweetsPerFetch) break;
                }
            }

            return (loggedIn, needsLogin, builder.ToImmutable());
        }
        catch
        {
            return (false, false, ImmutableArray<MagicFeedItemRecord>.Empty);
        }
    }

    private static async Task<string?> ScrapeHomeTimelineOffscreenAsync(string profileDir, CancellationToken ct)
    {
        Directory.CreateDirectory(profileDir);

        var webView = new WebView2();
        var hostWin = new Window
        {
            Title = "TaoView X Timeline Sync",
            Width = 1080,
            Height = 960,
            Left = -32000,
            Top = -32000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Opacity = 0.0,
            IsHitTestVisible = false,
            Content = webView
        };

        hostWin.SourceInitialized += (_, _) =>
        {
            nint hwnd = DwmGlassHelper.GetHwnd(hostWin);
            if (hwnd != 0)
            {
                DwmGlassHelper.SetToolWindow(hwnd, noActivate: true, clickThrough: true);
            }
        };

        try
        {
            hostWin.Show();

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: profileDir);
            await webView.EnsureCoreWebView2Async(env);
            webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            webView.CoreWebView2.IsMuted = true;

            var navDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            webView.CoreWebView2.NavigationCompleted += (_, _) => navDone.TrySetResult(true);
            webView.CoreWebView2.Navigate("https://x.com/home");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(16));

            await Task.WhenAny(navDone.Task, Task.Delay(9000, timeoutCts.Token));

            string? bestJson = null;
            int bestCount = 0;

            for (int attempt = 0; attempt < 7; attempt++)
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                await Task.Delay(attempt == 0 ? 1500 : 1100, timeoutCts.Token);

                string raw = await webView.CoreWebView2.ExecuteScriptAsync(ExtractTweetsScript);
                var parsed = ParseExtractedTweetsJson(raw, "x");
                if (parsed.NeedsLogin)
                {
                    return raw;
                }

                if (parsed.Items.Length > bestCount)
                {
                    bestCount = parsed.Items.Length;
                    bestJson = raw;
                }

                if (bestCount >= 15)
                {
                    return bestJson;
                }

                // Gently scroll down to trigger X virtualized list to render >= 15 tweets
                if (attempt is 1 or 3 or 5)
                {
                    await webView.CoreWebView2.ExecuteScriptAsync("window.scrollBy(0, 1400);");
                }
            }

            return bestJson;
        }
        finally
        {
            try { webView.Dispose(); } catch { }
            try { hostWin.Close(); } catch { }
        }
    }

    private CachedXTimelineFile? TryLoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath)) return null;
            string json = File.ReadAllText(_cachePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<CachedXTimelineFile>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void SaveCache(CachedXTimelineFile cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            string tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cache, JsonOptions), Encoding.UTF8);
            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch { }
    }

    private static MagicSourceDataSnapshot BuildFromCache(string sourceId, CachedXTimelineFile cache, bool isStale = false)
    {
        var items = cache.Items.Select(i =>
        {
            Uri? u = MagicValidator.TryValidatePublicHttpsUri(i.Url, out var parsed, out _) ? parsed : null;
            return new MagicFeedItemRecord(sourceId, i.Id, i.Title, u, i.PublishedUtc, i.Handle);
        }).ToImmutableArray();

        return new MagicSourceDataSnapshot
        {
            SourceId = sourceId,
            Fields = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["loggedIn"] = cache.LoggedIn,
                ["count"] = (double)items.Length,
                ["statusText"] = isStale ? $"缓存 {items.Length} 条" : $"已同步 {items.Length} 条"
            },
            Items = items,
            IsLoading = false,
            IsStale = isStale,
            LastSuccessUtc = cache.FetchedUtc,
            LastError = null,
            ConsecutiveFailures = 0
        };
    }

    private static MagicSourceDataSnapshot BuildStatusSnapshot(
        string sourceId,
        MagicSourceDataSnapshot? previous,
        bool loggedIn,
        string statusText,
        bool isError = false)
    {
        return new MagicSourceDataSnapshot
        {
            SourceId = sourceId,
            Fields = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["loggedIn"] = loggedIn,
                ["count"] = (double)(previous?.Items.Length ?? 0),
                ["statusText"] = statusText
            },
            Items = previous?.Items ?? ImmutableArray<MagicFeedItemRecord>.Empty,
            IsLoading = false,
            IsStale = previous is not null && previous.Items.Length > 0,
            LastSuccessUtc = previous?.LastSuccessUtc,
            LastError = isError ? statusText : null,
            ConsecutiveFailures = isError ? (previous?.ConsecutiveFailures ?? 0) + 1 : 0
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fetchGate.Dispose();
    }
}
