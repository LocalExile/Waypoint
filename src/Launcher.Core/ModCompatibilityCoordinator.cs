namespace Launcher.Core;

/// <summary>
/// Thread-safe, deduplicating coordinator for background mod compatibility checks.
/// Cancels superseded in-flight checks, runs Tier 1 static checks first and raises <see cref="Changed"/>,
/// then optionally runs Tier 2 Gateway script dry-run and raises <see cref="Changed"/> again.
/// </summary>
public sealed class ModCompatibilityCoordinator : IDisposable
{
    internal delegate ModLoadoutCheckReport Tier1Runner(
        string root,
        IReadOnlyList<ModEntry> mods,
        string? modFolder,
        string? installedClientVersion,
        IReadOnlyDictionary<string, ModListing>? catalog,
        IReadOnlySet<string>? builtInModules,
        string? installedExtenderVersion,
        CancellationToken cancellationToken);

    internal delegate Task<ModLoadoutCheckReport> Tier2Runner(
        string root,
        ModLoadoutCheckReport baseReport,
        IReadOnlyList<ModEntry> mods,
        string? modFolder,
        CancellationToken cancellationToken);

    private readonly object _gate = new();
    private readonly Tier1Runner _tier1;
    private readonly Tier2Runner _tier2;

    private bool _disposed;
    private long _generation;
    private string? _lastKey;
    private CancellationTokenSource? _activeCts;
    private ModLoadoutCheckReport? _current;
    private bool _isChecking;
    private Task<ModLoadoutCheckReport?> _activeTask = Task.FromResult<ModLoadoutCheckReport?>(null);

    public ModCompatibilityCoordinator()
        : this(ModLoadoutChecker.Check, ModLoadoutChecker.RunGatewayDryRunAsync)
    {
    }

    internal ModCompatibilityCoordinator(Tier1Runner tier1, Tier2Runner tier2)
    {
        _tier1 = tier1;
        _tier2 = tier2;
    }

    public event Action<ModLoadoutCheckReport>? Changed;

    public ModLoadoutCheckReport? Current
    {
        get { lock (_gate) return _current; }
    }

    public bool IsChecking
    {
        get { lock (_gate) return _isChecking; }
    }

    public string? LastLoadoutKey
    {
        get { lock (_gate) return _lastKey; }
    }

    /// <summary>
    /// Schedules a compatibility check if the computed loadout key differs from the last checked/in-flight key.
    /// Returns a task that completes with the final report for this request (or the existing task if deduplicated).
    /// </summary>
    public Task<ModLoadoutCheckReport?> RequestCheck(
        string root,
        IReadOnlyList<ModEntry> mods,
        string? modFolder = null,
        string? installedClientVersion = null,
        IReadOnlyDictionary<string, ModListing>? catalog = null,
        IReadOnlySet<string>? builtInModules = null,
        string? installedExtenderVersion = null) =>
        ScheduleCore(root, mods, modFolder, installedClientVersion, catalog, builtInModules,
            installedExtenderVersion, force: false);

    /// <summary>
    /// Forces a fresh compatibility check even if the loadout key matches the previous check.
    /// </summary>
    public Task<ModLoadoutCheckReport?> ForceRecheck(
        string root,
        IReadOnlyList<ModEntry> mods,
        string? modFolder = null,
        string? installedClientVersion = null,
        IReadOnlyDictionary<string, ModListing>? catalog = null,
        IReadOnlySet<string>? builtInModules = null,
        string? installedExtenderVersion = null) =>
        ScheduleCore(root, mods, modFolder, installedClientVersion, catalog, builtInModules,
            installedExtenderVersion, force: true);

    private Task<ModLoadoutCheckReport?> ScheduleCore(
        string root,
        IReadOnlyList<ModEntry> mods,
        string? modFolder,
        string? installedClientVersion,
        IReadOnlyDictionary<string, ModListing>? catalog,
        IReadOnlySet<string>? builtInModules,
        string? installedExtenderVersion,
        bool force)
    {
        // Snapshot the mod list and compute key outside the lock (no I/O under locks).
        var modSnapshot = mods.ToArray();
        string key = ModLoadoutChecker.ComputeLoadoutKey(
            root, modSnapshot, modFolder, installedClientVersion, installedExtenderVersion);

        CancellationTokenSource? previousCts;
        CancellationTokenSource nextCts;
        long generation;
        var completion = new TaskCompletionSource<ModLoadoutCheckReport?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_gate)
        {
            if (_disposed) return Task.FromResult<ModLoadoutCheckReport?>(null);

            if (!force && string.Equals(key, _lastKey, StringComparison.Ordinal))
                return _activeTask;

            previousCts = _activeCts;
            nextCts = new CancellationTokenSource();
            _activeCts = nextCts;
            _lastKey = key;
            _generation++;
            generation = _generation;
            _isChecking = true;
            _activeTask = completion.Task;
        }

        CancelSafely(previousCts);

        bool hasEnabledScripts = modSnapshot.Any(m => m.Enabled && m.IsScript);
        var token = nextCts.Token;

        _ = Task.Run(async () =>
        {
            ModLoadoutCheckReport? finalReport = null;
            try
            {
                token.ThrowIfCancellationRequested();
                var tier1Report = _tier1(
                    root, modSnapshot, modFolder, installedClientVersion,
                    catalog, builtInModules, installedExtenderVersion, token);

                bool runTier2 = tier1Report.GatewayDryRunAvailable && hasEnabledScripts && !token.IsCancellationRequested;
                if (TryPublish(generation, tier1Report, stillChecking: runTier2))
                {
                    finalReport = tier1Report;
                    RaiseChanged(tier1Report);
                }
                else
                {
                    return;
                }

                if (runTier2)
                {
                    var tier2Report = await _tier2(root, tier1Report, modSnapshot, modFolder, token)
                        .ConfigureAwait(false);
                    if (TryPublish(generation, tier2Report, stillChecking: false))
                    {
                        finalReport = tier2Report;
                        RaiseChanged(tier2Report);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer check or Dispose().
            }
            finally
            {
                lock (_gate)
                {
                    if (_generation == generation)
                    {
                        _isChecking = false;
                        if (ReferenceEquals(_activeCts, nextCts))
                            _activeCts = null;
                    }
                }
                nextCts.Dispose();
                completion.TrySetResult(finalReport);
            }
        });

        return completion.Task;
    }

    private bool TryPublish(long generation, ModLoadoutCheckReport report, bool stillChecking)
    {
        lock (_gate)
        {
            if (_disposed || _generation != generation) return false;
            _current = report;
            _isChecking = stillChecking;
            return true;
        }
    }

    private void RaiseChanged(ModLoadoutCheckReport report)
    {
        var handler = Changed;
        handler?.Invoke(report);
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            _isChecking = false;
            cts = _activeCts;
            _activeCts = null;
        }
        CancelSafely(cts);
    }
}
