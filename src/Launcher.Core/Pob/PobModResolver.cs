using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Waypoint.Pob;

// ---------------------------------------------------------------------------
// NativeModText (PR #114: stat.Name + fixed global stats without description hidden)
// ---------------------------------------------------------------------------

internal static class NativeModText
{
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    internal static readonly Regex Number = new(@"([+-]?)\((-?\d+(?:\.\d+)?)-(-?\d+(?:\.\d+)?)\)|[+-]?\d+(?:\.\d+)?", RegexOptions.CultureInvariant);
    static readonly Regex Placeholder = new(@"\{(\d*)(?::([^}]+))?\}", RegexOptions.CultureInvariant);

    public sealed record Binding(int Stat, double Scale, double Literal = 0, int? Precision = null);
    public sealed record Condition(int Stat, string Text);

    public sealed record Pattern(string Id, string[] Lines, int[] Defaults, Binding[] Bindings, Condition[] Conditions)
    {
        public int[]? Values(double[] numbers)
        {
            if (numbers.Length != Bindings.Length) return null;
            var values = Defaults.ToArray();
            var assigned = new Dictionary<int, int>();
            for (int n = 0; n < numbers.Length; n++)
            {
                var b = Bindings[n];
                if (b.Stat < 0)
                {
                    if (Math.Abs(numbers[n] - b.Literal) > 1e-6) return null;
                    continue;
                }
                double native = numbers[n] / b.Scale;
                if (!double.IsFinite(native) || native < int.MinValue || native > int.MaxValue) return null;
                if (Math.Abs(native - Math.Round(native)) > 1e-5)
                {
                    if (b.Precision is not int precision) return null;
                    double chosen = Math.Round(native);
                    double tolerance = Math.Pow(10, -precision) / 2 + 1e-9;
                    bool Displays(double value) => Math.Abs(value * b.Scale - numbers[n]) < tolerance;
                    if (!Displays(chosen) || Displays(chosen - 1) || Displays(chosen + 1)) return null;
                    native = chosen;
                }
                int value = checked((int)Math.Round(native));
                if (assigned.TryGetValue(b.Stat, out int previous) && previous != value) return null;
                assigned[b.Stat] = values[b.Stat] = value;
            }
            return Conditions.All(c => Holds(c.Text, c.Stat < 0 ? 0 : values[c.Stat])) ? values : null;
        }
    }

    sealed record Fragment(string Text, Binding[] Bindings);
    sealed record State(int[] Low, int[] High, HashSet<string> Done, List<Fragment> Fragments, List<Condition> Conditions);

    public static IReadOnlyList<Pattern> Build(PobDataContext ctx, IEnumerable<ModCatalog.Mod>? mods = null, bool reflected = false)
    {
        var descriptions = StatDescriptions.Load(ctx);
        if (descriptions.All.Count == 0)
            throw new InvalidDataException("Missing stat descriptions in data/client.db (or data/stat-descriptions.txt).");

        var byStat = descriptions.All.SelectMany(d => d.Stats.Select(s => (Stat: s, Description: d)))
            .ToLookup(p => p.Stat, p => p.Description);
        var result = new List<Pattern>();

        void AddPatterns(ModCatalog.Mod mod, bool relaxed)
        {
            var positions = mod.Stats.Select((s, i) => (Id: s.Name, i))
                .GroupBy(x => x.Id)
                .ToDictionary(g => g.Key, g => g.Last().i);
            // Reflection can reverse a scalable affix. Include both wording variants from
            // the stat description, while keeping fixed flags and hidden stats intact.
            bool Reversible(ModCatalog.ModStat stat) => stat.Scalable && (stat.Min != stat.Max ||
                byStat[stat.Name].Any(d => d.Stats.Count == 1 && d.Variants.Any(v => Placeholder.IsMatch(v.Text))));
            // A modifier with a "local_display_" stat shows that line on the item; its other stats (the aura or buff
            // it grants, a consumed-gem count) can have lines of their own that the item does not show. Word it both
            // ways.
            bool Display(ModCatalog.ModStat s) => s.Name.StartsWith("local_display_", StringComparison.Ordinal);
            bool[] passes = mod.Stats.Any(Display) && mod.Stats.Any(s => !Display(s) && s.Min == s.Max) ? [false, true] : [false];
            foreach (bool displayOnly in passes)
            {
            var states = new List<State>
            {
                relaxed
                    ? new([-int.MaxValue], [int.MaxValue], [], [], [])
                    : new(mod.Stats.Select(s => Math.Min(s.Min, s.Max)).ToArray(),
                        mod.Stats.Select(s => Math.Max(s.Min, s.Max)).ToArray(), [], [], []),
            };
            if (reflected && mod.GenerationType is 1 or 2 && mod.Domain is 1 or 9 or 28 && mod.Stats.Any(Reversible))
                states.Add(new(mod.Stats.Select(s => Reversible(s) ? -int.MaxValue : Math.Min(s.Min, s.Max)).ToArray(),
                    mod.Stats.Select(s => Reversible(s) ? int.MaxValue : Math.Max(s.Min, s.Max)).ToArray(), [], [], []));

            string? presence = null;
            foreach (var stat in mod.Stats)
            {
                // A fixed stat that is no display line can be left out of the item (the aura it grants) or shown as a line
                // of its own (Flashfire Blade's cooldown line): word it both ways.
                List<State>? skipped = null;
                if (displayOnly && !Display(stat) && stat.Min == stat.Max)
                    skipped = [.. states.Select(s => s with { Done = new HashSet<string>(s.Done) { stat.Name } })];
                // The client wraps the displayed stat with a condition from ClientStrings.
                // Its second, local stat is a fixed flag and has no stat description of its own.
                if (mod.GenerationType is 28 or 29 && stat.Min == 1 && stat.Max == 1 && stat.Name is
                    "local_influence_mod_requires_unique_monster_presence" or "local_influence_mod_requires_celestial_boss_presence")
                {
                    presence = stat.Name == "local_influence_mod_requires_unique_monster_presence"
                        ? "While a Unique Enemy is in your Presence, " : "While a Pinnacle Atlas Boss is in your Presence, ";
                    continue;
                }
                var next = new List<State>();
                foreach (var state in states)
                {
                    if (state.Done.Contains(stat.Name)) { next.Add(state); continue; }
                    int at = positions[stat.Name];
                    // The Abyss jewels' size, start-distance and notable flags have no line of their own.
                    if ((stat.Name is "local_jewel_effect_base_radius" or "dummy_stat_display_nothing"
                            or "number_of_stackable_unique_jewels"
                        || stat.Name.StartsWith("local_unique_jewel_passive_tree_abyss_", StringComparison.Ordinal)
                        || stat.Name == "local_unique_jewel_x_abyss_ascendancy_notables")
                        && state.Low[at] == state.High[at])
                    {
                        next.Add(state with { Done = new HashSet<string>(state.Done) { stat.Name } });
                        continue;
                    }
                    // A stat fixed at zero is not on the item, so its own line never shows ("+0 to Level of all Raise
                    // Zombie Gems" beside an elevated "+2 to Level of all Raise Spectre Gems").
                    if (state.Low[at] == 0 && state.High[at] == 0 && byStat[stat.Name].All(d => d.Stats.Count == 1))
                    {
                        next.Add(state with { Done = new HashSet<string>(state.Done) { stat.Name } });
                        continue;
                    }
                    // Fixed global stats with no description (e.g. grant_focus_skill on Jun unveiled mods) are hidden.
                    bool hidden = state.Low[at] == state.High[at] && (stat.Name == "local_jewel_effect_base_radius"
                        || state.Low[at] == 0 || !stat.Local && !byStat[stat.Name].Any());
                    bool rendered = false;
                    // A stat can have several descriptions with different wordings ("Your Offerings have N% increased
                    // Effect" and "N% increased effect of Offerings"): each wording is one way the item shows the line.
                    var wordings = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var description in byStat[stat.Name])
                    {
                        foreach (var variant in description.Variants)
                        {
                            int[] low = state.Low.ToArray(), high = state.High.ToArray();
                            var conditions = state.Conditions.ToList();
                            bool valid = true;
                            // The relaxed pass only adds the wordings the mod's own fixed value does not reach.
                            if (relaxed && description.Stats.Count == 1)
                            {
                                int own = mod.Stats[0].Min, ownHigh = mod.Stats[0].Max;
                                if (Restrict(variant.Conditions[0], ref own, ref ownHigh)) continue;
                            }
                            for (int i = 0; i < description.Stats.Count; i++)
                            {
                                int position = positions.GetValueOrDefault(description.Stats[i], -1);
                                string condition = variant.Conditions[i];
                                if (position < 0) valid &= Holds(condition, 0);
                                else valid &= Restrict(condition, ref low[position], ref high[position]);
                                conditions.Add(new(position, condition));
                            }
                            if (!valid || Render(variant, description.Stats, positions, low, high) is not { } fragment
                                || !wordings.Add(fragment.Text)) continue;
                            var done = new HashSet<string>(state.Done);
                            done.UnionWith(description.Stats);
                            next.Add(new(low, high, done, [.. state.Fragments, fragment], conditions));
                            rendered = true;
                        }
                    }
                    if (!rendered && hidden)
                        next.Add(state with { Done = new HashSet<string>(state.Done) { stat.Name } });
                }
                if (skipped is not null) next.AddRange(skipped);
                states = next;
                if (states.Count == 0) break;
            }

            foreach (var state in states)
            {
                if (state.Fragments.Count == 0) continue;
                var bindings = state.Fragments.SelectMany(f => f.Bindings).ToArray();
                // A unique's roll that its line never shows (Hallowing Flame's magnitude) takes the middle of its
                // range, as PoB does for a roll it has no number for.
                var hidden = Enumerable.Range(0, mod.Stats.Count)
                    .Where(i => state.Low[i] != state.High[i] && !bindings.Any(b => b.Stat == i)).ToArray();
                if (hidden.Length > 0 && (mod.GenerationType != 3 || relaxed))
                    continue;
                var defaults = state.Low.ToArray();
                foreach (int i in hidden) defaults[i] = (int)(((long)state.Low[i] + state.High[i]) / 2);
                result.Add(new Pattern(
                    mod.Id,
                    state.Fragments.SelectMany(f => ((presence ?? "") + f.Text).Replace("\\n", "\n").Split('\n')).ToArray(),
                    defaults,
                    bindings,
                    state.Conditions.ToArray()));
            }
            }
        }

