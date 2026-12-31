using System.Text.Json;

namespace Waypoint.Tests;

public class ReflectedItemTests
{
    // A ring base the Mist takes, one the Mist does not, a mod with an Inverted row, an unscalable one, an unscaled stat.
    const string Lines = """
        {"type":"class","id":"Ring","name":"Rings"}
        {"type":"pool","id":0,"mods":["Regen1","Resist1","Plain1"]}
        {"type":"mod","id":"Regen1","name":"Mending","generation":1,"domain":1,"level":1,"families":[0],"tags":[],"stats":[{"id":"regen_stat","min":3,"max":9,"scalable":true}],"inverted":"Regen1Inverted"}
        {"type":"mod","id":"Regen1Inverted","name":"","generation":1,"domain":1,"level":1,"families":[0],"tags":[],"stats":[{"id":"regen_stat","min":-9,"max":-3,"scalable":true}]}
        {"type":"mod","id":"Resist1","name":"Ruby","generation":2,"domain":1,"level":1,"families":[1],"tags":[],"stats":[{"id":"fire_stat","min":10,"max":20,"scalable":true}]}
        {"type":"mod","id":"Plain1","name":"Fixed","generation":2,"domain":1,"level":1,"families":[2],"tags":[],"stats":[{"id":"fixed_stat","min":5,"max":5,"scalable":false}]}
        {"type":"mod","id":"Veiled1","name":"Veil","generation":1,"domain":26,"level":1,"families":[3],"tags":[],"stats":[{"id":"fixed_stat","min":1,"max":2,"scalable":true}]}
        {"type":"mod","id":"Synth1","name":"","generation":3,"domain":1,"level":1,"families":[4],"tags":[],"stats":[{"id":"fixed_stat","min":1,"max":2,"scalable":false}],"sources":["synthesis"]}
        {"type":"mod","id":"Synth2","name":"","generation":3,"domain":1,"level":1,"families":[5],"tags":[],"stats":[{"id":"fixed_stat","min":1,"max":2,"scalable":false}],"sources":["synthesis"]}
        {"type":"mod","id":"Synth3","name":"","generation":3,"domain":1,"level":1,"families":[6],"tags":[],"stats":[{"id":"fixed_stat","min":1,"max":2,"scalable":false}],"sources":["synthesis"]}
        {"type":"mod","id":"Synth4","name":"","generation":3,"domain":1,"level":1,"families":[7],"tags":[],"stats":[{"id":"fixed_stat","min":1,"max":2,"scalable":false}],"sources":["synthesis"]}
        {"type":"base","id":"Metadata/Items/Rings/Ring1","name":"Iron Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"reflect":true}
        {"type":"base","id":"Metadata/Items/Rings/Ring15","name":"Unset Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":1,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0}
        {"type":"desc","stats":["regen_stat"],"variants":[{"when":["#"],"text":"Regenerate {0} Life per second","handlers":[]}]}
        {"type":"desc","stats":["fire_stat"],"variants":[{"when":["#"],"text":"{0:+d}% to Fire Resistance","handlers":[]}]}
        {"type":"desc","stats":["fixed_stat"],"variants":[{"when":["#"],"text":"{0} fixed","handlers":[]}]}
        """;

    [Theory]
    [InlineData(int.MinValue, 100, -int.MaxValue)]
    [InlineData(int.MaxValue, 100, int.MaxValue)]
    [InlineData(int.MaxValue, 150, int.MaxValue)]
    [InlineData(2_000_000_000, 150, int.MaxValue)]
    [InlineData(-2_000_000_000, 150, -int.MaxValue)]
    [InlineData(int.MinValue, 50, -1_073_741_824)]
    [InlineData(-7, 50, -3)]
    [InlineData(7, 150, 10)]
    [InlineData(0, 150, 0)]
    public void ReflectedValue_never_throws_or_wraps(int value, int percent, int expected) =>
        Assert.Equal(expected, CrafterCatalog.ReflectedValue(value, percent));

    static CrafterCatalog Catalog() => CrafterCatalog.Parse(Lines);

    static CraftedMod Mod(string id, int value, bool negative = false) =>
        new() { Id = id, Section = "explicit", Values = [value], Negative = negative };

    [Fact]
    public void The_catalogue_says_which_bases_the_mist_takes_and_which_mod_has_an_inverted_row()
    {
        var catalog = Catalog();
        Assert.True(catalog.Bases.Single(b => b.Id.EndsWith("Ring1")).Reflect);
        Assert.False(catalog.Bases.Single(b => b.Id.EndsWith("Ring15")).Reflect);
        Assert.Equal("Regen1Inverted", catalog.Mods["Regen1"].Inverted);
        Assert.Null(catalog.Mods["Resist1"].Inverted);
    }

