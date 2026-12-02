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

    /// <summary>Items the client has and the catalog does not: earlier leagues' items, and a newer client's own.</summary>
    public IReadOnlyList<string> Unlisted { get; private set; } = [];

    string? _client;
    readonly Dictionary<string, bool> _words = new(StringComparer.Ordinal);

    /// <summary>Whether the client's program has this filter keyword: a newer client's, which Waypoint's own list lacks.</summary>
    public bool ClientHas(string keyword)
    {
        if (keyword.Length < 3 || !keyword.All(char.IsAsciiLetter)) return false;
        if (_words.TryGetValue(keyword, out bool known)) return known;
        try { known = _client is not null && File.Exists(_client) && Holds(_client, Encoding.Unicode.GetBytes($"\0{keyword}\0")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return _words[keyword] = known;
    }

    /// <summary>Whether a file holds these bytes, read in pieces that overlap by what could be cut between two.</summary>
    static bool Holds(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        byte[] buffer = new byte[1 << 16];
        int kept = 0;
        for (int read; (read = file.Read(buffer, kept, buffer.Length - kept)) > 0;)
        {
            var piece = buffer.AsSpan(0, kept + read);
            if (piece.IndexOf(bytes) >= 0) return true;
            kept = Math.Min(bytes.Length - 1, piece.Length);
            piece[^kept..].CopyTo(buffer);
        }
        return false;
    }

    /// <summary>Whether the client's tables were there to read. Without them every name counts as known.</summary>
    public bool Read => _names.ContainsKey(FilterNames.BaseType);

    /// <summary>The names of the client under <paramref name="root"/>, gem variants included ("Holy Hammers of Spirals": their
    /// names are in GemEffects). <paramref name="catalog"/> is what the base filter's own game knows.</summary>
    public static ClientItemNames Load(string? root, IReadOnlyCollection<string> catalog)
    {
        var names = new ClientItemNames();
        string folder = Path.Combine(root ?? "", TablesFolder);
        if (root is not { Length: > 0 } || !Directory.Exists(folder)) return names;
        // The filter knows only items of a class that has a category.
        var classes = Rows(folder, "ItemClasses", "_row", "Name", "ItemClassCategory").Where(c => c[2] is not null).ToDictionary(c => c[0]!, c => c[1]);
        var items = Rows(folder, "BaseItemTypes", "Name", "ItemClassesKey").Where(i => i[1] is { } c && classes.ContainsKey(c)).Select(i => i[0]).OfType<string>()
            .Where(i => i.Length > 0).Distinct().ToList();
        if (items.Count == 0) return names;
        names._client = Path.Combine(root, "Client", "Game.exe");
        names.Add(FilterNames.BaseType, items.Concat(Rows(folder, "GemEffects", "Name").Select(g => g[0]).OfType<string>().Where(g => g.Length > 0)));
        names.Add(FilterNames.Class, classes.Values.OfType<string>());
        names.Add(FilterNames.Mod, Rows(folder, "Mods", "Name").Select(m => m[0]).OfType<string>());
        names.Unlisted = [.. items.Except(catalog, StringComparer.OrdinalIgnoreCase).Where(i => !i.Contains('"') && !i.StartsWith('['))];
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

    /// <summary>These columns of a row <c>(1, 'It''s', NULL, '[2,3]')</c>: only they become strings, and the row is read no
    /// further than the last of them.</summary>
    static string?[] Cells(string line, int[] columns)
    {
        var found = new string?[columns.Length];
        int at = 1, last = columns.Max();
        for (int column = 0; column <= last && at < line.Length; column++)
        {
            while (at < line.Length && line[at] == ' ') at++;
            int start = at;
            bool text = at < line.Length && line[at] == '\'';
            if (text)
                for (at++; at < line.Length; at++)
                    if (line[at] == '\'')
                        if (at + 1 < line.Length && line[at + 1] == '\'') at++;
                        else break;
            int end = line.AsSpan(at).IndexOfAny(',', ')');
            int stop = end < 0 ? line.Length : at + end;
            for (int i = 0; i < columns.Length; i++)
                if (columns[i] == column)
                    found[i] = text ? line[(start + 1)..Math.Min(at, line.Length)].Replace("''", "'") : line.AsSpan(start, stop - start).TrimEnd() is "NULL" ? null : line[start..stop].TrimEnd();
            at = stop + 1;
        }
        return found;
    }

    /// <summary>A table's rows, these columns of each: <c>INSERT INTO "T" ("_row", ..., "Name", ...) VALUES</c>, then a row per line.</summary>
    static IEnumerable<string?[]> Rows(string folder, string table, params string[] columns)
    {
        string head = $"INSERT INTO \"{table}\" (";
        foreach (string file in Directory.GetFiles(folder, $"*_{table}.sql"))
        {
            int[] at = [];
            foreach (string line in File.ReadLines(file, Encoding.UTF8))
            {
                if (line.StartsWith("INSERT INTO", StringComparison.Ordinal))
                {
                    int end = line.IndexOf(") VALUES", StringComparison.Ordinal);
                    var all = line.StartsWith(head, StringComparison.Ordinal) && end > head.Length ? line[head.Length..end].Split(',').Select(c => c.Trim().Trim('"')).ToArray() : [];
                    at = [.. columns.Select(c => Array.IndexOf(all, c))];
                    continue;
                }
                if (at.Length == 0 || at.Min() < 0 || !line.StartsWith('(')) continue;
                yield return Cells(line, at);
            }
        }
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
    /// <summary>The 59 conditions of the 3.29.3 client's own table (its filter parser); a newer client's are looked up in it.</summary>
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
            if (!Conditions.Contains(word) && !names.ClientHas(word))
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
            if (values.Count == 0) { usable = false; continue; }
            var known = values.Where(v => names.Has(kind.Value, v.Trim('"'), op == "==")).ToList();
            if (known.Count == values.Count) { kept.Add(line); continue; }
            removed.UnionWith(values.Except(known).Select(v => v.Trim('"')));
            if (known.Count > 0) kept.Add($"{m.Groups["head"].Value.TrimEnd()} {string.Join(' ', known)} {m.Groups["comment"].Value}".TrimEnd());
            // None of the names exist here, so an item has zero of them: a condition that zero fulfils is always true.
            else if (!HoldsForNone(op, m.Groups["count"].Value)) usable = false;
        }
        return usable ? kept : null;
    }

    /// <summary>The first line of a rule the player typed that the client could not read, or null. Not every mistake is found.</summary>
    public static string? Unreadable(string text)
    {
        foreach (var part in FilterDocument.Parse(text).Parts)
        {
            if (part is FilterText { Raw: var raw } && raw.Trim() is { Length: > 0 } stray && stray[0] != '#') return stray;
            if (part is not FilterBlock { Disabled: false } block) continue;
            if (block.HeaderRest.Trim() is { Length: > 0 } rest && rest[0] != '#') return block.Action + block.HeaderRest;
            foreach (var line in block.Lines.Where(l => !l.IsBlank && !Shape(l.Keyword).IsMatch(l.Value))) return line.Text;
        }
        return null;
    }

    /// <summary>What can follow a keyword.</summary>
    static Regex Shape(string keyword) => keyword.ToLowerInvariant() switch
    {
        "continue" or "disabledropsound" or "enabledropsound" or "disabledropsoundifalertsound" or "enabledropsoundifalertsound" => Anything(),
        "setfontsize" or "settextcolor" or "setbordercolor" or "setbackgroundcolor" => Integers(),
        "rarity" => RarityValue(),
        "arealevel" or "itemlevel" or "droplevel" or "quality" or "stacksize" or "gemlevel" or "maptier" or "width" or "height" or "corruptedmods"
            or "basearmour" or "baseevasion" or "baseenergyshield" or "baseward" or "basedefencepercentile" or "enchantmentpassivenum" => Number(),
        _ => Something(),
    };

    [GeneratedRegex("")] private static partial Regex Anything();
    [GeneratedRegex(@"^\d+(\s+\d+){0,3}\s*(#.*)?$")] private static partial Regex Integers();
    [GeneratedRegex(@"^(==|=|!=|!|<=|>=|<|>)?\s*\d+(\s+\d+)*\s*(#.*)?$")] private static partial Regex Number();
    [GeneratedRegex(@"^(==|=|!=|!|<=|>=|<|>)?\s*(""?(Normal|Magic|Rare|Unique)""?\s*)+(#.*)?$")] private static partial Regex RarityValue();
    [GeneratedRegex("""^(?=[^#])[^"#]*("[^"]*"[^"#]*)*(#.*)?$""")] private static partial Regex Something();

    static bool HoldsForNone(string op, string count)
    {
        if (count.Length == 0) return op is "!" or "!=";
        int want = int.Parse(count, CultureInfo.InvariantCulture);
        return op switch { "<" => want > 0, "<=" => true, ">" => false, ">=" => want == 0, "!" or "!=" => want != 0, _ => want == 0 };
    }

    /// <summary>The line's first word outside a comment, "" for a blank or comment line.</summary>
    static string Word(string line)
    {
        int start = 0;
        while (start < line.Length && char.IsWhiteSpace(line[start])) start++;
        int end = start;
        while (end < line.Length && char.IsAsciiLetter(line[end])) end++;
        return end == start ? "" : line[start..end];
    }

    [GeneratedRegex(@"^(Set|Play|Custom|Enable|Disable|Minimap)")] private static partial Regex Style();
    [GeneratedRegex("""^(?<head>\s*[A-Za-z]+\s*(?<op>==|!=|<=|>=|=|<|>|!)?\s*((?<count>\d+)(?=\s))?)(?<values>("[^"]*"|[^#"])*)(?<comment>#.*)?$""")]
    private static partial Regex List();
    [GeneratedRegex("""
        "[^"]*"|[^\s"]+
        """)] private static partial Regex Token();
}

/// <summary>The player's own sound files, which sit in the game's filter folder: <c>CustomAlertSound "file" volume</c>.</summary>
public static class CustomSounds
{
    static readonly HashSet<string> Types = new([".mp3", ".wav"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The sound files in the filter folder and below it, by the path a filter names them with.</summary>
    public static List<string> In(string folder) => !Directory.Exists(folder) ? [] :
        [.. Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
            .Where(f => Types.Contains(Path.GetExtension(f))).Take(1000).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The file a line names, without its volume.</summary>
    public static string File(string value) => FilterSyntax.List(value).Values.FirstOrDefault() ?? "";

    /// <summary>The client refuses a filter whose sound file is missing, unless the line says it is optional: says so on every
    /// one, and returns the files that are not there.</summary>
    public static List<string> MakeOptional(FilterDocument filter, string folder)
    {
        var missing = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in filter.Blocks.Where(b => !b.Disabled))
            for (int i = 0; i < block.Lines.Count; i++)
            {
                var line = block.Lines[i];
                if (!line.Keyword.StartsWith("CustomAlertSound", StringComparison.OrdinalIgnoreCase)) continue;
                if (!System.IO.File.Exists(Path.Combine(folder, File(line.Value)))) missing.Add(File(line.Value));
                if (!line.Keyword.EndsWith("Optional", StringComparison.OrdinalIgnoreCase)) block.Lines[i] = new FilterLine("CustomAlertSoundOptional", line.Value);
            }
        return [.. missing];
    }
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
        // Every item a type of theirs has in a tier of ours: one in none is one its patch does not have, or tiers elsewhere, and stays put.
        var listed = file.Blocks.Where(b => b.Key is { } k && ours.ContainsKey(k)).GroupBy(b => b.Type!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.SelectMany(Items).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules.DistinctBy(r => r.Id))
        {
            if (!theirs.TryGetValue(rule.Key, out var their) || !ours.TryGetValue(rule.Key, out var our)) continue;
            var change = new RuleChange();
            if (State(their) != State(our)) change.Visibility = State(their);
            // The editor's word for a player's sound is the plain one; the written filter has the optional.
            if (their.Find("CustomAlertSoundOptional") is { } sound) { their.Set("CustomAlertSoundOptional", null); their.Set("CustomAlertSound", sound.Value); }
            foreach (string keyword in their.Lines.Concat(our.Lines).Select(l => l.Keyword).Where(k => k != "Continue" && FilterSyntax.IsAction(k)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (their.Find(keyword)?.Value is var value && Plain(value) != Plain(our.Find(keyword)?.Value)) change.Lines[keyword] = value;
            if (rule.TierList is not null && rule.TierStat == "BaseType" && their.Find("BaseType") is not null)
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

/// <summary>
/// Keeps in sight what the base filter's game does not drop but LocalExile may, through a mod or with a newer client: the
/// client's items that the base's catalog lacks (<see cref="ClientItemNames.Unlisted"/>) and the states earlier leagues gave items. NeverSink's later rules hide such an
/// item as gear it has no rule for. A Hide rule that names one of the items itself still hides it.
/// </summary>
public static class LegacyItems
{
    /// <summary>True/False conditions of the 3.29.3 client for states its own leagues no longer give.</summary>
    static readonly string[] States = ["SynthesisedItem", "HasCruciblePassiveTree", "Scourged", "ShapedMap", "ElderMap", "MirageMap", "AlternateQuality"];

    static readonly string[] Look =
        ["SetFontSize 42", "SetTextColor 255 255 255 255", "SetBorderColor 200 120 255 255", "SetBackgroundColor 70 25 110 240", "PlayEffect Purple Temp", "MinimapIcon 1 Purple Diamond"];

    public static void KeepShown(FilterDocument filter, ClientItemNames names)
    {
        static bool Hides(object part) => part is FilterBlock { Disabled: false, Action: "Hide" };
        var hidden = filter.Parts.Where(Hides).Cast<FilterBlock>().ToList();
        var named = hidden.Where(b => b.Find("BaseType") is not null).SelectMany(b => FilterSyntax.List(b.Find("BaseType")!.Value).Values).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Before the first rule that hides anything; uniques keep their own tiers up to the first that hides uniques.
        Insert(filter.Parts.FindIndex(p => Hides(p) && ((FilterBlock)p).Find("Rarity")?.Value.Contains("Unique") == true),
            States.Where(s => !s.EndsWith("Map") && s != "AlternateQuality").Select(s => Rule("states", $"{s} True", "Rarity Unique")));
        Insert(filter.Parts.FindIndex(Hides),
            names.Unlisted.Where(n => !named.Contains(n)).Chunk(150).Select(c => Rule("items", $"BaseType == {FilterSyntax.Quote("", c)}"))
                .Concat(States.Select(s => s == "AlternateQuality" ? Rule("states", $"{s} True") : Rule("states", $"{s} True", "Rarity <= Rare"))));

        void Insert(int at, IEnumerable<FilterBlock> rules)
        {
            if (at >= 0) filter.Parts.InsertRange(at, rules.SelectMany((r, i) => i == 0 ? new object[] { r } : [new FilterText(""), r]));
        }
        static FilterBlock Rule(string tier, params string[] conditions)
        {
            var block = new FilterBlock { HeaderRest = $" # LocalExile: not a drop this filter knows, kept in sight $type->localexile $tier->{tier}" };
            block.Lines.AddRange(conditions.Concat(Look).Select(l => l.Split(' ', 2)).Select(l => new FilterLine(l[0], l[1])));
            return block;
        }
    }
}
