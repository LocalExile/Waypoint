using System.Collections.Concurrent;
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

    public string FormatDetails()
    {
        if (Findings.Count == 0) return FormatSummary();
        var sb = new StringBuilder();
        sb.AppendLine(FormatSummary());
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
    private const int MaxDryRunCacheEntries = 32;
    private const int MaxDryRunOutputBytes = 256 * 1024;
    private const int MaxDryRunOutputLines = 1024;
    private static readonly TimeSpan DryRunTimeout = TimeSpan.FromSeconds(15);

    private static readonly ConcurrentDictionary<string, SymbolIndex> HostIndexCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, AssemblySymbols?> AssemblyCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> DryRunProbeCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, IReadOnlyList<ModCheckFinding>> DryRunResultCache =
        new(StringComparer.Ordinal);

    private static readonly HashSet<string> TrivialExternalBases = new(StringComparer.Ordinal)
    {
        "System.Object",
        "System.ValueType",
        "System.Enum",
        "System.Attribute",
        "System.EventArgs",
    };

    private static readonly HashSet<MethodKey> ObjectMethods =
    [
        new("ToString", 0, false),
        new("Equals", 1, false),
        new("Equals", 2, true),
        new("ReferenceEquals", 2, true),
        new("GetHashCode", 0, false),
        new("GetType", 0, false),
        new("Finalize", 0, false),
        new("MemberwiseClone", 0, false),
    ];

    private static readonly HashSet<MethodKey> EnumMethods =
    [
        new("CompareTo", 1, false),
        new("HasFlag", 1, false),
        new("GetTypeCode", 0, false),
        new("ToString", 0, false),
        new("ToString", 1, false),
        new("ToString", 2, false),
    ];

    private static readonly HashSet<string> DelegateMemberNames = new(StringComparer.Ordinal)
    {
        "Invoke", "BeginInvoke", "EndInvoke", "Combine", "Remove",
        "GetInvocationList", "DynamicInvoke", "get_Target", "get_Method",
    };

    private readonly record struct MethodKey(string Name, int ParamCount, bool IsStatic);
    private readonly record struct TypeRefKey(string? AssemblyName, string FullName);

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

        public bool TryResolveType(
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
                if (!visited.Add(currentAsm)) return false;
                if (!Assemblies.TryGetValue(currentAsm, out var asm)) return false;
                if (asm.Types.TryGetValue(fullName, out type))
                {
                    resolvedAssembly = asm.Name;
                    return true;
                }
                if (asm.ForwardedTypes.TryGetValue(fullName, out string? targetAsm))
                {
                    currentAsm = targetAsm;
                    continue;
                }
                return false;
            }
            return false;
        }

        public bool HasMethod(string assemblyName, string typeFullName, MethodKey method)
        {
            if (!TryResolveType(assemblyName, typeFullName, out var type, out string resolvedAsm) || type is null)
                return false;

            if (type.Methods.Contains(method)) return true;

            // Constructors are never inherited.
            if (method.Name is ".ctor" or ".cctor") return false;

            return HasMemberInHierarchy(resolvedAsm, type, method, fieldName: null);
        }

        public bool HasField(string assemblyName, string typeFullName, string fieldName)
        {
            if (!TryResolveType(assemblyName, typeFullName, out var type, out string resolvedAsm) || type is null)
                return false;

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

                if (TryResolveType(targetAsm, target.FullName, out var resolved, out string nextAsm)
                    && resolved is not null)
                {
                    if (method is { } m && resolved.Methods.Contains(m)) return true;
                    if (fieldName is not null && resolved.Fields.Contains(fieldName)) return true;

                    if (resolved.BaseType is { } nextBase) Enqueue(nextAsm, nextBase);
                    foreach (var nextIface in resolved.Interfaces) Enqueue(nextAsm, nextIface);
                    continue;
                }

                // Target lives in an external (non-indexed) assembly such as System.Runtime or a NuGet package.
                if (IsExternalMemberPlausible(target.FullName, method, fieldName))
                    return true;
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
        RunSdkAndClientVersionChecks(fullRoot, mods, modFolder, installedClientVersion, installedExtenderVersion, findings);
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
        if (DryRunProbeCache.Count >= MaxHostCacheEntries) DryRunProbeCache.Clear();
        DryRunProbeCache[stamp] = supported;
        return supported;
    }

    /// <summary>
    /// Runs optional Tier 2 Gateway dry-run (<c>GameServer.Gateway check-mods</c>) when supported and enabled
    /// <c>.cs</c> script mods are present, merging findings into <paramref name="baseReport"/>.
    /// </summary>
    public static async Task<ModLoadoutCheckReport> RunGatewayDryRunAsync(
        string root,
        ModLoadoutCheckReport baseReport,
        IReadOnlyList<ModEntry> mods,
        string? modFolder = null,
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

        string scriptInputsHash = ComputeScriptInputsHash(gatewayDll, enabledScripts, modFolder);
        if (!DryRunResultCache.TryGetValue(scriptInputsHash, out var dryRunFindings))
        {
            dryRunFindings = await ExecuteGatewayDryRunAsync(fullRoot, gatewayDll, modFolder, cancellationToken)
                .ConfigureAwait(false);
            if (DryRunResultCache.Count >= MaxDryRunCacheEntries) DryRunResultCache.Clear();
            DryRunResultCache[scriptInputsHash] = dryRunFindings;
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
            string dllPath = Path.Combine(entry.Folder, entry.AssemblyFile!);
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
            string dllPath = Path.Combine(entry.Folder, entry.AssemblyFile!);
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

        var enabledClientModIds = CollectEnabledClientModIds(root, mods);
        foreach (string modId in enabledClientModIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string modClientDir = Path.Combine(clientModsRoot, modId);
            if (!Directory.Exists(modClientDir) || !ModCatalog.Physical(modClientDir)) continue;

            IEnumerable<string> dlls;
            try
            {
                dlls = Directory.EnumerateFiles(modClientDir, "*.dll", SearchOption.TopDirectoryOnly)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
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
                    findings: findings);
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
        List<ModCheckFinding> findings)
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

                if (!index.TryResolveType(targetAsm, tr.FullName, out _, out _))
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
                if (!index.TryResolveType(targetAsm, pr.FullName, out _, out _))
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
                    if (header.IsGeneric)
                        sigBlob.ReadCompressedInteger();
                    int paramCount = sigBlob.ReadCompressedInteger();

                    var methodKey = new MethodKey(memberName, paramCount, isStatic);
                    if (!index.HasMethod(targetAsm, pr.FullName, methodKey))
                    {
                        string kind = isStatic ? "static" : "instance";
                        string dedupKey = $"M:{typeKey}::{memberName}/{paramCount}/{kind}";
                        if (reportedMissingMembers.Add(dedupKey))
                        {
                            findings.Add(new ModCheckFinding(
                                modId, ModCheckSeverity.Error, category, missingMemberCode,
                                $"Missing {kind} method '{pr.FullName}.{memberName}' ({paramCount} params) in '{targetAsm}'.",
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
        foreach (string modId in CollectEnabledClientModIds(root, mods))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string filesDir = Path.Combine(clientModsRoot, modId, "files");
            if (!Directory.Exists(filesDir) || !ModCatalog.Physical(filesDir)) continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(filesDir, "*", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ModCatalog.Physical(file)) continue;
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

    // -------------------------------------------------------------------------
    // Check 4: LECE SDK & Client Version Compatibility
    // -------------------------------------------------------------------------

    private static void RunSdkAndClientVersionChecks(
        string root,
        IReadOnlyList<ModEntry> mods,
        string? modFolder,
        string? installedClientVersion,
        string? installedExtenderVersion,
        List<ModCheckFinding> findings)
    {
        // 4a. LECE SDK version & cache bridge checks
        var reqById = new Dictionary<string, ModSdkRequirement>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(root))
        {
            foreach (var req in NativeModsSdkCompatibility.CollectEnabledRequirements(root, modFolder: modFolder))
                reqById[req.ModId] = req;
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
                        "Install LECE in Settings."));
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
                        "Update LECE in Settings."));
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
                foreach (var methodHandle in typeDef.GetMethods())
                {
                    var methodDef = reader.GetMethodDefinition(methodHandle);
                    if (reader.StringComparer.Equals(methodDef.Name, "Run"))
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
        string gatewayDll,
        IReadOnlyList<ModEntry> enabledScripts,
        string? modFolder)
    {
        var sb = new StringBuilder();
        AppendFileStamp(sb, "gateway", gatewayDll);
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
            psi.ArgumentList.Add("--mods-dir");
            psi.ArgumentList.Add(modFolder);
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
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            if (cancellationToken.IsCancellationRequested) throw;

            return [new ModCheckFinding(
                "script-host", ModCheckSeverity.Warning, ModCheckCategory.ScriptHost,
                "SCRIPT_HOST_TIMEOUT",
                $"Gateway script dry-run timed out after {(int)DryRunTimeout.TotalSeconds}s.")];
        }

        var stdoutLines = await stdoutTask.ConfigureAwait(false);
        var stderrLines = await stderrTask.ConfigureAwait(false);

        var parsed = ParseDryRunNdjson(stdoutLines);
        if (parsed.Count == 0 && process.ExitCode != 0)
        {
            string errDetail = stderrLines.Count > 0 ? string.Join('\n', stderrLines.Take(10)) : $"Exit code {process.ExitCode}";
            parsed.Add(new ModCheckFinding(
                "script-host", ModCheckSeverity.Warning, ModCheckCategory.ScriptHost,
                "SCRIPT_HOST_ERROR", "Gateway script dry-run exited with an error.", errDetail));
        }

        return parsed;
    }

    private static async Task<List<string>> ReadBoundedLinesAsync(StreamReader reader, CancellationToken ct)
    {
        var lines = new List<string>();
        int totalBytes = 0;
        try
        {
            while (lines.Count < MaxDryRunOutputLines && totalBytes < MaxDryRunOutputBytes)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                totalBytes += Encoding.UTF8.GetByteCount(line) + 1;
                lines.Add(line);
            }
        }
        catch (OperationCanceledException) { }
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
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                var obj = doc.RootElement;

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
            catch (JsonException)
            {
                // Ignore non-JSON log lines emitted by the Gateway host.
            }
        }
        return findings;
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
        Enum.TryParse<ModCheckCategory>(raw, ignoreCase: true, out var cat)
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

            foreach (var handle in reader.TypeDefinitions)
            {
                ComputeTypeVisibilityAndName(reader, handle, fullNames, isPublic);
            }

            foreach (var handle in reader.TypeDefinitions)
            {
                if (!isPublic.GetValueOrDefault(handle)) continue;
                string fullName = fullNames[handle];
                var typeDef = reader.GetTypeDefinition(handle);

                var baseType = typeDef.BaseType.IsNil ? null : ResolveEntityTypeRef(reader, typeDef.BaseType, fullNames);
                var interfaces = new List<TypeRefKey>();
                foreach (var ifaceHandle in typeDef.GetInterfaceImplementations())
                {
                    var iface = reader.GetInterfaceImplementation(ifaceHandle);
                    if (ResolveEntityTypeRef(reader, iface.Interface, fullNames) is { } ifaceRef)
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
                    int paramCount = ReadMethodParamCount(reader, methodDef.Signature);
                    if (paramCount >= 0)
                        typeSym.Methods.Add(new MethodKey(name, paramCount, isStatic));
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

            // Record [TypeForwardedTo] entries so forwarded types resolve to their target assembly.
            foreach (var exportedHandle in reader.ExportedTypes)
            {
                var exported = reader.GetExportedType(exportedHandle);
                if (!exported.IsForwarder) continue;
                if (exported.Implementation.Kind != HandleKind.AssemblyReference) continue;

                var targetAsmRef = reader.GetAssemblyReference((AssemblyReferenceHandle)exported.Implementation);
                string targetAsm = reader.GetString(targetAsmRef.Name);
                string ns = reader.GetString(exported.Namespace);
                string name = reader.GetString(exported.Name);
                string fullName = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
                symbols.ForwardedTypes[fullName] = targetAsm;
            }

            return symbols;
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (bool IsPublic, string FullName) ComputeTypeVisibilityAndName(
        MetadataReader reader,
        TypeDefinitionHandle handle,
        Dictionary<TypeDefinitionHandle, string> fullNames,
        Dictionary<TypeDefinitionHandle, bool> isPublic)
    {
        if (fullNames.TryGetValue(handle, out string? existingName))
            return (isPublic[handle], existingName);

        var typeDef = reader.GetTypeDefinition(handle);
        string name = reader.GetString(typeDef.Name);
        var visibility = typeDef.Attributes & TypeAttributes.VisibilityMask;

        if (typeDef.IsNested)
        {
            var declaringHandle = typeDef.GetDeclaringType();
            var (declPublic, declName) = ComputeTypeVisibilityAndName(reader, declaringHandle, fullNames, isPublic);
            string nestedFullName = declName + "+" + name;
            bool nestedPublic = declPublic && visibility == TypeAttributes.NestedPublic;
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

    private static int ReadMethodParamCount(MetadataReader reader, BlobHandle signatureHandle)
    {
        try
        {
            var blob = reader.GetBlobReader(signatureHandle);
            var header = blob.ReadSignatureHeader();
            if (header.Kind != SignatureKind.Method) return -1;
            if (header.IsGeneric) blob.ReadCompressedInteger();
            return blob.ReadCompressedInteger();
        }
        catch (BadImageFormatException)
        {
            return -1;
        }
    }

    private static TypeRefKey? ResolveTypeReference(MetadataReader reader, TypeReferenceHandle handle)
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
            var enclosing = ResolveTypeReference(reader, (TypeReferenceHandle)scope);
            if (enclosing is null) return null;
            return new TypeRefKey(enclosing.Value.AssemblyName, enclosing.Value.FullName + "+" + name);
        }

        return null;
    }

    private static TypeRefKey? ResolveMemberParent(MetadataReader reader, EntityHandle parentHandle)
    {
        if (parentHandle.Kind == HandleKind.TypeReference)
            return ResolveTypeReference(reader, (TypeReferenceHandle)parentHandle);

        if (parentHandle.Kind == HandleKind.TypeSpecification)
            return ResolveTypeSpecGenericDefinition(reader, (TypeSpecificationHandle)parentHandle, fullNames: null);

        return null;
    }

    private static TypeRefKey? ResolveEntityTypeRef(
        MetadataReader reader,
        EntityHandle handle,
        Dictionary<TypeDefinitionHandle, string>? fullNames)
    {
        if (handle.Kind == HandleKind.TypeReference)
            return ResolveTypeReference(reader, (TypeReferenceHandle)handle);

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
            return ResolveTypeSpecGenericDefinition(reader, (TypeSpecificationHandle)handle, fullNames);

        return null;
    }

    private static TypeRefKey? ResolveTypeSpecGenericDefinition(
        MetadataReader reader,
        TypeSpecificationHandle specHandle,
        Dictionary<TypeDefinitionHandle, string>? fullNames)
    {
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
            return ResolveEntityTypeRef(reader, genericDefHandle, fullNames);
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Client mod discovery & formatting helpers
    // -------------------------------------------------------------------------

    private static List<string> CollectEnabledClientModIds(string root, IReadOnlyList<ModEntry> mods)
    {
        var ids = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownServerIds = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in mods)
        {
            knownServerIds[entry.Id] = entry.Enabled;
            if (entry.Enabled) ids.Add(entry.Id);
        }

        var ledger = WaypointModInstaller.ReadLedger(root);
        foreach (var standalone in NativeModsClientStore.StandaloneClientMods(root, ledger))
        {
            if (!knownServerIds.TryGetValue(standalone.Id, out bool serverEnabled) || serverEnabled)
                ids.Add(standalone.Id);
        }

        // Also include enabled mods in Client/Mods/<id> that aren't in the server mods list or ledger.
        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(root);
        if (Directory.Exists(clientModsRoot) && ModCatalog.Physical(clientModsRoot))
        {
            var states = NativeModsClientStore.ReadClientModStates(root);
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(clientModsRoot))
                {
                    string folder = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(folder) || folder.StartsWith('.')) continue;
                    if (knownServerIds.TryGetValue(folder, out bool serverEnabled))
                    {
                        if (serverEnabled) ids.Add(folder);
                        continue;
                    }
                    if (Directory.Exists(Path.Combine(dir, "files.off")) && !Directory.Exists(Path.Combine(dir, "files")))
                        continue;
                    if (states.GetValueOrDefault(folder, true))
                        ids.Add(folder);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return [.. ids];
    }

    private static List<DualModManifest> CollectEnabledClientManifests(string root, IReadOnlyList<ModEntry> mods)
    {
        var byId = new Dictionary<string, DualModManifest>(StringComparer.OrdinalIgnoreCase);
        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(root);

        foreach (var entry in mods.Where(m => m.Enabled).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            string? manifestPath = null;
            string clientManifest = Path.Combine(clientModsRoot, entry.Id, "mod.json");
            if (File.Exists(clientManifest) && ModCatalog.Physical(clientManifest))
                manifestPath = clientManifest;
            else if (!string.IsNullOrWhiteSpace(entry.Folder))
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
