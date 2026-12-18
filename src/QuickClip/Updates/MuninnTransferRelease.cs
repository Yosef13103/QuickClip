using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace QuickClip.Updates;

internal sealed record MuninnTransferRelease(Version Version, string Name, string Url, long Size, string Sha256)
{
    private const string Repository = "Yosef13103/Muninn";
    private const string Latest = "https://api.github.com/repos/" + Repository + "/releases/latest";
    internal const string InstallerProtocol = "Muninn setup (in-place update v1)";

    internal string FileVersion => Version.ToString(3) + ".0";

    internal bool MatchesInstaller(FileVersionInfo info) =>
        info.FileDescription?.TrimEnd(' ') == InstallerProtocol &&
        (info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart) ==
        (Version.Major, Version.Minor, Version.Build, 0);

    internal static async Task<MuninnTransferRelease> ReadLatestAsync(HttpClient client, CancellationToken token)
    {
        using var response = await client.GetAsync(Latest, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, token);
        return Parse(await response.Content.ReadAsStringAsync(token));
    }

    internal static MuninnTransferRelease Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        if (release.ValueKind != JsonValueKind.Object ||
            !FlagIsFalse(release, "draft") || !FlagIsFalse(release, "prerelease") ||
            ReadString(release, "tag_name") is not { Length: > 1 } tag || tag[0] != 'v' ||
            !Version.TryParse(tag[1..], out var version) || version.Build < 0 || version.Revision != -1 ||
            tag != $"v{version}" || ReadString(release, "html_url") != $"https://github.com/{Repository}/releases/tag/{tag}" ||
            !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The latest Muninn release is not a recognized stable release.");

        string name = $"Muninn-{version}-setup.exe";
        string url = $"https://github.com/{Repository}/releases/download/{tag}/{name}";
        var matches = assets.EnumerateArray().Where(asset => asset.ValueKind == JsonValueKind.Object &&
            ReadString(asset, "name") == name).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("The latest Muninn release must provide one Windows installer.");
        var setup = matches[0];
        if (ReadString(setup, "state") != "uploaded" || ReadString(setup, "browser_download_url") != url ||
            !setup.TryGetProperty("size", out var bytes) || bytes.ValueKind != JsonValueKind.Number ||
            !bytes.TryGetInt64(out long size) || size is <= 0 or > 2L * 1024 * 1024 * 1024 ||
            ReadString(setup, "digest") is not { Length: 71 } digest ||
            !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(Uri.IsHexDigit))
            throw new InvalidDataException("The latest Muninn installer has no verifiable download.");
        return new(version, name, url, size, digest[7..].ToUpperInvariant());
    }

    internal async Task<HttpResponseMessage> OpenInstallerAsync(HttpClient client, CancellationToken token)
    {
        var response = await client.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.OK) return response;
        using (response)
        {
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                throw new HttpRequestException("Could not download the Muninn installer.", null, response.StatusCode);
            if (response.Headers.Location is not { IsAbsoluteUri: true, IsDefaultPort: true, UserInfo: "", Fragment: "" } target ||
                target.Scheme != Uri.UriSchemeHttps ||
                target.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                throw new InvalidDataException("Muninn installer download redirected outside GitHub releases.");
            return await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token);
        }
    }

    private static string? ReadString(JsonElement value, string key) =>
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool FlagIsFalse(JsonElement value, string key) =>
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.False;
}
