namespace Waypoint;

/// <summary>
/// The rules of the gem crafter, shared by the Windows and the Linux window: a gem's level and quality limits, when it must
/// be corrupted, what an imbued support may be, and the list filters. Pure: nothing here reads the catalog or the screen.
/// </summary>
static class GemCrafting
{
    public const int Quality = 20;
    public const int CorruptedQuality = 23;

    /// <summary>Whether the item is corrupted, however the state is cased in a saved file.</summary>
    public static bool IsCorrupted(CraftedItem item) => HasState(item, "corrupted");

    /// <summary>Whether the item has the state, however it is cased in a saved file.</summary>
    public static bool HasState(CraftedItem item, string state) => item.States.Any(s => string.Equals(s, state, StringComparison.OrdinalIgnoreCase));

    /// <summary>A Vaal gem is always corrupted: it cannot be made uncorrupted.</summary>
    public static bool AlwaysCorrupted(CraftGem gem) => gem.Kind == "vaal";

    /// <summary>Corrupted when the gem is a Vaal gem, its level is above the uncorrupted maximum, or its quality is above 20%.</summary>
    public static bool MustBeCorrupted(CraftGem gem, int level, int quality) =>
        AlwaysCorrupted(gem) || level > gem.MaxLevel || quality > Quality;

    /// <summary>Brings the item's level and quality into the gem's range, marks it corrupted when it must be, and drops the
    /// imbued support of a support gem (only a skill gem takes one).</summary>
    public static void Fit(CraftGem gem, CraftedItem item)
    {
        var crafted = item.Gem ??= new CraftedGem();
        crafted.Level = Math.Clamp(crafted.Level, 1, Math.Max(Math.Max(1, gem.MaxLevel), gem.CorruptedLevel));
        item.Quality = Math.Clamp(item.Quality, 0, CorruptedQuality);
        if (MustBeCorrupted(gem, crafted.Level, item.Quality) && !IsCorrupted(item)) item.States.Add("corrupted");
        if (gem.Support) crafted.Imbued = null;
    }

    /// <summary>Takes the corruption off: the level and quality go back to the uncorrupted limits. A Vaal gem keeps it.</summary>
    public static void Uncorrupt(CraftGem gem, CraftedItem item)
    {
        if (AlwaysCorrupted(gem)) return;
        item.States.RemoveAll(s => string.Equals(s, "corrupted", StringComparison.OrdinalIgnoreCase));
        if (item.Gem is { } crafted) crafted.Level = Math.Max(1, Math.Min(crafted.Level, gem.MaxLevel));
        item.Quality = Math.Min(item.Quality, Quality);
    }

    /// <summary>Whether the gem is in the list filter, and matches the search (in its shown name or its catalog name).</summary>
    public static bool Matches(CraftGem gem, string kindFilter, string search, string name)
    {
        if (!InFilter(gem, kindFilter)) return false;
        if (search.Length == 0) return true;
        return name.Contains(search, StringComparison.OrdinalIgnoreCase) || gem.Name.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the gem is a Trarthan one: its kind says so, or its name does (an older Gateway names it only so).</summary>
    public static bool IsTrarthan(CraftGem gem) => gem.Kind == "trarthan" || gem.Name.EndsWith(" of Trarthus", StringComparison.OrdinalIgnoreCase);

    static bool InFilter(CraftGem gem, string filter) => filter switch
    {
        "skill" => gem.Kind == "ordinary" && !gem.Support && !IsTrarthan(gem),
        "support" => gem.Kind == "ordinary" && gem.Support,
        "transfigured" => gem.Kind == "transfigured",
        "vaal" => gem.Kind == "vaal",
        "awakened" => gem.Kind == "awakened",
        "exceptional" => gem.Kind == "exceptional",
        "trarthan" => IsTrarthan(gem),
        _ => true,
    };
}
