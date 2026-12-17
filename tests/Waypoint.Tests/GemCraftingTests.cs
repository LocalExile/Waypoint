using System.Text.Json;
using Waypoint;

namespace Waypoint.Tests;

public class GemCraftingTests
{
    const string Sample = """
        {"type":"gem","id":"Metadata/Items/Gems/SkillGemFireball","variant":0,"name":"Fireball","kind":"ordinary","support":false,"colour":"blue","maxLevel":20,"corruptedLevel":21,"requirements":[[1,0,0,0],[2,0,0,0]]}
        {"type":"gem","id":"Metadata/Items/Gems/SupportGemAddedFireDamage","variant":0,"name":"Added Fire Damage Support","kind":"ordinary","support":true,"colour":"red","maxLevel":20,"corruptedLevel":21,"requirements":[[8,18,0,0]],"imbues":true}
        {"type":"gem","id":"Metadata/Items/Gems/SkillGemIceNova","variant":1,"name":"Ice Nova of Frostbolts","kind":"transfigured","support":false,"colour":"blue","maxLevel":20,"corruptedLevel":21,"requirements":[[12,0,0,33]]}
        {"type":"gem","id":"Metadata/Items/Gems/SkillGemVaal","variant":0,"name":"Vaal Cyclone","kind":"vaal","support":false,"colour":"green","maxLevel":20,"corruptedLevel":21,"requirements":[[1,0,0,0]]}
        {"type":"gem","id":"Metadata/Items/Gems/SkillGemTrarthan","variant":0,"name":"Herald of Ash of Trarthus","kind":"ordinary","support":false,"colour":"red","maxLevel":20,"corruptedLevel":21,"requirements":[[1,0,0,0]]}
        """;

    static CraftGem Gem(string kind, bool support = false, int max = 20) =>
        new("Metadata/Items/Gems/Test", 0, "Test", kind, support, "blue", max, 21, [], false);

    [Fact]
    public void Catalog_reads_gem_lines_and_an_old_gateway_has_none()
    {
        var catalog = CrafterCatalog.Parse(Sample);

        Assert.Equal(5, catalog.Gems.Count);
        var fireball = catalog.Gems[0];
        Assert.Equal("Fireball", fireball.Name);
        Assert.False(fireball.Support);
        Assert.Equal(21, fireball.CorruptedLevel);
        Assert.Equal([1, 0, 0, 0], fireball.Requirements[0]);
        Assert.True(catalog.Gems[1].Support && catalog.Gems[1].Imbues);
        Assert.False(catalog.Gems[0].Imbues);
        Assert.Empty(CrafterCatalog.Parse("{\"type\":\"class\",\"id\":\"Ring\",\"name\":\"Ring\"}").Gems);
    }

    [Fact]
    public void A_gem_spec_writes_only_its_own_fields()
    {
        var item = new CraftedItem { Base = "Metadata/Items/Gems/SkillGemFireball", Quality = 23, States = ["corrupted"],
            Gem = new CraftedGem { Level = 21, Variant = 0, Imbued = null } };

        var spec = JsonDocument.Parse(item.Spec()).RootElement;

        Assert.Equal("Metadata/Items/Gems/SkillGemFireball", spec.GetProperty("base").GetString());
        Assert.Equal(23, spec.GetProperty("quality").GetInt32());
        Assert.Equal("corrupted", spec.GetProperty("states")[0].GetString());
        var gem = spec.GetProperty("gem");
        Assert.Equal(21, gem.GetProperty("level").GetInt32());
        Assert.False(gem.TryGetProperty("imbued", out _));
        Assert.False(spec.TryGetProperty("rarity", out _));
        Assert.False(spec.TryGetProperty("mods", out _));
    }

    [Fact]
    public void A_normal_item_spec_has_no_gem_field()
    {
        var spec = JsonDocument.Parse(new CraftedItem { Unique = "Test Unique", Base = "B", Rarity = "unique" }.Spec()).RootElement;

        Assert.False(spec.TryGetProperty("gem", out _));
    }

    [Fact]
    public void Fit_corrupts_above_the_uncorrupted_limits_and_clamps()
    {
        var item = new CraftedItem { Quality = 40, Gem = new CraftedGem { Level = 99, Imbued = "Support" } };
        GemCrafting.Fit(Gem("ordinary"), item);
        Assert.Equal(21, item.Gem!.Level);
        Assert.Equal(23, item.Quality);
        Assert.Contains("corrupted", item.States);

        var support = new CraftedItem { Gem = new CraftedGem { Level = 1, Imbued = "Support" } };
        GemCrafting.Fit(Gem("ordinary", support: true), support);
        Assert.Null(support.Gem!.Imbued);
        Assert.DoesNotContain("corrupted", support.States);
    }

    [Fact]
    public void Uncorrupt_brings_level_and_quality_back_but_keeps_vaal()
    {
        var item = new CraftedItem { Quality = 23, States = ["corrupted"], Gem = new CraftedGem { Level = 21 } };
        GemCrafting.Uncorrupt(Gem("ordinary"), item);
        Assert.DoesNotContain("corrupted", item.States);
        Assert.Equal(20, item.Gem!.Level);
        Assert.Equal(20, item.Quality);

        var vaal = new CraftedItem { States = ["corrupted"], Gem = new CraftedGem { Level = 21 } };
        GemCrafting.Uncorrupt(Gem("vaal"), vaal);
        Assert.Contains("corrupted", vaal.States);
        Assert.Equal(21, vaal.Gem!.Level);
    }

    [Fact]
    public void Matches_filters_by_kind_and_search()
    {
        var support = Gem("ordinary", support: true);
        var skill = Gem("ordinary");
        var trarthan = new CraftGem("x", 0, "Herald of Ash of Trarthus", "ordinary", false, "red", 20, 21, [], false);

        Assert.True(GemCrafting.Matches(support, "support", "", "Support"));
        Assert.False(GemCrafting.Matches(support, "skill", "", "Support"));
        Assert.True(GemCrafting.Matches(skill, "skill", "fire", "Fireball"));
        Assert.False(GemCrafting.Matches(skill, "skill", "ice", "Fireball"));
        Assert.True(GemCrafting.Matches(trarthan, "trarthan", "", "Herald"));
        Assert.True(GemCrafting.Matches(Gem("vaal"), "vaal", "", "Vaal"));
        Assert.True(GemCrafting.Matches(skill, "all", "", "Fireball"));
    }
}
