using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using MaterialDesignThemes.Wpf;

namespace Waypoint;

/// <summary>A gem in the list: its catalog entry, the row text, and the colour of its gem.</summary>
sealed record GemRow(CraftGem Gem, string Name, string Detail, Brush Brush);

/// <summary>A list filter of the gem kind combo box.</summary>
sealed record GemFilter(string Filter, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A saved gem on the left.</summary>
sealed record GemSavedRow(CraftedItem Item, string Name, string Detail, Brush Brush);

/// <summary>
/// The gem crafter (Tools section): any gem LocalExile knows, at any level up to its corrupted maximum, at quality up to 23%,
/// with the corrupted and mirrored states and an imbued support on a skill gem. Save keeps it in Waypoint's saved-gems file;
/// Give item hands it to the Waypoint Tools mod in the running Gateway.
/// </summary>
public partial class GemCrafterWindow : FormWindow
{
    readonly Shared _shared;
    CrafterCatalog? _catalog;
    CraftGem? _gem;
    CraftedItem _item = new();
    List<CraftedItem> _saved;
    // What was wrong with the saved list when it was read, shown once the window is up.
    readonly string? _loadProblem;
    bool _updating;

    internal GemCrafterWindow(Shared shared)
    {
        _shared = shared;
        Standalone = true;
        _updating = true;
        _saved = CraftedItems.Load(CraftedItems.GemFile, out _loadProblem);
        InitializeComponent();
        _updating = false;
        ShowLanguage();
        ShowSaved();
        MinWidth = Math.Min(MinWidth, SystemParameters.WorkArea.Width);
        MinHeight = Math.Min(MinHeight, SystemParameters.WorkArea.Height);
        Loaded += (_, _) => KeepOnScreen();
        // The saved-list notice is shown once the catalog has loaded, not beside it (two things at once on the window's first show).
        Loaded += async (_, _) =>
        {
            if (_started) return;
            _started = true;
            await LoadCatalog();
            if (!_closed && _loadProblem is { } loadProblem) Dialog.Tell(this, DialogKind.Warning, L.Text("Saved list"), loadProblem);
        };
        L.Current.PropertyChanged += LanguageChanged;
        Theme.Changed += ThemeChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            L.Current.PropertyChanged -= LanguageChanged;
            Theme.Changed -= ThemeChanged;
        };
    }

    void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (_closed) return;
        _nameOrder = null;
        ShowLanguage();
        ShowGems();
        ShowImbues();
        ShowItem();
        ShowSaved();
    });

    void ThemeChanged() => Dispatcher.BeginInvoke(() => { if (_closed) return; ShowGems(); ShowImbues(); ShowItem(); ShowSaved(); });

    void ShowLanguage() => ShowGemKinds();

    // --- Loading ---

    async Task LoadCatalog()
    {
        Loading.Visibility = Visibility.Visible;
        Loading.Text = L.Text("Reading the item data from the Gateway …");
        Status(L.Text("Reading the item data from the Gateway …"));
        try
        {
            _catalog = await CrafterCatalog.LoadAsync();
            if (_closed) return;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException
            or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or KeyNotFoundException)
        {
            if (_closed) return;
            Loading.Text = L.Text("The item data could not be read: {0}", e.Message);
            Status(Loading.Text, error: true);
            return;
        }
        Loading.Visibility = Visibility.Collapsed;
        ShowGems();
        ShowImbues();
        ShowItem();
        ShowSaved();
        if (_catalog.Gems.Count == 0)
            Status(L.Text("This Gateway does not list gems yet: update LocalExile and build the Gateway again."), error: true);
        else
            Status(L.Text("{0} gems. Choose one, set its level and quality, then save it or give it to the character in game.", _catalog.Gems.Count));
        // The saved gems first, unless the player already chose a gem, a page, a kind or a search while the catalog was loading.
        if (_saved.Count > 0 && _gem is null && GemsPage.IsChecked == true && GemKind.SelectedIndex <= 0 && GemSearch.Text.Length == 0) SavedPage.IsChecked = true;
    }

    // --- Pages ---

    void PageChanged(object sender, RoutedEventArgs e)
    {
        if (GemsView is null) return;
        GemsView.Visibility = GemsPage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ImbueView.Visibility = ImbuePage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SavedView.Visibility = SavedPage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (ImbuePage.IsChecked == true) ShowImbues();
    }

    // --- Gems ---

    void ShowGemKinds()
    {
        var previous = GemKind.SelectedItem as GemFilter;
        var filters = new List<GemFilter>
        {
            new("all", L.Text("All gems")), new("skill", L.Text("Skill gems")), new("support", L.Text("Support gems")),
            new("transfigured", L.Text("Transfigured")), new("vaal", L.Text("Vaal")), new("awakened", L.Text("Awakened")),
            new("exceptional", L.Text("Exceptional")), new("trarthan", L.Text("Trarthan gems")),
        };
        _updating = true;
        GemKind.ItemsSource = filters;
        GemKind.SelectedItem = filters.FirstOrDefault(f => f.Filter == previous?.Filter) ?? filters[0];
        _updating = false;
    }

    void GemKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating) ShowGems();
    }

    void GemSearchChanged(object sender, TextChangedEventArgs e) { if (!_updating) ShowGems(); }

    string GemName(CraftGem gem) => gem.Name;

    string GemDetail(CraftGem gem) => $"{KindLabel(gem)} · {L.Text("Level {0}", gem.MaxLevel)}";

    /// <summary>The gem list, filled for the kind and the search. It is filled again only when they change, since filling it
    /// again would scroll it back to the top.</summary>
    void ShowGems()
    {
        if (_catalog is null) { GemList.ItemsSource = null; return; }
        string filter = (GemKind.SelectedItem as GemFilter)?.Filter ?? "all";
        string search = GemSearch.Text.Trim();
        var rows = _catalog.Gems
            .Where(g => GemCrafting.Matches(g, filter, search, GemName(g)))
            .OrderBy(g => CrafterSearch.Rank(search, GemName(g), g.Name))
            .ThenBy(g => g.Name, NameOrder)
            .ThenBy(g => g.Variant)
            .Select(g => new GemRow(g, GemName(g), GemDetail(g), GameColour(g.Colour)))
            .ToList();
        _updating = true;
        GemList.ItemsSource = rows;
        GemList.SelectedItem = _gem is null ? null : rows.FirstOrDefault(r => r.Gem.Id == _gem.Id && r.Gem.Variant == _gem.Variant);
        _updating = false;
    }

    string KindLabel(CraftGem gem) => gem.Kind switch
    {
        "ordinary" when GemCrafting.IsTrarthan(gem) => L.Text("Trarthan gem"),
        "ordinary" => gem.Support ? L.Text("Support gem") : L.Text("Skill gem"),
        "transfigured" => L.Text("Transfigured gem"),
        "vaal" => L.Text("Vaal gem"),
        "awakened" => L.Text("Awakened gem"),
        "exceptional" => L.Text("Exceptional gem"),
        "trarthan" => L.Text("Trarthan gem"),
        _ => gem.Kind,
    };

    void GemChosen(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || GemList.SelectedItem is not GemRow row) return;
        if (_gem is { } current && current.Id == row.Gem.Id && current.Variant == row.Gem.Variant) return;
        OpenGem(row.Gem, null);
    }

    /// <summary>A new gem starts at its maximum level and quality 20, uncorrupted (a Vaal gem corrupted). A saved one comes back as it was saved.</summary>
    void OpenGem(CraftGem gem, CraftedItem? saved)
    {
        _gem = gem;
        if (saved is null)
        {
            _item = new CraftedItem
            {
                Base = gem.Id,
                Rarity = "normal",
                Quality = GemCrafting.Quality,
                Gem = new CraftedGem { Level = gem.MaxLevel, Variant = gem.Variant },
            };
            GemCrafting.Fit(gem, _item);
        }
        else
        {
            _item = saved.Copy();
            GemCrafting.Fit(gem, _item);
        }
        SelectGemRow();
        ShowImbues();
        ShowItem();
    }

    /// <summary>Selects the open gem in the list as it is: filling the list again would scroll it back to the top.</summary>
    void SelectGemRow()
    {
        _updating = true;
        GemList.SelectedItem = (GemList.ItemsSource as IEnumerable<GemRow>)?.FirstOrDefault(r => r.Gem.Id == _gem?.Id && r.Gem.Variant == _gem?.Variant);
        _updating = false;
    }

    // --- Imbued supports ---

    void ShowImbues()
    {
        if (_catalog is null) { ImbueList.ItemsSource = null; return; }
        ImbueHint.Text = _gem is { Support: true }
            ? L.Text("Only skill gems can be imbued: choose a skill gem on the left to add a support.")
            : !_catalog.Gems.Any(g => g.Imbues && g.Support) ? L.Text("This Gateway lists no imbued supports: update LocalExile to imbue a gem.")
            : L.Text("A skill gem can have one imbued support. It counts as a level 1 support for this gem, for every skill linked to it in the same item and for a skill the item grants, and does nothing if it cannot support the skill.");
        string search = ImbueSearch.Text.Trim();
        var rows = _gem is { Support: true } ? []
            : _catalog.Gems.Where(g => g.Imbues && g.Support && GemCrafting.Matches(g, "all", search, GemName(g)))
                .OrderBy(g => CrafterSearch.Rank(search, GemName(g), g.Name))
                .ThenBy(g => g.Name, NameOrder)
                .Select(g => new GemRow(g, GemName(g), GemDetail(g), GameColour(g.Colour)))
                .ToList();
        // The chosen support stays chosen when the list is built again (a language or theme change, a search).
        // By id and variant: two variants of one support are two rows.
        var chosen = (ImbueList.SelectedItem as GemRow)?.Gem is { } was ? (was.Id, was.Variant) : ((string, int)?)null;
        ImbueList.ItemsSource = rows;
        if (chosen is { } key) ImbueList.SelectedItem = rows.FirstOrDefault(r => (r.Gem.Id, r.Gem.Variant) == key);
    }

    void ImbueSearchChanged(object sender, TextChangedEventArgs e) { if (!_updating) ShowImbues(); }

    void AddImbueClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is GemRow row) AddImbue(row.Gem);
    }

    void ImbueDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only on an item: a double-click on the empty area must not add the one selected before.
        // The support of the row that was clicked, not the one selected before.
        if (!ClickedButton.Is(e.OriginalSource) && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(ImbueList, source) is ListBoxItem { DataContext: GemRow row }) AddImbue(row.Gem);
    }

    void ImbueKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ImbueList.SelectedItem is GemRow row) { AddImbue(row.Gem); e.Handled = true; }
    }

    void AddImbue(CraftGem support)
    {
        if (_gem is null) { Status(L.Text("Choose a gem on the left")); return; }
        if (_gem.Support || _item.Gem is null || !support.Support || !support.Imbues) return;
        _item.Gem.Imbued = support.Id;
        ShowItem();
        Status(L.Text("Imbued {0} on {1}", support.Name, _gem.Name));
    }

    void RemoveImbueClicked(object sender, RoutedEventArgs e)
    {
        if (_item.Gem is null) return;
        _item.Gem.Imbued = null;
        ShowItem();
    }

    bool _giving;
    StringComparer? _nameOrder;

    /// <summary>The gem names in the interface language's order; made once per language, not per keystroke.</summary>
    StringComparer NameOrder => _nameOrder ??= StringComparer.Create(L.Current.Culture, true);
    bool _closed;
    bool _started;

    /// <summary>Drops an imbued support the catalog does not list as imbuable: it would not show, yet would be sent.</summary>
    void DropStaleImbue()
    {
        // A blank id (a hand-edited file) is no imbued support: it goes without a notice.
        if (_item.Gem is { Imbued: not null } blank && string.IsNullOrWhiteSpace(blank.Imbued)) blank.Imbued = null;
        if (_catalog is not null && _item.Gem?.Imbued is { } id && !_catalog.Gems.Any(g => g.Id == id && g.Imbues && g.Support))
        {
            _item.Gem.Imbued = null;
            Status(L.Text("The imbued support is not offered by this Gateway: it was removed from the item."));
        }
    }

    CraftGem? ImbuedGem() => _item.Gem?.Imbued is { } id && _catalog is not null ? _catalog.Gems.FirstOrDefault(g => g.Id == id && g.Imbues && g.Support) : null;

    // --- Editing ---

    void LevelChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating || _gem is null || _item.Gem is null) return;
        _item.Gem.Level = (int)Math.Round(LevelSlider.Value);
        GemCrafting.Fit(_gem, _item);
        ShowItem();
    }

    void QualityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating || _gem is null) return;
        _item.Quality = (int)Math.Round(QualitySlider.Value);
        GemCrafting.Fit(_gem, _item);
        ShowItem();
    }

    void LevelTyped(object sender, RoutedEventArgs e)
    {
        double before = LevelSlider.Value;
        if (int.TryParse(LevelBox.Text, out int level)) LevelSlider.Value = Math.Clamp(level, (int)LevelSlider.Minimum, (int)LevelSlider.Maximum);
        // A moved slider shows the item itself (LevelChanged); the box is written back from the item otherwise.
        if (LevelSlider.Value == before || _gem is null) ShowItem();
    }

    void QualityTyped(object sender, RoutedEventArgs e)
    {
        double before = QualitySlider.Value;
        if (int.TryParse(QualityBox.Text, out int quality)) QualitySlider.Value = Math.Clamp(quality, 0, (int)QualitySlider.Maximum);
        // A moved slider shows the item itself (QualityChanged); the box is written back from the item otherwise.
        if (QualitySlider.Value == before || _gem is null) ShowItem();
    }

    void NumberKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender == LevelBox) LevelTyped(sender, e); else QualityTyped(sender, e);
        e.Handled = true;
    }

    void CorruptedClicked(object sender, RoutedEventArgs e)
    {
        if (_updating || _gem is null) return;
        if (CorruptedCheck.IsChecked == true) { if (!GemCrafting.IsCorrupted(_item)) _item.States.Add("corrupted"); }
        else GemCrafting.Uncorrupt(_gem, _item);
        ShowItem();
    }

    void MirroredClicked(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        if (MirroredCheck.IsChecked == true) { if (!GemCrafting.HasState(_item, "mirrored")) _item.States.Add("mirrored"); }
        else _item.States.RemoveAll(s => string.Equals(s, "mirrored", StringComparison.OrdinalIgnoreCase));
        ShowItem();
    }

    void LabelChanged(object sender, TextChangedEventArgs e)
    {
        if (!_updating) _item.Label = LabelBox.Text;
    }

    // --- The item ---

    void ShowItem()
    {
        _updating = true;
        try
        {
            DropStaleImbue();
            bool has = _gem is not null && _catalog is not null && _item.Gem is not null;
            Editor.IsEnabled = has;
            SaveButton.IsEnabled = CopyButton.IsEnabled = has;
            GiveButton.IsEnabled = has && !_giving;
            if (!has || _gem is null)
            {
                GemTitle.Text = L.Text("Choose a gem on the left");
                GemSummary.Text = "";
                GemIcon.Foreground = Theme.Brush("Shell.Accent");
            }
            else
            {
                GemTitle.Text = _gem.Name;
                GemSummary.Text = KindLabel(_gem);
                GemIcon.Foreground = GameColour(_gem.Colour);
            }
            int level = _item.Gem?.Level ?? 1;
            int max = _gem?.CorruptedLevel ?? 21;
            LevelSlider.Maximum = max;
            LevelSlider.Value = level;
            LevelBox.Text = level.ToString();
            QualitySlider.Value = _item.Quality;
            QualityBox.Text = _item.Quality.ToString();
            LevelSlider.IsEnabled = LevelBox.IsEnabled = has;
            QualitySlider.IsEnabled = QualityBox.IsEnabled = has;
            LimitNote.Text = _gem is null ? ""
                : _gem.CorruptedLevel > _gem.MaxLevel ? L.Text("Level {0} and quality above {1}% only exist on corrupted gems", _gem.MaxLevel + 1, GemCrafting.Quality)
                : L.Text("Quality above {0}% only exists on corrupted gems", GemCrafting.Quality);
            CorruptedCheck.IsChecked = GemCrafting.IsCorrupted(_item);
            CorruptedCheck.IsEnabled = has && _gem is not null && !GemCrafting.AlwaysCorrupted(_gem);
            MirroredCheck.IsChecked = GemCrafting.HasState(_item, "mirrored");
            MirroredCheck.IsEnabled = has;
            bool skill = _gem is { Support: false };
            ImbuedPanel.Visibility = ImbuedHeading.Visibility = skill ? Visibility.Visible : Visibility.Collapsed;
            var imbued = ImbuedGem();
            if (imbued is { } support) ImbuedText.Text = L.Text("{0} (imbued)", support.Name);
            else ImbuedText.Text = L.Text("None: add one on the left under Imbued support");
            RemoveImbueButton.Visibility = imbued is null ? Visibility.Collapsed : Visibility.Visible;
            LabelBox.Text = _item.Label;
        }
        finally { _updating = false; }
        ShowPreview();
    }

    // --- The preview ---

    static readonly Dictionary<(string Colour, Color Background, Color Text), Brush> GameColours = [];

    /// <summary>The gem colour's brush, made readable on the theme's background; kept per colour and theme.</summary>
    static Brush GameColour(string colour)
    {
        var background = Theme.Brush("Shell.Background") is SolidColorBrush b ? b.Color : Colors.White;
        var text = Theme.Brush("Shell.Text") is SolidColorBrush t ? t.Color : Colors.White;
        // Only the colours with a fixed shade are told apart; the others take the text colour, so the cache holds one per theme.
        bool fixedShade = colour is "red" or "green" or "blue" or "white";
        var key = (fixedShade ? colour : "", background, fixedShade ? default : text);
        if (GameColours.TryGetValue(key, out var known)) return known;
        Color color = colour switch
        {
            "red" => Color.FromRgb(0xE0, 0x5A, 0x4F),
            "green" => Color.FromRgb(0x5F, 0xBF, 0x5F),
            "blue" => Color.FromRgb(0x5F, 0x8F, 0xE0),
            "white" => Color.FromRgb(0xD8, 0xD8, 0xD8),
            _ => text,
        };
        var brush = new SolidColorBrush(ThemePalette.Ensure(color, [background], 4.5));
        brush.Freeze();
        return GameColours[key] = brush;
    }

    static Brush Tint(Brush brush, byte alpha)
    {
        var tint = new SolidColorBrush(brush is SolidColorBrush solid ? solid.Color : Colors.Gray) { Opacity = alpha / 255d };
        tint.Freeze();
        return tint;
    }

    void ShowPreview()
    {
        PreviewTitle.Children.Clear();
        PreviewBody.Children.Clear();
        if (_gem is null || _catalog is null || _item.Gem is null)
        {
            PreviewHeader.Background = Brushes.Transparent;
            PreviewCard.BorderBrush = Theme.Brush("Shell.Border");
            PreviewBody.Children.Add(new TextBlock { Text = L.Text("The gem shows here as you make it."), Foreground = Theme.Brush("Shell.TextSecondary"), TextWrapping = TextWrapping.Wrap });
            return;
        }
        var rarity = GameColour(_gem.Colour);
        PreviewCard.BorderBrush = Tint(rarity, 160);
        PreviewHeader.Background = Tint(rarity, 40);
        TextBlock Title(string text) => new() { Text = text, Foreground = rarity, FontSize = 16, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        PreviewTitle.Children.Add(Title(GemName(_gem)));
        PreviewTitle.Children.Add(Title(KindLabel(_gem)));

        void Line(string text, Brush? brush = null) => PreviewBody.Children.Add(new TextBlock
        {
            Text = text, Foreground = brush ?? Theme.Brush("Shell.TextSecondary"), FontSize = 13, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 1, 0, 1),
        });
        void Separator()
        {
            if (PreviewBody.Children.Count == 0 || PreviewBody.Children[^1] is Rectangle) return;
            PreviewBody.Children.Add(new Rectangle { Height = 1, Margin = new Thickness(24, 6, 24, 6), Fill = Tint(rarity, 120) });
        }

        int level = _item.Gem.Level;
        Line(level >= _gem.MaxLevel ? L.Text("Level: {0} (Max)", level) : L.Text("Level: {0}", level), Theme.Brush("Shell.Text"));
        if (_item.Quality > 0) Line(L.Text("Quality: +{0}%", _item.Quality), Theme.Brush("Shell.Text"));
        Separator();
        var requirements = Requirements(_gem, level);
        if (requirements.Count > 0) Line(L.Text("Requires {0}", string.Join(", ", requirements)));
        if (ImbuedGem() is { } support) Line(L.Text("Imbued support: {0}", support.Name));

        var marks = new List<(string, Brush)>();
        if (GemCrafting.HasState(_item, "mirrored")) marks.Add((L.Text("Mirrored"), Theme.Brush("Shell.Text")));
        if (GemCrafting.IsCorrupted(_item)) marks.Add((L.Text("Corrupted"), GameColour("red")));
        if (marks.Count > 0)
        {
            Separator();
            foreach (var (text, brush) in marks) Line(text, brush);
        }
    }

    /// <summary>The requirements at a level: "Level n" and each nonzero attribute, as the game words them.</summary>
    List<string> Requirements(CraftGem gem, int level)
    {
        if (gem.Requirements.Count == 0) return [];
        string[] names = [L.Text("Level"), L.Text("Str"), L.Text("Dex"), L.Text("Int")];
        var at = gem.Requirements[Math.Clamp(level - 1, 0, gem.Requirements.Count - 1)].Take(names.Length).ToArray();
        return at.Select((value, i) => value > 0 ? $"{names[i]} {value}" : null).OfType<string>().ToList();
    }

    // --- Saving and giving ---

    void ShowSaved()
    {
        string search = SavedSearch?.Text.Trim() ?? "";
        var rows = _saved.OrderByDescending(i => i.Saved)
            .Select(i =>
            {
                var gem = _catalog?.Gems.FirstOrDefault(g => g.Id == i.Base && g.Variant == (i.Gem?.Variant ?? 0));
                string gemName = gem?.Name ?? i.Base;
                string name = i.Label.Length > 0 ? i.Label : gemName;
                string detail = string.Join(" · ", new[]
                {
                    gemName, L.Text("Level {0}", i.Gem?.Level ?? 1), i.Quality > 0 ? L.Text("Quality +{0}%", i.Quality) : "",
                    GemCrafting.IsCorrupted(i) ? L.Text("Corrupted") : "", GemCrafting.HasState(i, "mirrored") ? L.Text("Mirrored") : "",
                    string.IsNullOrWhiteSpace(i.Gem?.Imbued) || gem?.Support == true ? "" : L.Text("Imbued"),
                    i.Saved.ToLocalTime().ToString("g", L.Current.Culture),
                }.Where(s => s.Length > 0));
                return new GemSavedRow(i, name, detail, gem is null ? GameColour("") : GameColour(gem.Colour));
            })
            .Where(r => search.Length == 0 || CrafterSearch.Matches(r.Name, search) || CrafterSearch.Matches(r.Detail, search))
            .OrderBy(r => CrafterSearch.Rank(search, r.Name, r.Detail))
            .ToList();
        _updating = true;
        SavedList.ItemsSource = rows;
        SavedList.SelectedItem = rows.FirstOrDefault(r => r.Item.Key == _item.Key);
        _updating = false;
        SavedEmpty.Visibility = _saved.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSavedButtons();
    }

    void ShowSavedButtons()
    {
        DuplicateButton.IsEnabled = SavedList.SelectedItems.Count == 1;
        DeleteButton.IsEnabled = SavedList.SelectedItems.Count > 0;
    }

    void SavedSearchChanged(object sender, TextChangedEventArgs e) { if (!_updating) ShowSaved(); }

    void SavedChosen(object sender, SelectionChangedEventArgs e)
    {
        ShowSavedButtons();
        if (_updating || SavedList.SelectedItems.Count != 1 || SavedList.SelectedItem is not GemSavedRow row || _catalog is null) return;
        var gem = _catalog.Gems.FirstOrDefault(g => g.Id == row.Item.Base && g.Variant == (row.Item.Gem?.Variant ?? 0));
        if (gem is null)
        {
            // A hand-edited entry may name no gem at all.
            Status(string.IsNullOrWhiteSpace(row.Item.Base) ? L.Text("This saved item names no gem.") : L.Text("This Gateway has no gem {0}", row.Item.Base), error: true);
            return;
        }
        OpenGem(gem, row.Item);
    }

    void ResetCrafter(object sender, RoutedEventArgs e)
    {
        var saved = _saved.FirstOrDefault(i => i.Key == _item.Key)?.Copy();
        // The saved copy as the crafter shows it (a hand-edited one may lack its gem or hold levels out of range).
        if (saved is not null && _gem is not null) GemCrafting.Fit(_gem, saved);
        bool unsaved = _gem is not null && (saved is null || saved.Spec() != _item.Spec() || saved.Label != _item.Label);
        if (unsaved && !Dialog.Ask(this, DialogKind.Warning, L.Text("Reset the crafter"),
            L.Text("Start over with an empty gem? The changes to this one are not saved."), L.Text("Reset"), cancelByDefault: true)) return;
        if (_closed) return;
        // The searches and the kind are emptied without a list built for each: the lists are built once below.
        _updating = true;
        GemSearch.Text = ImbueSearch.Text = SavedSearch.Text = "";
        GemKind.SelectedIndex = 0;
        _updating = false;
        SavedList.UnselectAll();
        _gem = null;
        _item = new CraftedItem();
        ShowGems();
        ShowImbues();
        ShowItem();
        GemsPage.IsChecked = true;
        Status(L.Text("The gem crafter is reset: choose a gem."));
    }

    void DuplicateItem(object sender, RoutedEventArgs e)
    {
        if (SavedList.SelectedItem is not GemSavedRow row) return;
        var copy = row.Item.Copy();
        copy.Key = Guid.NewGuid().ToString("N");
        copy.Label = copy.Label.Length > 0 ? L.Text("{0} (copy)", copy.Label) : "";
        copy.Saved = DateTime.UtcNow;
        _saved.Add(copy);
        if (!Persist()) { _saved.Remove(copy); return; }
        ShowSaved();
    }

    void DeleteItem(object sender, RoutedEventArgs e) => Delete([.. SavedList.SelectedItems.OfType<GemSavedRow>()]);

    void DeleteRowClicked(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is GemSavedRow row) Delete([row]);
    }

    void SavedListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || SavedList.SelectedItems.Count == 0) return;
        DeleteItem(sender, e);
        e.Handled = true;
    }

    void Delete(IReadOnlyList<GemSavedRow> rows)
    {
        if (rows.Count == 0) return;
        string question = rows.Count == 1 ? L.Text("Delete {0} from the saved items?", rows[0].Name) : L.Text("Delete {0} saved items?", rows.Count);
        if (!Dialog.Ask(this, DialogKind.Warning, L.Text("Delete saved item"), question, L.Text("Delete"), cancelByDefault: true)) return;
        if (_closed) return;
        var keys = rows.Select(r => r.Item.Key).ToHashSet(StringComparer.Ordinal);
        var selected = SavedList.SelectedItems.OfType<GemSavedRow>().Select(r => r.Item.Key).ToHashSet(StringComparer.Ordinal);
        var before = _saved.ToList();
        _saved.RemoveAll(i => keys.Contains(i.Key));
        if (!Persist())
        {
            _saved = before;
            ShowSaved();
            // The rows that were selected stay selected (a row's own trash button deletes one of them, or one that was not), so the
            // delete can be tried again. ShowSaved selected the item on screen again: the selection is what it was before.
            _updating = true;
            SavedList.SelectedItems.Clear();
            foreach (var row in SavedList.Items.OfType<GemSavedRow>().Where(r => selected.Contains(r.Item.Key))) SavedList.SelectedItems.Add(row);
            _updating = false;
            ShowSavedButtons();
            return;
        }
        if (keys.Contains(_item.Key)) _item.Key = Guid.NewGuid().ToString("N");
        ShowSaved();
        Status(rows.Count == 1 ? L.Text("Deleted {0}", rows[0].Name) : L.Text("Deleted {0} saved items", rows.Count));
    }

    void SaveItem(object sender, RoutedEventArgs e)
    {
        if (_gem is null) return;
        var (label, savedAt) = (_item.Label, _item.Saved);
        _item.Label = LabelBox.Text.Trim();
        _item.Saved = DateTime.UtcNow;
        var before = _saved.ToList();
        int at = _saved.FindIndex(i => i.Key == _item.Key);
        if (at >= 0) _saved[at] = _item.Copy(); else _saved.Add(_item.Copy());
        if (!Persist()) { _saved = before; (_item.Label, _item.Saved) = (label, savedAt); return; }
        ShowSaved();
        Status(L.Text("Saved {0}", _item.Label.Length > 0 ? _item.Label : _gem.Name));
    }

    bool Persist()
    {
        try
        {
            CraftedItems.Save(_saved, CraftedItems.GemFile);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status(L.Text("The saved items could not be written: {0}", e.Message), error: true);
            return false;
        }
    }

    string Command() => "/item_give " + _item.Spec();

    void CopyCommand(object sender, RoutedEventArgs e)
    {
        if (_gem is null) return;
        try
        {
            string command = Command();
            Clipboard.SetText(command);
            if (command.Length > SwitchToSource.ChatBoxLimit)
                Status(L.Text("The command is on the clipboard, but it is {0} characters and the game's chat box takes {1}. Use Give item instead.", command.Length, SwitchToSource.ChatBoxLimit), error: true);
            else Status(L.Text("The command is on the clipboard."));
        }
        catch (System.Runtime.InteropServices.ExternalException ex) { Status(ex.Message, error: true); }
    }

    async void GiveItem(object sender, RoutedEventArgs e)
    {
        if (_gem is null || _giving) return;
        string name = _gem.Name;
        _giving = true;
        GiveButton.IsEnabled = false;
        Status(L.Text("Giving {0} …", name));
        try
        {
            string root = Environment.CurrentDirectory;
            if (!WaypointToolsMod.Loaded(root, "item_give"))
            {
                await OfferWaypointTools(root);
                return;
            }
            var answer = await WaypointToolsMod.GiveItemAsync(root, _item.Spec(), character: null, TimeSpan.FromSeconds(35));
            _shared.Logs.Write($"gem crafter: {WaypointToolsMod.Id} item_give {name}: {answer.Message}", answer.Ok ? Severity.Info : Severity.Error);
            if (_closed) return;
            Status(answer.Message, error: !answer.Ok);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or System.Text.Json.JsonException
            or UnauthorizedAccessException or System.Net.Http.HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            if (!_closed) Status(ex.Message, error: true);
        }
        finally
        {
            _giving = false;
            if (!_closed) GiveButton.IsEnabled = _gem is not null && _catalog is not null && _item.Gem is not null;
        }
    }

    async Task OfferWaypointTools(string root)
    {
        if (WaypointToolsMod.Installed(root))
        {
            Status(L.Text("Give item uses the Waypoint Tools mod, and no running game has it loaded. Play, turn it on in Mods if it is off, enter an area with a character, then give the item again."), error: true);
            return;
        }
        if (!Dialog.Ask(this, DialogKind.Question, L.Text("Install Waypoint Tools?"),
                L.Text("Give item needs the Waypoint Tools mod: it gives the item to the character in game. Install it from the official mods?"),
                L.Text("Install"), L.Text("Not now")))
        {
            if (!_closed) Status(L.Text("Give item needs the Waypoint Tools mod."), error: true);
            return;
        }
        if (_closed) return;
        Status(L.Text("Installing Waypoint Tools …"));
        var browser = _shared.ModBrowser;
        await browser.ReadAsync(ModSource.Official, again: false);
        if (_closed) return;
        // Read again after each reading: what is installed may have changed while the listing was read.
        BrowseItem? Listed()
        {
            var installed = _shared.Workspace.Latest is { } state ? ModCatalog.Read(state) : [];
            return browser.Items(ModSource.Official, installed).FirstOrDefault(i => i.Listing.Id == WaypointToolsMod.Id);
        }
        var item = Listed();
        if (item is null && browser.Error(ModSource.Official) is null)
        {
            await browser.ReadAsync(ModSource.Official, again: true);
            if (_closed) return;
            item = Listed();
        }
        if (item is null)
        {
            Status(browser.Error(ModSource.Official) is { } error
                ? L.Text("The official mods could not be read: {0}", error)
                : L.Text("The official mods do not list Waypoint Tools yet."), error: true);
            return;
        }
        if (item.Trust != ModTrust.Ready || item.Publisher?.Official != true)
        {
            Status(item.SourceStatus, error: true);
            return;
        }
        if (item.NeedsBuild && ModBrowser.CannotInstallSource(_shared.Workspace.Latest) is { } reason) { Status(reason, error: true); return; }
        if (item.Incompatible)
        {
            bool install = Dialog.Ask(this, DialogKind.Warning, item.Title, ModBrowser.IncompatibleQuestion(), L.Text("Install"), L.Text("Cancel"));
            // The window may have been closed while the question was open: nothing is shown or installed then.
            if (_closed) return;
            if (!install)
            {
                Status(L.Text("Give item needs the Waypoint Tools mod."), error: true);
                return;
            }
        }
        var result = await browser.InstallAsync(item);
        if (_closed) return;
        Status(result is null ? L.Text("A workspace operation is in progress.")
            : !result.Ok ? L.Text("Waypoint Tools was not installed: Logs has why.")
            : item.NeedsBuild ? L.Text("Waypoint Tools is installed from source: it is built when the servers start next, or with Build mod in Mods. Then enter an area with a character and give the item again.")
            : L.Text("Waypoint Tools is installed. A running game loads it within a second: enter an area with a character, then give the item again."), error: result is not { Ok: true });
    }

    void Status(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
        StatusText.Foreground = Theme.Brush(error ? "Shell.Error" : "Shell.TextSecondary");
        StatusIcon.Kind = error ? PackIconKind.AlertCircleOutline : PackIconKind.InformationOutline;
        StatusIcon.Foreground = StatusText.Foreground;
    }
}
