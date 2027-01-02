using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Launcher.Core;

/// <summary>
/// A file of a GitHub release has two addresses: its download link (github.com/&lt;owner&gt;/&lt;repo&gt;/releases/download/&lt;tag&gt;/&lt;name&gt;),
/// which is what a browser uses, and its asset in GitHub's API (api.github.com/repos/…/releases/assets/&lt;id&gt;, asked for as
/// application/octet-stream). They are served by different parts of GitHub: on 2026-11-08 the download links answered 504
/// Gateway Time-out for minutes while the API served the same files. So a download link that fails with a server error or a
/// time-out is tried once more through the API. Anything else (404, a stop) is the caller's, as before.
/// </summary>
public static partial class GitHubDownload
{
    [GeneratedRegex(@"\Ahttps://github\.com/([^/]+)/([^/]+)/releases/download/([^/]+)/([^/?#]+)\z")]
    private static partial Regex DownloadLink();

    /// <summary>The response for <paramref name="url"/>, headers read; through the API when the download link fails as above.
    /// The caller checks its status and disposes it.</summary>
    public static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, CancellationToken stop = default)
    {
        bool fallback = DownloadLink().IsMatch(url);
        try
        {
            var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop);
            if (!fallback || (int)response.StatusCode < 500) return response;
            response.Dispose();
        }
        catch (HttpRequestException) when (fallback) { }
        catch (TaskCanceledException) when (fallback && !stop.IsCancellationRequested) { }
        return await ThroughApiAsync(client, url, stop);
    }

    /// <summary>A small file (a .sha256) as text, as <see cref="GetAsync"/> fetches it, limited to 64 KB.</summary>
    public static Task<string> GetStringAsync(HttpClient client, string url, CancellationToken stop = default) =>
        GetStringAsync(client, url, 64 * 1024, stop);

    /// <summary>As <see cref="GetStringAsync(HttpClient, string, CancellationToken)"/>, refusing a response larger than
    /// <paramref name="maxBytes"/> instead of reading it all into memory.</summary>
    public static async Task<string> GetStringAsync(HttpClient client, string url, int maxBytes, CancellationToken stop = default)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var response = await GetAsync(client, url, stop);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException(L.Text("the downloaded text is larger than {0} bytes", maxBytes));
        await using var input = await response.Content.ReadAsStreamAsync(stop);
        using var bytes = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await input.ReadAsync(buffer, stop)) > 0)
        {
            if (bytes.Length + read > maxBytes)
                throw new InvalidDataException(L.Text("the downloaded text is larger than {0} bytes", maxBytes));
            bytes.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
    }

    /// <summary>The same file through the API: the release by its tag, the asset by its name, then the asset itself.</summary>
    static async Task<HttpResponseMessage> ThroughApiAsync(HttpClient client, string url, CancellationToken stop)
    {
        var link = DownloadLink().Match(url);
        string owner = link.Groups[1].Value, repo = link.Groups[2].Value, tag = Uri.UnescapeDataString(link.Groups[3].Value), name = Uri.UnescapeDataString(link.Groups[4].Value);
        string? asset = null;
        using (var release = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{owner}/{repo}/releases/tags/{Uri.EscapeDataString(tag)}"))
        {
            release.Options.Set(GitHubHttpHandler.BypassCacheKey, true);
            release.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var answer = await client.SendAsync(release, stop);
            answer.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(stop));
            if (document.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                foreach (var a in assets.EnumerateArray())
                    if (a.TryGetProperty("name", out var n) && n.GetString() == name && a.TryGetProperty("url", out var u)) asset = u.GetString();
        }
        if (asset is null) throw new HttpRequestException(L.Text("{0} could not be downloaded from GitHub; try again later.", name));
        // The response refers to its request: it stays with it.
        var request = new HttpRequestMessage(HttpMethod.Get, asset);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
    }
}
