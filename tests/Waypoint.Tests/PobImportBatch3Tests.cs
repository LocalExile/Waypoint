using Waypoint.Pob;

namespace Waypoint.Tests;

// Importer batch 3: gaps the full-corpus run found (cluster-jewel cells, ambiguous bases, catalysts, tinctures, ...).
public sealed partial class PobImportTests
{
    // A Large socket (cell 0) with three Medium sockets (cells 1-3) and, under the middle one, a Small socket (cell 4):
    // PoB names the Medium cell's first child (node 104 -> cell 1), the server opens a Medium cluster's socket on the
    // middle child's grandchild (cell 4).
    string ClusterCellRepo()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO ItemClasses VALUES (5, 'Jewel', 0);
            INSERT INTO BaseItemTypes VALUES
                (6, 'Metadata/Items/Jewels/JewelStr', 'Viridian Jewel', 8201, 1, 1, 0, 5, 0, 1, '[]', '[]', 11),
                (7, 'Metadata/Items/Jewels/JewelPassiveTreeExpansionMedium', 'Medium Cluster Jewel', 8002, 1, 1, 0, 5, 0, 1, '[]', '[]', 21),
                (8, 'Metadata/Items/Jewels/JewelPassiveTreeExpansionLarge', 'Large Cluster Jewel', 8001, 1, 1, 0, 5, 0, 1, '[]', '[]', 21);
            INSERT INTO item_types VALUES
                (6, 'Metadata/Items/Jewels/JewelStr', '["Base","Mods"]', 2, '[]'),
                (7, 'Metadata/Items/Jewels/JewelPassiveTreeExpansionMedium', '["Base","Mods"]', 2, '[]'),
                (8, 'Metadata/Items/Jewels/JewelPassiveTreeExpansionLarge', '["Base","Mods"]', 2, '[]');
            INSERT INTO PassiveSkills VALUES
                (4, 'large_socket', 'Large Socket', 103, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 0, 0, 0, 0, 1, 0, NULL),
                (5, 'medium_socket_a', 'Medium Socket', 104, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 0, 0, 0, 0, 1, 0, NULL),
                (6, 'medium_socket_b', 'Medium Socket', 105, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 0, 0, 0, 0, 1, 0, NULL),
                (7, 'medium_socket_c', 'Medium Socket', 106, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 0, 0, 0, 0, 1, 0, NULL),
                (8, 'small_socket', 'Small Socket', 107, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 0, 0, 0, 0, 1, 0, NULL);
            INSERT INTO PassiveJewelSlots VALUES
                (0, 4, 2, 0, '[0,0,0]', NULL, 0),
                (1, 5, 1, 0, '[0,0,0]', 0, 0),
                (2, 6, 1, 1, '[0,0,0]', 0, 0),
                (3, 7, 1, 2, '[0,0,0]', 0, 0),
                (4, 8, 0, 0, '[0,0,0]', 2, 0);
            """);
        return repo;
    }

    static string ClusterCellXml(string hostBase, string hostRarityName) => $$"""
        <PathOfBuilding>
          <Build className="Witch" level="90" />
          <Tree activeSpec="1">
            <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,103,104">
              <Sockets><Socket nodeId="103" itemId="1" /><Socket nodeId="104" itemId="2" /></Sockets>
            </Spec>
          </Tree>
          <Items activeItemSet="1">
            <Item id="1">
        Rarity: NORMAL
        {{hostBase}}
        Item Level: 84
        Implicits: 0
            </Item>
            <Item id="2">
        Rarity: NORMAL
        Viridian Jewel
        Item Level: 80
        Implicits: 0
            </Item>
            <ItemSet id="1" />
          </Items>
        </PathOfBuilding>
        """;

    [Fact]
    public void Preview_JewelInAMediumClusterSocketMovesToTheMiddleChildsCell()
    {
        var preview = PobBuildImporter.Preview(ClusterCellXml("Medium Cluster Jewel", ""), ClusterCellRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var cells = preview.PreparedBuild!.Inventories[23].Select(p => (int)p.X).OrderBy(x => x).ToArray();
        Assert.Equal([0, 4], cells);
    }

    // The middle child's grandchild cell may already hold another jewel (PoB's Small socket under it, node 107 -> cell 4):
    // the server rejects the moved jewel on load and returns it to the inventory, so the preview says which one is lost.
    [Fact]
    public void Preview_MediumClusterJewelWhoseTargetCellIsTaken_WarnsAndIsALossInStrictMode()
    {
        string xml = ClusterCellXml("Medium Cluster Jewel", "")
            .Replace("nodes=\"100,103,104\"", "nodes=\"100,103,104,107\"")
            .Replace("<Socket nodeId=\"104\" itemId=\"2\" />", "<Socket nodeId=\"104\" itemId=\"2\" /><Socket nodeId=\"107\" itemId=\"3\" />")
            .Replace("<ItemSet id=\"1\" />", "<Item id=\"3\">\nRarity: NORMAL\nViridian Jewel\nItem Level: 80\nImplicits: 0\n</Item>\n<ItemSet id=\"1\" />");

        var preview = PobBuildImporter.Preview(xml, ClusterCellRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var warning = Assert.Single(preview.Warnings, w => w.StartsWith("Jewel ", StringComparison.Ordinal) && w.Contains("cell 4"));
        Assert.Contains("(cell 1)", warning);
        Assert.Contains("another jewel", warning);
        Assert.Contains("returns it to the inventory", warning);
        // The jewel stays where PoB had it (cell 1), the other keeps cell 4.
        Assert.Equal([0, 1, 4], preview.PreparedBuild!.Inventories[23].Select(p => (int)p.X).OrderBy(x => x).ToArray());
        var strict = PobBuildImporter.Preview(xml, ClusterCellRepo(), strict: true);
        Assert.False(strict.Success);
        Assert.Contains(strict.Errors, e => e.Contains("cell 4", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_JewelInALargeClusterSocketKeepsPobsCell()
    {
        var preview = PobBuildImporter.Preview(ClusterCellXml("Large Cluster Jewel", ""), ClusterCellRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var cells = preview.PreparedBuild!.Inventories[23].Select(p => (int)p.X).OrderBy(x => x).ToArray();
        Assert.Equal([0, 1], cells);
    }

    [Theory]
    [InlineData("Medium", "JewelExpansionJewelNodesMedium")]
    [InlineData("Large", "JewelExpansionJewelNodesLarge1")]
    public void Preview_ClusterSocketModKeepsTheVariantOfItsSize(string size, string expected)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", $$"""
            INSERT INTO ItemClasses VALUES (5, 'Jewel', 0);
            INSERT INTO BaseItemTypes VALUES
                (6, 'Metadata/Items/Jewels/JewelPassiveTreeExpansion{{size}}', '{{size}} Cluster Jewel', 8001,
                 1, 1, 0, 5, 0, 1, '[]', '[]', 21);
            INSERT INTO item_types VALUES
                (6, 'Metadata/Items/Jewels/JewelPassiveTreeExpansion{{size}}', '["Base","Mods"]', 2, '[]');
            INSERT INTO Stats VALUES (7, 'local_jewel_expansion_jewels_count', 0, 1);
            INSERT INTO Mods (_row, Id, HASH16, Name, Domain, GenerationType, Level,
                              StatsKey1, Stat1Min, Stat1Max, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'JewelExpansionJewelNodesLarge1', 109, 'of Potential', 21, 3, 1, 7, 1, 1, '[]', '[]'),
                (9, 'JewelExpansionJewelNodesMedium', 110, 'of Potential', 21, 3, 1, 7, 1, 1, '[]', '[]');
            INSERT INTO PassiveSkills VALUES
                (4, 'socket', 'Socket', 103, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 0, 0, 0, 0, 1, 0, NULL);
            INSERT INTO PassiveJewelSlots VALUES (0, 4, {{(size == "Large" ? 2 : 1)}}, 0, '[0,0,0]', NULL, 0);
            INSERT INTO stat_descriptions VALUES
                (6, 'description' || char(10) || '1 local_jewel_expansion_jewels_count' || char(10) || '1' || char(10)
                    || '# "{0} Added Passive Skill is a Jewel Socket"');
            """);
        string xml = $$"""
            <PathOfBuilding>
              <Build className="Witch" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,103">
                  <Sockets><Socket nodeId="103" itemId="1" /></Sockets>
                </Spec>
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Dread Shell
            {{size}} Cluster Jewel
            Item Level: 84
            Implicits: 2
            {crafted}Adds 4 Passive Skills
            {crafted}1 Added Passive Skill is a Jewel Socket
            {crafted}Added Small Passive Skills grant: 12% increased Chaos Damage
                </Item>
                <ItemSet id="1" />
              </Items>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var jewel = Assert.Single(preview.PreparedBuild!.Inventories[23]).Item;
        Assert.Contains(jewel.Mods!, m => m.Id == expected);
        Assert.DoesNotContain(jewel.Mods!, m => m.Id != expected && m.Id.StartsWith("JewelExpansionJewelNodes", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_MagicJewelNamedAfterADivinationCardKeepsTheJewelBase()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO ItemClasses VALUES (5, 'Jewel', 0), (6, 'DivinationCard', 0);
            INSERT INTO BaseItemTypes VALUES
                (6, 'Metadata/Items/Jewels/JewelStr', 'Crimson Jewel', 8201, 1, 1, 0, 5, 0, 1, '[]', '[]', 11),
                (7, 'Metadata/Items/DivinationCards/DivinationCardTheLeviathan', 'The Leviathan', 8202, 1, 1, 0, 6, 0, 1, '[]', '[]', 1);
            INSERT INTO item_types VALUES
                (6, 'Metadata/Items/Jewels/JewelStr', '["Base","Mods"]', 2, '[]'),
                (7, 'Metadata/Items/DivinationCards/DivinationCardTheLeviathan', '["Base","Mods"]', 2, '[]');
            INSERT INTO PassiveSkills VALUES
                (4, 'socket', 'Socket', 103, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 0, 0, 0, 0, 1, 0, NULL);
            INSERT INTO PassiveJewelSlots VALUES (0, 4, NULL, NULL, '[]', NULL, 0);
            """);
        string xml = """
            <PathOfBuilding>
              <Build className="Witch" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,103">
                  <Sockets><Socket nodeId="103" itemId="1" /></Sockets>
                </Spec>
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: MAGIC
            Vivid Crimson Jewel of the Leviathan
            Item Level: 80
            Implicits: 0
                </Item>
                <ItemSet id="1" />
              </Items>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("ambiguous", StringComparison.Ordinal));
        var jewel = Assert.Single(preview.PreparedBuild!.Inventories[23]).Item;
        Assert.Equal(8201u, jewel.Type);
    }

