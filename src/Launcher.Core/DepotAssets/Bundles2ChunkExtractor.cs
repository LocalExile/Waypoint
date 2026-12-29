using System.Buffers.Binary;
using System.Text;

namespace Launcher.Core.DepotAssets;

/// <summary>
/// Sparse Path of Exile 3.11.2+ <c>Bundles2</c> extractor over <see cref="DepotFileRangeReader"/>.
/// Reads <c>Bundles2/_.index.bin</c>, parses the bundle list and MurmurHash64A file table,
/// then for each requested file reads ONLY the <c>.bundle.bin</c> header and the Oodle chunks
/// overlapping the file's byte slice — fetching only intersecting Steam depot chunks.
/// </summary>
public sealed class Bundles2ChunkExtractor
{
    public const ulong BundleIndexSeed = 0x1337B33FUL;
    public const string IndexVirtualPath = "Bundles2/_.index.bin";
    public const int BundleFixedHeaderSize = 60;
    public const int MaxIndexBytes = 64 * 1024 * 1024;
    public const int MaxBundleChunkCount = 1_000_000;
    public const int MaxSliceBytes = 256 * 1024 * 1024;

    private const int FileRecordSize = 20;

    private readonly DepotManifestDescriptor _manifest;
    private readonly IDepotChunkSource _source;
    private readonly uint _appId;
    private readonly IOodleDecompressor _decompressor;
    private readonly string? _chunkCacheRoot;
    private readonly long _maxDiskChunkCacheBytes;
    private readonly string[] _bundleFiles;
    private readonly Dictionary<ulong, (int BundleIndex, int Offset, int Size)> _index;
    private readonly Dictionary<int, DepotFileRangeReader> _bundleReaders = [];
    private readonly Dictionary<int, BundleHeader> _bundleHeaders = [];

    private sealed record BundleHeader(int DecompressedSize, int ChunkCount, int Granularity, int[] ChunkCompressedSizes);

    private Bundles2ChunkExtractor(
        DepotManifestDescriptor manifest,
        IDepotChunkSource source,
        uint appId,
        IOodleDecompressor decompressor,
        string? chunkCacheRoot,
        long maxDiskChunkCacheBytes,
        string[] bundleFiles,
        Dictionary<ulong, (int BundleIndex, int Offset, int Size)> index)
    {
        _manifest = manifest;
        _source = source;
        _appId = appId;
        _decompressor = decompressor;
        _chunkCacheRoot = chunkCacheRoot;
        _maxDiskChunkCacheBytes = maxDiskChunkCacheBytes;
        _bundleFiles = bundleFiles;
        _index = index;
    }

    public int BundleCount => _bundleFiles.Length;

    public int FileCount => _index.Count;

    public long DownloadedBytes { get; private set; }

    /// <summary>MurmurHash64A used by PoE <c>Bundles2/_.index.bin</c> (seed <c>0x1337B33F</c>).</summary>
    public static ulong MurmurHash64A(ReadOnlySpan<byte> data, ulong seed = BundleIndexSeed)
    {
        const ulong m = 0xC6A4A7935BD1E995UL;
        const int r = 47;

        ulong h = seed ^ ((ulong)data.Length * m);
        int offset = 0;

        while (offset + 8 <= data.Length)
        {
            ulong k = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
            k *= m;
            k ^= k >> r;
            k *= m;

            h ^= k;
            h *= m;
            offset += 8;
        }

        int remaining = data.Length - offset;
        if (remaining >= 7) h ^= (ulong)data[offset + 6] << 48;
        if (remaining >= 6) h ^= (ulong)data[offset + 5] << 40;
        if (remaining >= 5) h ^= (ulong)data[offset + 4] << 32;
        if (remaining >= 4) h ^= (ulong)data[offset + 3] << 24;
        if (remaining >= 3) h ^= (ulong)data[offset + 2] << 16;
        if (remaining >= 2) h ^= (ulong)data[offset + 1] << 8;
        if (remaining >= 1)
        {
            h ^= data[offset];
            h *= m;
        }

        h ^= h >> r;
        h *= m;
        h ^= h >> r;
        return h;
    }

    /// <summary>Computes the <c>Bundles2/_.index.bin</c> path hash (lowercase forward-slash UTF-8).</summary>
    public static ulong HashBundlePath(string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(virtualPath);
        string normalized = virtualPath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        return MurmurHash64A(Encoding.UTF8.GetBytes(normalized), BundleIndexSeed);
    }

