using Launcher.Core.LootFilter;

namespace Waypoint.Tests;

public class LootFilterTests
{
    // NeverSink's shapes: CRLF, a tagged rule, a disabled one commented out line by line, text between.
    const string Filter =
        "# NeverSink's filter\r\n" +
        "\r\n" +
        "Show # %D9 $type->currency $tier->t1exalted\r\n" +
        "\tClass == \"Stackable Currency\"\r\n" +
        "\tBaseType == \"Divine Orb\" \"Mirror of Kalandra\"\r\n" +
        "\tSetFontSize 45\r\n" +
        "\tPlayEffect Red\r\n" +
        "\r\n" +
        "#Show # %H8 $type->currency $tier->t2divine\r\n" +
        "#\tBaseType == \"Exalted Orb\"\r\n" +
        "#\tSetFontSize 40\r\n" +
        "\r\n" +
        "Hide # $type->currency $tier->trash\r\n" +
        "\tBaseType == \"Scroll of Wisdom\"\r\n" +
        "\tSetFontSize   18";

    const string Options = """
        Function CurrencyList($s, $shd = "SHD", $text) { QuickUI($s, $shd, [], $text, ["normalCurrency", "O"]); } // global
        Chapter(){
            SectionTitle("Currency & Rewards");
            Section("Currency", "Chaos", "E") {
                Function CurrencyList($s, $shd = "SH", $text) { QuickUI($s, $shd, ["StackSize?"], $text, ["Currency", "DO"]); }
                Search S0(3.0, "Currency Trash", "currency;trash") { BaseType "Scroll of Wisdom"; }
                Conditional("?NewTier") { Show; Class Maps; }
                CurrencyList([3.0, "Currency God Tier 1", "currency;t1exalted"], "S", "S Tier:");
                CurrencyList([3.0, "Currency God Tier 2", "currency;t2divine"]);
                CurrencyList(0, "HD", "Trash");
                BaseTypeMatrix("x");
            }
            Section("Other") { CurrencyList([1.0, "Other", "other;t1"]); }
        }
        """;

    [Fact]
    public void A_filter_is_written_back_unchanged_and_only_changed_rules_are_rewritten()
    {
        var doc = FilterDocument.Parse(Filter);
        Assert.Equal(Filter, doc.ToString());
        // A blank line or a comment does not end a rule: the game reads it up to the next Show, Hide or Minimal.
        const string Gaps = "Show\n\tBaseType \"Ring\"\n\n\t# a note\n\tFated True\n";
        var gaps = FilterDocument.Parse(Gaps);
        Assert.Equal(["BaseType", "Fated"], Assert.Single(gaps.Blocks).Lines.Where(l => !l.IsBlank).Select(l => l.Keyword));
        Assert.Equal(Gaps, gaps.ToString());
        var blocks = doc.ByKey();
        Assert.True(blocks["currency;t2divine"].Disabled);
        var (op, items) = FilterSyntax.List(blocks["currency;t1exalted"].Find("BaseType")!.Value);
        Assert.Equal("==", op);
        Assert.Equal(["Divine Orb", "Mirror of Kalandra"], items);

        var chapters = OptionFile.Parse(Options);
        var rules = OptionFile.Rules(chapters).ToList();
        var custom = new FilterCustomization();
        custom.For("Currency God Tier 1").Items = ["Divine Orb"];
        custom.For("Currency God Tier 1").Lines["PlayEffect"] = null;
        custom.For("Currency God Tier 1").Lines["MinimapIcon"] = "0 Red Star";
        custom.For("Currency God Tier 2").Visibility = "Show";
        custom.For("Currency Trash").Items = [];
        custom.For("Gone").Visibility = "Hide";
        custom = FilterCustomization.FromJson(custom.ToJson());

        Assert.Equal(["Gone"], custom.ApplyTo(doc, rules));
        Assert.Equal(
            "# NeverSink's filter\r\n" +
            "\r\n" +
            "Show # %D9 $type->currency $tier->t1exalted\r\n" +
            "\tClass == \"Stackable Currency\"\r\n" +
            "\tBaseType == \"Divine Orb\"\r\n" +
            "\tSetFontSize 45\r\n" +
            "\tMinimapIcon 0 Red Star\r\n" +
            "\r\n" +
            "Show # %H8 $type->currency $tier->t2divine\r\n" +
            "\tBaseType == \"Exalted Orb\"\r\n" +
            "\tSetFontSize 40\r\n" +
            "\r\n" +
            "#Hide # $type->currency $tier->trash\r\n" +
            "#\tSetFontSize 18",
            doc.ToString());
    }

