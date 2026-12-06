using System.Net.Http;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Material.Icons;
using Waypoint.Pob;

namespace Waypoint;

/// <summary>
/// Offline Path of Building (PoE 1, 3.29) build importer. The Linux copy of src/Waypoint/PobImportWindow.xaml.cs, in Avalonia.
/// </summary>
partial class PobImportWindow : FormWindow
{
    sealed record ItemRow(string Slot, string Title, string Meta);
    sealed record SkillRow(string Slot, string Gems);
    sealed record IssueRow(string Message, MaterialIconKind Icon, IBrush Brush);
    sealed record CharacterChoice(PobCharacterInfo Info)
    {
        public override string ToString()
        {
            string role = string.IsNullOrWhiteSpace(Info.Ascendancy) ? Info.Class : $"{Info.Class} ({Info.Ascendancy})";
            string dead = Info.IsHardcoreDead ? " [Dead HC]" : "";
            return $"{Info.Name} — Lv {Info.Level} {role} [{Info.League}]{dead}";
        }
    }

    readonly Shared _shared;
    PobPreviewResult? _preview;
    CancellationTokenSource? _previewCts;
    bool _busy;

    internal PobImportWindow(Shared shared)
    {
        _shared = shared;
        InitializeComponent();
        ShowInTaskbar = true;
        _shared.Workspace.Changed += OnWorkspaceChanged;
        _shared.LiveRunning += OnLiveRunning;
        Opened += (_, _) =>
        {
            ReloadCharacters();
            UpdateApplyAvailability();
        };
        Closed += (_, _) =>
        {
            _previewCts?.Cancel();
            _previewCts?.Dispose();
            _shared.Workspace.Changed -= OnWorkspaceChanged;
            _shared.LiveRunning -= OnLiveRunning;
        };
    }

    string RepoRoot => Environment.CurrentDirectory;

    void OnWorkspaceChanged() => Dispatcher.UIThread.Post(UpdateApplyAvailability);
    void OnLiveRunning(bool _) => Dispatcher.UIThread.Post(UpdateApplyAvailability);

    void SourceChanged(object? sender, TextChangedEventArgs e)
    {
        string text = (SourceBox.Text ?? "").Trim();
        FetchUrlButton.IsEnabled = !_busy && PobUrlFetcher.IsSupportedUrl(text);
        if (_preview is not null)
        {
            _preview = null;
            UpdateApplyAvailability();
        }
    }

    void StrictChanged(object? sender, RoutedEventArgs e)
    {
        if (_preview is not null && !string.IsNullOrWhiteSpace(SourceBox.Text))
            _ = RunPreviewAsync();
    }

    void ClearClicked(object? sender, RoutedEventArgs e)
    {
        _previewCts?.Cancel();
        SourceBox.Text = "";
        _preview = null;
        ItemsList.ItemsSource = null;
        SkillsList.ItemsSource = null;
        IssuesList.ItemsSource = null;
        ItemsTab.Header = L.Text("Items");
        SkillsTab.Header = L.Text("Skills");
        WarningsTab.Header = L.Text("Warnings & errors");
        SetPreviewBanner(L.Text("Paste a PoB 3.29 code or load an XML file to preview."), "", MaterialIconKind.InformationOutline, "Shell.Accent");
        UpdateApplyAvailability();
    }

