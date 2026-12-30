using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Launcher.Core.BugReports;

namespace Waypoint;

/// <summary>Standalone Bug reports sidebar tab: lists local drafts and submitted reports (with 4-char short code),
/// lets the user edit, preview redacted diagnostics/PoB, open the reports folder, delete drafts,
/// or upload via relay.</summary>
public partial class BugReportsTab : UserControl
{
    sealed record CategoryOption(string Value, string Label);

    sealed class ReportRow(BugReportDocument report)
    {
        public BugReportDocument Report { get; } = report;
        public string DisplaySummary =>
            string.IsNullOrWhiteSpace(Report.Summary) ? L.Text("(Untitled)") : Report.Summary;
        public string StatusText => BugReportsHelper.StatusLabel(Report.Status);
        public Brush StatusBrush => Theme.Brush(BugReportsHelper.StatusBrushKey(Report.Status));
        public string MetaLine
        {
            get
            {
                string code = BugReportId.ShortCode(Report.Id);
                string prefix = code.Length > 0 ? $"#{code} · " : "";
                string created = Report.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                return $"{prefix}{created} · {BugReportsHelper.SourceLabel(Report.Source)}";
            }
        }
    }

    Shared _shared = null!;
    BugReportStore _store = null!;
    readonly BugReportRelayClient _relay = new();
    readonly CancellationTokenSource _disposeCts = new();
    readonly Task<string?> _clientVersionTask =
        Task.Run(() => FolderList.ClientOf(Environment.CurrentDirectory));
    BugReportDocument? _selected;
    bool _loadingSelection;
    bool _dirty;
    bool _busy;
    bool _disposed;

    public BugReportsTab() => InitializeComponent();

    Window? Owner => Window.GetWindow(this);

