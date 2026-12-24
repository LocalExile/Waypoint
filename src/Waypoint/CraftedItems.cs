using System.Text.Json;
using System.Text.Json.Serialization;

namespace Waypoint;

/// <summary>A mod on a crafted item: a Mods.dat Id, its list (implicit, explicit …) and one value per stat.</summary>
sealed class CraftedMod
{
    public string Id { get; set; } = "";
    public string Section { get; set; } = "explicit";
    public List<int> Values { get; set; } = [];
}

/// <summary>A gem the gem crafter composed: its level and variant, and the support imbued on it (its id), when one is.</summary>
sealed class CraftedGem
{
    public int Level { get; set; } = 1;
    public int Variant { get; set; }
    public string? Imbued { get; set; }
}

/// <summary>An item the crafter composed: what /item_give takes (the server's Agents/docs/dev/item-crafter.md), with a
/// label and when it was saved.</summary>
sealed class CraftedItem
{
    public string Key { get; set; } = Guid.NewGuid().ToString("N");
    public string Label { get; set; } = "";
    public string Base { get; set; } = "";
    /// <summary>A unique's name as the Gateway's catalog calls it; null for normal, magic and rare items.</summary>
    public string? Unique { get; set; }
    /// <summary>The Unique crafter's corruption mode (none, vaal or volatile); saved with the item.</summary>
    public string? UniqueMode { get; set; }
    /// <summary>Whether a unique is marked Foulborn.</summary>
    public bool Foulborn { get; set; }
    public string Rarity { get; set; } = "rare";
    public int ItemLevel { get; set; } = 84;
    public int Quality { get; set; }
    /// <summary>The quality type chosen (a catalyst or chisel's id, as the catalog names it); null for the ordinary quality.</summary>
    public string? QualityType { get; set; }
    public bool Identified { get; set; } = true;
    public List<string> States { get; set; } = [];
    /// <summary>A rare's two Words.dat keys (prefix, suffix); null for a random name.</summary>
    public List<uint>? Name { get; set; }
    /// <summary>As /sockets takes them ("RRG B"); "" for none, null for what the base gets by default.</summary>
    public string? Sockets { get; set; }
    public List<CraftedMod> Mods { get; set; } = [];
    /// <summary>The level, variant and imbued support of a gem the gem crafter made; null for every other item.</summary>
    public CraftedGem? Gem { get; set; }
    public DateTime Saved { get; set; }

    public CraftedItem Copy() => JsonSerializer.Deserialize<CraftedItem>(JsonSerializer.Serialize(this, CraftedItems.Json), CraftedItems.Json)!;

    static readonly JsonSerializerOptions SpecJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The /item_give argument: one line of JSON.</summary>
    public string Spec() => Gem is { } gem ? JsonSerializer.Serialize(new
    {
        @base = Base,
        quality = Quality > 0 ? Quality : (int?)null,
        states = States.Count > 0 ? States : null,
        gem = new { level = gem.Level, variant = gem.Variant, imbued = string.IsNullOrWhiteSpace(gem.Imbued) ? null : gem.Imbued },
    }, SpecJson) : JsonSerializer.Serialize(new
    {
        @base = Base,
        unique = string.IsNullOrEmpty(Unique) ? null : Unique,
        foulborn = Foulborn ? (bool?)true : null,
        rarity = Rarity,
        itemLevel = ItemLevel,
        quality = Quality > 0 ? Quality : (int?)null,
        qualityType = Quality > 0 ? QualityType : null,
        identified = Identified ? (bool?)null : false,
        states = States.Count > 0 ? States : null,
        name = Rarity == "rare" && Name is [_, _] ? Name : null,
        sockets = Sockets,
        mods = Mods.Select(m => new { id = m.Id, section = m.Section, values = m.Values }),
    }, SpecJson);
}

/// <summary>The crafter's saved items, in %LOCALAPPDATA%\Waypoint\crafted-items.json beside the settings: Waypoint's own
/// file, never in the checkout.</summary>
static class CraftedItems
{
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public const string DefaultFile = "crafted-items.json";
    public const string UniqueFile = "unique-crafted-items.json";
    public const string GemFile = "gem-crafted-items.json";

    static string File(string fileName) => Path.Combine(Settings.Home, fileName);

    static string? _problem;

    /// <summary>What went wrong with the file the last <see cref="Load"/> read, worded for the player, once: null when it read fine or
    /// the notice was taken already. A window shows it where its status line is.</summary>
    public static string? TakeProblem()
    {
        string? problem = _problem;
        _problem = null;
        return problem;
    }

    public static List<CraftedItem> Load(string fileName = DefaultFile) => LoadFrom(File(fileName), out _problem);

    /// <summary>The items of a file; none when it is missing. A file that cannot be read is not dropped silently: a text file that
    /// is not a list of items is copied beside it (to <c>.bad</c>, or <c>.bad2</c> and on when one is there: an earlier copy is never
    /// overwritten) before the next save replaces it, and <paramref name="problem"/> says what happened, also when the copy or the
    /// reading itself failed.</summary>
    internal static List<CraftedItem> LoadFrom(string file, out string? problem)
    {
        problem = null;
        try { return System.IO.File.Exists(file) ? Sanitized(JsonSerializer.Deserialize<List<CraftedItem>>(System.IO.File.ReadAllText(file), Json)) : []; }
        catch (JsonException)
        {
            string kept = file + ".bad";
            for (int n = 2; System.IO.File.Exists(kept); n++) kept = file + ".bad" + n;
            try
            {
                System.IO.File.Copy(file, kept);
                problem = L.Text("The saved list could not be read, so it starts empty. The unreadable file is kept as {0}.", kept);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problem = L.Text("The saved list could not be read and a copy of the file could not be kept: the next save replaces it.");
            }
            return [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problem = L.Text("The saved list could not be read ({0}): the next save replaces it.", e.Message);
            return [];
        }
    }

    /// <summary>A hand-edited file may hold nulls: those entries go, and an item's null lists and texts become empty.</summary>
    internal static List<CraftedItem> Sanitized(List<CraftedItem>? items)
    {
        var kept = (items ?? []).OfType<CraftedItem>().ToList();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in kept)
        {
            item.States = [.. (item.States ?? []).OfType<string>()];
            item.Label ??= "";
            item.Base ??= "";
            // A hand-edited entry without a key, or with another's, would collide with it when saved or deleted.
            if (string.IsNullOrWhiteSpace(item.Key) || !keys.Add(item.Key)) keys.Add(item.Key = Guid.NewGuid().ToString("N"));
            item.Mods = [.. (item.Mods ?? []).OfType<CraftedMod>()];
        }
        return kept;
    }

    public static void Save(IEnumerable<CraftedItem> items, string fileName = DefaultFile)
    {
        string file = File(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(items.ToList(), Json));
        System.IO.File.Move(temp, file, overwrite: true);
    }
}