    [Fact]
    public void Option_files_expand_functions_by_section_and_name_searches()
    {
        var chapters = OptionFile.Parse(Options);
        var chapter = Assert.Single(chapters);
        Assert.Equal("Currency & Rewards", chapter.Title);
        var sections = chapter.Children.OfType<OptionSection>().ToList();
        Assert.Equal(["Currency", "Other"], sections.Select(s => s.Title));

        var rules = OptionFile.Rules(sections[0].Children).ToList();
        Assert.Equal(["currency;t1exalted", "currency;t2divine", "currency;trash"], rules.Select(r => r.Key));
        Assert.All(rules, r => Assert.Equal("Currency", r.TierList));
        Assert.Equal(("S", "S Tier:", "DO"), (rules[0].Buttons, rules[0].Title, rules[0].TierFlags));
        Assert.Equal(("SH", "Currency God Tier 2"), (rules[1].Buttons, rules[1].Title));
        Assert.Equal(["StackSize?"], rules[1].Controls);
        Assert.Equal(("Currency Trash", "HD", 3.0), (rules[2].Id, rules[2].Buttons, rules[2].Version));
        Assert.Contains(sections[0].Children, n => n is OptionUnsupported { Name: "BaseTypeMatrix" });

        // The section's own CurrencyList is gone outside it: the global one applies.
        var other = Assert.Single(OptionFile.Rules(sections[1].Children));
        Assert.Equal(("SHD", "normalCurrency", "O"), (other.Buttons, other.TierList, other.TierFlags));
    }

    [Fact]
    public void A_drop_takes_the_first_matching_rule_after_the_continue_rules_before_it()
    {
        var doc = FilterDocument.Parse(
            "Show # $type->decorators $tier->all\r\n\tClass \"Currency\"\r\n\tSetFontSize 40\r\n\tPlayEffect Blue\r\n\tContinue\r\n\r\n" + Filter);
        SimItem Drop(string name) => new() { BaseType = name, Class = "Stackable Currency" };

        var divine = FilterMatcher.Match(doc, Drop("Divine Orb"), 83);
        Assert.Equal(("Show", "45", "Red"), (divine.Visibility, divine.Actions["SetFontSize"], divine.Actions["PlayEffect"]));
        Assert.Equal(["decorators;all", "currency;t1exalted"], divine.Rules.Select(r => r.Key));
        // The disabled rule is skipped: Exalted Orb keeps only the Continue rule's style.
        var exalted = FilterMatcher.Match(doc, Drop("Exalted Orb"), 83);
        Assert.Equal(("Show", "40", "decorators;all"), (exalted.Visibility, exalted.Actions["SetFontSize"], exalted.Rules[^1].Key));
        Assert.Equal("Hide", FilterMatcher.Match(doc, Drop("Scroll of Wisdom"), 83).Visibility);

        new FilterCustomization { TemporaryBeams = true }.ApplyTo(doc, []);
        Assert.Equal("Red Temp", doc.ByKey()["currency;t1exalted"].Find("PlayEffect")!.Value);
    }

    [Fact]
    public void An_item_copied_in_game_is_read_as_the_filter_sees_it()
    {
        var catalog = ItemCatalog.Parse(
            "Class,BaseType,DropLevel,Rarity,Height,Width,Game:Energy Shield\n" +
            "Body Armours,Vaal Regalia,68,NMR,3,2,175\n" +
            "Rings,\"Ring, Plain\",1,NMR,1,1,\n" +
            "Rings,Sapphire Ring,11,NMR,1,1,\n");
        // As the 3.29.3d client copied it with Ctrl+C.
        var copied = ItemText.Parse("""
            Item Class: Body Armours
            Rarity: Rare
            Brood Jack
            Vaal Regalia
            --------
            Energy Shield: 181
            --------
            Requirements:
            Level: 68 (unmet)
            Int: 194
            --------
            Sockets: W-W B 
            --------
            Item Level: 84
            --------
            { Prefix Modifier "Thorny" (Tier: 4) — Damage, Physical }
            Reflects 3(1-4) Physical Damage to Melee Attackers
            { Suffix Modifier "of the Cloud" (Tier: 8) — Elemental, Lightning, Resistance }
            +9(6-11)% to Lightning Resistance
            --------
            Corrupted
            """, catalog);
        var item = copied.Item;
        Assert.Equal(("Brood Jack", "Vaal Regalia", "Body Armours", "Rare"), (copied.Name, item.BaseType, item.Class, item.Rarity));
        Assert.Equal((84, 68, 175, 3, 2), (item.ItemLevel, item.DropLevel, item.BaseEnergyShield, item.Sockets, item.LinkedSockets));
        Assert.Equal(["Thorny", "of the Cloud"], item.ExplicitMods);
        Assert.True(item.Identified && item.Corrupted);
        Assert.Empty(copied.Notes);

        var doc = FilterDocument.Parse(
            "Show # $type->a $tier->b\r\n\tHasExplicitMod >=2 \"Thorny\" \"of the Cloud\" \"Merciless\"\r\n\tSocketGroup \"WW\"\r\n\tCorrupted True\r\n\tSetFontSize 44");
        Assert.Equal("44", FilterMatcher.Match(doc, item, 83).Actions["SetFontSize"]);

        // A magic item names its base between its affixes; a copy without the mod names says how to get them.
        var magic = ItemText.Parse("Item Class: Rings\nRarity: Magic\nSapphire Ring of the Whelpling\n--------\nItem Level: 84", catalog);
        Assert.Equal("Sapphire Ring", magic.Item.BaseType);
        Assert.Single(magic.Notes);
    }

