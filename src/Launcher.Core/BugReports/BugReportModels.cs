using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Launcher.Core.BugReports;

public static class BugReportStatus
{
    public const string Draft = "Draft";
    public const string Reported = "Reported";
    public const string Failed = "Failed";

    public static bool IsValid(string? status) =>
        status is Draft or Reported or Failed;
}

public static class BugReportSource
{
    public const string InGame = "in-game";
    public const string Waypoint = "waypoint";
    public const string Crash = "crash";

    public static bool IsValid(string? source) =>
        source is InGame or Waypoint or Crash;
}

public static class BugReportCategory
{
    public const string Gameplay = "gameplay";
    public const string Combat = "combat";
    public const string Quest = "quest";
    public const string Ui = "ui";
    public const string Crash = "crash";
    public const string Other = "other";

    public static IReadOnlyList<string> All { get; } =
        [Gameplay, Combat, Quest, Ui, Crash, Other];

    public static bool IsValid(string? category) =>
        category is Gameplay or Combat or Quest or Ui or Crash or Other;
}

public static class BugReportLimits
{
    public const int SchemaVersion = 1;
    public const int MaxFileBytes = 256 * 1024;
    public const int MaxRelayPayloadBytes = 60 * 1024;
    public const int RetentionCap = 100;
    public const int MinSummaryLength = 3;
    public const int MaxSummaryLength = 200;
    public const int MaxDescriptionLength = 8_000;
    public const int MaxPobCodeLength = 24_000;
    public const int MaxPacketHistoryLength = 12_000;
    public const int MaxServerTraceLength = 12_000;
    public const int MaxExtraLogsLength = 8_000;
}

public static class BugReportId
{
    static readonly Regex Pattern = new(@"\Abr-\d{8}-\d{6}-[0-9a-z]{4}\z", RegexOptions.CultureInvariant);

    /// <summary>Returns the trailing 4-character short code from a valid report ID
    /// (e.g. <c>k4m9</c> from <c>br-20260412-143022-k4m9</c>), or empty if invalid.</summary>
    public static string ShortCode(string? id) =>
        IsValid(id) ? id![^4..] : "";

    public static string Generate(DateTimeOffset? utcNow = null)
    {
        var now = (utcNow ?? DateTimeOffset.UtcNow).ToUniversalTime();
        Span<byte> random = stackalloc byte[2];
        RandomNumberGenerator.Fill(random);
        return $"br-{now:yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(random)}";
    }

    public static bool IsValid(string? id) =>
        !string.IsNullOrEmpty(id) && Pattern.IsMatch(id);
}

public static class BugReportUrl
{
    public const string AllowedIssueUrlPrefix = "https://github.com/LocalExile/bug-reports/issues/";

    static readonly Regex GitHubIssuePath = new(
        @"\A/LocalExile/bug-reports/issues/[1-9]\d*\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Validates that an issue URL is a safe HTTPS GitHub issue link under
    /// <c>https://github.com/LocalExile/bug-reports/issues/&lt;number&gt;</c>.</summary>
    public static bool IsValidGitHubIssueUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        return GitHubIssuePath.IsMatch(uri.AbsolutePath);
    }

    /// <summary>Returns the trimmed URL when it passes <see cref="IsValidGitHubIssueUrl"/>, otherwise <c>null</c>.</summary>
    public static string? NormalizeValidGitHubIssueUrl(string? url) =>
        IsValidGitHubIssueUrl(url) ? url!.Trim() : null;
}

public static class BugReportJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        AllowDuplicateProperties = false,
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static JsonSerializerOptions CompactOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        AllowDuplicateProperties = false,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public sealed class BugReportDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = BugReportLimits.SchemaVersion;

    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("createdUtc")]
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("status")]
    public string Status { get; set; } = BugReportStatus.Draft;

    [JsonPropertyName("source")]
    public string Source { get; set; } = BugReportSource.Waypoint;

    [JsonPropertyName("category")]
    public string Category { get; set; } = BugReportCategory.Gameplay;

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    [JsonPropertyName("environment")]
    public BugReportEnvironment? Environment { get; set; }

    [JsonPropertyName("area")]
    public BugReportArea? Area { get; set; }

    [JsonPropertyName("pobCode")]
    public string? PobCode { get; set; }

    [JsonPropertyName("diagnostics")]
    public BugReportDiagnostics? Diagnostics { get; set; }

    [JsonPropertyName("submission")]
    public BugReportSubmission? Submission { get; set; }

    public BugReportDocument Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        Id = Id,
        CreatedUtc = CreatedUtc,
        Status = Status,
        Source = Source,
        Category = Category,
        Summary = Summary,
        Description = Description,
        Environment = Environment?.Clone(),
        Area = Area?.Clone(),
        PobCode = PobCode,
        Diagnostics = Diagnostics?.Clone(),
        Submission = Submission?.Clone(),
    };
}

public sealed class BugReportEnvironment
{
    [JsonPropertyName("serverVersion")]
    public string? ServerVersion { get; set; }

    [JsonPropertyName("serverCommit")]
    public string? ServerCommit { get; set; }

    [JsonPropertyName("clientVersion")]
    public string? ClientVersion { get; set; }

    [JsonPropertyName("os")]
    public string? Os { get; set; }

    [JsonPropertyName("activeMods")]
    public List<string> ActiveMods { get; set; } = [];

    public BugReportEnvironment Clone() => new()
    {
        ServerVersion = ServerVersion,
        ServerCommit = ServerCommit,
        ClientVersion = ClientVersion,
        Os = Os,
        ActiveMods = [.. ActiveMods],
    };
}

public sealed class BugReportArea
{
    [JsonPropertyName("worldAreaId")]
    public string? WorldAreaId { get; set; }

    [JsonPropertyName("worldAreaName")]
    public string? WorldAreaName { get; set; }

    [JsonPropertyName("areaLevel")]
    public int? AreaLevel { get; set; }

    [JsonPropertyName("seed")]
    public long? Seed { get; set; }

    [JsonPropertyName("x")]
    public int? X { get; set; }

    [JsonPropertyName("y")]
    public int? Y { get; set; }

    public BugReportArea Clone() => new()
    {
        WorldAreaId = WorldAreaId,
        WorldAreaName = WorldAreaName,
        AreaLevel = AreaLevel,
        Seed = Seed,
        X = X,
        Y = Y,
    };
}

public sealed class BugReportDiagnostics
{
    [JsonPropertyName("packetHistory")]
    public string? PacketHistory { get; set; }

    [JsonPropertyName("serverTrace")]
    public string? ServerTrace { get; set; }

    [JsonPropertyName("extraLogs")]
    public string? ExtraLogs { get; set; }

    public BugReportDiagnostics Clone() => new()
    {
        PacketHistory = PacketHistory,
        ServerTrace = ServerTrace,
        ExtraLogs = ExtraLogs,
    };
}

public sealed class BugReportSubmission
{
    [JsonPropertyName("attemptedUtc")]
    public DateTimeOffset? AttemptedUtc { get; set; }

    [JsonPropertyName("issueNumber")]
    public int? IssueNumber { get; set; }

    [JsonPropertyName("issueUrl")]
    public string? IssueUrl { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    public BugReportSubmission Clone() => new()
    {
        AttemptedUtc = AttemptedUtc,
        IssueNumber = IssueNumber,
        IssueUrl = IssueUrl,
        LastError = LastError,
    };
}
