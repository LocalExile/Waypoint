using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MaterialDesignThemes.Wpf;

namespace Waypoint;

sealed record SetupRow(SetupStep Step)
{
    public PackIconKind Icon => Step.Ready ? PackIconKind.CheckCircleOutline : PackIconKind.AlertCircleOutline;
    public Brush Brush => Theme.Brush(Step.Ready ? "Shell.Good" : "Shell.Warning");
    /// <summary>A requirement that is met has nothing to do.</summary>
    public Visibility ActionShown => Step.Ready ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>The Setup section: what the checkout still needs, each with its next step. The requirements come from the
/// adapter's inspection; preparing the client and installing the extraction dependency are its operations, and they want the
/// game and the servers stopped.</summary>
public partial class SetupTab : UserControl
{
    Shared _shared = null!;
    CancellationTokenSource? _installStop;
    bool _checkingStep;
    bool _unloaded;

    /// <summary>The window opens the Accounts section on its Create dialog.</summary>
    internal event Action? CreateAccountRequested;
    /// <summary>The guide changed the checkout: the Control section's checks are read again.</summary>
    internal event Action? SetupFinished;

    public SetupTab() => InitializeComponent();

    internal void Attach(Shared shared)
    {
        _shared = shared;
        OutputView.Attach(shared);
        ServerFolder.Text = Environment.CurrentDirectory;
        ServerFolder.ToolTip = Environment.CurrentDirectory;
        shared.Workspace.Changed += () => Dispatcher.BeginInvoke(Show);
        shared.LiveRunning += running => Dispatcher.BeginInvoke(() =>
        {
            Toolbar.IsEnabled = PrepareButton.IsEnabled = !running;
            DependenciesButton.IsEnabled = SettingsButton.IsEnabled = !running;
            Steps.IsEnabled = !running && _installStop is null;
        });
        Theme.Changed += Show;
        L.Current.PropertyChanged += (_, _) => Show();
        IsVisibleChanged += async (_, e) => { if ((bool)e.NewValue) await shared.Workspace.RefreshAsync(); };
        Loaded += (_, _) => _unloaded = false;
        Unloaded += (_, _) => { _unloaded = true; _installStop?.Cancel(); };
        Show();
    }

