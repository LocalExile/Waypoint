using System.Security.Cryptography;
using LocalExile.Client.Waypoint;

namespace Launcher.Core.DepotAssets;

/// <summary>
/// Plans, downloads, verifies (mandatory SHA-256), caches, and deploys mod-declared
/// <c>nativeClient.depotAssets</c> into <c>Client/Mods/&lt;id&gt;/files/</c> (or <c>files.off/</c>).
/// </summary>
public sealed class DepotAssetDownloader
{
    private readonly DepotAssetCache _cache;

    public DepotAssetDownloader(DepotAssetCache? cache = null)
    {
        _cache = cache ?? new DepotAssetCache();
    }

    public DepotAssetCache Cache => _cache;

    /// <summary>
    /// Computes which declared assets are already verified in the local cache and which must be downloaded,
    /// grouped by <c>(AppId, DepotId, ManifestId)</c>.
    /// </summary>
    public DepotAssetPlan Plan(string modId, string modName, IReadOnlyList<DepotAssetDeclaration> assets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentNullException.ThrowIfNull(assets);

        var cached = new List<DepotAssetDeclaration>();
        var missing = new List<DepotAssetDeclaration>();

        foreach (var asset in assets)
        {
            if (_cache.TryGetVerifiedPath(asset.Sha256, out _))
                cached.Add(asset);
            else
                missing.Add(asset);
        }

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
        return new DepotAssetPlan(modId, string.IsNullOrWhiteSpace(modName) ? modId : modName, cached, missing, groups, totalEstimated);
    }

