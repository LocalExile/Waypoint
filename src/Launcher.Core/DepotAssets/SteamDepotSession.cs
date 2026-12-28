using System.Collections.Concurrent;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;

namespace Launcher.Core.DepotAssets;

/// <summary>Thrown when Steam rejects access to a depot or manifest (e.g., region lock or missing license).</summary>
public sealed class DepotAccessException(string message, EResult result, bool isRegionLocked, bool isNotAvailable)
    : Exception(message)
{
    public EResult Result { get; } = result;
    public bool IsRegionLocked { get; } = isRegionLocked;
    public bool IsNotAvailable { get; } = isNotAvailable;
}

/// <summary>
/// SteamKit2 3.5.0 session implementing <see cref="IDepotChunkSource"/> for targeted depot manifest
/// and chunk downloads with QR/credentials/refresh-token auth and CDN server failover.
/// </summary>
public sealed class SteamDepotSession : IDepotChunkSource, IAsyncDisposable, IDisposable
{
    private const int MaxServerFailoverAttempts = 5;

    private readonly SteamClient _client;
    private readonly CallbackManager _callbacks;
    private readonly SteamUser _steamUser;
    private readonly SteamApps _steamApps;
    private readonly SteamContent _steamContent;
    private readonly Client _cdnClient;
    private readonly CancellationTokenSource _pumpCts = new();
    private readonly Task _pumpTask;

    private readonly ConcurrentDictionary<uint, byte[]> _depotKeys = new();
    private IReadOnlyList<Server>? _cdnServers;
    private TaskCompletionSource<bool>? _connectTcs;
    private TaskCompletionSource<SteamUser.LoggedOnCallback>? _logOnTcs;
    private bool _disposed;

    public SteamDepotSession()
    {
        _client = new SteamClient();
        _callbacks = new CallbackManager(_client);
        _steamUser = _client.GetHandler<SteamUser>()!;
        _steamApps = _client.GetHandler<SteamApps>()!;
        _steamContent = _client.GetHandler<SteamContent>()!;
        _cdnClient = new Client(_client);

        _callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => _connectTcs?.TrySetResult(true));
        _callbacks.Subscribe<SteamClient.DisconnectedCallback>(cb =>
        {
            _connectTcs?.TrySetException(new IOException("Disconnected from Steam before connection completed."));
            if (!cb.UserInitiated)
                _logOnTcs?.TrySetException(new IOException("Disconnected from Steam while logging on."));
        });
        _callbacks.Subscribe<SteamUser.LoggedOnCallback>(cb => _logOnTcs?.TrySetResult(cb));

