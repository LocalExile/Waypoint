using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Material.Icons;

namespace Waypoint;

sealed record RequirementRow(Prerequisite Item, string Url, string? Command)
{
    public string Name => L.Text(Item.Name);
    public string Detail => L.Text(Item.Detail);
    public MaterialIconKind Icon => Item.Ready ? MaterialIconKind.CheckCircleOutline : MaterialIconKind.AlertCircleOutline;
    public IBrush Brush => App.Brush(Item.Ready ? "Shell.Good" : "Shell.Warning");
    public string Action => L.Text("Get {0}", Item.Name);
    public bool ActionShown => !Item.Ready;
    public string CopyAction => L.Text("Copy command");
    public bool CopyShown => !Item.Ready && Command is { Length: > 0 };
}

sealed record CheckoutRow(string Root, string Summary);

/// <summary>A line of "What will happen".</summary>
sealed record SwitchRow(SwitchLine Line)
{
    public string Text => Line.Text;
    public MaterialIconKind Icon => Line.Attention ? MaterialIconKind.AlertCircleOutline : MaterialIconKind.CheckCircleOutline;
    public IBrush Brush => App.Brush(Line.Attention ? "Shell.Warning" : "Shell.Accent");
}

/// <summary>A step of the setup with what is happening in it, updated in place.</summary>
sealed class StepRow(string name) : INotifyPropertyChanged
{
    public string Name { get; } = name;
    public string Detail { get; private set; } = "";
    public bool DetailShown => Detail.Length > 0;
    public SetupState State { get; private set; } = SetupState.Pending;
    public MaterialIconKind Icon => State switch
    {
        SetupState.Running => MaterialIconKind.ProgressClock,
        SetupState.Done or SetupState.Skipped => MaterialIconKind.CheckCircleOutline,
        SetupState.Stopped => MaterialIconKind.PauseCircleOutline,
        SetupState.Failed => MaterialIconKind.CloseCircleOutline,
        _ => MaterialIconKind.CircleOutline,
    };
    public IBrush Brush => App.Brush(State switch
    {
        SetupState.Running => "Shell.Accent",
        SetupState.Done or SetupState.Skipped => "Shell.Good",
        SetupState.Stopped => "Shell.Warning",
        SetupState.Failed => "Shell.Error",
        _ => "Shell.Idle",
    });

