using System.Text.Json;
using Waypoint;

namespace Waypoint.Tests;

public class UniqueCraftingTests
{
    static CraftMod Mod(string id, params (int Min, int Max)[] ranges) =>
        new(id, "", 1, 1, 1, [], [], [.. ranges.Select((r, i) => new CraftStat($"stat{i}", r.Min, r.Max))]);

    static UniqueMod Slot(string id, int? roll) => new(id, "explicit", [1], [(1, 2)], null, roll);
    static UniqueRollPool Pool(int? level = null, int? count = null) => new(null,
        [new UniqueRollOption("A", [1], [(1, 2)]), new UniqueRollOption("B", [1], [(1, 2)]), new UniqueRollOption("C", [1], [(1, 2)]), new UniqueRollOption("D", [1], [(1, 2)])],
        false, HighLevel: level, HighLevelCount: count);

    static CraftUnique Eye(params UniqueRollPool[] pools) => new("Eye", "Metadata/Items/Jewels/JewelInt", "Jewel", 85, [], 0, false,
        [Slot("Fixed", null), Slot("A", 0), Slot("B", 0), .. pools.Length > 1 ? new[] { Slot("B", 1) } : []], pools);

    static readonly Dictionary<string, CraftMod> CatalogMods = new[] { "A", "B", "C", "D" }.ToDictionary(id => id, id => Mod(id, (1, 2)));

    static List<CraftedMod> Item(CraftUnique unique) =>
        [.. unique.Mods.Select(m => new CraftedMod { Id = m.Id, Section = m.Section, Values = [.. m.Values] })];

    [Fact]
    public void The_three_implicit_kinds_are_told_apart_when_the_list_is_rebuilt_in_another_language()
    {
        Assert.False(UniqueCrafting.SameKind(null, true, null, null, false, null));
        Assert.False(UniqueCrafting.SameKind(null, false, "eldritch", null, true, null));
        Assert.False(UniqueCrafting.SameKind(null, false, "eldritch", null, false, null));
        Assert.True(UniqueCrafting.SameKind(null, true, null, null, true, null));
        Assert.True(UniqueCrafting.SameKind(null, false, "eldritch", null, false, "eldritch"));
    }

    [Fact]
    public void AtItemLevel_adds_the_random_slot_from_the_rising_level_and_AdjustForItemLevel_follows()
    {
        var template = Eye(Pool(86, 3));
        Assert.Same(template, UniqueCrafting.AtItemLevel(template, 85));
        var at86 = UniqueCrafting.AtItemLevel(template, 100);
        Assert.Equal([null, 0, 0, 0], at86.Mods.Select(m => m.Roll));
        Assert.Equal([new UniqueLevelRows(86, 3)], UniqueCrafting.Rises(template));
        Assert.Equal(86, UniqueCrafting.NextRise(template, 85)!.ItemLevel);
        Assert.Null(UniqueCrafting.NextRise(template, 86));
        var grown = UniqueCrafting.AdjustForItemLevel(template, CatalogMods, Item(template), 85, 100, new Random(1));
        Assert.Equal(4, grown.Count);
        Assert.Equal("Fixed", grown[0].Id);
        Assert.Equal(3, grown.Skip(1).Select(m => m.Id).Distinct().Count());
        var shrunk = UniqueCrafting.AdjustForItemLevel(template, CatalogMods, grown, 100, 85, new Random(1));
        Assert.Equal(grown.Take(3).Select(m => m.Id), shrunk.Select(m => m.Id));
        // Only the new slot was drawn: the user's choices stay.
        Assert.Equal(Item(template).Select(m => m.Id), grown.Take(3).Select(m => m.Id));
    }

    [Fact]
    public void Several_pools_grow_and_shrink_each_by_itself_and_the_hint_totals_the_rows()
    {
        var template = Eye(Pool(86, 3), Pool(90, 2));
        Assert.Equal([new UniqueLevelRows(86, 4), new UniqueLevelRows(90, 5)], UniqueCrafting.Rises(template));
        var at86 = UniqueCrafting.AtItemLevel(template, 88);
        Assert.Equal([null, 0, 0, 0, 1], at86.Mods.Select(m => m.Roll));
        var at90 = UniqueCrafting.AtItemLevel(template, 90);
        Assert.Equal([null, 0, 0, 0, 1, 1], at90.Mods.Select(m => m.Roll));
        var grown = UniqueCrafting.AdjustForItemLevel(template, CatalogMods,
            UniqueCrafting.AdjustForItemLevel(template, CatalogMods, Item(template), 85, 88, new Random(2)), 88, 90, new Random(2));
        Assert.Equal(6, grown.Count);
        var back = UniqueCrafting.AdjustForItemLevel(template, CatalogMods, grown, 90, 85, new Random(2));
        Assert.Equal(new[] { grown[0].Id, grown[1].Id, grown[2].Id, grown[4].Id }, back.Select(m => m.Id));
        Assert.Equal(4, back.Count);
    }

    [Fact]
    public void A_user_pick_in_the_template_pool_slots_is_kept_when_a_slot_is_added()
    {
        // A user pick in the template's first pool slots is kept when a slot is added.
        var t = Eye(Pool(86, 3));
        var item = Item(t);
        item[1] = new CraftedMod { Id = "D", Section = "explicit", Values = [2] };
        var grown = UniqueCrafting.AdjustForItemLevel(t, CatalogMods, item, 85, 90, new Random(4));
        Assert.Equal(["D", "B"], grown.Skip(1).Take(2).Select(m => m.Id));
        Assert.DoesNotContain(grown[3].Id, new[] { "D", "B" });
    }

    // The shape the Gateway exports (item-crafter.md): "count" is what the line's own item level draws, "baseCount" the lower count.
    static CraftUnique ParsedEye(int itemLevel, string baseCount, int count) => CrafterCatalog.Parse(
        "{\"type\":\"unique\",\"name\":\"Watcher's Eye\",\"base\":\"B\",\"class\":\"Jewel\",\"itemLevel\":" + itemLevel
        + ",\"states\":[],\"fractured\":0,\"volatile\":true,\"rolls\":[{\"section\":\"explicit\",\"count\":" + count + baseCount
        + ",\"highLevel\":86,\"highLevelCount\":3,\"options\":[{\"id\":\"A\",\"values\":[1],\"ranges\":[[1,2]]},"
        + "{\"id\":\"B\",\"values\":[1],\"ranges\":[[1,2]]},{\"id\":\"C\",\"values\":[1],\"ranges\":[[1,2]]}]}],"
        + "\"mods\":[" + string.Join(",", Enumerable.Range(0, count).Select(i =>
            "{\"id\":\"" + "ABC"[i] + "\",\"section\":\"explicit\",\"values\":[1],\"ranges\":[[1,2]],\"roll\":0}")) + "]}").Uniques[0];

    [Fact]
    public void A_line_exported_at_a_high_item_level_draws_its_baseCount_below_the_rise()
    {
        // Watcher's Eye as exported at item level 86: "count" is 3 there, "baseCount" 2 below the rise.
        var eye = ParsedEye(86, ",\"baseCount\":2", 3);
        Assert.Equal(3, eye.Mods.Count);
        Assert.Equal(2, UniqueCrafting.AtItemLevel(eye, 60).Mods.Count);
        Assert.Equal(3, UniqueCrafting.AtItemLevel(eye, 86).Mods.Count);
        Assert.Equal([new UniqueLevelRows(86, 3)], UniqueCrafting.Rises(eye));
        // The window's flow: the item shaped at 60, then raised to 86 again from that shape.
        var at60 = UniqueCrafting.AtItemLevel(eye, 60);
        var mods60 = UniqueCrafting.AdjustForItemLevel(eye, CatalogMods, Item(eye), 86, 60, new Random(3));
        Assert.Equal(["A", "B"], mods60.Select(m => m.Id));
        Assert.True(UniqueCrafting.HoldsSlots(at60, mods60));
        var mods86 = UniqueCrafting.AdjustForItemLevel(at60, CatalogMods, mods60, 60, 86, new Random(3));
        Assert.Equal(["A", "B", "C"], mods86.Select(m => m.Id));
        Assert.True(UniqueCrafting.SameSlots(UniqueCrafting.AtItemLevel(at60, 86), UniqueCrafting.AtItemLevel(eye, 86)));
        // A line exported below the rise carries count = baseCount; it reads the same.
        var low = ParsedEye(60, ",\"baseCount\":2", 2);
        Assert.Equal(3, UniqueCrafting.AtItemLevel(low, 90).Mods.Count);
        Assert.Equal([new UniqueLevelRows(86, 3)], UniqueCrafting.Rises(low));
        // An older Gateway sends no baseCount: "count" at a line below the rise is the base count.
        var old = ParsedEye(60, "", 2);
        Assert.Equal(2, UniqueCrafting.AtItemLevel(old, 60).Mods.Count);
        Assert.Equal(3, UniqueCrafting.AtItemLevel(old, 90).Mods.Count);
    }

