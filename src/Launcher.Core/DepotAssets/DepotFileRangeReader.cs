using LocalExile.Client.Waypoint;

namespace Launcher.Core.DepotAssets;

/// <summary>Metadata for a single chunk in a Steam depot file.</summary>
public sealed record DepotChunkDescriptor(
    byte[] ChunkId,
    ulong Offset,
    uint CompressedLength,
    uint UncompressedLength,
    uint Checksum = 0)
{
    public string ChunkIdHex => Convert.ToHexStringLower(ChunkId);
}

/// <summary>Metadata for a single file in a Steam depot manifest.</summary>
public sealed record DepotFileDescriptor(
    string FileName,
    ulong TotalSize,
    IReadOnlyList<DepotChunkDescriptor> Chunks);

/// <summary>Metadata for a Steam depot manifest.</summary>
public sealed record DepotManifestDescriptor(
    uint DepotId,
    ulong ManifestId,
    IReadOnlyList<DepotFileDescriptor> Files)
{
    public DepotFileDescriptor? FindFile(string virtualPath)
    {
        string target = virtualPath.Replace('\\', '/').TrimStart('/');
        foreach (var file in Files)
        {
            string candidate = file.FileName.Replace('\\', '/').TrimStart('/');
            if (candidate.Equals(target, StringComparison.OrdinalIgnoreCase))
                return file;
        }
        return null;
    }
}

/// <summary>Abstraction over Steam depot manifest &amp; chunk retrieval (real <see cref="SteamDepotSession"/> or test fake).</summary>
public interface IDepotChunkSource
{
    Task<DepotManifestDescriptor> GetManifestAsync(
        uint appId,
        uint depotId,
        ulong manifestId,
        CancellationToken ct = default);

    Task<byte[]> DownloadChunkAsync(
        uint appId,
        uint depotId,
        ulong manifestId,
        DepotChunkDescriptor chunk,
        CancellationToken ct = default);
}

/// <summary>
/// Random-access byte-range reader over a single Steam depot file that fetches and caches
/// ONLY the Steam chunks intersecting each requested <c>(offset, length)</c> range.
/// </summary>
public sealed class DepotFileRangeReader
{
    public const int MaxSingleReadBytes = 256 * 1024 * 1024;
    public const int MaxMemoryCacheChunks = 64;
    public const long MaxMemoryCacheBytes = 64L * 1024 * 1024;