    [Theory]
    [InlineData("+15 to maximum Life", true, true)]
    [InlineData("", false, true)]
    // An uncorrupted item has its own implicit: a line that fits no base is a parse problem, not a replaced implicit, so
    // the base stays ambiguous (and strict mode refuses it) instead of taking the first current base.
    [InlineData("+15 to maximum Life", false, false)]
    public void Preview_BasesOfOneNameWithAReplacedImplicitTakeTheFirstCurrentBase(string implicitText, bool replaced, bool corrupted)
    {
        string repo = CreateSyntheticRepo();
        AddLegacyQuiverBases(repo);
        AddImportData(repo, "client.db", """
            INSERT INTO Mods VALUES
                (15, 'TwoStoneA', 120, '', 1, 3, 1, 7, 8, 10, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (16, 'TwoStoneB', 121, '', 1, 3, 1, 8, 3, 4, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]'),
                (17, 'TwoStoneC', 122, '', 1, 3, 1, 11, 1, 1, NULL, 0, 0, NULL, 0, 0, NULL, 0, 0, '[]', '[]', '[]', '[]', '[]', 0, 0, NULL, '', '[]', 0, '[]', '[]');
            INSERT INTO BaseItemTypes VALUES
                (15, 'Metadata/Items/Quivers/QuiverTwoStone1', 'Two-Stone Quiver', 6015, 2, 3, 0, 5, 0, 20, '[15]', '[]', 1),
                (16, 'Metadata/Items/Quivers/QuiverTwoStone2', 'Two-Stone Quiver', 6016, 2, 3, 0, 5, 0, 20, '[16]', '[]', 1),
                (17, 'Metadata/Items/Quivers/QuiverTwoStone3', 'Two-Stone Quiver', 6017, 2, 3, 0, 5, 0, 20, '[17]', '[]', 1);
            INSERT INTO item_types SELECT _row, Id, '["Base","Mods"]', 2, '[]' FROM BaseItemTypes WHERE _row >= 15;
            """);
        string xml = $$"""
            <PathOfBuilding>
              <Build className="Witch" ascendClassName="None" level="90" />
              <Tree activeSpec="1">
                <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101" />
              </Tree>
              <Items activeItemSet="1">
                <Item id="1">
            Rarity: RARE
            Carrion Grasp
            Two-Stone Quiver
            Item Level: 85
            Implicits: {{(replaced || implicitText.Length > 0 ? 1 : 0)}}
            {{implicitText}}
            {{(corrupted ? "Corrupted" : "")}}
                </Item>
                <ItemSet id="1"><Slot name="Weapon 2" itemId="1" /></ItemSet>
              </Items>
              <Skills activeSkillSet="1"><SkillSet id="1" /></Skills>
            </PathOfBuilding>
            """;

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("\n", preview.Errors.Concat(preview.Warnings)));
        if (!corrupted)
        {
            Assert.False(preview.PreparedBuild!.Inventories.ContainsKey(3));
            Assert.Contains(preview.Warnings, w => w.Contains("ambiguous", StringComparison.Ordinal));
            Assert.DoesNotContain(preview.Warnings, w => w.Contains("replaced implicit", StringComparison.Ordinal));
            var strict = PobBuildImporter.Preview(xml, repo, strict: true);
            Assert.False(strict.Success);
            Assert.Contains(strict.Errors, e => e.Contains("ambiguous", StringComparison.Ordinal));
            return;
        }
        if (!replaced)
        {
            // No implicit shown: nothing says which base, and the implicit would have been shown, so it stays skipped.
            Assert.False(preview.PreparedBuild!.Inventories.ContainsKey(3));
            Assert.Contains(preview.Warnings, w => w.Contains("ambiguous", StringComparison.Ordinal));
            return;
        }
        var item = Assert.Single(preview.PreparedBuild!.Inventories[3]).Item;
        Assert.Equal(6015u, item.Type);
        Assert.Contains(preview.Warnings, w => w.Contains("replaced implicit", StringComparison.Ordinal));
    }

    // Sinistral and Dextral Catalysts raise only the prefixes or only the suffixes; the client's table does not flag them
    // IsCatalyst, and a build naming one used to lose the item ("unknown native catalyst").
    [Theory]
    [InlineData("Sinistral", 1, "IncreasedLifeRing1", 70)]
    [InlineData("Dextral", 2, "IncreasedLifeRing1", 84)]
    public void Preview_NamesThePrefixAndSuffixCatalysts(string catalyst, byte typeRow, string modId, int native)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO BaseItemTypes VALUES
                (6, 'Metadata/Items/Currency/CurrencyJewelleryQualityPrefix', 'Sinistral Catalyst', 9101, 1, 1, 0, 2, 0, 1, '[]', '[]', 1),
                (7, 'Metadata/Items/Currency/CurrencyJewelleryQualitySuffix', 'Dextral Catalyst', 9102, 1, 1, 0, 2, 0, 1, '[]', '[]', 1);
            INSERT INTO ModEffectStats VALUES (1, '[]', 1, 0, 1, 0, 0), (2, '[]', 1, 0, 0, 1, 0);
            INSERT INTO AlternateQualityTypes VALUES
                (1, 'JewelleryPrefixQuality', 'Quality (Prefix Modifiers)', 6, 1, 0),
                (2, 'JewellerySufffixQuality', 'Quality (Suffix Modifiers)', 7, 2, 0);
            """);
        var ring = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Iron Ring
            Item Level: 86
            Catalyst: {catalyst}
            CatalystQuality: 20
            Implicits: 0
            +84 to maximum Life
            """, "Ring 1", 6);
        Assert.Equal((byte)20, ring.Quality);
        Assert.Equal((byte?)typeRow, ring.AlternateQualityType);
        Assert.Equal(native, Assert.Single(ring.Mods!, m => m.Id == modId).Values[0]);
    }

    // A unique tincture: the stat wording comes from PoB, the modifiers from the server's unique definition.
    PobSavedItem UniqueTincture(string lines, string serverMods, out IReadOnlyList<string> warnings)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Stats VALUES
                (7, 'item_rarity_+%_per_toxicity_up_to_100%_from_tincture', 0, 1),
                (8, 'local_tincture_toxicity_rate_+%', 1, 1),
                (9, 'critical_strike_multiplier_+_with_tinctured_weapons', 0, 1);
            INSERT INTO Mods (_row, Id, HASH16, Name, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max) VALUES
                (8, 'TinctureRarityPerToxicityUnique__1', 109, '', 34, 3, 1, 7, 1, 5),
                (9, 'TinctureMultiplierUnique__1', 110, '', 34, 3, 1, 9, 20, 40);
            INSERT INTO BaseItemTypes VALUES
                (6, 'Metadata/Items/Tinctures/Tincture9', 'Oakbranch Tincture', 4009, 1, 2, 3, 3, 0, 18, '[]', '[6]', 34);
            INSERT INTO item_types VALUES (6, 'Metadata/Items/Tinctures/Tincture9', '["Base","Mods","Quality","Tincture"]', 4, '["tincture"]');
            CREATE TABLE Tinctures (_row INTEGER PRIMARY KEY, BaseItem INTEGER);
            INSERT INTO Tinctures VALUES (0, 6);
            INSERT INTO Words VALUES (5, 'Test Brew', '', 906, 6);
            INSERT INTO UniqueStashLayout VALUES (1, 5, 5, 0);
            """);
        AddImportData(repo, "world.db", $"""
            INSERT INTO unique_items (name, base_type, item_level) VALUES ('Test Brew', 'Metadata/Items/Tinctures/Tincture9', 75);
            INSERT INTO unique_item_mods SELECT 'Test Brew', 'Metadata/Items/Tinctures/Tincture9', 0, ord, mod
                FROM (SELECT 0 AS ord, 'TinctureRarityPerToxicityUnique__1' AS mod WHERE {serverMods.Contains("rarity")}
                      UNION ALL SELECT 1, 'TinctureMultiplierUnique__1');
            """);
        return PreviewItem(repo, $"""
            Rarity: UNIQUE
            Test Brew
            Oakbranch Tincture
            Item Level: 75
            Quality: 0
            Implicits: 0
            {lines}
            """, "Flask 2", 11, out warnings);
    }

    [Fact]
    public void Preview_UniqueTinctureReadsTheIncreasedRarityPerManaBurnWording()
    {
        var item = UniqueTincture("""
            5% increased Rarity of Items found per Mana Burn, up to a maximum of 100%
            +30% to Melee Weapon Critical Strike Multiplier
            """, "rarity", out var warnings);

        Assert.Contains(item.Mods!, m => m.Id == "TinctureRarityPerToxicityUnique__1" && m.Values[0] == 5);
        Assert.Contains(item.Mods!, m => m.Id == "TinctureMultiplierUnique__1" && m.Values[0] == 30);
        Assert.DoesNotContain(warnings, w => w.Contains("Skipped", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_UniqueTinctureKeepsItsOtherModifiersWhenTheServerLacksOne()
    {
        var item = UniqueTincture("""
            +30% to Melee Weapon Critical Strike Multiplier
            24% reduced Mana Burn rate
            """, "none", out var warnings);

        Assert.Contains(item.Mods!, m => m.Id == "TinctureMultiplierUnique__1" && m.Values[0] == 30);
        Assert.DoesNotContain(item.Mods!, m => m.Id.Contains("Toxicity", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.StartsWith("Skipped modifier on Oakbranch Tincture", StringComparison.Ordinal)
            && w.Contains("24% reduced Mana Burn rate", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, "", true)]
    [InlineData(1, "Corrupted", false)]
    [InlineData(0, "", false)]
    public void Preview_WarnsWhenAUniqueTheServerHoldsCorruptedIsExportedClean(int serverCorrupted, string exported, bool warns)
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO Words VALUES (5, 'Night''s Hold', '', 906, 6);
            INSERT INTO UniqueStashLayout VALUES (1, 5, 2, 0);
            """);
        AddImportData(repo, "world.db", $"""
            INSERT INTO unique_items (name, base_type, corrupted) VALUES ('Night''s Hold', 'Metadata/Items/Rings/Ring1', {serverCorrupted});
            """);
        var ring = PreviewItem(repo, $"""
            Rarity: UNIQUE
            Night's Hold
            Iron Ring
            Implicits: 0
            {exported}
            """, "Ring 1", 6, out var warnings);

        Assert.Equal(serverCorrupted == 1 || exported.Length > 0, ring.Corrupted);
        Assert.Equal(warns, warnings.Any(w => w.Contains("corrupted in the server's definition", StringComparison.Ordinal)));
    }

    // Build 44f1f0d5ca29: "Upgraded Pernach of the Lion" took the longer name of the divination card "The Lion" for its base
    // and the whole build failed with "The Lion cannot hold the exported 3 sockets".
    [Fact]
    public void Preview_MagicWeaponWhoseSuffixNamesADivinationCardKeepsItsSockets()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO ItemClasses VALUES (5, 'One Hand Mace', 0), (6, 'DivinationCard', 0);
            INSERT INTO BaseItemTypes VALUES
                (6, 'Metadata/Items/Weapons/OneHandWeapons/OneHandMaces/OneHandMace20', 'Pernach', 8301, 2, 3, 0, 5, 0, 64, '[]', '[]', 1),
                (7, 'Metadata/Items/DivinationCards/DivinationCardTheLion', 'The Lion', 8302, 1, 1, 0, 6, 0, 1, '[]', '[]', 1);
            INSERT INTO item_types VALUES
                (6, 'Metadata/Items/Weapons/OneHandWeapons/OneHandMaces/OneHandMace20', '["Base","Weapon","Mods","Quality","Sockets"]', 5, '[]'),
                (7, 'Metadata/Items/DivinationCards/DivinationCardTheLion', '["Base","Mods"]', 2, '[]');
            """);
        var mace = PreviewItem(repo, """
            Rarity: MAGIC
            Upgraded Pernach of the Lion
            Item Level: 85
            Sockets: R-R-R
            Implicits: 0
            """, "Weapon 1 Swap", 14);

        Assert.Equal(8301u, mace.Type);
        Assert.Equal(3, mace.Sockets!.Count);
    }
}
