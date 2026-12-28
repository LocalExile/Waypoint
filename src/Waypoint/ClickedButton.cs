using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Waypoint;

static class ClickedButton
{
    /// <summary>Whether a click started on a button or on anything inside one (its icon, its border): a list's double-click
    /// handler leaves those to the button's own click.</summary>
    public static bool Is(object? source)
    {
        for (var node = source as DependencyObject; node is not null; node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is Button) return true;
        return false;
    }
}
