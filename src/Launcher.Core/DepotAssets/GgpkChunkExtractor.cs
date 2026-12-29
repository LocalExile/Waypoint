using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Launcher.Core.DepotAssets;

/// <summary>
/// Sparse chunked <c>Content.ggpk</c> extractor for pre-3.11.2 (3.0.0–3.11.1) Path of Exile depots.
/// Reads only the root <c>GGPK</c> record, the <c>PDIR</c> directory records along the requested path,
/// and the target <c>FILE</c> record bytes via <see cref="DepotFileRangeReader"/> — never touching sibling subtrees.
/// </summary>
public sealed class GgpkChunkExtractor
{
    public const string GgpkFileName = "Content.ggpk";
    public const int MaxPathDepth = 64;
    public const int MaxDirectoryRecordBytes = 64 * 1024 * 1024;
    public const int MaxFileBytes = 256 * 1024 * 1024;
    public const int MaxNameCodeUnits = 4096;
    public const int MaxPdirCacheEntries = 256;
    private const int FallbackLinearScanThreshold = 64;

    private readonly DepotFileRangeReader _reader;
    private readonly ulong _rootPdirOffset;
    private readonly int _maxPdirCacheEntries;
    private readonly Dictionary<ulong, LinkedListNode<(ulong Offset, ParsedPdir Pdir)>> _pdirCache = [];
    private readonly LinkedList<(ulong Offset, ParsedPdir Pdir)> _pdirLru = new();

    private readonly record struct PdirEntry(uint NameHash, ulong Offset);

    private sealed record ParsedPdir(string Name, PdirEntry[] Entries);

    private GgpkChunkExtractor(DepotFileRangeReader reader, ulong rootPdirOffset, int maxPdirCacheEntries = MaxPdirCacheEntries)
    {
        _reader = reader;
        _rootPdirOffset = rootPdirOffset;
        _maxPdirCacheEntries = Math.Max(1, maxPdirCacheEntries);
    }

    internal int CachedPdirCount => _pdirCache.Count;

    public long DownloadedBytes => _reader.DownloadedBytes;

    /// <summary>32-bit MurmurHash2 (seed 0) used for GGPK <c>PDIR</c> entry name hashes.</summary>
    public static uint MurmurHash2(ReadOnlySpan<byte> data, uint seed = 0)
    {
        const uint m = 0x5BD1E995u;
        const int r = 24;

        uint h = seed ^ (uint)data.Length;
        int offset = 0;

        while (offset + 4 <= data.Length)
        {
            uint k = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
            k *= m;
            k ^= k >> r;
            k *= m;

            h *= m;
            h ^= k;
            offset += 4;
        }

        int remaining = data.Length - offset;
        if (remaining == 3) h ^= (uint)data[offset + 2] << 16;
        if (remaining >= 2) h ^= (uint)data[offset + 1] << 8;
        if (remaining >= 1)
        {
            h ^= data[offset];
            h *= m;
        }

        h ^= h >> 13;
        h *= m;
        h ^= h >> 15;
        return h;
    }

