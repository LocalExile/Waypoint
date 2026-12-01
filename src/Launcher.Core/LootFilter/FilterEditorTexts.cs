namespace Launcher.Core.LootFilter;

/// <summary>What both loot filter windows say and offer, in the player's language.</summary>
public static class FilterEditorTexts
{
    /// <summary>The drop preview's samples: their id and an English name for L.Text.</summary>
    public static readonly IReadOnlyList<(string Id, string Name)> Presets =
        [("mixed", "Map drop mix"), ("currency", "Currency"), ("valuable", "Valuable currency"), ("uniques", "Uniques"), ("cards", "Divination cards")];

    /// <summary>Before the name of a player's own sound file in the list of sounds.</summary>
    public const string File = "file:";

    public static List<KeyValuePair<string, string>> Colors() => [KeyValuePair.Create("", L.Text("None")), .. FilterLook.Colors.Select(c => KeyValuePair.Create(c, L.Text(c)))];

    public static List<KeyValuePair<string, string>> Shapes() => [.. FilterLook.Shapes.Keys.Select(s => KeyValuePair.Create(s, L.Text(s == "UpsideDownHouse" ? "Upside-down house" : s)))];

    public static List<KeyValuePair<int, string>> Sizes() =>
        [KeyValuePair.Create(0, L.Text("Large")), KeyValuePair.Create(1, L.Text("Medium")), KeyValuePair.Create(2, L.Text("Small"))];

    /// <summary>The game's sounds, then the player's files; <paramref name="own"/> is there even when its file is not.</summary>
    public static List<KeyValuePair<string, string>> Sounds(IReadOnlyList<string> files, string? own) =>
    [
        KeyValuePair.Create("", L.Text("None")), .. FilterSounds.Ids.Select(i => KeyValuePair.Create(i, L.Text("Sound {0}", i))),
        .. (own is null || files.Contains(own) ? files : [.. files, own]).Select(f => KeyValuePair.Create(File + f, f)),
    ];

    /// <summary>An own rule's line in the list: what it does, and its first condition.</summary>
    public static string OwnName(OwnRule rule, int at)
    {
        var lines = rule.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#').ToList();
        return $"{at + 1}. {lines.FirstOrDefault()} {lines.Skip(1).FirstOrDefault(l => l.StartsWith("BaseType", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Class", StringComparison.OrdinalIgnoreCase)) ?? lines.ElementAtOrDefault(1)}";
    }

    /// <summary>What Save to game or a conversion wrote, and what it left out.</summary>
    public static string Written(EditorResult result)
    {
        var parts = new List<string> { L.Text("Saved to {0}.", result.File), L.Text("Choose it in the item filter list of the game options; if it is already chosen, reload it there.") };
        if (result.Disabled > 0) parts.Add(L.Text("{0} rules turned off: this client does not have what they are for.", result.Disabled));
        if (result.Removed.Count > 0) parts.Add(L.Text("Left out, this game does not have them: {0}", Some(result.Removed)));
        if (result.MissingSounds.Count > 0) parts.Add(L.Text("These sound files are not in the game's filter folder, so they stay silent: {0}", Some(result.MissingSounds)));
        if (result.ModProblems.Count > 0) parts.Add(L.Text("A mod's loot filter part was left out: {0}", string.Join(" ", result.ModProblems)));
        return string.Join(" ", parts);
    }

    static string Some(IReadOnlyList<string> names) => string.Join(", ", names.Take(12)) + (names.Count > 12 ? ", …" : "");
}
