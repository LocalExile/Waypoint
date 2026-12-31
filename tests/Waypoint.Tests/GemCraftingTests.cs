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
    public void A_gem_spec_carries_its_variant_and_imbue_and_leaves_out_a_zero_quality_and_no_states()
    {
        var item = new CraftedItem { Base = "B", Quality = 0, Gem = new CraftedGem { Level = 5, Variant = 2, Imbued = "Support" } };
        var spec = JsonDocument.Parse(item.Spec()).RootElement;
        var gem = spec.GetProperty("gem");
        Assert.Equal((5, 2, "Support"), (gem.GetProperty("level").GetInt32(), gem.GetProperty("variant").GetInt32(), gem.GetProperty("imbued").GetString()));
        Assert.False(spec.TryGetProperty("quality", out _));
        Assert.False(spec.TryGetProperty("states", out _));
    }

    [Fact]
    public void Fit_keeps_a_vaal_gem_corrupted_without_doubling_the_state_and_makes_a_missing_gem()
    {
        var vaal = new CraftedItem { Quality = 10, States = ["corrupted"], Gem = new CraftedGem { Level = 3 } };
        GemCrafting.Fit(Gem("vaal"), vaal);
        Assert.Single(vaal.States);
        var none = new CraftedItem { Quality = 10 };
        GemCrafting.Fit(Gem("vaal"), none);
        Assert.NotNull(none.Gem);
        Assert.Contains("corrupted", none.States);
        GemCrafting.Uncorrupt(Gem("vaal"), none);
        Assert.Contains("corrupted", none.States);
    }

    [Fact]
    public void A_normal_item_spec_has_no_gem_field()
    {
        var spec = JsonDocument.Parse(new CraftedItem { Unique = "Test Unique", Base = "B", Rarity = "unique" }.Spec()).RootElement;

        Assert.False(spec.TryGetProperty("gem", out _));
    }

    [Theory]
    [InlineData("skill", "ordinary", false, true)]
    [InlineData("skill", "ordinary", true, false)]
    [InlineData("support", "ordinary", true, true)]
    [InlineData("transfigured", "transfigured", false, true)]
    [InlineData("vaal", "vaal", false, true)]
    [InlineData("awakened", "awakened", true, true)]
    [InlineData("exceptional", "exceptional", true, true)]
    [InlineData("trarthan", "trarthan", false, true)]
    [InlineData("trarthan", "ordinary", false, false)]
    [InlineData("all", "anything", false, true)]
    public void The_list_filters_match_a_gem_by_kind(string filter, string kind, bool support, bool expected) =>
        Assert.Equal(expected, GemCrafting.Matches(Gem(kind, support), filter, "", "Test"));

    [Fact]
    public void A_requirements_row_that_is_no_list_keeps_its_place_so_the_later_levels_do_not_move()
    {
        string rows = """
            {"type":"gem","id":"G1","name":"Leading","requirements":[5,[2,0,0,0],[3,0,0,0]]}
            {"type":"gem","id":"G2","name":"Middle","requirements":[[1,0,0,0],"x",[3,0,0,0]]}
            {"type":"gem","id":"G3","name":"Trailing","requirements":[[1,0,0,0],[2,0,0,0],[1,"a",12]]}
            {"type":"gem","id":"G4","name":"Fraction","requirements":[[1,0,0,0],[2.5,0,0,0],[3,0,0,0]]}
            """;
        var catalog = CrafterCatalog.Parse(rows);
        int[][] Of(string name) => [.. catalog.Gems.Single(g => g.Name == name).Requirements.Select(r => r.ToArray())];
        Assert.Equal([[], [2, 0, 0, 0], [3, 0, 0, 0]], Of("Leading"));
        Assert.Equal([[1, 0, 0, 0], [], [3, 0, 0, 0]], Of("Middle"));
        Assert.Equal([[1, 0, 0, 0], [2, 0, 0, 0], []], Of("Trailing"));
        Assert.Equal([[1, 0, 0, 0], [], [3, 0, 0, 0]], Of("Fraction"));
    }

    [Fact]
    public void An_unreadable_saved_file_is_kept_under_a_name_that_is_free_and_says_so()
    {
        string dir = Path.Combine(Path.GetTempPath(), "waypoint-gem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "gem-crafted-items.json");
            // Missing: nothing to say.
            Assert.Empty(CraftedItems.LoadFrom(file, out string? none));
            Assert.Null(none);
            File.WriteAllText(file, "[{\"Base\": ");
            Assert.Empty(CraftedItems.LoadFrom(file, out string? first));
            Assert.Equal("[{\"Base\": ", File.ReadAllText(file + ".bad"));
            Assert.Contains(file + ".bad", first);
            // The next unreadable file does not overwrite the copy of the first.
            File.WriteAllText(file, "not json");
            Assert.Empty(CraftedItems.LoadFrom(file, out string? second));
            Assert.Equal("[{\"Base\": ", File.ReadAllText(file + ".bad"));
            Assert.Equal("not json", File.ReadAllText(file + ".bad2"));
            Assert.Contains(file + ".bad2", second);
            // A readable file reads and says nothing.
            File.WriteAllText(file, "[{\"Base\":\"G\"}]");
            Assert.Equal("G", Assert.Single(CraftedItems.LoadFrom(file, out string? fine)).Base);
            Assert.Null(fine);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_saved_file_with_a_byte_order_mark_is_read_and_not_kept_as_unreadable()
    {
        string dir = Path.Combine(Path.GetTempPath(), "waypoint-gem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "gem-crafted-items.json");
            // What Notepad and Windows PowerShell 5.1 write: UTF-8 with a mark, and UTF-16 either way round.
            foreach (var encoding in new System.Text.Encoding[]
                { new System.Text.UTF8Encoding(true), new System.Text.UnicodeEncoding(false, true), new System.Text.UnicodeEncoding(true, true) })
            {
                File.WriteAllBytes(file, [.. encoding.GetPreamble(), .. encoding.GetBytes("[{\"Base\":\"G\"}]")]);
                Assert.Equal("G", Assert.Single(CraftedItems.LoadFrom(file, out string? problem)).Base);
                Assert.Null(problem);
                Assert.False(File.Exists(file + ".bad"));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_file_that_cannot_be_read_says_so_instead_of_dropping_it_silently()
    {
        string dir = Path.Combine(Path.GetTempPath(), "waypoint-gem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "gem-crafted-items.json");
            // Held open by another program: it cannot be read, and the next save would replace it.
            File.WriteAllText(file, "[]");
            using var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Empty(CraftedItems.LoadFrom(file, out string? locked));
            Assert.Contains("next save replaces it", locked);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void A_saved_entry_without_a_key_or_with_a_repeated_one_gets_its_own_and_a_blank_imbue_is_not_sent()
    {
        var items = CraftedItems.Sanitized([new CraftedItem { Key = null!, Base = "a" }, new CraftedItem { Key = "k", Base = "b" },
            new CraftedItem { Key = "k", Base = "c" }, new CraftedItem { Key = "  ", Base = "d" }]);
        Assert.Equal(4, items.Select(i => i.Key).Distinct().Count());
        Assert.Equal("k", items[1].Key);
        Assert.All(items, i => Assert.False(string.IsNullOrWhiteSpace(i.Key)));
        var blank = new CraftedItem { Base = "G", Gem = new CraftedGem { Level = 5, Imbued = "   " } };
        Assert.False(JsonDocument.Parse(blank.Spec()).RootElement.GetProperty("gem").TryGetProperty("imbued", out _));
    }

    [Fact]
    public void A_hand_edited_saved_file_loses_its_null_entries_and_texts()
    {
        var items = CraftedItems.Sanitized([null!, new CraftedItem { Base = null!, Label = null!, States = null!, Mods = null! }]);
        var item = Assert.Single(items);
        Assert.Equal(("", ""), (item.Base, item.Label));
        Assert.Empty(item.States);
        Assert.Empty(item.Mods);
    }

    [Fact]
    public void A_saved_file_holding_null_is_kept_like_any_unreadable_one_and_the_same_file_is_kept_once()
    {
        string dir = Path.Combine(Path.GetTempPath(), "waypoint-gem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "gem-crafted-items.json");
            File.WriteAllText(file, "null");
            Assert.Empty(CraftedItems.LoadFrom(file, out string? problem));
            Assert.Contains(file + ".bad", problem);
            Assert.Equal("null", File.ReadAllText(file + ".bad"));
            // Opened again without a save in between: the same bytes are not copied once more.
            Assert.Empty(CraftedItems.LoadFrom(file, out string? again));
            Assert.Contains(file + ".bad", again);
            Assert.False(File.Exists(file + ".bad2"));
            // Different content still gets its own name.
            File.WriteAllText(file, "{");
            CraftedItems.LoadFrom(file, out _);
            Assert.Equal("{", File.ReadAllText(file + ".bad2"));
            File.WriteAllText(file, "null");
            CraftedItems.LoadFrom(file, out string? back);
            Assert.Contains(file + ".bad", back);
            Assert.False(File.Exists(file + ".bad3"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_copy_another_window_is_still_writing_or_a_folder_of_the_copys_name_does_not_make_a_second_copy_or_fail()
    {
        string dir = Path.Combine(Path.GetTempPath(), "waypoint-gem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "gem-crafted-items.json");
            File.WriteAllText(file, "{");
            // Another window has created .bad and has not written to it yet; it fills while this one looks.
            using (var other = new FileStream(file + ".bad", FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                var fill = new Thread(() => { Thread.Sleep(25); other.Write("{"u8); other.Flush(); });
                fill.Start();
                CraftedItems.LoadFrom(file, out string? problem);
                fill.Join();
                Assert.Contains(file + ".bad", problem);
            }
            Assert.False(File.Exists(file + ".bad2"));
            // A folder named like the first copy: the copy goes to the next name.
            string other2 = Path.Combine(dir, "unique.json");
            File.WriteAllText(other2, "[");
            Directory.CreateDirectory(other2 + ".bad");
            CraftedItems.LoadFrom(other2, out string? moved);
            Assert.Equal("[", File.ReadAllText(other2 + ".bad2"));
            Assert.Contains(other2 + ".bad2", moved);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void An_unrelated_longer_file_of_the_copys_name_is_not_read_and_the_copy_goes_to_the_next_name()
    {
        string dir = Path.Combine(Path.GetTempPath(), "waypoint-gem-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "gem-crafted-items.json");
            File.WriteAllText(file, "{");
            File.WriteAllBytes(file + ".bad", new byte[1_000_000]);
            CraftedItems.LoadFrom(file, out string? problem);
            Assert.Equal("{", File.ReadAllText(file + ".bad2"));
            Assert.Contains(file + ".bad2", problem);
            Assert.Equal(1_000_000, new FileInfo(file + ".bad").Length);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_hand_edited_item_loses_null_states_and_mods_inside_its_lists()
    {
        var item = Assert.Single(CraftedItems.Sanitized([new CraftedItem
        {
            Key = "k", Base = "G", States = ["Mirrored", null!], Mods = [null!, new CraftedMod { Id = "M", Section = "explicit", Values = [1] }],
        }]));
        Assert.Equal(["Mirrored"], item.States);
        Assert.Equal("M", Assert.Single(item.Mods).Id);
    }

    [Fact]
    public void A_blank_gem_name_is_skipped_and_a_negative_variant_is_the_plain_one_so_the_first_of_the_two_stands()
    {
        var catalog = CrafterCatalog.Parse("""
            {"type":"gem","id":"G1","variant":-1,"name":"Negative first","maxLevel":20,"corruptedLevel":21}
            {"type":"gem","id":"G1","variant":0,"name":"Real","maxLevel":20,"corruptedLevel":21}
            {"type":"gem","id":"G2","variant":0,"name":"   ","maxLevel":20,"corruptedLevel":21}
            {"type":"gem","id":"G3","variant":0,"name":"","maxLevel":20,"corruptedLevel":21}
            """);
        // A negative variant is variant 0: the first row of that (id, variant) stands, whichever way it is written; blank names are skipped.
        Assert.Equal(["Negative first"], catalog.Gems.Select(g => g.Name));
        Assert.Equal(0, Assert.Single(catalog.Gems).Variant);
    }

    [Fact]
    public void A_corrupted_level_below_the_maximum_is_raised_to_it_and_a_repeated_id_and_variant_is_skipped()
    {
        var catalog = CrafterCatalog.Parse("""
            {"type":"gem","id":"G1","variant":0,"name":"One","maxLevel":20,"corruptedLevel":5}
            {"type":"gem","id":"G1","variant":0,"name":"One again","maxLevel":20,"corruptedLevel":21}
            {"type":"gem","id":"G1","variant":-3,"name":"Negative","maxLevel":20,"corruptedLevel":21}
            {"type":"gem","id":"  ","name":"Blank"}
            {"type":"gem","id":"G2","variant":1,"name":"Two","maxLevel":20,"corruptedLevel":21}
            """);
        Assert.Equal(["One", "Two"], catalog.Gems.Select(g => g.Name));
        Assert.Equal(20, catalog.Gems[0].CorruptedLevel);
        var item = new CraftedItem { Gem = new CraftedGem { Level = 30 } };
        GemCrafting.Fit(new CraftGem("G", 0, "G", "ordinary", false, "blue", 20, 5, [], false), item);
        Assert.Equal(20, item.Gem!.Level);
    }

    [Fact]
    public void A_blank_imbue_is_not_sent_and_the_trarthus_name_and_states_match_in_any_case()
    {
        var item = new CraftedItem { Base = "G", Gem = new CraftedGem { Level = 5, Imbued = "" } };
        Assert.False(JsonDocument.Parse(item.Spec()).RootElement.GetProperty("gem").TryGetProperty("imbued", out _));
        var trarthan = new CraftGem("G", 0, "Spark OF TRARTHUS", "ordinary", false, "blue", 20, 21, [], false);
        Assert.True(GemCrafting.Matches(trarthan, "trarthan", "", "Spark"));
        Assert.True(GemCrafting.HasState(new CraftedItem { States = ["Mirrored"] }, "mirrored"));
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
    public void Fit_does_not_throw_for_a_gem_whose_levels_are_below_one_and_reads_corrupted_in_any_case()
    {
        var odd = new CraftGem("x", 0, "Odd", "ordinary", false, "blue", 0, 0, [], false);
        var item = new CraftedItem { Quality = 5, Gem = new CraftedGem { Level = 7 } };
        GemCrafting.Fit(odd, item);
        Assert.Equal(1, item.Gem!.Level);

        var mixed = new CraftedItem { Quality = 23, States = ["Corrupted"], Gem = new CraftedGem { Level = 20 } };
        GemCrafting.Fit(Gem("ordinary"), mixed);
        Assert.Equal(["Corrupted"], mixed.States);
        GemCrafting.Uncorrupt(Gem("ordinary"), mixed);
        Assert.Empty(mixed.States);
    }

    [Fact]
    public void A_gem_line_of_the_wrong_shape_is_skipped_and_the_rest_of_the_catalog_loads()
    {
        string bad = """
            {"type":"gem","id":"Metadata/Items/Gems/Broken1","name":"Broken","requirements":5}
            {"type":"gem","id":null,"name":"No id"}
            {"type":"gem","id":"Metadata/Items/Gems/Broken2","name":"Zero","maxLevel":0,"corruptedLevel":"x","requirements":[[1,"a",null],5]}
            """;
        var catalog = CrafterCatalog.Parse(Sample + "\n" + bad);
        Assert.Equal(7, catalog.Gems.Count);
        var zero = catalog.Gems.Single(g => g.Name == "Zero");
        Assert.Equal((1, 1), (zero.MaxLevel, zero.CorruptedLevel));
        // A row with a bad element is empty, and so is one that is no list: dropping either would shift the later columns or levels.
        Assert.Equal([[], []], zero.Requirements.Select(r => r.ToArray()));
        Assert.Empty(catalog.Gems.Single(g => g.Name == "Broken").Requirements);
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
        // An older Gateway words a Trarthan gem as an ordinary one: it is listed under Trarthan gems only, not under Skill gems too.
        Assert.False(GemCrafting.Matches(trarthan, "skill", "", "Herald"));
        Assert.True(GemCrafting.Matches(Gem("vaal"), "vaal", "", "Vaal"));
        Assert.True(GemCrafting.Matches(skill, "all", "", "Fireball"));
    }

    [Theory]
    [InlineData("frball", true)]
    [InlineData("fire ball", true)]
    [InlineData("fireball", true)]
    [InlineData("frebal", true)]
    [InlineData("balfire", false)]
    public void The_gem_search_skips_characters_like_the_other_crafters(string search, bool expected)
    {
        var gem = new CraftGem("G", 0, "Fireball", "ordinary", false, "red", 20, 21, [], false);
        Assert.Equal(expected, GemCrafting.Matches(gem, "all", search, "Fireball"));
    }

    [Fact]
    public void The_gem_search_still_applies_the_kind_filter()
    {
        var support = new CraftGem("G", 0, "Fireball", "ordinary", true, "red", 20, 21, [], false);
        Assert.False(GemCrafting.Matches(support, "skill", "frball", "Fireball"));
    }
}
