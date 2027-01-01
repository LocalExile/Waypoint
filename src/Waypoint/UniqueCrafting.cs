namespace Waypoint;

/// <summary>
/// The Volatile Vaal Orb rule for Waypoint's Unique crafter (LocalExile's VaalCorruption.VolatileCorrupt): a surviving
/// unique is corrupted, its explicit mods rerolled as a Divine Orb would roll them, then each explicit mod gets one
/// multiplier of 0.78-1.22 for its scalable stats, rounded away from zero. Also rolls the random modifier pools a
/// unique draws from and lists the options a drawn slot may take.
/// </summary>
static class UniqueCrafting
{
    public const int MinPercent = 78, MaxPercent = 122, MaxFoulborn = 2;

    /// <summary>Whether two modifier kinds of the unique crafter are the same kind: the same enchanting method, synthesis
    /// flag and pool. The label is no key (it changes with the language, and the three implicit kinds share no method).</summary>
    public static bool SameKind(CraftEnchanting? methodA, bool synthesisA, string? poolA, CraftEnchanting? methodB, bool synthesisB, string? poolB) =>
        methodA == methodB && synthesisA == synthesisB && poolA == poolB;

    public static bool Scales(CraftMod mod, CraftStat stat) => !mod.Unscalable && stat.Scalable;

    public static bool HasFoulborn(CraftUnique unique) =>
        unique.Mods.Any(m => m.Section == "explicit" && m.Foulborn?.Count > 0);

    /// <summary>The influences an item can carry, by their /item_state names.</summary>
    public static readonly string[] Influences = ["shaper", "elder", "crusader", "redeemer", "hunter", "warlord"];

    /// <summary>Switches one influence on or off in an item's states. A name that is no influence changes nothing, and
    /// one the unique has by itself (<paramref name="inherent"/>) stays on.</summary>
    public static void SetInfluence(List<string> states, string influence, bool on, IReadOnlyCollection<string> inherent)
    {
        if (!Influences.Contains(influence)) return;
        if (on) { if (!states.Contains(influence)) states.Add(influence); }
        else if (!inherent.Contains(influence)) states.Remove(influence);
    }

    public const int MaxSynthesis = 3;

    /// <summary>Whether a mod is a synthesis implicit (the catalogue tags them with the "synthesis" source).</summary>
    public static bool IsSynthesis(CraftMod mod) => mod.Sources?.Contains("synthesis") == true;

    /// <summary>Adds a synthesis implicit after the item's other mods and marks the item synthesised. False, with nothing
    /// changed, when the item has that implicit already or <see cref="MaxSynthesis"/> of them.</summary>
    public static bool AddSynthesis(CraftedItem item, CraftedMod implicitMod, Func<string, bool> isSynthesis)
    {
        var have = item.Mods.Where(m => m.Section == "implicit" && isSynthesis(m.Id)).ToList();
        if (have.Count >= MaxSynthesis || have.Any(m => m.Id == implicitMod.Id)) return false;
        item.Mods.Add(implicitMod);
        if (!item.States.Contains("synthesised")) item.States.Add("synthesised");
        return true;
    }

    /// <summary>Removes a synthesis implicit; the item stops being synthesised with its last one, unless the unique is
    /// synthesised by itself (<paramref name="inherent"/>).</summary>
    public static void RemoveSynthesis(CraftedItem item, string id, Func<string, bool> isSynthesis, IReadOnlyCollection<string> inherent)
    {
        int at = item.Mods.FindIndex(m => m.Section == "implicit" && m.Id == id && isSynthesis(m.Id));
        if (at < 0) return;
        item.Mods.RemoveAt(at);
        if (!item.Mods.Any(m => m.Section == "implicit" && isSynthesis(m.Id)) && !inherent.Contains("synthesised"))
            item.States.Remove("synthesised");
    }

    public static bool HasRolls(CraftUnique unique) => unique.Rolls is { Count: > 0 };

    /// <summary>How many random slots (mods drawn from one of the unique's pools) <paramref name="mods"/> has.</summary>
    static int RandomSlots(CraftUnique unique, IReadOnlyList<UniqueMod> mods) =>
        mods.Count(m => m.Roll is int pool && Pool(unique, pool) is not null);

    /// <summary>The item levels where the unique gets more random modifiers than one level below, each with the total
    /// there, in order (from a pool's "highLevel", counted with <see cref="TemplateMods"/>); empty from an older Gateway.</summary>
    public static IReadOnlyList<UniqueLevelRows> Rises(CraftUnique unique)
    {
        var rises = new List<UniqueLevelRows>();
        foreach (int level in (unique.Rolls ?? []).Where(p => p.HighLevel is >= 1 and <= 100 && p.HighLevelCount is not null)
            .Select(p => p.HighLevel!.Value).Distinct().Order())
        {
            int now = RandomSlots(unique, TemplateMods(unique, level)), before = RandomSlots(unique, TemplateMods(unique, level - 1));
            if (now > before) rises.Add(new UniqueLevelRows(level, now));
        }
        return rises;
    }

    /// <summary>The first rise above <paramref name="level"/>, or null.</summary>
    public static UniqueLevelRows? NextRise(CraftUnique unique, int level) => Rises(unique).FirstOrDefault(r => r.ItemLevel > level);

    /// <summary>The unique as it is made at item level <paramref name="level"/>: its mods are <see cref="TemplateMods"/>
    /// there. A unique whose slots do not change is returned as it is.</summary>
    public static CraftUnique AtItemLevel(CraftUnique unique, int level) =>
        TemplateMods(unique, level) is var mods && ReferenceEquals(mods, unique.Mods) ? unique : unique with { Mods = mods };

    /// <summary>Whether two shapes of one unique have the same number of random slots in every pool.</summary>
    public static bool SameSlots(CraftUnique a, CraftUnique b) =>
        Enumerable.Range(0, Math.Max(a.Rolls?.Count ?? 0, b.Rolls?.Count ?? 0))
            .All(p => a.Mods.Count(m => m.Roll == p) == b.Mods.Count(m => m.Roll == p));

