using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Checks GitHub Releases (ra1nzzz/TaoView-RC) for newer versions, verifies SHA-256 digests against
/// SHA256SUMS.txt, and downloads/launches the signed/trusted NSIS setup installer cleanly.
/// </summary>
public sealed class UpdateService : IUpdateService, IDisposable
{
    private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{AppVersionInfo.DefaultRepository}/releases/latest";
    internal static string LatestReleaseApiEndpoint => LatestReleaseApiUrl;
    private static readonly int[] LocalProxyPorts = { 7897, 7890, 7891, 10808, 10809, 1080, 20171 };
    private static readonly HashSet<string> TrustedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    private static readonly TimeSpan InitialAutoCheckDelay = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan AutoCheckPeriod = TimeSpan.FromHours(6);

    private readonly IConfigService _config;
    private readonly string _updatesDir;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly System.Threading.Timer _autoTimer;
    private readonly Func<int?, TimeSpan, HttpClient> _httpClientFactory;

    private UpdateStatusSnapshot _latest;
    private int? _preferredProxyPort;
    private bool _lastAutoCheckEnabled;
    private bool _disposed;

    internal sealed record VerifiedInstallerReceipt(
        string Version,
        string TagName,
        string AssetName,
        string InstallerUrl,
        string ChecksumsUrl,
        string Sha256,
        long FileSize,
        DateTimeOffset VerifiedAtUtc);

    public UpdateStatusSnapshot Latest => _latest;
    public event Action<UpdateStatusSnapshot>? StatusChanged;

    public UpdateService(IConfigService config, bool enableBackgroundSchedule = true)
        : this(config, enableBackgroundSchedule, null)
    {
    }

    internal UpdateService(
        IConfigService config,
        bool enableBackgroundSchedule,
        Func<int?, TimeSpan, HttpClient>? httpClientFactory)
    {
        _config = config;
        _httpClientFactory = httpClientFactory ?? CreateHttpClient;
        _updatesDir = Path.Combine(config.DataDirectory, "updates");
        _latest = new UpdateStatusSnapshot(
            UpdateCheckState.Idle,
            AppVersionInfo.CurrentVersion,
            StatusMessage: "点击检查新版本");

        _lastAutoCheckEnabled = config.Current.General.AutoCheckUpdates;
        _config.ConfigChanged += OnConfigChanged;

        _autoTimer = new System.Threading.Timer(_ => _ = RunScheduledCheckAsync(), null, Timeout.Infinite, Timeout.Infinite);
        if (enableBackgroundSchedule && _lastAutoCheckEnabled)
        {
            _autoTimer.Change(InitialAutoCheckDelay, AutoCheckPeriod);
        }
    }

    private void OnConfigChanged(TaoViewConfig cfg)
    {
        if (_disposed) return;
        bool enabled = cfg.General.AutoCheckUpdates;
        if (enabled == _lastAutoCheckEnabled) return;
        _lastAutoCheckEnabled = enabled;
        _autoTimer.Change(
            enabled ? InitialAutoCheckDelay : Timeout.InfiniteTimeSpan,
            enabled ? AutoCheckPeriod : Timeout.InfiniteTimeSpan);
    }

    private async Task RunScheduledCheckAsync()
    {
        if (_disposed || !_config.Current.General.AutoCheckUpdates) return;
        try
        {
            await CheckForUpdatesAsync(manual: false).ConfigureAwait(false);
        }
        catch
        {
            // Silent on background check
        }
    }

    public async Task<UpdateStatusSnapshot> CheckForUpdatesAsync(bool manual = false, CancellationToken ct = default)
    {
        if (_disposed) return _latest;
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return _latest;
        }

