using System.Text;
using System.Text.Json;

namespace Launcher.Core.BugReports;

public sealed record BugReportLoadResult(IReadOnlyList<BugReportDocument> Reports, int SkippedCount);

/// <summary>
/// Reads and writes LocalExile's shared bug-report JSON store (<c>&lt;localExileRoot&gt;/bug-reports/*.json</c>, or
/// <c>LOCALEXILE_BUG_REPORTS_DIR</c>). Decoupled from Core runtime: validates physical paths (no symlinks/reparse points),
/// bounds per-file reads to 256 KiB, skips corrupt files gracefully, writes atomically, and enforces retention (100).
/// </summary>
public sealed class BugReportStore
{
    public const string EnvDirectoryVariable = "LOCALEXILE_BUG_REPORTS_DIR";
    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public string DirectoryPath { get; }
    public int RetentionCap { get; }

    public BugReportStore(string directoryPath, int retentionCap = BugReportLimits.RetentionCap)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new ArgumentException("Bug reports directory path cannot be empty.", nameof(directoryPath));
        DirectoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        RetentionCap = Math.Max(1, retentionCap);
    }

    public static string ResolveDirectory(string localExileRoot, string? envOverride = null)
    {
        string? configured = envOverride ?? Environment.GetEnvironmentVariable(EnvDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured.Trim()));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(localExileRoot, "bug-reports")));
    }

    public static BugReportStore ForRoot(string localExileRoot, string? envOverride = null, int retentionCap = BugReportLimits.RetentionCap) =>
        new(ResolveDirectory(localExileRoot, envOverride), retentionCap);

    public string FilePathFor(string id)
    {
        if (!BugReportId.IsValid(id))
            throw new ArgumentException($"Invalid bug report id '{id}'.", nameof(id));
        return Path.Combine(DirectoryPath, id + ".json");
    }

    public IReadOnlyList<BugReportDocument> LoadAll() => LoadAllWithStats().Reports;

    public BugReportLoadResult LoadAllWithStats()
    {
        if (!Directory.Exists(DirectoryPath) || !IsPhysicalPath(DirectoryPath))
            return new([], 0);

        var loaded = new List<BugReportDocument>();
        int skipped = 0;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new([], 0);
        }

        foreach (string file in files)
        {
            var doc = TryLoadFile(file);
            if (doc is not null) loaded.Add(doc);
            else skipped++;
        }

        loaded.Sort((a, b) =>
        {
            int byTime = b.CreatedUtc.CompareTo(a.CreatedUtc);
            return byTime != 0 ? byTime : string.CompareOrdinal(b.Id, a.Id);
        });
        return new(loaded, skipped);
    }

    public BugReportDocument? Load(string id)
    {
        if (!BugReportId.IsValid(id)) return null;
        if (!Directory.Exists(DirectoryPath) || !IsPhysicalPath(DirectoryPath)) return null;
        return TryLoadFile(FilePathFor(id));
    }

    public void Save(BugReportDocument report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!BugReportId.IsValid(report.Id))
            throw new ArgumentException($"Invalid bug report id '{report.Id}'.", nameof(report));
        if (report.SchemaVersion != BugReportLimits.SchemaVersion)
            report.SchemaVersion = BugReportLimits.SchemaVersion;
        if (!BugReportStatus.IsValid(report.Status))
            report.Status = BugReportStatus.Draft;
        if (!BugReportSource.IsValid(report.Source))
            report.Source = BugReportSource.Waypoint;
        if (!BugReportCategory.IsValid(report.Category))
            report.Category = BugReportCategory.Other;

        if (!IsPhysicalPath(DirectoryPath))
            throw new IOException("Bug reports directory cannot be a symlink or reparse point.");
        if (!OperatingSystem.IsWindows())
        {
#pragma warning disable CA1416 // Guarded by !OperatingSystem.IsWindows()
            Directory.CreateDirectory(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
        }
        else
        {
            Directory.CreateDirectory(DirectoryPath);
        }
        if (!IsPhysicalPath(DirectoryPath))
            throw new IOException("Bug reports directory cannot be a symlink or reparse point.");

        string target = FilePathFor(report.Id);
        if (!IsPhysicalPath(target))
            throw new IOException("Bug report file cannot be a symlink or reparse point.");

        string json = JsonSerializer.Serialize(report, BugReportJson.Options).ReplaceLineEndings("\n") + "\n";
        byte[] bytes = Utf8NoBom.GetBytes(json);
        if (bytes.Length > BugReportLimits.MaxFileBytes)
            throw new InvalidOperationException($"Bug report exceeds maximum file size of {BugReportLimits.MaxFileBytes} bytes.");

        string tempPath = target + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
#pragma warning disable CA1416 // Guarded by !OperatingSystem.IsWindows()
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
#pragma warning restore CA1416
            }

            using (var fs = new FileStream(tempPath, options))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, target, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }

        EnforceRetention();
    }

    public bool Delete(string id)
    {
        if (!BugReportId.IsValid(id)) return false;
        if (!Directory.Exists(DirectoryPath) || !IsPhysicalPath(DirectoryPath)) return false;
        string path = FilePathFor(id);
        if (!File.Exists(path) || !IsPhysicalPath(path)) return false;
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    void EnforceRetention()
    {
        if (!Directory.Exists(DirectoryPath) || !IsPhysicalPath(DirectoryPath)) return;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var entries = new List<(string Path, DateTimeOffset CreatedUtc, bool IsDraft)>();
        foreach (string file in files)
        {
            if (!BugReportId.IsValid(Path.GetFileNameWithoutExtension(file))) continue;
            try
            {
                if (!IsPhysicalPath(file)) continue;
                var doc = TryLoadFile(file);
                if (doc is not null)
                    entries.Add((file, doc.CreatedUtc, string.Equals(doc.Status, BugReportStatus.Draft, StringComparison.Ordinal)));
                else
                    entries.Add((file, new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero), false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skip transient per-file errors without aborting retention or failing Save.
            }
        }

        if (entries.Count <= RetentionCap) return;

        // Prune oldest non-Draft first, then oldest Draft.
        var toDelete = entries
            .OrderBy(e => e.IsDraft ? 1 : 0)
            .ThenBy(e => e.CreatedUtc)
            .ThenBy(e => e.Path, StringComparer.Ordinal)
            .Take(entries.Count - RetentionCap);

        foreach (var item in toDelete)
            TryDeleteFile(item.Path);
    }

    static BugReportDocument? TryLoadFile(string path)
    {
        try
        {
            if (!File.Exists(path) || !IsPhysicalPath(path)) return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > BugReportLimits.MaxFileBytes) return null;

            byte[]? bytes = ReadBoundedBytes(path, BugReportLimits.MaxFileBytes);
            if (bytes is null) return null;

            var doc = JsonSerializer.Deserialize<BugReportDocument>(bytes, BugReportJson.Options);
            if (doc is null || doc.SchemaVersion != BugReportLimits.SchemaVersion || !BugReportId.IsValid(doc.Id))
                return null;

            // Ensure filename stem matches the report id so Save/Delete always target the same file.
            string stem = Path.GetFileNameWithoutExtension(path);
            if (!string.Equals(stem, doc.Id, StringComparison.Ordinal))
                return null;

            if (!BugReportStatus.IsValid(doc.Status)) doc.Status = BugReportStatus.Draft;
            if (!BugReportSource.IsValid(doc.Source)) doc.Source = BugReportSource.Waypoint;
            if (!BugReportCategory.IsValid(doc.Category)) doc.Category = BugReportCategory.Other;
            doc.Summary ??= "";
            doc.Description ??= "";
            if (doc.Environment is not null) doc.Environment.ActiveMods ??= [];
            return doc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    static byte[]? ReadBoundedBytes(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[Math.Min(8192, maxBytes)];
        int total = 0;
        while (true)
        {
            int read = stream.Read(chunk, 0, Math.Min(chunk.Length, maxBytes - total + 1));
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    internal static bool IsPhysicalPath(string path)
    {
        try
        {
            if (!ModCatalog.Physical(path)) return false;
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                full = Path.TrimEndingDirectorySeparator(full);

            for (string? current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase)) break;
                if (IsSymlinkOrReparsePoint(current)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    static bool IsSymlinkOrReparsePoint(string path)
    {
        try
        {
            if (File.ResolveLinkTarget(path, returnFinalTarget: false) is not null)
                return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }

        try
        {
            if (Directory.ResolveLinkTarget(path, returnFinalTarget: false) is not null)
                return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }

        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }

        return false;
    }

    static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
