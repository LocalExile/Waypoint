namespace Launcher.Core;

/// <summary>
/// Thread-safe, deduplicating coordinator for background mod compatibility checks.
/// Cancels superseded in-flight checks, runs Tier 1 static checks first and raises <see cref="Changed"/>,
/// then optionally runs Tier 2 Gateway script dry-run and raises <see cref="Changed"/> again.
/// </summary>
public sealed class ModCompatibilityCoordinator : IDisposable
{
    private static readonly StringComparison RootComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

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
        bool bypassCache,
        CancellationToken cancellationToken);

    private readonly object _gate = new();
    private readonly Tier1Runner _tier1;
    private readonly Tier2Runner _tier2;

    private bool _disposed;
    private long _requestSeq;
    private long _lastAcceptedSeq;
    private long _generation;
    private string? _lastKey;
    private string? _currentRoot;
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

    public event Action<ModLoadoutCheckReport?>? Changed;

    public ModLoadoutCheckReport? Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>Returns <see cref="Current"/> only if it belongs to <paramref name="root"/>; otherwise null.</summary>
    public ModLoadoutCheckReport? CurrentForRoot(string? root)
    {
        string normalized = NormalizeRoot(root);
        lock (_gate)
        {
            if (_current is null || _currentRoot is null) return null;
            return string.Equals(_currentRoot, normalized, RootComparison) ? _current : null;
        }
    }

    public bool IsChecking
    {
        get { lock (_gate) return _isChecking; }
    }

    public string? LastLoadoutKey
    {
        get { lock (_gate) return _lastKey; }
    }

    /// <summary>Cancels any in-flight check and clears cached state (e.g. when leaving a supported workspace).</summary>
    public void Clear()
    {
        CancellationTokenSource? cts;
        bool hadState;
        lock (_gate)
        {
            if (_disposed) return;
            hadState = _current is not null || _isChecking || _lastKey is not null;
            _generation++;
            _lastAcceptedSeq = ++_requestSeq;
            _lastKey = null;
            _currentRoot = null;
            _current = null;
            _isChecking = false;
            _activeTask = Task.FromResult<ModLoadoutCheckReport?>(null);
            cts = _activeCts;
            _activeCts = null;
        }
        CancelSafely(cts);
        if (hadState) RaiseChanged(null);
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
    /// Forces a fresh compatibility check even if the loadout key matches the previous check,
    /// bypassing both coordinator deduplication and the Tier 2 dry-run result cache.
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
        // Snapshot mutable inputs on the caller thread; perform all disk I/O (including key hashing) off the UI thread.
        var modSnapshot = mods.ToArray();
        IReadOnlyDictionary<string, ModListing>? catalogSnapshot = catalog is null
            ? null
            : new Dictionary<string, ModListing>(
                catalog,
                catalog is Dictionary<string, ModListing> d ? d.Comparer : StringComparer.OrdinalIgnoreCase);
        IReadOnlySet<string>? builtInModulesSnapshot = builtInModules is null
            ? null
            : new HashSet<string>(
                builtInModules,
                builtInModules is HashSet<string> hs ? hs.Comparer : StringComparer.Ordinal);
        string normalizedRoot = NormalizeRoot(root);
        long requestSeq;
        lock (_gate)
        {
            if (_disposed) return Task.FromResult<ModLoadoutCheckReport?>(null);
            requestSeq = ++_requestSeq;
        }

        var completion = new TaskCompletionSource<ModLoadoutCheckReport?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(async () =>
        {
            CancellationTokenSource? previousCts = null;
            CancellationTokenSource? nextCts = null;
            long generation = 0;
            ModLoadoutCheckReport? finalReport = null;
            bool failed = false;

            try
            {
                string key = ModLoadoutChecker.ComputeLoadoutKey(
                    root, modSnapshot, modFolder, installedClientVersion, installedExtenderVersion);

                Task<ModLoadoutCheckReport?>? existingTask = null;
                ModLoadoutCheckReport? currentForStart = null;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        completion.TrySetResult(null);
                        return;
                    }

                    if (requestSeq < _lastAcceptedSeq)
                    {
                        existingTask = _activeTask;
                    }
                    else if (!force && string.Equals(key, _lastKey, StringComparison.Ordinal))
                    {
                        existingTask = _activeTask;
                    }
                    else
                    {
                        _lastAcceptedSeq = requestSeq;
                        previousCts = _activeCts;
                        nextCts = new CancellationTokenSource();
                        _activeCts = nextCts;
                        _lastKey = key;
                        _generation++;
                        generation = _generation;
                        _isChecking = true;
                        _activeTask = completion.Task;
                        currentForStart = _current;
                    }
                }

                if (existingTask is not null)
                {
                    var existing = await existingTask.ConfigureAwait(false);
                    completion.TrySetResult(existing);
                    return;
                }

                CancelSafely(previousCts);
                RaiseChanged(currentForStart);

                bool hasEnabledScripts = modSnapshot.Any(m => m.Enabled && m.IsScript);
                var token = nextCts!.Token;

                token.ThrowIfCancellationRequested();
                var tier1Report = _tier1(
                    root, modSnapshot, modFolder, installedClientVersion,
                    catalogSnapshot, builtInModulesSnapshot, installedExtenderVersion, token);

                bool runTier2 = tier1Report.GatewayDryRunAvailable && hasEnabledScripts && !token.IsCancellationRequested;
                if (TryPublish(generation, normalizedRoot, tier1Report, stillChecking: runTier2))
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
                    var tier2Report = await _tier2(root, tier1Report, modSnapshot, modFolder, force, token)
                        .ConfigureAwait(false);
                    if (TryPublish(generation, normalizedRoot, tier2Report, stillChecking: false))
                    {
                        finalReport = tier2Report;
                        RaiseChanged(tier2Report);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer check, Clear(), or Dispose().
            }
            catch (Exception)
            {
                failed = true;
            }
            finally
            {
                bool shouldNotifyFailure = false;
                lock (_gate)
                {
                    if (nextCts is not null && _generation == generation)
                    {
                        _isChecking = false;
                        if (failed)
                            _lastKey = null;
                        if (ReferenceEquals(_activeCts, nextCts))
                            _activeCts = null;
                        shouldNotifyFailure = failed && !_disposed;
                    }
                }
                nextCts?.Dispose();
                if (shouldNotifyFailure)
                    RaiseChanged(finalReport);
                completion.TrySetResult(finalReport);
            }
        });

        return completion.Task;
    }

    private bool TryPublish(long generation, string normalizedRoot, ModLoadoutCheckReport report, bool stillChecking)
    {
        lock (_gate)
        {
            if (_disposed || _generation != generation) return false;
            _current = report;
            _currentRoot = normalizedRoot;
            _isChecking = stillChecking;
            return true;
        }
    }

    private void RaiseChanged(ModLoadoutCheckReport? report)
    {
        var handler = Changed;
        if (handler is null) return;
        try { handler.Invoke(report); }
        catch { }
    }

    private static string NormalizeRoot(string? root) =>
        string.IsNullOrWhiteSpace(root) ? "" : Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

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