    [Theory]
    [InlineData(31, 130, 40)]
    [InlineData(31, 160, 49)]
    [InlineData(-31, 160, -49)]
    [InlineData(0, 150, 0)]
    [InlineData(1, 130, 1)]
    public void A_value_is_cut_toward_zero_as_the_mist_cuts_it(int value, int percent, int expected) =>
        Assert.Equal(expected, CrafterCatalog.ReflectedValue(value, percent));

    [Fact]
    public void The_spec_carries_the_multiplier_and_only_the_negative_marks_of_a_reflected_item()
    {
        var item = new CraftedItem { Base = "Metadata/Items/Rings/Ring1", Reflect = 145, Mods = [Mod("Resist1", 20, true), Mod("Regen1", 5)] };
        using var doc = JsonDocument.Parse(item.Spec());
        Assert.Equal(145, doc.RootElement.GetProperty("reflect").GetInt32());
        var mods = doc.RootElement.GetProperty("mods").EnumerateArray().ToList();
        Assert.True(mods[0].GetProperty("negative").GetBoolean());
        Assert.False(mods[1].TryGetProperty("negative", out _));
        // A mark left on a mod of an item that is no longer reflected is not sent.
        item.Reflect = null;
        using var plain = JsonDocument.Parse(item.Spec());
        Assert.False(plain.RootElement.TryGetProperty("reflect", out _));
        Assert.All(plain.RootElement.GetProperty("mods").EnumerateArray(), m => Assert.False(m.TryGetProperty("negative", out _)));
    }

    [Fact]
    public void A_saved_multiplier_the_mist_never_rolls_is_brought_into_its_range()
    {
        var items = CraftedItems.Sanitized([new CraftedItem { Reflect = 500 }, new CraftedItem { Reflect = 3 }, new CraftedItem { Reflect = 140 }, new CraftedItem()]);
        Assert.Equal([160, 130, 140], items.Take(3).Select(i => i.Reflect!.Value));
        Assert.Null(items[3].Reflect);
    }

    [Fact]
    public void An_item_can_be_reflected_only_on_a_rare_of_a_base_the_mist_takes_without_a_state_it_refuses()
    {
        var catalog = Catalog();
        var ring = catalog.Bases.Single(b => b.Id.EndsWith("Ring1"));
        var unset = catalog.Bases.Single(b => b.Id.EndsWith("Ring15"));
        Assert.True(catalog.CanReflect(ring, new CraftedItem { Rarity = "rare" }));
        Assert.False(catalog.CanReflect(ring, new CraftedItem { Rarity = "magic" }));
        Assert.False(catalog.CanReflect(unset, new CraftedItem { Rarity = "rare" }));
        Assert.False(catalog.CanReflect(null, new CraftedItem { Rarity = "rare" }));
        Assert.False(catalog.CanReflect(ring, new CraftedItem { Rarity = "rare", Unique = "Something" }));
        foreach (string state in new[] { "corrupted", "mirrored", "synthesised", "shaper", "elder", "crusader", "redeemer", "hunter", "warlord" })
            Assert.False(catalog.CanReflect(ring, new CraftedItem { Rarity = "rare", States = [state] }), state);
        Assert.True(catalog.CanReflect(ring, new CraftedItem { Rarity = "rare", States = ["split"] }));
    }

    [Fact]
    public void The_mist_refuses_a_veiled_modifier_an_unidentified_item_and_sockets_as_the_server_does()
    {
        var catalog = Catalog();
        var ring = catalog.Bases.Single(b => b.Id.EndsWith("Ring1"));
        var rare = new CraftedItem { Rarity = "rare" };
        Assert.Equal(CrafterCatalog.ReflectRefusal.None, catalog.ReflectRefusalOf(ring, rare));
        // A veiled explicit modifier (Mods.dat domain 26): the server answers 0x1D76.
        var veiled = new CraftedItem { Rarity = "rare", Mods = [Mod("Resist1", 20), Mod("Veiled1", 1)] };
        Assert.False(catalog.CanReflect(ring, veiled));
        Assert.Equal(CrafterCatalog.ReflectRefusal.Veiled, catalog.ReflectRefusalOf(ring, veiled));
        // Only an explicit one counts.
        Assert.True(catalog.CanReflect(ring, new CraftedItem { Rarity = "rare", Mods = [new CraftedMod { Id = "Veiled1", Section = "implicit", Values = [1] }] }));
        // An unidentified item (only a saved or imported file has one): 0x04BC.
        var hidden = new CraftedItem { Rarity = "rare", Identified = false };
        Assert.False(catalog.CanReflect(ring, hidden));
        Assert.Equal(CrafterCatalog.ReflectRefusal.Unidentified, catalog.ReflectRefusalOf(ring, hidden));
        // Sockets on the item: 0x1975.
        Assert.Equal(CrafterCatalog.ReflectRefusal.Sockets, catalog.ReflectRefusalOf(ring, new CraftedItem { Rarity = "rare", Sockets = "R" }));
        Assert.True(catalog.CanReflect(ring, new CraftedItem { Rarity = "rare", Sockets = "" }));
        Assert.Equal(CrafterCatalog.ReflectRefusal.State, catalog.ReflectRefusalOf(ring, new CraftedItem { Rarity = "rare", States = ["synthesised"] }));
        Assert.Equal(CrafterCatalog.ReflectRefusal.Rarity, catalog.ReflectRefusalOf(ring, new CraftedItem { Rarity = "magic" }));
        Assert.Equal(CrafterCatalog.ReflectRefusal.Base, catalog.ReflectRefusalOf(null, rare));
    }

