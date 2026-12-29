using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LocalExile.Client.Waypoint;

namespace Launcher.Core.DepotAssets;

/// <summary>
/// Content-addressed local cache of verified depot assets at <c>&lt;DataLocation&gt;/depot-assets/&lt;sha256&gt;</c>
/// with atomic writes, SHA-256 verification on read/write, safe path containment, and hardlink/copy deployment
/// into <c>Client/Mods/&lt;id&gt;/files/</c> (or <c>files.off/</c> when the mod is disabled).
/// </summary>
public sealed class DepotAssetCache
{
    public const string CacheFolderName = "depot-assets";
    public const string ChunksFolderName = "chunks";
    public const long DefaultMaxAssetsBytes = 2L * 1024 * 1024 * 1024;
    public const long DefaultMaxChunksBytes = 512L * 1024 * 1024;

    private const int EvictionStripeCount = 64;
    private const int MaxPendingEntriesPerStripe = 8;
    private static readonly object[] s_evictionLocks = CreateEvictionLocks();
    private static readonly List<(string Directory, long PendingBytes)>[] s_evictionPendingByStripe = CreateEvictionPendingBuckets();

    private static object[] CreateEvictionLocks()
    {
        var locks = new object[EvictionStripeCount];
        for (int i = 0; i < locks.Length; i++)
            locks[i] = new object();
        return locks;
    }

    private static List<(string Directory, long PendingBytes)>[] CreateEvictionPendingBuckets()
    {
        var buckets = new List<(string Directory, long PendingBytes)>[EvictionStripeCount];
        for (int i = 0; i < buckets.Length; i++)
            buckets[i] = new List<(string Directory, long PendingBytes)>(MaxPendingEntriesPerStripe);
        return buckets;
    }

