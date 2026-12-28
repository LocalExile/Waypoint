using System.Text.Json.Serialization;

namespace Launcher.Core.DepotAssets;

/// <summary>Container format of a game asset inside a Steam depot.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DepotAssetContainer
{
    /// <summary>Path of Exile 3.11.2+ <c>Bundles2/_.index.bin</c> + <c>*.bundle.bin</c> Oodle bundles.</summary>
    Bundles2,

    /// <summary>Pre-3.11.2 (3.0.0–3.11.1) <c>Content.ggpk</c> record tree.</summary>
    Ggpk
}

/// <summary>
/// Declares a game asset a mod needs extracted from a specific Steam depot manifest and deployed
/// under <c>Client/Mods/&lt;id&gt;/files/&lt;targetPath&gt;</c>.
/// </summary>
public sealed record DepotAssetDeclaration(
    [property: JsonPropertyName("appId")] uint AppId,
    [property: JsonPropertyName("depotId")] uint DepotId,
    [property: JsonPropertyName("manifestId")] string ManifestId,
    [property: JsonPropertyName("container")] DepotAssetContainer Container,
    [property: JsonPropertyName("sourcePath")] string SourcePath,
    [property: JsonPropertyName("targetPath")] string TargetPath,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("estimatedBytes")] long? EstimatedBytes = null,
    [property: JsonPropertyName("optional")] bool Optional = false)
{
    /// <summary>Attempts to parse <see cref="ManifestId"/> as an unsigned 64-bit Steam manifest ID.</summary>
    public bool TryGetManifestId(out ulong value) =>
        ulong.TryParse(ManifestId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value) && value > 0;
}

/// <summary>Missing depot assets grouped by a single Steam <c>(AppId, DepotId, ManifestId)</c>.</summary>
public sealed record DepotManifestGroup(
    uint AppId,
    uint DepotId,
    ulong ManifestId,
    IReadOnlyList<DepotAssetDeclaration> Assets);

/// <summary>Pre-flight plan separating already-cached assets from those requiring Steam chunk downloads.</summary>
public sealed record DepotAssetPlan(
    string ModId,
    string ModName,
    IReadOnlyList<DepotAssetDeclaration> CachedAssets,
    IReadOnlyList<DepotAssetDeclaration> MissingAssets,
    IReadOnlyList<DepotManifestGroup> Groups,
    long TotalEstimatedBytes)
{
    public bool IsSatisfied => MissingAssets.Count == 0;
}

/// <summary>Progress snapshot reported during targeted depot asset downloads.</summary>
public sealed record DepotAssetProgress(
    string Phase,
    string? CurrentAsset,
    int CompletedAssets,
    int TotalAssets,
    long DownloadedBytes,
    long TotalEstimatedBytes,
    string Message);

/// <summary>Outcome of downloading and deploying a mod's declared depot assets.</summary>
public sealed record DepotAssetResult(
    bool Succeeded,
    int DownloadedCount,
    int CachedCount,
    int DeployedCount,
    bool RegionLocked,
    bool NotAvailable,
    string Message,
    IReadOnlyList<string> FailedAssets);
