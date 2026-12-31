using Waypoint;

namespace Waypoint.Tests;

public class UniqueCraftingR5Tests
{
    static CraftMod M(string id, int gen = 1) => new(id, "", gen, 1, 1, [], [], [new CraftStat("s" + id, 1, 9)]);
    static UniqueRollOption Opt(string id) => new(id, [5], [(1, 9)]);
    static UniqueMod Fx(string id) => new(id, "explicit", [5], [(1, 9)]);
    static UniqueMod Rl(string id) => new(id, "explicit", [5], [(1, 9)], null, 0);
    static readonly string[] Auras = ["A1", "A2", "A3", "A4", "A5", "A6"];
    static readonly Dictionary<string, CraftMod> Cat = new[] { "F1", "F2", "F3" }.Concat(Auras)
        .ToDictionary(i => i, i => M(i)).Concat(new Dictionary<string, CraftMod> { ["Corr1"] = M("Corr1", 5) })
        .ToDictionary(p => p.Key, p => p.Value);
    static CraftUnique Eye() => new("Watcher's Eye", "Jewel", "Jewel", 86, [], 0, true,
        [Fx("F1"), Fx("F2"), Fx("F3"), Rl("A1"), Rl("A2"), Rl("A3")],
        [new("stats", [.. Auras.Select(Opt)], false, Count: 3, BaseCount: 2, HighLevel: 86, HighLevelCount: 3)]);
    static CraftedMod C(string id, string section = "explicit") => new() { Id = id, Section = section, Values = [5] };
    static List<CraftedMod> TwoAuras() => [C("F1"), C("F2"), C("F3"), C("A4"), C("A5"), C("Corr1", "implicit")];
    static List<CraftedMod> ThreeAuras() => [C("F1"), C("F2"), C("F3"), C("A4"), C("A5"), C("A6"), C("Corr1", "implicit")];
    static int AuraCount(IEnumerable<CraftedMod> m) => m.Count(x => Auras.Contains(x.Id));

    [Fact]
    public void Old_two_aura_file_at_86_gets_its_third_slot_keeping_picks_and_corruption()
    {
        var (shape, mods) = UniqueCrafting.OpenAtItemLevel(Eye(), Cat, TwoAuras(), 86, new Random(1));
        Assert.Equal(3, AuraCount(mods));
        Assert.Contains(mods, m => m.Id == "A4");
        Assert.Contains(mods, m => m.Id == "A5");
        Assert.Equal("Corr1", mods[^1].Id);
        Assert.Equal(7, mods.Count);
        Assert.Equal(6, shape.Mods.Count);
        // A reroll then gives three.
        var re = UniqueCrafting.RollModifiers(shape, Cat, new Random(3), mods, 86);
        Assert.Equal(3, AuraCount(re));
    }

    [Fact]
    public void File_correct_at_86_reopens_unchanged()
    {
        var (_, mods) = UniqueCrafting.OpenAtItemLevel(Eye(), Cat, ThreeAuras(), 86, new Random(1));
        Assert.Equal(ThreeAuras().Select(m => m.Id), mods.Select(m => m.Id));
    }

    [Fact]
    public void Two_aura_file_at_60_is_unchanged()
    {
        var (shape, mods) = UniqueCrafting.OpenAtItemLevel(Eye(), Cat, TwoAuras(), 60, new Random(1));
        Assert.Equal(TwoAuras().Select(m => m.Id), mods.Select(m => m.Id));
        Assert.Equal(5, shape.Mods.Count);
    }

    [Fact]
    public void Old_three_aura_file_at_60_is_trimmed()
    {
        var (_, mods) = UniqueCrafting.OpenAtItemLevel(Eye(), Cat, ThreeAuras(), 60, new Random(1));
        Assert.Equal(2, AuraCount(mods));
        Assert.Equal("Corr1", mods[^1].Id);
    }
}