    public void Show(SetupState state, string detail)
    {
        State = state;
        Detail = detail;
        PropertyChanged?.Invoke(this, new(null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// The setup guide: what the first start shows when there is no checkout yet, and the Setup section's Run setup guide later.
/// It only looks until the player presses Start: then every step runs through <see cref="SetupSequence"/>, and Stop ends the
/// one that runs. A step that must not be cut short finishes first, so the run stops within seconds at worst. Everything is
/// resumable, so Continue, or the guide opened another day, skips what is done. The logic is the Windows guide's; here a
/// release also passes through the Tools page, for what runs it, and the source route's tools include PowerShell 7.
/// </summary>
public partial class SetupWizard : Window
{
    enum Page { Welcome, Source, Install, Requirements, Checkout, Client, Switch, Account, Run, Done }

    /// <summary>Roughly what a checkout takes with its client and generated data.</summary>
    const long NeededBytes = 75_000_000_000;

    readonly Settings _settings;
    readonly string? _current;
    readonly RuntimeClient _bridge = new(BridgeScripts.Extract());
    readonly ObservableCollection<StepRow> _steps = [];
    readonly ObservableCollection<CheckoutRow> _checkouts = [];
    readonly ObservableCollection<FoundClient> _clients = [];
    readonly Dictionary<string, ClientArchiveInfo> _archives = new(StringComparer.Ordinal);
    readonly StringBuilder _log = new();
    int _logFlushQueued;
    long _lastLogFlush;
    readonly CancellationTokenSource _closing = new();
    CancellationTokenSource? _inspectArchiveStop;
    Page _page = Page.Install;
    CancellationTokenSource? _stop;
    Task? _running;
    SetupOutcome? _outcome;
    bool _searchedCheckouts, _clientsSearched, _closeWhenStopped, _portsHeld, _accountAsked, _steamNotAvailable, _steamSignInCancelled, _cameFromRelease, _userPickedClientSource;
    int _unsupportedFound;
    string? _ignoredVersion;
    /// <summary>The option LocalExile.exe stopped to ask for: the page that gives it shows next.</summary>
    string? _neededOption;
    readonly bool _newCopy;
    /// <summary>The data folder with the keys that fit the chosen client, when it can be shared.</summary>
    string? _sharedKeys;
    /// <summary>What the release to leave holds, once read; negative until then.</summary>
    int _oldAccounts = -1, _oldCharacters = -1;
    bool _oldRead;

    /// <summary>The checkout the guide ended with; null when it ended without one.</summary>
    public string? Checkout { get; private set; }
    /// <summary>The player skipped the guide.</summary>
    public bool Skipped { get; private set; }
    /// <summary>The player wants the Accounts section's Create dialog next.</summary>
    public bool CreateAccountNext { get; private set; }

    /// <summary>The first start's guide.</summary>
    public SetupWizard() : this(App.Instance.Settings, null, null) { }

    /// <param name="newCopy">Opens on the source route, with cloning chosen: a developer's new copy.</param>
    /// <param name="release">Opens on the release route, from a source copy too (Simple mode's switch to a release).</param>
    /// <param name="newest">A new copy gets the newest changes rather than the tested version (Simple mode's switch to Latest).</param>
    internal SetupWizard(Settings settings, Window? owner, string? current, bool newCopy = false, bool release = false, bool newest = false)
    {
        _newCopy = newCopy;
        _settings = settings;
        _current = current;
        Checkout = current;
        InitializeComponent();
        ShowText();
        Title = L.Text("Set up LocalExile");
        Width = 880;
        double work = Screens.Primary is { } screen ? screen.WorkingArea.Height / screen.Scaling : 1000;
        MaxHeight = work - 20;
        MinHeight = 520;
        MinWidth = 420;
        Height = Math.Min(640, MaxHeight);
        ShowInTaskbar = owner is null;
        WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        CheckoutList.ItemsSource = _checkouts;
        ClientList.ItemsSource = _clients;
        StepList.ItemsSource = _steps;
        DownloadFolder.Text = SuggestedFolder();
        ExistingChoice.IsChecked = true;
        InstallFolder.Text = LocalExileReleases.IsInstall(current) ? current! : SuggestedInstallFolder();
        (!release && (newCopy || Repo.IsRoot(current)) ? SourceChoice : ReleaseChoice).IsChecked = true;
        if (newest) NewestVersion.IsChecked = true;
        Closed += (_, _) =>
        {
            _closing.Cancel();
            ForgetPassword();
        };
        Show(newCopy || !UsingRelease ? Page.Requirements : Page.Install);
    }

    /// <summary>A page by its name, for a picture of it (Program.Render).</summary>
    internal void ShowPage(string page) => Show(Enum.Parse<Page>(page));

    void ShowText()
    {
        SkipButton.Content = L.Text("Skip setup");
        SourceRouteButton.Content = L.Text("Developer: set up from source…");
        BackButton.Content = L.Text("Back");
        NextButton.Content = L.Text("Next");
        WelcomeTitle.Text = L.Text("Welcome to Waypoint");
        WelcomeText.Text = L.Text("This guide gets LocalExile ready to play. It looks for what you already have, and asks before it downloads or copies anything.");
        WelcomeOne.Text = L.Text("1.  Gets LocalExile to a folder you choose, or finds the copy you have");
        WelcomeTwo.Text = L.Text("2.  Finds your game client, or lets you point to it");
        WelcomeThree.Text = L.Text("3.  Copies the client and prepares it");
        WelcomeStop.Text = L.Text("You can stop at any point: what is finished stays finished, and the guide continues from there next time. Setup never changes your own Path of Exile install.");
        WelcomeGame.Text = L.Text("Waypoint does not download the game here. You need your own standalone copy of a Path of Exile version that LocalExile runs.");
        SourceTitle.Text = L.Text("How do you want LocalExile?");
        ReleaseChoice.Content = L.Text("The ready-to-play release (recommended)");
        SourceChoice.Content = L.Text("The source code, for working on LocalExile");
        SourceNote.Text = L.Text("Needs .NET, Git, Python and Node. Adds branches, pull requests, mods, accounts and the console.");
        InstallTitle.Text = L.Text("Install LocalExile");
        InstallText.Text = L.Text("Choose an empty folder for LocalExile and its game client.");
        ChooseInstall.Content = L.Text("Choose…");
        RequirementsTitle.Text = L.Text("Tools LocalExile needs");
        CheckAgain.Content = L.Text("Check again");
        CheckoutTitle.Text = L.Text("Your LocalExile folder");
        DownloadChoice.Content = L.Text("Download LocalExile from GitHub into this folder");
        ChooseDownload.Content = L.Text("Choose…");
        ExistingChoice.Content = L.Text("Use a LocalExile folder I already have");
        BrowseExisting.Content = L.Text("Browse…");
        ClientTitle.Text = L.Text("Game client");
        SteamDownloadChoice.Content = L.Text("Download Path of Exile 3.29.3d from Steam (recommended)");
        SteamDownloadNote.Text = L.Text("Fresh download via Steam. Requires Path of Exile in your Steam library (free).");
        LocalClientChoice.Content = L.Text("Use an existing 3.29.3c / 3.29.3d folder");
        LinkClient.Content = new TextBlock { Text = L.Text("For developers: use this folder itself instead of a copy. LocalExile changes files there, and a Path of Exile update in that folder can break this LocalExile."), TextWrapping = TextWrapping.Wrap };
        BrowseClientButton.Content = L.Text("Browse…");
        ImportArchiveButton.Content = L.Text("Import archive…");
        SearchAgain.Content = L.Text("Search again");
        NoClient.Content = L.Text("Set up the rest now, and add the client later");
        OpenSteamStoreButton.Content = L.Text("Add Path of Exile to Steam Library…");
        SwitchSteamAccountButton.Content = L.Text("Switch Steam account");
        UseLocalClientButton.Content = L.Text("Use a local client…");
        CharactersTitle.Text = L.Text("Your characters");
        BringCharacters.Content = L.Text("Bring my characters (recommended)");
        BringNote.Text = L.Text("Copies your accounts, characters and stash. Your current LocalExile keeps its own copy.");
        NewCharacters.Content = L.Text("Start with a new database");
        NewNote.Text = L.Text("No accounts or characters yet. You create an account at the end.");
        OldTitle.Text = L.Text("Your current LocalExile");
        OldText.Text = L.Text("Setup installs a new copy of LocalExile from its source code. What should happen to the one you have now?");
        KeepBoth.Content = L.Text("Keep both (recommended)");
        KeepNote.Text = L.Text("You can go back to your current one at any time. Each has its own characters and progress.");
        RemoveOldLater.Content = L.Text("Remove the old one later");
        RemoveNote.Text = L.Text("Once the new copy has worked for you, Waypoint will ask before deleting the old one.");
        UpdatesTitle.Text = L.Text("Updates");
        TestedVersion.Content = L.Text("Keep an older version that does not change");
        TestedNote.Text = L.Text("LocalExile v0.4.2-beta, which this Waypoint is known to work with. You can move to the newest changes later from Versions.");
        NewestVersion.Content = L.Text("Get the newest changes");
        NewestNote.Text = L.Text("LocalExile's newest changes; things can break. You update it yourself from Versions.");
        AccountTitle.Text = L.Text("Local account");
        AccountText.Text = L.Text("Offline account stored on this PC. Do not reuse a real password.");
        AccountNameLabel.Text = L.Text("Account name");
        ToolTip.SetTip(AccountName, L.Text("3–32 letters, digits, _ or -"));
        PasswordLabel.Text = L.Text("Password");
        ToolTip.SetTip(AccountPassword, L.Text("at least 4 characters"));
        AgainLabel.Text = L.Text("Password again");
        RunTitle.Text = L.Text("Ready to set up");
        Details.Header = L.Text("Details");
        SummaryTitle.Text = L.Text("What will happen");
        DoneTitle.Text = L.Text("LocalExile is ready");
        CreateAccount.Content = L.Text("Create my first account next");
    }

    bool Running => _running is { IsCompleted: false };

    /// <summary>The verified local .zip archive selected on the Client page, if any.</summary>
    ClientArchiveInfo? SelectedArchive => ClientList.SelectedItem is FoundClient c && _archives.TryGetValue(c.Folder, out var info) ? info : null;

    /// <summary>The ready-to-play release rather than a source checkout.</summary>
    bool UsingRelease => ReleaseChoice.IsChecked == true;

    /// <summary>Whether the Steam fresh-download option is offered on the Client page.</summary>
    bool CanSteamDownload => UsingRelease && DepotTool.Supported && !HasClient(ChosenCheckout());

    /// <summary>Whether the user selected fresh Steam download for the game client.</summary>
    bool WantsSteamDownload => CanSteamDownload && SteamDownloadChoice.IsChecked == true;

    /// <summary>The release a player is leaving for a source copy, when the guide started on one.</summary>
    string? SwitchFrom => !UsingRelease && LocalExileReleases.IsInstall(_current) ? _current : null;

    /// <summary>A new install has no saves, so no account yet; LocalExile.exe asks when one with saves has none.</summary>
    bool AccountNeeded => UsingRelease && (WantsSteamDownload || NoClient.IsChecked != true)
        && (_accountAsked || ChosenCheckout() is not { } folder || !LocalExileReleases.HasSaves(folder));

    /// <summary>The pages of the chosen route, in order.</summary>
    Page[] Flow => UsingRelease
        ? AccountNeeded ? [Page.Install, Page.Requirements, Page.Client, Page.Account, Page.Run, Page.Done] : [Page.Install, Page.Requirements, Page.Client, Page.Run, Page.Done]
        : SwitchFrom is not null ? [Page.Requirements, Page.Checkout, Page.Client, Page.Switch, Page.Run, Page.Done]
        : [Page.Requirements, Page.Checkout, Page.Client, Page.Run, Page.Done];

    static string PageName(Page page) => L.Text(page switch
    {
        Page.Welcome => "Welcome",
        Page.Source => "Choose",
        Page.Requirements => "Tools",
        Page.Install or Page.Checkout => "LocalExile",
        Page.Client => "Game client",
        Page.Switch => "Your characters",
        Page.Account => "Account",
        _ => "Set up",
    });

    void Show(Page page)
    {
        _inspectArchiveStop?.Cancel();
        _page = page;
        (Control, Page)[] pages = [(WelcomePage, Page.Welcome), (SourcePage, Page.Source), (InstallPage, Page.Install), (RequirementsPage, Page.Requirements), (CheckoutPage, Page.Checkout),
            (ClientPage, Page.Client), (SwitchPage, Page.Switch), (AccountPage, Page.Account), (RunPage, Page.Run), (DonePage, Page.Done)];
        foreach (var (element, shown) in pages) element.IsVisible = shown == page;
        if (page == Page.Account) _accountAsked = true;
        ShowRail();
        UpdateButtons();
        switch (page)
        {
            case Page.Source: ShowReleaseNote(); break;
            case Page.Install: ShowInstallNote(); break;
            case Page.Requirements: _ = CheckRequirementsAsync(); break;
            case Page.Checkout when !_searchedCheckouts: _ = FindCheckoutsAsync(); break;
            case Page.Client when !_clientsSearched: _ = FindClientsAsync(); break;
            case Page.Switch: ShowSwitch(); break;
            case Page.Run when !Running && _outcome != SetupOutcome.Finished: PrepareRun(); break;
        }
    }

    /// <summary>The steps of the guide, with where the player is. The route's choice changes them.</summary>
    void ShowRail()
    {
        Rail.Children.Clear();
        Page[] flow = Flow;
        int at = Array.IndexOf(flow, _page);
        for (int i = 0; i < flow.Length - 1; i++)
        {
            var step = new TextBlock
            {
                Text = PageName(flow[i]), Margin = new Thickness(0, 0, 0, 10), FontWeight = at == i ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = App.Brush(at >= i ? "Shell.SidebarStrong" : "Shell.SidebarText"), Opacity = at >= i ? 1 : .65,
            };
            Rail.Children.Add(step);
        }
    }

    void UpdateButtons()
    {
        bool running = Running;
        bool busy = running || _inspectArchiveStop is not null;
        Page[] flow = Flow;
        int at = Array.IndexOf(flow, _page);
        SkipButton.IsVisible = _page != Page.Done;
        SkipButton.IsEnabled = !busy;
        SkipButton.Content = _page == Page.Run && _outcome is SetupOutcome.Stopped or SetupOutcome.Failed ? L.Text("Finish later") : L.Text("Skip setup");
        SourceRouteButton.IsVisible = _page == Page.Install && UsingRelease && !_newCopy && !running;
        BackButton.IsVisible = (at > 0 || (_cameFromRelease && _page == Page.Requirements)) && _page != Page.Done;
        BackButton.IsEnabled = !busy;
        NextButton.IsEnabled = !(_inspectArchiveStop is not null) && (_page switch
        {
            Page.Requirements => RequirementList.Items.OfType<RequirementRow>().Any() && RequirementList.Items.OfType<RequirementRow>().All(r => r.Item.Ready),
            Page.Install or Page.Checkout => ChosenCheckout() is not null,
            Page.Account => AccountProblem() is null,
            Page.Client => HasClient(ChosenCheckout())
                || WantsSteamDownload
                || (!CanSteamDownload && NoClient.IsChecked == true)
                || (ClientList.SelectedItem is FoundClient picked && Fits(picked)),
            Page.Run => !running || _stop?.IsCancellationRequested != true,
            _ => true,
        });
        NextButton.Content = _page switch
        {
            Page.Welcome => L.Text("Start"),
            Page.Run when running => _stop?.IsCancellationRequested == true ? L.Text("Stopping…") : L.Text("Stop"),
            Page.Run when _outcome == SetupOutcome.Failed => L.Text("Try again"),
            Page.Run when _outcome == SetupOutcome.Stopped => L.Text("Continue"),
            Page.Run => L.Text("Start setup"),
            Page.Done => L.Text("Open Waypoint"),
            _ => L.Text("Next"),
        };
    }

    void SourceRouteClicked(object? sender, RoutedEventArgs e)
    {
        _cameFromRelease = true;
        SourceChoice.IsChecked = true;
        _clientsSearched = false;
        Show(Page.Requirements);
    }

    void NextClicked(object? sender, RoutedEventArgs e)
    {
        switch (_page)
        {
            case Page.Welcome or Page.Source or Page.Requirements or Page.Client or Page.Switch or Page.Account: Show(Next()); break;
            case Page.Install or Page.Checkout:
                _clientsSearched = false;
                Show(Next());
                break;
            case Page.Run when Running: RequestStop(); break;
            case Page.Run:
                _running = RunAsync();
                UpdateButtons();
                break;
            case Page.Done:
                CreateAccountNext = CreateAccount.IsChecked == true;
                Close();
                break;
        }
    }

    Page Next() => Flow[Array.IndexOf(Flow, _page) + 1];

    void BackClicked(object? sender, RoutedEventArgs e)
    {
        if (_cameFromRelease && _page == Page.Requirements)
        {
            _cameFromRelease = false;
            ReleaseChoice.IsChecked = true;
            _clientsSearched = false;
            Show(Page.Install);
            return;
        }
        Show(Flow[Math.Max(Array.IndexOf(Flow, _page) - 1, 0)]);
    }

    void SourceChanged(object? sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        ShowRail();
        UpdateButtons();
    }

    // --- What runs a release ---

    /// <summary>What a release needs here for its client: umu-run, or the runner the player named instead.</summary>
    static bool HasReleaseRunner => Environment.GetEnvironmentVariable("Game_CLIENT_RUNNER") is { Length: > 0 } || Platform.OnPath("umu-run") is not null;

    async void ShowReleaseNote()
    {
        ReleaseNote.Text = HasReleaseRunner
            ? L.Text("Nothing else to install. Waypoint tells you when a newer release is out and installs it for you.")
            : L.Text("Needs umu-launcher, which runs it under Proton. Waypoint tells you when a newer release is out and installs it for you.");
        // A release without a Linux zip cannot run here: Wine lacks what its login server hashes passwords with. Without an
        // answer from GitHub the choice stays, and the install says what went wrong.
        try
        {
            using var client = Updates.Client();
            if (await LocalExileReleases.LatestAsync(client) is not { ZipUrl: null }) return;
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { return; }
        ReleaseChoice.IsEnabled = false;
        SourceChoice.IsChecked = true;
        ReleaseNote.Text = L.Text("No release for Linux is published yet, so LocalExile is set up from its source code.");
    }

    // --- Where the release goes ---

    /// <summary>The usual folder, or one beside it when that holds something else (a source checkout, usually).</summary>
    static string SuggestedInstallFolder()
    {
        string folder = SuggestedFolder();
        return FolderProblem(folder) is null || LocalExileReleases.IsInstall(folder) ? folder : folder + " Release";
    }

    void InstallFolderChanged(object? sender, TextChangedEventArgs e) => ShowInstallNote();

    void ShowInstallNote()
    {
        if (InstallNote is null) return;
        string folder = (InstallFolder.Text ?? "").Trim();
        InstallNote.Text = LocalExileReleases.IsInstall(folder) ? L.Text("LocalExile {0} is already installed here.", LocalExileReleases.Installed(folder)?.ToString() ?? "")
            : FolderProblem(folder) ?? (ClientCopy.FreeSpace(folder) is { } free ? L.Text("{0:0.#} GB free on this drive; LocalExile with its client needs about {1:0} GB.", free / 1e9, NeededBytes / 1e9) : "");
        UpdateButtons();
    }

    void ChooseInstallFolder(object? sender, RoutedEventArgs e)
    {
        if (Ui.PickFolder(this, L.Text("Choose where to install LocalExile")) is not { } folder) return;
        // An empty folder or an install is taken as it is; otherwise LocalExile gets a folder of its own inside.
        InstallFolder.Text = LocalExileReleases.IsInstall(folder) || !Directory.EnumerateFileSystemEntries(folder).Any() ? folder : Path.Combine(folder, "LocalExile");
    }

    // --- The account of a release install ---

    string? AccountProblem() => LocalExileReleases.AccountProblem((AccountName.Text ?? "").Trim(), AccountPassword.Text ?? "", AccountAgain.Text ?? "");

    void AccountChanged(object? sender, TextChangedEventArgs e)
    {
        if (AccountNote is null) return;
        bool typed = !string.IsNullOrEmpty(AccountName.Text) || !string.IsNullOrEmpty(AccountPassword.Text);
        AccountNote.Text = typed ? AccountProblem() ?? "" : "";
        UpdateButtons();
    }

    void ForgetPassword()
    {
        AccountPassword.Clear();
        AccountAgain.Clear();
    }

    /// <summary>Skip on any page. Later, after a stop, it reads Finish later: the checkout stays, and the guide can be run again
    /// from the Setup section.</summary>
    void SkipClicked(object? sender, RoutedEventArgs e)
    {
        if (_outcome is null && !Dialog.Ask(this, DialogKind.Question, L.Text("Skip setup?"),
                L.Text("LocalExile won't be ready to play until setup is finished. You can run this guide again later."), L.Text("Skip setup"))) return;
        Skipped = Checkout is null;
        Close();
    }

    void RequestStop()
    {
        _stop?.Cancel();
        RunStatus.Text = L.Text("Stopping: a step that writes the client or the keys finishes first.");
        UpdateButtons();
    }

    /// <summary>Closing the window during a run is a Stop: it closes once the run has stopped.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!Running) return;
        e.Cancel = true;
        _closeWhenStopped = true;
        RequestStop();
    }

    // --- Tools ---

    async void CheckRequirements(object? sender, RoutedEventArgs e) => await CheckRequirementsAsync();

    async Task CheckRequirementsAsync()
    {
        bool release = UsingRelease;
        RequirementsStatus.Text = L.Text("Checking…");
        RequirementList.ItemsSource = null;
        UpdateButtons();
        Prerequisite[] items = release
            ? [new("umu-launcher", HasReleaseRunner, "umu-launcher runs the game under Proton")]
            : [.. await Prerequisites.CheckAsync(), new("PowerShell 7", await ToolProcess.AskAsync(Platform.PowerShell, "--version") is { Code: 0 }, "PowerShell 7 runs LocalExile's build and setup scripts")];
        // The route changed while the tools answered: the page that shows now has its own check.
        if (release != UsingRelease) return;
        RequirementList.ItemsSource = items.Select(i => new RequirementRow(
            i,
            DependencyInstaller.DownloadUrl(i.Name, windows: false) ?? "https://nodejs.org/en/download",
            DependencyInstaller.LinuxInstallCommand(i.Name))).ToList();
        int missing = items.Count(i => !i.Ready);
        RequirementsStatus.Text = missing == 0 ? L.Text("Everything is installed.")
            : L.Text("{0} missing. Install them from their download pages, then check again; there is no need to restart Waypoint.", missing);
        UpdateButtons();
    }

    async void CopyRequirementCommand(object? sender, RoutedEventArgs e)
    {
        if (((Control)sender!).DataContext is not RequirementRow { Command: { Length: > 0 } command } row) return;
        RequirementsStatus.Text = await ViewTools.Copy(this, command)
            ? L.Text("Copied install command for {0}.", row.Name)
            : L.Text("Clipboard busy — try again");
    }

    void GetRequirement(object? sender, RoutedEventArgs e)
    {
        if (((Control)sender!).DataContext is RequirementRow row) Ui.Open(row.Url);
    }

    // --- The checkout ---

    async Task FindCheckoutsAsync()
    {
        _searchedCheckouts = true;
        CheckoutStatus.Text = L.Text("Looking for LocalExile on this PC…");
        try
        {
            var roots = RepositoryDiscovery.DefaultRoots(App.LaunchFolder, Environment.CurrentDirectory, _current ?? "");
            var result = await RepositoryLocator.FindAsync(roots, _closing.Token);
            foreach (var repository in result.Repositories)
                if (!_checkouts.Any(c => c.Root.Equals(repository.Root, StringComparison.Ordinal))) _checkouts.Add(new(repository.Root, repository.Summary));
            CheckoutList.SelectedItem = _checkouts.FirstOrDefault(c => c.Root.Equals(_current, StringComparison.Ordinal)) ?? _checkouts.FirstOrDefault();
            CheckoutStatus.Text = _checkouts.Count == 0 ? L.Text("LocalExile was not found on this PC. Download it, or browse to it if it is somewhere else.")
                : L.Text("Found {0} on this PC.", _checkouts.Count);
            if (_checkouts.Count == 0 || _newCopy) DownloadChoice.IsChecked = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            CheckoutStatus.Text = L.Text("Automatic lookup could not finish. Browse to your checkout instead. ") + ex.Message;
        }
        UpdateButtons();
    }

    /// <summary>The player's home when the client fits there, else the disk with the most room that they can write to.</summary>
    static string SuggestedFolder()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (ClientCopy.FreeSpace(home) >= NeededBytes) return Path.Combine(home, "LocalExile");
        var best = DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true } && Writable(d.RootDirectory.FullName)).MaxBy(d => d.AvailableFreeSpace);
        return best is null ? Path.Combine(home, "LocalExile") : Path.Combine(best.RootDirectory.FullName, "LocalExile");
    }

    /// <summary>Most mount points are root's own, so a new folder could not be made there.</summary>
    static bool Writable(string folder)
    {
        string probe = Path.Combine(folder, ".waypoint-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Why a folder cannot take the download; null when it can.</summary>
    static string? FolderProblem(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return L.Text("Choose a full folder path.");
        // The adapter and live.ps1 pass the path through a command shell.
        if (folder.IndexOfAny(['&', '|', '<', '>', '^', '%', '!', '"']) >= 0) return L.Text("Choose a plain path: spaces are fine, but not & | < > ^ % ! or quotes.");
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) return L.Text("This folder is not empty. Choose a new or empty folder.");
        return null;
    }

    string? ChosenCheckout()
    {
        if (UsingRelease) return (InstallFolder.Text ?? "").Trim() is var install && (FolderProblem(install) is null || LocalExileReleases.IsInstall(install)) ? install : null;
        string folder = (DownloadFolder.Text ?? "").Trim();
        // A download that finished is no longer an empty folder, and that is fine.
        if (DownloadChoice.IsChecked == true) return FolderProblem(folder) is null || RepositoryDiscovery.IsLocalExile(folder) ? folder : null;
        return (CheckoutList.SelectedItem as CheckoutRow)?.Root;
    }

    void CheckoutChoiceChanged(object? sender, RoutedEventArgs e) => ShowDownloadNote();

    void CheckoutSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (CheckoutList.SelectedItem is not null) ExistingChoice.IsChecked = true;
        UpdateButtons();
    }

    void DownloadFolderChanged(object? sender, TextChangedEventArgs e) => ShowDownloadNote();

    void ShowDownloadNote()
    {
        if (DownloadNote is null) return;
        string folder = (DownloadFolder.Text ?? "").Trim();
        string? problem = FolderProblem(folder);
        DownloadNote.Text = RepositoryDiscovery.IsLocalExile(folder) ? L.Text("LocalExile is already downloaded here.") : problem ?? (ClientCopy.FreeSpace(folder) is { } free ? L.Text("{0:0.#} GB free on this drive; LocalExile with its client needs about {1:0} GB.", free / 1e9, NeededBytes / 1e9) : "");
        UpdateButtons();
    }

    void ChooseDownloadFolder(object? sender, RoutedEventArgs e)
    {
        if (Ui.PickFolder(this, L.Text("Choose where to download LocalExile")) is not { } folder) return;
        DownloadChoice.IsChecked = true;
        // An empty folder is taken as it is; otherwise LocalExile gets a folder of its own inside.
        DownloadFolder.Text = !Directory.EnumerateFileSystemEntries(folder).Any() ? folder : Path.Combine(folder, "LocalExile");
    }

    void BrowseCheckout(object? sender, RoutedEventArgs e)
    {
        if (App.ChooseServer(this) is not { } root) return;
        // This route builds what it is given, and a release has no source to build.
        if (LocalExileReleases.IsInstall(root))
        {
            Dialog.Tell(this, DialogKind.Warning, L.Text("That folder is a LocalExile release"),
                L.Text("A release has no source code to build, so it can't be used here. Download LocalExile into a new or empty folder instead. Your release stays as it is."));
            DownloadChoice.IsChecked = true;
            return;
        }
        var row = _checkouts.FirstOrDefault(c => c.Root.Equals(root, StringComparison.Ordinal));
        if (row is null) _checkouts.Add(row = new(root, L.Text("Chosen by you")));
        CheckoutList.SelectedItem = row;
        ExistingChoice.IsChecked = true;
    }

    // --- The client ---

    /// <summary>The client build the chosen folder's LocalExile needs; null for a folder that has no LocalExile yet.</summary>
    string? FolderNeeds => ChosenCheckout() is { } folder ? ClientLocator.Needed(folder) : null;

    /// <summary>The client build to set up for: the folder's own; for a new one the current build when a client of it was
    /// found, and only when none was, an older build a found client has (its last LocalExile is set up, <see cref="OlderToSetUp"/>).</summary>
    string NeededClient => FolderNeeds ?? ClientLocator.Current.FirstOrDefault(version => _clients.Any(c => c.Usable && c.Build == version))
        ?? _clients.Where(c => c.Usable && !c.FromSteam && c.Build is { } b && ClientLocator.LastVersionFor(b) is not null).Select(c => c.Build!).FirstOrDefault() ?? ClientLocator.Build;

    /// <summary>Whether the LocalExile being set up runs a client of this version. A folder that has a LocalExile says so
    /// itself (<see cref="ClientLocator.Supported"/>); one that has none yet gets the newest, which runs every current version.</summary>
    bool Runs(string build) => FolderNeeds is not null && ChosenCheckout() is { } folder ? ClientLocator.Supports(folder, build)
        : build == NeededClient || ClientLocator.IsCurrent(build) && ClientLocator.IsCurrent(NeededClient);

    /// <summary>With a client of an older build chosen: that build, whose last LocalExile is set up instead of the newest. For a
    /// new folder, and for a source copy that needs a newer client than any found (<see cref="CanGoBackFor"/>).</summary>
    string? OlderToSetUp => NoClient.IsChecked != true && ClientList.SelectedItem is FoundClient { Build: { } build, FromSteam: false }
        && ClientLocator.LastVersionFor(build) is not null && (FolderNeeds is null || CanGoBackFor(build)) ? build : null;

    /// <summary>A source copy whose LocalExile needs a newer client than any found can move to the last LocalExile made for the
    /// older one the player has, so that nobody is left without a version to play. A release cannot go back in place.</summary>
    bool CanGoBackFor(string build) => FolderNeeds is { } needs && ChosenCheckout() is { } folder && !LocalExileReleases.IsInstall(folder)
        && RepositoryDiscovery.IsLocalExile(folder) && ClientLocator.IsOlder(build, needs) && ClientLocator.LastVersionFor(build) is not null
        && !_clients.Any(c => c.Usable && c.Build is { } found && Runs(found));

    /// <summary>Whether the LocalExile being set up runs a client that came from Steam (its game files loose in Bundles2).
    /// A folder that has a LocalExile says so itself (<see cref="ClientLocator.RunsSteamFiles"/>); one that has none yet
    /// gets the newest, which runs Steam's files of every current version. The last LocalExile made for an older client
    /// runs none.</summary>
    bool RunsSteam(string? build) => FolderNeeds is not null && ChosenCheckout() is { } folder ? ClientLocator.RunsSteamFiles(folder)
        : build is null || ClientLocator.IsCurrent(build);

    /// <summary>Strict validation: only clients matching a known, supported build fit.
    /// Unknown builds (such as retail 3.30) are always rejected so newcomers never copy an incompatible client.</summary>
    bool Fits(FoundClient client)
    {
        string? folder = ChosenCheckout();
        bool installed = folder is not null && (LocalExileReleases.IsInstall(folder) || RepositoryDiscovery.IsLocalExile(folder));
        var supported = FolderNeeds is not null && folder is not null ? ClientLocator.Supported(folder) : null;
        var listed = installed && folder is not null ? LocalExileBuilds.Of(folder) : ClientLocator.KnownBuilds;
        bool allowOlder = !client.FromSteam && client.Build is { } b && (FolderNeeds is null || CanGoBackFor(b));
        return ClientLocator.IsSupportedClient(client, supported, listed, allowOlderStandalone: allowOlder);
    }

    static bool HasClient(string? checkout) => checkout is not null && ClientLocator.IsClient(Path.Combine(checkout, "Client"));

    async void SearchClientsClicked(object? sender, RoutedEventArgs e) => await FindClientsAsync();

    void UpdateClientSourceUi()
    {
        bool hasExisting = HasClient(ChosenCheckout());
        bool showSteam = CanSteamDownload && !hasExisting;
        SteamDownloadPanel.IsVisible = showSteam;
        bool showLocal = !hasExisting && (!showSteam || LocalClientChoice.IsChecked == true);
        ClientList.IsVisible = showLocal;
        LocalClientActions.IsVisible = showLocal;
        NoClient.IsVisible = !hasExisting && !showSteam;
        if (showSteam) NoClient.IsChecked = false;
        LinkClient.IsVisible = showLocal && UsingRelease && ClientList.SelectedItem is FoundClient && SelectedArchive is null && _settings.Developer;
        if (!showLocal) ShareClient.IsVisible = false;
        UpdateClientNote();
        ShowRail();
        UpdateButtons();
    }

    void ClientSourceChanged(object? sender, RoutedEventArgs e)
    {
        if (Rail is null) return;
        if (_page == Page.Client && IsVisible) _userPickedClientSource = true;
        UpdateClientSourceUi();
    }

    void UpdateClientNote()
    {
        if (HasClient(ChosenCheckout())) return;
        string? ignored = _ignoredVersion is { Length: > 0 } ? _ignoredVersion : null;
        if (WantsSteamDownload)
        {
            ClientNote.Text = _unsupportedFound > 0
                ? (ignored is not null
                    ? L.Text("Ignored Path of Exile {0} on this PC (LocalExile requires {1}).", ignored, string.Join(" / ", ClientLocator.Current))
                    : L.Text("Ignored an unsupported Path of Exile install on this PC (LocalExile requires {0}).", string.Join(" / ", ClientLocator.Current)))
                : "";
            return;
        }
        if (ClientList.SelectedItem is FoundClient chosen)
        {
            ClientNote.Text = ClientWarning(chosen);
            return;
        }
        ClientNote.Text = _unsupportedFound > 0
            ? (ignored is not null
                ? L.Text("No compatible {0} client found. Path of Exile {1} was ignored.", string.Join(" / ", ClientLocator.Current), ignored)
                : L.Text("No compatible {0} client found. An unsupported install (e.g. 3.30) was ignored.", string.Join(" / ", ClientLocator.Current)))
            : L.Text("Browse to a Path of Exile {0} folder (standalone or Steam).", string.Join(" / ", ClientLocator.Current));
    }

    async Task FindClientsAsync()
    {
        _clientsSearched = true;
        _userPickedClientSource = false;
        string? checkout = ChosenCheckout();
        SearchAgain.IsEnabled = false;
        NoClient.IsChecked = false;
        _clients.Clear();
        _unsupportedFound = 0;
        _ignoredVersion = null;
        ClientNote.Text = "";
        UpdateClientSourceUi();
        if (HasClient(checkout))
        {
            ClientStatus.Text = (ClientLocator.Outdated(checkout!) ?? ClientLocator.Newer(checkout!)) is { } mismatch
                ? L.Text("This LocalExile folder's game client is {0}, and its LocalExile needs {1}. Play offers what to do about it.", mismatch.Have, mismatch.Need)
                : L.Text("This LocalExile folder already has a game client.");
            SearchAgain.IsEnabled = true;
            UpdateClientSourceUi();
            return;
        }
        ClientStatus.Text = L.Text("Looking for a compatible {0} client on this PC…", string.Join(" / ", ClientLocator.Current));
        try
        {
            string[] others = OtherFolders(checkout);
            var result = await Task.Run(() => ClientLocator.Find(others, _closing.Token), _closing.Token);
            var all = result.Clients.ToList();
            if (!string.IsNullOrEmpty(_settings.SetupClient) && ClientLocator.Describe(_settings.SetupClient) is { } earlier && !all.Any(c => c.Folder.Equals(earlier.Folder, StringComparison.Ordinal)))
                all.Insert(0, earlier);
            foreach (var client in all)
            {
                if (Fits(client)) _clients.Add(client);
                else
                {
                    _unsupportedFound++;
                    _ignoredVersion ??= client.DetectedVersion ?? client.Build;
                }
            }
            FoundClient[] ready = _clients.Where(c => c.Kind == ClientKind.Ready).ToArray();
            var shareable = checkout is null ? null : await Task.Run(() => ready.FirstOrDefault(c => ClientCopy.SharedKeys(c.Folder, checkout, others) is not null), _closing.Token);
            ClientList.SelectedItem = _clients.FirstOrDefault(c => c.Folder.Equals(_settings.SetupClient, StringComparison.Ordinal))
                ?? _clients.FirstOrDefault(IsOldClient) ?? shareable ?? _clients.FirstOrDefault(c => c.Build == NeededClient)
                ?? _clients.FirstOrDefault();
            if (CanSteamDownload && _page == Page.Client && !_userPickedClientSource)
            {
                if (_clients.Count > 0) LocalClientChoice.IsChecked = true;
                else SteamDownloadChoice.IsChecked = true;
            }
            ClientStatus.Text = _clients.Count > 0
                ? L.Text("Found {0} compatible client(s) on this PC.", _clients.Count)
                : CanSteamDownload
                    ? L.Text("No compatible {0} client found on this PC.", string.Join(" / ", ClientLocator.Current))
                    : L.Text("No compatible {0} client found. Browse to one or set up without a client.", string.Join(" / ", ClientLocator.Current));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ClientStatus.Text = L.Text("The search could not finish: ") + ex.Message;
            if (CanSteamDownload) SteamDownloadChoice.IsChecked = true;
        }
        SearchAgain.IsEnabled = true;
        UpdateClientSourceUi();
    }

    /// <summary>The other LocalExile folders, whose clients are looked at first and can be shared.</summary>
    string[] OtherFolders(string? checkout) =>
        [.. _checkouts.Select(c => c.Root).Append(SwitchFrom ?? "").Where(r => r.Length > 0 && !r.Equals(checkout, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)];

    /// <summary>The client of the release being left: the one that already fits its keys and its accounts.</summary>
    bool IsOldClient(FoundClient client) => SwitchFrom is { } old && client.Usable
        && Path.TrimEndingDirectorySeparator(ClientLocator.RealPath(client.Folder)).Equals(Path.TrimEndingDirectorySeparator(ClientLocator.RealPath(Path.Combine(old, "Client"))), StringComparison.Ordinal);

    void BrowseClient(object? sender, RoutedEventArgs e)
    {
        if (Ui.PickFolder(this, L.Text("Choose your Path of Exile folder")) is not { } folder) return;
        var client = ClientLocator.Describe(folder);
        if (client is null || !client.Usable)
        {
            ClientNote.Text = L.Text("{0} has no Path of Exile client that LocalExile can use.", folder);
            return;
        }
        if (!Fits(client))
        {
            string? foundVer = client.DetectedVersion ?? client.Build;
            ClientNote.Text = foundVer is { Length: > 0 }
                ? L.Text("Path of Exile {0} is not supported. LocalExile requires {1}.", foundVer, string.Join(" / ", ClientLocator.Current))
                : L.Text("Unsupported client version. LocalExile requires Path of Exile {0}.", string.Join(" / ", ClientLocator.Current));
            return;
        }
        var existing = _clients.FirstOrDefault(c => c.Folder.Equals(client.Folder, StringComparison.Ordinal));
        if (existing is null) _clients.Insert(0, existing = client);
        if (CanSteamDownload) LocalClientChoice.IsChecked = true;
        ClientList.SelectedItem = existing;
        UpdateClientSourceUi();
    }

    void SetClientInspecting(bool inspecting)
    {
        LocalClientActions.IsEnabled = !inspecting;
        ImportArchiveButton.IsEnabled = !inspecting;
        ClientList.IsEnabled = !inspecting;
        SteamDownloadPanel.IsEnabled = !inspecting;
        NoClient.IsEnabled = !inspecting;
        ShareClient.IsEnabled = !inspecting;
        LinkClient.IsEnabled = !inspecting;
        UpdateButtons();
    }

    async void ImportArchive(object? sender, RoutedEventArgs e)
    {
        if (_inspectArchiveStop is not null) return;
        using var stop = _inspectArchiveStop = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        SetClientInspecting(true);
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = L.Text("Choose a Path of Exile client archive (.zip)"),
                AllowMultiple = false,
                FileTypeFilter = [new Avalonia.Platform.Storage.FilePickerFileType(L.Text("Zip archives (*.zip)")) { Patterns = ["*.zip"] }],
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is not { Length: > 0 } path) return;
            if (stop.IsCancellationRequested || _page != Page.Client) return;
            string? folder = ChosenCheckout();
            ClientNote.Text = L.Text("Inspecting archive…");
            var inspection = await Task.Run(() =>
            {
                bool installed = folder is not null && (LocalExileReleases.IsInstall(folder) || RepositoryDiscovery.IsLocalExile(folder));
                bool hasNeeds = folder is not null && ClientLocator.Needed(folder) is not null;
                var supported = hasNeeds && folder is not null ? ClientLocator.Supported(folder) : ClientLocator.Current;
                var listed = installed && folder is not null ? LocalExileBuilds.Of(folder) : ClientLocator.KnownBuilds;
                return ClientArchiveImport.Inspect(path, supported, listed, allowOlderStandalone: !hasNeeds, stop.Token, allowUnlistedSteam: false);
            }, stop.Token);
            if (stop.IsCancellationRequested || _page != Page.Client || !string.Equals(ChosenCheckout(), folder, StringComparison.Ordinal))
                return;
            if (!inspection.Ok || inspection.Info is not { } info)
            {
                ClientNote.Text = inspection.Error ?? L.Text("The archive is not a supported Path of Exile client.");
                return;
            }
            _archives[info.ArchivePath] = info;
            var client = new FoundClient(
                info.ArchivePath,
                info.Layout == ClientLayout.Steam ? ClientKind.Steam : ClientKind.Standalone,
                info.TotalBytes,
                KnownBuild: true,
                Build: info.Build,
                SteamIndexSha256: info.SteamIndexSha256);
            int idx = _clients.ToList().FindIndex(c => c.Folder.Equals(client.Folder, StringComparison.Ordinal));
            if (idx >= 0) _clients[idx] = client;
            else _clients.Insert(0, client);
            if (CanSteamDownload) LocalClientChoice.IsChecked = true;
            ClientList.SelectedItem = client;
            UpdateClientSourceUi();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!stop.IsCancellationRequested && _page == Page.Client)
                ClientNote.Text = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_inspectArchiveStop, stop))
            {
                _inspectArchiveStop = null;
                SetClientInspecting(false);
            }
        }
    }

    async void ClientSelected(object? sender, SelectionChangedEventArgs e)
    {
        var client = ClientList.SelectedItem as FoundClient;
        _sharedKeys = null;
        ShareClient.IsVisible = false;
        LinkClient.IsVisible = UsingRelease && client is not null && SelectedArchive is null && _settings.Developer;
        if (client is not null) ClientNote.Text = ClientWarning(client);
        UpdateButtons();
        if (UsingRelease || SelectedArchive is not null || client is not { Kind: ClientKind.Ready } || ChosenCheckout() is not { } checkout) return;
        string[] others = OtherFolders(checkout);
        string? keys = await Task.Run(() => ClientCopy.SharedKeys(client.Folder, checkout, others));
        if (keys is null || !Equals(ClientList.SelectedItem, client)) return;
        _sharedKeys = keys;
        ShareClient.Content = new TextBlock { Text = L.Text("Share this client instead of copying it (saves {0:0} GB). Both LocalExile folders will use the same game files.", client.Bytes / 1e9), TextWrapping = TextWrapping.Wrap };
        ShareClient.IsChecked = true;
        ShareClient.IsVisible = true;
        ClientNote.Text = ClientWarning(client);
    }

    void ShareChanged(object? sender, RoutedEventArgs e)
    {
        if (ClientList?.SelectedItem is FoundClient client) ClientNote.Text = ClientWarning(client);
    }

    /// <summary>The chosen client is shared through a link, with the keys of this folder, instead of copied.</summary>
    bool Sharing => _sharedKeys is not null && ShareClient.IsChecked == true;

    /// <summary>For developers only, as LocalExile's own <c>--client-mode link</c> is: the release's client is a link to the
    /// chosen folder instead of a copy of it. Never offered without Developer Mode.</summary>
    bool Linking => _settings.Developer && LinkClient.IsChecked == true;

    /// <summary>A wrong client only fails later, at the keys, after a long copy: this says so now. It stays the player's call,
    /// because a build Waypoint does not know may be one a newer server supports.</summary>
    string ClientWarning(FoundClient client)
    {
        if (client.FromSteam && !RunsSteam(client.Build))
            return L.Text("This client is from Steam, and this LocalExile is too old to run it. Update LocalExile first, or choose a standalone client.");
        if (client.Build is { } build && !Fits(client))
            return ClientLocator.IsOlder(build, NeededClient)
                ? L.Text("This is the {0} client, and this LocalExile needs {1}. Choose a {1} client instead: let the official Path of Exile launcher update a copy of this one, or download it.", build, NeededClient)
                    + (ChosenCheckout() is { } install && LocalExileReleases.IsInstall(install) && ClientLocator.LastVersionFor(build) is { } older
                        ? " " + L.Text("Or go back and choose a new, empty folder: Waypoint then sets up LocalExile {0}, made for {1}.", older.Release, build) : "")
                : L.Text("This is the {0} client, and this LocalExile works only with {1}. Update LocalExile first, or choose a {1} client.", build, NeededClient);
        if (OlderToSetUp is { } chosen && ClientLocator.LastVersionFor(chosen) is { } last)
            return (FolderNeeds is null
                ? L.Text("Only a {0} client was found, so Waypoint sets up {1}, the last LocalExile made for it.", chosen, last.Release)
                : L.Text("Only a {0} client was found, so this copy moves to the last LocalExile made for it.", chosen)) + " " + ClientUpdate.OlderNoteFor(chosen);
        if (client.KnownBuild == false && client.Build is null) return L.Text("Waypoint does not know this as a version LocalExile runs, so preparing it will probably fail. You can still try, but check the version first: the copy is large.");
        // LocalExile knows a Steam install's game files by their index, and refuses files that are another build's than the
        // executable's (a game update that did not finish). The player's call, as above: LocalExile has the last word.
        if (client.FromSteam && FolderNeeds is not null && ChosenCheckout() is { } listed && !ClientLocator.SteamFilesFit(LocalExileBuilds.Of(listed), client.Build, client.SteamIndexSha256))
            return L.Text("The game files in this folder do not match its version, so preparing it will probably fail. Let Steam finish updating the game, or choose another folder.");
        if (Sharing || Linking) return "";
        if (_archives.TryGetValue(client.Folder, out var archive))
        {
            string? target = ChosenCheckout() is { } folder ? Path.Combine(folder, "Client") : null;
            return target is not null && ClientCopy.FreeSpace(target) is { } archiveFree && archiveFree < archive.TotalBytes + ClientCopy.Margin
                ? L.Text("Not enough free space: the client needs {0:0.#} GB more on this drive, and {1:0.#} GB is free.", archive.TotalBytes / 1e9, archiveFree / 1e9) : "";
        }
        var plan = ChosenCheckout() is { } checkout ? ClientCopy.Plan(client.Folder, checkout) : null;
        return plan is not null && ClientCopy.FreeSpace(plan.Target) is { } free && free < plan.Remaining
            ? L.Text("Not enough free space: the client needs {0:0.#} GB more on this drive, and {1:0.#} GB is free.", plan.Remaining / 1e9, free / 1e9) : "";
    }

    void NoClientChanged(object? sender, RoutedEventArgs e)
    {
        if (Rail is null) return;
        ShowRail();
        UpdateButtons();
    }

    // --- From a release to a source copy ---

    void ShowSwitch()
    {
        string old = SwitchFrom!;
        bool saves = LocalExileReleases.HasSaves(old);
        OldFolder.Text = old;
        CharactersChoice.IsVisible = saves;
        if (!saves) NewCharacters.IsChecked = true;
        UpdatesChoice.IsVisible = DownloadChoice.IsChecked == true;
        if (saves && !_oldRead) _ = ReadOldCharactersAsync(old);
    }

    async Task ReadOldCharactersAsync(string old)
    {
        _oldRead = true;
        try
        {
            var result = await _bridge.RunAsync(_settings.ForBridge with { RepositoryPath = old }, "QueryAccounts", cancellation: _closing.Token);
            if (result.AccountData is { Exists: true } found)
            {
                _oldAccounts = found.Accounts.Length;
                _oldCharacters = found.Accounts.Sum(a => a.Characters.Length);
                OldHolds.Text = L.Text("Accounts: {0}. Characters: {1}.", _oldAccounts, _oldCharacters);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException) { }
    }

    SwitchChoices Choices()
    {
        string copy = ChosenCheckout() ?? Checkout ?? "";
        bool copying = NoClient.IsChecked != true && !HasClient(copy) && !Sharing;
        double gigabytes = copying && ClientList.SelectedItem is FoundClient client ? client.Bytes / 1e9 : 0;
        return new(copy, SwitchFrom ?? "", DownloadChoice.IsChecked == true, BringCharacters.IsChecked == true, _oldAccounts, _oldCharacters,
            KeepBoth.IsChecked == true, TestedVersion.IsChecked == true, Sharing, gigabytes,
            LocalExileReleases.HasSaves(copy) && !SwitchToSource.SavesBrought(copy));
    }

    // --- Setting up ---

    /// <summary>The steps this run will take, in order, for the Run page to show before Start.</summary>
    IReadOnlyList<SetupTask> Plan(string checkout, bool download, string? client, ClientArchiveInfo? archive, string? sharedKeys, bool prepare, SwitchChoices? switching)
    {
        LauncherSettings Options() => _settings.ForBridge with { RepositoryPath = checkout };
        async Task Bridge(string action, Action<string> detail, CancellationToken stop, string? saveSource = null)
        {
            var result = await _bridge.RunAsync(Options(), action, log: Write, progress: update => detail(L.Text(update.Detail.Length > 0 ? update.Detail : update.Stage)), stop: stop, saveSource: saveSource);
            if (!result.Ok && stop.IsCancellationRequested) throw new OperationCanceledException(stop);
            if (!result.Ok) throw new InvalidOperationException(L.Describe(result.Message));
        }
        // First, so that the question is not waiting for the player at the end of a long copy.
        var tasks = new List<SetupTask> { new(L.Text("Check the server ports"), null, (_, _) => PortsFree()) };
        if (download)
            tasks.Add(new(L.Text("Download LocalExile"), () => RepositoryDiscovery.IsLocalExile(checkout), async (detail, stop) =>
            {
                await SetupSequence.CloneAsync(GitRepositoryProbe.UpstreamUrl, checkout, line => { Write(line); detail(line); }, stop);
                Remember(checkout);
            }));
        if (OlderToSetUp is { } older)
            tasks.Add(new(L.Text("Go to the version for {0}", older), () => SwitchToSource.OnTestedVersion(checkout), (detail, stop) => SwitchToSource.ChooseTestedVersionAsync(checkout, line => { Write(line); detail(line); }, stop, older)));
        else if (switching is { Download: true, TestedVersion: true })
            tasks.Add(new(L.Text("Go to the older version"), () => SwitchToSource.OnTestedVersion(checkout), (detail, stop) => SwitchToSource.ChooseTestedVersionAsync(checkout, line => { Write(line); detail(line); }, stop)));
        if (archive is not null)
            tasks.Add(new(L.Text("Import game client archive"), () => HasClient(checkout), (detail, stop) => ImportArchiveStepAsync(archive, checkout, detail, stop)));
        else if (client is not null && sharedKeys is not null)
            tasks.Add(new(L.Text("Share the game client"), () => HasClient(checkout), (detail, stop) => ClientCopy.ShareAsync(client, checkout, sharedKeys, line => { Write(line); detail(line); }, stop)));
        else if (client is not null)
            tasks.Add(new(L.Text("Copy the game client"), () => HasClient(checkout), (detail, stop) => CopyAsync(client, checkout, detail, stop)));
        if (client is not null || archive is not null) tasks.Add(SettingsBack(checkout));
        tasks.Add(new(L.Text("Install the extraction dependency"), () => File.Exists(Path.Combine(checkout, "Tools", "ooz", "node_modules", ".package-lock.json")), (detail, stop) => Bridge("Dependencies", detail, stop)));
        if (prepare)
            tasks.Add(new(L.Text("Prepare the client"), null, (detail, stop) => Bridge("PrepareClient", detail, stop)));
        tasks.Add(new(L.Text("Build LocalExile"), null, (detail, stop) => Bridge("Build", detail, stop)));
        if (prepare)
            tasks.Add(new(L.Text("Extract the game data"), null, (detail, stop) => SetupSequence.ExtractAsync(checkout, line => { Write(line); detail(line); }, stop)));
        if (switching is { BringCharacters: true })
            tasks.Add(new(L.Text("Bring your characters"), () => SwitchToSource.SavesBrought(checkout), (detail, stop) => Bridge("ImportSaves", detail, stop, switching.Old)));
        return tasks;
    }

    /// <summary>The game settings a replaced client named come back into the new one (<see cref="ClientLocator.RestoreSettings"/>);
    /// done at once when there are none.</summary>
    static SetupTask SettingsBack(string folder) =>
        new(L.Text("Bring back your game settings"), () => !File.Exists(ClientLocator.SavedSettings(folder)), (_, _) => Task.Run(() => ClientLocator.RestoreSettings(folder)));

    /// <summary>A release's steps: the zip, optional fresh Steam download or archive import, then LocalExile.exe's own setup.</summary>
    IReadOnlyList<SetupTask> ReleasePlan(string folder, string? client, ClientArchiveInfo? archive, bool steamDownload, bool prepare)
    {
        string? older = steamDownload ? null : OlderToSetUp;
        var tasks = new List<SetupTask> { new(L.Text("Download LocalExile"), () => LocalExileReleases.IsInstall(folder), (detail, stop) => DownloadReleaseAsync(folder, older, detail, stop)) };
        if (steamDownload)
            tasks.Add(new(L.Text("Download Path of Exile {0} from Steam", ClientLocator.Build), () => HasClient(folder), (detail, stop) => DownloadSteamClientAsync(folder, detail, stop)));
        else if (archive is not null)
            tasks.Add(new(L.Text("Import game client archive"), () => HasClient(folder), (detail, stop) => ImportArchiveStepAsync(archive, folder, detail, stop)));
        if (prepare) tasks.Add(new(L.Text("Prepare LocalExile"), null, (detail, stop) => PrepareReleaseAsync(folder, archive is not null ? null : client, detail, stop)));
        if (prepare) tasks.Add(SettingsBack(folder));
        return tasks;
    }

    async Task ImportArchiveStepAsync(ClientArchiveInfo archive, string checkout, Action<string> detail, CancellationToken stop)
    {
        string target = Path.Combine(checkout, "Client");
        bool allowOlder = OlderToSetUp is not null;
        Write($"> import {archive.ArchivePath} -> {target} ({archive.TotalBytes / 1e9:0.#} GB)");
        await Task.Run(async () =>
        {
            bool hasNeeds = ClientLocator.Needed(checkout) is not null;
            var supported = hasNeeds ? ClientLocator.Supported(checkout) : null;
            var listed = LocalExileBuilds.Of(checkout);
            await ClientArchiveImport.ExtractAsync(archive.ArchivePath, target, supported is { Count: > 0 } ? supported : null, listed,
                allowOlderStandalone: allowOlder,
                progress => Dispatcher.UIThread.Post(() =>
                {
                    detail(L.Text("Extracting: {0:0.0} of {1:0.0} GB · {2}", progress.DoneBytes / 1e9, progress.TotalBytes / 1e9, progress.CurrentFile));
                    ShowProgress(progress.DoneBytes, progress.TotalBytes);
                }), stop, allowUnlistedSteam: false).ConfigureAwait(false);
        }, CancellationToken.None);
        Dispatcher.UIThread.Invoke(() => Progress.IsIndeterminate = true);
    }

    async Task<string?> SignInSteamAsync(string tool, ListedBuild build, string scratch)
    {
        string? account = null;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var signIn = new SteamSignInWindow(this, tool, build, scratch, Write);
            await Ui.ShowAsync(signIn, this);
            account = signIn.Account;
        });
        if (account is null || !SteamDownload.IsAccountName(account)) return null;
        _settings.SteamAccount = account;
        _settings.Save();
        return account;
    }

    void CancelSteamRun(bool signInCancelled = false)
    {
        if (signInCancelled) _steamSignInCancelled = true;
        _stop?.Cancel();
        _stop?.Token.ThrowIfCancellationRequested();
        throw new OperationCanceledException();
    }

    async Task DownloadSteamClientAsync(string folder, Action<string> detail, CancellationToken stop)
    {
        if (!DepotTool.Supported) throw new IOException(L.Text("The Steam download works on 64-bit Windows and Linux only."));
        detail(L.Text("Preparing download tool…"));
        try
        {
            await DepotTool.InstallAsync(Settings.Home, Updates.Client,
                (done, total) => Dispatcher.UIThread.Post(() => ShowProgress(done, total)), stop);
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or InvalidDataException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            throw new IOException(L.Text("The download failed: {0}", e.Message), e);
        }
        string tool = DepotTool.Executable(Settings.Home);
        string scratch = Path.Combine(DepotTool.Folder(Settings.Home), "signin");

        var build = await Task.Run(() => ClientVersions.FirstDownload(folder), stop)
            ?? throw new InvalidOperationException(L.Text("LocalExile did not list a Steam client build to download."));

        string? account = SteamDownload.IsAccountName(_settings.SteamAccount) ? _settings.SteamAccount : null;
        if (account is null)
        {
            detail(L.Text("Waiting for Steam sign-in…"));
            account = await SignInSteamAsync(tool, build, scratch);
            if (account is null) CancelSteamRun(signInCancelled: true);
        }

        detail(L.Text("Checking download size…"));
        var (bytes, sized) = await SteamDownload.SizeAsync(tool, build, account!, scratch, Write, stop);
        if (sized.Outcome == SteamOutcome.SignInNeeded)
        {
            _settings.SteamAccount = null;
            _settings.Save();
            detail(L.Text("Waiting for Steam sign-in…"));
            account = await SignInSteamAsync(tool, build, scratch);
            if (account is null) CancelSteamRun(signInCancelled: true);
            (bytes, sized) = await SteamDownload.SizeAsync(tool, build, account!, scratch, Write, stop);
        }
        if (sized.Outcome == SteamOutcome.SignInNeeded)
        {
            _settings.SteamAccount = null;
            _settings.Save();
            throw new IOException(SteamDownload.Explain(sized));
        }
        if (sized.Outcome == SteamOutcome.NotAvailable)
        {
            _steamNotAvailable = true;
            throw new IOException(SteamDownload.Explain(sized));
        }
        if (sized.Outcome == SteamOutcome.Stopped) CancelSteamRun();
        if (bytes is not { } size) throw new IOException(SteamDownload.Explain(sized));

        long needed = size + ClientVersions.Margin;
        if (ClientCopy.FreeSpace(folder) is { } free && free < needed)
            throw new IOException(L.Text("Not enough free space: Path of Exile {0} needs {1:0.#} GB, and {2:0.#} GB is free.", build.Version, needed / 1e9, free / 1e9));

        var result = await Task.Run(() => ClientVersions.SwitchAsync(folder, build, SwitchWay.KeepBoth, tool, account!,
            progress => Dispatcher.UIThread.Post(() =>
            {
                detail(progress.Stage == "validate" ? progress.Detail : L.Text("Downloading from Steam. {0}", progress.Detail));
                if (progress.Fraction is { } f)
                {
                    Progress.IsIndeterminate = false;
                    Progress.Value = Math.Clamp(f, 0, 1) * 100d;
                }
                else
                {
                    Progress.IsIndeterminate = !ReduceMotion;
                }
            }), Write, stop), CancellationToken.None);
        Dispatcher.UIThread.Invoke(() => Progress.IsIndeterminate = true);
        if (result.Outcome == SteamOutcome.Stopped) CancelSteamRun();
        if (result.Outcome == SteamOutcome.SignInNeeded)
        {
            _settings.SteamAccount = null;
            _settings.Save();
            throw new IOException(SteamDownload.Explain(result));
        }
        if (result.Outcome == SteamOutcome.NotAvailable)
        {
            _steamNotAvailable = true;
            throw new IOException(SteamDownload.Explain(result));
        }
        if (result.Outcome != SteamOutcome.Done) throw new IOException(SteamDownload.Explain(result));
    }

    void OpenSteamStoreClicked(object? sender, RoutedEventArgs e) => Ui.Open(SteamDownload.StoreUrl);

    void SwitchSteamAccountClicked(object? sender, RoutedEventArgs e)
    {
        if (Running) return;
        string? previous = _settings.SteamAccount;
        _settings.SteamAccount = null;
        try { _settings.SaveOrThrow(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _settings.SteamAccount = previous;
            RunStatus.Text = ex.Message;
            Write($"! {ex.Message}");
            return;
        }
        _running = RunAsync();
        UpdateButtons();
    }

    void UseLocalClientClicked(object? sender, RoutedEventArgs e)
    {
        if (Running) return;
        _userPickedClientSource = true;
        if (CanSteamDownload) LocalClientChoice.IsChecked = true;
        Show(Page.Client);
        UpdateClientSourceUi();
    }

    /// <param name="older">An older client build: its last release instead of the newest (<see cref="ClientLocator.LastVersionFor"/>).</param>
    async Task DownloadReleaseAsync(string folder, string? older, Action<string> detail, CancellationToken stop)
    {
        try
        {
            using var client = Updates.Client();
            var release = (older is not null && ClientLocator.LastVersionFor(older) is { } last
                    ? await LocalExileReleases.ByTagAsync(client, last.Release, stop)
                      ?? throw new InvalidOperationException(L.Text("LocalExile {0} could not be found among the releases.", last.Release))
                    : await LocalExileReleases.LatestAsync(client, stop))
                ?? throw new InvalidOperationException(L.Text("LocalExile has no release to download yet."));
            Write($"> {release.Tag}: {release.ZipUrl}");
            bool extracting = false;
            await LocalExileReleases.InstallAsync(client, release, folder, (done, total) => Dispatcher.UIThread.Post(() =>
            {
                detail(extracting ? L.Text("Installing: {0:0} of {1:0} MB", done / 1e6, total / 1e6) : L.Text("Downloading: {0:0} of {1:0} MB", done / 1e6, total / 1e6));
                ShowProgress(done, total);
            }), () => extracting = true, stop);
            Dispatcher.UIThread.Invoke(() => Progress.IsIndeterminate = true);
            Remember(folder);
        }
        // The sequence reports what it knows how to; these are the same to the player.
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or InvalidDataException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            throw new IOException(L.Text("The download failed: {0}", e.Message), e);
        }
    }

    void ShowProgress(long done, long total)
    {
        Progress.IsIndeterminate = false;
        Progress.Value = total == 0 ? 0 : 100d * done / total;
    }

    bool ReduceMotion => _settings.Appearance?.ReduceMotion == true;

    /// <summary><c>LocalExile.exe setup --json</c>. A stop ends the run unless it is in a step that writes the client or the keys:
    /// that one finishes first. A question it stops with sends the player to the page that answers it (<see cref="Finish"/>).</summary>
    async Task PrepareReleaseAsync(string folder, string? client, Action<string> detail, CancellationToken stop)
    {
        List<string> arguments = ["setup"];
        if (client is not null && !HasClient(folder)) arguments.AddRange(["--client", client, "--client-mode", Linking ? "link" : "copy"]);
        string? password = null;
        if (AccountProblem() is null)
        {
            arguments.AddRange(["--account", (AccountName.Text ?? "").Trim(), "--password-stdin"]);
            password = AccountPassword.Text;
        }
        using var end = new CancellationTokenSource();
        string? stage = null;
        bool ending = false;
        using var stopping = stop.Register(() =>
        {
            if (LocalExileReleases.MustFinish(Volatile.Read(ref stage))) Volatile.Write(ref ending, true);
            else end.Cancel();
        });
        var result = await LocalExileTool.RunAsync(folder, arguments, item =>
        {
            if (item.Name is "step" or "progress")
            {
                Volatile.Write(ref stage, item.Id);
                if (Volatile.Read(ref ending) && !LocalExileReleases.MustFinish(item.Id)) end.Cancel();
                string name = LocalExileReleases.Stage(item.Id, item.Message ?? "");
                detail(item.Name == "progress" && item.Message is { } message ? $"{name}: {message}" : name);
                if (item.Current is { } done && item.Total is { } total) Dispatcher.UIThread.Post(() => ShowProgress(done, total));
                else if (item.Name == "step") Dispatcher.UIThread.Post(() => Progress.IsIndeterminate = !ReduceMotion);
            }
            if (item.Message is { } text) Write(text);
        }, Write, password, end.Token);
        if (result.NeededOption is { } option)
        {
            _neededOption = option;
            throw new InvalidOperationException(L.Text("LocalExile needs a little more from you."));
        }
        if (result.Code != 0) throw new InvalidOperationException(result.Error ?? L.Text("LocalExile.exe stopped with exit code {0}.", result.Code));
    }

    /// <summary>The adapter refuses to prepare anything while another program holds a server's port, so the guide asks first.
    /// Kept running, that is a stop like the Stop button's: Continue asks again.</summary>
    async Task PortsFree()
    {
        if (await PortCheck.ClearAsync(this, PortCheck.ServerPorts, [], Write) == PortAnswer.Free) return;
        _portsHeld = true;
        _stop!.Cancel();
        _stop.Token.ThrowIfCancellationRequested();
    }

    async Task CopyAsync(string client, string checkout, Action<string> detail, CancellationToken stop)
    {
        var plan = ClientCopy.Plan(client, checkout);
        Write($"> copy {client} -> {plan.Target} ({plan.Remaining / 1e9:0.#} GB left of {plan.Total / 1e9:0.#} GB)");
        var clock = Stopwatch.StartNew();
        long startedAt = plan.Total - plan.Remaining;
        await ClientCopy.RunAsync(plan, copied => Dispatcher.UIThread.Post(() =>
        {
            double rate = (copied.Done - startedAt) / Math.Max(clock.Elapsed.TotalSeconds, .1);
            detail(L.Text("{0:0.0} of {1:0.0} GB · {2:0} MB/s · {3}", copied.Done / 1e9, copied.Total / 1e9, rate / 1e6, copied.File));
            Progress.IsIndeterminate = false;
            Progress.Value = copied.Total == 0 ? 0 : 100d * copied.Done / copied.Total;
        }), stop);
        Dispatcher.UIThread.Invoke(() => Progress.IsIndeterminate = true);
    }

    void PrepareRun()
    {
        _outcome = null;
        _steamNotAvailable = false;
        _steamSignInCancelled = false;
        SteamNotAvailableActions.IsVisible = false;
        var tasks = Tasks();
        _steps.Clear();
        foreach (var task in tasks) _steps.Add(new(task.Name));
        RunTitle.Text = L.Text("Ready to set up");
        RunStatus.Text = L.Text("Start when you are ready. You can stop at any point, and the game can stay closed the whole time.");
        ShowSummary(SwitchFrom is not null);
        UpdateButtons();
    }

    void ShowSummary(bool shown)
    {
        if (shown) SwitchSummary.ItemsSource = SwitchToSource.Describe(Choices()).Select(line => new SwitchRow(line)).ToList();
        SwitchSummaryPanel.IsVisible = shown;
        StepList.IsVisible = !shown;
    }

    IReadOnlyList<SetupTask> Tasks()
    {
        string checkout = ChosenCheckout() ?? Checkout ?? "";
        bool steam = WantsSteamDownload && !HasClient(checkout);
        var client = steam || NoClient.IsChecked == true ? null : ClientList.SelectedItem as FoundClient;
        var archive = client is not null && !HasClient(checkout) && _archives.TryGetValue(client.Folder, out var info) ? info : null;
        bool hasClient = steam || client is not null || HasClient(checkout);
        if (UsingRelease) return ReleasePlan(checkout, HasClient(checkout) || steam || archive is not null ? null : client?.Folder, archive, steam, hasClient);
        return Plan(checkout, DownloadChoice.IsChecked == true, HasClient(checkout) || archive is not null ? null : client?.Folder, archive, Sharing ? _sharedKeys : null, hasClient, SwitchFrom is null ? null : Choices());
    }

    void Remember(string checkout)
    {
        Checkout = checkout;
        _settings.ServerPath = checkout;
        _settings.Save();
    }

    async Task RunAsync()
    {
        string checkout = ChosenCheckout() ?? Checkout ?? "";
        var tasks = Tasks();
        // A step that was done when the page opened may have stopped since: the list is made again.
        _steps.Clear();
        foreach (var task in tasks) _steps.Add(new(task.Name));
        if (RepositoryDiscovery.IsLocalExile(checkout) || LocalExileReleases.IsInstall(checkout)) Remember(checkout);
        _settings.SetupClient = SelectedArchive is null ? (ClientList.SelectedItem as FoundClient)?.Folder : null;
        _settings.Save();
        _stop = new();
        _outcome = null;
        _portsHeld = false;
        _neededOption = null;
        _steamNotAvailable = false;
        _steamSignInCancelled = false;
        SteamNotAvailableActions.IsVisible = false;
        Details.IsExpanded = false;
        RunTitle.Text = L.Text("Setting up");
        RunStatus.Text = L.Text("You can stop at any point: finished steps are kept.");
        ShowSummary(false);
        Progress.Opacity = 1;
        Progress.IsIndeterminate = !ReduceMotion;
        try
        {
            // Queued: a step reports from its tool's threads.
            var run = SetupSequence.RunAsync(tasks, (index, state, detail) => Dispatcher.UIThread.Post(() =>
            {
                _steps[index].Show(state, state == SetupState.Running && detail.Length > 110 ? detail[..110] : detail);
                if (state == SetupState.Running && detail.Length == 0) Write($"> {_steps[index].Name}");
            }), _stop.Token);
            _outcome = await run;
        }
        catch (OperationCanceledException)
        {
            _outcome = SetupOutcome.Stopped;
        }
        catch (Exception ex)
        {
            Write("ERROR: " + ex.Message);
            _outcome = SetupOutcome.Failed;
        }
        finally
        {
            Progress.Opacity = 0;
            Progress.IsIndeterminate = false;
            _running = null;
        }
        Finish(checkout);
    }

    void Finish(string checkout)
    {
        var failed = _steps.FirstOrDefault(s => s.State == SetupState.Failed);
        if (_neededOption is { } option)
        {
            _neededOption = null;
            _outcome = null;
            UpdateButtons();
            if (!_closeWhenStopped) Show(option is "--account" or "--password-stdin" ? Page.Account : Page.Client);
            else Close();
            return;
        }
        switch (_outcome)
        {
            case SetupOutcome.Finished:
                Remember(checkout);
                _settings.SetupClient = null;
                _settings.Save();
                DoneText.Text = HasClient(checkout) ? L.Text("Everything is in place. Press Play in Waypoint to start the servers and the game. LocalExile has its own game settings, so your normal Path of Exile keeps its own.")
                    : L.Text("LocalExile is built. Add your game client with this guide when you have it: Setup → Run setup guide.");
                bool accounts = HasClient(checkout) && !UsingRelease;
                if (UsingRelease) DoneText.Text = HasClient(checkout) ? L.Text("Everything is in place. Press Play in Waypoint to start the game. Log in with your account: its name goes in the Email field. LocalExile has its own game settings, so your normal Path of Exile keeps its own.")
                    : L.Text("LocalExile is installed. Run this guide again when you have your game client: Play → Finish setup.");
                if (SwitchFrom is not null)
                {
                    var choices = Choices();
                    DoneText.Text = SwitchToSource.Done(choices);
                    accounts = !choices.BringCharacters;
                    _settings.RemoveRelease = choices.KeepOld ? null : new(choices.Old, checkout);
                    _settings.Save();
                }
                CreateAccount.IsVisible = accounts;
                CreateAccount.IsChecked = accounts;
                ForgetPassword();
                Show(Page.Done);
                break;
            case SetupOutcome.Stopped:
                RunTitle.Text = L.Text("Setup stopped");
                RunStatus.Text = _portsHeld ? L.Text("The port is still in use. When you have looked at it, press Continue: Waypoint will ask again.")
                    : _steamSignInCancelled ? L.Text("Steam sign-in was cancelled. Click Continue to try again, or Back to choose another option.")
                    : L.Text("What is finished stays finished, and a partial copy is kept. Continue picks up from here, now or another day.");
                break;
            default:
                RunTitle.Text = L.Text("Setup did not finish");
                RunStatus.Text = _steamNotAvailable
                    ? SteamDownload.Explain(new(SteamOutcome.NotAvailable))
                    : L.Text("{0} failed. Fix what it says, then try again.", failed?.Name ?? "");
                SteamNotAvailableActions.IsVisible = _steamNotAvailable;
                Details.IsExpanded = !_steamNotAvailable;
                FlushLog();
                break;
        }
        UpdateButtons();
        if (_closeWhenStopped) Close();
    }

    void DetailsExpanded(object? sender, RoutedEventArgs e) => FlushLog();

    void FlushLog()
    {
        if (!Details.IsExpanded) return;
        string text;
        lock (_log) text = _log.ToString();
        Log.Text = text;
        Log.CaretIndex = Log.Text.Length;
        _lastLogFlush = Environment.TickCount64;
    }

    void Write(string line)
    {
        SessionLog.Current?.Write("setup: " + line);
        lock (_log)
        {
            _log.AppendLine(line.TrimEnd());
            if (_log.Length > 100_000) _log.Remove(0, _log.Length - 80_000);
        }
        if (Interlocked.Exchange(ref _logFlushQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(async () =>
        {
            long wait = 150 - (Environment.TickCount64 - _lastLogFlush);
            if (wait > 0) await Task.Delay((int)wait);
            Volatile.Write(ref _logFlushQueued, 0);
            FlushLog();
        }, DispatcherPriority.Background);
    }
}
