using System.Globalization;
using System.Text.RegularExpressions;

namespace Waypoint.Pob;

internal static class PobTinctures
{
    internal sealed record Line(PobModSection Section, string Text, bool Fractured, Match ExportedRange);
    sealed record Roll(Line Line, int Value);

    const string Effect = "local_tincture_mod_effect_+%";
    static readonly Regex Number = new(@"[+-]?\d+", RegexOptions.CultureInvariant);

    // The exported client.db stat_descriptions table omits the tincture-specific descriptions.
    // Only the wording is supplied here. Modifier identities, grouping, tiers and ranges come from Mods.
    static readonly Dictionary<string, string> Stats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["#% increased effect"] = Effect,
        ["#% reduced effect"] = Effect,
        ["#% increased Mana Burn rate"] = "local_tincture_toxicity_rate_+%",
        ["#% reduced Mana Burn rate"] = "local_tincture_toxicity_rate_+%",
        ["#% increased Cooldown Recovery Rate"] = "local_tincture_cooldown_recovery_+%",
        ["#% increased Critical Strike Chance with Melee Weapons"] = "critical_strike_chance_+%_with_tinctured_weapons",
        ["#% increased Elemental Damage with Melee Weapons"] = "elemental_damage_+%_with_tinctured_weapons",
        ["#% reduced Enemy Stun Threshold with Melee Weapons"] = "stun_threshold_reduction_+%_with_tinctured_weapons",
        ["#% increased Stun Duration with Melee Weapons"] = "stun_duration_+%_with_tinctured_weapons",
        ["#% chance to Ignite with Melee Weapons"] = "chance_to_ignite_%_with_tinctured_weapons",
        ["#% increased Damage with Ignite from Melee Weapons"] = "ignite_damage_+%_with_tinctured_weapons",
        ["#% chance to Freeze with Melee Weapons"] = "chance_to_freeze_%_with_tinctured_weapons",
        ["#% increased Effect of Chill from Melee Weapons"] = "chill_effect_+%_with_tinctured_weapons",
        ["#% chance to Shock with Melee Weapons"] = "chance_to_shock_%_with_tinctured_weapons",
        ["#% increased Effect of Shock from Melee Weapons"] = "shock_effect_+%_with_tinctured_weapons",
        ["#% chance to Poison with Melee Weapons"] = "chance_to_poison_on_hit_%_with_tinctured_weapons",
        ["#% increased Damage with Poison from Melee Weapons"] = "poison_damage_+%_with_tinctured_weapons",
        ["#% chance to cause Bleeding with Melee Weapons"] = "chance_to_bleed_on_hit_%_with_tinctured_weapons",
        ["#% increased Damage with Bleeding from Melee Weapons"] = "bleeding_damage_+%_with_tinctured_weapons",
        ["Gain # Rage on Melee Weapon Hit"] = "gain_x_rage_on_hit_with_tinctured_weapons",
        ["#% chance to Blind Enemies on Hit with Melee Weapons"] = "chance_to_blind_on_hit_%_with_tinctured_weapons",
        ["#% increased Effect of Blind from Melee Weapons"] = "blind_effect_+%_with_tinctured_weapons",
        ["#% increased Duration of Elemental Ailments from Melee Weapon Attacks"] = "elemental_ailment_duration_+%_with_tinctured_weapons",
        ["#% to Damage over Time Multiplier with Melee Weapon Attacks"] = "damage_over_time_multiplier_+_with_tinctured_weapons",
        ["Melee Weapon Damage Penetrates #% Elemental Resistances"] = "penetrate_elemental_resistances_%_with_tinctured_weapons",
        ["#% to Melee Weapon Critical Strike Multiplier"] = "critical_strike_multiplier_+_with_tinctured_weapons",
        ["#% increased Melee Weapon Attack Speed"] = "attack_speed_+%_with_tinctured_weapons",
        ["#% increased Melee Weapon Damage against Enemies that are on Low Life"] = "tinctured_weapon_damage_+%_vs_enemies_that_are_on_low_life",
        ["Gain # Life per Enemy Killed with Melee Weapons"] = "life_gained_on_killing_enemies_with_tinctured_weapons",
        ["Gain # Mana per Enemy Killed with Melee Weapons"] = "base_mana_gained_on_tinctured_weapon_kill",
        ["Gain # Life per Enemy Hit with Melee Weapons"] = "life_gained_on_hitting_enemies_with_tinctured_weapons",
        ["Gain # Mana per Enemy Hit with Melee Weapons"] = "mana_gained_on_hitting_enemies_with_tinctured_weapons",
        ["#% increased Flask Charges gained from Kills with Melee Weapons"] = "flask_charges_granted_from_tinctured_weapon_kills_+%",
        ["Melee Weapon Hits have #% chance to ignore Enemy Physical Damage Reduction"] = "hits_ignore_enemy_monster_physical_damage_reduction_%_chance_with_tinctured_weapons",
        ["Does not inflict Mana Burn over time"] = "local_cannot_generate_toxicity_stacks_over_time",
        ["Inflicts Mana Burn on you when you Hit an Enemy with a Melee Weapon"] = "toxicity_stacks_gained_on_hit_with_tinctured_weapons",
        ["#% to Item Rarity per Mana Burn, up to a maximum of 100%"] = "item_rarity_+%_per_toxicity_up_to_100%_from_tincture",
        ["#% increased Rarity of Items found per Mana Burn, up to a maximum of 100%"] = "item_rarity_+%_per_toxicity_up_to_100%_from_tincture",
        ["Melee Weapon Attacks have Culling Strike"] = "culling_strike_with_tinctured_weapons",
        ["Melee Weapon Hits Inflict # Withered Debuffs for 2 seconds"] = "apply_X_wither_stacks_for_2_seconds_with_tinctured_weapons",
        ["#% chance to inflict a Grasping Vine on Melee Weapon Hit"] = "chance_to_apply_grasping_vines_on_tinctured_weapon_hit_%",
        ["Melee Strike Skills deal Splash Damage to surrounding targets"] = "melee_splash_with_tinctured_weapons",
        ["Melee Weapon Damage Penetrates #% Elemental Resistances per Mana Burn, up to a maximum of 200%"] = "penetrate_elemental_resistances_%_per_toxicity_with_tinctured_weapons",
        ["# Fire Damage taken from Hits per Mana Burn"] = "fire_damage_taken_+_per_toxicity_from_tincture",
        ["#% chance to refresh Ignite Duration on Melee Weapon Hit"] = "refresh_ignite_duration_on_tinctured_weapon_hit_%_chance",
        ["Cover Full Life Enemies in Ash for # seconds on Melee Weapon Hit"] = "tinctured_weapon_cover_in_ash_on_hit_for_X_seconds_vs_full_life_enemies",
    };

    public static IEnumerable<(ItemMod Mod, bool Fractured)> Resolve(ItemCatalog.BaseType type, NativeItem item,
        string name, IReadOnlyList<Line> lines, IReadOnlyList<(ItemMod Mod, bool Fractured)> direct, ModCatalog catalog,
        UniqueCatalog.UniqueDefinition? unique, List<string> warnings)
    {
        var rolls = new Dictionary<(PobModSection Section, string Stat), Roll>();
        foreach (var line in lines)
        {
            string wording = Number.Replace(line.Text, "#", 1);
            var number = Number.Match(line.Text);
            int value = 1;
            if (!Stats.TryGetValue(wording, out string? stat)
                || number.Success && !int.TryParse(number.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                throw new PobUnsupportedException($"{name}: unsupported tincture modifier '{line.Text}'");
            if (wording.StartsWith("#% reduced ", StringComparison.OrdinalIgnoreCase) && stat.StartsWith("local_", StringComparison.Ordinal))
                value = -value;
            if (!rolls.TryAdd((line.Section, stat), new(line, value)))
                throw new PobUnsupportedException($"{name}: repeated tincture stat in '{line.Text}'");
        }

        long effect = rolls.GetValueOrDefault((PobModSection.Explicit, Effect))?.Value ?? 0;
        foreach (var (mod, _) in direct)
            if (catalog.ByHash(mod.Hash) is { } row)
                for (int i = 0; i < row.Stats.Count; i++)
                    if (row.Stats[i].Name == Effect) effect += mod.Values[i];
        long percent = Math.Max(0, 100 + effect) * (100 + item.Quality) / 100;

        var affixes = catalog.All.Where(m => m.Domain == type.ModDomain && m.Level <= item.ItemLevel
            && m.GenerationType is 1 or 2 && (item.Rarity != PobItemRarity.Magic || name == type.Name
                || (m.GenerationType == 1 ? name.StartsWith(m.Name + " ", StringComparison.OrdinalIgnoreCase)
                    : name.EndsWith(" " + m.Name, StringComparison.OrdinalIgnoreCase)))).ToArray();

        while (rolls.Count > 0)
        {
            var (key, first) = rolls.First();
            IEnumerable<ModCatalog.Mod> pool = key.Section switch
            {
                PobModSection.Implicit when unique is { OwnImplicits: true } =>
                    (unique.Implicits ?? []).Select(catalog.ById).OfType<ModCatalog.Mod>(),
                PobModSection.Implicit => type.Implicits ?? [],
                PobModSection.Explicit when item.Rarity is PobItemRarity.Magic or PobItemRarity.Rare => affixes,
                PobModSection.Explicit when unique is not null => unique.Mods.Select(catalog.ById).OfType<ModCatalog.Mod>(),
                _ => [],
            };
            var candidates = new List<ItemMod>();
            // The server's definition of a unique can lack a modifier the export shows: leave that line out, keep the item.
            if (key.Section == PobModSection.Explicit && item.Rarity == PobItemRarity.Unique && unique is not null
                && !pool.Any(m => m.Stats.Any(s => s.Name == key.Stat)))
            {
                warnings.Add($"Skipped modifier on {type.Name}: the server's {name} has no modifier for '{first.Line.Text}'.");
                rolls.Remove(key);
                continue;
            }
            foreach (var mod in pool.Where(m => m.Stats.Any(s => s.Name == key.Stat)))
            {
                var values = new List<int>();
                foreach (var stat in mod.Stats)
                {
                    if (!rolls.TryGetValue((key.Section, stat.Name), out var roll))
                    {
                        if (stat.Min != 0 || stat.Max != 0) break;
                        values.Add(0);
                        continue;
                    }
                    if (roll.Line.Fractured != first.Line.Fractured
                        || Recover(roll, stat, percent) is not int raw)
                        break;
                    values.Add(raw);
                }
                if (values.Count == mod.Stats.Count) candidates.Add(new(key.Section, mod.Hash, values));
            }
            // A prefix can provide both effect and mana burn. Consume the complete modifier together.
            var best = candidates.OrderByDescending(c => c.Values.Count).Take(2).ToArray();
            if (best.Length == 0 || best.Length == 2 && best[0].Values.Count == best[1].Values.Count)
                throw new PobUnsupportedException($"{name}: cannot uniquely recover the tincture modifier '{first.Line.Text}'");
            var match = best[0];
            foreach (var stat in catalog.ByHash(match.Hash)!.Stats)
                rolls.Remove((key.Section, stat.Name));
            yield return (match, first.Line.Fractured);
        }
    }

    static int? Recover(Roll roll, ModCatalog.ModStat stat, long percent)
    {
        long low = Math.Min(stat.Min, stat.Max), high = Math.Max(stat.Min, stat.Max);
        if (roll.Line.ExportedRange is { Success: true } range)
        {
            // A PoB slider encodes a native tier directly; confirm both endpoints before using it.
            if (!int.TryParse(range.Groups[1].Value, CultureInfo.InvariantCulture, out int a)
                || !int.TryParse(range.Groups[2].Value, CultureInfo.InvariantCulture, out int b)) return null;
            if (high <= 0 && a >= 0 && b >= 0) (a, b) = (-a, -b);
            return Math.Min(a, b) == low && Math.Max(a, b) == high && roll.Value >= low && roll.Value <= high
                ? roll.Value : null;
        }
        if (!stat.Scalable || !Number.IsMatch(roll.Line.Text)) percent = 100;
        if (percent == 0) return roll.Value == 0 && low == high ? (int)low : null;

        // Integer scaling truncates toward zero. Intersect its inverse interval with the native tier.
        long magnitude = Math.Abs((long)roll.Value);
        long first = (magnitude * 100 + percent - 1) / percent;
        long last = ((magnitude + 1) * 100 - 1) / percent;
        low = Math.Max(low, roll.Value > 0 ? first : -last);
        high = Math.Min(high, roll.Value < 0 ? -first : last);
        return low == high ? (int)low : null;
    }
}