    /// <summary>Whether the item's modifiers already fill every slot of <paramref name="unique"/>: each random slot holds one
    /// of its pool's options (or a Foulborn replacement), in the same sections.</summary>
    public static bool HoldsSlots(CraftUnique unique, IReadOnlyList<CraftedMod> mods) =>
        mods.Count >= unique.Mods.Count && Enumerable.Range(0, unique.Mods.Count).All(i =>
            mods[i].Section == unique.Mods[i].Section
            && (unique.Mods[i].Roll is not int p || Pool(unique, p) is not { } pool || FindOption(pool, mods[i]) is not null
                || IsFoulbornReplacement(unique.Mods[i], mods[i])))
        // A mod after the slots that is an option of a pool, in that pool's section, is a leftover slot of a larger shape.
        && !mods.Skip(unique.Mods.Count).Any(m => IsPoolPick(unique, m));

    static bool IsPoolPick(CraftUnique unique, CraftedMod mod) =>
        unique.Rolls?.Any(pool => pool.Section == mod.Section && FindOption(pool, mod) is not null) == true;

    /// <summary>Marks the picks already held by mods that fill no template slot (a leftover of a larger shape) as taken
    /// in their pool, so a draw cannot repeat them.</summary>
    static void CountLeftovers(CraftUnique unique, IReadOnlyList<CraftedMod> mods, IEnumerable<int> alignedSlots,
        List<(int PoolIndex, UniqueRollOption Option)> rolled, Dictionary<int, List<UniqueRollOption>> takenByPool,
        Dictionary<int, HashSet<int>> takenIndicesByPool)
    {
        var skip = alignedSlots.ToHashSet();
        for (int i = 0; i < mods.Count; i++)
        {
            if (skip.Contains(i)) continue;
            for (int rollIndex = 0; rollIndex < (unique.Rolls?.Count ?? 0); rollIndex++)
            {
                var pool = unique.Rolls![rollIndex];
                if (pool.Section != mods[i].Section || FindOption(pool, mods[i]) is not { } match) continue;
                rolled.Add((rollIndex, match.Option));
                if (!takenByPool.TryGetValue(rollIndex, out var list)) takenByPool[rollIndex] = list = [];
                list.Add(match.Option);
                if (!takenIndicesByPool.TryGetValue(rollIndex, out var set)) takenIndicesByPool[rollIndex] = set = [];
                set.Add(match.Index);
                break;
            }
        }
    }

    public static bool HasRisingPools(CraftUnique unique) =>
        unique.Rolls is { Count: > 0 } rolls && rolls.Any(p => p.HighLevel is not null);

    /// <summary>The effective template modifiers of <paramref name="unique"/> at <paramref name="itemLevel"/>,
    /// adjusting rising pools to draw <c>baseCount</c> (or <c>count</c>) below <c>highLevel</c> and
    /// <c>highLevelCount</c> at or above <c>highLevel</c>.</summary>
    public static IReadOnlyList<UniqueMod> TemplateMods(CraftUnique unique, int? itemLevel = null)
    {
        if (!HasRisingPools(unique)) return unique.Mods;
        int level = itemLevel ?? unique.ItemLevel;
        var templateCounts = new Dictionary<int, int>();
        var lastSlotByPool = new Dictionary<int, int>();
        for (int i = 0; i < unique.Mods.Count; i++)
        {
            if (unique.Mods[i].Roll is int rollIndex && Pool(unique, rollIndex) is not null)
            {
                templateCounts[rollIndex] = templateCounts.GetValueOrDefault(rollIndex) + 1;
                lastSlotByPool[rollIndex] = i;
            }
        }
        var targets = new Dictionary<int, int>();
        bool differs = false;
        for (int rollIndex = 0; rollIndex < unique.Rolls!.Count; rollIndex++)
        {
            var pool = unique.Rolls[rollIndex];
            int current = templateCounts.GetValueOrDefault(rollIndex);
            // A pool with neither "baseCount" nor "count" on a line at or above the rise: the lower count is unknown, so
            // the pool keeps the unique's own slots. A Gateway that sends "highLevel" without "baseCount" (before 065146a0c5
            // in LocalExile) is read the way upstream reads it: "count" is the lower count, right on a line below the rise;
            // on a line at the rise it equals the higher count, so the item shows the same slots at every level.
            int target = pool.HighLevel is int from && !(pool.BaseCount is null && pool.Count is null && unique.ItemLevel >= from)
                ? pool.DrawCount(level, current) : current;
            if (pool.HighLevel is not null && !pool.Repeats)
                target = Math.Min(target, DistinctWeightedOptionCount(pool));
            targets[rollIndex] = target;
            if (target != current) differs = true;
        }
        if (!differs) return unique.Mods;

        var result = new List<UniqueMod>(unique.Mods.Count);
        var emitted = new Dictionary<int, int>();
        for (int i = 0; i < unique.Mods.Count; i++)
        {
            var uniqueMod = unique.Mods[i];
            if (uniqueMod.Roll is not int rollIndex || !targets.TryGetValue(rollIndex, out int target))
            {
                result.Add(uniqueMod);
                continue;
            }
            int seen = emitted.GetValueOrDefault(rollIndex);
            if (seen < target)
            {
                result.Add(uniqueMod);
                emitted[rollIndex] = seen + 1;
            }
            if (lastSlotByPool.TryGetValue(rollIndex, out int lastSlot) && i == lastSlot)
            {
                for (int extra = emitted.GetValueOrDefault(rollIndex); extra < target; extra++)
                {
                    result.Add(uniqueMod with { Foulborn = null });
                    emitted[rollIndex] = extra + 1;
                }
            }
        }
        for (int rollIndex = 0; rollIndex < unique.Rolls.Count; rollIndex++)
        {
            if (lastSlotByPool.ContainsKey(rollIndex)) continue;
            int target = targets.GetValueOrDefault(rollIndex);
            var pool = unique.Rolls[rollIndex];
            var seed = pool.Options.FirstOrDefault(o => o.Weight > 0) ?? pool.Options.FirstOrDefault();
            if (seed is null) continue;
            for (int extra = 0; extra < target; extra++)
                result.Add(new UniqueMod(seed.Id, pool.Section, seed.Values, seed.Ranges, null, rollIndex));
        }
        return result;
    }

    public static int FoulbornCount(CraftUnique unique, IReadOnlyList<CraftedMod> mods) =>
        FoulbornCount(unique, mods, null);

