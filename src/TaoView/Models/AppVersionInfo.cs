using System.Reflection;

namespace TaoView.Models;

/// <summary>
/// Single source of truth for TaoView's running semantic version and GitHub release coordinates.
/// </summary>
public static class AppVersionInfo
{
    public const string DefaultRepository = "ra1nzzz/TaoView-RC";
    public const string RepositoryWebUrl = "https://github.com/ra1nzzz/TaoView-RC";
    public const string ReleasesWebUrl = "https://github.com/ra1nzzz/TaoView-RC/releases";

    public const string AuthorName = "弈韬";
    public const string AuthorGitHubUrl = "https://github.com/ra1nzzz";
    public const string AuthorXUrl = "https://x.com/yitaoreal";
    public const string AuthorWebsiteUrl = "https://ytaiv.com";

    public static string CurrentVersion { get; } = ResolveCurrentVersion();

    private static string ResolveCurrentVersion()
    {
        var asm = typeof(AppVersionInfo).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plus = infoVer.IndexOf('+');
            string clean = (plus > 0 ? infoVer[..plus] : infoVer).Trim().TrimStart('v', 'V');
            if (!string.IsNullOrWhiteSpace(clean))
                return clean;
        }

        Version? v = asm.GetName().Version;
        if (v is not null)
        {
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }

        return "2.3.0";
    }
}