    /// <summary>Computes the GGPK <c>PDIR</c> entry hash for a single path segment (lowercase UTF-16LE without trailing NUL).</summary>
    public static uint HashEntryName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return MurmurHash2(Encoding.Unicode.GetBytes(name.ToLowerInvariant()), seed: 0);
    }

    /// <summary>Opens <c>Content.ggpk</c> from a depot manifest and locates its root <c>PDIR</c> record.</summary>
    public static Task<GgpkChunkExtractor> OpenAsync(
        DepotManifestDescriptor manifest,
        IDepotChunkSource source,
        uint appId,
        string? chunkCacheRoot = null,
        CancellationToken ct = default)
        => OpenAsync(manifest, source, appId, chunkCacheRoot, DepotAssetCache.DefaultMaxChunksBytes, ct);

    /// <summary>Opens <c>Content.ggpk</c> from a depot manifest with a custom disk chunk cache cap.</summary>
    public static Task<GgpkChunkExtractor> OpenAsync(
        DepotManifestDescriptor manifest,
        IDepotChunkSource source,
        uint appId,
        string? chunkCacheRoot,
        long maxDiskChunkCacheBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(source);

        var ggpkFile = manifest.FindFile(GgpkFileName)
            ?? throw new FileNotFoundException($"Depot manifest {manifest.DepotId}/{manifest.ManifestId} does not contain '{GgpkFileName}'.");

        var reader = new DepotFileRangeReader(source, appId, manifest.DepotId, manifest.ManifestId, ggpkFile, chunkCacheRoot, maxDiskChunkCacheBytes: maxDiskChunkCacheBytes);
        return OpenAsync(reader, ct);
    }

    /// <summary>Opens a GGPK container over an existing <see cref="DepotFileRangeReader"/>.</summary>
    public static Task<GgpkChunkExtractor> OpenAsync(DepotFileRangeReader reader, CancellationToken ct = default)
        => OpenAsync(reader, MaxPdirCacheEntries, ct);

    internal static async Task<GgpkChunkExtractor> OpenAsync(DepotFileRangeReader reader, int maxPdirCacheEntries, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.TotalSize < 12)
            throw new InvalidDataException($"Content.ggpk too small ({reader.TotalSize} bytes).");

        byte[] head = await reader.ReadRangeAsync(0, 12, ct).ConfigureAwait(false);
        uint recordLen = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        string tag = Encoding.ASCII.GetString(head, 4, 4);
        uint childCount = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8, 4));

        if (!string.Equals(tag, "GGPK", StringComparison.Ordinal))
            throw new InvalidDataException($"Expected 'GGPK' record at offset 0, found '{tag}'.");
        if (childCount == 0 || childCount > 16)
            throw new InvalidDataException($"Unexpected GGPK root child count {childCount}.");

        long expectedLen = 12L + ((long)childCount * 8L);
        if (recordLen < expectedLen || expectedLen > reader.TotalSize)
            throw new InvalidDataException($"Invalid GGPK root record length {recordLen} for {childCount} children.");

        byte[] offsetsBuf = await reader.ReadRangeAsync(12, checked((int)(childCount * 8)), ct).ConfigureAwait(false);
        for (int i = 0; i < childCount; i++)
        {
            ulong candidateOffset = BinaryPrimitives.ReadUInt64LittleEndian(offsetsBuf.AsSpan(i * 8, 8));
            if (candidateOffset == 0 || reader.TotalSize < 8 || candidateOffset > (ulong)reader.TotalSize - 8)
                continue;

            byte[] childHead = await reader.ReadRangeAsync(checked((long)candidateOffset), 8, ct).ConfigureAwait(false);
            if (Encoding.ASCII.GetString(childHead, 4, 4) == "PDIR")
                return new GgpkChunkExtractor(reader, candidateOffset, maxPdirCacheEntries);
        }

        throw new InvalidDataException("GGPK root record does not reference a valid root PDIR.");
    }

    /// <summary>Walks only the <c>PDIR</c> chain for <paramref name="virtualPath"/> and extracts the target <c>FILE</c> payload.</summary>
    public async Task<byte[]> ExtractFileAsync(string virtualPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        string[] segments = virtualPath.Replace('\\', '/').Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Length > MaxPathDepth)
            throw new InvalidDataException($"Invalid GGPK virtual path '{virtualPath}'.");

        ulong currentPdirOffset = _rootPdirOffset;
        var visited = new HashSet<ulong> { currentPdirOffset };

        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            bool isLeaf = i == segments.Length - 1;
            var pdir = await ReadPdirAsync(currentPdirOffset, ct).ConfigureAwait(false);
            uint targetHash = HashEntryName(segment);

            // First check entries whose hash matches (1 probe in the common case).
            ulong? matchedOffset = await FindMatchingEntryAsync(pdir.Entries, segment, targetHash, isLeaf, matchHashOnly: true, ct).ConfigureAwait(false);

            // Fallback linear scan only for small directories if hash wasn't populated (e.g. 0) or mismatched.
            if (matchedOffset is null && pdir.Entries.Length <= FallbackLinearScanThreshold)
                matchedOffset = await FindMatchingEntryAsync(pdir.Entries, segment, targetHash, isLeaf, matchHashOnly: false, ct).ConfigureAwait(false);

            if (matchedOffset is null)
                throw new FileNotFoundException($"Path '{virtualPath}' not found in Content.ggpk (missing segment '{segment}').");

            if (isLeaf)
                return await ReadFilePayloadAsync(matchedOffset.Value, segment, ct).ConfigureAwait(false);

            if (!visited.Add(matchedOffset.Value))
                throw new InvalidDataException($"Cycle detected in Content.ggpk directory tree at offset {matchedOffset.Value}.");

            currentPdirOffset = matchedOffset.Value;
        }

        throw new FileNotFoundException($"Path '{virtualPath}' not found in Content.ggpk.");
    }

    private async Task<ulong?> FindMatchingEntryAsync(
        PdirEntry[] entries,
        string expectedName,
        uint targetHash,
        bool expectFile,
        bool matchHashOnly,
        CancellationToken ct)
    {
        string expectedTag = expectFile ? "FILE" : "PDIR";
        foreach (var entry in entries)
        {
            if (matchHashOnly && entry.NameHash != targetHash)
                continue;
            if (!matchHashOnly && entry.NameHash == targetHash)
                continue; // Already checked in the hash-matched pass.

            if (entry.Offset == 0 || _reader.TotalSize < 12 || entry.Offset > (ulong)_reader.TotalSize - 12)
                continue;

            var (tag, name) = await PeekRecordTagAndNameAsync(entry.Offset, ct).ConfigureAwait(false);
            if (string.Equals(tag, expectedTag, StringComparison.Ordinal)
                && string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Offset;
            }
        }

        return null;
    }

    private async Task<(string Tag, string Name)> PeekRecordTagAndNameAsync(ulong recordOffset, CancellationToken ct)
    {
        long off = checked((long)recordOffset);
        byte[] head = await _reader.ReadRangeAsync(off, 12, ct).ConfigureAwait(false);
        uint recordLen = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        string tag = Encoding.ASCII.GetString(head, 4, 4);
        uint nameLen = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8, 4));

        if (nameLen == 0 || nameLen > MaxNameCodeUnits)
            return (tag, string.Empty);

        int nameOffsetInRecord = tag switch
        {
            "PDIR" => 48, // len(4) + tag(4) + nameLen(4) + entryCount(4) + sha256(32)
            "FILE" => 44, // len(4) + tag(4) + nameLen(4) + sha256(32)
            _ => -1,
        };
        if (nameOffsetInRecord < 0)
            return (tag, string.Empty);

        int nameByteLen = checked((int)(nameLen * 2));
        if ((long)nameOffsetInRecord + nameByteLen > recordLen || (long)nameOffsetInRecord + nameByteLen > _reader.TotalSize - off)
            return (tag, string.Empty);

        byte[] nameBytes = await _reader.ReadRangeAsync(off + nameOffsetInRecord, nameByteLen, ct).ConfigureAwait(false);
        return (tag, DecodeUtf16NullTerminated(nameBytes));
    }

    private async Task<ParsedPdir> ReadPdirAsync(ulong recordOffset, CancellationToken ct)
    {
        if (_pdirCache.TryGetValue(recordOffset, out var cachedNode))
        {
            _pdirLru.Remove(cachedNode);
            _pdirLru.AddFirst(cachedNode);
            return cachedNode.Value.Pdir;
        }

        long off = checked((long)recordOffset);
        if (_reader.TotalSize < 48 || off > _reader.TotalSize - 48)
            throw new InvalidDataException($"PDIR record at offset {recordOffset} is truncated.");

        byte[] head = await _reader.ReadRangeAsync(off, 16, ct).ConfigureAwait(false);
        uint recordLen = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        string tag = Encoding.ASCII.GetString(head, 4, 4);
        uint nameLen = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8, 4));
        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12, 4));

        if (!string.Equals(tag, "PDIR", StringComparison.Ordinal))
            throw new InvalidDataException($"Expected 'PDIR' at offset {recordOffset}, found '{tag}'.");
        if (recordLen > MaxDirectoryRecordBytes || recordLen > _reader.TotalSize - off)
            throw new InvalidDataException($"PDIR record at offset {recordOffset} has invalid length {recordLen}.");
        if (nameLen > MaxNameCodeUnits)
            throw new InvalidDataException($"PDIR record at offset {recordOffset} has invalid name length {nameLen}.");

        int nameByteLen = checked((int)(nameLen * 2));
        long entriesOffset = 48L + nameByteLen;
        long entriesByteLen = (long)entryCount * 12L;
        if (entriesOffset + entriesByteLen > recordLen)
            throw new InvalidDataException($"PDIR entries exceed record length at offset {recordOffset}.");

        byte[] body = await _reader.ReadRangeAsync(off + 48, checked((int)(nameByteLen + entriesByteLen)), ct).ConfigureAwait(false);
        string name = nameByteLen > 0 ? DecodeUtf16NullTerminated(body.AsSpan(0, nameByteLen)) : string.Empty;

        var entries = new PdirEntry[entryCount];
        int pos = nameByteLen;
        for (int i = 0; i < entryCount; i++)
        {
            uint entryHash = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(pos, 4));
            ulong entryOffset = BinaryPrimitives.ReadUInt64LittleEndian(body.AsSpan(pos + 4, 8));
            entries[i] = new PdirEntry(entryHash, entryOffset);
            pos += 12;
        }

        var parsed = new ParsedPdir(name, entries);
        var node = _pdirLru.AddFirst((recordOffset, parsed));
        _pdirCache[recordOffset] = node;
        while (_pdirCache.Count > _maxPdirCacheEntries && _pdirLru.Last is { } oldest)
        {
            _pdirLru.RemoveLast();
            _pdirCache.Remove(oldest.Value.Offset);
        }
        return parsed;
    }

    private async Task<byte[]> ReadFilePayloadAsync(ulong recordOffset, string expectedName, CancellationToken ct)
    {
        long off = checked((long)recordOffset);
        if (_reader.TotalSize < 44 || off > _reader.TotalSize - 44)
            throw new InvalidDataException($"FILE record at offset {recordOffset} is truncated.");

        byte[] head = await _reader.ReadRangeAsync(off, 44, ct).ConfigureAwait(false);
        uint recordLen = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        string tag = Encoding.ASCII.GetString(head, 4, 4);
        uint nameLen = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8, 4));

        if (!string.Equals(tag, "FILE", StringComparison.Ordinal))
            throw new InvalidDataException($"Expected 'FILE' at offset {recordOffset}, found '{tag}'.");
        if (nameLen == 0 || nameLen > MaxNameCodeUnits)
            throw new InvalidDataException($"FILE record at offset {recordOffset} has invalid name length {nameLen}.");

        int nameByteLen = checked((int)(nameLen * 2));
        long headerSize = 44L + nameByteLen;
        if (headerSize > recordLen || recordLen > _reader.TotalSize - off)
            throw new InvalidDataException($"FILE record at offset {recordOffset} has invalid length {recordLen}.");

        byte[] nameBytes = await _reader.ReadRangeAsync(off + 44, nameByteLen, ct).ConfigureAwait(false);
        string actualName = DecodeUtf16NullTerminated(nameBytes);
        if (!string.Equals(actualName, expectedName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"FILE record name mismatch at offset {recordOffset}: expected '{expectedName}', found '{actualName}'.");

        long dataLength = recordLen - headerSize;
        if (dataLength > MaxFileBytes)
            throw new InvalidDataException($"FILE '{actualName}' size ({dataLength} bytes) exceeds limit {MaxFileBytes}.");

        byte[] payload = dataLength == 0
            ? []
            : await _reader.ReadRangeAsync(off + headerSize, checked((int)dataLength), ct).ConfigureAwait(false);

        ReadOnlySpan<byte> expectedSha256 = head.AsSpan(12, 32);
        if (HasNonZeroBytes(expectedSha256))
        {
            byte[] actualSha256 = SHA256.HashData(payload);
            if (!CryptographicOperations.FixedTimeEquals(actualSha256, expectedSha256))
                throw new InvalidDataException($"FILE '{actualName}' SHA-256 verification failed at offset {recordOffset}.");
        }

        return payload;
    }

    private static bool HasNonZeroBytes(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0)
                return true;
        }
        return false;
    }

    private static string DecodeUtf16NullTerminated(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2)
            return string.Empty;

        string s = Encoding.Unicode.GetString(bytes);
        int nul = s.IndexOf('\0');
        return nul >= 0 ? s[..nul] : s;
    }
}
