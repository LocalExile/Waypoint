using Waypoint.Pob;

namespace Waypoint.Tests;

// Newer PoB exports write "Socketed Gems are Supported by Level 20 Faster Attacks Support"; the client's stat
// descriptions (and the IndexableSupportGems table) name the gem without the trailing " Support".
public sealed partial class PobImportTests
{
    // Faster Attacks as a Shaper-item suffix on a body armour, Elemental Army as the one description that really
    // ends in "Support".
    static void AddSocketedSupportData(string repo)
    {
        AddImportData(repo, "client.db", $"""
            INSERT INTO Stats VALUES (7, 'local_display_socketed_gems_get_faster_attacks_level', 1, 0),
                (8, 'local_display_socketed_gems_get_elemental_army_level', 1, 0),
                (9, 'local_random_support_gem_index', 1, 0), (10, 'local_random_support_gem_level', 1, 0);
            INSERT INTO stat_descriptions VALUES
                (20, {Description("description", "\t1 local_display_socketed_gems_get_faster_attacks_level", "\t1",
                    "\t\t# \"Socketed Gems are Supported by Level {0} Faster Attacks\"")}),
                (21, {Description("description", "\t1 local_display_socketed_gems_get_elemental_army_level", "\t1",
                    "\t\t# \"Socketed Gems are Supported by Level {0} Elemental Army Support\"")});
            INSERT INTO Mods (_row, Id, HASH16, Name, Domain, GenerationType, Level, StatsKey1, Stat1Min, Stat1Max,
                StatsKey2, Stat2Min, Stat2Max, SpawnWeight_TagsKeys, SpawnWeight_Values) VALUES
                (8, 'FasterAttacksSuffix', 109, 'of Celerity', 1, 2, 1, 7, 20, 20, NULL, 0, 0, '[2]', '[1000]'),
                (9, 'ElementalArmySuffix', 110, 'of the Army', 1, 2, 1, 8, 20, 20, NULL, 0, 0, '[2]', '[1000]'),
                (10, 'RandomSupportUnique__1', 111, '', 1, 3, 1, 9, 1, 200, 10, 1, 20, '[4]', '[1000]');
            CREATE TABLE IndexableSupportGems (_row INTEGER PRIMARY KEY, "Index" INTEGER, SupportGem INTEGER, Name TEXT);
            INSERT INTO IndexableSupportGems VALUES (0, 77, 248, 'Generosity'), (1, 11, 195, 'Elemental Army');
            """);
    }

    [Theory]
    [InlineData("Socketed Gems are Supported by Level 20 Faster Attacks Support")]
    [InlineData("Socketed Gems are Supported by Level 20 Faster Attacks")]
    public void Preview_SocketedSupportLine_ImportsWithOrWithoutTheSupportSuffix(string line)
    {
        string repo = CreateSyntheticRepo();
        AddSocketedSupportData(repo);
        var body = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Shaper Item
            Item Level: 86
            Implicits: 0
            {line}
            """, "Body Armour", 1, out var warnings);
        Assert.Empty(warnings);
        Assert.Equal("FasterAttacksSuffix", Assert.Single(body.Mods!).Id);
    }

    [Theory]
    [InlineData("Socketed Gems are Supported by Level 20 Elemental Army Support")]
    [InlineData("Socketed Gems are Supported by Level 20 Elemental Army")]
    public void Preview_ElementalArmy_MatchesWhetherOrNotTheLineEndsInSupport(string line)
    {
        string repo = CreateSyntheticRepo();
        AddSocketedSupportData(repo);
        var body = PreviewItem(repo, $"""
            Rarity: RARE
            Dread Shell
            Vaal Regalia
            Shaper Item
            Item Level: 86
            Implicits: 0
            {line}
            """, "Body Armour", 1, out var warnings);
        Assert.Empty(warnings);
        Assert.Equal("ElementalArmySuffix", Assert.Single(body.Mods!).Id);
    }

    [Theory]
    [InlineData("Socketed Gems are Supported by Level 10 Generosity Support")]
    [InlineData("Socketed Gems are Supported by Level 10 Generosity")]
    public void Preview_UniqueRandomSupport_ImportsWithOrWithoutTheSupportSuffix(string line)
    {
        string repo = CreateSyntheticRepo();
        AddSocketedSupportData(repo);
        AddImportData(repo, "world.db", "UPDATE unique_item_mods SET mod='RandomSupportUnique__1';");
        var item = PreviewItem(repo, $"""
            Rarity: UNIQUE
            Eyes of the Greatwolf
            Greatwolf Talisman
            Implicits: 0
            {line}
            """, "Amulet", 5, out var warnings);
        Assert.Empty(warnings);
        var mod = Assert.Single(item.Mods!);
        Assert.Equal("RandomSupportUnique__1", mod.Id);
        Assert.Equal(new[] { 77, 10 }, mod.Values);
    }
}