    [Fact]
    public void A_tier_or_socket_change_keeps_the_negative_mark()
    {
        var mods = new List<CraftedMod> { Mod("Resist1", 20, true), Mod("Regen1", 5) };
        CrafterCatalog.ReplaceMod(mods, mods[0], Mod("Regen1", 7));
        Assert.True(mods[0].Negative);
        Assert.Equal("Regen1", mods[0].Id);
        CrafterCatalog.ReplaceMod(mods, mods[1], Mod("Resist1", 9));
        Assert.False(mods[1].Negative);
    }

    [Fact]
    public void Ending_the_reflection_drops_the_marks_so_they_do_not_return_or_get_saved()
    {
        var item = new CraftedItem { Reflect = 140, Mods = [Mod("Resist1", 20, true)] };
        item.StopReflecting();
        Assert.Null(item.Reflect);
        Assert.False(item.Mods[0].Negative);
        // An old file with a mark on a mod of an item that is not reflected is cleaned on load.
        var loaded = CraftedItems.Sanitized([new CraftedItem { Mods = [Mod("Resist1", 20, true)] }]);
        Assert.False(loaded[0].Mods[0].Negative);
        Assert.True(CraftedItems.Sanitized([new CraftedItem { Reflect = 140, Mods = [Mod("Resist1", 20, true)] }])[0].Mods[0].Negative);
    }

    [Fact]
    public void An_item_takes_synthesis_implicits_by_the_unique_crafters_rule()
    {
        var catalog = Catalog();
        CraftedMod Synth(string id) => new() { Id = id, Section = "implicit", Values = [1] };
        var item = new CraftedItem { Rarity = "rare" };
        Assert.Equal(CrafterCatalog.SynthesisResult.Added, catalog.AddSynthesis(item, Synth("Synth1")));
        Assert.Contains("synthesised", item.States);
        Assert.Equal(CrafterCatalog.SynthesisResult.Full, catalog.AddSynthesis(item, Synth("Synth1")));
        Assert.Equal(CrafterCatalog.SynthesisResult.Added, catalog.AddSynthesis(item, Synth("Synth2")));
        Assert.Equal(CrafterCatalog.SynthesisResult.Added, catalog.AddSynthesis(item, Synth("Synth3")));
        Assert.Equal(CrafterCatalog.SynthesisResult.Full, catalog.AddSynthesis(item, Synth("Synth4")));
        Assert.Equal(3, item.Mods.Count);
        // Synthesised, so the Mist refuses it.
        var ring = catalog.Bases.Single(b => b.Id.EndsWith("Ring1"));
        Assert.False(catalog.CanReflect(ring, item));
        // The state goes with the last one.
        foreach (var m in item.Mods.ToList()) catalog.RemoveMod(item, m);
        Assert.DoesNotContain("synthesised", item.States);
        // A reflected item takes none.
        var reflected = new CraftedItem { Rarity = "rare", Reflect = 150 };
        Assert.Equal(CrafterCatalog.SynthesisResult.Reflected, catalog.AddSynthesis(reflected, Synth("Synth1")));
        Assert.Empty(reflected.Mods);
    }

