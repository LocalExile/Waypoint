using Waypoint.Pob;

namespace Waypoint.Tests;

// Modifier lines that the importer used to drop with "unsupported modifier" although the 3.29 client has the mod:
// a stat with several descriptions, PoB's own wording of a few lines, a roll the line never shows, a unique's old
// value, a hybrid whose second line is folded into a plain affix's total, and a wrapped line shared by two mods.
public sealed partial class PobImportTests
{
    // One stat (id 7), its descriptions, and a unique-only mod on the Greatwolf talisman's unique.
    static void AddUniqueLineData(string repo, string stat, string modId, int min, int max, params string[][] descriptions)
    {
        var blocks = descriptions.Select((d, n) => $"({40 + n}, {Description(d)})");
        AddImportData(repo, "client.db", $"""
            INSERT INTO Stats VALUES (7, '{stat}', 0, 0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
                VALUES (8, '{modId}', 130, 1, 3, 1, 7, {min}, {max});
            INSERT INTO stat_descriptions VALUES {string.Join(", ", blocks)};
            """);
        AddImportData(repo, "world.db", $"UPDATE unique_item_mods SET mod='{modId}';");
    }

    static string[] StatBlock(string stat, params string[] variants) =>
        [.. new[] { "description", $"\t1 {stat}", $"\t{variants.Length}" }, .. variants.Select(v => "\t\t" + v)];

    static PobSavedItem PreviewUnique(string repo, string itemLines, out IReadOnlyList<string> warnings) =>
        PreviewItem(repo, $"""
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Implicits: 0
            {itemLines}
            """, "Amulet", 5, out warnings);