    public static int FoulbornCount(CraftUnique unique, IReadOnlyList<CraftedMod> mods, int? itemLevel)
    {
        var template = TemplateMods(unique, itemLevel);
        int count = 0;
        for (int i = 0; i < template.Count && i < mods.Count; i++)
        {
            var uniqueMod = template[i];
            if (uniqueMod.Section == "explicit" && uniqueMod.Foulborn is { Count: > 0 } options
                && mods[i].Section == "explicit" && options.Any(o => o.Id == mods[i].Id)) count++;
        }
        return count;
    }

    static bool IsFoulbornReplacement(UniqueMod uniqueMod, CraftedMod mod) =>
        uniqueMod.Section == "explicit" && uniqueMod.Foulborn?.Any(o => o.Id == mod.Id) == true;

    static UniqueRollPool? Pool(CraftUnique unique, int index) =>
        unique.Rolls is { } rolls && index >= 0 && index < rolls.Count ? rolls[index] : null;

    static (int Min, int Max) Normalize((int Min, int Max) range) =>
        range.Min <= range.Max ? range : (range.Max, range.Min);

    static bool Holds(UniqueRollOption option, CraftedMod mod)
    {
        if (option.Id != mod.Id) return false;
        for (int i = 0; i < mod.Values.Count; i++)
        {
            if (i < option.Ranges.Count)
            {
                var (min, max) = Normalize(option.Ranges[i]);
                if (mod.Values[i] < min || mod.Values[i] > max) return false;
            }
            else if (i < option.Values.Count)
            {
                if (mod.Values[i] != option.Values[i]) return false;
            }
            else return false;
        }
        return true;
    }

    static bool ValuesEqual(UniqueRollOption option, CraftedMod mod) =>
        option.Id == mod.Id && option.Values.SequenceEqual(mod.Values);

    /// <summary>Whether two options are the same draw: the same mod and the same representative values. Across pools this
    /// makes two drawn slots hold the same option; within one pool the options are told apart by their place.</summary>
    static bool SameOption(UniqueRollOption a, UniqueRollOption b) =>
        a.Id == b.Id && a.Values.SequenceEqual(b.Values);

    static int DistinctWeightedOptionCount(UniqueRollPool pool)
    {
        var distinct = new List<UniqueRollOption>();
        foreach (var option in pool.Options)
        {
            if (option.Weight <= 0) continue;
            if (!distinct.Any(o => SameOption(o, option)))
                distinct.Add(option);
        }
        return distinct.Count;
    }

    /// <summary>Whether an option cannot join another drawn slot's: the same option, or in a pool that repeats only one it
    /// excludes.</summary>
    static bool Blocked(UniqueRollPool pool, UniqueRollOption option, UniqueRollOption other) =>
        pool.Repeats
            ? option.Excludes?.Contains(other.Id) == true || other.Excludes?.Contains(option.Id) == true
            : SameOption(option, other);

    static (int Index, UniqueRollOption Option)? FindOption(UniqueRollPool pool, CraftedMod mod)
    {
        UniqueRollOption? fallback = null, sameValues = null;
        int fallbackIndex = -1, sameValuesIndex = -1;
        for (int index = 0; index < pool.Options.Count; index++)
        {
            var option = pool.Options[index];
            if (option.Id != mod.Id) continue;
            if (Holds(option, mod)) return (index, option);
            if (sameValues is null && ValuesEqual(option, mod)) { sameValues = option; sameValuesIndex = index; }
            if (fallback is null) { fallback = option; fallbackIndex = index; }
        }
        if (sameValues is not null) return (sameValuesIndex, sameValues);
        if (fallback is not null) return (fallbackIndex, fallback);
        return null;
    }

