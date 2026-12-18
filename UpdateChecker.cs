using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace Pulse;

/// <summary>
/// Lightweight GitHub Releases update checker (no auto-downloading, just
/// compares the running assembly version against the latest GitHub release tag).
/// </summary>
public static class UpdateChecker
{
    private const string LatestReleaseApi =
        "https://api.github.com/repos/uyarbekir-creator/Pulse/releases/latest";

    public const string ReleasesPageUrl =
        "https://github.com/uyarbekir-creator/Pulse/releases";

    public readonly record struct UpdateInfo(
        bool Success,
        bool UpdateAvailable,
        string CurrentVersion,
        string LatestVersion,
        string ReleaseUrl);

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? new Version(1, 0, 0) : new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static async Task<UpdateInfo> CheckAsync()
    {
        Version current = CurrentVersion;
        string currentStr = $"v{current.Major}.{current.Minor}.{current.Build}";

        try
        {
            using var http = Ipv4Http.Create(10);
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            req.Headers.UserAgent.ParseAdd($"PulseAIO/{current.Major}.{current.Minor}.{current.Build}");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                return new UpdateInfo(false, false, currentStr, currentStr, ReleasesPageUrl);

            string json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
            string url = root.TryGetProperty("html_url", out var u) ? (u.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;

            Version? latest = ParseTagVersion(tag);
            if (latest == null)
                return new UpdateInfo(false, false, currentStr, currentStr, url);

            string latestStr = $"v{latest.Major}.{latest.Minor}.{latest.Build}";
            bool newer = latest > current;
            return new UpdateInfo(true, newer, currentStr, latestStr, url);
        }
        catch
        {
            return new UpdateInfo(false, false, currentStr, currentStr, ReleasesPageUrl);
        }
    }

    private static Version? ParseTagVersion(string tag)
    {
        string clean = tag.Trim().TrimStart('v', 'V');
        int dash = clean.IndexOf('-');
        if (dash >= 0) clean = clean[..dash];
        return Version.TryParse(clean, out var v)
            ? new Version(v.Major, v.Minor, Math.Max(0, v.Build))
            : null;
    }
}
