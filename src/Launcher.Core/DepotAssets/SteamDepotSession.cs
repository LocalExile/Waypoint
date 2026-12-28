using System.Security.Cryptography;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;

namespace Launcher.Core.DepotAssets;

/// <summary>Thrown when Steam rejects access to a depot or manifest (e.g., region lock or missing license).</summary>
public sealed class DepotAccessException(
    string message,
    EResult result,
    bool isRegionLocked,
    bool isNotAvailable,
    bool isAuthRejected = false)
    : Exception(message)
{
    public EResult Result { get; } = result;
    public bool IsRegionLocked { get; } = isRegionLocked;
    public bool IsNotAvailable { get; } = isNotAvailable;
    public bool IsAuthRejected { get; } = isAuthRejected;
}

/// <summary>
/// SteamKit2 3.5.0 session implementing <see cref="IDepotChunkSource"/> for targeted depot manifest
/// and chunk downloads with QR/credentials/refresh-token auth and CDN server failover.
/// </summary>
public sealed class SteamDepotSession : IDepotChunkSource, IAsyncDisposable, IDisposable
{
    private const int MaxServerFailoverAttempts = 5;
    public const uint MaxChunkUncompressedBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultLogOnTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultManifestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultChunkTimeout = TimeSpan.FromSeconds(60);

    private readonly SteamClient _client;
    private readonly CallbackManager _callbacks;
    private readonly SteamUser _steamUser;
    private readonly SteamApps _steamApps;
    private readonly SteamContent _steamContent;
    private readonly Client _cdnClient;
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly Task _pumpTask;
    private readonly Lock _stateGate = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _logOnGate = new(1, 1);

    private readonly Dictionary<uint, byte[]> _depotKeys = new();
    private Server[]? _cdnServers;
    private TaskCompletionSource<bool>? _connectTcs;
    private TaskCompletionSource<SteamUser.LoggedOnCallback>? _logOnTcs;
    private volatile bool _isLoggedOn;
    private bool _disposed;

    public SteamDepotSession()
    {
        _client = new SteamClient();
        _callbacks = new CallbackManager(_client);
        _steamUser = _client.GetHandler<SteamUser>()!;
        _steamApps = _client.GetHandler<SteamApps>()!;
        _steamContent = _client.GetHandler<SteamContent>()!;
        _cdnClient = new Client(_client);

        _callbacks.Subscribe<SteamClient.ConnectedCallback>(_ =>
        {
            TaskCompletionSource<bool>? tcs;
            lock (_stateGate)
                tcs = _connectTcs;
            tcs?.TrySetResult(true);
        });
        _callbacks.Subscribe<SteamClient.DisconnectedCallback>(cb =>
        {
            _isLoggedOn = false;
            LoggedOnAccountName = null;
            TaskCompletionSource<bool>? connectTcs;
            TaskCompletionSource<SteamUser.LoggedOnCallback>? logOnTcs;
            lock (_stateGate)
            {
                connectTcs = _connectTcs;
                logOnTcs = _logOnTcs;
            }
            connectTcs?.TrySetException(new IOException("Disconnected from Steam before connection completed."));
            if (!cb.UserInitiated)
                logOnTcs?.TrySetException(new IOException("Disconnected from Steam while logging on."));
        });
        _callbacks.Subscribe<SteamUser.LoggedOnCallback>(cb =>
        {
            TaskCompletionSource<SteamUser.LoggedOnCallback>? tcs;
            lock (_stateGate)
                tcs = _logOnTcs;
            tcs?.TrySetResult(cb);
        });

        var pumpToken = _pumpCts.Token;
        _pumpTask = Task.Run(() => PumpCallbacksLoop(pumpToken));
    }

    public bool IsConnected => _client.IsConnected;

    public bool IsLoggedOn
    {
        get => _isLoggedOn;
        private set => _isLoggedOn = value;
    }

    public string? LoggedOnAccountName { get; private set; }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        using var timeoutCts = CreateLinkedTimeout(ct, DefaultConnectTimeout);
        CancellationToken linked = timeoutCts.Token;

