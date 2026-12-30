using Launcher.Core.BugReports;
using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;
using Waypoint;

namespace Waypoint.Tests;

[CollectionDefinition(nameof(ModsGateTests), DisableParallelization = true)]
public sealed class ModsGateCollection;

[Collection(nameof(ModsGateTests))]
public sealed class ModsGateTests : IDisposable
{
    readonly string _root;

    public ModsGateTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "waypoint-mods-gate-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ---- 1. ModsEnabled migration ----

    [Fact]
    public void Fresh_install_defaults_ModsEnabled_to_false()
    {
        var settings = new Settings();
        Assert.Null(settings.ExplicitModsEnabledFor(_root));
        Assert.False(settings.IsModsEnabledFor(_root));
        Assert.False(settings.EnsureModsMigration(_root));
        Assert.False(settings.NativeModsFor(_root).Enabled);
    }

    [Fact]
    public void Migration_enables_Mods_when_ClientExtender_was_already_enabled()
    {
        var settings = new Settings();
        settings.SetNativeMods(new NativeModsPreference(Enabled: true), _root);

        Assert.Null(settings.ExplicitModsEnabledFor(_root));
        Assert.True(settings.IsModsEnabledFor(_root));
        Assert.True(settings.EnsureModsMigration(_root));
        Assert.Equal(true, settings.ExplicitModsEnabledFor(_root));
        Assert.True(settings.NativeModsFor(_root).Enabled);
    }

    [Fact]
    public void Migration_enables_Mods_without_forcing_LECE_when_only_mod_state_has_enabled_mod()
    {
        string modDir = Path.Combine(_root, "Mods", "Binaries");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod-state.txt"), "gm-commands on\noverlay off\n");

        var settings = new Settings();
        Assert.False(settings.NativeModsFor(_root).Enabled);
        Assert.True(settings.IsModsEnabledFor(_root, modDir));

        Assert.True(settings.EnsureModsMigration(_root, modDir));
        Assert.Equal(true, settings.ExplicitModsEnabledFor(_root));
        Assert.False(settings.NativeModsFor(_root).Enabled);
    }

    [Fact]
    public async Task Migrated_server_only_install_after_EnsureModsMigration_prepares_without_requiring_LECE()
    {
        string modDir = Path.Combine(_root, "Mods", "Binaries");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod-state.txt"), "gm-commands on\n");

        var settings = new Settings();
        // Simulate startup ModsTab.Render() -> ModsGate.IsEnabled() running migration twice.
        Assert.True(settings.EnsureModsMigration(_root, modDir));
        Assert.True(settings.EnsureModsMigration(_root, modDir));
        Assert.Equal(true, settings.ExplicitModsEnabledFor(_root));
        Assert.False(settings.NativeModsFor(_root).Enabled);

        var plan = await NativeModsLaunch.PrepareAsync(_root, settings, isReleaseInstall: false, modFolder: modDir);
        Assert.True(plan.Ok);
        Assert.True(plan.Environment.TryGetValue("Game_MODS", out string? gameMods));
        Assert.Null(gameMods);
        Assert.Null(plan.Environment["LECE_HOST_DIR"]);
    }

    [Fact]
    public void BuildLaunchEnvironment_optedIn_strips_inherited_Game_MODS()
    {
        var winEnv = NativeModsExtender.BuildLaunchEnvironment(
            _root, optedIn: true, ExtenderInstallMode.ProxyVersionDll, isLinux: false);
        Assert.True(winEnv.TryGetValue("Game_MODS", out string? winGameMods));
        Assert.Null(winGameMods);

        var linuxEnv = NativeModsExtender.BuildLaunchEnvironment(
            "/games/LocalExile", optedIn: true, ExtenderInstallMode.ProxyVersionDll, isLinux: true);
        Assert.True(linuxEnv.TryGetValue("Game_MODS", out string? linuxGameMods));
        Assert.Null(linuxGameMods);
    }

    [Fact]
    public void EnsureModsMigration_repairs_drift_when_ModsEnabled_false_and_NativeMods_true_and_reports_mutated()
    {
        var settings = new Settings();
        settings.SetModsEnabled(false, _root, syncNativeMods: false);
        settings.SetNativeMods(new NativeModsPreference(Enabled: true), _root);

        Assert.False(settings.EnsureModsMigration(_root, null, out bool firstMutated));
        Assert.True(firstMutated);
        Assert.False(settings.NativeModsFor(_root).Enabled);

        Assert.False(settings.EnsureModsMigration(_root, null, out bool secondMutated));
        Assert.False(secondMutated);
    }

