using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Launcher.Core.BugReports;

namespace Waypoint;

public partial class BugReportsWindow : FormWindow
{
    sealed record CategoryOption(string Value, string Label);

    sealed class ReportRow(BugReportDocument report)
    {
        public BugReportDocument Report { get; } = report;
        public string DisplaySummary => string.IsNullOrWhiteSpace(Report.Summary) ? L.Text("(Untitled)") : Report.Summary;
        public string StatusText => BugReportsHelper.StatusLabel(Report.Status);
        public Brush StatusBrush => Theme.Brush(BugReportsHelper.StatusBrushKey(Report.Status));
        public string MetaLine => $"{Report.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {BugReportsHelper.SourceLabel(Report.Source)}";
    }

    readonly Shared _shared;
    readonly BugReportStore _store;
    readonly BugReportRelayClient _relay = new();
    readonly CancellationTokenSource _closeCts = new();
    readonly Task<string?> _clientVersionTask = Task.Run(() => FolderList.ClientOf(Environment.CurrentDirectory));
    BugReportDocument? _selected;
    bool _loadingSelection;
    bool _busy;
    bool _closed;

    internal BugReportsWindow(Window? owner, Shared shared)
    {
        _shared = shared;
        _store = BugReportsHelper.CreateStore();
        Standalone = true;
        InitializeComponent();
        if (owner is { IsVisible: true }) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;

        PopulateCategories();
        UpdateRelayStatus();
        ReloadReports();
        Loaded += (_, _) => KeepOnScreen();
        Closed += (_, _) =>
        {
            _closed = true;
            try { _closeCts.Cancel(); }
            catch (ObjectDisposedException) { }
            if (!_busy) _closeCts.Dispose();
        };
    }

    static BugReportsWindow? _open;

    internal static void Open(Window? owner, Shared shared)
    {
        if (_open is { IsLoaded: true })
        {
            if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
            if (!_open._busy) _open.ReloadReports(_open._selected?.Id);
            _open.Activate();
            return;
        }
        var window = new BugReportsWindow(owner, shared);
        _open = window;
        window.Closed += (_, _) => { if (ReferenceEquals(_open, window)) _open = null; };
        window.Show();
    }

    void PopulateCategories()
    {
        CategoryCombo.ItemsSource = BugReportCategory.All
            .Select(c => new CategoryOption(c, BugReportsHelper.CategoryLabel(c)))
            .ToArray();
    }

    void UpdateRelayStatus()
    {
        string? endpoint = BugReportsHelper.ResolveRelayUrl(_shared.Settings);
        RelayStatusText.Text = endpoint is not null
            ? L.Text("Relay endpoint: {0}", endpoint)
            : L.Text("Local-only mode: no relay endpoint configured (set LOCALEXILE_BUG_RELAY_URL to enable uploads).");
    }

    void ReloadReports(string? selectId = null)
    {
        var result = _store.LoadAllWithStats();
        var rows = result.Reports.Select(r => new ReportRow(r)).ToArray();
        ReportsList.ItemsSource = rows;
        ReportsCountText.Text = result.SkippedCount > 0
            ? L.Text("{0} ({1} skipped)", rows.Length, result.SkippedCount)
            : rows.Length.ToString();
        EmptyListText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        ReportRow? match = selectId is not null
            ? rows.FirstOrDefault(r => string.Equals(r.Report.Id, selectId, StringComparison.Ordinal))
            : rows.FirstOrDefault();
        ReportsList.SelectedItem = match;
        if (match is null) ShowReport(null);
    }

    void ReportSelected(object sender, SelectionChangedEventArgs e)
    {
        ShowReport((ReportsList.SelectedItem as ReportRow)?.Report);
    }

    void ShowReport(BugReportDocument? report)
    {
        _loadingSelection = true;
        try
        {
            _selected = report?.Clone();
            if (_selected is null)
            {
                EditorPane.Visibility = Visibility.Collapsed;
                EmptyEditorText.Visibility = Visibility.Visible;
                return;
            }

            EditorPane.Visibility = Visibility.Visible;
            EmptyEditorText.Visibility = Visibility.Collapsed;

            DetailIdText.Text = _selected.Id;
            DetailMetaText.Text = L.Text("{0} · Created {1:yyyy-MM-dd HH:mm}",
                BugReportsHelper.SourceLabel(_selected.Source),
                _selected.CreatedUtc.ToLocalTime());

            var statusBrush = Theme.Brush(BugReportsHelper.StatusBrushKey(_selected.Status));
            DetailStatusText.Text = BugReportsHelper.StatusLabel(_selected.Status);
            DetailStatusText.Foreground = statusBrush;
            DetailStatusBadge.BorderBrush = statusBrush;

            SummaryBox.Text = _selected.Summary;
            DescriptionBox.Text = _selected.Description;
            var categories = CategoryCombo.ItemsSource as CategoryOption[] ?? [];
            CategoryCombo.SelectedItem = categories.FirstOrDefault(c => c.Value == _selected.Category)
                ?? categories.FirstOrDefault();

            bool editable = !string.Equals(_selected.Status, BugReportStatus.Reported, StringComparison.Ordinal);
            SummaryBox.IsReadOnly = !editable;
            DescriptionBox.IsReadOnly = !editable;
            CategoryCombo.IsEnabled = editable;

            UpdateSubmissionBanner(_selected);
            UpdatePreviews(_selected);
            UpdateActionButtons();
        }
        finally
        {
            _loadingSelection = false;
        }
    }