    [Fact]
    public void Preview_OfferingsEffect_ReadsTheSecondDescriptionOfTheStat()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", $"""
            INSERT INTO Stats VALUES (7, 'offering_spells_effect_+%', 0, 1);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                SpawnWeight_TagsKeys, SpawnWeight_Values)
                VALUES (8, 'OfferingEffectEldritchImplicit1', 130, 1, 28, 1, 7, 13, 14, '[2]', '[1000]');
            INSERT INTO stat_descriptions VALUES
                (40, {Description("description", "\t1 offering_spells_effect_+%", "\t2",
                    "\t\t1|# \"Your Offerings have {0}% increased Effect\"", "\t\t#|-1 \"Your Offerings have {0}% reduced Effect\" negate 1")}),
                (41, {Description("description", "\t1 offering_spells_effect_+%", "\t2",
                    "\t\t1|# \"{0}% increased effect of Offerings\"", "\t\t#|-1 \"{0}% reduced effect of Offerings\" negate 1")});
            """);
        var body = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Searing Exarch Item
            Item Level: 86
            Implicits: 1
            14% increased effect of Offerings
            """, "Body Armour", 1, out var warnings);

        Assert.DoesNotContain(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        var mod = Assert.Single(body.Mods!);
        Assert.Equal(("OfferingEffectEldritchImplicit1", 14), (mod.Id, mod.Values[0]));
    }

    // PoB drops " Skill" from a granted skill, writes the plural for one Abyssal Socket, and has no level for Embrace Madness.
    [Theory]
    [InlineData("local_display_summon_harbinger_x_on_equip", "GreaterBrutality", 12, 12, "Grants Summon Greater Harbinger of Brutality",
        "12 \"Grants Summon Greater Harbinger of Brutality Skill\"")]
    [InlineData("local_display_grants_skill_embrace_madness_level", "EmbraceMadness", 1, 1, "Grants Embrace Madness",
        "1|# \"Grants Level {0} Embrace Madness Skill\"")]
    [InlineData("local_display_grants_level_X_penance_mark", "PenanceMark", 20, 20, "Grants Level 20 Penance Mark Skill",
        "# \"Grants level {0} Penance Mark\"")]
    [InlineData("local_has_X_abyss_sockets", "AbyssSocket", 1, 1, "Has 1 Abyssal Sockets",
        "1 \"Has 1 Abyssal Socket\"")]
    public void Preview_UniqueLineInPobsOwnWording_ImportsTheClientsMod(string stat, string name, int min, int max, string line, string variant)
    {
        string repo = CreateSyntheticRepo();
        AddUniqueLineData(repo, stat, "Unique" + name, min, max, StatBlock(stat, variant));
        var item = PreviewUnique(repo, line, out var warnings);

        Assert.DoesNotContain(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        Assert.Equal("Unique" + name, Assert.Single(item.Mods!).Id);
    }

    [Fact]
    public void Preview_PoisonSpreadInPobsWording_MatchesTheTwoLineDescription()
    {
        string repo = CreateSyntheticRepo();
        AddUniqueLineData(repo, "unique_spread_poison", "PoisonSpread", 1, 1, StatBlock("unique_spread_poison",
            "# \"On Killing a Poisoned Enemy, Enemies within 3 metres are Poisoned, and you and\\nAllies Regenerate 400 Life per second for the Poison's duration if within 3 metres\""));
        var item = PreviewUnique(repo, """
            On Killing a Poisoned Enemy, nearby Enemies are Poisoned, and you and
            Allies Regenerate 400 Life per second for the Poison's duration if within 3 metres
            """, out var warnings);

        Assert.DoesNotContain(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        Assert.Equal("PoisonSpread", Assert.Single(item.Mods!).Id);
    }

    // The Timeless-style Abyss jewels carry unique modifiers of the jewel domain (10) although the base is domain 13.
    [Fact]
    public void Preview_AbyssJewelAlternateTreeModifier_IsNotDroppedAsDisplayText()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", $"""
            INSERT INTO ItemClasses VALUES (5, 'AbyssJewel', 0);
            INSERT INTO BaseItemTypes VALUES
                (6,'Metadata/Items/Jewels/TestAbyss','Murderous Eye Jewel',8002,1,1,0,5,0,1,'[]','[]',13);
            INSERT INTO item_types VALUES (6,'Metadata/Items/Jewels/TestAbyss','["Base","Mods"]',2,'[]');
            INSERT INTO PassiveSkills VALUES
                (4,'socket','Socket',103,'[]',0,0,NULL,0,'[]',NULL,0,0,0,0,0,1,0,NULL);
            INSERT INTO PassiveJewelSlots VALUES (0,4,2,0,'[0,0,0]',NULL,0);
            INSERT INTO Stats VALUES (7,'local_unique_jewel_alternate_tree_version',1,0),
                (8,'local_unique_jewel_alternate_tree_seed',1,0), (9,'local_unique_jewel_alternate_tree_keystone',1,0),
                (10,'local_unique_jewel_passive_tree_abyss_size',1,0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, StatsKey3, Stat3Min, Stat3Max, StatsKey4, Stat4Min, Stat4Max)
                VALUES (8,'UniqueJewelAlternateTreeAbyssMurderous',109,10,3,1,7,7,7,8,100,8000,9,1,1,10,60,60);
            INSERT INTO stat_descriptions VALUES (40, {Description("description",
                "\t3 local_unique_jewel_alternate_tree_version local_unique_jewel_alternate_tree_seed local_unique_jewel_alternate_tree_keystone",
                "\t1", "\t\t7 # 1 \"Subjugating {1} souls in the thrall of Tecrod\\nPassives affected are Conquered by the Abyssal\"")});
            """);
        AddImportData(repo, "world.db", """
            INSERT INTO unique_items (name, base_type, item_level, corrupted, own_implicits, enabled)
                VALUES ('Eyes of the Greatwolf', 'Metadata/Items/Jewels/TestAbyss', 86, 0, 0, 1);
            INSERT INTO unique_item_mods (name, base_type, implicit, ord, mod)
                VALUES ('Eyes of the Greatwolf', 'Metadata/Items/Jewels/TestAbyss', 0, 0, 'UniqueJewelAlternateTreeAbyssMurderous');
            """);
        var preview = PobBuildImporter.Preview("""
            <PathOfBuilding>
              <Build className="Witch" level="80" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101,103">
                  <Sockets><Socket nodeId="103" itemId="1" /></Sockets>
                </Spec>
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Murderous Eye Jewel
            Implicits: 0
            Subjugating 428 souls in the thrall of Tecrod
            Passives affected are Conquered by the Abyssal
                </Item>
                <ItemSet id="1" />
              </Items>
            </PathOfBuilding>
            """, repo);

        Assert.True(preview.Success, string.Join(Environment.NewLine, preview.Errors.Concat(preview.Warnings)));
        Assert.DoesNotContain(preview.Warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        Assert.True(preview.PreparedBuild!.Inventories.ContainsKey(23), string.Join(",", preview.PreparedBuild.Inventories.Keys) + string.Join(" | ", preview.Warnings));
        var jewel = Assert.Single(preview.PreparedBuild!.Inventories[23]).Item;
        var mod = Assert.Single(jewel.Mods!);
        Assert.Equal(("UniqueJewelAlternateTreeAbyssMurderous", 428), (mod.Id, mod.Values[1]));
    }

    // A mutated modifier of the boots domain says the same words as the jewel's; neither shares the item's art prefix.
    [Fact]
    public void Preview_TaggedMutationsOfTwoDomains_PickTheItemsOwnDomain()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
            VALUES (8,'MutatedUniqueZ1Cold',111,1,3,1,2,3,3),
                   (9,'MutatedUniqueZ2Cold',112,2,3,1,2,3,5);
            """);
        AddImportData(repo, "world.db", "UPDATE unique_item_mods SET mod='MutatedUniqueZ1Cold';");
        var amulet = PreviewItem(repo, """
            Rarity: UNIQUE
            Foulborn Eyes of the Greatwolf
            Greatwolf Talisman
            Implicits: 0
            {mutated}+3% to Cold Resistance
            """, "Amulet", 5, out var warnings);

        Assert.DoesNotContain(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        Assert.Equal("MutatedUniqueZ1Cold", Assert.Single(amulet.Mods!).Id);
    }

    [Fact]
    public void Preview_WrappedLineThatTwoModsEndInTheSameWay_ImportsBoth()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", $"""
            INSERT INTO Stats VALUES (7, 'chance_to_gain_adrenaline_on_leech_removed', 0, 0),
                (8, 'chance_to_gain_onslaught_on_leech_removed', 0, 0);
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max)
                VALUES (8, 'AdrenalineOnLeech', 130, 1, 3, 1, 7, 10, 10), (9, 'OnslaughtOnLeech', 131, 1, 3, 1, 8, 10, 10);
            INSERT INTO stat_descriptions VALUES
                (40, {Description("description", "\t1 chance_to_gain_adrenaline_on_leech_removed", "\t1",
                    "\t\t# \"{0}% chance to gain Adrenaline when Leech is\\nremoved by Filling Unreserved Life\"")}),
                (41, {Description("description", "\t1 chance_to_gain_onslaught_on_leech_removed", "\t1",
                    "\t\t# \"{0}% chance to gain Onslaught when Leech is\\nremoved by Filling Unreserved Life\"")});
            """);
        AddImportData(repo, "world.db", """
            UPDATE unique_item_mods SET mod='AdrenalineOnLeech';
            INSERT INTO unique_item_mods SELECT name, base_type, 0, 1, 'OnslaughtOnLeech' FROM unique_items;
            """);
        var item = PreviewUnique(repo, """
            10% chance to gain Adrenaline when Leech is
            removed by Filling Unreserved Life
            10% chance to gain Onslaught when Leech is
            removed by Filling Unreserved Life
            """, out var warnings);

        Assert.DoesNotContain(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        Assert.Equal(["AdrenalineOnLeech", "OnslaughtOnLeech"], item.Mods!.Select(m => m.Id).Order());
    }

    // "Lose {0}% Life and Energy Shield per Second per Minion" counts permyriad per minute: 3000 is 0.5%.
    [Fact]
    public void Preview_PermyriadPerMinuteHandler_ReadsLifeLostPerMinion()
    {
        string repo = CreateSyntheticRepo();
        AddUniqueLineData(repo, "life_and_energy_shield_degeneration_permyriad_per_minute_per_minion", "DegenPerMinion", 3000, 3000,
            StatBlock("life_and_energy_shield_degeneration_permyriad_per_minute_per_minion",
                "# \"Lose {0}% Life and Energy Shield per Second per Minion\" permyriad_per_minute_to_%_per_second 1"));
        var item = PreviewUnique(repo, "Lose 0.5% Life and Energy Shield per Second per Minion", out var warnings);

        Assert.DoesNotContain(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        Assert.Equal(3000, Assert.Single(item.Mods!).Values[0]);
    }

    // The unveiled hybrid's second line (spell damage) is a stat no plain affix of this base has; its life line was
    // taken by the plain life affix first. The item's life stays the exported line: the hybrid takes a value inside its
    // own roll and the plain affix the rest.
    [Theory]
    [InlineData(15, 15, 0, 15)]
    [InlineData(19, 15, 4, 19)]
    [InlineData(60, 15, 45, 60)]
    public void Preview_HybridWhoseSecondLineAPlainAffixTook_KeepsTheExportedTotal(int life, int hybridLife,
        int plainLife, int total)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", $"""
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'PlainLifeBody', 4001, 1, 1, 1, 0, 10, 70, NULL, 0, 0, '[2]', '[1000]'),
                (9, 'UnveiledLifeAndSpell', 4002, 28, 1, 1, 0, {hybridLife}, {hybridLife}, 3, 20, 20, '[2]', '[0]');
            """);
        var body = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Implicits: 0
            +{life} to maximum Life
            20% increased Spell Damage
            """, "Body Armour", 1, out var warnings);

        Assert.DoesNotContain(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        Assert.Equal(hybridLife, LifeOf(body, "UnveiledLifeAndSpell"));
        Assert.Equal(plainLife, LifeOf(body, "PlainLifeBody"));
        Assert.Equal(total, LifeOf(body, "PlainLifeBody") + LifeOf(body, "UnveiledLifeAndSpell"));
    }

    // The shared hybrid line's edge cases (round 4): the hybrid's roll wider than the line or given in reverse, a line beyond
    // plain maximum plus hybrid, and a negative stat, where "beyond the roll" means more negative.
    [Theory]
    [InlineData("15, 30", "10, 70", "+20 to maximum Life", 20, true)]
    [InlineData("30, 15", "10, 70", "+60 to maximum Life", 60, true)]
    [InlineData("15, 15", "10, 70", "+100 to maximum Life", 100, true)]
    [InlineData("-15, -15", "-70, -10", "-30 to maximum Life", -30, true)]
    [InlineData("-15, -15", "-70, -10", "-15 to maximum Life", -15, true)]
    [InlineData("-15, -15", "-70, -10", "-85 to maximum Life", -85, true)]
    [InlineData("15, 15", "10, 70", "+12 to maximum Life", 12, false)] // below the hybrid's roll: no share, and said so
    public void Preview_SharedHybridLine_EdgeValues_KeepTheExportedTotal(string hybrid, string plain, string lifeLine, int total,
        bool hybridKept)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", $"""
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'PlainLifeBody', 4001, 1, 1, 1, 0, {plain}, NULL, 0, 0, '[2]', '[1000]'),
                (9, 'UnveiledLifeAndSpell', 4002, 28, 1, 1, 0, {hybrid}, 3, 20, 20, '[2]', '[0]');
            """);
        var body = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Implicits: 0
            {lifeLine}
            20% increased Spell Damage
            """, "Body Armour", 1, out var warnings);

        Assert.Equal(total, LifeOf(body, "PlainLifeBody") + LifeOf(body, "UnveiledLifeAndSpell"));
        Assert.Equal(hybridKept, body.Mods!.Any(m => m.Id == "UnveiledLifeAndSpell"));
        if (!hybridKept) Assert.Contains(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
    }

    // Two hybrids and a plain affix share one line (Reaver Axe: plain, Jun and Culling Strike hybrids on one total).
    [Fact]
    public void Preview_TwoHybridsAndAPlainAffixOnOneLine_CountTheLineOnce()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'PlainLifeBody', 4001, 1, 1, 1, 0, 10, 70, NULL, 0, 0, '[2]', '[1000]'),
                (9, 'UnveiledLifeAndSpell', 4002, 28, 1, 1, 0, 15, 15, 3, 20, 20, '[2]', '[0]'),
                (10, 'UnveiledLifeAndCold', 4003, 28, 2, 1, 0, 12, 12, 2, 12, 12, '[2]', '[0]');
            """);
        var body = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Implicits: 0
            +60 to maximum Life
            20% increased Spell Damage
            +12% to Cold Resistance
            """, "Body Armour", 1, out _);

        Assert.Equal(60, LifeOf(body, "PlainLifeBody") + LifeOf(body, "UnveiledLifeAndSpell") + LifeOf(body, "UnveiledLifeAndCold"));
    }

    // A hybrid that two plain affixes could each share a line with, but whose second share falls below its roll, is rejected
    // whole: the share it took from the first plain affix must not stay taken for the next hybrid (the line's remainder).
    [Fact]
    public void Preview_RejectedHybrid_LeavesTheSharedLineWhole_ForTheNextHybrid()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, StatsKey3, Stat3Min, Stat3Max, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'PlainLifeBody', 4001, 1, 2, 1, 0, 10, 70, NULL, 0, 0, NULL, 0, 0, '[2]', '[1000]'),
                (9, 'AUnveiledLifeSpellFire', 4002, 28, 1, 50, 0, 15, 15, 3, 20, 20, 1, 10, 10, '[2]', '[0]'),
                (10, 'UnveiledLifeAndFire', 4003, 28, 2, 1, 0, 12, 12, 1, 30, 30, NULL, 0, 0, '[2]', '[0]'),
                (11, 'PlainSpellBody', 4004, 1, 1, 1, 3, 5, 80, NULL, 0, 0, NULL, 0, 0, '[2]', '[1000]');
            """);
        var body = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Implicits: 0
            +10% to Fire Resistance
            +60 to maximum Life
            10% increased Spell Damage
            """, "Body Armour", 1, out _);

        Assert.Equal(60, LifeOf(body, "PlainLifeBody") + LifeOf(body, "UnveiledLifeAndFire") + LifeOf(body, "AUnveiledLifeSpellFire"));
    }

    // A line at the edge of 32 bits is read in 64: -2147483648 negated in 32 bits wraps to itself, which read as "below the
    // hybrid's roll" and refused a hybrid the line can share.
    [Fact]
    public void Preview_SharedHybridLine_AtThe32BitEdge_DoesNotWrap()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Mods (_row, Id, HASH16, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'PlainLifeBody', 4001, 1, 1, 1, 0, -70, -10, NULL, 0, 0, '[2]', '[1000]'),
                (9, 'UnveiledLifeAndSpell', 4002, 28, 1, 1, 0, -15, -15, 3, 20, 20, '[2]', '[0]');
            """);
        var body = PreviewItem(repo, """
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Item Level: 86
            Implicits: 0
            -2147483648 to maximum Life
            20% increased Spell Damage
            """, "Body Armour", 1, out _);

        Assert.Equal(int.MinValue, LifeOf(body, "PlainLifeBody") + LifeOf(body, "UnveiledLifeAndSpell"));
        Assert.Contains(body.Mods!, m => m.Id == "UnveiledLifeAndSpell");
    }

    static int LifeOf(PobSavedItem item, string id) =>
        item.Mods!.Where(m => m.Id == id).Sum(m => m.Values[0]);

    // The line never shows Hallowing Flame's magnitude; the unique's roll is 20-30.
    [Fact]
    public void Preview_UniqueWhoseRollTheLineNeverShows_TakesTheMiddleOfTheRange()
    {
        string repo = CreateSyntheticRepo();
        AddUniqueLineData(repo, "local_inflict_hallowing_flame_on_hit", "HallowingFlameOnHit", 20, 30,
            StatBlock("local_inflict_hallowing_flame_on_hit", "1|# \"Attacks with this weapon inflict Hallowing Flame on Hit\""));
        var item = PreviewUnique(repo, "Attacks with this weapon inflict Hallowing Flame on Hit", out var warnings);

        Assert.DoesNotContain(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        var mod = Assert.Single(item.Mods!);
        Assert.Equal(("HallowingFlameOnHit", 25), (mod.Id, mod.Values[0]));
    }

    // 3.29 made Lightpoacher's Spirit Charge on Kill a guaranteed 100%; an older export still shows 82%.
    [Fact]
    public void Preview_UniqueWithAnOldRollOutsideItsFixedValue_KeepsTheLineAndFlagsTheValue()
    {
        string repo = CreateSyntheticRepo();
        AddUniqueLineData(repo, "gain_spirit_charge_on_kill_%_chance", "SpiritChargeOnKill", 100, 100,
            StatBlock("gain_spirit_charge_on_kill_%_chance", "1|99 \"{0}% chance to gain a Spirit Charge on Kill\"",
                "100|# \"Gain a Spirit Charge on Kill\""));
        var item = PreviewUnique(repo, "82% chance to gain a Spirit Charge on Kill", out var warnings);

        Assert.DoesNotContain(warnings, w => w.StartsWith("Skipped modifier", StringComparison.Ordinal));
        var mod = Assert.Single(item.Mods!);
        Assert.Equal(("SpiritChargeOnKill", 82), (mod.Id, mod.Values[0]));
        Assert.Contains(warnings, w => w.Contains("beyond the native roll", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_UniqueWithTheSameLineUnchangedFromTheDescription_StillTakesItsOwnValue()
    {
        string repo = CreateSyntheticRepo();
        AddUniqueLineData(repo, "gain_spirit_charge_on_kill_%_chance", "SpiritChargeOnKill", 100, 100,
            StatBlock("gain_spirit_charge_on_kill_%_chance", "1|99 \"{0}% chance to gain a Spirit Charge on Kill\"",
                "100|# \"Gain a Spirit Charge on Kill\""));
        var item = PreviewUnique(repo, "Gain a Spirit Charge on Kill", out var warnings);

        Assert.Empty(warnings);
        Assert.Equal(100, Assert.Single(item.Mods!).Values[0]);
    }
}
