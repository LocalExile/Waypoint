using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Waypoint;

sealed record CraftStat(string Id, int Min, int Max, bool Scalable = true);

/// <param name="Generation">Mods.dat GenerationType: 1 prefix, 2 suffix, 3 implicit, 5 corruption, 28/29 Eldritch …</param>
sealed record CraftMod(string Id, string Name, int Generation, int Domain, int Level, IReadOnlyList<int> Families,
    IReadOnlyList<string> Tags, IReadOnlyList<CraftStat> Stats, bool Unscalable = false,
    IReadOnlyList<string>? Sources = null, bool Legacy = false)
{
    public bool Prefix => Generation == 1;
    public bool Suffix => Generation == 2;
    /// <summary>The list a mod goes into when a source category does not force one.</summary>
    public string DefaultSection => Generation is 1 or 2 ? "explicit" : Generation is 10 or 19 or 21 or 22 ? "enchant" : "implicit";
    /// <summary>Tiers of one modifier share it: the same kind, families and stats.</summary>
    public string Group => $"{Generation}/{string.Join(',', Families)}/{string.Join(',', Stats.Select(s => s.Id))}";
}

/// <summary>A crafting-source category from the Gateway's catalog (Beastcrafted, Essence, Veiled …).</summary>
sealed record CraftSource(string Id, string Name);

/// <summary>A mod a new item of a base has in its enchant list (the catalog's "enchants"): a value per stat, and the
/// range the base gives each value. A cluster jewel's passives come from these.</summary>
sealed record CraftEnchant(string Id, IReadOnlyList<int> Values, IReadOnlyList<(int Min, int Max)> Ranges);

/// <summary>What a cluster jewel's small passives are: one of its base's "themes".</summary>
/// <param name="Value">What the first value of the passives mod is for this theme.</param>
/// <param name="Stats">What a small passive grants (each stat's Min and Max are its one value).</param>
/// <param name="Pool">The affix pool of a jewel with this theme: its notables are in it.</param>
sealed record CraftTheme(int Value, string Name, string Tag, IReadOnlyList<CraftStat> Stats, int Pool);

/// <summary>What a cluster jewel base's enchantments can be changed to (the catalog's "cluster").</summary>
/// <param name="Passives">The mod whose values are the theme and the passive count.</param>
/// <param name="Sockets">The mod for each jewel socket count; none on a small jewel.</param>
sealed record CraftCluster(int Size, string Passives, int Min, int Max, IReadOnlyList<(int Count, string Mod)> Sockets,
    IReadOnlyList<CraftTheme> Themes);

/// <param name="Pools">"pool" (prefixes and suffixes), "crafted", "corrupted", "eldritch", and "shaper" … "warlord" (what
/// an influence adds).</param>
/// <param name="Enchants">Empty for most bases, and for every base of a Gateway that does not list them yet.</param>
/// <param name="QualityTypes">The ids of the quality types (catalysts, chisels) the base takes, in the catalog's order.</param>
/// <param name="Enchanting">The methods that enchant the base (Instilling Orb, Enkindling Orb …), with the pool of their outcomes.</param>
sealed record CraftBase(string Id, string Name, string Class, int Width, int Height, int DropLevel, IReadOnlyList<int> Requirements,
    int Sockets, bool Quality, IReadOnlyList<string> Implicits, IReadOnlyDictionary<string, int> Pools, IReadOnlyList<CraftEnchant> Enchants,
    CraftCluster? Cluster = null, IReadOnlyList<string>? QualityTypes = null, IReadOnlyList<CraftEnchanting>? Enchanting = null);

/// <summary>A method that enchants a base: its name as the server sends it, the id of the pool of its outcomes, how many
/// enchantments an item can have at once from it (Max), and whether its outcomes are passives (Passives, see CraftPassive).</summary>
sealed record CraftEnchanting(string Name, int Pool, int Max = 1, bool Passives = false)
{
    /// <summary>The method's name in the selected language.</summary>
    public string DisplayName => L.Text(Name);
}

/// <summary>A passive a passives enchanting method's outcome grants: its value (the mod's value), its name, the oils that
/// pick it, and its stats (each Min and Max are its one value).</summary>
sealed record CraftPassive(int Value, string Name, IReadOnlyList<string> Oils, IReadOnlyList<CraftStat> Stats);

/// <summary>A row of an enchanting method's list: its pool's mod (for a passive, the pool's first), the passive it adds (null for a
/// mod), the text as the game words it, and the detail line (a passive's oils, or the mod's name and id).</summary>
sealed record EnchantOutcome(CraftMod Mod, CraftPassive? Passive, string Text, string Detail, double Opacity = 1);

/// <summary>A quality type from a catalog "quality" line: what it raises (a catalyst or chisel), the tags of the mods it
/// raises (none: all of the kinds it raises), and the kinds it raises (implicit, enchant, prefix, suffix, explicit).</summary>
sealed record CraftQuality(string Id, string Name, string Item, IReadOnlyList<string> Tags, IReadOnlyList<string> Raises);

/// <summary>A row of the quality type box: a type's id (null for the base's ordinary quality or none) and its text.</summary>
sealed record QualityTypeRow(string? Id, string Text);

sealed record DescriptionVariant(IReadOnlyList<string> When, string Text, IReadOnlyList<(string Name, int Stat)> Handlers);

sealed record StatDescription(IReadOnlyList<string> Stats, IReadOnlyList<DescriptionVariant> Variants);

sealed record RareWord(int List, uint Key, string Text);

/// <summary>One Foulborn replacement for a unique explicit mod.</summary>
sealed record UniqueFoulbornMod(string Id, IReadOnlyList<int> Values, IReadOnlyList<(int Min, int Max)> Ranges);

/// <summary>A unique modifier from a catalog "unique" line: its list, a representative roll, the unique's own range
/// per stat, any Foulborn counterparts for an explicit mod, and which random roll pool it was drawn from.</summary>
sealed record UniqueMod(string Id, string Section, IReadOnlyList<int> Values, IReadOnlyList<(int Min, int Max)> Ranges,
    IReadOnlyList<UniqueFoulbornMod>? Foulborn = null, int? Roll = null);

/// <summary>One option a random unique modifier pool can draw: a mod, a representative roll, its own ranges, a weight
/// (left out of the catalog when 1, a fraction on Forbidden jewels) and an optional label for a choice the mod's wording cannot name.</summary>
/// <param name="Excludes">In a pool that repeats: the mods this option cannot be on the item with (its own id: once only).</param>
sealed record UniqueRollOption(string Id, IReadOnlyList<int> Values, IReadOnlyList<(int Min, int Max)> Ranges,
    double Weight = 1, string? Label = null, IReadOnlyList<string>? Excludes = null);