    /// <summary>Loads and parses <c>Bundles2/_.index.bin</c> from the depot manifest.</summary>
    public static Task<Bundles2ChunkExtractor> OpenAsync(
        DepotManifestDescriptor manifest,
        IDepotChunkSource source,
        uint appId,
        IOodleDecompressor decompressor,
        string? chunkCacheRoot = null,
        CancellationToken ct = default)
        => OpenAsync(manifest, source, appId, decompressor, chunkCacheRoot, DepotAssetCache.DefaultMaxChunksBytes, ct);

    /// <summary>Loads and parses <c>Bundles2/_.index.bin</c> from the depot manifest with a custom disk chunk cache cap.</summary>
    public static async Task<Bundles2ChunkExtractor> OpenAsync(
        DepotManifestDescriptor manifest,
        IDepotChunkSource source,
        uint appId,
        IOodleDecompressor decompressor,
        string? chunkCacheRoot,
        long maxDiskChunkCacheBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(decompressor);

        var indexFile = manifest.FindFile(IndexVirtualPath)
            ?? throw new FileNotFoundException($"Depot manifest {manifest.DepotId}/{manifest.ManifestId} does not contain '{IndexVirtualPath}'.");

        if (indexFile.TotalSize == 0 || indexFile.TotalSize > MaxIndexBytes)
            throw new InvalidDataException($"Invalid '{IndexVirtualPath}' size: {indexFile.TotalSize} bytes.");

        var indexReader = new DepotFileRangeReader(source, appId, manifest.DepotId, manifest.ManifestId, indexFile, chunkCacheRoot, maxDiskChunkCacheBytes: maxDiskChunkCacheBytes);
        byte[] indexBundleBytes = await indexReader.ReadRangeAsync(0, checked((int)indexFile.TotalSize), ct).ConfigureAwait(false);
        byte[] indexContent = DecompressWholeBundle(indexBundleBytes, decompressor, ct);

        var (bundleFiles, fileMap) = ParseIndexContent(indexContent);
        var extractor = new Bundles2ChunkExtractor(manifest, source, appId, decompressor, chunkCacheRoot, maxDiskChunkCacheBytes, bundleFiles, fileMap);
        extractor.DownloadedBytes += indexReader.DownloadedBytes;
        return extractor;
    }

    /// <summary>Extracts a single virtual file from its <c>.bundle.bin</c> using sparse range reads.</summary>
    public async Task<byte[]> ExtractFileAsync(string virtualPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ulong hash = HashBundlePath(virtualPath);
        if (!_index.TryGetValue(hash, out var loc))
            throw new FileNotFoundException($"File '{virtualPath}' not found in Bundles2 index.");

        if ((uint)loc.BundleIndex >= (uint)_bundleFiles.Length)
            throw new InvalidDataException($"Invalid bundle index {loc.BundleIndex} for '{virtualPath}'.");
        if (loc.Offset < 0 || loc.Size < 0 || loc.Size > MaxSliceBytes)
            throw new InvalidDataException($"Invalid slice ({loc.Offset}, {loc.Size}) for '{virtualPath}'.");
        if (loc.Size == 0)
            return [];

        var reader = GetOrCreateBundleReader(loc.BundleIndex);
        long prevDownloaded = reader.DownloadedBytes;
        var header = await GetOrReadBundleHeaderAsync(loc.BundleIndex, reader, ct).ConfigureAwait(false);

        if ((long)loc.Offset + loc.Size > header.DecompressedSize)
            throw new InvalidDataException($"Slice [{loc.Offset}, {(long)loc.Offset + loc.Size}) exceeds bundle decompressed size {header.DecompressedSize}.");

        byte[] result = new byte[loc.Size];
        long chunkBegin = BundleFixedHeaderSize + ((long)header.ChunkCount * 4);
        long decompOffset = 0;
        int destOffset = 0;
        long sliceStart = loc.Offset;
        long sliceEnd = sliceStart + loc.Size;

        for (int idx = 0; idx < header.ChunkCount && decompOffset < sliceEnd; idx++)
        {
            int chunkSize = header.ChunkCompressedSizes[idx];
            if (chunkSize < 0 || chunkSize > MaxSliceBytes)
                throw new InvalidDataException($"Invalid Oodle chunk size {chunkSize} at index {idx}.");

            long decompChunkSizeLong = idx == header.ChunkCount - 1
                ? header.DecompressedSize - decompOffset
                : header.Granularity;

            if (decompChunkSizeLong < 0 || decompChunkSizeLong > MaxSliceBytes || decompChunkSizeLong > header.DecompressedSize - decompOffset)
                throw new InvalidDataException($"Invalid decompressed chunk size {decompChunkSizeLong} at index {idx}.");

            int decompChunkSize = (int)decompChunkSizeLong;
            long decompChunkEnd = decompOffset + decompChunkSizeLong;

            if (decompChunkSize > 0
                && Math.Max(decompOffset, sliceStart) < Math.Min(decompChunkEnd, sliceEnd))
            {
                int begin = checked((int)Math.Max(sliceStart - decompOffset, 0L));
                int end = checked((int)Math.Min(sliceEnd - decompOffset, decompChunkSizeLong));

                byte[] chunkCompressed = await reader.ReadRangeAsync(chunkBegin, chunkSize, ct).ConfigureAwait(false);
                byte[] chunkData = chunkSize == decompChunkSize
                    ? chunkCompressed
                    : _decompressor.Decompress(chunkCompressed, decompChunkSize, ct);

                if (chunkData.Length < end)
                    throw new InvalidDataException($"Oodle chunk {idx} produced {chunkData.Length} bytes, expected at least {end}.");

                Buffer.BlockCopy(chunkData, begin, result, destOffset, end - begin);
                destOffset += end - begin;
            }

            decompOffset = decompChunkEnd;
            chunkBegin += chunkSize;
        }

        DownloadedBytes += reader.DownloadedBytes - prevDownloaded;

        if (destOffset != loc.Size)
            throw new InvalidDataException($"Bundle slice incomplete for '{virtualPath}': wrote {destOffset} of {loc.Size} bytes.");

        return result;
    }

