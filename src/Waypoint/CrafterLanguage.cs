using System.Diagnostics;
using System.Text.Json;

namespace Waypoint;

/// <summary>Display-only translations for the Gateway's item catalog, with optional overrides imported from the player's client.</summary>
sealed class CrafterLanguage(CrafterCatalog catalog)
{
    readonly Dictionary<(string Kind, string Id), string> _names = [];
    readonly Dictionary<(int List, uint Key), string> _words = [];
    readonly Dictionary<string, StatDescription> _descriptions = new(StringComparer.Ordinal);

    public static CrafterLanguage Load(CrafterCatalog catalog) =>
        Load(catalog, L.Current.Language, SettingsStore.DataDirectory);

    /// <summary>Whether Waypoint ships an embedded item catalog for <paramref name="language"/>.</summary>
    public static bool HasBundledCatalog(string language) =>
        !string.IsNullOrWhiteSpace(language)
        && typeof(CrafterLanguage).Assembly.GetManifestResourceInfo($"Localization/crafter.{language}.jsonl") is not null;

    /// <summary>Where the player's imported item catalog for <paramref name="language"/> is stored.</summary>
    public static string LocalPath(string language, string? dataDirectory = null) =>
        Path.Combine(dataDirectory ?? SettingsStore.DataDirectory, "localization", $"crafter.{language}.jsonl");

    const long MaxImportBytes = 64L * 1024 * 1024;

    /// <summary>Validates a player-generated <c>crafter.&lt;tag&gt;.jsonl</c> file and copies it atomically into Waypoint's
    /// local localization folder. Returns the number of entries read.</summary>
    public static int ImportFile(string sourcePath, string language, string? dataDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(language) || L.Supported(language) is null)
            throw new InvalidDataException(L.Text("Unsupported language for item translations."));
        var info = new FileInfo(sourcePath);
        if (!info.Exists) throw new FileNotFoundException(L.Text("The selected translation file was not found."), sourcePath);
        if (info.Length > MaxImportBytes) throw new InvalidDataException(L.Text("The translation file exceeds Waypoint's 64 MB limit."));
        int count = 0;
        foreach (string line in File.ReadLines(sourcePath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var row = JsonDocument.Parse(line);
            var value = row.RootElement;
            string? kind = value.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
            switch (kind)
            {
                case "word":
                    _ = value.GetProperty("list").GetInt32();
                    _ = value.GetProperty("key").GetUInt32();
                    _ = value.GetProperty("text").GetString();
                    count++;
                    break;
                case "desc":
                    _ = CrafterCatalog.ParseDescription(value);
                    count++;
                    break;
                case "class" or "base" or "mod" or "theme":
                    _ = value.GetProperty("id").GetString();
                    _ = value.GetProperty("name").GetString();
                    count++;
                    break;
                default:
                    throw new InvalidDataException(L.Text("This file is not a Waypoint item translation catalog."));
            }
        }
        if (count == 0) throw new InvalidDataException(L.Text("The translation file contains no entries."));
        string target = LocalPath(language, dataDirectory);
        if (!Path.GetFullPath(sourcePath).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temp = target + ".tmp";
            File.Copy(sourcePath, temp, overwrite: true);
            File.Move(temp, target, overwrite: true);
        }
        return count;
    }

    internal static CrafterLanguage Load(CrafterCatalog catalog, string language, string dataDirectory)
    {
        string path = LocalPath(language, dataDirectory);
        try
        {
            if (File.Exists(path)) return Parse(catalog, File.ReadLines(path).Concat(BundledLines(language)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or ArgumentException)
        {
            Trace.TraceWarning("Could not load item crafter translations from {0}: {1}", path, e.Message);
        }
        return Parse(catalog, BundledLines(language));
    }

    static IEnumerable<string> BundledLines(string language)
    {
        using var stream = typeof(CrafterLanguage).Assembly.GetManifestResourceStream($"Localization/crafter.{language}.jsonl");
        if (stream is null) yield break;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line) yield return line;
    }

    internal static CrafterLanguage Parse(CrafterCatalog catalog, IEnumerable<string> lines)
    {
        var language = new CrafterLanguage(catalog);
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var row = JsonDocument.Parse(line);
            var value = row.RootElement;
            string? kind = value.GetProperty("type").GetString();
            switch (kind)
            {
                case "word":
                    if (value.GetProperty("text").GetString() is { Length: > 0 } word)
                        language._words.TryAdd((value.GetProperty("list").GetInt32(), value.GetProperty("key").GetUInt32()), word);
                    break;
                case "desc":
                    var description = CrafterCatalog.ParseDescription(value);
                    if (description.Stats.Count == 0 || description.Variants.Count == 0) break;
                    // Match the Gateway's grouping of stats, so the localized text reads the same set of values.
                    if (catalog.Description(description.Stats[0]) is not { } original || !original.Stats.SequenceEqual(description.Stats)) break;
                    description = description with { Variants = [.. description.Variants, .. original.Variants] };
                    foreach (string stat in description.Stats) language._descriptions.TryAdd(stat, description);
                    break;
                case "class" or "base" or "mod" or "theme":
                    if (value.GetProperty("id").GetString() is { Length: > 0 } id && value.GetProperty("name").GetString() is { Length: > 0 } name)
                        language._names.TryAdd((kind, id), name);
                    break;
            }
        }
        return language;
    }

