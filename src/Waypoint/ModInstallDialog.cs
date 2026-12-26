using System.Windows;
using System.Windows.Controls;
using MaterialDesignThemes.Wpf;

namespace Waypoint;

/// <summary>Pre-install dependency and compatibility dialog shown when installing a mod with missing, outdated,
/// or disabled dependencies, available recommended mods, or active conflicts/overlaps.</summary>
public sealed class ModInstallDialog : FormWindow
{
    readonly List<(string Id, CheckBox CheckBox)> _optionalBoxes = [];
    readonly CheckBox? _disableConflictsBox;
    readonly ModInstallPlan _plan;
    readonly Button? _installAllButton;
    readonly bool _resolveOnly;
    readonly IReadOnlySet<string>? _blockedRecommendedIds;

    public bool IncludeRequired { get; private set; }
    public bool IncludeOptional { get; private set; }
    public IReadOnlyList<string> SelectedOptionalIds => IncludeOptional
        ? _optionalBoxes.Where(x => x.CheckBox.IsChecked == true).Select(x => x.Id).ToArray()
        : [];
    public IReadOnlyList<string> ConflictsToDisable => _disableConflictsBox?.IsChecked == true
        ? _plan.ActiveConflicts.Select(c => c.Id).ToArray()
        : [];

    internal ModInstallDialog(
        Window? owner,
        BrowseItem target,
        ModInstallPlan plan,
        IReadOnlyDictionary<string, BrowseItem> catalogItems,
        bool resolveOnly = false,
        IReadOnlySet<string>? blockedRecommendedIds = null)
    {
        _plan = plan;
        _resolveOnly = resolveOnly;
        _blockedRecommendedIds = blockedRecommendedIds;
        DialogLayout.Configure(this, owner,
            resolveOnly ? L.Text("Dependencies for {0}", target.Title) : L.Text("Install {0}", target.Title), 620);

        var body = new StackPanel { Margin = new Thickness(24) };
        body.Children.Add(new TextBlock
        {
            Text = resolveOnly
                ? L.Text("Review required dependencies and compatibility for {0}.", target.Title)
                : L.Text("Review dependencies and compatibility before installing {0}.", target.Title),
            FontSize = ThemeResources.Font(13),
            Margin = new Thickness(0, 0, 0, 14),
        });

        if (plan.HasActiveConflicts)
        {
            var content = new StackPanel();
            content.Children.Add(AlertHeader(PackIconKind.AlertCircleOutline, "Shell.Error", L.Text("Known Incompatibilities")));
            foreach (var conflict in plan.ActiveConflicts)
            {
                content.Children.Add(RelationLine(conflict.Title, L.Text("Active conflict"), conflict.Reason, "Shell.Error"));
            }
            _disableConflictsBox = new CheckBox
            {
                Content = resolveOnly ? L.Text("Disable conflicting mod(s)") : L.Text("Disable conflicting mod(s) after install"),
                IsChecked = true,
                Margin = new Thickness(0, 8, 0, 0),
            };
            content.Children.Add(_disableConflictsBox);
            body.Children.Add(AlertCard("Shell.Error", content));
        }

        if (plan.HasActiveOverlaps)
        {
            var content = new StackPanel();
            content.Children.Add(AlertHeader(PackIconKind.AlertOutline, "Shell.Warning", L.Text("Feature Overlap")));
            foreach (var overlap in plan.ActiveOverlaps)
            {
                content.Children.Add(RelationLine(overlap.Title, L.Text("Active"), overlap.Reason, "Shell.Warning"));
            }
            body.Children.Add(AlertCard("Shell.Warning", content));
        }

        if (plan.Report.Required.Count > 0)
        {
            var section = SectionCard(L.Text("Required Mods"));
            var list = (StackPanel)section.Child;
            foreach (var dep in plan.Report.Required)
            {
                list.Children.Add(RequiredRow(dep, catalogItems));
            }
            body.Children.Add(section);
        }

        if (plan.Report.Recommended.Count > 0)
        {
            var section = SectionCard(L.Text("Optional / Recommended Mods"));
            var list = (StackPanel)section.Child;
            foreach (var rec in plan.Report.Recommended)
            {
                list.Children.Add(RecommendedRow(rec, catalogItems));
            }
            body.Children.Add(section);
        }

        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(24, 14, 24, 14),
        };
        footer.SetResourceReference(Border.BackgroundProperty, "Shell.Panel");
        footer.SetResourceReference(Border.BorderBrushProperty, "Shell.Border");

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };

        var cancel = new Button { Content = L.Text("Cancel"), IsCancel = true };
        buttons.Children.Add(cancel);

        bool hasOptionalActions = plan.HasAvailableRecommended || plan.DisabledRecommended.Count > 0;
        bool hasBlocking = plan.HasBlockingRequired;
        string blockingTip = plan.HasVersionUnavailableRequired
            ? L.Text("One or more required mods do not have a compatible version in your configured repositories.")
            : L.Text("One or more required mods are unavailable in your configured repositories.");

        if (!resolveOnly)
        {
            var modOnly = new Button { Content = L.Text("Install mod only") };
            if (plan.HasRequiredActions || hasBlocking)
            {
                modOnly.IsEnabled = false;
                modOnly.ToolTip = hasBlocking
                    ? blockingTip
                    : L.Text("Install, update, or enable required dependencies first, or choose Install mod + required.");
                ToolTipService.SetShowOnDisabled(modOnly, true);
            }
            else if (!hasOptionalActions)
            {
                modOnly.SetResourceReference(StyleProperty, "Shell.PrimaryButton");
            }
            modOnly.Click += (_, _) =>
            {
                IncludeRequired = false;
                IncludeOptional = false;
                DialogResult = true;
            };
            buttons.Children.Add(modOnly);
        }

        if (plan.HasRequiredActions)
        {
            var installRequired = new Button
            {
                Content = resolveOnly
                    ? L.Text("Resolve required ({0})", plan.ActionableRequired.Count)
                    : L.Text("Install mod + required ({0})", 1 + plan.ActionableRequired.Count),
            };
            if (hasBlocking)
            {
                installRequired.IsEnabled = false;
                installRequired.ToolTip = blockingTip;
                ToolTipService.SetShowOnDisabled(installRequired, true);
            }
            else if (!hasOptionalActions)
            {
                installRequired.SetResourceReference(StyleProperty, "Shell.PrimaryButton");
            }
            installRequired.Click += (_, _) =>
            {
                IncludeRequired = true;
                IncludeOptional = false;
                DialogResult = true;
            };
            buttons.Children.Add(installRequired);
        }

        if (hasOptionalActions)
        {
            _installAllButton = new Button();
            if (!hasBlocking)
                _installAllButton.SetResourceReference(StyleProperty, "Shell.PrimaryButton");
            else
            {
                _installAllButton.ToolTip = blockingTip;
                ToolTipService.SetShowOnDisabled(_installAllButton, true);
            }
            _installAllButton.Click += (_, _) =>
            {
                IncludeRequired = true;
                IncludeOptional = true;
                DialogResult = true;
            };
            UpdateInstallAllButton();
            buttons.Children.Add(_installAllButton);
        }
        else if (resolveOnly && !plan.HasRequiredActions && (plan.HasActiveConflicts || plan.HasActiveOverlaps))
        {
            var confirm = new Button { Content = plan.HasActiveConflicts ? L.Text("Apply") : L.Text("OK") };
            confirm.SetResourceReference(StyleProperty, "Shell.PrimaryButton");
            confirm.Click += (_, _) =>
            {
                IncludeRequired = false;
                IncludeOptional = false;
                DialogResult = true;
            };
            buttons.Children.Add(confirm);
        }

        footer.Child = buttons;

        var layout = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        Content = layout;
        Loaded += (_, _) => KeepOnScreen();
    }

    void UpdateInstallAllButton()
    {
        if (_installAllButton is null) return;
        int optionalCount = _optionalBoxes.Count(x => x.CheckBox.IsChecked == true);
        int baseCount = (_resolveOnly ? 0 : 1) + _plan.ActionableRequired.Count;
        int total = baseCount + optionalCount;
        _installAllButton.Content = _resolveOnly
            ? L.Text("Apply all ({0})", total)
            : L.Text("Install all ({0})", total);
        _installAllButton.IsEnabled = optionalCount > 0 && !_plan.HasBlockingRequired;
    }

    UIElement RequiredRow(ResolvedModDependency dep, IReadOnlyDictionary<string, BrowseItem> catalogItems)
    {
        var row = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        string displayVersion = VersionLabel(dep, catalogItems);
        if (dep.Status == ModRelationStatus.Installed && !dep.IsBuilt)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new PackIcon { Kind = PackIconKind.AlertOutline, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            icon.SetResourceReference(PackIcon.ForegroundProperty, "Shell.Warning");
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = dep.Title + displayVersion, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Not built"), "Shell.Warning"));
            row.Children.Add(line);
        }
        else if (dep.Status == ModRelationStatus.Installed && dep.IsEnabled)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new PackIcon { Kind = PackIconKind.CheckCircleOutline, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            icon.SetResourceReference(PackIcon.ForegroundProperty, "Shell.Good");
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = dep.Title + displayVersion, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Installed"), "Shell.Good"));
            row.Children.Add(line);
        }
        else if (dep.Status == ModRelationStatus.Installed)
        {
            if (_plan.TargetIsDisabledUpdate)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal };
                var icon = new PackIcon { Kind = PackIconKind.CheckCircleOutline, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                icon.SetResourceReference(PackIcon.ForegroundProperty, "Shell.TextSecondary");
                line.Children.Add(icon);
                line.Children.Add(new TextBlock { Text = dep.Title + displayVersion, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(StatusBadge(L.Text("Installed (disabled)"), "Shell.TextSecondary"));
                row.Children.Add(line);
            }
            else
            {
                row.Children.Add(new CheckBox
                {
                    IsChecked = true,
                    IsEnabled = false,
                    Margin = new Thickness(0, 0, 0, 2),
                    Content = TitleWithBadge(dep.Title + displayVersion, L.Text("Disabled · will enable"), "Shell.Warning"),
                });
            }
        }
        else if (dep.Status == ModRelationStatus.UpdateAvailable)
        {
            string badge = !dep.IsEnabled && !_plan.TargetIsDisabledUpdate
                ? L.Text("Update + enable")
                : L.Text("Update required");
            row.Children.Add(new CheckBox
            {
                IsChecked = true,
                IsEnabled = false,
                Margin = new Thickness(0, 0, 0, 2),
                Content = TitleWithBadge(dep.Title + displayVersion, badge, "Shell.Warning"),
            });
        }
        else if (dep.Status == ModRelationStatus.Available)
        {
            row.Children.Add(new CheckBox
            {
                IsChecked = true,
                IsEnabled = false,
                Margin = new Thickness(0, 0, 0, 2),
                Content = TitleWithBadge(dep.Title + displayVersion, L.Text("Missing"), "Shell.Warning"),
            });
        }
        else if (dep.Status == ModRelationStatus.VersionUnavailable)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new PackIcon { Kind = PackIconKind.AlertOctagon, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            icon.SetResourceReference(PackIcon.ForegroundProperty, "Shell.Error");
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = dep.Title + displayVersion, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Version unavailable"), "Shell.Error"));
            row.Children.Add(line);
            row.Children.Add(MutedNote(VersionProblemText(dep)));
        }
        else
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new PackIcon { Kind = PackIconKind.AlertCircleOutline, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            icon.SetResourceReference(PackIcon.ForegroundProperty, "Shell.Error");
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = dep.Title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Unavailable"), "Shell.Error"));
            row.Children.Add(line);
        }

        if (dep.RequiredVersion.Length > 0 && dep.Status != ModRelationStatus.VersionUnavailable)
            row.Children.Add(MutedNote(L.Text("Requires {0}", dep.RequiredVersion)));
        if (dep.Reason.Length > 0)
            row.Children.Add(MutedNote(dep.Reason));
        return row;
    }

    UIElement RecommendedRow(ResolvedModDependency rec, IReadOnlyDictionary<string, BrowseItem> catalogItems)
    {
        var row = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        string displayVersion = VersionLabel(rec, catalogItems);
        bool blocked = _blockedRecommendedIds?.Contains(rec.Id) == true;
        if (rec.Status == ModRelationStatus.Installed && rec.IsEnabled)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new PackIcon { Kind = PackIconKind.CheckCircleOutline, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            icon.SetResourceReference(PackIcon.ForegroundProperty, "Shell.Good");
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = rec.Title + displayVersion, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Installed"), "Shell.Good"));
            row.Children.Add(line);
        }
        else if (rec.Status == ModRelationStatus.Installed && rec.IsBuilt)
        {
            var check = new CheckBox
            {
                IsChecked = false,
                IsEnabled = !blocked,
                Margin = new Thickness(0, 0, 0, 2),
                Content = TitleWithBadge(rec.Title + displayVersion, L.Text("Disabled"), "Shell.TextSecondary"),
            };
            if (blocked)
            {
                check.ToolTip = L.Text("One or more required dependencies for this optional mod are unavailable.");
                ToolTipService.SetShowOnDisabled(check, true);
            }
            check.Checked += (_, _) => UpdateInstallAllButton();
            check.Unchecked += (_, _) => UpdateInstallAllButton();
            _optionalBoxes.Add((rec.Id, check));
            row.Children.Add(check);
        }
        else if (rec.Status is ModRelationStatus.Available or ModRelationStatus.UpdateAvailable)
        {
            var label = rec.Status == ModRelationStatus.UpdateAvailable
                ? TitleWithBadge(rec.Title + displayVersion, L.Text("Update available"), "Shell.Good")
                : (object)new TextBlock { Text = rec.Title + displayVersion, FontWeight = FontWeights.SemiBold };
            var check = new CheckBox
            {
                IsChecked = !blocked,
                IsEnabled = !blocked,
                Margin = new Thickness(0, 0, 0, 2),
                Content = label,
            };
            if (blocked)
            {
                check.ToolTip = L.Text("One or more required dependencies for this optional mod are unavailable.");
                ToolTipService.SetShowOnDisabled(check, true);
            }
            check.Checked += (_, _) => UpdateInstallAllButton();
            check.Unchecked += (_, _) => UpdateInstallAllButton();
            _optionalBoxes.Add((rec.Id, check));
            row.Children.Add(check);
        }
        else if (rec.Status == ModRelationStatus.VersionUnavailable)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new TextBlock { Text = rec.Title + displayVersion, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Version unavailable"), "Shell.TextSecondary"));
            row.Children.Add(line);
            row.Children.Add(MutedNote(VersionProblemText(rec)));
        }
        else
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new TextBlock { Text = rec.Title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(StatusBadge(L.Text("Unavailable"), "Shell.TextSecondary"));
            row.Children.Add(line);
        }

        if (rec.RequiredVersion.Length > 0 && rec.Status != ModRelationStatus.VersionUnavailable)
            row.Children.Add(MutedNote(L.Text("Requires {0}", rec.RequiredVersion)));
        if (rec.Reason.Length > 0)
            row.Children.Add(MutedNote(rec.Reason));
        return row;
    }

    static string VersionLabel(ResolvedModDependency dep, IReadOnlyDictionary<string, BrowseItem> catalogItems)
    {
        if (dep.Status == ModRelationStatus.UpdateAvailable && dep.InstalledVersion.Length > 0 && dep.TargetVersion.Length > 0)
            return $" ({dep.InstalledVersion} → {dep.TargetVersion})";
        if (dep.Status == ModRelationStatus.Installed && dep.InstalledVersion.Length > 0)
            return $" ({dep.InstalledVersion})";
        if (dep.TargetVersion.Length > 0)
            return $" ({dep.TargetVersion})";
        if (catalogItems.TryGetValue(dep.Id, out var item) && item.Latest.Length > 0)
            return $" ({item.Latest})";
        return "";
    }

    static string VersionProblemText(ResolvedModDependency dep)
    {
        if (dep.InstalledVersion.Length > 0 && dep.LatestAvailableVersion.Length > 0)
            return L.Text("Requires {0}; installed {1}, latest available {2}.", dep.RequiredVersion, dep.InstalledVersion, dep.LatestAvailableVersion);
        if (dep.InstalledVersion.Length > 0)
            return L.Text("Requires {0}; installed {1}.", dep.RequiredVersion, dep.InstalledVersion);
        if (dep.LatestAvailableVersion.Length > 0)
            return L.Text("Requires {0}; latest available {1}.", dep.RequiredVersion, dep.LatestAvailableVersion);
        return L.Text("Requires {0}.", dep.RequiredVersion);
    }

    static UIElement TitleWithBadge(string title, string badgeText, string brushKey)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(StatusBadge(badgeText, brushKey));
        return panel;
    }

    static Border StatusBadge(string text, string brushKey)
    {
        var label = new TextBlock { Text = text, FontSize = ThemeResources.Font(11) };
        label.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Shell.Banner");
        badge.SetResourceReference(Border.BorderBrushProperty, brushKey);
        return badge;
    }

    static StackPanel AlertHeader(PackIconKind kind, string brushKey, string title)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var icon = new PackIcon { Kind = kind, Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        icon.SetResourceReference(PackIcon.ForegroundProperty, brushKey);
        var text = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = ThemeResources.Font(13.5), VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        header.Children.Add(icon);
        header.Children.Add(text);
        return header;
    }

    static UIElement RelationLine(string title, string badge, string reason, string brushKey)
    {
        var panel = new StackPanel { Margin = new Thickness(26, 4, 0, 0) };
        panel.Children.Add(TitleWithBadge(title, badge, brushKey));
        if (reason.Length > 0)
        {
            var note = new TextBlock { Text = reason, FontSize = ThemeResources.Font(12), Margin = new Thickness(0, 2, 0, 0) };
            note.SetResourceReference(TextBlock.ForegroundProperty, "Shell.TextSecondary");
            panel.Children.Add(note);
        }
        return panel;
    }

    static TextBlock MutedNote(string text)
    {
        var note = new TextBlock { Text = text, FontSize = ThemeResources.Font(12), Margin = new Thickness(24, 2, 0, 0) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Shell.TextSecondary");
        return note;
    }

    static Border AlertCard(string brushKey, UIElement content)
    {
        var tint = new Border { CornerRadius = new CornerRadius(6), Opacity = 0.10 };
        tint.SetResourceReference(Border.BackgroundProperty, brushKey);
        var padded = new Border { Padding = new Thickness(12, 10, 12, 10), Child = content };
        var grid = new Grid();
        grid.Children.Add(tint);
        grid.Children.Add(padded);
        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 12),
            Child = grid,
        };
        card.SetResourceReference(Border.BorderBrushProperty, brushKey);
        return card;
    }

    static Border SectionCard(string title)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = ThemeResources.Font(14), Margin = new Thickness(0, 0, 0, 4) });
        var card = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 12),
            Child = stack,
        };
        card.SetResourceReference(Border.BackgroundProperty, "Shell.Panel");
        card.SetResourceReference(Border.BorderBrushProperty, "Shell.Border");
        return card;
    }
}
