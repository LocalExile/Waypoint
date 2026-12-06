using System.Windows;
using System.Windows.Controls;

namespace Waypoint;

/// <summary>Tools for the game itself, each in its own window: the map viewer, the item crafter, the lab layout, the loot
/// filter editor.</summary>
public partial class ToolsTab : UserControl
{
    Shared _shared = null!;
    ItemCrafterWindow? _crafter;
    PobImportWindow? _pobImporter;
    MapViewerWindow? _mapViewer;
    LabLayoutWindow? _labLayout;
    LootFilterWindow? _lootFilter;

    /// <summary>Simple mode's way to the Console and Logs sections, which its list leaves out.</summary>
    internal event Action? ConsoleRequested, LogsRequested;

    public ToolsTab() => InitializeComponent();

    internal void Attach(Shared shared)
    {
        _shared = shared;
        MapButton.IsEnabled = !Repo.IsInstall && MapViewerHelper.IsAvailable(Environment.CurrentDirectory);
        MapButton.ToolTip = MapButton.IsEnabled ? null : L.Text("The map viewer needs a source checkout with the terrain generator and extracted game data.");
        ToolTipService.SetShowOnDisabled(MapButton, true);
        bool pobReady = Waypoint.Pob.PobBuildImporter.IsDataAvailable(Environment.CurrentDirectory, out string? pobMissing);
        PobButton.IsEnabled = pobReady;
        PobButton.ToolTip = pobReady ? null : (pobMissing ?? L.Text("Start LocalExile once to extract client.db before importing Path of Building builds."));
        ToolTipService.SetShowOnDisabled(PobButton, true);
        // The crafter is offered on a release too: its window reads the Gateway's assembly before asking it for the
        // `crafter` mode (CrafterCatalog.HasCrafter), and gives items through the Waypoint Tools mod there.
    }

    /// <summary>The two cards that lead to Console and Logs, for the mode whose list has neither.</summary>
    internal void ShowMode(bool simple) =>
        ConsoleCard.Visibility = LogsCard.Visibility = simple ? Visibility.Visible : Visibility.Collapsed;

    void OpenConsole(object sender, RoutedEventArgs e) => ConsoleRequested?.Invoke();

    /// <summary>The loot filter editor's window, or the one already open brought forward.</summary>
    void OpenLootFilter(object sender, RoutedEventArgs e)
    {
        if (_lootFilter is { IsLoaded: true })
        {
            if (_lootFilter.WindowState == WindowState.Minimized) _lootFilter.WindowState = WindowState.Normal;
            _lootFilter.Activate();
            return;
        }
        _lootFilter = new LootFilterWindow { WindowStartupLocation = WindowStartupLocation.CenterScreen };
        _lootFilter.Closed += (_, _) => _lootFilter = null;
        _lootFilter.Show();
    }

    void OpenLogs(object sender, RoutedEventArgs e) => LogsRequested?.Invoke();

    void OpenMapViewer(object sender, RoutedEventArgs e)
    {
        if (_mapViewer is { IsLoaded: true }) { _mapViewer.Activate(); return; }
        _mapViewer = new MapViewerWindow(_shared);
        _mapViewer.Closed += (_, _) => _mapViewer = null;
        _mapViewer.Show();
    }

    /// <summary>The crafter's window, or the one already open brought forward.</summary>
    void OpenItemCrafter(object sender, RoutedEventArgs e)
    {
        if (_crafter is { IsLoaded: true })
        {
            if (_crafter.WindowState == WindowState.Minimized) _crafter.WindowState = WindowState.Normal;
            _crafter.Activate();
            return;
        }
        // A window of its own, not owned by Waypoint's: either can be in front. It opens centred on Waypoint's.
        _crafter = new ItemCrafterWindow(_shared);
        if (Window.GetWindow(this) is { WindowState: WindowState.Normal, IsVisible: true } main)
        {
            _crafter.WindowStartupLocation = WindowStartupLocation.Manual;
            _crafter.Left = main.Left + (main.ActualWidth - _crafter.Width) / 2;
            _crafter.Top = main.Top + (main.ActualHeight - _crafter.Height) / 2;
        }
        else _crafter.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _crafter.Closed += (_, _) => _crafter = null;
        _crafter.Show();
    }

    /// <summary>The offline Path of Building 3.29 importer window, or the one already open brought forward.</summary>
    void OpenPobImporter(object sender, RoutedEventArgs e)
    {
        if (_pobImporter is { IsLoaded: true })
        {
            if (_pobImporter.WindowState == WindowState.Minimized) _pobImporter.WindowState = WindowState.Normal;
            _pobImporter.ResetForm();
            _pobImporter.Activate();
            return;
        }
        _pobImporter = new PobImportWindow(_shared);
        if (Window.GetWindow(this) is { WindowState: WindowState.Normal, IsVisible: true } main)
        {
            _pobImporter.WindowStartupLocation = WindowStartupLocation.Manual;
            _pobImporter.Left = main.Left + (main.ActualWidth - _pobImporter.Width) / 2;
            _pobImporter.Top = main.Top + (main.ActualHeight - _pobImporter.Height) / 2;
        }
        else _pobImporter.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _pobImporter.Closed += (_, _) => _pobImporter = null;
        _pobImporter.Show();
    }

    /// <summary>The lab layout's window, or the one already open brought forward.</summary>
    void OpenLabLayout(object sender, RoutedEventArgs e)
    {
        if (_labLayout is { IsLoaded: true })
        {
            if (_labLayout.WindowState == WindowState.Minimized) _labLayout.WindowState = WindowState.Normal;
            _labLayout.Activate();
            return;
        }
        _labLayout = new LabLayoutWindow();
        if (Window.GetWindow(this) is { WindowState: WindowState.Normal, IsVisible: true } main)
        {
            _labLayout.WindowStartupLocation = WindowStartupLocation.Manual;
            _labLayout.Left = main.Left + (main.ActualWidth - _labLayout.Width) / 2;
            _labLayout.Top = main.Top + (main.ActualHeight - _labLayout.Height) / 2;
        }
        else _labLayout.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _labLayout.Closed += (_, _) => _labLayout = null;
        _labLayout.Show();
    }
}
