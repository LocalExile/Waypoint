using System.Collections.ObjectModel;
using System.Text.Json;
using LocalExile.Client.Waypoint;

namespace Launcher.Core;

/// <summary>A parsed minimum version or SemVer range constraint for a mod dependency.</summary>
public sealed class ModVersionConstraint
{
    public const int MaxLength = 128;

    readonly SemVerRange _range;

    public string Expression { get; }

    ModVersionConstraint(string expression, SemVerRange range)
    {
        Expression = expression;
        _range = range;
    }

    public bool IsSatisfiedBy(SemVer version) => _range.IsSatisfiedBy(version);

    public bool IsSatisfiedBy(string? versionText) =>
        SemVer.TryParse(versionText, out var version) && _range.IsSatisfiedBy(version);

    /// <summary>Parses a bare version (treated as minimum <c>&gt;=version</c>) or a SemVer range expression.</summary>
    public static bool TryParse(string? raw, out ModVersionConstraint? constraint)
    {
        constraint = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (trimmed.Length > MaxLength || trimmed.Any(c => c is < ' ' or > '~')) return false;

        if (SemVer.TryParse(trimmed, out var minVersion))
        {
            string normalized = ">=" + minVersion;
            if (!SemVerRange.TryParse(normalized, out var minRange) || minRange is null) return false;
            constraint = new ModVersionConstraint(normalized, minRange);
            return true;
        }

        if (SemVerRange.TryParse(trimmed, out var range) && range is not null)
        {
            constraint = new ModVersionConstraint(range.Expression, range);
            return true;
        }

        return false;
    }

    public static bool Satisfies(string? versionText, string constraint) =>
        TryParse(constraint, out var parsed) && parsed is not null && parsed.IsSatisfiedBy(versionText);

    public static bool SatisfiesAll(string? versionText, IReadOnlyList<string> constraints)
    {
        if (constraints.Count == 0) return true;
        if (!SemVer.TryParse(versionText, out var version)) return false;
        foreach (string raw in constraints)
        {
            if (!TryParse(raw, out var parsed) || parsed is null || !parsed.IsSatisfiedBy(version))
                return false;
        }
        return true;
    }

    public static string Format(IReadOnlyList<string> constraints)
    {
        if (constraints.Count == 0) return "";
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in constraints)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
                unique.Add(trimmed);
        }
        return string.Join(", ", unique);
    }

    /// <summary>Picks the first version from <paramref name="availableVersions"/> (expected newest-first) satisfying every constraint.</summary>
    public static string? PickBestVersion(IReadOnlyList<string> availableVersions, IReadOnlyList<string> constraints)
    {
        if (availableVersions.Count == 0) return null;
        if (constraints.Count == 0) return availableVersions[0];
        foreach (string candidate in availableVersions)
        {
            if (SatisfiesAll(candidate, constraints))
                return candidate;
        }
        return null;
    }

    public override string ToString() => Expression;
}

/// <summary>A declared relationship between two mods (recommended companion, incompatibility, or feature overlap).</summary>
public sealed record ModRelation(string Id, string Reason = "", string Version = "");

/// <summary>Availability of a referenced mod in the current checkout or configured repositories.</summary>
public enum ModRelationStatus
{
    Installed,
    UpdateAvailable,
    VersionUnavailable,
    Available,
    Unavailable,
}

/// <summary>Catalog availability details for a mod, including available versions and whether it can be installed or updated.</summary>
public sealed record ModCatalogOffer(
    ModListing Listing,
    string LatestVersion,
    bool CanInstall = true,
    bool CanUpdate = true,
    IReadOnlyList<string>? AvailableVersions = null);

/// <summary>Resolved required or recommended dependency for a mod.</summary>
public sealed record ResolvedModDependency(
    string Id,
    string Title,
    string Reason,
    ModRelationStatus Status,
    bool IsEnabled,
    bool IsDirect)
{
    public bool IsBuilt { get; init; } = true;
    public string InstalledVersion { get; init; } = "";
    public string RequiredVersion { get; init; } = "";
    public string TargetVersion { get; init; } = "";
    public string LatestAvailableVersion { get; init; } = "";
    public IReadOnlyList<string> RequiredBy { get; init; } = [];

    public bool NeedsInstall => Status == ModRelationStatus.Available;
    public bool NeedsUpdate => Status == ModRelationStatus.UpdateAvailable;
    public bool NeedsEnable => Status == ModRelationStatus.Installed && !IsEnabled && IsBuilt;
    public bool IsSatisfied => Status == ModRelationStatus.Installed && IsEnabled && IsBuilt;
    public bool IsBlocked => Status is ModRelationStatus.Unavailable or ModRelationStatus.VersionUnavailable
        || (Status == ModRelationStatus.Installed && !IsBuilt);
}