/// <summary>A random unique modifier pool from a catalog "unique" line ("rolls"): the options it draws from and how
/// several draws of it stay distinct.</summary>
/// <param name="Repeats">The same option can be drawn more than once (Precursor's Emblem).</param>
/// <param name="Count">Default draw count exported by the Gateway, when present.</param>
/// <param name="BaseCount">Draw count below <paramref name="HighLevel"/> on rising pools; falls back to <paramref name="Count"/> when absent.</param>
/// <param name="HighLevel">Item level threshold from which <paramref name="HighLevelCount"/> applies.</param>
/// <param name="HighLevelCount">Draw count at or above <paramref name="HighLevel"/>.</param>
sealed record UniqueRollPool(string? Distinct, IReadOnlyList<UniqueRollOption> Options, bool Repeats = false,
    int? Count = null, int? BaseCount = null, int? HighLevel = null, int? HighLevelCount = null)
{
    public UniqueRollPool(string? Distinct, IReadOnlyList<UniqueRollOption> Options, bool Repeats)
        : this(Distinct, Options, Repeats, null, null, null, null) { }

    /// <summary>Number of modifiers this pool draws at <paramref name="itemLevel"/>, falling back to <paramref name="fallbackCount"/> when omitted.</summary>
    public int DrawCount(int itemLevel, int fallbackCount)
    {
        int count = HighLevel is int highLevel && itemLevel >= highLevel
            ? HighLevelCount ?? Count ?? fallbackCount
            : BaseCount ?? Count ?? fallbackCount;
        return Math.Max(0, count);
    }
}

/// <summary>A selectable unique from a catalog "unique" line (a definition or one of its variants).</summary>
/// <param name="Enchanting">The unique's own enchanting methods; null for the base's (an empty list: none).</param>
sealed record CraftUnique(string Name, string Base, string Class, int ItemLevel, IReadOnlyList<string> States, int Fractured,
    bool Volatile, IReadOnlyList<UniqueMod> Mods, IReadOnlyList<UniqueRollPool>? Rolls = null, int MaxQuality = 0,
    IReadOnlyList<CraftEnchanting>? Enchanting = null);

/// <summary>A gem from a catalog "gem" line. Kind: ordinary, transfigured, trarthan, vaal, awakened or exceptional.
/// Requirements per level from 1: character level, Str, Dex, Int. Imbues: a support that can be imbued on a skill.</summary>
sealed record CraftGem(string Id, int Variant, string Name, string Kind, bool Support, string Colour, int MaxLevel,
    int CorruptedLevel, IReadOnlyList<int[]> Requirements, bool Imbues);

/// <summary>
/// What the item crafter offers, from the Gateway itself (<c>GameServer.Gateway crafter</c>, the server's
/// Agents/docs/dev/item-crafter.md): item classes, bases, the mods each base can have, how the game words their stats,
/// and the rare name words. Read once per Gateway build.
/// </summary>
sealed class CrafterCatalog
{
    public IReadOnlyDictionary<string, string> Classes { get; }
    public IReadOnlyList<CraftBase> Bases { get; }
    public IReadOnlyDictionary<string, CraftMod> Mods { get; }
    public IReadOnlyDictionary<int, IReadOnlyList<CraftMod>> Pools { get; }
    public IReadOnlyList<RareWord> Words { get; }
    public IReadOnlyList<CraftUnique> Uniques { get; }
    public IReadOnlyList<CraftSource> Sources { get; }
    public IReadOnlyList<CraftGem> Gems { get; }
    public IReadOnlyDictionary<string, CraftQuality> Qualities { get; }
    /// <summary>The passives of the passives enchanting methods, by their value.</summary>
    public IReadOnlyDictionary<int, CraftPassive> Passives { get; }
    readonly Dictionary<string, StatDescription> _descriptions;
    readonly Dictionary<int, Dictionary<string, int>> _tiers = [];

    /// <summary>When the Gateway the catalog came from was built.</summary>
    public DateTime Built { get; private set; }

    CrafterCatalog(Dictionary<string, string> classes, List<CraftBase> bases, Dictionary<string, CraftMod> mods,
        Dictionary<int, IReadOnlyList<CraftMod>> pools, Dictionary<string, StatDescription> descriptions, List<RareWord> words,
        List<CraftUnique>? uniques = null, List<CraftSource>? sources = null, IReadOnlyDictionary<string, CraftQuality>? qualities = null,
        IReadOnlyDictionary<int, CraftPassive>? passives = null, List<CraftGem>? gems = null)
    {
        Classes = classes;
        Bases = bases;
        Mods = mods;
        Pools = pools;
        _descriptions = descriptions;
        Words = words;
        Uniques = uniques ?? [];
        Sources = sources ?? [];
        Qualities = qualities ?? new Dictionary<string, CraftQuality>(StringComparer.Ordinal);
        Passives = passives ?? new Dictionary<int, CraftPassive>();
        Gems = gems ?? [];
    }

    static CrafterCatalog? _loaded;

    /// <summary>The catalog of the Gateway the servers run, read again after it was built again.</summary>
    public static async Task<CrafterCatalog> LoadAsync()
    {
        string dll = Repo.ServerDll("Gateway");
        if (!File.Exists(dll)) throw new FileNotFoundException(L.Text("{0} is not built yet: start the servers once (live.ps1 builds it)", dll));
        DateTime built = File.GetLastWriteTimeUtc(dll);
        if (_loaded is { } loaded && loaded.Built == built) return loaded;
        // A Gateway built before the crafter hook does not know `crafter` and starts for real: the saves, Auth, the port.
        // Its assembly says whether it has the hook (the ItemCrafter type), read without running it. /item_give, which
        // came with the hook, moved to the gm-commands mod in v0.4.0-beta, so `commands` no longer lists it everywhere.
        if (!HasCrafter(GatewayAssembly(dll))) throw new InvalidOperationException(NoCrafter);
        string output = await CommandCatalog.AskGateway(TimeSpan.FromSeconds(90), dll, "crafter");
        var catalog = Parse(output);
        if (catalog.Bases.Count == 0) throw new InvalidOperationException(NoCrafter);
        catalog.Built = built;
        return _loaded = catalog;
    }

    static string NoCrafter => L.Text("This checkout's Gateway has no item crafter yet: update LocalExile, then play or start the servers once to build it.");

    /// <summary>The Gateway's managed assembly: a release's <c>app\GameServer.Gateway.exe</c> (or the Linux host without an
    /// extension) is an apphost beside <c>GameServer.Gateway.dll</c>; a checkout's build is the .dll itself.</summary>
    internal static string GatewayAssembly(string gateway) =>
        gateway.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? gateway
        : gateway.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? gateway[..^4] + ".dll"
        : gateway + ".dll";

