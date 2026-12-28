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

    private readonly string _rootDir;

    public DepotAssetCache(string? cacheRootDirectory = null)
    {
        _rootDir = Path.GetFullPath(cacheRootDirectory ?? Path.Combine(DataLocation.Current.Data, CacheFolderName));
    }

    public string RootDirectory => _rootDir;

    public string ChunksDirectory => Path.Combine(_rootDir, ChunksFolderName);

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
            return dest;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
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

            if (!TryGetVerifiedPath(asset.Sha256, out _))
                continue;

            restored.Add(DeployVerifiedAsset(localExileRoot, modId, asset));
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