    void UpdateSubmissionBanner(BugReportDocument report)
    {
        var display = BugReportsHelper.GetSubmissionDisplay(report);
        if (!display.ShowBanner)
        {
            SubmissionBanner.Visibility = Visibility.Collapsed;
            IssueLinkRow.Visibility = Visibility.Collapsed;
            return;
        }

        var brush = Theme.Brush(display.IsError ? "Shell.Error" : "Shell.Good");
        SubmissionBanner.Visibility = Visibility.Visible;
        SubmissionBanner.BorderBrush = brush;
        SubmissionBannerText.Foreground = brush;
        SubmissionBannerText.Text = display.Headline;

        CopyIssueLinkText.Text = L.Text("Copy link");
        if (display.HasValidIssueUrl)
        {
            IssueHyperlinkText.Text = display.ValidatedIssueUrl;
            IssueLinkRow.Visibility = Visibility.Visible;
        }
        else
        {
            IssueHyperlinkText.Text = "";
            IssueLinkRow.Visibility = Visibility.Collapsed;
        }
    }

    void UpdatePreviews(BugReportDocument report)
    {
        PobPreviewBox.Text = BugReportsHelper.FormatRedactedPobPreview(report, _shared);
        DiagnosticsPreviewBox.Text = BugReportsHelper.FormatRedactedDiagnosticsPreview(report, _shared);
    }

    void UpdateActionButtons()
    {
        ReportsList.IsEnabled = !_busy;
        NewReportButton.IsEnabled = !_busy;
        RefreshButton.IsEnabled = !_busy;
        if (_selected is null) return;
        bool isReported = string.Equals(_selected.Status, BugReportStatus.Reported, StringComparison.Ordinal);
        bool isFailed = string.Equals(_selected.Status, BugReportStatus.Failed, StringComparison.Ordinal);
        bool hasValidIssue = isReported && BugReportUrl.IsValidGitHubIssueUrl(_selected.Submission?.IssueUrl);
        string? endpoint = BugReportsHelper.ResolveRelayUrl(_shared.Settings);

        bool editable = !isReported;
        SummaryBox.IsReadOnly = !editable || _busy;
        DescriptionBox.IsReadOnly = !editable || _busy;
        CategoryCombo.IsEnabled = editable && !_busy;

        OpenIssueButton.Visibility = hasValidIssue ? Visibility.Visible : Visibility.Collapsed;
        OpenIssueButton.IsEnabled = !_busy && hasValidIssue;

        SaveDraftButton.IsEnabled = !_busy && !isReported;
        DeleteButton.IsEnabled = !_busy;

        SendButton.Content = isFailed ? L.Text("Retry") : L.Text("Send");
        SendButton.IsEnabled = !_busy && !isReported && endpoint is not null;
        ToolTipService.SetShowOnDisabled(SendButton, true);
        SendButton.ToolTip = isReported
            ? L.Text("This report has already been submitted.")
            : endpoint is null
                ? L.Text("No relay endpoint configured. Save locally or set LOCALEXILE_BUG_RELAY_URL.")
                : L.Text("Preview and confirm upload to {0}", endpoint);
    }