        try
        {
            await _connectGate.WaitAsync(linked).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out connecting to Steam after {DefaultConnectTimeout.TotalSeconds:0}s.");
        }
        TaskCompletionSource<bool>? tcs = null;
        try
        {
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_client.IsConnected)
                    return;

                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _connectTcs = tcs;
            }

            using var reg = linked.Register(() => tcs.TrySetCanceled(linked));
            _client.Connect();
            try
            {
                await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out connecting to Steam after {DefaultConnectTimeout.TotalSeconds:0}s.");
            }
        }
        finally
        {
            if (tcs is not null)
            {
                lock (_stateGate)
                {
                    if (ReferenceEquals(_connectTcs, tcs))
                        _connectTcs = null;
                }
            }
            _connectGate.Release();
        }
    }

    public async Task LogOnWithRefreshTokenAsync(string accountName, string refreshToken, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);

        await ConnectAsync(ct).ConfigureAwait(false);
        await LogOnCoreAsync(accountName, refreshToken, ct).ConfigureAwait(false);
    }

    public async Task<SteamChunkCredentials> AuthenticateViaQrAsync(
        Action<string> onChallengeUrl,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onChallengeUrl);
        await ConnectAsync(ct).ConfigureAwait(false);

        var session = await _client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
        {
            IsPersistentSession = true,
            DeviceFriendlyName = "Waypoint",
        }).WaitAsync(ct).ConfigureAwait(false);

        onChallengeUrl(session.ChallengeURL);
        session.ChallengeURLChanged = () => onChallengeUrl(session.ChallengeURL);
        try
        {
            var result = await session.PollingWaitForResultAsync(ct).ConfigureAwait(false);
            await LogOnCoreAsync(result.AccountName, result.RefreshToken, ct).ConfigureAwait(false);
            return new SteamChunkCredentials(result.AccountName, result.RefreshToken);
        }
        finally
        {
            session.ChallengeURLChanged = null;
        }
    }

    public async Task<SteamChunkCredentials> AuthenticateViaCredentialsAsync(
        string username,
        string password,
        IAuthenticator authenticator,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        ArgumentNullException.ThrowIfNull(authenticator);

        await ConnectAsync(ct).ConfigureAwait(false);

        var session = await _client.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
        {
            Username = username,
            Password = password,
            IsPersistentSession = true,
            DeviceFriendlyName = "Waypoint",
            Authenticator = authenticator,
        }).WaitAsync(ct).ConfigureAwait(false);

        var result = await session.PollingWaitForResultAsync(ct).ConfigureAwait(false);
        await LogOnCoreAsync(result.AccountName, result.RefreshToken, ct).ConfigureAwait(false);
        return new SteamChunkCredentials(result.AccountName, result.RefreshToken);
    }

    public async Task<DepotManifestDescriptor> GetManifestAsync(
        uint appId,
        uint depotId,
        ulong manifestId,
        CancellationToken ct = default)
    {
        EnsureLoggedOn();
        using var timeoutCts = CreateLinkedTimeout(ct, DefaultManifestTimeout);
        CancellationToken linked = timeoutCts.Token;

        byte[] depotKey;
        IReadOnlyList<Server> servers;
        ulong requestCode;
        try
        {
            depotKey = await GetDepotKeyAsync(appId, depotId, linked).ConfigureAwait(false);
            servers = await GetCdnServersAsync(linked).ConfigureAwait(false);
            requestCode = await _steamContent.GetManifestRequestCode(depotId, appId, manifestId, "public", "").WaitAsync(linked).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out requesting manifest {depotId}/{manifestId} after {DefaultManifestTimeout.TotalSeconds:0}s.");
        }

        if (requestCode == 0)
        {
            throw new DepotAccessException(
                $"Steam did not grant a manifest request code for app {appId}, depot {depotId}, manifest {manifestId}.",
                EResult.AccessDenied,
                isRegionLocked: false,
                isNotAvailable: true);
        }

        Exception? lastError = null;
        int attempts = Math.Min(servers.Count, MaxServerFailoverAttempts);
        TimeSpan perAttemptTimeout = ComputePerAttemptTimeout(DefaultManifestTimeout, attempts);
        for (int i = 0; i < attempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            var server = servers[i];
            using var attemptCts = CreateLinkedTimeout(ct, perAttemptTimeout);
            CancellationToken attemptToken = attemptCts.Token;
            try
            {
                var skManifest = await _cdnClient.DownloadManifestAsync(
                    depotId,
                    manifestId,
                    requestCode,
                    server,
                    depotKey).WaitAsync(attemptToken).ConfigureAwait(false);

                return ConvertManifest(skManifest);
            }
            catch (OperationCanceledException) when (attemptToken.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                lastError = new TimeoutException($"Timed out downloading manifest {depotId}/{manifestId} from CDN attempt {i + 1}/{attempts} after {perAttemptTimeout.TotalSeconds:0.#}s.");
            }
            catch (Exception ex) when (ex is HttpRequestException or SteamKitWebRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        if (lastError is TimeoutException timeoutEx)
            throw timeoutEx;
        throw new IOException($"Failed to download manifest {depotId}/{manifestId} from Steam CDN.", lastError);
    }

    public async Task<byte[]> DownloadChunkAsync(
        uint appId,
        uint depotId,
        ulong manifestId,
        DepotChunkDescriptor chunk,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if (chunk.UncompressedLength > MaxChunkUncompressedBytes)
            throw new InvalidDataException($"Depot chunk '{chunk.ChunkIdHex}' uncompressed length {chunk.UncompressedLength} exceeds limit {MaxChunkUncompressedBytes}.");

        EnsureLoggedOn();
        using var timeoutCts = CreateLinkedTimeout(ct, DefaultChunkTimeout);
        CancellationToken linked = timeoutCts.Token;

        byte[] depotKey;
        IReadOnlyList<Server> servers;
        try
        {
            depotKey = await GetDepotKeyAsync(appId, depotId, linked).ConfigureAwait(false);
            servers = await GetCdnServersAsync(linked).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out downloading chunk {chunk.ChunkIdHex} after {DefaultChunkTimeout.TotalSeconds:0}s.");
        }

        var skChunk = new DepotManifest.ChunkData(
            chunk.ChunkId,
            chunk.Checksum,
            chunk.Offset,
            chunk.CompressedLength,
            chunk.UncompressedLength);

        Exception? lastError = null;
        int attempts = Math.Min(servers.Count, MaxServerFailoverAttempts);
        TimeSpan perAttemptTimeout = ComputePerAttemptTimeout(DefaultChunkTimeout, attempts);
        for (int i = 0; i < attempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            byte[] buffer = new byte[chunk.UncompressedLength];
            var server = servers[i];
            using var attemptCts = CreateLinkedTimeout(ct, perAttemptTimeout);
            CancellationToken attemptToken = attemptCts.Token;
            try
            {
                int written = await _cdnClient.DownloadDepotChunkAsync(
                    depotId,
                    skChunk,
                    server,
                    buffer,
                    depotKey).WaitAsync(attemptToken).ConfigureAwait(false);

                if (written < 0 || written > buffer.Length)
                    throw new InvalidDataException($"Depot chunk '{chunk.ChunkIdHex}' returned invalid byte count {written} (buffer {buffer.Length}).");

                if (written == buffer.Length)
                    return buffer;

                byte[] exact = new byte[written];
                Buffer.BlockCopy(buffer, 0, exact, 0, written);
                return exact;
            }
            catch (OperationCanceledException) when (attemptToken.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                lastError = new TimeoutException($"Timed out downloading chunk {chunk.ChunkIdHex} from CDN attempt {i + 1}/{attempts} after {perAttemptTimeout.TotalSeconds:0.#}s.");
            }
            catch (Exception ex) when (ex is HttpRequestException or SteamKitWebRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        if (lastError is TimeoutException timeoutEx)
            throw timeoutEx;
        throw new IOException($"Failed to download chunk {chunk.ChunkIdHex} for depot {depotId} from Steam CDN.", lastError);
    }

    private async Task LogOnCoreAsync(string accountName, string refreshToken, CancellationToken ct)
    {
        using var timeoutCts = CreateLinkedTimeout(ct, DefaultLogOnTimeout);
        CancellationToken linked = timeoutCts.Token;

        try
        {
            await _logOnGate.WaitAsync(linked).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out signing in to Steam after {DefaultLogOnTimeout.TotalSeconds:0}s.");
        }
        TaskCompletionSource<SteamUser.LoggedOnCallback>? tcs = null;
        try
        {
            lock (_stateGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                tcs = new TaskCompletionSource<SteamUser.LoggedOnCallback>(TaskCreationOptions.RunContinuationsAsynchronously);
                _logOnTcs = tcs;
            }

            using var reg = linked.Register(() => tcs.TrySetCanceled(linked));
            _steamUser.LogOn(new SteamUser.LogOnDetails
            {
                Username = accountName,
                AccessToken = refreshToken,
                ShouldRememberPassword = true,
            });

            SteamUser.LoggedOnCallback cb;
            try
            {
                cb = await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out signing in to Steam after {DefaultLogOnTimeout.TotalSeconds:0}s.");
            }

            if (cb.Result != EResult.OK)
            {
                bool regionLocked = cb.Result is EResult.RegionLocked or EResult.Blocked or EResult.AccountLockedDown;
                bool authRejected = cb.Result is EResult.InvalidPassword
                    or EResult.Expired
                    or EResult.Revoked
                    or EResult.AccountLoginDeniedNeedTwoFactor
                    or EResult.AccessDenied
                    or EResult.InvalidLoginAuthCode
                    or EResult.AccountLogonDenied
                    or EResult.AccountLogonDeniedNoMail
                    or EResult.TwoFactorCodeMismatch;
                throw new DepotAccessException(
                    $"Steam sign-in failed: {cb.Result} ({cb.ExtendedResult}).",
                    cb.Result,
                    isRegionLocked: regionLocked,
                    isNotAvailable: false,
                    isAuthRejected: authRejected);
            }

            IsLoggedOn = true;
            LoggedOnAccountName = accountName;
        }
        finally
        {
            if (tcs is not null)
            {
                lock (_stateGate)
                {
                    if (ReferenceEquals(_logOnTcs, tcs))
                        _logOnTcs = null;
                }
            }
            _logOnGate.Release();
        }
    }

    private async Task<byte[]> GetDepotKeyAsync(uint appId, uint depotId, CancellationToken ct)
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_depotKeys.TryGetValue(depotId, out byte[]? cached))
                return cached.ToArray();
        }

        var job = _steamApps.GetDepotDecryptionKey(depotId, appId);
        var cb = await job.ToTask().WaitAsync(ct).ConfigureAwait(false);
        if (cb.Result != EResult.OK || cb.DepotKey is null || cb.DepotKey.Length == 0)
        {
            bool isRegionLocked = cb.Result is EResult.RegionLocked or EResult.Blocked or EResult.AccountLockedDown;
            bool isNotAvailable = cb.Result is EResult.InvalidParam or EResult.FileNotFound or EResult.NoMatch or EResult.AccessDenied;
            throw new DepotAccessException(
                $"Steam denied decryption key for app {appId}, depot {depotId}: {cb.Result}.",
                cb.Result,
                isRegionLocked: isRegionLocked,
                isNotAvailable: isNotAvailable);
        }

        byte[] copy = cb.DepotKey.ToArray();
        lock (_stateGate)
        {
            if (_disposed)
            {
                CryptographicOperations.ZeroMemory(cb.DepotKey);
                CryptographicOperations.ZeroMemory(copy);
                throw new ObjectDisposedException(nameof(SteamDepotSession));
            }
            if (_depotKeys.TryGetValue(depotId, out byte[]? previous))
                CryptographicOperations.ZeroMemory(previous);
            _depotKeys[depotId] = cb.DepotKey;
        }
        return copy;
    }

    private async Task<IReadOnlyList<Server>> GetCdnServersAsync(CancellationToken ct)
    {
        Server[]? cached = Volatile.Read(ref _cdnServers);
        if (cached is { Length: > 0 })
            return cached;

        var raw = await _steamContent.GetServersForSteamPipe().WaitAsync(ct).ConfigureAwait(false);
        var list = raw
            .Where(s => s is not null && !s.SteamChinaOnly && s.Type is "SteamCache" or "CDN")
            .OrderBy(s => s.WeightedLoad)
            .ToArray();

        if (list.Length == 0)
            list = raw.Where(s => s is not null).OrderBy(s => s.WeightedLoad).ToArray();

        if (list.Length == 0)
            throw new IOException("Steam returned no CDN servers for depot download.");

        Volatile.Write(ref _cdnServers, list);
        return list;
    }

    internal static TimeSpan ComputePerAttemptTimeout(TimeSpan totalBudget, int attempts)
    {
        int clamped = Math.Max(1, attempts);
        long ticks = Math.Max(TimeSpan.FromSeconds(1).Ticks, totalBudget.Ticks / clamped);
        return TimeSpan.FromTicks(ticks);
    }

    private static CancellationTokenSource CreateLinkedTimeout(CancellationToken ct, TimeSpan timeout)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        return linked;
    }

    private static DepotManifestDescriptor ConvertManifest(DepotManifest skManifest)
    {
        var files = new List<DepotFileDescriptor>(skManifest.Files?.Count ?? 0);
        if (skManifest.Files is not null)
        {
            foreach (var f in skManifest.Files)
            {
                if (f.Flags.HasFlag(EDepotFileFlag.Directory))
                    continue;

                var chunks = new List<DepotChunkDescriptor>(f.Chunks.Count);
                foreach (var c in f.Chunks)
                {
                    if (c.ChunkID is null)
                        continue;
                    chunks.Add(new DepotChunkDescriptor(
                        c.ChunkID,
                        c.Offset,
                        c.CompressedLength,
                        c.UncompressedLength,
                        c.Checksum));
                }

                files.Add(new DepotFileDescriptor(f.FileName, f.TotalSize, chunks));
            }
        }

        return new DepotManifestDescriptor(skManifest.DepotID, skManifest.ManifestGID, files);
    }

    private void EnsureLoggedOn()
    {
        lock (_stateGate)
            ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsLoggedOn || !_client.IsConnected)
            throw new InvalidOperationException("SteamDepotSession is not signed in.");
    }

    private void PumpCallbacksLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                _callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(100));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep pumping until disposed.
            }
        }
    }

    private bool BeginDispose(out TaskCompletionSource<bool>? connectTcs, out TaskCompletionSource<SteamUser.LoggedOnCallback>? logOnTcs)
    {
        lock (_stateGate)
        {
            if (_disposed)
            {
                connectTcs = null;
                logOnTcs = null;
                return false;
            }

            _disposed = true;
            _isLoggedOn = false;
            LoggedOnAccountName = null;
            connectTcs = _connectTcs;
            logOnTcs = _logOnTcs;
            _connectTcs = null;
            _logOnTcs = null;
            return true;
        }
    }

    private void ZeroDepotKeys()
    {
        lock (_stateGate)
        {
            foreach (var kv in _depotKeys)
                CryptographicOperations.ZeroMemory(kv.Value);
            _depotKeys.Clear();
        }
    }

    public void Dispose()
    {
        if (!BeginDispose(out var connectTcs, out var logOnTcs))
            return;

        connectTcs?.TrySetCanceled();
        logOnTcs?.TrySetCanceled();
        _pumpCts.Cancel();
        try { _client.Disconnect(); } catch { }
        try { _pumpTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        ZeroDepotKeys();
        _cdnClient.Dispose();
        if (_pumpTask.IsCompleted)
            _pumpCts.Dispose();
        else
            _ = _pumpTask.ContinueWith(_ => _pumpCts.Dispose(), TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        if (!BeginDispose(out var connectTcs, out var logOnTcs))
            return;

        connectTcs?.TrySetCanceled();
        logOnTcs?.TrySetCanceled();
        _pumpCts.Cancel();
        try { _client.Disconnect(); } catch { }
        try
        {
            await _pumpTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch { }

        ZeroDepotKeys();
        _cdnClient.Dispose();
        if (_pumpTask.IsCompleted)
            _pumpCts.Dispose();
        else
            _ = _pumpTask.ContinueWith(_ => _pumpCts.Dispose(), TaskScheduler.Default);
    }
}