        foreach (var mod in mods ?? ctx.Mods.All)
        {
            AddPatterns(mod, false);
            // A unique's fixed value can sit outside the wording its description gives that value (3.29 made
            // Lightpoacher's 82% chance a guaranteed one), while the PoB export still shows the old roll: read it
            // anyway.
            if (mod.GenerationType == 3 && mod.Stats is [{ Min: var min, Max: var max }] && min == max)
                AddPatterns(mod, true);
        }
        return result;
    }

    static Fragment? Render(StatDescriptions.Variant variant, IReadOnlyList<string> stats,
        Dictionary<string, int> positions, int[] low, int[] high)
    {
        var scales = Enumerable.Repeat(1d, stats.Count).ToArray();
        var precision = new int?[stats.Count];
        foreach (var (name, index) in variant.Handlers)
        {
            if (name == "canonical_stat") continue;
            if (index < 1 || index > scales.Length) return null;
            double? factor = name switch
            {
                "negate" => -1,
                "divide_by_one_hundred" or "divide_by_one_hundred_2dp_if_required" or "divide_by_one_hundred_2dp" => .01,
                "divide_by_one_hundred_and_negate" => -.01,
                // Life and Energy Shield lost per minion: 3000 permyriad per minute is 0.5% per second.
                "permyriad_per_minute_to_%_per_second" => 1d / 6000,
                "negate_and_double" => -2,
                "per_minute_to_per_second" or "per_minute_to_per_second_2dp" or "per_minute_to_per_second_0dp"
                    or "per_minute_to_per_second_1dp" or "per_minute_to_per_second_2dp_if_required" => 1d / 60,
                "milliseconds_to_seconds" or "milliseconds_to_seconds_2dp" or "milliseconds_to_seconds_2dp_if_required"
                    or "milliseconds_to_seconds_0dp" or "milliseconds_to_seconds_1dp" => .001,
                "divide_by_ten" or "divide_by_ten_0dp" or "divide_by_ten_1dp" or "divide_by_ten_1dp_if_required"
                    or "deciseconds_to_seconds" or "locations_to_metres" or "divide_by_twenty_then_double_0dp" => .1,
                "divide_by_three" => 1d / 3,
                "divide_by_four" => .25,
                "divide_by_twelve" => 1d / 12,
                "divide_by_fifteen_0dp" => 1d / 15,
                "divide_by_twenty" => .05,
                "times_one_point_five" => 1.5,
                "divide_by_two_0dp" => .5,
                "divide_by_five" => .2,
                "divide_by_one_thousand" => .001,
                "double" => 2,
                "times_twenty" => 20,
                _ => null,
            };
            if (factor is null) return null;
            scales[index - 1] *= factor.Value;
            if (name.Contains("2dp", StringComparison.Ordinal)) precision[index - 1] = 2;
            else if (name.Contains("1dp", StringComparison.Ordinal)) precision[index - 1] = 1;
            else if (name.Contains("0dp", StringComparison.Ordinal)) precision[index - 1] = 0;
            else if (name == "per_minute_to_per_second") precision[index - 1] = 2;
            else if (name == "permyriad_per_minute_to_%_per_second") precision[index - 1] = 1;
        }

        var output = new StringBuilder();
        var bindings = new List<Binding>();

        void Literal(string text)
        {
            output.Append(text);
            foreach (Match number in Number.Matches(text))
                bindings.Add(new(-1, 1, double.Parse(number.Value, NumberStyles.Float, Invariant)));
        }

        int end = 0, automatic = 0;
        foreach (Match placeholder in Placeholder.Matches(variant.Text))
        {
            Literal(variant.Text[end..placeholder.Index]);
            int index = placeholder.Groups[1].Length == 0 ? automatic++ : int.Parse(placeholder.Groups[1].Value, Invariant);
            if (index >= stats.Count) return null;
            int position = positions.GetValueOrDefault(stats[index], -1);
            double lo = position < 0 ? 0 : low[position] * scales[index];
            double hi = position < 0 ? 0 : high[position] * scales[index];
            string Num(double n) => n.ToString("0.########", Invariant);
            string sign = placeholder.Groups[2].Value.Contains('+') && lo >= 0 ? "+" : "";
            output.Append(sign).Append(lo == hi ? Num(lo) : "(" + Num(lo) + "-" + Num(hi) + ")");
            bindings.Add(new(position, scales[index], Precision: precision[index]));
            end = placeholder.Index + placeholder.Length;
        }
        Literal(variant.Text[end..]);
        return output.ToString().Contains('{') ? null : new(output.ToString(), bindings.ToArray());
    }

    static bool Restrict(string condition, ref int low, ref int high)
    {
        if (condition == "#") return true;
        if (condition.StartsWith('!'))
        {
            int excluded = int.Parse(condition[1..], Invariant);
            if (low == excluded) low++;
            if (high == excluded) high--;
        }
        else if (condition.Split('|') is { Length: 2 } range)
        {
            if (range[0] != "#") low = Math.Max(low, int.Parse(range[0], Invariant));
            if (range[1] != "#") high = Math.Min(high, int.Parse(range[1], Invariant));
        }
        else
        {
            int exact = int.Parse(condition, Invariant);
            low = Math.Max(low, exact);
            high = Math.Min(high, exact);
        }
        return low <= high;
    }

    static bool Holds(string condition, double value)
    {
        bool Bound(string s, bool lower) =>
            s == "#" || double.TryParse(s, NumberStyles.Float, Invariant, out var n) && (lower ? value >= n : value <= n);
        if (condition == "#") return true;
        if (condition.StartsWith('!'))
            return double.TryParse(condition[1..], NumberStyles.Float, Invariant, out var n) && value != n;
        var range = condition.Split('|');
        return range.Length == 2
            ? Bound(range[0], true) && Bound(range[1], false)
            : double.TryParse(condition, NumberStyles.Float, Invariant, out var exact) && value == exact;
    }
}