    [Fact]
    public void A_reflected_item_refuses_a_veiled_modifier_sockets_and_a_synthesis_with_a_message_and_stays_reflected()
    {
        var catalog = Catalog();
        var reflected = new CraftedItem { Rarity = "rare", Reflect = 150, Mods = [Mod("Resist1", 20)] };
        Assert.Equal(CrafterCatalog.AddResult.VeiledReflected,
            catalog.AddToItem(reflected, new CraftedMod { Id = "Veiled1", Section = "explicit", Values = [1] }));
        Assert.Equal(CrafterCatalog.AddResult.SynthesisReflected,
            catalog.AddToItem(reflected, new CraftedMod { Id = "Synth1", Section = "implicit", Values = [1] }));
        Assert.Equal(150, reflected.Reflect);
        Assert.Single(reflected.Mods);
        Assert.Equal(CrafterCatalog.ReflectRefusal.Sockets, catalog.SocketsRefusal(reflected, "R"));
        Assert.Equal(CrafterCatalog.ReflectRefusal.None, catalog.SocketsRefusal(reflected, ""));
        Assert.Equal(CrafterCatalog.ReflectRefusal.None, catalog.SocketsRefusal(new CraftedItem { Rarity = "rare" }, "R"));
        Assert.All(new[] { CrafterCatalog.AddResult.VeiledReflected, CrafterCatalog.AddResult.SynthesisReflected, CrafterCatalog.AddResult.SynthesisFull },
            r => Assert.NotEmpty(CrafterLanguage.AddRefused(r)));
        // An item that is not reflected takes them, and a plain mod is added either way.
        var plain = new CraftedItem { Rarity = "rare" };
        Assert.Equal(CrafterCatalog.AddResult.Added, catalog.AddToItem(plain, new CraftedMod { Id = "Veiled1", Section = "explicit", Values = [1] }));
        Assert.Equal(CrafterCatalog.AddResult.Added, catalog.AddToItem(reflected, new CraftedMod { Id = "Plain1", Section = "explicit", Values = [5] }));
        Assert.Equal(2, reflected.Mods.Count);
    }

    [Fact]
    public void An_older_Gateway_blocks_no_edit_on_a_saved_reflected_item()
    {
        var older = CrafterCatalog.Parse(Lines.Replace(",\"reflect\":true", ""));
        Assert.False(older.KnowsReflect);
        var saved = new CraftedItem { Rarity = "rare", Reflect = 140 };
        Assert.Equal(CrafterCatalog.SynthesisResult.Added, older.AddSynthesis(saved, new CraftedMod { Id = "Synth1", Section = "implicit", Values = [1] }));
        Assert.Equal(CrafterCatalog.AddResult.Added,
            older.AddToItem(saved, new CraftedMod { Id = "Veiled1", Section = "explicit", Values = [1] }));
        Assert.Equal(CrafterCatalog.ReflectRefusal.None, older.SocketsRefusal(saved, "R"));
        Assert.Equal(140, saved.Reflect);
    }

    [Fact]
    public void A_change_the_Mist_refuses_removes_the_reflection_and_says_why_but_an_unknowing_Gateway_keeps_it()
    {
        var catalog = Catalog();
        var ring = catalog.Bases.Single(b => b.Id.EndsWith("Ring1"));
        var item = new CraftedItem { Rarity = "magic", Reflect = 140, Mods = [Mod("Resist1", 20, true)] };
        Assert.Equal(CrafterCatalog.ReflectRefusal.Rarity, catalog.DropReflection(ring, item));
        Assert.Null(item.Reflect);
        Assert.False(item.Mods[0].Negative);
        Assert.Contains("removed", CrafterLanguage.ReflectDropped(CrafterCatalog.ReflectRefusal.Rarity));
        var fine = new CraftedItem { Rarity = "rare", Reflect = 140 };
        Assert.Equal(CrafterCatalog.ReflectRefusal.None, catalog.DropReflection(ring, fine));
        Assert.Equal(140, fine.Reflect);
        // An older Gateway sends no "reflect" on any base: a saved reflected item stays reflected.
        var older = CrafterCatalog.Parse(Lines.Replace(",\"reflect\":true", ""));
        Assert.False(older.KnowsReflect);
        var saved = new CraftedItem { Rarity = "rare", Reflect = 140, Mods = [Mod("Resist1", 20, true)] };
        Assert.Equal(CrafterCatalog.ReflectRefusal.None, older.DropReflection(older.Bases.First(), saved));
        Assert.Equal(140, saved.Reflect);
        Assert.True(saved.Mods[0].Negative);
    }

