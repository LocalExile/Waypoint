using System.Net.Http;
using System.Text.Json;
using Launcher.Core.NativeMods;
using LocalExile.Client.Waypoint;

namespace Waypoint;

/// <summary>Result of enabling or disabling the unified Mods gate (LECE + default starter mods).</summary>
sealed record ModsGateResult(bool Succeeded, string? Error = null, IReadOnlyList<string>? Warnings = null);

/// <summary>
/// Coordinates the unified Mods gate shared by both WPF and Avalonia:
/// enabling mods installs LECE when missing or broken and installs recommended starter mods
/// (<see cref="DefaultStarterModIds"/>); disabling mods turns off LECE and sets <c>Game_MODS=0</c>
/// while keeping all installed mods and <c>mod-state.txt</c> completely intact.
/// </summary>
static class ModsGate
{
    static readonly SemaphoreSlim GateLock = new(1, 1);

    /// <summary>Starter mods installed automatically the first time Mods are enabled (toggleable off).</summary>
    public static readonly string[] DefaultStarterModIds = ["gm-commands", "overlay", "bug-reporter"];

    /// <summary>Returns whether Mods are enabled for the current folder,
    /// running first-use migration if needed.</summary>
    public static bool IsEnabled(Shared shared)
    {
        string root = Environment.CurrentDirectory;
        var latest = shared.Workspace.Latest;
        string? modFolder = latest?.ModEnvironment?.Folder;
        bool enabled = shared.Settings.EnsureModsMigration(
            root,
            modFolder,
            canPersistFalse: latest is not null,
            out bool mutated);
        if (mutated) shared.Settings.Save();
        return enabled;
    }

    /// <summary>
    /// Selects which starter mods should be installed from <paramref name="officialItems"/>, skipping any already
    /// present in <paramref name="installed"/> and gracefully ignoring IDs not yet published in the registry index.
    /// </summary>
    internal static (IReadOnlyList<BrowseItem> ToInstall, IReadOnlyList<string> MissingFromIndex)
        SelectStarterModsToInstall(
            IReadOnlyList<BrowseItem> officialItems,
            IReadOnlyList<ModEntry> installed,
            IReadOnlyList<string>? starterIds = null)
    {
        var ids = starterIds ?? DefaultStarterModIds;
        var installedIds = new HashSet<string>(installed.Select(e => e.Id), StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, BrowseItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in officialItems)
            byId.TryAdd(item.Listing.Id, item);

        var toInstall = new List<BrowseItem>();
        var missing = new List<string>();
        foreach (string id in ids)
        {
            if (installedIds.Contains(id)) continue;
            if (!byId.TryGetValue(id, out var item))
            {
                missing.Add(id);
                continue;
            }
            if (item.Offer == ModOffer.Install && item.CanAct)
                toInstall.Add(item);
        }
        return (toInstall, missing);
    }

