using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;

namespace Launcher.Core;

public enum ModCheckSeverity { Info, Warning, Error }

public enum ModCheckCategory
{
    ServerAbi,
    ClientAbi,
    CrossModConflict,
    ClientBuild,
    SdkVersion,
    Dependency,
    ScriptHost,
}

public sealed record ModCheckFinding(
    string ModId,
    ModCheckSeverity Severity,
    ModCheckCategory Category,
    string Code,
    string Summary,
    string Detail = "",
    string? RelatedModId = null);

public sealed record ModLoadoutCheckReport(
    string LoadoutKey,
    DateTime CheckedUtc,
    IReadOnlyList<ModCheckFinding> Findings,
    bool GatewayDryRunAvailable,
    bool GatewayDryRunRan)
{
    public int ErrorCount => Findings.Count(f => f.Severity == ModCheckSeverity.Error);
    public int WarningCount => Findings.Count(f => f.Severity == ModCheckSeverity.Warning);
    public bool IsClean => ErrorCount == 0 && WarningCount == 0;

    public IReadOnlyList<ModCheckFinding> ForMod(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId) || Findings.Count == 0) return [];
        var matches = new List<ModCheckFinding>();
        foreach (var finding in Findings)
        {
            if (string.Equals(finding.ModId, modId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(finding.RelatedModId, modId, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(finding);
            }
        }
        return matches;
    }

    public string FormatSummary()
    {
        int errors = ErrorCount;
        int warnings = WarningCount;
        if (errors == 0 && warnings == 0) return "All compatibility checks passed.";
        if (errors > 0 && warnings > 0)
            return $"{errors} {(errors == 1 ? "error" : "errors")}, {warnings} {(warnings == 1 ? "warning" : "warnings")}";
        if (errors > 0)
            return $"{errors} {(errors == 1 ? "error" : "errors")}";
        return $"{warnings} {(warnings == 1 ? "warning" : "warnings")}";
    }

    public string FormatDetails(string? summaryOverride = null)
    {
        string summary = string.IsNullOrWhiteSpace(summaryOverride) ? FormatSummary() : summaryOverride;
        if (Findings.Count == 0) return summary;
        var sb = new StringBuilder();
        sb.AppendLine(summary);
        foreach (var finding in Findings)
        {
            string related = string.IsNullOrEmpty(finding.RelatedModId) ? "" : $" (related: {finding.RelatedModId})";
            sb.Append('[')
              .Append(finding.Severity)
              .Append("] [")
              .Append(finding.Code)
              .Append("] ")
              .Append(finding.ModId)
              .Append(related)
              .Append(": ")
              .AppendLine(finding.Summary);
            if (!string.IsNullOrWhiteSpace(finding.Detail))
                sb.Append("  ").AppendLine(finding.Detail);
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Pure, cross-platform static compatibility checker for a LocalExile mod loadout.
/// Inspects PE metadata via <see cref="PEReader"/>/<see cref="MetadataReader"/> without loading mod assemblies.
/// </summary>
public static class ModLoadoutChecker
{
    public const long MaxAssemblyBytes = 32L * 1024 * 1024;
    private const int MaxHostCacheEntries = 16;
    private const int MaxAssemblyCacheEntries = 128;
    private const int MaxDryRunProbeCacheEntries = 16;
    private const int MaxDryRunCacheEntries = 32;
    private const int MaxDryRunOutputBytes = 256 * 1024;
    private const int MaxDryRunOutputLines = 1024;
    private const int MaxMetadataRecursionDepth = 32;
    private static readonly TimeSpan DryRunTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DryRunDrainGrace = TimeSpan.FromSeconds(2);

    private static readonly ConcurrentDictionary<string, SymbolIndex> HostIndexCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, AssemblySymbols?> AssemblyCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> DryRunProbeCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, IReadOnlyList<ModCheckFinding>> DryRunResultCache =
        new(StringComparer.Ordinal);

    private static readonly FrozenSet<string> TrivialExternalBases = new HashSet<string>(StringComparer.Ordinal)
    {
        "System.Object",
        "System.ValueType",
        "System.Enum",
        "System.Attribute",
        "System.EventArgs",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<MethodKey> ObjectMethods = new HashSet<MethodKey>
    {
        new("ToString", 0, false),
        new("Equals", 1, false),
        new("Equals", 2, true),
        new("ReferenceEquals", 2, true),
        new("GetHashCode", 0, false),
        new("GetType", 0, false),
        new("Finalize", 0, false),
        new("MemberwiseClone", 0, false),
    }.ToFrozenSet();

    private static readonly FrozenSet<MethodKey> EnumMethods = new HashSet<MethodKey>
    {
        new("CompareTo", 1, false),
        new("HasFlag", 1, false),
        new("GetTypeCode", 0, false),
        new("ToString", 0, false),
        new("ToString", 1, false),
        new("ToString", 2, false),
    }.ToFrozenSet();

    private static readonly FrozenSet<string> DelegateMemberNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "Invoke", "BeginInvoke", "EndInvoke", "Combine", "Remove",
        "GetInvocationList", "DynamicInvoke", "get_Target", "get_Method",
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly record struct MethodKey(string Name, int ParamCount, bool IsStatic, int GenericParamCount = 0);
    private readonly record struct TypeRefKey(string? AssemblyName, string FullName);
    private enum TypeResolution { Found, Missing, External }

    private sealed class TypeSymbols
    {
        public TypeRefKey? BaseType { get; init; }
        public IReadOnlyList<TypeRefKey> Interfaces { get; init; } = [];
        public HashSet<MethodKey> Methods { get; } = [];
        public HashSet<string> Fields { get; } = new(StringComparer.Ordinal);
    }

    private sealed class AssemblySymbols
    {
        public required string Name { get; init; }
        public Dictionary<string, TypeSymbols> Types { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ForwardedTypes { get; } = new(StringComparer.Ordinal);
    }

    private sealed class SymbolIndex
    {
        public Dictionary<string, AssemblySymbols> Assemblies { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool ContainsAssembly(string assemblyName) => Assemblies.ContainsKey(assemblyName);

        public TypeResolution ResolveType(
            string assemblyName,
            string fullName,
            out TypeSymbols? type,
            out string resolvedAssembly)
        {
            type = null;
            resolvedAssembly = assemblyName;
            string currentAsm = assemblyName;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int hop = 0; hop < 8; hop++)
            {
                if (!visited.Add(currentAsm)) return TypeResolution.Missing;
                if (!Assemblies.TryGetValue(currentAsm, out var asm)) return TypeResolution.External;
                if (asm.Types.TryGetValue(fullName, out type))
                {
                    resolvedAssembly = asm.Name;
                    return TypeResolution.Found;
                }
                if (asm.ForwardedTypes.TryGetValue(fullName, out string? targetAsm))
                {
                    currentAsm = targetAsm;
                    continue;
                }
                int plusIdx = fullName.IndexOf('+');
                if (plusIdx > 0 && asm.ForwardedTypes.TryGetValue(fullName[..plusIdx], out targetAsm))
                {
                    currentAsm = targetAsm;
                    continue;
                }
                return TypeResolution.Missing;
            }
            return TypeResolution.Missing;
        }

        public bool HasMethod(string assemblyName, string typeFullName, MethodKey method)
        {
            var resolution = ResolveType(assemblyName, typeFullName, out var type, out string resolvedAsm);
            if (resolution == TypeResolution.External) return true;
            if (resolution != TypeResolution.Found || type is null) return false;

            if (type.Methods.Contains(method)) return true;

            // Constructors are never inherited.
            if (method.Name is ".ctor" or ".cctor") return false;

            return HasMemberInHierarchy(resolvedAsm, type, method, fieldName: null);
        }

        public bool HasField(string assemblyName, string typeFullName, string fieldName)
        {
            var resolution = ResolveType(assemblyName, typeFullName, out var type, out string resolvedAsm);
            if (resolution == TypeResolution.External) return true;
            if (resolution != TypeResolution.Found || type is null) return false;

            if (type.Fields.Contains(fieldName)) return true;
            return HasMemberInHierarchy(resolvedAsm, type, method: null, fieldName: fieldName);
        }

        private bool HasMemberInHierarchy(
            string startAssembly,
            TypeSymbols startType,
            MethodKey? method,
            string? fieldName)
        {
            var queue = new Queue<(string CurrentAssembly, TypeRefKey Target)>();
            var visited = new HashSet<string>(StringComparer.Ordinal);

            void Enqueue(string currentAsm, TypeRefKey target)
            {
                string key = (target.AssemblyName ?? currentAsm) + "::" + target.FullName;
                if (visited.Add(key)) queue.Enqueue((currentAsm, target));
            }

            if (startType.BaseType is { } bt) Enqueue(startAssembly, bt);
            foreach (var iface in startType.Interfaces) Enqueue(startAssembly, iface);

            while (queue.Count > 0)
            {
                var (currentAsm, target) = queue.Dequeue();
                string targetAsm = target.AssemblyName ?? currentAsm;

                var resolution = ResolveType(targetAsm, target.FullName, out var resolved, out string nextAsm);
                if (resolution == TypeResolution.Found && resolved is not null)
                {
                    if (method is { } m && resolved.Methods.Contains(m)) return true;
                    if (fieldName is not null && resolved.Fields.Contains(fieldName)) return true;

                    if (resolved.BaseType is { } nextBase) Enqueue(nextAsm, nextBase);
                    foreach (var nextIface in resolved.Interfaces) Enqueue(nextAsm, nextIface);
                    continue;
                }

                // Target lives in an external (non-indexed) assembly such as System.Runtime or a NuGet package.
                if (resolution == TypeResolution.External
                    && IsExternalMemberPlausible(target.FullName, method, fieldName))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsExternalMemberPlausible(string externalFullName, MethodKey? method, string? fieldName)
        {
            if (externalFullName is "System.MulticastDelegate" or "System.Delegate")
                return method is { } dm && DelegateMemberNames.Contains(dm.Name);

            if (externalFullName == "System.Enum")
            {
                if (fieldName == "value__") return true;
                if (method is { } em && (EnumMethods.Contains(em) || ObjectMethods.Contains(em))) return true;
                return false;
            }

            if (TrivialExternalBases.Contains(externalFullName))
            {
                if (method is { } om && ObjectMethods.Contains(om)) return true;
                if (externalFullName == "System.Attribute" && method is { Name: "get_TypeId", ParamCount: 0, IsStatic: false })
                    return true;
                if (externalFullName == "System.EventArgs" && fieldName == "Empty")
                    return true;
                return false;
            }

            // Non-trivial external base type or interface (e.g., Exception, List<T>, IDisposable, NuGet base):
            // cannot prove the member is absent without indexing the BCL/NuGet graph; avoid false positives.
            return true;
        }
    }

    /// <summary>Computes a deterministic cache/dedup key representing the current loadout and host binaries.</summary>
    public static string ComputeLoadoutKey(
        string root,
        IReadOnlyList<ModEntry> mods,
        string? modFolder = null,
        string? installedClientVersion = null,
        string? installedExtenderVersion = null)
    {
        var sb = new StringBuilder();
        string fullRoot = string.IsNullOrWhiteSpace(root) ? "" : Path.GetFullPath(root);
        sb.Append("root=").AppendLine(fullRoot);
        sb.Append("modFolder=").AppendLine(modFolder ?? "");
        sb.Append("clientVer=").AppendLine(installedClientVersion ?? "");
        sb.Append("extenderVer=").AppendLine(installedExtenderVersion ?? ReadInstalledExtenderVersion(fullRoot) ?? "");

        foreach (var entry in mods.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append("mod=")
              .Append(entry.Id).Append('|')
              .Append(entry.Enabled ? '1' : '0').Append('|')
              .Append(entry.Version).Append('|')
              .Append(entry.Fingerprint).Append('|')
              .Append(entry.AssemblyFile ?? "").Append('|')
              .Append(entry.IsScript ? '1' : '0').Append('|')
              .Append(entry.ClientPayloadInstalled ? '1' : '0').Append('|')
              .Append(entry.NativeClient?.SdkVersionRange ?? "").Append('|')
              .Append(string.Join(',', entry.Depends ?? [])).Append('|')
              .Append(string.Join(',', entry.ClientVersions ?? [])).Append('|')
              .Append(string.Join(',', entry.IncompatibleWith.Select(r => r.Id))).Append('|')
              .Append(string.Join(',', entry.OverlapsWith.Select(r => r.Id)))
              .AppendLine();
        }

        if (fullRoot.Length > 0)
        {
            foreach (string dll in DiscoverServerHostDlls(fullRoot))
                AppendFileStamp(sb, "host", dll);

            string sdkPath = Path.Combine(WaypointExtenderManager.GetManagedHostDir(fullRoot), "LocalExile.Client.Sdk.dll");
            if (File.Exists(sdkPath) && ModCatalog.Physical(sdkPath))
                AppendFileStamp(sb, "sdk", sdkPath);

            string ledgerPath = WaypointModInstaller.GetLedgerPath(fullRoot);
            if (File.Exists(ledgerPath) && ModCatalog.Physical(ledgerPath))
                AppendFileStamp(sb, "ledger", ledgerPath);

            string clientStatePath = NativeModsClientStore.GetClientModStatePath(fullRoot);
            if (File.Exists(clientStatePath) && ModCatalog.Physical(clientStatePath))
                AppendFileStamp(sb, "cstate", clientStatePath);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>Runs Tier 1 static compatibility checks (Server ABI, Client ABI, Cross-Mod, SDK/Client version).</summary>
    public static ModLoadoutCheckReport Check(
        string root,
        IReadOnlyList<ModEntry> mods,
        string? modFolder = null,
        string? installedClientVersion = null,
        IReadOnlyDictionary<string, ModListing>? catalog = null,
        IReadOnlySet<string>? builtInModules = null,
        string? installedExtenderVersion = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string fullRoot = string.IsNullOrWhiteSpace(root) ? "" : Path.GetFullPath(root);
        string? safeModFolder = SanitizeModFolder(modFolder);
        bool skipModFolderScan = !string.IsNullOrWhiteSpace(modFolder) && safeModFolder is null;
        string key = ComputeLoadoutKey(fullRoot, mods, modFolder, installedClientVersion, installedExtenderVersion);
        var findings = new List<ModCheckFinding>();

        // Check 1: Static Server ABI
        RunServerAbiCheck(fullRoot, mods, findings, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // Check 2: Static Client ABI (LECE LocalExile.Client.Sdk.dll)
        RunClientAbiCheck(fullRoot, mods, findings, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // Check 3: Cross-Mod & Loadout Collisions
        RunCrossModChecks(fullRoot, mods, catalog, builtInModules, findings, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // Check 4: LECE SDK & Client Version Compatibility
        RunSdkAndClientVersionChecks(
            fullRoot, mods, safeModFolder, skipModFolderScan, installedClientVersion, installedExtenderVersion, findings);
        cancellationToken.ThrowIfCancellationRequested();

        // Check 5 probe: Tier 2 Gateway Dry-Run availability (zero process launch)
        bool dryRunAvailable = CanRunGatewayDryRun(fullRoot);

        return new ModLoadoutCheckReport(
            LoadoutKey: key,
            CheckedUtc: DateTime.UtcNow,
            Findings: findings,
            GatewayDryRunAvailable: dryRunAvailable,
            GatewayDryRunRan: false);
    }

    /// <summary>
    /// Probes <c>GameServer.Gateway.dll</c> via <see cref="PEReader"/> for a <c>ModCheck</c> type with a <c>Run</c> method.
    /// Never launches a process or loads an assembly.
    /// </summary>
    public static bool CanRunGatewayDryRun(string root)
    {
        string? gatewayDll = FindGatewayDll(root);
        if (gatewayDll is null) return false;

        string stamp = BuildFileStampKey(gatewayDll);
        if (DryRunProbeCache.TryGetValue(stamp, out bool cached)) return cached;

        bool supported = ProbeGatewayModCheckType(gatewayDll);
        if (DryRunProbeCache.Count >= MaxDryRunProbeCacheEntries) DryRunProbeCache.Clear();
        DryRunProbeCache[stamp] = supported;
        return supported;
    }

    /// <summary>
    /// Runs optional Tier 2 Gateway dry-run (<c>GameServer.Gateway check-mods</c>) when supported and enabled
    /// <c>.cs</c> script mods are present, merging findings into <paramref name="baseReport"/>.
    /// </summary>
    public static Task<ModLoadoutCheckReport> RunGatewayDryRunAsync(
        string root,
        ModLoadoutCheckReport baseReport,
        IReadOnlyList<ModEntry> mods,
        string? modFolder = null,
        CancellationToken cancellationToken = default) =>
        RunGatewayDryRunAsync(root, baseReport, mods, modFolder, bypassCache: false, cancellationToken);

    /// <summary>
    /// Runs optional Tier 2 Gateway dry-run (<c>GameServer.Gateway check-mods</c>) when supported and enabled
    /// <c>.cs</c> script mods are present, optionally bypassing the in-memory dry-run result cache.
    /// </summary>
    public static Task<ModLoadoutCheckReport> RunGatewayDryRunAsync(
        string root,
        ModLoadoutCheckReport baseReport,
        IReadOnlyList<ModEntry> mods,
        string? modFolder,
        bool bypassCache,
        CancellationToken cancellationToken = default) =>
        RunGatewayDryRunWithExecutorAsync(
            root, baseReport, mods, modFolder, bypassCache, ExecuteGatewayDryRunAsync, cancellationToken);

    internal static async Task<ModLoadoutCheckReport> RunGatewayDryRunWithExecutorAsync(
        string root,
        ModLoadoutCheckReport baseReport,
        IReadOnlyList<ModEntry> mods,
        string? modFolder,
        bool bypassCache,
        Func<string, string, string?, CancellationToken, Task<IReadOnlyList<ModCheckFinding>>> executor,
        CancellationToken cancellationToken = default)
    {
        string fullRoot = string.IsNullOrWhiteSpace(root) ? "" : Path.GetFullPath(root);
        var enabledScripts = mods
            .Where(m => m.Enabled && m.IsScript)
            .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (enabledScripts.Length == 0)
            return baseReport;

        string? gatewayDll = FindGatewayDll(fullRoot);
        if (gatewayDll is null || !CanRunGatewayDryRun(fullRoot))
            return baseReport;

        string scriptInputsHash = ComputeScriptInputsHash(
            fullRoot, gatewayDll, baseReport.LoadoutKey, mods, enabledScripts, modFolder);

        IReadOnlyList<ModCheckFinding>? dryRunFindings = null;
        if (!bypassCache)
            DryRunResultCache.TryGetValue(scriptInputsHash, out dryRunFindings);

        if (dryRunFindings is null)
        {
            dryRunFindings = await executor(fullRoot, gatewayDll, modFolder, cancellationToken)
                .ConfigureAwait(false);
            if (!IsTransientScriptHostFailure(dryRunFindings))
            {
                if (DryRunResultCache.Count >= MaxDryRunCacheEntries) DryRunResultCache.Clear();
                DryRunResultCache[scriptInputsHash] = dryRunFindings;
            }
        }

        var merged = new List<ModCheckFinding>(baseReport.Findings.Count + dryRunFindings.Count);
        merged.AddRange(baseReport.Findings);
        merged.AddRange(dryRunFindings);

        return baseReport with
        {
            CheckedUtc = DateTime.UtcNow,
            Findings = merged,
            GatewayDryRunAvailable = true,
            GatewayDryRunRan = true,
        };
    }

    private static bool IsTransientScriptHostFailure(IReadOnlyList<ModCheckFinding> findings) =>
        findings.Any(f => f.Code is "SCRIPT_HOST_TIMEOUT" or "SCRIPT_HOST_UNAVAILABLE" or "SCRIPT_HOST_ERROR");

    // -------------------------------------------------------------------------
    // Check 1: Static Server ABI
    // -------------------------------------------------------------------------

    private static void RunServerAbiCheck(
        string root,
        IReadOnlyList<ModEntry> mods,
        List<ModCheckFinding> findings,
        CancellationToken cancellationToken)
    {
        var compiledMods = mods
            .Where(m => m.Enabled && !m.IsScript && !string.IsNullOrWhiteSpace(m.AssemblyFile)
                && !string.IsNullOrWhiteSpace(m.Folder))
            .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (compiledMods.Length == 0) return;

        var hostDlls = DiscoverServerHostDlls(root);
        var hostIndex = GetOrBuildHostIndex(hostDlls);

        // Layer enabled compiled mod assemblies onto a per-run symbol index so cross-mod references resolve.
        var combinedIndex = new SymbolIndex();
        foreach (var (asmName, symbols) in hostIndex.Assemblies)
            combinedIndex.Assemblies[asmName] = symbols;

        foreach (var entry in compiledMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryResolveSafeAssemblyPath(entry.Folder, entry.AssemblyFile!, out string dllPath)) continue;
            if (!File.Exists(dllPath) || !ModCatalog.Physical(dllPath)) continue;
            var info = new FileInfo(dllPath);
            if (info.Length > MaxAssemblyBytes) continue;
            var modSymbols = GetOrReadAssemblySymbols(dllPath);
            if (modSymbols is not null)
                combinedIndex.Assemblies.TryAdd(modSymbols.Name, modSymbols);
        }

        foreach (var entry in compiledMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryResolveSafeAssemblyPath(entry.Folder, entry.AssemblyFile!, out string dllPath))
            {
                findings.Add(new ModCheckFinding(
                    entry.Id, ModCheckSeverity.Error, ModCheckCategory.ServerAbi, "ABI_INVALID_ASSEMBLY",
                    $"Assembly path '{entry.AssemblyFile}' is outside the mod folder or not a valid DLL filename."));
                continue;
            }
            InspectModAssembly(
                modId: entry.Id,
                dllPath: dllPath,
                index: combinedIndex,
                category: ModCheckCategory.ServerAbi,
                missingAssemblyCode: "ABI_MISSING_ASSEMBLY",
                invalidAssemblyCode: "ABI_INVALID_ASSEMBLY",
                missingTypeCode: "ABI_MISSING_TYPE",
                missingMemberCode: "ABI_MISSING_MEMBER",
                findings: findings);
        }
    }

    // -------------------------------------------------------------------------
    // Check 2: Static Client ABI (LECE LocalExile.Client.Sdk.dll)
    // -------------------------------------------------------------------------

    private static void RunClientAbiCheck(
        string root,
        IReadOnlyList<ModEntry> mods,
        List<ModCheckFinding> findings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        string hostDir = WaypointExtenderManager.GetManagedHostDir(root);
        string sdkDll = Path.Combine(hostDir, "LocalExile.Client.Sdk.dll");
        if (!File.Exists(sdkDll) || !ModCatalog.Physical(sdkDll)) return;

        var sdkIndex = GetOrBuildHostIndex([sdkDll]);
        if (sdkIndex.Assemblies.Count == 0) return;

        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(root);
        if (!Directory.Exists(clientModsRoot) || !ModCatalog.Physical(clientModsRoot)) return;

        var enabledClientMods = CollectEnabledClientModDirs(root, mods);
        foreach (var (modId, folderName) in enabledClientMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ModCatalog.ValidId(modId) || !ModCatalog.ValidId(folderName)) continue;
            string modClientDir = Path.Combine(clientModsRoot, folderName);
            if (!Directory.Exists(modClientDir) || !ModCatalog.Physical(modClientDir)) continue;

            string[] dlls;
            try
            {
                dlls = Directory.EnumerateFiles(modClientDir, "*.dll", SearchOption.TopDirectoryOnly)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string dllPath in dlls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fileName = Path.GetFileName(dllPath);
                if (fileName.Equals("LocalExile.Client.Sdk.dll", StringComparison.OrdinalIgnoreCase)) continue;

                InspectModAssembly(
                    modId: modId,
                    dllPath: dllPath,
                    index: sdkIndex,
                    category: ModCheckCategory.ClientAbi,
                    missingAssemblyCode: "CLIENT_ABI_MISSING_ASSEMBLY",
                    invalidAssemblyCode: "CLIENT_ABI_INVALID_ASSEMBLY",
                    missingTypeCode: "CLIENT_ABI_MISSING_TYPE",
                    missingMemberCode: "CLIENT_ABI_MISSING_MEMBER",
                    findings: findings,
                    skipNativeAssemblies: true);
            }
        }
    }

    private static void InspectModAssembly(
        string modId,
        string dllPath,
        SymbolIndex index,
        ModCheckCategory category,
        string missingAssemblyCode,
        string invalidAssemblyCode,
        string missingTypeCode,
        string missingMemberCode,
        List<ModCheckFinding> findings,
        bool skipNativeAssemblies = false)
    {
        if (!ModCatalog.Physical(dllPath))
        {
            findings.Add(new ModCheckFinding(
                modId, ModCheckSeverity.Error, category, invalidAssemblyCode,
                $"Assembly '{Path.GetFileName(dllPath)}' is a symlink or reparse point and cannot be inspected.",
                dllPath));
            return;
        }

        if (!File.Exists(dllPath))
        {
            findings.Add(new ModCheckFinding(
                modId, ModCheckSeverity.Error, category, missingAssemblyCode,
                $"Compiled assembly '{Path.GetFileName(dllPath)}' is missing.",
                dllPath));
            return;
        }

        long length;
        try { length = new FileInfo(dllPath).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            findings.Add(new ModCheckFinding(
                modId, ModCheckSeverity.Error, category, invalidAssemblyCode,
                $"Could not read assembly '{Path.GetFileName(dllPath)}'.",
                ex.Message));
            return;
        }

        if (length <= 0 || length > MaxAssemblyBytes)
        {
            findings.Add(new ModCheckFinding(
                modId, ModCheckSeverity.Error, category, invalidAssemblyCode,
                $"Assembly '{Path.GetFileName(dllPath)}' has invalid size ({length} bytes; max {MaxAssemblyBytes}).",
                dllPath));
            return;
        }

        try
        {
            using var stream = new FileStream(
                dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                // Valid native (non-.NET) PE helper DLLs in Client/Mods/<id>/ are allowed.
                if (skipNativeAssemblies && peReader.PEHeaders.PEHeader is not null)
                    return;

                findings.Add(new ModCheckFinding(
                    modId, ModCheckSeverity.Error, category, invalidAssemblyCode,
                    $"Assembly '{Path.GetFileName(dllPath)}' does not contain .NET metadata.",
                    dllPath));
                return;
            }

            var reader = peReader.GetMetadataReader();
            if (!reader.IsAssembly)
            {
                findings.Add(new ModCheckFinding(
                    modId, ModCheckSeverity.Error, category, invalidAssemblyCode,
                    $"File '{Path.GetFileName(dllPath)}' is not a valid .NET assembly.",
                    dllPath));
                return;
            }

            // If no target assemblies were indexed (e.g., server not built yet), PE validity was still verified.
            if (index.Assemblies.Count == 0) return;

            var missingTypes = new HashSet<string>(StringComparer.Ordinal);
            var reportedMissingMembers = new HashSet<string>(StringComparer.Ordinal);

            // 1) Check every TypeReference targeting an indexed assembly.
            foreach (var typeRefHandle in reader.TypeReferences)
            {
                var resolved = ResolveTypeReference(reader, typeRefHandle);
                if (resolved is not { AssemblyName: { Length: > 0 } targetAsm } tr) continue;
                if (!index.ContainsAssembly(targetAsm)) continue;

                if (index.ResolveType(targetAsm, tr.FullName, out _, out _) == TypeResolution.Missing)
                {
                    string key = targetAsm + "::" + tr.FullName;
                    if (missingTypes.Add(key))
                    {
                        findings.Add(new ModCheckFinding(
                            modId, ModCheckSeverity.Error, category, missingTypeCode,
                            $"Missing type '{tr.FullName}' in '{targetAsm}'.",
                            $"Referenced by {Path.GetFileName(dllPath)}"));
                    }
                }
            }

            // 2) Check every MemberReference targeting an indexed assembly.
            foreach (var memberRefHandle in reader.MemberReferences)
            {
                var memberRef = reader.GetMemberReference(memberRefHandle);
                var parent = ResolveMemberParent(reader, memberRef.Parent);
                if (parent is not { AssemblyName: { Length: > 0 } targetAsm } pr) continue;
                if (!index.ContainsAssembly(targetAsm)) continue;

                string typeKey = targetAsm + "::" + pr.FullName;
                if (missingTypes.Contains(typeKey)) continue;

                // If the parent type came from a TypeSpecification whose TypeRef wasn't already flagged, verify it.
                var parentResolution = index.ResolveType(targetAsm, pr.FullName, out _, out _);
                if (parentResolution == TypeResolution.External) continue;
                if (parentResolution == TypeResolution.Missing)
                {
                    if (missingTypes.Add(typeKey))
                    {
                        findings.Add(new ModCheckFinding(
                            modId, ModCheckSeverity.Error, category, missingTypeCode,
                            $"Missing type '{pr.FullName}' in '{targetAsm}'.",
                            $"Referenced by {Path.GetFileName(dllPath)}"));
                    }
                    continue;
                }

                string memberName = reader.GetString(memberRef.Name);
                var sigBlob = reader.GetBlobReader(memberRef.Signature);
                var header = sigBlob.ReadSignatureHeader();

                if (header.Kind == SignatureKind.Field)
                {
                    if (!index.HasField(targetAsm, pr.FullName, memberName))
                    {
                        string memberKey = $"F:{typeKey}::{memberName}";
                        if (reportedMissingMembers.Add(memberKey))
                        {
                            findings.Add(new ModCheckFinding(
                                modId, ModCheckSeverity.Error, category, missingMemberCode,
                                $"Missing field '{pr.FullName}.{memberName}' in '{targetAsm}'.",
                                $"Referenced by {Path.GetFileName(dllPath)}"));
                        }
                    }
                }
                else if (header.Kind == SignatureKind.Method)
                {
                    bool isStatic = !header.IsInstance;
                    int genericParamCount = header.IsGeneric ? sigBlob.ReadCompressedInteger() : 0;
                    int paramCount = sigBlob.ReadCompressedInteger();

                    var methodKey = new MethodKey(memberName, paramCount, isStatic, genericParamCount);
                    if (!index.HasMethod(targetAsm, pr.FullName, methodKey))
                    {
                        string kind = isStatic ? "static" : "instance";
                        string genericSuffix = genericParamCount > 0 ? $"`{genericParamCount}" : "";
                        string dedupKey = $"M:{typeKey}::{memberName}{genericSuffix}/{paramCount}/{kind}";
                        if (reportedMissingMembers.Add(dedupKey))
                        {
                            findings.Add(new ModCheckFinding(
                                modId, ModCheckSeverity.Error, category, missingMemberCode,
                                $"Missing {kind} method '{pr.FullName}.{memberName}{genericSuffix}' ({paramCount} params) in '{targetAsm}'.",
                                $"Referenced by {Path.GetFileName(dllPath)}"));
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            findings.Add(new ModCheckFinding(
                modId, ModCheckSeverity.Error, category, invalidAssemblyCode,
                $"Assembly '{Path.GetFileName(dllPath)}' could not be parsed as valid .NET metadata.",
                ex.Message));
        }
    }

    // -------------------------------------------------------------------------
    // Check 3: Cross-Mod & Loadout Collisions
    // -------------------------------------------------------------------------

    private static void RunCrossModChecks(
        string root,
        IReadOnlyList<ModEntry> mods,
        IReadOnlyDictionary<string, ModListing>? catalog,
        IReadOnlySet<string>? builtInModules,
        List<ModCheckFinding> findings,
        CancellationToken cancellationToken)
    {
        // 3a. Client manifest conflicts via DualModPackageValidator.DetectConflicts
        var declaredFileConflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(root))
        {
            var clientManifests = CollectEnabledClientManifests(root, mods);
            if (clientManifests.Count > 1)
            {
                var conflicts = DualModPackageValidator.DetectConflicts(clientManifests);
                foreach (var conflict in conflicts)
                {
                    if (conflict.Kind.Equals("FilePath", StringComparison.OrdinalIgnoreCase))
                        declaredFileConflicts.Add(FormatFileConflictKey(conflict.Resource, conflict.ModA, conflict.ModB));

                    string? related = string.Equals(conflict.ModA, conflict.ModB, StringComparison.OrdinalIgnoreCase)
                        ? null
                        : conflict.ModB;

                    findings.Add(new ModCheckFinding(
                        ModId: conflict.ModA,
                        Severity: ModCheckSeverity.Error,
                        Category: ModCheckCategory.CrossModConflict,
                        Code: "CONFLICT_CLIENT_MANIFEST",
                        Summary: conflict.Message,
                        Detail: $"{conflict.Kind}: {conflict.Resource}",
                        RelatedModId: related));
                }
            }

            // 3b. Physical Client/Mods/<id>/files/ undeclared overwrites
            ScanPhysicalClientFileCollisions(root, mods, declaredFileConflicts, findings, cancellationToken);
        }

        // 3c. Server/mod incompatibilities, overlaps, and required dependencies via ModCompatibilityResolver.Resolve
        var resolvedCatalog = catalog ?? new Dictionary<string, ModListing>(StringComparer.OrdinalIgnoreCase);
        var modules = builtInModules ?? (string.IsNullOrWhiteSpace(root) ? [] : ModCatalog.ModuleIds(root));
        var seenIncompatPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenOverlapPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in mods.Where(m => m.Enabled).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var compat = ModCompatibilityResolver.Resolve(entry.Id, mods, resolvedCatalog, modules, preferInstalled: true);

            foreach (var incompat in compat.Incompatibilities.Where(r => r.IsActive))
            {
                if (!seenIncompatPairs.Add(OrderedPairKey(entry.Id, incompat.Id))) continue;
                string detail = string.IsNullOrWhiteSpace(incompat.Reason) ? "" : incompat.Reason;
                findings.Add(new ModCheckFinding(
                    ModId: entry.Id,
                    Severity: ModCheckSeverity.Error,
                    Category: ModCheckCategory.CrossModConflict,
                    Code: "CONFLICT_INCOMPATIBLE",
                    Summary: $"'{entry.DisplayTitle}' is incompatible with enabled mod '{incompat.Title}'.",
                    Detail: detail,
                    RelatedModId: incompat.Id));
            }

            foreach (var overlap in compat.Overlaps.Where(r => r.IsActive))
            {
                if (!seenOverlapPairs.Add(OrderedPairKey(entry.Id, overlap.Id))) continue;
                string detail = string.IsNullOrWhiteSpace(overlap.Reason) ? "" : overlap.Reason;
                findings.Add(new ModCheckFinding(
                    ModId: entry.Id,
                    Severity: ModCheckSeverity.Warning,
                    Category: ModCheckCategory.CrossModConflict,
                    Code: "CONFLICT_OVERLAP",
                    Summary: $"'{entry.DisplayTitle}' overlaps with enabled mod '{overlap.Title}'.",
                    Detail: detail,
                    RelatedModId: overlap.Id));
            }

            foreach (var dep in compat.Required)
            {
                if (dep.IsSatisfied) continue;

                string reasonSuffix = string.IsNullOrWhiteSpace(dep.Reason) ? "" : $" ({dep.Reason})";
                if (dep.Status == ModRelationStatus.Installed && !dep.IsBuilt)
                {
                    findings.Add(new ModCheckFinding(
                        ModId: entry.Id,
                        Severity: ModCheckSeverity.Error,
                        Category: ModCheckCategory.Dependency,
                        Code: "DEP_UNBUILT",
                        Summary: $"Required dependency '{dep.Title}' is not built.{reasonSuffix}",
                        Detail: $"Build '{dep.Id}' before launching.",
                        RelatedModId: dep.Id));
                }
                else if (dep.Status == ModRelationStatus.Installed && !dep.IsEnabled)
                {
                    findings.Add(new ModCheckFinding(
                        ModId: entry.Id,
                        Severity: ModCheckSeverity.Error,
                        Category: ModCheckCategory.Dependency,
                        Code: "DEP_DISABLED",
                        Summary: $"Required dependency '{dep.Title}' is disabled.{reasonSuffix}",
                        Detail: $"Enable '{dep.Id}' to satisfy '{entry.Id}'.",
                        RelatedModId: dep.Id));
                }
                else if (dep.Status == ModRelationStatus.UpdateAvailable
                    || (dep.Status == ModRelationStatus.VersionUnavailable && dep.InstalledVersion.Length > 0))
                {
                    findings.Add(new ModCheckFinding(
                        ModId: entry.Id,
                        Severity: ModCheckSeverity.Error,
                        Category: ModCheckCategory.Dependency,
                        Code: "DEP_OUTDATED",
                        Summary: $"Required dependency '{dep.Title}' version '{dep.InstalledVersion}' does not satisfy '{dep.RequiredVersion}'.{reasonSuffix}",
                        Detail: dep.TargetVersion.Length > 0 ? $"Update '{dep.Id}' to {dep.TargetVersion}." : "",
                        RelatedModId: dep.Id));
                }
                else
                {
                    findings.Add(new ModCheckFinding(
                        ModId: entry.Id,
                        Severity: ModCheckSeverity.Error,
                        Category: ModCheckCategory.Dependency,
                        Code: "DEP_MISSING",
                        Summary: $"Required dependency '{dep.Title}' is not installed.{reasonSuffix}",
                        Detail: dep.RequiredVersion.Length > 0 ? $"Required version: {dep.RequiredVersion}" : "",
                        RelatedModId: dep.Id));
                }
            }
        }
    }

    private static void ScanPhysicalClientFileCollisions(
        string root,
        IReadOnlyList<ModEntry> mods,
        HashSet<string> declaredFileConflicts,
        List<ModCheckFinding> findings,
        CancellationToken cancellationToken)
    {
        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(root);
        if (!Directory.Exists(clientModsRoot) || !ModCatalog.Physical(clientModsRoot)) return;

        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (modId, folderName) in CollectEnabledClientModDirs(root, mods))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ModCatalog.ValidId(modId) || !ModCatalog.ValidId(folderName)) continue;
            string filesDir = Path.Combine(clientModsRoot, folderName, "files");
            if (!Directory.Exists(filesDir) || !ModCatalog.Physical(filesDir)) continue;

            var files = EnumeratePhysicalFilesRecursive(filesDir, cancellationToken);
            foreach (string file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string rel = Path.GetRelativePath(filesDir, file).Replace('\\', '/').TrimStart('/');
                if (rel.Length == 0) continue;

                if (owners.TryGetValue(rel, out string? existingOwner))
                {
                    if (declaredFileConflicts.Contains(FormatFileConflictKey(rel, existingOwner, modId)))
                        continue;

                    findings.Add(new ModCheckFinding(
                        ModId: existingOwner,
                        Severity: ModCheckSeverity.Warning,
                        Category: ModCheckCategory.CrossModConflict,
                        Code: "CONFLICT_CLIENT_FILE",
                        Summary: $"Client file '{rel}' is overwritten by both '{existingOwner}' and '{modId}'.",
                        Detail: $"Physical files/ collision under Client/Mods/",
                        RelatedModId: modId));
                }
                else
                {
                    owners[rel] = modId;
                }
            }
        }
    }

    private static List<string> EnumeratePhysicalFilesRecursive(string rootDir, CancellationToken cancellationToken)
    {
        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(rootDir);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string dir = pending.Pop();
            if (!ModCatalog.Physical(dir)) continue;

            string[] files;
            string[] subDirs;
            try
            {
                files = Directory.GetFiles(dir);
                subDirs = Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                if (ModCatalog.Physical(file))
                    results.Add(file);
            }

            foreach (string subDir in subDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                if (ModCatalog.Physical(subDir))
                    pending.Push(subDir);
            }
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    // -------------------------------------------------------------------------
    // Check 4: LECE SDK & Client Version Compatibility
    // -------------------------------------------------------------------------

    private static void RunSdkAndClientVersionChecks(
        string root,
        IReadOnlyList<ModEntry> mods,
        string? modFolder,
        bool skipModFolderScan,
        string? installedClientVersion,
        string? installedExtenderVersion,
        List<ModCheckFinding> findings)
    {
        // 4a. LECE SDK version & cache bridge checks
        var reqById = new Dictionary<string, ModSdkRequirement>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(root))
        {
            if (!skipModFolderScan)
            {
                foreach (var req in NativeModsSdkCompatibility.CollectEnabledRequirements(root, modFolder: modFolder))
                    reqById[req.ModId] = req;
            }
            else
            {
                var ledger = WaypointModInstaller.ReadLedger(root);
                foreach (var manifest in NativeModsClientStore.StandaloneClientMods(root, ledger))
                {
                    if (manifest.NativeClient is not { } nc) continue;
                    reqById[manifest.Id] = new ModSdkRequirement(manifest.Id, manifest.DisplayName,
                        nc.SdkVersionRange, nc.Required, NativeModsClientStore.HasMergedCacheContent(nc));
                }
            }
        }
        foreach (var entry in mods.Where(m => m.Enabled && m.NativeClient is not null))
        {
            if (!reqById.ContainsKey(entry.Id))
                reqById[entry.Id] = ModSdkRequirement.FromClient(entry.Id, entry.DisplayTitle, entry.NativeClient!);
        }

        if (reqById.Count > 0)
        {
            var requirements = reqById.Values.OrderBy(r => r.ModId, StringComparer.OrdinalIgnoreCase).ToArray();
            string? rawVersion = installedExtenderVersion ?? ReadInstalledExtenderVersion(root);
            bool isLocalDevBuild = string.Equals(rawVersion, "local", StringComparison.OrdinalIgnoreCase);

            var sdkReport = NativeModsSdkCompatibility.EvaluateInstalled(root, rawVersion, requirements);
            if (isLocalDevBuild)
            {
                if (sdkReport.MissingCacheBridge)
                {
                    foreach (var req in requirements.Where(r => r.NeedsCacheBridge))
                    {
                        findings.Add(new ModCheckFinding(
                            req.ModId, ModCheckSeverity.Error, ModCheckCategory.SdkVersion, "SDK_MISSING_BRIDGE",
                            $"'{req.ModName}' requires an LECE build with the merged-cache bridge.",
                            "Local LECE build does not expose LeceCacheBridge."));
                    }
                }
            }
            else if (sdkReport.Status == SdkCompatibilityStatus.InvalidRange)
            {
                foreach (var req in sdkReport.InvalidRequirements)
                {
                    findings.Add(new ModCheckFinding(
                        req.ModId, ModCheckSeverity.Error, ModCheckCategory.SdkVersion, "SDK_INVALID_RANGE",
                        $"'{req.ModName}' declares an invalid LECE sdkVersionRange '{req.SdkVersionRange}'."));
                }
            }
            else if (sdkReport.Status == SdkCompatibilityStatus.ExtenderMissingOrUnknown)
            {
                foreach (var req in sdkReport.UnsatisfiedRequirements)
                {
                    findings.Add(new ModCheckFinding(
                        req.ModId, ModCheckSeverity.Error, ModCheckCategory.SdkVersion, "SDK_MISSING",
                        $"'{req.ModName}' requires LECE SDK {req.SdkVersionRange}, but LECE is not installed.",
                        "Enable Mods in the Mods tab to install LECE."));
                }
            }
            else if (sdkReport.Status == SdkCompatibilityStatus.UpdateRequired)
            {
                if (sdkReport.MissingCacheBridge)
                {
                    foreach (var req in requirements.Where(r => r.NeedsCacheBridge))
                    {
                        findings.Add(new ModCheckFinding(
                            req.ModId, ModCheckSeverity.Error, ModCheckCategory.SdkVersion, "SDK_MISSING_BRIDGE",
                            $"'{req.ModName}' requires an LECE build with the merged-cache bridge.",
                            $"Installed LECE: {rawVersion ?? "unknown"}"));
                    }
                }

                foreach (var req in sdkReport.UnsatisfiedRequirements)
                {
                    bool versionUnsatisfied = sdkReport.InstalledVersion is null
                        || !SemVerRange.TryParse(req.SdkVersionRange, out var range)
                        || range is null
                        || !range.IsSatisfiedBy(sdkReport.InstalledVersion.Value);
                    if (!versionUnsatisfied) continue;

                    findings.Add(new ModCheckFinding(
                        req.ModId, ModCheckSeverity.Error, ModCheckCategory.SdkVersion, "SDK_UPDATE_REQUIRED",
                        $"'{req.ModName}' requires LECE SDK {req.SdkVersionRange} (installed: {rawVersion ?? "unknown"}).",
                        "Update LECE in the Mods tab."));
                }
            }
        }

        // 4b. Installed client version compatibility
        if (!string.IsNullOrWhiteSpace(installedClientVersion))
        {
            var parsedClient = ReleaseVersion.Parse(installedClientVersion);
            foreach (var entry in mods.Where(m => m.Enabled).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
            {
                if (entry.ClientVersions is not { Count: > 0 } declared) continue;
                bool fits = parsedClient is not null
                    ? ClientCompatibility.Fits(declared, parsedClient)
                    : declared.Any(v => string.Equals(v.Trim(), installedClientVersion.Trim(), StringComparison.OrdinalIgnoreCase));

                if (!fits)
                {
                    findings.Add(new ModCheckFinding(
                        ModId: entry.Id,
                        Severity: ModCheckSeverity.Warning,
                        Category: ModCheckCategory.ClientBuild,
                        Code: "CLIENT_VERSION_MISMATCH",
                        Summary: $"'{entry.DisplayTitle}' targets {ClientCompatibility.Text(declared)}, but installed version is {installedClientVersion}.",
                        Detail: $"Declared compatibleClientVersions: {ClientCompatibility.Text(declared)}"));
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // Check 5: Tier 2 Gateway Dry-Run helpers
    // -------------------------------------------------------------------------

    private static string? FindGatewayDll(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        foreach (string dir in GetServerHostSearchDirectories(root))
        {
            string candidate = Path.Combine(dir, "GameServer.Gateway.dll");
            if (File.Exists(candidate) && ModCatalog.Physical(candidate))
                return candidate;
        }
        return null;
    }

    private static bool ProbeGatewayModCheckType(string gatewayDll)
    {
        try
        {
            var info = new FileInfo(gatewayDll);
            if (info.Length <= 0 || info.Length > MaxAssemblyBytes) return false;
            using var stream = new FileStream(
                gatewayDll, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata) return false;
            var reader = peReader.GetMetadataReader();
            foreach (var handle in reader.TypeDefinitions)
            {
                var typeDef = reader.GetTypeDefinition(handle);
                if (!reader.StringComparer.Equals(typeDef.Name, "ModCheck")) continue;
                if (typeDef.GetGenericParameters().Count != 0) continue;
                var visibility = typeDef.Attributes & TypeAttributes.VisibilityMask;
                if (visibility is not (TypeAttributes.Public or TypeAttributes.NotPublic)) continue;
                string ns = reader.GetString(typeDef.Namespace);
                if (!string.Equals(ns, "GameServer.Gateway", StringComparison.Ordinal)
                    && !ns.StartsWith("GameServer.Gateway.", StringComparison.Ordinal))
                {
                    continue;
                }
                foreach (var methodHandle in typeDef.GetMethods())
                {
                    var methodDef = reader.GetMethodDefinition(methodHandle);
                    if (!reader.StringComparer.Equals(methodDef.Name, "Run")) continue;
                    if ((methodDef.Attributes & MethodAttributes.Static) == 0) continue;
                    if (methodDef.GetGenericParameters().Count != 0) continue;
                    var access = methodDef.Attributes & MethodAttributes.MemberAccessMask;
                    if (access is not (MethodAttributes.Public or MethodAttributes.Assembly or MethodAttributes.FamORAssem))
                        continue;
                    if (IsGatewayModCheckRunSignature(reader, methodDef.Signature))
                        return true;
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ComputeScriptInputsHash(
        string fullRoot,
        string gatewayDll,
        string loadoutKey,
        IReadOnlyList<ModEntry> mods,
        IReadOnlyList<ModEntry> enabledScripts,
        string? modFolder)
    {
        var sb = new StringBuilder();
        sb.Append("loadout=").AppendLine(loadoutKey);
        AppendFileStamp(sb, "gateway", gatewayDll);
        foreach (string hostDll in DiscoverServerHostDlls(fullRoot))
            AppendFileStamp(sb, "host", hostDll);
        foreach (var compiled in mods
            .Where(m => m.Enabled && !m.IsScript && !string.IsNullOrWhiteSpace(m.AssemblyFile)
                && !string.IsNullOrWhiteSpace(m.Folder))
            .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (TryResolveSafeAssemblyPath(compiled.Folder, compiled.AssemblyFile!, out string dllPath))
                AppendFileStamp(sb, "moddll", dllPath);
        }
        sb.Append("modFolder=").AppendLine(modFolder ?? "");
        foreach (var script in enabledScripts)
        {
            sb.Append(script.Id).Append('|')
              .Append(script.Fingerprint).Append('|')
              .AppendLine(script.Folder);
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static async Task<IReadOnlyList<ModCheckFinding>> ExecuteGatewayDryRunAsync(
        string root,
        string gatewayDll,
        string? modFolder,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = Directory.Exists(root) ? root : Path.GetDirectoryName(gatewayDll) ?? ".",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(gatewayDll);
        psi.ArgumentList.Add("check-mods");
        if (!string.IsNullOrWhiteSpace(modFolder))
        {
            string? safeModFolder = SanitizeModFolder(modFolder);
            if (safeModFolder is null)
            {
                return [new ModCheckFinding(
                    "script-host", ModCheckSeverity.Warning, ModCheckCategory.ScriptHost,
                    "SCRIPT_HOST_ERROR", "Configured mod folder is not a valid physical directory.")];
            }
            psi.ArgumentList.Add("--mods-dir");
            psi.ArgumentList.Add(safeModFolder);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                return [];
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return [new ModCheckFinding(
                "script-host", ModCheckSeverity.Warning, ModCheckCategory.ScriptHost,
                "SCRIPT_HOST_UNAVAILABLE", "Could not start Gateway script dry-run.", ex.Message)];
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DryRunTimeout);

        var stdoutTask = ReadBoundedLinesAsync(process.StandardOutput, timeoutCts.Token);
        var stderrTask = ReadBoundedLinesAsync(process.StandardError, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            await ObserveReaderTasksAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) throw;

            return [new ModCheckFinding(
                "script-host", ModCheckSeverity.Warning, ModCheckCategory.ScriptHost,
                "SCRIPT_HOST_TIMEOUT",
                $"Gateway script dry-run timed out after {(int)DryRunTimeout.TotalSeconds}s.")];
        }

        int exitCode = process.ExitCode;
        List<string> stdoutLines;
        List<string> stderrLines;
        bool drainTimedOut;
        try
        {
            (stdoutLines, stderrLines, drainTimedOut) = await CollectDryRunOutputAsync(
                stdoutTask, stderrTask, timeoutCts, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            await ObserveReaderTasksAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }

        if (drainTimedOut)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            await ObserveReaderTasksAsync(stdoutTask, stderrTask).ConfigureAwait(false);
        }

        return BuildDryRunFindings(stdoutLines, stderrLines, exitCode, drainTimedOut);
    }

    internal static async Task<(List<string> Stdout, List<string> Stderr, bool DrainTimedOut)> CollectDryRunOutputAsync(
        Task<List<string>> stdoutTask,
        Task<List<string>> stderrTask,
        CancellationTokenSource timeoutCts,
        CancellationToken callerCancellationToken,
        TimeSpan? drainGrace = null)
    {
        var all = Task.WhenAll(stdoutTask, stderrTask);
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        var delay = Task.Delay(drainGrace ?? DryRunDrainGrace, delayCts.Token);
        var completed = await Task.WhenAny(all, delay).ConfigureAwait(false);
        if (completed == all)
        {
            delayCts.Cancel();
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            callerCancellationToken.ThrowIfCancellationRequested();
            return (stdout, stderr, timeoutCts.IsCancellationRequested);
        }

        callerCancellationToken.ThrowIfCancellationRequested();
        try { timeoutCts.Cancel(); } catch { }
        return ([], [], true);
    }

    internal static List<ModCheckFinding> BuildDryRunFindings(
        IReadOnlyList<string> stdoutLines,
        IReadOnlyList<string> stderrLines,
        int exitCode,
        bool drainTimedOut)
    {
        var parsed = ParseDryRunNdjson(stdoutLines);
        if (drainTimedOut)
        {
            parsed.Add(new ModCheckFinding(
                "script-host", ModCheckSeverity.Warning, ModCheckCategory.ScriptHost,
                "SCRIPT_HOST_ERROR",
                "Gateway script dry-run output drain timed out after process exit.",
                $"Exit code {exitCode}; output may be truncated."));
        }
        else if (parsed.Count == 0 && exitCode != 0)
        {
            string errDetail = stderrLines.Count > 0 ? string.Join('\n', stderrLines.Take(10)) : $"Exit code {exitCode}";
            parsed.Add(new ModCheckFinding(
                "script-host", ModCheckSeverity.Warning, ModCheckCategory.ScriptHost,
                "SCRIPT_HOST_ERROR", "Gateway script dry-run exited with an error.", errDetail));
        }

        return parsed;
    }

    private static async Task ObserveReaderTasksAsync(Task stdoutTask, Task stderrTask)
    {
        try
        {
            var all = Task.WhenAll(stdoutTask, stderrTask);
            using var delayCts = new CancellationTokenSource();
            var completed = await Task.WhenAny(all, Task.Delay(DryRunDrainGrace, delayCts.Token)).ConfigureAwait(false);
            if (completed == all)
                delayCts.Cancel();
        }
        catch { }
    }

    internal static bool TryResolveSafeAssemblyPath(string folder, string assemblyFile, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(assemblyFile))
            return false;
        if (Path.IsPathRooted(assemblyFile)
            || Path.GetFileName(assemblyFile) != assemblyFile
            || assemblyFile.IndexOfAny(['/', '\\', ':']) >= 0
            || !assemblyFile.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        try
        {
            string fullFolder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string candidate = Path.GetFullPath(Path.Combine(fullFolder, assemblyFile));
            string? candidateDir = Path.GetDirectoryName(candidate)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(candidateDir, fullFolder, cmp))
                return false;
            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static string? SanitizeModFolder(string? modFolder)
    {
        if (string.IsNullOrWhiteSpace(modFolder)) return null;
        try
        {
            string full = Path.GetFullPath(modFolder);
            return Directory.Exists(full) && ModCatalog.Physical(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static async Task<List<string>> ReadBoundedLinesAsync(StreamReader reader, CancellationToken ct)
    {
        var lines = new List<string>();
        var currentLine = new StringBuilder();
        var buffer = new char[4096];
        int totalBytes = 0;
        bool capped = false;
        bool lineTruncated = false;

        try
        {
            while (true)
            {
                int read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0) break;
                if (capped) continue;

                for (int i = 0; i < read; i++)
                {
                    char c = buffer[i];
                    if (c == '\r') continue;
                    if (c == '\n')
                    {
                        lines.Add(currentLine.ToString());
                        currentLine.Clear();
                        lineTruncated = false;
                        totalBytes++;
                        if (lines.Count >= MaxDryRunOutputLines || totalBytes >= MaxDryRunOutputBytes)
                        {
                            capped = true;
                            break;
                        }
                        continue;
                    }

                    if (!lineTruncated)
                    {
                        int charBytes = c <= 0x7F ? 1 : c <= 0x7FF ? 2 : 3;
                        if (totalBytes + charBytes >= MaxDryRunOutputBytes)
                        {
                            totalBytes = MaxDryRunOutputBytes;
                            lineTruncated = true;
                        }
                        else
                        {
                            currentLine.Append(c);
                            totalBytes += charBytes;
                        }
                    }
                }
            }

            if (!capped && currentLine.Length > 0 && lines.Count < MaxDryRunOutputLines)
                lines.Add(currentLine.ToString());
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        return lines;
    }

    internal static List<ModCheckFinding> ParseDryRunNdjson(IEnumerable<string> lines)
    {
        var findings = new List<ModCheckFinding>();
        foreach (string raw in lines)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}') continue;
            try
            {
                using var doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                var obj = doc.RootElement;
                if (HasCaseInsensitiveDuplicateProperties(obj)) continue;

                string modId = ReadJsonString(obj, "modId") ?? "script-host";
                string code = ReadJsonString(obj, "code") ?? "SCRIPT_HOST_ISSUE";
                string summary = ReadJsonString(obj, "summary") ?? ReadJsonString(obj, "message") ?? "";
                if (string.IsNullOrWhiteSpace(summary)) continue;
                string detail = ReadJsonString(obj, "detail") ?? "";
                string? related = ReadJsonString(obj, "relatedModId");

                var severity = ParseSeverity(ReadJsonString(obj, "severity"));
                var category = ParseCategory(ReadJsonString(obj, "category"));

                findings.Add(new ModCheckFinding(modId, severity, category, code, summary, detail, related));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Ignore non-JSON or malformed lines (including unpaired UTF-16 surrogates) emitted by the host.
            }
        }
        return findings;
    }

    private static bool HasCaseInsensitiveDuplicateProperties(JsonElement obj)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in obj.EnumerateObject())
        {
            if (!seen.Add(prop.Name))
                return true;
        }
        return false;
    }

    private static string? ReadJsonString(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
                return prop.Value.GetString();
        }
        return null;
    }

    private static ModCheckSeverity ParseSeverity(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "info" => ModCheckSeverity.Info,
            "warning" or "warn" => ModCheckSeverity.Warning,
            _ => ModCheckSeverity.Error,
        };

    private static ModCheckCategory ParseCategory(string? raw) =>
        Enum.TryParse<ModCheckCategory>(raw, ignoreCase: true, out var cat) && Enum.IsDefined(cat)
            ? cat
            : ModCheckCategory.ScriptHost;

    // -------------------------------------------------------------------------
    // Metadata indexing & caching helpers
    // -------------------------------------------------------------------------

    private static IReadOnlyList<string> GetServerHostSearchDirectories(string root) =>
    [
        Path.Combine(root, "src", "GameServer.Gateway", "bin", "Release", "net10.0"),
        Path.Combine(root, "src", "GameServer.Gateway", "bin", "Debug", "net10.0"),
        Path.Combine(root, "bin"),
        root,
    ];

    private static List<string> DiscoverServerHostDlls(string root)
    {
        var dlls = new List<string>();
        if (string.IsNullOrWhiteSpace(root)) return dlls;

        foreach (string dir in GetServerHostSearchDirectories(root))
        {
            if (!Directory.Exists(dir) || !ModCatalog.Physical(dir)) continue;
            string[] matches;
            try
            {
                matches = Directory.EnumerateFiles(dir, "GameServer.*.dll", SearchOption.TopDirectoryOnly)
                    .Where(ModCatalog.Physical)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (matches.Length > 0)
            {
                dlls.AddRange(matches);
                break;
            }
        }

        string coreModulesDir = Path.Combine(root, "Modules", "Core");
        if (Directory.Exists(coreModulesDir) && ModCatalog.Physical(coreModulesDir))
        {
            try
            {
                foreach (string moduleDir in Directory.EnumerateDirectories(coreModulesDir)
                    .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string binDir = Path.Combine(moduleDir, "bin");
                    if (!Directory.Exists(binDir) || !ModCatalog.Physical(binDir)) continue;
                    foreach (string dll in Directory.EnumerateFiles(binDir, "*.dll", SearchOption.TopDirectoryOnly)
                        .Where(ModCatalog.Physical)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    {
                        dlls.Add(dll);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return dlls;
    }

    private static SymbolIndex GetOrBuildHostIndex(IReadOnlyList<string> dllPaths)
    {
        if (dllPaths.Count == 0) return new SymbolIndex();

        var sb = new StringBuilder();
        foreach (string path in dllPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            AppendFileStamp(sb, "dll", path);
        string cacheKey = sb.ToString();

        if (HostIndexCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var index = new SymbolIndex();
        foreach (string path in dllPaths)
        {
            var symbols = GetOrReadAssemblySymbols(path);
            if (symbols is not null)
                index.Assemblies.TryAdd(symbols.Name, symbols);
        }

        if (HostIndexCache.Count >= MaxHostCacheEntries) HostIndexCache.Clear();
        HostIndexCache[cacheKey] = index;
        return index;
    }

    private static AssemblySymbols? GetOrReadAssemblySymbols(string dllPath)
    {
        string stamp = BuildFileStampKey(dllPath);
        if (AssemblyCache.TryGetValue(stamp, out var cached))
            return cached;

        var parsed = ReadAssemblySymbols(dllPath);
        if (AssemblyCache.Count >= MaxAssemblyCacheEntries) AssemblyCache.Clear();
        AssemblyCache[stamp] = parsed;
        return parsed;
    }

    private static AssemblySymbols? ReadAssemblySymbols(string dllPath)
    {
        try
        {
            var info = new FileInfo(dllPath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxAssemblyBytes) return null;

            using var stream = new FileStream(
                dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata) return null;

            var reader = peReader.GetMetadataReader();
            if (!reader.IsAssembly) return null;

            string asmName = reader.GetString(reader.GetAssemblyDefinition().Name);
            var symbols = new AssemblySymbols { Name = asmName };

            // Precompute full names and visibility for all type definitions so nested types resolve cleanly.
            var fullNames = new Dictionary<TypeDefinitionHandle, string>();
            var isPublic = new Dictionary<TypeDefinitionHandle, bool>();
            var visiting = new HashSet<TypeDefinitionHandle>();

            foreach (var handle in reader.TypeDefinitions)
            {
                ComputeTypeVisibilityAndName(reader, handle, fullNames, isPublic, visiting, depth: 0);
            }

            foreach (var handle in reader.TypeDefinitions)
            {
                if (!isPublic.GetValueOrDefault(handle)) continue;
                string fullName = fullNames[handle];
                var typeDef = reader.GetTypeDefinition(handle);

                var baseType = typeDef.BaseType.IsNil ? null : ResolveEntityTypeRef(reader, typeDef.BaseType, fullNames, depth: 0);
                var interfaces = new List<TypeRefKey>();
                foreach (var ifaceHandle in typeDef.GetInterfaceImplementations())
                {
                    var iface = reader.GetInterfaceImplementation(ifaceHandle);
                    if (ResolveEntityTypeRef(reader, iface.Interface, fullNames, depth: 0) is { } ifaceRef)
                        interfaces.Add(ifaceRef);
                }

                var typeSym = new TypeSymbols
                {
                    BaseType = baseType,
                    Interfaces = interfaces,
                };

                foreach (var methodHandle in typeDef.GetMethods())
                {
                    var methodDef = reader.GetMethodDefinition(methodHandle);
                    var access = methodDef.Attributes & MethodAttributes.MemberAccessMask;
                    if (access is not (MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem))
                        continue;

                    string name = reader.GetString(methodDef.Name);
                    bool isStatic = (methodDef.Attributes & MethodAttributes.Static) != 0;
                    var (paramCount, genericParamCount) = ReadMethodSignatureArity(reader, methodDef.Signature);
                    if (paramCount >= 0)
                        typeSym.Methods.Add(new MethodKey(name, paramCount, isStatic, genericParamCount));
                }

                foreach (var fieldHandle in typeDef.GetFields())
                {
                    var fieldDef = reader.GetFieldDefinition(fieldHandle);
                    var access = fieldDef.Attributes & FieldAttributes.FieldAccessMask;
                    if (access is not (FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem))
                        continue;

                    typeSym.Fields.Add(reader.GetString(fieldDef.Name));
                }

                symbols.Types[fullName] = typeSym;
            }

            // Record [TypeForwardedTo] entries (including nested forwarded types) so forwarded types resolve cleanly.
            foreach (var exportedHandle in reader.ExportedTypes)
            {
                var exported = reader.GetExportedType(exportedHandle);
                if (!exported.IsForwarder && exported.Implementation.Kind != HandleKind.ExportedType) continue;
                if (ResolveExportedTypeForwarder(reader, exportedHandle, depth: 0) is { } forwarded)
                    symbols.ForwardedTypes[forwarded.FullName] = forwarded.TargetAssembly;
            }

            return symbols;
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (string FullName, string TargetAssembly)? ResolveExportedTypeForwarder(
        MetadataReader reader,
        ExportedTypeHandle handle,
        int depth)
    {
        if (depth >= MaxMetadataRecursionDepth) return null;
        var exported = reader.GetExportedType(handle);
        string name = reader.GetString(exported.Name);

        if (exported.Implementation.Kind == HandleKind.AssemblyReference)
        {
            if (!exported.IsForwarder) return null;
            var targetAsmRef = reader.GetAssemblyReference((AssemblyReferenceHandle)exported.Implementation);
            string targetAsm = reader.GetString(targetAsmRef.Name);
            string ns = reader.GetString(exported.Namespace);
            string fullName = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            return (fullName, targetAsm);
        }

        if (exported.Implementation.Kind == HandleKind.ExportedType)
        {
            var enclosing = ResolveExportedTypeForwarder(
                reader, (ExportedTypeHandle)exported.Implementation, depth + 1);
            if (enclosing is null) return null;
            return (enclosing.Value.FullName + "+" + name, enclosing.Value.TargetAssembly);
        }

        return null;
    }

    private static (bool IsPublic, string FullName) ComputeTypeVisibilityAndName(
        MetadataReader reader,
        TypeDefinitionHandle handle,
        Dictionary<TypeDefinitionHandle, string> fullNames,
        Dictionary<TypeDefinitionHandle, bool> isPublic,
        HashSet<TypeDefinitionHandle> visiting,
        int depth)
    {
        if (fullNames.TryGetValue(handle, out string? existingName))
            return (isPublic[handle], existingName);

        if (depth >= MaxMetadataRecursionDepth || !visiting.Add(handle))
            return (false, "");

        try
        {
            var typeDef = reader.GetTypeDefinition(handle);
            string name = reader.GetString(typeDef.Name);
            var visibility = typeDef.Attributes & TypeAttributes.VisibilityMask;

            if (typeDef.IsNested)
            {
                var declaringHandle = typeDef.GetDeclaringType();
                var (declPublic, declName) = ComputeTypeVisibilityAndName(
                    reader, declaringHandle, fullNames, isPublic, visiting, depth + 1);
                if (declName.Length == 0)
                {
                    fullNames[handle] = name;
                    isPublic[handle] = false;
                    return (false, name);
                }
                string nestedFullName = declName + "+" + name;
                bool nestedPublic = declPublic && visibility is TypeAttributes.NestedPublic
                    or TypeAttributes.NestedFamily
                    or TypeAttributes.NestedFamORAssem;
                fullNames[handle] = nestedFullName;
                isPublic[handle] = nestedPublic;
                return (nestedPublic, nestedFullName);
            }

            string ns = reader.GetString(typeDef.Namespace);
            string fullName = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            bool pub = visibility == TypeAttributes.Public && name != "<Module>";
            fullNames[handle] = fullName;
            isPublic[handle] = pub;
            return (pub, fullName);
        }
        finally
        {
            visiting.Remove(handle);
        }
    }

    private static bool IsGatewayModCheckRunSignature(MetadataReader reader, BlobHandle signatureHandle)
    {
        try
        {
            var blob = reader.GetBlobReader(signatureHandle);
            var header = blob.ReadSignatureHeader();
            if (header.Kind != SignatureKind.Method
                || header.IsInstance
                || header.IsGeneric
                || header.CallingConvention != SignatureCallingConvention.Default)
            {
                return false;
            }

            if (blob.ReadCompressedInteger() != 1) return false;
            if (ReadSignatureTypeCodeSkippingModifiers(ref blob) != SignatureTypeCode.Int32) return false;
            if (ReadSignatureTypeCodeSkippingModifiers(ref blob) != SignatureTypeCode.SZArray) return false;
            if (ReadSignatureTypeCodeSkippingModifiers(ref blob) != SignatureTypeCode.String) return false;
            return blob.RemainingBytes == 0;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static SignatureTypeCode ReadSignatureTypeCodeSkippingModifiers(ref BlobReader blob)
    {
        var code = blob.ReadSignatureTypeCode();
        while (code is SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier)
        {
            _ = blob.ReadTypeHandle();
            code = blob.ReadSignatureTypeCode();
        }
        return code;
    }

    private static (int ParamCount, int GenericParamCount) ReadMethodSignatureArity(
        MetadataReader reader,
        BlobHandle signatureHandle)
    {
        try
        {
            var blob = reader.GetBlobReader(signatureHandle);
            var header = blob.ReadSignatureHeader();
            if (header.Kind != SignatureKind.Method) return (-1, 0);
            int genericParamCount = header.IsGeneric ? blob.ReadCompressedInteger() : 0;
            int paramCount = blob.ReadCompressedInteger();
            return (paramCount, genericParamCount);
        }
        catch (BadImageFormatException)
        {
            return (-1, 0);
        }
    }

    private static TypeRefKey? ResolveTypeReference(
        MetadataReader reader,
        TypeReferenceHandle handle,
        int depth = 0,
        HashSet<TypeReferenceHandle>? visiting = null)
    {
        if (depth >= MaxMetadataRecursionDepth) return null;
        if (visiting is not null && !visiting.Add(handle)) return null;

        try
        {
            var typeRef = reader.GetTypeReference(handle);
            string name = reader.GetString(typeRef.Name);
            string ns = reader.GetString(typeRef.Namespace);
            var scope = typeRef.ResolutionScope;

            if (scope.Kind == HandleKind.AssemblyReference)
            {
                string asmName = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
                string fullName = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
                return new TypeRefKey(asmName, fullName);
            }

            if (scope.Kind == HandleKind.TypeReference)
            {
                visiting ??= [handle];
                var enclosing = ResolveTypeReference(reader, (TypeReferenceHandle)scope, depth + 1, visiting);
                if (enclosing is null) return null;
                return new TypeRefKey(enclosing.Value.AssemblyName, enclosing.Value.FullName + "+" + name);
            }

            return null;
        }
        finally
        {
            visiting?.Remove(handle);
        }
    }

    private static TypeRefKey? ResolveMemberParent(MetadataReader reader, EntityHandle parentHandle)
    {
        if (parentHandle.Kind == HandleKind.TypeReference)
            return ResolveTypeReference(reader, (TypeReferenceHandle)parentHandle);

        if (parentHandle.Kind == HandleKind.TypeSpecification)
            return ResolveTypeSpecGenericDefinition(reader, (TypeSpecificationHandle)parentHandle, fullNames: null, depth: 0);

        return null;
    }

    private static TypeRefKey? ResolveEntityTypeRef(
        MetadataReader reader,
        EntityHandle handle,
        Dictionary<TypeDefinitionHandle, string>? fullNames,
        int depth)
    {
        if (depth >= MaxMetadataRecursionDepth) return null;

        if (handle.Kind == HandleKind.TypeReference)
            return ResolveTypeReference(reader, (TypeReferenceHandle)handle, depth + 1);

        if (handle.Kind == HandleKind.TypeDefinition)
        {
            var tdHandle = (TypeDefinitionHandle)handle;
            if (fullNames is not null && fullNames.TryGetValue(tdHandle, out string? localName))
                return new TypeRefKey(null, localName);
            var td = reader.GetTypeDefinition(tdHandle);
            string ns = reader.GetString(td.Namespace);
            string name = reader.GetString(td.Name);
            return new TypeRefKey(null, string.IsNullOrEmpty(ns) ? name : ns + "." + name);
        }

        if (handle.Kind == HandleKind.TypeSpecification)
            return ResolveTypeSpecGenericDefinition(reader, (TypeSpecificationHandle)handle, fullNames, depth + 1);

        return null;
    }

    private static TypeRefKey? ResolveTypeSpecGenericDefinition(
        MetadataReader reader,
        TypeSpecificationHandle specHandle,
        Dictionary<TypeDefinitionHandle, string>? fullNames,
        int depth)
    {
        if (depth >= MaxMetadataRecursionDepth) return null;

        try
        {
            var spec = reader.GetTypeSpecification(specHandle);
            var blob = reader.GetBlobReader(spec.Signature);
            var code = blob.ReadSignatureTypeCode();
            if (code != SignatureTypeCode.GenericTypeInstance) return null;

            // GenericTypeInstance is followed by Class (0x12) or ValueType (0x11), then a TypeDefOrRefOrSpec handle.
            byte kindByte = blob.ReadByte();
            if (kindByte is not (0x11 or 0x12)) return null;

            var genericDefHandle = blob.ReadTypeHandle();
            return ResolveEntityTypeRef(reader, genericDefHandle, fullNames, depth + 1);
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Client mod discovery & formatting helpers
    // -------------------------------------------------------------------------

    private static Dictionary<string, string> EnumerateClientModDirsById(string clientModsRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(clientModsRoot) || !ModCatalog.Physical(clientModsRoot))
            return map;

        try
        {
            foreach (string dir in Directory.GetDirectories(clientModsRoot))
            {
                string folder = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(folder) || folder.StartsWith('.') || !ModCatalog.ValidId(folder))
                    continue;
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                if (ModCatalog.Physical(dir))
                    map.TryAdd(folder, folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return map;
    }

    private static List<(string ModId, string FolderName)> CollectEnabledClientModDirs(
        string root,
        IReadOnlyList<ModEntry> mods)
    {
        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(root);
        var actualDirs = EnumerateClientModDirsById(clientModsRoot);
        var byId = new Dictionary<string, (string ModId, string FolderName)>(StringComparer.OrdinalIgnoreCase);

        void AddEnabled(string id)
        {
            if (!ModCatalog.ValidId(id)) return;
            string folderName = actualDirs.TryGetValue(id, out string? actual) ? actual : id;
            byId.TryAdd(id, (id, folderName));
        }

        var knownServerIds = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in mods)
        {
            knownServerIds[entry.Id] = entry.Enabled;
            if (entry.Enabled) AddEnabled(entry.Id);
        }

        var ledger = WaypointModInstaller.ReadLedger(root);
        foreach (var standalone in NativeModsClientStore.StandaloneClientMods(root, ledger))
        {
            if (!knownServerIds.TryGetValue(standalone.Id, out bool serverEnabled) || serverEnabled)
                AddEnabled(standalone.Id);
        }

        // Also include enabled mods in Client/Mods/<id> that aren't in the server mods list or ledger.
        if (actualDirs.Count > 0)
        {
            var states = NativeModsClientStore.ReadClientModStates(root);
            foreach (string folder in actualDirs.Values)
            {
                if (knownServerIds.TryGetValue(folder, out bool serverEnabled))
                {
                    if (serverEnabled) AddEnabled(folder);
                    continue;
                }
                string dir = Path.Combine(clientModsRoot, folder);
                if (Directory.Exists(Path.Combine(dir, "files.off")) && !Directory.Exists(Path.Combine(dir, "files")))
                    continue;
                if (states.GetValueOrDefault(folder, true))
                    AddEnabled(folder);
            }
        }

        return byId.Values.OrderBy(x => x.ModId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<DualModManifest> CollectEnabledClientManifests(string root, IReadOnlyList<ModEntry> mods)
    {
        var byId = new Dictionary<string, DualModManifest>(StringComparer.OrdinalIgnoreCase);
        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(root);
        var actualDirs = EnumerateClientModDirsById(clientModsRoot);

        foreach (var entry in mods.Where(m => m.Enabled).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            string? manifestPath = null;
            if (ModCatalog.ValidId(entry.Id))
            {
                string folderName = actualDirs.TryGetValue(entry.Id, out string? actual) ? actual : entry.Id;
                string clientManifest = Path.Combine(clientModsRoot, folderName, "mod.json");
                if (File.Exists(clientManifest) && ModCatalog.Physical(clientManifest))
                    manifestPath = clientManifest;
            }
            if (manifestPath is null && !string.IsNullOrWhiteSpace(entry.Folder))
            {
                string serverManifest = Path.Combine(entry.Folder, "mod.json");
                if (File.Exists(serverManifest) && ModCatalog.Physical(serverManifest))
                    manifestPath = serverManifest;
            }

            if (manifestPath is null) continue;
            try
            {
                var manifest = DualModManifest.LoadFromFile(manifestPath);
                if (manifest.NativeClient is not null)
                    byId[manifest.Id] = manifest;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
        }

        var ledger = WaypointModInstaller.ReadLedger(root);
        foreach (var standalone in NativeModsClientStore.StandaloneClientMods(root, ledger))
            byId.TryAdd(standalone.Id, standalone);

        return byId.Values.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? ReadInstalledExtenderVersion(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        if (!NativeModsExtender.IsInstalledOnDisk(root)) return null;
        return WaypointExtenderManager.ReadState(root)?.ExtenderVersion;
    }

    private static string OrderedPairKey(string a, string b) =>
        string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0 ? $"{a}|{b}" : $"{b}|{a}";

    private static string FormatFileConflictKey(string virtualPath, string modA, string modB) =>
        $"{DualModPackageValidator.NormalizeVirtualPath(virtualPath)}|{OrderedPairKey(modA, modB)}";

    private static void AppendFileStamp(StringBuilder sb, string tag, string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
                sb.Append(tag).Append('=').Append(info.FullName).Append('|').Append(info.Length)
                  .Append('|').Append(info.LastWriteTimeUtc.Ticks).AppendLine();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string BuildFileStampKey(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }
}