    [Fact]
    public void A_unique_without_the_rule_or_from_an_older_Gateway_is_left_alone()
    {
        var plain = Eye(Pool());
        Assert.Same(plain, UniqueCrafting.AtItemLevel(plain, 100));
        Assert.Empty(UniqueCrafting.Rises(plain));
        Assert.Null(UniqueCrafting.NextRise(plain, 1));
        // A template already made at or above the level has no rise to offer.
        Assert.Empty(UniqueCrafting.Rises(Eye(Pool(80, 3))));
    }

    [Fact]
    public void ActiveMod_and_FoulbornCount_track_a_replaced_explicit_mod()
    {
        var foul = new UniqueFoulbornMod("Foul", [40], [(30, 40)]);
        var original = new UniqueMod("Orig", "explicit", [15], [(10, 20)], [foul]);
        var unique = new CraftUnique("Test Unique", "Metadata/Items/Amulets/Amulet1", "Amulet", 1, [], 0, true, [original]);
        var replaced = new CraftedMod { Id = "Foul", Section = "explicit", Values = [40] };
        var ordinary = new CraftedMod { Id = "Orig", Section = "explicit", Values = [15] };

        Assert.True(UniqueCrafting.HasFoulborn(unique));
        Assert.Equal(1, UniqueCrafting.FoulbornCount(unique, [replaced]));
        Assert.Equal(0, UniqueCrafting.FoulbornCount(unique, [ordinary]));
        var active = UniqueCrafting.ActiveMod(unique, replaced, 0);
        Assert.NotNull(active);
        Assert.Equal("Foul", active!.Id);
        Assert.Equal([(30, 40)], active.Ranges);
    }

    [Fact]
    public void RollVolatile_keeps_a_Foulborn_replacement_and_uses_its_range()
    {
        var foul = new UniqueFoulbornMod("Foul", [100], [(100, 100)]);
        var original = new UniqueMod("Orig", "explicit", [1], [(1, 1)], [foul]);
        var unique = new CraftUnique("Test Unique", "Metadata/Items/Amulets/Amulet1", "Amulet", 1, [], 0, true, [original]);
        var catalogMods = new Dictionary<string, CraftMod>
        {
            ["Foul"] = Mod("Foul", (100, 100)),
            ["Orig"] = Mod("Orig", (1, 1)),
            ["Implicit"] = Mod("Implicit", (5, 5)),
        };
        var active = new List<CraftedMod>
        {
            new() { Id = "Foul", Section = "explicit", Values = [100] },
            new() { Id = "Implicit", Section = "implicit", Values = [5] },
        };

        var rolled = UniqueCrafting.RollVolatile(unique, catalogMods, new Random(1), active);

        Assert.Equal("Foul", rolled[0].Id);
        Assert.InRange(rolled[0].Values[0], 78, 122);
        Assert.Equal(("Implicit", 5), (rolled[1].Id, rolled[1].Values[0]));
    }

    [Fact]
    public void A_Foulborn_spec_sets_its_flag_and_an_ordinary_spec_omits_it()
    {
        var foulborn = JsonDocument.Parse(new CraftedItem { Unique = "Test Unique", Base = "B", Rarity = "unique", Foulborn = true }.Spec());
        var ordinary = JsonDocument.Parse(new CraftedItem { Unique = "Test Unique", Base = "B", Rarity = "unique" }.Spec());

        Assert.True(foulborn.RootElement.GetProperty("foulborn").GetBoolean());
        Assert.False(ordinary.RootElement.TryGetProperty("foulborn", out _));
    }

    static CraftMod ModWithStats(string id, int[] families, params string[] stats) =>
        new(id, "", 1, 1, 1, families, [], [.. stats.Select(s => new CraftStat(s, 1, 1))]);

    static UniqueRollOption Option(string id, int value, (int Min, int Max) range, double weight = 1, string? label = null) =>
        new(id, [value], [range], weight, label);

    static CraftUnique Unique(IReadOnlyList<UniqueMod> mods, IReadOnlyList<UniqueRollPool>? rolls = null) =>
        new("Test Unique", "Base", "Amulet", 1, [], 0, true, mods, rolls);

    sealed class ScriptedRandom(params double[] rolls) : Random
    {
        readonly Queue<double> _rolls = new(rolls);

        public override double NextDouble() => _rolls.Count > 0 ? _rolls.Dequeue() : 0;

        public override int Next(int minValue, int maxValue) => minValue;
    }

    [Fact]
    public void RollModifiers_picks_options_by_weight_and_excludes_weight_zero()
    {
        var pool = new UniqueRollPool(null,
        [
            Option("A", 1, (1, 1), 0.05),
            Option("B", 2, (2, 2), 0.15),
            Option("C", 3, (3, 3), 0),
        ]);
        var unique = Unique([new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0)], [pool]);
        var catalogMods = new Dictionary<string, CraftMod>
        {
            ["A"] = Mod("A", (1, 1)),
            ["B"] = Mod("B", (2, 2)),
            ["C"] = Mod("C", (3, 3)),
        };

