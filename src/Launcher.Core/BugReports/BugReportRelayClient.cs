using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Launcher.Core.BugReports;

public sealed record BugReportSendResult(
    bool Ok,
    int? StatusCode,
    int? IssueNumber,
    string? IssueUrl,
    string? Error,
    int? RetryAfterSeconds = null);

/// <summary>
/// Posts redacted bug reports to the configurable <c>bug-relay</c> endpoint (<c>POST /v1/reports</c>).
/// Single attempt (no auto-retry), bounded 10-second timeout, updates local report status to Reported or Failed.
/// </summary>
public sealed class BugReportRelayClient
{
    public const string EnvRelayUrlVariable = "LOCALEXILE_BUG_RELAY_URL";
    public const string DefaultRelayUrl = "https://localexile-bug-relay.localexile.workers.dev/v1/reports";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    static readonly HttpClient SharedHttp = CreateDefaultHttpClient();

    readonly HttpClient _http;
    readonly TimeSpan _timeout;

    public BugReportRelayClient(HttpClient? httpClient = null, TimeSpan? timeout = null)
    {
        _http = httpClient ?? SharedHttp;
        _timeout = timeout ?? DefaultTimeout;
    }

    static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Waypoint", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    /// <summary>
    /// Resolves the active relay endpoint URL from env (<c>LOCALEXILE_BUG_RELAY_URL</c>), optional Settings field,
    /// or <see cref="DefaultRelayUrl"/> when neither is set.
    /// Returns <c>null</c> when explicitly disabled ("off"/"disabled"/"none"/"false"/"0") or invalid.
    /// </summary>
    public static string? ResolveEndpoint(string? settingsUrl, string? envOverride = null)
    {
        string? raw = envOverride ?? Environment.GetEnvironmentVariable(EnvRelayUrlVariable);
        if (string.IsNullOrWhiteSpace(raw)) raw = settingsUrl;
        if (string.IsNullOrWhiteSpace(raw)) raw = DefaultRelayUrl;

        string trimmed = raw.Trim();
        if (trimmed.Equals("off", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("disabled", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("0", StringComparison.Ordinal))
            return null;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        bool isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        bool isLocalHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));
        if (!isHttps && !isLocalHttp) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;
        return uri.AbsoluteUri;
    }

    /// <summary>
    /// Builds the redacted, length-bounded JSON payload for <c>POST /v1/reports</c>.
    /// </summary>
    public static (string? Json, string? ValidationError) BuildPayloadJson(
        BugReportDocument report,
        IEnumerable<string>? privateNames = null,
        IEnumerable<string>? privatePaths = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var scrubbed = BugReportRedactor.RedactReport(report, privateNames, privatePaths);
        string summary = (scrubbed.Summary ?? "").Trim();
        if (summary.Length < BugReportLimits.MinSummaryLength)
            return (null, $"Summary must be at least {BugReportLimits.MinSummaryLength} characters.");
        if (summary.Length > BugReportLimits.MaxSummaryLength)
            summary = summary[..BugReportLimits.MaxSummaryLength];

        var payload = new RelayPayload
        {
            SchemaVersion = BugReportLimits.SchemaVersion,
            Id = scrubbed.Id,
            Source = BugReportSource.IsValid(scrubbed.Source) ? scrubbed.Source : BugReportSource.Waypoint,
            Category = BugReportCategory.IsValid(scrubbed.Category) ? scrubbed.Category : BugReportCategory.Other,
            Summary = summary,
            Description = Truncate(scrubbed.Description ?? "", BugReportLimits.MaxDescriptionLength),
            Environment = scrubbed.Environment,
            Area = scrubbed.Area,
            PobCode = TruncateNullable(scrubbed.PobCode, BugReportLimits.MaxPobCodeLength),
            Diagnostics = scrubbed.Diagnostics is null ? null : new BugReportDiagnostics
            {
                PacketHistory = TruncateNullable(scrubbed.Diagnostics.PacketHistory, BugReportLimits.MaxPacketHistoryLength),
                ServerTrace = TruncateNullable(scrubbed.Diagnostics.ServerTrace, BugReportLimits.MaxServerTraceLength),
                ExtraLogs = TruncateNullable(scrubbed.Diagnostics.ExtraLogs, BugReportLimits.MaxExtraLogsLength),
            },
        };

        string json = JsonSerializer.Serialize(payload, BugReportJson.CompactOptions);
        if (Encoding.UTF8.GetByteCount(json) > BugReportLimits.MaxRelayPayloadBytes)
        {
            // Trim diagnostic logs progressively to stay under the 60 KiB relay limit.
            if (payload.Diagnostics is not null)
            {
                payload.Diagnostics.ExtraLogs = null;
                json = JsonSerializer.Serialize(payload, BugReportJson.CompactOptions);
            }
            if (Encoding.UTF8.GetByteCount(json) > BugReportLimits.MaxRelayPayloadBytes && payload.Diagnostics is not null)
            {
                payload.Diagnostics.ServerTrace = TruncateNullable(payload.Diagnostics.ServerTrace, 4_000);
                payload.Diagnostics.PacketHistory = TruncateNullable(payload.Diagnostics.PacketHistory, 4_000);
                json = JsonSerializer.Serialize(payload, BugReportJson.CompactOptions);
            }
            if (Encoding.UTF8.GetByteCount(json) > BugReportLimits.MaxRelayPayloadBytes)
                return (null, $"Payload exceeds the {BugReportLimits.MaxRelayPayloadBytes} byte relay limit.");
        }

        return (json, null);
    }