        _pumpTask = Task.Run(PumpCallbacksLoop);
    }

    public bool IsConnected => _client.IsConnected;

    public bool IsLoggedOn { get; private set; }

    public string? LoggedOnAccountName { get; private set; }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_client.IsConnected)
            return;

        _connectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => _connectTcs.TrySetCanceled(ct));
        _client.Connect();
        await _connectTcs.Task.ConfigureAwait(false);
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
        }).ConfigureAwait(false);

        onChallengeUrl(session.ChallengeURL);
        session.ChallengeURLChanged = () => onChallengeUrl(session.ChallengeURL);

        var result = await session.PollingWaitForResultAsync(ct).ConfigureAwait(false);
        await LogOnCoreAsync(result.AccountName, result.RefreshToken, ct).ConfigureAwait(false);
        return new SteamChunkCredentials(result.AccountName, result.RefreshToken);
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
        }).ConfigureAwait(false);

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
        byte[] depotKey = await GetDepotKeyAsync(appId, depotId, ct).ConfigureAwait(false);
        var servers = await GetCdnServersAsync(ct).ConfigureAwait(false);

        ulong requestCode = await _steamContent.GetManifestRequestCode(depotId, appId, manifestId, "public", "").ConfigureAwait(false);
        if (requestCode == 0)
        {
            throw new DepotAccessException(
                $"Steam did not grant a manifest request code for app {appId}, depot {depotId}, manifest {manifestId}.",
                EResult.AccessDenied,
                isRegionLocked: true,
                isNotAvailable: true);
        }

        Exception? lastError = null;
        int attempts = Math.Min(servers.Count, MaxServerFailoverAttempts);
        for (int i = 0; i < attempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            var server = servers[i];
            try
            {
                var skManifest = await _cdnClient.DownloadManifestAsync(
                    depotId,
                    manifestId,
                    requestCode,
                    server,
                    depotKey).ConfigureAwait(false);

                return ConvertManifest(skManifest);
            }
            catch (Exception ex) when (ex is HttpRequestException or SteamKitWebRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        throw new IOException($"Failed to download manifest {depotId}/{manifestId} from Steam CDN.", lastError);
    }

    public async Task<byte[]> DownloadChunkAsync(
        uint appId,
        uint depotId,
        ulong manifestId,
        DepotChunkDescriptor chunk,
        CancellationToken ct = default)
    {
        EnsureLoggedOn();
        byte[] depotKey = await GetDepotKeyAsync(appId, depotId, ct).ConfigureAwait(false);
        var servers = await GetCdnServersAsync(ct).ConfigureAwait(false);

        var skChunk = new DepotManifest.ChunkData(
            chunk.ChunkId,
            chunk.Checksum,
            chunk.Offset,
            chunk.CompressedLength,
            chunk.UncompressedLength);

        byte[] buffer = new byte[chunk.UncompressedLength];
        Exception? lastError = null;
        int attempts = Math.Min(servers.Count, MaxServerFailoverAttempts);
        for (int i = 0; i < attempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            var server = servers[i];
            try
            {
                int written = await _cdnClient.DownloadDepotChunkAsync(
                    depotId,
                    skChunk,
                    server,
                    buffer,
                    depotKey).ConfigureAwait(false);

                if (written == buffer.Length)
                    return buffer;

                byte[] exact = new byte[written];
                Buffer.BlockCopy(buffer, 0, exact, 0, written);
                return exact;
            }
            catch (Exception ex) when (ex is HttpRequestException or SteamKitWebRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        throw new IOException($"Failed to download chunk {chunk.ChunkIdHex} for depot {depotId} from Steam CDN.", lastError);
    }

    private async Task LogOnCoreAsync(string accountName, string refreshToken, CancellationToken ct)
    {
        _logOnTcs = new TaskCompletionSource<SteamUser.LoggedOnCallback>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => _logOnTcs.TrySetCanceled(ct));

        _steamUser.LogOn(new SteamUser.LogOnDetails
        {
            Username = accountName,
            AccessToken = refreshToken,
            ShouldRememberPassword = true,
        });

        var cb = await _logOnTcs.Task.ConfigureAwait(false);
        if (cb.Result != EResult.OK)
        {
            bool regionLocked = cb.Result is EResult.Blocked or EResult.AccountLockedDown or EResult.AccessDenied;
            throw new DepotAccessException(
                $"Steam sign-in failed: {cb.Result} ({cb.ExtendedResult}).",
                cb.Result,
                isRegionLocked: regionLocked,
                isNotAvailable: false);
        }

        IsLoggedOn = true;
        LoggedOnAccountName = accountName;
    }

    private async Task<byte[]> GetDepotKeyAsync(uint appId, uint depotId, CancellationToken ct)
    {
        if (_depotKeys.TryGetValue(depotId, out byte[]? cached))
            return cached;

        var job = _steamApps.GetDepotDecryptionKey(depotId, appId);
        var cb = await job.ToTask().WaitAsync(ct).ConfigureAwait(false);
        if (cb.Result != EResult.OK || cb.DepotKey is null || cb.DepotKey.Length == 0)
        {
            bool isAccessDenied = cb.Result is EResult.AccessDenied or EResult.NotLoggedOn or EResult.AccountLockedDown or EResult.Blocked;
            bool isNotAvailable = cb.Result is EResult.InvalidParam or EResult.FileNotFound or EResult.NoMatch or EResult.AccessDenied;
            throw new DepotAccessException(
                $"Steam denied decryption key for app {appId}, depot {depotId}: {cb.Result}.",
                cb.Result,
                isRegionLocked: isAccessDenied,
                isNotAvailable: isNotAvailable);
        }

        _depotKeys[depotId] = cb.DepotKey;
        return cb.DepotKey;
    }

    private async Task<IReadOnlyList<Server>> GetCdnServersAsync(CancellationToken ct)
    {
        if (_cdnServers is { Count: > 0 })
            return _cdnServers;

        var raw = await _steamContent.GetServersForSteamPipe().WaitAsync(ct).ConfigureAwait(false);
        var list = raw
            .Where(s => s is not null && !s.SteamChinaOnly && s.Type is "SteamCache" or "CDN")
            .OrderBy(s => s.WeightedLoad)
            .ToList();

        if (list.Count == 0)
            list = raw.Where(s => s is not null).OrderBy(s => s.WeightedLoad).ToList();

        if (list.Count == 0)
            throw new IOException("Steam returned no CDN servers for depot download.");

        _cdnServers = list;
        return list;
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
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsLoggedOn || !_client.IsConnected)
            throw new InvalidOperationException("SteamDepotSession is not signed in.");
    }

    private void PumpCallbacksLoop()
    {
        while (!_pumpCts.IsCancellationRequested)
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

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _pumpCts.Cancel();
        try { _client.Disconnect(); } catch { }
        try { _pumpTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cdnClient.Dispose();
        _pumpCts.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