    [Fact]
    public void EnsureModsMigration_does_not_enable_NativeMods_in_memory_without_disk_activation()
    {
        string shimPath = WaypointExtenderManager.GetNativeShimPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(shimPath)!);
        File.WriteAllText(shimPath, "shim");
        string hostDir = WaypointExtenderManager.GetManagedHostDir(_root);
        Directory.CreateDirectory(hostDir);
        foreach (string file in NativeModsReleases.RequiredHostFiles)
            File.WriteAllText(Path.Combine(hostDir, file), "stub");
        Assert.True(NativeModsExtender.IsInstalledOnDisk(_root));

        var settings = new Settings();
        settings.SetModsEnabled(true, _root, syncNativeMods: false);
        Assert.False(settings.NativeModsFor(_root).Enabled);

        Assert.True(settings.EnsureModsMigration(_root, null, out bool mutated));
        Assert.False(mutated);
        Assert.False(settings.NativeModsFor(_root).Enabled);
    }

    [Fact]
    public void EnsureModsMigration_persists_false_on_fresh_install_avoiding_repeated_mod_state_reads()
    {
        string modDir = Path.Combine(_root, "Mods", "Binaries");
        var settings = new Settings();

        Assert.Null(settings.ExplicitModsEnabledFor(_root));
        Assert.False(settings.EnsureModsMigration(_root, modDir, out bool firstMutated));
        Assert.True(firstMutated);
        Assert.Equal(false, settings.ExplicitModsEnabledFor(_root));

        Assert.False(settings.EnsureModsMigration(_root, modDir, out bool secondMutated));
        Assert.False(secondMutated);

        // Writing an enabled mod afterwards must not flip the already-persisted explicit false.
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod-state.txt"), "gm-commands on\n");
        Assert.False(settings.IsModsEnabledFor(_root, modDir));
        Assert.False(settings.EnsureModsMigration(_root, modDir, out bool thirdMutated));
        Assert.False(thirdMutated);
    }

    [Fact]
    public void EnsureModsMigration_before_workspace_load_defers_false_caches_negative_and_migrates_on_load()
    {
        string customModDir = Path.Combine(_root, "custom-mods");
        var settings = new Settings();

        // Simulate startup before Workspace.Latest loads: no enabled mod in default folder or env.
        string? prevEnv = Environment.GetEnvironmentVariable("Game_MODS_FOLDER");
        try
        {
            Environment.SetEnvironmentVariable("Game_MODS_FOLDER", null);

            Assert.False(settings.EnsureModsMigration(
                _root, modFolder: null, canPersistFalse: false, out bool firstMutated));
            Assert.False(firstMutated);
            Assert.Null(settings.ExplicitModsEnabledFor(_root));

            // Negative result is cached in memory while workspace is still unloaded (disk is not re-read).
            Directory.CreateDirectory(Path.Combine(_root, "Mods", "Binaries"));
            File.WriteAllText(Path.Combine(_root, "Mods", "Binaries", "mod-state.txt"), "gm-commands on\n");
            Assert.False(settings.EnsureModsMigration(
                _root, modFolder: null, canPersistFalse: false, out bool cachedMutated));
            Assert.False(cachedMutated);
            Assert.Null(settings.ExplicitModsEnabledFor(_root));

            // Once Workspace.Latest arrives with its resolved modFolder, cache is bypassed and migration persists true.
            Directory.CreateDirectory(customModDir);
            File.WriteAllText(Path.Combine(customModDir, "mod-state.txt"), "gm-commands on\n");
            Assert.True(settings.EnsureModsMigration(
                _root, modFolder: customModDir, canPersistFalse: true, out bool loadedMutated));
            Assert.True(loadedMutated);
            Assert.Equal(true, settings.ExplicitModsEnabledFor(_root));
            Assert.False(settings.NativeModsFor(_root).Enabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable("Game_MODS_FOLDER", prevEnv);
        }
    }

    [Fact]
    public void EnsureModsMigration_before_workspace_load_honors_Game_MODS_FOLDER_relative_and_absolute()
    {
        string customRelative = "custom-rel-mods";
        string customAbs = Path.Combine(_root, customRelative);
        Directory.CreateDirectory(customAbs);
        File.WriteAllText(Path.Combine(customAbs, "mod-state.txt"), "overlay on\n");

        string? prevEnv = Environment.GetEnvironmentVariable("Game_MODS_FOLDER");
        try
        {
            Environment.SetEnvironmentVariable("Game_MODS_FOLDER", customRelative);
            var settingsRel = new Settings();
            Assert.True(settingsRel.EnsureModsMigration(
                _root, modFolder: null, canPersistFalse: false, out bool relMutated));
            Assert.True(relMutated);
            Assert.Equal(true, settingsRel.ExplicitModsEnabledFor(_root));

            Environment.SetEnvironmentVariable("Game_MODS_FOLDER", customAbs);
            var settingsAbs = new Settings();
            Assert.True(settingsAbs.EnsureModsMigration(
                _root, modFolder: null, canPersistFalse: false, out bool absMutated));
            Assert.True(absMutated);
            Assert.Equal(true, settingsAbs.ExplicitModsEnabledFor(_root));
        }
        finally
        {
            Environment.SetEnvironmentVariable("Game_MODS_FOLDER", prevEnv);
        }
    }

    [Fact]
    public async Task EnableModsAsync_and_DisableModsAsync_return_cancelled_result_when_token_already_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var enableResult = await ModsGate.EnableModsAsync(null!, ct: cts.Token);
        Assert.False(enableResult.Succeeded);
        Assert.Equal(L.Text("Operation cancelled."), enableResult.Error);

        var disableResult = await ModsGate.DisableModsAsync(null!, ct: cts.Token);
        Assert.False(disableResult.Succeeded);
        Assert.Equal(L.Text("Operation cancelled."), disableResult.Error);
    }

    [Fact]
    public async Task ModBrowser_ReadAsync_honors_cancelled_CancellationToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var browser = new ModBrowser(null!);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => browser.ReadAsync(ModSource.Official, again: false, cts.Token));
    }

    [Fact]
    public async Task ModBrowser_ReadAsync_cancelled_caller_does_not_poison_concurrent_uncancelled_caller()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<ModRepositoryView>(TaskCreationOptions.RunContinuationsAsynchronously);
        int readCalls = 0;
        bool receivedCancelableToken = false;

        using var browser = new ModBrowser(null!, (source, stop) =>
        {
            Interlocked.Increment(ref readCalls);
            receivedCancelableToken = stop.CanBeCanceled;
            started.TrySetResult();
            return gate.Task;
        });

        using var cts = new CancellationTokenSource();
        var cancelledCaller = browser.ReadAsync(ModSource.Official, again: true, cts.Token);
        await started.Task;

        var concurrentCaller = browser.ReadAsync(ModSource.Official, again: true, CancellationToken.None);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledCaller);

        var expected = new ModRepositoryView(
            ModSource.Official,
            [],
            new Dictionary<string, IReadOnlyList<ModRelease>>(),
            DateTimeOffset.UtcNow);
        gate.SetResult(expected);

        var actual = await concurrentCaller;
        Assert.Same(expected, actual);
        Assert.Equal(1, readCalls);
        Assert.False(receivedCancelableToken);
    }

    [Fact]
    public void Migration_stays_false_when_mod_state_only_has_disabled_mods()
    {
        string modDir = Path.Combine(_root, "Mods", "Binaries");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod-state.txt"), "gm-commands off\noverlay off\n");

        var settings = new Settings();
        Assert.False(settings.IsModsEnabledFor(_root, modDir));
        Assert.False(settings.EnsureModsMigration(_root, modDir));
    }

    [Fact]
    public void Explicit_saved_false_is_never_overridden_by_mod_state_txt()
    {
        string modDir = Path.Combine(_root, "Mods", "Binaries");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod-state.txt"), "gm-commands on\noverlay on\n");

        var settings = new Settings();
        settings.SetModsEnabled(false, _root);

        Assert.Equal(false, settings.ExplicitModsEnabledFor(_root));
        Assert.False(settings.IsModsEnabledFor(_root, modDir));
        Assert.False(settings.EnsureModsMigration(_root, modDir));
        Assert.False(settings.NativeModsFor(_root).Enabled);
    }

    // ---- 2. Master toggle OFF preserves mod-state.txt, sets Game_MODS=0, and disables LECE ----

    [Fact]
    public async Task Disabling_Mods_preserves_mod_state_and_emits_Game_MODS_0_without_LECE()
    {
        string modDir = Path.Combine(_root, "Mods", "Binaries");
        Directory.CreateDirectory(modDir);
        string stateFile = Path.Combine(modDir, "mod-state.txt");
        string originalState = "gm-commands on\noverlay on\ncustom-mod off\n";
        File.WriteAllText(stateFile, originalState);

        var settings = new Settings();
        settings.SetModsEnabled(true, _root);
        var enabledEnv = NativeModsLaunch.ModsSuppressionEnvironment(_root, settings, modDir);
        Assert.True(enabledEnv.TryGetValue("Game_MODS", out string? enabledGameMods));
        Assert.Null(enabledGameMods);

        // Master toggle OFF
        settings.SetModsEnabled(false, _root);
        Assert.False(settings.IsModsEnabledFor(_root, modDir));
        Assert.False(settings.NativeModsFor(_root).Enabled);

        // mod-state.txt is completely untouched
        Assert.Equal(originalState, File.ReadAllText(stateFile));
        var choices = ModCatalog.ReadChoices(modDir);
        Assert.True(choices["gm-commands"]);
        Assert.True(choices["overlay"]);
        Assert.False(choices["custom-mod"]);

        // Server-only suppression environment passes Game_MODS=0
        var serverEnv = NativeModsLaunch.ModsSuppressionEnvironment(_root, settings, modDir);
        Assert.NotNull(serverEnv);
        Assert.Equal("0", serverEnv!["Game_MODS"]);

        // Full client launch plan also passes Game_MODS=0 and strips LECE vars
        var plan = await NativeModsLaunch.PrepareAsync(_root, settings, isReleaseInstall: false, modFolder: modDir);
        Assert.True(plan.Ok);
        Assert.Equal("0", plan.Environment["Game_MODS"]);
        Assert.Null(plan.Environment["LECE_HOST_DIR"]);

        // Re-enabling restores state cleanly and strips inherited Game_MODS=0
        settings.SetModsEnabled(true, _root);
        Assert.True(settings.IsModsEnabledFor(_root, modDir));
        Assert.True(settings.NativeModsFor(_root).Enabled);
        var reEnabledEnv = NativeModsLaunch.ModsSuppressionEnvironment(_root, settings, modDir);
        Assert.True(reEnabledEnv.TryGetValue("Game_MODS", out string? reEnabledGameMods));
        Assert.Null(reEnabledGameMods);
        Assert.Equal(originalState, File.ReadAllText(stateFile));
    }

    // ---- 3. Default starter mods + graceful missing index handling ----

    [Fact]
    public void DefaultStarterModIds_contains_expected_starter_mods()
    {
        Assert.Equal(["gm-commands", "overlay", "bug-reporter"], ModsGate.DefaultStarterModIds);
    }

    [Fact]
    public void SelectStarterModsToInstall_skips_installed_and_gracefully_ignores_missing_registry_entries()
    {
        var gm = MakeBrowseItem("gm-commands", "GM Commands");
        var overlay = MakeBrowseItem("overlay", "Overlay");
        // "bug-reporter" is intentionally omitted to simulate not yet being published in the registry index.
        var installed = new[]
        {
            new ModEntry("gm-commands", "1.0.0", "feature", [], true, "Installed", "", "", "", "hash", "GM Commands"),
        };

        var (toInstall, missing) = ModsGate.SelectStarterModsToInstall([gm, overlay], installed);

        Assert.Single(toInstall);
        Assert.Equal("overlay", toInstall[0].Listing.Id);
        Assert.Single(missing);
        Assert.Equal("bug-reporter", missing[0]);
    }

    [Fact]
    public void SelectStarterModsToInstall_returns_all_three_when_present_and_uninstalled()
    {
        var items = new[]
        {
            MakeBrowseItem("gm-commands", "GM Commands"),
            MakeBrowseItem("overlay", "Overlay"),
            MakeBrowseItem("bug-reporter", "Advanced Bug Reporter"),
        };

        var (toInstall, missing) = ModsGate.SelectStarterModsToInstall(items, []);

        Assert.Equal(["gm-commands", "overlay", "bug-reporter"], toInstall.Select(i => i.Listing.Id).ToArray());
        Assert.Empty(missing);
    }

    // ---- 4. Bug reports tab visibility & 4-char short code ----

    [Fact]
    public void Bug_reports_tab_is_visible_in_Simple_mode_and_Advanced_mode()
    {
        Assert.True(Editions.IsSimpleModeSection("Bug reports"));
        Assert.Contains("Bug reports", Editions.SimpleModeSections);
        // Also ensure Mods, Tools, Settings remain in Simple mode
        Assert.True(Editions.IsSimpleModeSection("Mods"));
        Assert.True(Editions.IsSimpleModeSection("Tools"));
        Assert.True(Editions.IsSimpleModeSection("Settings"));
    }

    [Fact]
    public void BugReportId_accepts_legacy_hex_and_4_char_alphanumeric_short_codes()
    {
        Assert.True(BugReportId.IsValid("br-20260412-143022-a1b2"));
        Assert.Equal("a1b2", BugReportId.ShortCode("br-20260412-143022-a1b2"));

        Assert.True(BugReportId.IsValid("br-20260412-143022-k4m9"));
        Assert.Equal("k4m9", BugReportId.ShortCode("br-20260412-143022-k4m9"));

        Assert.False(BugReportId.IsValid("br-20260412-143022-K4M9"));
        Assert.Equal("", BugReportId.ShortCode("invalid"));
    }

    static BrowseItem MakeBrowseItem(string id, string name)
    {
        var listing = new ModListing(
            id, name, "Starter mod", "LocalExile", "1.0.0", "feature", false, $"mods/{id}", [], false);
        return new BrowseItem(ModSource.Official, listing, null, null);
    }
}