    void EditorFieldChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingSelection || _selected is null) return;
        ApplyEditorFields(_selected);
    }

    void ApplyEditorFields(BugReportDocument report)
    {
        report.Summary = SummaryBox.Text ?? "";
        report.Description = DescriptionBox.Text ?? "";
        if (CategoryCombo.SelectedItem is CategoryOption cat)
            report.Category = cat.Value;
    }

    void RefreshClicked(object sender, RoutedEventArgs e)
    {
        UpdateRelayStatus();
        ReloadReports(_selected?.Id);
    }

    void NewReportClicked(object sender, RoutedEventArgs e)
    {
        string? clientVersion = _clientVersionTask.IsCompletedSuccessfully ? _clientVersionTask.Result : null;
        var fresh = BugReportsHelper.CreateNewReport(_shared, clientVersion);
        try
        {
            _store.Save(fresh);
            ReloadReports(fresh.Id);
            SummaryBox.Focus();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Dialog.Tell(this, DialogKind.Error, L.Text("Could not create bug report"), ex.Message);
        }
    }

    void SaveDraftClicked(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        ApplyEditorFields(_selected);
        try
        {
            _store.Save(_selected);
            ReloadReports(_selected.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Dialog.Tell(this, DialogKind.Error, L.Text("Could not save bug report"), ex.Message);
        }
    }

    async void SendClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _closed || _selected is null) return;
        ApplyEditorFields(_selected);

        string summary = _selected.Summary.Trim();
        if (summary.Length < BugReportLimits.MinSummaryLength)
        {
            Dialog.Tell(this, DialogKind.Warning, L.Text("Summary required"),
                L.Text("Please enter a summary of at least {0} characters before sending.", BugReportLimits.MinSummaryLength));
            SummaryBox.Focus();
            return;
        }

        string? endpoint = BugReportsHelper.ResolveRelayUrl(_shared.Settings);
        if (endpoint is null)
        {
            Dialog.Tell(this, DialogKind.Warning, L.Text("Relay not configured"),
                L.Text("No bug report relay endpoint is configured. Set LOCALEXILE_BUG_RELAY_URL or configure it in settings."));
            return;
        }

        _busy = true;
        CancellationToken ct = default;
        try
        {
            bool confirmed = Dialog.Ask(this, DialogKind.Question,
                L.Text("Send bug report?"),
                L.Text("Upload this redacted bug report to {0}?\n\nOnly the summary, category, description, environment/area info, PoB code, and redacted diagnostics shown in the preview are sent. No screenshots, memory dumps, or credentials are included.", endpoint),
                L.Text("Send report"),
                L.Text("Cancel"));
            if (!confirmed || _closed) return;

            UpdateActionButtons();
            ct = _closeCts.Token;
            _store.Save(_selected);
            var reportToSend = _selected.Clone();
            var privateNames = _shared.Workspace.PrivateNames.ToArray();
            var privatePaths = BugReportsHelper.PrivatePaths(_shared).ToArray();
            var result = await Task.Run(() => _relay.SendAsync(reportToSend, endpoint, _store, privateNames, privatePaths, ct), ct);
            if (_closed || !IsLoaded) return;

            ReloadReports(reportToSend.Id);
            if (result.Ok)
            {
                string headline = BugReportsHelper.FormatSubmittedDialogHeadline(result);
                string? validUrl = BugReportUrl.NormalizeValidGitHubIssueUrl(result.IssueUrl);
                if (validUrl is not null)
                {
                    int action = Dialog.Show(
                        this,
                        DialogKind.Info,
                        L.Text("Bug report submitted"),
                        headline,
                        details: validUrl,
                        [L.Text("Open issue"), L.Text("Copy link"), L.Text("Close")],
                        defaultButton: 0);
                    if (action == 0) OpenValidatedIssueUrl(validUrl);
                    else if (action == 1) CopyIssueUrlToClipboard(validUrl, showBannerFeedback: false);
                }
                else
                {
                    Dialog.Tell(this, DialogKind.Info, L.Text("Bug report submitted"), headline);
                }
            }
            else
            {
                Dialog.Tell(this, DialogKind.Warning, L.Text("Bug report upload failed"),
                    L.Text("The report was saved locally with Failed status so you can retry later.\n\n{0}", result.Error ?? ""));
            }
        }
        catch (OperationCanceledException) when (_closed || ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!_closed && IsLoaded)
                Dialog.Tell(this, DialogKind.Error, L.Text("Bug report upload failed"), ex.Message);
        }
        finally
        {
            _busy = false;
            if (_closed) _closeCts.Dispose();
            else if (IsLoaded) UpdateActionButtons();
        }
    }

    void OpenIssueClicked(object sender, RoutedEventArgs e) =>
        OpenValidatedIssueUrl(_selected?.Submission?.IssueUrl);

    void OpenValidatedIssueUrl(string? url)
    {
        if (!BugReportsHelper.TryOpenValidatedIssueUrl(url, out string? error) && error is not null)
            Dialog.Tell(this, DialogKind.Warning, L.Text("Could not open issue URL"), error);
    }

    void CopyIssueLinkClicked(object sender, RoutedEventArgs e)
    {
        string? url = BugReportUrl.NormalizeValidGitHubIssueUrl(_selected?.Submission?.IssueUrl);
        if (url is null) return;
        CopyIssueUrlToClipboard(url, showBannerFeedback: true);
    }

    void CopyIssueUrlToClipboard(string url, bool showBannerFeedback)
    {
        try
        {
            Clipboard.SetText(url);
            if (showBannerFeedback) CopyIssueLinkText.Text = L.Text("Copied");
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Dialog.Tell(this, DialogKind.Warning, L.Text("Could not copy to clipboard"), ex.Message);
        }
    }

    void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        bool confirmed = Dialog.Ask(this, DialogKind.Warning,
            L.Text("Delete bug report?"),
            L.Text("Delete local bug report {0} from disk? This cannot be undone.", _selected.Id),
            L.Text("Delete"),
            L.Text("Cancel"),
            cancelByDefault: true);
        if (!confirmed) return;

        _store.Delete(_selected.Id);
        ReloadReports();
    }
}