    [Fact]
    public void The_chip_state_and_the_reflect_edits_are_one_rule()
    {
        var catalog = Catalog();
        var ring = catalog.Bases.Single(b => b.Id.EndsWith("Ring1"));
        var unset = catalog.Bases.Single(b => b.Id.EndsWith("Ring15"));
        var item = new CraftedItem { Rarity = "rare" };
        Assert.Equal(new CrafterCatalog.ReflectChip(true, false, true, CrafterCatalog.ReflectRefusal.None), catalog.ReflectChipOf(ring, item));
        Assert.Equal(new CrafterCatalog.ReflectChip(false, false, false, CrafterCatalog.ReflectRefusal.Base), catalog.ReflectChipOf(unset, item));
        item.Sockets = "R";
        Assert.Equal(new CrafterCatalog.ReflectChip(true, false, false, CrafterCatalog.ReflectRefusal.Sockets), catalog.ReflectChipOf(ring, item));
        item.Sockets = null;
        item.Mods = [Mod("Resist1", 20, true)];
        item.SetReflected(true);
        Assert.Equal(150, item.Reflect);
        Assert.Equal(new CrafterCatalog.ReflectChip(true, true, true, CrafterCatalog.ReflectRefusal.None), catalog.ReflectChipOf(ring, item));
        item.TypeReflect("999");
        Assert.Equal(CraftedItems.ReflectMax, item.Reflect);
        item.TypeReflect("abc");
        Assert.Equal(CraftedItems.ReflectMax, item.Reflect);
        item.SetReflected(false);
        Assert.Null(item.Reflect);
        Assert.False(item.Mods[0].Negative);
        item.TypeReflect("140");
        Assert.Null(item.Reflect);
    }

    [Fact]
    public void A_base_gets_its_own_pool_kinds_and_the_other_sources_are_only_listed()
    {
        var catalog = CrafterCatalog.Parse("""
            {"type":"class","id":"Ring","name":"Rings"}
            {"type":"pool","id":0,"mods":[]}
            {"type":"pool","id":1,"mods":["M1"]}
            {"type":"mod","id":"M1","name":"","generation":3,"domain":1,"level":1,"families":[],"tags":[],"stats":[{"id":"fixed_stat","min":1,"max":2}]}
            {"type":"source","id":"synthesis","name":"Synthesis"}
            {"type":"source","id":"essence","name":"Essence"}
            {"type":"source","id":"veiled","name":"Veiled"}
            {"type":"source","id":"harvest","name":"Harvest"}
            {"type":"base","id":"Metadata/Items/Rings/A","name":"A","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"synthesis":1,"essence":1,"influence":{},"crafted":0,"corrupted":0,"eldritch":0}
            {"type":"base","id":"Metadata/Items/Rings/B","name":"B","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0}
            """);
        var a = catalog.KindsOf(catalog.Bases[0]);
        Assert.True(a.Synthesis);
        Assert.Equal(["essence"], a.PerBase.Select(s => s.Id));
        Assert.Equal(["veiled", "harvest"], a.Listed.Select(s => s.Id));
        var b = catalog.KindsOf(catalog.Bases[1]);
        Assert.False(b.Synthesis);
        Assert.Empty(b.PerBase);
        Assert.Equal(["synthesis", "essence", "veiled", "harvest"], b.Listed.Select(s => s.Id));
        Assert.Equal(["synthesis", "essence", "veiled", "harvest"], catalog.KindsOf(null).Listed.Select(s => s.Id));
    }

    [Fact]
    public void The_preview_of_a_reflected_mod_follows_the_servers_rule()
    {
        var catalog = Catalog();
        // Positive: scaled. Negative without an inverted row: the scaled value negated.
        Assert.Equal([26], catalog.Reflected(Mod("Resist1", 20), catalog.Mods["Resist1"], 130).Mod.Values);
        Assert.Equal([-26], catalog.Reflected(Mod("Resist1", 20, true), catalog.Mods["Resist1"], 130).Mod.Values);
        // Negative with an inverted row: that row, whose stat runs negative, so the value is negated for it.
        var inverted = catalog.Reflected(Mod("Regen1", 5, true), catalog.Mods["Regen1"], 160);
        Assert.Equal("Regen1Inverted", inverted.Mod.Id);
        Assert.Equal("Regen1Inverted", inverted.Definition.Id);
        Assert.Equal([-8], inverted.Mod.Values);
        // A mod the Mist does not scale is left as it is, whatever its mark.
        var plain = Mod("Plain1", 5, true);
        Assert.Same(plain, catalog.Reflected(plain, catalog.Mods["Plain1"], 150).Mod);
        Assert.False(CrafterCatalog.ReflectScales(catalog.Mods["Plain1"], plain));
        Assert.True(CrafterCatalog.ReflectScales(catalog.Mods["Resist1"], Mod("Resist1", 20)));
        Assert.False(CrafterCatalog.ReflectScales(catalog.Mods["Resist1"], new CraftedMod { Id = "Resist1", Section = "implicit", Values = [20] }));
    }
}
