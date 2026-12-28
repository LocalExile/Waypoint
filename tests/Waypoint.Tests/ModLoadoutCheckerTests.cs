using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;

namespace Waypoint.Tests;

public sealed class ModLoadoutCheckerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "waypoint-loadout-check-" + Guid.NewGuid().ToString("N"));

    public ModLoadoutCheckerTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    private static ModEntry MakeMod(
        string id,
        bool enabled = true,
        string version = "1.0.0",
        string folder = "",
        string? assemblyFile = null,
        string fingerprint = "fp",
        bool isScript = false,
        string[]? depends = null,
        IReadOnlyDictionary<string, string>? dependencyVersions = null,
        IReadOnlyList<ModRelation>? incompatibleWith = null,
        IReadOnlyList<ModRelation>? overlapsWith = null,
        IReadOnlyList<string>? clientVersions = null,
        NativeClientSummary? nativeClient = null) =>
        new(
            Id: id,
            Version: version,
            Kind: isScript ? "script" : "feature",
            Depends: depends ?? [],
            Enabled: enabled,
            Status: "Not checked",
            Detail: "",
            Folder: folder,
            Project: "",
            Fingerprint: fingerprint,
            Name: id,
            IsScript: isScript,
            ClientVersions: clientVersions)
        {
            AssemblyFile = assemblyFile,
            DependencyVersions = dependencyVersions ?? ModRelationParser.EmptyVersions,
            IncompatibleWith = incompatibleWith ?? [],
            OverlapsWith = overlapsWith ?? [],
            NativeClient = nativeClient,
        };

    private string CreateModDir(string id)
    {
        string dir = Path.Combine(_root, "Mods", "Binaries", id);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string CreateHostBinDir()
    {
        string dir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(dir);
        return dir;
    }

    // -------------------------------------------------------------------------
    // Check 1: Static Server ABI
    // -------------------------------------------------------------------------

    [Fact]
    public void ServerAbi_clean_match_with_type_method_field_inherited_and_generic_has_zero_errors()
    {
        string hostBin = CreateHostBinDir();
        string hostDll = Path.Combine(hostBin, "GameServer.Core.dll");
        string modDir = CreateModDir("clean-mod");
        string modDll = Path.Combine(modDir, "clean-mod.dll");

        // Build host assembly with BaseService, DerivedService : BaseService, and GenericRepo<T>.
        var hostAb = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Core"), typeof(object).Assembly);
        var hostMod = hostAb.DefineDynamicModule("GameServer.Core");

        var baseType = hostMod.DefineType("GameServer.Core.BaseService", TypeAttributes.Public | TypeAttributes.Class);
        var baseCtor = baseType.DefineDefaultConstructor(MethodAttributes.Public);
        var baseMethod = baseType.DefineMethod(
            "Ping", MethodAttributes.Public, typeof(int), [typeof(string)]);
        baseMethod.GetILGenerator().Emit(OpCodes.Ldc_I4_1);
        baseMethod.GetILGenerator().Emit(OpCodes.Ret);
        var baseField = baseType.DefineField("SharedTag", typeof(string), FieldAttributes.Public);
        baseType.CreateType();

        var derivedType = hostMod.DefineType(
            "GameServer.Core.DerivedService", TypeAttributes.Public | TypeAttributes.Class, baseType);
        var derivedCtor = derivedType.DefineDefaultConstructor(MethodAttributes.Public);
        var derivedMethod = derivedType.DefineMethod(
            "Execute", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(int), typeof(int)]);
        derivedMethod.GetILGenerator().Emit(OpCodes.Ret);
        derivedType.CreateType();

        var genericType = hostMod.DefineType("GameServer.Core.GenericRepo`1", TypeAttributes.Public | TypeAttributes.Class);
        var tParam = genericType.DefineGenericParameters("T")[0];
        var genericCtor = genericType.DefineDefaultConstructor(MethodAttributes.Public);
        var genericAdd = genericType.DefineMethod("Add", MethodAttributes.Public, typeof(void), [tParam]);
        genericAdd.GetILGenerator().Emit(OpCodes.Ret);
        genericType.CreateType();

        hostAb.Save(hostDll);

        // Build mod assembly referencing DerivedService, inherited Ping(string), inherited SharedTag,
        // static Execute(int, int), and GenericRepo<string>.Add(string).
        var modAb = new PersistedAssemblyBuilder(new AssemblyName("clean-mod"), typeof(object).Assembly);
        var modModule = modAb.DefineDynamicModule("clean-mod");
        var modType = modModule.DefineType("CleanMod.Entry", TypeAttributes.Public | TypeAttributes.Class);
        var run = modType.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        var il = run.GetILGenerator();

        // new DerivedService().Ping("hi")
        il.Emit(OpCodes.Newobj, derivedCtor);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldstr, "hi");
        il.Emit(OpCodes.Callvirt, baseMethod);
        il.Emit(OpCodes.Pop);

        // read inherited field SharedTag
        il.Emit(OpCodes.Ldfld, baseField);
        il.Emit(OpCodes.Pop);

        // DerivedService.Execute(1, 2)
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Call, derivedMethod);

        // new GenericRepo<string>().Add("x")
        var constructedRepo = genericType.MakeGenericType(typeof(string));
        var constructedCtor = TypeBuilder.GetConstructor(constructedRepo, genericCtor);
        var constructedAdd = TypeBuilder.GetMethod(constructedRepo, genericAdd);
        il.Emit(OpCodes.Newobj, constructedCtor);
        il.Emit(OpCodes.Ldstr, "x");
        il.Emit(OpCodes.Callvirt, constructedAdd);

        il.Emit(OpCodes.Ret);
        modType.CreateType();
        modAb.Save(modDll);

        var mod = MakeMod("clean-mod", folder: modDir, assemblyFile: "clean-mod.dll");
        var report = ModLoadoutChecker.Check(_root, [mod]);

        Assert.True(report.IsClean, report.FormatDetails());
        Assert.Equal(0, report.ErrorCount);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public void ServerAbi_cross_mod_and_nested_public_type_references_resolve_cleanly()
    {
        string libDir = CreateModDir("lib-mod");
        string libDll = Path.Combine(libDir, "lib-mod.dll");
        string consumerDir = CreateModDir("consumer-mod");
        string consumerDll = Path.Combine(consumerDir, "consumer-mod.dll");

        var libAb = new PersistedAssemblyBuilder(new AssemblyName("lib-mod"), typeof(object).Assembly);
        var libMod = libAb.DefineDynamicModule("lib-mod");
        var outer = libMod.DefineType("LibMod.Outer", TypeAttributes.Public | TypeAttributes.Class);
        var inner = outer.DefineNestedType("Inner", TypeAttributes.NestedPublic | TypeAttributes.Class);
        var innerCtor = inner.DefineDefaultConstructor(MethodAttributes.Public);
        var innerRun = inner.DefineMethod("Hello", MethodAttributes.Public, typeof(void), Type.EmptyTypes);
        innerRun.GetILGenerator().Emit(OpCodes.Ret);
        inner.CreateType();
        outer.CreateType();
        libAb.Save(libDll);

        var consumerAb = new PersistedAssemblyBuilder(new AssemblyName("consumer-mod"), typeof(object).Assembly);
        var consumerMod = consumerAb.DefineDynamicModule("consumer-mod");
        var entry = consumerMod.DefineType("Consumer.Entry", TypeAttributes.Public | TypeAttributes.Class);
        var run = entry.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        var il = run.GetILGenerator();
        il.Emit(OpCodes.Newobj, innerCtor);
        il.Emit(OpCodes.Callvirt, innerRun);
        il.Emit(OpCodes.Ret);
        entry.CreateType();
        consumerAb.Save(consumerDll);

        var lib = MakeMod("lib-mod", folder: libDir, assemblyFile: "lib-mod.dll");
        var consumer = MakeMod("consumer-mod", folder: consumerDir, assemblyFile: "consumer-mod.dll", depends: ["lib-mod"]);
        var report = ModLoadoutChecker.Check(_root, [lib, consumer]);

        Assert.True(report.IsClean, report.FormatDetails());
    }

    [Fact]
    public void ServerAbi_missing_referenced_type_reports_ABI_MISSING_TYPE()
    {
        string hostBin = CreateHostBinDir();
        string hostDll = Path.Combine(hostBin, "GameServer.Core.dll");
        string modDir = CreateModDir("missing-type-mod");
        string modDll = Path.Combine(modDir, "missing-type-mod.dll");

        // Compile mod against v1 host that has RemovedType.
        var hostV1 = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Core"), typeof(object).Assembly);
        var hostV1Mod = hostV1.DefineDynamicModule("GameServer.Core");
        var removedType = hostV1Mod.DefineType("GameServer.Core.RemovedType", TypeAttributes.Public | TypeAttributes.Class);
        var removedCtor = removedType.DefineDefaultConstructor(MethodAttributes.Public);
        removedType.CreateType();

        var modAb = new PersistedAssemblyBuilder(new AssemblyName("missing-type-mod"), typeof(object).Assembly);
        var modModule = modAb.DefineDynamicModule("missing-type-mod");
        var modType = modModule.DefineType("Mod.Entry", TypeAttributes.Public | TypeAttributes.Class);
        var run = modType.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        var il = run.GetILGenerator();
        il.Emit(OpCodes.Newobj, removedCtor);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
        modType.CreateType();
        modAb.Save(modDll);

        // Save v2 host on disk WITHOUT RemovedType.
        var hostV2 = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Core"), typeof(object).Assembly);
        var hostV2Mod = hostV2.DefineDynamicModule("GameServer.Core");
        var otherType = hostV2Mod.DefineType("GameServer.Core.OtherType", TypeAttributes.Public | TypeAttributes.Class);
        otherType.CreateType();
        hostV2.Save(hostDll);

        var mod = MakeMod("missing-type-mod", folder: modDir, assemblyFile: "missing-type-mod.dll");
        var report = ModLoadoutChecker.Check(_root, [mod]);

        var finding = Assert.Single(report.Findings);
        Assert.Equal("ABI_MISSING_TYPE", finding.Code);
        Assert.Equal(ModCheckSeverity.Error, finding.Severity);
        Assert.Equal(ModCheckCategory.ServerAbi, finding.Category);
        Assert.Contains("RemovedType", finding.Summary);
    }

    [Fact]
    public void ServerAbi_missing_method_or_wrong_arity_reports_ABI_MISSING_MEMBER()
    {
        string hostBin = CreateHostBinDir();
        string hostDll = Path.Combine(hostBin, "GameServer.Core.dll");
        string modDir = CreateModDir("wrong-arity-mod");
        string modDll = Path.Combine(modDir, "wrong-arity-mod.dll");

        // Compile mod against v1 host with Compute(int) and RemovedMethod().
        var hostV1 = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Core"), typeof(object).Assembly);
        var hostV1Mod = hostV1.DefineDynamicModule("GameServer.Core");
        var svcV1 = hostV1Mod.DefineType("GameServer.Core.CombatMath", TypeAttributes.Public | TypeAttributes.Class);
        var computeV1 = svcV1.DefineMethod(
            "Compute", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(int)]);
        computeV1.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        computeV1.GetILGenerator().Emit(OpCodes.Ret);
        var goneV1 = svcV1.DefineMethod(
            "RemovedMethod", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        goneV1.GetILGenerator().Emit(OpCodes.Ret);
        svcV1.CreateType();

        var modAb = new PersistedAssemblyBuilder(new AssemblyName("wrong-arity-mod"), typeof(object).Assembly);
        var modModule = modAb.DefineDynamicModule("wrong-arity-mod");
        var modType = modModule.DefineType("Mod.Caller", TypeAttributes.Public | TypeAttributes.Class);
        var run = modType.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        var il = run.GetILGenerator();
        il.Emit(OpCodes.Ldc_I4_5);
        il.Emit(OpCodes.Call, computeV1);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Call, goneV1);
        il.Emit(OpCodes.Ret);
        modType.CreateType();
        modAb.Save(modDll);

        // Save v2 host on disk where Compute now takes (int, int) and RemovedMethod is gone.
        var hostV2 = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Core"), typeof(object).Assembly);
        var hostV2Mod = hostV2.DefineDynamicModule("GameServer.Core");
        var svcV2 = hostV2Mod.DefineType("GameServer.Core.CombatMath", TypeAttributes.Public | TypeAttributes.Class);
        var computeV2 = svcV2.DefineMethod(
            "Compute", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(int), typeof(int)]);
        computeV2.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        computeV2.GetILGenerator().Emit(OpCodes.Ret);
        svcV2.CreateType();
        hostV2.Save(hostDll);

        var mod = MakeMod("wrong-arity-mod", folder: modDir, assemblyFile: "wrong-arity-mod.dll");
        var report = ModLoadoutChecker.Check(_root, [mod]);

        Assert.Equal(2, report.Findings.Count);
        Assert.All(report.Findings, f =>
        {
            Assert.Equal("ABI_MISSING_MEMBER", f.Code);
            Assert.Equal(ModCheckSeverity.Error, f.Severity);
            Assert.Equal(ModCheckCategory.ServerAbi, f.Category);
        });
        Assert.Contains(report.Findings, f => f.Summary.Contains("Compute") && f.Summary.Contains("1 params"));
        Assert.Contains(report.Findings, f => f.Summary.Contains("RemovedMethod"));
    }

    [Fact]
    public void ServerAbi_corrupt_pe_reports_ABI_INVALID_ASSEMBLY_and_missing_reports_ABI_MISSING_ASSEMBLY()
    {
        string modDir = CreateModDir("corrupt-mod");
        File.WriteAllBytes(Path.Combine(modDir, "corrupt-mod.dll"), Encoding.ASCII.GetBytes("NOT_A_VALID_PE_FILE"));

        string missingDir = CreateModDir("missing-dll-mod");

        var corruptMod = MakeMod("corrupt-mod", folder: modDir, assemblyFile: "corrupt-mod.dll");
        var missingMod = MakeMod("missing-dll-mod", folder: missingDir, assemblyFile: "missing-dll-mod.dll");

        var report = ModLoadoutChecker.Check(_root, [corruptMod, missingMod]);

        Assert.Contains(report.ForMod("corrupt-mod"), f => f.Code == "ABI_INVALID_ASSEMBLY" && f.Severity == ModCheckSeverity.Error);
        Assert.Contains(report.ForMod("missing-dll-mod"), f => f.Code == "ABI_MISSING_ASSEMBLY" && f.Severity == ModCheckSeverity.Error);
    }

    // -------------------------------------------------------------------------
    // Check 2: Static Client ABI (LECE LocalExile.Client.Sdk.dll)
    // -------------------------------------------------------------------------

    [Fact]
    public void ClientAbi_missing_sdk_member_reports_CLIENT_ABI_MISSING_MEMBER()
    {
        string hostDir = WaypointExtenderManager.GetManagedHostDir(_root);
        Directory.CreateDirectory(hostDir);
        string sdkDll = Path.Combine(hostDir, "LocalExile.Client.Sdk.dll");

        string clientModDir = Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "hud-mod");
        Directory.CreateDirectory(clientModDir);
        string clientModDll = Path.Combine(clientModDir, "hud-mod.Client.dll");

        // Compile client mod against SDK v1 with HudApi.DrawOverlay(string).
        var sdkV1 = new PersistedAssemblyBuilder(new AssemblyName("LocalExile.Client.Sdk"), typeof(object).Assembly);
        var sdkV1Mod = sdkV1.DefineDynamicModule("LocalExile.Client.Sdk");
        var apiV1 = sdkV1Mod.DefineType("LocalExile.Client.Sdk.HudApi", TypeAttributes.Public | TypeAttributes.Class);
        var drawV1 = apiV1.DefineMethod(
            "DrawOverlay", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(string)]);
        drawV1.GetILGenerator().Emit(OpCodes.Ret);
        apiV1.CreateType();

        var modAb = new PersistedAssemblyBuilder(new AssemblyName("hud-mod.Client"), typeof(object).Assembly);
        var modModule = modAb.DefineDynamicModule("hud-mod.Client");
        var modType = modModule.DefineType("HudMod.ClientEntry", TypeAttributes.Public | TypeAttributes.Class);
        var init = modType.DefineMethod("Init", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        var il = init.GetILGenerator();
        il.Emit(OpCodes.Ldstr, "panel");
        il.Emit(OpCodes.Call, drawV1);
        il.Emit(OpCodes.Ret);
        modType.CreateType();
        modAb.Save(clientModDll);

        // Write SDK v2 on disk where DrawOverlay was renamed/removed.
        var sdkV2 = new PersistedAssemblyBuilder(new AssemblyName("LocalExile.Client.Sdk"), typeof(object).Assembly);
        var sdkV2Mod = sdkV2.DefineDynamicModule("LocalExile.Client.Sdk");
        var apiV2 = sdkV2Mod.DefineType("LocalExile.Client.Sdk.HudApi", TypeAttributes.Public | TypeAttributes.Class);
        var drawV2 = apiV2.DefineMethod(
            "RenderPanel", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(string)]);
        drawV2.GetILGenerator().Emit(OpCodes.Ret);
        apiV2.CreateType();
        sdkV2.Save(sdkDll);

        var mod = MakeMod("hud-mod", enabled: true);
        var report = ModLoadoutChecker.Check(_root, [mod]);

        var finding = Assert.Single(report.Findings);
        Assert.Equal("CLIENT_ABI_MISSING_MEMBER", finding.Code);
        Assert.Equal(ModCheckSeverity.Error, finding.Severity);
        Assert.Equal(ModCheckCategory.ClientAbi, finding.Category);
        Assert.Equal("hud-mod", finding.ModId);
        Assert.Contains("DrawOverlay", finding.Summary);
    }

    // -------------------------------------------------------------------------
    // Check 3: Cross-Mod & Loadout Collisions
    // -------------------------------------------------------------------------

    [Fact]
    public void CrossMod_physical_client_files_collision_reports_CONFLICT_CLIENT_FILE_warning()
    {
        string modAFiles = Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "mod-a", "files", "Art", "Textures");
        string modBFiles = Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "mod-b", "files", "art", "textures");
        Directory.CreateDirectory(modAFiles);
        Directory.CreateDirectory(modBFiles);

        File.WriteAllText(Path.Combine(modAFiles, "Banner.dds"), "A");
        File.WriteAllText(Path.Combine(modBFiles, "banner.dds"), "B");

        var modA = MakeMod("mod-a", enabled: true);
        var modB = MakeMod("mod-b", enabled: true);

        var report = ModLoadoutChecker.Check(_root, [modA, modB]);

        var finding = Assert.Single(report.Findings);
        Assert.Equal("CONFLICT_CLIENT_FILE", finding.Code);
        Assert.Equal(ModCheckSeverity.Warning, finding.Severity);
        Assert.Equal(ModCheckCategory.CrossModConflict, finding.Category);
        Assert.Single(report.ForMod("mod-a"));
        Assert.Single(report.ForMod("mod-b"));
    }

    [Fact]
    public void CrossMod_declared_client_manifest_conflict_reports_CONFLICT_CLIENT_MANIFEST()
    {
        string modADir = Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "client-a");
        string modBDir = Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "client-b");
        Directory.CreateDirectory(modADir);
        Directory.CreateDirectory(modBDir);

        string manifestA = """
            {
              "id": "client-a",
              "name": "Client A",
              "version": "1.0.0",
              "kind": "feature",
              "nativeClient": {
                "required": true,
                "customOpcodes": [{ "id": 4096, "name": "CUSTOM_PING" }]
              }
            }
            """;
        string manifestB = """
            {
              "id": "client-b",
              "name": "Client B",
              "version": "1.0.0",
              "kind": "feature",
              "nativeClient": {
                "required": true,
                "customOpcodes": [{ "id": 4096, "name": "OTHER_PING" }]
              }
            }
            """;

        File.WriteAllText(Path.Combine(modADir, "mod.json"), manifestA, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(modBDir, "mod.json"), manifestB, new UTF8Encoding(false));

        var modA = MakeMod("client-a", enabled: true);
        var modB = MakeMod("client-b", enabled: true);

        var report = ModLoadoutChecker.Check(_root, [modA, modB]);

        var finding = Assert.Single(report.Findings, f => f.Code == "CONFLICT_CLIENT_MANIFEST");
        Assert.Equal(ModCheckSeverity.Error, finding.Severity);
        Assert.Equal(ModCheckCategory.CrossModConflict, finding.Category);
        Assert.Contains("0x1000", finding.Detail);
    }

    [Fact]
    public void CrossMod_incompatibility_overlap_and_missing_or_disabled_dependencies_are_reported()
    {
        var modA = MakeMod(
            "mod-a",
            enabled: true,
            depends: ["dep-missing", "dep-disabled", "dep-unbuilt", "dep-outdated"],
            dependencyVersions: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["dep-outdated"] = ">=2.0.0",
            },
            incompatibleWith: [new ModRelation("mod-b", "Both rewrite loot tables")],
            overlapsWith: [new ModRelation("mod-c", "Both modify HUD")]);

        var modB = MakeMod("mod-b", enabled: true);
        var modC = MakeMod("mod-c", enabled: true);
        var depDisabled = MakeMod("dep-disabled", enabled: false);
        var depUnbuilt = MakeMod("dep-unbuilt", enabled: true, fingerprint: "");
        var depOutdated = MakeMod("dep-outdated", enabled: true, version: "1.0.0");

        var report = ModLoadoutChecker.Check(
            _root,
            [modA, modB, modC, depDisabled, depUnbuilt, depOutdated],
            builtInModules: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Contains(report.Findings, f => f.Code == "CONFLICT_INCOMPATIBLE" && f.Severity == ModCheckSeverity.Error);
        Assert.Contains(report.Findings, f => f.Code == "CONFLICT_OVERLAP" && f.Severity == ModCheckSeverity.Warning);
        Assert.Contains(report.Findings, f => f.Code == "DEP_MISSING" && f.RelatedModId == "dep-missing");
        Assert.Contains(report.Findings, f => f.Code == "DEP_DISABLED" && f.RelatedModId == "dep-disabled");
        Assert.Contains(report.Findings, f => f.Code == "DEP_UNBUILT" && f.RelatedModId == "dep-unbuilt");
        Assert.Contains(report.Findings, f => f.Code == "DEP_OUTDATED" && f.RelatedModId == "dep-outdated");

        // Bidirectional incompatibility should only be emitted once (not duplicated for mod-b).
        Assert.Single(report.Findings, f => f.Code == "CONFLICT_INCOMPATIBLE");
    }

    // -------------------------------------------------------------------------
    // Check 4: LECE SDK & Client Version Compatibility
    // -------------------------------------------------------------------------

    [Fact]
    public void SdkCheck_mismatch_reports_SDK_UPDATE_REQUIRED()
    {
        // Simulate an installed LECE v0.5.0 on disk.
        string clientDir = WaypointExtenderManager.GetClientDir(_root);
        string hostDir = WaypointExtenderManager.GetManagedHostDir(_root);
        string clientModsDir = WaypointModInstaller.GetClientModsRoot(_root);
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(clientModsDir);
        File.WriteAllText(WaypointExtenderManager.GetNativeShimPath(_root), "shim");
        foreach (string required in NativeModsReleases.RequiredHostFiles)
            File.WriteAllText(Path.Combine(hostDir, required), "host");

        var state = new ExtenderStateRecord(
            ExtenderVersion: "0.5.0",
            Mode: ExtenderInstallMode.ProxyVersionDll,
            InstalledUtc: DateTimeOffset.UtcNow,
            NativeShimSha256: "abc",
            ProxyDllSha256: "def",
            ManagedHostFileCount: NativeModsReleases.RequiredHostFiles.Count,
            PatchedExePath: null,
            DetectedBuild: "3.29.3d");
        File.WriteAllText(
            WaypointExtenderManager.GetStateFilePath(_root),
            JsonSerializer.Serialize(state, DualModManifest.SerializerOptions),
            new UTF8Encoding(false));

        var mod = MakeMod(
            "sdk-mod",
            enabled: true,
            nativeClient: new NativeClientSummary(Required: true, SdkVersionRange: ">=1.0.0 <2.0.0"));

        var report = ModLoadoutChecker.Check(_root, [mod]);

        var finding = Assert.Single(report.Findings);
        Assert.Equal("SDK_UPDATE_REQUIRED", finding.Code);
        Assert.Equal(ModCheckSeverity.Error, finding.Severity);
        Assert.Equal(ModCheckCategory.SdkVersion, finding.Category);
        Assert.Equal("sdk-mod", finding.ModId);
    }

    [Fact]
    public void ClientVersion_mismatch_reports_CLIENT_VERSION_MISMATCH_warning()
    {
        var mod = MakeMod(
            "ver-mod",
            enabled: true,
            clientVersions: ["0.5.0-beta", "0.5.1-beta"]);

        var mismatch = ModLoadoutChecker.Check(_root, [mod], installedClientVersion: "0.6.0-beta");
        var finding = Assert.Single(mismatch.Findings);
        Assert.Equal("CLIENT_VERSION_MISMATCH", finding.Code);
        Assert.Equal(ModCheckSeverity.Warning, finding.Severity);
        Assert.Equal(ModCheckCategory.ClientBuild, finding.Category);

        var match = ModLoadoutChecker.Check(_root, [mod], installedClientVersion: "0.5.1-beta");
        Assert.True(match.IsClean);
    }

    // -------------------------------------------------------------------------
    // Check 5: Tier 2 Gateway Dry-Run probe & NDJSON parsing
    // -------------------------------------------------------------------------

    [Fact]
    public void GatewayDryRun_probe_detects_ModCheck_Run_and_parses_ndjson()
    {
        string hostBin = CreateHostBinDir();
        string gatewayDll = Path.Combine(hostBin, "GameServer.Gateway.dll");

        // Gateway without ModCheck.Run -> unavailable
        var gw1 = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var gw1Mod = gw1.DefineDynamicModule("GameServer.Gateway");
        gw1Mod.DefineType("GameServer.Gateway.Program", TypeAttributes.Public | TypeAttributes.Class).CreateType();
        gw1.Save(gatewayDll);
        Assert.False(ModLoadoutChecker.CanRunGatewayDryRun(_root));

        // Gateway with ModCheck.Run -> available
        var gw2 = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var gw2Mod = gw2.DefineDynamicModule("GameServer.Gateway");
        var modCheck = gw2Mod.DefineType("GameServer.Gateway.ModCheck", TypeAttributes.Public | TypeAttributes.Class);
        var run = modCheck.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(string[])]);
        run.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        run.GetILGenerator().Emit(OpCodes.Ret);
        modCheck.CreateType();
        gw2.Save(gatewayDll);
        File.SetLastWriteTimeUtc(gatewayDll, DateTime.UtcNow.AddSeconds(5));

        Assert.True(ModLoadoutChecker.CanRunGatewayDryRun(_root));

        var parsed = ModLoadoutChecker.ParseDryRunNdjson([
            "info: starting check-mods",
            """{"modId":"my-script","severity":"error","category":"ScriptHost","code":"SCRIPT_COMPILE","summary":"CS0103: unknown symbol"}""",
            """{"modId":"my-script","severity":"warning","code":"SCRIPT_WARN","summary":"Unused variable"}""",
        ]);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("SCRIPT_COMPILE", parsed[0].Code);
        Assert.Equal(ModCheckSeverity.Error, parsed[0].Severity);
        Assert.Equal(ModCheckSeverity.Warning, parsed[1].Severity);
    }

    // -------------------------------------------------------------------------
    // ModCompatibilityCoordinator: dedup, cancellation, ForceRecheck, Dispose
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Coordinator_deduplicates_cancels_superseded_supports_ForceRecheck_and_Dispose()
    {
        int tier1Calls = 0;
        int tier2Calls = 0;
        var bypassFlags = new List<bool>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var coordinator = new ModCompatibilityCoordinator(
            tier1: (root, mods, modFolder, clientVer, catalog, modules, extVer, ct) =>
            {
                int call = Interlocked.Increment(ref tier1Calls);
                if (call == 1)
                {
                    firstStarted.TrySetResult();
                    using var reg = ct.Register(() => firstCanceled.TrySetResult());
                    try
                    {
                        gateFirst.Task.Wait(ct);
                    }
                    catch (OperationCanceledException)
                    {
                        firstCanceled.TrySetResult();
                        throw;
                    }
                }

                string key = ModLoadoutChecker.ComputeLoadoutKey(root, mods, modFolder, clientVer, extVer);
                bool hasScript = mods.Any(m => m.Enabled && m.IsScript);
                return new ModLoadoutCheckReport(key, DateTime.UtcNow, [], GatewayDryRunAvailable: hasScript, GatewayDryRunRan: false);
            },
            tier2: async (root, baseReport, mods, modFolder, bypassCache, ct) =>
            {
                Interlocked.Increment(ref tier2Calls);
                lock (bypassFlags) bypassFlags.Add(bypassCache);
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                return baseReport with { GatewayDryRunRan = true };
            });

        var reports = new List<ModLoadoutCheckReport?>();
        coordinator.Changed += r => { lock (reports) reports.Add(r); };

        var modV1 = MakeMod("alpha", fingerprint: "v1");
        var modV2 = MakeMod("alpha", fingerprint: "v2", isScript: true);

        // 1) Start first check (blocks inside tier1) and supersede immediately with v2.
        var task1 = coordinator.RequestCheck(_root, [modV1]);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var task2 = coordinator.RequestCheck(_root, [modV2]);
        await firstCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var report2 = await task2.WaitAsync(TimeSpan.FromSeconds(5));
        await task1.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(report2);
        Assert.True(report2!.GatewayDryRunRan);
        Assert.Equal(2, tier1Calls);
        Assert.Equal(1, tier2Calls);

        // 2) Identical key is deduplicated (no extra tier1/tier2 call).
        var dedupTask = coordinator.RequestCheck(_root, [modV2]);
        var dedupReport = await dedupTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(report2.LoadoutKey, dedupReport?.LoadoutKey);
        Assert.Equal(2, tier1Calls);
        Assert.Equal(1, tier2Calls);

        // 3) ForceRecheck bypasses dedup and passes bypassCache: true to Tier 2.
        var forced = await coordinator.ForceRecheck(_root, [modV2]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(forced);
        Assert.Equal(3, tier1Calls);
        Assert.Equal(2, tier2Calls);
        lock (bypassFlags)
        {
            Assert.Equal([false, true], bypassFlags);
        }

        // Tier 1 and Tier 2 both raised Changed.
        lock (reports)
        {
            Assert.True(reports.Count >= 4);
            Assert.Contains(reports, r => r is { GatewayDryRunRan: false });
            Assert.Contains(reports, r => r is { GatewayDryRunRan: true });
        }

        // 4) Dispose is idempotent and subsequent requests return null without running.
        coordinator.Dispose();
        coordinator.Dispose();
        var afterDispose = await coordinator.RequestCheck(_root, [modV1]);
        Assert.Null(afterDispose);
        Assert.Equal(3, tier1Calls);
    }

    [Fact]
    public void ServerAbi_generic_method_arity_mismatch_reports_ABI_MISSING_MEMBER()
    {
        string hostBin = CreateHostBinDir();
        string hostDll = Path.Combine(hostBin, "GameServer.Core.dll");
        string modDir = CreateModDir("generic-arity-mod");
        string modDll = Path.Combine(modDir, "generic-arity-mod.dll");

        // Compile mod against host v1 with Transform<T>(int).
        var hostV1 = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Core"), typeof(object).Assembly);
        var hostV1Mod = hostV1.DefineDynamicModule("GameServer.Core");
        var svcV1 = hostV1Mod.DefineType("GameServer.Core.Pipeline", TypeAttributes.Public | TypeAttributes.Class);
        var mV1 = svcV1.DefineMethod("Transform", MethodAttributes.Public | MethodAttributes.Static);
        mV1.DefineGenericParameters("T");
        mV1.SetParameters(typeof(int));
        mV1.SetReturnType(typeof(void));
        mV1.GetILGenerator().Emit(OpCodes.Ret);
        svcV1.CreateType();

        var modAb = new PersistedAssemblyBuilder(new AssemblyName("generic-arity-mod"), typeof(object).Assembly);
        var modModule = modAb.DefineDynamicModule("generic-arity-mod");
        var modType = modModule.DefineType("Mod.Caller", TypeAttributes.Public | TypeAttributes.Class);
        var run = modType.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        var il = run.GetILGenerator();
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, mV1.MakeGenericMethod(typeof(string)));
        il.Emit(OpCodes.Ret);
        modType.CreateType();
        modAb.Save(modDll);

        // Save host v2 on disk where Transform now has TWO generic parameters Transform<T, U>(int).
        var hostV2 = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Core"), typeof(object).Assembly);
        var hostV2Mod = hostV2.DefineDynamicModule("GameServer.Core");
        var svcV2 = hostV2Mod.DefineType("GameServer.Core.Pipeline", TypeAttributes.Public | TypeAttributes.Class);
        var mV2 = svcV2.DefineMethod("Transform", MethodAttributes.Public | MethodAttributes.Static);
        mV2.DefineGenericParameters("T", "U");
        mV2.SetParameters(typeof(int));
        mV2.SetReturnType(typeof(void));
        mV2.GetILGenerator().Emit(OpCodes.Ret);
        svcV2.CreateType();
        hostV2.Save(hostDll);

        var mod = MakeMod("generic-arity-mod", folder: modDir, assemblyFile: "generic-arity-mod.dll");
        var report = ModLoadoutChecker.Check(_root, [mod]);

        var finding = Assert.Single(report.Findings);
        Assert.Equal("ABI_MISSING_MEMBER", finding.Code);
        Assert.Contains("Transform`1", finding.Summary);
    }

    [Fact]
    public void ServerAbi_protected_nested_family_type_is_indexed_without_false_positive()
    {
        string hostBin = CreateHostBinDir();
        string hostDll = Path.Combine(hostBin, "GameServer.Core.dll");
        string modDir = CreateModDir("nested-family-mod");
        string modDll = Path.Combine(modDir, "nested-family-mod.dll");

        var hostAb = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Core"), typeof(object).Assembly);
        var hostMod = hostAb.DefineDynamicModule("GameServer.Core");
        var outer = hostMod.DefineType("GameServer.Core.BaseHandler", TypeAttributes.Public | TypeAttributes.Class);
        outer.DefineDefaultConstructor(MethodAttributes.Public);
        var protectedNested = outer.DefineNestedType("ProtectedState", TypeAttributes.NestedFamily | TypeAttributes.Class);
        var nestedCtor = protectedNested.DefineDefaultConstructor(MethodAttributes.Public);
        protectedNested.CreateType();
        outer.CreateType();
        hostAb.Save(hostDll);

        var modAb = new PersistedAssemblyBuilder(new AssemblyName("nested-family-mod"), typeof(object).Assembly);
        var modModule = modAb.DefineDynamicModule("nested-family-mod");
        var derived = modModule.DefineType("Mod.CustomHandler", TypeAttributes.Public | TypeAttributes.Class, outer);
        var run = derived.DefineMethod("Create", MethodAttributes.Public, typeof(object), Type.EmptyTypes);
        var il = run.GetILGenerator();
        il.Emit(OpCodes.Newobj, nestedCtor);
        il.Emit(OpCodes.Ret);
        derived.CreateType();
        modAb.Save(modDll);

        var mod = MakeMod("nested-family-mod", folder: modDir, assemblyFile: "nested-family-mod.dll");
        var report = ModLoadoutChecker.Check(_root, [mod]);

        Assert.True(report.IsClean, report.FormatDetails());
    }

    [Fact]
    public void ClientAbi_skips_valid_native_dll_without_clr_metadata_but_flags_corrupt_dll()
    {
        string hostDir = WaypointExtenderManager.GetManagedHostDir(_root);
        Directory.CreateDirectory(hostDir);
        string sdkDll = Path.Combine(hostDir, "LocalExile.Client.Sdk.dll");

        var sdkAb = new PersistedAssemblyBuilder(new AssemblyName("LocalExile.Client.Sdk"), typeof(object).Assembly);
        var sdkMod = sdkAb.DefineDynamicModule("LocalExile.Client.Sdk");
        sdkMod.DefineType("LocalExile.Client.Sdk.HudApi", TypeAttributes.Public | TypeAttributes.Class).CreateType();
        sdkAb.Save(sdkDll);

        string clientModDir = Path.Combine(WaypointModInstaller.GetClientModsRoot(_root), "native-helper-mod");
        Directory.CreateDirectory(clientModDir);

        // Minimal valid PE32+ (AMD64) DLL with no CLR metadata directory.
        byte[] minimalNativePe = BuildMinimalNativePeDll();
        File.WriteAllBytes(Path.Combine(clientModDir, "helper_native.dll"), minimalNativePe);

        var mod = MakeMod("native-helper-mod", enabled: true);
        var cleanReport = ModLoadoutChecker.Check(_root, [mod]);
        Assert.True(cleanReport.IsClean, cleanReport.FormatDetails());

        // Adding a truly corrupt DLL still reports CLIENT_ABI_INVALID_ASSEMBLY.
        File.WriteAllBytes(Path.Combine(clientModDir, "broken.dll"), Encoding.ASCII.GetBytes("NOT_A_PE"));
        var brokenReport = ModLoadoutChecker.Check(_root, [mod]);
        var finding = Assert.Single(brokenReport.Findings);
        Assert.Equal("CLIENT_ABI_INVALID_ASSEMBLY", finding.Code);
        Assert.Contains("broken.dll", finding.Summary);
    }

    [Fact]
    public async Task GatewayDryRun_does_not_cache_transient_failures_and_ForceRecheck_bypasses_cache()
    {
        string hostBin = CreateHostBinDir();
        string gatewayDll = Path.Combine(hostBin, "GameServer.Gateway.dll");

        var gw = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var gwMod = gw.DefineDynamicModule("GameServer.Gateway");
        var modCheck = gwMod.DefineType("GameServer.Gateway.ModCheck", TypeAttributes.Public | TypeAttributes.Class);
        var run = modCheck.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(string[])]);
        run.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        run.GetILGenerator().Emit(OpCodes.Ret);
        modCheck.CreateType();
        gw.Save(gatewayDll);

        var scriptMod = MakeMod("script-cache-test", enabled: true, isScript: true, fingerprint: Guid.NewGuid().ToString("N"));
        var baseReport = new ModLoadoutCheckReport(
            LoadoutKey: "key-" + Guid.NewGuid().ToString("N"),
            CheckedUtc: DateTime.UtcNow,
            Findings: [],
            GatewayDryRunAvailable: true,
            GatewayDryRunRan: false);

        int calls = 0;

        // 1) Transient failure (SCRIPT_HOST_TIMEOUT) must NOT be cached.
        var first = await ModLoadoutChecker.RunGatewayDryRunWithExecutorAsync(
            _root, baseReport, [scriptMod], modFolder: null, bypassCache: false,
            executor: (_, _, _, _) =>
            {
                calls++;
                return Task.FromResult<IReadOnlyList<ModCheckFinding>>(
                    [new ModCheckFinding("script-host", ModCheckSeverity.Warning, ModCheckCategory.ScriptHost, "SCRIPT_HOST_TIMEOUT", "Timed out")]);
            });
        Assert.Equal(1, calls);
        Assert.Contains(first.Findings, f => f.Code == "SCRIPT_HOST_TIMEOUT");

        // 2) Next call with same inputs executes again (not cached) and returns a clean result, which IS cached.
        var second = await ModLoadoutChecker.RunGatewayDryRunWithExecutorAsync(
            _root, baseReport, [scriptMod], modFolder: null, bypassCache: false,
            executor: (_, _, _, _) =>
            {
                calls++;
                return Task.FromResult<IReadOnlyList<ModCheckFinding>>([]);
            });
        Assert.Equal(2, calls);
        Assert.Empty(second.Findings);

        // 3) Third call without bypassCache hits the cache (executor not invoked).
        var third = await ModLoadoutChecker.RunGatewayDryRunWithExecutorAsync(
            _root, baseReport, [scriptMod], modFolder: null, bypassCache: false,
            executor: (_, _, _, _) =>
            {
                calls++;
                return Task.FromResult<IReadOnlyList<ModCheckFinding>>([]);
            });
        Assert.Equal(2, calls);
        Assert.True(third.GatewayDryRunRan);

        // 4) Fourth call with bypassCache: true bypasses the cache and invokes executor again.
        var fourth = await ModLoadoutChecker.RunGatewayDryRunWithExecutorAsync(
            _root, baseReport, [scriptMod], modFolder: null, bypassCache: true,
            executor: (_, _, _, _) =>
            {
                calls++;
                return Task.FromResult<IReadOnlyList<ModCheckFinding>>([]);
            });
        Assert.Equal(3, calls);
        Assert.True(fourth.GatewayDryRunRan);
    }

    [Fact]
    public async Task Coordinator_recovers_from_unexpected_exception_and_isolates_roots()
    {
        int tier1Calls = 0;
        using var coordinator = new ModCompatibilityCoordinator(
            tier1: (root, mods, modFolder, clientVer, catalog, modules, extVer, ct) =>
            {
                int call = Interlocked.Increment(ref tier1Calls);
                if (call == 1) throw new InvalidOperationException("Simulated I/O failure");
                string key = ModLoadoutChecker.ComputeLoadoutKey(root, mods, modFolder, clientVer, extVer);
                return new ModLoadoutCheckReport(key, DateTime.UtcNow, [], GatewayDryRunAvailable: false, GatewayDryRunRan: false);
            },
            tier2: (_, report, _, _, _, _) => Task.FromResult(report));

        int changedCount = 0;
        coordinator.Changed += _ => Interlocked.Increment(ref changedCount);

        var mod = MakeMod("alpha", fingerprint: "fp1");

        // First call fails unexpectedly: _lastKey is cleared, IsChecking resets to false, Changed fires on start + failure.
        var failed = await coordinator.RequestCheck(_root, [mod]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(failed);
        Assert.False(coordinator.IsChecking);
        Assert.Null(coordinator.LastLoadoutKey);
        Assert.Equal(2, changedCount);

        // Second call with the exact same key retries instead of being permanently poisoned.
        var recovered = await coordinator.RequestCheck(_root, [mod]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(recovered);
        Assert.Equal(2, tier1Calls);
        Assert.NotNull(coordinator.CurrentForRoot(_root));
        Assert.NotNull(coordinator.CurrentForRoot(_root + Path.DirectorySeparatorChar));
        Assert.Null(coordinator.CurrentForRoot(Path.Combine(_root, "other-workspace")));

        // Clear resets state.
        coordinator.Clear();
        Assert.Null(coordinator.Current);
        Assert.Null(coordinator.LastLoadoutKey);
    }

    [Fact]
    public void CrossMod_physical_client_files_skips_symlink_or_junction_directories()
    {
        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(_root);
        string modAFiles = Path.Combine(clientModsRoot, "mod-a", "files");
        string modBFiles = Path.Combine(clientModsRoot, "mod-b", "files");
        string externalDir = Path.Combine(_root, "outside-target");
        Directory.CreateDirectory(modAFiles);
        Directory.CreateDirectory(modBFiles);
        Directory.CreateDirectory(externalDir);

        File.WriteAllText(Path.Combine(externalDir, "shared.dds"), "outside");
        File.WriteAllText(Path.Combine(modBFiles, "linked", "shared.dds") is string p
            ? CreateParentAndReturn(p) : "", "inside");

        string linkPath = Path.Combine(modAFiles, "linked");
        if (!TryCreateDirectoryLink(linkPath, externalDir))
            return;

        var report = ModLoadoutChecker.Check(_root, [MakeMod("mod-a"), MakeMod("mod-b")]);
        Assert.DoesNotContain(report.Findings, f => f.Code == "CONFLICT_CLIENT_FILE");
    }

    [Fact]
    public async Task ReadBoundedLinesAsync_drains_stream_to_eof_past_line_cap()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 2000; i++)
            sb.Append("line-").Append(i).Append('\n');

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));
        using var reader = new StreamReader(ms, Encoding.UTF8);

        var lines = await ModLoadoutChecker.ReadBoundedLinesAsync(reader, CancellationToken.None);

        Assert.Equal(1024, lines.Count);
        Assert.Equal(ms.Length, ms.Position);
    }

    [Fact]
    public void GatewayDryRun_probe_requires_GameServer_Gateway_static_Run_with_one_arg()
    {
        string hostBin = CreateHostBinDir();
        string gatewayDll = Path.Combine(hostBin, "GameServer.Gateway.dll");

        // 1) Wrong namespace -> false
        var wrongNs = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var wrongNsMod = wrongNs.DefineDynamicModule("GameServer.Gateway");
        var t1 = wrongNsMod.DefineType("SomeOther.Namespace.ModCheck", TypeAttributes.Public | TypeAttributes.Class);
        var m1 = t1.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(string[])]);
        m1.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        m1.GetILGenerator().Emit(OpCodes.Ret);
        t1.CreateType();
        wrongNs.Save(gatewayDll);
        Assert.False(ModLoadoutChecker.CanRunGatewayDryRun(_root));

        // 2) Correct namespace but instance (non-static) Run -> false
        var nonStatic = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var nonStaticMod = nonStatic.DefineDynamicModule("GameServer.Gateway");
        var t2 = nonStaticMod.DefineType("GameServer.Gateway.ModCheck", TypeAttributes.Public | TypeAttributes.Class);
        var m2 = t2.DefineMethod("Run", MethodAttributes.Public, typeof(int), [typeof(string[])]);
        m2.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        m2.GetILGenerator().Emit(OpCodes.Ret);
        t2.CreateType();
        nonStatic.Save(gatewayDll);
        File.SetLastWriteTimeUtc(gatewayDll, DateTime.UtcNow.AddSeconds(2));
        Assert.False(ModLoadoutChecker.CanRunGatewayDryRun(_root));

        // 3) Correct namespace + static, but wrong parameter count (0 args) -> false
        var wrongArity = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var wrongArityMod = wrongArity.DefineDynamicModule("GameServer.Gateway");
        var t3 = wrongArityMod.DefineType("GameServer.Gateway.ModCheck", TypeAttributes.Public | TypeAttributes.Class);
        var m3 = t3.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(int), Type.EmptyTypes);
        m3.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        m3.GetILGenerator().Emit(OpCodes.Ret);
        t3.CreateType();
        wrongArity.Save(gatewayDll);
        File.SetLastWriteTimeUtc(gatewayDll, DateTime.UtcNow.AddSeconds(4));
        Assert.False(ModLoadoutChecker.CanRunGatewayDryRun(_root));

        // 4) Valid internal static GameServer.Gateway.Modding.ModCheck.Run(string[]) -> true
        var valid = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var validMod = valid.DefineDynamicModule("GameServer.Gateway");
        var t4 = validMod.DefineType("GameServer.Gateway.Modding.ModCheck", TypeAttributes.NotPublic | TypeAttributes.Class);
        var m4 = t4.DefineMethod("Run", MethodAttributes.Assembly | MethodAttributes.Static, typeof(int), [typeof(string[])]);
        m4.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        m4.GetILGenerator().Emit(OpCodes.Ret);
        t4.CreateType();
        valid.Save(gatewayDll);
        File.SetLastWriteTimeUtc(gatewayDll, DateTime.UtcNow.AddSeconds(6));
        Assert.True(ModLoadoutChecker.CanRunGatewayDryRun(_root));
    }

    [Fact]
    public async Task DryRun_pipe_drain_timeout_emits_SCRIPT_HOST_ERROR_instead_of_clean()
    {
        // Fast path: completed readers finish immediately without drain timeout.
        using var okCts = new CancellationTokenSource();
        var (okOut, okErr, okTimedOut) = await ModLoadoutChecker.CollectDryRunOutputAsync(
            Task.FromResult(new List<string>()),
            Task.FromResult(new List<string>()),
            okCts,
            CancellationToken.None,
            drainGrace: TimeSpan.FromSeconds(10));
        Assert.False(okTimedOut);
        Assert.Empty(ModLoadoutChecker.BuildDryRunFindings(okOut, okErr, exitCode: 0, drainTimedOut: okTimedOut));

        // Hung reader (simulating grandchild holding stdout open after exit) triggers drain timeout -> SCRIPT_HOST_ERROR.
        using var hangCts = new CancellationTokenSource();
        var hungStdout = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (outLines, errLines, timedOut) = await ModLoadoutChecker.CollectDryRunOutputAsync(
            hungStdout.Task,
            Task.FromResult(new List<string>()),
            hangCts,
            CancellationToken.None,
            drainGrace: TimeSpan.FromMilliseconds(50));

        Assert.True(timedOut);
        Assert.True(hangCts.IsCancellationRequested);
        var findings = ModLoadoutChecker.BuildDryRunFindings(outLines, errLines, exitCode: 0, drainTimedOut: timedOut);
        var finding = Assert.Single(findings);
        Assert.Equal("SCRIPT_HOST_ERROR", finding.Code);
        Assert.Equal(ModCheckSeverity.Warning, finding.Severity);
        hungStdout.TrySetResult([]);

        // Caller cancellation after readers ran to completion (swallowing OCE) must still throw OCE
        // so partial/truncated output is never cached as a clean dry-run result.
        using var cancelTimeoutCts = new CancellationTokenSource();
        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ModLoadoutChecker.CollectDryRunOutputAsync(
                Task.FromResult(new List<string>()),
                Task.FromResult(new List<string>()),
                cancelTimeoutCts,
                callerCts.Token,
                drainGrace: TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void ServerAbi_rejects_traversal_and_rooted_AssemblyFile()
    {
        string modDir = CreateModDir("traversal-mod");
        string rootedPath = Path.Combine(_root, "outside.dll");

        var traversalMod = MakeMod("traversal-mod", folder: modDir, assemblyFile: "../outside.dll");
        var rootedMod = MakeMod("rooted-mod", folder: modDir, assemblyFile: rootedPath);

        var report = ModLoadoutChecker.Check(_root, [traversalMod, rootedMod]);
        Assert.Contains(report.ForMod("traversal-mod"), f => f.Code == "ABI_INVALID_ASSEMBLY");
        Assert.Contains(report.ForMod("rooted-mod"), f => f.Code == "ABI_INVALID_ASSEMBLY");
        Assert.Null(ModLoadoutChecker.SanitizeModFolder(Path.Combine(_root, "does-not-exist")));
    }

    [Fact]
    public void SdkCheck_invalid_explicit_modFolder_does_not_fall_back_to_Mods_Binaries()
    {
        // Simulate installed LECE v0.5.0 on disk.
        string hostDir = WaypointExtenderManager.GetManagedHostDir(_root);
        string clientModsDir = WaypointModInstaller.GetClientModsRoot(_root);
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(clientModsDir);
        File.WriteAllText(WaypointExtenderManager.GetNativeShimPath(_root), "shim");
        foreach (string required in NativeModsReleases.RequiredHostFiles)
            File.WriteAllText(Path.Combine(hostDir, required), "host");

        var state = new ExtenderStateRecord(
            ExtenderVersion: "0.5.0",
            Mode: ExtenderInstallMode.ProxyVersionDll,
            InstalledUtc: DateTimeOffset.UtcNow,
            NativeShimSha256: "abc",
            ProxyDllSha256: "def",
            ManagedHostFileCount: NativeModsReleases.RequiredHostFiles.Count,
            PatchedExePath: null,
            DetectedBuild: "3.29.3d");
        File.WriteAllText(
            WaypointExtenderManager.GetStateFilePath(_root),
            JsonSerializer.Serialize(state, DualModManifest.SerializerOptions),
            new UTF8Encoding(false));

        // Place an enabled dual-side mod in default Mods/Binaries that requires SDK >=9.0.0.
        string defaultModDir = CreateModDir("default-folder-mod");
        string manifest = """
            {
              "id": "default-folder-mod",
              "name": "Default Folder Mod",
              "version": "1.0.0",
              "kind": "feature",
              "enabled": true,
              "nativeClient": {
                "required": true,
                "sdkVersionRange": ">=9.0.0"
              }
            }
            """;
        File.WriteAllText(Path.Combine(defaultModDir, "mod.json"), manifest, new UTF8Encoding(false));

        // Default modFolder (null) scans Mods/Binaries and finds SDK_UPDATE_REQUIRED.
        var defaultReport = ModLoadoutChecker.Check(_root, [], modFolder: null);
        Assert.Contains(defaultReport.Findings, f => f.ModId == "default-folder-mod" && f.Code == "SDK_UPDATE_REQUIRED");

        // Explicit non-existent modFolder must NOT fall back to Mods/Binaries.
        string missingFolder = Path.Combine(_root, "does-not-exist");
        var invalidFolderReport = ModLoadoutChecker.Check(_root, [], modFolder: missingFolder);
        Assert.DoesNotContain(invalidFolderReport.Findings, f => f.ModId == "default-folder-mod");
    }

    [Fact]
    public void GatewayDryRun_probe_rejects_wrong_param_type_return_type_and_generic_ModCheck()
    {
        string hostBin = CreateHostBinDir();
        string gatewayDll = Path.Combine(hostBin, "GameServer.Gateway.dll");

        // 1) Static Run(int) -> false (parameter is not string[])
        var wrongParam = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var wrongParamMod = wrongParam.DefineDynamicModule("GameServer.Gateway");
        var t1 = wrongParamMod.DefineType("GameServer.Gateway.ModCheck", TypeAttributes.Public | TypeAttributes.Class);
        var m1 = t1.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(int)]);
        m1.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        m1.GetILGenerator().Emit(OpCodes.Ret);
        t1.CreateType();
        wrongParam.Save(gatewayDll);
        File.SetLastWriteTimeUtc(gatewayDll, DateTime.UtcNow.AddSeconds(10));
        Assert.False(ModLoadoutChecker.CanRunGatewayDryRun(_root));

        // 2) Static void Run(string[]) -> false (return type is not int)
        var wrongReturn = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var wrongReturnMod = wrongReturn.DefineDynamicModule("GameServer.Gateway");
        var t2 = wrongReturnMod.DefineType("GameServer.Gateway.ModCheck", TypeAttributes.Public | TypeAttributes.Class);
        var m2 = t2.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(string[])]);
        m2.GetILGenerator().Emit(OpCodes.Ret);
        t2.CreateType();
        wrongReturn.Save(gatewayDll);
        File.SetLastWriteTimeUtc(gatewayDll, DateTime.UtcNow.AddSeconds(12));
        Assert.False(ModLoadoutChecker.CanRunGatewayDryRun(_root));

        // 3) Static Run<T>(string[]) -> false (generic method)
        var genericMethod = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var genericMethodMod = genericMethod.DefineDynamicModule("GameServer.Gateway");
        var t3 = genericMethodMod.DefineType("GameServer.Gateway.ModCheck", TypeAttributes.Public | TypeAttributes.Class);
        var m3 = t3.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static);
        m3.DefineGenericParameters("T");
        m3.SetParameters(typeof(string[]));
        m3.SetReturnType(typeof(int));
        m3.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        m3.GetILGenerator().Emit(OpCodes.Ret);
        t3.CreateType();
        genericMethod.Save(gatewayDll);
        File.SetLastWriteTimeUtc(gatewayDll, DateTime.UtcNow.AddSeconds(14));
        Assert.False(ModLoadoutChecker.CanRunGatewayDryRun(_root));

        // 4) Generic enclosing ModCheck<T>.Run(string[]) -> false (even if metadata name is unmangled "ModCheck")
        var genericType = new PersistedAssemblyBuilder(new AssemblyName("GameServer.Gateway"), typeof(object).Assembly);
        var genericTypeMod = genericType.DefineDynamicModule("GameServer.Gateway");
        var t4 = genericTypeMod.DefineType("GameServer.Gateway.ModCheck", TypeAttributes.Public | TypeAttributes.Class);
        t4.DefineGenericParameters("T");
        var m4 = t4.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(string[])]);
        m4.GetILGenerator().Emit(OpCodes.Ldc_I4_0);
        m4.GetILGenerator().Emit(OpCodes.Ret);
        t4.CreateType();
        genericType.Save(gatewayDll);
        File.SetLastWriteTimeUtc(gatewayDll, DateTime.UtcNow.AddSeconds(16));
        Assert.False(ModLoadoutChecker.CanRunGatewayDryRun(_root));
    }

    [Fact]
    public void ParseDryRunNdjson_rejects_duplicate_keys_and_unpaired_surrogates()
    {
        var findings = ModLoadoutChecker.ParseDryRunNdjson([
            // Exact-case duplicate key -> rejected
            """{"modId":"dup-exact","modId":"other","code":"E1","summary":"exact duplicate"}""",
            // Case-insensitive duplicate key -> rejected
            """{"modId":"dup-ci","MODID":"other","code":"E2","summary":"case-insensitive duplicate"}""",
            """{"modId":"dup-ci-2","summary":"first","Summary":"second"}""",
            // Unpaired UTF-16 surrogate -> rejected
            """{"modId":"bad-utf16","code":"E3","summary":"bad \uD800 surrogate"}""",
            // Valid line -> kept
            """{"modId":"valid-mod","severity":"warning","code":"SCRIPT_OK","summary":"valid finding"}""",
        ]);

        var finding = Assert.Single(findings);
        Assert.Equal("valid-mod", finding.ModId);
        Assert.Equal("SCRIPT_OK", finding.Code);
        Assert.Equal(ModCheckSeverity.Warning, finding.Severity);
    }

    [Fact]
    public async Task Coordinator_tier2_unexpected_exception_resets_lastKey_for_retry_without_ForceRecheck()
    {
        int tier1Calls = 0;
        int tier2Calls = 0;

        using var coordinator = new ModCompatibilityCoordinator(
            tier1: (root, mods, modFolder, clientVer, catalog, modules, extVer, ct) =>
            {
                Interlocked.Increment(ref tier1Calls);
                string key = ModLoadoutChecker.ComputeLoadoutKey(root, mods, modFolder, clientVer, extVer);
                return new ModLoadoutCheckReport(
                    key, DateTime.UtcNow, [], GatewayDryRunAvailable: true, GatewayDryRunRan: false);
            },
            tier2: (_, report, _, _, _, _) =>
            {
                int call = Interlocked.Increment(ref tier2Calls);
                if (call == 1) throw new InvalidOperationException("Simulated Tier 2 crash");
                return Task.FromResult(report with { GatewayDryRunRan = true });
            });

        var scriptMod = MakeMod("script-retry", enabled: true, isScript: true, fingerprint: "fp-retry");

        // First call: Tier 1 succeeds, Tier 2 throws -> returns Tier 1 report, clears _lastKey, resets IsChecking.
        var first = await coordinator.RequestCheck(_root, [scriptMod]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(first);
        Assert.False(first!.GatewayDryRunRan);
        Assert.False(coordinator.IsChecking);
        Assert.Null(coordinator.LastLoadoutKey);
        Assert.Equal(1, tier1Calls);
        Assert.Equal(1, tier2Calls);

        // Second call via RequestCheck (NOT ForceRecheck) retries and completes Tier 2.
        var second = await coordinator.RequestCheck(_root, [scriptMod]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(second);
        Assert.True(second!.GatewayDryRunRan);
        Assert.Equal(2, tier1Calls);
        Assert.Equal(2, tier2Calls);
    }

    private static string CreateParentAndReturn(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        return filePath;
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                proc?.WaitForExit(5000);
                return Directory.Exists(linkPath)
                    && (File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0;
            }
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] BuildMinimalNativePeDll()
    {
        // Minimal valid PE32+ (AMD64) DLL with 0 sections and 0 data directories (no CLR header).
        byte[] pe = new byte[512];
        // DOS header: "MZ" + e_lfanew = 0x80 at offset 0x3C
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(pe, 0x3C);

        // PE signature at 0x80: "PE\0\0"
        int peOffset = 0x80;
        pe[peOffset] = (byte)'P';
        pe[peOffset + 1] = (byte)'E';

        // COFF header (20 bytes at 0x84): Machine = AMD64 (0x8664), SizeOfOptionalHeader = 0x70 (112), Characteristics = DLL | Executable (0x2002)
        int coff = peOffset + 4;
        BitConverter.GetBytes((ushort)0x8664).CopyTo(pe, coff + 0);  // Machine
        BitConverter.GetBytes((ushort)0).CopyTo(pe, coff + 2);       // NumberOfSections
        BitConverter.GetBytes((ushort)0x70).CopyTo(pe, coff + 16);   // SizeOfOptionalHeader (PE32+ standard + Windows fields, 0 data dirs)
        BitConverter.GetBytes((ushort)0x2002).CopyTo(pe, coff + 18); // Characteristics

        // Optional header PE32+ (at 0x98): Magic = 0x020B, SectionAlignment = 0x1000, FileAlignment = 0x200, SizeOfImage = 0x1000, SizeOfHeaders = 0x200, NumberOfRvaAndSizes = 0
        int opt = coff + 20;
        BitConverter.GetBytes((ushort)0x020B).CopyTo(pe, opt + 0);   // Magic (PE32+)
        BitConverter.GetBytes(0x1000u).CopyTo(pe, opt + 32);         // SectionAlignment
        BitConverter.GetBytes(0x200u).CopyTo(pe, opt + 36);          // FileAlignment
        BitConverter.GetBytes(0x1000u).CopyTo(pe, opt + 56);         // SizeOfImage
        BitConverter.GetBytes(0x200u).CopyTo(pe, opt + 60);          // SizeOfHeaders
        BitConverter.GetBytes((ushort)3).CopyTo(pe, opt + 68);       // Subsystem (CUI)
        BitConverter.GetBytes(0u).CopyTo(pe, opt + 108);             // NumberOfRvaAndSizes = 0
        return pe;
    }
}
