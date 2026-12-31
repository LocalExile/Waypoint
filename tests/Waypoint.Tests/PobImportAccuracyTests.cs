using System.Text.Json;
using Microsoft.Data.Sqlite;
using Waypoint.Pob;

namespace Waypoint.Tests;

// What the importer must carry from a PoB build into the save so the server's numbers match PoB's:
// the running auras (the server reserves mana and life for them), the Kitava resistance penalty, and the like.
public sealed partial class PobImportTests
{
    // Aura gems as the client's tables name them: the effect id is the GrantedEffects id the server restores by.
    static void AddAuraGems(string repo)
    {
        string[] names = ["Grace", "Haste", "Hatred", "Envy", "VaalHaste", "HeraldOfIce", "Fireball2",
            "PetrifiedBlood", "BloodAndSand", "FleshAndStone", "VaalImpurityOfLightning", "PurityOfLightning"];
        var sql = new System.Text.StringBuilder();
        sql.AppendLine("INSERT INTO BaseItemTypes VALUES");
        var rows = new List<string>();
        for (int i = 0; i < names.Length; i++)
            rows.Add($"({6 + i}, 'Metadata/Items/Gems/SkillGem{names[i]}', '{Display(names[i])}', {7100 + i}, 1, 1, 4, 4, 0, 1, '[]', '[]', 1)");
        sql.AppendLine(string.Join(",\n", rows) + ";");
        sql.AppendLine("INSERT INTO item_types VALUES");
        sql.AppendLine(string.Join(",\n", names.Select((n, i) =>
            $"({6 + i}, 'Metadata/Items/Gems/SkillGem{n}', '[\"Base\",\"Quality\",\"SkillGem\"]', 3, '[]')")) + ";");
        sql.AppendLine("INSERT INTO GrantedEffects VALUES");
        sql.AppendLine(string.Join(",\n", names.Select((n, i) => $"({1 + i}, '{n}', 0, 1)")) + ";");
        sql.AppendLine("INSERT INTO GemEffects VALUES");
        // A Vaal gem's second granted effect is its base skill, as in the client's GemEffects.
        sql.AppendLine(string.Join(",\n", names.Select((n, i) =>
            $"({1 + i}, '{n}', '{Display(n)}', {1 + i}, {(VaalBase(n) is { } b ? 1 + Array.IndexOf(names, b) : "NULL")})")) + ";");
        sql.AppendLine("INSERT INTO SkillGems VALUES");
        sql.AppendLine(string.Join(",\n", names.Select((n, i) =>
            $"({1 + i}, {6 + i}, 0, '[{1 + i}]', 0, {(VaalBase(n) is not null ? 1 : 0)}, NULL, 2)")) + ";");
        AddImportData(repo, "client.db", sql.ToString());

        static string? VaalBase(string id) => id switch { "VaalHaste" => "Haste", "VaalImpurityOfLightning" => "PurityOfLightning", _ => null };

        static string Display(string id) => id switch
        {
            "VaalHaste" => "Vaal Haste", "VaalImpurityOfLightning" => "Vaal Impurity of Lightning",
            "PurityOfLightning" => "Purity of Lightning", "HeraldOfIce" => "Herald of Ice", "Fireball2" => "Fireball Two",
            "PetrifiedBlood" => "Petrified Blood", "BloodAndSand" => "Blood and Sand", "FleshAndStone" => "Flesh and Stone", _ => id,
        };
    }

    // The curses, the Blasphemy support and Spellslinger, on the rows after AddAuraGems' (call it first; not together with AddEnergyBladeData, which uses rows 20-26 of the
    // base item table).
    static void AddCurseGems(string repo)
    {
        (string Id, string Name, int Support)[] gems =
            [("TemporalChains", "Temporal Chains", 0), ("Despair", "Despair", 0), ("SupportBlasphemy", "Blasphemy Support", 1),
             ("Spellslinger", "Spellslinger", 0)];
        var sql = new System.Text.StringBuilder();
        string Join(Func<(string Id, string Name, int Support), int, string> row) =>
            string.Join(",\n", gems.Select((g, i) => row(g, i)));
        sql.AppendLine("INSERT INTO BaseItemTypes VALUES");
        sql.AppendLine(Join((g, i) =>
            $"({18 + i}, 'Metadata/Items/Gems/{(g.Support == 1 ? "SupportGem" : "SkillGem")}{g.Id}', '{g.Name}', {7300 + i}, 1, 1, 4, 4, 0, 1, '[]', '[]', 1)") + ";");
        sql.AppendLine("INSERT INTO item_types VALUES");
        sql.AppendLine(Join((g, i) =>
            $"({18 + i}, 'Metadata/Items/Gems/{(g.Support == 1 ? "SupportGem" : "SkillGem")}{g.Id}', '[\"Base\",\"Quality\",\"SkillGem\"]', 3, '[]')") + ";");
        sql.AppendLine("INSERT INTO GrantedEffects VALUES");
        sql.AppendLine(Join((g, i) => $"({13 + i}, '{g.Id}', {g.Support}, 1)") + ";");
        sql.AppendLine("INSERT INTO GemEffects VALUES");
        sql.AppendLine(Join((g, i) => $"({13 + i}, '{g.Id}', '{g.Name}', {13 + i}, NULL)") + ";");
        sql.AppendLine("INSERT INTO SkillGems VALUES");
        sql.AppendLine(Join((g, i) => $"({13 + i}, {18 + i}, {g.Support}, '[{13 + i}]', 0, 0, NULL, 2)") + ";");
        AddImportData(repo, "client.db", sql.ToString());
    }

    static string AuraBuildXml(string config = "", string groups = "", int level = 90, string bandit = "None") => $$"""
        <PathOfBuilding>
          <Build className="Witch" ascendClassName="None" level="{{level}}" bandit="{{bandit}}" />
          {{config}}
          <Tree activeSpec="1">
            <Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101" />
          </Tree>
          <Items activeItemSet="1">
            <Item id="1">
        Rarity: RARE
        Dread Shell
        Vaal Regalia
        Item Level: 86
        Sockets: B-B-B-B-B-B
        Implicits: 0
        +80 to maximum Life
            </Item>
            <ItemSet id="1">
              <Slot name="Body Armour" itemId="1" />
            </ItemSet>
          </Items>
          <Skills activeSkillSet="1">
            <SkillSet id="1">
              {{groups}}
            </SkillSet>
          </Skills>
        </PathOfBuilding>
        """;

    const string AuraGroups = """
        <Skill slot="Body Armour" enabled="true">
          <Gem nameSpec="Grace" skillId="Grace" level="20" quality="0" enabled="true" />
          <Gem nameSpec="Hatred" skillId="Hatred" level="20" quality="0" enabled="false" />
        </Skill>
        <Skill slot="Body Armour" enabled="true">
          <Gem nameSpec="Vaal Haste" skillId="VaalHaste" level="20" quality="0" enabled="true" enableGlobal2="true" />
        </Skill>
        <Skill slot="Body Armour" enabled="false">
          <Gem nameSpec="Herald of Ice" skillId="HeraldOfIce" level="20" quality="0" enabled="true" />
        </Skill>
        <Skill slot="Body Armour" source="Item:5:Some Helmet" enabled="true">
          <Gem nameSpec="Envy" skillId="Envy" level="20" quality="0" enabled="true" />
        </Skill>
        """;