    /// <summary>
    /// Enables Mods for the current folder: installs LECE when missing or broken, persists
    /// <c>ModsEnabled=true</c> + <c>NativeMods.Enabled=true</c> atomically, and installs any missing starter mods
    /// from the official repository (non-fatal if a starter mod is not yet published or fails to download).
    /// </summary>
    public static async Task<ModsGateResult> EnableModsAsync(
        Shared shared,
        Action<string>? progress = null,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return new(false, L.Text("Operation cancelled."));
        if (!await GateLock.WaitAsync(0, CancellationToken.None))
            return new(false, L.Text("A workspace operation is in progress."));

        bool persistedEnabled = false;
        try
        {
            if (NativeModsLaunch.CannotMutateNow(shared) is { } blocked)
                return new(false, blocked);

            string root = Environment.CurrentDirectory;
            var pref = shared.Settings.NativeModsFor(root);
            bool isRelease = Repo.IsInstall;
            var mode = isRelease ? ExtenderInstallMode.ProxyVersionDll : NativeModsExtender.ParseMode(pref.Mode);
            string? modFolder = shared.Workspace.Latest?.ModEnvironment?.Folder;

            NativeModsHealth health;
            try
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(L.Text("Checking LECE (LocalExile Client Extender)…"));
                health = await Task.Run(
                    () => NativeModsExtender.GetHealthAsync(
                        root, optedIn: true, isRelease, mode, modFolder: modFolder),
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new(false, L.Text("Operation cancelled."));
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                return new(false, L.Describe(ex.Message));
            }

            if (health.ClientIsLink)
                return new(false, L.Text(
                    "Cannot install LECE into a linked Client folder. Make a local copy of the game client first."));

            if (health.ClientBuild is not null && !health.BuildSupported)
                return new(false, L.Text(
                    "Client build {0} is not supported by LECE (supported: 3.29.3c, 3.29.3d).",
                    health.ClientBuild));

            if (!NativeModsLaunch.IsExtenderIntact(health))
            {
                NativeModsOperationResult? installed;
                try
                {
                    installed = await NativeModsLaunch.InstallFromGitHubAsync(
                        shared, text => progress?.Invoke(text), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return new(false, L.Text("Operation cancelled."));
                }
                catch (Exception ex) when (IsExpectedFailure(ex))
                {
                    return new(false, L.Describe(ex.Message));
                }
                if (installed is null) return new(false, L.Text("A workspace operation is in progress."));
                if (!installed.Succeeded) return new(false, installed.Message);
            }

            NativeModsOperationResult? activated;
            try
            {
                progress?.Invoke(L.Text("Activating LECE…"));
                activated = await NativeModsLaunch.ApplyPreferenceAsync(
                    shared, enabled: true, mode, syncModsEnabled: true, notify: false, ct: ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new(false, L.Text("Operation cancelled."));
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                return new(false, L.Describe(ex.Message));
            }
            if (activated is null) return new(false, L.Text("A workspace operation is in progress."));
            if (!activated.Succeeded) return new(false, activated.Message);

            persistedEnabled = true;
            var warnings = new List<string>();
            try
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(L.Text("Loading starter mods…"));
                await shared.Workspace.RefreshAsync();
                var entries = shared.Workspace.Latest is { } state ? ModCatalog.Read(state) : [];
                var browser = shared.ModBrowser;
                await browser.ReadAsync(ModSource.Official, again: false, ct);
                var officialItems = browser.Items(ModSource.Official, entries);
                var (toInstall, missing) = SelectStarterModsToInstall(officialItems, entries);
                foreach (string missingId in missing)
                    shared.Logs.Write(
                        $"[mods-gate] starter mod '{missingId}' is not yet in the official repository index; skipping.",
                        Severity.Info);

                foreach (var item in toInstall)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        progress?.Invoke(L.Text("Installing {0}…", item.Title));
                        BridgeResult? installResult = await browser.InstallAsync(item, stop: ct);
                        if (installResult is null)
                        {
                            string warn = L.Text(
                                "Could not install starter mod {0}: another operation is already in progress.",
                                item.Title);
                            shared.Logs.Write($"[mods-gate] {warn}", Severity.Warning);
                            warnings.Add(warn);
                        }
                        else if (!installResult.Ok)
                        {
                            string warn = L.Text(
                                "Could not install starter mod {0}: {1}",
                                item.Title,
                                installResult.Message);
                            shared.Logs.Write($"[mods-gate] {warn}", Severity.Warning);
                            warnings.Add(warn);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsExpectedFailure(ex))
                    {
                        string warn = L.Text("Could not install starter mod {0}: {1}", item.Title, ex.Message);
                        shared.Logs.Write($"[mods-gate] {warn}", Severity.Warning);
                        warnings.Add(warn);
                    }
                }
                await shared.Workspace.RefreshAsync();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                string warn = L.Text("Mods and LECE were enabled, but starter mod installation was cancelled.");
                shared.Logs.Write($"[mods-gate] {warn}", Severity.Info);
                warnings.Add(warn);
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                string warn = L.Text(
                    "Mods and LECE were enabled, but starter mods could not be checked: {0}",
                    ex.Message);
                shared.Logs.Write($"[mods-gate] {warn}", Severity.Warning);
                warnings.Add(warn);
            }

            return new(true, Warnings: warnings.Count > 0 ? warnings : null);
        }
        finally
        {
            GateLock.Release();
            if (persistedEnabled) NativeModsLaunch.NotifyStateChanged();
        }
    }

    /// <summary>
    /// Disables Mods for the current folder: deactivates LECE on disk and atomically persists
    /// <c>ModsEnabled=false</c> + <c>NativeMods.Enabled=false</c> so future launches pass <c>Game_MODS=0</c>,
    /// while leaving all installed mods and <c>mod-state.txt</c> untouched.
    /// </summary>
    public static async Task<ModsGateResult> DisableModsAsync(Shared shared, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return new(false, L.Text("Operation cancelled."));
        if (!await GateLock.WaitAsync(0, CancellationToken.None))
            return new(false, L.Text("A workspace operation is in progress."));

        try
        {
            if (NativeModsLaunch.CannotMutateNow(shared) is { } blocked)
                return new(false, blocked);

            string root = Environment.CurrentDirectory;
            var pref = shared.Settings.NativeModsFor(root);
            bool isRelease = Repo.IsInstall;
            var mode = isRelease ? ExtenderInstallMode.ProxyVersionDll : NativeModsExtender.ParseMode(pref.Mode);

            NativeModsOperationResult? result;
            try
            {
                result = await NativeModsLaunch.ApplyPreferenceAsync(
                    shared, enabled: false, mode, syncModsEnabled: true, notify: true, ct: ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new(false, L.Text("Operation cancelled."));
            }
            catch (Exception ex) when (IsExpectedFailure(ex))
            {
                return new(false, L.Describe(ex.Message));
            }
            if (result is null) return new(false, L.Text("A workspace operation is in progress."));
            if (!result.Succeeded) return new(false, result.Message);

            return new(true);
        }
        finally
        {
            GateLock.Release();
        }
    }

    static bool IsExpectedFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or HttpRequestException or JsonException or TaskCanceledException;
}
