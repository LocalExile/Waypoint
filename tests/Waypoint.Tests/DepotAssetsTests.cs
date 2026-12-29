using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Launcher.Core.DepotAssets;
using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;

namespace Waypoint.Tests;

public sealed class DepotAssetsTests : IDisposable
{
    private readonly string _tempRoot;

    public DepotAssetsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "waypoint-depot-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void ManifestParsingAndValidation_AcceptsValidBundles2AndGgpkEntries()
    {
        string shaA = Convert.ToHexStringLower(SHA256.HashData("asset-a"u8));
        string shaB = Convert.ToHexStringLower(SHA256.HashData("asset-b"u8));
        string json = $$"""
        {
          "id": "synth-mod",
          "name": "Synthesis Assets",
          "version": "1.0.0",
          "kind": "feature",
          "compatibleClientVersions": ["0.5.2-beta"],
          "nativeClient": {
            "required": true,
            "depotAssets": [
              {
                "appId": 238960,
                "depotId": 238961,
                "manifestId": "1234567890123456789",
                "container": "bundles2",
                "sourcePath": "Art/Textures/Synthesis/Tile.dds",
                "targetPath": "Mods/synth-mod/Art/Tile.dds",
                "sha256": "{{shaA}}",
                "estimatedBytes": 65536
              },
              {
                "appId": 238960,
                "depotId": 238961,
                "manifestId": "987654321098765432",
                "container": "ggpk",
                "sourcePath": "Audio/SoundEffects/Old.ogg",
                "targetPath": "Mods/synth-mod/Audio/Old.ogg",
                "sha256": "{{shaB}}",
                "optional": true
              }
            ]
          }
        }
        """;

        var manifest = DualModManifest.Parse(json);
        Assert.NotNull(manifest.NativeClient);
        Assert.Equal(2, manifest.NativeClient!.DepotAssets.Count);
        Assert.Equal(DepotAssetContainer.Bundles2, manifest.NativeClient.DepotAssets[0].Container);
        Assert.Equal(DepotAssetContainer.Ggpk, manifest.NativeClient.DepotAssets[1].Container);
        Assert.True(manifest.NativeClient.DepotAssets[1].Optional);

        var report = DualModPackageValidator.ValidateManifest(manifest);
        Assert.True(report.IsValid, string.Join("; ", report.Errors.Select(e => $"{e.Code}: {e.Message}")));

        // Verify NativeModsClientStore surfaces DepotAssets on NativeClientSummary.
        string modDir = Path.Combine(_tempRoot, "summary-mod");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod.json"), json);
        var summary = NativeModsClientStore.ReadNativeClientSummary(modDir);
        Assert.NotNull(summary?.DepotAssets);
        Assert.Equal(2, summary!.DepotAssets!.Count);
    }

    [Theory]
    [InlineData("", "DEP007")]
    [InlineData("not-a-sha256", "DEP007")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", "DEP007")]
    public void ManifestValidation_RejectsMissingOrMalformedSha256(string badSha, string expectedCode)
    {
        var manifest = new DualModManifest
        {
            Id = "bad-sha-mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["0.5.2-beta"],
            NativeClient = new NativeClientManifest
            {
                DepotAssets =
                [
                    new DepotAssetDeclaration(
                        AppId: 238960,
                        DepotId: 238961,
                        ManifestId: "111222333",
                        Container: DepotAssetContainer.Bundles2,
                        SourcePath: "Art/Foo.dds",
                        TargetPath: "Mods/bad-sha-mod/Foo.dds",
                        Sha256: badSha)
                ]
            }
        };

        var report = DualModPackageValidator.ValidateManifest(manifest);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, d => d.Code == expectedCode);
    }

