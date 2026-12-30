using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Launcher.Core.BugReports;

namespace Waypoint;

/// <summary>
/// Shared presentation and factory logic for the Windows (WPF) and Linux (Avalonia) Bug Reports windows.
/// Keeps relay configuration, redaction previews, and standalone report creation 1:1 identical across platforms.
/// </summary>
static class BugReportsHelper
{
    public static BugReportStore CreateStore() =>
        BugReportStore.ForRoot(Environment.CurrentDirectory);

    public static string? ResolveRelayUrl(Settings settings) =>
        BugReportRelayClient.ResolveEndpoint(settings.BugRelayUrl);

    public static BugReportDocument CreateNewReport(Shared shared, string? clientVersion = null) =>
        CreateNewReport(shared.Workspace.Latest, ResolveServerVersion(), clientVersion);

    internal static BugReportDocument CreateNewReport(
        RuntimeSnapshot? state,
        string? serverVersion,
        string? clientVersion)
    {
        var activeMods = state is null
            ? new List<string>()
            : ModCatalog.Read(state)
                .Where(m => m.Enabled)
                .Select(m => m.Id)
                .Order(StringComparer.Ordinal)
                .ToList();

        return new BugReportDocument
        {
            SchemaVersion = BugReportLimits.SchemaVersion,
            Id = BugReportId.Generate(),
            CreatedUtc = DateTimeOffset.UtcNow,
            Status = BugReportStatus.Draft,
            Source = BugReportSource.Waypoint,
            Category = BugReportCategory.Gameplay,
            Summary = "",
            Description = "",
            Environment = new BugReportEnvironment
            {
                ServerVersion = serverVersion?.Trim() ?? "",
                ServerCommit = ShortCommit(state?.SourceCommit),
                ClientVersion = clientVersion?.Trim() ?? "",
                Os = Environment.OSVersion.ToString(),
                ActiveMods = activeMods,
            },
            Submission = new BugReportSubmission(),
        };
    }

    internal static string ResolveServerVersion(string? root = null) =>
        Repo.ClientVersion?.ToString()
        ?? LocalExileReleases.Installed(root ?? Environment.CurrentDirectory)?.ToString()
        ?? "";

    public static string FormatRedactedPobPreview(BugReportDocument report, Shared shared)
    {
        var scrubbed = Scrub(report, shared);
        return string.IsNullOrWhiteSpace(scrubbed.PobCode)
            ? L.Text("(No PoB code attached)")
            : scrubbed.PobCode;
    }

    public static string FormatRedactedDiagnosticsPreview(BugReportDocument report, Shared shared)
    {
        var scrubbed = Scrub(report, shared);
        var sb = new StringBuilder();

        if (scrubbed.Environment is { } env)
        {
            sb.AppendLine("=== Environment ===");
            if (!string.IsNullOrWhiteSpace(env.ServerVersion)) sb.AppendLine($"Server: {env.ServerVersion}");
            if (!string.IsNullOrWhiteSpace(env.ServerCommit)) sb.AppendLine($"Commit: {env.ServerCommit}");
            if (!string.IsNullOrWhiteSpace(env.ClientVersion)) sb.AppendLine($"Client: {env.ClientVersion}");
            if (!string.IsNullOrWhiteSpace(env.Os)) sb.AppendLine($"OS: {env.Os}");
            if (env.ActiveMods.Count > 0) sb.AppendLine($"Active mods: {string.Join(", ", env.ActiveMods)}");
            sb.AppendLine();
        }

        if (scrubbed.Area is { } area)
        {
            sb.AppendLine("=== Area ===");
            if (!string.IsNullOrWhiteSpace(area.WorldAreaName) || !string.IsNullOrWhiteSpace(area.WorldAreaId))
                sb.AppendLine($"Area: {area.WorldAreaName} ({area.WorldAreaId})");
            if (area.AreaLevel is { } level) sb.AppendLine($"Level: {level}");
            if (area.Seed is { } seed) sb.AppendLine($"Seed: {seed}");
            if (area.X is { } x && area.Y is { } y) sb.AppendLine($"Position: ({x}, {y})");
            sb.AppendLine();
        }

        if (scrubbed.Diagnostics is { } diag)
        {
            if (!string.IsNullOrWhiteSpace(diag.PacketHistory))
            {
                sb.AppendLine("=== Packet History ===");
                sb.AppendLine(diag.PacketHistory.TrimEnd());
                sb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(diag.ServerTrace))
            {
                sb.AppendLine("=== Server Trace ===");
                sb.AppendLine(diag.ServerTrace.TrimEnd());
                sb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(diag.ExtraLogs))
            {
                sb.AppendLine("=== Extra Logs ===");
                sb.AppendLine(diag.ExtraLogs.TrimEnd());
                sb.AppendLine();
            }
        }

        string text = sb.ToString().Trim();
        return text.Length > 0 ? text : L.Text("(No diagnostics attached)");
    }