    private DepotFileRangeReader GetOrCreateBundleReader(int bundleIndex)
    {
        if (_bundleReaders.TryGetValue(bundleIndex, out var existing))
            return existing;

        string bundleName = _bundleFiles[bundleIndex];
        var fileDesc = _manifest.FindFile(bundleName)
            ?? throw new FileNotFoundException($"Bundle '{bundleName}' referenced by index was not found in depot manifest.");

        var reader = new DepotFileRangeReader(_source, _appId, _manifest.DepotId, _manifest.ManifestId, fileDesc, _chunkCacheRoot, maxDiskChunkCacheBytes: _maxDiskChunkCacheBytes);
        _bundleReaders[bundleIndex] = reader;
        return reader;
    }

    private async Task<BundleHeader> GetOrReadBundleHeaderAsync(int bundleIndex, DepotFileRangeReader reader, CancellationToken ct)
    {
        if (_bundleHeaders.TryGetValue(bundleIndex, out var cached))
            return cached;

        if (reader.TotalSize < BundleFixedHeaderSize)
            throw new InvalidDataException($"Bundle '{reader.FileName}' is truncated ({reader.TotalSize} bytes).");

        byte[] fixedHeader = await reader.ReadRangeAsync(0, BundleFixedHeaderSize, ct).ConfigureAwait(false);
        int decompressedSize = BinaryPrimitives.ReadInt32LittleEndian(fixedHeader.AsSpan(0, 4));
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(fixedHeader.AsSpan(36, 4));
        int granularity = BinaryPrimitives.ReadInt32LittleEndian(fixedHeader.AsSpan(40, 4));

        if (decompressedSize < 0
            || chunkCount < 0
            || chunkCount > MaxBundleChunkCount
            || granularity < 0
            || (chunkCount == 0 && decompressedSize > 0)
            || (chunkCount > 0 && granularity <= 0)
            || (chunkCount > 1 && (long)(chunkCount - 1) * granularity > decompressedSize))
            throw new InvalidDataException($"Malformed bundle header in '{reader.FileName}' (size={decompressedSize}, chunks={chunkCount}, granularity={granularity}).");

        int tableBytes = checked(chunkCount * 4);
        byte[] table = tableBytes > 0
            ? await reader.ReadRangeAsync(BundleFixedHeaderSize, tableBytes, ct).ConfigureAwait(false)
            : [];

        int[] chunkSizes = new int[chunkCount];
        for (int i = 0; i < chunkCount; i++)
            chunkSizes[i] = BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(i * 4, 4));

