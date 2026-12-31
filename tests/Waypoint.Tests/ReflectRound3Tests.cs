namespace Waypoint.Tests;

public class ReflectRound3Tests
{
    const string Head = """
        {"type":"class","id":"Ring","name":"Rings"}
        {"type":"pool","id":0,"mods":["Resist1"]}
        {"type":"pool","id":1,"mods":[]}
        {"type":"pool","id":2,"mods":["Synth1"]}
        {"type":"mod","id":"Resist1","name":"Ruby","generation":2,"domain":1,"level":1,"families":[1],"tags":[],"stats":[{"id":"fire_stat","min":10,"max":20,"scalable":true}]}
        {"type":"mod","id":"Synth1","name":"","generation":3,"domain":1,"level":1,"families":[4],"tags":[],"sources":["synthesis"],"stats":[{"id":"fixed_stat","min":1,"max":2,"scalable":false}]}
        {"type":"source","id":"synthesis","name":"Synthesis"}
        {"type":"source","id":"veiled","name":"Veiled"}
        """;

    const string OldBase = """{"type":"base","id":"R1","name":"Iron Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0}""";
    const string NewBase = """{"type":"base","id":"R2","name":"New Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"reflect":true,"synthesis":2,"veiled":1}""";
    const string EmptyBase = """{"type":"base","id":"R3","name":"Bare Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"reflect":true,"synthesis":1,"veiled":1}""";

    static CrafterCatalog Old() => CrafterCatalog.Parse(Head + "\n" + OldBase);
    static CrafterCatalog New() => CrafterCatalog.Parse(Head + "\n" + OldBase + "\n" + NewBase + "\n" + EmptyBase);

    [Fact]
    public void An_older_gateway_shows_and_sends_a_reflected_item_plain_and_keeps_what_is_saved()
    {
        var c = Old();
        var item = new CraftedItem { Base = "R1", Rarity = "rare", Reflect = 150, Mods = [new() { Id = "Resist1", Section = "explicit", Values = [20], Negative = true }] };
        Assert.True(c.ReflectUnsupported(item));
        Assert.Null(c.EffectiveReflect(item));
        string spec = item.Spec(c);
        Assert.DoesNotContain("reflect", spec);
        Assert.DoesNotContain("negative", spec);
        Assert.Equal(150, item.Reflect);
        Assert.True(item.Mods[0].Negative);
    }

    [Fact]
    public void A_gateway_that_reflects_sends_the_multiplier_and_the_mark()
    {
        var c = New();
        var item = new CraftedItem { Base = "R2", Rarity = "rare", Reflect = 150, Mods = [new() { Id = "Resist1", Section = "explicit", Values = [20], Negative = true }] };
        Assert.False(c.ReflectUnsupported(item));
        Assert.Equal(150, c.EffectiveReflect(item));
        Assert.Contains("\"reflect\":150", item.Spec(c));
        Assert.Contains("\"negative\":true", item.Spec(c));
    }

    [Fact]
    public void Empty_pools_are_no_kind_and_a_base_without_the_key_keeps_the_listed_source()
    {
        var c = New();
        var bare = c.Bases.Single(b => b.Id == "R3");
        var kinds = c.KindsOf(bare);
        Assert.False(kinds.Synthesis);
        Assert.Empty(kinds.PerBase);
        Assert.Empty(kinds.Listed);
        Assert.False(c.ListsSynthesis(bare));
        var full = c.KindsOf(c.Bases.Single(b => b.Id == "R2"));
        Assert.True(full.Synthesis);
        Assert.Empty(full.PerBase);
        var old = c.Bases.Single(b => b.Id == "R1");
        Assert.True(c.ListsSynthesis(old));
        Assert.Equal(["synthesis", "veiled"], c.KindsOf(old).Listed.Select(s => s.Id).Order());
    }

    [Fact]
    public void Changing_base_clears_synthesised_when_the_last_synthesis_implicit_goes()
    {
        var c = New();
        var item = new CraftedItem { Base = "R2", Rarity = "rare" };
        Assert.Equal(CrafterCatalog.SynthesisResult.Added, c.AddSynthesis(item, new() { Id = "Synth1", Section = "implicit", Values = [2] }));
        Assert.Contains("synthesised", item.States);
        c.ApplyBase(item, c.Bases.Single(b => b.Id == "R3"));
        Assert.DoesNotContain(item.Mods, m => m.Section == "implicit");
        Assert.DoesNotContain("synthesised", item.States);
        Assert.Equal("R3", item.Base);
    }

    [Fact]
    public void A_base_change_keeps_a_synthesised_state_the_player_set_by_hand()
    {
        var c = New();
        var item = new CraftedItem { Base = "R2", Rarity = "rare", States = ["synthesised"] };
        c.ApplyBase(item, c.Bases.Single(b => b.Id == "R3"));
        Assert.Contains("synthesised", item.States);
    }

    [Fact]
    public void A_mark_on_a_mod_the_mist_does_not_scale_is_not_sent_and_is_cleared()
    {
        var c = New();
        var item = new CraftedItem
        {
            Base = "R2", Rarity = "rare", Reflect = 150,
            Mods = [new() { Id = "Synth1", Section = "implicit", Values = [1], Negative = true }, new() { Id = "Resist1", Section = "explicit", Values = [20], Negative = true }],
        };
        Assert.DoesNotContain("\"id\":\"Synth1\",\"section\":\"implicit\",\"values\":[1],\"negative\"", item.Spec(c));
        c.ClearUnscaledMarks(item);
        Assert.False(item.Mods[0].Negative);
        Assert.True(item.Mods[1].Negative);
        var saved = CraftedItems.Sanitized([new() { Reflect = 150, Mods = [new() { Id = "Synth1", Section = "implicit", Negative = true }] }]);
        Assert.False(saved[0].Mods[0].Negative);
    }
}
