using System.Text.RegularExpressions;

namespace Launcher.Core.BugReports;

/// <summary>
/// Defense-in-depth scrubbing of tokens, passwords, IPs, emails, and user paths before preview or upload.
/// Reuses <see cref="DiagnosticReport.Redact"/> and layers additional network/Unix/JWT patterns on top.
/// </summary>
public static class BugReportRedactor
{
    static readonly RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // Unix / macOS user home directories (/home/alice, /Users/alice).
    static readonly Regex UnixHomePath = new(@"(?<![A-Za-z0-9_])/(?:home|Users)/[^/\s""':;]+", Options);

    // IPv4 addresses (0-255 octets, not embedded in longer dotted identifiers).
    static readonly Regex Ipv4Address = new(
        @"(?<![\w.])(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?![\w.])",
        RegexOptions.CultureInvariant);

    // IPv6 addresses (full 8-group and RFC 5952 compressed :: forms; excludes HH:MM:SS timestamps).
    static readonly Regex Ipv6Address = new(
        @"(?<![A-Za-z0-9_:])(?:(?:[A-Fa-f0-9]{1,4}:){7}[A-Fa-f0-9]{1,4}|(?:[A-Fa-f0-9]{1,4}:){1,6}:(?:[A-Fa-f0-9]{1,4}(?::[A-Fa-f0-9]{1,4}){0,5})?|::(?:[A-Fa-f0-9]{1,4}:){0,6}[A-Fa-f0-9]{1,4})(?![A-Za-z0-9_:])",
        RegexOptions.CultureInvariant);

    // JWTs (three base64url segments starting with eyJ).
    static readonly Regex JwtToken = new(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b", RegexOptions.CultureInvariant);

    // Additional labelled secret keys not covered by DiagnosticReport.Redact.
    static readonly Regex ExtraSecretPairs = new(
        @"(?<key>[""']?\b(?:api[_-]?key|access[_-]?token|refresh[_-]?token|session[_-]?id|cookie|set-cookie|x-api-key|auth[_-]?token|private[_-]?key)[""']?\s*[:=]\s*)(?:""(?:\\.|[^""\\\r\n])*""|'(?:\\.|[^'\\\r\n])*'|[^,;\r\n}]+)",
        Options);

    public static string RedactText(string? text, IEnumerable<string>? privateNames = null, IEnumerable<string>? privatePaths = null)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string scrubbed = DiagnosticReport.Redact(text, privateNames, privatePaths);
        scrubbed = UnixHomePath.Replace(scrubbed, "<user-home>");
        scrubbed = ExtraSecretPairs.Replace(scrubbed, "${key}<redacted>");
        scrubbed = JwtToken.Replace(scrubbed, "<redacted-jwt>");
        scrubbed = Ipv4Address.Replace(scrubbed, "<ip>");
        scrubbed = Ipv6Address.Replace(scrubbed, "<ip>");
        return scrubbed;
    }

    /// <summary>
    /// Returns a cloned report with all user-facing and diagnostic text fields scrubbed for safe preview and upload.
    /// PoB share codes are trimmed and length-bounded without regex mangling (they are compressed build data).
    /// </summary>
    public static BugReportDocument RedactReport(
        BugReportDocument report,
        IEnumerable<string>? privateNames = null,
        IEnumerable<string>? privatePaths = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var copy = report.Clone();
        copy.Summary = RedactText(copy.Summary, privateNames, privatePaths).Trim();
        copy.Description = RedactText(copy.Description, privateNames, privatePaths);
        if (copy.Environment is not null)
        {
            copy.Environment.ServerVersion = RedactNullable(copy.Environment.ServerVersion, privateNames, privatePaths);
            copy.Environment.ServerCommit = RedactNullable(copy.Environment.ServerCommit, privateNames, privatePaths);
            copy.Environment.ClientVersion = RedactNullable(copy.Environment.ClientVersion, privateNames, privatePaths);
            copy.Environment.Os = RedactNullable(copy.Environment.Os, privateNames, privatePaths);
            if (copy.Environment.ActiveMods is not null)
            {
                for (int i = 0; i < copy.Environment.ActiveMods.Count; i++)
                    copy.Environment.ActiveMods[i] = RedactText(copy.Environment.ActiveMods[i], privateNames, privatePaths);
            }
        }
        if (copy.Area is not null)
        {
            copy.Area.WorldAreaId = RedactNullable(copy.Area.WorldAreaId, privateNames, privatePaths);
            copy.Area.WorldAreaName = RedactNullable(copy.Area.WorldAreaName, privateNames, privatePaths);
        }
        if (copy.PobCode is not null)
        {
            copy.PobCode = copy.PobCode.Trim();
            if (copy.PobCode.Length == 0) copy.PobCode = null;
        }
        if (copy.Diagnostics is not null)
        {
            copy.Diagnostics.PacketHistory = RedactNullable(copy.Diagnostics.PacketHistory, privateNames, privatePaths);
            copy.Diagnostics.ServerTrace = RedactNullable(copy.Diagnostics.ServerTrace, privateNames, privatePaths);
            copy.Diagnostics.ExtraLogs = RedactNullable(copy.Diagnostics.ExtraLogs, privateNames, privatePaths);
        }
        return copy;
    }

    static string? RedactNullable(string? text, IEnumerable<string>? privateNames, IEnumerable<string>? privatePaths) =>
        string.IsNullOrEmpty(text) ? text : RedactText(text, privateNames, privatePaths);
}