        var parsed = new BundleHeader(decompressedSize, chunkCount, granularity, chunkSizes);
        _bundleHeaders[bundleIndex] = parsed;
        return parsed;
    }

    private static byte[] DecompressWholeBundle(ReadOnlySpan<byte> bundle, IOodleDecompressor decompressor, CancellationToken ct)
    {
        if (bundle.Length < BundleFixedHeaderSize)
            throw new InvalidDataException($"Bundles2 index bundle too small ({bundle.Length} bytes).");

        int decompressedSize = BinaryPrimitives.ReadInt32LittleEndian(bundle[..4]);
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(bundle.Slice(36, 4));
        int granularity = BinaryPrimitives.ReadInt32LittleEndian(bundle.Slice(40, 4));

        if (decompressedSize < 0
            || decompressedSize > MaxIndexBytes
            || chunkCount < 0
            || chunkCount > MaxBundleChunkCount
            || granularity < 0
            || (chunkCount == 0 && decompressedSize > 0)
            || (chunkCount > 0 && granularity <= 0)
            || (chunkCount > 1 && (long)(chunkCount - 1) * granularity > decompressedSize))
            throw new InvalidDataException($"Invalid Bundles2 index header (decompressed={decompressedSize}, chunks={chunkCount}, granularity={granularity}).");

        long chunkBegin = BundleFixedHeaderSize + ((long)chunkCount * 4);
        if (chunkBegin > bundle.Length)
            throw new InvalidDataException("Bundles2 index chunk table exceeds bundle length.");

        byte[] output = new byte[decompressedSize];
        long decompOffset = 0;

        for (int idx = 0; idx < chunkCount; idx++)
        {
            ct.ThrowIfCancellationRequested();
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(bundle.Slice(BundleFixedHeaderSize + (idx * 4), 4));
            long decompChunkSizeLong = idx == chunkCount - 1 ? decompressedSize - decompOffset : granularity;
            if (chunkSize < 0
                || decompChunkSizeLong < 0
                || chunkSize > bundle.Length - chunkBegin
                || decompChunkSizeLong > decompressedSize - decompOffset)
                throw new InvalidDataException($"Bundles2 index chunk {idx} out of bounds.");

            int decompChunkSize = (int)decompChunkSizeLong;
            ReadOnlySpan<byte> comp = bundle.Slice((int)chunkBegin, chunkSize);
            byte[] raw = chunkSize == decompChunkSize
                ? comp.ToArray()
                : decompressor.Decompress(comp, decompChunkSize, ct);

            if (raw.Length < decompChunkSize)
                throw new InvalidDataException($"Bundles2 index chunk {idx} produced {raw.Length} bytes, expected {decompChunkSize}.");

            raw.AsSpan(0, decompChunkSize).CopyTo(output.AsSpan((int)decompOffset));
            decompOffset += decompChunkSize;
            chunkBegin += chunkSize;
        }

        if (decompOffset != decompressedSize)
            throw new InvalidDataException($"Bundles2 index incomplete: wrote {decompOffset} of {decompressedSize} bytes.");

        return output;
    }

    private static (string[] Bundles, Dictionary<ulong, (int BundleIndex, int Offset, int Size)> Files) ParseIndexContent(byte[] indexContent)
    {
        int offset = 0;
        if (indexContent.Length < 4)
            throw new InvalidDataException("Bundles2 index content too small.");

        int bundleCount = BinaryPrimitives.ReadInt32LittleEndian(indexContent.AsSpan(offset, 4));
        offset += 4;
        if (bundleCount < 0 || bundleCount > 1_000_000 || (long)bundleCount * 8 > indexContent.Length - offset)
            throw new InvalidDataException($"Invalid Bundles2 bundle count {bundleCount}.");

        string[] bundleFiles = new string[bundleCount];
        for (int i = 0; i < bundleCount; i++)
        {
            if (indexContent.Length - offset < 4)
                throw new InvalidDataException("Unexpected end of Bundles2 index while reading bundle name length.");
            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(indexContent.AsSpan(offset, 4));
            offset += 4;
            if (nameLen < 0 || (long)offset + nameLen + 4 > indexContent.Length)
                throw new InvalidDataException($"Invalid bundle name length {nameLen} at bundle {i}.");

            string name = Encoding.UTF8.GetString(indexContent, offset, nameLen);
            offset += nameLen;
            offset += 4; // uncompressed size

            if (!name.EndsWith(".bundle.bin", StringComparison.OrdinalIgnoreCase))
                name += ".bundle.bin";
            if (!name.StartsWith("Bundles2/", StringComparison.OrdinalIgnoreCase))
                name = "Bundles2/" + name;

            bundleFiles[i] = name;
        }

        if (indexContent.Length - offset < 4)
            throw new InvalidDataException("Unexpected end of Bundles2 index while reading file count.");
        int fileCount = BinaryPrimitives.ReadInt32LittleEndian(indexContent.AsSpan(offset, 4));
        offset += 4;
        if (fileCount < 0 || (long)offset + ((long)fileCount * FileRecordSize) > indexContent.Length)
            throw new InvalidDataException($"Invalid Bundles2 file count {fileCount}.");

        var map = new Dictionary<ulong, (int, int, int)>(fileCount);
        for (int i = 0; i < fileCount; i++)
        {
            ReadOnlySpan<byte> rec = indexContent.AsSpan(offset + (i * FileRecordSize), FileRecordSize);
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(rec[..8]);
            int bundleIdx = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(8, 4));
            int fileOffset = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(12, 4));
            int size = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(16, 4));
            map.TryAdd(hash, (bundleIdx, fileOffset, size));
        }

        return (bundleFiles, map);
    }
}