/// <summary>A mod that depends on the inspected mod (reverse dependency / "Used by").</summary>
public sealed record ResolvedModDependent(
    string Id,
    string Title,
    string RequiredVersion,
    string Reason,
    ModRelationStatus Status,
    bool IsEnabled,
    bool IsDirect);

/// <summary>Resolved bidirectional incompatibility or feature overlap for a mod.</summary>
public sealed record ResolvedModRelation(
    string Id,
    string Title,
    string Reason,
    ModRelationStatus Status,
    bool IsEnabled,
    bool IsActive);

/// <summary>Full compatibility analysis for a mod against installed mods and loaded repositories.</summary>
public sealed record ModCompatibilityReport(
    string ModId,
    IReadOnlyList<ResolvedModDependency> Required,
    IReadOnlyList<ResolvedModDependency> Recommended,
    IReadOnlyList<ResolvedModRelation> Incompatibilities,
    IReadOnlyList<ResolvedModRelation> Overlaps)
{
    public IReadOnlyList<ResolvedModDependent> UsedBy { get; init; } = [];
    public bool HasAnyRelationships =>
        Required.Count > 0 || Recommended.Count > 0 || UsedBy.Count > 0 || Incompatibilities.Count > 0 || Overlaps.Count > 0;
    public bool HasActiveConflicts => Incompatibilities.Any(r => r.IsActive);
    public bool HasActiveOverlaps => Overlaps.Any(r => r.IsActive);
    public int MissingRequiredCount => Required.Count(r => r.Status != ModRelationStatus.Installed);
    public int DisabledRequiredCount => Required.Count(r => r.Status == ModRelationStatus.Installed && !r.IsEnabled && r.IsBuilt);
    public int OutdatedRequiredCount => Required.Count(r => r.Status == ModRelationStatus.UpdateAvailable);
    public int UnavailableRequiredCount => Required.Count(r => r.Status is ModRelationStatus.Unavailable or ModRelationStatus.VersionUnavailable);
    public int UnbuiltRequiredCount => Required.Count(r => r.Status == ModRelationStatus.Installed && !r.IsBuilt);
}

/// <summary>Pre-install dependency and compatibility plan used to decide whether an interactive prompt is needed.</summary>
public sealed record ModInstallPlan(string ModId, ModCompatibilityReport Report, bool TargetIsDisabledUpdate = false)
{
    public IReadOnlyList<ResolvedModDependency> MissingRequired { get; } =
        Report.Required.Where(r => r.Status != ModRelationStatus.Installed).ToArray();

    public IReadOnlyList<ResolvedModDependency> AvailableMissingRequired { get; } =
        Report.Required.Where(r => r.Status == ModRelationStatus.Available).ToArray();

    public IReadOnlyList<ResolvedModDependency> UpdatableRequired { get; } =
        Report.Required.Where(r => r.Status == ModRelationStatus.UpdateAvailable).ToArray();

    public IReadOnlyList<ResolvedModDependency> InstallableOrUpdatableRequired { get; } =
        Report.Required.Where(r => r.Status is ModRelationStatus.Available or ModRelationStatus.UpdateAvailable).ToArray();

    public IReadOnlyList<ResolvedModDependency> DisabledRequired { get; } =
        TargetIsDisabledUpdate
            ? []
            : Report.Required.Where(r => r.Status == ModRelationStatus.Installed && !r.IsEnabled && r.IsBuilt).ToArray();

    public IReadOnlyList<ResolvedModDependency> UnbuiltRequired { get; } =
        Report.Required.Where(r => r.Status == ModRelationStatus.Installed && !r.IsBuilt).ToArray();

    public IReadOnlyList<ResolvedModDependency> UnavailableMissingRequired { get; } =
        Report.Required.Where(r => r.Status == ModRelationStatus.Unavailable).ToArray();

    public IReadOnlyList<ResolvedModDependency> VersionUnavailableRequired { get; } =
        Report.Required.Where(r => r.Status == ModRelationStatus.VersionUnavailable).ToArray();

    public IReadOnlyList<ResolvedModDependency> ActionableRequired { get; } =
        Report.Required.Where(r =>
            r.Status is ModRelationStatus.Available or ModRelationStatus.UpdateAvailable
            || (!TargetIsDisabledUpdate && r.Status == ModRelationStatus.Installed && !r.IsEnabled && r.IsBuilt)).ToArray();

    public IReadOnlyList<ResolvedModDependency> AvailableRecommended { get; } =
        Report.Recommended.Where(r => r.Status is ModRelationStatus.Available or ModRelationStatus.UpdateAvailable).ToArray();

    public IReadOnlyList<ResolvedModDependency> DisabledRecommended { get; } =
        Report.Recommended.Where(r => r.Status == ModRelationStatus.Installed && !r.IsEnabled && r.IsBuilt).ToArray();

    public IReadOnlyList<ResolvedModRelation> ActiveConflicts { get; } =
        Report.Incompatibilities.Where(r => r.IsActive).ToArray();

