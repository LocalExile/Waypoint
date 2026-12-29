using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;

namespace Launcher.Core.DepotAssets;

/// <summary>An enabled mod that still has missing required depot assets after local cache restoration.</summary>
public sealed record DepotAssetModMissing(
    string ModId,
    string ModName,
    IReadOnlyList<DepotAssetDeclaration> AllAssets,
    IReadOnlyList<DepotAssetDeclaration> MissingRequiredAssets,
    DepotAssetPlan Plan);

/// <summary>A mod's missing depot assets queued for opt-in consent and targeted Steam chunk download.</summary>
public sealed record DepotAssetDownloadRequest(
    string ModId,
    string ModName,
    IReadOnlyList<DepotAssetDeclaration> Assets,
    DepotAssetPlan Plan);

/// <summary>Result of checking enabled client mods for missing required depot assets before launch.</summary>
public sealed record DepotAssetLaunchCheckResult(
    int RestoredCount,
    IReadOnlyList<DepotAssetModMissing> MissingMods)
{
    public bool HasMissingRequired => MissingMods.Count > 0;

    public int TotalMissingRequiredAssets => MissingMods.Sum(m => m.MissingRequiredAssets.Count);

    public long TotalEstimatedBytes => DepotAssetPromptFormatter.SumBytes(MissingMods.Select(m => m.Plan.TotalEstimatedBytes));
}

/// <summary>
/// Inspects installed client mods with <c>nativeClient.depotAssets</c>, silently restores any
/// cached-but-undeployed verified files from <see cref="DepotAssetCache"/>, and reports mods
/// still missing assets (with zero Steam network access).
/// </summary>
public static class DepotAssetLaunchCheck
{
    /// <summary>
    /// Checks all enabled client mods in <paramref name="localExileRoot"/>, silently restores any
    /// already-cached files, and returns mods still missing required (<c>optional == false</c>) depot assets.
    /// Disabled mods and missing optional (<c>optional == true</c>) assets are ignored.
    /// </summary>
    public static DepotAssetLaunchCheckResult CheckEnabledMods(
        string localExileRoot,
        string? modFolder = null,
        DepotAssetCache? cache = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localExileRoot);
        cache ??= new DepotAssetCache();

        var ledger = WaypointModInstaller.ReadLedger(localExileRoot);
        string serverModsRoot = modFolder ?? WaypointModInstaller.GetServerBinariesRoot(localExileRoot);
        var serverChoices = ModCatalog.ReadChoices(serverModsRoot);