// ---------------------------------------------------------------------------
// IndexedMods (PR #114: s.Name + per-context cached tables)
// ---------------------------------------------------------------------------

internal static class IndexedMods
{
    public static (IReadOnlyList<ModText.Line> Lines, int[] Source) ExpandSockets(
        IReadOnlyList<ModText.Line> lines, IReadOnlyDictionary<string, string[]> entries)
    {
        var expanded = new List<ModText.Line>();
        var source = new List<int>();
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var match = Match(line.Text, @"^-(?<count>[2-3]) to maximum Sockets$");
            int copies = 1;
            if (match.Success)
            {
                int count = Number(match, "count");
                int companions = lines.Count(other => other.Section == line.Section && entries.Any(e =>
                    e.Key.StartsWith("DeepwaterTattooEnchant", StringComparison.Ordinal)
                    && e.Value.Length == 2 && e.Value.Contains("-1 to maximum Sockets")
                    && e.Value.Any(text => text != "-1 to maximum Sockets" && string.Equals(text, other.Text, StringComparison.OrdinalIgnoreCase))));
                if (companions == count) copies = count;
            }
            for (int n = 0; n < copies; n++)
            {
                expanded.Add(copies > 1 ? line with { Text = "-1 to maximum Sockets" } : line);
                source.Add(i);
            }
        }
        return (expanded, source.ToArray());
    }

    sealed record IndexTables(
        Dictionary<string, int> Skills,
        Dictionary<string, int> Supports,
        Dictionary<string, int> NonActive);

    static IndexTables LoadTables(PobDataContext ctx) => ctx.Shared("indexed-mod-tables", static c =>
    {
        Dictionary<string, int> Read(string table, string field)
        {
            if (!c.HasTable(table)) return new(StringComparer.OrdinalIgnoreCase);
            return c.Table(table)
                .Where(r => r.TextOrNull(field) is { Length: > 0 })
                .GroupBy(r => r.Text(field)!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Int("Index"), StringComparer.OrdinalIgnoreCase);
        }
        return new IndexTables(
            Read("IndexableSkillGems", "Name1"),
            Read("IndexableSupportGems", "Name"),
            Read("IndexableNonActiveSupportGems", "Name"));
    });

    static Match Match(string line, string pattern) => Regex.Match(line, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static int Number(Match m, string group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

    public static IReadOnlyList<ModText.Found> Resolve(
        IReadOnlyList<ModText.Line> lines, NativeItem item, ModCatalog mods, PobDataContext ctx)
    {
        var tables = LoadTables(ctx);
        var result = new List<ModText.Found>();
        var used = new HashSet<string>();
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (item.Rarity != PobItemRarity.Unique || line.Section != PobModSection.Explicit) continue;
            string? id = null;
            Dictionary<string, int>? values = null;
            var skill = Match(line.Text, @"^(?<level>[+-]\d+) to Level of all (?<name>.+) Gems$");
            var pearl = Match(line.Text, @"^Skills Socketed in your (?<slot>Helmet|Gloves|Boots) are Supported by level (?<level>\d+) (?<name>.+)$");
            var tree = Match(line.Text, @"^Skills granted by your Passive Tree are Supported by level (?<level>\d+) (?<name>.+)$");
            var support = Match(line.Text, @"^Socketed Gems are Supported by Level (?<level>\d+) (?<name>.+?)(?: Support)?$");

            if (skill.Success && tables.Skills.TryGetValue(skill.Groups["name"].Value, out int skillIndex))
            {
                id = "RandomSkillUnique__1";
                values = new() { ["random_skill_gem_level_+_level"] = Number(skill, "level"), ["random_skill_gem_level_+_index"] = skillIndex };
            }
            else if ((pearl.Success || tree.Success) && tables.NonActive.TryGetValue((pearl.Success ? pearl : tree).Groups["name"].Value, out int pearlIndex))
            {
                var match = pearl.Success ? pearl : tree;
                int slot = !pearl.Success ? 4 : pearl.Groups["slot"].Value.ToLowerInvariant() switch { "helmet" => 1, "gloves" => 2, _ => 3 };
                int n = used.Contains("UniquePearlSupportOne") ? 2 : 1;
                id = n == 1 ? "UniquePearlSupportOne" : "UniquePearlSupportTwo";
                values = new()
                {
                    [$"local_pearl_random_support_gem_{n}_slot_index"] = slot,
                    [$"local_pearl_random_support_gem_{n}_index"] = pearlIndex,
                    [$"local_pearl_random_support_gem_{n}_level"] = Number(match, "level"),
                };
            }
            else if (support.Success && tables.Supports.TryGetValue(support.Groups["name"].Value, out int supportIndex))
            {
                int level = Number(support, "level");
                bool high = level >= 25;
                id = high ? "RandomSupportUnique__2" : "RandomSupportUnique__1";
                string suffix = high ? "_1" : "";
                values = new() { [$"local_random_support_gem_index{suffix}"] = supportIndex, [$"local_random_support_gem_level{suffix}"] = level };
            }

            if (id is null || values is null || used.Contains(id) || mods.ById(id) is not { } mod
                || mod.Stats.Any(s => !values.ContainsKey(s.Name))) continue;
            int[] native = [.. mod.Stats.Select(s => values[s.Name])];
            bool outside = mod.Stats.Where((s, n) => native[n] < Math.Min(s.Min, s.Max) || native[n] > Math.Max(s.Min, s.Max)).Any();
            used.Add(id);
            result.Add(new(new ItemMod(line.Section, mod.Hash, native), [i], outside));
        }
        return result;
    }
}

