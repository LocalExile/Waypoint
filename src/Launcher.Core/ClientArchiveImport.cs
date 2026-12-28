using System.Diagnostics;
using System.IO.Compression;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace Launcher.Core;

/// <summary>Verified metadata for a local Path of Exile <c>.zip</c> archive inspected before extraction.</summary>
public sealed record ClientArchiveInfo(
    string ArchivePath,
    string? RootPrefix,
    ClientLayout Layout,
    string ExecutableEntry,
    string ExecutableSha256,
    string Build,
    string? SteamIndexSha256,
    long TotalBytes,
    int FileCount);

/// <summary>Result of inspecting a <c>.zip</c> archive before extraction.</summary>
public sealed record ClientArchiveInspection(bool Ok, ClientArchiveInfo? Info = null, string? Error = null);

/// <summary>Extraction progress for <see cref="ClientArchiveImport.ExtractAsync"/>.</summary>
public sealed record ClientArchiveProgress(long DoneBytes, long TotalBytes, string CurrentFile);

/// <summary>
/// Inspects and extracts verified local <c>.zip</c> archives of supported Path of Exile clients using only
/// <see cref="ZipFile"/>. Exact executable (and for Steam archives, <c>Bundles2/_.index.bin</c>) SHA-256 hashes are
/// verified by streaming from the archive BEFORE any file is extracted, and entries are checked against zip-slip,
/// rooted paths, duplicate/case-colliding names, and Unix symlinks.
/// </summary>
public static class ClientArchiveImport
{
    const int BufferSize = 1024 * 1024;
    const int MaxEntryCount = 200_000;
    const long MaxTotalBytes = 256L << 30;
    const long MaxHashedEntryBytes = 512L << 20;
    const int UnixSymlinkMode = 0xA000; // 0120000 in octal (S_IFLNK)
    const int UnixRegularFileMode = 0x8000; // 0100000 in octal (S_IFREG)
    const int UnixDirectoryMode = 0x4000; // 0040000 in octal (S_IFDIR)
    const int UnixFileTypeMask = 0xF000;

