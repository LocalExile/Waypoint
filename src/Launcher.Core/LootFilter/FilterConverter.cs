using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Launcher.Core.LootFilter;

/// <summary>The lists of names a filter line can hold that the client checks: it refuses the whole filter over one it lacks.</summary>
public enum FilterNames { BaseType, Class, Mod }

/// <summary>
/// The item names of the checkout's client: the Name column of its BaseItemTypes, ItemClasses and Mods tables, read from the
/// client tables as SQL (<c>sql/updates/client/*_&lt;Table&gt;.sql</c>), which a release carries as a source checkout does.
/// </summary>
public sealed class ClientItemNames
{
    const string TablesFolder = "sql/updates/client";

    readonly Dictionary<FilterNames, (HashSet<string> Set, string Joined)> _names = [];

    /// <summary>The names of the client under <paramref name="root"/>, with the catalog's own bases: the gem variants
    /// ("Holy Hammers of Spirals") are items to the filter but have no row of their own in BaseItemTypes.</summary>
    public static ClientItemNames Load(string? root, IReadOnlyCollection<string> catalog)
    {
        var names = new ClientItemNames();
        string folder = Path.Combine(root ?? "", TablesFolder);
        bool tables = root is { Length: > 0 } && Directory.Exists(folder);
        foreach (var (kind, table) in new[] { (FilterNames.BaseType, "BaseItemTypes"), (FilterNames.Class, "ItemClasses"), (FilterNames.Mod, "Mods") })
            if (tables && ReadNames(folder, table) is { Count: > 0 } set) names.Add(kind, set);
        names.Add(FilterNames.BaseType, names.All(FilterNames.BaseType).Concat(catalog).ToList());
        return names;
    }

    public static ClientItemNames From(IEnumerable<string> baseTypes, IEnumerable<string> classes, IEnumerable<string> mods)
    {
        var names = new ClientItemNames();
        names.Add(FilterNames.BaseType, baseTypes);
        names.Add(FilterNames.Class, classes);
        names.Add(FilterNames.Mod, mods);
        return names;
    }

    void Add(FilterNames kind, IEnumerable<string> values)
    {
        var set = new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
        _names[kind] = (set, "\n" + string.Join("\n", set) + "\n");
    }

    public IEnumerable<string> All(FilterNames kind) => _names.TryGetValue(kind, out var n) ? n.Set : [];

    /// <summary>Whether the client has <paramref name="value"/>: the whole name with <c>==</c>, otherwise any name containing
    /// it, letter case aside, as the game matches. A kind whose names are not known keeps every value.</summary>
    public bool Has(FilterNames kind, string value, bool exact) =>
        !_names.TryGetValue(kind, out var n) || (exact ? n.Set.Contains(value) : n.Joined.Contains(value, StringComparison.OrdinalIgnoreCase));

    static readonly Regex Cell = new(@"\s*('(?:[^']|'')*'|[^,]*)\s*(,|$)", RegexOptions.Compiled);

    /// <summary>One table's Name column: <c>INSERT INTO "T" ("_row", ..., "Name", ...) VALUES</c>, then a row per line.</summary>
    static HashSet<string> ReadNames(string folder, string table)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string head = $"INSERT INTO \"{table}\" (";
        foreach (string file in Directory.GetFiles(folder, $"*_{table}.sql"))
        {
            int index = -1;
            foreach (string line in File.ReadLines(file, Encoding.UTF8))
            {
                if (line.StartsWith("INSERT INTO", StringComparison.Ordinal))
                {
                    int end = line.IndexOf(") VALUES", StringComparison.Ordinal);
                    index = line.StartsWith(head, StringComparison.Ordinal) && end > head.Length
                        ? Array.IndexOf(line[head.Length..end].Split(',').Select(c => c.Trim().Trim('"')).ToArray(), "Name") : -1;
                    continue;
                }
                if (index < 0 || !line.StartsWith('(')) continue;
                int at = 1;
                string cell = "";
                for (int k = 0; k <= index; k++)
                {
                    var m = Cell.Match(line, at);
                    cell = m.Groups[1].Value;
                    at = m.Index + m.Length;
                }
                if (cell.Length > 2 && cell[0] == '\'') set.Add(cell[1..^1].Replace("''", "'"));
            }
        }
        return set;
    }
}

/// <summary>A filter made loadable: its text, the names taken out and the rules turned off.</summary>
public sealed record FilterConversion(string Text, IReadOnlyCollection<string> Removed, int DisabledRules);