    internal static string NormalizeDirectoryKey(string directory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    internal static int GetEvictionStripeIndex(string directory)
    {
        string fullDirectory = NormalizeDirectoryKey(directory);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return (comparer.GetHashCode(fullDirectory) & 0x7FFFFFFF) % EvictionStripeCount;
    }

    private static int FindPendingEntryIndex(List<(string Directory, long PendingBytes)> bucket, string fullDirectory)
    {
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (int i = 0; i < bucket.Count; i++)
        {
            if (bucket[i].Directory.Equals(fullDirectory, cmp))
                return i;
        }
        return -1;
    }

    private readonly string _rootDir;
    private readonly long _maxAssetsBytes;
    private readonly long _maxChunksBytes;

    public DepotAssetCache(string? cacheRootDirectory)
        : this(cacheRootDirectory, DefaultMaxAssetsBytes, DefaultMaxChunksBytes)
    {
    }

    public DepotAssetCache(
        string? cacheRootDirectory = null,
        long maxAssetsBytes = DefaultMaxAssetsBytes,
        long maxChunksBytes = DefaultMaxChunksBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxAssetsBytes, 0, nameof(maxAssetsBytes));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxChunksBytes, 0, nameof(maxChunksBytes));
        _rootDir = Path.GetFullPath(cacheRootDirectory ?? Path.Combine(DataLocation.Current.Data, CacheFolderName));
        _maxAssetsBytes = maxAssetsBytes;
        _maxChunksBytes = maxChunksBytes;
    }

    public string RootDirectory => _rootDir;

    public string ChunksDirectory => Path.Combine(_rootDir, ChunksFolderName);

    public long MaxAssetsBytes => _maxAssetsBytes;

    public long MaxChunksBytes => _maxChunksBytes;

    public string GetAssetPath(string sha256)
    {
        if (!DualModManifest.IsValidSha256(sha256))
            throw new ArgumentException($"Invalid SHA-256 digest '{sha256}'.", nameof(sha256));

        string normalized = sha256.ToLowerInvariant();
        string full = Path.Combine(_rootDir, normalized);
        EnsureWithinDirectory(full, _rootDir);
        return full;
    }

    /// <summary>
    /// Returns true if the asset exists in the cache and its on-disk SHA-256 matches <paramref name="expectedSha256"/>.
    /// Corrupted or tampered cache entries are ignored (and deleted if unreadable/mismatched).
    /// </summary>
    public bool TryGetVerifiedPath(string expectedSha256, out string verifiedPath)
    {
        verifiedPath = string.Empty;
        if (!DualModManifest.IsValidSha256(expectedSha256))
            return false;

        string candidate = GetAssetPath(expectedSha256);
        if (!File.Exists(candidate) || !DualModPackageValidator.IsPhysicalPath(candidate))
            return false;

        try
        {
            string actual = DualModPackageValidator.ComputeFileSha256(candidate);
            if (actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                try { File.SetLastWriteTimeUtc(candidate, DateTime.UtcNow); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                verifiedPath = candidate;
                return true;
            }

            if (DualModPackageValidator.IsPhysicalPath(candidate))
                try { File.Delete(candidate); } catch { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Verifies <paramref name="data"/> against <paramref name="expectedSha256"/> and atomically writes it into the cache.
    /// Throws <see cref="InvalidDataException"/> on hash mismatch without writing any file.
    /// </summary>
    public string StoreVerified(ReadOnlySpan<byte> data, string expectedSha256)
    {
        if (!DualModManifest.IsValidSha256(expectedSha256))
            throw new ArgumentException($"Invalid expected SHA-256 '{expectedSha256}'.", nameof(expectedSha256));

        string actual = Convert.ToHexStringLower(SHA256.HashData(data));
        if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SHA-256 mismatch: expected {expectedSha256.ToLowerInvariant()}, actual {actual}.");
        }

        if (!DualModPackageValidator.IsPhysicalPath(_rootDir))
            throw new IOException($"Refusing to write to redirected depot asset cache '{_rootDir}'.");
        Directory.CreateDirectory(_rootDir);
        if (!DualModPackageValidator.IsPhysicalPath(_rootDir))
            throw new IOException($"Refusing to write to redirected depot asset cache '{_rootDir}'.");

        string dest = GetAssetPath(expectedSha256);
        string tmp = Path.Combine(_rootDir, $".tmp-{actual}-{Guid.NewGuid():N}");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmp, dest, overwrite: true);
            EnforceDirectoryLimitThrottled(_rootDir, _maxAssetsBytes, SearchOption.TopDirectoryOnly, data.Length, protectedPath: dest);
            return dest;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>Evicts oldest cached files from <see cref="RootDirectory"/> and <see cref="ChunksDirectory"/> when over their byte caps.</summary>
    public void EvictIfNeeded(string? protectedAssetPath = null, string? protectedChunkPath = null)
    {
        EnforceDirectoryLimit(_rootDir, _maxAssetsBytes, SearchOption.TopDirectoryOnly, protectedAssetPath);
        EnforceDirectoryLimit(ChunksDirectory, _maxChunksBytes, SearchOption.AllDirectories, protectedChunkPath);
    }

    /// <summary>Accumulates written bytes per directory stripe and runs <see cref="EnforceDirectoryLimit"/> once the write threshold is reached.</summary>
    internal static bool EnforceDirectoryLimitThrottled(
        string directory,
        long maxBytes,
        SearchOption searchOption,
        long bytesAdded,
        string? protectedPath = null)
    {
        if (maxBytes <= 0 || string.IsNullOrWhiteSpace(directory))
            return false;

        string fullDirectory = NormalizeDirectoryKey(directory);
        int stripe = GetEvictionStripeIndex(fullDirectory);
        long threshold = Math.Max(1L, Math.Min(maxBytes / 8, 8L * 1024 * 1024));
        long added = Math.Max(1L, bytesAdded);

        lock (s_evictionLocks[stripe])
        {
            var bucket = s_evictionPendingByStripe[stripe];
            int index = FindPendingEntryIndex(bucket, fullDirectory);
            long pending = index >= 0 ? bucket[index].PendingBytes : 0L;
            pending = added > long.MaxValue - pending ? long.MaxValue : pending + added;
            if (pending < threshold && added < maxBytes)
            {
                if (index >= 0)
                {
                    bucket[index] = (fullDirectory, pending);
                    return false;
                }

                if (bucket.Count >= MaxPendingEntriesPerStripe)
                {
                    for (int i = bucket.Count - 1; i >= 0; i--)
                    {
                        if (!Directory.Exists(bucket[i].Directory))
                            bucket.RemoveAt(i);
                    }
                }

                if (bucket.Count < MaxPendingEntriesPerStripe)
                {
                    bucket.Add((fullDirectory, pending));
                    return false;
                }

                // Stripe bucket is full of active directories: fail safe by enforcing the incoming
                // directory immediately without discarding any existing directory's pending bytes.
                EnforceDirectoryLimitLocked(fullDirectory, maxBytes, searchOption, protectedPath);
                return true;
            }

            if (index >= 0)
                bucket.RemoveAt(index);
            EnforceDirectoryLimitLocked(fullDirectory, maxBytes, searchOption, protectedPath);
            return true;
        }
    }

    /// <summary>Evicts oldest physical files (by last-write UTC time) in <paramref name="directory"/> until total size is within <paramref name="maxBytes"/>.</summary>
    internal static void EnforceDirectoryLimit(string directory, long maxBytes, SearchOption searchOption, string? protectedPath = null)
    {
        if (maxBytes <= 0 || string.IsNullOrWhiteSpace(directory))
            return;

        string fullDirectory = NormalizeDirectoryKey(directory);
        int stripe = GetEvictionStripeIndex(fullDirectory);
        lock (s_evictionLocks[stripe])
        {
            var bucket = s_evictionPendingByStripe[stripe];
            int index = FindPendingEntryIndex(bucket, fullDirectory);
            if (index >= 0)
                bucket.RemoveAt(index);
            EnforceDirectoryLimitLocked(fullDirectory, maxBytes, searchOption, protectedPath);
        }
    }

    private static void EnforceDirectoryLimitLocked(string fullDirectory, long maxBytes, SearchOption searchOption, string? protectedPath)
    {
        string? fullProtected;
        try
        {
            if (!Directory.Exists(fullDirectory) || !DualModPackageValidator.IsPhysicalPath(fullDirectory))
                return;

            fullProtected = string.IsNullOrWhiteSpace(protectedPath) ? null : Path.GetFullPath(protectedPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var entries = new List<(string Path, long Length, DateTime LastWriteUtc)>();
        long totalBytes = 0;
        try
        {
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = searchOption == SearchOption.AllDirectories,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            };
            var enumerable = new FileSystemEnumerable<(string Path, long Length, DateTime LastWriteUtc)>(
                fullDirectory,
                static (ref FileSystemEntry entry) =>
                    (Path.GetFullPath(entry.ToFullPath()), Math.Max(0L, entry.Length), entry.LastWriteTimeUtc.UtcDateTime),
                enumOptions)
            {
                ShouldRecursePredicate = static (ref FileSystemEntry entry) =>
                    (entry.Attributes & FileAttributes.ReparsePoint) == 0,
                ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                    !entry.IsDirectory
                    && (entry.Attributes & FileAttributes.ReparsePoint) == 0
                    && !entry.FileName.StartsWith(".tmp-", StringComparison.Ordinal),
            };

            foreach (var item in enumerable)
            {
                totalBytes = item.Length > long.MaxValue - totalBytes
                    ? long.MaxValue
                    : totalBytes + item.Length;
                entries.Add(item);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (totalBytes <= maxBytes)
            return;

        entries.Sort(static (a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));
        foreach (var entry in entries)
        {
            if (totalBytes <= maxBytes)
                break;
            if (fullProtected is not null && entry.Path.Equals(fullProtected, cmp))
                continue;

            try
            {
                if ((File.GetAttributes(entry.Path) & FileAttributes.ReparsePoint) == 0)
                {
                    File.Delete(entry.Path);
                    totalBytes = Math.Max(0L, totalBytes - entry.Length);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Deploys a verified cached asset into <c>Client/Mods/&lt;modId&gt;/files/&lt;targetPath&gt;</c>
    /// (or <c>files.off/&lt;targetPath&gt;</c> if the mod is currently parked/disabled), preferring a hardlink
    /// with copy fallback.
    /// </summary>
    public string DeployVerifiedAsset(string localExileRoot, string modId, DepotAssetDeclaration asset)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localExileRoot);
        if (!DualModManifest.IsValidId(modId))
            throw new ArgumentException($"Invalid mod id '{modId}'.", nameof(modId));
        if (!DualModPackageValidator.IsSafeRelativeVirtualPath(asset.TargetPath))
            throw new InvalidDataException($"Unsafe depot asset targetPath '{asset.TargetPath}'.");
        if (!TryGetVerifiedPath(asset.Sha256, out string cachedPath))
            throw new FileNotFoundException($"Verified cached depot asset not found for SHA-256 '{asset.Sha256}'.");

        return DeployAlreadyVerifiedAsset(localExileRoot, modId, asset, cachedPath);
    }

    /// <summary>Deploys an asset whose cache file was already SHA-256 verified by the caller.</summary>
    internal string DeployAlreadyVerifiedAsset(string localExileRoot, string modId, DepotAssetDeclaration asset, string cachedPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localExileRoot);
        if (!DualModManifest.IsValidId(modId))
            throw new ArgumentException($"Invalid mod id '{modId}'.", nameof(modId));
        if (!DualModPackageValidator.IsSafeRelativeVirtualPath(asset.TargetPath))
            throw new InvalidDataException($"Unsafe depot asset targetPath '{asset.TargetPath}'.");

        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(localExileRoot);
        string modDir = Path.Combine(clientModsRoot, modId);
        EnsureWithinDirectory(modDir, clientModsRoot);
        if (!DualModPackageValidator.IsPhysicalPath(modDir))
            throw new IOException($"Refusing to deploy into redirected mod directory '{modDir}'.");

        string filesDir = ResolveModFilesRoot(modDir);
        EnsureWithinDirectory(filesDir, modDir);

        string normalizedTarget = DualModPackageValidator.NormalizeVirtualPath(asset.TargetPath);
        string destPath = Path.Combine(filesDir, Path.Combine(normalizedTarget.Split('/')));
        EnsureWithinDirectory(destPath, filesDir);

        string destParent = Path.GetDirectoryName(destPath)!;
        if (!DualModPackageValidator.IsPhysicalPath(destParent))
            throw new IOException($"Refusing to deploy into redirected target directory '{destParent}'.");
        Directory.CreateDirectory(destParent);
        if (!DualModPackageValidator.IsPhysicalPath(destParent))
            throw new IOException($"Refusing to deploy into redirected target directory '{destParent}'.");

        if (File.Exists(destPath))
        {
            if (!DualModPackageValidator.IsPhysicalPath(destPath))
                throw new IOException($"Refusing to overwrite symlink/reparse point '{destPath}'.");

            // Skip work when destination already has the exact verified bytes.
            try
            {
                if (DualModPackageValidator.ComputeFileSha256(destPath).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    return destPath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        string tempDest = Path.Combine(destParent, $".depot-tmp-{Guid.NewGuid():N}");
        try
        {
            if (!TryCreateHardLink(tempDest, cachedPath))
                File.Copy(cachedPath, tempDest, overwrite: true);

            File.Move(tempDest, destPath, overwrite: true);
            return destPath;
        }
        catch
        {
            try { if (File.Exists(tempDest)) File.Delete(tempDest); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Restores any already-cached verified <paramref name="assets"/> into <c>Client/Mods/&lt;modId&gt;/files/</c>
    /// (or <c>files.off/</c>) with zero network access. Returns the deployed file paths.
    /// </summary>
    public IReadOnlyList<string> RestoreCachedAssets(
        string localExileRoot,
        string modId,
        IReadOnlyList<DepotAssetDeclaration> assets)
    {
        var restored = new List<string>();
        if (assets.Count == 0)
            return restored;

        foreach (var asset in assets)
        {
            if (!DualModManifest.IsValidSha256(asset.Sha256)
                || !DualModPackageValidator.IsSafeRelativeVirtualPath(asset.TargetPath))
                continue;

            if (!TryGetVerifiedPath(asset.Sha256, out string cachedPath))
                continue;

            restored.Add(DeployAlreadyVerifiedAsset(localExileRoot, modId, asset, cachedPath));
        }

        return restored;
    }

    /// <summary>
    /// Returns true if <paramref name="asset"/> is already deployed on disk under
    /// <c>Client/Mods/&lt;modId&gt;/files/&lt;targetPath&gt;</c> (or <c>files.off/</c>) with matching SHA-256.
    /// </summary>
    public bool IsAssetDeployedAndVerified(string localExileRoot, string modId, DepotAssetDeclaration asset)
    {
        if (string.IsNullOrWhiteSpace(localExileRoot)
            || !DualModManifest.IsValidId(modId)
            || !DualModManifest.IsValidSha256(asset.Sha256)
            || !DualModPackageValidator.IsSafeRelativeVirtualPath(asset.TargetPath))
            return false;

        string clientModsRoot = WaypointModInstaller.GetClientModsRoot(localExileRoot);
        string modDir = Path.Combine(clientModsRoot, modId);
        if (!Directory.Exists(modDir) || !DualModPackageValidator.IsPhysicalPath(modDir))
            return false;

        string filesDir = ResolveModFilesRoot(modDir);
        string normalizedTarget = DualModPackageValidator.NormalizeVirtualPath(asset.TargetPath);
        string destPath = Path.Combine(filesDir, Path.Combine(normalizedTarget.Split('/')));
        try
        {
            EnsureWithinDirectory(destPath, filesDir);
            if (!File.Exists(destPath) || !DualModPackageValidator.IsPhysicalPath(destPath))
                return false;

            return DualModPackageValidator.ComputeFileSha256(destPath)
                .Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    internal static string ResolveModFilesRoot(string modDir)
    {
        string files = Path.Combine(modDir, "files");
        string filesOff = Path.Combine(modDir, "files.off");
        return Directory.Exists(filesOff) && !Directory.Exists(files) ? filesOff : files;
    }

    private static void EnsureWithinDirectory(string candidatePath, string rootDir)
    {
        string fullRoot = Path.GetFullPath(rootDir);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        string fullCandidate = Path.GetFullPath(candidatePath);
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!fullCandidate.StartsWith(rootWithSep, cmp))
            throw new InvalidDataException($"Path '{candidatePath}' escapes '{rootDir}'.");
    }

    private static bool TryCreateHardLink(string newLinkPath, string existingFilePath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return CreateHardLinkW(newLinkPath, existingFilePath, nint.Zero);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                return PosixLink(existingFilePath, newLinkPath) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or UnauthorizedAccessException or IOException)
        {
            return false;
        }

        return false;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int PosixLink(string oldpath, string newpath);
}
