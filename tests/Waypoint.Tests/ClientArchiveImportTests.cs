using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Waypoint.Tests;

[Collection(nameof(ClientUpdateTests))]
public class ClientArchiveImportTests : IDisposable
{
    readonly string _top = Path.Combine(Path.GetTempPath(), "Waypoint-archive-" + Guid.NewGuid().ToString("N"));

    public ClientArchiveImportTests() => Directory.CreateDirectory(_top);

    public void Dispose()
    {
        if (Directory.Exists(_top)) Directory.Delete(_top, recursive: true);
    }

    static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    string WriteZip(string name, params (string Path, byte[] Content, int ExternalAttributes)[] entries)
    {
        string path = Path.Combine(_top, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryPath, content, externalAttributes) in entries)
        {
            var entry = zip.CreateEntry(entryPath, CompressionLevel.Fastest);
            if (externalAttributes != 0) entry.ExternalAttributes = externalAttributes;
            using var stream = entry.Open();
            stream.Write(content);
        }
        return path;
    }

    static ListedBuild BuildFor(string version, byte[] exe, byte[]? index = null) => new(
        version,
        "Test build",
        Sha256Hex(exe),
        SteamIndexSha256: index is null ? null : Sha256Hex(index));

    [Fact]
    public async Task Valid_standalone_zip_at_root_inspects_and_extracts()
    {
        byte[] exe = Encoding.UTF8.GetBytes("standalone-exe-3.29.3d");
        byte[] ggpk = Encoding.UTF8.GetBytes("ggpk-payload");
        var build = BuildFor("3.29.3d", exe);
        string zip = WriteZip("standalone-root.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0),
            ("redist/readme.txt", Encoding.UTF8.GetBytes("ok"), 0));

        var inspected = ClientArchiveImport.Inspect(zip, [build.Version], [build]);
        Assert.True(inspected.Ok, inspected.Error);
        Assert.NotNull(inspected.Info);
        Assert.Equal(ClientLayout.Standalone, inspected.Info.Layout);
        Assert.Equal("3.29.3d", inspected.Info.Build);
        Assert.Null(inspected.Info.RootPrefix);
        Assert.Equal(Sha256Hex(exe), inspected.Info.ExecutableSha256);

        string target = Path.Combine(_top, "Client");
        var progressEvents = new List<ClientArchiveProgress>();
        var extracted = await ClientArchiveImport.ExtractAsync(zip, target, [build.Version], [build], progress: p => progressEvents.Add(p));

        Assert.Equal("3.29.3d", extracted.Build);
        Assert.Equal(exe, File.ReadAllBytes(Path.Combine(target, "PathOfExile.exe")));
        Assert.Equal(ggpk, File.ReadAllBytes(Path.Combine(target, "Content.ggpk")));
        Assert.Equal("ok", File.ReadAllText(Path.Combine(target, "redist", "readme.txt")));
        Assert.False(Directory.Exists(target + ".importing"));
        Assert.NotEmpty(progressEvents);
        Assert.Equal(extracted.TotalBytes, progressEvents[^1].DoneBytes);
    }

    [Fact]
    public async Task Valid_standalone_zip_with_single_wrapper_folder_flattens_on_extract()
    {
        byte[] exe = Encoding.UTF8.GetBytes("standalone-nested-3.29.3d");
        byte[] ggpk = Encoding.UTF8.GetBytes("ggpk-nested");
        var build = BuildFor("3.29.3d", exe);
        string zip = WriteZip("standalone-nested.zip",
            ("PathOfExile-3.29.3d/Game.exe", exe, 0),
            ("PathOfExile-3.29.3d/Content.ggpk", ggpk, 0));

        var inspected = ClientArchiveImport.Inspect(zip, [build.Version], [build]);
        Assert.True(inspected.Ok, inspected.Error);
        Assert.Equal("PathOfExile-3.29.3d/", inspected.Info!.RootPrefix);

        string target = Path.Combine(_top, "ClientNested");
        await ClientArchiveImport.ExtractAsync(zip, target, [build.Version], [build]);

        Assert.True(File.Exists(Path.Combine(target, "Game.exe")));
        Assert.True(File.Exists(Path.Combine(target, "Content.ggpk")));
        Assert.False(Directory.Exists(Path.Combine(target, "PathOfExile-3.29.3d")));
    }

    [Fact]
    public async Task Valid_steam_zip_verifies_exe_and_index_hashes_and_extracts()
    {
        byte[] exe = Encoding.UTF8.GetBytes("steam-exe-3.29.3d");
        byte[] index = Encoding.UTF8.GetBytes("steam-index-3.29.3d");
        var build = BuildFor("3.29.3d", exe, index);
        string zip = WriteZip("steam-valid.zip",
            ("PoE-Steam/PathOfExileSteam.exe", exe, 0),
            ("PoE-Steam/Bundles2/_.index.bin", index, 0));

        var inspected = ClientArchiveImport.Inspect(zip, [build.Version], [build]);
        Assert.True(inspected.Ok, inspected.Error);
        Assert.Equal(ClientLayout.Steam, inspected.Info!.Layout);
        Assert.Equal(Sha256Hex(index), inspected.Info.SteamIndexSha256);

        string target = Path.Combine(_top, "SteamClient");
        await ClientArchiveImport.ExtractAsync(zip, target, [build.Version], [build]);

        Assert.Equal(exe, File.ReadAllBytes(Path.Combine(target, "PathOfExileSteam.exe")));
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(target, "Bundles2", "_.index.bin")));
    }

    [Fact]
    public void Rejects_mismatched_executable_hash()
    {
        byte[] knownExe = Encoding.UTF8.GetBytes("known-3.29.3d");
        byte[] unknownExe = Encoding.UTF8.GetBytes("unknown-3.30-retail-or-regional");
        var build = BuildFor("3.29.3d", knownExe);
        string zip = WriteZip("unknown-build.zip",
            ("PathOfExile.exe", unknownExe, 0),
            ("Content.ggpk", Encoding.UTF8.GetBytes("ggpk"), 0));

        var inspected = ClientArchiveImport.Inspect(zip, [build.Version], [build]);
        Assert.False(inspected.Ok);
        Assert.Null(inspected.Info);
    }

    [Fact]
    public void Rejects_steam_zip_with_mismatched_index_hash()
    {
        byte[] exe = Encoding.UTF8.GetBytes("steam-exe-3.29.3d");
        byte[] expectedIndex = Encoding.UTF8.GetBytes("expected-index");
        byte[] wrongIndex = Encoding.UTF8.GetBytes("tampered-index");
        var build = BuildFor("3.29.3d", exe, expectedIndex);
        string zip = WriteZip("steam-bad-index.zip",
            ("PathOfExileSteam.exe", exe, 0),
            ("Bundles2/_.index.bin", wrongIndex, 0));

        var inspected = ClientArchiveImport.Inspect(zip, [build.Version], [build]);
        Assert.False(inspected.Ok);
        Assert.Null(inspected.Info);
    }

    [Fact]
    public void Rejects_zip_slip_traversal_entry()
    {
        byte[] exe = Encoding.UTF8.GetBytes("exe");
        var build = BuildFor("3.29.3d", exe);
        string zip = WriteZip("zip-slip.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", Encoding.UTF8.GetBytes("ggpk"), 0),
            ("../evil.exe", Encoding.UTF8.GetBytes("boom"), 0));

        var inspected = ClientArchiveImport.Inspect(zip, [build.Version], [build]);
        Assert.False(inspected.Ok);
    }

    [Fact]
    public void Rejects_rooted_or_drive_prefixed_entry()
    {
        byte[] exe = Encoding.UTF8.GetBytes("exe");
        var build = BuildFor("3.29.3d", exe);
        string unixRooted = WriteZip("rooted-unix.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", Encoding.UTF8.GetBytes("ggpk"), 0),
            ("/etc/passwd", Encoding.UTF8.GetBytes("x"), 0));
        string winDrive = WriteZip("rooted-win.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", Encoding.UTF8.GetBytes("ggpk"), 0),
            ("C:/evil.exe", Encoding.UTF8.GetBytes("x"), 0));

        Assert.False(ClientArchiveImport.Inspect(unixRooted, [build.Version], [build]).Ok);
        Assert.False(ClientArchiveImport.Inspect(winDrive, [build.Version], [build]).Ok);
    }

    [Fact]
    public void Rejects_unix_symlink_entry()
    {
        byte[] exe = Encoding.UTF8.GetBytes("exe");
        var build = BuildFor("3.29.3d", exe);
        const int unixSymlinkAttr = (0xA000 | 0x01FF) << 16; // 0120777 octal
        string zip = WriteZip("symlink.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", Encoding.UTF8.GetBytes("ggpk"), 0),
            ("link.txt", Encoding.UTF8.GetBytes("/etc/passwd"), unixSymlinkAttr));

        var inspected = ClientArchiveImport.Inspect(zip, [build.Version], [build]);
        Assert.False(inspected.Ok);
    }

    [Fact]
    public void Rejects_case_insensitive_duplicate_entries()
    {
        byte[] exe = Encoding.UTF8.GetBytes("exe");
        var build = BuildFor("3.29.3d", exe);
        string zip = WriteZip("case-collision.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", Encoding.UTF8.GetBytes("ggpk"), 0),
            ("Data/file.txt", Encoding.UTF8.GetBytes("a"), 0),
            ("data/FILE.txt", Encoding.UTF8.GetBytes("b"), 0));

        var inspected = ClientArchiveImport.Inspect(zip, [build.Version], [build]);
        Assert.False(inspected.Ok);
    }

    [Fact]
    public async Task Cancellation_during_extraction_cleans_up_staging_directory()
    {
        byte[] exe = Encoding.UTF8.GetBytes("cancel-exe");
        byte[] large = new byte[256 * 1024];
        new Random(42).NextBytes(large);
        var build = BuildFor("3.29.3d", exe);
        string zip = WriteZip("cancel.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", large, 0));

        string target = Path.Combine(_top, "CancelledClient");
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ClientArchiveImport.ExtractAsync(zip, target, [build.Version], [build],
                progress: _ => cts.Cancel(), stop: cts.Token));

        Assert.False(Directory.Exists(target));
        Assert.False(Directory.Exists(target + ".importing"));
    }

    [Fact]
    public async Task ClientVersions_ImportArchiveAsync_preserves_config_and_sets_aside_previous_client()
    {
        string folder = Path.Combine(_top, "LocalExile");
        string client = Path.Combine(folder, "Client");
        Directory.CreateDirectory(client);
        File.WriteAllText(Path.Combine(client, "config.json"), "{\"keep\":true}");
        File.WriteAllText(Path.Combine(client, "Content.ggpk"), "old-ggpk");
        File.WriteAllText(Path.Combine(client, "PathOfExile.exe"), "old-exe");

        byte[] newExe = Encoding.UTF8.GetBytes("new-standalone-exe-3.29.3d");
        byte[] newGgpk = Encoding.UTF8.GetBytes("new-ggpk");
        var build = BuildFor("3.29.3d", newExe);
        string zip = WriteZip("import-switch.zip",
            ("PathOfExile.exe", newExe, 0),
            ("Content.ggpk", newGgpk, 0));

        var imported = await ClientVersions.ImportArchiveAsync(folder, zip, [build.Version], [build], progress: null, stop: CancellationToken.None);
        Assert.Equal("3.29.3d", imported.Build);
        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(client, "PathOfExile.exe")));
        Assert.Equal("{\"keep\":true}", File.ReadAllText(Path.Combine(client, "config.json")));
        Assert.False(Directory.Exists(Path.Combine(folder, ClientVersions.ImportedFolder)));
    }

    [Fact]
    public void SteamDownload_Explain_NotAvailable_mentions_regional_availability_and_alternatives()
    {
        string explanation = SteamDownload.Explain(new(SteamOutcome.NotAvailable));
        Assert.Contains("238960", explanation, StringComparison.Ordinal);
        Assert.Contains("CN", explanation, StringComparison.Ordinal);
        Assert.Contains("region", explanation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Steam account", explanation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".zip", explanation, StringComparison.OrdinalIgnoreCase);
    }
}
