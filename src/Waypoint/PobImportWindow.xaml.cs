using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;
using Waypoint.Pob;

namespace Waypoint;

/// <summary>
/// One-click Path of Building (PoE 1, 3.29) build importer: accepts offline share codes, XML files, or sharing URLs,
/// automatically creates a new character by default (or overwrites a selected one) after backing up saves, displays an
/// in-window success/failure toast, and lists color-coded warnings and errors.
/// </summary>
public partial class PobImportWindow : FormWindow
{
    sealed record IssueRow(string Tag, string Message, PackIconKind Icon, Brush Foreground, Brush Background);
    sealed record CharacterChoice(PobCharacterInfo Info)
    {
        public override string ToString()
        {
            string role = string.IsNullOrWhiteSpace(Info.Ascendancy) ? Info.Class : $"{Info.Class} ({Info.Ascendancy})";
            string dead = Info.IsHardcoreDead ? " [Dead HC]" : "";
            return $"{Info.Name} — Lv {Info.Level} {role} [{Info.League}]{dead}";
        }
    }

    static readonly Brush ErrorTextBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35));
    static readonly Brush ErrorBgBrush = new SolidColorBrush(Color.FromArgb(0x20, 0xE5, 0x39, 0x35));
    static readonly Brush WarningTextBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x8A, 0x00));
    static readonly Brush WarningBgBrush = new SolidColorBrush(Color.FromArgb(0x20, 0xE0, 0x8A, 0x00));
    static readonly Brush SuccessTextBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x9E, 0x4F));
    static readonly Brush SuccessBgBrush = new SolidColorBrush(Color.FromArgb(0x20, 0x2E, 0x9E, 0x4F));

    readonly Shared _shared;
    CancellationTokenSource? _importCts;
    IReadOnlyList<PobAccountInfo> _accounts = [];
    string? _loadedFileStem;
    bool _busy;

    internal PobImportWindow(Shared shared)
    {
        _shared = shared;
        InitializeComponent();
        Standalone = true;
        ShowInTaskbar = true;
        ModeCombo.SelectedIndex = 0; // Create new character by default
        _shared.Workspace.Changed += OnWorkspaceChanged;
        _shared.Monitor.Exited += OnMonitorExited;
        _shared.LiveRunning += OnLiveRunning;
        Loaded += (_, _) =>
        {
            KeepOnScreen();
            ReloadCharacters();
            UpdateModeUi();
            UpdateImportAvailability();
            _ = _shared.Workspace.RefreshAsync();
        };
        Activated += (_, _) =>
        {
            if (!_busy && !AreServicesStopped(out _))
                _ = _shared.Workspace.RefreshAsync();
        };
        Closed += (_, _) =>
        {
            _importCts?.Cancel();
            _importCts?.Dispose();
            _shared.Workspace.Changed -= OnWorkspaceChanged;
            _shared.Monitor.Exited -= OnMonitorExited;
            _shared.LiveRunning -= OnLiveRunning;
        };
    }

    string RepoRoot => Environment.CurrentDirectory;
    bool IsCreateMode => ModeCombo.SelectedIndex != 1;

    void OnWorkspaceChanged() => Dispatcher.BeginInvoke(() =>
    {
        ReloadCharacters();
        UpdateImportAvailability();
    });

    void OnMonitorExited(Service service, int _)
    {
        if (service.Kind != ServiceKind.Recorder)
            Dispatcher.BeginInvoke(async () => await _shared.Workspace.RefreshAfterRuntimeStopAsync());
    }

    void OnLiveRunning(bool running) => Dispatcher.BeginInvoke(async () =>
    {
        UpdateImportAvailability();
        if (!running) await _shared.Workspace.RefreshAfterRuntimeStopAsync();
    });

    void SourceChanged(object sender, TextChangedEventArgs e)
    {
        if (!_busy) UpdateImportAvailability();
    }

    void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateModeUi();
        UpdateImportAvailability();
    }

    void UpdateModeUi()
    {
        bool create = IsCreateMode;
        CreateCharPanel.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
        OverwriteCharPanel.Visibility = create ? Visibility.Collapsed : Visibility.Visible;
    }

    void DismissToastClicked(object sender, RoutedEventArgs e) => ToastBanner.Visibility = Visibility.Collapsed;

    void ClearClicked(object sender, RoutedEventArgs e)
    {
        _importCts?.Cancel();
        SourceBox.Clear();
        _loadedFileStem = null;
        ToastBanner.Visibility = Visibility.Collapsed;
        SetIssues([], L.Text("Warnings and errors from the import will appear here."));
        UpdateImportAvailability();
    }

    void LoadFileClicked(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = L.Text("Open Path of Building build file"),
            Filter = "Path of Building (*.xml;*.txt)|*.xml;*.txt|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            SourceBox.Text = File.ReadAllText(picker.FileName);
            _loadedFileStem = Path.GetFileNameWithoutExtension(picker.FileName);
            UpdateImportAvailability();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast(L.Text("Could not read file"), ex.Message, ToastKind.Error);
        }
    }

    void ReloadCharacters()
    {
        string? prevAcc = (AccountCombo.SelectedItem as PobAccountInfo)?.Name;
        string? prevChar = (CharacterCombo.SelectedItem as CharacterChoice)?.Info.Name;
        string? prevLeague = LeagueCombo.SelectedItem as string;
        try
        {
            _accounts = PobSaveApplier.ListAccountsAndCharacters(RepoRoot);
            AccountCombo.ItemsSource = _accounts;
            var pickedAcc = _accounts.FirstOrDefault(a => string.Equals(a.Name, prevAcc, StringComparison.OrdinalIgnoreCase))
                ?? _accounts.FirstOrDefault();
            AccountCombo.SelectedItem = pickedAcc;
            PopulateCharacters(pickedAcc, prevChar);

            var leagues = PobSaveApplier.ListLeagues(RepoRoot);
            LeagueCombo.ItemsSource = leagues;
            LeagueCombo.SelectedItem = leagues.FirstOrDefault(l => string.Equals(l, prevLeague, StringComparison.OrdinalIgnoreCase))
                ?? leagues.FirstOrDefault();
        }
        catch (Exception ex)
        {
            _accounts = [];
            AccountCombo.ItemsSource = null;
            CharacterCombo.ItemsSource = null;
            ShowStatus(L.Text("Could not read save database: {0}", ex.Message), PackIconKind.AlertCircleOutline, ErrorTextBrush);
        }
    }

    void AccountChanged(object sender, SelectionChangedEventArgs e)
    {
        PopulateCharacters(AccountCombo.SelectedItem as PobAccountInfo, null);
        UpdateImportAvailability();
    }

    void CharacterChanged(object sender, SelectionChangedEventArgs e) => UpdateImportAvailability();

    void PopulateCharacters(PobAccountInfo? account, string? preferredName)
    {
        var choices = (account?.Characters ?? []).Select(c => new CharacterChoice(c)).ToList();
        CharacterCombo.ItemsSource = choices;
        CharacterCombo.SelectedItem = choices.FirstOrDefault(c => string.Equals(c.Info.Name, preferredName, StringComparison.OrdinalIgnoreCase))
            ?? choices.FirstOrDefault(c => !c.Info.IsHardcoreDead)
            ?? choices.FirstOrDefault();
    }

    bool AreServicesStopped(out string reason)
    {
        var state = _shared.Workspace.Latest;
        if (_shared.IsLiveRunning)
        {
            reason = L.Text("Wait until {0} finishes before modifying character saves.", _shared.BusyWith);
            return false;
        }
        if (state is null)
        {
            reason = L.Text("Check your workspace in Settings before importing into a character.");
            return false;
        }
        if (state.AccountWriteBlockedReason is { Length: > 0 } blocked)
        {
            reason = L.Text("Read-only: {0}", L.Describe(blocked.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0]));
            return false;
        }
        if (state.HasServers || state.GameRunning || state.EditConflicts.Length > 0)
        {
            reason = L.Text("Stop the game and all LocalExile servers before importing a build into a character.");
            return false;
        }
        reason = "";
        return true;
    }

    void UpdateImportAvailability()
    {
        if (!AreServicesStopped(out string stopReason))
        {
            ImportButton.IsEnabled = false;
            ShowStatus(stopReason, PackIconKind.AlertOutline, WarningTextBrush);
            return;
        }
        if (AccountCombo.SelectedItem is not PobAccountInfo)
        {
            ImportButton.IsEnabled = false;
            ShowStatus(L.Text("Register an account in LocalExile first."), PackIconKind.InformationOutline, ResourceBrush("Shell.TextSecondary"));
            return;
        }
        if (!IsCreateMode)
        {
            var ch = (CharacterCombo.SelectedItem as CharacterChoice)?.Info;
            if (ch is null)
            {
                ImportButton.IsEnabled = false;
                ShowStatus(L.Text("This account has no existing characters to overwrite. Switch to Create new character."), PackIconKind.InformationOutline, ResourceBrush("Shell.TextSecondary"));
                return;
            }
            if (ch.IsHardcoreDead)
            {
                ImportButton.IsEnabled = false;
                ShowStatus(L.Text("Cannot import into a dead Hardcore character."), PackIconKind.AlertCircleOutline, ErrorTextBrush);
                return;
            }
        }

        HideStatus();
        ImportButton.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(SourceBox.Text);
    }

    async void ImportClicked(object sender, RoutedEventArgs e)
    {
        string input = SourceBox.Text.Trim();
        if (input.Length == 0) return;
        if (AccountCombo.SelectedItem is not PobAccountInfo account) return;
        if (!AreServicesStopped(out string stopReason))
        {
            ShowToast(L.Text("Import failed"), stopReason, ToastKind.Error);
            return;
        }

        bool create = IsCreateMode;
        string targetLeague = LeagueCombo.SelectedItem as string ?? "Standard";
        PobCharacterInfo? existingTarget = create ? null : (CharacterCombo.SelectedItem as CharacterChoice)?.Info;
        if (!create && (existingTarget is null || existingTarget.IsHardcoreDead)) return;

        _importCts?.Cancel();
        _importCts?.Dispose();
        var cts = _importCts = new CancellationTokenSource();
        bool strict = StrictBox.IsChecked == true;
        string root = RepoRoot;

        SetBusy(true);
        try
        {
            string buildInput = input;
            if (PobUrlFetcher.IsUrl(input))
            {
                ShowToast(L.Text("Fetching build from URL…"), input, ToastKind.Working);
                buildInput = await PobUrlFetcher.FetchAsync(input, cts.Token);
                if (cts.IsCancellationRequested || !IsLoaded) return;
            }

            ShowToast(L.Text("Converting build offline…"), "", ToastKind.Working);
            var preview = await Task.Run(() => PobBuildImporter.Preview(buildInput, root, strict, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || !IsLoaded) return;

            var issues = BuildIssueRows(preview.Errors, preview.Warnings);
            SetIssues(issues, L.Text("No warnings or errors."));

            if (!preview.Success || preview.PreparedBuild is not { } prepared)
            {
                string firstError = preview.Errors.Count > 0 ? preview.Errors[0] : L.Text("Build could not be converted.");
                ShowToast(L.Text("Import failed"), firstError, ToastKind.Error);
                return;
            }

            string targetCharName = create
                ? DeriveCharacterName(preview, _loadedFileStem)
                : existingTarget!.Name;

            ShowToast(L.Text("Backing up saves…"), "", ToastKind.Working);
            var backup = await _shared.Workspace.OperateAsync("Backup", L.Text("Back up now"), quiet: true);
            if (backup is not { Ok: true })
            {
                string fallbackDir = Path.Combine(root, "data", "backups", $"pob-import-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
                await Task.Run(() => PobSaveApplier.CreateSqliteBackup(root, fallbackDir), cts.Token);
            }

            ShowToast(L.Text("Writing character save…"), targetCharName, ToastKind.Working);
            await _shared.Workspace.RefreshAsync();
            PobApplyResult? applyResult = null;
            string? applyError = null;
            bool ran = await _shared.RunExclusiveAsync(L.Text("Import PoB build"), async () =>
            {
                var latest = _shared.Workspace.Latest;
                if (latest is { HasServers: true } or { GameRunning: true } or { EditConflicts.Length: > 0 } or { AccountWriteBlockedReason.Length: > 0 })
                {
                    applyError = L.Text("The game or a LocalExile server started before the import could run. Stop them and try again.");
                    return;
                }
                applyResult = await Task.Run(() => create
                    ? PobSaveApplier.CreateAndApply(root, account.Name, targetCharName, targetLeague, prepared)
                    : PobSaveApplier.Apply(root, account.Name, targetCharName, prepared));
            });

            if (!IsLoaded) return;
            if (!ran)
            {
                ShowToast(L.Text("Import failed"), L.Text("Another Waypoint operation is already running."), ToastKind.Error);
                return;
            }
            if (applyError is not null)
            {
                ShowToast(L.Text("Import failed"), applyError, ToastKind.Error);
                return;
            }
            if (applyResult is not { Ok: true })
            {
                string msg = applyResult?.Message ?? L.Text("The build could not be written to the save database.");
                ShowToast(L.Text("Import failed"), msg, ToastKind.Error);
                return;
            }

            _shared.Logs.Write($"PoB import applied to {account.Name}/{targetCharName}: {prepared.Summary}", Severity.Info);
            ReloadCharacters();
            await _shared.Workspace.ReadAccountsAsync();

            string role = string.IsNullOrWhiteSpace(preview.Ascendancy) ? preview.Class : $"{preview.Class} ({preview.Ascendancy})";
            string title = create
                ? L.Text("Imported as new character '{0}'", targetCharName)
                : L.Text("Imported into '{0}'", targetCharName);
            string detail = preview.Warnings.Count > 0
                ? L.Text("Level {0} {1} · {2} items · {3} gems · {4} passives · {5} warning(s). Backup saved.",
                    preview.Level, role, preview.EquippedItemCount, preview.SocketedGemCount, preview.PassiveCount, preview.Warnings.Count)
                : L.Text("Level {0} {1} · {2} items · {3} gems · {4} passives. Backup saved.",
                    preview.Level, role, preview.EquippedItemCount, preview.SocketedGemCount, preview.PassiveCount);
            ShowToast(title, detail, ToastKind.Success);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            if (!IsLoaded) return;
            SetIssues(BuildIssueRows([ex.Message], []), L.Text("No warnings or errors."));
            ShowToast(L.Text("Import failed"), ex.Message, ToastKind.Error);
        }
        catch (Exception ex)
        {
            if (!IsLoaded) return;
            _shared.Logs.Write($"PoB import failed: {ex.Message}", Severity.Error);
            SetIssues(BuildIssueRows([ex.Message], []), L.Text("No warnings or errors."));
            ShowToast(L.Text("Import failed"), ex.Message, ToastKind.Error);
        }
        finally
        {
            if (IsLoaded)
            {
                SetBusy(false);
                UpdateImportAvailability();
            }
        }
    }

    string DeriveCharacterName(PobPreviewResult preview, string? fileStem)
    {
        static string Sanitize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            string clean = new([.. value.Trim().Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_')]);
            clean = clean.Trim('_', '-');
            while (clean.Contains("__", StringComparison.Ordinal))
                clean = clean.Replace("__", "_", StringComparison.Ordinal);
            return clean.Length > 20 ? clean[..20] : clean;
        }

        string baseName = Sanitize(fileStem);
        if (baseName.Length < 3)
        {
            string role = string.IsNullOrWhiteSpace(preview.Ascendancy) ? preview.Class : preview.Ascendancy;
            baseName = Sanitize(role);
        }
        if (baseName.Length < 3) baseName = "PoB_Build";

        var existing = _accounts.SelectMany(a => a.Characters).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!existing.Contains(baseName)) return baseName;

        string trimmed = baseName.Length > 19 ? baseName[..19] : baseName;
        for (int n = 2; n < 10000; n++)
        {
            string candidate = $"{trimmed}_{n}";
            if (!existing.Contains(candidate)) return candidate;
        }
        return $"PoB_{Guid.NewGuid().ToString("N")[..8]}";
    }

    List<IssueRow> BuildIssueRows(IReadOnlyList<string> errors, IReadOnlyList<string> warnings)
    {
        var rows = new List<IssueRow>(errors.Count + warnings.Count);
        foreach (string err in errors)
            rows.Add(new IssueRow(L.Text("ERROR"), err, PackIconKind.AlertCircleOutline, ErrorTextBrush, ErrorBgBrush));
        foreach (string warn in warnings)
            rows.Add(new IssueRow(L.Text("WARN"), warn, PackIconKind.AlertOutline, WarningTextBrush, WarningBgBrush));
        return rows;
    }

    void SetIssues(List<IssueRow> rows, string emptyText)
    {
        IssuesList.ItemsSource = rows;
        IssuesEmpty.Text = emptyText;
        IssuesEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        IssuesHeading.Text = rows.Count == 0
            ? L.Text("WARNINGS & ERRORS")
            : L.Text("WARNINGS & ERRORS ({0})", rows.Count);
    }

    enum ToastKind { Working, Success, Error }

    void ShowToast(string title, string detail, ToastKind kind)
    {
        ToastBanner.Visibility = Visibility.Visible;
        ToastTitle.Text = title;
        ToastDetail.Text = detail;
        ToastDetail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        switch (kind)
        {
            case ToastKind.Success:
                ToastIcon.Kind = PackIconKind.CheckCircleOutline;
                ToastIcon.Foreground = ToastTitle.Foreground = ToastBanner.BorderBrush = SuccessTextBrush;
                ToastBanner.Background = SuccessBgBrush;
                break;
            case ToastKind.Error:
                ToastIcon.Kind = PackIconKind.AlertCircleOutline;
                ToastIcon.Foreground = ToastTitle.Foreground = ToastBanner.BorderBrush = ErrorTextBrush;
                ToastBanner.Background = ErrorBgBrush;
                break;
            default:
                ToastIcon.Kind = PackIconKind.ProgressClock;
                ToastIcon.Foreground = ToastTitle.Foreground = ToastBanner.BorderBrush = ResourceBrush("Shell.Accent");
                ToastBanner.Background = ResourceBrush("Shell.Panel");
                break;
        }
    }

    void ShowStatus(string text, PackIconKind icon, Brush brush)
    {
        StatusRow.Visibility = Visibility.Visible;
        StatusText.Text = text;
        StatusIcon.Kind = icon;
        StatusIcon.Foreground = brush;
    }

    void HideStatus() => StatusRow.Visibility = Visibility.Collapsed;

    void SetBusy(bool busy)
    {
        _busy = busy;
        LoadFileButton.IsEnabled = !busy;
        ClearButton.IsEnabled = !busy;
        StrictBox.IsEnabled = !busy;
        ModeCombo.IsEnabled = !busy;
        AccountCombo.IsEnabled = !busy;
        LeagueCombo.IsEnabled = !busy;
        CharacterCombo.IsEnabled = !busy;
        ImportButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(SourceBox.Text);
    }

    Brush ResourceBrush(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;
}
