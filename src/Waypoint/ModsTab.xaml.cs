using System.Diagnostics;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Launcher.Core.NativeMods;
using Microsoft.Win32;

namespace Waypoint;

/// <summary>The Mods section, laid out like an addon manager. My Mods: the checkout's mods (ModCatalog), each row's check box
/// turning it on or off at once (mod-state.txt, which a running Gateway applies), with Update when a repository has a newer
/// version. Browse: a mod repository's index (the official LocalExile-Mods, and those the player adds), with Install and
/// Update. A row opens the mod's page (Overview, Settings, Versions); right-clicking it shows its actions, Uninstall among
/// them. The rarer tools are in the ⋮ menus.</summary>
public partial class ModsTab : UserControl
{
    Shared _shared = null!;
    ModBrowser _browser = null!;
    ModEntry[] _entries = [];
    IReadOnlyDictionary<string, BrowseItem> _offers = new Dictionary<string, BrowseItem>();
    bool _busy, _filling, _gateBusy;
    string? _addRepositoryHost;
    readonly System.Windows.Media.Effects.BlurEffect _gateBlur = new() { Radius = 10 };
    readonly CancellationTokenSource _gateCts = new();
    bool _compatSubscribed, _compatExpanded;
    Task? _refreshingClient;
    ModSort _sort = ModSort.Name, _browseSort = ModSort.Name;
    bool _descending, _browseDescending;
    // The mod whose page is open (a repository's listing, the installed mod, or both), and the page it was opened from.
    BrowseItem? _pageItem;
    ModEntry? _pageEntry;
    string _pageReadme = "";
    IReadOnlyDictionary<string, string> _pageChangelogSections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    bool _pageChangelogLoaded;
    readonly Dictionary<string, bool> _versionExpanded = new(StringComparer.Ordinal);
    IReadOnlyList<ModCommand> _pageCommands = [];
    int _pageGeneration;
    int _browseGeneration;
    ModSettingsForm? _form;
    SettingsEditor? _settingsEditor;
    ModJob? _pageJob;
    Task<bool>? _ensuringLece;
    readonly Dictionary<string, Func<object?>> _inputs = new(StringComparer.Ordinal);

    /// <summary>Gateway log: the window opens the Logs section on that source.</summary>
    internal event Action? ShowGatewayLog;

    public ModsTab() => InitializeComponent();

    bool AdvancedModdingUi => _shared.Settings.AdvancedModdingUi;
    RuntimeSnapshot? State => _shared.Workspace.Latest;
    ModSource? Source => SourcePicker.SelectedItem is ComboBoxItem { Tag: ModSource source } ? source : null;
    bool PageOpen => ModPage.Visibility == Visibility.Visible;
    Window? Owner => Window.GetWindow(this);

