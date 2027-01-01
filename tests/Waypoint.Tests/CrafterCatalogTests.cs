using Waypoint;

namespace Waypoint.Tests;

public class CrafterCatalogTests
{
    // As the Gateway's crafter mode prints them, with a log line between.
    const string Lines = """
        {"type":"class","id":"Ring","name":"Rings"}
        {"type":"pool","id":0,"mods":["IncreasedLife6","IncreasedLife7","ReducedMana1"]}
        [gateway] catalogs: 3 lines that are not JSON
        {"type":"mod","id":"IncreasedLife6","name":"Robust","generation":1,"domain":1,"level":36,"families":[0],"tags":["life"],"stats":[{"id":"base_maximum_life","min":80,"max":99}]}
        {"type":"mod","id":"IncreasedLife7","name":"Virile","generation":1,"domain":1,"level":44,"families":[0],"tags":["life"],"stats":[{"id":"base_maximum_life","min":100,"max":114}]}
        {"type":"mod","id":"ReducedMana1","name":"","generation":2,"domain":1,"level":1,"families":[1],"tags":[],"stats":[{"id":"mana_+%","min":-20,"max":-10},{"id":"mana_regeneration_rate_per_minute","min":60,"max":90}]}
        {"type":"base","id":"Metadata/Items/Rings/Ring1","name":"Iron Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"qualityTypes":["Resist"]}
        {"type":"quality","id":"Resist","name":"Quality (Resistance Modifiers)","item":"Resistance Catalyst","tags":[],"raises":["prefix","suffix","explicit"]}
        {"type":"desc","stats":["base_maximum_life"],"variants":[{"when":["#"],"text":"{0:+d} to maximum Life","handlers":[]}]}
        {"type":"desc","stats":["mana_+%"],"variants":[{"when":["1|#"],"text":"{0}% increased maximum Mana","handlers":[]},{"when":["#|-1"],"text":"{0}% reduced maximum Mana","handlers":[["negate",1]]}]}
        {"type":"desc","stats":["mana_regeneration_rate_per_minute"],"variants":[{"when":["!0"],"text":"Regenerate {0} Mana per second","handlers":[["per_minute_to_per_second",1]]}]}
        {"type":"word","list":1,"key":4053401100,"text":"Dire"}
        """;

    [Fact]
    public void Client_translations_change_display_without_changing_the_crafting_catalog()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var display = CrafterLanguage.Parse(catalog, """
            {"type":"class","id":"Ring","name":"戒指"}
            {"type":"base","id":"Metadata/Items/Rings/Ring1","name":"锻铁戒指"}
            {"type":"mod","id":"IncreasedLife6","name":"丰腴的"}
            {"type":"word","list":1,"key":4053401100,"text":"灾祸"}
            {"type":"desc","stats":["base_maximum_life"],"variants":[{"when":["80|99"],"text":"{0:+d} 最大生命","handlers":[]}]}
            {"type":"desc","stats":["mana_+%","unsupported_stat"],"variants":[{"when":["#","#"],"text":"{0}%","handlers":[]}]}
            """.Split('\n'));