    string Name(string kind, string id, string fallback) => _names.GetValueOrDefault((kind, id), fallback);

    public string ClassName(string id) => Name("class", id, catalog.Classes.GetValueOrDefault(id, id));
    public string BaseName(CraftBase item) => Name("base", item.Id, item.Name);
    public string ModName(CraftMod? mod) => mod is null ? "" : Name("mod", mod.Id, mod.Name);
    public string ThemeName(CraftTheme theme) => Name("theme", theme.Name, theme.Name);
    public string WordText(RareWord word) => _words.GetValueOrDefault((word.List, word.Key), word.Text);
    public bool HasDescriptions => _descriptions.Count > 0;

    StatDescription? Description(string stat) => _descriptions.GetValueOrDefault(stat) ?? catalog.Description(stat);

    public IReadOnlyList<string> ThemeLines(CraftTheme theme) =>
        [.. CrafterCatalog.ThemeStats(theme, Description).Select(line => L.Text("Added Small Passive Skills grant: {0}", line))];

    // A list shows every modifier of a kind with its roll ranges at each key typed: those lines are worded once.
    readonly System.Collections.Concurrent.ConcurrentDictionary<CraftMod, IReadOnlyList<string>> _rangeLines = new(ReferenceEqualityComparer.Instance);

    public IReadOnlyList<string> Lines(CraftMod mod, IReadOnlyList<int>? values = null) =>
        values is not null ? ModText.Lines(mod, Description, values, catalog.PassiveName)
            : _rangeLines.GetOrAdd(mod, m => ModText.Lines(m, Description, null, catalog.PassiveName));

    /// <summary>A passive's stat lines, worded as the game words them, without "Allocates".</summary>
    public IReadOnlyList<string> PassiveLines(CraftPassive passive) => CrafterCatalog.PassiveLines(passive, Description);

    /// <summary>A passive's oils as the crafter lists them: "Clear Oil + Azure Oil + Black Oil".</summary>
    public string PassiveOils(CraftPassive passive) => string.Join(" + ", passive.Oils.Select(OilName));

    /// <summary>An oil's full name, translated whole: a colour word alone would not agree with the noun or would be a different UI string.</summary>
    static string OilName(string oil) => oil switch
    {
        "Prismatic" => L.Text("Prismatic Oil"),
        "Clear" => L.Text("Clear Oil"),
        "Sepia" => L.Text("Sepia Oil"),
        "Amber" => L.Text("Amber Oil"),
        "Verdant" => L.Text("Verdant Oil"),
        "Teal" => L.Text("Teal Oil"),
        "Azure" => L.Text("Azure Oil"),
        "Indigo" => L.Text("Indigo Oil"),
        "Violet" => L.Text("Violet Oil"),
        "Crimson" => L.Text("Crimson Oil"),
        "Black" => L.Text("Black Oil"),
        "Opalescent" => L.Text("Opalescent Oil"),
        "Silver" => L.Text("Silver Oil"),
        "Golden" => L.Text("Golden Oil"),
        _ => L.Text("{0} Oil", oil),
    };

    /// <summary>A passive's row in a passives method's list: "Allocates {name}" (the pool's mod, with the passive's value) and its stat lines.</summary>
    public IReadOnlyList<string> PassiveRowLines(CraftMod pool, CraftPassive passive) => [.. Lines(pool, [passive.Value]), .. PassiveLines(passive)];

    readonly Dictionary<(CraftEnchanting, string), List<(EnchantOutcome Row, string[] Keys)>> _outcomes = [];

    /// <summary>A method's outcomes as its lists show them, the search kept: one per passive of a passives method (by name, its
    /// stat lines and its oils), else one per mod of its pool as the game words it. The rows are built once per method and
    /// language; a search only filters them.</summary>
    public IReadOnlyList<EnchantOutcome> EnchantOutcomes(CraftEnchanting method, string search)
    {
        // The names are sorted and worded in the interface language, so a change of it builds the rows again.
        var key = (method, L.Current.Culture.Name);
        if (!_outcomes.TryGetValue(key, out var all)) _outcomes[key] = all = BuildOutcomes(method);
        return [.. all.Where(a => search.Length == 0 || a.Keys.Any(k => Contains(k, search))).OrderBy(a => CrafterSearch.Rank(search, [.. a.Keys])).Select(a => a.Row)];
    }