    [Fact]
    public void A_mods_loot_filter_part_adds_its_rules_on_top_and_its_items_to_their_tiers()
    {
        string checkout = Path.Combine(Path.GetTempPath(), "lf-mods-" + Guid.NewGuid().ToString("N"));
        string mod = Path.Combine(checkout, "Mods", "Binaries", "excitingitems");
        Directory.CreateDirectory(mod);
        try
        {
            File.WriteAllText(Path.Combine(mod, "mod.json"), """{ "id": "excitingitems", "name": "Exciting Items" }""");
            File.WriteAllText(Path.Combine(mod, ModFilters.FileName), """
                {
                  "items": [
                    { "baseType": "Scroll of Wisdom", "tier": "currency;t1exalted" },
                    { "baseType": "Orb of Example", "tier": "currency;t1exalted", "class": "Stackable Currency" }
                  ],
                  "rules": [
                    { "id": "exciting", "title": "Exciting items",
                      "lines": [ "Show", "    SynthesisedItem True", "    SetFontSize 45", "    PlayEffect Yellow" ] }
                  ]
                }
                """);
            var problems = new List<string>();
            var mods = ModFilters.Read(checkout, problems);
            Assert.Empty(problems);
            var mine = Assert.Single(mods);
            Assert.Equal("Exciting Items", mine.ModName);

            var doc = FilterDocument.Parse(Filter);
            ModFilters.Apply(doc, mods, problems);
            var rule = Assert.Single(OptionFile.Rules([ModFilters.Chapter(mods, "Mods")!]));
            Assert.Equal(("mod:excitingitems/exciting", "Exciting items"), (rule.Id, rule.Title));
            var top = doc.Blocks.First();
            Assert.Equal(("mod:excitingitems;exciting", "Show"), (top.Key, top.Action));
            var byKey = doc.ByKey();
            Assert.Equal(["Divine Orb", "Mirror of Kalandra", "Scroll of Wisdom", "Orb of Example"],
                FilterSyntax.List(byKey["currency;t1exalted"].Find("BaseType")!.Value).Values);
            Assert.True(byKey["currency;trash"].Disabled);

            // The player's own tier list, saved before the mod came, leaves its items out: they go back to the mod's tier.
            var custom = new FilterCustomization();
            custom.For("Currency God Tier 1").Items = ["Divine Orb"];
            custom.ApplyTo(doc, OptionFile.Rules(OptionFile.Parse(Options)));
            ModFilters.Restore(doc, mods);
            Assert.Equal(["Divine Orb", "Scroll of Wisdom", "Orb of Example"], FilterSyntax.List(doc.ByKey()["currency;t1exalted"].Find("BaseType")!.Value).Values);
            Assert.Equal("Stackable Currency", ModFilters.Catalog(ItemCatalog.Parse("Class,BaseType\n"), mods).ByName["Orb of Example"].Class);

            // A rule another mod wrote into the file itself stays when the editor writes it again; this mod's own is written fresh.
            string written = "# >>> petloot (LocalExile mod) >>>\nShow\n\tBaseType \"Chaos Orb\"\n# <<< petloot <<<\n"
                + "# >>> excitingitems (LocalExile mod, from its loot-filter.json) >>>\nShow\n# <<< excitingitems <<<\n"
                + "# >>> oldmod (LocalExile mod, from its loot-filter.json) >>>\nShow\n# <<< oldmod <<<\n" + doc;
            Assert.Equal(["# >>> petloot (LocalExile mod) >>>", "Show", "\tBaseType \"Chaos Orb\"", "# <<< petloot <<<", ""],
                ModFilters.Foreign(written, ["excitingitems"]));
        }
        finally { Directory.Delete(checkout, true); }
    }

    static readonly ClientItemNames Names = ClientItemNames.From(["Ring", "Ruby Ring", "Exalted Orb", "Divine Orb", "Mirror of Kalandra"], ["Rings"], ["of the Brute"]);