        var candidates = new List<(string ModId, string ModName, IReadOnlyList<DepotAssetDeclaration> Assets)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var record in NativeModsClientStore.EnabledRecords(localExileRoot, ledger, modFolder))
        {
            if (record.Manifest.NativeClient?.DepotAssets is { Count: > 0 } assets && seen.Add(record.Id))
                candidates.Add((record.Id, record.Manifest.DisplayName, assets));
        }

        foreach (var manifest in NativeModsClientStore.StandaloneClientMods(localExileRoot, ledger))
        {
            if (manifest.NativeClient?.DepotAssets is not { Count: > 0 } assets)
                continue;
            if (!seen.Add(manifest.Id))
                continue;
            if (serverChoices.TryGetValue(manifest.Id, out bool enabledInServer) && !enabledInServer)
                continue;

            candidates.Add((manifest.Id, manifest.DisplayName, assets));
        }

        int restoredCount = 0;
        var missingMods = new List<DepotAssetModMissing>();

        foreach (var (modId, modName, assets) in candidates)
        {
            var (restored, plan) = CheckMod(localExileRoot, modId, modName, assets, cache);
            restoredCount += restored;

            var missingRequired = plan.MissingAssets.Where(a => !a.Optional).ToList();
            if (missingRequired.Count == 0)
                continue;

            var requiredPlan = BuildPlanForMissing(modId, modName, plan.CachedAssets, missingRequired);
            missingMods.Add(new DepotAssetModMissing(modId, modName, assets, missingRequired, requiredPlan));
        }

        return new DepotAssetLaunchCheckResult(restoredCount, missingMods);
    }

    /// <summary>
    /// Restores any cached verified assets for a single mod and returns the remaining missing plan
    /// (treating already-deployed verified files on disk as satisfied).
    /// </summary>
    public static (int RestoredCount, DepotAssetPlan Plan) CheckMod(
        string localExileRoot,
        string modId,
        string modName,
        IReadOnlyList<DepotAssetDeclaration> assets,
        DepotAssetCache? cache = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localExileRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentNullException.ThrowIfNull(assets);

        cache ??= new DepotAssetCache();
        int restored = 0;
        var satisfied = new List<DepotAssetDeclaration>();
        var missing = new List<DepotAssetDeclaration>();

        foreach (var asset in assets)
        {
            if (cache.IsAssetDeployedAndVerified(localExileRoot, modId, asset))
            {
                satisfied.Add(asset);
                continue;
            }

            if (DualModManifest.IsValidSha256(asset.Sha256)
                && DualModPackageValidator.IsSafeRelativeVirtualPath(asset.TargetPath)
                && cache.TryGetVerifiedPath(asset.Sha256, out string cachedPath))
            {
                cache.DeployAlreadyVerifiedAsset(localExileRoot, modId, asset, cachedPath);
                restored++;
                satisfied.Add(asset);
                continue;
            }

            missing.Add(asset);
        }

        var plan = BuildPlanForMissing(modId, modName, satisfied, missing);
        return (restored, plan);
    }

    /// <summary>
    /// Fast, read-only check suitable for UI menu construction: returns true if any declared depot asset
    /// is not currently present as a physical file under <c>Client/Mods/&lt;modId&gt;/files/</c> (or <c>files.off/</c>),
    /// without SHA-256 hashing or mutating disk.
    /// </summary>
    public static bool HasMissingDepotAssetsFast(
        string localExileRoot,
        string modId,
        IReadOnlyList<DepotAssetDeclaration> assets)
    {
        if (string.IsNullOrWhiteSpace(localExileRoot)
            || !DualModManifest.IsValidId(modId)
            || assets is not { Count: > 0 })
            return false;

        try
        {
            string clientModsRoot = WaypointModInstaller.GetClientModsRoot(localExileRoot);
            string modDir = Path.Combine(clientModsRoot, modId);
            if (!Directory.Exists(modDir) || !DualModPackageValidator.IsPhysicalPath(modDir))
                return true;

            string filesDir = DepotAssetCache.ResolveModFilesRoot(modDir);
            string fullFilesRoot = Path.GetFullPath(filesDir);
            string rootWithSep = fullFilesRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullFilesRoot
                : fullFilesRoot + Path.DirectorySeparatorChar;
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            foreach (var asset in assets)
            {
                if (!DualModPackageValidator.IsSafeRelativeVirtualPath(asset.TargetPath))
                    continue;

                string normalizedTarget = DualModPackageValidator.NormalizeVirtualPath(asset.TargetPath);
                string destPath = Path.Combine(filesDir, Path.Combine(normalizedTarget.Split('/')));
                string fullDest = Path.GetFullPath(destPath);
                if (!fullDest.StartsWith(rootWithSep, cmp))
                    continue;

                if (!File.Exists(destPath) || !DualModPackageValidator.IsPhysicalPath(destPath))
                    return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static DepotAssetPlan BuildPlanForMissing(
        string modId,
        string modName,
        IReadOnlyList<DepotAssetDeclaration> satisfied,
        IReadOnlyList<DepotAssetDeclaration> missing)
    {
        var groups = missing
            .Where(a => a.TryGetManifestId(out _))
            .GroupBy(a =>
            {
                a.TryGetManifestId(out ulong manifestId);
                return (a.AppId, a.DepotId, manifestId);
            })
            .Select(g => new DepotManifestGroup(g.Key.AppId, g.Key.DepotId, g.Key.manifestId, g.ToList()))
            .ToList();

        long totalEstimated = DepotAssetPromptFormatter.SumBytes(missing.Select(a => a.EstimatedBytes ?? 0L));
        string displayName = string.IsNullOrWhiteSpace(modName) ? modId : modName;
        return new DepotAssetPlan(modId, displayName, satisfied, missing, groups, totalEstimated);
    }
}