/// <summary>
/// Makes a filter written for another patch load in the LocalExile client, which refuses a filter over one item, class or
/// modifier it lacks or one condition it doesn't know. Those names leave their lists; a rule left with an empty list, or
/// with an unknown condition, is commented out; an unknown style line goes. Everything else stays as it is.
/// </summary>
public static partial class FilterConverter
{
    /// <summary>The 59 conditions of the 3.29.3 client's own table (its filter parser).</summary>
    static readonly HashSet<string> Conditions = new(StringComparer.OrdinalIgnoreCase)
    {
        "AreaLevel", "ItemLevel", "DropLevel", "Quality", "Rarity", "Class", "BaseType", "LinkedSockets", "SocketGroup", "Sockets",
        "Height", "Width", "HasExplicitMod", "HasImplicitMod", "AnyEnchantment", "HasEnchantment", "EnchantmentPassiveNode",
        "EnchantmentPassiveNum", "StackSize", "GemLevel", "AlternateQuality", "Replica", "Identified", "Corrupted", "CorruptedMods",
        "Mirrored", "ElderItem", "ShaperItem", "HasInfluence", "FracturedItem", "SynthesisedItem", "ShapedMap", "ElderMap",
        "BlightedMap", "UberBlightedMap", "MapTier", "HasSearingExarchImplicit", "HasEaterOfWorldsImplicit", "ArchnemesisMod",
        "Scourged", "TransfiguredGem", "HasCruciblePassiveTree", "BaseDefencePercentile", "BaseArmour", "BaseEnergyShield",
        "BaseEvasion", "BaseWard", "ZanaMemory", "MemoryStrands", "Imbued", "Foulborn", "Vestigial", "UnidentifiedItemTier",
        "Exceptional", "MirageMap", "TwiceCorrupted", "IsVaalUnique", "HasVaalUniqueMod", "AlwaysShow",
    };

    public static FilterConversion Convert(string text, ClientItemNames names)
    {
        string newLine = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Replace("\r", "").Split('\n');
        var output = new List<string>(lines.Length);
        var removed = new SortedSet<string>(StringComparer.Ordinal);
        int disabled = 0;
        for (int i = 0; i < lines.Length;)
        {
            if (Word(lines[i]) is not ("Show" or "Hide" or "Minimal")) { output.Add(lines[i++]); continue; }
            // A rule runs to the next top-level word; the blank and comment lines after its last line stay outside it.
            int end = i + 1;
            while (end < lines.Length && Word(lines[end]) is not ("Show" or "Hide" or "Minimal" or "Import")) end++;
            int last = end;
            while (last > i + 1 && Word(lines[last - 1]).Length == 0) last--;
            var block = lines[i..last];
            if (Rule(block, names, removed) is { } kept) output.AddRange(kept);
            else
            {
                disabled++;
                output.Add("# [LocalExile] rule turned off: it needs something this client does not have");
                output.AddRange(block.Select(l => "#" + l));
            }
            output.AddRange(lines[last..end]);
            i = end;
        }
        return new FilterConversion(string.Join(newLine, output), removed, disabled);
    }

    /// <summary>The rule's lines as the client takes them, or null when it can match nothing here.</summary>
    static List<string>? Rule(string[] block, ClientItemNames names, SortedSet<string> removed)
    {
        var kept = new List<string> { block[0] };
        bool usable = true;
        foreach (string line in block[1..])
        {
            string word = Word(line);
            if (word.Length == 0 || FilterSyntax.IsAction(word)) { kept.Add(line); continue; }
            if (!Conditions.Contains(word))
            {
                // An unknown style is only a look. Anything else decides what matches, and the rule goes with it.
                if (!Style().IsMatch(word)) usable = false;
                continue;
            }
            FilterNames? kind = word.ToLowerInvariant() switch
            {
                "basetype" => FilterNames.BaseType, "class" => FilterNames.Class, "hasexplicitmod" => FilterNames.Mod, _ => null,
            };
            if (kind is null) { kept.Add(line); continue; }
            var m = List().Match(line);
            string op = m.Groups["op"].Value;
            var values = Token().Matches(m.Groups["values"].Value).Select(v => v.Value).ToList();
            var known = values.Where(v => names.Has(kind.Value, v.Trim('"'), op == "==")).ToList();
            if (known.Count == values.Count) { kept.Add(line); continue; }
            removed.UnionWith(values.Except(known).Select(v => v.Trim('"')));
            if (known.Count > 0) kept.Add($"{m.Groups["head"].Value.TrimEnd()} {string.Join(' ', known)} {m.Groups["comment"].Value}".TrimEnd());
            // None of the names exist here, so an item has zero of them: a condition that zero fulfils is always true.
            else if (!HoldsForNone(op, m.Groups["count"].Value)) usable = false;
        }
        return usable ? kept : null;
    }

    static bool HoldsForNone(string op, string count)
    {
        if (count.Length == 0) return op is "!" or "!=";
        int want = int.Parse(count, CultureInfo.InvariantCulture);
        return op switch { "<" => want > 0, "<=" => true, ">" => false, ">=" => want == 0, "!" or "!=" => want != 0, _ => want == 0 };
    }