        var ring = Assert.Single(catalog.Bases);
        var pool = catalog.Pool(ring, "pool");
        Assert.Equal("戒指", display.ClassName(ring.Class));
        Assert.Equal("锻铁戒指", display.BaseName(ring));
        Assert.Equal("丰腴的", display.ModName(pool[0]));
        Assert.Equal("灾祸", display.WordText(Assert.Single(catalog.Words)));
        Assert.Equal(["+85 最大生命"], display.Lines(pool[0], [85]));
        Assert.Equal(["+105 to maximum Life"], display.Lines(pool[1], [105]));
        Assert.Equal(catalog.Lines(pool[2]), display.Lines(pool[2]));
        Assert.Equal("Iron Ring", ring.Name);
        Assert.Equal("Robust", pool[0].Name);
        Assert.Equal(["+85 to maximum Life"], catalog.Lines(pool[0], [85]));
        Assert.Equal("Dire", Assert.Single(catalog.Words).Text);
    }

    [Fact]
    public void A_presence_flag_stat_wraps_the_mods_other_lines()
    {
        var catalog = CrafterCatalog.Parse("""
            {"type":"mod","id":"EldritchLife1","name":"","generation":28,"domain":1,"level":75,"families":[3],"tags":[],"stats":[{"id":"base_maximum_life","min":40,"max":50},{"id":"local_influence_mod_requires_unique_monster_presence","min":1,"max":1}]}
            {"type":"mod","id":"EldritchHybrid1","name":"","generation":28,"domain":1,"level":75,"families":[4],"tags":[],"stats":[{"id":"mana_+%","min":-20,"max":-10},{"id":"base_maximum_life","min":5,"max":6},{"id":"local_influence_mod_requires_celestial_boss_presence","min":1,"max":1}]}
            {"type":"mod","id":"PlainLife1","name":"","generation":28,"domain":1,"level":75,"families":[5],"tags":[],"stats":[{"id":"base_maximum_life","min":40,"max":50}]}
            {"type":"desc","stats":["base_maximum_life"],"variants":[{"when":["#"],"text":"{0:+d} to maximum Life","handlers":[]}]}
            {"type":"desc","stats":["mana_+%"],"variants":[{"when":["1|#"],"text":"{0}% increased maximum Mana","handlers":[]},{"when":["#|-1"],"text":"{0}% reduced maximum Mana","handlers":[["negate",1]]}]}
            {"type":"desc","stats":["local_influence_mod_requires_unique_monster_presence"],"variants":[],"wrap":"While a Unique Enemy is in your Presence, {0}"}
            {"type":"desc","stats":["local_influence_mod_requires_celestial_boss_presence"],"variants":[],"wrap":"While a Pinnacle Atlas Boss is in your Presence, {0}"}
            """);

        Assert.Equal(["While a Unique Enemy is in your Presence, +(40-50) to maximum Life"], catalog.Lines(catalog.Mods["EldritchLife1"]));
        Assert.Equal(["While a Unique Enemy is in your Presence, +45 to maximum Life"], catalog.Lines(catalog.Mods["EldritchLife1"], [45, 1]));
        Assert.Equal(["While a Pinnacle Atlas Boss is in your Presence, (10-20)% reduced maximum Mana",
            "While a Pinnacle Atlas Boss is in your Presence, +(5-6) to maximum Life"], catalog.Lines(catalog.Mods["EldritchHybrid1"]));
        Assert.Equal(["+(40-50) to maximum Life"], catalog.Lines(catalog.Mods["PlainLife1"]));
        // An older Gateway sends no wrap: the flag stat is silent and the line stays as it was.
        var older = CrafterCatalog.Parse("""
            {"type":"mod","id":"EldritchLife1","name":"","generation":28,"domain":1,"level":75,"families":[3],"tags":[],"stats":[{"id":"base_maximum_life","min":40,"max":50},{"id":"local_influence_mod_requires_unique_monster_presence","min":1,"max":1}]}
            {"type":"desc","stats":["base_maximum_life"],"variants":[{"when":["#"],"text":"{0:+d} to maximum Life","handlers":[]}]}
            """);
        Assert.Equal(["+(40-50) to maximum Life"], older.Lines(older.Mods["EldritchLife1"]));
    }

    [Fact]
    public void The_bundled_item_catalog_works_without_import_and_fills_gaps_in_local_translations()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var ring = Assert.Single(catalog.Bases);
        var life = catalog.Mods["IncreasedLife6"];
        var mana = catalog.Mods["ReducedMana1"];
        string folder = Directory.CreateTempSubdirectory("waypoint-crafter-language-").FullName;
        try
        {
            var bundled = CrafterLanguage.Load(catalog, "zh-CN", folder);
            Assert.Equal("戒指", bundled.ClassName(ring.Class));
            Assert.Equal("锻铁戒指", bundled.BaseName(ring));
            Assert.Equal(["最大生命 +85"], bundled.Lines(life, [85]));
            Assert.Equal(catalog.Lines(mana), bundled.Lines(mana));

            string local = Path.Combine(folder, "localization");
            Directory.CreateDirectory(local);
            string file = Path.Combine(local, "crafter.zh-CN.jsonl");
            File.WriteAllText(file, """{"type":"class","id":"Ring","name":"本地戒指"}""");
            var imported = CrafterLanguage.Load(catalog, "zh-CN", folder);
            Assert.Equal("本地戒指", imported.ClassName(ring.Class));
            Assert.Equal(["最大生命 +85"], imported.Lines(life, [85]));

            File.AppendAllText(file, "\n{");
            var invalid = CrafterLanguage.Load(catalog, "zh-CN", folder);
            Assert.Equal("戒指", invalid.ClassName(ring.Class));
            Assert.Equal(["最大生命 +85"], invalid.Lines(life, [85]));

            var english = CrafterLanguage.Load(catalog, "en", folder);
            Assert.Equal("Rings", english.ClassName(ring.Class));
            Assert.Equal(catalog.Lines(life), english.Lines(life));

            Assert.True(CrafterLanguage.HasBundledCatalog("zh-CN"));
            Assert.False(CrafterLanguage.HasBundledCatalog("en"));
            Assert.Equal("先祖秘藏日志", bundled.ClassName("ExpeditionLogbook"));

            string importSource = Path.Combine(folder, "custom.jsonl");
            File.WriteAllText(importSource, "{\"type\":\"class\",\"id\":\"Ring\",\"name\":\"导入戒指\"}\n{\"type\":\"base\",\"id\":\"Metadata/Items/Rings/Ring1\",\"name\":\"导入锻铁戒指\"}\n");
            Assert.Equal(2, CrafterLanguage.ImportFile(importSource, "zh-CN", folder));
            var afterImport = CrafterLanguage.Load(catalog, "zh-CN", folder);
            Assert.Equal("导入戒指", afterImport.ClassName(ring.Class));
            Assert.Equal("导入锻铁戒指", afterImport.BaseName(ring));

            string badSource = Path.Combine(folder, "bad.jsonl");
            File.WriteAllText(badSource, "{\"type\":\"unknown\",\"id\":\"x\"}\n");
            Assert.Throws<InvalidDataException>(() => CrafterLanguage.ImportFile(badSource, "zh-CN", folder));
            Assert.Equal("导入戒指", CrafterLanguage.Load(catalog, "zh-CN", folder).ClassName(ring.Class));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void A_mod_reads_as_the_game_words_it_with_its_range_or_its_values()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var ring = Assert.Single(catalog.Bases);
        Assert.Equal(("Iron Ring", "Rings", 3), (ring.Name, catalog.Classes[ring.Class], catalog.Pool(ring, "pool").Count));
        var life = catalog.Mods["IncreasedLife7"];
        Assert.Equal(["+(100-114) to maximum Life"], catalog.Lines(life));
        Assert.Equal(["+105 to maximum Life"], catalog.Lines(life, [105]));
        // A negative stat takes its "reduced" variant and is negated; per-minute regeneration shows per second.
        var mana = catalog.Mods["ReducedMana1"];
        Assert.Equal(["(10-20)% reduced maximum Mana", "Regenerate (1-1.5) Mana per second"], catalog.Lines(mana));
        Assert.Equal(["15% reduced maximum Mana", "Regenerate 1.2 Mana per second"], catalog.Lines(mana, [-15, 72]));
        Assert.Equal(["Regenerate 1.2 Mana per second"], catalog.Lines(mana, [0, 72]).Where(l => l.Length > 0));
        // Tiers count down from the highest level of a group.
        Assert.Equal((1, 2), (catalog.Tier(0, life), catalog.Tier(0, catalog.Mods["IncreasedLife6"])));
        Assert.Equal(["IncreasedLife7", "IncreasedLife6"], catalog.Tiers(0, life).Select(m => m.Id));
        Assert.Equal("Dire", Assert.Single(catalog.Words).Text);
    }

    [Fact]
    public void An_item_Path_of_Building_copied_opens_with_its_modifiers_found_by_their_words()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + """{"type":"word","list":2,"key":1222507149,"text":" Abyss"}""");
        // As PoB copies an item it crafted: the prefix's Id, then lines with its tags; the mana mod's two lines go together.
        var read = ItemImport.Read("""
            Rarity: RARE
            Dire Abyss
            Iron Ring
            Crafted: true
            Prefix: {range:0}IncreasedLife7
            Suffix: None
            Item Level: 70
            Implicits: 0
            {tags:life}{prefix}+100 to maximum Life
            15% reduced maximum Mana
            Regenerate 1.2 Mana per second
            {crafted}Has no modifier in the crafter
            Corrupted
            """, catalog);
        var item = read.Item;
        Assert.Equal(("Metadata/Items/Rings/Ring1", "rare", 70, "Dire Abyss"), (item.Base, item.Rarity, item.ItemLevel, item.Label));
        Assert.Equal([4053401100u, 1222507149u], item.Name);
        Assert.Equal(["corrupted"], item.States);
        Assert.Equal(["IncreasedLife7", "ReducedMana1"], item.Mods.Select(m => m.Id));
        Assert.Equal([100], item.Mods[0].Values);
        Assert.Equal(["15% reduced maximum Mana", "Regenerate 1.2 Mana per second"], catalog.Lines(catalog.Mods["ReducedMana1"], item.Mods[1].Values));
        Assert.Equal(["{crafted}Has no modifier in the crafter"], read.Unmatched.Select(l => l.Text.Trim()));
        // A value no tier rolls is kept as it is; a unique is not read.
        Assert.Equal([130], ItemImport.Read("Rarity: MAGIC\nIron Ring\nImplicits: 0\n+130 to maximum Life", catalog).Item.Mods.Single().Values);
        Assert.Equal(0, Assert.Throws<ImportException>(() => ItemImport.Read("Doedre's Damning\nIron Ring\nImplicits: 0", catalog)).Line);
    }

    [Fact]
    public void An_item_the_game_copied_takes_the_tier_its_ranges_name()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        // The game's Ctrl+Alt+C: a header per modifier, each value with its tier's range. 500 is beyond every tier: the range
        // picks the tier, and the value stays.
        var read = ItemImport.Read("""
            Item Class: Rings
            Rarity: Rare
            Sol Hold
            Iron Ring
            --------
            Requirements:
            Level: 44
            --------
            Item Level: 84
            --------
            { Prefix Modifier "Robust" (Tier: 2) — Life }
            +500(80-99) to maximum Life
            { Suffix Modifier "" — Mana }
            15(10-20)% reduced maximum Mana
            Regenerate 1.2(1-1.5) Mana per second
            (Mana is what skills cost)
            { Suffix Modifier "of Nothing" — Attribute }
            Allocates a passive the crafter has no modifier for
            --------
            Hunter Item
            """, catalog);
        Assert.Equal(("rare", 84, "Sol Hold"), (read.Item.Rarity, read.Item.ItemLevel, read.Item.Label));
        Assert.Equal(["hunter"], read.Item.States);
        Assert.Equal(["IncreasedLife6", "ReducedMana1"], read.Item.Mods.Select(m => m.Id));
        Assert.Equal([500], read.Item.Mods[0].Values);
        Assert.Equal(["Allocates a passive the crafter has no modifier for"], read.Unmatched.Select(l => l.Text.Trim()));
        Assert.Equal(ImportStatus.Skipped, read.Lines.Single(l => l.Text.StartsWith('(')).Status);
    }

    // A cluster jewel as the Gateway's crafter mode prints it: no implicit, the enchantments a tool starts with, and what
    // they can be changed to. A theme opens its own pool, where its notables are.
    const string ClusterLines = """
        {"type":"class","id":"Jewel","name":"Jewels"}
        {"type":"pool","id":0,"mods":["AfflictionJewelSmallPassivesGrantLife_","AfflictionJewelSmallPassivesGrantLife2_"]}
        {"type":"pool","id":1,"mods":["AfflictionJewelSmallPassivesGrantLife_","AfflictionJewelSmallPassivesGrantLife2_","AfflictionNotablePrismaticHeart__"]}
        {"type":"pool","id":2,"mods":["AfflictionJewelSmallPassivesGrantLife_","AfflictionJewelSmallPassivesGrantLife2_"]}
        {"type":"mod","id":"JewelExpansionPassiveNodes","name":"","generation":3,"domain":21,"level":1,"families":[3829],"tags":[],"stats":[{"id":"local_jewel_expansion_passive_node_index","min":0,"max":0},{"id":"local_jewel_expansion_passive_node_count","min":0,"max":0}]}
        {"type":"mod","id":"JewelExpansionJewelNodesLarge1","name":"of Potential","generation":3,"domain":21,"level":1,"families":[3830],"tags":[],"stats":[{"id":"local_jewel_expansion_jewels_count","min":1,"max":1}]}
        {"type":"mod","id":"JewelExpansionJewelNodesLarge2___","name":"of Possibility","generation":3,"domain":21,"level":1,"families":[3830],"tags":[],"stats":[{"id":"local_jewel_expansion_jewels_count","min":2,"max":2}]}
        {"type":"mod","id":"AfflictionJewelSmallPassivesGrantLife_","name":"Hale","generation":1,"domain":21,"level":1,"families":[4150],"tags":["life"],"stats":[{"id":"local_affliction_jewel_small_nodes_grant_maximum_life","min":2,"max":3}]}
        {"type":"mod","id":"AfflictionJewelSmallPassivesGrantLife2_","name":"Healthy","generation":1,"domain":21,"level":1,"families":[4150],"tags":["life"],"stats":[{"id":"local_affliction_jewel_small_nodes_grant_maximum_life","min":4,"max":7}]}
        {"type":"mod","id":"AfflictionNotablePrismaticHeart__","name":"Notable","generation":1,"domain":21,"level":1,"families":[4200],"tags":[],"stats":[{"id":"local_affliction_notable_prismatic_heart","min":1,"max":1}]}
        {"type":"base","id":"Metadata/Items/Jewels/JewelPassiveTreeExpansionLarge","name":"Large Cluster Jewel","class":"Jewel","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchants":[{"id":"JewelExpansionPassiveNodes","values":[1,8],"ranges":[[1,17],[8,12]]},{"id":"JewelExpansionJewelNodesLarge2___","values":[2],"ranges":[[2,2]]},{"id":"NotInTheCatalog","values":[1],"ranges":[[1,1]]}],"cluster":{"size":2,"passives":{"mod":"JewelExpansionPassiveNodes","min":8,"max":12},"sockets":[{"count":1,"mod":"JewelExpansionJewelNodesLarge1"},{"count":2,"mod":"JewelExpansionJewelNodesLarge2___"}],"themes":[{"value":1,"name":"Axe and Sword Damage","tag":"affliction_axe_and_sword_damage","stats":[{"id":"axe_damage_+%","value":12},{"id":"sword_damage_+%","value":12}],"pool":2},{"value":13,"name":"Fire Damage","tag":"affliction_fire_damage","stats":[{"id":"fire_damage_+%","value":12}],"pool":1}]}}
        {"type":"desc","stats":["local_jewel_expansion_passive_node_index"],"variants":[{"when":["#"],"text":"{0}","handlers":[["tree_expansion_jewel_passive",1]]}]}
        {"type":"desc","stats":["local_jewel_expansion_passive_node_count"],"variants":[{"when":["1"],"text":"Adds 1 Passive Skill","handlers":[]},{"when":["#"],"text":"Adds {0} Passive Skills","handlers":[]}]}
        {"type":"desc","stats":["local_jewel_expansion_jewels_count"],"variants":[{"when":["1"],"text":"1 Added Passive Skill is a Jewel Socket","handlers":[]},{"when":["2|#"],"text":"{0} Added Passive Skills are Jewel Sockets","handlers":[]}]}
        {"type":"desc","stats":["local_affliction_jewel_small_nodes_grant_maximum_life"],"variants":[{"when":["#"],"text":"Added Small Passive Skills also grant: {0:+d} to Maximum Life","handlers":[]}]}
        {"type":"desc","stats":["local_affliction_notable_prismatic_heart"],"variants":[{"when":["#"],"text":"1 Added Passive Skill is Prismatic Heart","handlers":[]}]}
        {"type":"desc","stats":["fire_damage_+%"],"variants":[{"when":["1|#"],"text":"{0}% increased Fire Damage","handlers":[]}]}
        {"type":"desc","stats":["axe_damage_+%"],"variants":[{"when":["1|#"],"text":"Axe Attacks deal {0}% increased Damage","handlers":[]}]}
        {"type":"desc","stats":["sword_damage_+%"],"variants":[{"when":["1|#"],"text":"Sword Attacks deal {0}% increased Damage","handlers":[]}]}
        """;

    [Fact]
    public void A_cluster_jewel_starts_with_its_enchantments_and_its_theme_opens_its_notables()
    {
        var catalog = CrafterCatalog.Parse(ClusterLines);
        var large = Assert.Single(catalog.Bases);
        var cluster = large.Cluster!;
        Assert.Equal(("JewelExpansionPassiveNodes", 8, 12, 2), (cluster.Passives, cluster.Min, cluster.Max, cluster.Themes.Count));
        Assert.Equal([(1, "JewelExpansionJewelNodesLarge1"), (2, "JewelExpansionJewelNodesLarge2___")], cluster.Sockets);

        // No implicit and no pool names them: the base does, with the values of the jewel a tool starts with.
        var mods = catalog.NewMods(large);
        Assert.Equal([("JewelExpansionPassiveNodes", "enchant"), ("JewelExpansionJewelNodesLarge2___", "enchant")], mods.Select(m => (m.Id, m.Section)));
        Assert.Equal([[1, 8], [2]], mods.Select(m => m.Values));
        var passives = catalog.Mods[mods[0].Id];
        // The passive count has no range in the game's data: the base's is used.
        Assert.Equal(((1, 17), (8, 12)), (CrafterCatalog.Range(large, mods[0], passives, 0), CrafterCatalog.Range(large, mods[0], passives, 1)));

        // The mod's first value names the theme, which the game words as what the small passives grant; alone, the mod
        // has no line for it rather than a bare number.
        Assert.Equal(["Adds 8 Passive Skills"], catalog.Lines(passives, mods[0].Values));
        Assert.Equal("Axe and Sword Damage", catalog.Theme(large, mods)!.Name);
        Assert.Equal(["Adds 8 Passive Skills", "Added Small Passive Skills grant: Axe Attacks deal 12% increased Damage",
            "Added Small Passive Skills grant: Sword Attacks deal 12% increased Damage"], catalog.Lines(large, mods[0], passives));
        // A theme opens its own affixes: Fire Damage has a notable the first theme and a jewel without one do not.
        Assert.DoesNotContain(catalog.Pool(large, "pool", mods), m => m.Id == "AfflictionNotablePrismaticHeart__");
        mods[0].Values[catalog.ThemeIndex(large)] = 13;
        Assert.Equal(("Fire Damage", 1), (catalog.Theme(large, mods)!.Name, catalog.PoolId(large, "pool", mods)));
        Assert.Contains(catalog.Pool(large, "pool", mods), m => m.Id == "AfflictionNotablePrismaticHeart__");
        Assert.DoesNotContain(catalog.Pool(large, "pool"), m => m.Id == "AfflictionNotablePrismaticHeart__");
        mods[0].Values[0] = 99;
        Assert.Null(catalog.Theme(large, mods));
        Assert.Equal(0, catalog.PoolId(large, "pool", mods));
        mods[0].Values[0] = 13;
        // What /item_give is sent names each in the enchant list.
        string spec = new CraftedItem { Base = large.Id, Rarity = "normal", Mods = mods }.Spec();
        Assert.Contains("""{"id":"JewelExpansionPassiveNodes","section":"enchant","values":[13,8]}""", spec);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(spec, "\"section\":\"enchant\"").Count);

        // An item copied from the game: its count, its sockets and its theme are read from its enchantment lines, and its
        // notable is found among the theme's affixes.
        var read = ItemImport.Read("""
            Item Class: Jewels
            Rarity: Rare
            Armageddon Joy
            Large Cluster Jewel
            --------
            Item Level: 84
            --------
            Adds 10 Passive Skills (enchant)
            1 Added Passive Skill is a Jewel Socket (enchant)
            Added Small Passive Skills grant: 12% increased Fire Damage (enchant)
            Allocates something the crafter has no enchantment for (enchant)
            --------
            Added Small Passive Skills also grant: +7 to Maximum Life
            1 Added Passive Skill is Prismatic Heart
            """, catalog);
        Assert.Equal([("JewelExpansionPassiveNodes", "enchant"), ("JewelExpansionJewelNodesLarge1", "enchant"),
            ("AfflictionJewelSmallPassivesGrantLife2_", "explicit"), ("AfflictionNotablePrismaticHeart__", "explicit")], read.Item.Mods.Select(m => (m.Id, m.Section)));
        Assert.Equal([[13, 10], [1], [7], [1]], read.Item.Mods.Select(m => m.Values));
        Assert.Equal(["Allocates something the crafter has no enchantment for (enchant)"], read.Unmatched.Select(l => l.Text.Trim()));

        // A Gateway that does not list them yet: the base has none, as before.
        var ring = CrafterCatalog.Parse(Lines).Bases.Single();
        Assert.Empty(ring.Enchants);
        Assert.Null(ring.Cluster);
        Assert.Empty(CrafterCatalog.Parse(Lines).NewMods(ring));
    }

    // An amulet with a passives method (its pool 3 holds the passives' mods) and the ring's quality type; a passive is
    // "Allocates" and its name.
    const string AmuletLines = """
        {"type":"class","id":"Amulet","name":"Amulets"}
        {"type":"pool","id":3,"mods":["PassiveHash1","PassiveHash2"]}
        {"type":"pool","id":4,"mods":["IncreasedLife7"]}
        {"type":"mod","id":"PassiveHash1","name":"","generation":1,"domain":1,"level":1,"families":[5],"tags":[],"stats":[{"id":"passive_hash","min":1,"max":300000}]}
        {"type":"mod","id":"PassiveHash2","name":"","generation":1,"domain":1,"level":1,"families":[6],"tags":[],"stats":[{"id":"passive_hash","min":1,"max":300000}]}
        {"type":"passive","value":31337,"name":"Twin Terrors","oils":[],"stats":[]}
        {"type":"passive","value":4242,"name":"Iron Will","oils":[],"stats":[]}
        {"type":"base","id":"Metadata/Items/Amulets/Amulet1","name":"Iron Amulet","class":"Amulet","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":true,"implicits":[],"pool":4,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Anointment (Oils)","pool":3,"max":2,"passives":true}],"qualityTypes":["Resist"]}
        {"type":"desc","stats":["passive_hash"],"variants":[{"when":["#"],"text":"Allocates {0}","handlers":[["passive_hash",1]]}]}
        """;

    [Fact]
    public void A_Path_of_Building_enchantment_and_catalyst_are_read()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        // The catalyst's quality is kept whatever order its lines come in: "Quality: 0" after CatalystQuality does not reset it.
        var read = ItemImport.Read("""
            Rarity: MAGIC
            Iron Amulet
            Catalyst: Resistance
            CatalystQuality: 20
            Quality: 0
            Implicits: 0
            {enchant}Allocates Twin Terrors
            +107 to maximum Life
            """, catalog);
        Assert.Equal(("Resist", 20), (read.Item.QualityType, read.Item.Quality));
        Assert.Equal([("PassiveHash1", "enchant"), ("IncreasedLife7", "explicit")], read.Item.Mods.Select(m => (m.Id, m.Section)));
        Assert.Equal([[31337], [107]], read.Item.Mods.Select(m => m.Values));
        Assert.Empty(read.Unmatched);
    }

    [Fact]
    public void A_game_copy_reads_its_quality_type_and_the_values_it_raised()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        // Plain Ctrl+C: the 100 roll shows raised by 20%.
        var plain = ItemImport.Read("""
            Item Class: Rings
            Rarity: Rare
            Sol Hold
            Iron Ring
            --------
            Item Level: 84
            Quality (Resistance Modifiers): +20% (augmented)
            --------
            +120 to maximum Life
            """, catalog);
        Assert.Equal(("Resist", 20), (plain.Item.QualityType, plain.Item.Quality));
        Assert.Equal(["IncreasedLife7"], plain.Item.Mods.Select(m => m.Id));
        Assert.Equal([100], plain.Item.Mods[0].Values);
        Assert.Equal(ImportStatus.Used, plain.Lines.Single(l => l.Text.StartsWith("Quality", StringComparison.Ordinal)).Status);

        // Ctrl+Alt+C: the numbers are the roll's, before the catalyst, and keep it.
        var detailed = ItemImport.Read("""
            Item Class: Rings
            Rarity: Rare
            Sol Hold
            Iron Ring
            --------
            Item Level: 84
            Quality (Resistance Modifiers): +20% (augmented)
            --------
            { Prefix Modifier "Virile" (Tier: 1) — Life }
            +100(100-114) to maximum Life
            """, catalog);
        Assert.Equal(["IncreasedLife7"], detailed.Item.Mods.Select(m => m.Id));
        Assert.Equal([100], detailed.Item.Mods[0].Values);
        Assert.Equal(20, detailed.Item.Quality);
    }

    [Fact]
    public void A_game_copys_quality_stands_whatever_comes_before_or_after_it()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        // The quality line before the item level, and a plain "Quality: 0" after it, change nothing.
        var read = ItemImport.Read("Item Class: Rings\nRarity: Rare\nSol Hold\nIron Ring\n--------\nQuality (Resistance Modifiers): +20% (augmented)\nItem Level: 84\nQuality: 0\n--------\n+120 to maximum Life", catalog);
        Assert.Equal(("Resist", 20, 84), (read.Item.QualityType, read.Item.Quality, read.Item.ItemLevel));
        Assert.Equal([100], read.Item.Mods.Single().Values);
        // A game copy has no PoB catalyst lines: they are not read there.
        var game = ItemImport.Read("Item Class: Rings\nRarity: Rare\nSol Hold\nIron Ring\n--------\nItem Level: 84\nQuality (Resistance Modifiers): +20% (augmented)\nCatalyst: Resistance\nCatalystQuality: 5\n--------\n+120 to maximum Life", catalog);
        Assert.Equal(20, game.Item.Quality);
    }

    [Fact]
    public void An_import_without_an_item_level_keeps_the_default_and_a_repeated_passive_is_not_read()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        var none = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nImplicits: 0\n{enchant}Allocates Twin Terrors\n+107 to maximum Life", catalog);
        Assert.Equal(new CraftedItem().ItemLevel, none.Item.ItemLevel);
        Assert.Equal(["PassiveHash1"], none.Item.Mods.Where(m => m.Section == "enchant").Select(m => m.Id));
        // The amulet's passives method takes two: a third "Allocates" line is not read, and a repeated passive is not doubled.
        var many = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nImplicits: 0\n{enchant}Allocates Twin Terrors\n{enchant}Allocates Twin Terrors\n{enchant}Allocates Twin Terrors\n+107 to maximum Life", catalog);
        Assert.Single(many.Item.Mods, m => m.Section == "enchant");
        Assert.Equal(2, many.Unmatched.Count);
    }

    [Fact]
    public void A_passive_past_the_max_or_the_pool_a_repeat_and_an_unknown_one_each_say_why_they_are_not_read()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines + "\n"
            + """{"type":"passive","value":777,"name":"Third One","oils":[],"stats":[]}""");
        var read = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nImplicits: 0\n{enchant}Allocates Twin Terrors\n{enchant}Allocates Twin Terrors\n"
            + "{enchant}Allocates Iron Will\n{enchant}Allocates Third One\n{enchant}Allocates Nobody\n+107 to maximum Life", catalog);
        Assert.Equal(["PassiveHash1", "PassiveHash2"], read.Item.Mods.Where(m => m.Section == "enchant").Select(m => m.Id));
        string Note(string text) => read.Lines.Single(l => l.Text.Contains(text, StringComparison.Ordinal)).Note;
        Assert.Equal(["The item already has this enchantment"], read.Unmatched.Where(l => l.Text.Contains("Twin", StringComparison.Ordinal)).Select(l => l.Note));
        Assert.Equal("The item cannot have more enchantments", Note("Third One"));
        Assert.Equal("This Gateway has no passive Nobody", Note("Nobody"));
    }

    [Fact]
    public void A_method_with_a_pool_smaller_than_its_max_and_one_with_no_pool_cap_what_an_import_reads()
    {
        string bases = """
            {"type":"base","id":"Metadata/Items/Flasks/Flask5","name":"Ghost Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Ghost","pool":99,"max":3,"passives":true}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + Odd + "\n" + bases);
        // "One" (pool of one mod, max 9) takes one passive; the second is not read and says why.
        var odd = ItemImport.Read("Rarity: MAGIC\nOdd Flask\nImplicits: 0\n{enchant}Allocates Twin Terrors\n{enchant}Allocates Fast Lane", catalog);
        Assert.Equal([("IncreasedLife6", 6)], odd.Item.Mods.Where(m => m.Section == "enchant").Select(m => (m.Id, m.Values[0])));
        Assert.Equal("The item cannot have more enchantments", odd.Unmatched.Single().Note);
        // A passives method with no pool is not offered, so its flask reads no passive and does not fail.
        var ghost = ItemImport.Read("Rarity: MAGIC\nGhost Flask\nImplicits: 0\n{enchant}Allocates Twin Terrors", catalog);
        Assert.DoesNotContain(ghost.Item.Mods, m => m.Section == "enchant");
        Assert.Single(ghost.Unmatched);
    }

    [Fact]
    public void A_passives_pool_that_lists_a_mod_twice_gives_each_imported_passive_its_own_mod()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines.Replace("\"PassiveHash1\",\"PassiveHash2\"", "\"PassiveHash1\",\"PassiveHash1\",\"PassiveHash2\""));
        var read = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nImplicits: 0\n{enchant}Allocates Twin Terrors\n{enchant}Allocates Iron Will\n+107 to maximum Life", catalog);
        Assert.Equal(["PassiveHash1", "PassiveHash2"], read.Item.Mods.Where(m => m.Section == "enchant").Select(m => m.Id));
    }

    [Fact]
    public void A_line_no_method_with_room_words_is_not_blamed_on_a_method_with_none()
    {
        string bases = """
            {"type":"base","id":"Metadata/Items/Flasks/Flask7","name":"Zero Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Zero","pool":5,"max":0}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + bases);
        var read = ItemImport.Read("Rarity: MAGIC\nZero Flask\nImplicits: 0\n{enchant}+85 to maximum Life", catalog);
        Assert.DoesNotContain(read.Item.Mods, m => m.Section == "enchant");
        Assert.DoesNotContain(read.Lines, l => l.Note == "An item has the enchantments of one method only");
        // The method that words the line has room for none, so that is the reason given.
        Assert.Contains(read.Lines, l => l.Status == ImportStatus.Unmatched && l.Note == "The item cannot have more enchantments");
    }

    [Fact]
    public void A_CatalystQuality_that_is_not_a_whole_number_keeps_the_quality_and_is_skipped()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        foreach (string bad in new[] { "abc", "15.5", "" })
        {
            var read = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalyst: Resistance\nCatalystQuality: 15\nCatalystQuality: " + bad + "\nImplicits: 0\n+107 to maximum Life", catalog);
            Assert.Equal(15, read.Item.Quality);
            Assert.Equal(ImportStatus.Skipped, read.Lines.Last(l => l.Text.StartsWith("CatalystQuality", StringComparison.Ordinal)).Status);
            Assert.Equal(ImportStatus.Used, read.Lines.First(l => l.Text.StartsWith("CatalystQuality", StringComparison.Ordinal)).Status);
        }
        var alone = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalyst: Resistance\nCatalystQuality: abc\nImplicits: 0\n+107 to maximum Life", catalog);
        Assert.Equal(20, alone.Item.Quality);
    }

    [Fact]
    public void The_method_an_import_picks_is_judged_by_the_kinds_it_takes_not_by_repeated_lines()
    {
        string bases = """
            {"type":"pool","id":11,"mods":["IncreasedLife7","GrantedPassive"]}
            {"type":"base","id":"Metadata/Items/Flasks/Flask6","name":"Twin Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"First","pool":11,"max":2},{"name":"Second","pool":6,"max":2}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + bases);
        // First words the Life line twice (one kind) and nothing else; Second words Life once and the mana lines: it takes more.
        var read = ItemImport.Read("Rarity: MAGIC\nTwin Flask\nImplicits: 0\n{enchant}+105 to maximum Life\n{enchant}+105 to maximum Life\n"
            + "{enchant}15% reduced maximum Mana\n{enchant}Regenerate 1.5 Mana per second", catalog);
        Assert.Equal(["IncreasedLife7", "ReducedMana1"], read.Item.Mods.Where(m => m.Section == "enchant").Select(m => m.Id).Order());
    }

    [Fact]
    public void A_second_CatalystQuality_line_replaces_the_first_and_a_number_too_big_for_an_int_is_the_limit_not_zero()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        var twice = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalyst: Resistance\nCatalystQuality: 12\nCatalystQuality: 15\nImplicits: 0\n+107 to maximum Life", catalog);
        Assert.Equal(15, twice.Item.Quality);
        var first = twice.Lines.First(l => l.Text.StartsWith("CatalystQuality", StringComparison.Ordinal));
        Assert.Equal(ImportStatus.Skipped, first.Status);
        Assert.Equal(ImportStatus.Used, twice.Lines.Last(l => l.Text.StartsWith("CatalystQuality", StringComparison.Ordinal)).Status);
        Assert.Equal("Quality 15", twice.Lines.Single(l => l.Text == "Catalyst: Resistance").Note);
        // The value may wait before its catalyst line: a later CatalystQuality still replaces it.
        var early = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalystQuality: 10\nCatalyst: Resistance\nCatalystQuality: 15\nImplicits: 0\n+107 to maximum Life", catalog);
        Assert.Equal(15, early.Item.Quality);
        Assert.Equal(ImportStatus.Skipped, early.Lines.First(l => l.Text.StartsWith("CatalystQuality", StringComparison.Ordinal)).Status);
        Assert.Equal(ImportStatus.Used, early.Lines.Last(l => l.Text.StartsWith("CatalystQuality", StringComparison.Ordinal)).Status);
        var huge = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalyst: Resistance\nCatalystQuality: 99999999999\nImplicits: 0\n+107 to maximum Life", catalog);
        Assert.Equal(30, huge.Item.Quality);
        var negative = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalyst: Resistance\nCatalystQuality: -99999999999\nImplicits: 0\n+107 to maximum Life", catalog);
        Assert.Equal(0, negative.Item.Quality);
    }

    [Fact]
    public void Quality_raising_values_near_the_int_limit_clamps_instead_of_overflowing()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        var life = catalog.Mods["IncreasedLife7"];
        Assert.Equal([int.MaxValue], CrafterCatalog.RaisedValues([int.MaxValue], life, 30));
        Assert.Equal([int.MinValue], CrafterCatalog.RaisedValues([int.MinValue], life, 30));
        Assert.Equal([int.MaxValue - 1], CrafterCatalog.RaisedValues([int.MaxValue - 1], life, 0));
    }

    [Fact]
    public void An_import_takes_an_enchantment_of_a_kind_once_and_says_when_another_method_words_a_line()
    {
        string bases = """
            {"type":"base","id":"Metadata/Items/Flasks/Flask3","name":"Triple Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Single","pool":5},{"name":"Triple","pool":6,"max":3}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + bases);
        var twice = ItemImport.Read("Rarity: MAGIC\nTriple Flask\nImplicits: 0\n{enchant}+105 to maximum Life\n{enchant}+105 to maximum Life", catalog);
        Assert.Equal(["IncreasedLife7"], twice.Item.Mods.Where(m => m.Section == "enchant").Select(m => m.Id));
        Assert.Equal("The item already has this enchantment", twice.Unmatched.Single().Note);
        // Instilling Orb takes +90 (a repeat of it too, outside its range); the mana lines are of Enkindling Orb, not unworded.
        var mixed = ItemImport.Read("Rarity: MAGIC\nDiamond Flask\nImplicits: 0\n{enchant}+90 to maximum Life\n{enchant}15% reduced maximum Mana\n{enchant}Regenerate 1.5 Mana per second", catalog);
        Assert.Equal(["IncreasedLife6"], mixed.Item.Mods.Where(m => m.Section == "enchant").Select(m => m.Id));
        Assert.Equal(["An item has the enchantments of one method only", "An item has the enchantments of one method only"], mixed.Unmatched.Select(l => l.Note));
        // A line no method words is still unworded.
        var none = ItemImport.Read("Rarity: MAGIC\nTriple Flask\nImplicits: 0\n{enchant}+105 to maximum Life\n{enchant}Nothing like it", catalog);
        Assert.Equal("No modifier is worded like this", none.Unmatched.Single().Note);
    }

    [Fact]
    public void A_game_copys_quality_line_replaces_an_earlier_plain_one_and_a_second_catalyst_changes_nothing()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        var game = ItemImport.Read("Item Class: Rings\nRarity: Rare\nSol Hold\nIron Ring\n--------\nQuality: +10%\nQuality (Resistance Modifiers): +20% (augmented)\nItem Level: 84\n--------\n+120 to maximum Life", catalog);
        Assert.Equal(("Resist", 20), (game.Item.QualityType, game.Item.Quality));
        Assert.Equal(ImportStatus.Skipped, game.Lines.Single(l => l.Text == "Quality: +10%").Status);
        // PoB: the first catalyst stands; the second line is skipped, and the first line's note follows a later CatalystQuality.
        var both = CrafterCatalog.Parse(Lines + "\n" + AmuletLines.Replace("\"qualityTypes\":[\"Resist\"]", "\"qualityTypes\":[\"Resist\",\"Turb\"]") + "\n"
            + """{"type":"quality","id":"Turb","name":"Quality (Elemental Damage Modifiers)","item":"Turbulent Catalyst","tags":[],"raises":["prefix"]}""");
        var pob = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalyst: Resistance\nCatalyst: Turbulent\nCatalystQuality: 12\nImplicits: 0\n+107 to maximum Life", both);
        Assert.Equal(("Resist", 12), (pob.Item.QualityType, pob.Item.Quality));
        Assert.Equal(ImportStatus.Skipped, pob.Lines.Single(l => l.Text == "Catalyst: Turbulent").Status);
        Assert.Equal("Quality 12", pob.Lines.Single(l => l.Text == "Catalyst: Resistance").Note);
    }

    [Fact]
    public void A_game_copy_reads_enchantments_and_leaves_out_the_ones_nothing_words()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        var read = ItemImport.Read("""
            Item Class: Amulets
            Rarity: Magic
            Iron Amulet
            --------
            Item Level: 84
            --------
            Allocates Twin Terrors (enchant)
            +107 to maximum Life (enchant)
            Allocates Nothing Here (enchant)
            """, catalog);
        // An enchantment line no method of the base words stays unmatched (it is never read as an explicit's or an implicit's mod),
        // and an item has the enchantments of one method.
        Assert.Equal([("PassiveHash1", "enchant")], read.Item.Mods.Select(m => (m.Id, m.Section)));
        Assert.Equal([[31337]], read.Item.Mods.Select(m => m.Values));
        Assert.Equal(["+107 to maximum Life (enchant)", "Allocates Nothing Here (enchant)"], read.Unmatched.Select(l => l.Text.Trim()));
    }

    [Fact]
    public void Passives_are_taken_up_to_the_methods_max_once_each_and_only_for_a_base_with_the_method()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        // The amulet's method has max 2: a repeat of a passive does not count, a third passive is left over.
        var amulet = ItemImport.Read("""
            Item Class: Amulets
            Rarity: Magic
            Iron Amulet
            --------
            Item Level: 84
            --------
            Allocates Twin Terrors (enchant)
            Allocates Twin Terrors (enchant)
            Allocates Iron Will (enchant)
            """, catalog);
        Assert.Equal([31337, 4242], amulet.Item.Mods.Select(m => m.Values[0]));
        Assert.Single(amulet.Unmatched);
        // A ring has no passives method: an amulet's does not apply to it.
        var ring = ItemImport.Read("""
            Item Class: Rings
            Rarity: Magic
            Iron Ring
            --------
            Item Level: 84
            --------
            Allocates Twin Terrors (enchant)
            """, catalog);
        Assert.DoesNotContain(ring.Item.Mods, m => m.Section == "enchant");
        Assert.Single(ring.Unmatched);
    }

    [Fact]
    public void A_catalyst_line_after_its_quality_line_takes_the_quality_in_any_order()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        foreach (string order in new[] { "Catalyst: Resistance\nCatalystQuality: 15", "CatalystQuality: 15\nCatalyst: Resistance" })
        {
            var read = ItemImport.Read($"""
                Rarity: MAGIC
                Iron Amulet
                {order}
                Implicits: 0
                +107 to maximum Life
                """, catalog);
            Assert.Equal(("Resist", 15), (read.Item.QualityType, read.Item.Quality));
            Assert.Empty(read.Unmatched);
        }
        // Without a CatalystQuality line a catalyst is 20; a lone CatalystQuality (no catalyst) is left out.
        Assert.Equal(20, ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalyst: Resistance\nImplicits: 0\n+107 to maximum Life", catalog).Item.Quality);
        var lone = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalystQuality: 15\nImplicits: 0\n+107 to maximum Life", catalog);
        Assert.Equal((null, 0), (lone.Item.QualityType, lone.Item.Quality));
    }

    [Fact]
    public void A_unique_catalog_line_keeps_its_Foulborn_replacement_options()
    {
        const string lines = """
            {"type":"unique","name":"Test Unique","base":"Metadata/Items/Amulets/Amulet1","class":"Amulet","itemLevel":1,"states":[],"fractured":0,"volatile":true,"mods":[{"id":"Original","section":"explicit","values":[15],"ranges":[[10,20]],"foulborn":[{"id":"Foulborn","values":[40],"ranges":[[30,40]]}]}]}
            {"type":"unique","name":"Old Unique","base":"Metadata/Items/Amulets/Amulet1","class":"Amulet","itemLevel":1,"states":[],"fractured":0,"volatile":true,"mods":[{"id":"Original","section":"explicit","values":[15],"ranges":[[10,20]]}]}
            """;

        var catalog = CrafterCatalog.Parse(lines);
        var replacement = Assert.Single(Assert.Single(catalog.Uniques[0].Mods).Foulborn!);
        Assert.Equal("Foulborn", replacement.Id);
        Assert.Equal([40], replacement.Values);
        Assert.Equal([(30, 40)], replacement.Ranges);
        Assert.Empty(Assert.Single(catalog.Uniques[1].Mods).Foulborn ?? []);
    }

    [Fact]
    public void A_unique_catalog_line_keeps_its_random_roll_pools_and_drawn_mods()
    {
        const string lines = """
            {"type":"unique","name":"Random Unique","base":"B","class":"Amulet","itemLevel":1,"states":[],"fractured":0,"volatile":true,"rolls":[{"distinct":"family","options":[{"id":"ModA","values":[12],"ranges":[[10,15]],"weight":0.25,"label":"Elemental Overload"},{"id":"ModB","values":[1],"ranges":[[1,2]]}]}],"mods":[{"id":"ModA","section":"explicit","values":[12],"ranges":[[10,15]],"roll":0},{"id":"Fixed","section":"implicit","values":[3],"ranges":[[3,3]]}]}
            {"type":"unique","name":"Old Random Unique","base":"B","class":"Amulet","itemLevel":1,"states":[],"fractured":0,"volatile":true,"mods":[{"id":"Fixed","section":"explicit","values":[3],"ranges":[[3,3]]}]}
            """;

        var catalog = CrafterCatalog.Parse(lines);
        var unique = catalog.Uniques[0];
        var pool = Assert.Single(unique.Rolls!);
        Assert.Equal("family", pool.Distinct);
        Assert.Equal(2, pool.Options.Count);
        var first = pool.Options[0];
        Assert.Equal(("ModA", 0.25, "Elemental Overload"), (first.Id, first.Weight, first.Label));
        Assert.Equal([12], first.Values);
        Assert.Equal([(10, 15)], first.Ranges);
        var second = pool.Options[1];
        Assert.Equal(("ModB", 1.0, (string?)null), (second.Id, second.Weight, second.Label));
        Assert.Equal([1], second.Values);
        Assert.Equal([(1, 2)], second.Ranges);
        Assert.Equal(0, unique.Mods[0].Roll);
        Assert.Null(unique.Mods[1].Roll);
        var old = catalog.Uniques[1];
        Assert.Null(old.Rolls);
        Assert.Null(old.Mods[0].Roll);
    }

    [Fact]
    public void A_catalog_with_crafting_sources_keeps_them_and_marks_legacy_mods()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + """
            {"type":"source","id":"beastcraft","name":"Beastcrafted"}
            {"type":"source","id":"beastcraft","name":"Duplicate"}
            {"type":"source","id":"","name":"Missing id"}
            {"type":"source","id":"incursion","name":""}
            {"type":"mod","id":"EssenceMod","name":"Essenced","generation":1,"domain":1,"level":1,"families":[0],"tags":[],"sources":["beastcraft","incursion"],"legacy":false,"stats":[{"id":"base_maximum_life","min":1,"max":2}]}
            {"type":"mod","id":"LegacyMod","name":"Old","generation":2,"domain":1,"level":1,"families":[1],"tags":[],"sources":null,"legacy":true,"stats":[{"id":"mana_+%","min":-1,"max":-1}]}
            {"type":"mod","id":"EnchantMod","name":"Enchanted","generation":10,"domain":1,"level":1,"families":[2],"tags":[],"stats":[{"id":"base_maximum_life","min":1,"max":1}]}
            {"type":"mod","id":"ImplicitMod","name":"Implicit","generation":3,"domain":1,"level":1,"families":[3],"tags":[],"stats":[{"id":"base_maximum_life","min":1,"max":1}]}
            """);

        Assert.Equal([("beastcraft", "Beastcrafted"), ("incursion", "incursion")],
            catalog.Sources.Select(s => (s.Id, s.Name)));
        Assert.Equal(["beastcraft", "incursion"], catalog.Mods["EssenceMod"].Sources);
        Assert.False(catalog.Mods["EssenceMod"].Legacy);
        Assert.Null(catalog.Mods["LegacyMod"].Sources);
        Assert.True(catalog.Mods["LegacyMod"].Legacy);
        Assert.Equal("explicit", catalog.Mods["EssenceMod"].DefaultSection);
        Assert.Equal("explicit", catalog.Mods["LegacyMod"].DefaultSection);
        Assert.Equal("enchant", catalog.Mods["EnchantMod"].DefaultSection);
        Assert.Equal("implicit", catalog.Mods["ImplicitMod"].DefaultSection);

        // A Gateway from before crafting sources: the additive fields are simply absent.
        var older = CrafterCatalog.Parse(Lines);
        Assert.Empty(older.Sources);
        Assert.Null(older.Mods["IncreasedLife6"].Sources);
        Assert.False(older.Mods["IncreasedLife6"].Legacy);
        Assert.Equal("explicit", older.Mods["IncreasedLife6"].DefaultSection);
    }

    [Fact]
    public void A_quality_line_and_a_bases_quality_types_are_read()
    {
        const string lines = """
            {"type":"quality","id":"JewelleryElementalQuality","name":"Quality (Elemental Damage Modifiers)","item":"Turbulent Catalyst","tags":["elemental_damage"],"raises":["implicit","prefix","suffix","explicit"]}
            {"type":"base","id":"Metadata/Items/Rings/Ring1","name":"Iron Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"qualityTypes":["JewelleryElementalQuality","Unknown"]}
            """;

        var catalog = CrafterCatalog.Parse(lines);
        var quality = catalog.Qualities["JewelleryElementalQuality"];
        Assert.Equal("Turbulent Catalyst", quality.Item);
        Assert.Equal(["elemental_damage"], quality.Tags);
        Assert.Equal(["implicit", "prefix", "suffix", "explicit"], quality.Raises);
        Assert.Equal(["JewelleryElementalQuality", "Unknown"], catalog.Bases[0].QualityTypes);
        Assert.Equal([quality], catalog.QualitiesOf(catalog.Bases[0]));
    }

    [Fact]
    public void A_quality_type_raises_only_the_mods_it_names_and_truncates_toward_zero()
    {
        var quality = new CraftQuality("Elemental", "Quality (Elemental Damage Modifiers)", "Turbulent Catalyst", ["elemental_damage"], ["prefix", "implicit"]);
        var fire = new CraftMod("Fire1", "", 1, 1, 1, [0], ["elemental_damage"], [new CraftStat("fire", 10, 20)]);
        var prefix = new CraftedMod { Id = "Fire1", Section = "explicit", Values = [15] };
        Assert.Equal([19], CrafterCatalog.Raised(prefix, fire, quality, 30).Values);

        var suffix = new CraftMod("Fire2", "", 2, 1, 1, [0], ["elemental_damage"], [new CraftStat("fire", 10, 20)]);
        var suffixMod = new CraftedMod { Id = "Fire2", Section = "explicit", Values = [15] };
        Assert.Same(suffixMod, CrafterCatalog.Raised(suffixMod, suffix, quality, 30));

        var mana = new CraftMod("Mana1", "", 1, 1, 1, [0], ["mana"], [new CraftStat("mana", 10, 20)]);
        Assert.Same(prefix, CrafterCatalog.Raised(prefix, mana, quality, 30));

        var unscalable = new CraftMod("Fire3", "", 1, 1, 1, [0], ["elemental_damage"], [new CraftStat("fire", 10, 20)], Unscalable: true);
        Assert.Same(prefix, CrafterCatalog.Raised(prefix, unscalable, quality, 30));
        Assert.Same(prefix, CrafterCatalog.Raised(prefix, fire, null, 30));
        Assert.Same(prefix, CrafterCatalog.Raised(prefix, fire, quality, 0));

        // -15 times 1.3 is -19.5: toward zero, -19.
        var cold = new CraftMod("Cold1", "", 3, 1, 1, [0], ["elemental_damage"], [new CraftStat("cold", -20, -10)]);
        var rolled = new CraftedMod { Id = "Cold1", Section = "implicit", Values = [-15] };
        Assert.Equal([-19], CrafterCatalog.Raised(rolled, cold, quality, 30).Values);
    }

    [Fact]
    public void A_quality_type_is_in_the_spec_only_with_an_ordinary_quality_above_zero()
    {
        var item = new CraftedItem { Base = "B", Rarity = "normal", QualityType = "JewelleryElementalQuality", Quality = 20 };
        Assert.Contains("\"qualityType\":\"JewelleryElementalQuality\"", item.Spec());
        item.Quality = 0;
        Assert.DoesNotContain("qualityType", item.Spec());
    }

    // Flask enchanting: two single methods, an Anointment (Oils) method of passives (max 4); and uniques that override or keep the base's list.
    const string Enchanters = """
        {"type":"pool","id":5,"mods":["IncreasedLife6"]}
        {"type":"pool","id":6,"mods":["ReducedMana1","IncreasedLife7"]}
        {"type":"pool","id":7,"mods":["GrantedPassive","GrantedPassive2","GrantedPassive3","GrantedPassive4","GrantedPassive5"]}
        {"type":"mod","id":"GrantedPassive","name":"","generation":8,"domain":1,"level":1,"families":[],"tags":[],"stats":[{"id":"mod_granted_passive_hash","min":1,"max":1}]}
        {"type":"mod","id":"GrantedPassive2","name":"","generation":8,"domain":1,"level":1,"families":[],"tags":[],"stats":[{"id":"mod_granted_passive_hash_2","min":1,"max":1}]}
        {"type":"mod","id":"GrantedPassive3","name":"","generation":8,"domain":1,"level":1,"families":[],"tags":[],"stats":[{"id":"mod_granted_passive_hash_3","min":1,"max":1}]}
        {"type":"mod","id":"GrantedPassive4","name":"","generation":8,"domain":1,"level":1,"families":[],"tags":[],"stats":[{"id":"mod_granted_passive_hash_4","min":1,"max":1}]}
        {"type":"mod","id":"GrantedPassive5","name":"","generation":8,"domain":1,"level":1,"families":[],"tags":[],"stats":[{"id":"mod_granted_passive_hash_5","min":1,"max":1}]}
        {"type":"desc","stats":["mod_granted_passive_hash"],"variants":[{"when":["#"],"text":"Allocates {0}","handlers":[["passive_hash",1]]}]}
        {"type":"desc","stats":["mod_granted_passive_hash_2"],"variants":[{"when":["#"],"text":"Allocates {0}","handlers":[["passive_hash",1]]}]}
        {"type":"desc","stats":["mod_granted_passive_hash_3"],"variants":[{"when":["#"],"text":"Allocates {0}","handlers":[["passive_hash",1]]}]}
        {"type":"desc","stats":["mod_granted_passive_hash_4"],"variants":[{"when":["#"],"text":"Allocates {0}","handlers":[["passive_hash",1]]}]}
        {"type":"desc","stats":["mod_granted_passive_hash_5"],"variants":[{"when":["#"],"text":"Allocates {0}","handlers":[["passive_hash",1]]}]}
        {"type":"desc","stats":["fire_stat"],"variants":[{"when":["#"],"text":"{0}% increased Fire Damage","handlers":[]}]}
        {"type":"passive","value":6,"name":"Twin Terrors","oils":["Clear","Azure","Black"],"stats":[{"id":"fire_stat","value":12}]}
        {"type":"passive","value":7,"name":"Fast Lane","oils":["Clear"],"stats":[{"id":"fire_stat","value":5}]}
        {"type":"base","id":"Metadata/Items/Flasks/Flask1","name":"Diamond Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Instilling Orb","pool":5},{"name":"Enkindling Orb","pool":6},{"name":"Anointment (Oils)","pool":7,"max":4,"passives":true}]}
        {"type":"unique","name":"Cowl","base":"Metadata/Items/Flasks/Flask1","class":"Ring","itemLevel":1,"fractured":0,"mods":[],"enchanting":[{"name":"Anointment (Oils)","pool":6,"max":2}]}
        {"type":"unique","name":"Plain","base":"Metadata/Items/Flasks/Flask1","class":"Ring","itemLevel":1,"fractured":0,"mods":[],"enchanting":[]}
        {"type":"unique","name":"Bare","base":"Metadata/Items/Flasks/Flask1","class":"Ring","itemLevel":1,"fractured":0,"mods":[]}
        """;

    static CrafterCatalog Enchanted() => CrafterCatalog.Parse(Lines + "\n" + Enchanters);

    static CraftedMod Enchant(string id, params int[] values) => new() { Id = id, Section = "enchant", Values = [.. values] };

    [Fact]
    public void A_base_with_enchanting_methods_lists_their_outcomes_in_order()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        Assert.Equal([new CraftEnchanting("Instilling Orb", 5), new CraftEnchanting("Enkindling Orb", 6), new CraftEnchanting("Anointment (Oils)", 7, 4, true)],
            flask.Enchanting);
        Assert.Equal([("Instilling Orb", "IncreasedLife6"), ("Enkindling Orb", "ReducedMana1"), ("Enkindling Orb", "IncreasedLife7"),
            ("Anointment (Oils)", "GrantedPassive"), ("Anointment (Oils)", "GrantedPassive2"), ("Anointment (Oils)", "GrantedPassive3"), ("Anointment (Oils)", "GrantedPassive4"), ("Anointment (Oils)", "GrantedPassive5")],
            catalog.Enchantings(flask).SelectMany(e => catalog.Pools[e.Pool].Select(m => (e.Name, m.Id))));
        Assert.Empty(catalog.Enchantings(catalog.Bases.Single(b => b.Id == "Metadata/Items/Rings/Ring1")));
        Assert.Empty(catalog.Enchantings(null));
    }

    [Fact]
    public void A_quality_line_before_the_catalyst_is_replaced_and_a_second_catalyst_line_changes_nothing()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + AmuletLines);
        var before = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nQuality: 5\nCatalyst: Resistance\nCatalystQuality: 15\nImplicits: 0\n+107 to maximum Life", catalog);
        Assert.Equal(("Resist", 15), (before.Item.QualityType, before.Item.Quality));
        Assert.Equal(ImportStatus.Skipped, before.Lines.Single(l => l.Text == "Quality: 5").Status);
        // The CatalystQuality that waited is used once: a second Catalyst line does not apply it again.
        var twice = ItemImport.Read("Rarity: MAGIC\nIron Amulet\nCatalystQuality: 15\nCatalyst: Resistance\nCatalyst: Resistance\nImplicits: 0\n+107 to maximum Life", catalog);
        Assert.Equal(15, twice.Item.Quality);
    }

    [Fact]
    public void A_unique_whose_enchanting_is_not_a_list_has_no_methods_and_does_not_take_the_bases()
    {
        var flask = "{\"type\":\"unique\",\"name\":\"Odd\",\"base\":\"Metadata/Items/Flasks/Flask1\",\"class\":\"Flask\",\"itemLevel\":1,\"fractured\":0,\"mods\":[],\"enchanting\":\"x\"}";
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + flask);
        var b = catalog.Bases.Single(x => x.Id == "Metadata/Items/Flasks/Flask1");
        Assert.NotEmpty(catalog.Enchantings(b));
        Assert.Empty(catalog.Enchantings(b, catalog.Uniques.Single(u => u.Name == "Odd")));
    }

    [Fact]
    public void Enchantment_lines_of_two_methods_or_past_a_methods_max_keep_one_method_and_its_max()
    {
        var catalog = Enchanted();
        var read = ItemImport.Read("""
            Rarity: MAGIC
            Diamond Flask
            Implicits: 0
            {enchant}+90 to maximum Life
            {enchant}+105 to maximum Life
            """, catalog);
        // Robust is of Instilling Orb, Virile of Enkindling Orb: the first line's method is kept, the other line is not read.
        Assert.Equal([("IncreasedLife6", "enchant")], read.Item.Mods.Select(m => (m.Id, m.Section)));
        Assert.Single(read.Unmatched);
        // A passive item's other enchantment lines are not read beside its passives.
        var beside = ItemImport.Read("""
            Rarity: MAGIC
            Diamond Flask
            Implicits: 0
            {enchant}Allocates Twin Terrors
            {enchant}Allocates 999 (enchant)
            """, catalog);
        Assert.Equal([("GrantedPassive", "enchant")], beside.Item.Mods.Select(m => (m.Id, m.Section)));
        Assert.Single(beside.Unmatched);
    }

    [Fact]
    public void A_unique_with_its_own_enchanting_methods_replaces_the_bases_and_one_with_none_has_none()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var unique = (string name) => catalog.Uniques.Single(u => u.Name == name);
        Assert.Equal([new CraftEnchanting("Anointment (Oils)", 6, 2)], catalog.Enchantings(flask, unique("Cowl")));
        Assert.Empty(catalog.Enchantings(flask, unique("Plain")));
        Assert.Equal(catalog.Enchantings(flask).Count, catalog.Enchantings(flask, unique("Bare")).Count);
    }

    [Fact]
    public void A_passive_reads_as_its_name_and_its_stats_are_worded_through_the_descriptions()
    {
        var catalog = Enchanted();
        var passive = catalog.Passives[6];
        Assert.Equal("Twin Terrors", passive.Name);
        Assert.Equal(["Clear", "Azure", "Black"], passive.Oils);
        Assert.Equal(["12% increased Fire Damage"], catalog.PassiveLines(passive));
        Assert.Equal(["Allocates Twin Terrors"], catalog.Lines(catalog.Mods["GrantedPassive"], [6]));
        Assert.Equal(["Allocates 99"], catalog.Lines(catalog.Mods["GrantedPassive"], [99]));
    }

    [Fact]
    public void Malformed_enchanting_and_passive_rows_do_not_stop_the_catalog_and_the_first_duplicate_passive_stands()
    {
        string bad = """
            {"type":"passive","value":6,"name":"Duplicate","oils":["Black"],"stats":[]}
            {"type":"passive","value":8,"name":"No stats","oils":["Clear",null,"Azure"]}
            {"type":"passive","value":9,"name":"Stats not a list","oils":[],"stats":5}
            {"type":"base","id":"Metadata/Items/Flasks/Flask2","name":"Odd Flask","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":5}
            {"type":"unique","name":"Odd","base":"Metadata/Items/Flasks/Flask2","class":"Ring","itemLevel":1,"fractured":0,"mods":[],"enchanting":"x"}
            {"type":"unique","name":"Odder","base":"Metadata/Items/Flasks/Flask2","class":"Ring","itemLevel":1,"fractured":0,"mods":[],"enchanting":[null,{"name":"Oils","pool":7}]}
            {"type":"unique","name":"Null","base":"Metadata/Items/Flasks/Flask1","class":"Flask","itemLevel":1,"fractured":0,"mods":[],"enchanting":null}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + bad);
        Assert.Equal("Twin Terrors", catalog.Passives[6].Name);
        Assert.Equal(["Clear", "Azure"], catalog.Passives[8].Oils);
        Assert.Empty(catalog.Passives[8].Stats);
        Assert.Empty(catalog.Passives[9].Stats);
        var odd = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask2");
        Assert.Empty(catalog.Enchantings(odd, catalog.Uniques.Single(u => u.Name == "Odd")));
        Assert.Equal([new CraftEnchanting("Oils", 7)], catalog.Enchantings(odd, catalog.Uniques.Single(u => u.Name == "Odder")));
        // A null is no list at all: the unique keeps its base's methods.
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        Assert.Equal(catalog.Enchantings(flask), catalog.Enchantings(flask, catalog.Uniques.Single(u => u.Name == "Null")));
    }

    [Fact]
    public void A_method_with_max_one_replaces_the_other_methods_enchantment_and_the_oldest_of_its_own()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var (instilling, enkindling) = (catalog.Enchantings(flask)[0], catalog.Enchantings(flask)[1]);
        var mods = new List<CraftedMod> { new() { Id = "IncreasedLife6", Section = "explicit", Values = [90] } };
        catalog.AddEnchantment(mods, instilling, Enchant("IncreasedLife6", 1));
        Assert.Equal(["IncreasedLife6", "IncreasedLife6"], mods.Select(m => m.Id));
        catalog.AddEnchantment(mods, enkindling, Enchant("ReducedMana1", -15, 75));
        Assert.Equal(["IncreasedLife6", "ReducedMana1"], mods.Select(m => m.Id));
        catalog.AddEnchantment(mods, enkindling, Enchant("IncreasedLife7", 1));
        Assert.Equal(["IncreasedLife6", "IncreasedLife7"], mods.Select(m => m.Id));
        Assert.Equal("explicit", mods[0].Section);
    }

    // A second flask whose methods have an empty pool (99), a pool of one mod with a Max of 9 and a Max above its pool of five.
    const string Odd = """
        {"type":"base","id":"Metadata/Items/Flasks/Flask2","name":"Odd Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Ghost","pool":99,"max":3,"passives":true},{"name":"One","pool":5,"max":9,"passives":true},{"name":"Many","pool":7,"max":9,"passives":true}]}
        """;

    [Fact]
    public void A_passives_method_has_no_room_without_a_pool_and_never_more_than_its_pool_holds()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + Odd);
        var odd = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask2");
        Assert.Equal(["One", "Many"], catalog.Enchantings(odd).Select(m => m.Name));
        Assert.Equal(0, catalog.EffectiveMax(new CraftEnchanting("Ghost", 99, 3, true)));
        Assert.Equal(1, catalog.EffectiveMax(catalog.Enchantings(odd)[0]));
        Assert.Equal(5, catalog.EffectiveMax(catalog.Enchantings(odd)[1]));
        // A plain method cannot have more enchantments than its pool has kinds (one of a group replaces another).
        Assert.Equal(2, catalog.EffectiveMax(new CraftEnchanting("Wide", 6, 9)));
        Assert.Equal(1, catalog.EffectiveMax(new CraftEnchanting("Narrow", 5, 9)));
        var mods = new List<CraftedMod>();
        catalog.AddEnchantment(mods, new CraftEnchanting("Ghost", 99, 3, true), Enchant("GrantedPassive", 6));
        Assert.Empty(mods);
        foreach (int value in new[] { 6, 7, 8 }) catalog.AddEnchantment(mods, catalog.Enchantings(odd)[0], Enchant("GrantedPassive", value));
        Assert.Equal([("GrantedPassive", 8)], mods.Select(m => (m.Id, m.Values[0])));
    }

    [Fact]
    public void Two_passive_methods_with_overlapping_pools_never_number_two_enchantments_with_the_same_mod()
    {
        const string overlapping = """
            {"type":"pool","id":8,"mods":["GrantedPassive","GrantedPassive2"]}
            {"type":"pool","id":9,"mods":["GrantedPassive2","GrantedPassive3"]}
            {"type":"base","id":"Metadata/Items/Flasks/Flask3","name":"Overlap Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"One","pool":8,"max":2,"passives":true},{"name":"Two","pool":9,"max":2,"passives":true}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + overlapping);
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask3");
        // A, B, C: no one pool has all three, so neither method numbers them (the first would turn C into B again).
        var mods = new List<CraftedMod> { Enchant("GrantedPassive", 1), Enchant("GrantedPassive2", 2), Enchant("GrantedPassive3", 3) };
        catalog.RenumberEnchantments(mods, catalog.Enchantings(flask));
        Assert.Equal(["GrantedPassive", "GrantedPassive2", "GrantedPassive3"], mods.Select(m => m.Id));
        Assert.Equal([1, 2, 3], mods.Select(m => m.Values[0]));
        // B, C are the second pool's: the second method numbers them (the first lacks C, so it leaves them).
        mods = [Enchant("GrantedPassive2", 1), Enchant("GrantedPassive3", 2)];
        catalog.RenumberEnchantments(mods, catalog.Enchantings(flask));
        Assert.Equal(["GrantedPassive2", "GrantedPassive3"], mods.Select(m => m.Id));
        // Two of B are held by both pools and both pools fit them (two mods each), so the first method runs first, claims both and
        // numbers them from its own pool: A, B.
        mods = [Enchant("GrantedPassive2", 1), Enchant("GrantedPassive2", 2)];
        catalog.RenumberEnchantments(mods, catalog.Enchantings(flask));
        Assert.Equal(["GrantedPassive", "GrantedPassive2"], mods.Select(m => m.Id));
        Assert.Equal([1, 2], mods.Select(m => m.Values[0]));
    }

    const string SubFull = """
        {"type":"pool","id":20,"mods":["GrantedPassive","GrantedPassive2"]}
        {"type":"pool","id":21,"mods":["GrantedPassive","GrantedPassive2","GrantedPassive3"]}
        {"type":"pool","id":22,"mods":["GrantedPassive","GrantedPassive2"]}
        {"type":"pool","id":23,"mods":["GrantedPassive2","GrantedPassive3"]}
        {"type":"base","id":"Metadata/Items/Flasks/Flask4","name":"Sub Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Sub","pool":20,"max":2,"passives":true},{"name":"Full","pool":21,"max":3,"passives":true}]}
        {"type":"base","id":"Metadata/Items/Flasks/Flask5","name":"Overlap Flask 2","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"M1","pool":22,"max":1,"passives":true},{"name":"M2","pool":23,"max":1,"passives":true}]}
        """;

    [Fact]
    public void A_base_reads_its_own_pools_of_essence_veiled_and_elevated_modifiers()
    {
        const string essence = """
            {"type":"pool","id":50,"mods":["IncreasedLife6"]}
            {"type":"base","id":"Metadata/Items/Rings/Ring7","name":"Essence Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"essence":50,"veiled":50,"delve":50,"recombinator":50,"beastcraft":50,"incursion":50,"elevated":50}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + essence);
        var ring = catalog.Bases.Single(b => b.Id == "Metadata/Items/Rings/Ring7");
        Assert.Equal(["IncreasedLife6"], catalog.Pool(ring, "essence").Select(m => m.Id));
        Assert.Equal(["IncreasedLife6"], catalog.Pool(ring, "veiled").Select(m => m.Id));
        Assert.Equal(["IncreasedLife6"], catalog.Pool(ring, "delve").Select(m => m.Id));
        Assert.Equal(["IncreasedLife6"], catalog.Pool(ring, "recombinator").Select(m => m.Id));
        Assert.Equal(["IncreasedLife6"], catalog.Pool(ring, "beastcraft").Select(m => m.Id));
        Assert.Equal(["IncreasedLife6"], catalog.Pool(ring, "incursion").Select(m => m.Id));
        Assert.Equal(["IncreasedLife6"], catalog.Pool(ring, "elevated").Select(m => m.Id));
    }

    [Fact]
    public void A_base_reads_its_own_pool_of_synthesis_implicits()
    {
        const string synthesis = """
            {"type":"pool","id":40,"mods":["SynthesisImplicitLife1"]}
            {"type":"pool","id":41,"mods":[]}
            {"type":"mod","id":"SynthesisImplicitLife1","name":"","generation":3,"domain":1,"level":1,"families":[],"tags":[],"sources":["synthesis"],"stats":[{"id":"base_maximum_life","min":8,"max":10}]}
            {"type":"base","id":"Metadata/Items/Rings/Ring9","name":"Synth Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"synthesis":40}
            {"type":"base","id":"Metadata/Items/Flasks/Flask9","name":"Synth Flask","class":"LifeFlask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"synthesis":41}
            {"type":"base","id":"Metadata/Items/Rings/Ring8","name":"Old Ring","class":"Ring","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + synthesis);
        var ring = catalog.Bases.Single(b => b.Id == "Metadata/Items/Rings/Ring9");
        Assert.Equal(["SynthesisImplicitLife1"], catalog.Pool(ring, "synthesis").Select(m => m.Id));
        // A class with none has the key and an empty pool; a Gateway that does not know the table has no key at all.
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask9");
        Assert.True(flask.Pools.ContainsKey("synthesis"));
        Assert.Empty(catalog.Pool(flask, "synthesis"));
        Assert.False(catalog.Bases.Single(b => b.Id == "Metadata/Items/Rings/Ring8").Pools.ContainsKey("synthesis"));
    }

    [Fact]
    public void A_smaller_passive_pool_never_numbers_more_enchantments_than_it_has_mods()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + SubFull);
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask4");
        // Sub (A, B; max 2) cannot hold three: Full does, so the third (an A again) becomes C instead of being removed.
        var mods = catalog.ModsOnBase(flask, [Enchant("GrantedPassive", 1), Enchant("GrantedPassive2", 2), Enchant("GrantedPassive", 3)]);
        Assert.Equal(["GrantedPassive", "GrantedPassive2", "GrantedPassive3"], mods.Select(m => m.Id));
        Assert.Equal([1, 2, 3], mods.Select(m => m.Values[0]));
        var direct = new List<CraftedMod> { Enchant("GrantedPassive", 1), Enchant("GrantedPassive2", 2), Enchant("GrantedPassive", 3) };
        catalog.RenumberEnchantments(direct, catalog.Enchantings(flask));
        Assert.Equal(["GrantedPassive", "GrantedPassive2", "GrantedPassive3"], direct.Select(m => m.Id));
        Assert.Equal([1, 2, 3], direct.Select(m => m.Values[0]));
    }

    [Fact]
    public void Enchantments_the_item_starts_with_from_another_methods_pool_stop_a_method_from_keeping_more()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + SubFull);
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask5");
        // M1 (A, B; max 1) does not have the start's C, and M2 (B, C; max 1) is full with it: B is kept by neither.
        Assert.Empty(catalog.KeptEnchantments(flask, [Enchant("GrantedPassive2", 2)], [Enchant("GrantedPassive3", 1)]));
        Assert.Single(catalog.KeptEnchantments(flask, [Enchant("GrantedPassive2", 2)], []));
    }

    [Fact]
    public void A_mod_listed_twice_in_a_passives_pool_is_one_place_and_is_numbered_once()
    {
        const string repeated = """
            {"type":"pool","id":10,"mods":["GrantedPassive","GrantedPassive","GrantedPassive2"]}
            {"type":"base","id":"Metadata/Items/Flasks/Flask4","name":"Repeat Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Twice","pool":10,"max":9,"passives":true}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + repeated);
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask4");
        var method = catalog.Enchantings(flask)[0];
        // Two distinct mods, not three rows.
        Assert.Equal(2, catalog.EffectiveMax(method));
        var mods = new List<CraftedMod> { Enchant("GrantedPassive", 1), Enchant("GrantedPassive", 2), Enchant("GrantedPassive", 3) };
        catalog.RenumberEnchantments(mods, [method]);
        Assert.Equal(["GrantedPassive", "GrantedPassive2"], mods.Select(m => m.Id));
        Assert.Equal([1, 2], mods.Select(m => m.Values[0]));
    }

    [Fact]
    public void Two_mods_without_a_family_or_stat_are_two_enchantments_even_in_one_generation()
    {
        const string bare = """
            {"type":"pool","id":11,"mods":["BareOne","BareTwo"]}
            {"type":"mod","id":"BareOne","name":"","generation":10,"domain":1,"level":1,"families":[],"tags":[],"stats":[]}
            {"type":"mod","id":"BareTwo","name":"","generation":10,"domain":1,"level":1,"families":[],"tags":[],"stats":[]}
            {"type":"base","id":"Metadata/Items/Flasks/Flask5","name":"Bare Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Bare","pool":11,"max":2}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + bare);
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask5");
        var mods = new List<CraftedMod>();
        catalog.AddEnchantment(mods, catalog.Enchantings(flask)[0], Enchant("BareOne"));
        catalog.AddEnchantment(mods, catalog.Enchantings(flask)[0], Enchant("BareTwo"));
        Assert.Equal(["BareOne", "BareTwo"], mods.Select(m => m.Id));
    }

    [Fact]
    public void A_start_enchantment_of_the_same_mod_with_another_value_is_not_the_same_enchantment()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var kept = new List<CraftedMod> { Enchant("GrantedPassive", 6), Enchant("GrantedPassive2", 7), Enchant("GrantedPassive3", 8) };
        // The base starts with GrantedPassive at 99: the kept one at 6 is another passive, so four with GrantedPassive4 is five of four.
        Assert.Equal(3, catalog.KeptEnchantments(flask, kept, [Enchant("GrantedPassive", 6)]).Count);
        Assert.Empty(catalog.KeptEnchantments(flask, kept, [Enchant("GrantedPassive", 99), Enchant("GrantedPassive4", 9)]));
    }

    [Fact]
    public void A_base_change_keeps_a_passive_of_another_value_than_the_one_the_base_starts_with_and_numbers_them_apart()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var starts = flask with { Enchants = [new CraftEnchant("GrantedPassive", [99], [])] };
        var mods = catalog.ModsOnBase(starts, [Enchant("GrantedPassive", 6), Enchant("GrantedPassive2", 7)]);
        var passives = mods.Where(m => m.Section == "enchant").ToList();
        // The base's own at 99, and the two kept ones (other values, so other passives), each on a mod of its own.
        Assert.Equal([99, 6, 7], passives.Select(m => m.Values[0]));
        Assert.Equal(passives.Count, passives.Select(m => m.Id).Distinct().Count());
    }

    [Fact]
    public void A_base_change_does_not_keep_the_passive_the_base_starts_with_a_second_time()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var starts = flask with { Enchants = [new CraftEnchant("GrantedPassive", [6], [])] };
        var mods = catalog.ModsOnBase(starts, [Enchant("GrantedPassive", 6), Enchant("GrantedPassive2", 7)]);
        Assert.Equal([6, 7], mods.Where(m => m.Section == "enchant").Select(m => m.Values[0]));
    }

    [Fact]
    public void A_method_with_a_max_of_zero_in_the_data_has_no_room()
    {
        string data = """
            {"type":"base","id":"Metadata/Items/Flasks/Flask6","name":"Zero Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Zero","pool":5,"max":0}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + data);
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask6");
        Assert.Equal(0, catalog.EffectiveMax(catalog.Enchantings(flask).Single()));
    }

    [Fact]
    public void Passives_held_from_one_of_two_overlapping_pools_are_numbered_in_that_pool_only()
    {
        string data = """
            {"type":"pool","id":21,"mods":["GrantedPassive","GrantedPassive2"]}
            {"type":"pool","id":22,"mods":["GrantedPassive2","GrantedPassive3"]}
            {"type":"base","id":"Metadata/Items/Flasks/Flask7","name":"Overlap Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"A","pool":21,"max":2,"passives":true},{"name":"B","pool":22,"max":2,"passives":true}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + data);
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask7");
        var mods = new List<CraftedMod> { Enchant("GrantedPassive2", 11), Enchant("GrantedPassive3", 12) };
        // Both are of the second pool (the first lacks GrantedPassive3): the first pool does not rewrite GrantedPassive2.
        catalog.RenumberEnchantments(mods, catalog.Enchantings(flask));
        Assert.Equal(["GrantedPassive2", "GrantedPassive3"], mods.Select(m => m.Id));
        Assert.Equal([11, 12], mods.Select(m => m.Values[0]));
    }

    [Fact]
    public void A_grouped_and_an_ungrouped_enchantment_of_one_method_are_two_enchantments()
    {
        string data = """
            {"type":"pool","id":31,"mods":["IncreasedLife6","BareOne"]}
            {"type":"mod","id":"BareOne","name":"","generation":10,"domain":1,"level":1,"families":[],"tags":[],"stats":[]}
            {"type":"base","id":"Metadata/Items/Flasks/Flask8","name":"Mixed Flask","class":"Flask","width":1,"height":1,"dropLevel":1,"requirements":[0,0,0],"sockets":0,"quality":false,"implicits":[],"pool":0,"influence":{},"crafted":0,"corrupted":0,"eldritch":0,"enchanting":[{"name":"Mixed","pool":31,"max":2}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + data);
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask8");
        var method = catalog.Enchantings(flask).Single();
        var mods = new List<CraftedMod>();
        catalog.AddEnchantment(mods, method, Enchant("IncreasedLife6", 1));
        catalog.AddEnchantment(mods, method, Enchant("BareOne"));
        Assert.Equal(["IncreasedLife6", "BareOne"], mods.Select(m => m.Id));
        // The grouped one added again is the same enchantment: it is replaced, not doubled.
        catalog.AddEnchantment(mods, method, Enchant("IncreasedLife6", 1));
        Assert.Equal(2, mods.Count);
    }

    [Fact]
    public void A_passives_stat_id_is_stored_trimmed()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + """
            {"type":"passive","value":41,"name":"Padded","oils":[],"stats":[{"id":"  fire_stat ","value":3}]}
            """);
        Assert.Equal("fire_stat", Assert.Single(catalog.Passives[41].Stats).Id);
    }

    [Fact]
    public void A_passive_past_the_pool_is_dropped_by_renumbering_instead_of_keeping_an_id_that_collides()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var mods = Enumerable.Range(1, 6).Select(v => Enchant("GrantedPassive5", v)).ToList();
        catalog.RenumberEnchantments(mods, catalog.Enchantings(flask));
        Assert.Equal(["GrantedPassive", "GrantedPassive2", "GrantedPassive3", "GrantedPassive4", "GrantedPassive5"], mods.Select(m => m.Id));
        Assert.Equal([1, 2, 3, 4, 5], mods.Select(m => m.Values[0]));
    }

    [Fact]
    public void Quality_never_scales_a_stat_that_carries_a_passive_number()
    {
        var quality = new CraftQuality("Resist", "Resist", "", [], ["enchant"]);
        foreach (string id in new[] { "mod_granted_passive_hash", "local_weapon_passive_tree_granted_passive_hash", "unique_jewel_grants_notable_hash_part_1", "unique_jewel_grants_notable_hash_part_2" })
        {
            var mod = new CraftMod("Hashed", "", 8, 1, 1, [], [], [new CraftStat(id, 1, 99), new CraftStat("fire_stat", 1, 50)]);
            var item = new CraftedMod { Id = "Hashed", Section = "enchant", Values = [70, 10] };
            Assert.Equal([70, 12], CrafterCatalog.Raised(item, mod, quality, 20).Values);
        }
    }

    [Fact]
    public void An_enchantment_the_new_base_starts_with_counts_against_the_max_of_the_kept_ones()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var kept = new List<CraftedMod> { Enchant("GrantedPassive", 6), Enchant("GrantedPassive2", 7), Enchant("GrantedPassive3", 8) };
        // Fits alone (three of four), and with one the base starts with of another id (four of four) …
        Assert.Equal(3, catalog.KeptEnchantments(flask, kept).Count);
        Assert.Equal(3, catalog.KeptEnchantments(flask, kept, [Enchant("GrantedPassive4", 9)]).Count);
        // … but not beside two (five of four); one it starts with that the item has too is not counted twice.
        Assert.Empty(catalog.KeptEnchantments(flask, kept, [Enchant("GrantedPassive4", 9), Enchant("GrantedPassive5", 9)]));
        Assert.Equal(3, catalog.KeptEnchantments(flask, kept, [Enchant("GrantedPassive", 6), Enchant("GrantedPassive4", 9)]).Count);
    }

    [Fact]
    public void The_oils_of_a_passive_are_trimmed_and_blank_ones_are_skipped_and_a_names_padding_is_trimmed()
    {
        var catalog = CrafterCatalog.Parse(Lines + "\n" + """
            {"type":"passive","value":31,"name":"  Padded  ","oils":["Clear","  ","","  Azure "],"stats":[]}
            """);
        Assert.Equal("Padded", catalog.Passives[31].Name);
        Assert.Equal(["Clear", "Azure"], catalog.Passives[31].Oils);
    }

    [Fact]
    public void Removing_or_moving_a_passive_leaves_no_gap_in_the_numbering()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var oils = catalog.Enchantings(flask)[2];
        var mods = new List<CraftedMod>();
        foreach (int value in new[] { 6, 7, 8 }) catalog.AddEnchantment(mods, oils, Enchant("GrantedPassive", value));
        mods.RemoveAt(0);
        catalog.RenumberEnchantments(mods, catalog.Enchantings(flask));
        Assert.Equal([("GrantedPassive", 7), ("GrantedPassive2", 8)], mods.Select(m => (m.Id, m.Values[0])));
        (mods[0], mods[1]) = (mods[1], mods[0]);
        catalog.RenumberEnchantments(mods, catalog.Enchantings(flask));
        Assert.Equal([("GrantedPassive", 8), ("GrantedPassive2", 7)], mods.Select(m => (m.Id, m.Values[0])));
    }

    [Fact]
    public void Enchant_outcomes_list_one_row_per_passive_or_pool_mod_and_the_search_filters_them()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var display = new CrafterLanguage(catalog);
        var methods = catalog.Enchantings(flask);
        Assert.Equal(["IncreasedLife6"], display.EnchantOutcomes(methods[0], "").Select(o => o.Mod.Id));
        Assert.Equal(["ReducedMana1", "IncreasedLife7"], display.EnchantOutcomes(methods[1], "").Select(o => o.Mod.Id));
        Assert.Equal(["IncreasedLife7"], display.EnchantOutcomes(methods[1], "virile").Select(o => o.Mod.Id));
        var passives = display.EnchantOutcomes(methods[2], "");
        Assert.Equal(catalog.Passives.Count, passives.Count);
        Assert.Equal([6], display.EnchantOutcomes(methods[2], "twin").Select(o => o.Passive!.Value));
        Assert.Equal(passives.Count, display.EnchantOutcomes(methods[2], "clear").Count + display.EnchantOutcomes(methods[2], "").Count(o => !o.Passive!.Oils.Contains("Clear")));
        Assert.Empty(display.EnchantOutcomes(methods[2], "no such passive"));
        Assert.NotEqual(CrafterLanguage.EnchantHint(3, 1), CrafterLanguage.EnchantHint(3, 4));
    }

    [Fact]
    public void A_passive_enchantment_is_found_by_its_pool_and_is_never_raised_by_a_quality_type()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var methods = catalog.Enchantings(flask);
        Assert.Equal(6, catalog.PassiveOf(methods, Enchant("GrantedPassive", 6))!.Value);
        Assert.Null(catalog.PassiveOf(methods, Enchant("GrantedPassive", 999)));
        // A passive the catalog does not know is still a passive enchantment: it shows its line, not a slider.
        Assert.True(catalog.IsPassiveEnchant(methods, Enchant("GrantedPassive", 999)));
        Assert.False(catalog.IsPassiveEnchant(methods, Enchant("IncreasedLife6", 6)));
        Assert.Null(catalog.PassiveOf(methods, Enchant("IncreasedLife6", 6)));
        var quality = new CraftQuality("Resist", "Resist", "", [], ["enchant"]);
        var passive = Enchant("GrantedPassive", 6);
        Assert.Equal([6], CrafterCatalog.Raised(passive, catalog.Mods["GrantedPassive"], quality, 20).Values);
    }

    [Fact]
    public void An_older_catalog_without_enchanting_has_no_methods_and_a_method_with_an_empty_pool_is_not_offered()
    {
        var catalog = CrafterCatalog.Parse(Lines);
        Assert.All(catalog.Bases, b => Assert.Empty(catalog.Enchantings(b)));
        Assert.Empty(catalog.KeptEnchantments(catalog.Bases[0], [Enchant("GrantedPassive", 6)]));
        var bad = Enchanted();
        var flask = bad.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        Assert.DoesNotContain(bad.Enchantings(flask), m => bad.Pools.GetValueOrDefault(m.Pool, []).Count == 0);
    }

    [Fact]
    public void Kept_enchantments_of_a_passives_method_never_exceed_its_pool()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var oils = catalog.Enchantings(flask)[2];
        Assert.Equal(4, catalog.EffectiveMax(oils));
        // A passives method with no pool has no room at all; a plain method always takes one.
        Assert.Equal(0, catalog.EffectiveMax(new CraftEnchanting("Empty", 99, 4, true)));
        Assert.Equal(0, catalog.EffectiveMax(new CraftEnchanting("Plain", 99, 0)));
        Assert.Equal(0, catalog.EffectiveMax(new CraftEnchanting("PlainEmpty", 99)));
        // A Max of 0 (or less) leaves no room even when the pool has mods, and adding by it adds nothing.
        Assert.Equal(0, catalog.EffectiveMax(new CraftEnchanting("NoRoom", 7, 0, true)));
        Assert.Equal(0, catalog.EffectiveMax(new CraftEnchanting("NoRoomPlain", 6, -3)));
        var mods = new List<CraftedMod>();
        catalog.AddEnchantment(mods, new CraftEnchanting("NoRoom", 7, 0, true), Enchant("GrantedPassive", 6));
        catalog.AddEnchantment(mods, new CraftEnchanting("NoRoomPlain", 6, -3), Enchant("ReducedMana1", 1));
        Assert.Empty(mods);
        var six = Enumerable.Range(1, 6).Select(v => Enchant("GrantedPassive", v)).ToList();
        Assert.Empty(catalog.KeptEnchantments(flask, six));
    }

    [Fact]
    public void A_passive_is_not_doubled_and_at_most_four_are_kept_renumbered_with_the_oldest_gone()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var oils = catalog.Enchantings(flask)[2];
        var mods = new List<CraftedMod> { new() { Id = "IncreasedLife6", Section = "explicit", Values = [90] } };
        foreach (int value in new[] { 6, 6, 7, 8, 9 }) catalog.AddEnchantment(mods, oils, Enchant("GrantedPassive", value));
        Assert.Equal([("GrantedPassive", 6), ("GrantedPassive2", 7), ("GrantedPassive3", 8), ("GrantedPassive4", 9)],
            mods.Where(m => m.Section == "enchant").Select(m => (m.Id, m.Values[0])));
        catalog.AddEnchantment(mods, oils, Enchant("GrantedPassive", 10));
        Assert.Equal([("GrantedPassive", 7), ("GrantedPassive2", 8), ("GrantedPassive3", 9), ("GrantedPassive4", 10)],
            mods.Where(m => m.Section == "enchant").Select(m => (m.Id, m.Values[0])));
        Assert.Equal("IncreasedLife6", mods[0].Id);
        Assert.Equal(4, catalog.KeptEnchantments(flask, mods).Count);
        Assert.Empty(catalog.KeptEnchantments(catalog.Bases.Single(b => b.Id == "Metadata/Items/Rings/Ring1"), mods));
    }

    [Fact]
    public void A_uniques_own_enchantments_before_the_first_index_keep_their_place_when_one_is_added()
    {
        var catalog = Enchanted();
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        var enkindling = catalog.Enchantings(flask)[1];
        var mods = new List<CraftedMod>
        {
            Enchant("IncreasedLife7", 1),
            new() { Id = "IncreasedLife6", Section = "explicit", Values = [90] },
        };
        catalog.AddEnchantment(mods, enkindling, Enchant("ReducedMana1", -15, 75), first: 2);
        Assert.Equal(["IncreasedLife7", "IncreasedLife6", "ReducedMana1"], mods.Select(m => m.Id));
        // The same method's group replaces only an added one, never the unique's own (the same group is IncreasedLife).
        catalog.AddEnchantment(mods, enkindling, Enchant("IncreasedLife7", 2), first: 2);
        Assert.Equal(["IncreasedLife7", "IncreasedLife6", "IncreasedLife7"], mods.Select(m => m.Id));
        Assert.Equal([1, 2], mods.Where(m => m.Section == "enchant").Select(m => m.Values[0]));
    }

    [Fact]
    public void A_method_with_an_empty_pool_adds_nothing_and_removes_nothing()
    {
        var catalog = Enchanted();
        var mods = new List<CraftedMod> { Enchant("IncreasedLife6", 1) };
        catalog.AddEnchantment(mods, new CraftEnchanting("Empty", 99), Enchant("ReducedMana1", 1));
        Assert.Equal(["IncreasedLife6"], mods.Select(m => m.Id));
    }

    [Fact]
    public void A_passives_method_with_a_larger_max_than_its_pool_never_repeats_a_pool_mod()
    {
        var catalog = Enchanted();
        var oils = new CraftEnchanting("Oils", 7, 9, true);
        var mods = new List<CraftedMod>();
        for (int value = 1; value <= 8; value++) catalog.AddEnchantment(mods, oils, Enchant("GrantedPassive", value));
        Assert.Equal(["GrantedPassive", "GrantedPassive2", "GrantedPassive3", "GrantedPassive4", "GrantedPassive5"], mods.Select(m => m.Id));
        Assert.Equal([4, 5, 6, 7, 8], mods.Select(m => m.Values[0]));
    }

    [Fact]
    public void Every_passive_oil_has_a_full_name_and_an_unknown_one_still_reads_as_an_oil()
    {
        var display = CrafterLanguage.Parse(Enchanted(), []);
        string[] oils = ["Prismatic", "Clear", "Sepia", "Amber", "Verdant", "Teal", "Azure", "Indigo", "Violet", "Crimson", "Black", "Opalescent", "Silver", "Golden"];
        Assert.Equal(string.Join(" + ", oils.Select(o => o + " Oil")), display.PassiveOils(new CraftPassive(1, "P", oils, [])));
        Assert.Equal("Mauve Oil", display.PassiveOils(new CraftPassive(1, "P", ["Mauve"], [])));
    }

    [Fact]
    public void Passive_and_enchanting_rows_of_the_wrong_shape_are_skipped_and_the_rest_of_the_catalog_loads()
    {
        string bad = """
            {"type":"passive","value":"x","name":"Bad value","oils":[],"stats":[]}
            {"type":"passive","value":20,"name":null,"oils":[],"stats":[]}
            {"type":"passive","value":21,"name":"Odd stats","oils":[],"stats":[null,5,{"id":"fire_stat","value":3},{"id":null,"value":1},{"id":"fire_stat"}]}
            {"type":"unique","name":"Fraction","base":"Metadata/Items/Flasks/Flask1","class":"Ring","itemLevel":1,"fractured":0,"mods":[],"enchanting":[{"name":"Oils","pool":7,"max":1.5},{"name":7,"pool":7},{"name":"NoPool"},{"name":"Big","pool":7,"max":99999999999}]}
            """;
        var catalog = CrafterCatalog.Parse(Lines + "\n" + Enchanters + "\n" + bad);
        Assert.False(catalog.Passives.ContainsKey(20));
        Assert.Equal(["fire_stat"], catalog.Passives[21].Stats.Select(s => s.Id));
        var flask = catalog.Bases.Single(b => b.Id == "Metadata/Items/Flasks/Flask1");
        Assert.Equal([new CraftEnchanting("Oils", 7), new CraftEnchanting("Big", 7)],
            catalog.Enchantings(flask, catalog.Uniques.Single(u => u.Name == "Fraction")));
    }

    [Fact]
    public void A_line_break_in_a_description_makes_two_lines()
    {
        var description = new StatDescription(["charges"], [new DescriptionVariant(["#"], @"Used {0} times\nDoes not Queue", [])]);
        var mod = new CraftMod("Charges1", "", 1, 1, 1, [0], [], [new CraftStat("charges", 3, 3)]);
        Assert.Equal(["Used 3 times", "Does not Queue"], ModText.Lines(mod, _ => description, [3]));
    }

    [Fact]
    public void A_Gateway_is_only_asked_for_the_crafter_when_its_assembly_has_the_hook()
    {
        // One built before the hook would take `crafter` for a normal start; its assembly is read, not run.
        string folder = Directory.CreateTempSubdirectory("waypoint-crafter-").FullName;
        try
        {
            string with = Assembly(folder, "WithHook", "ItemCrafter"), without = Assembly(folder, "WithoutHook", "ItemRolls");
            Assert.True(CrafterCatalog.HasCrafter(with));
            Assert.False(CrafterCatalog.HasCrafter(without));
            Assert.False(CrafterCatalog.HasCrafter(Path.Combine(folder, "missing.dll")));
            File.WriteAllText(Path.Combine(folder, "text.dll"), "not an assembly");
            Assert.False(CrafterCatalog.HasCrafter(Path.Combine(folder, "text.dll")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void A_releases_Gateway_is_read_from_the_assembly_beside_its_host()
    {
        Assert.Equal(Path.Combine("app", "GameServer.Gateway.dll"), CrafterCatalog.GatewayAssembly(Path.Combine("app", "GameServer.Gateway.exe")));
        Assert.Equal(Path.Combine("app", "GameServer.Gateway.dll"), CrafterCatalog.GatewayAssembly(Path.Combine("app", "GameServer.Gateway")));
        string built = Path.Combine("src", "GameServer.Gateway", "bin", "Debug", "net10.0", "GameServer.Gateway.dll");
        Assert.Equal(built, CrafterCatalog.GatewayAssembly(built));
    }

    /// <summary>A small assembly on disk that defines one type, as a Gateway build defines ItemCrafter.</summary>
    static string Assembly(string folder, string name, string type)
    {
        var builder = new System.Reflection.Emit.PersistedAssemblyBuilder(new System.Reflection.AssemblyName(name), typeof(object).Assembly);
        builder.DefineDynamicModule(name).DefineType(type, System.Reflection.TypeAttributes.Public).CreateType();
        string file = Path.Combine(folder, name + ".dll");
        builder.Save(file);
        return file;
    }

    [Fact]
    public void A_window_stays_inside_its_monitor()
    {
        // Centred on a small owner in a corner: moved, as far as it takes and no further.
        Assert.Equal((0, 0, 1320, 840), FormWindow.Fit((-210, -140, 1320, 840), (0, 0, 1920, 1040)));
        // Larger than a laptop's screen at 150%.
        Assert.Equal((0, 0, 1280, 672), FormWindow.Fit((-20, -84, 1320, 840), (0, 0, 1280, 672)));
        // Already inside, on a monitor to the left of the main one: left alone.
        Assert.Equal((-1800, 100, 1320, 840), FormWindow.Fit((-1800, 100, 1320, 840), (-1920, 0, 1920, 1040)));
    }

    [Fact]
    public void Every_pool_key_of_the_table_is_read_from_a_base_and_the_implicit_ones_are_known()
    {
        var keys = CrafterCatalog.PoolKeys.Select(k => k.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        string pools = string.Join(",", keys.Select((k, i) => $"\"{k}\":{i}"));
        string line = "{\"type\":\"base\",\"id\":\"Metadata/Items/Rings/Ring1\",\"name\":\"Iron Ring\",\"class\":\"Ring\",\"width\":1,\"height\":1,"
            + "\"dropLevel\":1,\"requirements\":[0,0,0],\"sockets\":0,\"quality\":false,\"implicits\":[]," + pools + ",\"influence\":{}}";
        var read = CrafterCatalog.Parse(line).Bases.Single();
        for (int i = 0; i < keys.Count; i++) Assert.Equal(i, read.Pools[keys[i]]);
        Assert.Equal(["corrupted", "eldritch", "synthesis"], keys.Where(CrafterCatalog.IsImplicitPool).Order());
        Assert.All(new[] { "essence", "veiled", "delve", "recombinator", "beastcraft", "incursion", "elevated", "synthesis" }, k => Assert.True(CrafterCatalog.IsPerBase(k), k));
        Assert.False(CrafterCatalog.IsPerBase("pool"));
        Assert.False(CrafterCatalog.IsImplicitPool("shaper"));
    }
}