// ---------------------------------------------------------------------------
// ModText (PR #114: Eldritch/Vestigial tags, TagsAgree, ImplicitFit, Domain 28, Enchantment)
// ---------------------------------------------------------------------------

internal sealed class ModText
{
    internal sealed record Line(PobModSection Section, string Text, int? Eldritch = null, bool Vestigial = false,
        bool Crafted = false, bool Fractured = false, bool Mutated = false, string? Group = null, bool Unveiled = false);
    internal sealed record Found(ItemMod Mod, IReadOnlyList<int> Lines, bool OutsideRoll);

    sealed record Entry(NativeModText.Pattern Pattern)
    {
        public string Id => Pattern.Id;
        public string[] Lines => Pattern.Lines;
    }

    sealed record Token(double Low, double High)
    {
        public double Distance(double value) => Math.Max(0, Math.Max(Math.Min(Low, High) - value, value - Math.Max(Low, High)));
    }

    sealed record Candidate(Entry Entry, ModCatalog.Mod Mod, PobModSection Section, int[] Lines, int[] Values, bool Outside, double Distance);

    static readonly Regex Number = new(@"([+-]?)\((-?\d+(?:\.\d+)?)-(-?\d+(?:\.\d+)?)\)|[+-]?\d+(?:\.\d+)?", RegexOptions.CultureInvariant);

    readonly PobDataContext _ctx;
    readonly IReadOnlyDictionary<string, string[]> _entries;
    readonly Lazy<ILookup<string, Entry>> _byWording;
    readonly Lazy<Dictionary<string, List<HashSet<string>>>> _patternsById;

