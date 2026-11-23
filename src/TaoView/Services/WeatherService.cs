using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using TaoView.Models;

namespace TaoView.Services;

/// <summary>
/// Real Chinese City / District geolocation + Open-Meteo weather service:
/// 1) Auto-location (city == "auto"): direct domestic IP lookup (UseProxy=false to bypass foreign TUN/proxy exit IPs)
///    via Tencent ip2city (UTF-8) -&gt; PConline (GBK) -&gt; ip-api.com, formatting "城市 · 区县" or "城市" (e.g. "深圳市").
/// 2) Coordinates: Open-Meteo Geocoding API (language=zh) for both auto-located Chinese names and manual user input.
/// 3) Weather: Open-Meteo Forecast API (WMO standard codes -&gt; 100% Chinese condition text, temp, high/low, humidity, wind),
///    with wttr.in fallback and normalized temperatures (never "-0°").
/// </summary>
public sealed class WeatherService : IWeatherService
{
    private static readonly HttpClient DirectHttp;
    private static readonly HttpClient DefaultHttp;

    private static readonly Dictionary<int, (string ZhText, string Kind, string Icon)> WmoCodeTable = new()
    {
        [0] = ("晴", "Sun", "☀"),
        [1] = ("晴间多云", "CloudSun", "🌤"),
        [2] = ("多云", "CloudSun", "⛅"),
        [3] = ("阴", "Cloud", "☁"),
        [45] = ("雾", "Fog", "🌫"),
        [48] = ("冻雾", "Fog", "🌫"),
        [51] = ("小毛毛雨", "Rain", "🌦"),
        [53] = ("毛毛雨", "Rain", "🌦"),
        [55] = ("浓毛毛雨", "Rain", "🌧"),
        [56] = ("冻毛毛雨", "Rain", "🌧"),
        [57] = ("强冻毛毛雨", "Rain", "🌧"),
        [61] = ("小雨", "Rain", "🌧"),
        [63] = ("中雨", "Rain", "🌧"),
        [65] = ("大雨", "Rain", "🌧"),
        [66] = ("冻雨", "Rain", "🌧"),
        [67] = ("强冻雨", "Rain", "🌧"),
        [71] = ("小雪", "Snow", "🌨"),
        [73] = ("中雪", "Snow", "❄"),
        [75] = ("大雪", "Snow", "❄"),
        [77] = ("雪粒", "Snow", "❄"),
        [80] = ("小阵雨", "Rain", "🌦"),
        [81] = ("阵雨", "Rain", "🌧"),
        [82] = ("强阵雨", "Rain", "🌧"),
        [85] = ("小阵雪", "Snow", "🌨"),
        [86] = ("强阵雪", "Snow", "❄"),
        [95] = ("雷阵雨", "Thunder", "⛈"),
        [96] = ("雷阵雨伴冰雹", "Thunder", "⛈"),
        [99] = ("强雷阵雨", "Thunder", "⛈")
    };

    private WeatherInfo? _cached;
    private string _cachedCityKey = string.Empty;
    private DateTime _cachedAt = DateTime.MinValue;