    async void LoadFileClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.Text("Open Path of Building build file"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Path of Building") { Patterns = ["*.xml", "*.txt"] },
                FilePickerFileTypes.All,
            ],
        });
        if (files.Count == 0) return;
        try
        {
            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            SourceBox.Text = await reader.ReadToEndAsync();
            await RunPreviewAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetPreviewBanner(L.Text("Could not read file"), ex.Message, MaterialIconKind.AlertCircleOutline, "Shell.Error");
        }
    }

    async void FetchUrlClicked(object? sender, RoutedEventArgs e)
    {
        string url = (SourceBox.Text ?? "").Trim();
        if (!PobUrlFetcher.IsSupportedUrl(url)) return;
        SetBusy(true);
        SetPreviewBanner(L.Text("Fetching build code…"), url, MaterialIconKind.CloudDownloadOutline, "Shell.Accent");
        try
        {
            string code = await PobUrlFetcher.FetchAsync(url);
            if (!IsVisible) return;
            SourceBox.Text = code;
            SetBusy(false);
            await RunPreviewAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            if (!IsVisible) return;
            SetBusy(false);
            SetPreviewBanner(L.Text("Could not fetch URL"), ex.Message, MaterialIconKind.AlertCircleOutline, "Shell.Error");
        }
    }

    async void PreviewClicked(object? sender, RoutedEventArgs e) => await RunPreviewAsync();

    async Task RunPreviewAsync()
    {
        string input = (SourceBox.Text ?? "").Trim();
        if (input.Length == 0)
        {
            SetPreviewBanner(L.Text("Paste a PoB 3.29 code or load an XML file to preview."), "", MaterialIconKind.InformationOutline, "Shell.Accent");
            return;
        }
        if (PobUrlFetcher.IsSupportedUrl(input))
        {
            SetPreviewBanner(L.Text("Sharing link detected"), L.Text("Click Fetch URL to download this build code, or paste an offline share code / XML directly."), MaterialIconKind.LinkVariant, "Shell.Warning");
            return;
        }

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = _previewCts = new CancellationTokenSource();
        bool strict = StrictBox.IsChecked == true;
        string root = RepoRoot;

        SetBusy(true);
        SetPreviewBanner(L.Text("Analyzing build offline…"), "", MaterialIconKind.ProgressClock, "Shell.Accent");
        try
        {
            var result = await Task.Run(() => PobBuildImporter.Preview(input, root, strict, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || !IsVisible) return;
            _preview = result;
            ShowPreview(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!IsVisible) return;
            _preview = null;
            SetPreviewBanner(L.Text("Preview failed"), ex.Message, MaterialIconKind.AlertCircleOutline, "Shell.Error");
        }
        finally
        {
            if (IsVisible)
            {
                SetBusy(false);
                UpdateApplyAvailability();
            }
        }
    }

    void ShowPreview(PobPreviewResult result)
    {
        var items = result.ItemSummaries.Select(i =>
        {
            string title = string.IsNullOrWhiteSpace(i.Name) || string.Equals(i.Name, i.BaseType, StringComparison.OrdinalIgnoreCase)
                ? i.BaseType
                : $"{i.Name} ({i.BaseType})";
            var tags = new List<string> { i.Rarity };
            if (i.SocketCount > 0) tags.Add($"{i.SocketCount}S/{i.GemCount}G");
            if (i.Corrupted) tags.Add("Corrupted");
            if (i.Synthesised) tags.Add("Synthesised");
            if (i.Vestigial) tags.Add("Vestigial");
            if (i.Warnings.Count > 0) tags.Add($"{i.Warnings.Count} warn");
            return new ItemRow(i.Slot, title, string.Join(" · ", tags));
        }).ToList();
        ItemsList.ItemsSource = items;
        ItemsTab.Header = L.Text("Items ({0})", items.Count);

        var skills = result.SkillSummaries.Select(s =>
        {
            string gems = s.Gems.Count > 0 ? string.Join(" + ", s.Gems) : "(empty)";
            if (!s.Enabled) gems = "[Disabled] " + gems;
            if (!string.IsNullOrWhiteSpace(s.ImbuedSupport)) gems += $" [Imbued: {s.ImbuedSupport}]";
            return new SkillRow(string.IsNullOrWhiteSpace(s.Slot) ? "Unassigned" : s.Slot, gems);
        }).ToList();
        SkillsList.ItemsSource = skills;
        SkillsTab.Header = L.Text("Skills ({0})", skills.Count);

        var errBrush = ResourceBrush("Shell.Error");
        var warnBrush = ResourceBrush("Shell.Warning");
        var issues = new List<IssueRow>();
        foreach (string err in result.Errors)
            issues.Add(new IssueRow(err, MaterialIconKind.AlertCircleOutline, errBrush));
        foreach (string warn in result.Warnings)
            issues.Add(new IssueRow(warn, MaterialIconKind.AlertOutline, warnBrush));
        IssuesList.ItemsSource = issues;
        WarningsTab.Header = L.Text("Warnings & errors ({0})", issues.Count);

        if (!result.Success)
        {
            SetPreviewBanner(L.Text("Build cannot be imported"),
                result.Errors.Count > 0 ? result.Errors[0] : L.Text("See the Warnings & errors tab for details."),
                MaterialIconKind.AlertCircleOutline, "Shell.Error");
            PreviewTabs.SelectedItem = WarningsTab;
            return;
        }

        string role = string.IsNullOrWhiteSpace(result.Ascendancy) ? result.Class : $"{result.Class} ({result.Ascendancy})";
        if (!string.IsNullOrWhiteSpace(result.Bloodline)) role += $" / {result.Bloodline}";
        string headline = L.Text("Level {0} {1}", result.Level, role);
        var parts = new List<string>
        {
            L.Text("{0} passives", result.PassiveCount),
            L.Text("{0} masteries", result.MasteryCount),
            L.Text("{0} items", result.EquippedItemCount),
            L.Text("{0} gems", result.SocketedGemCount),
        };
        if (result.ClusterCount > 0) parts.Add(L.Text("{0} cluster nodes", result.ClusterCount));
        if (result.TattooCount > 0) parts.Add(L.Text("{0} tattoos", result.TattooCount));
        if (!string.IsNullOrWhiteSpace(result.Bandit)) parts.Add($"Bandit: {result.Bandit}");
        if (!string.IsNullOrWhiteSpace(result.PantheonMajor) || !string.IsNullOrWhiteSpace(result.PantheonMinor))
            parts.Add($"Pantheon: {string.Join(" / ", new[] { result.PantheonMajor, result.PantheonMinor }.Where(s => !string.IsNullOrWhiteSpace(s)))}");
        if (result.Warnings.Count > 0) parts.Add(L.Text("{0} warning(s)", result.Warnings.Count));

        SetPreviewBanner(headline, string.Join(" · ", parts),
            result.Warnings.Count > 0 ? MaterialIconKind.AlertOutline : MaterialIconKind.CheckCircleOutline,
            result.Warnings.Count > 0 ? "Shell.Warning" : "Shell.Success");
    }

    void ReloadCharactersClicked(object? sender, RoutedEventArgs e)
    {
        ReloadCharacters();
        _ = _shared.Workspace.RefreshAsync();
    }

    void ReloadCharacters()
    {
        string? prevAcc = (AccountCombo.SelectedItem as PobAccountInfo)?.Name;
        string? prevChar = (CharacterCombo.SelectedItem as CharacterChoice)?.Info.Name;
        try
        {
            var accounts = PobSaveApplier.ListAccountsAndCharacters(RepoRoot);
            AccountCombo.ItemsSource = accounts;
            var pickedAcc = accounts.FirstOrDefault(a => string.Equals(a.Name, prevAcc, StringComparison.OrdinalIgnoreCase))
                ?? accounts.FirstOrDefault();
            AccountCombo.SelectedItem = pickedAcc;
            PopulateCharacters(pickedAcc, prevChar);
        }
        catch (Exception ex)
        {
            AccountCombo.ItemsSource = null;
            CharacterCombo.ItemsSource = null;
            SetApplyStatus(L.Text("Could not read save database: {0}", ex.Message), MaterialIconKind.AlertCircleOutline, "Shell.Error");
        }
        UpdateApplyAvailability();
    }

    void AccountChanged(object? sender, SelectionChangedEventArgs e)
    {
        PopulateCharacters(AccountCombo.SelectedItem as PobAccountInfo, null);
        UpdateApplyAvailability();
    }

    void CharacterChanged(object? sender, SelectionChangedEventArgs e) => UpdateApplyAvailability();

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

    void UpdateApplyAvailability()
    {
        var acc = AccountCombo.SelectedItem as PobAccountInfo;
        var ch = (CharacterCombo.SelectedItem as CharacterChoice)?.Info;
        bool hasPreview = _preview is { Success: true, PreparedBuild: not null };

        if (!AreServicesStopped(out string stopReason))
        {
            ApplyButton.IsEnabled = false;
            SetApplyStatus(stopReason, MaterialIconKind.AlertOutline, "Shell.Warning");
            return;
        }
        if (acc is null || ch is null)
        {
            ApplyButton.IsEnabled = false;
            SetApplyStatus(L.Text("Create a character in LocalExile first, then click Reload."), MaterialIconKind.InformationOutline, "Shell.TextSecondary");
            return;
        }
        if (ch.IsHardcoreDead)
        {
            ApplyButton.IsEnabled = false;
            SetApplyStatus(L.Text("Cannot import into a dead Hardcore character."), MaterialIconKind.AlertCircleOutline, "Shell.Error");
            return;
        }
        if (!hasPreview)
        {
            ApplyButton.IsEnabled = false;
            SetApplyStatus(L.Text("Preview a valid Path of Building 3.29 build to enable import."), MaterialIconKind.InformationOutline, "Shell.TextSecondary");
            return;
        }
        ApplyButton.IsEnabled = !_busy;
        SetApplyStatus(
            L.Text("Ready to back up saves and replace equipped gear, flasks, skill gems, and passives on {0} (backpack, waypoints, quests, and atlas stay intact).", ch.Name),
            MaterialIconKind.CheckCircleOutline, "Shell.Success");
    }

    async void ApplyClicked(object? sender, RoutedEventArgs e)
    {
        if (_preview is not { Success: true, PreparedBuild: { } prepared }) return;
        if (AccountCombo.SelectedItem is not PobAccountInfo account || CharacterCombo.SelectedItem is not CharacterChoice { Info: var character }) return;
        if (character.IsHardcoreDead) return;
        if (!AreServicesStopped(out string stopReason))
        {
            Dialog.Tell(this, DialogKind.Warning, L.Text("Cannot import right now"), stopReason);
            return;
        }

        string confirmText = L.Text(
            "Import Level {0} {1} into {2} ({3})?\n\nWaypoint will create a backup first. Equipped gear, flasks, sockets/gems, passive tree, masteries, tattoos, ascendancy, pantheon, and bandit choice will be replaced. Your backpack (MainInventory), waypoints, quests, gold, and Atlas progress will be preserved.",
            prepared.Level,
            string.IsNullOrWhiteSpace(prepared.AscendancyName) ? prepared.Class.ToString() : $"{prepared.Class} / {prepared.AscendancyName}",
            character.Name,
            account.Name);
        if (!Dialog.Ask(this, DialogKind.Warning, L.Text("Import PoB build into character"), confirmText, L.Text("Backup & import"), L.Text("Cancel"), cancelByDefault: true))
            return;

        SetBusy(true);
        try
        {
            SetApplyStatus(L.Text("Creating save backup…"), MaterialIconKind.ProgressClock, "Shell.Accent");
            var backup = await _shared.Workspace.OperateAsync("Backup", L.Text("Back up now"), quiet: true);
            string root = RepoRoot;
            if (backup is not { Ok: true })
            {
                string fallbackDir = Path.Combine(root, "data", "backups", $"pob-import-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
                await Task.Run(() => PobSaveApplier.CreateSqliteBackup(root, fallbackDir));
            }

            PobApplyResult? applyResult = null;
            string? applyError = null;
            bool ran = await _shared.RunExclusiveAsync(L.Text("Import PoB build"), async () =>
            {
                await _shared.Workspace.RefreshAsync();
                var latest = _shared.Workspace.Latest;
                if (latest is { HasServers: true } or { GameRunning: true } or { EditConflicts.Length: > 0 } or { AccountWriteBlockedReason.Length: > 0 })
                {
                    applyError = L.Text("The game or a LocalExile server started before the import could run. Stop them and try again.");
                    return;
                }
                applyResult = await Task.Run(() => PobSaveApplier.Apply(root, account.Name, character.Name, prepared));
            });

            if (!IsVisible) return;
            if (!ran)
            {
                SetApplyStatus(L.Text("Another Waypoint operation is already running."), MaterialIconKind.AlertOutline, "Shell.Warning");
                return;
            }
            if (applyError is not null)
            {
                Dialog.Tell(this, DialogKind.Warning, L.Text("Import cancelled"), applyError);
                SetApplyStatus(applyError, MaterialIconKind.AlertOutline, "Shell.Warning");
                return;
            }
            if (applyResult is not { Ok: true })
            {
                string msg = applyResult?.Message ?? L.Text("The build could not be written to the save database.");
                Dialog.Tell(this, DialogKind.Error, L.Text("Import failed"), msg);
                SetApplyStatus(msg, MaterialIconKind.AlertCircleOutline, "Shell.Error");
                return;
            }

            _shared.Logs.Write($"PoB import applied to {account.Name}/{character.Name}: {prepared.Summary}", Severity.Info);
            ReloadCharacters();
            await _shared.Workspace.ReadAccountsAsync();
            SetApplyStatus(applyResult.Message, MaterialIconKind.CheckCircleOutline, "Shell.Success");
            Dialog.Tell(this, DialogKind.Info, L.Text("Build imported"),
                L.Text("{0}\n\nYour previous character state was backed up before applying. Start the servers and log in to play.", applyResult.Message));
        }
        catch (Exception ex)
        {
            if (!IsVisible) return;
            _shared.Logs.Write($"PoB import failed: {ex.Message}", Severity.Error);
            Dialog.Tell(this, DialogKind.Error, L.Text("Import failed"), ex.Message);
            SetApplyStatus(ex.Message, MaterialIconKind.AlertCircleOutline, "Shell.Error");
        }
        finally
        {
            if (IsVisible)
            {
                SetBusy(false);
                UpdateApplyAvailability();
            }
        }
    }

    void SetBusy(bool busy)
    {
        _busy = busy;
        PreviewButton.IsEnabled = !busy;
        LoadFileButton.IsEnabled = !busy;
        ClearButton.IsEnabled = !busy;
        StrictBox.IsEnabled = !busy;
        ReloadCharsButton.IsEnabled = !busy;
        FetchUrlButton.IsEnabled = !busy && PobUrlFetcher.IsSupportedUrl((SourceBox.Text ?? "").Trim());
        if (busy) ApplyButton.IsEnabled = false;
    }

    void SetPreviewBanner(string headline, string details, MaterialIconKind icon, string brushKey)
    {
        BuildHeadline.Text = headline;
        BuildDetails.Text = details;
        BuildDetails.IsVisible = !string.IsNullOrEmpty(details);
        PreviewIcon.Kind = icon;
        PreviewIcon.Foreground = ResourceBrush(brushKey);
    }

    void SetApplyStatus(string text, MaterialIconKind icon, string brushKey)
    {
        ApplyStatus.Text = text;
        ApplyStatusIcon.Kind = icon;
        ApplyStatusIcon.Foreground = ResourceBrush(brushKey);
    }

    IBrush ResourceBrush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush b ? b : Brushes.Gray;
}