    [Fact]
    public void Preview_SavesEnabledAurasOnly_VaalMappedToBase()
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);

        var preview = PobBuildImporter.Preview(AuraBuildXml(groups: AuraGroups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        // Enabled Grace and Vaal Haste (as Haste) only: Hatred is a disabled gem, Herald of Ice sits in a disabled
        // group and Envy comes from an item.
        Assert.Equal(["Grace", "Haste"], preview.PreparedBuild!.ActiveAuras);
        Assert.False(preview.PreparedBuild.PetrifiedBlood);
        Assert.Null(preview.PreparedBuild.Stance);
    }

    [Fact]
    public void Preview_WarnsWhenAnItemGrantsAnAura_TheServerCannotRestoreIt()
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);

        var preview = PobBuildImporter.Preview(AuraBuildXml(groups: AuraGroups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        // Envy comes from an item in an enabled group; Hatred (disabled gem) and Herald of Ice (disabled group) do not warn.
        var warning = Assert.Single(preview.Warnings, w => w.Contains("Envy", StringComparison.Ordinal));
        Assert.Contains("cannot restore", warning);
        Assert.Contains("item", warning);
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("Hatred") || w.Contains("Herald of Ice"));
        Assert.Equal(["Grace", "Haste"], preview.PreparedBuild!.ActiveAuras);
    }

    [Fact]
    public void Preview_WarnsWhenAutoexertionIsEnabled_TheServerCannotRestoreIt()
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        string groups = """
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Autoexertion" skillId="Autoexertion" level="20" quality="0" enabled="true" />
              <Gem nameSpec="Seismic Cry" skillId="SeismicCry" level="20" quality="0" enabled="true" />
            </Skill>
            <Skill slot="Body Armour" enabled="false">
              <Gem nameSpec="Autoexertion" skillId="Autoexertion" level="20" quality="0" enabled="true" />
            </Skill>
            """;

        var preview = PobBuildImporter.Preview(AuraBuildXml(groups: groups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        // One warning, for the enabled group only; it names the gem.
        var warning = Assert.Single(preview.Warnings, w => w.Contains("Autoexertion", StringComparison.Ordinal)
            && w.Contains("cannot restore", StringComparison.Ordinal));
        Assert.Contains("Seismic Cry", warning);
    }

    [Theory]
    [InlineData("""enableGlobal1="false" enableGlobal2="true" """, "Haste", "VaalHaste", "Vaal Haste", new[] { "Haste" })]
    [InlineData("""enableGlobal1="true" enableGlobal2="false" """, "Haste", "VaalHaste", "Vaal Haste", new string[0])]
    [InlineData("""enableGlobal1="false" enableGlobal2="false" """, "Haste", "VaalHaste", "Vaal Haste", new string[0])]
    [InlineData("", "Haste", "VaalHaste", "Vaal Haste", new string[0])]
    [InlineData("""enableGlobal2="true" """, "PurityOfLightning", "VaalImpurityOfLightning",
        "Vaal Impurity of Lightning", new[] { "PurityOfLightning" })]
    [InlineData("""enableGlobal2="false" """, "PurityOfLightning", "VaalImpurityOfLightning",
        "Vaal Impurity of Lightning", new string[0])]
    public void Preview_VaalGem_SavesItsBaseAuraOnlyWhenTheBuildEnablesTheSecondEffect(
        string flags, string _, string skillId, string name, string[] expected)
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        string groups = $"""
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="{name}" skillId="{skillId}" level="20" quality="0" enabled="true" {flags}/>
            </Skill>
            """;

        var preview = PobBuildImporter.Preview(AuraBuildXml(groups: groups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.Equal(expected, preview.PreparedBuild!.ActiveAuras ?? []);
    }

    [Theory]
    [InlineData(null, "Blood", "BloodStance")]
    [InlineData("SAND", "Sand", "SandStance")]
    public void Preview_PetrifiedBloodAndBloodAndSand_SetTheFlagAndTheStance(string? choice, string stance, string runtimeId)
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        string groups = """
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Petrified Blood" skillId="PetrifiedBlood" level="20" quality="0" enabled="true" />
              <Gem nameSpec="Blood and Sand" skillId="BloodAndSand" level="20" quality="0" enabled="true" />
              <Gem nameSpec="Flesh and Stone" skillId="FleshAndStone" level="20" quality="0" enabled="false" />
            </Skill>
            """;
        string config = choice is null ? "" : $"""<Config activeConfigSet="1"><ConfigSet id="1"><Input name="bloodSandStance" string="{choice}" /></ConfigSet></Config>""";

        var preview = PobBuildImporter.Preview(AuraBuildXml(config, groups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.True(preview.PreparedBuild!.PetrifiedBlood);
        Assert.Equal(stance, preview.PreparedBuild.Stance);
        Assert.Equal([runtimeId], preview.PreparedBuild.ActiveAuras);
    }

    [Fact]
    public void Preview_AurasKeepOnePerKind_InGroupOrder()
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        string groups = """
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Haste" skillId="Haste" level="20" quality="0" enabled="true" />
              <Gem nameSpec="Fireball" skillId="Fireball" level="20" quality="0" enabled="true" />
            </Skill>
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Vaal Haste" skillId="VaalHaste" level="20" quality="0" enabled="true" enableGlobal2="true" />
              <Gem nameSpec="Grace" skillId="Grace" level="20" quality="0" enabled="true" />
            </Skill>
            """;

        var preview = PobBuildImporter.Preview(AuraBuildXml(groups: groups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.Equal(["Haste", "Grace"], preview.PreparedBuild!.ActiveAuras);
    }

    // The server reserves for a hex only through a Blasphemy support in its gem's group (SupportedReservationCost returns
    // null for a hex without one), so a curse that a build casts or triggers must not become an aura it never ran.
    [Fact]
    public void Preview_CurseWithoutBlasphemy_IsNoAura_ButWithBlasphemyItIs()
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        AddCurseGems(repo);
        string groups = """
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Fireball" skillId="Fireball" level="20" quality="0" enabled="true" />
              <Gem nameSpec="Temporal Chains" skillId="TemporalChains" level="20" quality="0" enabled="true" />
              <Gem nameSpec="Despair" skillId="Despair" level="20" quality="0" enabled="true" />
            </Skill>
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Blasphemy" skillId="SupportBlasphemy" level="20" quality="0" enabled="true" />
              <Gem nameSpec="Despair" skillId="Despair" level="20" quality="0" enabled="true" />
            </Skill>
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Grace" skillId="Grace" level="20" quality="0" enabled="true" />
            </Skill>
            """;

        var preview = PobBuildImporter.Preview(AuraBuildXml(groups: groups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        // Temporal Chains and the first Despair have no Blasphemy: not saved. The second group's Despair has one.
        Assert.Equal(["Despair", "Grace"], preview.PreparedBuild!.ActiveAuras);
    }

    [Fact]
    public void Preview_CurseGroupWithADisabledBlasphemy_IsNoAura()
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        AddCurseGems(repo);
        string groups = """
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Blasphemy" skillId="SupportBlasphemy" level="20" quality="0" enabled="false" />
              <Gem nameSpec="Temporal Chains" skillId="TemporalChains" level="20" quality="0" enabled="true" />
            </Skill>
            """;

        var preview = PobBuildImporter.Preview(AuraBuildXml(groups: groups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.Null(preview.PreparedBuild!.ActiveAuras);
    }

    // The server keeps one saved entry per family (AuraCatalog.Restore walks saved.DistinctBy(RestoreFamily)) and restores
    // every Spellslinger gem the character carries from that one entry ("Several Spellslingers run side by side: each one
    // that fits comes back"), so a second entry would change nothing: two enabled setups save one "Spellslinger".
    [Fact]
    public void Preview_SeveralSpellslingerSetups_SaveOneEntry_TheServerRestoresEveryInstance()
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        AddCurseGems(repo);
        string groups = """
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Spellslinger" skillId="Spellslinger" level="20" quality="0" enabled="true" />
            </Skill>
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Grace" skillId="Grace" level="20" quality="0" enabled="true" />
            </Skill>
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Spellslinger" skillId="Spellslinger" level="20" quality="0" enabled="true" />
            </Skill>
            """;

        var preview = PobBuildImporter.Preview(AuraBuildXml(groups: groups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.Equal(["Spellslinger", "Grace"], preview.PreparedBuild!.ActiveAuras);
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("Spellslinger", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_NoAuras_LeavesTheListEmpty()
    {
        string repo = CreateSyntheticRepo();
        var preview = PobBuildImporter.Preview(AuraBuildXml(), repo);
        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.Null(preview.PreparedBuild!.ActiveAuras);
    }

    // A node the 3.29 tree lacks is not skipped: the import is refused. The warning for another tree version says so.
    [Fact]
    public void Preview_Non329TreeVersion_WarningSaysAMissingNodeRefusesTheImport_NotThatItIsSkipped()
    {
        var preview = PobBuildImporter.Preview(AuraBuildXml().Replace("treeVersion=\"3_29\"", "treeVersion=\"3_30\"", StringComparison.Ordinal),
            CreateSyntheticRepo());
        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var warning = Assert.Single(preview.Warnings, w => w.Contains("3_30", StringComparison.Ordinal));
        Assert.Contains("refused", warning);
        Assert.Contains("absent from 3.29", warning);
        Assert.DoesNotContain("nodes, masteries", warning);
    }

    [Fact]
    public void Apply_WritesActiveAurasToRelationalAndLegacySaves()
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        var (_, charId, _) = SeedRelationalSplitDb(repo);
        var prepared = PobBuildImporter.Preview(AuraBuildXml(groups: AuraGroups), repo).PreparedBuild!;
        prepared = prepared with { PetrifiedBlood = true, Stance = "Sand" };

        PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared);

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(repo, "data", "characters.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT active_auras, petrified_blood, stance FROM character_saves WHERE name = 'HeroOne'";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(["Grace", "Haste"], JsonSerializer.Deserialize<string[]>(r.GetString(0))!);
        Assert.Equal(1L, r.GetInt64(1));
        Assert.Equal("Sand", r.GetString(2));

        string legacyRepo = CreateSyntheticRepo();
        AddAuraGems(legacyRepo);
        SeedLegacyJsonDb(legacyRepo);
        var legacy = PobBuildImporter.Preview(AuraBuildXml(groups: AuraGroups), legacyRepo).PreparedBuild!;
        PobSaveApplier.Apply(legacyRepo, "LegacyAcc", "LegacyChar", legacy with { PetrifiedBlood = true, Stance = "Blood" });
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(legacyRepo, "data", "saves.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        db.Open();
        using var q = db.CreateCommand();
        q.CommandText = "SELECT save FROM characters WHERE name = 'LegacyChar'";
        using var doc = JsonDocument.Parse((string)q.ExecuteScalar()!);
        Assert.Equal(["Grace", "Haste"], doc.RootElement.GetProperty("ActiveAuras").EnumerateArray().Select(e => e.GetString()));
        Assert.True(doc.RootElement.GetProperty("PetrifiedBlood").GetBoolean());
        Assert.Equal("Blood", doc.RootElement.GetProperty("Stance").GetString());
    }

    // A pin of the importer's COPY of LocalExile's AuraCatalog.BuffRows keys (src/GameServer.Gateway/Combat/AuraCatalog.cs, minus
    // its stance sources), not a contract with the server: it fails only when PobAuras.Families is edited without this list,
    // and a change to the server's BuffRows cannot fail it. To re-sync after a server change, read the new BuffRows keys
    // there and update PobAuras.Families and this list together. The same goes for the hex list, the Blasphemy supports and
    // the Energy Blade stand-in rule, which have no pin at all.
    [Fact]
    public void PobAuras_Families_PinsTheImportersCopyOfTheServersAuraList()
    {
        string[] expected =
        [
            "PurityOfElements", "PurityOfFire", "PurityOfIce", "PurityOfLightning", "Clarity", "Vitality", "Precision",
            "Haste", "Determination", "Grace", "Discipline", "Anger", "Hatred", "Wrath", "Zealotry", "Malevolence", "Envy",
            "Pride", "TemporalChains", "ElementalWeakness", "Flammability", "Frostbite", "Conductivity", "Enfeeble",
            "Vulnerability", "Punishment", "Despair", "ArcticArmour", "TempestShield", "ManaInfusedStaff", "Spellslinger",
            "HeraldOfAsh", "HeraldOfIce", "HeraldOfThunder", "HeraldOfPurity", "HeraldOfAgony", "HeraldOfTheBreach",
            "SummonSkitterbots", "TemporalRift", "CatAspect", "AspectOfTheAvian", "AspectOfTheSpider", "AspectOfTheCrab",
        ];
        Assert.Equal(43, expected.Length);
        Assert.Equal(expected.Order(StringComparer.Ordinal), PobAuras.AllFamilies.Order(StringComparer.Ordinal));
        Assert.All(expected, id => Assert.NotNull(PobAuras.Aura(id == "CatAspect" ? "AspectOfTheCat" : id)));
        // The stance skills are the sources' own, never saved as aura ids.
        Assert.All(new[] { "BloodStance", "SandStance", "BloodAndSand", "FleshAndStone" }, id => Assert.Null(PobAuras.Aura(id)));
    }

    [Theory]
    [InlineData("Vaal Haste", "VaalHaste", "Haste")]
    [InlineData("Vaal Grace", "VaalGrace", "Grace")]
    [InlineData("Vaal Impurity of Ice", "VaalImpurityOfIce", "PurityOfIce")]
    [InlineData("Vaal Impurity of Lightning", "VaalImpurityOfLightning", "PurityOfLightning")]
    [InlineData("Vaal Clarity", "VaalClarity", "Clarity")]
    [InlineData("Aspect of the Cat", "AspectOfTheCat", "AspectOfTheCat")]
    [InlineData("Vaal Arc", "VaalArc", null)]
    [InlineData("Fireball", "Fireball", null)]
    public void PobAuras_MapsVaalGemsToTheirBaseAura(string _, string effect, string? expected) =>
        Assert.Equal(expected, PobAuras.Aura(effect));

    // -----------------------------------------------------------------------
    // Kitava's resistance penalty: the server takes it from quest flags, PoB from its Config tab
    // -----------------------------------------------------------------------

    static string ConfigWith(string? input) => input is null
        ? "<Config activeConfigSet=\"1\"><ConfigSet id=\"1\"><Input name=\"bandit\" string=\"None\" /></ConfigSet></Config>"
        : $"<Config activeConfigSet=\"1\"><ConfigSet id=\"1\"><Input name=\"resistancePenalty\" number=\"{input}\" /></ConfigSet></Config>";

    [Theory]
    [InlineData(null, -60, new[] { "a5q6-CompletedBoss", "a10q3-UsedRewardBook" })] // PoB's default is the Act 10 penalty
    [InlineData("-60", -60, new[] { "a5q6-CompletedBoss", "a10q3-UsedRewardBook" })]
    [InlineData("-30", -30, new[] { "a5q6-CompletedBoss" })]
    [InlineData("0", 0, null)]
    public void Preview_KitavaFlagsFollowTheBuildsResistancePenalty(string? setting, int penalty, string[]? expected)
    {
        string xml = AuraBuildXml(config: ConfigWith(setting));
        var preview = PobBuildImporter.Preview(xml, CreateSyntheticRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        // What the importer read from the Config tab, not only the flags: a build that sets 0 must come out as 0 and not as
        // PoB's default -60 (the "0" row alone would also pass for an importer that never reads the setting).
        Assert.Equal(penalty, PobParser.Parse(xml).ResistancePenalty);
        Assert.Equal(expected, preview.PreparedBuild!.QuestFlags);
    }

    [Fact]
    public void Preview_NoConfigTab_AssumesTheActTenPenalty()
    {
        var preview = PobBuildImporter.Preview(AuraBuildXml(), CreateSyntheticRepo());
        Assert.Equal(["a5q6-CompletedBoss", "a10q3-UsedRewardBook"], preview.PreparedBuild!.QuestFlags);
    }

    static string? ScalarOf(string repo, string database, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(repo, "data", database), Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() as string;
    }

    // The passive points a quest flag gives: QuestStaticRewards column 1 (LocalExile's docs/game/campaign-quests.md), here a
    // few of its rows, in the client's QuestFlags order. Written out here on purpose, as the table of the test's client.db:
    // the importer must read the points from that table, not from a list of its own.
    static readonly (string Flag, int Points)[] QuestTable =
    [
        ("a1q6-UsedRewardBook", 1), ("a1q7-UsedRewardBook", 1), ("a1q9-UsedRewardBook", 1), ("a2q5-UsedRewardBook", 1),
        ("a2q7-QuestRewardTaken", 1), ("a3q11-UsedRewardBook", 1), ("a3q9-UsedRewardBook", 1), ("a4q6-UsedRewardBook", 1),
        ("a10q3-UsedRewardBook", 2), ("a2q1-QuestRewardTaken", 0), ("EndGameAvailable", 0),
    ];

    static void AddQuestRewardData(string repo) => AddImportData(repo, "client.db",
        "CREATE TABLE QuestFlags (_row INTEGER, Id TEXT, HASH32 INTEGER); "
        + "CREATE TABLE QuestStaticRewards (_row INTEGER, QuestFlag INTEGER, __col1 INTEGER); "
        + string.Concat(QuestTable.Select((q, i) =>
            $"INSERT INTO QuestFlags VALUES ({i}, '{q.Flag}', 0); INSERT INTO QuestStaticRewards VALUES ({i}, {i}, {q.Points}); ")));

    // What the server does with the flags before it counts the points (ImportedProgress.Normalize): an imported bandit choice
    // takes the other bandit reward flags away and puts its own on (Eramir's is a2q7-QuestRewardTaken, a point).
    static int ServerQuestPoints(IEnumerable<string> flags, string bandit = "None")
    {
        var set = flags.ToHashSet();
        string[] reward = ["a2q1-QuestRewardTaken", "a2q2-QuestRewardTaken", "a2q3-QuestRewardTaken", "a2q7-QuestRewardTaken"];
        int choice = Array.IndexOf(new[] { "Kraityn", "Alira", "Oak", "Eramir" }, bandit);
        if (choice >= 0) { set.ExceptWith(reward); set.Add(reward[choice]); }
        return set.Sum(f => QuestTable.FirstOrDefault(q => q.Flag == f).Points);
    }

    // The server loads the save with ExtraPassivePoints = max(0, needed - quest points) (ImportedProgress.Normalize), and the
    // character's budget is the level's points + that + the quest points. The test reads what the importer wrote (the needed
    // figure from the module data, the flags from the quest flags), works the server's budget out and asserts the importer's
    // note names exactly the points that stay unspent. At level 1 the two-node build needs 1 point beyond the level's, at
    // level 80 it needs none.
    [Theory]
    [InlineData(1, "0", "[]", 1, 0)]                          // no Act 10 flag: the server adds the 1 point the build needs
    [InlineData(1, "-60", "[]", 1, 1)]                        // needs 1, the Act 10 flag gives 2: 1 spare
    [InlineData(1, "-60", "[\"a1q6-UsedRewardBook\"]", 1, 2)] // needs 1, the character's book + the flag give 3: 2 spare
    [InlineData(80, "-60", "[]", 0, 2)]                        // needs 0: both of the flag's points stay unspent
    [InlineData(80, "-60", "[\"a1q6-UsedRewardBook\"]", 0, 3)]
    // Books of later acts: four of them, no Act 10 flag, give 4 points the build does not need.
    [InlineData(80, "-30", "[\"a2q5-UsedRewardBook\",\"a3q11-UsedRewardBook\",\"a3q9-UsedRewardBook\",\"a4q6-UsedRewardBook\"]", 0, 4)]
    // Eramir's reward flag, which the server puts on for an Eramir build, is a point too: with Lani's book 3 points.
    [InlineData(80, "-60", "[]", 0, 3, "Eramir")]
    [InlineData(1, "-60", "[]", 1, 2, "Eramir")]
    // Another bandit takes a saved Eramir flag away again, so its point is not counted.
    [InlineData(80, "-30", "[\"a2q7-QuestRewardTaken\"]", 0, 0, "Alira")]
    public void Apply_AddsKitavaFlags_TheServersPassiveBudgetKeepsWhatTheBuildNeeds_AndTheSpareIsSaid(
        int level, string setting, string existingFlags, int expectedNeeded, int expectedSpare, string bandit = "None")
    {
        string repo = CreateSyntheticRepo();
        AddQuestRewardData(repo);
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", $"UPDATE character_saves SET quest_flags = '{existingFlags}' WHERE name = 'HeroOne'");
        var preview = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith(setting), level: level, bandit: bandit), repo);
        Assert.True(preview.Success, string.Join("; ", preview.Errors));

        var result = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", preview.PreparedBuild!);

        var flags = JsonSerializer.Deserialize<string[]>(ScalarOf(repo, "characters.db",
            "SELECT quest_flags FROM character_saves WHERE name = 'HeroOne'")!)!;
        int needed = int.Parse(ScalarOf(repo, "characters.db",
            "SELECT value FROM character_module_data WHERE key = 'Game.ImportedPassiveExtra'")!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expectedNeeded, needed); // the importer's own figure for this build
        int quest = ServerQuestPoints(flags, bandit);
        int serverExtra = Math.Max(0, needed - quest);
        // The character's points beyond the level's: never fewer than the build needs; the surplus is what the note names.
        Assert.True(serverExtra + quest >= needed);
        Assert.Equal(expectedSpare, serverExtra + quest - needed);
        var note = result.Warnings!.SingleOrDefault(w => w.StartsWith("Passive points:", StringComparison.Ordinal));
        if (expectedSpare == 0) Assert.Null(note);
        else
        {
            Assert.NotNull(note);
            Assert.Contains($"{expectedSpare} point(s) stay unspent", note);
            Assert.Contains($"has {quest} passive point(s)", note);
        }
    }

    // Without the client's reward tables the server gives no quest points either (QuestStaticRewards.Load), so no note.
    [Fact]
    public void Apply_WithoutTheClientsQuestRewardTables_SaysNothingAboutSparePoints()
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith("-60"), level: 80), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared);

        Assert.DoesNotContain(result.Warnings!, w => w.StartsWith("Passive points:", StringComparison.Ordinal));
    }

    // A flag the character already has is campaign progress: the import never removes it, so a build set to a smaller
    // penalty ends with the character's bigger one, and the result says so.
    [Theory]
    [InlineData("0", "[\"a10q3-UsedRewardBook\"]", "the build assumes 0% but 'HeroOne' already has a10q3-UsedRewardBook", "-30%")]
    [InlineData("-30", "[\"a10q3-UsedRewardBook\"]", "the build assumes -30% but", "-60%")]
    [InlineData("0", "[\"a5q6-CompletedBoss\"]", "the build assumes 0% but 'HeroOne' already has a5q6-CompletedBoss", "-30%")]
    public void Apply_BuildWithASmallerPenalty_KeepsTheCharactersKitavaFlags_AndWarns(
        string setting, string existingFlags, string expectedText, string actual)
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", $"UPDATE character_saves SET quest_flags = '{existingFlags}' WHERE name = 'HeroOne'");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith(setting)), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared);

        var flags = JsonSerializer.Deserialize<string[]>(ScalarOf(repo, "characters.db",
            "SELECT quest_flags FROM character_saves WHERE name = 'HeroOne'")!)!;
        Assert.All(JsonSerializer.Deserialize<string[]>(existingFlags)!, f => Assert.Contains(f, flags));
        var warning = Assert.Single(result.Warnings!, w => w.StartsWith("Kitava resistance penalty:", StringComparison.Ordinal));
        Assert.Contains(expectedText, warning);
        Assert.EndsWith($"so the character has {actual}.", warning);
    }

    [Theory]
    [InlineData("-60", "[\"a10q3-UsedRewardBook\"]")]
    [InlineData("-30", "[\"a5q6-CompletedBoss\"]")]
    [InlineData("0", "[\"a1q6-UsedRewardBook\"]")]
    public void Apply_BuildWithTheCharactersPenalty_RaisesNoKitavaWarning(string setting, string existingFlags)
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", $"UPDATE character_saves SET quest_flags = '{existingFlags}' WHERE name = 'HeroOne'");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith(setting)), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared);

        Assert.DoesNotContain(result.Warnings!, w => w.StartsWith("Kitava resistance penalty:", StringComparison.Ordinal));
    }

    // The server never saves the Atlas copy of EndGameAvailable every character is given at login (Progression: it is the
    // flags minus the saved ones), and a saved one counts for Act 10's -30 (Player.ResistancePenaltyAct10): the character
    // killed Kitava in Act 10. A 0% or -30% build over it ends at -30% / -60%, and the result says so.
    [Theory]
    [InlineData("0", "the build assumes 0% but 'HeroOne' already has EndGameAvailable", "-30%")]
    [InlineData("-30", "the build assumes -30% but 'HeroOne' already has EndGameAvailable, a5q6-CompletedBoss", "-60%")]
    public void Apply_CharacterWithASavedEndGameAvailable_CountsItAsTheActTenPenalty(string setting, string expectedText, string actual)
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", "UPDATE character_saves SET quest_flags = '[\"EndGameAvailable\"]' WHERE name = 'HeroOne'");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith(setting)), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared);

        var warning = Assert.Single(result.Warnings!, w => w.StartsWith("Kitava resistance penalty:", StringComparison.Ordinal));
        Assert.Contains(expectedText, warning);
        Assert.EndsWith($"so the character has {actual}.", warning);
        // Never added to or taken from the saved flags.
        Assert.Contains("EndGameAvailable", ScalarOf(repo, "characters.db", "SELECT quest_flags FROM character_saves WHERE name = 'HeroOne'")!);
    }

    [Fact]
    public void Apply_BuildAt60_OverASavedEndGameAvailable_RaisesNoKitavaWarning()
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", "UPDATE character_saves SET quest_flags = '[\"EndGameAvailable\"]' WHERE name = 'HeroOne'");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith("-60")), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared);

        Assert.DoesNotContain(result.Warnings!, w => w.StartsWith("Kitava resistance penalty:", StringComparison.Ordinal));
    }

    // Strict mode turns what the build loses into a refusal. A Kitava penalty bigger than the build's, and a missing
    // quest_flags column, are found from the character's own flags, so they are checked before anything is written.
    static string WrittenState(string repo) => ScalarOf(repo, "characters.db",
        "SELECT (SELECT COUNT(*) FROM meta WHERE key LIKE 'character-build-backup/%') || '|' || "
        + "(SELECT quest_flags FROM character_saves WHERE name = 'HeroOne') || '|' || (SELECT passives FROM character_saves WHERE name = 'HeroOne')")
        ?? "";

    [Theory]
    [InlineData("0", "[\"a5q6-CompletedBoss\"]")]
    [InlineData("-30", "[\"a10q3-UsedRewardBook\"]")]
    [InlineData("0", "[\"EndGameAvailable\"]")]
    public void Apply_Strict_WithAKitavaPenaltyBiggerThanTheBuilds_RefusesAndWritesNothing(string setting, string existingFlags)
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", $"UPDATE character_saves SET quest_flags = '{existingFlags}' WHERE name = 'HeroOne'");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith(setting)), repo, strict: true).PreparedBuild!;
        string before = WrittenState(repo);

        var ex = Assert.Throws<InvalidDataException>(() => PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared, strict: true));

        Assert.Contains("Strict mode", ex.Message);
        Assert.Contains("Kitava resistance penalty", ex.Message);
        Assert.Equal(before, WrittenState(repo));
        // The same import without strict mode goes through and warns.
        var lenient = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared);
        Assert.Contains(lenient.Warnings!, w => w.StartsWith("Kitava resistance penalty:", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_Strict_WhenTheCharacterHasTheBuildsPenalty_Succeeds()
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", "UPDATE character_saves SET quest_flags = '[\"a5q6-CompletedBoss\"]' WHERE name = 'HeroOne'");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith("-30")), repo, strict: true).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared, strict: true);

        Assert.True(result.Ok);
    }

    [Fact]
    public void Apply_Strict_WithoutAQuestFlagsColumn_RefusesAndWritesNothing()
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", "ALTER TABLE character_saves DROP COLUMN quest_flags");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(), repo, strict: true).PreparedBuild!;
        string before = ScalarOf(repo, "characters.db", "SELECT (SELECT COUNT(*) FROM meta WHERE key LIKE 'character-build-backup/%') || '|' || "
            + "(SELECT passives FROM character_saves WHERE name = 'HeroOne')")!;

        var ex = Assert.Throws<InvalidDataException>(() => PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared, strict: true));

        Assert.Contains("no quest_flags column", ex.Message);
        Assert.Equal(before, ScalarOf(repo, "characters.db", "SELECT (SELECT COUNT(*) FROM meta WHERE key LIKE 'character-build-backup/%') || '|' || "
            + "(SELECT passives FROM character_saves WHERE name = 'HeroOne')"));
    }

    [Fact]
    public void Apply_Strict_LegacySave_WithABiggerPenaltyThanTheBuild_RefusesAndWritesNothing()
    {
        string repo = CreateSyntheticRepo();
        SeedLegacyJsonDb(repo);
        AddImportData(repo, "saves.db", "UPDATE characters SET save = json_set(save, '$.QuestFlags', json('[\"a5q6-CompletedBoss\"]'))");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith("0")), repo, strict: true).PreparedBuild!;
        string before = ScalarOf(repo, "saves.db", "SELECT save FROM characters")!;
        string meta = ScalarOf(repo, "saves.db", "SELECT CAST(COUNT(*) AS TEXT) FROM meta WHERE key LIKE 'character-build-backup/%'")!;

        Assert.Throws<InvalidDataException>(() => PobSaveApplier.Apply(repo, "LegacyAcc", "LegacyChar", prepared, strict: true));

        Assert.Equal(before, ScalarOf(repo, "saves.db", "SELECT save FROM characters"));
        Assert.Equal(meta, ScalarOf(repo, "saves.db", "SELECT CAST(COUNT(*) AS TEXT) FROM meta WHERE key LIKE 'character-build-backup/%'"));
    }

    [Fact]
    public void Apply_WithoutAQuestFlagsColumn_WarnsThatTheKitavaPenaltyWasNotWritten()
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", "ALTER TABLE character_saves DROP COLUMN quest_flags");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared);

        var warning = Assert.Single(result.Warnings!, w => w.StartsWith("Kitava resistance penalty:", StringComparison.Ordinal));
        Assert.Contains("no quest_flags column", warning);
        Assert.Contains("-60%", warning);
    }

    [Fact]
    public void Apply_LegacySave_WithABiggerPenaltyThanTheBuild_KeepsItAndWarns()
    {
        string repo = CreateSyntheticRepo();
        SeedLegacyJsonDb(repo);
        AddImportData(repo, "saves.db", "UPDATE characters SET save = json_set(save, '$.QuestFlags', json('[\"a5q6-CompletedBoss\"]'))");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith("0")), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "LegacyAcc", "LegacyChar", prepared);

        Assert.Equal("a5q6-CompletedBoss", JsonDocument.Parse(ScalarOf(repo, "saves.db", "SELECT save FROM characters")!)
            .RootElement.GetProperty("QuestFlags").EnumerateArray().Single().GetString());
        Assert.Contains(result.Warnings!, w => w.Contains("the build assumes 0% but 'LegacyChar' already has a5q6-CompletedBoss"));
    }

    // The relational path tolerates a malformed quest_flags column; the legacy one tolerates a non-string array entry the same way.
    [Theory]
    [InlineData("0")]
    [InlineData("-60")]
    public void Apply_LegacySave_WithANonStringQuestFlagsEntry_StillImports(string setting)
    {
        string repo = CreateSyntheticRepo();
        SeedLegacyJsonDb(repo);
        AddImportData(repo, "saves.db", "UPDATE characters SET save = json_set(save, '$.QuestFlags', json('[7, \"a5q6-CompletedBoss\", null]'))");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith(setting)), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "LegacyAcc", "LegacyChar", prepared);

        Assert.True(result.Ok);
        var flags = JsonDocument.Parse(ScalarOf(repo, "saves.db", "SELECT save FROM characters")!).RootElement.GetProperty("QuestFlags");
        Assert.Contains("a5q6-CompletedBoss", flags.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null));
    }

    // The relational column is read like the legacy array: an entry that is not a string is no flag, and it must not make the
    // import throw (a null element reached Dictionary.TryGetValue; a number made the list parse fail when the build has flags).
    [Theory]
    [InlineData("[null, \"a5q6-CompletedBoss\"]")]
    [InlineData("[7, \"a5q6-CompletedBoss\", null]")]
    public void Apply_RelationalSave_WithANonStringQuestFlagsEntry_StillImports(string column)
    {
        string repo = CreateSyntheticRepo();
        SeedRelationalSplitDb(repo);
        AddImportData(repo, "characters.db", $"UPDATE character_saves SET quest_flags = '{column}' WHERE name = 'HeroOne'");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith("-60")), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "TestAccount", "HeroOne", prepared);

        Assert.True(result.Ok);
        var flags = JsonSerializer.Deserialize<List<string>>(ScalarOf(repo, "characters.db",
            "SELECT quest_flags FROM character_saves WHERE name = 'HeroOne'")!)!;
        Assert.Contains("a5q6-CompletedBoss", flags);
        Assert.Contains("a10q3-UsedRewardBook", flags);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void Parse_NonFiniteResistancePenalty_FallsBackToTheDefault(string setting)
    {
        Assert.Equal(-60, PobParser.Parse(AuraBuildXml(config: ConfigWith(setting))).ResistancePenalty);
    }

    // A build that names the gem and leaves the skillId out still resolves a Vaal gem, and its second effect needs enableGlobal2.
    [Theory]
    [InlineData("""enableGlobal2="false" """, new string[0])]
    [InlineData("""enableGlobal2="true" """, new[] { "Haste" })]
    public void Preview_VaalGemWithoutASkillId_FollowsEnableGlobal2(string flags, string[] expected)
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        string groups = $"""
            <Skill slot="Body Armour" enabled="true">
              <Gem nameSpec="Vaal Haste" level="20" quality="0" enabled="true" {flags}/>
            </Skill>
            """;

        var preview = PobBuildImporter.Preview(AuraBuildXml(groups: groups), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.Equal(expected, preview.PreparedBuild!.ActiveAuras ?? []);
    }

    // The success toast counts the apply step's warnings (Kitava mismatch) next to the preview's: the issue panel lists both.
    [Fact]
    public void Apply_ResultCountsItsWarningsForTheSuccessToast()
    {
        string repo = CreateSyntheticRepo();
        SeedLegacyJsonDb(repo);
        AddImportData(repo, "saves.db", "UPDATE characters SET save = json_set(save, '$.QuestFlags', json('[\"a5q6-CompletedBoss\"]'))");
        var prepared = PobBuildImporter.Preview(AuraBuildXml(config: ConfigWith("0")), repo).PreparedBuild!;

        var result = PobSaveApplier.Apply(repo, "LegacyAcc", "LegacyChar", prepared);

        Assert.Single(result.Warnings!);
        Assert.Equal(3, result.TotalWarnings(2));
        Assert.Equal(2, new PobApplyResult(true, "", null, null, false).TotalWarnings(2));
    }

    [Fact]
    public void Apply_LegacySave_AddsKitavaFlags()
    {
        string repo = CreateSyntheticRepo();
        SeedLegacyJsonDb(repo);
        var prepared = PobBuildImporter.Preview(AuraBuildXml(), repo).PreparedBuild!;

        PobSaveApplier.Apply(repo, "LegacyAcc", "LegacyChar", prepared);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(repo, "data", "saves.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        db.Open();
        using var q = db.CreateCommand();
        q.CommandText = "SELECT save FROM characters WHERE name = 'LegacyChar'";
        using var doc = JsonDocument.Parse((string)q.ExecuteScalar()!);
        Assert.Equal(["a5q6-CompletedBoss", "a10q3-UsedRewardBook"],
            doc.RootElement.GetProperty("QuestFlags").EnumerateArray().Select(e => e.GetString()));
    }

    // -----------------------------------------------------------------------
    // Energy Blade: the weapon the skill conjures, exported in place of the sword behind it
    // -----------------------------------------------------------------------

    const string OneHandBlade = "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/StormBladeOneHand";
    const string TwoHandBlade = "Metadata/Items/Weapons/TwoHandWeapons/TwoHandSwords/StormBladeTwoHand";
    const string SwordComponents = "[\"Base\",\"LocalStats\",\"Mods\",\"AttributeRequirements\",\"Weapon\",\"Quality\",\"Sockets\",\"RenderItem\"]";

    // Rows 20-22 one-hand (blade 1x3; Rusted 1x3 drop level 1 is the stand-in; Gemstone is higher); rows 23-26 two-hand
    // (blade 2x4; Tiny 1x3 and Small 2x3 at drop level 1: only Small holds 6 sockets; Bad is experimental).
    static void AddEnergyBladeData(string repo) => AddImportData(repo, "client.db", $"""
        INSERT INTO ItemClasses VALUES (5, 'One Hand Sword', 0), (6, 'Two Hand Sword', 0);
        INSERT INTO BaseItemTypes VALUES
            (20, '{OneHandBlade}', 'Energy Blade', 8101, 1, 3, 0, 5, 0, 1, '[]', '[]', 1),
            (21, 'Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1', 'Rusted Sword', 8102, 1, 3, 0, 5, 0, 1, '[]', '[]', 1),
            (22, 'Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword9', 'Gemstone Sword', 8103, 1, 3, 0, 5, 0, 60, '[]', '[]', 1),
            (23, '{TwoHandBlade}', 'Energy Blade', 8104, 2, 4, 0, 6, 0, 1, '[]', '[]', 1),
            (24, 'Metadata/Items/Weapons/TwoHandWeapons/TwoHandSwords/TwoHandSword0', 'Tiny Blade', 8105, 1, 3, 0, 6, 0, 1, '[]', '[]', 1),
            (25, 'Metadata/Items/Weapons/TwoHandWeapons/TwoHandSwords/TwoHandSword1', 'Small Blade', 8106, 2, 3, 0, 6, 0, 1, '[]', '[]', 1),
            (26, 'Metadata/Items/Weapons/TwoHandWeapons/TwoHandSwords/TwoHandSwordE1', 'Bad Blade', 8107, 2, 3, 0, 6, 0, 1, '[]', '[]', 1);
        INSERT INTO item_types VALUES
            (20, '{OneHandBlade}', '["Base","LocalStats","Mods","AttributeRequirements","Weapon","Quality","Sockets","Transformed","RenderItem"]', 8, '[]'),
            (21, 'Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1', '{SwordComponents}', 8, '[]'),
            (22, 'Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword9', '{SwordComponents}', 8, '[]'),
            (23, '{TwoHandBlade}', '["Base","LocalStats","Mods","AttributeRequirements","Weapon","Quality","Sockets","Transformed","RenderItem"]', 8, '[]'),
            (24, 'Metadata/Items/Weapons/TwoHandWeapons/TwoHandSwords/TwoHandSword0', '{SwordComponents}', 8, '[]'),
            (25, 'Metadata/Items/Weapons/TwoHandWeapons/TwoHandSwords/TwoHandSword1', '{SwordComponents}', 8, '[]'),
            (26, 'Metadata/Items/Weapons/TwoHandWeapons/TwoHandSwords/TwoHandSwordE1', '{SwordComponents}', 8, '[]');
        """);

    static string EnergyBladeBuild(string slot, string baseName, string rarity, string sockets) => $"""
        <PathOfBuilding>
          <Build className="Witch" ascendClassName="None" level="90" />
          <Tree activeSpec="1"><Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101" /></Tree>
          <Items activeItemSet="1">
            <Item id="1">
        Rarity: {rarity}
        {baseName}
        Item Level: 60
        Quality: 0
        Sockets: {sockets}
        Implicits: 0
            </Item>
            <ItemSet id="1"><Slot name="{slot}" itemId="1" /></ItemSet>
          </Items>
          <Skills activeSkillSet="1"><SkillSet id="1">
            <Skill slot="{slot}" enabled="true">
              <Gem nameSpec="Grace" skillId="Grace" level="20" quality="0" enabled="true" />
            </Skill>
          </SkillSet></Skills>
        </PathOfBuilding>
        """;

    string EnergyBladeRepo()
    {
        string repo = CreateSyntheticRepo();
        AddAuraGems(repo);
        AddEnergyBladeData(repo);
        return repo;
    }

    [Fact]
    public void Preview_EnergyBladeWeapon_SavesABlankSwordWithItsSocketsAndGems()
    {
        string repo = EnergyBladeRepo();
        string xml = EnergyBladeBuild("Weapon 1", "Energy Blade One Handed", "NORMAL", "R-W-W");

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var note = Assert.Single(preview.Warnings, w => w.Contains("Energy Blade One Handed", StringComparison.Ordinal));
        Assert.Contains("blank Rusted Sword", note);
        Assert.DoesNotContain("Skipped", note);
        var blade = preview.PreparedBuild!.Inventories.Values.SelectMany(v => v).Single().Item;
        Assert.Equal(8102u, blade.Type); // Rusted Sword, not the Energy Blade base 8101 (the server would swap it)
        Assert.Equal(3, blade.Sockets!.Count);
        Assert.Contains(blade.Sockets!, s => s.Gem is not null);
        Assert.Equal(["Grace"], preview.PreparedBuild.ActiveAuras);

        // Not a loss: strict mode accepts it.
        Assert.True(PobBuildImporter.Preview(xml, repo, strict: true).Success);
    }

    // The server's stand-in rule skips an item world.db's retired_items names (ItemDrops.Droppable): the importer's copy of
    // the rule reads the same table, so the blank sword is the next droppable base.
    [Fact]
    public void Preview_EnergyBladeWeapon_SkipsAStandInTheServerHasRetired()
    {
        string repo = EnergyBladeRepo();
        AddImportData(repo, "world.db", """
            CREATE TABLE retired_items (item_id TEXT PRIMARY KEY, reason TEXT NOT NULL) STRICT;
            INSERT INTO retired_items VALUES ('Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1', 'test');
            """);
        string xml = EnergyBladeBuild("Weapon 1", "Energy Blade One Handed", "NORMAL", "R-W-W");

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var blade = preview.PreparedBuild!.Inventories.Values.SelectMany(v => v).Single().Item;
        Assert.Equal(8103u, blade.Type); // Gemstone Sword: Rusted Sword is retired
    }

    [Fact]
    public void Preview_EnergyBladeWeapon_OneSocket_KeepsOneSocket()
    {
        var preview = PobBuildImporter.Preview(EnergyBladeBuild("Weapon 1", "Energy Blade One Handed", "NORMAL", "R"), EnergyBladeRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var blade = preview.PreparedBuild!.Inventories.Values.SelectMany(v => v).Single().Item;
        Assert.Equal(8102u, blade.Type);
        Assert.Single(blade.Sockets!);
    }

    [Fact]
    public void Preview_EnergyBladeWeapon_SixLinks_ChoosesASwordThatHoldsThem()
    {
        var preview = PobBuildImporter.Preview(
            EnergyBladeBuild("Weapon 1", "Energy Blade Two Handed", "NORMAL", "R-R-R-R-R-R"), EnergyBladeRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var blade = preview.PreparedBuild!.Inventories.Values.SelectMany(v => v).Single().Item;
        // Tiny Blade (1x3, row 24) sorts first at drop level 1 but holds 3 sockets; the experimental base is skipped.
        Assert.Equal(8106u, blade.Type);
        Assert.Equal(6, blade.Sockets!.Count);
        Assert.Single(preview.Warnings, w => w.Contains("blank Small Blade", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_EnergyBladeWeapon_InTheSwapSlot_GetsTheBlankSwordToo()
    {
        var preview = PobBuildImporter.Preview(EnergyBladeBuild("Weapon 1 Swap", "Energy Blade One Handed", "NORMAL", "R-W-W"), EnergyBladeRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var blade = preview.PreparedBuild!.Inventories.Values.SelectMany(v => v).Single().Item;
        Assert.Equal(8102u, blade.Type);
        Assert.Equal(3, blade.Sockets!.Count);
        Assert.Contains(blade.Sockets!, s => s.Gem is not null);
    }

    [Fact]
    public void Preview_OrdinarySword_IsNotReplacedByTheBlankSword()
    {
        var preview = PobBuildImporter.Preview(EnergyBladeBuild("Weapon 1", "Gemstone Sword", "NORMAL", "R-W-W"), EnergyBladeRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("blank", StringComparison.Ordinal));
        var sword = preview.PreparedBuild!.Inventories.Values.SelectMany(v => v).Single().Item;
        Assert.Equal(8103u, sword.Type);
    }

    // -----------------------------------------------------------------------
    // An item the importer skips (a unique this client lacks) must not take its socketed gems with it
    // -----------------------------------------------------------------------

    static string SkippedUniqueBuild(string title, string baseName, string sockets) => $"""
        <PathOfBuilding>
          <Build className="Witch" ascendClassName="None" level="90" />
          <Tree activeSpec="1"><Spec treeVersion="3_29" classId="3" ascendClassId="0" nodes="100,101" /></Tree>
          <Items activeItemSet="1">
            <Item id="1">
        Rarity: UNIQUE
        {title}
        {baseName}
        Item Level: 60
        Sockets: {sockets}
        Implicits: 0
        +10 to Strength
            </Item>
            <ItemSet id="1"><Slot name="Weapon 1" itemId="1" /></ItemSet>
          </Items>
          <Skills activeSkillSet="1"><SkillSet id="1">
            <Skill slot="Weapon 1" enabled="true">
              <Gem nameSpec="Grace" skillId="Grace" level="20" quality="0" enabled="true" />
            </Skill>
          </SkillSet></Skills>
        </PathOfBuilding>
        """;

    // The stand-in is a plain white base with the exported sockets and gems: nothing of the skipped item's identity stays.
    [Theory]
    [InlineData("Rusted Sword", "R-W-W", 3)]
    [InlineData("Gemstone Sword", "R-W-W", 3)]
    [InlineData("Small Blade", "R-W-W-R-W-R", 6)]
    public void Preview_SkippedUnique_StandIn_IsABlankNormalItem(string baseName, string sockets, int count)
    {
        string repo = EnergyBladeRepo();
        string xml = SkippedUniqueBuild("Foulborn The Covetous Dark", baseName, sockets)
            .Replace("+10 to Strength", "+10 to Strength\nCorrupted\nMirrored\nQuality: 20\nShaper Item\nSynthesised Item\nFractured Item");

        var preview = PobBuildImporter.Preview(xml, repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var item = preview.PreparedBuild!.Inventories.Values.SelectMany(v => v).SingleOrDefault()?.Item
            ?? throw new Xunit.Sdk.XunitException(string.Join("; ", preview.Warnings));
        Assert.Equal(PobItemRarity.Normal, item.Rarity);
        Assert.True(item.Mods is null or { Count: 0 });
        Assert.True(item.Name is null or { Count: 0 });
        Assert.False(item.Corrupted);
        Assert.False(item.Mirrored);
        Assert.False(item.Foulborn);
        Assert.False(item.Synthesised);
        Assert.Equal(PobItemInfluence.None, item.Influences);
        Assert.Equal(0, item.Quality);
        Assert.Equal(0, item.Fractured);
        Assert.Null(item.RelicStyle);
        Assert.Equal(count, item.Sockets!.Count);
        Assert.Contains(item.Sockets, sock => sock.Gem is not null);
    }

    [Theory]
    [InlineData("Rusted Sword", 8102u)] // the exported base holds the sockets and is kept
    [InlineData("Gemstone Sword", 8103u)]
    public void Preview_SkippedUnique_KeepsItsGemsInABlankBase(string baseName, uint expectedBase)
    {
        string repo = EnergyBladeRepo();
        var preview = PobBuildImporter.Preview(SkippedUniqueBuild("The Covetous Dark", baseName, "R-W-W"), repo);

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var note = Assert.Single(preview.Warnings, w => w.Contains("The Covetous Dark", StringComparison.Ordinal) || w.Contains("NOT imported"));
        Assert.StartsWith("Skipped item in Weapon 1", note);
        Assert.Contains("NOT imported", note);
        Assert.Contains($"blank {baseName}", note);
        Assert.Contains("Grace", note);
        var item = preview.PreparedBuild!.Inventories.Values.SelectMany(v => v).Single().Item;
        Assert.Equal(expectedBase, item.Type);
        Assert.Equal(3, item.Sockets!.Count);
        Assert.Contains(item.Sockets!, s => s.Gem is not null);
        Assert.Equal(["Grace"], preview.PreparedBuild.ActiveAuras);
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("equipment slot is unspecified", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_SkippedUnique_KeepsTheLinks()
    {
        var preview = PobBuildImporter.Preview(SkippedUniqueBuild("Ordered Fate", "Rusted Sword", "R-W W"), EnergyBladeRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var item = preview.PreparedBuild!.Inventories.Values.SelectMany(v => v).Single().Item;
        Assert.Equal([2, 1], item.Links!.Select(l => (int)l));
    }

    // Strict mode: the item is a loss (the gems are not), so the import is refused as for any skipped item.
    [Fact]
    public void Preview_SkippedUnique_StrictModeRefusesTheItemLoss()
    {
        var preview = PobBuildImporter.Preview(SkippedUniqueBuild("Ordered Fate", "Rusted Sword", "R-W-W"), EnergyBladeRepo(), strict: true);

        Assert.False(preview.Success);
        Assert.Contains(preview.Errors, e => e.StartsWith("Skipped item in Weapon 1", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_SkippedUnique_WithNoBaseThatHoldsTheSockets_NamesTheLostGems()
    {
        var preview = PobBuildImporter.Preview(SkippedUniqueBuild("Ordered Fate", "Rusted Sword", "R-R-R-R-R-R"), EnergyBladeRepo());

        Assert.Contains(preview.Warnings, w => w.StartsWith("Skipped item in Weapon 1", StringComparison.Ordinal)
            && w.Contains("lost with it (Grace)", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_GemsInASlotNoItemFills_AreNamedInTheWarning()
    {
        string xml = EnergyBladeBuild("Weapon 1", "Rusted Sword", "NORMAL", "R-W-W")
            .Replace("<Skill slot=\"Weapon 1\"", "<Skill slot=\"Helmet\"");

        var preview = PobBuildImporter.Preview(xml, EnergyBladeRepo());

        Assert.Contains(preview.Warnings, w => w.StartsWith("Skipped skill group in Helmet", StringComparison.Ordinal)
            && w.Contains("Gems not kept: Grace", StringComparison.Ordinal));
    }

    // -----------------------------------------------------------------------
    // Impossible Escape: its one effect is a keystone reference; a build the importer cannot map must not lose it silently
    // -----------------------------------------------------------------------

    string ImpossibleEscapeXml(string keystone) => $$"""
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
        Impossible Escape
        Viridian Jewel
        Item Level: 87
        Radius: Small
        Limited to: 1
        Implicits: 0
        Passive Skills in Radius of {{keystone}} can be Allocated
        without being connected to your tree
        Passage
        Corrupted
            </Item>
            <ItemSet id="1" />
          </Items>
        </PathOfBuilding>
        """;

    string ImpossibleEscapeRepo()
    {
        string repo = CreateSyntheticRepo();
        AddImportData(repo, "client.db", """
            INSERT INTO ItemClasses VALUES (5, 'Jewel', 0);
            INSERT INTO BaseItemTypes VALUES
                (6, 'Metadata/Items/Jewels/JewelStr', 'Viridian Jewel', 8201, 1, 1, 0, 5, 0, 1, '[]', '[]', 11);
            INSERT INTO item_types VALUES (6, 'Metadata/Items/Jewels/JewelStr', '["Base","Mods"]', 2, '[]');
            INSERT INTO PassiveSkills VALUES
                (4, 'jewel_socket', 'Jewel Socket', 103, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 0, 0, 0, 0, 1, 0, NULL),
                (5, 'arsenal', 'Arsenal of Vengeance', 300, '[]', 0, 0, NULL, 0, '[]', NULL, 0, 1, 0, 0, 0, 0, 0, NULL);
            INSERT INTO PassiveJewelSlots VALUES (0, 4, NULL, NULL, '[]', NULL, 0);
            """);
        return repo;
    }

    [Fact]
    public void Preview_ImpossibleEscape_SavesItsKeystoneAndDropsOnlyItsFillerLines()
    {
        var preview = PobBuildImporter.Preview(ImpossibleEscapeXml("Arsenal of Vengeance"), ImpossibleEscapeRepo());

        Assert.True(preview.Success, string.Join("; ", preview.Errors));
        var jewel = Assert.Single(preview.PreparedBuild!.Inventories[23]).Item;
        var mod = Assert.Single(jewel.Mods!, m => m.Id == "JewelUniqueAllocateDisconnectedPassivesAroundKeystone");
        Assert.Equal([300, 800], mod.Values);
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("Passive Skills in Radius", StringComparison.Ordinal));
    }

    [Fact]
    public void Preview_ImpossibleEscape_WithAnUnknownKeystone_Warns()
    {
        var preview = PobBuildImporter.Preview(ImpossibleEscapeXml("Not A Keystone"), ImpossibleEscapeRepo());

        Assert.True(preview.Warnings.Any(w => w.Contains("Passive Skills in Radius of Not A Keystone", StringComparison.Ordinal)), string.Join(" | ", preview.Warnings.Concat(preview.Errors)));
    }
}