    /// <summary>Whether a modifier choice matches a search query: every whitespace-separated part of the query is
    /// contained, ignoring case, in the choice's text or id. An empty query matches everything.</summary>
    public static bool MatchesChoice(string text, string id, string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .All(part => text.Contains(part, StringComparison.OrdinalIgnoreCase)
                || id.Contains(part, StringComparison.OrdinalIgnoreCase));

    static UniqueMod FromOption(UniqueRollOption option, string section) =>
        new(option.Id, section, option.Values, option.Ranges);

    static UniqueMod FromFoulborn(UniqueFoulbornMod option, string section) =>
        new(option.Id, section, option.Values, option.Ranges);

    /// <summary>The unique modifier a crafted mod in a known slot currently is, with its own ranges: a fixed mod, a drawn
    /// option (preferring the option whose ranges hold the current values when several share an id), or a Foulborn
    /// replacement.</summary>
    public static UniqueMod? ActiveMod(CraftUnique unique, CraftedMod mod, int slot) =>
        ActiveMod(unique, mod, slot, null);

    public static UniqueMod? ActiveMod(CraftUnique unique, CraftedMod mod, int slot, int? itemLevel)
    {
        var template = TemplateMods(unique, itemLevel);
        if (slot < 0 || slot >= template.Count || template[slot].Section != mod.Section) return null;
        var uniqueMod = template[slot];
        if (uniqueMod.Roll is int rollIndex && Pool(unique, rollIndex) is { } pool)
        {
            if (FindOption(pool, mod) is { } match) return FromOption(match.Option, uniqueMod.Section);
            if (IsFoulbornReplacement(uniqueMod, mod))
                return FromFoulborn(uniqueMod.Foulborn!.First(o => o.Id == mod.Id), uniqueMod.Section);
            if (uniqueMod.Id == mod.Id) return uniqueMod;
            return null;
        }
        if (uniqueMod.Id == mod.Id) return uniqueMod;
        if (IsFoulbornReplacement(uniqueMod, mod))
            return FromFoulborn(uniqueMod.Foulborn!.First(o => o.Id == mod.Id), uniqueMod.Section);
        return null;
    }

    static bool Conflicts(UniqueRollPool pool, UniqueRollOption candidate, IReadOnlyList<UniqueRollOption> taken,
        IReadOnlyDictionary<string, CraftMod> catalogMods)
    {
        if (pool.Distinct is "family" or "stats")
        {
            var candidateMod = catalogMods.GetValueOrDefault(candidate.Id);
            if (candidateMod is null) return false;
            foreach (var other in taken)
            {
                if (catalogMods.GetValueOrDefault(other.Id) is not { } otherMod) continue;
                if (pool.Distinct == "family"
                    && candidateMod.Families.Any(otherMod.Families.Contains)) return true;
                if (pool.Distinct == "stats"
                    && candidateMod.Stats.Any(c => otherMod.Stats.Any(o => o.Id == c.Id))) return true;
            }
        }
        return false;
    }

    /// <summary>The drawing option a slot currently holds, or null when it is no option of its pool (a Foulborn
    /// replacement, a fixed mod, or a slot with no random pool).</summary>
    public static UniqueRollOption? OptionForSlot(CraftUnique unique, IReadOnlyList<CraftedMod> mods, int slot) =>
        DrawnOption(unique, mods, slot, null);

    public static UniqueRollOption? OptionForSlot(CraftUnique unique, IReadOnlyList<CraftedMod> mods, int slot, int? itemLevel) =>
        DrawnOption(unique, mods, slot, itemLevel);

    static UniqueRollOption? DrawnOption(CraftUnique unique, IReadOnlyList<CraftedMod> mods, int slot, int? itemLevel = null)
    {
        var template = TemplateMods(unique, itemLevel);
        if (slot < 0 || slot >= template.Count || slot >= mods.Count) return null;
        if (template[slot].Roll is not int rollIndex || Pool(unique, rollIndex) is not { } pool) return null;
        if (IsFoulbornReplacement(template[slot], mods[slot])) return null;
        return FindOption(pool, mods[slot]) is { } match ? match.Option : null;
    }

    /// <summary>The options a drawn slot may take now: weighted above zero, not the same option (id and values) as any
    /// other drawn slot of the unique whatever its pool (in a pool that repeats: none another slot excludes), and adhering to this pool's "family" or "stats" distinct rule
    /// against the other draws of the same pool.</summary>
    public static IReadOnlyList<UniqueRollOption> OptionsForSlot(CraftUnique unique, IReadOnlyList<CraftedMod> mods, int slot,
        IReadOnlyDictionary<string, CraftMod> catalogMods) =>
        OptionsForSlot(unique, mods, slot, catalogMods, null);

    public static IReadOnlyList<UniqueRollOption> OptionsForSlot(CraftUnique unique, IReadOnlyList<CraftedMod> mods, int slot,
        IReadOnlyDictionary<string, CraftMod> catalogMods, int? itemLevel)
    {
        var template = TemplateMods(unique, itemLevel);
        if (slot < 0 || slot >= template.Count) return [];
        if (template[slot].Roll is not int rollIndex || Pool(unique, rollIndex) is not { } pool) return [];
        var taken = new List<UniqueRollOption>();    // options other drawn slots hold, whatever their pool
        var samePool = new List<UniqueRollOption>(); // … of this pool, for the distinct rule
        for (int i = 0; i < template.Count && i < mods.Count; i++)
        {
            if (i == slot) continue;
            if (template[i].Roll is not int otherRoll || Pool(unique, otherRoll) is not { } otherPool) continue;
            if (IsFoulbornReplacement(template[i], mods[i])) continue;
            if (FindOption(otherPool, mods[i]) is not { } match) continue;
            if (!taken.Any(o => SameOption(o, match.Option))) taken.Add(match.Option);
            if (otherRoll == rollIndex) samePool.Add(match.Option);
        }
        var options = new List<UniqueRollOption>();
        foreach (var option in pool.Options)
        {
            if (option.Weight <= 0) continue;
            if (taken.Any(o => Blocked(pool, option, o))) continue;
            if (Conflicts(pool, option, samePool, catalogMods)) continue;
            options.Add(option);
        }
        return options;
    }

    static int[] RollOptionValues(UniqueRollOption option, IReadOnlyDictionary<string, CraftMod> catalogMods, Random random)
    {
        var mod = catalogMods.GetValueOrDefault(option.Id);
        int count = mod?.Stats.Count ?? Math.Max(option.Values.Count, option.Ranges.Count);
        var values = new int[count];
        for (int i = 0; i < count; i++)
        {
            int min, max;
            if (i < option.Ranges.Count) (min, max) = Normalize(option.Ranges[i]);
            else if (mod is not null && i < mod.Stats.Count)
            {
                var stat = mod.Stats[i];
                (min, max) = (Math.Min(stat.Min, stat.Max), Math.Max(stat.Min, stat.Max));
            }
            else if (i < option.Values.Count) min = max = option.Values[i];
            else min = max = 0;
            values[i] = min == max ? min : random.Next(min, max + 1);
        }
        return values;
    }

    /// <summary>Rolls every random modifier slot of a unique: each draw is chosen by weight among the options still allowed
    /// (no draw may repeat the same option as another slot of the unique whatever its pool unless the pool repeats, and no shared family or stat
    /// for a pool's "family"/"stats" rule), then each of its values rolls evenly within its range. Other mods, a Foulborn
    /// replacement and a chosen corruption implicit stay as they are. Without active mods the unique's template mods are
    /// the starting point.</summary>
    public static List<CraftedMod> RollModifiers(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> catalogMods, Random random,
        IReadOnlyList<CraftedMod>? activeMods) =>
        RollModifiers(unique, catalogMods, random, activeMods, null);

    static bool MatchesTemplateSlot(CraftUnique unique, UniqueMod templateMod, CraftedMod activeMod)
    {
        if (activeMod.Section != templateMod.Section) return false;
        if (templateMod.Roll is int rollIndex && Pool(unique, rollIndex) is { } pool)
            return activeMod.Id == templateMod.Id
                || IsFoulbornReplacement(templateMod, activeMod)
                || FindOption(pool, activeMod) is not null;
        return activeMod.Id == templateMod.Id
            || IsFoulbornReplacement(templateMod, activeMod);
    }

    static bool IsCorruptionImplicit(CraftedMod active, IReadOnlyDictionary<string, CraftMod> catalogMods) =>
        catalogMods.TryGetValue(active.Id, out var mod) && mod.Generation == 5;

    readonly record struct AlignScore(int Exact, int Core, int Fallback, int SlotBias) : IComparable<AlignScore>
    {
        public static AlignScore operator +(AlignScore a, AlignScore b) =>
            new(a.Exact + b.Exact, a.Core + b.Core, a.Fallback + b.Fallback, a.SlotBias + b.SlotBias);

        public int CompareTo(AlignScore other)
        {
            int c = Exact.CompareTo(other.Exact);
            if (c != 0) return c;
            c = Core.CompareTo(other.Core);
            if (c != 0) return c;
            c = Fallback.CompareTo(other.Fallback);
            if (c != 0) return c;
            return SlotBias.CompareTo(other.SlotBias);
        }
    }

    static bool[] ComputeCoreSlots(CraftUnique unique, IReadOnlyList<UniqueMod> template)
    {
        var isCore = new bool[template.Count];
        var seenByPool = new Dictionary<int, int>();
        for (int t = 0; t < template.Count; t++)
        {
            if (template[t].Roll is not int rollIndex || Pool(unique, rollIndex) is not { } pool || pool.HighLevel is null)
            {
                isCore[t] = true;
                continue;
            }
            int seen = seenByPool.GetValueOrDefault(rollIndex);
            seenByPool[rollIndex] = seen + 1;
            int baseCount = Math.Max(0, pool.BaseCount ?? pool.Count ?? 0);
            isCore[t] = seen < baseCount;
        }
        return isCore;
    }

    internal static (List<(int TemplateIndex, int ActiveIndex)> Pairs, int Consumed) AlignTemplateSlots(
        CraftUnique unique,
        IReadOnlyList<UniqueMod> template,
        IReadOnlyList<CraftedMod> activeMods,
        IReadOnlyDictionary<string, CraftMod> catalogMods)
    {
        int tCount = template.Count;
        int aCount = activeMods.Count;
        if (tCount == 0 || aCount == 0)
            return ([], 0);

        var isCoreSlot = ComputeCoreSlots(unique, template);
        var dp = new AlignScore[tCount + 1, aCount + 1];

        bool CanFallback(int t, int a, bool isExact) =>
            !isExact
            && activeMods[a].Section == template[t].Section
            && !IsCorruptionImplicit(activeMods[a], catalogMods)
            && ((activeMods[a].Section != "implicit" && isCoreSlot[t]) || dp[t + 1, a + 1].Exact > 0);

        for (int t = tCount - 1; t >= 0; t--)
        {
            var templateMod = template[t];
            for (int a = aCount - 1; a >= 0; a--)
            {
                var active = activeMods[a];
                // Option 1: stop aligning here (activeMods[a..] remain trailing unconsumed mods).
                AlignScore best = default;

                // Option 2: skip template[t].
                var skip = dp[t + 1, a];
                if (skip.CompareTo(best) > 0)
                    best = skip;

                // Option 3: match template[t] with activeMods[a] (exact or non-corruption legacy fallback).
                bool isExact = MatchesTemplateSlot(unique, templateMod, active);
                if (isExact || CanFallback(t, a, isExact))
                {
                    var matchScore = dp[t + 1, a + 1] + new AlignScore(
                        isExact ? 1 : 0,
                        isExact && isCoreSlot[t] ? 1 : 0,
                        isExact ? 0 : 1,
                        tCount - t);
                    if (matchScore.CompareTo(best) > 0)
                        best = matchScore;
                }

                dp[t, a] = best;
            }
        }

        if (dp[0, 0].Exact == 0 && dp[0, 0].Fallback == 0)
            return ([], 0);

        var consumedByPool = new Dictionary<int, List<UniqueRollOption>>();
        var consumedAll = new List<(int PoolIndex, UniqueRollOption Option)>();

        bool CheckPoolConflict(int t, int a, bool isExact, out UniqueRollOption? matchedOption)
        {
            matchedOption = null;
            var templateMod = template[t];
            var active = activeMods[a];
            if (!isExact || templateMod.Roll is not int rollIndex || Pool(unique, rollIndex) is not { } pool
                || IsFoulbornReplacement(templateMod, active) || FindOption(pool, active) is not { } match)
                return false;

            matchedOption = match.Option;
            for (int i = 0; i < consumedAll.Count; i++)
            {
                var r = consumedAll[i];
                if ((pool.Repeats || r.PoolIndex != rollIndex) && Blocked(pool, match.Option, r.Option))
                    return true;
            }
            if (consumedByPool.TryGetValue(rollIndex, out var consumedInPool))
            {
                for (int i = 0; i < consumedInPool.Count; i++)
                {
                    if (Blocked(pool, match.Option, consumedInPool[i]))
                        return true;
                }
                if (Conflicts(pool, match.Option, consumedInPool, catalogMods))
                    return true;
            }
            return false;
        }

        // Conflict-aware bounded DFS pruned by dp[t, a] upper bounds: find the highest-scoring
        // conflict-free alignment achieving targetExact = dp[0, 0].Exact.
        const int MaxDfsNodes = 4096;
        int targetExact = dp[0, 0].Exact;
        int visitedNodes = 0;
        bool budgetExhausted = false;
        bool hasBest = false;
        AlignScore bestScore = default;
        List<(int TemplateIndex, int ActiveIndex)>? bestPairs = null;
        int bestConsumed = 0;
        var currentPairs = new List<(int TemplateIndex, int ActiveIndex)>(Math.Min(tCount, aCount));

        void Dfs(int t, int a, AlignScore curScore)
        {
            if (visitedNodes >= MaxDfsNodes)
            {
                budgetExhausted = true;
                return;
            }
            visitedNodes++;

            var rem = dp[t, a];
            if (curScore.Exact + rem.Exact < targetExact)
                return;
            var upper = curScore + rem;
            if (hasBest && upper.CompareTo(bestScore) <= 0)
                return;

            if (t == tCount || a == aCount || (rem.Exact == 0 && rem.Fallback == 0))
            {
                if (curScore.Exact == targetExact && (!hasBest || curScore.CompareTo(bestScore) > 0))
                {
                    hasBest = true;
                    bestScore = curScore;
                    bestPairs = [.. currentPairs];
                    bestConsumed = a;
                }
                return;
            }

            var templateMod = template[t];
            var active = activeMods[a];
            bool isExact = MatchesTemplateSlot(unique, templateMod, active);
            bool canFallback = CanFallback(t, a, isExact);
            bool poolConflict = CheckPoolConflict(t, a, isExact, out var matchedOption);

            bool canMatch = false;
            AlignScore matchNextScore = default;
            AlignScore matchUpper = default;
            if ((isExact && !poolConflict) || canFallback)
            {
                matchNextScore = curScore + new AlignScore(
                    isExact ? 1 : 0,
                    isExact && isCoreSlot[t] ? 1 : 0,
                    isExact ? 0 : 1,
                    tCount - t);
                matchUpper = matchNextScore + dp[t + 1, a + 1];
                canMatch = matchUpper.Exact >= targetExact && (!hasBest || matchUpper.CompareTo(bestScore) > 0);
            }

            var skipUpper = curScore + dp[t + 1, a];
            bool canSkip = skipUpper.Exact >= targetExact && (!hasBest || skipUpper.CompareTo(bestScore) > 0);

            void TryMatch()
            {
                if (hasBest && matchUpper.CompareTo(bestScore) <= 0)
                    return;
                List<UniqueRollOption>? poolList = null;
                bool pushedOption = false;
                if (matchedOption is not null && templateMod.Roll is int rIdx)
                {
                    if (!consumedByPool.TryGetValue(rIdx, out poolList))
                        consumedByPool[rIdx] = poolList = [];
                    poolList.Add(matchedOption);
                    consumedAll.Add((rIdx, matchedOption));
                    pushedOption = true;
                }
                currentPairs.Add((t, a));
                Dfs(t + 1, a + 1, matchNextScore);
                currentPairs.RemoveAt(currentPairs.Count - 1);
                if (pushedOption)
                {
                    consumedAll.RemoveAt(consumedAll.Count - 1);
                    poolList!.RemoveAt(poolList.Count - 1);
                }
            }

            void TrySkip()
            {
                if (hasBest && skipUpper.CompareTo(bestScore) <= 0)
                    return;
                Dfs(t + 1, a, curScore);
            }

            if (canMatch && canSkip)
            {
                if (matchUpper.CompareTo(skipUpper) >= 0)
                {
                    TryMatch();
                    if (!budgetExhausted) TrySkip();
                }
                else
                {
                    TrySkip();
                    if (!budgetExhausted) TryMatch();
                }
            }
            else if (canMatch)
            {
                TryMatch();
            }
            else if (canSkip)
            {
                TrySkip();
            }
        }

        Dfs(0, 0, default);
        if (hasBest)
            return (bestPairs!, bestConsumed);

        // Fallback for genuinely corrupted/impossible saved items (or node budget hit before
        // finding a conflict-free alignment): unconstrained DP greedy backtracking.
        consumedByPool.Clear();
        consumedAll.Clear();
        var pairs = new List<(int TemplateIndex, int ActiveIndex)>(Math.Min(tCount, aCount));
        int curT = 0, curA = 0;
        while (curT < tCount && curA < aCount)
        {
            var best = dp[curT, curA];
            if (best.Exact == 0 && best.Fallback == 0)
                break;

            var templateMod = template[curT];
            var active = activeMods[curA];
            bool isExact = MatchesTemplateSlot(unique, templateMod, active);
            bool canFallback = CanFallback(curT, curA, isExact);
            bool poolConflict = CheckPoolConflict(curT, curA, isExact, out var matchedOption);

            if (poolConflict && dp[curT + 1, curA].Exact >= best.Exact)
            {
                curT++;
                continue;
            }

            if (isExact || canFallback)
            {
                var matchScore = dp[curT + 1, curA + 1] + new AlignScore(
                    isExact ? 1 : 0,
                    isExact && isCoreSlot[curT] ? 1 : 0,
                    isExact ? 0 : 1,
                    tCount - curT);
                if (matchScore.CompareTo(best) == 0)
                {
                    if (matchedOption is not null && templateMod.Roll is int rIdx)
                    {
                        if (!consumedByPool.TryGetValue(rIdx, out var list))
                            consumedByPool[rIdx] = list = [];
                        list.Add(matchedOption);
                        consumedAll.Add((rIdx, matchedOption));
                    }
                    pairs.Add((curT, curA));
                    curT++;
                    curA++;
                    continue;
                }
            }

            curT++;
        }
        return (pairs, curA);
    }

    static readonly IReadOnlyDictionary<string, CraftMod> EmptyCatalogMods = new Dictionary<string, CraftMod>();

    /// <summary>The first index in <paramref name="activeMods"/> that is not aligned to a template slot of
    /// <paramref name="unique"/> at <paramref name="itemLevel"/> (for example, a trailing Vaal corruption implicit).</summary>
    public static int TrailingModStartIndex(CraftUnique unique, IReadOnlyList<CraftedMod> activeMods, int? itemLevel = null,
        IReadOnlyDictionary<string, CraftMod>? catalogMods = null) =>
        AlignTemplateSlots(unique, TemplateMods(unique, itemLevel), activeMods, catalogMods ?? EmptyCatalogMods).Consumed;

    public static List<CraftedMod> RollModifiers(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> catalogMods, Random random,
        IReadOnlyList<CraftedMod>? activeMods = null, int? itemLevel = null)
    {
        var template = TemplateMods(unique, itemLevel);
        var source = activeMods is null
            ? template.Select(m => new CraftedMod { Id = m.Id, Section = m.Section, Values = [.. m.Values] }).ToList()
            : activeMods.Select(m => new CraftedMod { Id = m.Id, Section = m.Section, Values = [.. m.Values] }).ToList();
        if (!HasRolls(unique)) return source;
        var slotsByPool = new Dictionary<int, List<int>>();
        var (aligned, _) = AlignTemplateSlots(unique, template, source, catalogMods);
        foreach (var (t, slot) in aligned)
        {
            var uniqueMod = template[t];
            if (uniqueMod.Roll is not int rollIndex || Pool(unique, rollIndex) is null) continue;
            if (IsFoulbornReplacement(uniqueMod, source[slot])) continue;
            if (!slotsByPool.TryGetValue(rollIndex, out var slots)) slotsByPool[rollIndex] = slots = [];
            slots.Add(slot);
        }
        var rolled = new List<(int PoolIndex, UniqueRollOption Option)>();
        var leftTaken = new Dictionary<int, List<UniqueRollOption>>();
        var leftIndices = new Dictionary<int, HashSet<int>>();
        CountLeftovers(unique, source, aligned.Select(a => a.ActiveIndex), rolled, leftTaken, leftIndices);
        foreach (var (rollIndex, slots) in slotsByPool)
        {
            var pool = Pool(unique, rollIndex)!;
            var taken = leftTaken.TryGetValue(rollIndex, out var lt) ? lt : [];
            var takenIndices = leftIndices.TryGetValue(rollIndex, out var li) ? li : [];
            foreach (int slot in slots)
            {
                var candidates = new List<(int Index, UniqueRollOption Option)>();
                double total = 0;
                for (int index = 0; index < pool.Options.Count; index++)
                {
                    var option = pool.Options[index];
                    if (option.Weight <= 0 || !pool.Repeats && takenIndices.Contains(index)) continue;
                    if (rolled.Any(r => (pool.Repeats || r.PoolIndex != rollIndex) && Blocked(pool, option, r.Option))) continue;
                    if (Conflicts(pool, option, taken, catalogMods)) continue;
                    candidates.Add((index, option));
                    total += option.Weight;
                }
                if (candidates.Count == 0) continue;
                double roll = random.NextDouble() * total;
                double running = 0;
                int chosenIndex = candidates[0].Index;
                UniqueRollOption chosenOption = candidates[0].Option;
                foreach (var (index, option) in candidates)
                {
                    running += option.Weight;
                    if (roll < running) { chosenIndex = index; chosenOption = option; break; }
                }
                takenIndices.Add(chosenIndex);
                taken.Add(chosenOption);
                rolled.Add((rollIndex, chosenOption));
                source[slot] = new CraftedMod
                {
                    Id = chosenOption.Id,
                    Section = source[slot].Section,
                    Values = [.. RollOptionValues(chosenOption, catalogMods, random)],
                };
            }
        }
        return source;
    }

    /// <summary>The shape and mods of a saved item opened at its own item level: the shape when its mods fill the
    /// slots there, else the mods grown or trimmed (picks kept) from the level whose shape they actually hold: the
    /// catalogue's, then each rise, then the lowest. Shared by both crafter windows.</summary>
    public static (CraftUnique Shape, List<CraftedMod> Mods) OpenAtItemLevel(CraftUnique unique,
        IReadOnlyDictionary<string, CraftMod> catalogMods, IReadOnlyList<CraftedMod> mods, int itemLevel, Random random,
        bool volatileMode = false)
    {
        var leveled = AtItemLevel(unique, itemLevel);
        if (HoldsSlots(leveled, mods)) return (leveled, [.. mods]);
        var levels = new[] { unique.ItemLevel }.Concat(Rises(unique).Select(r => r.ItemLevel)).Append(1).Distinct();
        int from = levels.FirstOrDefault(l => HoldsSlots(AtItemLevel(unique, l), mods), unique.ItemLevel);
        return (leveled, AdjustForItemLevel(unique, catalogMods, mods, from, itemLevel, random, volatileMode));
    }

    /// <summary>Adjusts <paramref name="activeMods"/> when <paramref name="unique"/>'s item level crosses a rising
    /// pool's <c>highLevel</c> threshold, keeping existing drawn modifiers and trailing corruption implicits while
    /// adding or trimming slots to match the new level's draw count.</summary>
    public static List<CraftedMod> AdjustForItemLevel(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> catalogMods,
        IReadOnlyList<CraftedMod> activeMods, int previousItemLevel, int newItemLevel, Random random, bool volatileMode = false)
    {
        var prevTemplate = TemplateMods(unique, previousItemLevel);
        var nextTemplate = TemplateMods(unique, newItemLevel);
        if (prevTemplate.Count == nextTemplate.Count)
        {
            bool same = true;
            for (int i = 0; i < prevTemplate.Count; i++)
                if (prevTemplate[i].Roll != nextTemplate[i].Roll) { same = false; break; }
            if (same)
                return activeMods.Select(m => new CraftedMod { Id = m.Id, Section = m.Section, Values = [.. m.Values] }).ToList();
        }

        var fixedQueue = new Queue<CraftedMod>();
        var poolQueues = new Dictionary<int, Queue<CraftedMod>>();
        var (aligned, consumed) = AlignTemplateSlots(unique, prevTemplate, activeMods, catalogMods);
        foreach (var (t, a) in aligned)
        {
            var active = activeMods[a];
            var copy = new CraftedMod { Id = active.Id, Section = active.Section, Values = [.. active.Values] };
            if (prevTemplate[t].Roll is int rollIndex)
            {
                if (!poolQueues.TryGetValue(rollIndex, out var q)) poolQueues[rollIndex] = q = new();
                q.Enqueue(copy);
            }
            else
            {
                fixedQueue.Enqueue(copy);
            }
        }

        var result = new List<CraftedMod?>(nextTemplate.Count + Math.Max(0, activeMods.Count - prevTemplate.Count));
        var addedSlots = new List<int>();
        var rolled = new List<(int PoolIndex, UniqueRollOption Option)>();
        var takenByPool = new Dictionary<int, List<UniqueRollOption>>();
        var takenIndicesByPool = new Dictionary<int, HashSet<int>>();

        for (int i = 0; i < nextTemplate.Count; i++)
        {
            var nextMod = nextTemplate[i];
            if (nextMod.Roll is not int rollIndex)
            {
                result.Add(fixedQueue.Count > 0
                    ? fixedQueue.Dequeue()
                    : new CraftedMod { Id = nextMod.Id, Section = nextMod.Section, Values = [.. nextMod.Values] });
                continue;
            }
            if (poolQueues.TryGetValue(rollIndex, out var q) && q.Count > 0)
            {
                var existing = q.Dequeue();
                result.Add(existing);
                if (Pool(unique, rollIndex) is { } pool && !IsFoulbornReplacement(nextMod, existing)
                    && FindOption(pool, existing) is { } match)
                {
                    rolled.Add((rollIndex, match.Option));
                    if (!takenByPool.TryGetValue(rollIndex, out var list)) takenByPool[rollIndex] = list = [];
                    list.Add(match.Option);
                    if (!takenIndicesByPool.TryGetValue(rollIndex, out var set)) takenIndicesByPool[rollIndex] = set = [];
                    set.Add(match.Index);
                }
            }
            else
            {
                result.Add(null);
                addedSlots.Add(i);
            }
        }

        CountLeftovers(unique, activeMods, aligned.Select(a => a.ActiveIndex), rolled, takenByPool, takenIndicesByPool);
        foreach (int slot in addedSlots)
        {
            if (nextTemplate[slot].Roll is not int rollIndex || Pool(unique, rollIndex) is not { } pool) continue;
            if (!takenByPool.TryGetValue(rollIndex, out var taken)) takenByPool[rollIndex] = taken = [];
            if (!takenIndicesByPool.TryGetValue(rollIndex, out var takenIndices)) takenIndicesByPool[rollIndex] = takenIndices = [];
            var candidates = new List<(int Index, UniqueRollOption Option)>();
            double total = 0;
            for (int index = 0; index < pool.Options.Count; index++)
            {
                var option = pool.Options[index];
                if (option.Weight <= 0 || !pool.Repeats && takenIndices.Contains(index)) continue;
                if (rolled.Any(r => (pool.Repeats || r.PoolIndex != rollIndex) && Blocked(pool, option, r.Option))) continue;
                if (Conflicts(pool, option, taken, catalogMods)) continue;
                candidates.Add((index, option));
                total += option.Weight;
            }
            if (candidates.Count == 0) continue;
            double roll = random.NextDouble() * total;
            double running = 0;
            int chosenIndex = candidates[0].Index;
            UniqueRollOption chosenOption = candidates[0].Option;
            foreach (var (index, option) in candidates)
            {
                running += option.Weight;
                if (roll < running) { chosenIndex = index; chosenOption = option; break; }
            }
            takenIndices.Add(chosenIndex);
            taken.Add(chosenOption);
            rolled.Add((rollIndex, chosenOption));
            var drawn = new CraftedMod
            {
                Id = chosenOption.Id,
                Section = nextTemplate[slot].Section,
                Values = [.. RollOptionValues(chosenOption, catalogMods, random)],
            };
            result[slot] = volatileMode ? RollVolatileMod(unique, catalogMods, random, drawn, slot, newItemLevel) : drawn;
        }

        var final = new List<CraftedMod>(result.Count);
        foreach (var mod in result)
        {
            if (mod is not null)
                final.Add(mod);
        }
        for (int i = consumed; i < activeMods.Count; i++)
            final.Add(new CraftedMod { Id = activeMods[i].Id, Section = activeMods[i].Section, Values = [.. activeMods[i].Values] });
        return final;
    }

    /// <summary>The range a scalable stat can show after a Volatile Vaal Orb: the rounded 0.78 and 1.22 ends of the
    /// native min and max. An unscalable mod or stat keeps its native range.</summary>
    public static (int Min, int Max) VolatileRange(CraftMod mod, CraftStat stat, (int Min, int Max) native)
    {
        if (!Scales(mod, stat)) return native;
        decimal[] ends =
        [
            native.Min * 0.78m, native.Min * 1.22m,
            native.Max * 0.78m, native.Max * 1.22m,
        ];
        int a = Round(ends.Min()), b = Round(ends.Max());
        return (Math.Min(a, b), Math.Max(a, b));
    }

    /// <summary>One scaled value, rounded to the nearest integer with halves away from zero, as the server does.</summary>
    public static int VolatileValue(int nativeValue, int percent) =>
        Round((decimal)nativeValue * percent / 100);

    /// <summary>One explicit mod as a surviving Volatile Vaal Orb result: values rolled in its active ranges and scaled by
    /// the mod's volatile percent.</summary>
    public static CraftedMod RollVolatileMod(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> catalogMods, Random random,
        CraftedMod active, int slot) =>
        RollVolatileMod(unique, catalogMods, random, active, slot, null);

    public static CraftedMod RollVolatileMod(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> catalogMods, Random random,
        CraftedMod active, int slot, int? itemLevel)
    {
        var uniqueMod = ActiveMod(unique, active, slot, itemLevel);
        if (active.Section != "explicit" || uniqueMod is null || !catalogMods.TryGetValue(active.Id, out var mod))
            return new CraftedMod { Id = active.Id, Section = active.Section, Values = [.. active.Values] };
        int percent = random.Next(MinPercent, MaxPercent + 1);
        var values = new int[mod.Stats.Count];
        for (int i = 0; i < values.Length; i++)
        {
            var (min, max) = i < uniqueMod.Ranges.Count
                ? uniqueMod.Ranges[i]
                : (Math.Min(mod.Stats[i].Min, mod.Stats[i].Max), Math.Max(mod.Stats[i].Min, mod.Stats[i].Max));
            if (min > max) (min, max) = (max, min);
            int value = random.Next(min, max + 1);
            values[i] = Scales(mod, mod.Stats[i]) ? VolatileValue(value, percent) : value;
        }
        return new CraftedMod { Id = active.Id, Section = active.Section, Values = [.. values] };
    }

    /// <summary>The explicit mods of a unique rerolled as a surviving Volatile Vaal Orb result, in item mod order. Hidden,
    /// implicit and other non-explicit mods stay as they were.</summary>
    public static List<CraftedMod> RollVolatile(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> catalogMods, Random random,
        IReadOnlyList<CraftedMod>? activeMods) =>
        RollVolatile(unique, catalogMods, random, activeMods, null);

    public static List<CraftedMod> RollVolatile(CraftUnique unique, IReadOnlyDictionary<string, CraftMod> catalogMods, Random random,
        IReadOnlyList<CraftedMod>? activeMods = null, int? itemLevel = null)
    {
        var source = activeMods ?? [.. TemplateMods(unique, itemLevel).Select(m => new CraftedMod { Id = m.Id, Section = m.Section, Values = [.. m.Values] })];
        var rolled = new List<CraftedMod>(source.Count);
        for (int slot = 0; slot < source.Count; slot++)
            rolled.Add(RollVolatileMod(unique, catalogMods, random, source[slot], slot, itemLevel));
        return rolled;
    }

    static int Round(decimal value) =>
        (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);
}
