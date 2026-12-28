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
}