    /// <summary>Whether this Gateway build has the crafter hook: its assembly defines <c>ItemCrafter</c> (LocalExile's
    /// GameServer.Gateway/Item/ItemCrafter.cs, which came with the <c>crafter</c> mode). Read from the metadata alone.</summary>
    internal static bool HasCrafter(string assembly)
    {
        try
        {
            using var stream = File.OpenRead(assembly);
            using var pe = new System.Reflection.PortableExecutable.PEReader(stream);
            if (!pe.HasMetadata) return false;
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            return metadata.TypeDefinitions.Any(t => metadata.StringComparer.Equals(metadata.GetTypeDefinition(t).Name, "ItemCrafter"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The `crafter` mode's JSON lines; other lines (the Gateway's own log) are skipped.</summary>
    internal static CrafterCatalog Parse(string jsonLines)
    {
        var classes = new Dictionary<string, string>(StringComparer.Ordinal);
        var bases = new List<CraftBase>();
        var mods = new Dictionary<string, CraftMod>(StringComparer.Ordinal);
        var poolIds = new Dictionary<int, List<string>>();
        var descriptions = new Dictionary<string, StatDescription>(StringComparer.Ordinal);
        var words = new List<RareWord>();
        var uniques = new List<CraftUnique>();
        var sources = new List<CraftSource>();
        var seenSources = new HashSet<string>(StringComparer.Ordinal);
        var qualities = new Dictionary<string, CraftQuality>(StringComparer.Ordinal);
        var passives = new Dictionary<int, CraftPassive>();
        var gems = new List<CraftGem>();
        var gemKeys = new HashSet<(string Id, int Variant)>();
        foreach (string line in jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            using var d = JsonDocument.Parse(line);
            var e = d.RootElement;
            switch (e.GetProperty("type").GetString())
            {
                case "class":
                    classes[Str(e, "id")] = Str(e, "name");
                    break;
                case "pool":
                    poolIds[e.GetProperty("id").GetInt32()] = [.. e.GetProperty("mods").EnumerateArray().Select(m => m.GetString()!)];
                    break;
                case "mod":
                    IReadOnlyList<string>? modSources = null;
                    if (e.TryGetProperty("sources", out var sourceArray) && sourceArray.ValueKind == JsonValueKind.Array)
                        modSources = [.. sourceArray.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!)];
                    var mod = new CraftMod(Str(e, "id"), Str(e, "name"), Int(e, "generation"), Int(e, "domain"), Int(e, "level"),
                        [.. e.GetProperty("families").EnumerateArray().Select(f => f.GetInt32())],
                        [.. e.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!)],
                        [.. e.GetProperty("stats").EnumerateArray().Select(s => new CraftStat(Str(s, "id"), Int(s, "min"), Int(s, "max"),
                            Bool(s, "scalable", true)))],
                        Bool(e, "unscalable", false),
                        modSources,
                        e.TryGetProperty("legacy", out var legacy) && legacy.ValueKind == JsonValueKind.True);
                    mods[mod.Id] = mod;
                    break;
                case "source":
                    string sourceId = Str(e, "id");
                    if (sourceId.Length == 0 || !seenSources.Add(sourceId)) break;
                    string sourceName = Str(e, "name");
                    sources.Add(new CraftSource(sourceId, sourceName.Length > 0 ? sourceName : sourceId));
                    break;
                case "base":
                    var pools = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (string key in (string[])["pool", "crafted", "corrupted", "eldritch"])
                        if (e.TryGetProperty(key, out var p)) pools[key] = p.GetInt32();
                    if (e.TryGetProperty("influence", out var influence))
                        foreach (var i in influence.EnumerateObject()) pools[i.Name] = i.Value.GetInt32();
                    bases.Add(new CraftBase(Str(e, "id"), Str(e, "name"), Str(e, "class"), Int(e, "width"), Int(e, "height"),
                        Int(e, "dropLevel"), [.. e.GetProperty("requirements").EnumerateArray().Select(r => r.GetInt32())], Int(e, "sockets"),
                        e.GetProperty("quality").GetBoolean(), [.. e.GetProperty("implicits").EnumerateArray().Select(m => m.GetString()!)], pools,
                        e.TryGetProperty("enchants", out var enchants) ? [.. enchants.EnumerateArray().Select(Enchant)] : [],
                        e.TryGetProperty("cluster", out var cluster) ? Cluster(cluster) : null,
                        e.TryGetProperty("qualityTypes", out var qualityTypes) ? [.. qualityTypes.EnumerateArray().Select(q => q.GetString()!)] : null,
                        e.TryGetProperty("enchanting", out var enchanting) && enchanting.ValueKind == JsonValueKind.Array
                            ? [.. enchanting.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.Object).Select(Enchanting).OfType<CraftEnchanting>()] : null));
                    break;
                case "desc":
                    var description = ParseDescription(e);
                    foreach (string stat in description.Stats) descriptions.TryAdd(stat, description);
                    break;
                case "quality":
                    string qualityItem = e.TryGetProperty("item", out var qItem) && qItem.ValueKind == JsonValueKind.String ? qItem.GetString() ?? "" : "";
                    qualities[Str(e, "id")] = new CraftQuality(Str(e, "id"), Str(e, "name"), qualityItem, Strings(e, "tags"), Strings(e, "raises"));
                    break;
                case "passive":
                    // The first row of a passive stands: a repeated value is skipped, as a repeated source or description is.
                    // A row of the wrong shape is skipped whole.
                    if (OptionalInt(e, "value") is int passiveNumber
                        && !passives.ContainsKey(passiveNumber) && OptionalString(e, "name") is { } passiveName)
                        passives[passiveNumber] = new CraftPassive(passiveNumber, passiveName, NonBlankStrings(e, "oils"),
                            e.TryGetProperty("stats", out var passiveStats) && passiveStats.ValueKind == JsonValueKind.Array
                                ? [.. passiveStats.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object)
                                    .Select(s => (Id: OptionalString(s, "id"), Value: OptionalInt(s, "value")))
                                    .Where(s => s.Id is not null && s.Value is not null)
                                    .Select(s => new CraftStat(s.Id!, s.Value!.Value, s.Value.Value))] : []);
                    break;
                case "word":
                    words.Add(new RareWord(Int(e, "list"), e.GetProperty("key").GetUInt32(), Str(e, "text")));
                    break;
                case "gem":
                    // A gem row of the wrong shape is skipped: it must not stop the catalog every crafter reads.
                    // The first row of an (id, variant) stands; a negative variant is the plain one.
                    if (OptionalString(e, "id") is { } gemId && OptionalString(e, "name") is { } gemName
                        && gemKeys.Add((gemId, Math.Max(0, OptionalInt(e, "variant") ?? 0))))
                    {
                        int gemMax = Math.Max(1, OptionalInt(e, "maxLevel") ?? 1);
                        gems.Add(new CraftGem(gemId, Math.Max(0, OptionalInt(e, "variant") ?? 0), gemName, OptionalString(e, "kind") ?? "ordinary",
                            Bool(e, "support", false), OptionalString(e, "colour") ?? "", gemMax,
                            // A corrupted gem reaches at least the uncorrupted maximum.
                            Math.Max(gemMax, OptionalInt(e, "corruptedLevel") ?? 1),
                            e.TryGetProperty("requirements", out var gemRequirements) && gemRequirements.ValueKind == JsonValueKind.Array
                                ? [.. gemRequirements.EnumerateArray().Select(RequirementRow)] : [],
                            Bool(e, "imbues", false)));
                    }
                    break;
                case "unique":
                    uniques.Add(new CraftUnique(Str(e, "name"), Str(e, "base"), Str(e, "class"), Int(e, "itemLevel"),
                        e.TryGetProperty("states", out var stateArray) ? [.. stateArray.EnumerateArray().Select(s => s.GetString()!)] : [],
                        Int(e, "fractured"), Bool(e, "volatile", false),
                        [.. e.GetProperty("mods").EnumerateArray().Select(m => new UniqueMod(Str(m, "id"), Str(m, "section"),
                            m.TryGetProperty("values", out var values) ? [.. values.EnumerateArray().Select(v => v.GetInt32())] : [],
                            m.TryGetProperty("ranges", out var ranges) ? [.. ranges.EnumerateArray().Select(r => (r[0].GetInt32(), r[1].GetInt32()))] : [],
                            m.TryGetProperty("foulborn", out var foulborn) && foulborn.ValueKind == JsonValueKind.Array
                                ? [.. foulborn.EnumerateArray().Select(ParseFoulbornMod)] : null,
                            m.TryGetProperty("roll", out var roll) && roll.ValueKind == JsonValueKind.Number ? roll.GetInt32() : null))],
                        e.TryGetProperty("rolls", out var rolls) && rolls.ValueKind == JsonValueKind.Array
                            ? [.. rolls.EnumerateArray().Select(ParseRollPool)] : null,
                        e.TryGetProperty("maxQuality", out var maxQuality) ? maxQuality.GetInt32() : 0,
                        // A list of methods (maybe empty) replaces the base's; null is the same as no key; anything else is a list with none.
                        e.TryGetProperty("enchanting", out var uniqueEnchanting) && uniqueEnchanting.ValueKind != JsonValueKind.Null
                            ? uniqueEnchanting.ValueKind == JsonValueKind.Array
                                ? [.. uniqueEnchanting.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.Object).Select(Enchanting).OfType<CraftEnchanting>()]
                                : (IReadOnlyList<CraftEnchanting>)[]
                            : null));
                    break;
            }
        }
        var resolved = poolIds.ToDictionary(p => p.Key, p => (IReadOnlyList<CraftMod>)[.. p.Value.Select(mods.GetValueOrDefault).OfType<CraftMod>()]);
        return new(classes, bases, mods, resolved, descriptions, words, uniques, sources, qualities, passives, gems);
    }

    static UniqueFoulbornMod ParseFoulbornMod(JsonElement e) => new(Str(e, "id"),
        e.TryGetProperty("values", out var values) ? [.. values.EnumerateArray().Select(v => v.GetInt32())] : [],
        e.TryGetProperty("ranges", out var ranges) ? [.. ranges.EnumerateArray().Select(r => (r[0].GetInt32(), r[1].GetInt32()))] : []);

    static UniqueRollPool ParseRollPool(JsonElement e) => new(
        e.TryGetProperty("distinct", out var distinct) && distinct.ValueKind == JsonValueKind.String ? distinct.GetString() : null,
        e.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array
            ? [.. options.EnumerateArray().Select(ParseRollOption)] : [],
        Bool(e, "repeats", false),
        OptInt(e, "count"),
        OptInt(e, "baseCount"),
        OptInt(e, "highLevel"),
        OptInt(e, "highLevelCount"));

    static int? OptInt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) ? n : null;

    static UniqueRollOption ParseRollOption(JsonElement e) => new(Str(e, "id"),
        e.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array
            ? [.. values.EnumerateArray().Select(v => v.GetInt32())] : [],
        e.TryGetProperty("ranges", out var ranges) && ranges.ValueKind == JsonValueKind.Array
            ? [.. ranges.EnumerateArray().Select(r => (r[0].GetInt32(), r[1].GetInt32()))] : [],
        e.TryGetProperty("weight", out var weight) && weight.ValueKind == JsonValueKind.Number ? weight.GetDouble() : 1,
        e.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.String ? label.GetString() : null,
        e.TryGetProperty("excludes", out var excludes) && excludes.ValueKind == JsonValueKind.Array
            ? [.. excludes.EnumerateArray().Select(x => x.GetString()!)] : null);

    internal static StatDescription ParseDescription(JsonElement e) => new(
        [.. e.GetProperty("stats").EnumerateArray().Select(s => s.GetString()!)],
        [.. e.GetProperty("variants").EnumerateArray().Select(v => new DescriptionVariant(
            [.. v.GetProperty("when").EnumerateArray().Select(w => w.GetString()!)], Str(v, "text"),
            [.. v.GetProperty("handlers").EnumerateArray().Select(h => (h[0].GetString()!, h[1].GetInt32()))]))]);

    /// <summary>One of a base's "enchants": {"id", "values", "ranges": [[min, max] …]}.</summary>
    static CraftEnchant Enchant(JsonElement e) => new(Str(e, "id"),
        [.. e.GetProperty("values").EnumerateArray().Select(v => v.GetInt32())],
        e.TryGetProperty("ranges", out var ranges) ? [.. ranges.EnumerateArray().Select(r => (r[0].GetInt32(), r[1].GetInt32()))] : []);

    /// <summary>A method of a base's or a unique's "enchanting" list: {"name", "pool", "max"?, "passives"?}; a row without a name or
    /// a pool is skipped, a missing max is 1, and a max of 0 or less is kept: the method has no room (<see cref="EffectiveMax"/>).</summary>
    static CraftEnchanting? Enchanting(JsonElement e) =>
        OptionalString(e, "name") is { } name && OptionalInt(e, "pool") is int poolId
            ? new(name, poolId, OptionalInt(e, "max") ?? 1, Bool(e, "passives", false))
            : null;

    /// <summary>One level's requirements of a gem: its numbers; empty when the row is not a list or any element is not a whole number.
    /// Every row stays in its place (dropping one would move the later levels), and an element is never dropped (that would shift
    /// the columns).</summary>
    static int[] RequirementRow(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Array) return [];
        var numbers = new List<int>();
        foreach (var element in row.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int number)) return [];
            numbers.Add(number);
        }
        return [.. numbers];
    }

    static int? OptionalInt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;

    /// <summary>A string property, trimmed; null when it is missing, not a string or blank.</summary>
    static string? OptionalString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text
            ? text : null;

    /// <summary>A base's "cluster": {"size", "passives": {"mod", "min", "max"}, "sockets": [{"count", "mod"}],
    /// "themes": [{"value", "name", "tag", "stats": [{"id", "value"}], "pool"}]}.</summary>
    static CraftCluster Cluster(JsonElement e)
    {
        var passives = e.GetProperty("passives");
        return new(Int(e, "size"), Str(passives, "mod"), Int(passives, "min"), Int(passives, "max"),
            [.. e.GetProperty("sockets").EnumerateArray().Select(s => (Int(s, "count"), Str(s, "mod")))],
            [.. e.GetProperty("themes").EnumerateArray().Select(t => new CraftTheme(Int(t, "value"), Str(t, "name"), Str(t, "tag"),
                [.. t.GetProperty("stats").EnumerateArray().Select(s => new CraftStat(Str(s, "id"), Int(s, "value"), Int(s, "value")))], Int(t, "pool")))]);
    }

    static string Str(JsonElement e, string name) => e.GetProperty(name).GetString() ?? "";
    static IReadOnlyList<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? [.. array.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!)] : [];
    /// <summary>The string elements of an array property, trimmed; a blank one is skipped.</summary>
    static IReadOnlyList<string> NonBlankStrings(JsonElement e, string name) =>
        [.. Strings(e, name).Select(s => s.Trim()).Where(s => s.Length > 0)];
    static int Int(JsonElement e, string name) => e.GetProperty(name).GetInt32();
    static bool Bool(JsonElement e, string name, bool fallback) =>
        e.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : fallback;

    /// <summary>A base's pool, for an item with these mods: a cluster jewel's affixes ("pool") are its theme's, where its
    /// notables are; without a theme, and for every other pool, the base's own.</summary>
    public IReadOnlyList<CraftMod> Pool(CraftBase b, string key, IEnumerable<CraftedMod>? mods = null) =>
        Pools.TryGetValue(PoolId(b, key, mods), out var pool) ? pool : [];

    /// <summary>The id of that pool, or -1 when the base has none of the kind.</summary>
    public int PoolId(CraftBase b, string key, IEnumerable<CraftedMod>? mods = null) =>
        key == "pool" && mods is not null && Theme(b, mods) is { } theme ? theme.Pool : b.Pools.GetValueOrDefault(key, -1);

    /// <summary>The stat of a cluster jewel's passives mod whose value is the theme.</summary>
    public const string ThemeStat = "local_jewel_expansion_passive_node_index";

    /// <summary>Which of the passives mod's values is the theme, or -1 (not a cluster jewel, or a Gateway without it).</summary>
    public int ThemeIndex(CraftBase b) =>
        b.Cluster is { } cluster && Mods.GetValueOrDefault(cluster.Passives) is { } mod ? mod.Stats.ToList().FindIndex(s => s.Id == ThemeStat) : -1;

    /// <summary>The theme a cluster jewel's mods name, or null: no cluster jewel, or a value that is no theme of its size.</summary>
    public CraftTheme? Theme(CraftBase b, IEnumerable<CraftedMod> mods)
    {
        int at = ThemeIndex(b);
        return at >= 0 && mods.FirstOrDefault(m => m.Id == b.Cluster!.Passives) is { } passives && at < passives.Values.Count
            ? b.Cluster!.Themes.FirstOrDefault(t => t.Value == passives.Values[at]) : null;
    }

    /// <summary>The lines the game shows for a theme, which it words from the theme's value alone: "Added Small Passive
    /// Skills grant: 12% increased Fire Damage", one for each thing a small passive grants.</summary>
    public IReadOnlyList<string> ThemeLines(CraftTheme theme) =>
        [.. ThemeStats(theme, Description).Select(l => "Added Small Passive Skills grant: " + l)];

    internal static IReadOnlyList<string> ThemeStats(CraftTheme theme, Func<string, StatDescription?> describe) =>
        ModText.Lines(new CraftMod("", "", 0, 0, 0, [], [], theme.Stats), describe, null);

    /// <summary>The lines of a mod on an item of the base, with its values. A cluster jewel's passives mod also reads
    /// with its theme's lines.</summary>
    public IReadOnlyList<string> Lines(CraftBase? b, CraftedMod m, CraftMod mod) =>
        b?.Cluster?.Passives == mod.Id && Theme(b, [m]) is { } theme ? [.. Lines(mod, m.Values), .. ThemeLines(theme)] : Lines(mod, m.Values);

    public StatDescription? Description(string stat) => _descriptions.GetValueOrDefault(stat);

    /// <summary>The rows of a base's quality type box: its ordinary quality (or none), then each of its types as "Item: what the
    /// type raises" (the part of its Name in parentheses).</summary>
    public static IReadOnlyList<QualityTypeRow> QualityTypeRows(CraftBase? b, IReadOnlyList<CraftQuality> types) =>
        [new QualityTypeRow(null, b?.Quality == true ? L.Text("Ordinary quality") : L.Text("No quality")),
         .. types.Select(q => new QualityTypeRow(q.Id, $"{q.Item}: {Inside(q.Name)}"))];

    static string Inside(string name)
    {
        int open = name.IndexOf('(');
        return open < 0 ? name : name[(open + 1)..].TrimEnd(')');
    }

    /// <summary>The quality types a base takes, in the base's order; unknown ids are skipped. None for no base.</summary>
    public IReadOnlyList<CraftQuality> QualitiesOf(CraftBase? b) =>
        b?.QualityTypes is { } types ? [.. types.Select(Qualities.GetValueOrDefault).OfType<CraftQuality>()] : [];

    /// <summary>The mod with the values a quality type raises it to: each scalable value times (100 + percent)%, rounded toward
    /// zero. Returns m itself when the quality is null, percent is 0, or the type does not raise this mod.</summary>
    public static CraftedMod Raised(CraftedMod m, CraftMod mod, CraftQuality? quality, int percent) =>
        quality is null || percent == 0 || !Raises(m.Section, mod, quality)
            ? m : new CraftedMod { Id = m.Id, Section = m.Section, Values = [.. RaisedValues(m.Values, mod, percent)] };

    /// <summary>Whether the quality type raises a mod of this section: the section is one it raises (a prefix or a suffix by
    /// the mod's generation), the mod is scalable, and the type's tags, when it has some, are the mod's.</summary>
    public static bool Raises(string section, CraftMod mod, CraftQuality quality)
    {
        if (mod.Unscalable) return false;
        string? kind = section switch
        {
            "implicit" => "implicit",
            "enchant" => "enchant",
            "explicit" => mod.Generation == 1 ? "prefix" : mod.Generation == 2 ? "suffix" : "explicit",
            _ => null,
        };
        if (kind is null || !quality.Raises.Contains(kind)) return false;
        if (quality.Tags.Count == 0) return true;
        foreach (string tag in quality.Tags)
            if (mod.Tags.Contains(tag)) return true;
        return false;
    }

    /// <summary>The values with each scalable one times (100 + percent)%, rounded toward zero; a passive's number is never scaled.</summary>
    public static int[] RaisedValues(IReadOnlyList<int> values, CraftMod mod, int percent)
    {
        var raised = new int[values.Count];
        for (int i = 0; i < raised.Length; i++)
            raised[i] = i < mod.Stats.Count && mod.Stats[i].Scalable && !IsPassiveHash(mod.Stats[i].Id)
                ? (int)Math.Clamp(decimal.Truncate((decimal)values[i] * (100 + (decimal)percent) / 100), int.MinValue, int.MaxValue) : values[i];
        return raised;
    }

    /// <summary>Whether a stat carries a passive's number (the granted passive, a notable's hash): quality never scales it.</summary>
    static bool IsPassiveHash(string statId) =>
        statId.Contains("passive_hash", StringComparison.Ordinal) || statId.Contains("notable_hash", StringComparison.Ordinal);

    /// <summary>Whether the mod is an enchantment from the pool of a passives method, whether or not the catalog knows its passive.</summary>
    public bool IsPassiveEnchant(IReadOnlyList<CraftEnchanting> methods, CraftedMod m) =>
        m.Section == "enchant" && methods.Any(e => e.Passives && Pools.GetValueOrDefault(e.Pool, []).Any(p => p.Id == m.Id));

    /// <summary>The passive a passive enchantment of these methods grants (its value is the passive's), or null: not a passive of a
    /// passives method, or a value the catalog has no passive for.</summary>
    public CraftPassive? PassiveOf(IReadOnlyList<CraftEnchanting> methods, CraftedMod m) =>
        TryPassive(methods, m, out var passive) ? passive : null;

    /// <summary>Whether the mod is a passive enchantment of these methods (<see cref="IsPassiveEnchant"/>), and the passive it
    /// grants (null: the catalog has none for its value), from one scan of the methods.</summary>
    public bool TryPassive(IReadOnlyList<CraftEnchanting> methods, CraftedMod m, out CraftPassive? passive)
    {
        passive = null;
        if (!IsPassiveEnchant(methods, m)) return false;
        if (m.Values.Count > 0) passive = Passives.GetValueOrDefault(m.Values[0]);
        return true;
    }

    /// <summary>The enchanting methods of a base, or of a unique on it (the unique's own list when it has one): none for null.</summary>
    public IReadOnlyList<CraftEnchanting> Enchantings(CraftBase? b, CraftUnique? u = null) =>
        [.. (u?.Enchanting ?? b?.Enchanting ?? []).Where(e => Pools.GetValueOrDefault(e.Pool, []).Count > 0)];

    /// <summary>Adds an enchantment by a method. Among the mods from index <paramref name="first"/> on (a unique's own mods before it
    /// stay as they are, with their positions), the item keeps only enchantments of that method's pool; an enchantment of the same
    /// kind (a passive of the same value, else the same modifier group) is replaced; then the oldest go while the method's Max is
    /// reached. A passive's enchantments are renumbered so the i-th has the pool's i-th mod. Other mods stay as they are. A method
    /// with an empty pool, or with no room (<see cref="EffectiveMax"/> is 0), adds nothing.</summary>
    public void AddEnchantment(List<CraftedMod> mods, CraftEnchanting method, CraftedMod mod, int first = 0)
    {
        var pool = Pools.GetValueOrDefault(method.Pool, []);
        if (pool.Count == 0) return;
        first = Math.Clamp(first, 0, mods.Count);
        var inPool = pool.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var added = Mods.GetValueOrDefault(mod.Id);
        int max = EffectiveMax(method);
        if (max == 0) return;
        var own = mods.Skip(first).Where(m => m.Section == "enchant").ToList();
        var keep = own.Where(m => inPool.Contains(m.Id) && !SameKind(m, mod, method, added)).ToList();
        while (keep.Count >= max) keep.RemoveAt(0);
        var drop = own.Except(keep).ToHashSet();
        mods.RemoveAll(drop.Contains);
        mods.Add(new CraftedMod { Id = mod.Id, Section = "enchant", Values = [.. mod.Values] });
        if (method.Passives) NumberPassives(mods, first, pool, inPool, [], []);
    }

    /// <summary>Gives the enchantments of one passives pool (from index <paramref name="first"/> on, not yet claimed by another
    /// method) the pool's mods in order. One past the pool's size has no mod to take, so it goes: its own id would collide with a
    /// numbered one. <paramref name="used"/> holds the pool mods another method's numbering has already given out (methods with
    /// overlapping pools): they are not given twice, so the pool is counted without them.</summary>
    static void NumberPassives(List<CraftedMod> mods, int first, IReadOnlyList<CraftMod> pool, HashSet<string> ids, HashSet<CraftedMod> claimed,
        HashSet<string> used)
    {
        var enchants = mods.Skip(first).Where(m => m.Section == "enchant" && ids.Contains(m.Id) && !claimed.Contains(m)).ToList();
        var free = DistinctPool(pool).Where(m => !used.Contains(m.Id)).ToList();
        for (int i = 0; i < enchants.Count; i++)
        {
            claimed.Add(enchants[i]);
            if (i < free.Count)
            {
                enchants[i].Id = free[i].Id;
                used.Add(free[i].Id);
            }
            else mods.Remove(enchants[i]);
        }
    }

    /// <summary>A pool's mods with a repeated id left out (the first stands): one mod is one passive, however often the data lists it.</summary>
    internal static List<CraftMod> DistinctPool(IReadOnlyList<CraftMod> pool) => [.. pool.DistinctBy(m => m.Id, StringComparer.Ordinal)];

    /// <summary>How many enchantments an item can have by a method: its Max, but no more than the pool has kinds to take (a passive
    /// method: mods; another: modifier groups, as one of a group replaces the other), none when the pool is empty.</summary>
    public int EffectiveMax(CraftEnchanting method)
    {
        var pool = Pools.GetValueOrDefault(method.Pool, []);
        if (pool.Count == 0) return 0;
        int kinds = method.Passives ? DistinctPool(pool).Count : pool.Select(m => m is { Families.Count: > 0 } or { Stats.Count: > 0 } ? m.Group : m.Id).Distinct().Count();
        return Math.Max(0, Math.Min(method.Max, kinds));
    }

    /// <summary>Renumbers a passive method's enchantments (from index <paramref name="first"/> on) so the i-th has the pool's i-th mod:
    /// after one is removed or the order changes, there is no gap in the numbering.</summary>
    public void RenumberEnchantments(List<CraftedMod> mods, IEnumerable<CraftEnchanting> methods, int first = 0)
    {
        first = Math.Clamp(first, 0, mods.Count);
        // An enchantment is numbered by the first method that holds every enchantment and, when one does, also has room for them
        // all (below), so two methods with overlapping pools do not rewrite it twice.
        var claimed = new HashSet<CraftedMod>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var passiveMethods = methods.Where(e => e.Passives).ToList();
        var inAnyPool = passiveMethods.SelectMany(e => Pools.GetValueOrDefault(e.Pool, [])).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var held = mods.Skip(first).Where(m => m.Section == "enchant" && inAnyPool.Contains(m.Id)).ToList();
        bool Holds(CraftEnchanting method) => held.All(m => Pools.GetValueOrDefault(method.Pool, []).Any(p => p.Id == m.Id));
        bool Fits(CraftEnchanting method) => Holds(method) && held.Count <= DistinctPool(Pools.GetValueOrDefault(method.Pool, [])).Count;
        // A method whose pool has every enchantment and room for them all is the one they came from (as KeptEnchantments holds). Only when
        // no method has room (a passive past the pool, or a pool that lists a mod twice) does one that has them all number them, and the
        // surplus goes. A smaller pool never takes the enchantments of a larger one that fits.
        bool anyFits = held.Count > 0 && passiveMethods.Any(Fits);
        foreach (var method in passiveMethods)
        {
            var pool = Pools.GetValueOrDefault(method.Pool, []);
            var ids = pool.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            // A method whose pool lacks one of them is not the one they came from, so it does not number the ones it shares with another method's pool.
            if (held.Count > 0 && (!Holds(method) || (anyFits && !Fits(method)))) continue;
            NumberPassives(mods, first, pool, ids, claimed, used);
        }
    }

    /// <summary>Whether two enchantments of a method are of one kind (a passive of the same value, else the same modifier group), so an
    /// item takes one of them.</summary>
    public bool SameEnchantmentKind(CraftedMod existing, CraftedMod added, CraftEnchanting method) =>
        SameKind(existing, added, method, Mods.GetValueOrDefault(added.Id));

    /// <summary>Whether an enchantment is the same as the one being added: a passive of the same value, else the same group.</summary>
    bool SameKind(CraftedMod existing, CraftedMod added, CraftEnchanting method, CraftMod? addedMod)
    {
        if (method.Passives) return existing.Values.Count > 0 && added.Values.Count > 0 && existing.Values[0] == added.Values[0];
        var current = Mods.GetValueOrDefault(existing.Id);
        // A mod with no family and no stat has no group to share: it is the same only as itself, on either side.
        static bool Grouped(CraftMod? m) => m is { Families.Count: > 0 } or { Stats.Count: > 0 };
        return Grouped(current) && Grouped(addedMod) ? current!.Group == addedMod!.Group : existing.Id == added.Id;
    }

    /// <summary>The enchantments of a base's methods an item keeps when it changes to them: those of a pool of the new base's
    /// methods, all of them only when one method has them all and they fit its Max together with the enchantments the new item
    /// starts with (<paramref name="start"/>), else none.</summary>
    public List<CraftedMod> KeptEnchantments(CraftBase b, IEnumerable<CraftedMod> mods, IEnumerable<CraftedMod>? start = null)
    {
        var enchants = mods.Where(m => m.Section == "enchant").ToList();
        if (enchants.Count == 0) return [];
        var own = start?.Where(m => m.Section == "enchant").ToList() ?? [];
        foreach (var method in Enchantings(b))
        {
            var ids = Pools.GetValueOrDefault(method.Pool, []).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            if (!enchants.All(e => ids.Contains(e.Id))) continue;
            // An item has the enchantments of one method only: the ones it starts with must be of this pool as well.
            if (!own.All(s => ids.Contains(s.Id))) continue;
            // The new item's own enchantments of this pool count too (an enchantment it starts with is not kept a second time).
            // It is the same only with the same values: a passive enchantment of another value is another one, and takes a place.
            int total = own.Count + enchants.Count(e => !own.Any(s => SameEnchantment(s, e)));
            if (total <= EffectiveMax(method)) return enchants;
        }
        return [];
    }

    /// <summary>Whether two enchantments are the same one: the same mod with the same values (a passive enchantment of
    /// another value is another passive).</summary>
    public static bool SameEnchantment(CraftedMod a, CraftedMod b) => a.Id == b.Id && a.Values.SequenceEqual(b.Values);

    /// <summary>The mods of an item that changes to a base: what a new item of the base starts with, then the explicit
    /// modifiers the base can have and the enchantments it keeps (<see cref="KeptEnchantments"/>), except one the base
    /// starts with (the same mod and values: not kept twice). The passive enchantments are renumbered, so two of them do
    /// not share one mod.</summary>
    public List<CraftedMod> ModsOnBase(CraftBase b, IEnumerable<CraftedMod> mods)
    {
        var current = mods.ToList();
        var start = NewMods(b);
        var kept = current.Where(m => m.Section == "explicit" && b.Pools.Keys.Any(k => Pool(b, k, start).Any(p => p.Id == m.Id)))
            .Concat(KeptEnchantments(b, current, start).Where(k => !start.Any(s => s.Section == "enchant" && SameEnchantment(s, k))))
            .ToList();
        List<CraftedMod> result = [.. start, .. kept];
        RenumberEnchantments(result, Enchantings(b));
        return result;
    }

    /// <summary>The mods a new item of the base has: its enchantments with the base's values (a cluster jewel adds no
    /// passive without them), then its implicits at their best.</summary>
    public List<CraftedMod> NewMods(CraftBase b) =>
        [.. b.Enchants.Where(e => Mods.ContainsKey(e.Id)).Select(e => new CraftedMod { Id = e.Id, Section = "enchant", Values = [.. e.Values] }),
         .. b.Implicits.Select(Mods.GetValueOrDefault).OfType<CraftMod>().Select(m => NewMod(b, m, "implicit"))];

    /// <summary>A mod as it is added to an item of the base: an enchantment of the base with the base's values, any other
    /// at the top of its range.</summary>
    public static CraftedMod NewMod(CraftBase? b, CraftMod mod, string section) =>
        section == "enchant" && b?.Enchants.FirstOrDefault(e => e.Id == mod.Id) is { } enchant
            ? new() { Id = mod.Id, Section = section, Values = [.. enchant.Values] }
            : new() { Id = mod.Id, Section = section, Values = [.. mod.Stats.Select(s => Math.Max(s.Min, s.Max))] };

    /// <summary>The range of one value of a mod on an item of the base: the base's for one of its enchantments (the game's
    /// data gives a cluster jewel's passive count no range of its own), else the mod's.</summary>
    public static (int Min, int Max) Range(CraftBase? b, CraftedMod m, CraftMod mod, int index)
    {
        if (m.Section == "enchant" && b?.Enchants.FirstOrDefault(e => e.Id == m.Id) is { } enchant && index < enchant.Ranges.Count)
            return enchant.Ranges[index];
        var stat = mod.Stats[index];
        return (Math.Min(stat.Min, stat.Max), Math.Max(stat.Min, stat.Max));
    }

    /// <summary>The mod's tier among the pool's mods of its group: 1 the highest level.</summary>
    public int Tier(int pool, CraftMod mod)
    {
        lock (_tiers)
        {
            if (!_tiers.TryGetValue(pool, out var tiers))
            {
                tiers = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var group in Pools.GetValueOrDefault(pool, []).GroupBy(m => m.Group))
                {
                    int tier = 1;
                    foreach (var m in group.OrderByDescending(m => m.Level)) tiers[m.Id] = tier++;
                }
                _tiers[pool] = tiers;
            }
            return tiers.GetValueOrDefault(mod.Id, 1);
        }
    }

    /// <summary>The other tiers of a mod's group in the same pool, best first.</summary>
    public IReadOnlyList<CraftMod> Tiers(int pool, CraftMod mod) =>
        [.. Pools.GetValueOrDefault(pool, []).Where(m => m.Group == mod.Group).OrderByDescending(m => m.Level)];

    /// <summary>The lines the game shows for a mod: with these values, or its roll ranges ("(71-85) to maximum Life").</summary>
    public IReadOnlyList<string> Lines(CraftMod mod, IReadOnlyList<int>? values = null) => ModText.Lines(mod, Description, values, PassiveName);

    /// <summary>The name of the passive a passive mod's value is, or null when the catalog has no such passive.</summary>
    public string? PassiveName(int value) => Passives.GetValueOrDefault(value) is { } passive ? passive.Name : null;

    /// <summary>A passive's stat lines, worded as the game words them ("12% increased Fire Damage"), without "Allocates".</summary>
    public IReadOnlyList<string> PassiveLines(CraftPassive passive) => PassiveLines(passive, Description);

    internal static IReadOnlyList<string> PassiveLines(CraftPassive passive, Func<string, StatDescription?> description) =>
        [.. ModText.Lines(new CraftMod("", "", 0, 0, 0, [], [], passive.Stats), description, null)];
}

