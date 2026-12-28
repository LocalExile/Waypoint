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

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int uncompressedSize)
        {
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