    void Show()
    {
        var state = _shared.Workspace.Latest;
        var rows = state?.Requirements.Select(r => new SetupRow(SetupGuidance.Describe(r, state.Root))).ToList() ?? [];
        Steps.ItemsSource = rows;
        int missing = rows.Count(r => !r.Step.Ready);
        bool Needs(params string[] names) => state is null || rows.Any(r => !r.Step.Ready && names.Contains(r.Step.Name));
        PrepareButton.Visibility = Needs("Prepared client", "Login keys") ? Visibility.Visible : Visibility.Collapsed;
        DependenciesButton.Visibility = Needs("Bundle decompressor") ? Visibility.Visible : Visibility.Collapsed;
        SettingsButton.Visibility = Directory.Exists("Client") && ClientSettings.Read("Client").Kind != ClientSettingsKind.Separate ? Visibility.Visible : Visibility.Collapsed;
        Summary.Text = state is null ? "" : missing == 0 ? L.Text("Setup checks · all passed") : L.Text("Setup checks · {0} need attention", missing);
        Empty.Text = _shared.Workspace.InspectError is { } error ? L.Text("Check failed: ") + error : L.Text("Checking the selected installation…");
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async void CheckAgain(object sender, RoutedEventArgs e)
    {
        await Prerequisites.RefreshToolsAsync();
        await _shared.Workspace.RefreshAsync();
    }

    /// <summary>Simple mode's way to the guide.</summary>
    internal void OpenSetupGuide() => RunGuide(this, new RoutedEventArgs());

    /// <summary>The guide on the source route: clones LocalExile into a chosen folder and sets it up.</summary>
    internal void SetUpNewCopy() => Guide(newCopy: true);

    /// <summary>The guide on the release route: downloads a LocalExile release into a chosen folder.</summary>
    internal void SetUpRelease() => Guide(newCopy: false, release: true);

    /// <summary>The guide on the source route with the newest changes chosen: Simple mode's Latest.</summary>
    internal void SetUpLatest() => Guide(newCopy: true, newest: true);

    /// <summary>Another checkout or release install; Waypoint starts again on it.</summary>
    internal void ChangeFolder() => ChangeCheckout(this, new RoutedEventArgs());

    /// <summary>The guide holds the checkout while it is open, as a live.ps1 run does. Choosing another checkout in it starts
    /// Waypoint again on that one.</summary>
    void RunGuide(object sender, RoutedEventArgs e) => Guide(newCopy: false);

    async void Guide(bool newCopy, bool release = false, bool newest = false)
    {
        if (Busy()) return;
        var owner = Window.GetWindow(this);
        string current = Environment.CurrentDirectory;
        // The folder the settings name: the guide saves its own as it goes.
        string? saved = _shared.Settings.ServerPath;
        var guide = new SetupWizard(_shared.Settings, owner, current, newCopy, release, newest);
        await _shared.RunExclusiveAsync(L.Text("Setup guide"), () => { guide.ShowDialog(); return Task.CompletedTask; });
        bool elsewhere = false;
        if (guide.Checkout is { } checkout && !Editions.SameFolder(checkout, current))
        {
            // The guide has saved its folder already, and the change of folder can still be turned down (the game runs,
            // say). Until Waypoint starts again on the other folder the settings name the one they named before, and the
            // account to create is noted only with the change.
            _shared.Settings.ServerPath = saved;
            _shared.Settings.Save();
            if (await App.SwitchServerAsync(owner, _shared, checkout, createAccount: guide.CreateAccountNext)) return;
            // The guide's folder is in the sidebar's list from now on, which is the way to it.
            if (FolderList.Add(_shared.Settings, checkout)) _shared.Settings.Save();
            Dialog.Tell(owner, DialogKind.Info, L.Text("The folder was not changed"),
                L.Text("Waypoint stays on this folder. The setup guide's folder, {0}, is in the folder list at the top of the sidebar: choose it there to open it.", checkout));
            elsewhere = true;
        }
        SetupFinished?.Invoke();
        await _shared.Workspace.RefreshAsync();
        // An account asked for at the end of the guide is the other folder's.
        if (guide.CreateAccountNext && !elsewhere) CreateAccountRequested?.Invoke();
    }

    void FindCheckout(object sender, RoutedEventArgs e)
    {
        if (Busy()) return;
        var owner = Window.GetWindow(this);
        var dialog = new CheckoutDialog(owner, _shared.Settings.ServerPath);
        if (dialog.ShowDialog() == true) _ = App.SwitchServerAsync(owner, _shared, dialog.Chosen);
    }

    void ChangeCheckout(object sender, RoutedEventArgs e)
    {
        if (!Busy()) _ = App.SwitchServerAsync(Window.GetWindow(this), _shared);
    }

    bool Busy()
    {
        if (!_shared.IsLiveRunning) return false;
        Dialog.Tell(Window.GetWindow(this), DialogKind.Info, L.Text("{0} is still running", _shared.BusyWith), L.Text("Wait for the current operation before changing checkout."));
        return true;
    }

    async void RunStep(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is SetupRow row) await RunStepAsync(row.Step);
    }

    async void Prepare(object sender, RoutedEventArgs e) => await RunStepAsync(SetupGuidance.Describe(new("Prepared client", false, ""), Environment.CurrentDirectory));

    async void Dependencies(object sender, RoutedEventArgs e) => await RunStepAsync(SetupGuidance.Describe(new("Bundle decompressor", false, ""), Environment.CurrentDirectory));

    /// <summary>A step's instructions first; what it then does depends on the step.</summary>
    async Task RunStepAsync(SetupStep step)
    {
        if (step.Action is "Dotnet" or "Python" or "Node")
        {
            if (_installStop is not null || _checkingStep) return;
            _checkingStep = true;
            bool winget;
            try { winget = await DependencyInstaller.IsWingetAvailableAsync(); }
            finally { _checkingStep = false; }
            if (_unloaded || _installStop is not null) return;
            if (winget)
            {
                int pick = Dialog.Show(Window.GetWindow(this), DialogKind.Info, step.DisplayName, step.Instructions,
                    L.Text("Selected checkout: ") + Environment.CurrentDirectory,
                    [L.Text("Install {0}", step.DisplayName), L.Text("Open download page"), L.Text("Close")]);
                if (pick == 0) await InstallToolAsync(step.Name);
                else if (pick == 1 && DependencyInstaller.DownloadUrl(step.Name, windows: true) is { } url) Open(url);
                return;
            }
        }
        string action = step.Action is "Guide" or "ClientFolder" ? L.Text("Open setup guide") : step.ActionLabel;
        int chosen = Dialog.Show(Window.GetWindow(this), DialogKind.Info, step.DisplayName, step.Instructions,
            L.Text("Selected checkout: ") + Environment.CurrentDirectory, [action, L.Text("Close")]);
        if (chosen != 0) return;
        switch (step.Action)
        {
            case "PrepareClient": await _shared.Workspace.OperateAsync("PrepareClient", L.Text("Prepare client")); break;
            case "Dependencies": await _shared.Workspace.OperateAsync("Dependencies", L.Text("Install dependency")); break;
            case "Dotnet": Open("https://dotnet.microsoft.com/en-us/download/dotnet/10.0"); break;
            case "Python": Open("https://www.python.org/downloads/windows/"); break;
            case "Node": Open("https://nodejs.org/en/download"); break;
            default: OpenGuide(this, new RoutedEventArgs()); break;
        }
    }