    internal void Attach(Shared shared)
    {
        _shared = shared;
        _browser = shared.ModBrowser;
        OutputView.Attach(shared);
        // A release cannot build, and live status needs the client bridge it does not have.
        if (Repo.IsInstall) BuildAllItem.Visibility = CheckModsItem.Visibility = Visibility.Collapsed;
        shared.Workspace.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            Render();
            _ = RefreshClientAsync();
        });
        _browser.JobsChanged += () => Dispatcher.BeginInvoke(Render);
        _browser.IconsChanged += () => Dispatcher.BeginInvoke(Render);
        NativeModsLaunch.StateChanged += () => Dispatcher.BeginInvoke(Render);
        GitHubRateLimit.Shared.Changed += () => Dispatcher.BeginInvoke(() => { if (IsVisible) Render(); });
        shared.LiveRunning += running => Dispatcher.BeginInvoke(() =>
        {
            _busy = running;
            Render();
        });
        L.Current.PropertyChanged += (_, _) =>
        {
            FillSources();
            Render();
        };
        Loaded += (_, _) =>
        {
            SubscribeCompatibility();
            if (_shared is not null)
            {
                RenderCompatibilityBar();
                Filter();
            }
        };
        Unloaded += (_, _) =>
        {
            UnsubscribeCompatibility();
            if (Window.GetWindow(this) is null)
            {
                try { _gateCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        };
        SubscribeCompatibility();
        IsVisibleChanged += async (_, e) =>
        {
            if (!(bool)e.NewValue) return;
            await shared.Workspace.RefreshAsync();
            await ModBrowser.RefreshClientVersionAsync();
            var entries = State is null ? [] : ModCatalog.Read(State);
            await _browser.ReadAllAsync(again: false, entries);
            FillSources();
            Render();
        };
        // The Gateway logs a mod it loads, reloads or fails to load: My Mods follows its log while it is shown.
        var watch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        watch.Tick += (_, _) => { if (IsVisible && GatewayMods.Changed(State)) Render(); };
        watch.Start();
        FillSources();
        Render();
        _ = RefreshClientAsync();
    }

    async Task RefreshClientAsync()
    {
        if (_refreshingClient is { IsCompleted: false }) return;
        var previous = Repo.ClientVersion;
        var task = ModBrowser.RefreshClientVersionAsync();
        _refreshingClient = task;
        await task;
        if (_shared is not null && !Equals(previous, Repo.ClientVersion))
            Render();
    }

    internal void RefreshAdvancedModdingUi()
    {
        if (_shared is not null) Render();
    }

    // ---- Unified Mods Gate ----

    void UpdateModsGate()
    {
        if (_shared is null) return;
        bool enabled = ModsGate.IsEnabled(_shared);
        bool unlocked = enabled && !_gateBusy;
        bool wasFilling = _filling;
        _filling = true;
        ModsMasterToggle.IsChecked = enabled;
        _filling = wasFilling;
        ModsMasterToggle.IsEnabled = !_gateBusy && !_busy;
        ModsGateOverlay.Visibility = unlocked ? Visibility.Collapsed : Visibility.Visible;
        ModsContent.Effect = unlocked ? null : _gateBlur;
        ModsContent.IsHitTestVisible = unlocked;
        ModsContent.IsEnabled = unlocked;
        ModsContent.Opacity = unlocked ? 1.0 : 0.45;
        if (!unlocked && PageOpen) ClosePage(this, new RoutedEventArgs());
    }

    async void EnableModsClicked(object sender, RoutedEventArgs e)
    {
        if (_shared is null || _gateBusy) return;
        _gateBusy = true;
        bool finished = false;
        EnableModsButton.IsEnabled = false;
        ModsMasterToggle.IsEnabled = false;
        ModsGateProgress.Visibility = Visibility.Visible;
        ModsGateStatus.Foreground = Theme.Brush("Shell.TextSecondary");
        ModsGateStatus.Text = L.Text("Enabling Mods…");
        ModsGateStatus.Visibility = Visibility.Visible;
        try
        {
            var result = await ModsGate.EnableModsAsync(
                _shared,
                text => Dispatcher.BeginInvoke(() =>
                {
                    if (!finished) ModsGateStatus.Text = text;
                }),
                _gateCts.Token);
            finished = true;
            if (_gateCts.IsCancellationRequested || !IsLoaded) return;
            if (!result.Succeeded)
            {
                ModsGateStatus.Foreground = Theme.Brush("Shell.Error");
                ModsGateStatus.Text = result.Error ?? L.Text("Could not enable Mods.");
                return;
            }
            ModsGateStatus.Text = "";
            ModsGateStatus.Visibility = Visibility.Collapsed;
            FillSources();
            if (result.Warnings is { Count: > 0 } warnings && Owner is { } owner)
                Dialog.Tell(owner, DialogKind.Info, L.Text("Mods enabled"), string.Join("\n", warnings));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
            or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException
            or OperationCanceledException)
        {
            finished = true;
            if (_gateCts.IsCancellationRequested || !IsLoaded) return;
            ModsGateStatus.Foreground = Theme.Brush("Shell.Error");
            ModsGateStatus.Text = L.Describe(ex.Message);
        }
        finally
        {
            finished = true;
            _gateBusy = false;
            if (IsLoaded)
            {
                ModsGateProgress.Visibility = Visibility.Collapsed;
                EnableModsButton.IsEnabled = true;
                Render();
            }
        }
    }

    async void MasterModsToggled(object sender, RoutedEventArgs e)
    {
        if (_filling || _gateBusy || _shared is null) return;
        bool targetEnabled = ModsMasterToggle.IsChecked == true;
        if (targetEnabled)
        {
            EnableModsClicked(sender, e);
            return;
        }
        _gateBusy = true;
        ModsMasterToggle.IsEnabled = false;
        try
        {
            var result = await ModsGate.DisableModsAsync(_shared, _gateCts.Token);
            if (_gateCts.IsCancellationRequested || !IsLoaded) return;
            if (!result.Succeeded && Owner is { } owner)
                Dialog.Tell(
                    owner,
                    DialogKind.Warning,
                    L.Text("Mods"),
                    result.Error ?? L.Text("Could not disable Mods."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or OperationCanceledException)
        {
            if (!_gateCts.IsCancellationRequested && IsLoaded && Owner is { } owner)
                Dialog.Tell(owner, DialogKind.Warning, L.Text("Mods"), L.Describe(ex.Message));
        }
        finally
        {
            _gateBusy = false;
            if (IsLoaded) Render();
        }
    }

    // ---- Lists ----

    void Render()
    {
        UpdateModsGate();
        var state = State;
        bool supported = state?.ModEnvironment is { Supported: true };
        string notice = "";
        try { _entries = state is null ? [] : ModCatalog.Read(state); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _entries = [];
            notice = L.Text("Could not inspect mods: ") + ex.Message;
        }
        if (state is not null && supported && !state.ModEnvironment!.Enabled) notice = L.Text("Mods off in launch profile (Game_MODS=0)");
        string conflicts = state is { EditConflicts.Length: > 0 } ? string.Join("\n", state.EditConflicts) : "";
        notice = string.Join("\n", new[] { ModsText.MayNotLoadNotice(), notice, conflicts, ModsText.NativeModsNotice(_entries, _browser.NativeModsEnabled, _browser.NativeModsWarning), ModsText.ChoicesNotice(state), _browser.RestartNotice(state) }.Where(s => s.Length > 0));
        if (Repo.LegacyReleaseMods) notice = L.Text("This release does not declare compatibility with downloadable mods. Use a current source checkout to install or update mods.");
        Notice.Text = notice;
        Notice.Visibility = notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _offers = _browser.Offers(_entries);
        int updates = _entries.Count(e => _offers.GetValueOrDefault(e.Id)?.Offer == ModOffer.Update);
        UpdateCount.Text = updates.ToString();
        UpdateCountBadge.Visibility = updates > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool canUse = CanUse;
        string? blocked = UnavailableReason();
        UpdateAllButton.IsEnabled = canUse && updates > 0;
        UpdateAllButton.ToolTip = canUse ? null : blocked;
        ToolTipService.SetShowOnDisabled(UpdateAllButton, true);
        InstallFolderItem.IsEnabled = canUse;
        BuildAllItem.IsEnabled = canUse && _entries.Any(e => e.Project.Length > 0);
        var gateway = state?.Services.FirstOrDefault(s => s.Name == "Gateway");
        CheckModsItem.IsEnabled = canUse && gateway?.Status == "Ready" && state!.GameRunning;
        OpenModsButton.IsEnabled = supported && Directory.Exists(state!.ModEnvironment!.Folder) && ModCatalog.Physical(state.ModEnvironment.Folder);
        AutoBackupItem.IsChecked = _shared.Settings.AutomaticBackups;
        if (!supported)
            _shared.ModCompatibility.Clear();
        else if (!_busy)
            _ = _browser.RequestCompatibilityCheck(_entries, force: false);
        RenderCompatibilityBar();
        Filter();
        ShowBrowse();
        if (PageOpen) RefreshPage();
    }

    void SubscribeCompatibility()
    {
        if (_shared is null || _compatSubscribed) return;
        _shared.ModCompatibility.Changed += OnCompatibilityChanged;
        _compatSubscribed = true;
    }

    void UnsubscribeCompatibility()
    {
        if (_shared is null || !_compatSubscribed) return;
        _shared.ModCompatibility.Changed -= OnCompatibilityChanged;
        _compatSubscribed = false;
    }

    void OnCompatibilityChanged(ModLoadoutCheckReport? report) =>
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_shared is null || !_compatSubscribed) return;
            RenderCompatibilityBar();
            Filter();
        });

    void RenderCompatibilityBar()
    {
        var state = State;
        bool supported = state?.ModEnvironment is { Supported: true };
        if (!supported)
        {
            CompatibilityBar.Visibility = Visibility.Collapsed;
            return;
        }
        CompatibilityBar.Visibility = Visibility.Visible;
        string root = !string.IsNullOrWhiteSpace(state!.Root) ? state.Root : Environment.CurrentDirectory;
        var report = _shared.ModCompatibility.CurrentForRoot(root);
        bool checking = _shared.ModCompatibility.IsChecking;
        bool hasEnabled = _entries.Any(e => e.Enabled);
        var view = ModsText.LoadoutCompatibility(report, checking, hasEnabled);

        CompatibilityHeadline.Text = view.Headline;
        CompatibilityProgress.Visibility = view.State == LoadoutCompatState.Checking ? Visibility.Visible : Visibility.Collapsed;
        var (iconKind, brushKey) = view.State switch
        {
            LoadoutCompatState.Checking => (MaterialDesignThemes.Wpf.PackIconKind.Refresh, "Shell.Accent"),
            LoadoutCompatState.Clean => (MaterialDesignThemes.Wpf.PackIconKind.CheckCircleOutline, "Shell.Good"),
            LoadoutCompatState.Warning => (MaterialDesignThemes.Wpf.PackIconKind.AlertOutline, "Shell.Warning"),
            LoadoutCompatState.Error => (MaterialDesignThemes.Wpf.PackIconKind.AlertCircleOutline, "Shell.Error"),
            _ => (MaterialDesignThemes.Wpf.PackIconKind.ShieldCheckOutline, "Shell.TextSecondary"),
        };
        CompatibilityIcon.Kind = iconKind;
        CompatibilityIcon.SetResourceReference(Control.ForegroundProperty, brushKey);

        CompatibilityBadge.Visibility = view.ShowBadge ? Visibility.Visible : Visibility.Collapsed;
        if (view.ShowBadge)
        {
            string badgeBrush = report is { ErrorCount: > 0 } ? "Shell.Error" : "Shell.Warning";
            CompatibilityBadge.SetResourceReference(Border.BorderBrushProperty, badgeBrush);
            CompatibilityBadgeText.Text = view.BadgeText;
            CompatibilityBadgeText.SetResourceReference(TextBlock.ForegroundProperty, badgeBrush);
        }

        if (!view.CanExpand) _compatExpanded = false;
        CompatibilityToggleButton.Visibility = view.CanExpand ? Visibility.Visible : Visibility.Collapsed;
        CompatibilityToggleButton.Content = _compatExpanded ? L.Text("Hide details") : L.Text("Details");
        CompatibilityDetailsText.Text = view.DetailsText;
        CompatibilityDetailsPanel.Visibility = view.CanExpand && _compatExpanded ? Visibility.Visible : Visibility.Collapsed;
        CompatibilityRecheckButton.IsEnabled = !checking && !_busy;
    }

    void ToggleCompatibilityDetails(object sender, RoutedEventArgs e)
    {
        _compatExpanded = !_compatExpanded;
        RenderCompatibilityBar();
    }

    void RecheckCompatibility(object sender, RoutedEventArgs e)
    {
        if (_shared is null || State?.ModEnvironment is not { Supported: true } || _busy) return;
        _ = _browser.RequestCompatibilityCheck(_entries, force: true);
        RenderCompatibilityBar();
    }

    /// <summary>Whether a mod operation can start: a checkout with a mod host, no live session, no conflicts. Several can
    /// start; they wait their turn on the checkout.</summary>
    bool CanUse => State is { ModEnvironment.Supported: true, EditConflicts.Length: 0 } && !_busy && !Repo.LegacyReleaseMods;

    /// <summary>Why mod changes are currently disabled, or null when <see cref="CanUse"/> is true.</summary>
    string? UnavailableReason() => Repo.LegacyReleaseMods
        ? L.Text("This release does not declare compatibility with downloadable mods. Use a current source checkout to install or update mods.")
        : _busy ? L.Text("A workspace operation is in progress.")
        : State is null ? L.Text("Choose and check a workspace to see its mods.")
        : State.ModEnvironment is not { Supported: true } ? L.Text("This revision does not have a supported mod host.")
        : State.EditConflicts.Length > 0 ? string.Join("\n", State.EditConflicts)
        : null;

    void Filter()
    {
        string text = Search.Text.Trim();
        var state = State;
        var failures = GatewayMods.LoadErrors(state);
        ModLoadoutCheckReport? compatReport = state?.ModEnvironment is { Supported: true }
            ? _shared.ModCompatibility.CurrentForRoot(!string.IsNullOrWhiteSpace(state.Root) ? state.Root : Environment.CurrentDirectory)
            : null;
        bool nativeDisabled = !_browser.NativeModsEnabled;
        var rows = ModSorting.Sort(_entries.Select(e => new InstalledRow(e, _offers.GetValueOrDefault(e.Id))
        {
            SourceProblem = _browser.SourceProblem(e.Id),
            Job = _browser.Job(e.Id),
            LoadError = failures.GetValueOrDefault(e.Id, ""),
            NativeModsDisabled = nativeDisabled,
            CompatibilityFindings = compatReport?.ForMod(e.Id) ?? [],
        })
            .Where(r => r.SearchText.Contains(text, StringComparison.OrdinalIgnoreCase)), _sort, _descending).ToList();
        ShowHeadings();
        int updates = _entries.Count(e => _offers.GetValueOrDefault(e.Id)?.Offer == ModOffer.Update);
        InstalledCount.Text = text.Length > 0 ? L.Text("{0} of {1} installed mods", rows.Count, _entries.Length)
            : L.Text("{0} installed · {1} updates", _entries.Length, updates);
        ModList.ItemsSource = rows;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = text.Length > 0 ? L.Text("No mods match your search.")
            : State is null ? L.Text("Choose and check a workspace to see its mods.")
            : State.ModEnvironment is not { Supported: true } ? L.Text("This revision does not have a supported mod host.")
            : L.Text("No mods installed yet. Browse official and community mods to get started.");
    }

    void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_shared is not null) Filter();
    }

    void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != Pages || _shared is null) return;
        ClosePage(this, e);
        if (PageOpen) return;
        bool browse = Pages.SelectedItem == BrowsePage;
        InstalledView.Visibility = browse ? Visibility.Collapsed : Visibility.Visible;
        BrowseView.Visibility = browse ? Visibility.Visible : Visibility.Collapsed;
        if (browse && _browser.NeedsBrowseRead(Source))
            _ = ReadBrowseAsync(again: false);
    }

    async void RefreshInstalled(object sender, RoutedEventArgs e)
    {
        await _shared.Workspace.RefreshAsync();
        await ModBrowser.RefreshClientVersionAsync();
        await _browser.ReadAllAsync(again: true, _entries);
        FillSources();
        Render();
    }

    /// <summary>A click on a row (not on its check box or button) opens the mod's page.</summary>
    void RowClicked(object sender, MouseButtonEventArgs e)
    {
        if ((sender as ListBoxItem)?.DataContext is not (InstalledRow or BrowseItem)) return;
        for (var node = e.OriginalSource as DependencyObject; node is not null and not ListBoxItem;)
        {
            if (node is ButtonBase) return;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        switch ((sender as ListBoxItem)?.DataContext)
        {
            case InstalledRow row: OpenPage(row.Offer, row.Entry); break;
            case BrowseItem item: OpenPage(item, item.MatchingInstallation); break;
        }
    }

    void RowMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListBoxItem { ContextMenu: { } menu } row) return;
        var (item, entry) = row.DataContext switch
        {
            InstalledRow r => (r.Offer, r.Entry),
            BrowseItem b => (b, b.MatchingInstallation),
            _ => ((BrowseItem?)null, (ModEntry?)null),
        };
        FillMenu(menu, item, entry, withView: true);
    }

    /// <summary>A mod's actions, for its row's right-click menu and its page's ⋮.</summary>
    void FillMenu(ContextMenu menu, BrowseItem? item, ModEntry? entry, bool withView)
    {
        menu.Items.Clear();
        MenuItem Add(string text, string icon, Action run, bool enabled = true)
        {
            var menuItem = new MenuItem { Header = text, Icon = new MaterialDesignThemes.Wpf.PackIcon { Kind = Enum.Parse<MaterialDesignThemes.Wpf.PackIconKind>(icon) }, IsEnabled = enabled };
            menuItem.Click += (_, _) => run();
            menu.Items.Add(menuItem);
            return menuItem;
        }
        if (item is { CanAct: true }) Add(item.ActionText, "Download", () => _ = InstallItemAsync(item), CanUse);
        else if (item is { Installed: not null, Trust: ModTrust.Ready }) Add(L.Text("Reinstall"), "DownloadOutline", () => _ = InstallItemAsync(item), CanUse && _browser.Job(item.Listing.Id) is null);
        if (withView) Add(L.Text("View mod"), "EyeOutline", () => OpenPage(item, entry));
        if (entry is not null && Directory.Exists(entry.Folder) && ModCatalog.Physical(entry.Folder)) Add(L.Text("Open folder"), "FolderOpenOutline", () => OpenFolder(entry.Folder));
        if (item is not null)
        {
            Add(L.Text(item.Canonical.IsGitee ? "Open on Gitee" : "Open on GitHub"), "Github", () => OpenLink(item.Canonical.ModPage(item.Listing)));
            Add(L.Text("Copy mod link"), "LinkVariant", () => Clipboard.SetText(item.Canonical.ModPage(item.Listing)));
        }
        if (entry is not null)
        {
            if (entry.SettingsFile.Length > 0) Add(L.Text("Reset settings"), "CogRefreshOutline", () => _ = ResetSettingsOfAsync(entry), CanUse);
            if (Repo.IsInstall == false && entry.Fingerprint.Length > 0 && CanUse && State?.Services.FirstOrDefault(s => s.Name == "Gateway") is { Status: "Ready" } && State.GameRunning)
                Add(L.Text("Reload mod"), "Reload", () => _ = _shared.Workspace.OperateAsync("ReloadMod", L.Text("Reload mod"), mod: new(entry.Id)));
            if (entry.Project.Length > 0 && !Repo.IsInstall) Add(L.Text("Build mod"), "Hammer", () => _ = BuildAsync(entry), CanUse && _browser.Job(entry.Id) is null);
            if (DepotAssetLaunchUi.HasMissingDepotAssetsFast(Environment.CurrentDirectory, entry))
                Add(L.Text("Download Steam assets…"), "DownloadOutline", () =>
                {
                    var depotReq = DepotAssetLaunchUi.TryBuildDownloadRequest(Environment.CurrentDirectory, entry);
                    if (depotReq is null) { Render(); return; }
                    if (DepotAssetDownloadWindow.ShowForMod(Owner, Environment.CurrentDirectory, depotReq, line => _shared.Logs.Write(line)))
                        Render();
                }, CanUse);
            menu.Items.Add(new Separator());
            Add(L.Text("Uninstall"), "TrashCanOutline", () => _ = UninstallAsync(entry), CanUse && _browser.Job(entry.Id) is null);
        }
    }

    void OpenMenu(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    // ---- On, off, install, uninstall ----

    void ToggleFromList(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: InstalledRow row }) Toggle(row.Entry, !row.Entry.Enabled);
    }

    void TogglePage(object sender, RoutedEventArgs e)
    {
        if (_pageEntry is { } entry) Toggle(entry, !entry.Enabled);
    }

    /// <summary>Saves a choice under the workspace lock, prompting to enable/install required dependencies when turning ON
    /// or to cascade-disable dependents when turning OFF.</summary>
    async void Toggle(ModEntry entry, bool enabled)
    {
        try
        {
            if (entry.Fingerprint.Length == 0) throw new InvalidOperationException(L.Text("Build or install this mod first; its binary manifest is missing."));
            if (!enabled)
            {
                var dependents = ModCompatibilityResolver.FindInstalledDependents(entry.Id, _entries, enabledOnly: true);
                if (dependents.Count > 0)
                {
                    var (title, message, details, confirm) = ModsText.DisableCascadePrompt(entry, dependents);
                    int answer = Dialog.Show(Owner, DialogKind.Warning, title, message, details.Length > 0 ? details : null,
                        [confirm, L.Text("Cancel")], defaultButton: 1);
                    if (answer != 0) { Render(); return; }
                    var toDisable = dependents.Append(entry).ToArray();
                    if (!await _browser.SetEnabledBatchAsync(toDisable, false))
                        Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, L.Text("A workspace operation is in progress."));
                    Render();
                    return;
                }
                if (!await _browser.SetEnabledAsync(entry, false))
                    Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, L.Text("A workspace operation is in progress."));
                Render();
                return;
            }

            // Turning ON: check required dependencies and active incompatibilities.
            var catalogItems = _browser.CatalogItems(_entries, preferredPublisher: entry.Origin?.Publisher);
            var catalogOffers = _browser.CatalogOffers(_entries, onlyInstallable: true, preferredPublisher: entry.Origin?.Publisher);
            var builtIn = _browser.BuiltInModules();
            var report = ModCompatibilityResolver.Resolve(entry.Id, _entries, catalogOffers, builtIn, preferInstalled: true);
            var plan = new ModInstallPlan(entry.Id, report);
            if (plan.HasBlockingRequired && await _browser.EnsureRepositoriesLoadedForPlanAsync(plan))
            {
                catalogItems = _browser.CatalogItems(_entries, preferredPublisher: entry.Origin?.Publisher);
                catalogOffers = _browser.CatalogOffers(_entries, onlyInstallable: true, preferredPublisher: entry.Origin?.Publisher);
                report = ModCompatibilityResolver.Resolve(entry.Id, _entries, catalogOffers, builtIn, preferInstalled: true);
                plan = new ModInstallPlan(entry.Id, report);
            }

            var toEnableIds = new List<string>();
            if (plan.HasBlockingRequired)
            {
                var blockers = plan.UnavailableMissingRequired
                    .Concat(plan.VersionUnavailableRequired)
                    .Concat(plan.UnbuiltRequired)
                    .Concat(plan.InstallableOrUpdatableRequired)
                    .Select(b => "• " + b.Title + (b.RequiredVersion.Length > 0 ? $" ({b.RequiredVersion})" : ""))
                    .ToArray();
                int answer = Dialog.Show(Owner, DialogKind.Warning,
                    L.Text("Enable {0}?", entry.DisplayTitle),
                    L.Text("{0} has missing, incompatible, or unbuilt required dependencies. It may not load until they are resolved.", entry.DisplayTitle),
                    string.Join("\n", blockers),
                    [L.Text("Enable anyway"), L.Text("Cancel")],
                    defaultButton: 1);
                if (answer != 0) { Render(); return; }
            }
            else if (plan.HasAvailableMissingRequired || plan.HasUpdatableRequired)
            {
                var needed = plan.ActionableRequired;
                string details = string.Join("\n", needed.Select(d =>
                    "• " + d.Title + d.Status switch
                    {
                        ModRelationStatus.UpdateAvailable => $" ({d.InstalledVersion} → {d.TargetVersion})",
                        ModRelationStatus.Installed when !d.IsEnabled => $" ({L.Text("disabled · will enable")})",
                        _ when d.TargetVersion.Length > 0 => $" ({d.TargetVersion})",
                        _ => "",
                    }));
                int answer = Dialog.Show(Owner, DialogKind.Warning,
                    L.Text("Enable {0}?", entry.DisplayTitle),
                    L.Text("{0} requires {1} missing or outdated dependency mod(s) to work. Install/update and enable them first?", entry.DisplayTitle, needed.Count),
                    details,
                    [L.Text("Install & enable"), L.Text("Enable anyway"), L.Text("Cancel")],
                    defaultButton: 0);
                if (answer == 2 || answer < 0) { Render(); return; }
                if (answer == 0)
                {
                    var steps = ModBrowser.BuildDependencyInstallSteps(entry.Id, plan, [], _entries, catalogOffers, builtIn, includeTarget: false);
                    var approvedRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var step in steps.Where(s => s.NeedsPackageInstall))
                    {
                        var stepItem = catalogItems.GetValueOrDefault(step.Id);
                        if (stepItem is null)
                        {
                            Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, L.Text("Could not find {0} in configured repositories.", step.Id));
                            Render();
                            return;
                        }
                        var resolved = _browser.ResolveReleaseForVersion(stepItem, step.TargetVersion);
                        if (!await InstallSingleVerifiedAsync(resolved, approvedRepos)) { Render(); return; }
                    }
                    if (State is not null) _entries = ModCatalog.Read(State);
                    toEnableIds.AddRange(plan.Report.Required.Select(r => r.Id));
                }
            }
            else if (plan.HasUnbuiltRequired)
            {
                var blockers = plan.UnbuiltRequired
                    .Select(b => "• " + b.Title + (b.RequiredVersion.Length > 0 ? $" ({b.RequiredVersion})" : ""))
                    .ToArray();
                int answer = Dialog.Show(Owner, DialogKind.Warning,
                    L.Text("Enable {0}?", entry.DisplayTitle),
                    L.Text("{0} has missing, incompatible, or unbuilt required dependencies. It may not load until they are resolved.", entry.DisplayTitle),
                    string.Join("\n", blockers),
                    [L.Text("Enable anyway"), L.Text("Cancel")],
                    defaultButton: 1);
                if (answer != 0) { Render(); return; }
            }
            else if (plan.HasDisabledRequired)
            {
                var disabledDeps = plan.DisabledRequired
                    .Select(d => _entries.FirstOrDefault(e => string.Equals(e.Id, d.Id, StringComparison.OrdinalIgnoreCase)))
                    .OfType<ModEntry>()
                    .ToArray();
                if (disabledDeps.Length > 0)
                {
                    var (title, message, details, confirm) = ModsText.EnableDependenciesPrompt(entry, disabledDeps);
                    int answer = Dialog.Show(Owner, DialogKind.Question, title, message, details.Length > 0 ? details : null,
                        [confirm, L.Text("Cancel")], defaultButton: 0);
                    if (answer != 0) { Render(); return; }
                    toEnableIds.AddRange(disabledDeps.Select(d => d.Id));
                }
            }

            var currentById = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in _entries) currentById.TryAdd(e.Id, e);
            var toEnable = toEnableIds
                .Select(id => currentById.GetValueOrDefault(id))
                .OfType<ModEntry>()
                .Where(e => e.Fingerprint.Length > 0 && !e.Enabled)
                .Append(currentById.GetValueOrDefault(entry.Id) ?? entry)
                .DistinctBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var activeConflicts = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var mod in toEnable)
            {
                var modReport = ModCompatibilityResolver.Resolve(mod.Id, _entries, catalogOffers, builtIn, preferInstalled: true);
                foreach (var conflict in modReport.Incompatibilities.Where(r => r.IsActive))
                {
                    if (!toEnable.Any(x => string.Equals(x.Id, conflict.Id, StringComparison.OrdinalIgnoreCase))
                        && currentById.TryGetValue(conflict.Id, out var conflictEntry))
                        activeConflicts.TryAdd(conflictEntry.Id, conflictEntry);
                }
            }

            if (activeConflicts.Count > 0)
            {
                string details = string.Join("\n", activeConflicts.Values.Select(c => "• " + c.DisplayTitle));
                int answer = Dialog.Show(Owner, DialogKind.Warning,
                    L.Text("Conflicts detected for {0}", entry.DisplayTitle),
                    L.Text("Enabling {0} conflicts with {1} currently enabled mod(s).", entry.DisplayTitle, activeConflicts.Count),
                    details,
                    [L.Text("Enable and disable conflicts"), L.Text("Enable anyway"), L.Text("Cancel")],
                    defaultButton: 2);
                if (answer == 2 || answer < 0) { Render(); return; }
                if (answer == 0)
                    await _browser.SetEnabledBatchAsync(activeConflicts.Values.ToArray(), false);
            }

            await EnableEntriesWithLeceAsync(toEnable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, ex.Message);
        }
        Render();
    }

    async Task<bool> EnableEntriesWithLeceAsync(IReadOnlyList<ModEntry> entries)
    {
        var ready = new List<ModEntry>();
        foreach (var entry in entries)
        {
            if (entry.Fingerprint.Length == 0) continue;
            if (entry.NativeClient is { } nc && _browser.NeedsLeceSetupOrUpdate(nc))
            {
                var req = ModSdkRequirement.FromClient(entry.Id, entry.DisplayTitle, nc);
                if (!await EnsureLeceForModAsync(req)) return false;
            }
            ready.Add(entry);
        }
        if (ready.Count == 0) return true;
        if (!await _browser.SetEnabledBatchAsync(ready, true))
        {
            Dialog.Tell(Owner, DialogKind.Warning, ready[^1].DisplayTitle, L.Text("A workspace operation is in progress."));
            return false;
        }
        return true;
    }

    /// <summary>A column's heading: sorts its list by it, and a second click reverses the order.</summary>
    void SortBy(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModSort column } button) return;
        if (button.Parent == BrowseHeadings)
        {
            _browseDescending = _browseSort == column && !_browseDescending;
            _browseSort = column;
            ShowBrowse();
        }
        else
        {
            _descending = _sort == column && !_descending;
            _sort = column;
            Filter();
        }
    }

    void ShowHeadings()
    {
        foreach (var button in InstalledHeadings.Children.OfType<Button>()) button.Content = ModSorting.Heading((ModSort)button.Tag, _sort, _descending);
        foreach (var button in BrowseHeadings.Children.OfType<Button>()) button.Content = ModSorting.Heading((ModSort)button.Tag, _browseSort, _browseDescending);
    }

    void OpenRowDetails(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        e.Handled = true;
        if (button.DataContext is InstalledRow row) OpenPage(row.Offer, row.Entry);
        else if (button.DataContext is BrowseItem item) OpenPage(item, item.MatchingInstallation);
    }

    async void RowAction(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: InstalledRow row }) await ActAsync(row);
    }

    /// <summary>A row's action: Update installs the newer version; Build compiles the source project, or installs the
    /// repository's copy of a mod with no project here.</summary>
    async Task ActAsync(InstalledRow row)
    {
        if (row.Action is Waypoint.RowAction.Update or Waypoint.RowAction.Reinstall && row.Offer is { } update) await InstallItemAsync(update);
        else if (row.Action == Waypoint.RowAction.Build && row.Entry.Project.Length > 0 && !Repo.IsInstall) await BuildAsync(row.Entry);
        else if (row.Action == Waypoint.RowAction.Build && row.Offer is { } listed) await InstallItemAsync(listed);
    }

    /// <summary>Builds a mod's source project (and its LECE client half when present); its row shows the build, and the log opens when it fails.</summary>
    async Task BuildAsync(ModEntry entry)
    {
        if (!CanUse) return;
        if (new InstalledRow(entry, _offers.GetValueOrDefault(entry.Id)).Incompatible
            && !Dialog.Ask(Owner, DialogKind.Warning, entry.DisplayTitle, ModBrowser.IncompatibleQuestion(), L.Text("Build"), L.Text("Cancel"))) return;
        if (entry.NativeClient is { } nc && _browser.NeedsLeceSetupOrUpdate(nc))
        {
            var req = ModSdkRequirement.FromClient(entry.Id, entry.DisplayTitle, nc);
            if (!await EnsureLeceForModAsync(req)) return;
        }
        try
        {
            var result = await _browser.BuildAsync(entry, ConfirmNativeAudit, (req, report) => EnsureLeceForModAsync(req, report));
            if (result is { Ok: false, Cancelled: false })
            {
                ShowLog(true);
                if (!string.IsNullOrWhiteSpace(result.FailedStage) && !string.IsNullOrWhiteSpace(result.Message))
                    Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, result.Message);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, entry.DisplayTitle, ex.Message);
        }
        Render();
    }

    /// <summary>Updates all outdated mods in dependency-first order, installing any newly required dependencies and
    /// skipping updates whose required dependencies cannot be satisfied.</summary>
    async void UpdateAll(object sender, RoutedEventArgs e)
    {
        var updates = _entries.Select(m => _offers.GetValueOrDefault(m.Id)).Where(i => i?.Offer == ModOffer.Update).OfType<BrowseItem>().ToList();
        if (updates.Count == 0) return;

        var catalogItems = _browser.CatalogItems(_entries);
        var catalogOffers = _browser.CatalogOffers(_entries, onlyInstallable: true);
        var builtIn = _browser.BuiltInModules();
        var plan = ModsText.PlanUpdateAll(updates, _entries, catalogOffers, builtIn);

        if (plan.Skipped.Count > 0)
        {
            var probePlan = new ModInstallPlan("", new ModCompatibilityReport("",
                [new ResolvedModDependency("_probe", "_probe", "", ModRelationStatus.Unavailable, false, true)], [], [], []));
            if (await _browser.EnsureRepositoriesLoadedForPlanAsync(probePlan))
            {
                catalogItems = _browser.CatalogItems(_entries);
                catalogOffers = _browser.CatalogOffers(_entries, onlyInstallable: true);
                plan = ModsText.PlanUpdateAll(updates, _entries, catalogOffers, builtIn);
            }
        }

        if (plan.Skipped.Count > 0)
        {
            string details = string.Join("\n", plan.Skipped.Select(s => $"• {s.Item.Title}: {s.Reason}"));
            if (plan.OrderedUpdates.Count == 0)
            {
                Dialog.Tell(Owner, DialogKind.Warning, L.Text("Update all"), L.Text("No updates could be applied because required dependencies are unavailable or incompatible.") + "\n\n" + details);
                return;
            }
            if (!Dialog.Ask(Owner, DialogKind.Warning, L.Text("Update all"),
                L.Text("{0} update(s) will be skipped due to missing or incompatible dependencies. Continue with the remaining {1} update(s)?", plan.Skipped.Count, plan.OrderedUpdates.Count) + "\n\n" + details,
                L.Text("Continue"), L.Text("Cancel")))
                return;
        }

        bool disableConflicts = false;
        if (plan.ExtraRequiredSteps.Count > 0 || plan.ActiveConflicts.Count > 0)
        {
            var detailLines = new List<string>();
            if (plan.ExtraRequiredSteps.Count > 0)
            {
                detailLines.Add(L.Text("Required dependencies to install, update, or enable:"));
                foreach (var step in plan.ExtraRequiredSteps)
                {
                    string name = catalogItems.TryGetValue(step.Id, out var ci) ? ci.Title : step.Id;
                    detailLines.Add($"• {name}" + (step.TargetVersion is { Length: > 0 } tv ? $" ({tv})" : ""));
                }
            }
            if (plan.ActiveConflicts.Count > 0)
            {
                if (detailLines.Count > 0) detailLines.Add("");
                detailLines.Add(L.Text("Active conflicts with updated mods:"));
                foreach (var c in plan.ActiveConflicts)
                    detailLines.Add($"• {c.Title}");
            }
            if (plan.ActiveConflicts.Count > 0)
            {
                int answer = Dialog.Show(Owner, DialogKind.Warning, L.Text("Update all"),
                    L.Text("These updates require additional changes before finishing."),
                    string.Join("\n", detailLines),
                    [L.Text("Update and disable conflicts"), L.Text("Update anyway"), L.Text("Cancel")],
                    defaultButton: 2);
                if (answer == 2 || answer < 0) return;
                disableConflicts = answer == 0;
            }
            else
            {
                int answer = Dialog.Show(Owner, DialogKind.Info, L.Text("Update all"),
                    L.Text("These updates require installing, updating, or enabling additional dependencies."),
                    string.Join("\n", detailLines),
                    [L.Text("Continue"), L.Text("Cancel")],
                    defaultButton: 0);
                if (answer != 0) return;
            }
        }

        var approvedRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in plan.ExtraRequiredSteps.Where(s => s.NeedsPackageInstall))
        {
            var stepItem = catalogItems.GetValueOrDefault(step.Id);
            if (stepItem is null) { failedIds.Add(step.Id); continue; }
            var resolved = _browser.ResolveReleaseForVersion(stepItem, step.TargetVersion);
            if (!await InstallSingleVerifiedAsync(resolved, approvedRepos))
                failedIds.Add(step.Id);
        }

        foreach (var item in plan.OrderedUpdates)
        {
            if (failedIds.Count > 0)
            {
                var stepReport = ModCompatibilityResolver.Resolve(item.Listing.Id, _entries, catalogOffers, builtIn);
                if (stepReport.Required.Any(dep => failedIds.Contains(dep.Id)))
                {
                    failedIds.Add(item.Listing.Id);
                    continue;
                }
            }
            if (!await InstallSingleVerifiedAsync(item, approvedRepos))
                failedIds.Add(item.Listing.Id);
        }

        if (State is not null) _entries = ModCatalog.Read(State);
        var enableIds = plan.ResolvedEnableIds.Where(id => !failedIds.Contains(id)).ToArray();
        if (enableIds.Length > 0)
        {
            var toEnable = _entries.Where(e => enableIds.Contains(e.Id, StringComparer.OrdinalIgnoreCase) && !e.Enabled && e.Fingerprint.Length > 0).ToArray();
            if (toEnable.Length > 0) await EnableEntriesWithLeceAsync(toEnable);
        }
        if (disableConflicts && plan.ActiveConflicts.Count > 0)
            await DisableConflictingModsAsync(plan.ActiveConflicts.Select(c => c.Id).ToArray());
        Render();
    }

    async void InstallFromBrowse(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BrowseItem item }) await InstallItemAsync(item);
    }

    async void InstallVersion(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: VersionRow row }) await InstallItemAsync(row.Item with { Release = row.Release });
    }

    async void PageActionClicked(object sender, RoutedEventArgs e)
    {
        if (_pageItem is { CanAct: true } item) await InstallItemAsync(item);
    }

    /// <summary>Installs or updates one mod, after the dependency/compatibility dialog (when interactive) and warnings it needs.
    /// Its row shows the download and install; others can start meanwhile.</summary>
    async Task InstallItemAsync(BrowseItem item, bool interactive = true)
    {
        if (_browser.Job(item.Listing.Id) is not null) return;
        if (!CanUse)
        {
            Dialog.Tell(Owner, DialogKind.Info, item.Title, UnavailableReason() ?? L.Text("A workspace operation is in progress."));
            return;
        }
        if (item.NeedsChoice)
        {
            if (!Dialog.Ask(Owner, DialogKind.Warning, L.Text("Choose update source"), item.ChoiceQuestion,
                L.Text("Use this source"), L.Text("Cancel"), cancelByDefault: true)) return;
            try
            {
                if (await _browser.ChooseAsync(item) is { Ok: false }) ShowLog(true);
                Render();
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
                or InvalidOperationException or System.Text.Json.JsonException or TaskCanceledException)
            { Dialog.Tell(Owner, DialogKind.Warning, L.Text("Choose update source"), ex.Message); }
            return;
        }
        if (item.Trust != ModTrust.Ready) return;
        if (interactive)
        {
            var catalogItems = _browser.CatalogItems(_entries, item.BrowseSource, item.Publisher);
            var catalogOffers = _browser.CatalogOffers(_entries, item.BrowseSource, item.Listing, onlyInstallable: true, preferredPublisher: item.Publisher);
            var builtInModules = _browser.BuiltInModules();
            bool targetIsDisabledUpdate = item.Installed is { Enabled: false };
            var plan = ModCompatibilityResolver.BuildInstallPlan(item.Listing.Id, _entries, catalogOffers, builtInModules, targetIsDisabledUpdate);
            if (plan.HasBlockingRequired && await _browser.EnsureRepositoriesLoadedForPlanAsync(plan))
            {
                catalogItems = _browser.CatalogItems(_entries, item.BrowseSource, item.Publisher);
                catalogOffers = _browser.CatalogOffers(_entries, item.BrowseSource, item.Listing, onlyInstallable: true, preferredPublisher: item.Publisher);
                plan = ModCompatibilityResolver.BuildInstallPlan(item.Listing.Id, _entries, catalogOffers, builtInModules, targetIsDisabledUpdate);
            }
            if (plan.NeedsPrompt)
            {
                var blockedRecommended = ComputeBlockedRecommendedIds(plan, _entries, catalogOffers, builtInModules);
                var dialog = new ModInstallDialog(Owner, item, plan, catalogItems, resolveOnly: false, blockedRecommendedIds: blockedRecommended);
                if (dialog.ShowDialog() != true) return;
                var steps = dialog.IncludeRequired
                    ? ModBrowser.BuildDependencyInstallSteps(item.Listing.Id, plan, dialog.SelectedOptionalIds, _entries, catalogOffers, builtInModules, includeTarget: true)
                    : [new ModInstallStep(item.Listing.Id, null, IsTarget: true, IsRequired: true, NeedsPackageInstall: true, NeedsEnable: false)];
                await ExecuteInstallStepsAsync(item, plan, steps, catalogItems, catalogOffers, builtInModules, dialog.ConflictsToDisable);
                return;
            }
        }
        await InstallSingleVerifiedAsync(item);
    }

    static HashSet<string> ComputeBlockedRecommendedIds(
        ModInstallPlan plan,
        IReadOnlyList<ModEntry> installed,
        IReadOnlyDictionary<string, ModCatalogOffer> catalogOffers,
        IReadOnlySet<string> builtInModules)
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in plan.Report.Recommended)
        {
            if (rec.Status is not (ModRelationStatus.Available or ModRelationStatus.UpdateAvailable or ModRelationStatus.Installed))
                continue;
            var recPlan = ModCompatibilityResolver.BuildInstallPlan(rec.Id, installed, catalogOffers, builtInModules);
            if (recPlan.HasBlockingRequired)
                blocked.Add(rec.Id);
        }
        return blocked;
    }

    async Task ExecuteInstallStepsAsync(
        BrowseItem target,
        ModInstallPlan plan,
        IReadOnlyList<ModInstallStep> steps,
        IReadOnlyDictionary<string, BrowseItem> catalogItems,
        IReadOnlyDictionary<string, ModCatalogOffer> catalogOffers,
        IReadOnlySet<string> builtInModules,
        IReadOnlyList<string> conflictsToDisable)
    {
        var approvedRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiredSet = new HashSet<string>(plan.ActionableRequired.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        var failedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps.Where(s => s.NeedsPackageInstall))
        {
            bool isTarget = step.IsTarget;
            if (!isTarget && failedIds.Count > 0)
            {
                var stepReport = ModCompatibilityResolver.Resolve(step.Id, _entries, catalogOffers, builtInModules);
                if (stepReport.Required.Any(dep => failedIds.Contains(dep.Id)))
                {
                    failedIds.Add(step.Id);
                    continue;
                }
            }
            var stepItem = isTarget ? target : catalogItems.GetValueOrDefault(step.Id);
            if (stepItem is null)
            {
                failedIds.Add(step.Id);
                if (isTarget || requiredSet.Contains(step.Id)) return;
                continue;
            }
            var resolvedItem = isTarget ? target : _browser.ResolveReleaseForVersion(stepItem, step.TargetVersion);
            bool ok = await InstallSingleVerifiedAsync(resolvedItem, approvedRepos);
            if (!ok)
            {
                failedIds.Add(step.Id);
                if (isTarget || requiredSet.Contains(step.Id))
                    return;
            }
        }

        if (State is not null)
        {
            try { _entries = ModCatalog.Read(State); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        var toEnableIds = steps.Where(s => s.NeedsEnable && !failedIds.Contains(s.Id)).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (toEnableIds.Count > 0)
        {
            var toEnable = _entries.Where(e => toEnableIds.Contains(e.Id) && !e.Enabled && e.Fingerprint.Length > 0).ToArray();
            if (toEnable.Length > 0)
                await EnableEntriesWithLeceAsync(toEnable);
        }

        if (conflictsToDisable.Count > 0)
            await DisableConflictingModsAsync(conflictsToDisable);
        Render();
    }

    async Task<bool> InstallSingleVerifiedAsync(BrowseItem item, HashSet<string>? approvedRepos = null)
    {
        if (_browser.Job(item.Listing.Id) is not null) return false;
        if (item.NeedsChoice)
        {
            if (!Dialog.Ask(Owner, DialogKind.Warning, L.Text("Choose update source"), item.ChoiceQuestion,
                L.Text("Use this source"), L.Text("Cancel"), cancelByDefault: true)) return false;
            try
            {
                var chooseResult = await _browser.ChooseAsync(item);
                if (chooseResult is { Ok: false }) ShowLog(true);
                Render();
                return chooseResult?.Ok == true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
                or InvalidOperationException or System.Text.Json.JsonException or TaskCanceledException)
            { Dialog.Tell(Owner, DialogKind.Warning, L.Text("Choose update source"), ex.Message); return false; }
        }
        if (item.Trust != ModTrust.Ready)
        {
            if (item.SourceStatus.Length > 0)
                Dialog.Tell(Owner, DialogKind.Warning, item.Title, item.SourceStatus);
            return false;
        }
        if (item.NeedsBuild)
        {
            if (ModBrowser.CannotInstallSource(State) is { } reason) { Dialog.Tell(Owner, DialogKind.Warning, item.Title, reason); return false; }
            if (!Dialog.Ask(Owner, DialogKind.Info, L.Text("Install from source"), ModBrowser.SourceWarning(item), L.Text("Install"), L.Text("Cancel"))) return false;
        }
        if (item.Publisher?.Official != true)
        {
            string repoLabel = item.Publisher?.Label ?? item.Source.Selection;
            string repoKey = item.Publisher is { } pub
                ? $"{pub.Source.Host}:{pub.RepositoryId}:{pub.OwnerId}:{pub.Source.Channel}"
                : item.Source.CacheKey;
            if (approvedRepos is null || !approvedRepos.Contains(repoKey))
            {
                if (!Dialog.Ask(Owner, DialogKind.Warning, L.Text("Install from {0}", repoLabel), ModsText.Untrusted(item), L.Text("Install"), L.Text("Cancel"))) return false;
                approvedRepos?.Add(repoKey);
            }
        }
        if (item.Incompatible && !Dialog.Ask(Owner, DialogKind.Warning, item.Title, ModBrowser.IncompatibleQuestion(), L.Text("Install"), L.Text("Cancel"))) return false;
        if (item.NativeClient is { } nc && _browser.NeedsLeceSetupOrUpdate(nc))
        {
            var req = ModSdkRequirement.FromClient(item.Listing.Id, item.Title, nc);
            if (!await EnsureLeceForModAsync(req)) return false;
        }
        try
        {
            var result = await _browser.InstallAsync(item, ConfirmNativeAudit, (req, report) => EnsureLeceForModAsync(req, report));
            if (result is { Ok: false, Cancelled: false }) { ShowLog(true); return false; }
            if (result is { Ok: true })
                DepotAssetLaunchUi.PromptAfterInstall(Owner, Environment.CurrentDirectory, item.Listing.Id, item.Title, line => _shared.Logs.Write(line));
            return result is { Ok: true };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or System.Text.Json.JsonException or TaskCanceledException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("{0} not installed", item.Title), ex.Message);
            return false;
        }
    }

    async Task DisableConflictingModsAsync(IReadOnlyList<string> conflictIds)
    {
        var currentEntries = _entries;
        try { if (State is not null) currentEntries = ModCatalog.Read(State); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        var toDisable = currentEntries
            .Where(e => e.Enabled && conflictIds.Contains(e.Id, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        if (toDisable.Length > 0)
        {
            try
            {
                if (!await _browser.SetEnabledBatchAsync(toDisable, false))
                    Dialog.Tell(Owner, DialogKind.Warning, toDisable[0].DisplayTitle, L.Text("A workspace operation is in progress."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                Dialog.Tell(Owner, DialogKind.Warning, toDisable[0].DisplayTitle, ex.Message);
            }
        }
        Render();
    }

    async Task UninstallAsync(ModEntry entry)
    {
        if (!CanUse) return;
        var dependents = ModCompatibilityResolver.FindInstalledDependents(entry.Id, _entries, enabledOnly: false);
        bool disableDependents = false;
        if (dependents.Count == 0)
        {
            if (!Dialog.Ask(Owner, DialogKind.Warning, L.Text("Uninstall {0}", entry.DisplayTitle), ModsText.UninstallQuestion(entry, State), L.Text("Uninstall"), L.Text("Cancel"))) return;
        }
        else if (dependents.Any(d => d.Enabled))
        {
            var (title, message, details) = ModsText.UninstallDependentsPrompt(entry, dependents);
            int answer = Dialog.Show(Owner, DialogKind.Warning, title,
                ModsText.UninstallQuestion(entry, State) + "\n\n" + message, details,
                [L.Text("Uninstall and disable dependents"), L.Text("Uninstall only"), L.Text("Cancel")],
                defaultButton: 2);
            if (answer is not (0 or 1)) return;
            disableDependents = answer == 0;
        }
        else
        {
            var (title, message, details) = ModsText.UninstallDependentsPrompt(entry, dependents);
            int answer = Dialog.Show(Owner, DialogKind.Warning, title,
                ModsText.UninstallQuestion(entry, State) + "\n\n" + message, details,
                [L.Text("Uninstall"), L.Text("Cancel")],
                defaultButton: 1);
            if (answer != 0) return;
        }
        var result = await _browser.UninstallAsync(entry);
        if (result is { Ok: false }) ShowLog(true);
        if (result?.Ok == true && disableDependents)
        {
            var enabledDeps = dependents.Where(d => d.Enabled).ToArray();
            if (enabledDeps.Length > 0)
                await _browser.SetEnabledBatchAsync(enabledDeps, false);
        }
        if (result?.Ok == true && _pageEntry?.Id == entry.Id && _pageItem is null) ClosePage(this, new RoutedEventArgs());
    }

    async void InstallFolder(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFolderDialog { Title = L.Text("Choose a mod folder (with its mod.json)") };
        if (pick.ShowDialog(Owner) != true) return;
        try
        {
            var (result, installedId) = await _browser.InstallFolderWithIdAsync(pick.FolderName, ConfirmNativeAudit, (req, report) => EnsureLeceForModAsync(req, report));
            if (result is { Ok: false, Cancelled: false }) { ShowLog(true); return; }
            if (result is { Ok: true } && installedId is not null && State is not null)
            {
                _entries = ModCatalog.Read(State);
                var installedEntry = _entries.FirstOrDefault(x => string.Equals(x.Id, installedId, StringComparison.OrdinalIgnoreCase));
                if (installedEntry is not null)
                {
                    var catalogItems = _browser.CatalogItems(_entries);
                    var catalogOffers = _browser.CatalogOffers(_entries, onlyInstallable: true);
                    var builtIn = _browser.BuiltInModules();
                    var plan = new ModInstallPlan(installedEntry.Id, ModCompatibilityResolver.Resolve(installedEntry.Id, _entries, catalogOffers, builtIn, preferInstalled: true), TargetIsDisabledUpdate: !installedEntry.Enabled);
                    if (plan.HasBlockingRequired && await _browser.EnsureRepositoriesLoadedForPlanAsync(plan))
                    {
                        catalogItems = _browser.CatalogItems(_entries);
                        catalogOffers = _browser.CatalogOffers(_entries, onlyInstallable: true);
                        plan = new ModInstallPlan(installedEntry.Id, ModCompatibilityResolver.Resolve(installedEntry.Id, _entries, catalogOffers, builtIn, preferInstalled: true), TargetIsDisabledUpdate: !installedEntry.Enabled);
                    }
                    if (plan.NeedsPrompt)
                    {
                        var syntheticTarget = new BrowseItem(ModSource.Official,
                            new ModListing(installedEntry.Id, installedEntry.DisplayTitle, installedEntry.Description, installedEntry.Author, installedEntry.Version, installedEntry.Kind, installedEntry.Project.Length > 0, "", installedEntry.Depends, installedEntry.SettingsFile.Length > 0, installedEntry.ClientVersions)
                            {
                                DependencyReasons = installedEntry.DependencyReasons,
                                DependencyVersions = installedEntry.DependencyVersions,
                                Recommended = installedEntry.Recommended,
                                IncompatibleWith = installedEntry.IncompatibleWith,
                                OverlapsWith = installedEntry.OverlapsWith,
                            }, null, installedEntry);
                        var blockedRecommended = ComputeBlockedRecommendedIds(plan, _entries, catalogOffers, builtIn);
                        var dialog = new ModInstallDialog(Owner, syntheticTarget, plan, catalogItems, resolveOnly: true, blockedRecommendedIds: blockedRecommended);
                        if (dialog.ShowDialog() == true)
                        {
                            var steps = dialog.IncludeRequired
                                ? ModBrowser.BuildDependencyInstallSteps(installedEntry.Id, plan, dialog.SelectedOptionalIds, _entries, catalogOffers, builtIn, includeTarget: false)
                                : [];
                            await ExecuteInstallStepsAsync(syntheticTarget, plan, steps, catalogItems, catalogOffers, builtIn, dialog.ConflictsToDisable);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("Mod not installed"), ex.Message);
        }
    }

    async Task<bool> EnsureLeceForModAsync(ModSdkRequirement requirement, Action<string>? progress = null)
    {
        if (_ensuringLece is { IsCompleted: false } inFlight)
            await inFlight;
        var task = RunEnsureLeceAsync(requirement, progress);
        _ensuringLece = task;
        return await task;
    }

    async Task<bool> RunEnsureLeceAsync(ModSdkRequirement requirement, Action<string>? progress)
    {
        try
        {
            async Task<bool> RunAsync(Action<string> report)
            {
                var (ready, error) = await NativeModsLaunch.EnsureExtenderReadyAsync(
                    _shared,
                    requirement.ModName,
                    (title, message, primary, cancel) => Dialog.Ask(Owner, DialogKind.Info, title, message, primary, cancel),
                    report,
                    requirement);
                if (!ready && error is not null)
                    Dialog.Tell(Owner, DialogKind.Warning, L.Text("LECE (LocalExile Client Extender)"), error);
                Render();
                return ready;
            }

            if (progress is not null) return await RunAsync(progress);
            return await _browser.RunExtenderSetupAsync(requirement.ModId, RunAsync);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or System.Text.Json.JsonException or TaskCanceledException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("LECE (LocalExile Client Extender)"), ex.Message);
            Render();
            return false;
        }
    }

    bool ConfirmNativeAudit(LocalExile.Client.Waypoint.InstallAuditReport audit)
    {
        var (title, message, details) = ModsText.AuditPrompt(audit, _browser.NativeModsEnabled);
        return Dialog.Ask(Owner, DialogKind.Warning, title, message, L.Text("Install"), L.Text("Cancel"), details: details, cancelByDefault: audit.RawAccessRequested);
    }

    // ---- The ⋮ menu's tools ----

    async void CheckMods(object sender, RoutedEventArgs e) => await _shared.Workspace.OperateAsync("QueryMods", L.Text("Check live status"));

    async void BuildAll(object sender, RoutedEventArgs e)
    {
        if (!CanUse) return;
        try
        {
            var result = await _browser.BuildAllAsync(ConfirmNativeAudit, (req, report) => EnsureLeceForModAsync(req, report));
            if (result is { Ok: false, Cancelled: false })
            {
                ShowLog(true);
                if (!string.IsNullOrWhiteSpace(result.FailedStage) && !string.IsNullOrWhiteSpace(result.Message))
                    Dialog.Tell(Owner, DialogKind.Warning, L.Text("Build all mods"), result.Message);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("Build all mods"), ex.Message);
        }
        Render();
    }

    void GatewayLog(object sender, RoutedEventArgs e) => ShowGatewayLog?.Invoke();

    void ShowLogChanged(object sender, RoutedEventArgs e) => ShowLog(ShowLogItem.IsChecked);

    void ShowLog(bool shown)
    {
        ShowLogItem.IsChecked = shown;
        OutputView.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    }

    void BackupChanged(object sender, RoutedEventArgs e)
    {
        _shared.Settings.AutomaticBackups = AutoBackupItem.IsChecked;
        _shared.Settings.Save();
    }

    void OpenMods(object sender, RoutedEventArgs e)
    {
        if (State?.ModEnvironment is { Supported: true } environment && Directory.Exists(environment.Folder) && ModCatalog.Physical(environment.Folder))
            OpenFolder(environment.Folder);
    }

    static void OpenFolder(string path) => Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = false })?.Dispose();

    static void OpenLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    // ---- Browse ----

    void FillSources(ModSource? preferred = null)
    {
        string? key = (preferred ?? Source) is { } current ? _browser.ListingKey(current) : null;
        _filling = true;
        SourcePicker.Items.Clear();
        SourcePicker.Items.Add(new ComboBoxItem { Content = L.Text("All mods") });
        foreach (var source in _browser.Listings) SourcePicker.Items.Add(new ComboBoxItem { Content = ModsText.SourceName(source), Tag = source });
        SourcePicker.SelectedItem = SourcePicker.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is ModSource s && _browser.ListingKey(s) == key) ?? SourcePicker.Items[0];
        _filling = false;
        UpdateRepositoryActions();
        UpdateAddRepositoryHint();
    }

    void UpdateAddRepositoryHint()
    {
        MaterialDesignThemes.Wpf.HintAssist.SetHint(RepositoryUrl, L.Text(_addRepositoryHost == ModSource.Gitee ? "Gitee repository: gitee.com/owner/name or owner/name"
            : _addRepositoryHost == ModSource.GitHub ? "GitHub repository: github.com/owner/name or owner/name"
            : "Another mod repository: github.com/owner/name or gitee.com/owner/name"));
    }

    void UpdateRepositoryActions()
    {
        OpenRepositoryItem.IsEnabled = Source is not null;
        OpenRepositoryItem.Header = L.Text(Source?.IsGitee == true ? "Open on Gitee" : "Open on GitHub");
        RemoveRepositoryItem.IsEnabled = Source is { IsOfficial: false, IsCommunityCatalogue: false };
    }

    async void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_browser is null || _filling) return;
        UpdateRepositoryActions();
        ShowBrowse();
        if (BrowseView.Visibility == Visibility.Visible && _browser.NeedsBrowseRead(Source))
            await ReadBrowseAsync(again: false);
        else
        {
            _browseGeneration++;
            RefreshButton.IsEnabled = true;
        }
    }

    async Task ReadBrowseAsync(bool again)
    {
        var source = Source;
        int generation = ++_browseGeneration;
        RefreshButton.IsEnabled = false;
        BrowseStatus.Text = L.Text("Reading {0} …", source?.Selection ?? L.Text("All mods"));
        BrowseStatus.Visibility = Visibility.Visible;
        try { await _browser.ReadBrowseAsync(source, again); }
        finally { if (generation == _browseGeneration) RefreshButton.IsEnabled = true; }
        if (generation == _browseGeneration) Render();
    }

    void ShowBrowse()
    {
        if (_browser is null) return;
        var source = Source;
        bool loaded = _browser.BrowseSources(source).Any(_browser.HasLoaded);
        var items = _browser.BrowseItems(source, _entries);
        string text = BrowseSearch.Text.Trim();
        var shown = ModSorting.Sort(items.Where(i => i.SearchText.Contains(text, StringComparison.OrdinalIgnoreCase)), _browseSort, _browseDescending).ToList();
        ShowHeadings();
        BrowseList.ItemsSource = shown;
        BrowseCount.Text = loaded ? ModsText.BrowseCount(shown.Count) : "";
        string? problem = _browser.BrowseProblem(source) ?? UnavailableReason();
        BrowseStatus.Text = problem ?? "";
        BrowseStatus.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        BrowseEmpty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BrowseEmpty.Text = text.Length > 0 ? L.Text("No mods match your search.")
            : source?.IsCommunityCatalogue == true && _browser.CommunityNotPublished ? L.Text("The community catalogue has not been published yet.")
            : !loaded ? L.Text("Refresh reads the repository's mods.")
            : L.Text("This repository lists no mods.");
    }

    void BrowseSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_browser is not null) ShowBrowse();
    }

    async void RefreshBrowse(object sender, RoutedEventArgs e) => await ReadBrowseAsync(again: true);

    void OpenRepository(object sender, RoutedEventArgs e)
    {
        if (Source is { } source) OpenLink(source.Page);
    }

    void AddGitHubRepository(object sender, RoutedEventArgs e) => ShowAddRepository(ModSource.GitHub);

    void AddGiteeRepository(object sender, RoutedEventArgs e) => ShowAddRepository(ModSource.Gitee);

    void ShowAddRepository(string? host)
    {
        _addRepositoryHost = host;
        RepositoryUrl.Text = host is null ? "" : $"https://{host}/";
        RepositoryUrl.CaretIndex = RepositoryUrl.Text.Length;
        UpdateAddRepositoryHint();
        AddRepositoryRow.Visibility = Visibility.Visible;
        RepositoryUrl.Focus();
    }

    void HideAddRepository(object sender, RoutedEventArgs e)
    {
        _addRepositoryHost = null;
        RepositoryUrl.Clear();
        UpdateAddRepositoryHint();
        AddRepositoryRow.Visibility = Visibility.Collapsed;
    }

    async void AddRepository(object sender, RoutedEventArgs e)
    {
        var host = _addRepositoryHost;
        if (!_browser.Add(RepositoryUrl.Text, out var source, host))
        {
            Dialog.Tell(Owner, DialogKind.Info, L.Text("Add repository"), ModsText.AddRefused(source, host));
            return;
        }
        HideAddRepository(sender, e);
        FillSources(source);
        await ReadBrowseAsync(again: true);
        // Resolve an alias to the existing listing without leaving an invisible new repository.
        var existing = _browser.Listings.FirstOrDefault(s => _browser.ListingKey(s) == _browser.ListingKey(source!));
        if (existing is not null && existing != source) _browser.Remove(source!, aliases: false);
        FillSources(existing);
        Render();
    }

    void RepositoryUrlKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddRepository(sender, e);
        else if (e.Key == Key.Escape) HideAddRepository(sender, e);
    }

    void RemoveRepository(object sender, RoutedEventArgs e)
    {
        if (Source is not { IsOfficial: false, IsCommunityCatalogue: false } source) return;
        if (!Dialog.Ask(Owner, DialogKind.Question, L.Text("Remove repository"), L.Text("Remove {0} from Browse? Mods installed from it stay installed.", source.Selection), L.Text("Remove"), L.Text("Cancel"))) return;
        _browser.Remove(source);
        FillSources();
        Render();
    }

    // ---- A mod's page ----

    bool DiscardSettings() => _settingsEditor?.Dirty != true || Dialog.Ask(Owner, DialogKind.Question,
        L.Text("Unsaved changes"), L.Text("Discard the changes you have not saved?"), L.Text("Discard"), L.Text("Cancel"));

    void OpenPage(BrowseItem? item, ModEntry? entry)
    {
        if (item is null && entry is null) return;
        if (!DiscardSettings()) return;
        _settingsEditor = null;
        _pageItem = item;
        _pageEntry = entry;
        _form = null;
        _pageReadme = "";
        _pageChangelogSections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _pageChangelogLoaded = false;
        _versionExpanded.Clear();
        CommandsSearch.Text = "";
        _pageGeneration++;
        InstalledView.Visibility = BrowseView.Visibility = Visibility.Collapsed;
        ModPage.Visibility = Visibility.Visible;
        SettingsEditor.Show(ChoiceScopeHint, false);
        PageTabs.SelectedItem = ModOverviewPage;
        PageScroll.ScrollToTop();
        RefreshPage(loadReadme: false);
        if (PageOpen)
        {
            _ = LoadReadmeAsync(_pageItem, _pageEntry);
            if (AdvancedModdingUi && !_pageChangelogLoaded) _ = LoadChangelogAsync(_pageItem, _pageEntry);
        }
    }

    /// <summary>The page scrolls as one: nothing in it keeps the wheel for itself (the README's and the Versions list's own
    /// viewers would, even with nothing to scroll). An open drop-down is a window of its own and keeps its wheel.</summary>
    void PageWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Media.Visual source
            && PresentationSource.FromVisual(source) != PresentationSource.FromVisual(PageScroll)) return;
        PageScroll.ScrollToVerticalOffset(PageScroll.VerticalOffset - e.Delta / 2.5);
        e.Handled = true;
    }

    void PageTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_shared is not null) UpdateSettingsButtons();
    }

    void ClosePage(object sender, RoutedEventArgs e)
    {
        if (!PageOpen) return;
        if (!DiscardSettings()) return;
        _settingsEditor = null;
        ModPage.Visibility = Visibility.Collapsed;
        SettingsEditor.Show(ChoiceScopeHint, true);
        _pageGeneration++;
        _pageItem = null;
        _pageEntry = null;
        _form = null;
        ShowPageJob(null);
        bool browse = Pages.SelectedItem == BrowsePage;
        InstalledView.Visibility = browse ? Visibility.Collapsed : Visibility.Visible;
        BrowseView.Visibility = browse ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Redraws the open page from the latest lists: the installed mod and its offer may have changed under it.</summary>
    void RefreshPage(bool loadReadme = true)
    {
        string id = _pageItem?.Listing.Id ?? _pageEntry!.Id;
        var entry = _entries.FirstOrDefault(e => e.Id == id);
        bool browse = Pages.SelectedItem == BrowsePage && _pageItem is not null;
        var item = !browse ? _offers.GetValueOrDefault(id)
            : _browser.Items(_pageItem!.BrowseSource, _entries).FirstOrDefault(i => i.Listing.Id == id && (_pageItem.Publisher is null || i.Publisher == _pageItem.Publisher))
                ?? _pageItem with { Installed = entry, Trust = ModTrust.Unavailable };
        if (browse) entry = item?.MatchingInstallation;
        bool sourceChanged = item?.Publisher != _pageItem?.Publisher || item?.Source != _pageItem?.Source;
        if (sourceChanged)
        {
            _pageGeneration++;
            _pageReadme = "";
            _pageChangelogSections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _pageChangelogLoaded = false;
            _versionExpanded.Clear();
        }
        _pageItem = item;
        _pageEntry = entry;
        if (item is null && entry is null) { ClosePage(this, new RoutedEventArgs()); return; }
        string title = entry is null ? item!.Title : new InstalledRow(entry, item).Title;
        PageIcon.Kind = ModsText.Icon(id);
        var icon = ModsText.IconImage(entry is null ? item!.IconFile : new InstalledRow(entry, item).IconFile);
        PageImage.Background = icon is null ? null : new System.Windows.Media.ImageBrush(icon) { Stretch = System.Windows.Media.Stretch.Uniform };
        PageIcon.Visibility = icon is null ? Visibility.Visible : Visibility.Collapsed;
        BackText.Text = L.Text(Pages.SelectedItem == BrowsePage ? "Back to Browse" : "Back to My Mods");
        PageTitle.Text = title;
        string author = entry?.Author is { Length: > 0 } a ? a : item?.Author ?? "";
        string byline = ModsText.PageSource(item, entry, author, _browser.SourceProblem(id));
        string stats = ModsText.Stats(item, entry);
        string packageStatus = entry is null || item is { Trust: not ModTrust.Ready } ? "" : new InstalledRow(entry, item).PackageStatus;
        PageDescription.Text = entry is null ? item!.Description : new InstalledRow(entry, item).Description;
        PageEnabled.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
        PageEnabled.IsChecked = entry?.Enabled == true;
        PageEnabled.IsEnabled = entry?.Fingerprint.Length > 0;

        ShowPageJob(_browser.Job(item?.Listing.Id ?? entry!.Id));
        PageAction.IsEnabled = item?.CanAct == true && _pageJob is null && CanUse;
        PageAction.ToolTip = PageAction.IsEnabled ? null : UnavailableReason();
        ToolTipService.SetShowOnDisabled(PageAction, true);
        if (AdvancedModdingUi)
        {
            PageByline.Text = entry is not null && _pageJob is null ? ModsText.AppendInlineStatus(byline, packageStatus) : byline;
            PageEnabled.Content = L.Text("Enabled");
            PagePackageStatus.Text = "";
            SettingsEditor.Show(PagePackageStatus, false);
            PageStatsInline.Text = stats;
            SettingsEditor.Show(PageStatsInline, stats.Length > 0);
            PageStats.Text = "";
            SettingsEditor.Show(PageStats, false);
            PageTags.ItemsSource = Array.Empty<string>();
            SettingsEditor.Show(PageTags, false);
        }
        else
        {
            PageByline.Text = byline;
            PageEnabled.Content = L.Text("Enabled for this checkout");
            PagePackageStatus.Text = packageStatus;
            SettingsEditor.Show(PagePackageStatus, entry is not null && _pageJob is null);
            PageStatsInline.Text = "";
            SettingsEditor.Show(PageStatsInline, false);
            PageStats.Text = stats;
            SettingsEditor.Show(PageStats, true);
            PageTags.ItemsSource = ModsText.Tags(item, entry);
            SettingsEditor.Show(PageTags, true);
        }
        RefreshVersions(item, entry);
        _pageCommands = ModCommandParser.Combine(entry?.Commands, item?.Listing.Commands);
        ModCommandsPage.Visibility = AdvancedModdingUi && _pageCommands.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ModCommandsPage.Header = L.Text("Commands ({0})", _pageCommands.Count);
        FilterCommands();
        SettingsEditor.Show(ModSettingsPage, entry is not null);
        string? incompatible = entry is not null ? new InstalledRow(entry, item).IncompatibleTip : item?.IncompatibleTip;
        PageIncompatibleText.Text = incompatible ?? "";
        SettingsEditor.Show(PageIncompatible, incompatible is not null);
        var compatibilityPublisher = item?.Publisher ?? entry?.Origin?.Publisher;
        var compatibilityReport = _browser.ResolveCompatibility(id, _entries, item?.BrowseSource, item?.Listing, preferInstalled: entry is not null && item?.Offer != ModOffer.Update, preferredPublisher: compatibilityPublisher);
        var (bannerText, bannerIsError) = ModsText.DependencyBanner(compatibilityReport, entry);
        if (bannerText is not null)
        {
            string brush = bannerIsError ? "Shell.Error" : "Shell.Warning";
            PageCompatibilityBanner.SetResourceReference(Border.BorderBrushProperty, brush);
            PageCompatibilityIcon.Kind = bannerIsError ? MaterialDesignThemes.Wpf.PackIconKind.AlertOctagon : MaterialDesignThemes.Wpf.PackIconKind.AlertOutline;
            PageCompatibilityIcon.SetResourceReference(MaterialDesignThemes.Wpf.PackIcon.ForegroundProperty, brush);
            PageCompatibilityText.Text = bannerText;
            PageCompatibilityText.SetResourceReference(TextBlock.ForegroundProperty, brush);
            SettingsEditor.Show(PageCompatibilityBanner, true);
        }
        else
        {
            PageCompatibilityText.Text = "";
            SettingsEditor.Show(PageCompatibilityBanner, false);
        }
        ShowCompatibility(compatibilityReport, _browser.CatalogItems(_entries, item?.BrowseSource, compatibilityPublisher));
        if (PageTabs.SelectedItem is TabItem { Visibility: not Visibility.Visible }) PageTabs.SelectedItem = ModOverviewPage;
        ShowSettings(entry);
        if (_pageReadme.Length == 0) ShowOverview(PageDescription.Text);
        if (loadReadme && sourceChanged) _ = LoadReadmeAsync(_pageItem, _pageEntry);
        if (AdvancedModdingUi && !_pageChangelogLoaded && loadReadme) _ = LoadChangelogAsync(_pageItem, _pageEntry);
    }

    void ShowCompatibility(ModCompatibilityReport report, IReadOnlyDictionary<string, BrowseItem> catalogItems)
    {
        bool inline = _shared.Settings.ShowModCompatibilityInline;
        bool hasAny = report.HasAnyRelationships;
        CompatibilityPanel.Children.Clear();
        InlineCompatibilityPanel.Children.Clear();
        SettingsEditor.Show(ModCompatibilityPage, !inline && hasAny);
        SettingsEditor.Show(InlineCompatibilityPanel, inline && hasAny);
        if (!hasAny) return;

        var targetPanel = inline ? InlineCompatibilityPanel : CompatibilityPanel;
        var installedById = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in _entries) installedById.TryAdd(e.Id, e);

        if (report.Required.Count > 0)
        {
            targetPanel.Children.Add(CompatibilitySectionCard(L.Text("Required Mods"), report.Required, dep =>
            {
                string tip = dep.Status switch
                {
                    ModRelationStatus.Installed when !dep.IsBuilt => L.Text("Not built"),
                    ModRelationStatus.Installed => dep.IsEnabled ? L.Text("Installed") : L.Text("Installed (disabled)"),
                    ModRelationStatus.UpdateAvailable => L.Text("Update required"),
                    ModRelationStatus.VersionUnavailable => L.Text("Version unavailable"),
                    ModRelationStatus.Available => L.Text("Missing"),
                    _ => L.Text("Unavailable"),
                };
                var noteParts = new List<string>();
                if (dep.RequiredVersion.Length > 0)
                {
                    if (dep.Status == ModRelationStatus.VersionUnavailable && dep.InstalledVersion.Length > 0)
                        noteParts.Add(L.Text("Requires {0}; installed {1}.", dep.RequiredVersion, dep.InstalledVersion));
                    else if (dep.Status == ModRelationStatus.UpdateAvailable && dep.InstalledVersion.Length > 0)
                        noteParts.Add(L.Text("Requires {0} ({1} → {2})", dep.RequiredVersion, dep.InstalledVersion, dep.TargetVersion));
                    else
                        noteParts.Add(L.Text("Requires {0}", dep.RequiredVersion));
                }
                if (dep.Reason.Length > 0) noteParts.Add(dep.Reason);
                else if (!dep.IsDirect) noteParts.Add(dep.RequiredBy.Count > 0 ? L.Text("Required by {0}.", string.Join(", ", dep.RequiredBy)) : L.Text("Required by another dependency."));
                Button? action = null;
                if (dep.Status is ModRelationStatus.Available or ModRelationStatus.UpdateAvailable && catalogItems.TryGetValue(dep.Id, out var depItem))
                {
                    var resolved = _browser.ResolveReleaseForVersion(depItem, dep.TargetVersion);
                    action = new Button
                    {
                        Content = dep.Status == ModRelationStatus.UpdateAvailable ? L.Text("Update") : L.Text("Install"),
                        IsEnabled = CanUse && _browser.Job(dep.Id) is null && resolved.CanAct,
                        Margin = new Thickness(8, 0, 0, 0),
                    };
                    action.Click += (_, _) => _ = InstallItemAsync(resolved);
                }
                else if (dep.Status == ModRelationStatus.Installed && !dep.IsBuilt && installedById.TryGetValue(dep.Id, out var unbuiltEntry) && unbuiltEntry.Project.Length > 0 && !Repo.IsInstall)
                {
                    action = new Button
                    {
                        Content = L.Text("Build"),
                        IsEnabled = CanUse && _browser.Job(dep.Id) is null,
                        Margin = new Thickness(8, 0, 0, 0),
                    };
                    action.Click += (_, _) => _ = BuildAsync(unbuiltEntry);
                }
                else if (dep.Status == ModRelationStatus.Installed && !dep.IsEnabled && dep.IsBuilt && installedById.TryGetValue(dep.Id, out var disabledEntry))
                {
                    action = new Button
                    {
                        Content = L.Text("Enable"),
                        IsEnabled = CanUse && _browser.Job(dep.Id) is null,
                        Margin = new Thickness(8, 0, 0, 0),
                    };
                    action.Click += (_, _) => Toggle(disabledEntry, true);
                }
                return CompatibilityRow(dep.Id, dep.Title, dep.IsSatisfied, tip, string.Join(" · ", noteParts), catalogItems, installedById, action);
            }));
        }

        if (report.Recommended.Count > 0)
        {
            targetPanel.Children.Add(CompatibilitySectionCard(L.Text("Optional & Recommended"), report.Recommended, rec =>
            {
                string tip = rec.Status switch
                {
                    ModRelationStatus.Installed when !rec.IsBuilt => L.Text("Not built"),
                    ModRelationStatus.Installed => rec.IsEnabled ? L.Text("Installed") : L.Text("Installed (disabled)"),
                    ModRelationStatus.UpdateAvailable => L.Text("Update available"),
                    ModRelationStatus.VersionUnavailable => L.Text("Version unavailable"),
                    ModRelationStatus.Available => L.Text("Missing"),
                    _ => L.Text("Unavailable"),
                };
                var noteParts = new List<string>();
                if (rec.RequiredVersion.Length > 0) noteParts.Add(L.Text("Requires {0}", rec.RequiredVersion));
                if (rec.Reason.Length > 0) noteParts.Add(rec.Reason);
                Button? action = null;
                if (rec.Status is ModRelationStatus.Available or ModRelationStatus.UpdateAvailable && catalogItems.TryGetValue(rec.Id, out var recItem))
                {
                    var resolved = _browser.ResolveReleaseForVersion(recItem, rec.TargetVersion);
                    action = new Button
                    {
                        Content = rec.Status == ModRelationStatus.UpdateAvailable ? L.Text("Update") : L.Text("Install"),
                        IsEnabled = CanUse && _browser.Job(rec.Id) is null && resolved.CanAct,
                        Margin = new Thickness(8, 0, 0, 0),
                    };
                    action.Click += (_, _) => _ = InstallItemAsync(resolved);
                }
                else if (rec.Status == ModRelationStatus.Installed && !rec.IsEnabled && rec.IsBuilt && installedById.TryGetValue(rec.Id, out var disabledRec))
                {
                    action = new Button
                    {
                        Content = L.Text("Enable"),
                        IsEnabled = CanUse && _browser.Job(rec.Id) is null,
                        Margin = new Thickness(8, 0, 0, 0),
                    };
                    action.Click += (_, _) => Toggle(disabledRec, true);
                }
                return CompatibilityRow(rec.Id, rec.Title, rec.IsSatisfied, tip, string.Join(" · ", noteParts), catalogItems, installedById, action);
            }));
        }

        if (report.UsedBy.Count > 0)
        {
            targetPanel.Children.Add(CompatibilitySectionCard(L.Text("Used by"), report.UsedBy, user =>
            {
                string tip = user.Status switch
                {
                    ModRelationStatus.Installed => user.IsEnabled ? L.Text("Installed") : L.Text("Installed (disabled)"),
                    _ => L.Text("In catalog"),
                };
                var noteParts = new List<string>();
                if (user.Status != ModRelationStatus.Installed) noteParts.Add(L.Text("In catalog"));
                else if (!user.IsEnabled) noteParts.Add(L.Text("Disabled"));
                if (user.RequiredVersion.Length > 0) noteParts.Add(L.Text("Requires {0}", user.RequiredVersion));
                if (user.Reason.Length > 0) noteParts.Add(user.Reason);
                return CompatibilityRow(user.Id, user.Title, user.Status == ModRelationStatus.Installed && user.IsEnabled, tip, string.Join(" · ", noteParts), catalogItems, installedById, action: null);
            }));
        }

        if (report.Incompatibilities.Count > 0)
        {
            targetPanel.Children.Add(CompatibilitySectionCard(L.Text("Known Incompatibilities"), report.Incompatibilities, rel =>
            {
                Button? action = null;
                if (rel.IsActive && installedById.TryGetValue(rel.Id, out var conflictEntry))
                {
                    action = new Button
                    {
                        Content = L.Text("Disable"),
                        IsEnabled = CanUse,
                        Margin = new Thickness(8, 0, 0, 0),
                    };
                    action.Click += (_, _) => Toggle(conflictEntry, false);
                }
                string tip = rel.IsActive ? L.Text("Enabled in this checkout") : L.Text("Not enabled in this checkout");
                return CompatibilityRow(rel.Id, rel.Title, rel.IsActive, tip, rel.Reason, catalogItems, installedById, action);
            }));
        }

        if (report.Overlaps.Count > 0)
        {
            targetPanel.Children.Add(CompatibilitySectionCard(L.Text("Feature Overlap"), report.Overlaps, rel =>
            {
                string tip = rel.IsActive ? L.Text("Enabled in this checkout") : L.Text("Not enabled in this checkout");
                return CompatibilityRow(rel.Id, rel.Title, rel.IsActive, tip, rel.Reason, catalogItems, installedById, action: null);
            }));
        }
    }

    Border CompatibilitySectionCard<T>(string heading, IReadOnlyList<T> items, Func<T, UIElement> buildRow)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = heading, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        foreach (var item in items)
            stack.Children.Add(buildRow(item));
        var card = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16),
            Margin = new Thickness(0, 0, 0, 10),
            Child = stack,
        };
        card.SetResourceReference(Border.BackgroundProperty, "Shell.Panel");
        card.SetResourceReference(Border.BorderBrushProperty, "Shell.Border");
        return card;
    }

    static Border ActiveCheckBox(bool active, string tip)
    {
        var check = new MaterialDesignThemes.Wpf.PackIcon
        {
            Kind = MaterialDesignThemes.Wpf.PackIconKind.Check,
            Width = 12,
            Height = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        check.SetResourceReference(Control.ForegroundProperty, "Shell.Good");
        var box = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(3),
            BorderThickness = new Thickness(1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = tip,
            Child = active ? check : null,
        };
        box.SetResourceReference(Border.BackgroundProperty, "Shell.Background");
        box.SetResourceReference(Border.BorderBrushProperty, active ? "Shell.Good" : "Shell.Border");
        System.Windows.Automation.AutomationProperties.SetName(box, tip);
        return box;
    }

    UIElement CompatibilityRow(
        string id,
        string title,
        bool checkedState,
        string checkTip,
        string reason,
        IReadOnlyDictionary<string, BrowseItem> catalogItems,
        IReadOnlyDictionary<string, ModEntry> installedById,
        Button? action)
    {
        var container = new StackPanel { Margin = new Thickness(0, 6, 0, 2) };
        var row = new DockPanel();
        if (action is not null)
        {
            action.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(action, Dock.Right);
            row.Children.Add(action);
        }

        var left = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(ActiveCheckBox(checkedState, checkTip));
        var targetEntry = installedById.GetValueOrDefault(id);
        var targetItem = _offers.GetValueOrDefault(id) ?? catalogItems.GetValueOrDefault(id);
        if (targetEntry is not null || targetItem is not null)
        {
            var link = new Button
            {
                Style = (Style)FindResource("ModLink"),
                Margin = new Thickness(0),
                Cursor = Cursors.Hand,
                Content = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextDecorations = TextDecorations.Underline },
            };
            link.SetResourceReference(Control.ForegroundProperty, "Shell.Accent");
            link.Click += (_, _) => OpenPage(targetItem, targetEntry);
            left.Children.Add(link);
        }
        else
        {
            left.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        }

        row.Children.Add(left);
        container.Children.Add(row);

        if (reason.Length > 0)
        {
            var note = new TextBlock
            {
                Text = reason,
                Style = (Style)FindResource("Shell.Secondary"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0),
            };
            container.Children.Add(note);
        }
        return container;
    }

    /// <summary>The page's button follows the mod's job while one runs: "40%", "Installing…".</summary>
    void ShowPageJob(ModJob? job)
    {
        if (_pageJob != job)
        {
            if (_pageJob is not null) _pageJob.PropertyChanged -= PageJobChanged;
            _pageJob = job;
            if (job is not null) job.PropertyChanged += PageJobChanged;
        }
        PageAction.Content = job?.Text ?? _pageItem?.ActionText ?? "";
        // An Update is green, as in the lists.
        PageAction.Style = (Style)FindResource(_pageItem?.IsUpdate == true ? "Shell.UpdateButton" : "Shell.PrimaryButton");
        SettingsEditor.Show(PageAction, job is not null || _pageItem?.ShowOfferAction == true);
    }

    void PageJobChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender == _pageJob) PageAction.Content = _pageJob!.Text;
    }

    void OpenPageMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom };
        FillMenu(menu, _pageItem, _pageEntry, withView: false);
        menu.IsOpen = true;
    }

    async Task LoadReadmeAsync(BrowseItem? item, ModEntry? entry)
    {
        int generation = _pageGeneration;
        string text = await _browser.ReadmeAsync(item, entry);
        // The player may have opened another mod while it was read.
        if (generation != _pageGeneration || text.Length == 0) return;
        _pageReadme = text;
        ShowOverview(text);
    }

    async Task LoadChangelogAsync(BrowseItem? item, ModEntry? entry)
    {
        int generation = _pageGeneration;
        _pageChangelogLoaded = true;
        string text = await _browser.ChangelogAsync(item, entry);
        if (generation != _pageGeneration || text.Length == 0) return;
        var sections = ModChangelog.ParseChangelogMarkdown(text);
        if (sections.Count == 0) return;
        _pageChangelogSections = sections;
        if (PageOpen && _pageItem is not null)
            RefreshVersions(_pageItem, _pageEntry);
    }

    void RefreshVersions(BrowseItem? item, ModEntry? entry)
    {
        bool advanced = AdvancedModdingUi;
        var history = item is null ? [] : _browser.HistoryFor(item);
        VersionList.ItemsSource = history.Select((r, index) =>
        {
            string key = r.Version.ToString();
            bool? expanded = _versionExpanded.TryGetValue(key, out bool saved) ? saved : null;
            return new VersionRow(item!, r, _pageChangelogSections, IsLatest: index == 0, Expanded: expanded, AdvancedView: advanced);
        }).ToList();
        ModVersionsPage.Visibility = history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        string banner = advanced ? ModsText.VersionsUpdateBanner(item, entry, history) : "";
        VersionsUpdateText.Text = banner;
        VersionsUpdateBanner.Visibility = banner.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        VersionsUpdateButton.IsEnabled = item?.CanAct == true && _pageJob is null && CanUse;
        VersionsUpdateButton.ToolTip = VersionsUpdateButton.IsEnabled ? null : UnavailableReason();
        ToolTipService.SetShowOnDisabled(VersionsUpdateButton, true);
    }

    void ToggleVersionChangelog(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: VersionRow row }) return;
        e.Handled = true;
        row.IsExpanded = !row.IsExpanded;
        _versionExpanded[row.Version] = row.IsExpanded;
    }

    void VersionChangelogLoaded(object sender, RoutedEventArgs e) => UpdateVersionChangelogViewer(sender as FlowDocumentScrollViewer);

    void VersionChangelogPropertyChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateVersionChangelogViewer(sender as FlowDocumentScrollViewer);

    void UpdateVersionChangelogViewer(FlowDocumentScrollViewer? viewer)
    {
        if (viewer is null) return;
        if (viewer.DataContext is VersionRow { ShowChangelog: true } row)
            MarkdownView.SetMarkdown(viewer, row.FullChangelog, ModsText.ReadmeBase(row.Item), OpenLink, FontFamily, compact: true);
        else
            viewer.Document = null;
    }

    void FilterCommands()
    {
        var filtered = ModCommandParser.Filter(_pageCommands, CommandsSearch.Text);
        CommandList.ItemsSource = filtered.Select(c => new CommandRow(c)).ToList();
        CommandsEmpty.Text = L.Text("No commands match your filter.");
        CommandsEmpty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void CommandsSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_shared is not null) FilterCommands();
    }

    async void CopyCommand(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CommandRow row } button) return;
        e.Handled = true;
        try
        {
            Clipboard.SetText(row.Command);
            var token = new object();
            button.Tag = token;
            button.Content = L.Text("Copied");
            await Task.Delay(1500);
            if (ReferenceEquals(button.Tag, token))
                button.Content = L.Text("Copy");
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    /// <summary>The Overview: the README, drawn as Markdown (no HTML or images), or the description when there is none.</summary>
    void ShowOverview(string markdown)
    {
        if (markdown.Trim().Length == 0) markdown = L.Text("This mod has no description yet.");
        Overview.Document = MarkdownView.Render(markdown, ModsText.ReadmeBase(_pageItem), OpenLink, FontFamily);
    }

    // ---- Settings ----

    void ShowSettings(ModEntry? entry)
    {
        // Refreshes must not replace a form that still belongs to this installed mod.
        if (!Repo.LegacyReleaseMods && entry is not null && _form?.Id == entry.Id && SettingsPanel.Children.Count > 0)
        { UpdateSettingsButtons(); return; }
        _form = null; _settingsEditor = null; _inputs.Clear(); SettingsPanel.Children.Clear();
        SettingsEditor.Show(SettingsActions, false); SettingsEditor.Show(SettingsFooter, false); SettingsHint.Text = "";
        if (Repo.LegacyReleaseMods)
        {
            SettingsNotice(L.Text("Settings support unavailable"), L.Text("This release does not declare compatibility with downloadable mod settings. Use a compatible source checkout to edit them.")); return;
        }
        if (entry is null)
        { SettingsNotice(L.Text("Settings unavailable before installation"), L.Text("Install this mod to view its settings.")); return; }
        if (entry.SettingsFile.Length == 0)
        {
            SettingsNotice(L.Text("Settings not exposed to Waypoint"), L.Text("The installed mod does not provide a settings declaration for Waypoint. Separate configuration files may still exist.")); return;
        }
        if (State is not { } state)
        { SettingsNotice(L.Text("Settings could not be loaded"), L.Text("Choose and check a workspace to see its mods.")); return; }
        try { _form = ModSettingsForm.Load(entry.Id, entry.SettingsFile, state.Root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            _form = null;
            SettingsNotice(L.Text("Settings could not be loaded"), L.Text("Waypoint found a settings declaration but could not load it. Refresh to try again. Nothing was changed."));
            SettingsPanel.Children.Add(new Expander { Header = L.Text("Error details"), Content = Note(e.Message), Margin = new Thickness(0, 8, 0, 0) });
            return;
        }
        if (_form.Settings.Count == 0)
        { _form = null; SettingsNotice(L.Text("No editable settings"), L.Text("The settings declaration was loaded successfully and contains no editable settings.")); return; }
        _settingsEditor = new SettingsEditor(_form);
        SettingsPanel.Children.Add(_settingsEditor); _settingsEditor.Edited += UpdateSettingsButtons;
        SettingsEditor.Show(SettingsActions, true); UpdateSettingsButtons();
    }
    void SettingsNotice(string heading, string explanation)
    {
        var title = Note(heading); title.FontSize = 14; title.FontWeight = FontWeights.SemiBold;
        title.SetResourceReference(TextBlock.ForegroundProperty, "Shell.Text"); SettingsPanel.Children.Add(title);
        var note = Note(explanation); note.Margin = new Thickness(0, 6, 0, 0); SettingsPanel.Children.Add(note);
    }
    void UpdateSettingsButtons()
    {
        SettingsEditor.Show(SettingsFooter, _settingsEditor is not null && PageTabs.SelectedItem == ModSettingsPage);
        bool dirty = _settingsEditor?.Dirty == true;
        SaveSettingsButton.IsEnabled = CanUse && dirty; ResetSettingsButton.IsEnabled = CanUse && _form is not null;
        DiscardSettingsButton.IsEnabled = dirty;
        if (_settingsEditor is not null) _settingsEditor.IsEnabled = CanUse;
        SettingsHint.Text = !CanUse ? L.Text("Settings cannot be saved while this workspace is unavailable or busy.") : dirty ? L.Text("Unsaved settings") : L.Text("No unsaved changes.");
    }
    void DiscardModSettings(object sender, RoutedEventArgs e)
    {
        if (_settingsEditor?.Dirty != true || !DiscardSettings()) return;
        _form = null; ShowSettings(_pageEntry);
    }

    TextBlock Note(string text) => new() { Text = text, Style = (Style)FindResource("Shell.Secondary"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };

    async void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (_form is null || _pageEntry is not { } entry) return;
        try { if (_settingsEditor is not null) await SaveValuesAsync(entry.Id, _settingsEditor.Values()); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
        { Dialog.Tell(Owner, DialogKind.Warning, L.Text("Settings not saved"), ex.Message); }
    }

    async void ResetSettings(object sender, RoutedEventArgs e)
    {
        if (_form is null || _pageEntry is not { } entry) return;
        if (!Dialog.Ask(Owner, DialogKind.Question, L.Text("Reset to defaults"), L.Text("Put every setting Waypoint edits back to its default?"), L.Text("Reset"), L.Text("Cancel"))) return;
        if (_settingsEditor is not null) await SaveValuesAsync(entry.Id, _settingsEditor.Values(defaults: true));
    }

    /// <summary>Reset settings from a row's menu: the defaults of what Waypoint edits, read from the mod's declarations.</summary>
    async Task ResetSettingsOfAsync(ModEntry entry)
    {
        if (State is not { } state) return;
        if (!Dialog.Ask(Owner, DialogKind.Question, L.Text("Reset to defaults"), L.Text("Put every setting Waypoint edits back to its default?"), L.Text("Reset"), L.Text("Cancel"))) return;
        try
        {
            var form = ModSettingsForm.Load(entry.Id, entry.SettingsFile, state.Root);
            var editable = form.Settings.Where(s => s.Editable).ToDictionary(s => s.Name, s => (Func<object?>)(() => null), StringComparer.Ordinal);
            await SaveValuesAsync(entry.Id, ModsText.Defaults(form, editable), form.UserHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            Dialog.Tell(Owner, DialogKind.Warning, L.Text("Settings not saved"), ex.Message);
        }
    }

    async Task SaveValuesAsync(string id, JsonObject values, string? expectedHash = null)
    {
        var result = await _browser.SaveSettingsAsync(id, values, expectedHash ?? _form?.UserHash ?? "missing");
        if (result is { Ok: false }) ShowLog(true);
        if (result?.Ok == true && _pageEntry?.Id == id)
        {
            // Read the file back, so the form shows what the Gateway will.
            SettingsPanel.Children.Clear();
            ShowSettings(_pageEntry);
        }
    }
}