    [Theory]
    // Names the client lacks leave their list; letter case and part names count as the game's do.
    [InlineData("Show\n\tBaseType == \"ruby ring\" \"Mycelium Core\" # tiered\n", "Show\n\tBaseType == \"ruby ring\" # tiered\n")]
    [InlineData("Show\n\tBaseType ==\"Ruby Ring\" \"Mycelium Core\"\n", "Show\n\tBaseType == \"Ruby Ring\"\n")]
    [InlineData("Show\n\tBaseType Ruby \"Mycelium Core\"\n", "Show\n\tBaseType Ruby\n")]
    // Zero of names that do not exist: always true for <, =0 and !, so only the line goes.
    [InlineData("Hide\n\tHasExplicitMod <1 \"of Nowhere\"\n\tRarity Rare\n", "Hide\n\tRarity Rare\n")]
    [InlineData("Hide\n\tClass ! \"Viscera\"\n\tRarity Rare\n", "Hide\n\tRarity Rare\n")]
    [InlineData("Hide\n\tHasExplicitMod >=1 \"of Nowhere\"\n", null)]
    // A True/False condition, a condition our client has, an unknown one after a blank line, an unknown look.
    [InlineData("Show\n\tHasImplicitMod True\n\tMirageMap True\n", "Show\n\tHasImplicitMod True\n\tMirageMap True\n")]
    [InlineData("Show\n\tRarity Rare\n\n\tFated True\n", null)]
    [InlineData("Show\n\tRarity Rare\n\tSetGlowColor 1 2 3\n", "Show\n\tRarity Rare\n")]
    public void A_filter_for_another_patch_is_made_loadable(string text, string? expected)
    {
        var converted = FilterConverter.Convert(text, Names);
        if (expected is not null) Assert.Equal((expected, 0), (converted.Text, converted.DisabledRules));
        else Assert.Equal((1, 0), (converted.DisabledRules, FilterDocument.Parse(converted.Text).Blocks.Count(b => !b.Disabled)));
    }

    [Fact]
    public void An_import_after_a_rule_turned_off_stays()
    {
        Assert.Contains("\nImport \"mine.filter\"\n", FilterConverter.Convert("Show\n\tFated True\n\nImport \"mine.filter\"\n\nShow\n", Names).Text);
        Assert.Contains(FilterDocument.Parse("Show\nRarity Rare\nImport \"mine.filter\"").Parts, p => p is FilterText { Raw: "Import \"mine.filter\"" });
    }

    [Fact]
    public void A_tagged_filter_opens_as_changes_to_the_base()
    {
        // Theirs: another colour, a moved item, one the client lacks, a rule of the player's own; Scroll of Wisdom is gone from their patch.
        var theirs = FilterDocument.Parse("Show # $type->currency $tier->t1exalted\n\tBaseType == \"Divine Orb\" \"Exalted Orb\" \"Mycelium Core\"\n\tSetFontSize 45\n\tPlayEffect Blue\n\n"
            + "Show\nRarity Rare\nSetFontSize 40\n\n"
            + "Show # $type->currency $tier->trash\n\tBaseType == \"Mirror of Kalandra\"\n\tSetFontSize 18\n");
        var rules = OptionFile.Rules(OptionFile.Parse(Options)).ToList();
        var custom = FilterImport.Read(theirs, FilterDocument.Parse(Filter), rules, Names);

        var top = custom.Rules["Currency God Tier 1"];
        Assert.Equal(["Divine Orb", "Exalted Orb"], top.Items);
        Assert.Equal("Blue", Assert.Single(top.Lines).Value);
        var trash = custom.Rules["Currency Trash"];
        Assert.Equal("Show", trash.Visibility);
        Assert.Equal(["Mirror of Kalandra", "Scroll of Wisdom"], trash.Items);
        Assert.Equal("currency;trash", Assert.Single(custom.OwnRules).Before);

        var doc = FilterDocument.Parse(Filter);
        FilterCustomization.FromJson(custom.ToJson()).ApplyTo(doc, rules);
        Assert.Equal(["currency;t1exalted", "currency;t2divine", null, "currency;trash"], doc.Blocks.Select(b => b.Key));
        Assert.Equal("3-STRICT", FilterImport.Strictness("#\n# TYPE:     3-STRICT\n"));
    }

    [Fact]
    public void Rules_the_copied_text_cannot_settle_are_named_as_unsure()
    {
        var doc = FilterDocument.Parse("Show # $type->a $tier->mods\n\tHasExplicitMod \"Merciless\"\n\nHide # $type->a $tier->rest\n\tRarity Rare\n");
        var item = new SimItem { BaseType = "Ring", Class = "Rings", Rarity = "Rare", Unknown = ["HasExplicitMod"] };
        var match = FilterMatcher.Match(doc, item, 83);
        Assert.Equal(("Hide", "a;mods"), (match.Visibility, Assert.Single(match.Unsure).Key));
    }