    public ModText(IReadOnlyList<NativeModText.Pattern> patterns, PobDataContext ctx)
    {
        _ctx = ctx;
        _entries = patterns.Select((p, i) => (p, i)).ToDictionary(x => x.p.Id + "#" + x.i, x => x.p.Lines);
        _patternsById = new(() => patterns.GroupBy(p => p.Id)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Lines.Select(Wording).ToHashSet()).ToList()));
        _byWording = new(() => patterns
            .Select(e => new Entry(e))
            .SelectMany(e => e.Lines.Select(l => (Wording: Wording(l), Entry: e)))
            .ToLookup(p => p.Wording, p => p.Entry));
    }

    // Newer PoB exports end a socketed-support line in " Support"; the client's descriptions mostly do not.
    // Both sides drop it, so Elemental Army (whose description really ends in "Support") still matches either way.
    static readonly Regex SupportSuffix = new(@"^(Socketed Gems are Supported by Level .+?) Support$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static string Canonical(string line) => Alias(SupportSuffix.Replace(Reversed(line), "$1"));

    // PoB words a few lines differently from the client's descriptions; both sides are read the same way, so a
    // description that really has the longer wording still matches.
    static string Alias(string line)
    {
        // "Grants Summon Greater Harbinger of Brutality" / "Grants Level 20 Penance Mark Skill": no trailing " Skill".
        if (line.StartsWith("Grants ", StringComparison.OrdinalIgnoreCase)
            && line.EndsWith(" Skill", StringComparison.OrdinalIgnoreCase))
            line = line[..^" Skill".Length];
        // PoB leaves the level out of the one-level skill grant.
        if (string.Equals(line, "Grants Embrace Madness", StringComparison.OrdinalIgnoreCase))
            return "Grants Level 1 Embrace Madness";
        // The client says "1 Abyssal Socket"; PoB writes the plural for one.
        if (string.Equals(line, "Has 1 Abyssal Sockets", StringComparison.OrdinalIgnoreCase))
            return "Has 1 Abyssal Socket";
        // Bino's Kitchen Knife: PoB words the poison spread as "nearby Enemies", the client "Enemies within 3 metres".
        return line.Replace("Poisoned Enemy, nearby Enemies are Poisoned",
            "Poisoned Enemy, Enemies within 3 metres are Poisoned", StringComparison.OrdinalIgnoreCase);
    }

    // The wordings PoB prints reversed ("Lose N Mana per Enemy Killed"): the numbers flip sign.
    static string Reversed(string line)
    {
        const string mana = " Mana per Enemy Killed", curse = "% reduced Curse Duration";
        if (line.StartsWith("Lose ", StringComparison.OrdinalIgnoreCase) && line.EndsWith(mana, StringComparison.OrdinalIgnoreCase)
            && Number.Match(line[5..^mana.Length]) is { Success: true } amount && amount.Value == line[5..^mana.Length])
            return "Gain -" + amount.Value + mana;
        if (line.EndsWith(curse, StringComparison.OrdinalIgnoreCase)
            && Number.Match(line[..^curse.Length]) is { Success: true } duration && duration.Value == line[..^curse.Length])
            return "-" + duration.Value + "% increased Curse Duration";
        return line;
    }

    internal static string Wording(string line) => Number.Replace(Canonical(line), "#").ToLowerInvariant();
    static double Parse(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    static IEnumerable<Token> Tokens(string line) => Number.Matches(Canonical(line)).Select(m =>
    {
        if (!m.Groups[2].Success) { double value = Parse(m.Value); return new Token(value, value); }
        int sign = m.Groups[1].Value == "-" ? -1 : 1;
        return new Token(sign * Parse(m.Groups[2].Value), sign * Parse(m.Groups[3].Value));
    });

    static IEnumerable<double> Values(string line) => Number.Matches(Canonical(line)).Select(m => Parse(m.Value));

    public IReadOnlyList<Found> Resolve(IReadOnlyList<Line> lines, ItemCatalog.BaseType type, NativeItem item, ModCatalog mods,
        UniqueCatalog.UniqueDefinition? unique = null, Func<ItemMod, ModCatalog.Mod, (bool Outside, double Distance)>? scoreExplicit = null,
        bool scaledUnveils = false)
    {
        var classLines = new List<Line>();
        var classSources = new List<int>();
        int header = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Text == "While your Passive Skill Tree connects to a class' starting location, you gain:")
            {
                header = i;
                continue;
            }
            int colon = line.Text.IndexOf(": ", StringComparison.Ordinal);
            string cls = colon > 0 ? line.Text[..colon] : "";
            if (header >= 0 && cls is "Marauder" or "Duelist" or "Ranger" or "Shadow" or "Witch" or "Templar" or "Scion")
            {
                classLines.Add(line with { Text = $"While your Passive Skill Tree connects to the {cls}'s starting location, you gain:" });
                classSources.Add(header);
                classLines.Add(line with { Text = line.Text[(colon + 2)..] });
                classSources.Add(i);
                continue;
            }
            if (header >= 0 && !classSources.Contains(header))
            {
                classLines.Add(lines[header]);
                classSources.Add(header);
            }
            header = -1;
            classLines.Add(line);
            classSources.Add(i);
        }
        if (header >= 0 && !classSources.Contains(header))
        {
            classLines.Add(lines[header]);
            classSources.Add(header);
        }

        // PoB tags only the first physical line of a wrapped vestigial, Foulborn or unveiled modifier.
        // Carry the tag across the exact continuation in the native description.
        for (int i = 0; i < classLines.Count; i++)
        {
            var first = classLines[i];
            if (!first.Vestigial && !first.Mutated && !first.Unveiled) continue;
            foreach (var entry in _byWording.Value[Wording(first.Text)].Where(e => e.Lines.Length > 1
                && mods.ById(e.Id) is { } wrapped && (first.Vestigial ? wrapped.Vestigial : first.Unveiled ? wrapped.Domain == 28 : wrapped.IsMutation)
                && i + e.Lines.Length <= classLines.Count))
            {
                if (!entry.Lines.Select((part, n) => Wording(part) == Wording(classLines[i + n].Text)
                    && (classLines[i + n] with { Text = "", Vestigial = first.Vestigial, Mutated = first.Mutated, Unveiled = first.Unveiled })
                        == (first with { Text = "" })).All(v => v))
                    continue;
                for (int n = 1; n < entry.Lines.Length; n++)
                    classLines[i + n] = classLines[i + n] with { Vestigial = first.Vestigial, Mutated = first.Mutated, Unveiled = first.Unveiled };
                break;
            }
        }

        var (expanded, socketSources) = IndexedMods.ExpandSockets(classLines, _entries);
        int[] source = [.. socketSources.Select(i => classSources[i])];
        return ResolveCore(expanded, type, item, mods, unique, scoreExplicit, scaledUnveils)
            .Select(f => f with { Lines = f.Lines.Select(i => source[i]).Distinct().ToArray() })
            .ToArray();
    }

    /// <summary>The abyss jewel affixes whose whole description is worded like <paramref name="text"/>, with the values
    /// the line shows, highest tier first.</summary>
    public IReadOnlyList<(ModCatalog.Mod Mod, int[] Values)> AbyssJewelAffixes(string text, ModCatalog mods)
    {
        Line[] lines = [new(PobModSection.Explicit, text)];
        return [.. _byWording.Value[Wording(text)].Distinct()
            .Select(e => mods.ById(e.Id) is { Domain: 13, GenerationType: 1 or 2 } mod && mod.SpawnWeights.Any(w => w.Weight > 0)
                ? Match(e, mod, PobModSection.Explicit, lines, [0], new HashSet<int>(), null) : null)
            .OfType<Candidate>().Select(c => (c.Mod, c.Values))
            .DistinctBy(c => c.Mod.Id).OrderByDescending(c => c.Mod.Level)];
    }

    /// <summary>True when the modifier <paramref name="defined"/>, read with all the lines it can show, is worded by lines
    /// <paramref name="shown"/> also has: reading an exported line as <paramref name="shown"/> already saves it. A modifier
    /// with several wordings of one line (an "increased" and a "reduced" one) is covered by any of them.</summary>
    public bool ShowsEveryLineOf(string shown, string defined)
    {
        if (!_patternsById.Value.TryGetValue(defined, out var needs) || !_patternsById.Value.TryGetValue(shown, out var has))
            return false;
        var have = has.SelectMany(p => p).ToHashSet();
        int most = needs.Max(p => p.Count);
        return needs.Any(p => p.Count == most && p.All(have.Contains));
    }

    /// <summary>The modifiers whose description has a line worded like <paramref name="text"/>.</summary>
    public IEnumerable<string> IdsWithLine(string text) => _byWording.Value[Wording(text)].Select(e => e.Id).Distinct();

    public HashSet<string> MatchingBaseImplicits(IReadOnlyList<Line> lines, IReadOnlySet<string> baseModIds, ModCatalog mods,
        bool ignoreRange = false)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in Enumerable.Range(0, lines.Count).GroupBy(i => lines[i] with { Text = "" }))
        {
            var indices = group.ToArray();
            foreach (var entry in indices.SelectMany(i => _byWording.Value[Wording(lines[i].Text)]).Distinct())
                if (baseModIds.Contains(entry.Id) && mods.ById(entry.Id) is { } mod
                    && Match(entry, mod, group.Key.Section, lines, indices, new HashSet<int>(), null) is { } matched
                    && (ignoreRange || !matched.Outside))
                    found.Add(entry.Id);
        }
        return found;
    }

    IReadOnlyList<Found> ResolveCore(IReadOnlyList<Line> lines, ItemCatalog.BaseType type, NativeItem item, ModCatalog mods,
        UniqueCatalog.UniqueDefinition? unique, Func<ItemMod, ModCatalog.Mod, (bool Outside, double Distance)>? scoreExplicit,
        bool scaledUnveils)
    {
        var candidates = new List<Candidate>();
        // Two similarly worded lines can belong to a craft and a natural affix, or
        // to different modGroup records. Never use one to complete the other.
        foreach (var group in Enumerable.Range(0, lines.Count).GroupBy(i => lines[i] with { Text = "" }))
        {
            var source = group.Key;
            var indices = group.ToArray();
            var entries = indices.SelectMany(i => _byWording.Value[Wording(lines[i].Text)]).Distinct();
            foreach (var entry in entries)
            {
                if (mods.ById(entry.Id) is not { } mod || !Accepts(source, mod, type, item, mods)) continue;
                var excluded = new HashSet<int>();
                while (Match(entry, mod, source.Section, lines, indices, excluded, scoreExplicit) is { } candidate)
                {
                    candidates.Add(candidate);
                    excluded.UnionWith(candidate.Lines);
                }
            }
        }

        // A few native mutation IDs do not share the item's artwork prefix.
        // An explicitly tagged export can still identify one by unique wording.
        if (item.TaggedMutations)
        {
            // A mutated modifier of another slot's domain (a boots mod on a jewel) is no alternative to the jewel's
            // own.
            candidates.RemoveAll(c => lines[c.Lines[0]].Mutated && c.Mod.Domain != type.ModDomain
                && candidates.Any(o => o.Mod.Domain == type.ModDomain && o.Lines.Contains(c.Lines[0])
                    && lines[o.Lines[0]].Mutated));
            var possible = candidates.Where(c => lines[c.Lines[0]].Mutated)
                .SelectMany(c => c.Lines.Select(i => (Line: i, c.Mod.Id)))
                .ToLookup(x => x.Line, x => x.Id);
            candidates.RemoveAll(c => lines[c.Lines[0]].Mutated && !c.Mod.BelongsToMutation(item.MutationPrefix)
                && lines[c.Lines[0]].Group != c.Mod.Id
                && c.Lines.Any(i => possible[i].Distinct().Skip(1).Any()));
        }

        var essence = EssenceMods(type);
        var result = type.Name == "Great Crown" ? IndexedMods.Resolve(lines, item, mods, _ctx).ToList() : new List<Found>();
        var used = result.SelectMany(f => f.Lines).ToHashSet();
        var eldritchOrigins = new HashSet<int>();

        foreach (var candidate in candidates
            .OrderByDescending(c => OriginFit(lines[c.Lines[0]], c.Mod, type, item, unique, c.Outside ? null : essence, c.Outside, scaledUnveils))
            .ThenByDescending(c => SectionFits(c.Mod, c.Section, item))
            .ThenByDescending(c => DomainFit(c.Mod, type) > 0 && !c.Outside ? c.Lines.Length : 0)
            .ThenByDescending(c => DomainFit(c.Mod, type))
            .ThenByDescending(c => c.Lines.Length)
            .ThenByDescending(c => LocalFit(c.Mod, type))
            .ThenBy(c => c.Outside)
            .ThenBy(c => c.Distance)
            // An affix that rolls on the base first, then an essence tier the Essences table names, then a special one.
            .ThenBy(c => c.Section != PobModSection.Explicit || c.Mod.FitsAffixTags(type.Tags) ? 0 : c.Mod.EssenceOnly ? 1 : SpecialAffix(c.Mod) ? 2 : 0)
            .ThenBy(c => c.Mod.ElevatedInfluenceTags is not null)
            .ThenByDescending(c => c.Mod.FitsCraft(type.ClassRow) && c.Mod.CraftingClasses.Contains(type.ClassRow))
            .ThenBy(c => c.Mod.Stats.Sum(s => (long)Math.Abs(s.Max - s.Min)))
            .ThenByDescending(c => c.Mod.WeightFor(type.Tags) > 0)
            .ThenByDescending(c => c.Mod.Level)
            .ThenBy(c => c.Mod.Id, StringComparer.Ordinal))
        {
            var available = candidate;
            if (candidate.Lines.Any(used.Contains))
            {
                var source = lines[candidate.Lines[0]] with { Text = "" };
                if (candidate.Mod.Domain != 42
                    || Match(candidate.Entry, candidate.Mod, candidate.Section, lines,
                        Enumerable.Range(0, lines.Count).Where(i => (lines[i] with { Text = "" }) == source), used, scoreExplicit) is not { } retry)
                    continue;
                available = retry;
            }
            if (available.Mod.GenerationType is 28 or 29 && !eldritchOrigins.Add(available.Mod.GenerationType)) continue;
            used.UnionWith(available.Lines);
            result.Add(new Found(new ItemMod(available.Section, available.Mod.Hash, available.Values), available.Lines, available.Outside));
        }

        // A hybrid's second line can have been taken by a plain affix of the same stat (the game adds equal stats
        // into one line: a Jun hybrid's "% increased Physical Damage" sits inside the item's total). When the hybrid's
        // own line has no other reading, the hybrid is the only way to explain it, so it takes the shared line too,
        // but only a value inside its own roll. The plain affix keeps the rest, so the item's total of that stat
        // stays the exported line. A hybrid whose roll covers the whole line replaces the plain affix.
        var shared = new HashSet<Found>();
        var remaining = new Dictionary<int, int>();
        if (item.Rarity != PobItemRarity.Unique)
            foreach (var hybrid in candidates.Where(c => c.Lines.Length > 1 && c.Section == PobModSection.Explicit)
                .OrderBy(c => c.Outside).ThenBy(c => c.Distance).ThenByDescending(c => c.Mod.Level)
                .ThenBy(c => c.Mod.Id, StringComparer.Ordinal).ToArray())
            {
                if (hybrid.Lines.All(i => !used.Contains(i)) || hybrid.Lines.All(used.Contains)) continue;
                var owners = result.Where(f => f.Lines.Any(i => hybrid.Lines.Contains(i))).ToArray();
                if (owners.Any(f => f.Lines.Count != 1 && !shared.Contains(f))) continue;
                var values = (int[])hybrid.Values.Clone();
                bool outside = hybrid.Outside, take = true;
                var plains = new List<(Found Owner, int Line, int Stat)>();
                foreach (var owner in owners.Where(f => !shared.Contains(f)))
                {
                    int line = owner.Lines[0];
                    // The stat the plain affix and the hybrid have in common is the shared line's. An owner that has no single
                    // such stat cannot be split, and leaving it in would count its line twice: the hybrid is refused whole.
                    var common = mods.ByHash(owner.Mod.Hash) is { } row
                        ? Enumerable.Range(0, hybrid.Mod.Stats.Count).Where(j => j < values.Length
                            && row.Stats.Any(s => s.Name == hybrid.Mod.Stats[j].Name)).ToArray()
                        : [];
                    if (common.Length != 1) { take = false; break; }
                    plains.Add((owner, line, common[0]));
                }
                if (!take || plains.Count == 0) continue;
                // What the shares leave on each line is staged with the edits and committed only when the hybrid is taken,
                // so a hybrid refused on a later owner leaves every line as it was for the next one. Sums run in 64 bits.
                var edits = new List<(Found Old, Found? New)>();
                var leftovers = new List<(int Line, int Left)>();
                foreach (var (owner, line, stat) in plains)
                {
                    var row = mods.ByHash(owner.Mod.Hash)!;
                    int k = row.Stats.ToList().FindIndex(s => s.Name == hybrid.Mod.Stats[stat].Name);
                    if (k < 0 || k >= owner.Mod.Values.Count) { take = false; break; }
                    // Compared by magnitude: a negative stat (-15 in a -70..-10 plain affix) is "beyond" its roll when it is
                    // more negative, so the comparison runs on the negated values.
                    int sign = Math.Max(hybrid.Mod.Stats[stat].Min, hybrid.Mod.Stats[stat].Max) <= 0
                        && Math.Min(hybrid.Mod.Stats[stat].Min, hybrid.Mod.Stats[stat].Max) < 0 ? -1 : 1;
                    long original = remaining.TryGetValue(line, out var r) ? r : owner.Mod.Values[k];
                    long left = sign * original;
                    long lo = Math.Min(sign * (long)hybrid.Mod.Stats[stat].Min, sign * (long)hybrid.Mod.Stats[stat].Max);
                    long hi = Math.Max(sign * (long)hybrid.Mod.Stats[stat].Min, sign * (long)hybrid.Mod.Stats[stat].Max);
                    long share;
                    if (left >= lo && left <= hi) share = left;
                    else if (left < lo) { take = false; break; }
                    else
                    {
                        // Beyond its roll: the hybrid takes what its roll allows and the plain affix the rest,
                        // preferably a rest inside the plain affix's own roll.
                        long plo = Math.Min(sign * (long)row.Stats[k].Min, sign * (long)row.Stats[k].Max);
                        long phi = Math.Max(sign * (long)row.Stats[k].Min, sign * (long)row.Stats[k].Max);
                        long from = Math.Max(lo, left - phi), to = Math.Min(hi, left - plo);
                        share = from <= to ? to : hi;
                    }
                    long rest = original - sign * share;
                    if (rest is < int.MinValue or > int.MaxValue) { take = false; break; }
                    values[stat] = (int)(sign * share);
                    leftovers.Add((line, (int)rest));
                    int[] restValues = [.. owner.Mod.Values];
                    restValues[k] = (int)rest;
                    edits.Add((owner, rest != 0 ? owner with { Mod = owner.Mod with { Values = restValues } } : null));
                }
                if (!take) continue;
                foreach (var (line, left) in leftovers) remaining[line] = left;
                if (hybrid.Outside)
                    outside = Enumerable.Range(0, hybrid.Mod.Stats.Count).Any(j => j < values.Length
                        && plains.All(p => p.Stat != j)
                        && (values[j] < Math.Min(hybrid.Mod.Stats[j].Min, hybrid.Mod.Stats[j].Max)
                            || values[j] > Math.Max(hybrid.Mod.Stats[j].Min, hybrid.Mod.Stats[j].Max)));
                foreach (var (old, replacement) in edits)
                {
                    result.Remove(old);
                    if (replacement is not null) result.Add(replacement);
                }
                used.UnionWith(hybrid.Lines);
                var found = new Found(new ItemMod(hybrid.Section, hybrid.Mod.Hash, values), hybrid.Lines, outside);
                shared.Add(found);
                result.Add(found);
            }

        result.AddRange(IndexedMods.Resolve(lines, item, mods, _ctx).Where(f => !f.Lines.Any(used.Contains)));
        return result;
    }

    // Domain 9 = crafting bench, Domain 28 = Jun unveiled modifiers, Domain 41/42 = special/socket mods.
    static int DomainFit(ModCatalog.Mod mod, ItemCatalog.BaseType type) =>
        mod.Domain == 42 && mod.Stats.Any(s => s.Name == "local_maximum_sockets_+") ? 3
        : mod.Domain == type.ModDomain ? 2
        : mod.Domain is 9 or 28 or 41 ? 1 : 0;

    static int LocalFit(ModCatalog.Mod mod, ItemCatalog.BaseType type)
    {
        int local = mod.Stats.Count(s => s.Local);
        return type.Components.Contains("Armour") || type.Components.Contains("Weapon") || type.Components.Contains("Flask") ? local : -local;
    }

    static bool SectionFits(ModCatalog.Mod mod, PobModSection section, NativeItem item) => section switch
    {
        PobModSection.Enchant => mod.Enchantment,
        PobModSection.Implicit => mod.GenerationType is not (1 or 2),
        PobModSection.Explicit => item.Rarity == PobItemRarity.Unique || mod.GenerationType is 1 or 2,
        _ => true,
    };

    internal static bool Accepts(Line line, ModCatalog.Mod mod, ItemCatalog.BaseType type, NativeItem item, ModCatalog mods)
    {
        // Jewel (10) and abyss jewel (13) modifiers never appear on equipment (cluster jewels are jewels and take them),
        // and talisman enchantments only on talismans.
        // The Timeless-style Abyss jewels (Historic, Conquered by the Abyssal) are unique modifiers of the jewel
        // domain.
        if (mod.Domain == 10 && mod.Domain != type.ModDomain && type.Class != "Jewel"
            && !(type.Class == "AbyssJewel" && mod.GenerationType == 3)) return false;
        if (mod.Domain == 13 && mod.Domain != type.ModDomain && type.Class != "AbyssJewel") return false;
        if (mod.Id.StartsWith("TalismanEnchant", StringComparison.Ordinal) && !type.Tags.Contains("talisman")
            && !type.Name.EndsWith(" Talisman", StringComparison.Ordinal)) return false;
        // Unique-only modifiers are never explicit affixes of a normal, magic or rare item.
        if (item.Rarity != PobItemRarity.Unique && line.Section == PobModSection.Explicit && mod.GenerationType == 3) return false;
        if (line.Group is { } group && mods.ById(group) is { } named && named.Id != mod.Id) return false;
        if (mod.ElevatedInfluenceTags is not null && line.Group != mod.Id &&
            (line.Section != PobModSection.Explicit || !mod.FitsAffixTags(type.Tags))) return false;
        if (line.Section == PobModSection.Explicit && mod.GenerationType is 1 or 2
            && mod.Influence != PobItemInfluence.None && !item.Influences.HasFlag(mod.Influence)
            && line.Group != mod.Id) return false;
        if (line.Vestigial != mod.Vestigial) return false;
        if (line.Eldritch is int generation && mod.GenerationType != generation) return false;
        if (mod.GenerationType is 28 or 29)
            return line.Section == PobModSection.Implicit && (line.Eldritch == mod.GenerationType
                || (mod.GenerationType == 28 ? item.Exarch : item.Eater));
        if (item.Rarity == PobItemRarity.Unique && (line.Mutated || mod.IsMutation))
            return line.Section == PobModSection.Explicit && item.Foulborn && mod.IsMutation
                && (line.Mutated || !item.TaggedMutations)
                && (line.Mutated || mod.BelongsToMutation(item.MutationPrefix));
        if (line.Section == PobModSection.Explicit && line.Unveiled && !line.Crafted)
            return mod.Domain == 28 && mod.GenerationType is 1 or 2;
        if (line.Section == PobModSection.Explicit && (line.Crafted || mod.Domain == 9))
            return line.Crafted && mod.FitsCraft(type.ClassRow);
        if (line.Section == PobModSection.Implicit && mod.GenerationType is 1 or 2) return false;
        if (line.Section == PobModSection.Explicit && mod.GenerationType == 5) return false;
        return true;
    }

    // Essence-only affixes have no spawn weights; the Essences table names the ones each item class can have.
    internal IReadOnlySet<int> EssenceMods(ItemCatalog.BaseType type)
    {
        var byClass = _ctx.Shared("essence-mods-by-class", static ctx =>
        {
            var map = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            if (!ctx.HasTable("Essences")) return map;
            var essences = ctx.Table("Essences");
            string[] columns = ["Helmet", "BodyArmour", "Boots", "Gloves", "Bow", "Wand", "Staff", "TwoHandSword", "TwoHandAxe",
                "TwoHandMace", "Claw", "Dagger", "OneHandSword", "OneHandThrustingSword", "OneHandAxe", "OneHandMace", "Sceptre",
                "Belt", "Amulet", "Ring", "Display_Quiver", "Display_Shield"];
            foreach (string column in columns.Select(c => c + "_ModsKey").Where(essences.HasColumn))
            {
                string key = column[..^"_ModsKey".Length];
                if (!map.TryGetValue(key, out var rows)) map[key] = rows = [];
                foreach (var row in essences)
                    if (row.IntOrNull(column) is int mod and >= 0) rows.Add(mod);
            }
            return map;
        });
        string key = type.Class switch
        {
            "Thrusting One Hand Sword" => "OneHandThrustingSword",
            "Warstaff" => "Staff",
            "Rune Dagger" => "Dagger",
            "Quiver" => "Display_Quiver",
            "Shield" => "Display_Shield",
            _ => type.Class.Replace(" ", ""),
        };
        return byClass.TryGetValue(key, out var found) ? found : new HashSet<int>();
    }

    // An affix that never rolls (no spawn weight anywhere, not an influence or essence tier), such as the "Enhanced"
    // ailment hybrids, only comes from a special craft. It counts as natural only when its roll fits (see the caller).
    static bool SpecialAffix(ModCatalog.Mod mod) => !mod.EssenceOnly && mod.ElevatedInfluenceTags is null
        && mod.Influence == PobItemInfluence.None && mod.SpawnWeights.All(w => w.Weight <= 0);

    internal static int OriginFit(Line line, ModCatalog.Mod mod, ItemCatalog.BaseType type, NativeItem item, UniqueCatalog.UniqueDefinition? unique,
        IReadOnlySet<int>? essence = null, bool outside = true, bool scaledUnveils = false)
    {
        if (line.Section == PobModSection.Implicit)
        {
            if (mod.GenerationType is 28 or 29) return mod.WeightFor(type.Tags) > 0 ? 6 : 5;
            if (unique?.Implicits?.Contains(mod.Id) == true || type.Implicits?.Contains(mod) == true) return 4;
            if (item.Corrupted && mod.GenerationType == 5) return mod.WeightFor(type.Tags) > 0 ? 4 : 3;
            // A synthesis implicit has no spawn weights and is in the equipment domain even on a jewel, so a unique
            // jewel's own modifier of the same wording would win. It is the likelier one when the value fits its roll.
            if (!outside && mod.Id.StartsWith("SynthesisImplicit", StringComparison.Ordinal)
                && Regex.IsMatch(mod.Id, @"Jewel\d*_*$") == (type.Class is "Jewel" or "AbyssJewel")) return 2;
        }
        if (line.Section == PobModSection.Explicit && item.Rarity != PobItemRarity.Unique
            && (mod.Domain == type.ModDomain || mod.Domain == 28) && mod.GenerationType is 1 or 2
            && (mod.FitsAffixTags(type.Tags) || essence is not null && (mod.EssenceOnly ? essence.Contains(mod.Row) : SpecialAffix(mod)))
            && (item.ItemLevel == 1 || mod.Level <= item.ItemLevel || mod.ElevatedInfluenceTags is not null || SpecialAffix(mod))) return 1;
        if (line.Section == PobModSection.Explicit && item.Rarity == PobItemRarity.Unique)
        {
            if (item.JewelRadius is int radius && mod.Stats.Any(s => s.Name == "local_jewel_effect_base_radius"))
                return mod.Stats.Any(s => s.Name == "local_jewel_effect_base_radius" && s.Min == radius && s.Max == radius) ? 7 : -1;
            if (mod.BelongsToMutation(item.MutationPrefix) && item.Foulborn) return 6;
            if (unique?.Jewel is { } jewel && (jewel.Conversion == mod.Id || jewel.Variants.Contains(mod.Id))) return 5;
            if (unique?.Mods.Contains(mod.Id) == true || unique?.RollOptions?.Contains(mod.Id) == true) return 5;
            // A unique that scales unveils can predate the optional roll catalogue.
            if (scaledUnveils && !outside && mod.Domain == 28) return 2;
            if (mod.GenerationType == 3) return 1;
        }
        return 0;
    }

    static Candidate? Match(Entry entry, ModCatalog.Mod mod, PobModSection section, IReadOnlyList<Line> lines, IEnumerable<int> indices,
        IReadOnlySet<int> excluded, Func<ItemMod, ModCatalog.Mod, (bool Outside, double Distance)>? scoreExplicit)
    {
        var chosen = new List<int>();
        foreach (string text in entry.Lines)
        {
            string wording = Wording(text);
            var ranges = Tokens(text).ToArray();
            // A wrapped description puts its next line right below; with equal numbers, the nearest line below wins
            // (two modifiers can end in the same second line, as on Wyrmscale Gauntlets).
            int next = chosen.Count == 0 ? -1 : chosen[^1] + 1;
            int index = indices.Where(i => !chosen.Contains(i) && !excluded.Contains(i) && Wording(lines[i].Text) == wording)
                .OrderBy(i => ranges.Zip(Values(lines[i].Text), (r, v) => r.Distance(v)).Sum())
                .ThenBy(i => next < 0 ? 0 : i == next ? 0 : 1)
                .FirstOrDefault(-1);
            if (index < 0) return null;
            if (text == "-1 to maximum Sockets" && lines[index].Text != text) return null;
            chosen.Add(index);
        }
        var tokens = entry.Lines.SelectMany(Tokens).ToArray();
        var numbers = chosen.SelectMany(i => Values(lines[i].Text)).ToArray();
        if (tokens.Length != numbers.Length) return null;

        int offset = 0;
        foreach (string text in entry.Lines)
        {
            int count = Number.Matches(text).Count;
            if (Reversed(text) != text)
                for (int n = 0; n < count; n++) numbers[offset + n] = -numbers[offset + n];
            offset += count;
        }

        if (entry.Pattern.Values(numbers) is not { } values) return null;
        var (outside, distance) = section == PobModSection.Explicit && scoreExplicit is not null
            ? scoreExplicit(new ItemMod(section, mod.Hash, values), mod)
            : (mod.Stats.Where((s, i) => values[i] < Math.Min(s.Min, s.Max) || values[i] > Math.Max(s.Min, s.Max)).Any(),
                mod.Stats.Select((s, i) => new Token(s.Min, s.Max).Distance(values[i])).Sum());
        return new Candidate(entry, mod, section, [.. chosen], values, outside, distance);
    }
}