        try
        {
            string currentVer = AppVersionInfo.CurrentVersion;
            if (manual)
            {
                PublishState(new UpdateStatusSnapshot(
                    UpdateCheckState.Checking,
                    currentVer,
                    _latest.LatestRelease,
                    "正在检查更新…",
                    CheckedAtUtc: DateTimeOffset.UtcNow));
            }

            using var fetchRes = await FetchApiWithFallbackAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
            if (fetchRes.StatusCode == HttpStatusCode.NotFound)
            {
                var snap = manual
                    ? new UpdateStatusSnapshot(
                        UpdateCheckState.UpToDate,
                        currentVer,
                        StatusMessage: $"暂未发现已发布的版本 (当前 v{currentVer})",
                        CheckedAtUtc: DateTimeOffset.UtcNow)
                    : _latest;
                if (manual) PublishState(snap);
                return snap;
            }

            if (!fetchRes.IsSuccessStatusCode || string.IsNullOrWhiteSpace(fetchRes.Body))
            {
                string msg = $"检查更新失败 (HTTP {(int)fetchRes.StatusCode})";
                if (manual)
                {
                    var errSnap = new UpdateStatusSnapshot(UpdateCheckState.Error, currentVer, _latest.LatestRelease, msg, CheckedAtUtc: DateTimeOffset.UtcNow);
                    PublishState(errSnap);
                    return errSnap;
                }
                return _latest;
            }

            UpdateInfo? release = ParseLatestReleaseJson(fetchRes.Body, currentVer);
            if (release is null)
            {
                if (manual)
                {
                    var noneSnap = new UpdateStatusSnapshot(
                        UpdateCheckState.UpToDate,
                        currentVer,
                        StatusMessage: $"暂未发现可用正式版 (当前 v{currentVer})",
                        CheckedAtUtc: DateTimeOffset.UtcNow);
                    PublishState(noneSnap);
                    return noneSnap;
                }
                return _latest;
            }

            try
            {
                var nowUtc = DateTime.UtcNow;
                if (manual || !_config.Current.General.LastUpdateCheckUtc.HasValue ||
                    nowUtc - _config.Current.General.LastUpdateCheckUtc.Value > TimeSpan.FromMinutes(30))
                {
                    _config.Update(c => c.General.LastUpdateCheckUtc = nowUtc);
                }
            }
            catch { }

            if (CompareSemVer(release.LatestVersion, currentVer) > 0)
            {
                string? skipped = _config.Current.General.SkippedUpdateVersion;
                if (!manual && !string.IsNullOrWhiteSpace(skipped) &&
                    CompareSemVer(release.LatestVersion, skipped) == 0)
                {
                    return _latest;
                }

                string existingPath = await GetVerifiedDownloadedInstallerPathIfPresentAsync(release, ct).ConfigureAwait(false);
                bool alreadyDownloaded = !string.IsNullOrEmpty(existingPath);
                var availSnap = new UpdateStatusSnapshot(
                    alreadyDownloaded ? UpdateCheckState.ReadyToInstall : UpdateCheckState.UpdateAvailable,
                    currentVer,
                    release,
                    alreadyDownloaded
                        ? $"新版本 v{release.LatestVersion} 安装包已就绪"
                        : $"发现新版本 v{release.LatestVersion}（当前 v{currentVer}）",
                    alreadyDownloaded ? 1.0 : 0.0,
                    alreadyDownloaded ? existingPath : null,
                    DateTimeOffset.UtcNow);
                PublishState(availSnap);
                return availSnap;
            }

            var upToDateSnap = new UpdateStatusSnapshot(
                UpdateCheckState.UpToDate,
                currentVer,
                release,
                $"当前已是最新版本 (v{currentVer})",
                CheckedAtUtc: DateTimeOffset.UtcNow);
            if (manual || _latest.State != UpdateCheckState.Idle)
            {
                PublishState(upToDateSnap);
            }
            return upToDateSnap;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (manual)
            {
                var err = new UpdateStatusSnapshot(
                    UpdateCheckState.Error,
                    AppVersionInfo.CurrentVersion,
                    _latest.LatestRelease,
                    $"检查更新失败: {TrimErrorMessage(ex.Message)}",
                    CheckedAtUtc: DateTimeOffset.UtcNow);
                PublishState(err);
                return err;
            }
            return _latest;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UpdateStatusSnapshot> DownloadLatestInstallerAsync(CancellationToken ct = default)
    {
        if (_disposed) return _latest;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        string? partPath = null;
        try
        {
            var release = _latest.LatestRelease;
            if (release is null || string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
            {
                var err = new UpdateStatusSnapshot(
                    UpdateCheckState.Error,
                    AppVersionInfo.CurrentVersion,
                    release,
                    "当前版本未包含可下载的安装程序，请前往发布页手动下载");
                PublishState(err);
                return err;
            }

            if (!IsTrustedDownloadUrl(release.InstallerDownloadUrl))
            {
                var err = new UpdateStatusSnapshot(
                    UpdateCheckState.Error,
                    AppVersionInfo.CurrentVersion,
                    release,
                    "下载地址未通过安全域校验，已中止下载");
                PublishState(err);
                return err;
            }

            if (string.IsNullOrWhiteSpace(release.ChecksumsUrl) || !IsTrustedDownloadUrl(release.ChecksumsUrl))
            {
                var err = new UpdateStatusSnapshot(
                    UpdateCheckState.Error,
                    AppVersionInfo.CurrentVersion,
                    release,
                    "当前版本缺少可信 SHA-256 校验清单，已拒绝下载未校验安装包");
                PublishState(err);
                return err;
            }

            Directory.CreateDirectory(_updatesDir);
            string safeName = SanitizeFileName(release.InstallerAssetName, $"TaoView-Setup-{release.LatestVersion}-win-x64.exe");
            string finalPath = Path.Combine(_updatesDir, safeName);
            partPath = finalPath + ".part";

            PublishState(new UpdateStatusSnapshot(
                UpdateCheckState.Downloading,
                AppVersionInfo.CurrentVersion,
                release,
                $"正在下载 v{release.LatestVersion} 安装包…",
                0.0,
                CheckedAtUtc: DateTimeOffset.UtcNow));

            using var client = _httpClientFactory(_preferredProxyPort, TimeSpan.FromMinutes(5));
            using var resp = await client.GetAsync(release.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var err = new UpdateStatusSnapshot(
                    UpdateCheckState.Error,
                    AppVersionInfo.CurrentVersion,
                    release,
                    $"下载安装包失败 (HTTP {(int)resp.StatusCode})");
                PublishState(err);
                return err;
            }

            long totalBytes = resp.Content.Headers.ContentLength ?? release.InstallerSizeBytes;
            long received = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;

            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 120)
                    {
                        lastReportMs = nowMs;
                        double prog = totalBytes > 0 ? Math.Clamp((double)received / totalBytes, 0.0, 0.99) : 0.0;
                        PublishState(new UpdateStatusSnapshot(
                            UpdateCheckState.Downloading,
                            AppVersionInfo.CurrentVersion,
                            release,
                            totalBytes > 0
                                ? $"正在下载 v{release.LatestVersion} ({prog * 100:0}% · {received / (1024.0 * 1024.0):F1} MB)"
                                : $"正在下载 v{release.LatestVersion} ({received / (1024.0 * 1024.0):F1} MB)",
                            prog,
                            CheckedAtUtc: DateTimeOffset.UtcNow));
                    }
                }
            }

            PublishState(new UpdateStatusSnapshot(
                UpdateCheckState.Downloading,
                AppVersionInfo.CurrentVersion,
                release,
                "正在校验 SHA-256 完整性…",
                0.99,
                CheckedAtUtc: DateTimeOffset.UtcNow));

            var (verifiedOk, verifiedHash, verifyErr) = await VerifyInstallerAgainstChecksumsAsync(partPath, safeName, release, client, ct).ConfigureAwait(false);
            if (!verifiedOk || string.IsNullOrEmpty(verifiedHash))
            {
                TryDeleteFileSafe(partPath);
                var mismatch = new UpdateStatusSnapshot(
                    UpdateCheckState.Error,
                    AppVersionInfo.CurrentVersion,
                    release,
                    verifyErr ?? "安装包 SHA-256 校验失败，已删除损坏文件");
                PublishState(mismatch);
                return mismatch;
            }

            File.Move(partPath, finalPath, overwrite: true);
            partPath = null;

            long finalSize = new FileInfo(finalPath).Length;
            WriteVerifiedReceipt(finalPath, new VerifiedInstallerReceipt(
                release.LatestVersion,
                release.TagName,
                safeName,
                release.InstallerDownloadUrl,
                release.ChecksumsUrl!,
                verifiedHash,
                finalSize,
                DateTimeOffset.UtcNow));

            var ready = new UpdateStatusSnapshot(
                UpdateCheckState.ReadyToInstall,
                AppVersionInfo.CurrentVersion,
                release,
                $"v{release.LatestVersion} 下载并校验完成，点击立即安装",
                1.0,
                finalPath,
                DateTimeOffset.UtcNow);
            PublishState(ready);
            return ready;
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileSafe(partPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFileSafe(partPath);
            var err = new UpdateStatusSnapshot(
                UpdateCheckState.Error,
                AppVersionInfo.CurrentVersion,
                _latest.LatestRelease,
                $"下载更新失败: {TrimErrorMessage(ex.Message)}");
            PublishState(err);
            return err;
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool LaunchDownloadedInstaller()
    {
        if (_latest.State != UpdateCheckState.ReadyToInstall || _latest.LatestRelease is null)
            return false;

        string? path = _latest.DownloadedInstallerPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            string fullPath = Path.GetFullPath(path);
            string fullUpdatesDir = Path.GetFullPath(_updatesDir);
            if (!fullPath.StartsWith(fullUpdatesDir, StringComparison.OrdinalIgnoreCase) ||
                !fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!VerifyCachedInstallerReceiptSync(fullPath, _latest.LatestRelease))
            {
                PublishState(new UpdateStatusSnapshot(
                    UpdateCheckState.Error,
                    AppVersionInfo.CurrentVersion,
                    _latest.LatestRelease,
                    "安装包完整性校验未通过或已被修改，已阻止安装"));
                return false;
            }

            Process.Start(new ProcessStartInfo(fullPath)
            {
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void OpenReleasesPage()
    {
        string? url = _latest.LatestRelease?.HtmlUrl;
        string target = IsTrustedDownloadUrl(url) ? url! : AppVersionInfo.ReleasesWebUrl;
        try
        {
            Process.Start(new ProcessStartInfo(target)
            {
                UseShellExecute = true
            });
        }
        catch { }
    }

    public void SkipVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return;
        string clean = version.Trim().TrimStart('v', 'V');
        _config.Update(c => c.General.SkippedUpdateVersion = clean);
        if (_latest.LatestRelease is not null && CompareSemVer(_latest.LatestRelease.LatestVersion, clean) == 0)
        {
            PublishState(new UpdateStatusSnapshot(
                UpdateCheckState.Idle,
                AppVersionInfo.CurrentVersion,
                _latest.LatestRelease,
                $"已跳过 v{clean}"));
        }
    }

    // ==================== Pure Static Helpers (Unit-Tested) ====================

    internal static int CompareSemVer(string? left, string? right)
    {
        var l = ParseSemVer(left);
        var r = ParseSemVer(right);

        int cmp = l.Major.CompareTo(r.Major);
        if (cmp != 0) return cmp;
        cmp = l.Minor.CompareTo(r.Minor);
        if (cmp != 0) return cmp;
        cmp = l.Patch.CompareTo(r.Patch);
        if (cmp != 0) return cmp;

        bool lPre = !string.IsNullOrEmpty(l.Prerelease);
        bool rPre = !string.IsNullOrEmpty(r.Prerelease);
        if (lPre != rPre) return lPre ? -1 : 1; // Stable > Prerelease
        if (!lPre) return 0;

        string[] lp = l.Prerelease.Split('.', StringSplitOptions.RemoveEmptyEntries);
        string[] rp = r.Prerelease.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int len = Math.Min(lp.Length, rp.Length);
        for (int i = 0; i < len; i++)
        {
            bool lNum = int.TryParse(lp[i], NumberStyles.None, CultureInfo.InvariantCulture, out int ln);
            bool rNum = int.TryParse(rp[i], NumberStyles.None, CultureInfo.InvariantCulture, out int rn);
            if (lNum && rNum)
            {
                int nCmp = ln.CompareTo(rn);
                if (nCmp != 0) return nCmp;
            }
            else if (lNum != rNum)
            {
                return lNum ? -1 : 1; // Numeric identifiers have lower precedence than non-numeric
            }
            else
            {
                int sCmp = string.CompareOrdinal(lp[i], rp[i]);
                if (sCmp != 0) return sCmp;
            }
        }
        return lp.Length.CompareTo(rp.Length);
    }

    internal static (int Major, int Minor, int Patch, string Prerelease) ParseSemVer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (0, 0, 0, string.Empty);
        string s = raw.Trim().TrimStart('v', 'V');
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        string prerelease = string.Empty;
        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = s[(dash + 1)..];
            s = s[..dash];
        }

        string[] parts = s.Split('.');
        int major = parts.Length > 0 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int mj) ? mj : 0;
        int minor = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int mn) ? mn : 0;
        int patch = parts.Length > 2 && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int pt) ? pt : 0;
        return (major, minor, patch, prerelease);
    }

    internal static UpdateInfo? ParseLatestReleaseJson(string json, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (root.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True)
                return null;
            if (root.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True)
                return null;

            string tagName = root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? (tagEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            if (string.IsNullOrWhiteSpace(tagName)) return null;

            string latestVersion = tagName.TrimStart('v', 'V');
            string releaseName = root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? (nameEl.GetString() ?? tagName)
                : tagName;
            string releaseNotes = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
                ? (bodyEl.GetString() ?? string.Empty)
                : string.Empty;
            string htmlUrl = root.TryGetProperty("html_url", out var htmlEl) && htmlEl.ValueKind == JsonValueKind.String
                ? (htmlEl.GetString() ?? AppVersionInfo.ReleasesWebUrl)
                : AppVersionInfo.ReleasesWebUrl;

            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("published_at", out var pubEl) && pubEl.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(pubEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            {
                publishedAt = dt;
            }

            string? installerName = null;
            string? installerUrl = null;
            long installerSize = 0;
            string? checksumsUrl = null;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    string aName = asset.TryGetProperty("name", out var anEl) && anEl.ValueKind == JsonValueKind.String
                        ? (anEl.GetString() ?? string.Empty)
                        : string.Empty;
                    string aUrl = asset.TryGetProperty("browser_download_url", out var auEl) && auEl.ValueKind == JsonValueKind.String
                        ? (auEl.GetString() ?? string.Empty)
                        : string.Empty;
                    long aSize = asset.TryGetProperty("size", out var asEl) && asEl.ValueKind == JsonValueKind.Number && asEl.TryGetInt64(out long sz)
                        ? sz
                        : 0;

                    if (string.IsNullOrWhiteSpace(aName) || !IsTrustedDownloadUrl(aUrl)) continue;

                    if (aName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumsUrl = aUrl;
                    }
                    else if (aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        bool isPreferredSetup = aName.Contains("Setup", StringComparison.OrdinalIgnoreCase) &&
                                                aName.Contains("win-x64", StringComparison.OrdinalIgnoreCase);
                        if (installerUrl is null || isPreferredSetup)
                        {
                            installerName = aName;
                            installerUrl = aUrl;
                            installerSize = aSize;
                        }
                    }
                }
            }

            return new UpdateInfo(
                currentVersion,
                latestVersion,
                tagName,
                releaseName,
                releaseNotes,
                htmlUrl,
                installerName,
                installerUrl,
                installerSize,
                checksumsUrl,
                publishedAt);
        }
        catch
        {
            return null;
        }
    }

    internal static string? ExtractSha256ForAsset(string? checksumsText, string? assetName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(assetName))
            return null;

        string targetFile = Path.GetFileName(assetName.Trim());
        foreach (string rawLine in checksumsText.Split('\n'))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            int sep = line.IndexOfAny(new[] { ' ', '\t' });
            if (sep != 64) continue;

            string hash = line[..64];
            if (!IsHex64(hash)) continue;

            string fileToken = line[(sep + 1)..].Trim().TrimStart('*');
            if (fileToken.StartsWith("./", StringComparison.Ordinal) || fileToken.StartsWith(".\\", StringComparison.Ordinal))
                fileToken = fileToken[2..];

            string candidateFile = Path.GetFileName(fileToken);
            if (string.Equals(candidateFile, targetFile, StringComparison.OrdinalIgnoreCase))
                return hash.ToLowerInvariant();
        }
        return null;
    }

    internal static bool IsTrustedDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort) return false;
        return TrustedHosts.Contains(uri.Host);
    }

    // ==================== Private Transport & File Helpers ====================

    private readonly record struct ApiFetchResult(bool IsSuccessStatusCode, HttpStatusCode StatusCode, string Body) : IDisposable
    {
        public void Dispose() { }
    }

    private async Task<ApiFetchResult> FetchApiWithFallbackAsync(string apiUrl, CancellationToken ct)
    {
        try
        {
            using var directClient = _httpClientFactory(_preferredProxyPort, TimeSpan.FromSeconds(8));
            using var resp = await directClient.GetAsync(apiUrl, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new ApiFetchResult(resp.IsSuccessStatusCode, resp.StatusCode, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // Probe local proxy ports safely if OS default failed
            foreach (int port in LocalProxyPorts)
            {
                if (!IsLocalPortOpen(port)) continue;
                try
                {
                    using var proxyClient = _httpClientFactory(port, TimeSpan.FromSeconds(6));
                    using var resp = await proxyClient.GetAsync(apiUrl, ct).ConfigureAwait(false);
                    string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    _preferredProxyPort = port;
                    return new ApiFetchResult(resp.IsSuccessStatusCode, resp.StatusCode, body);
                }
                catch { }
            }
            throw;
        }
    }

    private static HttpClient CreateHttpClient(int? localProxyPort, TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        };
        if (localProxyPort.HasValue)
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy($"http://127.0.0.1:{localProxyPort.Value}");
        }
        else
        {
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"TaoView/{AppVersionInfo.CurrentVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static bool IsLocalPortOpen(int port)
    {
        try
        {
            using var tcp = new TcpClient();
            var ar = tcp.BeginConnect(IPAddress.Loopback, port, null, null);
            bool connected = ar.AsyncWaitHandle.WaitOne(180);
            if (!connected) return false;
            tcp.EndConnect(ar);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<(bool Ok, string? VerifiedSha256, string? Error)> VerifyInstallerAgainstChecksumsAsync(
        string filePath,
        string safeAssetName,
        UpdateInfo release,
        HttpClient client,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(release.ChecksumsUrl) || !IsTrustedDownloadUrl(release.ChecksumsUrl))
        {
            return (false, null, "当前发布缺少可信 SHA256SUMS.txt 校验清单，已中止");
        }

        string checksumBody;
        try
        {
            checksumBody = await client.GetStringAsync(release.ChecksumsUrl, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, null, $"获取 SHA-256 校验清单失败：{TrimErrorMessage(ex.Message)}");
        }

        string? expectedHash = ExtractSha256ForAsset(checksumBody, safeAssetName);
        if (string.IsNullOrEmpty(expectedHash))
        {
            return (false, null, "校验清单中未找到当前安装包的 SHA-256 摘要，已中止");
        }

        string actualHash = await ComputeFileSha256Async(filePath, ct).ConfigureAwait(false);
        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, "安装包 SHA-256 校验失败，已删除损坏文件");
        }

        return (true, actualHash.ToLowerInvariant(), null);
    }

    private async Task<string> GetVerifiedDownloadedInstallerPathIfPresentAsync(UpdateInfo release, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(release.InstallerAssetName) ||
            string.IsNullOrWhiteSpace(release.ChecksumsUrl) ||
            !IsTrustedDownloadUrl(release.ChecksumsUrl))
        {
            return string.Empty;
        }

        string safeName = SanitizeFileName(release.InstallerAssetName, $"TaoView-Setup-{release.LatestVersion}-win-x64.exe");
        string path = Path.Combine(_updatesDir, safeName);
        if (!File.Exists(path)) return string.Empty;

        try
        {
            var fi = new FileInfo(path);
            if (release.InstallerSizeBytes > 0 && fi.Length != release.InstallerSizeBytes)
                return string.Empty;

            var receipt = ReadVerifiedReceipt(path);
            if (!ReceiptMatchesRelease(receipt, release, safeName, fi.Length))
                return string.Empty;

            string actualHash = await ComputeFileSha256Async(path, ct).ConfigureAwait(false);
            if (!string.Equals(actualHash, receipt!.Sha256, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            return path;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool VerifyCachedInstallerReceiptSync(string installerPath, UpdateInfo release)
    {
        if (string.IsNullOrWhiteSpace(release.ChecksumsUrl) || !IsTrustedDownloadUrl(release.ChecksumsUrl))
            return false;
        if (!File.Exists(installerPath)) return false;

        string safeName = SanitizeFileName(release.InstallerAssetName, $"TaoView-Setup-{release.LatestVersion}-win-x64.exe");
        var fi = new FileInfo(installerPath);
        if (release.InstallerSizeBytes > 0 && fi.Length != release.InstallerSizeBytes)
            return false;

        var receipt = ReadVerifiedReceipt(installerPath);
        if (!ReceiptMatchesRelease(receipt, release, safeName, fi.Length))
            return false;

        string actualHash = ComputeFileSha256Sync(installerPath);
        return string.Equals(actualHash, receipt!.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReceiptMatchesRelease(VerifiedInstallerReceipt? receipt, UpdateInfo release, string safeName, long actualSize)
    {
        if (receipt is null) return false;
        if (receipt.FileSize != actualSize) return false;
        if (!string.Equals(receipt.Version, release.LatestVersion, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(receipt.TagName, release.TagName, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(receipt.AssetName, safeName, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(receipt.ChecksumsUrl, release.ChecksumsUrl, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(release.InstallerDownloadUrl) &&
            !string.Equals(receipt.InstallerUrl, release.InstallerDownloadUrl, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return receipt.Sha256.Length == 64 && IsHex64(receipt.Sha256);
    }

    private static VerifiedInstallerReceipt? ReadVerifiedReceipt(string installerPath)
    {
        string receiptPath = installerPath + ".verified.json";
        if (!File.Exists(receiptPath)) return null;
        try
        {
            string json = File.ReadAllText(receiptPath);
            return JsonSerializer.Deserialize<VerifiedInstallerReceipt>(json);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteVerifiedReceipt(string installerPath, VerifiedInstallerReceipt receipt)
    {
        string receiptPath = installerPath + ".verified.json";
        string tmp = receiptPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(receipt));
        File.Move(tmp, receiptPath, overwrite: true);
    }

    private static string ComputeFileSha256Sync(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false);
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string SanitizeFileName(string? raw, string fallback)
    {
        string name = Path.GetFileName((raw ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return fallback;
        return name;
    }

    private static bool IsHex64(string s)
    {
        if (s.Length != 64) return false;
        foreach (char c in s)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDeleteFileSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string TrimErrorMessage(string msg)
    {
        string s = (msg ?? "网络异常").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length > 72 ? s[..72] + "…" : s;
    }

    private void PublishState(UpdateStatusSnapshot snapshot)
    {
        _latest = snapshot;
        StatusChanged?.Invoke(snapshot);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _config.ConfigChanged -= OnConfigChanged;
        _autoTimer.Dispose();
        _gate.Dispose();
    }
}