    private readonly IDepotChunkSource _source;
    private readonly uint _appId;
    private readonly uint _depotId;
    private readonly ulong _manifestId;
    private readonly DepotChunkDescriptor[] _sortedChunks;
    private readonly ulong[] _prefixMaxEnd;
    private readonly string? _chunkCacheRoot;
    private readonly string? _chunkCacheDir;
    private readonly int _maxMemoryCacheChunks;
    private readonly long _maxMemoryCacheBytes;
    private readonly long _maxDiskChunkCacheBytes;
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Data)>> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, byte[] Data)> _cacheLru = new();
    private long _memoryCacheBytes;
    private long _downloadedBytes;

    public DepotFileRangeReader(
        IDepotChunkSource source,
        uint appId,
        uint depotId,
        ulong manifestId,
        DepotFileDescriptor file,
        string? chunkCacheRoot)
        : this(source, appId, depotId, manifestId, file, chunkCacheRoot, MaxMemoryCacheBytes, MaxMemoryCacheChunks, DepotAssetCache.DefaultMaxChunksBytes)
    {
    }

    public DepotFileRangeReader(
        IDepotChunkSource source,
        uint appId,
        uint depotId,
        ulong manifestId,
        DepotFileDescriptor file,
        string? chunkCacheRoot = null,
        long maxMemoryCacheBytes = MaxMemoryCacheBytes,
        int maxMemoryCacheChunks = MaxMemoryCacheChunks,
        long maxDiskChunkCacheBytes = DepotAssetCache.DefaultMaxChunksBytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(file);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxMemoryCacheBytes, 0, nameof(maxMemoryCacheBytes));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxMemoryCacheChunks, 0, nameof(maxMemoryCacheChunks));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxDiskChunkCacheBytes, 0, nameof(maxDiskChunkCacheBytes));
        if (file.TotalSize > long.MaxValue)
            throw new InvalidDataException($"Depot file '{file.FileName}' size {file.TotalSize} exceeds supported 64-bit signed range.");

        _source = source;
        _appId = appId;
        _depotId = depotId;
        _manifestId = manifestId;
        FileName = file.FileName;
        TotalSize = (long)file.TotalSize;
        _maxMemoryCacheBytes = maxMemoryCacheBytes;
        _maxMemoryCacheChunks = maxMemoryCacheChunks;
        _maxDiskChunkCacheBytes = maxDiskChunkCacheBytes;
        _sortedChunks = file.Chunks.OrderBy(c => c.Offset).ToArray();
        _prefixMaxEnd = new ulong[_sortedChunks.Length];
        ulong maxEnd = 0;
        for (int i = 0; i < _sortedChunks.Length; i++)
        {
            ulong end = GetChunkEnd(_sortedChunks[i]);
            if (end > maxEnd)
                maxEnd = end;
            _prefixMaxEnd[i] = maxEnd;
        }
        _chunkCacheRoot = string.IsNullOrWhiteSpace(chunkCacheRoot) ? null : Path.GetFullPath(chunkCacheRoot);
        _chunkCacheDir = _chunkCacheRoot is null
            ? null
            : Path.Combine(_chunkCacheRoot, depotId.ToString(System.Globalization.CultureInfo.InvariantCulture), manifestId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    internal long MemoryCacheBytes { get { lock (_cacheGate) return _memoryCacheBytes; } }

    internal int MemoryCacheChunkCount { get { lock (_cacheGate) return _memoryCache.Count; } }

    public string FileName { get; }

    public long TotalSize { get; }

    public long DownloadedBytes => Interlocked.Read(ref _downloadedBytes);

    /// <summary>Reads exactly <paramref name="length"/> bytes starting at <paramref name="offset"/>.</summary>
    public async Task<byte[]> ReadRangeAsync(long offset, int length, CancellationToken ct = default)
    {
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Offset must be non-negative.");
        if (length < 0 || length > MaxSingleReadBytes)
            throw new ArgumentOutOfRangeException(nameof(length), length, $"Read length must be between 0 and {MaxSingleReadBytes}.");
        if (length == 0)
            return [];
        if (offset > TotalSize || length > TotalSize - offset)
            throw new EndOfStreamException($"Requested range [{offset}, {(ulong)offset + (ulong)length}) exceeds file '{FileName}' size {TotalSize}.");

        byte[] output = new byte[length];
        ulong reqStart = (ulong)offset;
        ulong reqEnd = reqStart + (ulong)length;

        int firstIdx = FindFirstIntersectingChunk(reqStart);
        ulong nextExpected = reqStart;

        for (int i = firstIdx; i < _sortedChunks.Length; i++)
        {
            var chunk = _sortedChunks[i];
            if (chunk.Offset >= reqEnd)
                break;

            ulong chunkEnd = GetChunkEnd(chunk);
            if (chunkEnd <= nextExpected)
                continue;

            if (chunk.Offset > nextExpected)
                throw new InvalidDataException($"Gap in depot chunks for '{FileName}' at offset {nextExpected} (next chunk starts at {chunk.Offset}).");

            byte[] chunkBytes = await GetChunkBytesAsync(chunk, ct).ConfigureAwait(false);
            if ((uint)chunkBytes.Length < chunk.UncompressedLength)
                throw new InvalidDataException($"Chunk '{chunk.ChunkIdHex}' returned {chunkBytes.Length} bytes, expected {chunk.UncompressedLength}.");

            ulong overlapStart = nextExpected;
            ulong overlapEnd = Math.Min(reqEnd, chunkEnd);
            int srcOffset = checked((int)(overlapStart - chunk.Offset));
            int dstOffset = checked((int)(overlapStart - reqStart));
            int count = checked((int)(overlapEnd - overlapStart));

            Buffer.BlockCopy(chunkBytes, srcOffset, output, dstOffset, count);
            nextExpected = overlapEnd;
            if (nextExpected == reqEnd)
                break;
        }

        if (nextExpected != reqEnd)
            throw new InvalidDataException($"Incomplete sparse read on '{FileName}' [{offset}, {reqEnd}): assembled {nextExpected - reqStart} of {length} bytes.");

        return output;
    }

    private static ulong GetChunkEnd(DepotChunkDescriptor chunk)
    {
        if (chunk.UncompressedLength > ulong.MaxValue - chunk.Offset)
            throw new InvalidDataException($"Chunk '{chunk.ChunkIdHex}' offset {chunk.Offset} + length {chunk.UncompressedLength} overflows 64-bit range.");
        return chunk.Offset + chunk.UncompressedLength;
    }

    private int FindFirstIntersectingChunk(ulong targetOffset)
    {
        int lo = 0;
        int hi = _sortedChunks.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (_prefixMaxEnd[mid] <= targetOffset)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    private bool TryGetFromMemoryCache(string key, out byte[] data)
    {
        lock (_cacheGate)
        {
            if (_memoryCache.TryGetValue(key, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                data = node.Value.Data;
                return true;
            }
        }
        data = [];
        return false;
    }

    private void PutInMemoryCache(string key, byte[] data)
    {
        lock (_cacheGate)
        {
            if (_memoryCache.TryGetValue(key, out var existing))
            {
                _memoryCacheBytes -= existing.Value.Data.Length;
                _cacheLru.Remove(existing);
                _memoryCache.Remove(key);
            }

            if (data.Length > _maxMemoryCacheBytes)
                return;

            var node = _cacheLru.AddFirst((key, data));
            _memoryCache[key] = node;
            _memoryCacheBytes = data.Length > long.MaxValue - _memoryCacheBytes
                ? long.MaxValue
                : _memoryCacheBytes + data.Length;
            while ((_memoryCache.Count > _maxMemoryCacheChunks || _memoryCacheBytes > _maxMemoryCacheBytes)
                && _cacheLru.Last is { } oldest)
            {
                _cacheLru.RemoveLast();
                _memoryCache.Remove(oldest.Value.Key);
                _memoryCacheBytes -= oldest.Value.Data.Length;
            }
        }
    }

    private async Task<byte[]> GetChunkBytesAsync(DepotChunkDescriptor chunk, CancellationToken ct)
    {
        string hex = chunk.ChunkId.Length > 0 ? chunk.ChunkIdHex : string.Empty;
        if (hex.Length > 0 && TryGetFromMemoryCache(hex, out byte[] cached))
            return cached;

        bool canCacheOnDisk = _chunkCacheDir is not null && hex.Length > 0;
        if (canCacheOnDisk)
        {
            string diskPath = Path.Combine(_chunkCacheDir!, hex);
            if (File.Exists(diskPath) && DualModPackageValidator.IsPhysicalPath(diskPath))
            {
                try
                {
                    byte[] diskBytes = await File.ReadAllBytesAsync(diskPath, ct).ConfigureAwait(false);
                    bool lengthMatches = (uint)diskBytes.Length == chunk.UncompressedLength;
                    bool checksumMatches = chunk.Checksum == 0 || ComputeSteamAdler32(diskBytes) == chunk.Checksum;
                    if (lengthMatches && checksumMatches)
                    {
                        try { File.SetLastWriteTimeUtc(diskPath, DateTime.UtcNow); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        PutInMemoryCache(hex, diskBytes);
                        return diskBytes;
                    }

                    // Delete corrupted cached chunk so it is re-fetched cleanly.
                    if (DualModPackageValidator.IsPhysicalPath(diskPath))
                        try { File.Delete(diskPath); } catch { }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        byte[] downloaded = await _source.DownloadChunkAsync(_appId, _depotId, _manifestId, chunk, ct).ConfigureAwait(false);
        if ((uint)downloaded.Length != chunk.UncompressedLength)
            throw new InvalidDataException($"Downloaded chunk '{chunk.ChunkIdHex}' returned {downloaded.Length} bytes, expected {chunk.UncompressedLength}.");
        if (chunk.Checksum != 0 && ComputeSteamAdler32(downloaded) != chunk.Checksum)
            throw new InvalidDataException($"Downloaded chunk '{chunk.ChunkIdHex}' failed Steam Adler-32 verification.");

        Interlocked.Add(ref _downloadedBytes, chunk.CompressedLength > 0 ? chunk.CompressedLength : downloaded.Length);
        if (hex.Length > 0)
            PutInMemoryCache(hex, downloaded);

        if (canCacheOnDisk && DualModPackageValidator.IsPhysicalPath(_chunkCacheDir!))
        {
            string? tmpPath = null;
            try
            {
                Directory.CreateDirectory(_chunkCacheDir!);
                if (DualModPackageValidator.IsPhysicalPath(_chunkCacheDir!))
                {
                    string diskPath = Path.Combine(_chunkCacheDir!, hex);
                    if (DualModPackageValidator.IsPhysicalPath(diskPath))
                    {
                        tmpPath = Path.Combine(_chunkCacheDir!, $".tmp-{hex}-{Guid.NewGuid():N}");
                        await File.WriteAllBytesAsync(tmpPath, downloaded, ct).ConfigureAwait(false);
                        File.Move(tmpPath, diskPath, overwrite: true);
                        tmpPath = null;
                        if (_chunkCacheRoot is not null)
                            DepotAssetCache.EnforceDirectoryLimitThrottled(_chunkCacheRoot, _maxDiskChunkCacheBytes, SearchOption.AllDirectories, downloaded.Length, protectedPath: diskPath);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (tmpPath is not null)
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
            catch
            {
                if (tmpPath is not null)
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        return downloaded;
    }

    /// <summary>Computes Steam's zero-seeded Adler-32 checksum matching <c>DepotManifest.ChunkData.Checksum</c>.</summary>
    public static uint ComputeSteamAdler32(ReadOnlySpan<byte> data)
    {
        const uint mod = 65521;
        uint a = 0;
        uint b = 0;
        for (int i = 0; i < data.Length; i++)
        {
            a += data[i];
            if (a >= mod) a -= mod;
            b += a;
            if (b >= mod) b -= mod;
        }
        return (b << 16) | a;
    }
}