    List<(EnchantOutcome Row, string[] Keys)> BuildOutcomes(CraftEnchanting method)
    {
        var pool = catalog.Pools.GetValueOrDefault(method.Pool, []);
        var rows = new List<(EnchantOutcome, string[])>();
        if (pool.Count == 0) return rows;
        if (method.Passives)
        {
            foreach (var passive in catalog.Passives.Values.OrderBy(p => p.Name, StringComparer.Create(L.Current.Culture, true)))
            {
                string text = string.Join("\n", PassiveRowLines(pool[0], passive));
                string oils = PassiveOils(passive);
                // The English wording of the stat lines is searched too when this language has its own descriptions.
                var english = HasDescriptions ? catalog.PassiveLines(passive) : [];
                rows.Add((new EnchantOutcome(pool[0], passive, text, oils), [text, passive.Name, oils, .. passive.Oils, .. english]));
            }
            return rows;
        }
        foreach (var mod in pool)
        {
            var lines = Lines(mod);
            string text = lines.Count > 0 ? string.Join("\n", lines) : mod.Id;
            string name = ModName(mod);
            // The English wording is searched too when this language has its own descriptions.
            var english = HasDescriptions ? catalog.Lines(mod) : [];
            rows.Add((new EnchantOutcome(mod, null, text, string.Join(" · ", new[] { name, mod.Id }.Where(s => s.Length > 0))),
                [text, mod.Id, name, mod.Name, .. mod.Tags, .. english]));
        }
        return rows;
    }

    /// <summary>The hint under an enchanting method's list: a method that takes one at a time replaces it.</summary>
    public static string EnchantHint(int shown, int max) => max <= 1
        ? L.Text("{0} shown. The item can have one at a time; another replaces it.", shown)
        : L.Text("{0} shown. The item can have {1} at once; another replaces the oldest.", shown, max);

    /// <summary>The tooltip of the Reflected chip: what it does, and why it cannot be chosen when the Mist would refuse the item.</summary>
    public static string ReflectTip(CrafterCatalog.ReflectRefusal refusal)
    {
        string tip = L.Text("Reflecting Mist: the item is the mirrored half the Mist keeps, with its modifiers scaled. Choose the multiplier here and which modifiers are negative on their cards.");
        return ReflectWhy(refusal) is { } why ? tip + "\n" + why : tip;
    }

    /// <summary>Why the Mist refuses an item; null when it does not.</summary>
    public static string? ReflectWhy(CrafterCatalog.ReflectRefusal refusal) => refusal switch
    {
        CrafterCatalog.ReflectRefusal.Veiled => L.Text("Cannot be reflected: the Mist refuses an item with a veiled modifier."),
        CrafterCatalog.ReflectRefusal.Base => L.Text("Cannot be reflected: the Mist does not take this base."),
        CrafterCatalog.ReflectRefusal.Unidentified => L.Text("Cannot be reflected: the Mist takes only an identified item."),
        CrafterCatalog.ReflectRefusal.State => L.Text("Cannot be reflected: the Mist refuses a corrupted, mirrored, synthesised or influenced item."),
        CrafterCatalog.ReflectRefusal.Rarity => L.Text("Cannot be reflected: the Mist takes only a rare item."),
        CrafterCatalog.ReflectRefusal.Sockets => L.Text("Cannot be reflected: the Mist refuses an item with sockets."),
        _ => null,
    };

    /// <summary>The status line when a change made the item ineligible and Reflected was removed.</summary>
    public static string ReflectDropped(CrafterCatalog.ReflectRefusal refusal) =>
        L.Text("Reflected was removed. {0}", ReflectWhy(refusal) ?? "");

    /// <summary>The status line of a reflected item on a Gateway that cannot reflect.</summary>
    public static string ReflectUnsupported() =>
        L.Text("This Gateway does not support reflected items, so the item is shown and given as a plain one.");

    /// <summary>The status line for a mod the crafter refused to add.</summary>
    public static string AddRefused(CrafterCatalog.AddResult result) => result switch
    {
        CrafterCatalog.AddResult.SynthesisReflected => L.Text("A synthesised item cannot be reflected: untick Reflected before adding a synthesis implicit."),
        CrafterCatalog.AddResult.SynthesisFull => L.Text("An item takes up to three different synthesis implicits."),
        CrafterCatalog.AddResult.VeiledReflected => L.Text("A reflected item cannot take a veiled modifier: untick Reflected before adding one."),
        _ => "",
    };

    /// <summary>The status line for sockets typed on a reflected item.</summary>
    public static string SocketsRefused() => L.Text("A reflected item cannot have sockets: untick Reflected before adding them.");

    static bool Contains(string source, string query) => CrafterSearch.Matches(source, query);

    public IReadOnlyList<string> Lines(CraftBase? item, CraftedMod crafted, CraftMod mod) =>
        item?.Cluster?.Passives == mod.Id && catalog.Theme(item, [crafted]) is { } theme
            ? [.. Lines(mod, crafted.Values), .. ThemeLines(theme)] : Lines(mod, crafted.Values);

    public string StatLabel(CraftStat stat)
    {
        if (_descriptions.GetValueOrDefault(stat.Id) is { Stats.Count: 1 } description)
        {
            if (ModText.Format(description, [(stat.Min, stat.Max)]) is { Length: > 0 } label)
                return label.Split('\n')[0];
        }
        return stat.Id.Replace('_', ' ');
    }
}