    [Theory]
    [InlineData("../escape.dds", "Mods/m/ok.dds", "DEP005")]
    [InlineData("/abs/path.dds", "Mods/m/ok.dds", "DEP005")]
    [InlineData("Art/ok.dds", "../escape.dds", "DEP006")]
    [InlineData("Art/ok.dds", "C:/windows/evil.dll", "DEP006")]
    public void ManifestValidation_RejectsUnsafeSourceOrTargetPaths(string sourcePath, string targetPath, string expectedCode)
    {
        string sha = Convert.ToHexStringLower(SHA256.HashData("ok"u8));
        var manifest = new DualModManifest
        {
            Id = "unsafe-path-mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["0.5.2-beta"],
            NativeClient = new NativeClientManifest
            {
                DepotAssets =
                [
                    new DepotAssetDeclaration(
                        AppId: 238960,
                        DepotId: 238961,
                        ManifestId: "111222333",
                        Container: DepotAssetContainer.Ggpk,
                        SourcePath: sourcePath,
                        TargetPath: targetPath,
                        Sha256: sha)
                ]
            }
        };

        var report = DualModPackageValidator.ValidateManifest(manifest);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, d => d.Code == expectedCode);
    }

    [Fact]
    public async Task GgpkChunkExtractor_SparseTreeWalk_FetchesOnlyIntersectingChunks()
    {
        const int steamChunkSize = 1024;
        byte[] targetPayload = Enumerable.Range(0, 1500).Select(i => (byte)((i * 37) & 0xFF)).ToArray();
        byte[] unusedSiblingPayload = Enumerable.Range(0, 6000).Select(i => (byte)((i * 13) & 0xFF)).ToArray();
        byte[] unusedSameDirPayload = Enumerable.Range(0, 4096).Select(i => (byte)((i * 7) & 0xFF)).ToArray();

        // Build a synthetic Content.ggpk where UnusedSibling and Other.dds live in distant chunks.
        var builder = new SyntheticGgpkBuilder();
        byte[] ggpkBytes = builder.Build(targetPayload, unusedSiblingPayload, unusedSameDirPayload,
            out int unusedSiblingStartChunk, out int unusedSiblingEndChunk,
            out int unusedSameDirStartChunk, out int unusedSameDirEndChunk,
            steamChunkSize);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 555UL);
        source.AddFile("Content.ggpk", ggpkBytes, steamChunkSize);

        var manifest = await source.GetManifestAsync(238960, 238961, 555UL);
        var extractor = await GgpkChunkExtractor.OpenAsync(manifest, source, appId: 238960);

        byte[] extracted = await extractor.ExtractFileAsync("Art/Textures/Target.dds");
        Assert.Equal(targetPayload, extracted);

        var fetched = source.FetchedChunkIndices["Content.ggpk"];
        Assert.NotEmpty(fetched);
        Assert.True(fetched.Count < (ggpkBytes.Length / steamChunkSize), "Expected sparse chunk reads, not full file download.");

        // Assert NONE of the distant unused sibling chunks were fetched!
        for (int c = unusedSiblingStartChunk; c <= unusedSiblingEndChunk; c++)
            Assert.DoesNotContain(c, fetched);

        for (int c = unusedSameDirStartChunk; c <= unusedSameDirEndChunk; c++)
            Assert.DoesNotContain(c, fetched);
    }

    [Fact]
    public async Task Bundles2ChunkExtractor_SparseSlice_FetchesOnlyIntersectingSteamAndOodleChunks()
    {
        const int steamChunkSize = 512;
        const int oodleGranularity = 512;

        // 6 uncompressed Oodle chunks = 3072 bytes total.
        // Target file sits purely in Oodle chunks 2 and 3: offset 1100, length 700 (range [1100, 1800)).
        byte[] fullBundleRaw = new byte[oodleGranularity * 6];
        for (int i = 0; i < fullBundleRaw.Length; i++)
            fullBundleRaw[i] = (byte)((i * 29 + 11) & 0xFF);

        const int sliceOffset = 1100;
        const int sliceSize = 700;
        byte[] expectedTarget = fullBundleRaw.AsSpan(sliceOffset, sliceSize).ToArray();

        // Compress each Oodle chunk with a fake reversible codec (1-byte marker + XOR 0x5A) so chunkSize != decompChunkSize.
        var fakeCodec = new FakeOodleDecompressor();
        byte[] bundleBin = BuildSyntheticBundle(fullBundleRaw, oodleGranularity, fakeCodec, out long[] oodleChunkFileOffsets, out int[] oodleChunkFileLengths);

        // Build _.index.bin referencing Art/Textures.bundle.bin and our target file.
        byte[] indexRaw = BuildSyntheticBundles2Index(
            bundleNames: ["Art/Textures"],
            files:
            [
                ("Art/Textures/Prefix.dds", 0, 0, 500),
                ("Art/Textures/Target.dds", 0, sliceOffset, sliceSize),
                ("Art/Textures/Suffix.dds", 0, 2200, 600),
            ]);
        byte[] indexBin = BuildSyntheticBundle(indexRaw, oodleGranularity, fakeCodec, out _, out _);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 777UL);
        source.AddFile("Bundles2/_.index.bin", indexBin, steamChunkSize);
        source.AddFile("Bundles2/Art/Textures.bundle.bin", bundleBin, steamChunkSize);

        var manifest = await source.GetManifestAsync(238960, 238961, 777UL);
        var extractor = await Bundles2ChunkExtractor.OpenAsync(manifest, source, appId: 238960, fakeCodec);

        int decompCallsAfterIndex = fakeCodec.DecompressCallCount;
        byte[] extracted = await extractor.ExtractFileAsync("Art/Textures/Target.dds");
        Assert.Equal(expectedTarget, extracted);

        // Exactly 2 Oodle chunks (chunks 2 and 3) should have been decompressed for Target.dds!
        Assert.Equal(2, fakeCodec.DecompressCallCount - decompCallsAfterIndex);

        // Verify untouched tail Steam chunks (belonging exclusively to Oodle chunks 4 and 5) were NEVER fetched.
        var fetchedBundleChunks = source.FetchedChunkIndices["Bundles2/Art/Textures.bundle.bin"];
        int tailStartSteamChunk = (int)((oodleChunkFileOffsets[4] + steamChunkSize - 1) / steamChunkSize);
        int totalSteamChunks = (bundleBin.Length + steamChunkSize - 1) / steamChunkSize;
        Assert.True(tailStartSteamChunk < totalSteamChunks);
        for (int c = tailStartSteamChunk; c < totalSteamChunks; c++)
            Assert.DoesNotContain(c, fetchedBundleChunks);

        // Ensure oodleChunkFileLengths was used (suppresses unused warning and sanity checks layout).
        Assert.Equal(6, oodleChunkFileLengths.Length);
    }

    [Fact]
    public async Task DepotAssetDownloader_EnforcesMandatorySha256_CachesAndDeploysAndRestoresOnInstall()
    {
        byte[] targetBytes = Encoding.UTF8.GetBytes("verified-poe-asset-payload-12345");
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(targetBytes));
        string wrongSha = Convert.ToHexStringLower(SHA256.HashData("completely-different"u8));

        var builder = new SyntheticGgpkBuilder();
        byte[] ggpkBytes = builder.Build(targetBytes, new byte[2048], new byte[2048], out _, out _, out _, out _, chunkSize: 1024);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 888UL);
        source.AddFile("Content.ggpk", ggpkBytes, chunkSize: 1024);

        string localExileRoot = Path.Combine(_tempRoot, "checkout");
        string cacheDir = Path.Combine(_tempRoot, "depot-cache");
        Directory.CreateDirectory(Path.Combine(localExileRoot, "Client", "Mods", "demo-mod"));

        var cache = new DepotAssetCache(cacheDir);
        var downloader = new DepotAssetDownloader(cache);

        // 1. Mismatched SHA-256 MUST fail and write nothing to cache or Client/Mods/demo-mod/files/.
        var badAsset = new DepotAssetDeclaration(
            AppId: 238960,
            DepotId: 238961,
            ManifestId: "888",
            Container: DepotAssetContainer.Ggpk,
            SourcePath: "Art/Textures/Target.dds",
            TargetPath: "Mods/demo-mod/Target.dds",
            Sha256: wrongSha);

        var badResult = await downloader.DownloadAndDeployAsync(
            localExileRoot, "demo-mod", "Demo Mod", [badAsset], source);
        Assert.False(badResult.Succeeded);
        Assert.Equal(0, badResult.DeployedCount);
        Assert.False(cache.TryGetVerifiedPath(wrongSha, out _));
        Assert.False(File.Exists(Path.Combine(localExileRoot, "Client", "Mods", "demo-mod", "files", "Mods", "demo-mod", "Target.dds")));

        // 2. Matching SHA-256 succeeds, populates cache, and deploys to Client/Mods/demo-mod/files/.
        var goodAsset = badAsset with { Sha256 = expectedSha };
        var goodResult = await downloader.DownloadAndDeployAsync(
            localExileRoot, "demo-mod", "Demo Mod", [goodAsset], source);
        Assert.True(goodResult.Succeeded, goodResult.Message);
        Assert.Equal(1, goodResult.DownloadedCount);
        Assert.Equal(0, goodResult.CachedCount);
        Assert.Equal(1, goodResult.DeployedCount);
        Assert.True(cache.TryGetVerifiedPath(expectedSha, out _));

        string deployedPath = Path.Combine(localExileRoot, "Client", "Mods", "demo-mod", "files", "Mods", "demo-mod", "Target.dds");
        Assert.True(File.Exists(deployedPath));
        Assert.Equal(targetBytes, File.ReadAllBytes(deployedPath));

        // 3. Second call is a pure cache hit with ZERO Steam downloads.
        source.ResetCounters();
        var plan = downloader.Plan("demo-mod", "Demo Mod", [goodAsset]);
        Assert.True(plan.IsSatisfied);
        Assert.Single(plan.CachedAssets);
        Assert.Empty(plan.MissingAssets);

        var secondResult = await downloader.DownloadAndDeployAsync(
            localExileRoot, "demo-mod", "Demo Mod", [goodAsset], source);
        Assert.True(secondResult.Succeeded);
        Assert.Equal(0, secondResult.DownloadedCount);
        Assert.Equal(1, secondResult.CachedCount);
        Assert.Equal(0, source.ManifestCalls);
        Assert.Equal(0, source.TotalChunkDownloads);

        // 4. WaypointModInstaller automatically restores cached depotAssets into newly installed mod with zero network call.
        string pkgDir = Path.Combine(_tempRoot, "pkg-demo-mod");
        Directory.CreateDirectory(pkgDir);
        var manifestObj = new DualModManifest
        {
            Id = "demo-mod",
            Name = "Demo Mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["0.5.2-beta"],
            NativeClient = new NativeClientManifest
            {
                DepotAssets = [goodAsset]
            }
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifestObj.ToJson());

        string freshCheckout = Path.Combine(_tempRoot, "fresh-checkout");
        Directory.CreateDirectory(freshCheckout);
        var installer = new WaypointModInstaller();
        var installAudit = installer.Install(pkgDir, freshCheckout, new InstallOptions
        {
            DeployServerFiles = false,
            UpdateModState = false,
            RebuildMergedCache = false,
            IncludeLeceBridge = false,
            DepotAssetCacheDirectory = cacheDir,
        });
        Assert.True(installAudit.Succeeded, installAudit.FailureReason);
        string restoredPath = Path.Combine(freshCheckout, "Client", "Mods", "demo-mod", "files", "Mods", "demo-mod", "Target.dds");
        Assert.True(File.Exists(restoredPath));
        Assert.Equal(targetBytes, File.ReadAllBytes(restoredPath));

        // 5. Parked mod (files.off/) deploys into files.off/.
        string parkedCheckout = Path.Combine(_tempRoot, "parked-checkout");
        Directory.CreateDirectory(Path.Combine(parkedCheckout, "Client", "Mods", "demo-mod", "files.off"));
        string parkedDest = cache.DeployVerifiedAsset(parkedCheckout, "demo-mod", goodAsset);
        Assert.Contains("files.off", parkedDest, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(targetBytes, File.ReadAllBytes(parkedDest));
    }

    [Fact]
    public void SteamChunkAuthStore_SaveLoadClearRoundTrip()
    {
        string authPath = Path.Combine(_tempRoot, "auth", "steam-chunk-auth.dat");
        var store = new SteamChunkAuthStore(authPath);

        Assert.False(store.HasSavedCredentials);
        Assert.Null(store.Load());

        var creds = new SteamChunkCredentials("exile_player", "super-secret-refresh-token-xyz");
        Assert.DoesNotContain("super-secret-refresh-token-xyz", creds.ToString(), StringComparison.Ordinal);

        store.Save(creds);
        Assert.True(store.HasSavedCredentials);
        Assert.True(File.Exists(authPath));

        if (OperatingSystem.IsWindows())
        {
            string rawOnDisk = Encoding.UTF8.GetString(File.ReadAllBytes(authPath));
            Assert.DoesNotContain("super-secret-refresh-token-xyz", rawOnDisk, StringComparison.Ordinal);
        }

        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal(creds.AccountName, loaded!.AccountName);
        Assert.Equal(creds.RefreshToken, loaded.RefreshToken);

        store.Clear();
        Assert.False(File.Exists(authPath));
        Assert.Null(store.Load());
    }

    [Fact]
    public void DepotAssetLaunchCheck_RestoresCached_ReportsMissingRequired_IgnoresOptionalAndDisabled()
    {
        byte[] cachedBytes = Encoding.UTF8.GetBytes("cached-required-asset");
        string cachedSha = Convert.ToHexStringLower(SHA256.HashData(cachedBytes));
        string missingRequiredSha = Convert.ToHexStringLower(SHA256.HashData("missing-required"u8));
        string missingOptionalSha = Convert.ToHexStringLower(SHA256.HashData("missing-optional"u8));
        string disabledModSha = Convert.ToHexStringLower(SHA256.HashData("disabled-mod-asset"u8));

        string checkout = Path.Combine(_tempRoot, "launch-check-checkout");
        string cacheDir = Path.Combine(_tempRoot, "launch-check-cache");
        var cache = new DepotAssetCache(cacheDir);
        cache.StoreVerified(cachedBytes, cachedSha);

        var installer = new WaypointModInstaller();

        // Mod 1 (enabled): 1 cached required asset (undeployed) + 1 missing required asset + 1 missing optional asset.
        InstallTestMod(installer, checkout, cacheDir, "mod-missing-req", "Missing Req Mod", enabled: true,
            [
                new DepotAssetDeclaration(238960, 238961, "1001", DepotAssetContainer.Bundles2, "Art/Cached.dds", "Mods/mod-missing-req/Cached.dds", cachedSha, EstimatedBytes: 4096, Optional: false),
                new DepotAssetDeclaration(238960, 238961, "1001", DepotAssetContainer.Bundles2, "Art/Req.dds", "Mods/mod-missing-req/Req.dds", missingRequiredSha, EstimatedBytes: 65536, Optional: false),
                new DepotAssetDeclaration(238960, 238961, "1002", DepotAssetContainer.Ggpk, "Audio/Opt.ogg", "Mods/mod-missing-req/Opt.ogg", missingOptionalSha, EstimatedBytes: 12000, Optional: true),
            ]);
        // Delete the deployed cached file to prove CheckEnabledMods silently restores it from cache.
        string cachedDeployedPath = Path.Combine(checkout, "Client", "Mods", "mod-missing-req", "files", "Mods", "mod-missing-req", "Cached.dds");
        Assert.True(File.Exists(cachedDeployedPath));
        File.Delete(cachedDeployedPath);

        // Mod 2 (enabled): only missing an Optional == true asset -> must NOT be reported as missing required.
        InstallTestMod(installer, checkout, cacheDir, "mod-optional-only", "Optional Only Mod", enabled: true,
            [
                new DepotAssetDeclaration(238960, 238961, "2001", DepotAssetContainer.Bundles2, "Art/OptOnly.dds", "Mods/mod-optional-only/OptOnly.dds", missingOptionalSha, EstimatedBytes: 8192, Optional: true),
            ]);

        // Mod 3 (disabled): missing a required asset -> must be ignored because the mod is disabled.
        InstallTestMod(installer, checkout, cacheDir, "mod-disabled", "Disabled Mod", enabled: false,
            [
                new DepotAssetDeclaration(238960, 238961, "3001", DepotAssetContainer.Ggpk, "Art/Disabled.dds", "Mods/mod-disabled/Disabled.dds", disabledModSha, EstimatedBytes: 32768, Optional: false),
            ]);

        var result = DepotAssetLaunchCheck.CheckEnabledMods(checkout, modFolder: null, cache: cache);

        // Cached file was silently restored back onto disk.
        Assert.Equal(1, result.RestoredCount);
        Assert.True(File.Exists(cachedDeployedPath));
        Assert.Equal(cachedBytes, File.ReadAllBytes(cachedDeployedPath));

        // Only mod-missing-req is reported, and only its missing required asset (not the optional one).
        Assert.True(result.HasMissingRequired);
        var missingMod = Assert.Single(result.MissingMods);
        Assert.Equal("mod-missing-req", missingMod.ModId);
        Assert.Equal("Missing Req Mod", missingMod.ModName);
        var missingAsset = Assert.Single(missingMod.MissingRequiredAssets);
        Assert.Equal("Mods/mod-missing-req/Req.dds", missingAsset.TargetPath);
        Assert.Equal(65536L, missingMod.Plan.TotalEstimatedBytes);
        Assert.Single(missingMod.Plan.Groups);
    }

    [Fact]
    public void DepotAssetPromptFormatter_FormatsBytesAndManifestSummaries()
    {
        Assert.Equal("0 B", DepotAssetPromptFormatter.FormatBytes(-5));
        Assert.Equal("0 B", DepotAssetPromptFormatter.FormatBytes(0));
        Assert.Equal("512 B", DepotAssetPromptFormatter.FormatBytes(512));
        Assert.Equal("1.5 KB", DepotAssetPromptFormatter.FormatBytes(1536));
        Assert.Equal("2.5 MB", DepotAssetPromptFormatter.FormatBytes(2621440));
        Assert.Equal("1.50 GB", DepotAssetPromptFormatter.FormatBytes(1610612736L));

        Assert.Equal("1.0 KB", DepotAssetPromptFormatter.FormatEstimatedSize(1024));
        Assert.NotEmpty(DepotAssetPromptFormatter.FormatEstimatedSize(0));

        string sha = Convert.ToHexStringLower(SHA256.HashData("fmt"u8));
        var g1 = new DepotManifestGroup(238960, 238961, 999UL, [new DepotAssetDeclaration(238960, 238961, "999", DepotAssetContainer.Bundles2, "a", "b", sha)]);
        var g2 = new DepotManifestGroup(238960, 238961, 111UL, [new DepotAssetDeclaration(238960, 238961, "111", DepotAssetContainer.Ggpk, "c", "d", sha)]);

        Assert.Equal("App 238960 / Depot 238961 / Manifest 999", DepotAssetPromptFormatter.FormatManifestLine(g1));

        var planA = new DepotAssetPlan("mod-a", "Mod A", [], [g1.Assets[0], g2.Assets[0]], [g1, g2], 4096);
        var planB = new DepotAssetPlan("mod-b", "Mod B", [], [g1.Assets[0]], [g1], 1024);

        var singleLines = DepotAssetPromptFormatter.FormatManifestLines(planA);
        Assert.Equal(
            [
                "App 238960 / Depot 238961 / Manifest 111",
                "App 238960 / Depot 238961 / Manifest 999",
            ],
            singleLines);

        var combinedLines = DepotAssetPromptFormatter.FormatManifestLines([planA, planB]);
        Assert.Equal(2, combinedLines.Count);
        Assert.Equal("App 238960 / Depot 238961 / Manifest 111", combinedLines[0]);
        Assert.Equal("App 238960 / Depot 238961 / Manifest 999", combinedLines[1]);

        var qr = SteamQrEncoder.Encode("https://s.team/q/1/1234567890");
        Assert.True(qr.Length >= 21);
        Assert.All(qr, row => Assert.Equal(qr.Length, row.Length));
    }

    [Fact]
    public void ManifestValidation_EnforcesPay003AndCnf002ForDepotAssetsTargetPath()
    {
        string sha = Convert.ToHexStringLower(SHA256.HashData("stock-override"u8));

        // 1. Un-namespaced depotAssets targetPath without nativeClient.replaces -> PAY003 error.
        var unnamespaced = new DualModManifest
        {
            Id = "override-mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["0.5.2-beta"],
            NativeClient = new NativeClientManifest
            {
                DepotAssets =
                [
                    new DepotAssetDeclaration(238960, 238961, "1001", DepotAssetContainer.Bundles2,
                        "Art/Textures/StockUi.dds", "Art/Textures/StockUi.dds", sha)
                ]
            }
        };
        var reportFail = DualModPackageValidator.ValidateManifest(unnamespaced);
        Assert.False(reportFail.IsValid);
        Assert.Contains(reportFail.Errors, d => d.Code == "PAY003");

        // 2. Declaring the path in nativeClient.replaces passes manifest & package validation (no PAY002/PAY005).
        var declared = unnamespaced with
        {
            NativeClient = unnamespaced.NativeClient! with { Replaces = ["Art/Textures/StockUi.dds"] }
        };
        var reportPass = DualModPackageValidator.ValidateManifest(declared);
        Assert.True(reportPass.IsValid, string.Join("; ", reportPass.Errors.Select(e => $"{e.Code}: {e.Message}")));

        string pkgDir = Path.Combine(_tempRoot, "pkg-override-mod");
        Directory.CreateDirectory(pkgDir);
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), declared.ToJson());
        var pkgReport = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.True(pkgReport.IsValid, string.Join("; ", pkgReport.Errors.Select(e => $"{e.Code}: {e.Message}")));

        // 3. Cross-mod conflict detection (CNF002) catches depotAssets vs depotAssets and depotAssets vs replaces.
        var modB = new DualModManifest
        {
            Id = "other-mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["0.5.2-beta"],
            NativeClient = new NativeClientManifest
            {
                Replaces = ["Art/Textures/StockUi.dds"],
                DepotAssets =
                [
                    new DepotAssetDeclaration(238960, 238961, "1001", DepotAssetContainer.Bundles2,
                        "Art/Textures/StockUi.dds", "Art/Textures/StockUi.dds", sha)
                ]
            }
        };
        var conflicts = DualModPackageValidator.DetectConflicts([unnamespaced, modB]);
        Assert.Contains(conflicts, c => c.Code == "CNF002" && c.Resource.Equals("Art/Textures/StockUi.dds", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Mods/m/foo.")]
    [InlineData("Mods/m/foo ")]
    [InlineData("Mods/m/ CON.dds")]
    [InlineData("Mods/m/CON.dds")]
    [InlineData("Mods/m/nul")]
    [InlineData("Mods/m/COM1.bin")]
    [InlineData("Mods/m/LPT9.dds")]
    [InlineData("Mods/m/a\0b.dds")]
    [InlineData("Mods/m/bad<name>.dds")]
    public void IsSafeRelativeVirtualPath_RejectsTrailingDotsSpacesControlCharsAndDosDevices(string badPath)
    {
        Assert.False(DualModPackageValidator.IsSafeRelativeVirtualPath(badPath));

        string sha = Convert.ToHexStringLower(SHA256.HashData("x"u8));
        var manifest = new DualModManifest
        {
            Id = "m",
            Version = "1.0.0",
            CompatibleClientVersions = ["0.5.2-beta"],
            NativeClient = new NativeClientManifest
            {
                DepotAssets =
                [
                    new DepotAssetDeclaration(238960, 238961, "1001", DepotAssetContainer.Bundles2,
                        "Art/ok.dds", badPath, sha)
                ]
            }
        };
        var report = DualModPackageValidator.ValidateManifest(manifest);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, d => d.Code == "DEP006");
    }

    [Fact]
    public void EstimatedBytes_SaturatesInsteadOfOverflowing()
    {
        string shaA = Convert.ToHexStringLower(SHA256.HashData("big-a"u8));
        string shaB = Convert.ToHexStringLower(SHA256.HashData("big-b"u8));
        DepotAssetDeclaration[] assets =
        [
            new(238960, 238961, "1001", DepotAssetContainer.Bundles2, "Art/a.dds", "Mods/big/a.dds", shaA, EstimatedBytes: long.MaxValue),
            new(238960, 238961, "1001", DepotAssetContainer.Bundles2, "Art/b.dds", "Mods/big/b.dds", shaB, EstimatedBytes: long.MaxValue),
        ];

        Assert.Equal(long.MaxValue, DepotAssetPromptFormatter.SumBytes([long.MaxValue, long.MaxValue]));

        var cache = new DepotAssetCache(Path.Combine(_tempRoot, "sat-cache"));
        var downloader = new DepotAssetDownloader(cache);
        var plan = downloader.Plan("big", "Big Mod", assets);
        Assert.Equal(long.MaxValue, plan.TotalEstimatedBytes);

        var (_, checkPlan) = DepotAssetLaunchCheck.CheckMod(_tempRoot, "big", "Big Mod", assets, cache);
        Assert.Equal(long.MaxValue, checkPlan.TotalEstimatedBytes);
        Assert.NotEmpty(DepotAssetPromptFormatter.FormatEstimatedSize(checkPlan.TotalEstimatedBytes));
    }

    [Fact]
    public async Task DepotFileRangeReader_RejectsOverlappingChunkGapAndRefetchesCorruptDiskCache()
    {
        // 1. Overlapping chunks [0, 100) + [0, 100) with a gap at [100, 200) must throw InvalidDataException.
        byte[] chunkData = Enumerable.Repeat((byte)0x42, 100).ToArray();
        byte[] idA = SHA1.HashData("chunk-a"u8);
        byte[] idB = SHA1.HashData("chunk-b"u8);
        var overlapFile = new DepotFileDescriptor(
            "test.bin",
            200,
            [
                new DepotChunkDescriptor(idA, Offset: 0, CompressedLength: 100, UncompressedLength: 100),
                new DepotChunkDescriptor(idB, Offset: 0, CompressedLength: 100, UncompressedLength: 100),
            ]);
        var overlapSource = new SingleChunkMapSource(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [Convert.ToHexStringLower(idA)] = chunkData,
            [Convert.ToHexStringLower(idB)] = chunkData,
        });
        var overlapReader = new DepotFileRangeReader(overlapSource, 238960, 238961, 1UL, overlapFile);
        await Assert.ThrowsAsync<InvalidDataException>(() => overlapReader.ReadRangeAsync(0, 200));

        // 2. Corrupt disk-cached chunk (same length, bad Adler32 checksum) is deleted and re-fetched.
        byte[] goodBytes = Encoding.UTF8.GetBytes("valid-depot-chunk-payload-for-adler32-check");
        uint goodChecksum = DepotFileRangeReader.ComputeSteamAdler32(goodBytes);
        byte[] chunkId = SHA1.HashData("good-chunk"u8);
        string hex = Convert.ToHexStringLower(chunkId);

        string chunkCacheRoot = Path.Combine(_tempRoot, "chunk-cache");
        string chunkDir = Path.Combine(chunkCacheRoot, "238961", "99");
        Directory.CreateDirectory(chunkDir);
        byte[] corruptBytes = Enumerable.Repeat((byte)0xFF, goodBytes.Length).ToArray();
        File.WriteAllBytes(Path.Combine(chunkDir, hex), corruptBytes);

        var singleFile = new DepotFileDescriptor(
            "good.bin",
            (ulong)goodBytes.Length,
            [new DepotChunkDescriptor(chunkId, 0, (uint)goodBytes.Length, (uint)goodBytes.Length, goodChecksum)]);
        var mapSource = new SingleChunkMapSource(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [hex] = goodBytes,
        });
        var reader = new DepotFileRangeReader(mapSource, 238960, 238961, 99UL, singleFile, chunkCacheRoot);
        byte[] read = await reader.ReadRangeAsync(0, goodBytes.Length);
        Assert.Equal(goodBytes, read);
        Assert.Equal(1, mapSource.DownloadCalls);
        Assert.Equal(goodBytes, File.ReadAllBytes(Path.Combine(chunkDir, hex)));
    }

    [Theory]
    [InlineData(2048, 2, 0)]
    [InlineData(2048, 3, 1_500_000_000)]
    [InlineData(1024, 2, 2048)]
    public async Task Bundles2ChunkExtractor_RejectsInvalidGranularity(int decompressedSize, int chunkCount, int granularity)
    {
        byte[] badIndex = new byte[Bundles2ChunkExtractor.BundleFixedHeaderSize + (chunkCount * 4)];
        BinaryPrimitives.WriteInt32LittleEndian(badIndex.AsSpan(0, 4), decompressedSize);
        BinaryPrimitives.WriteInt32LittleEndian(badIndex.AsSpan(36, 4), chunkCount);
        BinaryPrimitives.WriteInt32LittleEndian(badIndex.AsSpan(40, 4), granularity);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 404UL);
        source.AddFile("Bundles2/_.index.bin", badIndex, chunkSize: 1024);
        var manifest = await source.GetManifestAsync(238960, 238961, 404UL);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Bundles2ChunkExtractor.OpenAsync(manifest, source, 238960, new FakeOodleDecompressor()));
    }

    [Fact]
    public void DepotAssetLaunchCheck_HasMissingDepotAssetsFast_IsReadOnly()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("fast-check-asset");
        string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string checkout = Path.Combine(_tempRoot, "fast-checkout");
        string cacheDir = Path.Combine(_tempRoot, "fast-cache");
        var cache = new DepotAssetCache(cacheDir);
        cache.StoreVerified(bytes, sha);

        string modDir = Path.Combine(checkout, "Client", "Mods", "fast-mod");
        Directory.CreateDirectory(modDir);
        DepotAssetDeclaration[] assets =
        [
            new(238960, 238961, "1001", DepotAssetContainer.Bundles2, "Art/a.dds", "Mods/fast-mod/a.dds", sha)
        ];

        Assert.True(DepotAssetLaunchCheck.HasMissingDepotAssetsFast(checkout, "fast-mod", assets));
        Assert.False(File.Exists(Path.Combine(modDir, "files", "Mods", "fast-mod", "a.dds")));
    }

    [Theory]
    [InlineData("Mods/m/CON .txt")]
    [InlineData("Mods/m/NUL .bin")]
    [InlineData("Mods/m/COM1 .png")]
    [InlineData("Mods/m/CONIN$.txt")]
    [InlineData("Mods/m/CONOUT$.dds")]
    [InlineData("Mods/m/bad\u0085ctrl.dds")]
    [InlineData("Mods/m/bad\u009Fctrl.dds")]
    [InlineData("Mods/m/bidi\u202Eoverride.dds")]
    [InlineData("Mods/m/bidi\u2066isolate.dds")]
    [InlineData("Mods/m/tag\U000E0001.dds")]
    public void IsSafeRelativeVirtualPath_RejectsPaddedDosDevicesC1ControlsAndBidiFormatChars(string badPath)
    {
        Assert.False(DualModPackageValidator.IsSafeRelativeVirtualPath(badPath));
    }

    [Fact]
    public async Task DepotFileRangeReader_PrefixMaxEndFindsEarlierSpanningOverlappingChunk()
    {
        // Chunk 0 spans [0, 1000); Chunk 1 is nested [100, 200). Reading [500, 600) must find Chunk 0!
        byte[] spanData = Enumerable.Range(0, 1000).Select(i => (byte)(i & 0xFF)).ToArray();
        byte[] nestedData = Enumerable.Repeat((byte)0xAA, 100).ToArray();
        byte[] idSpan = SHA1.HashData("span-chunk"u8);
        byte[] idNested = SHA1.HashData("nested-chunk"u8);

        var file = new DepotFileDescriptor(
            "overlap.bin",
            1000,
            [
                new DepotChunkDescriptor(idSpan, Offset: 0, CompressedLength: 1000, UncompressedLength: 1000, DepotFileRangeReader.ComputeSteamAdler32(spanData)),
                new DepotChunkDescriptor(idNested, Offset: 100, CompressedLength: 100, UncompressedLength: 100, DepotFileRangeReader.ComputeSteamAdler32(nestedData)),
            ]);

        var source = new SingleChunkMapSource(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [Convert.ToHexStringLower(idSpan)] = spanData,
            [Convert.ToHexStringLower(idNested)] = nestedData,
        });

        var reader = new DepotFileRangeReader(source, 238960, 238961, 10UL, file);
        byte[] slice = await reader.ReadRangeAsync(500, 100);
        Assert.Equal(spanData.AsSpan(500, 100).ToArray(), slice);
    }

    [Fact]
    public async Task DepotFileRangeReader_RejectsFreshlyDownloadedBadAdler32WithoutCaching()
    {
        byte[] expectedBytes = Encoding.UTF8.GetBytes("expected-good-chunk-content");
        byte[] badBytes = Enumerable.Repeat((byte)0xEE, expectedBytes.Length).ToArray();
        uint expectedChecksum = DepotFileRangeReader.ComputeSteamAdler32(expectedBytes);
        byte[] chunkId = SHA1.HashData("bad-adler-chunk"u8);
        string hex = Convert.ToHexStringLower(chunkId);

        string chunkCacheRoot = Path.Combine(_tempRoot, "bad-adler-cache");
        var file = new DepotFileDescriptor(
            "bad.bin",
            (ulong)expectedBytes.Length,
            [new DepotChunkDescriptor(chunkId, 0, (uint)expectedBytes.Length, (uint)expectedBytes.Length, expectedChecksum)]);

        var source = new SingleChunkMapSource(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            [hex] = badBytes,
        });

        var reader = new DepotFileRangeReader(source, 238960, 238961, 77UL, file, chunkCacheRoot);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadRangeAsync(0, expectedBytes.Length));
        Assert.False(File.Exists(Path.Combine(chunkCacheRoot, "238961", "77", hex)));

        // Second read must hit source again (proving the corrupt chunk was NOT placed in memory cache).
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadRangeAsync(0, expectedBytes.Length));
        Assert.Equal(2, source.DownloadCalls);
    }

    [Fact]
    public async Task Bundles2ChunkExtractor_RejectsMalformedHugeBundleCountBeforeAllocation()
    {
        // Uncompressed index payload with bundleCount = 1_000_000 in only 8 bytes (chunkSize == decompSize -> stored raw).
        byte[] rawIndex = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(rawIndex.AsSpan(0, 4), 1_000_000);

        byte[] bundle = new byte[Bundles2ChunkExtractor.BundleFixedHeaderSize + 4 + rawIndex.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(0, 4), rawIndex.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(36, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(40, 4), rawIndex.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(Bundles2ChunkExtractor.BundleFixedHeaderSize, 4), rawIndex.Length);
        Buffer.BlockCopy(rawIndex, 0, bundle, Bundles2ChunkExtractor.BundleFixedHeaderSize + 4, rawIndex.Length);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 505UL);
        source.AddFile("Bundles2/_.index.bin", bundle, chunkSize: 1024);
        var manifest = await source.GetManifestAsync(238960, 238961, 505UL);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Bundles2ChunkExtractor.OpenAsync(manifest, source, 238960, new FakeOodleDecompressor()));
    }

    [Fact]
    public void DepotAssetCache_TryGetVerifiedPath_DeletesCorruptCachedEntry()
    {
        byte[] goodBytes = Encoding.UTF8.GetBytes("good-cached-asset-bytes");
        string sha = Convert.ToHexStringLower(SHA256.HashData(goodBytes));

        string cacheDir = Path.Combine(_tempRoot, "corrupt-delete-cache");
        var cache = new DepotAssetCache(cacheDir);
        string cachedPath = cache.StoreVerified(goodBytes, sha);
        Assert.True(File.Exists(cachedPath));

        // Tamper with the cached file on disk.
        File.WriteAllBytes(cachedPath, Encoding.UTF8.GetBytes("tampered-corrupt-bytes"));
        Assert.False(cache.TryGetVerifiedPath(sha, out _));
        Assert.False(File.Exists(cachedPath));
    }

    [Fact]
    public void SteamChunkAuthStore_Load_RejectsOversizedAndEmptyFiles()
    {
        string authPath = Path.Combine(_tempRoot, "auth-bounds", "steam-chunk-auth.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(authPath)!);
        var store = new SteamChunkAuthStore(authPath);

        // Oversized file (> 64 KiB) is rejected via bounded stream read.
        File.WriteAllBytes(authPath, new byte[SteamChunkAuthStore.MaxCredentialFileBytes + 1024]);
        Assert.Null(store.Load());

        // Empty file (0 bytes) is also rejected.
        File.WriteAllBytes(authPath, []);
        Assert.Null(store.Load());
    }

    [Fact]
    public void NodeOodleDecompressor_ResolveNodeExecutable_RejectsDriveRelativeAndPrefersExe()
    {
        Assert.Throws<ArgumentException>(() => NodeOodleDecompressor.ResolveNodeExecutable("../node"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<ArgumentException>(() => NodeOodleDecompressor.ResolveNodeExecutable("C:node.exe"));
            Assert.Throws<ArgumentException>(() => NodeOodleDecompressor.ResolveNodeExecutable(@"\foo\node.exe"));
        }

        // Drive-relative / relative PATH entries are skipped.
        string dirBare = Path.Combine(_tempRoot, "path-bare");
        string dirExe = Path.Combine(_tempRoot, "path-exe");
        Directory.CreateDirectory(dirBare);
        Directory.CreateDirectory(dirExe);

        string fakeBare = Path.Combine(dirBare, "fakenode");
        string fakeExe = Path.Combine(dirExe, "fakenode.exe");
        File.WriteAllBytes(fakeBare, []);
        File.WriteAllBytes(fakeExe, []);

        Assert.Throws<FileNotFoundException>(() =>
            NodeOodleDecompressor.ResolveNodeExecutable("fakenode", pathEnvOverride: @"\foo" + Path.PathSeparator + "relative-dir"));

        string pathEnv = string.Join(Path.PathSeparator, [@"\foo", dirBare, dirExe]);
        string resolved = NodeOodleDecompressor.ResolveNodeExecutable("fakenode", pathEnvOverride: pathEnv);
        if (OperatingSystem.IsWindows())
            Assert.Equal(Path.GetFullPath(fakeExe), resolved);
        else
            Assert.Equal(Path.GetFullPath(fakeBare), resolved);
    }

    private sealed class SingleChunkMapSource(Dictionary<string, byte[]> chunks) : IDepotChunkSource
    {
        public int DownloadCalls { get; private set; }

        public Task<DepotManifestDescriptor> GetManifestAsync(uint appId, uint depotId, ulong manifestId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<byte[]> DownloadChunkAsync(uint appId, uint depotId, ulong manifestId, DepotChunkDescriptor chunk, CancellationToken ct = default)
        {
            DownloadCalls++;
            return Task.FromResult(chunks[chunk.ChunkIdHex].ToArray());
        }
    }

    private void InstallTestMod(
        WaypointModInstaller installer,
        string checkout,
        string cacheDir,
        string id,
        string name,
        bool enabled,
        IReadOnlyList<DepotAssetDeclaration> depotAssets)
    {
        string pkgDir = Path.Combine(_tempRoot, "pkg-" + id);
        Directory.CreateDirectory(pkgDir);
        var manifest = new DualModManifest
        {
            Id = id,
            Name = name,
            Version = "1.0.0",
            Enabled = enabled,
            CompatibleClientVersions = ["0.5.2-beta"],
            NativeClient = new NativeClientManifest
            {
                DepotAssets = depotAssets
            }
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        var audit = installer.Install(pkgDir, checkout, new InstallOptions
        {
            DeployServerFiles = true,
            UpdateModState = true,
            EnableOnInstall = enabled,
            RebuildMergedCache = false,
            IncludeLeceBridge = false,
            DepotAssetCacheDirectory = cacheDir,
        });
        Assert.True(audit.Succeeded, audit.FailureReason);
    }

    // --- Synthetic fixture helpers ---

    private sealed class FakeOodleDecompressor : IOodleDecompressor
    {
        public int DecompressCallCount { get; private set; }

        public static byte[] CompressFake(ReadOnlySpan<byte> raw)
        {
            // Prefix 1-byte marker 0xEE and XOR payload with 0x5A so compressed.Length != raw.Length.
            byte[] comp = new byte[raw.Length + 1];
            comp[0] = 0xEE;
            for (int i = 0; i < raw.Length; i++)
                comp[i + 1] = (byte)(raw[i] ^ 0x5A);
            return comp;
        }

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int uncompressedSize, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            DecompressCallCount++;
            if (compressed.Length != uncompressedSize + 1 || compressed[0] != 0xEE)
                throw new InvalidDataException("Invalid fake Oodle chunk.");

            byte[] raw = new byte[uncompressedSize];
            for (int i = 0; i < uncompressedSize; i++)
                raw[i] = (byte)(compressed[i + 1] ^ 0x5A);
            return raw;
        }

        public void Dispose() { }
    }

    private sealed class FakeDepotChunkSource(uint depotId, ulong manifestId) : IDepotChunkSource
    {
        private readonly Dictionary<string, (DepotFileDescriptor Desc, Dictionary<string, (int Index, byte[] Data)> Chunks)> _files =
            new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, HashSet<int>> FetchedChunkIndices { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ManifestCalls { get; private set; }
        public int TotalChunkDownloads { get; private set; }

        public void ResetCounters()
        {
            ManifestCalls = 0;
            TotalChunkDownloads = 0;
            FetchedChunkIndices.Clear();
        }

        public void AddFile(string fileName, byte[] fullContent, int chunkSize)
        {
            var descriptors = new List<DepotChunkDescriptor>();
            var chunkMap = new Dictionary<string, (int, byte[])>(StringComparer.OrdinalIgnoreCase);

            int idx = 0;
            for (int offset = 0; offset < fullContent.Length; offset += chunkSize, idx++)
            {
                int len = Math.Min(chunkSize, fullContent.Length - offset);
                byte[] slice = new byte[len];
                Buffer.BlockCopy(fullContent, offset, slice, 0, len);
                byte[] id = SHA1.HashData(Encoding.UTF8.GetBytes($"{fileName}:{idx}:{offset}"));
                var desc = new DepotChunkDescriptor(id, (ulong)offset, (uint)len, (uint)len);
                descriptors.Add(desc);
                chunkMap[desc.ChunkIdHex] = (idx, slice);
            }

            _files[fileName] = (new DepotFileDescriptor(fileName, (ulong)fullContent.Length, descriptors), chunkMap);
        }

        public Task<DepotManifestDescriptor> GetManifestAsync(uint appId, uint reqDepotId, ulong reqManifestId, CancellationToken ct = default)
        {
            ManifestCalls++;
            if (reqDepotId != depotId || reqManifestId != manifestId)
                throw new FileNotFoundException($"Manifest {reqDepotId}/{reqManifestId} not found in fake source.");

            var files = _files.Values.Select(v => v.Desc).ToList();
            return Task.FromResult(new DepotManifestDescriptor(depotId, manifestId, files));
        }

        public Task<byte[]> DownloadChunkAsync(uint appId, uint reqDepotId, ulong reqManifestId, DepotChunkDescriptor chunk, CancellationToken ct = default)
        {
            TotalChunkDownloads++;
            foreach (var (fileName, entry) in _files)
            {
                if (entry.Chunks.TryGetValue(chunk.ChunkIdHex, out var found))
                {
                    if (!FetchedChunkIndices.TryGetValue(fileName, out var set))
                    {
                        set = [];
                        FetchedChunkIndices[fileName] = set;
                    }
                    set.Add(found.Index);
                    return Task.FromResult(found.Data.ToArray());
                }
            }

            throw new FileNotFoundException($"Chunk {chunk.ChunkIdHex} not found in fake source.");
        }
    }

    private static byte[] BuildSyntheticBundle(
        byte[] rawContent,
        int granularity,
        FakeOodleDecompressor _,
        out long[] chunkFileOffsets,
        out int[] chunkFileLengths)
    {
        int chunkCount = (rawContent.Length + granularity - 1) / granularity;
        var compressedChunks = new List<byte[]>(chunkCount);
        for (int i = 0; i < chunkCount; i++)
        {
            int off = i * granularity;
            int len = Math.Min(granularity, rawContent.Length - off);
            compressedChunks.Add(FakeOodleDecompressor.CompressFake(rawContent.AsSpan(off, len)));
        }

        int headerSize = Bundles2ChunkExtractor.BundleFixedHeaderSize + (chunkCount * 4);
        int totalSize = headerSize + compressedChunks.Sum(c => c.Length);
        byte[] buf = new byte[totalSize];

        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), rawContent.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(36, 4), chunkCount);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(40, 4), granularity);

        chunkFileOffsets = new long[chunkCount];
        chunkFileLengths = new int[chunkCount];
        int dataCursor = headerSize;
        for (int i = 0; i < chunkCount; i++)
        {
            byte[] comp = compressedChunks[i];
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(Bundles2ChunkExtractor.BundleFixedHeaderSize + (i * 4), 4), comp.Length);
            chunkFileOffsets[i] = dataCursor;
            chunkFileLengths[i] = comp.Length;
            Buffer.BlockCopy(comp, 0, buf, dataCursor, comp.Length);
            dataCursor += comp.Length;
        }

        return buf;
    }

    private static byte[] BuildSyntheticBundles2Index(
        string[] bundleNames,
        (string Path, int BundleIdx, int Offset, int Size)[] files)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(bundleNames.Length);
        foreach (string name in bundleNames)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            bw.Write(nameBytes.Length);
            bw.Write(nameBytes);
            bw.Write(0); // uncompressed size
        }

        bw.Write(files.Length);
        foreach (var (path, bundleIdx, offset, size) in files)
        {
            bw.Write(Bundles2ChunkExtractor.HashBundlePath(path));
            bw.Write(bundleIdx);
            bw.Write(offset);
            bw.Write(size);
        }

        bw.Flush();
        return ms.ToArray();
    }

    private sealed class SyntheticGgpkBuilder
    {
        public byte[] Build(
            byte[] targetPayload,
            byte[] unusedSiblingPayload,
            byte[] unusedSameDirPayload,
            out int unusedSiblingStartChunk,
            out int unusedSiblingEndChunk,
            out int unusedSameDirStartChunk,
            out int unusedSameDirEndChunk,
            int chunkSize)
        {
            using var ms = new MemoryStream();

            // Reserve 28 bytes at offset 0 for GGPK root header (12 + 2*8).
            ms.Write(new byte[28]);

            // Place UnusedSibling subtree in distant chunks (starting at 8 * chunkSize).
            PadTo(ms, 8 * chunkSize);
            long unusedSiblingFileOffset = ms.Position;
            WriteFileRecord(ms, "BigUnused.bin", unusedSiblingPayload);
            long unusedSiblingDirOffset = ms.Position;
            WritePdirRecord(ms, "UnusedSibling", [("BigUnused.bin", (ulong)unusedSiblingFileOffset)]);
            unusedSiblingStartChunk = (int)(unusedSiblingFileOffset / chunkSize);
            unusedSiblingEndChunk = (int)((ms.Position - 1) / chunkSize);

            // Place Art/Textures/Target.dds in chunks starting at 20 * chunkSize.
            PadTo(ms, 20 * chunkSize);
            long targetFileOffset = ms.Position;
            WriteFileRecord(ms, "Target.dds", targetPayload);

            // Place Art/Textures/Other.dds far away in chunks starting at 30 * chunkSize.
            PadTo(ms, 30 * chunkSize);
            long otherFileOffset = ms.Position;
            WriteFileRecord(ms, "Other.dds", unusedSameDirPayload);
            unusedSameDirStartChunk = (int)(otherFileOffset / chunkSize);
            unusedSameDirEndChunk = (int)((ms.Position - 1) / chunkSize);

            // Place Textures PDIR, Art PDIR, and Root PDIR in their own chunks past Other.dds.
            PadTo(ms, 36 * chunkSize);
            long texturesDirOffset = ms.Position;
            WritePdirRecord(ms, "Textures", [
                ("Other.dds", (ulong)otherFileOffset),
                ("Target.dds", (ulong)targetFileOffset),
            ]);

            PadTo(ms, 38 * chunkSize);
            long artDirOffset = ms.Position;
            WritePdirRecord(ms, "Art", [("Textures", (ulong)texturesDirOffset)]);

            PadTo(ms, 40 * chunkSize);
            long rootPdirOffset = ms.Position;
            WritePdirRecord(ms, "", [
                ("UnusedSibling", (ulong)unusedSiblingDirOffset),
                ("Art", (ulong)artDirOffset),
            ]);

            // Write GGPK root record at offset 0 referencing rootPdirOffset (and 0 for FREE).
            ms.Position = 0;
            byte[] ggpkHead = new byte[28];
            BinaryPrimitives.WriteUInt32LittleEndian(ggpkHead.AsSpan(0, 4), 28);
            Encoding.ASCII.GetBytes("GGPK", ggpkHead.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(ggpkHead.AsSpan(8, 4), 2);
            BinaryPrimitives.WriteUInt64LittleEndian(ggpkHead.AsSpan(12, 8), (ulong)rootPdirOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(ggpkHead.AsSpan(20, 8), 0);
            ms.Write(ggpkHead);

            return ms.ToArray();
        }

        private static void PadTo(MemoryStream ms, long targetOffset)
        {
            if (ms.Position < targetOffset)
            {
                ms.Position = targetOffset;
                if (ms.Length < targetOffset)
                    ms.SetLength(targetOffset);
            }
        }

        private static void WritePdirRecord(MemoryStream ms, string name, (string ChildName, ulong Offset)[] entries)
        {
            byte[] nameBytes = Encoding.Unicode.GetBytes(name + "\0");
            uint nameLen = (uint)(nameBytes.Length / 2);
            uint totalLen = checked((uint)(48 + nameBytes.Length + (entries.Length * 12)));

            byte[] buf = new byte[totalLen];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), totalLen);
            Encoding.ASCII.GetBytes("PDIR", buf.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), nameLen);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), (uint)entries.Length);
            // bytes 16..48: 32-byte hash (zeros in synthetic fixture)
            Buffer.BlockCopy(nameBytes, 0, buf, 48, nameBytes.Length);

            int pos = 48 + nameBytes.Length;
            foreach (var (childName, childOffset) in entries)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), GgpkChunkExtractor.HashEntryName(childName));
                BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(pos + 4, 8), childOffset);
                pos += 12;
            }

            ms.Write(buf);
        }

        private static void WriteFileRecord(MemoryStream ms, string name, byte[] payload)
        {
            byte[] nameBytes = Encoding.Unicode.GetBytes(name + "\0");
            uint nameLen = (uint)(nameBytes.Length / 2);
            uint totalLen = checked((uint)(44 + nameBytes.Length + payload.Length));

            byte[] buf = new byte[totalLen];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), totalLen);
            Encoding.ASCII.GetBytes("FILE", buf.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), nameLen);
            // bytes 12..44: 32-byte hash
            SHA256.HashData(payload).CopyTo(buf.AsSpan(12, 32));
            Buffer.BlockCopy(nameBytes, 0, buf, 44, nameBytes.Length);
            Buffer.BlockCopy(payload, 0, buf, 44 + nameBytes.Length, payload.Length);

            ms.Write(buf);
        }
    }

    [Fact]
    public void DepotAssetCache_EnforcesByteCap_EvictsOldestFiles()
    {
        string cacheDir = Path.Combine(_tempRoot, "evict-cache");
        // Cap at 500 bytes: two 300-byte files exceed cap, so oldest must be evicted.
        var cache = new DepotAssetCache(cacheDir, maxAssetsBytes: 500);

        byte[] first = Enumerable.Repeat((byte)0x11, 300).ToArray();
        string shaFirst = Convert.ToHexStringLower(SHA256.HashData(first));
        string pathFirst = cache.StoreVerified(first, shaFirst);
        File.SetLastWriteTimeUtc(pathFirst, DateTime.UtcNow.AddMinutes(-10));

        byte[] second = Enumerable.Repeat((byte)0x22, 300).ToArray();
        string shaSecond = Convert.ToHexStringLower(SHA256.HashData(second));
        string pathSecond = cache.StoreVerified(second, shaSecond);

        Assert.False(File.Exists(pathFirst), "Oldest cached asset should be evicted once cap is exceeded.");
        Assert.True(File.Exists(pathSecond), "Newly stored asset must be retained.");
    }

    [Fact]
    public async Task GgpkChunkExtractor_RejectsCorruptedFileRecordSha256Header()
    {
        const int steamChunkSize = 1024;
        byte[] targetPayload = Encoding.UTF8.GetBytes("ggpk-integrity-check-payload");
        var builder = new SyntheticGgpkBuilder();
        byte[] ggpkBytes = builder.Build(targetPayload, new byte[1024], new byte[1024], out _, out _, out _, out _, steamChunkSize);

        // Locate the Target.dds FILE record's SHA-256 header and flip one bit.
        byte[] expectedSha = SHA256.HashData(targetPayload);
        int hashPos = ggpkBytes.AsSpan().IndexOf(expectedSha);
        Assert.True(hashPos >= 12);
        ggpkBytes[hashPos] ^= 0xFF;

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 556UL);
        source.AddFile("Content.ggpk", ggpkBytes, steamChunkSize);
        var manifest = await source.GetManifestAsync(238960, 238961, 556UL);
        var extractor = await GgpkChunkExtractor.OpenAsync(manifest, source, appId: 238960);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => extractor.ExtractFileAsync("Art/Textures/Target.dds"));
        Assert.Contains("SHA-256", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DepotFileRangeReader_BoundsMemoryCacheByBytes()
    {
        const int chunkSize = 1024;
        byte[] fileData = new byte[chunkSize * 4];
        for (int i = 0; i < fileData.Length; i++) fileData[i] = (byte)(i & 0xFF);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 557UL);
        source.AddFile("Data.bin", fileData, chunkSize);
        var manifest = await source.GetManifestAsync(238960, 238961, 557UL);
        var entry = manifest.FindFile("Data.bin")!;

        // Allow up to 64 chunks by count, but only 2048 bytes (2 chunks) by byte budget.
        var reader = new DepotFileRangeReader(source, 238960, 238961, 557UL, entry, maxMemoryCacheBytes: 2048, maxMemoryCacheChunks: 64);

        await reader.ReadRangeAsync(0, 16);
        await reader.ReadRangeAsync(chunkSize, 16);
        await reader.ReadRangeAsync(chunkSize * 2, 16);
        int downloadsBeforeReRead = source.TotalChunkDownloads;
        Assert.Equal(3, downloadsBeforeReRead);

        // Chunk 0 must have been evicted by the 2048-byte cap, so reading it again refetches it.
        await reader.ReadRangeAsync(0, 16);
        Assert.Equal(4, source.TotalChunkDownloads);
    }

    [Fact]
    public void NodeOodleDecompressor_RejectsRawOutLenExceedingUncompressedSize()
    {
        // Forge a worker reply with 8-byte header: status=0 (u32 LE) and rawOutLen=200 (u32 LE) when uncompressedSize=100.
        byte[] reply = new byte[8 + 200];
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(0, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(4, 4), 200u);

        using var toWorker = new MemoryStream();
        using var fromWorker = new MemoryStream(reply);

        var ex = Assert.Throws<InvalidDataException>(() => NodeOodleDecompressor.RoundTrip(toWorker, fromWorker, [1, 2, 3], uncompressedSize: 100));
        Assert.Contains("oversized payload (200 bytes, expected 100)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GgpkChunkExtractor_EnforcesPdirCacheLruCap()
    {
        const int steamChunkSize = 1024;
        byte[] targetPayload = Encoding.UTF8.GetBytes("target-payload");
        byte[] siblingPayload = Encoding.UTF8.GetBytes("sibling-payload");
        var builder = new SyntheticGgpkBuilder();
        byte[] ggpkBytes = builder.Build(targetPayload, siblingPayload, new byte[64], out _, out _, out _, out _, steamChunkSize);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 558UL);
        source.AddFile("Content.ggpk", ggpkBytes, steamChunkSize);
        var manifest = await source.GetManifestAsync(238960, 238961, 558UL);
        var entry = manifest.FindFile("Content.ggpk")!;
        var reader = new DepotFileRangeReader(source, 238960, 238961, 558UL, entry);

        // Cap PDIR cache at 2 entries; walking Art/Textures/Target.dds visits 3 PDIRs (Root, Art, Textures).
        var extractor = await GgpkChunkExtractor.OpenAsync(reader, maxPdirCacheEntries: 2);
        byte[] extractedTarget = await extractor.ExtractFileAsync("Art/Textures/Target.dds");
        Assert.Equal(targetPayload, extractedTarget);
        Assert.Equal(2, extractor.CachedPdirCount);

        // Walking a second branch visits Root + UnusedSibling and must remain bounded at 2.
        byte[] extractedSibling = await extractor.ExtractFileAsync("UnusedSibling/BigUnused.bin");
        Assert.Equal(siblingPayload, extractedSibling);
        Assert.Equal(2, extractor.CachedPdirCount);
    }

    [Fact]
    public void SteamDepotSession_ComputePerAttemptTimeout_SplitsAndClamps()
    {
        Assert.Equal(TimeSpan.FromSeconds(12), SteamDepotSession.ComputePerAttemptTimeout(TimeSpan.FromSeconds(60), 5));
        Assert.Equal(TimeSpan.FromSeconds(60), SteamDepotSession.ComputePerAttemptTimeout(TimeSpan.FromSeconds(60), 1));
        Assert.Equal(TimeSpan.FromSeconds(60), SteamDepotSession.ComputePerAttemptTimeout(TimeSpan.FromSeconds(60), 0));
        Assert.Equal(TimeSpan.FromSeconds(60), SteamDepotSession.ComputePerAttemptTimeout(TimeSpan.FromSeconds(60), -3));
        Assert.Equal(TimeSpan.FromSeconds(1), SteamDepotSession.ComputePerAttemptTimeout(TimeSpan.FromSeconds(2), 10));
    }

    [Fact]
    public async Task DepotFileRangeReader_EnforcesDiskChunkLruCap()
    {
        const int chunkSize = 1024;
        byte[] fileData = new byte[chunkSize * 3];
        for (int i = 0; i < fileData.Length; i++) fileData[i] = (byte)(i & 0xFF);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 559UL);
        source.AddFile("Data.bin", fileData, chunkSize);
        var manifest = await source.GetManifestAsync(238960, 238961, 559UL);
        var entry = manifest.FindFile("Data.bin")!;

        string chunkCacheRoot = Path.Combine(_tempRoot, "disk-chunk-lru");
        // Allow 2 chunks (2048 bytes) on disk; writing a 3rd chunk must evict the oldest chunk file.
        var reader = new DepotFileRangeReader(
            source, 238960, 238961, 559UL, entry,
            chunkCacheRoot: chunkCacheRoot,
            maxDiskChunkCacheBytes: chunkSize * 2);

        string chunkDir = Path.Combine(chunkCacheRoot, "238961", "559");
        string chunk0Path = Path.Combine(chunkDir, entry.Chunks[0].ChunkIdHex);
        string chunk1Path = Path.Combine(chunkDir, entry.Chunks[1].ChunkIdHex);
        string chunk2Path = Path.Combine(chunkDir, entry.Chunks[2].ChunkIdHex);

        await reader.ReadRangeAsync(0, 16);
        Assert.True(File.Exists(chunk0Path));
        File.SetLastWriteTimeUtc(chunk0Path, DateTime.UtcNow.AddMinutes(-10));

        await reader.ReadRangeAsync(chunkSize, 16);
        Assert.True(File.Exists(chunk1Path));
        File.SetLastWriteTimeUtc(chunk1Path, DateTime.UtcNow.AddMinutes(-5));

        await reader.ReadRangeAsync(chunkSize * 2, 16);
        Assert.False(File.Exists(chunk0Path), "Oldest chunk file should be evicted when disk cap is exceeded.");
        Assert.True(File.Exists(chunk1Path));
        Assert.True(File.Exists(chunk2Path));
    }

    [Fact]
    public async Task DepotAssetCache_EvictIfNeeded_And_Downloader_HonorCustomMaxChunksBytes()
    {
        const int chunkSize = 1024;
        string cacheDir = Path.Combine(_tempRoot, "custom-chunks-cap");
        var cache = new DepotAssetCache(cacheDir, maxAssetsBytes: 1024 * 1024, maxChunksBytes: chunkSize * 2);

        // 1. Direct EvictIfNeeded on chunks/ directory evicts oldest files down to MaxChunksBytes.
        string nestedDir = Path.Combine(cache.ChunksDirectory, "238961", "100");
        Directory.CreateDirectory(nestedDir);
        string oldChunk = Path.Combine(nestedDir, "old.chunk");
        string midChunk = Path.Combine(nestedDir, "mid.chunk");
        string newChunk = Path.Combine(nestedDir, "new.chunk");
        File.WriteAllBytes(oldChunk, new byte[chunkSize]);
        File.WriteAllBytes(midChunk, new byte[chunkSize]);
        File.WriteAllBytes(newChunk, new byte[chunkSize]);
        File.SetLastWriteTimeUtc(oldChunk, DateTime.UtcNow.AddMinutes(-15));
        File.SetLastWriteTimeUtc(midChunk, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(newChunk, DateTime.UtcNow.AddMinutes(-5));

        cache.EvictIfNeeded();
        Assert.False(File.Exists(oldChunk));
        Assert.True(File.Exists(midChunk));
        Assert.True(File.Exists(newChunk));

        // 2. End-to-end download via DepotAssetDownloader threads cache.MaxChunksBytes into extractor/reader.
        byte[] targetPayload = Encoding.UTF8.GetBytes("threaded-max-chunks-payload");
        string targetSha = Convert.ToHexStringLower(SHA256.HashData(targetPayload));
        var builder = new SyntheticGgpkBuilder();
        byte[] ggpkBytes = builder.Build(targetPayload, new byte[1024], new byte[1024], out _, out _, out _, out _, chunkSize);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 560UL);
        source.AddFile("Content.ggpk", ggpkBytes, chunkSize);

        string localExileRoot = Path.Combine(_tempRoot, "le-root-chunks-cap");
        Directory.CreateDirectory(Path.Combine(localExileRoot, "Client", "Mods", "test-mod"));

        var asset = new DepotAssetDeclaration(
            AppId: 238960,
            DepotId: 238961,
            ManifestId: "560",
            Container: DepotAssetContainer.Ggpk,
            SourcePath: "Art/Textures/Target.dds",
            TargetPath: "Art/Textures/Target.dds",
            Sha256: targetSha,
            EstimatedBytes: targetPayload.Length,
            Optional: false);

        var downloader = new DepotAssetDownloader(cache);
        var result = await downloader.DownloadAndDeployAsync(localExileRoot, "test-mod", "Test Mod", [asset], source);
        Assert.True(result.Succeeded, result.Message);

        long totalChunkBytes = Directory.EnumerateFiles(cache.ChunksDirectory, "*", SearchOption.AllDirectories)
            .Sum(static p => new FileInfo(p).Length);
        Assert.True(totalChunkBytes <= cache.MaxChunksBytes,
            $"Expected chunks/ total ({totalChunkBytes}) <= MaxChunksBytes ({cache.MaxChunksBytes}).");
    }

    [Fact]
    public async Task DepotFileRangeReader_DiskCacheHitRefreshesLruTimestamp()
    {
        const int chunkSize = 1024;
        byte[] fileData = new byte[chunkSize * 3];
        for (int i = 0; i < fileData.Length; i++) fileData[i] = (byte)(i & 0xFF);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 561UL);
        source.AddFile("Data.bin", fileData, chunkSize);
        var manifest = await source.GetManifestAsync(238960, 238961, 561UL);
        var entry = manifest.FindFile("Data.bin")!;

        string chunkCacheRoot = Path.Combine(_tempRoot, "disk-chunk-hit-lru");
        string chunkDir = Path.Combine(chunkCacheRoot, "238961", "561");
        string chunk0Path = Path.Combine(chunkDir, entry.Chunks[0].ChunkIdHex);
        string chunk1Path = Path.Combine(chunkDir, entry.Chunks[1].ChunkIdHex);
        string chunk2Path = Path.Combine(chunkDir, entry.Chunks[2].ChunkIdHex);

        // Seed chunks 0 and 1 on disk, with chunk 0 older than chunk 1.
        var seedReader = new DepotFileRangeReader(
            source, 238960, 238961, 561UL, entry,
            chunkCacheRoot: chunkCacheRoot,
            maxDiskChunkCacheBytes: chunkSize * 2);
        await seedReader.ReadRangeAsync(0, 16);
        await seedReader.ReadRangeAsync(chunkSize, 16);
        File.SetLastWriteTimeUtc(chunk0Path, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(chunk1Path, DateTime.UtcNow.AddMinutes(-5));

        // Fresh reader hits chunk 0 on disk, refreshing its LRU timestamp above chunk 1.
        var lruReader = new DepotFileRangeReader(
            source, 238960, 238961, 561UL, entry,
            chunkCacheRoot: chunkCacheRoot,
            maxDiskChunkCacheBytes: chunkSize * 2);
        int downloadsBeforeHit = source.TotalChunkDownloads;
        await lruReader.ReadRangeAsync(0, 16);
        Assert.Equal(downloadsBeforeHit, source.TotalChunkDownloads);

        // Downloading chunk 2 exceeds the 2-chunk cap and must evict unread chunk 1 instead of recently-hit chunk 0.
        await lruReader.ReadRangeAsync(chunkSize * 2, 16);
        Assert.True(File.Exists(chunk0Path), "Recently-hit chunk 0 must be retained by LRU eviction.");
        Assert.False(File.Exists(chunk1Path), "Older unread chunk 1 should be evicted first.");
        Assert.True(File.Exists(chunk2Path));
    }

    [Fact]
    public async Task DepotAssets_LegacyPositionalOverloads_RemainSourceAndBinaryCompatible()
    {
        const int chunkSize = 512;
        string cacheDir = Path.Combine(_tempRoot, "legacy-overloads-cache");
        var cache = new DepotAssetCache(cacheDir);
        Assert.Equal(DepotAssetCache.DefaultMaxAssetsBytes, cache.MaxAssetsBytes);
        Assert.Equal(DepotAssetCache.DefaultMaxChunksBytes, cache.MaxChunksBytes);

        byte[] targetPayload = Encoding.UTF8.GetBytes("legacy-overload-payload");
        var builder = new SyntheticGgpkBuilder();
        byte[] ggpkBytes = builder.Build(targetPayload, new byte[512], new byte[512], out _, out _, out _, out _, chunkSize);

        var ggpkSource = new FakeDepotChunkSource(depotId: 238961, manifestId: 562UL);
        ggpkSource.AddFile("Content.ggpk", ggpkBytes, chunkSize);
        var ggpkManifest = await ggpkSource.GetManifestAsync(238960, 238961, 562UL);
        var ggpkEntry = ggpkManifest.FindFile("Content.ggpk")!;

        var legacyReader = new DepotFileRangeReader(ggpkSource, 238960, 238961, 562UL, ggpkEntry, cache.ChunksDirectory);
        Assert.Equal(ggpkBytes.Length, legacyReader.TotalSize);

        var ggpkExtractor = await GgpkChunkExtractor.OpenAsync(ggpkManifest, ggpkSource, 238960, cache.ChunksDirectory, CancellationToken.None);
        Assert.Equal(targetPayload, await ggpkExtractor.ExtractFileAsync("Art/Textures/Target.dds"));

        var fakeCodec = new FakeOodleDecompressor();
        byte[] bundleBin = BuildSyntheticBundle(targetPayload, chunkSize, fakeCodec, out _, out _);
        byte[] indexRaw = BuildSyntheticBundles2Index(
            bundleNames: ["Art/Test"],
            files: [("Art/Test/Target.dds", 0, 0, targetPayload.Length)]);
        byte[] indexBin = BuildSyntheticBundle(indexRaw, chunkSize, fakeCodec, out _, out _);

        var b2Source = new FakeDepotChunkSource(depotId: 238961, manifestId: 563UL);
        b2Source.AddFile("Bundles2/_.index.bin", indexBin, chunkSize);
        b2Source.AddFile("Bundles2/Art/Test.bundle.bin", bundleBin, chunkSize);
        var b2Manifest = await b2Source.GetManifestAsync(238960, 238961, 563UL);

        var b2Extractor = await Bundles2ChunkExtractor.OpenAsync(b2Manifest, b2Source, 238960, fakeCodec, cache.ChunksDirectory, CancellationToken.None);
        Assert.Equal(targetPayload, await b2Extractor.ExtractFileAsync("Art/Test/Target.dds"));
    }

    [Fact]
    public async Task DepotAssetCache_EnforceDirectoryLimit_ProtectsPath_IsThreadSafe_AndSkipsReparsePoints()
    {
        // 1. Protected path is never evicted even when it has the oldest timestamp and exceeds maxBytes alone.
        string protectDir = Path.Combine(_tempRoot, "evict-protected");
        Directory.CreateDirectory(protectDir);
        string protectedFile = Path.Combine(protectDir, "protected.bin");
        string evictableFile = Path.Combine(protectDir, "evictable.bin");
        File.WriteAllBytes(protectedFile, new byte[400]);
        File.WriteAllBytes(evictableFile, new byte[400]);
        File.SetLastWriteTimeUtc(protectedFile, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(evictableFile, DateTime.UtcNow.AddHours(-1));

        DepotAssetCache.EnforceDirectoryLimit(protectDir, maxBytes: 300, SearchOption.TopDirectoryOnly, protectedPath: protectedFile);
        Assert.True(File.Exists(protectedFile), "Protected file must never be evicted in its own pass.");
        Assert.False(File.Exists(evictableFile), "Unprotected file should still be evicted to reduce usage.");

        // 2. Concurrent eviction passes do not throw or over-evict below maxBytes.
        string concurrentDir = Path.Combine(_tempRoot, "evict-concurrent");
        Directory.CreateDirectory(concurrentDir);
        DateTime baseTime = DateTime.UtcNow.AddMinutes(-30);
        for (int i = 0; i < 12; i++)
        {
            string p = Path.Combine(concurrentDir, $"chunk-{i:D2}.bin");
            File.WriteAllBytes(p, new byte[100]);
            File.SetLastWriteTimeUtc(p, baseTime.AddSeconds(i));
        }

        // Cap at 500 bytes (5 files): 8 concurrent passes should leave exactly 5 files (not over-evict).
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => DepotAssetCache.EnforceDirectoryLimit(concurrentDir, maxBytes: 500, SearchOption.AllDirectories))));
        var remaining = Directory.GetFiles(concurrentDir);
        Assert.Equal(5, remaining.Length);

        // 3. Symlinked subdirectory / file outside cache is never traversed or deleted (when OS allows symlink creation).
        string outsideDir = Path.Combine(_tempRoot, "evict-outside");
        Directory.CreateDirectory(outsideDir);
        string outsideFile = Path.Combine(outsideDir, "precious.bin");
        File.WriteAllBytes(outsideFile, new byte[1000]);
        File.SetLastWriteTimeUtc(outsideFile, DateTime.UtcNow.AddYears(-1));

        string linkDir = Path.Combine(concurrentDir, "linked-dir");
        bool createdLink = false;
        try
        {
            Directory.CreateSymbolicLink(linkDir, outsideDir);
            createdLink = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Unprivileged Windows without Developer Mode may disallow symlink creation.
        }

        if (createdLink)
        {
            DepotAssetCache.EnforceDirectoryLimit(concurrentDir, maxBytes: 500, SearchOption.AllDirectories);
            Assert.True(File.Exists(outsideFile), "Eviction must never follow symlinked subdirectories or delete targets outside the cache.");
            Assert.True(Directory.Exists(linkDir));
        }
    }

    [Fact]
    public async Task DepotAssetCache_EnforceDirectoryLimitThrottled_SkipsTinyWritesAndEvictsWhenThresholdCrossed()
    {
        // 1. Direct throttling gate: maxBytes = 1024 -> threshold = 128 bytes.
        string throttledDir = Path.Combine(_tempRoot, "evict-throttled");
        Directory.CreateDirectory(throttledDir);

        DateTime baseTime = DateTime.UtcNow.AddMinutes(-10);
        for (int i = 0; i < 5; i++)
        {
            string p = Path.Combine(throttledDir, $"f-{i}.bin");
            File.WriteAllBytes(p, new byte[256]);
            File.SetLastWriteTimeUtc(p, baseTime.AddSeconds(i));
        }

        // Three 32-byte writes (96 < 128) must not trigger a directory scan.
        for (int i = 0; i < 3; i++)
            Assert.False(DepotAssetCache.EnforceDirectoryLimitThrottled(throttledDir, maxBytes: 1024, SearchOption.AllDirectories, bytesAdded: 32));
        Assert.Equal(5, Directory.GetFiles(throttledDir).Length);

        // Fourth 32-byte write crosses the 128-byte threshold and evicts oldest file down to 1024 bytes.
        Assert.True(DepotAssetCache.EnforceDirectoryLimitThrottled(throttledDir, maxBytes: 1024, SearchOption.AllDirectories, bytesAdded: 32));
        Assert.Equal(4, Directory.GetFiles(throttledDir).Length);
        Assert.False(File.Exists(Path.Combine(throttledDir, "f-0.bin")));

        // 2. End-to-end chunk reader: 20 small 128-byte chunks with 2048-byte cap (threshold = 256 bytes = 2 chunks).
        const int chunkSize = 128;
        const int chunkCount = 20;
        byte[] fileData = new byte[chunkSize * chunkCount];
        for (int i = 0; i < fileData.Length; i++) fileData[i] = (byte)(i & 0xFF);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 564UL);
        source.AddFile("SmallChunks.bin", fileData, chunkSize);
        var manifest = await source.GetManifestAsync(238960, 238961, 564UL);
        var entry = manifest.FindFile("SmallChunks.bin")!;

        string chunkCacheRoot = Path.Combine(_tempRoot, "throttled-chunk-cache");
        var reader = new DepotFileRangeReader(
            source, 238960, 238961, 564UL, entry,
            chunkCacheRoot: chunkCacheRoot,
            maxDiskChunkCacheBytes: 2048);

        for (int i = 0; i < chunkCount; i++)
            await reader.ReadRangeAsync(i * chunkSize, 16);

        long totalBytes = Directory.EnumerateFiles(chunkCacheRoot, "*", SearchOption.AllDirectories)
            .Sum(static p => new FileInfo(p).Length);
        Assert.True(totalBytes <= 2048, $"Expected throttled chunk cache ({totalBytes} B) <= 2048 B.");
    }

    [Fact]
    public void DepotAssetCache_EnforceDirectoryLimitThrottled_CollidingDirectoriesDoNotStarveEachOther()
    {
        string dirA = Path.Combine(_tempRoot, "evict-collide-a");
        int targetStripe = DepotAssetCache.GetEvictionStripeIndex(dirA);
        string? dirB = null;
        for (int i = 0; i < 4096; i++)
        {
            string candidate = Path.Combine(_tempRoot, $"evict-collide-b-{i}");
            if (DepotAssetCache.GetEvictionStripeIndex(candidate) == targetStripe)
            {
                dirB = candidate;
                break;
            }
        }
        Assert.NotNull(dirB);
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB!);

        DateTime baseTime = DateTime.UtcNow.AddMinutes(-10);
        for (int i = 0; i < 5; i++)
        {
            string p = Path.Combine(dirA, $"a-{i}.bin");
            File.WriteAllBytes(p, new byte[256]);
            File.SetLastWriteTimeUtc(p, baseTime.AddSeconds(i));
        }
        File.WriteAllBytes(Path.Combine(dirB!, "b-0.bin"), new byte[256]);

        // Accumulate 96 bytes on dirA (threshold = 128 bytes for maxBytes = 1024).
        for (int i = 0; i < 3; i++)
            Assert.False(DepotAssetCache.EnforceDirectoryLimitThrottled(dirA, maxBytes: 1024, SearchOption.AllDirectories, bytesAdded: 32));
        Assert.Equal(5, Directory.GetFiles(dirA).Length);

        // Both throttled and direct eviction on colliding dirB must not reset dirA's pending counter.
        Assert.True(DepotAssetCache.EnforceDirectoryLimitThrottled(dirB!, maxBytes: 1024, SearchOption.AllDirectories, bytesAdded: 256));
        DepotAssetCache.EnforceDirectoryLimit(dirB!, maxBytes: 1024, SearchOption.AllDirectories);

        // Next 32-byte write on dirA crosses 128 bytes and evicts oldest file from dirA.
        Assert.True(DepotAssetCache.EnforceDirectoryLimitThrottled(dirA, maxBytes: 1024, SearchOption.AllDirectories, bytesAdded: 32));
        Assert.Equal(4, Directory.GetFiles(dirA).Length);
        Assert.False(File.Exists(Path.Combine(dirA, "a-0.bin")));
    }

    [Fact]
    public void DepotAssetCache_EnforceDirectoryLimitThrottled_StripeBucketOverflowNeverStarvesEviction()
    {
        // Construct 9 directories hashing to the same eviction stripe (> MaxPendingEntriesPerStripe = 8).
        var dirs = new List<string>(9);
        string first = Path.Combine(_tempRoot, "evict-overflow-0");
        int targetStripe = DepotAssetCache.GetEvictionStripeIndex(first);
        dirs.Add(first);
        for (int i = 1; dirs.Count < 9 && i < 16384; i++)
        {
            string candidate = Path.Combine(_tempRoot, $"evict-overflow-{i}");
            if (DepotAssetCache.GetEvictionStripeIndex(candidate) == targetStripe)
                dirs.Add(candidate);
        }
        Assert.Equal(9, dirs.Count);

        DateTime baseTime = DateTime.UtcNow.AddMinutes(-10);
        foreach (string dir in dirs)
        {
            Directory.CreateDirectory(dir);
            for (int f = 0; f < 5; f++)
            {
                string p = Path.Combine(dir, $"f-{f}.bin");
                File.WriteAllBytes(p, new byte[256]);
                File.SetLastWriteTimeUtc(p, baseTime.AddSeconds(f));
            }
        }

        // Round-robin 32-byte writes (threshold = 128 bytes for maxBytes = 1024).
        // Previously, the 9th directory evicted bucket[0] without running eviction, starving all 9 forever.
        int evictions = 0;
        for (int round = 0; round < 8; round++)
        {
            foreach (string dir in dirs)
            {
                if (DepotAssetCache.EnforceDirectoryLimitThrottled(dir, maxBytes: 1024, SearchOption.AllDirectories, bytesAdded: 32))
                    evictions++;
            }
        }

        Assert.True(evictions >= 9, $"Expected all 9 colliding directories to trigger eviction, got {evictions}.");
        foreach (string dir in dirs)
        {
            long totalBytes = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(static p => new FileInfo(p).Length);
            Assert.True(totalBytes <= 1024, $"Directory '{dir}' starved eviction with {totalBytes} bytes (> 1024).");
        }
    }

    [Fact]
    public void DepotAssetCache_NormalizeDirectoryKey_PreservesRootDirectoryAndTrimsNonRoot()
    {
        string nonRootWithSep = Path.Combine(_tempRoot, "norm-sub") + Path.DirectorySeparatorChar;
        string expectedNonRoot = Path.GetFullPath(Path.Combine(_tempRoot, "norm-sub"));
        Assert.Equal(expectedNonRoot, DepotAssetCache.NormalizeDirectoryKey(nonRootWithSep));

        string root = Path.GetPathRoot(Path.GetFullPath(_tempRoot))!;
        Assert.Equal(root, DepotAssetCache.NormalizeDirectoryKey(root));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\", DepotAssetCache.NormalizeDirectoryKey(@"C:\"));
            Assert.Equal(@"C:\foo", DepotAssetCache.NormalizeDirectoryKey(@"C:\foo\"));
        }
    }

    private sealed class ThrowingDisposeOodleDecompressor : IOodleDecompressor
    {
        public bool Disposed { get; private set; }

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int uncompressedSize, CancellationToken ct = default) =>
            throw new OperationCanceledException("Simulated cancellation during decompress.");

        public void Dispose()
        {
            Disposed = true;
            throw new IOException("Simulated Oodle dispose failure.");
        }
    }

    [Fact]
    public async Task DepotAssetDownloader_DownloadAndDeployAsync_FinallyCleanupDoesNotMaskCancellationAndStillEvicts()
    {
        string cacheDir = Path.Combine(_tempRoot, "finally-mask-cache");
        var cache = new DepotAssetCache(cacheDir, maxAssetsBytes: 512, maxChunksBytes: 512);
        Directory.CreateDirectory(cacheDir);

        // Seed cache over maxAssetsBytes so EvictIfNeeded() has observable work to do in finally.
        DateTime baseTime = DateTime.UtcNow.AddMinutes(-10);
        for (int i = 0; i < 3; i++)
        {
            string p = Path.Combine(cacheDir, $"old-{i}.bin");
            File.WriteAllBytes(p, new byte[256]);
            File.SetLastWriteTimeUtc(p, baseTime.AddSeconds(i));
        }

        var fakeCodec = new FakeOodleDecompressor();
        byte[] payload = Encoding.UTF8.GetBytes("test-payload");
        string sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        byte[] bundleBin = BuildSyntheticBundle(payload, 512, fakeCodec, out _, out _);
        byte[] indexRaw = BuildSyntheticBundles2Index(
            bundleNames: ["Art/Test"],
            files: [("Art/Test/Target.dds", 0, 0, payload.Length)]);
        byte[] indexBin = BuildSyntheticBundle(indexRaw, 512, fakeCodec, out _, out _);

        var source = new FakeDepotChunkSource(depotId: 238961, manifestId: 565UL);
        source.AddFile("Bundles2/_.index.bin", indexBin, 512);
        source.AddFile("Bundles2/Art/Test.bundle.bin", bundleBin, 512);

        var throwingOodle = new ThrowingDisposeOodleDecompressor();
        var downloader = new DepotAssetDownloader(cache);
        var asset = new DepotAssetDeclaration(
            AppId: 238960,
            DepotId: 238961,
            ManifestId: "565",
            Container: DepotAssetContainer.Bundles2,
            SourcePath: "Art/Test/Target.dds",
            TargetPath: "Art/Test/Target.dds",
            Sha256: sha);

        string localExileRoot = Path.Combine(_tempRoot, "finally-mask-root");
        Directory.CreateDirectory(localExileRoot);

        // Oodle.Decompress throws OperationCanceledException, then Oodle.Dispose throws IOException in finally.
        // The original OperationCanceledException must propagate unmasked AND _cache.EvictIfNeeded() must still run.
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            downloader.DownloadAndDeployAsync(
                localExileRoot,
                "test-mod",
                "Test Mod",
                [asset],
                source,
                oodleFactory: () => throwingOodle));

        Assert.True(throwingOodle.Disposed);
        long remainingBytes = Directory.EnumerateFiles(cacheDir, "*", SearchOption.TopDirectoryOnly)
            .Sum(static p => new FileInfo(p).Length);
        Assert.True(remainingBytes <= 512, $"Expected EvictIfNeeded() to run despite Oodle.Dispose() throwing, got {remainingBytes} B.");
    }
}