/// <summary>
/// The game's wording of a mod's stats from its stat descriptions (the server's Agents/docs/dev/item-crafter.md): each
/// description is used once, its first variant whose conditions the values meet gives the line, and handlers change a
/// value before it is shown.
/// </summary>
static class ModText
{
    public static IReadOnlyList<string> Lines(CraftMod mod, Func<string, StatDescription?> describe, IReadOnlyList<int>? values,
        Func<int, string?>? passive = null)
    {
        var lines = new List<string>();
        var done = new HashSet<StatDescription>(ReferenceEqualityComparer.Instance);
        foreach (var stat in mod.Stats)
        {
            if (describe(stat.Id) is not { } d || !done.Add(d)) continue;
            var ranges = d.Stats.Select(id =>
            {
                int i = IndexOf(mod, id);
                if (i < 0) return (0, 0);
                return values is null ? (mod.Stats[i].Min, mod.Stats[i].Max) : (i < values.Count ? (values[i], values[i]) : (mod.Stats[i].Min, mod.Stats[i].Max));
            }).ToArray();
            if (Format(d, ranges, passive) is { Length: > 0 } line) lines.AddRange(line.Split('\n'));
        }
        return lines;
    }

    static int IndexOf(CraftMod mod, string stat)
    {
        for (int i = 0; i < mod.Stats.Count; i++) if (mod.Stats[i].Id == stat) return i;
        return -1;
    }