    public async Task<BugReportSendResult> SendAsync(
        BugReportDocument report,
        string endpointUrl,
        BugReportStore? store = null,
        IEnumerable<string>? privateNames = null,
        IEnumerable<string>? privatePaths = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);

        string? resolved = string.IsNullOrWhiteSpace(endpointUrl)
            ? null
            : ResolveEndpoint(endpointUrl, envOverride: "");
        if (resolved is null)
            return RecordFailure(report, store, null, "Bug report relay endpoint is not configured or invalid.");

        var (payloadJson, validationError) = BuildPayloadJson(report, privateNames, privatePaths);
        if (validationError is not null || payloadJson is null)
            return RecordFailure(report, store, null, validationError ?? "Invalid bug report payload.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, resolved)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
            };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;

            if (status is 200 or 201)
            {
                var ok = ParseSuccess(body);
                if (ok is null)
                    return RecordFailure(report, store, status, "Relay returned an invalid success response.");

                report.Status = BugReportStatus.Reported;
                report.Submission = new BugReportSubmission
                {
                    AttemptedUtc = DateTimeOffset.UtcNow,
                    IssueNumber = ok.IssueNumber,
                    IssueUrl = ok.IssueUrl,
                    LastError = null,
                };
                store?.Save(report);
                return new BugReportSendResult(true, status, ok.IssueNumber, ok.IssueUrl, null);
            }

            var (errorMessage, retryAfter) = ParseError(status, body);
            return RecordFailure(report, store, status, errorMessage, retryAfter);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return RecordFailure(report, store, null, $"Request timed out after {(int)_timeout.TotalSeconds}s.");
        }
        catch (HttpRequestException ex)
        {
            return RecordFailure(report, store, null, "Network error: " + ex.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return RecordFailure(report, store, null, ex.Message);
        }
    }

    static BugReportSendResult RecordFailure(
        BugReportDocument report,
        BugReportStore? store,
        int? statusCode,
        string error,
        int? retryAfterSeconds = null)
    {
        report.Status = BugReportStatus.Failed;
        report.Submission = new BugReportSubmission
        {
            AttemptedUtc = DateTimeOffset.UtcNow,
            IssueNumber = report.Submission?.IssueNumber,
            IssueUrl = report.Submission?.IssueUrl,
            LastError = error,
        };
        store?.Save(report);
        return new BugReportSendResult(false, statusCode, null, null, error, retryAfterSeconds);
    }

    static RelaySuccessResponse? ParseSuccess(string body)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<RelaySuccessResponse>(body, BugReportJson.Options);
            if (parsed is null || parsed.IssueNumber is not > 0 || string.IsNullOrWhiteSpace(parsed.IssueUrl))
                return null;
            return parsed;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static (string Error, int? RetryAfterSeconds) ParseError(int statusCode, string body)
    {
        string? serverError = null;
        int? retryAfter = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                var parsed = JsonSerializer.Deserialize<RelayErrorResponse>(body, BugReportJson.Options);
                serverError = parsed?.Error;
                retryAfter = parsed?.RetryAfterSeconds;
            }
        }
        catch (JsonException) { }

        string detail = !string.IsNullOrWhiteSpace(serverError) ? serverError.Trim() : $"HTTP {statusCode}";
        if (statusCode == 429 && retryAfter is > 0)
            return ($"Rate limited ({detail}). Retry after {retryAfter}s.", retryAfter);
        return ($"HTTP {statusCode}: {detail}", retryAfter);
    }

    static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    static string? TruncateNullable(string? value, int maxLength) =>
        value is null ? null : (value.Length <= maxLength ? value : value[..maxLength]);

    sealed class RelayPayload
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("source")] public string Source { get; set; } = "";
        [JsonPropertyName("category")] public string Category { get; set; } = "";
        [JsonPropertyName("summary")] public string Summary { get; set; } = "";
        [JsonPropertyName("description")] public string Description { get; set; } = "";
        [JsonPropertyName("environment")] public BugReportEnvironment? Environment { get; set; }
        [JsonPropertyName("area")] public BugReportArea? Area { get; set; }
        [JsonPropertyName("pobCode")] public string? PobCode { get; set; }
        [JsonPropertyName("diagnostics")] public BugReportDiagnostics? Diagnostics { get; set; }
    }

    sealed class RelaySuccessResponse
    {
        [JsonPropertyName("issueNumber")] public int? IssueNumber { get; set; }
        [JsonPropertyName("issueUrl")] public string? IssueUrl { get; set; }
    }

    sealed class RelayErrorResponse
    {
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("retryAfterSeconds")] public int? RetryAfterSeconds { get; set; }
    }
}