    /// <summary>
    /// Deploys cached hits and downloads missing assets via <paramref name="source"/>, enforcing mandatory
    /// SHA-256 verification before any bytes are written to cache or <c>Client/Mods/&lt;id&gt;/files/</c>.
    /// </summary>
    public async Task<DepotAssetResult> DownloadAndDeployAsync(
        string localExileRoot,
        string modId,
        string modName,
        IReadOnlyList<DepotAssetDeclaration> assets,
        IDepotChunkSource source,
        Func<IOodleDecompressor>? oodleFactory = null,
        IProgress<DepotAssetProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localExileRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(source);

        var plan = Plan(modId, modName, assets);
        int totalAssets = assets.Count;
        int completedAssets = 0;
        int cachedCount = 0;
        int downloadedCount = 0;
        int deployedCount = 0;
        long downloadedBytes = 0;
        var failedAssets = new List<string>();

        // 1. Deploy already-cached verified hits first (zero network).
        foreach (var asset in plan.CachedAssets)
        {
            ct.ThrowIfCancellationRequested();
            _cache.DeployVerifiedAsset(localExileRoot, modId, asset);
            cachedCount++;
            deployedCount++;
            completedAssets++;
            progress?.Report(new DepotAssetProgress(
                "Cache",
                asset.TargetPath,
                completedAssets,
                totalAssets,
                downloadedBytes,
                plan.TotalEstimatedBytes,
                $"Restored cached {asset.TargetPath}"));
        }

        if (plan.IsSatisfied)
        {
            return new DepotAssetResult(
                Succeeded: true,
                DownloadedCount: 0,
                CachedCount: cachedCount,
                DeployedCount: deployedCount,
                RegionLocked: false,
                NotAvailable: false,
                Message: $"All {cachedCount} depot asset(s) restored from local cache.",
                FailedAssets: failedAssets);
        }

        // Validate that every missing asset has a valid manifestId and SHA-256 before hitting Steam.
        foreach (var asset in plan.MissingAssets)
        {
            if (!asset.TryGetManifestId(out _) || !DualModManifest.IsValidSha256(asset.Sha256))
            {
                failedAssets.Add($"{asset.TargetPath}: invalid manifestId or sha256");
            }
        }
        if (failedAssets.Count > 0)
        {
            return new DepotAssetResult(
                Succeeded: false,
                DownloadedCount: 0,
                CachedCount: cachedCount,
                DeployedCount: deployedCount,
                RegionLocked: false,
                NotAvailable: false,
                Message: "One or more depot asset declarations have an invalid manifestId or SHA-256.",
                FailedAssets: failedAssets);
        }

        IOodleDecompressor? oodle = null;
        try
        {
            foreach (var group in plan.Groups)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new DepotAssetProgress(
                    "Manifest",
                    null,
                    completedAssets,
                    totalAssets,
                    downloadedBytes,
                    plan.TotalEstimatedBytes,
                    $"Loading Steam manifest {group.DepotId}/{group.ManifestId}..."));

                DepotManifestDescriptor manifest;
                try
                {
                    manifest = await source.GetManifestAsync(group.AppId, group.DepotId, group.ManifestId, ct).ConfigureAwait(false);
                }
                catch (DepotAccessException ex)
                {
                    return new DepotAssetResult(
                        Succeeded: false,
                        DownloadedCount: downloadedCount,
                        CachedCount: cachedCount,
                        DeployedCount: deployedCount,
                        RegionLocked: ex.IsRegionLocked,
                        NotAvailable: ex.IsNotAvailable,
                        Message: ex.Message,
                        FailedAssets: group.Assets.Select(a => a.TargetPath).ToList());
                }

                var bundles2Assets = group.Assets.Where(a => a.Container == DepotAssetContainer.Bundles2).ToList();
                var ggpkAssets = group.Assets.Where(a => a.Container == DepotAssetContainer.Ggpk).ToList();

                if (bundles2Assets.Count > 0)
                {
                    oodle ??= oodleFactory is not null
                        ? oodleFactory()
                        : OodleDecompressorFactory.Create(Path.Combine(localExileRoot, "Client"), localExileRoot);

                    var extractor = await Bundles2ChunkExtractor.OpenAsync(
                        manifest, source, group.AppId, oodle, _cache.ChunksDirectory, _cache.MaxChunksBytes, ct).ConfigureAwait(false);
                    downloadedBytes += extractor.DownloadedBytes;

                    foreach (var asset in bundles2Assets)
                    {
                        ct.ThrowIfCancellationRequested();
                        long before = extractor.DownloadedBytes;
                        try
                        {
                            byte[] raw = await extractor.ExtractFileAsync(asset.SourcePath, ct).ConfigureAwait(false);
                            downloadedBytes += extractor.DownloadedBytes - before;
                            VerifyStoreAndDeploy(localExileRoot, modId, asset, raw);
                            downloadedCount++;
                            deployedCount++;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or IOException)
                        {
                            downloadedBytes += extractor.DownloadedBytes - before;
                            if (!asset.Optional)
                                failedAssets.Add($"{asset.TargetPath}: {ex.Message}");
                        }

                        completedAssets++;
                        progress?.Report(new DepotAssetProgress(
                            "Download",
                            asset.TargetPath,
                            completedAssets,
                            totalAssets,
                            downloadedBytes,
                            plan.TotalEstimatedBytes,
                            $"Processed {asset.TargetPath}"));
                    }
                }

                if (ggpkAssets.Count > 0)
                {
                    var extractor = await GgpkChunkExtractor.OpenAsync(
                        manifest, source, group.AppId, _cache.ChunksDirectory, _cache.MaxChunksBytes, ct).ConfigureAwait(false);
                    downloadedBytes += extractor.DownloadedBytes;

                    foreach (var asset in ggpkAssets)
                    {
                        ct.ThrowIfCancellationRequested();
                        long before = extractor.DownloadedBytes;
                        try
                        {
                            byte[] raw = await extractor.ExtractFileAsync(asset.SourcePath, ct).ConfigureAwait(false);
                            downloadedBytes += extractor.DownloadedBytes - before;
                            VerifyStoreAndDeploy(localExileRoot, modId, asset, raw);
                            downloadedCount++;
                            deployedCount++;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or IOException)
                        {
                            downloadedBytes += extractor.DownloadedBytes - before;
                            if (!asset.Optional)
                                failedAssets.Add($"{asset.TargetPath}: {ex.Message}");
                        }

                        completedAssets++;
                        progress?.Report(new DepotAssetProgress(
                            "Download",
                            asset.TargetPath,
                            completedAssets,
                            totalAssets,
                            downloadedBytes,
                            plan.TotalEstimatedBytes,
                            $"Processed {asset.TargetPath}"));
                    }
                }
            }
        }
        finally
        {
            if (oodle is not null)
            {
                try { oodle.Dispose(); }
                catch (Exception) { }
            }

            try { _cache.EvictIfNeeded(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        bool succeeded = failedAssets.Count == 0;
        string summary = succeeded
            ? $"Deployed {deployedCount} depot asset(s) ({downloadedCount} downloaded, {cachedCount} cached)."
            : $"Depot asset download failed for {failedAssets.Count} asset(s): {string.Join("; ", failedAssets)}";

        return new DepotAssetResult(
            Succeeded: succeeded,
            DownloadedCount: downloadedCount,
            CachedCount: cachedCount,
            DeployedCount: deployedCount,
            RegionLocked: false,
            NotAvailable: false,
            Message: summary,
            FailedAssets: failedAssets);
    }

    private void VerifyStoreAndDeploy(string localExileRoot, string modId, DepotAssetDeclaration asset, byte[] extractedBytes)
    {
        // Mandatory SHA-256 verification BEFORE writing to cache or Client/Mods/<id>/files/.
        string actualSha = Convert.ToHexStringLower(SHA256.HashData(extractedBytes));
        if (!actualSha.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SHA-256 mismatch for '{asset.SourcePath}' -> '{asset.TargetPath}': expected {asset.Sha256.ToLowerInvariant()}, actual {actualSha}.");
        }

        _cache.StoreVerified(extractedBytes, asset.Sha256);
        _cache.DeployVerifiedAsset(localExileRoot, modId, asset);
    }
}