    static readonly Regex Placeholder = new(@"\{(\d*)(?::([^}]*))?\}", RegexOptions.Compiled);

    /// <summary>The line for these values (min and max of each stat, the same for a rolled mod), or null when no variant
    /// applies (a value of 0 for a description that only words other values).</summary>
    internal static string? Format(StatDescription d, IReadOnlyList<(int Min, int Max)> ranges, Func<int, string?>? passive = null)
    {
        var variant = d.Variants.FirstOrDefault(v => Matches(v, ranges.Select(r => r.Max).ToList()))
            ?? d.Variants.FirstOrDefault(v => Matches(v, ranges.Select(r => r.Min).ToList()));
        if (variant is null) return null;
        // The game words this value as the passive of that number (a cluster jewel's "Added Small Passive Skills grant: …"),
        // which the catalog does not hold: no line, rather than the bare number.
        if (variant.Handlers.Any(h => h.Name == "tree_expansion_jewel_passive")) return null;
        int next = 0;
        // A line break in a description is written "\n", as in the client's file.
        return Placeholder.Replace(variant.Text.Replace("\\n", "\n"), m =>
        {
            int index = m.Groups[1].Length > 0 ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : next++;
            if (index >= ranges.Count) return m.Value;
            // A passive's value is the passive's name ("Allocates Twin Terrors"), or the number when the catalog has no such passive.
            if (variant.Handlers.Any(h => h.Stat == index + 1 && h.Name == "passive_hash"))
                return passive?.Invoke(ranges[index].Min) ?? ranges[index].Min.ToString(CultureInfo.InvariantCulture);
            bool plus = m.Groups[2].Value.StartsWith('+');
            var handlers = variant.Handlers.Where(h => h.Stat == index + 1).Select(h => h.Name).ToList();
            var (min, max) = ranges[index];
            double a = Handle(min, handlers, out int decimals, out bool fixedPoint), b = Handle(max, handlers, out _, out _);
            (a, b) = (Math.Min(a, b), Math.Max(a, b));
            string Number(double v) => v.ToString(fixedPoint ? "F" + decimals : "0." + new string('#', decimals), CultureInfo.InvariantCulture);
            if (a == b) return (plus && a > 0 ? "+" : "") + Number(a);
            if (a >= 0) return $"{(plus ? "+" : "")}({Number(a)}-{Number(b)})";
            if (b <= 0) return $"-({Number(-b)}-{Number(-a)})";
            return $"({Number(a)} to {Number(b)})";
        });
    }