    async Task InstallToolAsync(string toolName)
    {
        if (_installStop is not null) return;
        using var stop = _installStop = new CancellationTokenSource();
        InstallProgressPanel.Visibility = Visibility.Visible;
        CancelInstallButton.IsEnabled = true;
        InstallProgressText.Text = L.Text("Installing {0}…", toolName);
        Steps.IsEnabled = false;
        string? pendingLine = null;
        int lineQueued = 0;
        DependencyInstallResult result;
        try
        {
            result = await DependencyInstaller.InstallAsync(
                toolName,
                line =>
                {
                    if (DependencyInstaller.CleanOutputLine(line) is not { } cleaned) return;
                    Volatile.Write(ref pendingLine, cleaned);
                    if (Interlocked.Exchange(ref lineQueued, 1) != 0) return;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        Interlocked.Exchange(ref lineQueued, 0);
                        if (!ReferenceEquals(_installStop, stop)) return;
                        if (Volatile.Read(ref pendingLine) is { } text)
                            InstallProgressText.Text = text;
                    });
                },
                stop.Token);
        }
        finally
        {
            if (ReferenceEquals(_installStop, stop))
                _installStop = null;
            InstallProgressPanel.Visibility = Visibility.Collapsed;
            Steps.IsEnabled = !_shared.IsLiveRunning;
        }
        if (_unloaded) return;
        if (result.Succeeded)
        {
            await _shared.Workspace.RefreshAsync();
            return;
        }
        var owner = Window.GetWindow(this);
        if (result.DownloadUrl is { } url)
        {
            if (Dialog.Ask(
                owner,
                DialogKind.Warning,
                L.Text("Install {0}", toolName),
                result.Message,
                L.Text("Open download page"),
                L.Text("Close")))
                Open(url);
        }
        else
        {
            Dialog.Tell(owner, DialogKind.Warning, L.Text("Install {0}", toolName), result.Message);
        }
    }

    void CancelInstall(object sender, RoutedEventArgs e)
    {
        if (_installStop is null) return;
        CancelInstallButton.IsEnabled = false;
        InstallProgressText.Text = L.Text("Cancelling installation…");
        _installStop.Cancel();
    }

    /// <summary>An existing setup changes only when the player asks: a new one gets this from the guide.</summary>
    async void SeparateSettings(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        if (!Dialog.Ask(owner, DialogKind.Info, L.Text("Use separate game settings"), ClientSettings.Explain("Client", Repo.PrefersLockstep()), L.Text("Use separate settings"), L.Text("Cancel"))) return;
        try { await _shared.RunExclusiveAsync(L.Text("Game settings"), () => Task.Run(() => ClientSettings.UseOwn("Client", preferLockstep: Repo.PrefersLockstep()))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialog.Tell(owner, DialogKind.Error, L.Text("Game settings were not changed"), ex.Message);
            return;
        }
        Show();
        SetupFinished?.Invoke();
    }

    void CreateAccount(object sender, RoutedEventArgs e) => CreateAccountRequested?.Invoke();

    void OpenClient(object sender, RoutedEventArgs e) =>
        Open(Path.GetFullPath(Directory.Exists("Client") ? "Client" : "."));

    void OpenGuide(object sender, RoutedEventArgs e)
    {
        string guide = Path.GetFullPath(Path.Combine("Agents", "GettingStarted.md"));
        if (File.Exists(guide)) Open(guide);
    }

    static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
}
