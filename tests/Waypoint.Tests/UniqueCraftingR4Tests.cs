using Waypoint;

namespace Waypoint.Tests;

public class UniqueCraftingR4Tests
{
    static CraftMod M(string id, int gen = 1) => new(id, "", gen, 1, 1, [], [], [new CraftStat("s" + id, 1, 9)]);
    static UniqueRollOption Opt(string id) => new(id, [5], [(1, 9)]);
    static UniqueMod Fx(string id) => new(id, "explicit", [5], [(1, 9)]);
    static UniqueMod Rl(string id) => new(id, "explicit", [5], [(1, 9)], null, 0);

    static readonly string[] Auras = ["A1", "A2", "A3", "A4", "A5", "A6"];
    static readonly Dictionary<string, CraftMod> Cat = new[] { "F1", "F2", "F3" }.Concat(Auras)
        .ToDictionary(i => i, i => M(i)).Concat(new Dictionary<string, CraftMod> { ["Corr1"] = M("Corr1", 5) })
        .ToDictionary(p => p.Key, p => p.Value);

    static UniqueRollPool Pool(int? baseCount = 2, int? count = 3) =>
        new("stats", [.. Auras.Select(Opt)], false, Count: count, BaseCount: baseCount, HighLevel: 86, HighLevelCount: 3);

    static CraftUnique Eye(UniqueRollPool? pool = null) => new("Watcher's Eye", "Jewel", "Jewel", 86, [], 0, true,
        [Fx("F1"), Fx("F2"), Fx("F3"), Rl("A1"), Rl("A2"), Rl("A3")], [pool ?? Pool()]);

    static CraftedMod C(string id, string section = "explicit") => new() { Id = id, Section = section, Values = [5] };
    static List<CraftedMod> OldSaved() =>
        [C("F1"), C("F2"), C("F3"), C("A4"), C("A5"), C("A6"), C("Corr1", "implicit")];
    static int Count(IEnumerable<CraftedMod> mods, string id) => mods.Count(m => m.Id == id);

    [Fact]
    public void An_item_saved_with_three_auras_does_not_fit_the_two_aura_shape()
    {
        var leveled = UniqueCrafting.AtItemLevel(Eye(), 60);
        Assert.False(UniqueCrafting.HoldsSlots(leveled, OldSaved()));
        // Trailing mods that are no pool pick still fit.
        Assert.True(UniqueCrafting.HoldsSlots(leveled, [C("F1"), C("F2"), C("F3"), C("A4"), C("A5"), C("Corr1", "implicit")]));
    }

    [Fact]
    public void Opening_the_old_saved_shape_at_60_trims_to_two_auras()
    {
        var mods = UniqueCrafting.AdjustForItemLevel(Eye(), Cat, OldSaved(), 86, 60, new Random(1));
        Assert.Equal(2, mods.Count(m => Auras.Contains(m.Id)));
        Assert.Equal("Corr1", mods[^1].Id);
    }

    [Fact]
    public void Raising_the_level_never_duplicates_a_leftover_aura()
    {
        var eye = Eye();
        var leveled = UniqueCrafting.AtItemLevel(eye, 60);
        for (int seed = 0; seed < 40; seed++)
        {
            var up = UniqueCrafting.AdjustForItemLevel(leveled, Cat, OldSaved(), 60, 86, new Random(seed));
            foreach (var a in Auras) Assert.True(Count(up, a) <= 1, $"seed {seed}: {a} twice");
        }
    }

    [Fact]
    public void Rerolling_never_repeats_a_leftover_aura()
    {
        var leveled = UniqueCrafting.AtItemLevel(Eye(), 60);
        for (int seed = 0; seed < 40; seed++)
        {
            var re = UniqueCrafting.RollModifiers(leveled, Cat, new Random(seed), OldSaved(), 60);
            Assert.Equal(1, Count(re, "A6"));
            foreach (var a in Auras) Assert.True(Count(re, a) <= 1, $"seed {seed}: {a} twice");
        }
    }

    [Fact]
    public void A_gateway_without_baseCount_keeps_the_own_count_on_a_line_at_the_rise()
    {
        var eye = Eye(Pool(baseCount: null));
        Assert.Equal(6, UniqueCrafting.AtItemLevel(eye, 60).Mods.Count);
        Assert.Empty(UniqueCrafting.Rises(eye));
    }

    [Fact]
    public void A_gateway_without_baseCount_reads_count_as_the_lower_count_below_the_rise()
    {
        var low = new CraftUnique("X", "Jewel", "Jewel", 60, [], 0, true, [Fx("F1"), Rl("A1"), Rl("A2")],
            [Pool(baseCount: null, count: 2)]);
        Assert.Equal(4, UniqueCrafting.AtItemLevel(low, 86).Mods.Count);
        Assert.Equal(3, UniqueCrafting.AtItemLevel(low, 60).Mods.Count);
    }

    [Fact]
    public void A_pool_with_no_slot_of_its_own_creates_its_slots_in_the_pool_section()
    {
        var pool = new UniqueRollPool("stats", [.. Auras.Select(Opt)], false, BaseCount: 0, HighLevel: 50, HighLevelCount: 2,
            Section: "implicit");
        var unique = new CraftUnique("Y", "Jewel", "Jewel", 40, [], 0, false, [Fx("F1")], [pool]);
        var mods = UniqueCrafting.TemplateMods(unique, 60);
        Assert.Equal(3, mods.Count);
        Assert.All(mods.Skip(1), m => { Assert.Equal("implicit", m.Section); Assert.Equal(0, m.Roll); });
        Assert.Single(UniqueCrafting.TemplateMods(unique, 40));
    }
}