    public IReadOnlyList<ResolvedModRelation> ActiveOverlaps { get; } =
        Report.Overlaps.Where(r => r.IsActive).ToArray();

    public bool HasMissingRequired => MissingRequired.Count > 0;
    public bool HasAvailableMissingRequired => AvailableMissingRequired.Count > 0;
    public bool HasUpdatableRequired => UpdatableRequired.Count > 0;
    public bool HasDisabledRequired => DisabledRequired.Count > 0;
    public bool HasUnbuiltRequired => UnbuiltRequired.Count > 0;
    public bool HasUnavailableRequired => UnavailableMissingRequired.Count > 0;
    public bool HasVersionUnavailableRequired => VersionUnavailableRequired.Count > 0;
    public bool HasBlockingRequired => HasUnavailableRequired || HasVersionUnavailableRequired;
    public bool HasRequiredActions => ActionableRequired.Count > 0;
    public bool HasAvailableRecommended => AvailableRecommended.Count > 0;
    public bool HasActiveConflicts => ActiveConflicts.Count > 0;
    public bool HasActiveOverlaps => ActiveOverlaps.Count > 0;
    public bool NeedsPrompt =>
        HasMissingRequired || HasDisabledRequired || HasUnbuiltRequired || HasAvailableRecommended || HasActiveConflicts || HasActiveOverlaps;
}

/// <summary>Tolerant parser for optional mod relationship metadata (<c>recommended</c>, <c>optionalDepends</c>,
/// <c>incompatibleWith</c>, <c>overlapsWith</c>, <c>dependencyReasons</c>, and <c>dependencyVersions</c>).</summary>
public static class ModRelationParser
{
    public const int MaxEntries = 64;
    public const int MaxReasonLength = 300;
    public static readonly IReadOnlyDictionary<string, string> EmptyReasons =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    public static readonly IReadOnlyDictionary<string, string> EmptyVersions =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Reads an array of mod IDs or <c>{"id":"...","reason":"...","minVersion":"..."}</c> objects
    /// (also accepting <c>"note"</c> and <c>"version"</c>).</summary>
    public static IReadOnlyList<ModRelation> Read(JsonElement field, string selfId)
    {
        if (field.ValueKind != JsonValueKind.Array) return [];
        var result = new List<ModRelation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in field.EnumerateArray())
        {
            if (result.Count >= MaxEntries) break;
            if (entry.ValueKind == JsonValueKind.String)
            {
                string id = entry.GetString() ?? "";
                if (!ModCatalog.ValidId(id) || string.Equals(id, selfId, StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
                    continue;
                result.Add(new ModRelation(id));
            }
            else if (entry.ValueKind == JsonValueKind.Object)
            {
                string id = ReadStringProperty(entry, "id") ?? "";
                if (!ModCatalog.ValidId(id) || string.Equals(id, selfId, StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
                    continue;
                string? reason = ReadStringProperty(entry, "reason");
                if (string.IsNullOrWhiteSpace(reason))
                    reason = ReadStringProperty(entry, "note");
                string? rawVersion = ReadStringProperty(entry, "minVersion");
                if (string.IsNullOrWhiteSpace(rawVersion))
                    rawVersion = ReadStringProperty(entry, "version");
                string normalizedVersion = ModVersionConstraint.TryParse(rawVersion, out var parsed) && parsed is not null
                    ? parsed.Expression
                    : "";
                result.Add(new ModRelation(id, ClampReason(reason), normalizedVersion));
            }
        }
        return result;
    }

    /// <summary>Reads <c>recommended</c>, falling back to <c>optionalDepends</c> when absent or empty.</summary>
    public static IReadOnlyList<ModRelation> ReadRecommended(JsonElement obj, string selfId)
    {
        if (obj.ValueKind != JsonValueKind.Object) return [];
        if (TryGetPropertyIgnoreCase(obj, "recommended", out var rec))
        {
            var list = Read(rec, selfId);
            if (list.Count > 0) return list;
        }
        return TryGetPropertyIgnoreCase(obj, "optionalDepends", out var opt) ? Read(opt, selfId) : [];
    }

    /// <summary>Reads an optional <c>dependencyReasons</c> object (<c>{"id":"reason"}</c>).</summary>
    public static IReadOnlyDictionary<string, string> ReadDependencyReasons(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Object) return EmptyReasons;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in field.EnumerateObject())
        {
            if (map.Count >= MaxEntries) break;
            if (!ModCatalog.ValidId(prop.Name) || prop.Value.ValueKind != JsonValueKind.String) continue;
            string reason = ClampReason(prop.Value.GetString());
            if (reason.Length == 0) continue;
            map.TryAdd(prop.Name, reason);
        }
        return map.Count == 0 ? EmptyReasons : new ReadOnlyDictionary<string, string>(map);
    }

    /// <summary>Reads an optional <c>dependencyVersions</c> object (<c>{"id":"1.2.0"}</c> or <c>{"id":"&gt;=1.2.0 &lt;2.0.0"}</c>).</summary>
    public static IReadOnlyDictionary<string, string> ReadDependencyVersions(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Object) return EmptyVersions;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in field.EnumerateObject())
        {
            if (map.Count >= MaxEntries) break;
            if (!ModCatalog.ValidId(prop.Name) || prop.Value.ValueKind != JsonValueKind.String) continue;
            if (!ModVersionConstraint.TryParse(prop.Value.GetString(), out var constraint) || constraint is null) continue;
            map.TryAdd(prop.Name, constraint.Expression);
        }
        return map.Count == 0 ? EmptyVersions : new ReadOnlyDictionary<string, string>(map);
    }

    internal static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    static string? ReadStringProperty(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    internal static string ClampReason(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string trimmed = text.Trim();
        if (trimmed.Length <= MaxReasonLength) return trimmed;
        int cut = MaxReasonLength;
        if (cut > 0 && char.IsHighSurrogate(trimmed[cut - 1])) cut--;
        return trimmed[..cut];
    }

    internal static IReadOnlyDictionary<string, string> SafeReasons(IReadOnlyDictionary<string, string>? reasons) =>
        reasons ?? EmptyReasons;

    internal static IReadOnlyDictionary<string, string> SafeVersions(IReadOnlyDictionary<string, string>? versions) =>
        versions ?? EmptyVersions;

    internal static IReadOnlyList<ModRelation> SafeRelations(IReadOnlyList<ModRelation>? relations) =>
        relations ?? [];
}

