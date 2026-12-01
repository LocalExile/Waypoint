using Launcher.Core.LootFilter;

namespace Waypoint;

/// <summary>The loot filter editor's engine (Launcher.Core's <see cref="FilterEditor"/>) with Waypoint's own places: the game's
/// filter folder, Waypoint's data and the checkout Waypoint runs.</summary>
static class LootFilterEditor
{
    /// <summary>Where the game reads .filter files. On Windows every Path of Exile shares Documents\My Games\Path of Exile, a
    /// separate settings file (ClientSettings) included; on Linux it is the Wine prefix's.</summary>
#if WINDOWS
    static string GameFolder => ClientSettings.Documents;
#else
    static string GameFolder => Path.Combine(Platform.GamePrefix, "drive_c", "users", "steamuser", "Documents", "My Games", "Path of Exile");
#endif

    internal static FilterEditor Create() => new(() => GameFolder, Path.Combine(Settings.Home, "loot-filter"), Updates.Client(), () => Environment.CurrentDirectory);
}