        foreach (var (roll, expected) in new[] { (0.0, "A"), (0.24, "A"), (0.25, "B"), (0.99, "B") })
        {
            var random = new ScriptedRandom(roll);
            var rolled = UniqueCrafting.RollModifiers(unique, catalogMods, random);
            Assert.Equal(expected, rolled[0].Id);
            Assert.Equal([expected == "A" ? 1 : expected == "B" ? 2 : 3], rolled[0].Values);
        }
    }

    [Fact]
    public void RollModifiers_never_draws_an_option_twice_and_leaves_other_mods_alone()
    {
        var pool = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2)), Option("C", 3, (3, 3))]);
        var unique = Unique(
        [
            new UniqueMod("Fixed", "explicit", [7], [(7, 7)]),
            new UniqueMod("Implicit", "implicit", [5], [(5, 5)]),
            new UniqueMod("Hidden", "hidden", [4], [(4, 4)]),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
        ], [pool]);
        var catalogMods = new Dictionary<string, CraftMod>
        {
            ["Fixed"] = Mod("Fixed", (7, 7)),
            ["Implicit"] = Mod("Implicit", (5, 5)),
            ["Hidden"] = Mod("Hidden", (4, 4)),
            ["A"] = Mod("A", (1, 1)),
            ["B"] = Mod("B", (2, 2)),
            ["C"] = Mod("C", (3, 3)),
        };

        for (int seed = 0; seed < 50; seed++)
        {
            var rolled = UniqueCrafting.RollModifiers(unique, catalogMods, new Random(seed));
            Assert.Equal(["Fixed", "Implicit", "Hidden"], rolled.Take(3).Select(m => m.Id));
            Assert.Equal([[7], [5], [4]], rolled.Take(3).Select(m => m.Values));
            Assert.NotEqual(rolled[3].Id, rolled[4].Id);
            Assert.All(rolled.Skip(3), m => Assert.Contains(m.Id, new[] { "A", "B", "C" }));
        }
    }

    [Fact]
    public void Distinct_family_and_stats_keep_draws_and_offered_options_apart()
    {
        foreach (string distinct in new[] { "family", "stats" })
        {
            var pool = new UniqueRollPool(distinct,
            [
                Option("A", 1, (1, 1)),
                Option("B", 2, (2, 2)),
                Option("C", 3, (3, 3)),
                Option("Zero", 4, (4, 4), 0),
            ]);
            var unique = Unique(
            [
                new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
                new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            ], [pool]);
            var catalogMods = new Dictionary<string, CraftMod>
            {
                ["A"] = distinct == "family" ? ModWithStats("A", [1], "statX") : ModWithStats("A", [], "statX"),
                ["B"] = distinct == "family" ? ModWithStats("B", [1], "statY") : ModWithStats("B", [], "statX"),
                ["C"] = distinct == "family" ? ModWithStats("C", [2], "statZ") : ModWithStats("C", [], "statZ"),
                ["Zero"] = ModWithStats("Zero", [3], "statW"),
            };

            var rolled = UniqueCrafting.RollModifiers(unique, catalogMods, new ScriptedRandom(0, 0));
            Assert.Equal(["A", "C"], rolled.Select(m => m.Id));

            // With A in the other slot, B conflicts and A is already drawn: only C is offered.
            var withA = new List<CraftedMod>
            {
                new() { Id = "A", Section = "explicit", Values = [1] },
                new() { Id = "C", Section = "explicit", Values = [3] },
            };
            Assert.Equal(["C"], UniqueCrafting.OptionsForSlot(unique, withA, 1, catalogMods).Select(o => o.Id));
            // With C in the other slot, A and B are both offered; the zero-weight option is never offered.
            var withC = new List<CraftedMod>
            {
                new() { Id = "A", Section = "explicit", Values = [1] },
                new() { Id = "C", Section = "explicit", Values = [3] },
            };
            Assert.Equal(["A", "B"], UniqueCrafting.OptionsForSlot(unique, withC, 0, catalogMods).Select(o => o.Id));
        }
    }

    static Dictionary<string, CraftMod> Catalog(params string[] ids) =>
        ids.ToDictionary(id => id, id => Mod(id, (1, 1)));

    [Fact]
    public void RollModifiers_never_holds_the_same_option_across_pools()
    {
        // The third pool is the union of the first two, so a slot drawing from
        // it must not repeat an option another pool's slot already holds.
        var first = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2)), Option("C", 3, (3, 3))]);
        var second = new UniqueRollPool(null, [Option("D", 4, (4, 4)), Option("E", 5, (5, 5)), Option("F", 6, (6, 6))]);
        var combined = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2)), Option("C", 3, (3, 3)),
            Option("D", 4, (4, 4)), Option("E", 5, (5, 5)), Option("F", 6, (6, 6))]);
        var unique = Unique(
        [
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("D", "explicit", [4], [(4, 4)], Roll: 1),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 2),
        ], [first, second, combined]);

        for (int seed = 0; seed < 500; seed++)
        {
            var rolled = UniqueCrafting.RollModifiers(unique, Catalog("A", "B", "C", "D", "E", "F"), new Random(seed));
            Assert.Equal(3, rolled.Select(m => m.Id).Distinct().Count());
        }
    }

    [Fact]
    public void A_pool_that_repeats_draws_an_option_again_but_none_it_excludes()
    {
        // Precursor's Emblem: A repeats, Max is drawn once and never with Intimidate, whatever pool drew the other.
        UniqueRollOption[] options = [Option("A", 1, (1, 1)), Option("Max", 1, (1, 1)) with { Excludes = ["Max", "Intimidate"] },
            Option("Intimidate", 1, (1, 1)) with { Excludes = ["Max"] }];
        var unique = Unique(
        [
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 1),
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 1),
        ], [new UniqueRollPool(null, options, Repeats: true), new UniqueRollPool(null, options, Repeats: true)]);
        var catalog = Catalog("A", "Max", "Intimidate");

        bool tripled = false;
        for (int seed = 0; seed < 500; seed++)
        {
            var ids = UniqueCrafting.RollModifiers(unique, catalog, new Random(seed)).Select(m => m.Id).ToList();
            tripled |= ids.All(id => id == "A");
            Assert.True(ids.Count(id => id == "Max") <= 1);
            Assert.False(ids.Contains("Max") && ids.Contains("Intimidate"));
        }
        Assert.True(tripled);

        string[] Offered(params string[] ids) => [.. UniqueCrafting.OptionsForSlot(unique,
            [.. ids.Select(id => new CraftedMod { Id = id, Section = "explicit", Values = [1] })], 2, catalog).Select(o => o.Id)];
        Assert.Equal(["A", "Max", "Intimidate"], Offered("A", "A", "A"));
        Assert.Equal(["A"], Offered("Max", "A", "A"));
        Assert.Equal(["A", "Intimidate"], Offered("A", "Intimidate", "A"));
    }

    [Fact]
    public void OptionsForSlot_compares_across_pools_and_offers_its_own_option()
    {
        var first = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2))]);
        var second = new UniqueRollPool(null, [Option("C", 3, (3, 3)), Option("D", 4, (4, 4))]);
        var combined = new UniqueRollPool(null, [Option("A", 1, (1, 1)), Option("B", 2, (2, 2)),
            Option("C", 3, (3, 3)), Option("D", 4, (4, 4))]);
        var unique = Unique(
        [
            new UniqueMod("A", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("C", "explicit", [3], [(3, 3)], Roll: 1),
            new UniqueMod("B", "explicit", [2], [(2, 2)], Roll: 2),
        ], [first, second, combined]);
        var mods = new List<CraftedMod>
        {
            new() { Id = "A", Section = "explicit", Values = [1] },
            new() { Id = "C", Section = "explicit", Values = [3] },
            new() { Id = "B", Section = "explicit", Values = [2] },
        };

        var offered = UniqueCrafting.OptionsForSlot(unique, mods, 2, Catalog("A", "B", "C", "D")).Select(o => o.Id).ToList();

        Assert.DoesNotContain("A", offered); // held by slot 0, another pool
        Assert.DoesNotContain("C", offered); // held by slot 1, another pool
        Assert.Contains("B", offered);       // slot 2's own current option stays offered
        Assert.Contains("D", offered);
    }

    [Fact]
    public void ActiveMod_finds_the_drawn_option_whose_ranges_hold_the_values()
    {
        var pool = new UniqueRollPool(null,
        [
            Option("Shared", 5, (5, 8)),
            Option("Shared", 10, (10, 12)),
        ]);
        var unique = Unique([new UniqueMod("Shared", "explicit", [5], [(5, 8)], Roll: 0)], [pool]);
        var catalogMods = new Dictionary<string, CraftMod> { ["Shared"] = Mod("Shared", (0, 20)) };

        var low = UniqueCrafting.ActiveMod(unique, new CraftedMod { Id = "Shared", Section = "explicit", Values = [7] }, 0);
        var high = UniqueCrafting.ActiveMod(unique, new CraftedMod { Id = "Shared", Section = "explicit", Values = [11] }, 0);
        Assert.Equal([(5, 8)], low!.Ranges);
        Assert.Equal([5], low.Values);
        Assert.Equal([(10, 12)], high!.Ranges);
        Assert.Equal([10], high.Values);
        Assert.Equal([(10, 12)], UniqueCrafting.ActiveMod(unique,
            new CraftedMod { Id = "Shared", Section = "explicit", Values = [11] }, 0)!.Ranges);

        var single = new UniqueRollPool(null, [Option("Fixed", 50, (50, 50)), Option("Fixed", 100, (100, 100))]);
        var singleUnique = Unique([new UniqueMod("Fixed", "explicit", [50], [(50, 50)], Roll: 0)], [single]);
        var singleMods = new Dictionary<string, CraftMod> { ["Fixed"] = Mod("Fixed", (0, 200)) };
        var volatileRoll = UniqueCrafting.RollVolatile(singleUnique, singleMods, new ScriptedRandom(0),
            [new CraftedMod { Id = "Fixed", Section = "explicit", Values = [100] }]);
        Assert.Equal([78], volatileRoll[0].Values);
    }

    [Fact]
    public void MatchesChoice_requires_every_part_of_the_query_in_the_text_or_id()
    {
        Assert.True(UniqueCrafting.MatchesChoice("+10% to Fire Resistance", "FireRes", ""));
        Assert.True(UniqueCrafting.MatchesChoice("+10% to Fire Resistance", "FireRes", "fire  RESIST"));
        Assert.True(UniqueCrafting.MatchesChoice("Adds 5 to Maximum Life", "Life_Flat", "life flat"));
        Assert.False(UniqueCrafting.MatchesChoice("+10% to Fire Resistance", "FireRes", "fire cold"));
    }
    [Fact]
    public void SetInfluence_adds_and_removes_an_influence_and_keeps_the_other_states()
    {
        var states = new List<string> { "corrupted" };
        UniqueCrafting.SetInfluence(states, "shaper", true, []);
        UniqueCrafting.SetInfluence(states, "shaper", true, []);
        UniqueCrafting.SetInfluence(states, "hunter", true, []);
        Assert.Equal(["corrupted", "shaper", "hunter"], states);

        UniqueCrafting.SetInfluence(states, "shaper", false, []);
        Assert.Equal(["corrupted", "hunter"], states);
    }

    [Fact]
    public void SetInfluence_never_removes_an_influence_the_unique_has_by_itself_or_a_name_that_is_no_influence()
    {
        var states = new List<string> { "elder" };
        UniqueCrafting.SetInfluence(states, "elder", false, ["elder"]);
        UniqueCrafting.SetInfluence(states, "corrupted", true, []);
        UniqueCrafting.SetInfluence(states, "mirrored", true, []);
        Assert.Equal(["elder"], states);
    }

    static CraftedMod Implicit(string id) => new() { Id = id, Section = "implicit", Values = [1] };
    static bool IsSynth(string id) => id.StartsWith("Synth");

    [Fact]
    public void AddSynthesis_adds_up_to_three_implicits_marks_the_item_and_ignores_a_repeat()
    {
        var item = new CraftedItem();
        item.Mods.Add(new CraftedMod { Id = "Own", Section = "explicit" });
        Assert.True(UniqueCrafting.AddSynthesis(item, Implicit("Synth1"), IsSynth));
        Assert.False(UniqueCrafting.AddSynthesis(item, Implicit("Synth1"), IsSynth));
        Assert.True(UniqueCrafting.AddSynthesis(item, Implicit("Synth2"), IsSynth));
        Assert.True(UniqueCrafting.AddSynthesis(item, Implicit("Synth3"), IsSynth));
        Assert.False(UniqueCrafting.AddSynthesis(item, Implicit("Synth4"), IsSynth));
        Assert.Equal(["Own", "Synth1", "Synth2", "Synth3"], item.Mods.Select(m => m.Id));
        Assert.Contains("synthesised", item.States);
    }

    [Fact]
    public void AddSynthesis_does_not_count_a_corruption_implicit_among_the_three()
    {
        var item = new CraftedItem();
        item.Mods.Add(Implicit("Corrupt1"));
        foreach (string id in new[] { "Synth1", "Synth2", "Synth3" })
            Assert.True(UniqueCrafting.AddSynthesis(item, Implicit(id), IsSynth));
        Assert.Equal(4, item.Mods.Count);
    }

    [Fact]
    public void RemoveSynthesis_takes_the_state_off_with_the_last_synthesis_implicit_unless_the_unique_has_it()
    {
        var item = new CraftedItem { States = ["synthesised"] };
        item.Mods.AddRange([Implicit("Synth1"), Implicit("Synth2"), Implicit("Corrupt1")]);
        UniqueCrafting.RemoveSynthesis(item, "Synth1", IsSynth, []);
        Assert.Contains("synthesised", item.States);
        UniqueCrafting.RemoveSynthesis(item, "Synth2", IsSynth, []);
        Assert.DoesNotContain("synthesised", item.States);
        Assert.Equal(["Corrupt1"], item.Mods.Select(m => m.Id));
        UniqueCrafting.RemoveSynthesis(item, "Corrupt1", IsSynth, []);
        Assert.Single(item.Mods);

        var own = new CraftedItem { States = ["synthesised"] };
        own.Mods.Add(Implicit("Synth1"));
        UniqueCrafting.RemoveSynthesis(own, "Synth1", IsSynth, ["synthesised"]);
        Assert.Contains("synthesised", own.States);
    }

    [Fact]
    public void RisingUniquePool_uses_baseCount_below_highLevel_and_highLevelCount_from_highLevel_onward()
    {
        // Watcher's Eye style: 3 fixed mods + 1 rising pool (2 aura mods below ilvl 86, 3 at ilvl 86+).
        var pool = new UniqueRollPool("stats",
            [Option("AuraA", 1, (1, 1)), Option("AuraB", 2, (2, 2)), Option("AuraC", 3, (3, 3)), Option("AuraD", 4, (4, 4))],
            Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);
        var unique = new CraftUnique("Watcher's Eye", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("Life", "explicit", [5], [(4, 6)]),
            new UniqueMod("AuraA", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("AuraB", "explicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("AuraC", "explicit", [3], [(3, 3)], Roll: 0),
        ], [pool]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["Life"] = ModWithStats("Life", [], "life"),
            ["AuraA"] = ModWithStats("AuraA", [], "auraA"),
            ["AuraB"] = ModWithStats("AuraB", [], "auraB"),
            ["AuraC"] = ModWithStats("AuraC", [], "auraC"),
            ["AuraD"] = ModWithStats("AuraD", [], "auraD"),
        };

        Assert.True(UniqueCrafting.HasRisingPools(unique));
        Assert.Equal(3, UniqueCrafting.TemplateMods(unique, 85).Count); // 1 fixed + 2 aura
        Assert.Equal(4, UniqueCrafting.TemplateMods(unique, 86).Count); // 1 fixed + 3 aura

        var rolled85 = UniqueCrafting.RollModifiers(unique, catalog, new Random(1), itemLevel: 85);
        Assert.Equal(3, rolled85.Count);
        Assert.Equal("Life", rolled85[0].Id);
        Assert.NotEqual(rolled85[1].Id, rolled85[2].Id);

        // Append a chosen corruption implicit, raise ilvl 85 -> 86, and verify existing mods + corruption stay intact.
        var withCorrupt = new List<CraftedMod>(rolled85) { new() { Id = "Corrupt", Section = "implicit", Values = [1] } };
        var raised86 = UniqueCrafting.AdjustForItemLevel(unique, catalog, withCorrupt, 85, 86, new Random(2));
        Assert.Equal(5, raised86.Count); // 1 fixed + 3 aura + 1 corruption implicit
        Assert.Equal(rolled85[1].Id, raised86[1].Id);
        Assert.Equal(rolled85[2].Id, raised86[2].Id);
        Assert.Equal(3, raised86.Skip(1).Take(3).Select(m => m.Id).Distinct().Count());
        Assert.Equal("Corrupt", raised86[4].Id);

        // Lower ilvl 86 -> 85 and verify it trims back to 2 aura mods while keeping the corruption implicit.
        var lowered85 = UniqueCrafting.AdjustForItemLevel(unique, catalog, raised86, 86, 85, new Random(3));
        Assert.Equal(4, lowered85.Count);
        Assert.Equal(rolled85[1].Id, lowered85[1].Id);
        Assert.Equal(rolled85[2].Id, lowered85[2].Id);
        Assert.Equal("Corrupt", lowered85[3].Id);
    }

    [Fact]
    public void RisingUniquePool_falls_back_to_count_when_baseCount_is_absent_and_parses_catalog_json()
    {
        const string json = """
        {"type":"unique","name":"Watcher's Eye","base":"Jewel","class":"Jewel","itemLevel":86,"states":[],"fractured":0,"volatile":true,"mods":[{"id":"AuraA","section":"explicit","values":[1],"ranges":[[1,1]],"roll":0},{"id":"AuraB","section":"explicit","values":[2],"ranges":[[2,2]],"roll":0}],"rolls":[{"distinct":"stats","count":2,"highLevel":86,"highLevelCount":3,"options":[{"id":"AuraA","values":[1],"ranges":[[1,1]]},{"id":"AuraB","values":[2],"ranges":[[2,2]]},{"id":"AuraC","values":[3],"ranges":[[3,3]]}]}]}
        {"type":"unique","name":"Watcher's Eye New","base":"Jewel","class":"Jewel","itemLevel":86,"states":[],"fractured":0,"volatile":true,"mods":[{"id":"AuraA","section":"explicit","values":[1],"ranges":[[1,1]],"roll":0},{"id":"AuraB","section":"explicit","values":[2],"ranges":[[2,2]],"roll":0},{"id":"AuraC","section":"explicit","values":[3],"ranges":[[3,3]],"roll":0}],"rolls":[{"distinct":"stats","count":3,"baseCount":2,"highLevel":86,"highLevelCount":3,"options":[{"id":"AuraA","values":[1],"ranges":[[1,1]]},{"id":"AuraB","values":[2],"ranges":[[2,2]]},{"id":"AuraC","values":[3],"ranges":[[3,3]]}]}]}
        """;
        var catalog = CrafterCatalog.Parse(json);
        Assert.Equal(2, catalog.Uniques.Count);

        var oldExport = catalog.Uniques[0];
        Assert.Equal(2, UniqueCrafting.TemplateMods(oldExport, 85).Count);
        Assert.Equal(3, UniqueCrafting.TemplateMods(oldExport, 86).Count);

        var newExport = catalog.Uniques[1];
        Assert.Equal(2, newExport.Rolls![0].BaseCount);
        Assert.Equal(86, newExport.Rolls![0].HighLevel);
        Assert.Equal(3, newExport.Rolls![0].HighLevelCount);
        Assert.Equal(2, UniqueCrafting.TemplateMods(newExport, 85).Count);
        Assert.Equal(3, UniqueCrafting.TemplateMods(newExport, 86).Count);
    }

    [Fact]
    public void AdjustForItemLevel_omits_unfillable_rising_slot_instead_of_leaving_duplicate_placeholder()
    {
        // Pool has only 2 distinct options, but rises from 2 slots below ilvl 86 to 3 slots at ilvl 86+.
        var pool = new UniqueRollPool("stats",
            [Option("AuraA", 1, (1, 1)), Option("AuraB", 2, (2, 2))],
            Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);
        var unique = new CraftUnique("Exhausted Watcher's Eye", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("Life", "explicit", [5], [(4, 6)]),
            new UniqueMod("AuraA", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("AuraB", "explicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("AuraA", "explicit", [1], [(1, 1)], Roll: 0),
        ], [pool]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["Life"] = ModWithStats("Life", [], "life"),
            ["AuraA"] = ModWithStats("AuraA", [], "auraA"),
            ["AuraB"] = ModWithStats("AuraB", [], "auraB"),
        };

        var active85 = new List<CraftedMod>
        {
            new() { Id = "Life", Section = "explicit", Values = [5] },
            new() { Id = "AuraA", Section = "explicit", Values = [1] },
            new() { Id = "AuraB", Section = "explicit", Values = [2] },
            new() { Id = "Corrupt", Section = "implicit", Values = [1] },
        };

        var raised86 = UniqueCrafting.AdjustForItemLevel(unique, catalog, active85, 85, 86, new Random(1));

        // Unfillable 3rd aura slot must be omitted rather than inserting a duplicate "AuraA" placeholder.
        Assert.Equal(["Life", "AuraA", "AuraB", "Corrupt"], raised86.Select(m => m.Id));

        // Round-trip 86 -> 85 and RollModifiers at ilvl 86 must both preserve trailing Corrupt.
        var lowered85 = UniqueCrafting.AdjustForItemLevel(unique, catalog, raised86, 86, 85, new Random(2));
        Assert.Equal(["Life", "AuraA", "AuraB", "Corrupt"], lowered85.Select(m => m.Id));
        Assert.Equal("implicit", lowered85[3].Section);

        for (int seed = 0; seed < 10; seed++)
        {
            var rerolled = UniqueCrafting.RollModifiers(unique, catalog, new Random(seed), raised86, itemLevel: 86);
            Assert.Equal(4, rerolled.Count);
            Assert.Equal("Life", rerolled[0].Id);
            Assert.Equal(("Corrupt", "implicit"), (rerolled[3].Id, rerolled[3].Section));
        }
    }

    [Fact]
    public void Dynamic_distinct_stats_exhaustion_preserves_trailing_Corrupt_across_roundtrip_and_RollModifiers()
    {
        // Pool has 3 options (>= highLevelCount=3), so TemplateMods(86) emits 3 aura slots,
        // but AuraB and AuraBAlt share stat "auraB" so only 2 distinct aura mods can ever be drawn.
        var pool = new UniqueRollPool("stats",
            [Option("AuraA", 1, (1, 1)), Option("AuraB", 2, (2, 2)), Option("AuraBAlt", 3, (3, 3))],
            Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);
        var unique = new CraftUnique("Conflicting Watcher's Eye", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("Life", "explicit", [5], [(4, 6)]),
            new UniqueMod("AuraA", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("AuraB", "explicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("AuraBAlt", "explicit", [3], [(3, 3)], Roll: 0),
        ], [pool]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["Life"] = ModWithStats("Life", [], "life"),
            ["AuraA"] = ModWithStats("AuraA", [], "auraA"),
            ["AuraB"] = ModWithStats("AuraB", [], "auraB"),
            ["AuraBAlt"] = ModWithStats("AuraBAlt", [], "auraB"),
        };

        Assert.Equal(4, UniqueCrafting.TemplateMods(unique, 86).Count);

        var active85 = new List<CraftedMod>
        {
            new() { Id = "Life", Section = "explicit", Values = [5] },
            new() { Id = "AuraA", Section = "explicit", Values = [1] },
            new() { Id = "AuraB", Section = "explicit", Values = [2] },
            new() { Id = "Corrupt", Section = "implicit", Values = [1] },
        };

        var raised86 = UniqueCrafting.AdjustForItemLevel(unique, catalog, active85, 85, 86, new Random(1));
        Assert.Equal(["Life", "AuraA", "AuraB", "Corrupt"], raised86.Select(m => m.Id));
        Assert.Equal("implicit", raised86[3].Section);

        var lowered85 = UniqueCrafting.AdjustForItemLevel(unique, catalog, raised86, 86, 85, new Random(2));
        Assert.Equal(["Life", "AuraA", "AuraB", "Corrupt"], lowered85.Select(m => m.Id));
        Assert.Equal("implicit", lowered85[3].Section);

        for (int seed = 0; seed < 20; seed++)
        {
            var rerolled = UniqueCrafting.RollModifiers(unique, catalog, new Random(seed), raised86, itemLevel: 86);
            Assert.Equal(4, rerolled.Count);
            Assert.Equal("Life", rerolled[0].Id);
            Assert.Equal(("Corrupt", "implicit"), (rerolled[3].Id, rerolled[3].Section));
            Assert.NotEqual(rerolled[1].Id, rerolled[2].Id);
        }
    }

    [Fact]
    public void AdjustForItemLevel_does_not_misbind_unrecognized_mod_to_fixed_slot_or_duplicate_mods()
    {
        // 2a: [PoolA (explicit), FixedLife (explicit), PoolB (explicit)] with unrecognized mod at index 0.
        var poolA = new UniqueRollPool(null,
            [Option("PoolA1", 1, (1, 1)), Option("PoolA2", 2, (2, 2))],
            Count: 2, BaseCount: 1, HighLevel: 86, HighLevelCount: 2);
        var poolB = new UniqueRollPool(null, [Option("PoolBOpt", 3, (3, 3))], Count: 1);
        var unique = new CraftUnique("Fixed Slot Alignment", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("PoolA1", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("FixedLife", "explicit", [10], [(10, 10)]),
            new UniqueMod("PoolBOpt", "explicit", [3], [(3, 3)], Roll: 1),
        ], [poolA, poolB]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["PoolA1"] = ModWithStats("PoolA1", [], "a1"),
            ["PoolA2"] = ModWithStats("PoolA2", [], "a2"),
            ["FixedLife"] = ModWithStats("FixedLife", [], "life"),
            ["PoolBOpt"] = ModWithStats("PoolBOpt", [], "b1"),
        };

        var active85 = new List<CraftedMod>
        {
            new() { Id = "RemovedLegacyMod", Section = "explicit", Values = [99] },
            new() { Id = "FixedLife", Section = "explicit", Values = [10] },
            new() { Id = "PoolBOpt", Section = "explicit", Values = [3] },
        };

        var raised86 = UniqueCrafting.AdjustForItemLevel(unique, catalog, active85, 85, 86, new Random(1));
        Assert.Equal(4, raised86.Count);
        Assert.Equal("RemovedLegacyMod", raised86[0].Id);
        Assert.Equal("FixedLife", raised86[2].Id);
        Assert.Equal("PoolBOpt", raised86[3].Id);
        Assert.Single(raised86, m => m.Id == "FixedLife");
    }

    [Fact]
    public void AdjustForItemLevel_does_not_stall_on_unrecognized_legacy_pool_mod()
    {
        // 2b: [AuraA, AuraB, AuraC] at ilvl 86 with active [LegacyAura, AuraB] lowered to ilvl 85.
        var pool = new UniqueRollPool("stats",
            [Option("AuraA", 1, (1, 1)), Option("AuraB", 2, (2, 2)), Option("AuraC", 3, (3, 3))],
            Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);
        var unique = new CraftUnique("Legacy Aura Eye", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("AuraA", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("AuraB", "explicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("AuraC", "explicit", [3], [(3, 3)], Roll: 0),
        ], [pool]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["AuraA"] = ModWithStats("AuraA", [], "auraA"),
            ["AuraB"] = ModWithStats("AuraB", [], "auraB"),
            ["AuraC"] = ModWithStats("AuraC", [], "auraC"),
        };

        var active86 = new List<CraftedMod>
        {
            new() { Id = "LegacyAura", Section = "explicit", Values = [7] },
            new() { Id = "AuraB", Section = "explicit", Values = [2] },
        };

        var lowered85 = UniqueCrafting.AdjustForItemLevel(unique, catalog, active86, 86, 85, new Random(1));
        Assert.Equal(["LegacyAura", "AuraB"], lowered85.Select(m => m.Id));
    }

    [Fact]
    public void Alignment_does_not_greedily_steal_overlapping_mod_from_later_pool_after_omitted_slot()
    {
        // 2c: Rising pool 0 omits its 3rd slot (SharedMod already taken by pool 1), leaving [AuraA, AuraB, SharedMod].
        // Lowering 86 -> 85 and RollModifiers at 86 must keep SharedMod in pool 1, not steal it into pool 0.
        var pool0 = new UniqueRollPool(null,
            [Option("AuraA", 1, (1, 1)), Option("AuraB", 2, (2, 2)), Option("SharedMod", 3, (3, 3))],
            Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);
        var pool1 = new UniqueRollPool(null,
            [Option("SharedMod", 3, (3, 3)), Option("Pool1Only", 4, (4, 4))],
            Count: 1);
        var unique = new CraftUnique("Overlapping Pools", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("AuraA", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("AuraB", "explicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("SharedMod", "explicit", [3], [(3, 3)], Roll: 0),
            new UniqueMod("SharedMod", "explicit", [3], [(3, 3)], Roll: 1),
        ], [pool0, pool1]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["AuraA"] = ModWithStats("AuraA", [], "a"),
            ["AuraB"] = ModWithStats("AuraB", [], "b"),
            ["SharedMod"] = ModWithStats("SharedMod", [], "s"),
            ["Pool1Only"] = ModWithStats("Pool1Only", [], "p1"),
        };

        var active86 = new List<CraftedMod>
        {
            new() { Id = "AuraA", Section = "explicit", Values = [1] },
            new() { Id = "AuraB", Section = "explicit", Values = [2] },
            new() { Id = "SharedMod", Section = "explicit", Values = [3] },
            new() { Id = "Corrupt", Section = "implicit", Values = [1] },
        };

        var lowered85 = UniqueCrafting.AdjustForItemLevel(unique, catalog, active86, 86, 85, new Random(1));
        Assert.Equal(["AuraA", "AuraB", "SharedMod", "Corrupt"], lowered85.Select(m => m.Id));

        for (int seed = 0; seed < 20; seed++)
        {
            var rerolled = UniqueCrafting.RollModifiers(unique, catalog, new Random(seed), active86, itemLevel: 86);
            Assert.Equal(4, rerolled.Count);
            Assert.Contains(rerolled[2].Id, new[] { "SharedMod", "Pool1Only" });
            Assert.Equal(("Corrupt", "implicit"), (rerolled[3].Id, rerolled[3].Section));
        }
    }

    [Fact]
    public void TemplateMods_preserves_non_rising_sibling_pool_and_counts_distinct_weighted_options()
    {
        // Pool 0 is rising with duplicate option entries (3 entries, only 2 distinct weighted).
        // Pool 1 is non-rising with 2 template slots but only 1 positive-weight option (plus a legacy weight-0 option).
        var risingPool = new UniqueRollPool(null,
        [
            Option("AuraA", 1, (1, 1)),
            Option("AuraA", 1, (1, 1)),
            Option("AuraB", 2, (2, 2)),
        ], Count: 3, BaseCount: 1, HighLevel: 86, HighLevelCount: 3);
        var siblingPool = new UniqueRollPool(null,
        [
            Option("SiblingActive", 10, (10, 10), weight: 100),
            Option("SiblingLegacy", 20, (20, 20), weight: 0),
        ], Count: 2);
        var unique = new CraftUnique("Sibling + Duplicate Options", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("AuraA", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("SiblingActive", "explicit", [10], [(10, 10)], Roll: 1),
            new UniqueMod("SiblingLegacy", "explicit", [20], [(20, 20)], Roll: 1),
        ], [risingPool, siblingPool]);

        var template86 = UniqueCrafting.TemplateMods(unique, 86);
        Assert.Equal(2, template86.Count(m => m.Roll == 0)); // capped to 2 distinct weighted options, not 3
        Assert.Equal(2, template86.Count(m => m.Roll == 1)); // non-rising sibling pool NOT truncated to 1
    }

    [Fact]
    public void Alignment_preserves_earlier_overlapping_rising_pool_when_later_pool_omits_slot()
    {
        // 3a: Two overlapping rising pools (BaseCount 1 -> HighLevelCount 2 at ilvl 86).
        // Starting from [SharedA, Only1] at ilvl 85, raising to 86 draws Only0 for Pool0 and omits Pool1's 2nd slot
        // -> active86 = [SharedA, Only0, Only1]. Lowering 86 -> 85 must restore [SharedA, Only1] (not misbind Only0 to Pool1).
        var pool0 = new UniqueRollPool(null,
            [Option("SharedA", 1, (1, 1)), Option("Only0", 2, (2, 2))],
            Count: 2, BaseCount: 1, HighLevel: 86, HighLevelCount: 2);
        var pool1 = new UniqueRollPool(null,
            [Option("SharedA", 1, (1, 1)), Option("Only1", 3, (3, 3))],
            Count: 2, BaseCount: 1, HighLevel: 86, HighLevelCount: 2);
        var unique = new CraftUnique("Two Overlapping Rising Pools", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("SharedA", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("Only0", "explicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("SharedA", "explicit", [1], [(1, 1)], Roll: 1),
            new UniqueMod("Only1", "explicit", [3], [(3, 3)], Roll: 1),
        ], [pool0, pool1]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["SharedA"] = ModWithStats("SharedA", [], "shared"),
            ["Only0"] = ModWithStats("Only0", [], "only0"),
            ["Only1"] = ModWithStats("Only1", [], "only1"),
        };

        var active85 = new List<CraftedMod>
        {
            new() { Id = "SharedA", Section = "explicit", Values = [1] },
            new() { Id = "Only1", Section = "explicit", Values = [3] },
        };

        var raised86 = UniqueCrafting.AdjustForItemLevel(unique, catalog, active85, 85, 86, new Random(1));
        Assert.Equal(["SharedA", "Only0", "Only1"], raised86.Select(m => m.Id));

        var lowered85 = UniqueCrafting.AdjustForItemLevel(unique, catalog, raised86, 86, 85, new Random(2));
        Assert.Equal(["SharedA", "Only1"], lowered85.Select(m => m.Id));

        for (int seed = 0; seed < 20; seed++)
        {
            var rerolled = UniqueCrafting.RollModifiers(unique, catalog, new Random(seed), raised86, itemLevel: 86);
            Assert.Equal(3, rerolled.Count);
            // Pool0 owns slots 0..1 (SharedA and Only0); Pool1 owns slot 2 (Only1, since SharedA is taken by Pool0).
            Assert.Equal(2, rerolled.Take(2).Select(m => m.Id).Distinct().Count());
            Assert.All(rerolled.Take(2), m => Assert.Contains(m.Id, new[] { "SharedA", "Only0" }));
            Assert.Equal("Only1", rerolled[2].Id);
        }
    }

    [Fact]
    public void Alignment_preserves_trailing_Vaal_corruption_implicit_after_omitted_implicit_rising_pool()
    {
        // 3b: Rising "implicit" pool omits its 3rd slot by distinct-stats exhaustion (ImpB & ImpBAlt share stat "impB").
        // A trailing Vaal corruption implicit (Generation == 5) must NOT be consumed into the omitted 3rd pool slot.
        var pool = new UniqueRollPool("stats",
            [Option("ImpA", 1, (1, 1)), Option("ImpB", 2, (2, 2)), Option("ImpBAlt", 3, (3, 3))],
            Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);
        var unique = new CraftUnique("Implicit Rising Pool", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("ImpA", "implicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("ImpB", "implicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("ImpBAlt", "implicit", [3], [(3, 3)], Roll: 0),
        ], [pool]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["ImpA"] = new("ImpA", "", 3, 1, 1, [], [], [new CraftStat("impA", 1, 1)]),
            ["ImpB"] = new("ImpB", "", 3, 1, 1, [], [], [new CraftStat("impB", 2, 2)]),
            ["ImpBAlt"] = new("ImpBAlt", "", 3, 1, 1, [], [], [new CraftStat("impB", 3, 3)]),
            ["Corrupt"] = new("Corrupt", "", 5, 1, 1, [], [], [new CraftStat("corrupt", 9, 9)]),
        };

        var active86 = new List<CraftedMod>
        {
            new() { Id = "ImpA", Section = "implicit", Values = [1] },
            new() { Id = "ImpB", Section = "implicit", Values = [2] },
            new() { Id = "Corrupt", Section = "implicit", Values = [9] },
        };

        var lowered85 = UniqueCrafting.AdjustForItemLevel(unique, catalog, active86, 86, 85, new Random(1));
        Assert.Equal(["ImpA", "ImpB", "Corrupt"], lowered85.Select(m => m.Id));
        Assert.Equal([9], lowered85[2].Values);

        for (int seed = 0; seed < 20; seed++)
        {
            var rerolled = UniqueCrafting.RollModifiers(unique, catalog, new Random(seed), active86, itemLevel: 86);
            Assert.Equal(3, rerolled.Count);
            Assert.Equal(("Corrupt", "implicit"), (rerolled[2].Id, rerolled[2].Section));
            Assert.Equal([9], rerolled[2].Values);
            Assert.NotEqual(rerolled[0].Id, rerolled[1].Id);
        }

        // Also verify when Corrupt is absent from catalogMods (unrecognized trailing implicit).
        var catalogWithoutCorrupt = new Dictionary<string, CraftMod>(catalog);
        catalogWithoutCorrupt.Remove("Corrupt");
        var loweredUnknown = UniqueCrafting.AdjustForItemLevel(unique, catalogWithoutCorrupt, active86, 86, 85, new Random(3));
        Assert.Equal(["ImpA", "ImpB", "Corrupt"], loweredUnknown.Select(m => m.Id));
    }

    [Fact]
    public void TrailingModStartIndex_returns_aligned_boundary_when_distinct_stats_exhaustion_omits_a_rising_slot()
    {
        var pool = new UniqueRollPool("stats",
            [Option("AuraA", 1, (1, 1)), Option("AuraB", 2, (2, 2)), Option("AuraBAlt", 3, (3, 3))],
            Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);
        var unique = new CraftUnique("Conflicting Watcher's Eye", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("Life", "explicit", [5], [(4, 6)]),
            new UniqueMod("AuraA", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("AuraB", "explicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("AuraBAlt", "explicit", [3], [(3, 3)], Roll: 0),
        ], [pool]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["Life"] = ModWithStats("Life", [], "life"),
            ["AuraA"] = ModWithStats("AuraA", [], "auraA"),
            ["AuraB"] = ModWithStats("AuraB", [], "auraB"),
            ["AuraBAlt"] = ModWithStats("AuraBAlt", [], "auraB"),
            ["Corrupt"] = new("Corrupt", "", 5, 1, 1, [], [], [new CraftStat("corrupt", 1, 1)]),
        };

        var active86 = new List<CraftedMod>
        {
            new() { Id = "Life", Section = "explicit", Values = [5] },
            new() { Id = "AuraA", Section = "explicit", Values = [1] },
            new() { Id = "AuraB", Section = "explicit", Values = [2] },
            new() { Id = "Corrupt", Section = "implicit", Values = [1] },
        };

        Assert.Equal(4, UniqueCrafting.TemplateMods(unique, 86).Count);
        Assert.Equal(3, UniqueCrafting.TrailingModStartIndex(unique, active86, 86, catalog));
        Assert.Equal(3, UniqueCrafting.TrailingModStartIndex(unique, active86, 86));
        Assert.Equal("Corrupt", active86[UniqueCrafting.TrailingModStartIndex(unique, active86, 86, catalog)].Id);
    }

    [Fact]
    public void Alignment_respects_cross_pool_Excludes_when_assigning_rising_pool_owners()
    {
        // Pool 0 (repeats: false, count: 1): [M1]
        // Pool 1 (repeats: true, distinct: "stats", rising 1->2): [M2, M5(excludes: ["M1"])]
        // Pool 2 (repeats: false, rising 1->2): [M5, M3]
        // Valid ilvl 86 item [M1, M2, M5, M3] has true owners [0, 1, 2, 2].
        // Because M5 excludes M1 from Pool 0, AlignTemplateSlots must assign M5 to Pool 2, not Pool 1.
        var pool0 = new UniqueRollPool(null, [Option("M1", 1, (1, 1))], Repeats: false, Count: 1);
        var pool1 = new UniqueRollPool("stats",
            [Option("M2", 2, (2, 2)), new UniqueRollOption("M5", [5], [(5, 5)], 1, null, ["M1"])],
            Repeats: true, Count: 2, BaseCount: 1, HighLevel: 86, HighLevelCount: 2);
        var pool2 = new UniqueRollPool(null,
            [Option("M5", 5, (5, 5)), Option("M3", 3, (3, 3))],
            Repeats: false, Count: 2, BaseCount: 1, HighLevel: 86, HighLevelCount: 2);
        var unique = new CraftUnique("Cross-Pool Excludes", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("M1", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("M2", "explicit", [2], [(2, 2)], Roll: 1),
            new UniqueMod("M5", "explicit", [5], [(5, 5)], Roll: 1),
            new UniqueMod("M5", "explicit", [5], [(5, 5)], Roll: 2),
            new UniqueMod("M3", "explicit", [3], [(3, 3)], Roll: 2),
        ], [pool0, pool1, pool2]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["M1"] = ModWithStats("M1", [], "s1"),
            ["M2"] = ModWithStats("M2", [], "s2"),
            ["M3"] = ModWithStats("M3", [], "s3"),
            ["M5"] = ModWithStats("M5", [], "s5"),
        };

        var active86 = new List<CraftedMod>
        {
            new() { Id = "M1", Section = "explicit", Values = [1] },
            new() { Id = "M2", Section = "explicit", Values = [2] },
            new() { Id = "M5", Section = "explicit", Values = [5] },
            new() { Id = "M3", Section = "explicit", Values = [3] },
        };

        // Lowering 86 -> 85 drops Pool 2's 2nd slot (M3), keeping [M1, M2, M5] (one slot per pool).
        var lowered85 = UniqueCrafting.AdjustForItemLevel(unique, catalog, active86, 86, 85, new Random(1));
        Assert.Equal(["M1", "M2", "M5"], lowered85.Select(m => m.Id));

        // RollModifiers at 86 must treat slots [2, 3] as Pool 2 (both M5 and M3) and slot [1] as Pool 1 (M2 only).
        for (int seed = 0; seed < 20; seed++)
        {
            var rerolled = UniqueCrafting.RollModifiers(unique, catalog, new Random(seed), active86, itemLevel: 86);
            Assert.Equal(4, rerolled.Count);
            Assert.Equal("M1", rerolled[0].Id);
            Assert.Equal("M2", rerolled[1].Id);
            Assert.Equal(["M3", "M5"], rerolled.Skip(2).Select(m => m.Id).OrderBy(id => id));
        }
    }

    [Fact]
    public void Alignment_preserves_trailing_unrecognized_explicit_mod_after_omitted_rising_slot()
    {
        var pool = new UniqueRollPool("stats",
            [Option("AuraA", 1, (1, 1)), Option("AuraB", 2, (2, 2)), Option("AuraBAlt", 3, (3, 3))],
            Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);
        var unique = new CraftUnique("Conflicting Watcher's Eye", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("AuraA", "explicit", [1], [(1, 1)], Roll: 0),
            new UniqueMod("AuraB", "explicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("AuraBAlt", "explicit", [3], [(3, 3)], Roll: 0),
        ], [pool]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["AuraA"] = ModWithStats("AuraA", [], "auraA"),
            ["AuraB"] = ModWithStats("AuraB", [], "auraB"),
            ["AuraBAlt"] = ModWithStats("AuraBAlt", [], "auraB"),
        };

        var active86 = new List<CraftedMod>
        {
            new() { Id = "AuraA", Section = "explicit", Values = [1] },
            new() { Id = "AuraB", Section = "explicit", Values = [2] },
            new() { Id = "UnknownTrailingExplicit", Section = "explicit", Values = [42] },
        };

        Assert.Equal(2, UniqueCrafting.TrailingModStartIndex(unique, active86, 86, catalog));

        for (int seed = 0; seed < 20; seed++)
        {
            var rerolled = UniqueCrafting.RollModifiers(unique, catalog, new Random(seed), active86, itemLevel: 86);
            Assert.Equal(3, rerolled.Count);
            Assert.NotEqual(rerolled[0].Id, rerolled[1].Id);
            Assert.Equal(("UnknownTrailingExplicit", "explicit"), (rerolled[2].Id, rerolled[2].Section));
            Assert.Equal([42], rerolled[2].Values);
        }
    }

    [Fact]
    public void AlignTemplateSlots_avoids_cross_pool_Excludes_SlotBias_trap()
    {
        // Counterexample 1: Pool 0 (Repeats: true, rising 1->2), Pool 1 (Repeats: true, Distinct: "stats", rising 1->2),
        // Pool 2 (Repeats: true, fixed 1). Valid item [M0, M3, M1, M1] must get owners [0, 1, 1, 2], not [0, 0, 1, 2].
        var pool0 = new UniqueRollPool(null,
        [
            new UniqueRollOption("M3", [3], [(3, 3)], 1, null, ["M1", "M5"]),
            Option("M0", 0, (0, 0)),
            Option("M2", 2, (2, 2)),
            new UniqueRollOption("M1", [1], [(1, 1)], 1, null, ["M5", "M0"]),
        ], Repeats: true, Count: 2, BaseCount: 1, HighLevel: 86, HighLevelCount: 2);
        var pool1 = new UniqueRollPool("stats",
        [
            Option("M3", 3, (3, 3)),
            Option("M1", 1, (1, 1)),
        ], Repeats: true, Count: 2, BaseCount: 1, HighLevel: 86, HighLevelCount: 2);
        var pool2 = new UniqueRollPool(null,
        [
            new UniqueRollOption("M0", [0], [(0, 0)], 1, null, ["M2", "M3"]),
            Option("M4", 4, (4, 4)),
            Option("M1", 1, (1, 1)),
        ], Repeats: true, Count: 1);

        var unique = new CraftUnique("SlotBias Trap", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("M0", "explicit", [0], [(0, 0)], Roll: 0),
            new UniqueMod("M2", "explicit", [2], [(2, 2)], Roll: 0),
            new UniqueMod("M3", "explicit", [3], [(3, 3)], Roll: 1),
            new UniqueMod("M1", "explicit", [1], [(1, 1)], Roll: 1),
            new UniqueMod("M4", "explicit", [4], [(4, 4)], Roll: 2),
        ], [pool0, pool1, pool2]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["M0"] = ModWithStats("M0", [], "s0"),
            ["M1"] = ModWithStats("M1", [], "s1"),
            ["M2"] = ModWithStats("M2", [], "s2"),
            ["M3"] = ModWithStats("M3", [], "s3"),
            ["M4"] = ModWithStats("M4", [], "s4"),
            ["M5"] = ModWithStats("M5", [], "s5"),
        };

        var active = new List<CraftedMod>
        {
            new() { Id = "M0", Section = "explicit", Values = [0] },
            new() { Id = "M3", Section = "explicit", Values = [3] },
            new() { Id = "M1", Section = "explicit", Values = [1] },
            new() { Id = "M1", Section = "explicit", Values = [1] },
        };

        var template = UniqueCrafting.TemplateMods(unique, 86);
        var (pairs, consumed) = UniqueCrafting.AlignTemplateSlots(unique, template, active, catalog);
        Assert.Equal(4, consumed);
        Assert.Equal([0, 1, 1, 2], pairs.Select(p => template[p.TemplateIndex].Roll!.Value).ToArray());
    }

    [Fact]
    public void AlignTemplateSlots_avoids_intra_pool_Distinct_stats_Core_trap()
    {
        // Counterexample 2: Pool 0 (Repeats: true, Distinct: null, rising 2->3), Pool 1 (Repeats: true, Distinct: "stats", rising 2->3).
        // Valid item [M3, M4, M4, M4] must get owners [0, 0, 0, 1], not [0, 0, 1, 1].
        var pool0 = new UniqueRollPool(null,
        [
            Option("M3", 3, (3, 3)),
            Option("M4", 4, (4, 4)),
        ], Repeats: true, Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);
        var pool1 = new UniqueRollPool("stats",
        [
            new UniqueRollOption("M0", [0], [(0, 0)], 1, null, ["M3"]),
            new UniqueRollOption("M4", [4], [(4, 4)], 1, null, ["M5"]),
        ], Repeats: true, Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3);

        var unique = new CraftUnique("Core Trap", "Jewel", "Jewel", 86, [], 0, true,
        [
            new UniqueMod("M3", "explicit", [3], [(3, 3)], Roll: 0),
            new UniqueMod("M4", "explicit", [4], [(4, 4)], Roll: 0),
            new UniqueMod("M4", "explicit", [4], [(4, 4)], Roll: 0),
            new UniqueMod("M0", "explicit", [0], [(0, 0)], Roll: 1),
            new UniqueMod("M4", "explicit", [4], [(4, 4)], Roll: 1),
            new UniqueMod("M4", "explicit", [4], [(4, 4)], Roll: 1),
        ], [pool0, pool1]);
        var catalog = new Dictionary<string, CraftMod>
        {
            ["M0"] = ModWithStats("M0", [], "s0"),
            ["M3"] = ModWithStats("M3", [], "s3"),
            ["M4"] = ModWithStats("M4", [], "s4"),
            ["M5"] = ModWithStats("M5", [], "s5"),
        };

        var active = new List<CraftedMod>
        {
            new() { Id = "M3", Section = "explicit", Values = [3] },
            new() { Id = "M4", Section = "explicit", Values = [4] },
            new() { Id = "M4", Section = "explicit", Values = [4] },
            new() { Id = "M4", Section = "explicit", Values = [4] },
        };

        var template = UniqueCrafting.TemplateMods(unique, 86);
        var (pairs, consumed) = UniqueCrafting.AlignTemplateSlots(unique, template, active, catalog);
        Assert.Equal(4, consumed);
        Assert.Equal([0, 0, 0, 1], pairs.Select(p => template[p.TemplateIndex].Roll!.Value).ToArray());
    }

    [Fact]
    public void AlignTemplateSlots_produces_zero_conflicting_owners_across_500_random_multi_pool_rising_items()
    {
        var rng = new Random(13205);
        string[] modIds = ["M0", "M1", "M2", "M3", "M4", "M5"];
        string?[] distinctModes = [null, "stats", "family"];

        static bool OptionsBlocked(UniqueRollPool pool, UniqueRollOption a, UniqueRollOption b) =>
            pool.Repeats
                ? a.Excludes?.Contains(b.Id) == true || b.Excludes?.Contains(a.Id) == true
                : a.Id == b.Id && a.Values.SequenceEqual(b.Values);

        static bool OptionsConflict(UniqueRollPool pool, UniqueRollOption option, List<UniqueRollOption> taken,
            IReadOnlyDictionary<string, CraftMod> catalogMods)
        {
            if (pool.Distinct is null || !catalogMods.TryGetValue(option.Id, out var mod)) return false;
            foreach (var other in taken)
            {
                if (!catalogMods.TryGetValue(other.Id, out var otherMod)) continue;
                if (pool.Distinct == "family" && mod.Families.Any(f => otherMod.Families.Contains(f))) return true;
                if (pool.Distinct == "stats" && mod.Stats.Any(s => otherMod.Stats.Any(o => o.Id == s.Id))) return true;
            }
            return false;
        }

        for (int trial = 0; trial < 500; trial++)
        {
            var catalog = new Dictionary<string, CraftMod>();
            for (int i = 0; i < modIds.Length; i++)
            {
                int fam = rng.Next(0, 4);
                string stat = $"s{rng.Next(0, 4)}";
                catalog[modIds[i]] = ModWithStats(modIds[i], [fam], stat);
            }

            int poolCount = rng.Next(2, 4);
            var pools = new List<UniqueRollPool>(poolCount);
            var templateMods = new List<UniqueMod>();

            for (int p = 0; p < poolCount; p++)
            {
                bool repeats = rng.Next(2) == 1;
                string? distinct = distinctModes[rng.Next(distinctModes.Length)];
                int baseCount = rng.Next(1, 3);
                int highCount = baseCount + rng.Next(0, 2);
                int optCount = rng.Next(2, 5);
                var chosenIds = modIds.OrderBy(_ => rng.Next()).Take(optCount).ToList();
                var options = new List<UniqueRollOption>(optCount);
                foreach (var id in chosenIds)
                {
                    int val = id[1] - '0';
                    List<string>? excludes = null;
                    if (repeats && rng.Next(2) == 1)
                    {
                        var ex = modIds.Where(_ => rng.Next(4) == 0).ToList();
                        if (ex.Count > 0) excludes = ex;
                    }
                    options.Add(new UniqueRollOption(id, [val], [(val, val)], 1, null, excludes));
                }

                bool rising = highCount > baseCount;
                var pool = rising
                    ? new UniqueRollPool(distinct, options, Repeats: repeats, Count: highCount, BaseCount: baseCount, HighLevel: 86, HighLevelCount: highCount)
                    : new UniqueRollPool(distinct, options, Repeats: repeats, Count: baseCount);
                pools.Add(pool);

                for (int s = 0; s < highCount; s++)
                {
                    var opt = options[s % options.Count];
                    templateMods.Add(new UniqueMod(opt.Id, "explicit", opt.Values, opt.Ranges, Roll: p));
                }
            }

            var unique = new CraftUnique($"Fuzz-{trial}", "Jewel", "Jewel", 86, [], 0, true, templateMods, pools);
            var template86 = UniqueCrafting.TemplateMods(unique, 86);

            // Roll a valid conflict-free item respecting every pool's rules (omitting unfillable slots).
            var rolledAll = new List<(int PoolIndex, UniqueRollOption Option)>();
            var active = new List<CraftedMod>();
            var slotsByPool = new Dictionary<int, int>();
            foreach (var tm in template86)
                if (tm.Roll is int r) slotsByPool[r] = slotsByPool.GetValueOrDefault(r) + 1;

            for (int p = 0; p < pools.Count; p++)
            {
                int maxSlots = slotsByPool.GetValueOrDefault(p);
                if (maxSlots == 0) continue;
                var pool = pools[p];
                var taken = new List<UniqueRollOption>();
                var takenIndices = new HashSet<int>();
                for (int s = 0; s < maxSlots; s++)
                {
                    var candidates = new List<(int Index, UniqueRollOption Option)>();
                    for (int idx = 0; idx < pool.Options.Count; idx++)
                    {
                        var opt = pool.Options[idx];
                        if (!pool.Repeats && takenIndices.Contains(idx)) continue;
                        if (rolledAll.Any(r => (pool.Repeats || r.PoolIndex != p) && OptionsBlocked(pool, opt, r.Option))) continue;
                        if (taken.Any(o => OptionsBlocked(pool, opt, o))) continue;
                        if (OptionsConflict(pool, opt, taken, catalog)) continue;
                        candidates.Add((idx, opt));
                    }
                    if (candidates.Count == 0) break;
                    var pick = candidates[rng.Next(candidates.Count)];
                    takenIndices.Add(pick.Index);
                    taken.Add(pick.Option);
                    rolledAll.Add((p, pick.Option));
                    active.Add(new CraftedMod { Id = pick.Option.Id, Section = "explicit", Values = [.. pick.Option.Values] });
                }
            }

            var (pairs, consumed) = UniqueCrafting.AlignTemplateSlots(unique, template86, active, catalog);
            Assert.Equal(active.Count, consumed);
            Assert.Equal(active.Count, pairs.Count);

            // Verify zero conflicts among assigned owners.
            var assignedAll = new List<(int PoolIndex, UniqueRollOption Option)>();
            var assignedByPool = new Dictionary<int, List<UniqueRollOption>>();
            foreach (var (tIdx, aIdx) in pairs)
            {
                int rIdx = template86[tIdx].Roll!.Value;
                var pool = pools[rIdx];
                var opt = pool.Options.First(o => o.Id == active[aIdx].Id);
                Assert.False(assignedAll.Any(r => (pool.Repeats || r.PoolIndex != rIdx) && OptionsBlocked(pool, opt, r.Option)),
                    $"Trial {trial}: cross-pool conflict assigning {opt.Id} to pool {rIdx}");
                if (assignedByPool.TryGetValue(rIdx, out var inPool))
                {
                    Assert.False(inPool.Any(o => OptionsBlocked(pool, opt, o)),
                        $"Trial {trial}: intra-pool blocked conflict assigning {opt.Id} to pool {rIdx}");
                    Assert.False(OptionsConflict(pool, opt, inPool, catalog),
                        $"Trial {trial}: intra-pool distinct conflict assigning {opt.Id} to pool {rIdx}");
                }
                else
                {
                    assignedByPool[rIdx] = inPool = [];
                }
                inPool.Add(opt);
                assignedAll.Add((rIdx, opt));
            }
        }
    }
}