/// <summary>Resolves transitive dependencies, version constraints, reverse dependents, recommendations,
/// incompatibilities, and feature overlaps across installed mods and catalogs.</summary>
public static class ModCompatibilityResolver
{
    readonly record struct ModMeta(
        string[] Depends,
        IReadOnlyDictionary<string, string> DependencyReasons,
        IReadOnlyDictionary<string, string> DependencyVersions,
        IReadOnlyList<ModRelation> Recommended,
        IReadOnlyList<ModRelation> IncompatibleWith,
        IReadOnlyList<ModRelation> OverlapsWith);

    const int MaxDependencyDepth = 64;
    const int MaxResolvedDependencies = 256;

    static ModMeta FromEntry(ModEntry entry) => new(
        entry.Depends ?? [],
        NormalizeMap(entry.DependencyReasons),
        NormalizeMap(entry.DependencyVersions),
        ModRelationParser.SafeRelations(entry.Recommended),
        ModRelationParser.SafeRelations(entry.IncompatibleWith),
        ModRelationParser.SafeRelations(entry.OverlapsWith));

    static ModMeta FromListing(ModListing listing) => new(
        listing.Depends ?? [],
        NormalizeMap(listing.DependencyReasons),
        NormalizeMap(listing.DependencyVersions),
        ModRelationParser.SafeRelations(listing.Recommended),
        ModRelationParser.SafeRelations(listing.IncompatibleWith),
        ModRelationParser.SafeRelations(listing.OverlapsWith));