    static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Inspects <paramref name="archivePath"/> without extracting it, verifying layout, safety, and exact hashes.</summary>
    public static ClientArchiveInspection Inspect(
        string archivePath,
        IReadOnlyList<string>? supportedBuilds = null,
        IReadOnlyList<ListedBuild>? listedBuilds = null,
        bool allowOlderStandalone = false,
        CancellationToken stop = default,
        bool allowUnlistedSteam = false)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            return new(false, Error: L.Text("The archive file could not be found."));

        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            return InspectArchive(archive, archivePath, supportedBuilds, listedBuilds, allowOlderStandalone, allowUnlistedSteam, stop).Inspection;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or SecurityException)
        {
            return new(false, Error: L.Text("The archive could not be read: {0}", e.Message));
        }
    }

    static (ClientArchiveInspection Inspection, List<ArchiveFile> ScopedFiles, Dictionary<string, string> VerifiedExecutables) InspectArchive(
        ZipArchive archive,
        string archivePath,
        IReadOnlyList<string>? supportedBuilds,
        IReadOnlyList<ListedBuild>? listedBuilds,
        bool allowOlderStandalone,
        bool allowUnlistedSteam,
        CancellationToken stop)
    {
        var emptyVerified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var (files, totalBytes, safetyError) = ValidateAndCollectEntries(archive, stop);
        if (safetyError is not null) return (new(false, Error: safetyError), [], emptyVerified);
        if (files.Count == 0)
            return (new(false, Error: L.Text("The archive does not contain any files.")), [], emptyVerified);

        var (rootPrefix, layout, scopedFiles) = DetectRootAndLayout(files);
        if (layout is not (ClientLayout.Standalone or ClientLayout.Steam))
            return (new(false, Error: L.Text("This archive does not contain a supported Path of Exile client layout (Content.ggpk or Bundles2/_.index.bin with a game executable).")), [], emptyVerified);

        // Re-check for collisions (including NFC/NFD normalization) after stripping the wrapper prefix.
        var relativeSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in scopedFiles)
            if (!relativeSeen.Add(item.RelativePath.Normalize(NormalizationForm.FormC)))
                return (new(false, Error: L.Text("The archive contains duplicate or case-colliding file paths: {0}", item.RelativePath)), [], emptyVerified);

        // Never extract unverified prepared executables or internal Waypoint markers from an archive.
        scopedFiles = scopedFiles.Where(f => !IsExcludedClientArtifact(f.RelativePath)).ToList();

        var byPath = scopedFiles.ToDictionary(f => f.RelativePath, f => f.Entry, StringComparer.OrdinalIgnoreCase);

        // Verify all present root candidate executables before any extraction; never fall through past an unverified one.
        string[] allRootExes = ["PathOfExile.exe", "PathOfExileSteam.exe", "Game.exe"];
        string[] exeCandidates = layout == ClientLayout.Steam
            ? ["PathOfExile.exe", "PathOfExileSteam.exe", "Game.exe"]
            : ["PathOfExile.exe", "Game.exe"];

        string? matchedExe = null;
        string? matchedHash = null;
        string? matchedBuild = null;
        var verifiedExes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool failedExe = false;
        bool toleratedLauncherStub = false;
        foreach (string name in allRootExes)
        {
            stop.ThrowIfCancellationRequested();
            if (!byPath.TryGetValue(name, out var exeEntry)) continue;
            if (!exeCandidates.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                failedExe = true;
                break;
            }
            string hash = HashEntry(exeEntry, stop);
            string? build = MatchBuild(hash, listedBuilds);
            if (build is null)
            {
                // Standalone installs may carry a small (< 16 MB) PathOfExile.exe launcher stub alongside a verified Game.exe.
                if (layout == ClientLayout.Standalone
                    && name.Equals("PathOfExile.exe", StringComparison.OrdinalIgnoreCase)
                    && exeEntry.Length < ClientLocator.GameExecutableSize)
                {
                    toleratedLauncherStub = true;
                    verifiedExes[name] = hash;
                    continue;
                }
                failedExe = true;
                break;
            }
            if (matchedBuild is not null && !build.Equals(matchedBuild, StringComparison.OrdinalIgnoreCase))
            {
                failedExe = true;
                break;
            }
            verifiedExes[name] = hash;
            if (matchedExe is null)
            {
                matchedExe = name;
                matchedHash = hash;
                matchedBuild = build;
            }
        }

        if (toleratedLauncherStub && !verifiedExes.ContainsKey("Game.exe"))
            failedExe = true;

        if (failedExe || matchedBuild is null || matchedExe is null || matchedHash is null)
        {
            string expected = string.Join(" / ", supportedBuilds is { Count: > 0 } ? supportedBuilds
                : listedBuilds is { Count: > 0 } ? listedBuilds.Select(b => b.Version).Distinct()
                : ClientLocator.Current);
            return (new(false, Error: L.Text("This archive's game executable is not a supported Path of Exile build (requires {0}).", expected)), [], emptyVerified);
        }

        string? steamIndexSha256 = null;
        if (layout == ClientLayout.Steam)
        {
            stop.ThrowIfCancellationRequested();
            if (!byPath.TryGetValue("Bundles2/_.index.bin", out var indexEntry))
                return (new(false, Error: L.Text("This Steam archive is missing Bundles2/_.index.bin.")), [], emptyVerified);
            steamIndexSha256 = HashEntry(indexEntry, stop);

            if (!allowUnlistedSteam)
            {
                if (listedBuilds is null or { Count: 0 } || !listedBuilds.Any(b => b.Version == matchedBuild && b.SteamIndexSha256 is not null))
                    return (new(false, Error: L.Text("This client is from Steam, and this LocalExile is too old to run it. Update LocalExile first, or choose a standalone client.")), [], emptyVerified);
                if (!ClientLocator.SteamFilesFit(listedBuilds, matchedBuild, steamIndexSha256))
                    return (new(false, Error: L.Text("This Steam archive's Bundles2/_.index.bin does not match Path of Exile {0}.", matchedBuild)), [], emptyVerified);
            }
        }

        var effectiveSupported = supportedBuilds is { Count: > 0 } ? supportedBuilds
            : listedBuilds is { Count: > 0 } ? [.. listedBuilds.Select(b => b.Version).Distinct()]
            : null;

        var found = new FoundClient(
            Path.GetFullPath(archivePath),
            layout == ClientLayout.Steam ? ClientKind.Steam : ClientKind.Standalone,
            totalBytes,
            KnownBuild: ClientLocator.IsCurrent(matchedBuild),
            Build: matchedBuild,
            SteamIndexSha256: steamIndexSha256);

        if (!ClientLocator.IsSupportedClient(found, effectiveSupported, listedBuilds, allowOlderStandalone))
        {
            if (layout == ClientLayout.Steam && listedBuilds is { Count: > 0 } && !ClientLocator.SteamFilesFit(listedBuilds, matchedBuild, steamIndexSha256))
                return (new(false, Error: L.Text("This Steam archive's Bundles2/_.index.bin does not match Path of Exile {0}.", matchedBuild)), [], emptyVerified);
            string expected = string.Join(" / ", effectiveSupported ?? ClientLocator.Current);
            return (new(false, Error: L.Text("Path of Exile {0} is not supported. LocalExile requires {1}.", matchedBuild, expected)), [], emptyVerified);
        }

        long scopedBytes = 0;
        try
        {
            checked
            {
                foreach (var item in scopedFiles) scopedBytes += item.Entry.Length;
            }
        }
        catch (OverflowException)
        {
            return (new(false, Error: L.Text("The archive's uncompressed size is invalid.")), [], emptyVerified);
        }

        if (scopedBytes > MaxTotalBytes)
            return (new(false, Error: L.Text("The archive's uncompressed size is invalid.")), [], emptyVerified);

        return (new(true, new ClientArchiveInfo(
            Path.GetFullPath(archivePath),
            rootPrefix,
            layout,
            matchedExe,
            matchedHash,
            matchedBuild,
            steamIndexSha256,
            scopedBytes,
            scopedFiles.Count)), scopedFiles, verifiedExes);
    }

    /// <summary>
    /// Verifies <paramref name="archivePath"/>, checks free disk space, extracts into a staging directory beside
    /// <paramref name="targetDirectory"/> (<c>&lt;target&gt;.importing</c>), and atomically moves it into place.
    /// Cleans up the staging directory on any failure or cancellation.
    /// </summary>
    public static async Task<ClientArchiveInfo> ExtractAsync(
        string archivePath,
        string targetDirectory,
        IReadOnlyList<string>? supportedBuilds = null,
        IReadOnlyList<ListedBuild>? listedBuilds = null,
        bool allowOlderStandalone = false,
        Action<ClientArchiveProgress>? progress = null,
        CancellationToken stop = default,
        bool allowUnlistedSteam = false)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            throw new IOException(L.Text("The archive file could not be found."));

        await using var archiveStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        return await ExtractStreamAsync(archiveStream, archivePath, targetDirectory, supportedBuilds, listedBuilds, allowOlderStandalone, progress, stop, allowUnlistedSteam).ConfigureAwait(false);
    }

    internal static async Task<ClientArchiveInfo> ExtractStreamAsync(
        Stream archiveStream,
        string archivePath,
        string targetDirectory,
        IReadOnlyList<string>? supportedBuilds = null,
        IReadOnlyList<ListedBuild>? listedBuilds = null,
        bool allowOlderStandalone = false,
        Action<ClientArchiveProgress>? progress = null,
        CancellationToken stop = default,
        bool allowUnlistedSteam = false)
    {
        ZipArchive archive;
        try { archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true); }
        catch (InvalidDataException e) { throw new IOException(L.Text("The archive could not be read: {0}", e.Message), e); }

        using (archive)
        {
            ClientArchiveInspection inspection;
            List<ArchiveFile> scopedFiles;
            Dictionary<string, string> verifiedExes;
            try
            {
                (inspection, scopedFiles, verifiedExes) = InspectArchive(archive, archivePath, supportedBuilds, listedBuilds, allowOlderStandalone, allowUnlistedSteam, stop);
            }
            catch (InvalidDataException e)
            {
                throw new IOException(L.Text("The archive could not be read: {0}", e.Message), e);
            }

            if (!inspection.Ok || inspection.Info is not { } info)
                throw new IOException(inspection.Error ?? L.Text("The archive is not a supported Path of Exile client."));

            string fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
            ClientCopy.RemoveDeadLink(fullTarget);
            if ((Directory.Exists(fullTarget) && Directory.EnumerateFileSystemEntries(fullTarget).Any()) || File.Exists(fullTarget))
                throw new IOException(L.Text("{0} already has files in it, so Waypoint will not overwrite it.", fullTarget));

            if (ClientCopy.FreeSpace(fullTarget) is { } free && free < info.TotalBytes + ClientCopy.Margin)
                throw new IOException(L.Text("Not enough free space: the client needs {0:0.#} GB more on this drive, and {1:0.#} GB is free.", info.TotalBytes / 1e9, free / 1e9));

            string staging = fullTarget + ".importing";
            if (Directory.Exists(staging) || File.Exists(staging) || new DirectoryInfo(staging).LinkTarget is not null)
                ClientLocator.DeleteTree(staging);
            Directory.CreateDirectory(staging);

            bool moved = false;
            try
            {
                string stagingPrefix = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

                long doneBytes = 0;
                byte[] buffer = new byte[BufferSize];
                var report = Stopwatch.StartNew();
                int verifiedExeCount = 0;
                bool indexVerified = info.Layout != ClientLayout.Steam;

                foreach (var item in scopedFiles)
                {
                    stop.ThrowIfCancellationRequested();
                    string relativeOs = item.RelativePath.Replace('/', Path.DirectorySeparatorChar);
                    string destPath = Path.GetFullPath(Path.Combine(staging, relativeOs));
                    if (!destPath.StartsWith(stagingPrefix, pathComparison))
                        throw new IOException(L.Text("The archive contains an unsafe path: {0}", item.Entry.FullName));

                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    bool hashExe = verifiedExes.TryGetValue(item.RelativePath, out string? expectedExeHash);
                    bool hashIndex = info.Layout == ClientLayout.Steam && item.RelativePath.Equals("Bundles2/_.index.bin", StringComparison.OrdinalIgnoreCase);
                    using var entryHash = hashExe || hashIndex ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;

                    long entryBytes = 0;
                    await using (var input = item.Entry.Open())
                    await using (var output = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        int read;
                        while ((read = await input.ReadAsync(buffer, stop).ConfigureAwait(false)) > 0)
                        {
                            entryBytes = checked(entryBytes + read);
                            doneBytes = checked(doneBytes + read);
                            if (entryBytes > item.Entry.Length || doneBytes > info.TotalBytes || doneBytes > MaxTotalBytes)
                                throw new IOException(L.Text("The archive contains an entry with an invalid size: {0}", item.Entry.FullName));

                            entryHash?.AppendData(buffer, 0, read);
                            await output.WriteAsync(buffer.AsMemory(0, read), stop).ConfigureAwait(false);
                            if (report.ElapsedMilliseconds >= 150)
                            {
                                report.Restart();
                                progress?.Invoke(new(doneBytes, info.TotalBytes, item.RelativePath));
                            }
                        }
                    }

                    if (entryBytes != item.Entry.Length)
                        throw new IOException(L.Text("The archive contains an entry with an invalid size: {0}", item.Entry.FullName));

                    if (entryHash is not null)
                    {
                        string digest = Convert.ToHexStringLower(entryHash.GetHashAndReset());
                        if (hashExe)
                        {
                            if (expectedExeHash is null || !digest.Equals(expectedExeHash, StringComparison.OrdinalIgnoreCase))
                                throw new IOException(L.Text("The archive changed while it was being imported."));
                            verifiedExeCount++;
                        }
                        if (hashIndex)
                        {
                            if (info.SteamIndexSha256 is null || !digest.Equals(info.SteamIndexSha256, StringComparison.OrdinalIgnoreCase))
                                throw new IOException(L.Text("The archive changed while it was being imported."));
                            indexVerified = true;
                        }
                    }
                }

                if (verifiedExeCount != verifiedExes.Count || !indexVerified || doneBytes != info.TotalBytes)
                    throw new IOException(L.Text("The archive changed while it was being imported."));

                stop.ThrowIfCancellationRequested();
                progress?.Invoke(new(info.TotalBytes, info.TotalBytes, ""));
                stop.ThrowIfCancellationRequested();

                Directory.CreateDirectory(Path.GetDirectoryName(fullTarget)!);
                ClientCopy.RemoveDeadLink(fullTarget);
                if (Directory.Exists(fullTarget))
                {
                    if (Directory.EnumerateFileSystemEntries(fullTarget).Any())
                        throw new IOException(L.Text("{0} already has files in it, so Waypoint will not overwrite it.", fullTarget));
                    Directory.Delete(fullTarget);
                }
                else if (File.Exists(fullTarget))
                {
                    throw new IOException(L.Text("{0} already has files in it, so Waypoint will not overwrite it.", fullTarget));
                }
                Directory.Move(staging, fullTarget);
                moved = true;
                return info;
            }
            catch (InvalidDataException e)
            {
                throw new IOException(L.Text("The archive could not be read: {0}", e.Message), e);
            }
            finally
            {
                if (!moved && (Directory.Exists(staging) || File.Exists(staging) || new DirectoryInfo(staging).LinkTarget is not null))
                {
                    try { ClientLocator.DeleteTree(staging); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }

    sealed record ArchiveFile(string NormalizedPath, string RelativePath, ZipArchiveEntry Entry);

    static bool IsExcludedClientArtifact(string relativePath)
    {
        int slash = relativePath.LastIndexOf('/');
        string leaf = slash >= 0 ? relativePath[(slash + 1)..] : relativePath;
        return leaf.Equals("Game.patched.exe", StringComparison.OrdinalIgnoreCase)
            || leaf.StartsWith(".waypoint-", StringComparison.OrdinalIgnoreCase);
    }

    static int UnixFileType(ZipArchiveEntry entry) =>
        (entry.ExternalAttributes >> 16) & UnixFileTypeMask;

    static bool IsBidiControl(char c) =>
        c is (>= '\u202A' and <= '\u202E')
          or (>= '\u2066' and <= '\u2069')
          or '\u200E' or '\u200F' or '\u061C';

    static bool IsUnsafeSegment(string segment)
    {
        if (segment.Length == 0 || segment is "." or "..") return true;
        if (segment.EndsWith('.') || segment.EndsWith(' ')) return true;
        foreach (char c in segment)
        {
            if (c < 0x20 || c is '<' or '>' or ':' or '"' or '|' or '?' or '*' || IsBidiControl(c))
                return true;
        }
        int dot = segment.IndexOf('.');
        string stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd(' ', '.');
        return ReservedWindowsNames.Contains(stem);
    }

    static (List<ArchiveFile> Files, long TotalBytes, string? Error) ValidateAndCollectEntries(ZipArchive archive, CancellationToken stop)
    {
        if (archive.Entries.Count > MaxEntryCount)
            return ([], 0, L.Text("The archive's uncompressed size is invalid."));

        var files = new List<ArchiveFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string syntheticRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "waypoint-zip-verify"));
        string syntheticPrefix = syntheticRoot + Path.DirectorySeparatorChar;
        StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        long totalBytes = 0;

        foreach (var entry in archive.Entries)
        {
            stop.ThrowIfCancellationRequested();

            int unixType = UnixFileType(entry);
            if (unixType == UnixSymlinkMode)
                return ([], 0, L.Text("The archive contains a symbolic link and was rejected for safety: {0}", entry.FullName));
            if (unixType != 0 && unixType is not (UnixRegularFileMode or UnixDirectoryMode))
                return ([], 0, L.Text("The archive contains an unsafe path: {0}", entry.FullName));

            string raw = entry.FullName;
            if (string.IsNullOrEmpty(raw) || raw.IndexOf('\0') >= 0)
                return ([], 0, L.Text("The archive contains an invalid entry path."));

            string normalized = raw.Replace('\\', '/');
            bool isDirectory = normalized.EndsWith('/');

            if (normalized.StartsWith('/') || Path.IsPathRooted(normalized) || (normalized.Length >= 2 && normalized[1] == ':'))
                return ([], 0, L.Text("The archive contains an unsafe rooted path: {0}", raw));

            string trimmed = isDirectory ? normalized.TrimEnd('/') : normalized;
            if (trimmed.Length == 0)
                return ([], 0, L.Text("The archive contains an unsafe path: {0}", raw));

            string[] segments = trimmed.Split('/');
            foreach (string segment in segments)
            {
                if (IsUnsafeSegment(segment))
                    return ([], 0, L.Text("The archive contains an unsafe path: {0}", raw));
            }

            string canonical = Path.GetFullPath(Path.Combine(syntheticRoot, trimmed.Replace('/', Path.DirectorySeparatorChar)));
            if (!canonical.StartsWith(syntheticPrefix, pathComparison))
                return ([], 0, L.Text("The archive contains an unsafe path: {0}", raw));

            string nfcTrimmed;
            try { nfcTrimmed = trimmed.Normalize(NormalizationForm.FormC); }
            catch (ArgumentException) { return ([], 0, L.Text("The archive contains an unsafe path: {0}", raw)); }

            // Track parent directory prefixes and detect file-vs-directory collisions (case-insensitive, NFC-normalized).
            string[] nfcSegments = nfcTrimmed.Split('/');
            int parentCount = isDirectory ? nfcSegments.Length : nfcSegments.Length - 1;
            if (parentCount > 0)
            {
                string prefix = nfcSegments[0];
                for (int i = 0; i < parentCount; i++)
                {
                    if (i > 0) prefix = prefix + "/" + nfcSegments[i];
                    if (seen.Contains(prefix))
                        return ([], 0, L.Text("The archive contains duplicate or case-colliding file paths: {0}", prefix));
                    directories.Add(prefix);
                }
            }

            if (isDirectory) continue;

            if (directories.Contains(nfcTrimmed) || !seen.Add(nfcTrimmed))
                return ([], 0, L.Text("The archive contains duplicate or case-colliding file paths: {0}", trimmed));

            if (entry.Length < 0)
                return ([], 0, L.Text("The archive contains an entry with an invalid size: {0}", raw));

            try { totalBytes = checked(totalBytes + entry.Length); }
            catch (OverflowException) { return ([], 0, L.Text("The archive's uncompressed size is invalid.")); }

            if (totalBytes > MaxTotalBytes)
                return ([], 0, L.Text("The archive's uncompressed size is invalid."));

            files.Add(new(trimmed, trimmed, entry));
        }

        return (files, totalBytes, null);
    }

    static (string? RootPrefix, ClientLayout Layout, List<ArchiveFile> Scoped) DetectRootAndLayout(List<ArchiveFile> files)
    {
        // 1. Check archive root.
        var rootLayout = Classify(files.Select(f => f.NormalizedPath));
        if (rootLayout is ClientLayout.Standalone or ClientLayout.Steam)
            return (null, rootLayout, files);

        // 2. Check a single top-level wrapper folder (e.g. PathOfExile-3.29.3d/...).
        string? wrapper = null;
        foreach (var file in files)
        {
            int slash = file.NormalizedPath.IndexOf('/');
            if (slash <= 0) return (null, ClientLayout.None, []);
            string top = file.NormalizedPath[..slash];
            if (wrapper is null) wrapper = top;
            else if (!wrapper.Equals(top, StringComparison.OrdinalIgnoreCase)) return (null, ClientLayout.None, []);
        }

        if (wrapper is null) return (null, ClientLayout.None, []);
        string prefix = wrapper + "/";
        var scoped = new List<ArchiveFile>(files.Count);
        foreach (var file in files)
            scoped.Add(new(file.NormalizedPath, file.NormalizedPath[prefix.Length..], file.Entry));

        var nestedLayout = Classify(scoped.Select(f => f.RelativePath));
        return nestedLayout is ClientLayout.Standalone or ClientLayout.Steam
            ? (prefix, nestedLayout, scoped)
            : (null, ClientLayout.None, []);
    }

    static ClientLayout Classify(IEnumerable<string> relativePaths)
    {
        bool hasGgpk = false, hasIndex = false, hasPoeExe = false, hasSteamExe = false, hasGameExe = false;
        foreach (string path in relativePaths)
        {
            if (path.Equals("Content.ggpk", StringComparison.OrdinalIgnoreCase)) hasGgpk = true;
            else if (path.Equals("Bundles2/_.index.bin", StringComparison.OrdinalIgnoreCase)) hasIndex = true;
            else if (path.Equals("PathOfExile.exe", StringComparison.OrdinalIgnoreCase)) hasPoeExe = true;
            else if (path.Equals("PathOfExileSteam.exe", StringComparison.OrdinalIgnoreCase)) hasSteamExe = true;
            else if (path.Equals("Game.exe", StringComparison.OrdinalIgnoreCase)) hasGameExe = true;
        }
        bool game = hasPoeExe || hasGameExe;
        if (hasGgpk && hasIndex) return ClientLayout.None;
        if (hasGgpk && game) return ClientLayout.Standalone;
        if (hasIndex && (game || hasSteamExe)) return ClientLayout.Steam;
        return ClientLayout.None;
    }

    static string? MatchBuild(string sha256, IReadOnlyList<ListedBuild>? listedBuilds)
    {
        if (listedBuilds is { Count: > 0 })
            return listedBuilds.FirstOrDefault(b => b.ExecutableSha256.Equals(sha256, StringComparison.OrdinalIgnoreCase))?.Version;
        return ClientLocator.BuildForHash(sha256);
    }

    static string HashEntry(ZipArchiveEntry entry, CancellationToken stop)
    {
        if (entry.Length < 0 || entry.Length > MaxHashedEntryBytes)
            throw new IOException(L.Text("The archive contains an entry with an invalid size: {0}", entry.FullName));
        using var stream = entry.Open();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[BufferSize];
        long totalRead = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            stop.ThrowIfCancellationRequested();
            totalRead = checked(totalRead + read);
            if (totalRead > MaxHashedEntryBytes || totalRead > entry.Length)
                throw new IOException(L.Text("The archive contains an entry with an invalid size: {0}", entry.FullName));
            sha.AppendData(buffer, 0, read);
        }
        if (totalRead != entry.Length)
            throw new IOException(L.Text("The archive contains an entry with an invalid size: {0}", entry.FullName));
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
}