    [Fact]
    public void Saved_filters_reopen_and_never_share_a_game_file()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lf-lib-" + Guid.NewGuid().ToString("N"));
        try
        {
            var library = new FilterLibrary(folder);
            string first = library.Save(null, new FilterCustomization { Name = "Leveling", Strictness = "0-SOFT" });
            string second = library.Save(null, new FilterCustomization { Name = "Leveling!" });
            Assert.Equal("Leveling! 2", library.Read(second)!.Name);
            Assert.Equal("0-SOFT", library.Read(first)!.Strictness);
            Assert.Equal([KeyValuePair.Create(first, "Leveling"), KeyValuePair.Create(second, "Leveling! 2")], new FilterLibrary(folder).Names());
            // Another program changed a file: its new name is seen.
            File.WriteAllText(Path.Combine(folder, first + ".json"), new FilterCustomization { Name = "Acts" }.ToJson());
            Assert.Contains(KeyValuePair.Create(first, "Acts"), library.Names());
            library.Delete(second);
            Assert.Equal(first, Assert.Single(library.Names()).Key);
            Assert.Null(library.Read(second));
            Assert.Throws<ArgumentException>(() => library.Delete(@"..\x"));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void An_empty_tier_never_matches_everything()
    {
        const string Empty = "#Show # $type->currency $tier->t2divine\n#\tClass == \"Stackable Currency\"\n\nHide # $type->currency $tier->trash\n\tClass == \"Stackable Currency\"\n";
        var rules = OptionFile.Rules(OptionFile.Parse(Options)).ToList();
        FilterBlock Tier(Action<RuleChange> change)
        {
            var custom = new FilterCustomization();
            change(custom.For("Currency God Tier 2"));
            var doc = FilterDocument.Parse(Empty);
            custom.ApplyTo(doc, rules);
            return doc.ByKey()["currency;t2divine"];
        }
        Assert.True(Tier(c => c.Visibility = "Show").Disabled);
        // An item moved into it turns it on.
        var filled = Tier(c => c.Items = ["Exalted Orb"]);
        Assert.Equal((false, "\"Exalted Orb\""), (filled.Disabled, filled.Find("BaseType")!.Value.Replace("== ", "")));
        // An imported filter that uses the tier brings its items along.
        var theirs = FilterDocument.Parse("Show # $type->currency $tier->t2divine\n\tClass == \"Stackable Currency\"\n\tBaseType == \"Divine Orb\"\n");
        Assert.Equal(["Divine Orb"], FilterImport.Read(theirs, FilterDocument.Parse(Empty), rules, Names).Rules["Currency God Tier 2"].Items);
    }

    [Theory]
    [InlineData("Show\n\tBaseType \"Divine Orb", "BaseType \"Divine Orb")]
    [InlineData("Show BaseType \"Divine Orb\"", "Show BaseType \"Divine Orb\"")]
    [InlineData("Show\n\tRarity Foo", "Rarity Foo")]
    [InlineData("Show\n\tSetTextColor red", "SetTextColor red")]
    [InlineData("Show\n\tItemLevel >= abc", "ItemLevel >= abc")]
    [InlineData("Show\n\tSetFontSize", "SetFontSize")]
    [InlineData("hello\nShow", "hello")]
    [InlineData("Show # mine\n\tBaseType == \"Divine Orb\" # top\n\tRarity <= Rare\n\tSocketGroup RGB\n\tPlayAlertSound 1 300\n\tContinue", null)]
    public void A_rule_the_client_could_not_read_is_found(string text, string? line) => Assert.Equal(line, FilterConverter.Unreadable(text));

    [Fact]
    public void Items_retail_does_not_drop_are_never_hidden_unless_named()
    {
        string checkout = Path.Combine(Path.GetTempPath(), "lf-sql-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(checkout, "sql", "updates", "client");
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "1_ItemClasses.sql"), "INSERT INTO \"ItemClasses\" (\"_row\", \"Name\", \"ItemClassCategory\") VALUES\n(0, 'Amulets', 1),\n(1, 'Nothing', NULL);\n");
            File.WriteAllText(Path.Combine(folder, "1_BaseItemTypes.sql"), "INSERT INTO \"BaseItemTypes\" (\"_row\", \"ItemClassesKey\", \"Name\") VALUES\n"
                + "(0, 0, 'Coral Amulet'),\n(1, 0, 'Ashscale Talisman'),\n(2, 0, 'Deep One''s Talisman'),\n(3, 1, 'Placeholder'),\n(4, NULL, 'Classless');\n");
            var names = ClientItemNames.Load(checkout, ["Coral Amulet"]);
            // The client refuses a name of no class it can drop.
            Assert.Equal(["Ashscale Talisman", "Deep One's Talisman"], names.Unlisted);
            Assert.False(names.Has(FilterNames.BaseType, "Placeholder", true));

            var doc = FilterDocument.Parse("Show\n\tRarity Unique\n\nHide\n\tBaseType == \"Deep One's Talisman\"\n\nHide\n\tRarity <= Rare\n");
            LegacyItems.KeepShown(doc, names);
            string Sees(string name, string rarity = "Rare", params string[] flags) =>
                FilterMatcher.Match(doc, new SimItem { BaseType = name, Class = "Amulets", Rarity = rarity, Flags = new(flags, StringComparer.OrdinalIgnoreCase) }, 83).Visibility;
            Assert.Equal("Hide", Sees("Coral Amulet"));
            Assert.Equal("Show", Sees("Ashscale Talisman"));
            Assert.Equal("Show", Sees("Coral Amulet", "Rare", "HasCruciblePassiveTree"));
            Assert.Equal("Hide", Sees("Deep One's Talisman"));
            Assert.Null(FilterConverter.Unreadable(doc.ToString()));
        }
        finally { Directory.Delete(checkout, true); }
    }

    [Fact]
    public void A_missing_sound_file_never_costs_the_filter()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lf-snd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "pack"));
        try
        {
            File.WriteAllText(Path.Combine(folder, "pack", "orb.mp3"), "");
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "");
            Assert.Equal(["pack/orb.mp3"], CustomSounds.In(folder));
            var doc = FilterDocument.Parse("Show\n\tCustomAlertSound \"pack/orb.mp3\" 200\n\nShow\n\tCustomAlertSound \"gone.mp3\"\n");
            Assert.Equal(["gone.mp3"], CustomSounds.MakeOptional(doc, folder));
            Assert.Equal("Show\n\tCustomAlertSoundOptional \"pack/orb.mp3\" 200\n\nShow\n\tCustomAlertSoundOptional \"gone.mp3\"\n", doc.ToString());
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void A_newer_clients_names_and_keywords_are_its_own()
    {
        string checkout = Path.Combine(Path.GetTempPath(), "lf-new-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(checkout, "sql", "updates", "client"), client = Path.Combine(checkout, "Client");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(client);
        try
        {
            // A later game: Viscera came, Divine Orb went, and its program knows Fated.
            File.WriteAllText(Path.Combine(folder, "1_ItemClasses.sql"), "INSERT INTO \"ItemClasses\" (\"_row\", \"Name\", \"ItemClassCategory\") VALUES\n(0, 'Viscera', 1);\n");
            File.WriteAllText(Path.Combine(folder, "1_BaseItemTypes.sql"), "INSERT INTO \"BaseItemTypes\" (\"_row\", \"ItemClassesKey\", \"Name\") VALUES\n(0, 0, 'Mycelium Core'),\n(1, 0, 'Exalted Orb');\n");
            File.WriteAllText(Path.Combine(folder, "1_GemEffects.sql"), "INSERT INTO \"GemEffects\" (\"_row\", \"Name\", \"Id\") VALUES\n(0, 'Holy Hammers of Spirals', 'x');\n");
            File.WriteAllBytes(Path.Combine(client, "Game.exe"), System.Text.Encoding.Unicode.GetBytes("\0Corrupted\0Fated\0Unfated\0"));
            var names = ClientItemNames.Load(checkout, ["Divine Orb", "Exalted Orb"]);
            Assert.Equal(["Mycelium Core"], names.Unlisted);
            Assert.True(names.Has(FilterNames.BaseType, "Holy Hammers of Spirals", true));

            const string Newer = "Show\n\tFated True\n\tClass \"Viscera\"\n\tBaseType == \"Mycelium Core\"\n";
            Assert.Equal((Newer, 0), (FilterConverter.Convert(Newer, names).Text, FilterConverter.Convert(Newer, names).DisabledRules));
            Assert.Equal(1, FilterConverter.Convert("Show\n\tOtherworldly True\n", names).DisabledRules);
            Assert.Equal("Show\n\tBaseType == \"Exalted Orb\"\n", FilterConverter.Convert("Show\n\tBaseType == \"Divine Orb\" \"Exalted Orb\"\n", names).Text);
        }
        finally { Directory.Delete(checkout, true); }
    }

    /// <summary>The editor's engine over its own small base, options and catalog, without the network.</summary>
    static EditorRule RuleOver(string filter, string id, out FilterEditor editor)
    {
        editor = new FilterEditor(Path.GetTempPath, Path.GetTempPath(), new HttpClient(), () => null);
        var blocks = FilterDocument.Parse(filter).ByKey();
        var option = OptionFile.Rules(OptionFile.Parse(Options)).First(r => r.Id == id);
        return new EditorRule(editor, option, blocks[option.Key]);
    }

    [Fact]
    public void A_rule_keeps_only_what_differs_from_its_base_and_says_when_it_changes()
    {
        var rule = RuleOver(Filter, "Currency God Tier 1", out var editor);
        int told = 0;
        rule.PropertyChanged += (_, _) => told++;
        Assert.Equal((45, "Red", "Show", false), (rule.Look.FontSize, rule.Look.Beam, rule.Action, rule.IsChanged));

        rule.Set("SetFontSize", "40");
        Assert.Equal((40, true, 1), (rule.Look.FontSize, rule.IsChanged, told));
        rule.Set("SetFontSize", "45");
        Assert.False(rule.IsChanged);
        rule.Set("SetFontSize", "45");
        Assert.Equal(2, told);   // nothing changed, nothing said

        // The player's file takes the place of the game's sound, and the other way round.
        rule.SetSound("6", null, 200);
        Assert.Equal(("6", 200, null), (rule.Look.Sound, rule.Look.Volume, rule.Look.OwnSound));
        rule.SetSound(null, "pack/orb.mp3", 150);
        Assert.Equal((null, 150, "pack/orb.mp3"), (rule.Look.Sound, rule.Look.Volume, rule.Look.OwnSound));
        rule.SetSound(null, null, 150);
        Assert.False(rule.IsChanged);

        rule.SetColor("SetTextColor", new FilterColor(1, 2, 3, 4));
        Assert.Equal(new FilterColor(1, 2, 3, 4), rule.Look.Text);
        rule.AddItem("divine orb");   // it has Divine Orb
        rule.AddItem("Exalted Orb");
        Assert.Equal(["Divine Orb", "Mirror of Kalandra", "Exalted Orb"], rule.Items);
        rule.RemoveItems(["Exalted Orb"]);
        rule.Action = "Hide";
        rule.Reset();
        Assert.Equal((false, "Show", 0), (rule.IsChanged, rule.Action, editor.Custom.Rules.Count));
    }

    [Fact]
    public void An_empty_tier_shows_on_with_its_first_item()
    {
        var rule = RuleOver("#Show # $type->currency $tier->t2divine\n#\tClass == \"Stackable Currency\"\n", "Currency God Tier 2", out _);
        Assert.True(rule.IsOff);
        rule.AddItem("Exalted Orb");
        Assert.Equal((true, "Show"), (rule.IsShown, rule.Action));
        rule.RemoveItems(["Exalted Orb"]);
        Assert.True(rule.IsOff);
    }

    [Fact]
    public void A_condition_changes_only_to_another_number()
    {
        const string Stacks = "Show # $type->currency $tier->t1exalted\n\tStackSize >= 6\n";
        FilterEditor editor = new(Path.GetTempPath, Path.GetTempPath(), new HttpClient(), () => null);
        EditorRule Over(string filter) => new(editor, new OptionRule("x", "currency;t1exalted", 0, "SHD", ["StackSize", "Sockets?"], "X", null, "", "BaseType", null), FilterDocument.Parse(filter).Blocks.First());
        var rule = Over(Stacks);
        Assert.Equal([new RuleNumber("StackSize", ">=", "6"), new RuleNumber("Sockets", ">=", "")], rule.Numbers);
        rule.SetNumber("StackSize", ">=", "6");
        rule.SetNumber("StackSize", ">=", "8o");
        Assert.False(rule.IsChanged);
        rule.SetNumber("StackSize", ">", "8");
        Assert.Equal("> 8", rule.Line("StackSize"));
        rule.SetNumber("StackSize", ">", "");
        Assert.Null(rule.Line("StackSize"));
        // Letters are not a number to edit.
        Assert.DoesNotContain(Over("Show # $type->currency $tier->t1exalted\n\tSockets >= AAAA\n").Numbers, n => n.Keyword == "Sockets");
    }

    [Fact]
    public async Task Nothing_is_saved_or_written_while_no_filter_is_open()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lf-none-" + Guid.NewGuid().ToString("N"));
        var editor = new FilterEditor(() => folder, folder, new HttpClient(), () => null);
        editor.Custom.TemporaryBeams = true;
        editor.Edited();
        Assert.False(editor.Unsaved);
        await editor.SaveAsync();
        editor.SaveNow();
        await Assert.ThrowsAsync<InvalidOperationException>(editor.WriteAsync);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void A_copy_of_a_filter_is_its_own_and_reads_the_same()
    {
        var doc = FilterDocument.Parse(Filter);
        var copy = doc.Copy();
        Assert.Equal(Filter, copy.ToString());
        copy.ByKey()["currency;t1exalted"].Set("SetFontSize", "20");
        copy.ByKey()["currency;t2divine"].Disabled = false;
        Assert.Equal(Filter, doc.ToString());
        Assert.Contains("SetFontSize 20", copy.ToString());

        var custom = new FilterCustomization { Name = "A", TemporaryBeams = true, OwnRules = [new OwnRule { Text = "Show", Before = "x" }] };
        custom.For("r").Items = ["Divine Orb"];
        custom.For("r").Lines["SetFontSize"] = null;
        var other = custom.Copy();
        Assert.Equal(custom.ToJson(), other.ToJson());
        other.For("r").Items!.Add("Exalted Orb");
        other.For("r").Lines["PlayEffect"] = "Red";
        other.OwnRules[0].Text = "Hide";
        Assert.Equal(["Divine Orb"], custom.For("r").Items);
        Assert.Equal(("Show", 1), (custom.OwnRules[0].Text, custom.For("r").Lines.Count));
    }

    [Fact]
    public void A_keyword_is_found_across_the_pieces_the_client_is_read_in()
    {
        string checkout = Path.Combine(Path.GetTempPath(), "lf-exe-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(checkout, "sql", "updates", "client"), client = Path.Combine(checkout, "Client");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(client);
        try
        {
            File.WriteAllText(Path.Combine(folder, "1_ItemClasses.sql"), "INSERT INTO \"ItemClasses\" (\"_row\", \"Name\", \"ItemClassCategory\") VALUES\n(0, 'Rings', 1);\n");
            File.WriteAllText(Path.Combine(folder, "1_BaseItemTypes.sql"), "INSERT INTO \"BaseItemTypes\" (\"_row\", \"X\", \"ItemClassesKey\", \"Name\") VALUES\n(0, '[1,2)',  0, 'It''s, a (Ring)');\n");
            byte[] word = System.Text.Encoding.Unicode.GetBytes("\0Fated\0");
            // Cut in two by the end of the first piece, at every place it can be.
            foreach (int before in Enumerable.Range((1 << 16) - word.Length - 1, word.Length + 2))
            {
                File.WriteAllBytes(Path.Combine(client, "Game.exe"), [.. Enumerable.Repeat((byte)7, before), .. word, 7, 7, 7]);
                var names = ClientItemNames.Load(checkout, []);
                Assert.True(names.ClientHas("Fated"), $"at {before}");
                Assert.False(names.ClientHas("Fate"));
                Assert.Equal(["It's, a (Ring)"], names.Unlisted);
            }
        }
        finally { Directory.Delete(checkout, true); }
    }

    sealed class StubHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reply(request, cancellationToken);
    }

    [Fact]
    public async Task Cancelling_a_download_propagates_cancellation_while_timeout_stays_a_download_error()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lf-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var blocking = new HttpClient(new StubHttp(async (_, stop) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, stop);
                throw new InvalidOperationException();
            }));
            var editor = new FilterEditor(() => folder, folder, blocking, () => null);
            using var cts = new CancellationTokenSource();
            var opening = editor.OpenAsync(stop: cts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
            Assert.Equal("", editor.Id);

            // An HTTP timeout (not caller cancellation) is still reported as a download failure.
            using var timingOut = new HttpClient(new StubHttp((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timed out"))));
            var other = new FilterEditor(() => folder, folder, timingOut, () => null);
            await Assert.ThrowsAsync<IOException>(() => other.OpenAsync());

            // Import behaves the same way: caller cancel propagates; timeout becomes a download failure.
            string file = Path.Combine(folder, "sample.filter");
            File.WriteAllText(file, "Show\n\tBaseType == \"Divine Orb\"\n");
            var importStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var importBlocking = new HttpClient(new StubHttp(async (_, stop) =>
            {
                importStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, stop);
                throw new InvalidOperationException();
            }));
            var importing = new FilterEditor(() => folder, folder, importBlocking, () => null);
            using var importCts = new CancellationTokenSource();
            var task = importing.ImportAsync(file, convert: true, importCts.Token);
            await importStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            importCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

            await Assert.ThrowsAsync<IOException>(() => other.ImportAsync(file, convert: true));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void ClientHas_skips_short_and_non_ascii_keywords()
    {
        string checkout = Path.Combine(Path.GetTempPath(), "lf-kw-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(checkout, "sql", "updates", "client"), client = Path.Combine(checkout, "Client");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(client);
        try
        {
            File.WriteAllText(Path.Combine(folder, "1_ItemClasses.sql"), "INSERT INTO \"ItemClasses\" (\"_row\", \"Name\", \"ItemClassCategory\") VALUES\n(0, 'Rings', 1);\n");
            File.WriteAllText(Path.Combine(folder, "1_BaseItemTypes.sql"), "INSERT INTO \"BaseItemTypes\" (\"_row\", \"X\", \"ItemClassesKey\", \"Name\") VALUES\n(0, '[1,2)', 0, 'Iron Ring');\n");
            File.WriteAllBytes(Path.Combine(client, "Game.exe"), System.Text.Encoding.Unicode.GetBytes("\0ab\0物品\0Foo_Bar\0Fated\0"));
            var names = ClientItemNames.Load(checkout, []);
            Assert.True(names.ClientHas("Fated"));
            Assert.False(names.ClientHas("ab"));
            Assert.False(names.ClientHas("物品"));
            Assert.False(names.ClientHas("Foo_Bar"));
        }
        finally { Directory.Delete(checkout, true); }
    }
}