    static WeatherService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        DirectHttp = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
        DirectHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) TaoView/2.0");

        DefaultHttp = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        DefaultHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) TaoView/2.0");
    }

    public async Task<WeatherInfo> GetWeatherAsync(string city = "auto", bool forceRefresh = false)
    {
        string normalized = string.IsNullOrWhiteSpace(city) ? "auto" : city.Trim();
        if (!forceRefresh && _cached is not null &&
            string.Equals(_cachedCityKey, normalized, StringComparison.OrdinalIgnoreCase) &&
            (DateTime.UtcNow - _cachedAt).TotalMinutes < 30)
        {
            return _cached;
        }

        try
        {
            string displayLocation;
            string searchQuery;
            double? lat = null;
            double? lon = null;

            if (normalized.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                var geo = await DetectChineseLocationAsync().ConfigureAwait(false);
                if (geo is not null)
                {
                    displayLocation = geo.DisplayName;
                    searchQuery = geo.SearchName;
                    lat = geo.Lat;
                    lon = geo.Lon;
                }
                else
                {
                    displayLocation = "本地";
                    searchQuery = string.Empty;
                }
            }
            else
            {
                displayLocation = normalized;
                searchQuery = normalized;
            }

            // Resolve coordinates via Open-Meteo Geocoding when lat/lon not yet known
            if ((lat is null || lon is null) && !string.IsNullOrWhiteSpace(searchQuery))
            {
                var coords = await GeocodeLocationAsync(searchQuery).ConfigureAwait(false);
                if (coords is not null)
                {
                    lat = coords.Value.Lat;
                    lon = coords.Value.Lon;
                    if (displayLocation == "本地" && !string.IsNullOrWhiteSpace(coords.Value.LocalizedName))
                    {
                        displayLocation = coords.Value.LocalizedName;
                    }
                }
            }

            if (lat is not null && lon is not null)
            {
                var openMeteo = await FetchOpenMeteoAsync(lat.Value, lon.Value, displayLocation).ConfigureAwait(false);
                if (openMeteo is not null)
                {
                    _cached = openMeteo;
                    _cachedCityKey = normalized;
                    _cachedAt = DateTime.UtcNow;
                    return openMeteo;
                }
            }

            // Final fallback: wttr.in using resolved Chinese city name
            var fallback = await FetchWttrFallbackAsync(searchQuery, displayLocation).ConfigureAwait(false);
            if (fallback is not null)
            {
                _cached = fallback;
                _cachedCityKey = normalized;
                _cachedAt = DateTime.UtcNow;
                return fallback;
            }
        }
        catch { }

        return _cached ?? new WeatherInfo
        {
            City = normalized.Equals("auto", StringComparison.OrdinalIgnoreCase) ? "离线" : normalized,
            TemperatureC = 22,
            HighTempC = 25,
            LowTempC = 17,
            WeatherCode = "2",
            WeatherKind = "CloudSun",
            ConditionText = "多云",
            ConditionIcon = "⛅",
            HumidityPercent = 48,
            WindKph = 6,
            UpdatedAt = DateTime.Now,
            IsFallback = true
        };
    }

    private sealed record DetectedLocation(string DisplayName, string SearchName, double? Lat, double? Lon);

    private static async Task<DetectedLocation?> DetectChineseLocationAsync()
    {
        // 1. Tencent ip2city (UTF-8 JSON, direct CN route -> accurate ISP city & district even when VPN/proxy is active)
        foreach (var client in new[] { DirectHttp, DefaultHttp })
        {
            try
            {
                string json = await client.GetStringAsync("https://r.inews.qq.com/api/ip2city?otype=json").ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string city = GetStr(root, "city");
                string district = GetStr(root, "district");
                string province = GetStr(root, "province");

                var formatted = FormatChineseCityDistrict(province, city, district);
                if (formatted is not null)
                {
                    return new DetectedLocation(formatted.Value.Display, formatted.Value.Search, null, null);
                }
            }
            catch { }
        }

        // 2. PConline ipJson (GBK, direct CN route -> accurate city & region)
        foreach (var client in new[] { DirectHttp, DefaultHttp })
        {
            try
            {
                byte[] raw = await client.GetByteArrayAsync("https://whois.pconline.com.cn/ipJson.jsp?json=true").ConfigureAwait(false);
                string json = Encoding.GetEncoding(936).GetString(raw).Trim();
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string city = GetStr(root, "city");
                string region = GetStr(root, "region");
                string pro = GetStr(root, "pro");

                var formatted = FormatChineseCityDistrict(pro, city, region);
                if (formatted is not null)
                {
                    return new DetectedLocation(formatted.Value.Display, formatted.Value.Search, null, null);
                }
            }
            catch { }
        }

        // 3. International fallback: ip-api.com (lang=zh-CN)
        try
        {
            string json = await DefaultHttp.GetStringAsync("http://ip-api.com/json/?lang=zh-CN").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string city = GetStr(root, "city");
            string regionName = GetStr(root, "regionName");
            double? lat = root.TryGetProperty("lat", out var la) && la.TryGetDouble(out var lv) ? lv : null;
            double? lon = root.TryGetProperty("lon", out var lo) && lo.TryGetDouble(out var lov) ? lov : null;
            if (!string.IsNullOrWhiteSpace(city))
            {
                return new DetectedLocation(city, city, lat, lon);
            }
            if (!string.IsNullOrWhiteSpace(regionName))
            {
                return new DetectedLocation(regionName, regionName, lat, lon);
            }
        }
        catch { }

        return null;
    }

    private static (string Display, string Search)? FormatChineseCityDistrict(string province, string city, string district)
    {
        province = province.Trim();
        city = city.Trim();
        district = district.Trim();

        if (!string.IsNullOrEmpty(city) && !string.IsNullOrEmpty(district) &&
            !string.Equals(city, district, StringComparison.OrdinalIgnoreCase) &&
            !city.Contains(district, StringComparison.OrdinalIgnoreCase))
        {
            string shortCity = city.EndsWith("市", StringComparison.Ordinal) && city.Length >= 3 ? city[..^1] : city;
            return ($"{shortCity} · {district}", district.Length >= 2 ? district : shortCity);
        }

        if (!string.IsNullOrEmpty(city))
        {
            return (city, city);
        }

        if (!string.IsNullOrEmpty(province))
        {
            return (province, province);
        }

        return null;
    }

    private static async Task<(double Lat, double Lon, string LocalizedName)?> GeocodeLocationAsync(string query)
    {
        // Try both exact query and stripped administrative suffix ("深圳市" -> "深圳")
        var candidates = new List<string> { query.Trim() };
        string trimmed = query.Trim();
        if (trimmed.Contains('·'))
        {
            var parts = trimmed.Split('·', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2)
            {
                candidates.Add(parts[1]);
                candidates.Add(parts[0]);
            }
        }
        if (trimmed.Length >= 3 && (trimmed.EndsWith("市") || trimmed.EndsWith("区") || trimmed.EndsWith("县")))
        {
            candidates.Add(trimmed[..^1]);
        }

        foreach (string q in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(q)}&count=1&language=zh";
            foreach (var client in new[] { DefaultHttp, DirectHttp })
            {
                try
                {
                    string json = await client.GetStringAsync(url).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("results", out var res) && res.GetArrayLength() > 0)
                    {
                        var first = res[0];
                        double lat = first.GetProperty("latitude").GetDouble();
                        double lon = first.GetProperty("longitude").GetDouble();
                        string name = GetStr(first, "name");
                        return (lat, lon, name);
                    }
                }
                catch { }
            }
        }

        return null;
    }

    private static async Task<WeatherInfo?> FetchOpenMeteoAsync(double lat, double lon, string displayCity)
    {
        string latStr = lat.ToString("0.####", CultureInfo.InvariantCulture);
        string lonStr = lon.ToString("0.####", CultureInfo.InvariantCulture);
        string url = $"https://api.open-meteo.com/v1/forecast?latitude={latStr}&longitude={lonStr}" +
                     "&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m" +
                     "&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1";

        foreach (var client in new[] { DefaultHttp, DirectHttp })
        {
            try
            {
                string json = await client.GetStringAsync(url).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var current = doc.RootElement.GetProperty("current");

                double tempC = current.GetProperty("temperature_2m").GetDouble();
                int humidity = (int)Math.Round(current.GetProperty("relative_humidity_2m").GetDouble());
                int wmo = current.GetProperty("weather_code").GetInt32();
                double windKph = Math.Round(current.GetProperty("wind_speed_10m").GetDouble(), 1);

                double highC = tempC + 3;
                double lowC = tempC - 3;
                if (doc.RootElement.TryGetProperty("daily", out var daily))
                {
                    if (daily.TryGetProperty("temperature_2m_max", out var mxArr) && mxArr.GetArrayLength() > 0)
                        highC = mxArr[0].GetDouble();
                    if (daily.TryGetProperty("temperature_2m_min", out var mnArr) && mnArr.GetArrayLength() > 0)
                        lowC = mnArr[0].GetDouble();
                }

                var (zhText, kind, icon) = WmoCodeTable.TryGetValue(wmo, out var mapped)
                    ? mapped
                    : ("多云", "CloudSun", "⛅");

                return new WeatherInfo
                {
                    City = displayCity,
                    TemperatureC = NormalizeTemp(tempC),
                    HighTempC = NormalizeTemp(highC),
                    LowTempC = NormalizeTemp(lowC),
                    WeatherCode = wmo.ToString(CultureInfo.InvariantCulture),
                    WeatherKind = kind,
                    ConditionText = zhText,
                    ConditionIcon = icon,
                    HumidityPercent = Math.Clamp(humidity, 0, 100),
                    WindKph = windKph,
                    UpdatedAt = DateTime.Now,
                    IsFallback = false
                };
            }
            catch { }
        }

        return null;
    }

    private static async Task<WeatherInfo?> FetchWttrFallbackAsync(string query, string displayCity)
    {
        try
        {
            string target = string.IsNullOrWhiteSpace(query) ? string.Empty : Uri.EscapeDataString(query);
            string url = $"https://wttr.in/{target}?format=j1&lang=zh";
            using var resp = await DefaultHttp.GetAsync(url).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

            var current = doc.RootElement.GetProperty("current_condition")[0];
            double tempC = double.TryParse(current.GetProperty("temp_C").GetString(), out var t) ? t : 22;
            int humidity = int.TryParse(current.GetProperty("humidity").GetString(), out var h) ? h : 50;
            double wind = double.TryParse(current.GetProperty("windspeedKmph").GetString(), out var w) ? w : 10;
            string code = current.GetProperty("weatherCode").GetString() ?? "113";

            double highC = tempC + 3;
            double lowC = tempC - 3;
            if (doc.RootElement.TryGetProperty("weather", out var days) && days.GetArrayLength() > 0)
            {
                var today = days[0];
                if (today.TryGetProperty("maxtempC", out var maxEl) && double.TryParse(maxEl.GetString(), out var mx)) highC = mx;
                if (today.TryGetProperty("mintempC", out var minEl) && double.TryParse(minEl.GetString(), out var mn)) lowC = mn;
            }

            string zh = code == "113" ? "晴" : code == "116" ? "多云" : code is "119" or "122" ? "阴" : "多云";
            string kind = code == "113" ? "Sun" : code == "116" ? "CloudSun" : code is "119" or "122" ? "Cloud" : "CloudSun";

            return new WeatherInfo
            {
                City = displayCity,
                TemperatureC = NormalizeTemp(tempC),
                HighTempC = NormalizeTemp(highC),
                LowTempC = NormalizeTemp(lowC),
                WeatherCode = code,
                WeatherKind = kind,
                ConditionText = zh,
                ConditionIcon = kind == "Sun" ? "☀" : "⛅",
                HumidityPercent = humidity,
                WindKph = wind,
                UpdatedAt = DateTime.Now,
                IsFallback = false
            };
        }
        catch
        {
            return null;
        }
    }

    private static string GetStr(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static double NormalizeTemp(double v) => Math.Abs(v) < 0.5 ? 0 : Math.Round(v);
}