    /// <summary>Every condition holds: "#" any, "5" exactly, "1|#" at least, "#|-1" at most, "1|5" between, "!0" not.</summary>
    static bool Matches(DescriptionVariant v, IReadOnlyList<int> values)
    {
        for (int i = 0; i < v.When.Count && i < values.Count; i++)
        {
            string c = v.When[i];
            int value = values[i];
            if (c == "#") continue;
            if (c.StartsWith('!')) { if (int.TryParse(c[1..], out int not) && value == not) return false; continue; }
            int bar = c.IndexOf('|');
            if (bar < 0) { if (int.TryParse(c, out int exact) && value != exact) return false; continue; }
            string lo = c[..bar], hi = c[(bar + 1)..];
            if (lo != "#" && int.TryParse(lo, out int min) && value < min) return false;
            if (hi != "#" && int.TryParse(hi, out int max) && value > max) return false;
        }
        return true;
    }

    /// <summary>A value through the description's handlers, and how many decimals it shows (fixed: always that many).</summary>
    static double Handle(int raw, IReadOnlyList<string> handlers, out int decimals, out bool fixedPoint)
    {
        double v = raw;
        decimals = 0;
        fixedPoint = false;
        foreach (string h in handlers)
        {
            (double factor, double add, int places) = h switch
            {
                "negate" => (-1, 0, 0),
                "negate_and_double" => (-2, 0, 0),
                "double" => (2, 0, 0),
                "times_twenty" => (20, 0, 0),
                "times_one_point_five" => (1.5, 0, 1),
                "30%_of_value" => (0.3, 0, 1),
                "60%_of_value" => (0.6, 0, 1),
                "plus_two_hundred" => (1, 200, 0),
                "multiplicative_damage_modifier" => (1, 100, 0),
                "divide_by_one_hundred_and_negate" => (-0.01, 0, 2),
                "permyriad_per_minute_to_%_per_second" => (1 / 6000d, 0, 2),
                "old_leech_percent" => (0.2, 0, 2),
                "old_leech_permyriad" => (1 / 500d, 0, 2),
                "locations_to_metres" => (0.1, 0, 1),
                "deciseconds_to_seconds" => (0.1, 0, 1),
                "divide_by_twenty_then_double_0dp" => (0.1, 0, 0),
                _ when h.StartsWith("divide_by_one_hundred", StringComparison.Ordinal) => (0.01, 0, 2),
                _ when h.StartsWith("divide_by_one_thousand", StringComparison.Ordinal) => (0.001, 0, 3),
                _ when h.StartsWith("per_minute_to_per_second", StringComparison.Ordinal) => (1 / 60d, 0, 1),
                _ when h.StartsWith("milliseconds_to_seconds", StringComparison.Ordinal) => (0.001, 0, 2),
                _ when h.StartsWith("divide_by_", StringComparison.Ordinal) => (1d / Divisor(h), 0, 1),
                _ => (1, 0, 0),
            };
            v = v * factor + add;
            decimals = Math.Max(decimals, places);
            // "_0dp", "_1dp", "_2dp" fix the decimals; "_if_required" only allows them.
            if (Regex.Match(h, @"_(\d)dp(_if_required)?$") is { Success: true } dp)
            {
                decimals = int.Parse(dp.Groups[1].Value, CultureInfo.InvariantCulture);
                fixedPoint = !dp.Groups[2].Success && decimals > 0;
            }
        }
        if (decimals == 0) v = Math.Round(v, MidpointRounding.ToZero);
        return Math.Round(v, decimals);
    }

    static double Divisor(string handler) => handler["divide_by_".Length..].Split('_')[0] switch
    {
        "two" => 2, "three" => 3, "four" => 4, "five" => 5, "six" => 6, "ten" => 10, "twelve" => 12, "fifteen" => 15,
        "twenty" => 20, "fifty" => 50, _ => 1,
    };
}