    static IReadOnlyDictionary<string, string> NormalizeMap(IReadOnlyDictionary<string, string>? source)
    {
        if (source is null or { Count: 0 }) return ModRelationParser.EmptyReasons;
        // Cached ModListing instances deserialize dictionaries with Ordinal comparer; normalize to OrdinalIgnoreCase.
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(value))
                map.TryAdd(key, value);
        }
        return map.Count == 0 ? ModRelationParser.EmptyReasons : map;
    }

    static IReadOnlyDictionary<string, string> MergeMaps(IReadOnlyDictionary<string, string> primary, IReadOnlyDictionary<string, string> fallback)
    {
        if (primary.Count == 0) return fallback;
        if (fallback.Count == 0) return primary;
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in primary) merged.TryAdd(k, v);
        foreach (var (k, v) in fallback) merged.TryAdd(k, v);
        return merged;
    }

    static ModMeta MergeMeta(ModMeta primary, ModMeta fallback) => new(
        primary.Depends.Length > 0 ? primary.Depends : fallback.Depends,
        MergeMaps(primary.DependencyReasons, fallback.DependencyReasons),
        MergeMaps(primary.DependencyVersions, fallback.DependencyVersions),
        primary.Recommended.Count > 0 ? primary.Recommended : fallback.Recommended,
        primary.IncompatibleWith.Count > 0 ? primary.IncompatibleWith : fallback.IncompatibleWith,
        primary.OverlapsWith.Count > 0 ? primary.OverlapsWith : fallback.OverlapsWith);

    static Dictionary<string, ModCatalogOffer> WrapListings(IReadOnlyDictionary<string, ModListing> catalog)
    {
        var wrapped = new Dictionary<string, ModCatalogOffer>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, listing) in catalog)
        {
            string id = !string.IsNullOrEmpty(listing.Id) ? listing.Id : key;
            if (string.IsNullOrEmpty(id)) continue;
            IReadOnlyList<string> versions = !string.IsNullOrWhiteSpace(listing.Version) ? [listing.Version] : [];
            wrapped.TryAdd(id, new ModCatalogOffer(listing, listing.Version, CanInstall: true, CanUpdate: true, AvailableVersions: versions));
        }
        return wrapped;
    }

    public static ModCompatibilityReport Resolve(
        string modId,
        IReadOnlyList<ModEntry> installed,
        IReadOnlyDictionary<string, ModListing> catalog,
        IReadOnlySet<string>? builtInModules = null,
        bool preferInstalled = false) =>
        Resolve(modId, installed, WrapListings(catalog), builtInModules, preferInstalled);

    public static ModCompatibilityReport Resolve(
        string modId,
        IReadOnlyList<ModEntry> installed,
        IReadOnlyDictionary<string, ModCatalogOffer> catalog,
        IReadOnlySet<string>? builtInModules = null,
        bool preferInstalled = false)
    {
        var installedById = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in installed)
        {
            if (!string.IsNullOrEmpty(entry.Id))
                installedById.TryAdd(entry.Id, entry);
        }

        var catalogById = new Dictionary<string, ModCatalogOffer>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, offer) in catalog)
        {
            string id = !string.IsNullOrEmpty(offer.Listing.Id) ? offer.Listing.Id : key;
            if (!string.IsNullOrEmpty(id))
                catalogById.TryAdd(id, offer);
        }

        string TitleOf(string id)
        {
            if (installedById.TryGetValue(id, out var entry) && entry.Name.Length > 0)
                return entry.DisplayTitle;
            if (catalogById.TryGetValue(id, out var offer) && offer.Listing.Name.Length > 0)
                return L.Text(offer.Listing.Name);
            return id;
        }

        ModRelationStatus BasicStatusOf(string id, out bool isEnabled)
        {
            if (installedById.TryGetValue(id, out var entry))
            {
                isEnabled = entry.Enabled;
                return ModRelationStatus.Installed;
            }
            isEnabled = false;
            return catalogById.ContainsKey(id) ? ModRelationStatus.Available : ModRelationStatus.Unavailable;
        }

        ModMeta? MetadataOf(string id)
        {
            bool hasOffer = catalogById.TryGetValue(id, out var offer);
            bool hasEntry = installedById.TryGetValue(id, out var entry);
            if (hasOffer && hasEntry)
                return preferInstalled
                    ? MergeMeta(FromEntry(entry!), FromListing(offer!.Listing))
                    : MergeMeta(FromListing(offer!.Listing), FromEntry(entry!));
            if (hasOffer) return FromListing(offer!.Listing);
            if (hasEntry) return FromEntry(entry!);
            return null;
        }

        IReadOnlyList<string> AvailableVersionsOf(ModCatalogOffer? offer)
        {
            if (offer is null) return [];
            if (offer.AvailableVersions is { Count: > 0 } list) return list;
            if (!string.IsNullOrWhiteSpace(offer.LatestVersion)) return [offer.LatestVersion];
            if (!string.IsNullOrWhiteSpace(offer.Listing.Version)) return [offer.Listing.Version];
            return [];
        }

        var targetMeta = MetadataOf(modId);
        var targetReasons = targetMeta?.DependencyReasons ?? ModRelationParser.EmptyReasons;
        var directRequired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (targetMeta is { } tm)
        {
            foreach (string dep in tm.Depends)
            {
                if (ModCatalog.ValidId(dep)
                    && !string.Equals(dep, modId, StringComparison.OrdinalIgnoreCase)
                    && builtInModules?.Contains(dep) != true)
                    directRequired.Add(dep);
            }
        }

        // Pass 1: cycle-safe post-order DFS collecting ALL version constraints and requesters across diamond edges.
        var orderedIds = new List<string>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };
        var reasonsById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var constraintsById = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var requestersById = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        void RecordEdge(string depId, string requesterId, string reason, string? versionConstraint)
        {
            if (!string.IsNullOrEmpty(reason) && !reasonsById.ContainsKey(depId))
                reasonsById[depId] = reason;
            if (!string.IsNullOrEmpty(versionConstraint))
            {
                if (!constraintsById.TryGetValue(depId, out var cList))
                    constraintsById[depId] = cList = [];
                if (!cList.Contains(versionConstraint, StringComparer.OrdinalIgnoreCase))
                    cList.Add(versionConstraint);
            }
            if (!string.Equals(requesterId, modId, StringComparison.OrdinalIgnoreCase))
            {
                string reqTitle = TitleOf(requesterId);
                if (!requestersById.TryGetValue(depId, out var rList))
                    requestersById[depId] = rList = [];
                if (!rList.Contains(reqTitle, StringComparer.OrdinalIgnoreCase))
                    rList.Add(reqTitle);
            }
        }

        void Visit(string id, int depth)
        {
            if (depth > MaxDependencyDepth || orderedIds.Count >= MaxResolvedDependencies) return;
            if (builtInModules?.Contains(id) == true) return;
            if (!ModCatalog.ValidId(id) || visiting.Contains(id) || visited.Contains(id)) return;
            visiting.Add(id);
            var meta = MetadataOf(id);
            if (meta is { } m && depth < MaxDependencyDepth)
            {
                foreach (string child in m.Depends)
                {
                    if (!ModCatalog.ValidId(child)
                        || string.Equals(child, modId, StringComparison.OrdinalIgnoreCase)
                        || builtInModules?.Contains(child) == true)
                        continue;
                    string childReason = m.DependencyReasons.TryGetValue(child, out var r) ? r : "";
                    string? childConstraint = m.DependencyVersions.TryGetValue(child, out var v) ? v : null;
                    RecordEdge(child, id, childReason, childConstraint);
                    if (orderedIds.Count < MaxResolvedDependencies)
                        Visit(child, depth + 1);
                }
            }
            visiting.Remove(id);
            if (orderedIds.Count < MaxResolvedDependencies && visited.Add(id))
                orderedIds.Add(id);
        }

        if (targetMeta is { } rootMeta)
        {
            foreach (string dep in rootMeta.Depends)
            {
                if (!ModCatalog.ValidId(dep)
                    || string.Equals(dep, modId, StringComparison.OrdinalIgnoreCase)
                    || builtInModules?.Contains(dep) == true)
                    continue;
                string reason = targetReasons.TryGetValue(dep, out var r) ? r : "";
                string? constraint = rootMeta.DependencyVersions.TryGetValue(dep, out var v) ? v : null;
                RecordEdge(dep, modId, reason, constraint);
                Visit(dep, 0);
            }
        }

        // Pass 2: evaluate each dependency against installed state and all merged version constraints.
        ResolvedModDependency EvaluateDep(string id, bool isDirect, string reason, IReadOnlyList<string> constraints, IReadOnlyList<string> requiredBy)
        {
            var offer = catalogById.GetValueOrDefault(id);
            var availableVersions = AvailableVersionsOf(offer);
            string latestAvailable = offer?.LatestVersion ?? (availableVersions.Count > 0 ? availableVersions[0] : "");
            string? bestVersion = ModVersionConstraint.PickBestVersion(availableVersions, constraints);
            string requiredVersion = ModVersionConstraint.Format(constraints);

            if (installedById.TryGetValue(id, out var entry))
            {
                bool isBuilt = entry.Fingerprint.Length > 0;
                if (ModVersionConstraint.SatisfiesAll(entry.Version, constraints))
                {
                    return new ResolvedModDependency(id, TitleOf(id), reason, ModRelationStatus.Installed, entry.Enabled, isDirect)
                    {
                        IsBuilt = isBuilt,
                        InstalledVersion = entry.Version,
                        RequiredVersion = requiredVersion,
                        LatestAvailableVersion = latestAvailable,
                        RequiredBy = requiredBy,
                    };
                }
                if (offer is { CanUpdate: true } && bestVersion is not null)
                {
                    return new ResolvedModDependency(id, TitleOf(id), reason, ModRelationStatus.UpdateAvailable, entry.Enabled, isDirect)
                    {
                        IsBuilt = isBuilt,
                        InstalledVersion = entry.Version,
                        RequiredVersion = requiredVersion,
                        TargetVersion = bestVersion,
                        LatestAvailableVersion = latestAvailable,
                        RequiredBy = requiredBy,
                    };
                }
                return new ResolvedModDependency(id, TitleOf(id), reason, ModRelationStatus.VersionUnavailable, entry.Enabled, isDirect)
                {
                    IsBuilt = isBuilt,
                    InstalledVersion = entry.Version,
                    RequiredVersion = requiredVersion,
                    LatestAvailableVersion = latestAvailable,
                    RequiredBy = requiredBy,
                };
            }

            if (offer is { CanInstall: true })
            {
                if (constraints.Count == 0 || bestVersion is not null)
                {
                    return new ResolvedModDependency(id, TitleOf(id), reason, ModRelationStatus.Available, false, isDirect)
                    {
                        RequiredVersion = requiredVersion,
                        TargetVersion = bestVersion ?? latestAvailable,
                        LatestAvailableVersion = latestAvailable,
                        RequiredBy = requiredBy,
                    };
                }
                return new ResolvedModDependency(id, TitleOf(id), reason, ModRelationStatus.VersionUnavailable, false, isDirect)
                {
                    RequiredVersion = requiredVersion,
                    LatestAvailableVersion = latestAvailable,
                    RequiredBy = requiredBy,
                };
            }

            return new ResolvedModDependency(id, TitleOf(id), reason, ModRelationStatus.Unavailable, false, isDirect)
            {
                RequiredVersion = requiredVersion,
                LatestAvailableVersion = latestAvailable,
                RequiredBy = requiredBy,
            };
        }

        var required = new List<ResolvedModDependency>(orderedIds.Count);
        foreach (string id in orderedIds)
        {
            string reason = targetReasons.TryGetValue(id, out var directReason) && directReason.Length > 0
                ? directReason
                : reasonsById.GetValueOrDefault(id, "");
            IReadOnlyList<string> constraints = constraintsById.TryGetValue(id, out var cList) ? cList : [];
            IReadOnlyList<string> reqBy = requestersById.TryGetValue(id, out var rList) ? rList : [];
            required.Add(EvaluateDep(id, directRequired.Contains(id), reason, constraints, reqBy));
        }

        var requiredSet = new HashSet<string>(required.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        var recommended = new List<ResolvedModDependency>();
        if (targetMeta is { } recMeta)
        {
            foreach (var rel in recMeta.Recommended)
            {
                if (!ModCatalog.ValidId(rel.Id)
                    || string.Equals(rel.Id, modId, StringComparison.OrdinalIgnoreCase)
                    || builtInModules?.Contains(rel.Id) == true
                    || requiredSet.Contains(rel.Id))
                    continue;
                IReadOnlyList<string> constraints = rel.Version.Length > 0 ? [rel.Version] : [];
                recommended.Add(EvaluateDep(rel.Id, isDirect: true, rel.Reason, constraints, []));
            }
        }

        // Reverse dependencies ("Used by") from all installed and catalog mods.
        var usedByMap = new Dictionary<string, ResolvedModDependent>(StringComparer.OrdinalIgnoreCase);
        void CheckDependent(string candidateId, ModMeta candidateMeta)
        {
            if (!ModCatalog.ValidId(candidateId)
                || string.Equals(candidateId, modId, StringComparison.OrdinalIgnoreCase)
                || builtInModules?.Contains(candidateId) == true
                || usedByMap.ContainsKey(candidateId))
                return;
            if (!candidateMeta.Depends.Any(d => string.Equals(d, modId, StringComparison.OrdinalIgnoreCase)))
                return;
            var status = BasicStatusOf(candidateId, out bool isEnabled);
            string reqVer = candidateMeta.DependencyVersions.TryGetValue(modId, out var v)
                ? (ModVersionConstraint.TryParse(v, out var parsed) && parsed is not null ? parsed.Expression : v)
                : "";
            string reason = candidateMeta.DependencyReasons.TryGetValue(modId, out var r) ? r : "";
            usedByMap[candidateId] = new ResolvedModDependent(candidateId, TitleOf(candidateId), reqVer, reason, status, isEnabled, IsDirect: true);
        }

        foreach (var entry in installed)
        {
            var meta = FromEntry(entry);
            if (catalogById.TryGetValue(entry.Id, out var offer))
                meta = MergeMeta(meta, FromListing(offer.Listing));
            CheckDependent(entry.Id, meta);
        }
        foreach (var (id, offer) in catalogById)
            CheckDependent(id, FromListing(offer.Listing));

        var usedBy = usedByMap.Values
            .OrderByDescending(u => u.Status == ModRelationStatus.Installed && u.IsEnabled)
            .ThenByDescending(u => u.Status == ModRelationStatus.Installed)
            .ThenBy(u => u.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        IReadOnlyList<ResolvedModRelation> CollectBidirectional(Func<ModMeta, IReadOnlyList<ModRelation>> selector)
        {
            var relReasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Add(string otherId, string reason)
            {
                if (!ModCatalog.ValidId(otherId)
                    || string.Equals(otherId, modId, StringComparison.OrdinalIgnoreCase)
                    || builtInModules?.Contains(otherId) == true)
                    return;
                if (!relReasons.TryGetValue(otherId, out var existing))
                    relReasons[otherId] = reason;
                else if (string.IsNullOrEmpty(existing) && !string.IsNullOrEmpty(reason))
                    relReasons[otherId] = reason;
            }

            if (targetMeta is { } tmRel)
            {
                foreach (var rel in selector(tmRel))
                    Add(rel.Id, rel.Reason);
            }

            foreach (var entry in installed)
            {
                if (string.Equals(entry.Id, modId, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var rel in selector(FromEntry(entry)))
                {
                    if (string.Equals(rel.Id, modId, StringComparison.OrdinalIgnoreCase))
                        Add(entry.Id, rel.Reason);
                }
            }

            foreach (var offer in catalogById.Values)
            {
                if (string.Equals(offer.Listing.Id, modId, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var rel in selector(FromListing(offer.Listing)))
                {
                    if (string.Equals(rel.Id, modId, StringComparison.OrdinalIgnoreCase))
                        Add(offer.Listing.Id, rel.Reason);
                }
            }

            return relReasons
                .Select(kv =>
                {
                    var status = BasicStatusOf(kv.Key, out bool isEnabled);
                    bool isActive = status == ModRelationStatus.Installed && isEnabled;
                    return new ResolvedModRelation(kv.Key, TitleOf(kv.Key), kv.Value, status, isEnabled, isActive);
                })
                .OrderByDescending(r => r.IsActive)
                .ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }

        return new ModCompatibilityReport(
            modId,
            required,
            recommended,
            CollectBidirectional(m => m.IncompatibleWith),
            CollectBidirectional(m => m.OverlapsWith))
        {
            UsedBy = usedBy,
        };
    }

    public static ModInstallPlan BuildInstallPlan(
        string modId,
        IReadOnlyList<ModEntry> installed,
        IReadOnlyDictionary<string, ModListing> catalog,
        IReadOnlySet<string>? builtInModules = null) =>
        new(modId, Resolve(modId, installed, catalog, builtInModules));

    public static ModInstallPlan BuildInstallPlan(
        string modId,
        IReadOnlyList<ModEntry> installed,
        IReadOnlyDictionary<string, ModCatalogOffer> catalog,
        IReadOnlySet<string>? builtInModules = null,
        bool targetIsDisabledUpdate = false) =>
        new(modId, Resolve(modId, installed, catalog, builtInModules), targetIsDisabledUpdate);

    /// <summary>Returns all installed mods that transitively depend on <paramref name="modId"/>,
    /// ordered dependents-first (cycle-safe).</summary>
    public static IReadOnlyList<ModEntry> FindInstalledDependents(
        string modId,
        IReadOnlyList<ModEntry> installed,
        bool enabledOnly = false)
    {
        var candidates = enabledOnly ? installed.Where(e => e.Enabled).ToArray() : installed;
        var byId = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        var reverseMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in candidates)
        {
            if (string.IsNullOrEmpty(entry.Id)) continue;
            byId.TryAdd(entry.Id, entry);
            foreach (string dep in entry.Depends ?? [])
            {
                if (string.IsNullOrEmpty(dep) || string.Equals(dep, entry.Id, StringComparison.OrdinalIgnoreCase)) continue;
                if (!reverseMap.TryGetValue(dep, out var list))
                    reverseMap[dep] = list = [];
                if (!list.Contains(entry.Id, StringComparer.OrdinalIgnoreCase))
                    list.Add(entry.Id);
            }
        }

        var result = new List<ModEntry>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };

        void Visit(string id, int depth)
        {
            if (depth > MaxDependencyDepth || result.Count >= MaxResolvedDependencies) return;
            if (!reverseMap.TryGetValue(id, out var dependents)) return;
            foreach (string dependentId in dependents)
            {
                if (visiting.Contains(dependentId) || visited.Contains(dependentId)) continue;
                visiting.Add(dependentId);
                Visit(dependentId, depth + 1);
                visiting.Remove(dependentId);
                if (result.Count < MaxResolvedDependencies && visited.Add(dependentId) && byId.TryGetValue(dependentId, out var entry))
                    result.Add(entry);
            }
        }

        Visit(modId, 0);
        return result;
    }

    /// <summary>Returns all installed mods that <paramref name="modId"/> transitively depends on,
    /// ordered dependencies-first (cycle-safe).</summary>
    public static IReadOnlyList<ModEntry> FindInstalledRequiredDependencies(
        string modId,
        IReadOnlyList<ModEntry> installed,
        bool disabledOnly = false)
    {
        var byId = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in installed)
        {
            if (!string.IsNullOrEmpty(entry.Id))
                byId.TryAdd(entry.Id, entry);
        }
        if (!byId.TryGetValue(modId, out var root)) return [];

        var result = new List<ModEntry>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };

        void Visit(string id, int depth)
        {
            if (depth > MaxDependencyDepth || result.Count >= MaxResolvedDependencies) return;
            if (!byId.TryGetValue(id, out var entry)) return;
            foreach (string depId in entry.Depends ?? [])
            {
                if (visiting.Contains(depId) || visited.Contains(depId) || !byId.TryGetValue(depId, out var depEntry))
                    continue;
                visiting.Add(depId);
                Visit(depId, depth + 1);
                visiting.Remove(depId);
                if (result.Count < MaxResolvedDependencies && visited.Add(depId) && (!disabledOnly || !depEntry.Enabled))
                    result.Add(depEntry);
            }
        }

        foreach (string depId in root.Depends ?? [])
        {
            if (visiting.Contains(depId) || visited.Contains(depId) || !byId.TryGetValue(depId, out var depEntry))
                continue;
            visiting.Add(depId);
            Visit(depId, 0);
            visiting.Remove(depId);
            if (result.Count < MaxResolvedDependencies && visited.Add(depId) && (!disabledOnly || !depEntry.Enabled))
                result.Add(depEntry);
        }
        return result;
    }
}
