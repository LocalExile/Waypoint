using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;

namespace Waypoint;

enum DialogKind { Info, Question, Warning, Error }

/// <summary>The same message boxes as on Windows, called the same way: they answer before returning, so the shared engine
/// can ask a question in the middle of its work. Buttons are named after what they do; the first is the main one.</summary>
static class Dialog
{
    /// <summary>The chosen button's index, or -1 when the box was closed without one.</summary>
    public static int Show(Window? owner, DialogKind kind, string title, string message, string? details, string[] buttons, int defaultButton = 0)
    {
        var box = new Window
        {
            Title = title, Width = 520, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        var (workWidth, workHeight) = WorkAreaSize(box, owner);
        box.MaxWidth = DialogBounds.MaxWidth(workWidth, 560);
        box.MaxHeight = DialogBounds.MaxHeight(workHeight);

        var header = new TextBlock
        {
            Text = title, FontSize = 17, FontWeight = Avalonia.Media.FontWeight.SemiBold,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
        };
        DockPanel.SetDock(header, Dock.Top);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Margin = new Thickness(0, 12, 0, 0),
        };
        int chosen = -1;
        for (int i = 0; i < buttons.Length; i++)
        {
            int index = i;
            var button = new Button { Content = buttons[i], MinWidth = 84, IsDefault = i == defaultButton, IsCancel = buttons.Length > 1 && i == buttons.Length - 1 };
            if (i == 0) button.Classes.Add("accent");
            button.Click += (_, _) => { chosen = index; box.Close(); };
            row.Children.Add(button);
        }
        DockPanel.SetDock(row, Dock.Bottom);

        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(details))
            body.Children.Add(new ScrollViewer { MaxHeight = 220, Content = new SelectableTextBlock { Text = details, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12 } });

        var layout = new DockPanel { Margin = new Thickness(20) };
        layout.Children.Add(header);
        layout.Children.Add(row);
        layout.Children.Add(new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        box.Content = layout;
        var frame = new DispatcherFrame();
        box.Closed += (_, _) => frame.Continue = false;
        if (owner is { IsVisible: true }) _ = box.ShowDialog(owner); else box.Show();
        Dispatcher.UIThread.PushFrame(frame);
        return chosen;
    }

    static (double? Width, double? Height) WorkAreaSize(Window dialog, Window? owner)
    {
        var screen = owner is { IsVisible: true } ? owner.Screens.ScreenFromWindow(owner) : dialog.Screens.Primary;
        if (screen is null || !double.IsFinite(screen.Scaling) || screen.Scaling <= 0) return (null, null);
        return (screen.WorkingArea.Width / screen.Scaling, screen.WorkingArea.Height / screen.Scaling);
    }

    /// <summary>A question: true for the main button.</summary>
    public static bool Ask(Window? owner, DialogKind kind, string title, string message, string yes, string? no = null, string? details = null, bool cancelByDefault = false) =>
        Show(owner, kind, title, message, details, [yes, no ?? L.Text("Cancel")], cancelByDefault ? 1 : 0) == 0;

    /// <summary>A notice with one button.</summary>
    public static void Tell(Window? owner, DialogKind kind, string title, string message, string? details = null, string? ok = null) =>
        Show(owner, kind, title, message, details, [ok ?? L.Text("OK")]);
}

/// <summary>One line of the setup check (the same record as on Windows, whose lives in ControlTab).</summary>
sealed record SetupCheck(bool? Ok, string Text, string Hint = "");
