using Launcher.Core.DepotAssets;
using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;
#if WAYPOINT_LINUX
using Avalonia.Controls;
using Waypoint.Linux.Views;
#else
using System.Windows;
#endif

namespace Waypoint;

/// <summary>
/// Shared UI entry points for targeted Steam depot asset checks after mod install/update,
/// from installed mod actions, and before launching the game client (compiled in both WPF and Avalonia).
/// </summary>
static class DepotAssetLaunchUi
{
    /// <summary>
    /// Silently restores any cached depot assets for a newly installed/updated mod and, if any declared
    /// assets remain missing, opens the opt-in consent &amp; download dialog.
    /// </summary>
    public static bool PromptAfterInstall(Window? owner, string localExileRoot, string modId, string modName, Action<string>? log = null)
    {
        var assets = ReadDeclaredDepotAssets(localExileRoot, modId, modFolder: null);
        if (assets is not { Count: > 0 })
            return true;

        var (restored, plan) = DepotAssetLaunchCheck.CheckMod(localExileRoot, modId, modName, assets);
        if (restored > 0)
            log?.Invoke($"[depot-assets] restored {restored} cached depot asset(s) for {modId}.");

        if (plan.IsSatisfied)
            return true;

        return DepotAssetDownloadWindow.ShowForMod(
            owner,
            localExileRoot,
            new DepotAssetDownloadRequest(modId, modName, assets, plan),
            log);
    }

    /// <summary>
    /// Fast, read-only check for context-menu construction: returns true if <paramref name="entry"/> declares
    /// depot assets and at least one target file is not currently present on disk (no SHA-256 hashing or disk writes).
    /// </summary>
    public static bool HasMissingDepotAssetsFast(string localExileRoot, ModEntry entry)
    {
        try
        {
            var assets = entry.NativeClient?.DepotAssets;
            if (assets is not { Count: > 0 })
                assets = ReadDeclaredDepotAssets(localExileRoot, entry.Id, entry.Folder);
            if (assets is not { Count: > 0 })
                return false;

            return DepotAssetLaunchCheck.HasMissingDepotAssetsFast(localExileRoot, entry.Id, assets);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns a download request if <paramref name="entry"/> declares depot assets and has any missing files
    /// (after silently restoring cached hits); null when satisfied or when no depot assets are declared.
    /// </summary>
    public static DepotAssetDownloadRequest? TryBuildDownloadRequest(string localExileRoot, ModEntry entry)
    {
        try
        {
            var assets = entry.NativeClient?.DepotAssets;
            if (assets is not { Count: > 0 })
                assets = ReadDeclaredDepotAssets(localExileRoot, entry.Id, entry.Folder);
            if (assets is not { Count: > 0 })
                return null;

            var (_, plan) = DepotAssetLaunchCheck.CheckMod(localExileRoot, entry.Id, entry.DisplayTitle, assets);
            return plan.IsSatisfied
                ? null
                : new DepotAssetDownloadRequest(entry.Id, entry.DisplayTitle, assets, plan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs before launching the game client: silently restores any cached depot assets for enabled mods
    /// and prompts with Download now / Launch anyway / Cancel if required depot assets are still missing.
    /// Returns true if the launch should proceed.
    /// </summary>
    public static bool CheckBeforeLaunch(Window? owner, string localExileRoot, string? modFolder, Action<string>? log = null)
    {
        var check = DepotAssetLaunchCheck.CheckEnabledMods(localExileRoot, modFolder);
        if (check.RestoredCount > 0)
            log?.Invoke($"[depot-assets] restored {check.RestoredCount} cached depot asset(s) before launch.");

        if (!check.HasMissingRequired)
            return true;

        string modNames = string.Join(", ", check.MissingMods.Select(m => m.ModName));
        var manifestLines = DepotAssetPromptFormatter.FormatManifestLines(check.MissingMods.Select(m => m.Plan));
        string details = string.Join("\n", manifestLines);

        int choice = Dialog.Show(
            owner,
            DialogKind.Warning,
            L.Text("Missing required Steam depot assets"),
            L.Text("Enabled mod(s) ({0}) are missing {1} required Steam depot asset(s) (estimated download: {2}). Download them from Steam before launching?",
                modNames,
                check.TotalMissingRequiredAssets,
                DepotAssetPromptFormatter.FormatEstimatedSize(check.TotalEstimatedBytes)),
            details.Length > 0 ? details : null,
            [L.Text("Download now"), L.Text("Launch anyway"), L.Text("Cancel")],
            defaultButton: 0);

        if (choice == 1)
            return true;
        if (choice != 0)
            return false;

        var requests = check.MissingMods
            .Select(m => new DepotAssetDownloadRequest(m.ModId, m.ModName, m.MissingRequiredAssets, m.Plan))
            .ToList();

        return DepotAssetDownloadWindow.ShowForMods(owner, localExileRoot, requests, log);
    }

    static IReadOnlyList<DepotAssetDeclaration>? ReadDeclaredDepotAssets(string localExileRoot, string modId, string? modFolder)
    {
        if (!DualModManifest.IsValidId(modId))
            return null;

        string clientModDir = Path.Combine(WaypointModInstaller.GetClientModsRoot(localExileRoot), modId);
        var summary = NativeModsClientStore.ReadNativeClientSummary(clientModDir);
        if (summary?.DepotAssets is { Count: > 0 } clientAssets)
            return clientAssets;

        if (!string.IsNullOrWhiteSpace(modFolder))
        {
            var folderSummary = NativeModsClientStore.ReadNativeClientSummary(modFolder);
            if (folderSummary?.DepotAssets is { Count: > 0 } folderAssets)
                return folderAssets;
        }

        string serverModDir = Path.Combine(WaypointModInstaller.GetServerBinariesRoot(localExileRoot), modId);
        return NativeModsClientStore.ReadNativeClientSummary(serverModDir)?.DepotAssets;
    }
}
