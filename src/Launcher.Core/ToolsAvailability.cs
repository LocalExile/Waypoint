using Waypoint.Pob;

namespace Launcher.Core;

/// <summary>
/// Whether the folder's extracted game data supports the optional Tools cards (map viewer and Path of Building importer).
/// Evaluated on demand off the UI thread so data generated after startup (for example, <c>data/client.db</c> built on the
/// first server start) enables the cards without restarting Waypoint.
/// </summary>
public sealed record ToolsAvailability(bool MapReady, bool PobReady, string? PobMissingReason)
{
    public static ToolsAvailability Evaluate(string repoRoot, bool isInstall)
    {
        bool mapReady = !isInstall && MapViewerHelper.IsAvailable(repoRoot);
        bool pobReady = PobBuildImporter.IsDataAvailable(repoRoot, out string? pobMissing);
        return new(mapReady, pobReady, pobMissing);
    }
}
