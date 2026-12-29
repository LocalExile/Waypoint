using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace Waypoint;

public partial class LogsTab : UserControl
{
    Shared _shared = null!;
    ObservableCollection<LogLine> _shown = [];
    /// <summary>The most lines shown; past it the view starts again from the newest <see cref="ShownAfterTrim"/> (removing
    /// the oldest one by one would move every line each time).</summary>
    const int ShownMax = 6000, ShownAfterTrim = 5000;

    public LogsTab() => InitializeComponent();

    LogSource? Selected => SourceList.SelectedItem as LogSource;

    internal void Attach(Shared shared)
    {
        _shared = shared;
        Lines.ItemsSource = _shown;
        SourceList.ItemsSource = shared.Logs.Sources;
        SourceList.SelectedItem = shared.Logs.Sources.First(s => s.Name == "Gateway");
        shared.Logs.Appended += (source, lines, restarted) =>
        {
            var clearVersion = source.ClearVersion;
            Dispatcher.BeginInvoke(() => Appended(source, lines, restarted, clearVersion));
        };
        L.Current.PropertyChanged += (_, _) =>
        {
            foreach (var source in shared.Logs.Sources) source.DisplayChanged();
            ShowCount();
        };
    }

    /// <summary>Selects a source by name (a service's row on the Control section).</summary>
    internal void Show(string source)
    {
        if (_shared?.Logs.Sources.FirstOrDefault(s => s.Name == source) is { } found) SourceList.SelectedItem = found;
    }

    void Appended(LogSource source, IReadOnlyList<LogLine> lines, bool restarted, long clearVersion)
    {
        source.DisplayChanged();
        if (clearVersion != source.ClearVersion || source != Selected) return;
        if (restarted) { Rebuild(); return; }
        var matching = lines.Where(Matches).ToList();
        if (matching.Count > 1000) { Rebuild(); return; }
        if (_shown.Count + matching.Count > ShownMax) { Rebuild(); return; }
        foreach (var line in matching) _shown.Add(Shown(source, line));
        AfterChange();
    }

    bool Matches(LogLine line) =>
        (Problems.IsChecked != true || line.Severity != Severity.Info)
        && (Filter.Text.Length == 0 || line.Text.Contains(Filter.Text, StringComparison.OrdinalIgnoreCase));

    void Rebuild()
    {
        var source = Selected;
        // A new collection is one reset for the list, where clearing and adding would be an update per line.
        _shown = source is null ? [] : new(_shared.Logs.Snapshot(source).Where(Matches).TakeLast(ShownAfterTrim).Select(l => Shown(source, l)));
        Lines.ItemsSource = _shown;
        AfterChange();
    }

    /// <summary>"All errors" names each line's log and time.</summary>
    LogLine Shown(LogSource source, LogLine line) =>
        source == _shared.Logs.AllErrors ? line with { Text = $"{line.At:HH:mm:ss} {line.Source}: {line.Text}" } : line;

    void AfterChange()
    {
        ShowCount();
        if (Follow.IsChecked == true && _shown.Count > 0) Lines.ScrollIntoView(_shown[^1]);
    }

    void ShowCount() => Count.Text = L.Text("{0} lines", _shown.Count);

    void SourceChanged(object sender, SelectionChangedEventArgs e) => Rebuild();

    void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (_shared is not null) Rebuild();
    }

    void Copy(object sender, RoutedEventArgs e)
    {
        var lines = Lines.SelectedItems.Count > 0 ? Lines.SelectedItems.Cast<LogLine>() : _shown;
        try { Clipboard.SetText(string.Join(Environment.NewLine, lines.Select(l => l.Text))); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    void OpenFile(object sender, RoutedEventArgs e)
    {
        // The launcher's own lines are a file too: Waypoint's log on disk.
        if ((Selected?.File ?? (Selected == _shared.Logs.Launcher ? SessionLog.Current?.File : null)) is not { } file || !File.Exists(file)) return;
        Process.Start(new ProcessStartInfo(Path.GetFullPath(file)) { UseShellExecute = true })?.Dispose();
    }

    void DiagnosticReportClicked(object sender, RoutedEventArgs e)
    {
        // The same report as the header's button and a failure's dialog: every log, not only the one on show.
        DiagnosticPreviewDialog.Show(Window.GetWindow(this), _shared);
    }

    internal event Action? OpenBugReportsRequested;

    void BugReportsClicked(object sender, RoutedEventArgs e)
    {
        if (OpenBugReportsRequested is not null) OpenBugReportsRequested();
        else BugReportsWindow.Open(Window.GetWindow(this), _shared);
    }

    void Clear(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } source) return;
        _shared.Logs.Clear(source);
        source.DisplayChanged();
        Rebuild();
    }

    void ClearAll(object sender, RoutedEventArgs e)
    {
        if (_shared is null || !_shared.Logs.HasAnyLines()) return;
        if (!Dialog.Ask(Window.GetWindow(this), DialogKind.Warning,
                L.Text("Clear all logs"),
                L.Text("Clear every log view in Waypoint? Log files on disk are not changed."),
                L.Text("Clear all"),
                L.Text("Cancel"),
                cancelByDefault: true))
            return;
        _shared.Logs.ClearAll();
        foreach (var source in _shared.Logs.Sources) source.DisplayChanged();
        Rebuild();
    }
}