    /// <summary>The line's first word outside a comment, "" for a blank or comment line.</summary>
    static string Word(string line) => FirstWord().Match(line).Groups[1].Value;

    [GeneratedRegex(@"^\s*([A-Za-z]+)")] private static partial Regex FirstWord();
    [GeneratedRegex(@"^(Set|Play|Custom|Enable|Disable|Minimap)")] private static partial Regex Style();
    [GeneratedRegex("""^(?<head>\s*[A-Za-z]+\s*(?<op>==|!=|<=|>=|=|<|>|!)?\s*((?<count>\d+)(?=\s))?)(?<values>("[^"]*"|[^#"])*)(?<comment>#.*)?$""")]
    private static partial Regex List();
    [GeneratedRegex("""
        "[^"]*"|[^\s"]+
        """)] private static partial Regex Token();
}

/// <summary>
/// Opens a FilterBlade or NeverSink filter in the editor: its rules carry the same tags as the editor's own base, so what
/// differs between the two is what the player chose. Looks, Show/Hide and item tiers come over, while the items, rules and
/// tiers only the 3.29 base has stay as they are, which a converted newer filter would lose.
/// </summary>
public static partial class FilterImport
{
    /// <summary>Whether enough of the file's rules are the base's own, by tag, for it to open in the editor.</summary>
    public static bool Opens(FilterDocument file, FilterDocument @base) =>
        file.ByKey().Keys.Intersect(@base.ByKey().Keys, StringComparer.OrdinalIgnoreCase).Count() >= 100;

    /// <summary>The strictness the file names in its header ("# TYPE:     3-STRICT").</summary>
    public static string Strictness(string text) =>
        TypeLine().Match(text) is { Success: true } m && FilterSources.Strictness.FirstOrDefault(s => s.Id[0] == m.Groups[1].Value[0]).Id is { } id ? id : "1-REGULAR";

    public static FilterCustomization Read(FilterDocument file, FilterDocument @base, IEnumerable<OptionRule> rules, ClientItemNames names)
    {
        var result = new FilterCustomization();
        var theirs = file.ByKey();
        var ours = @base.ByKey();
        // Every item a type of theirs tiers anywhere: one it names in no tier is one its patch does not have, and stays put.
        var listed = file.Blocks.Where(b => b.Type is not null).GroupBy(b => b.Type!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.SelectMany(Items).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules.DistinctBy(r => r.Id))
        {
            if (!theirs.TryGetValue(rule.Key, out var their) || !ours.TryGetValue(rule.Key, out var our)) continue;
            var change = new RuleChange();
            if (State(their) != State(our)) change.Visibility = State(their);
            foreach (string keyword in their.Lines.Concat(our.Lines).Select(l => l.Keyword).Where(k => k != "Continue" && FilterSyntax.IsAction(k)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (their.Find(keyword)?.Value is var value && Plain(value) != Plain(our.Find(keyword)?.Value)) change.Lines[keyword] = value;
            if (rule.TierList is not null && rule.TierStat == "BaseType" && their.Find("BaseType") is not null && our.Find("BaseType") is not null)
            {
                var items = Items(their).Where(i => names.Has(FilterNames.BaseType, i, rule.TierFlags.Contains('O')))
                    .Concat(Items(our).Where(i => !listed[their.Type!].Contains(i))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (!items.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(Items(our))) change.Items = items;
            }
            if (!change.IsEmpty) result.Rules[rule.Id] = change;
        }
        // The player's own rules have no tags; each keeps its place, before the next rule that the base has too.
        var blocks = file.Blocks.ToList();
        for (int i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is not { Key: null, Disabled: false }) continue;
            var text = new[] { blocks[i].Action }.Concat(blocks[i].Lines.Where(l => !l.IsBlank).Select(l => "\t" + l.Text));
            var own = FilterConverter.Convert(string.Join('\n', text), names);
            if (own.DisabledRules == 0)
                result.OwnRules.Add(new OwnRule { Text = own.Text, Before = blocks.Skip(i + 1).FirstOrDefault(b => b.Key is { } k && ours.ContainsKey(k))?.Key ?? "" });
        }
        return result;
    }

    static string State(FilterBlock block) => block.Disabled ? "Disable" : block.Action;
    static List<string> Items(FilterBlock block) => block.Find("BaseType") is { } line ? FilterSyntax.List(line.Value).Values : [];
    /// <summary>A value without its spacing and trailing comment.</summary>
    static string? Plain(string? value) => value is null ? null : string.Join(' ', value.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"^#\s*TYPE:\s*(\d)", RegexOptions.Multiline)] private static partial Regex TypeLine();
}