    public static string StatusLabel(string status) => status switch
    {
        BugReportStatus.Reported => L.Text("Reported"),
        BugReportStatus.Failed => L.Text("Failed"),
        _ => L.Text("Draft"),
    };

    public static string StatusBrushKey(string status) => status switch
    {
        BugReportStatus.Reported => "Shell.Good",
        BugReportStatus.Failed => "Shell.Error",
        _ => "Shell.Accent",
    };

    public static string SourceLabel(string source) => source switch
    {
        BugReportSource.InGame => L.Text("In-game"),
        BugReportSource.Crash => L.Text("Crash"),
        _ => L.Text("Waypoint"),
    };

    public static string CategoryLabel(string category) => category switch
    {
        BugReportCategory.Gameplay => L.Text("Gameplay"),
        BugReportCategory.Combat => L.Text("Combat"),
        BugReportCategory.Quest => L.Text("Quest"),
        BugReportCategory.Ui => L.Text("UI"),
        BugReportCategory.Crash => L.Text("Crash"),
        _ => L.Text("Other"),
    };

    internal sealed record SubmissionDisplay(
        bool ShowBanner,
        bool IsError,
        string Headline,
        string? ValidatedIssueUrl,
        int? IssueNumber)
    {
        public bool HasValidIssueUrl => ValidatedIssueUrl is not null;
    }

    internal static SubmissionDisplay GetSubmissionDisplay(BugReportDocument? report)
    {
        if (report is null)
            return new(false, false, "", null, null);

        if (string.Equals(report.Status, BugReportStatus.Reported, StringComparison.Ordinal))
        {
            string? validUrl = BugReportUrl.NormalizeValidGitHubIssueUrl(report.Submission?.IssueUrl);
            int? issueNumber = report.Submission?.IssueNumber is > 0 ? report.Submission.IssueNumber : null;
            string headline = issueNumber is > 0
                ? L.Text("Submitted as GitHub issue #{0}", issueNumber)
                : L.Text("Submitted successfully.");
            return new(true, false, headline, validUrl, issueNumber);
        }

        if (string.Equals(report.Status, BugReportStatus.Failed, StringComparison.Ordinal))
        {
            string err = string.IsNullOrWhiteSpace(report.Submission?.LastError)
                ? L.Text("Submission failed.")
                : report.Submission!.LastError!;
            return new(true, true, L.Text("Last upload failed: {0}", err), null, null);
        }

        return new(false, false, "", null, null);
    }

    internal static string FormatSubmittedDialogHeadline(BugReportSendResult result) =>
        result.IssueNumber is > 0
            ? L.Text("Created GitHub issue #{0}.", result.IssueNumber)
            : L.Text("Bug report submitted successfully.");

    internal static bool TryOpenValidatedIssueUrl(string? url, out string? error)
    {
        error = null;
        string? valid = BugReportUrl.NormalizeValidGitHubIssueUrl(url);
        if (valid is null) return false;
        try
        {
            Process.Start(new ProcessStartInfo(valid) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static IEnumerable<string> PrivatePaths(Shared shared)
    {
        var list = new List<string> { Environment.CurrentDirectory };
        if (shared.Workspace.Latest is { } state)
        {
            if (!string.IsNullOrWhiteSpace(state.Root)) list.Add(state.Root);
            if (!string.IsNullOrWhiteSpace(state.SaveDatabase)) list.Add(state.SaveDatabase);
        }
        return list;
    }

    static BugReportDocument Scrub(BugReportDocument report, Shared shared) =>
        BugReportRedactor.RedactReport(report, shared.Workspace.PrivateNames, PrivatePaths(shared));

    static string ShortCommit(string? commit)
    {
        if (string.IsNullOrWhiteSpace(commit)) return "";
        string trimmed = commit.Trim();
        return trimmed.Length > 8 ? trimmed[..8] : trimmed;
    }
}
