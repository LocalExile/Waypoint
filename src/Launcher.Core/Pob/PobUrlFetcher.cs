using System.Text;
using System.Text.RegularExpressions;

namespace Waypoint.Pob;

/// <summary>
/// Optional, explicit-only fetcher for supported Path of Building sharing URLs.
/// Never invoked automatically during offline parsing or previewing.
/// </summary>
public static class PobUrlFetcher
{
    static readonly HttpClient Client = CreateClient();

    static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Waypoint-PoB-Importer/1.0");
        return client;
    }

    /// <summary>Returns true when <paramref name="input"/> is a supported HTTPS PoB sharing URL.</summary>
    public static bool IsSupportedUrl(string? input) =>
        !string.IsNullOrWhiteSpace(input) && TryResolveRawUrl(input.Trim(), out _, out _);

    /// <summary>
    /// Explicitly downloads a PoB share code from a supported sharing URL
    /// (<c>pobb.in</c>, <c>poe.ninja</c>, <c>maxroll.gg</c>, <c>pob.codes</c>, <c>pastebin.com</c>, <c>poedb.tw</c>).
    /// </summary>
    public static Task<string> FetchAsync(string url, CancellationToken ct = default) =>
        FetchAsync(url, Client, ct);

    internal static async Task<string> FetchAsync(string url, HttpClient client, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!TryResolveRawUrl(url.Trim(), out Uri? rawUri, out string? error))
            throw new ArgumentException(error ?? "Unsupported PoB sharing URL.", nameof(url));

        using var request = new HttpRequestMessage(HttpMethod.Get, rawUri);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Failed to fetch PoB code from {rawUri!.Host} (HTTP {(int)response.StatusCode}).");

        if (response.Content.Headers.ContentLength is long declared && declared > PobParser.MaximumCodeCharacters)
            throw new InvalidDataException("The fetched PoB code exceeds the 2 MiB size limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > PobParser.MaximumCodeCharacters)
                throw new InvalidDataException("The fetched PoB code exceeds the 2 MiB size limit.");
            memory.Write(buffer, 0, read);
        }

        string text = Encoding.UTF8.GetString(memory.ToArray()).Trim();
        if (text.Length == 0)
            throw new InvalidDataException($"The response from {rawUri!.Host} was empty.");
        if (text.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The URL on {rawUri!.Host} returned a web page instead of a raw PoB export code.");
        return text;
    }

    internal static bool TryResolveRawUrl(string url, out Uri? rawUri, out string? error)
    {
        rawUri = null;
        error = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            error = "The provided value is not a valid absolute URL.";
            return false;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Only HTTPS URLs are supported for explicit PoB fetching.";
            return false;
        }

        string host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
            host = host[4..];

        string path = uri.AbsolutePath.Trim('/');
        if (path.Length == 0)
        {
            error = $"The URL on {host} does not contain a build identifier.";
            return false;
        }

        switch (host)
        {
            case "pobb.in":
            {
                string id = path.EndsWith("/raw", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
                if (!Regex.IsMatch(id, @"^[A-Za-z0-9_-]+$"))
                {
                    error = "Invalid pobb.in build URL.";
                    return false;
                }
                rawUri = new Uri($"https://pobb.in/{id}/raw");
                return true;
            }
            case "pastebin.com":
            {
                string id = path.StartsWith("raw/", StringComparison.OrdinalIgnoreCase) ? path[4..] : path;
                if (!Regex.IsMatch(id, @"^[A-Za-z0-9]+$"))
                {
                    error = "Invalid pastebin.com URL.";
                    return false;
                }
                rawUri = new Uri($"https://pastebin.com/raw/{id}");
                return true;
            }
            case "poe.ninja":
            {
                var m = Regex.Match(path, @"^pob/([A-Za-z0-9_-]+)(?:/raw)?$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    rawUri = new Uri($"https://poe.ninja/pob/raw/{m.Groups[1].Value}");
                    return true;
                }
                var mRaw = Regex.Match(path, @"^pob/raw/([A-Za-z0-9_-]+)$", RegexOptions.IgnoreCase);
                if (mRaw.Success)
                {
                    rawUri = new Uri($"https://poe.ninja/pob/raw/{mRaw.Groups[1].Value}");
                    return true;
                }
                error = "Unsupported poe.ninja URL format. Use a poe.ninja/pob/<id> link or paste the PoB export code directly.";
                return false;
            }
            case "maxroll.gg":
            {
                var m = Regex.Match(path, @"^poe/pob/([A-Za-z0-9_-]+)$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    rawUri = new Uri($"https://maxroll.gg/poe/api/pob/{m.Groups[1].Value}");
                    return true;
                }
                var mApi = Regex.Match(path, @"^poe/api/pob/([A-Za-z0-9_-]+)$", RegexOptions.IgnoreCase);
                if (mApi.Success)
                {
                    rawUri = new Uri($"https://maxroll.gg/poe/api/pob/{mApi.Groups[1].Value}");
                    return true;
                }
                error = "Unsupported maxroll.gg URL format. Use a maxroll.gg/poe/pob/<id> link.";
                return false;
            }
            case "pob.codes":
            {
                string id = path.StartsWith("raw/", StringComparison.OrdinalIgnoreCase) ? path[4..]
                    : path.EndsWith("/raw", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
                if (!Regex.IsMatch(id, @"^[A-Za-z0-9_-]+$"))
                {
                    error = "Invalid pob.codes URL.";
                    return false;
                }
                rawUri = new Uri($"https://pob.codes/{id}/raw");
                return true;
            }
            case "poedb.tw":
            {
                var m = Regex.Match(path, @"^(?:[a-z]{2}/)?pob/([A-Za-z0-9_-]+)(?:/raw)?$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    rawUri = new Uri($"https://poedb.tw/pob/{m.Groups[1].Value}/raw");
                    return true;
                }
                error = "Unsupported poedb.tw URL format. Use a poedb.tw/pob/<id> link.";
                return false;
            }
            default:
                error = $"Unsupported PoB host '{host}'. Supported hosts: pobb.in, poe.ninja, maxroll.gg, pob.codes, pastebin.com, poedb.tw.";
                return false;
        }
    }
}