    internal void Attach(Shared shared)
    {
        _shared = shared;
        _store = BugReportsHelper.CreateStore();
        PopulateCategories();
        UpdateRelayStatus();
        ReloadReports();
        L.Current.PropertyChanged += (_, _) => RefreshTexts();
        Theme.Changed += RefreshTexts;
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue)
            {
                UpdateRelayStatus();
                if (!_busy && !_dirty) ReloadReports(_selected?.Id);
            }
        };
        Unloaded += (_, _) =>
        {
            if (Window.GetWindow(this) is null)
            {
                _disposed = true;
                try { _disposeCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        };
    }

    void RefreshTexts()
    {
        if (_shared is null || _disposed) return;
        PopulateCategories();
        UpdateRelayStatus();

        if (ReportsList.ItemsSource is ReportRow[] existing)
        {
            string? selectedId = _selected?.Id;
            var refreshed = existing.Select(r => new ReportRow(r.Report)).ToArray();
            _loadingSelection = true;
            try
            {
                ReportsList.ItemsSource = refreshed;
                ReportsList.SelectedItem = selectedId is not null
                    ? refreshed.FirstOrDefault(r => string.Equals(r.Report.Id, selectedId, StringComparison.Ordinal))
                    : null;
            }
            finally
            {
                _loadingSelection = false;
            }
        }

        if (_selected is not null)
        {
            UpdateDetailHeader(_selected);
            UpdateSubmissionBanner(_selected);
        }
        UpdateActionButtons();
    }

    void PopulateCategories()
    {
        string? current = (CategoryCombo.SelectedItem as CategoryOption)?.Value ?? _selected?.Category;
        var options = BugReportCategory.All
            .Select(c => new CategoryOption(c, BugReportsHelper.CategoryLabel(c)))
            .ToArray();
        _loadingSelection = true;
        try
        {
            CategoryCombo.ItemsSource = options;
            CategoryCombo.SelectedItem =
                options.FirstOrDefault(c => c.Value == current) ?? options.FirstOrDefault();
        }
        finally
        {
            _loadingSelection = false;
        }
    }

    void UpdateRelayStatus()
    {
        if (_shared is null) return;
        string? endpoint = BugReportsHelper.ResolveRelayUrl(_shared.Settings);
        RelayStatusText.Text = endpoint is not null
            ? L.Text("Relay endpoint: {0}", endpoint)
            : L.Text(
                "Local-only mode: no relay endpoint configured (set LOCALEXILE_BUG_RELAY_URL to enable uploads).");
    }

    internal void ReloadReports(string? selectId = null)
    {
        if (_store is null) return;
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
        if (_loadingSelection) return;
        ShowReport((ReportsList.SelectedItem as ReportRow)?.Report);
    }

    void ShowReport(BugReportDocument? report)
    {
        _loadingSelection = true;
        try
        {
            _selected = report?.Clone();
            _dirty = false;
            if (_selected is null)
            {
                EditorPane.Visibility = Visibility.Collapsed;
                EmptyEditorText.Visibility = Visibility.Visible;
                UpdateActionButtons();
                return;
            }

            EditorPane.Visibility = Visibility.Visible;
            EmptyEditorText.Visibility = Visibility.Collapsed;

            UpdateDetailHeader(_selected);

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

    void UpdateDetailHeader(BugReportDocument report)
    {
        string code = BugReportId.ShortCode(report.Id);
        DetailIdText.Text = code.Length > 0 ? $"{report.Id}  (#{code})" : report.Id;
        DetailMetaText.Text = L.Text("{0} · Created {1:yyyy-MM-dd HH:mm}",
            BugReportsHelper.SourceLabel(report.Source),
            report.CreatedUtc.ToLocalTime());

        var statusBrush = Theme.Brush(BugReportsHelper.StatusBrushKey(report.Status));
        DetailStatusText.Text = BugReportsHelper.StatusLabel(report.Status);
        DetailStatusText.Foreground = statusBrush;
        DetailStatusBadge.BorderBrush = statusBrush;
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
        OpenFolderButton.IsEnabled = !_busy;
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
        _dirty = true;
    }

    void ApplyEditorFields(BugReportDocument report)
    {
        report.Summary = SummaryBox.Text ?? "";
        report.Description = DescriptionBox.Text ?? "";
        if (CategoryCombo.SelectedItem is CategoryOption cat)
            report.Category = cat.Value;
    }

    void OpenFolderClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _store is null) return;
        try
        {
            Directory.CreateDirectory(_store.DirectoryPath);
            Process.Start(new ProcessStartInfo(_store.DirectoryPath) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("Could not open bug reports folder"), ex.Message);
        }
    }

    void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        UpdateRelayStatus();
        ReloadReports(_selected?.Id);
    }

    void NewReportClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        string? clientVersion =
            _clientVersionTask.IsCompletedSuccessfully ? _clientVersionTask.Result : null;
        var fresh = BugReportsHelper.CreateNewReport(_shared, clientVersion);
        try
        {
            _store.Save(fresh);
            ReloadReports(fresh.Id);
            SummaryBox.Focus();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Dialog.Tell(Owner, DialogKind.Error, L.Text("Could not create bug report"), ex.Message);
        }
    }

    void SaveDraftClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _selected is null) return;
        ApplyEditorFields(_selected);
        try
        {
            _store.Save(_selected);
            _dirty = false;
            ReloadReports(_selected.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Dialog.Tell(Owner, DialogKind.Error, L.Text("Could not save bug report"), ex.Message);
        }
    }

    async void SendClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _disposed || _selected is null) return;
        ApplyEditorFields(_selected);

        string summary = _selected.Summary.Trim();
        if (summary.Length < BugReportLimits.MinSummaryLength)
        {
            Dialog.Tell(
                Owner,
                DialogKind.Warning,
                L.Text("Summary required"),
                L.Text(
                    "Please enter a summary of at least {0} characters before sending.",
                    BugReportLimits.MinSummaryLength));
            SummaryBox.Focus();
            return;
        }

        string? endpoint = BugReportsHelper.ResolveRelayUrl(_shared.Settings);
        if (endpoint is null)
        {
            Dialog.Tell(
                Owner,
                DialogKind.Warning,
                L.Text("Relay not configured"),
                L.Text(
                    "No bug report relay endpoint is configured. "
                    + "Set LOCALEXILE_BUG_RELAY_URL or configure it in settings."));
            return;
        }

        _busy = true;
        CancellationToken ct = default;
        try
        {
            bool confirmed = Dialog.Ask(
                Owner,
                DialogKind.Question,
                L.Text("Send bug report?"),
                L.Text(
                    "Upload this redacted bug report to {0}?\n\n"
                    + "Only the summary, category, description, environment/area info, PoB code, "
                    + "and redacted diagnostics shown in the preview are sent. "
                    + "No screenshots, memory dumps, or credentials are included.",
                    endpoint),
                L.Text("Send report"),
                L.Text("Cancel"));
            if (!confirmed || _disposed) return;

            UpdateActionButtons();
            ct = _disposeCts.Token;
            _store.Save(_selected);
            _dirty = false;
            var reportToSend = _selected.Clone();
            var privateNames = _shared.Workspace.PrivateNames.ToArray();
            var privatePaths = BugReportsHelper.PrivatePaths(_shared).ToArray();
            var result = await Task.Run(
                () => _relay.SendAsync(reportToSend, endpoint, _store, privateNames, privatePaths, ct),
                ct);
            if (_disposed || !IsLoaded) return;

            ReloadReports(reportToSend.Id);
            if (result.Ok)
            {
                string headline = BugReportsHelper.FormatSubmittedDialogHeadline(result);
                string? validUrl = BugReportUrl.NormalizeValidGitHubIssueUrl(result.IssueUrl);
                if (validUrl is not null)
                {
                    int action = Dialog.Show(
                        Owner,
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
                    Dialog.Tell(Owner, DialogKind.Info, L.Text("Bug report submitted"), headline);
                }
            }
            else
            {
                Dialog.Tell(
                    Owner,
                    DialogKind.Warning,
                    L.Text("Bug report upload failed"),
                    L.Text(
                        "The report was saved locally with Failed status so you can retry later.\n\n{0}",
                        result.Error ?? ""));
            }
        }
        catch (OperationCanceledException) when (_disposed || ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!_disposed && IsLoaded)
                Dialog.Tell(Owner, DialogKind.Error, L.Text("Bug report upload failed"), ex.Message);
        }
        finally
        {
            _busy = false;
            if (!_disposed) UpdateActionButtons();
        }
    }

    void OpenIssueClicked(object sender, RoutedEventArgs e) =>
        OpenValidatedIssueUrl(_selected?.Submission?.IssueUrl);

    void OpenValidatedIssueUrl(string? url)
    {
        if (!BugReportsHelper.TryOpenValidatedIssueUrl(url, out string? error) && error is not null)
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("Could not open issue URL"), error);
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
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("Could not copy to clipboard"), ex.Message);
        }
    }

    void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _selected is null) return;
        bool confirmed = Dialog.Ask(
            Owner,
            DialogKind.Warning,
            L.Text("Delete bug report?"),
            L.Text("Delete local bug report {0} from disk? This cannot be undone.", _selected.Id),
            L.Text("Delete"),
            L.Text("Cancel"),
            cancelByDefault: true);
        if (!confirmed) return;

        if (!_store.Delete(_selected.Id))
        {
            Dialog.Tell(
                Owner,
                DialogKind.Warning,
                L.Text("Could not delete bug report"),
                L.Text("The bug report file could not be deleted from disk."));
            return;
        }
        ReloadReports();
    }
}
