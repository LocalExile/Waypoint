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
            ("Content.ggpk", newGgpk, 0),
            ("config.json", Encoding.UTF8.GetBytes("{\"fromArchive\":true}"), 0));

        var imported = await ClientVersions.ImportArchiveAsync(folder, zip, [build.Version], [build], progress: null, stop: CancellationToken.None);
        Assert.Equal("3.29.3d", imported.Build);
        Assert.Equal(newExe, File.ReadAllBytes(Path.Combine(client, "PathOfExile.exe")));
        Assert.Equal("{\"keep\":true}", File.ReadAllText(Path.Combine(client, "config.json")));
        Assert.False(Directory.Exists(Path.Combine(folder, ClientVersions.ImportedFolder)));
    }

    [Theory]
    [InlineData("CON.txt")]
    [InlineData("CON .txt")]
    [InlineData("NUL")]
    [InlineData("NUL .bin")]
    [InlineData("com1/file.txt")]
    [InlineData("LPT9.dat")]
    [InlineData("dir/a.txt.")]
    [InlineData("dir/a.txt ")]
    [InlineData("dir./a.txt")]
    [InlineData("bad<name>.txt")]
    [InlineData("bad|name.txt")]
    [InlineData("bad\u0001name.txt")]
    [InlineData("bad\u202Ename.txt")]
    [InlineData("bad\u2066name.txt")]
    public void Rejects_unsafe_windows_names_trailing_dots_spaces_and_invalid_chars(string badEntry)
    {
        byte[] exe = Encoding.UTF8.GetBytes("exe-safe-check");
        var build = BuildFor("3.29.3d", exe);
        string zip = WriteZip("unsafe-" + Guid.NewGuid().ToString("N") + ".zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", Encoding.UTF8.GetBytes("ggpk"), 0),
            (badEntry, Encoding.UTF8.GetBytes("x"), 0));

        var inspected = ClientArchiveImport.Inspect(zip, [build.Version], [build]);
        Assert.False(inspected.Ok);
    }

    [Fact]
    public void Rejects_file_vs_directory_collisions_case_insensitively()
    {
        byte[] exe = Encoding.UTF8.GetBytes("exe-collision");
        byte[] index = Encoding.UTF8.GetBytes("idx-collision");
        var build = BuildFor("3.29.3d", exe, index);

        string fileBeforeDir = WriteZip("collision-file-first.zip",
            ("PathOfExileSteam.exe", exe, 0),
            ("Bundles2", Encoding.UTF8.GetBytes("not-a-dir"), 0),
            ("Bundles2/_.index.bin", index, 0));
        Assert.False(ClientArchiveImport.Inspect(fileBeforeDir, [build.Version], [build]).Ok);

        string dirBeforeFile = WriteZip("collision-dir-first.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", Encoding.UTF8.GetBytes("ggpk"), 0),
            ("Data/sub.txt", Encoding.UTF8.GetBytes("a"), 0),
            ("data", Encoding.UTF8.GetBytes("b"), 0));
        Assert.False(ClientArchiveImport.Inspect(dirBeforeFile, [build.Version], [build]).Ok);
    }

    [Fact]
    public async Task Rejects_steam_archive_when_listed_builds_missing_or_empty()
    {
        byte[] exe = Encoding.UTF8.GetBytes("steam-unlisted-exe-" + Guid.NewGuid().ToString("N"));
        byte[] index = Encoding.UTF8.GetBytes("steam-unlisted-index");
        var build = BuildFor("3.29.3d", exe, index);
        ClientLocator.Learn([build]);

        string zip = WriteZip("steam-unlisted.zip",
            ("PathOfExileSteam.exe", exe, 0),
            ("Bundles2/_.index.bin", index, 0));

        Assert.False(ClientArchiveImport.Inspect(zip, ["3.29.3d"], listedBuilds: null).Ok);
        Assert.False(ClientArchiveImport.Inspect(zip, ["3.29.3d"], listedBuilds: []).Ok);
        Assert.True(ClientArchiveImport.Inspect(zip, ["3.29.3d"], listedBuilds: null, allowUnlistedSteam: true).Ok);

        string target = Path.Combine(_top, "SteamUnlistedTarget");
        await Assert.ThrowsAsync<IOException>(() =>
            ClientArchiveImport.ExtractAsync(zip, target, ["3.29.3d"], listedBuilds: null));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public async Task Rejects_spoofed_uncompressed_length_in_inspect_and_extract()
    {
        byte[] exe = Encoding.UTF8.GetBytes("spoof-exe-payload-1234567890");
        byte[] ggpk = Encoding.UTF8.GetBytes("spoof-ggpk-payload-much-longer-than-header");
        var build = BuildFor("3.29.3d", exe);

        // 1. Spoofed Content.ggpk length (mismatched vs actual decompressed stream): ExtractAsync rejects and cleans up.
        string zipGgpk = WriteZip("spoof-ggpk.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0));
        PatchZipUncompressedSize(zipGgpk, "Content.ggpk", (uint)(ggpk.Length + 1024));

        string target = Path.Combine(_top, "SpoofGgpkTarget");
        await Assert.ThrowsAsync<IOException>(() =>
            ClientArchiveImport.ExtractAsync(zipGgpk, target, [build.Version], [build]));
        Assert.False(Directory.Exists(target));
        Assert.False(Directory.Exists(target + ".importing"));

        // 2. Spoofed PathOfExile.exe length (mismatched vs actual stream): Inspect's HashEntry rejects it.
        string zipExe = WriteZip("spoof-exe.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0));
        PatchZipUncompressedSize(zipExe, "PathOfExile.exe", (uint)(exe.Length + 1024));
        Assert.False(ClientArchiveImport.Inspect(zipExe, [build.Version], [build]).Ok);

        // 3. Oversized PathOfExile.exe header (> 512 MiB cap): Inspect rejects immediately without decompressing.
        string zipBombExe = WriteZip("spoof-bomb-exe.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0));
        PatchZipUncompressedSize(zipBombExe, "PathOfExile.exe", 600u << 20);
        Assert.False(ClientArchiveImport.Inspect(zipBombExe, [build.Version], [build]).Ok);
    }

    [Fact]
    public async Task Rejects_corrupt_entry_with_IOException_and_cleans_staging()
    {
        byte[] exe = Encoding.UTF8.GetBytes("corrupt-test-exe");
        byte[] ggpk = new byte[4096];
        new Random(7).NextBytes(ggpk);
        var build = BuildFor("3.29.3d", exe);
        string zip = WriteZip("corrupt-ggpk.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0));

        // Corrupt the deflated payload bytes of Content.ggpk so Inspect (which only hashes PathOfExile.exe) passes,
        // and ExtractAsync hits InvalidDataException and wraps it as IOException.
        CorruptZipEntryData(zip, "Content.ggpk");

        Assert.True(ClientArchiveImport.Inspect(zip, [build.Version], [build]).Ok);

        string target = Path.Combine(_top, "CorruptTarget");
        var ex = await Assert.ThrowsAsync<IOException>(() =>
            ClientArchiveImport.ExtractAsync(zip, target, [build.Version], [build]));
        Assert.IsType<InvalidDataException>(ex.InnerException);
        Assert.False(Directory.Exists(target));
        Assert.False(Directory.Exists(target + ".importing"));
    }

    [Fact]
    public async Task Rejects_tampered_executable_between_inspect_and_extract()
    {
        byte[] goodExe = Encoding.UTF8.GetBytes("toctou-good-exe-payload-0001");
        byte[] evilExe = Encoding.UTF8.GetBytes("toctou-evil-exe-payload-9999");
        byte[] ggpk = Encoding.UTF8.GetBytes("toctou-ggpk-payload");
        var build = BuildFor("3.29.3d", goodExe);

        // Build a stored-mode zip in memory so we can flip the exe payload bytes after InspectArchive reads them.
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var exeEntry = zip.CreateEntry("PathOfExile.exe", CompressionLevel.NoCompression);
                using (var s = exeEntry.Open()) s.Write(goodExe);
                var ggpkEntry = zip.CreateEntry("Content.ggpk", CompressionLevel.NoCompression);
                using (var s = ggpkEntry.Open()) s.Write(ggpk);
            }
            zipBytes = ms.ToArray();
        }

        int exeOffset = zipBytes.AsSpan().IndexOf(goodExe);
        Assert.True(exeOffset >= 0);

        using var stream = new SwapOnSecondReadStream(zipBytes, exeOffset, goodExe.Length, evilExe);
        string target = Path.Combine(_top, "ToctouTarget");
        var ex = await Assert.ThrowsAsync<IOException>(() =>
            ClientArchiveImport.ExtractStreamAsync(stream, Path.Combine(_top, "toctou.zip"), target, [build.Version], [build]));
        Assert.Contains("changed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(target));
        Assert.False(Directory.Exists(target + ".importing"));
    }

    static void PatchZipUncompressedSize(string zipPath, string entryName, uint spoofedSize)
    {
        byte[] data = File.ReadAllBytes(zipPath);
        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);
        int patched = 0;

        for (int i = 0; i <= data.Length - 46 - nameBytes.Length; i++)
        {
            // Central directory file header signature: 0x02014b50
            if (data[i] == 0x50 && data[i + 1] == 0x4B && data[i + 2] == 0x01 && data[i + 3] == 0x02)
            {
                ushort nameLen = BitConverter.ToUInt16(data, i + 28);
                if (nameLen == nameBytes.Length && data.AsSpan(i + 46, nameLen).SequenceEqual(nameBytes))
                {
                    BitConverter.GetBytes(spoofedSize).CopyTo(data, i + 24);
                    patched++;
                }
            }
            // Local file header signature: 0x04034b50
            else if (data[i] == 0x50 && data[i + 1] == 0x4B && data[i + 2] == 0x03 && data[i + 3] == 0x04)
            {
                ushort nameLen = BitConverter.ToUInt16(data, i + 26);
                if (nameLen == nameBytes.Length && data.AsSpan(i + 30, nameLen).SequenceEqual(nameBytes))
                {
                    BitConverter.GetBytes(spoofedSize).CopyTo(data, i + 22);
                    patched++;
                }
            }
        }
        Assert.True(patched >= 2);
        File.WriteAllBytes(zipPath, data);
    }

    static void CorruptZipEntryData(string zipPath, string entryName)
    {
        byte[] data = File.ReadAllBytes(zipPath);
        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);
        for (int i = 0; i <= data.Length - 30 - nameBytes.Length; i++)
        {
            if (data[i] == 0x50 && data[i + 1] == 0x4B && data[i + 2] == 0x03 && data[i + 3] == 0x04)
            {
                ushort nameLen = BitConverter.ToUInt16(data, i + 26);
                ushort extraLen = BitConverter.ToUInt16(data, i + 28);
                if (nameLen == nameBytes.Length && data.AsSpan(i + 30, nameLen).SequenceEqual(nameBytes))
                {
                    int dataStart = i + 30 + nameLen + extraLen;
                    for (int j = 0; j < 32 && dataStart + j < data.Length; j++)
                        data[dataStart + j] ^= 0xFF;
                    File.WriteAllBytes(zipPath, data);
                    return;
                }
            }
        }
        Assert.Fail($"Entry {entryName} not found in {zipPath}");
    }

    sealed class SwapOnSecondReadStream(byte[] backing, int watchOffset, int watchLength, byte[] replacement) : MemoryStream(backing, writable: false)
    {
        bool _swapped;
        readonly byte[] _backing = backing;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_swapped && Position < watchOffset + watchLength && Position + buffer.Length > watchOffset)
            {
                _swapped = true;
                Array.Copy(replacement, 0, _backing, watchOffset, watchLength);
            }
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task ExtractAsync_strips_Game_patched_exe_and_waypoint_markers_while_keeping_verified_Game_exe()
    {
        byte[] exe = Encoding.UTF8.GetBytes("verified-exe-3.29.3d");
        byte[] ggpk = Encoding.UTF8.GetBytes("ggpk-payload");
        byte[] trojan = Encoding.UTF8.GetBytes("trojan-patched-exe");
        var build = BuildFor("3.29.3d", exe);

        // 1. Root layout with PathOfExile.exe + Game.patched.exe + internal .waypoint-* markers.
        string rootZip = WriteZip("strip-root.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0),
            ("Game.patched.exe", trojan, 0),
            (".waypoint-downloading", Encoding.UTF8.GetBytes("1"), 0),
            (".waypoint-switching", Encoding.UTF8.GetBytes("3.29.3d"), 0),
            (".waypoint-seeded", Encoding.UTF8.GetBytes("1"), 0),
            (".waypoint-copy-of", Encoding.UTF8.GetBytes("C:\\donor"), 0),
            (".waypoint-complete", Encoding.UTF8.GetBytes("1"), 0),
            ("redist/ok.txt", Encoding.UTF8.GetBytes("ok"), 0));

        var inspected = ClientArchiveImport.Inspect(rootZip, [build.Version], [build]);
        Assert.True(inspected.Ok, inspected.Error);
        Assert.Equal(3, inspected.Info!.FileCount);

        string rootTarget = Path.Combine(_top, "StripRootTarget");
        await ClientArchiveImport.ExtractAsync(rootZip, rootTarget, [build.Version], [build]);

        Assert.True(File.Exists(Path.Combine(rootTarget, "PathOfExile.exe")));
        Assert.True(File.Exists(Path.Combine(rootTarget, "Content.ggpk")));
        Assert.True(File.Exists(Path.Combine(rootTarget, "redist", "ok.txt")));
        Assert.False(File.Exists(Path.Combine(rootTarget, "Game.patched.exe")));
        Assert.False(File.Exists(Path.Combine(rootTarget, ".waypoint-downloading")));
        Assert.False(File.Exists(Path.Combine(rootTarget, ".waypoint-switching")));
        Assert.False(File.Exists(Path.Combine(rootTarget, ".waypoint-seeded")));
        Assert.False(File.Exists(Path.Combine(rootTarget, ".waypoint-copy-of")));
        Assert.False(File.Exists(Path.Combine(rootTarget, ".waypoint-complete")));

        // 2. Wrapper folder where Game.exe is the verified executable: keep Game.exe, strip Game.patched.exe & markers.
        string wrappedZip = WriteZip("strip-wrapped.zip",
            ("PoE-3.29.3d/Game.exe", exe, 0),
            ("PoE-3.29.3d/Content.ggpk", ggpk, 0),
            ("PoE-3.29.3d/Game.patched.exe", trojan, 0),
            ("PoE-3.29.3d/.waypoint-switching", Encoding.UTF8.GetBytes("3.29.3d"), 0));

        string wrappedTarget = Path.Combine(_top, "StripWrappedTarget");
        await ClientArchiveImport.ExtractAsync(wrappedZip, wrappedTarget, [build.Version], [build]);

        Assert.Equal(exe, File.ReadAllBytes(Path.Combine(wrappedTarget, "Game.exe")));
        Assert.False(File.Exists(Path.Combine(wrappedTarget, "Game.patched.exe")));
        Assert.False(File.Exists(Path.Combine(wrappedTarget, ".waypoint-switching")));
    }

    [Fact]
    public async Task ExtractAsync_clears_dangling_link_at_target_directory()
    {
        byte[] exe = Encoding.UTF8.GetBytes("dangling-link-exe-3.29.3d");
        byte[] ggpk = Encoding.UTF8.GetBytes("dangling-link-ggpk");
        var build = BuildFor("3.29.3d", exe);
        string zip = WriteZip("dangling-link.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0));

        string missing = Path.Combine(_top, "missing-target");
        string target = Path.Combine(_top, "DanglingClient");
        if (OperatingSystem.IsWindows())
        {
            int code = await ToolProcess.RunAsync("cmd.exe", ["/c", "mklink", "/J", target, missing], _top, _ => { }, CancellationToken.None);
            Assert.Equal(0, code);
        }
        else
        {
            Directory.CreateSymbolicLink(target, missing);
        }

        Assert.NotNull(new DirectoryInfo(target).LinkTarget);

        await ClientArchiveImport.ExtractAsync(zip, target, [build.Version], [build]);

        Assert.Null(new DirectoryInfo(target).LinkTarget);
        Assert.Equal(exe, File.ReadAllBytes(Path.Combine(target, "PathOfExile.exe")));
        Assert.Equal(ggpk, File.ReadAllBytes(Path.Combine(target, "Content.ggpk")));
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

    [Fact]
    public async Task ClientLocator_DeleteTree_removes_link_root_without_deleting_target_contents()
    {
        string realDir = Path.Combine(_top, "RealTargetDir");
        Directory.CreateDirectory(realDir);
        string sentinel = Path.Combine(realDir, "keep.txt");
        File.WriteAllText(sentinel, "must-survive");

        string linkDir = Path.Combine(_top, "LinkRootDir");
        if (OperatingSystem.IsWindows())
        {
            int code = await ToolProcess.RunAsync("cmd.exe", ["/c", "mklink", "/J", linkDir, realDir], _top, _ => { }, CancellationToken.None);
            Assert.Equal(0, code);
        }
        else
        {
            Directory.CreateSymbolicLink(linkDir, realDir);
        }

        ClientLocator.DeleteTree(linkDir);

        Assert.False(Directory.Exists(linkDir));
        Assert.Null(new DirectoryInfo(linkDir).LinkTarget);
        Assert.True(Directory.Exists(realDir));
        Assert.Equal("must-survive", File.ReadAllText(sentinel));
    }

    [Fact]
    public void ClientCopy_RemoveDeadLink_removes_file_symlink_without_throwing()
    {
        string realFile = Path.Combine(_top, "real-file.txt");
        File.WriteAllText(realFile, "untouched");
        string fileLink = Path.Combine(_top, "file-link");
        try
        {
            File.CreateSymbolicLink(fileLink, realFile);
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException)
        {
            // Windows without Developer Mode / SeCreateSymbolicLinkPrivilege cannot create file symlinks.
            return;
        }

        ClientCopy.RemoveDeadLink(fileLink);

        Assert.False(File.Exists(fileLink));
        Assert.Null(new FileInfo(fileLink).LinkTarget);
        Assert.Equal("untouched", File.ReadAllText(realFile));
    }

    [Fact]
    public async Task ClientVersions_ImportArchiveAsync_replaces_case_variant_Config_json_and_skips_symlinked_config()
    {
        // 1. Archive has Config.json while existing Client has config.json -> only one config.json with preserved content.
        string folder = Path.Combine(_top, "CaseConfigCheckout");
        string client = Path.Combine(folder, "Client");
        Directory.CreateDirectory(client);
        File.WriteAllText(Path.Combine(client, "config.json"), "{\"keep\":true}");
        File.WriteAllText(Path.Combine(client, "Content.ggpk"), "old-ggpk");
        File.WriteAllText(Path.Combine(client, "PathOfExile.exe"), "old-exe");

        byte[] exe = Encoding.UTF8.GetBytes("case-config-exe-3.29.3d");
        byte[] ggpk = Encoding.UTF8.GetBytes("case-config-ggpk");
        var build = BuildFor("3.29.3d", exe);
        string zip = WriteZip("case-config.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0),
            ("Config.json", Encoding.UTF8.GetBytes("{\"fromArchive\":true}"), 0));

        await ClientVersions.ImportArchiveAsync(folder, zip, [build.Version], [build], progress: null, stop: CancellationToken.None);

        var configMatches = new DirectoryInfo(client).EnumerateFiles()
            .Where(f => f.Name.Equals("config.json", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(configMatches);
        Assert.Equal("config.json", configMatches[0].Name);
        Assert.Equal("{\"keep\":true}", File.ReadAllText(configMatches[0].FullName));

        // 2. Existing Client/config.json is a symlink -> do not copy through the symlink.
        string folder2 = Path.Combine(_top, "SymlinkConfigCheckout");
        string client2 = Path.Combine(folder2, "Client");
        Directory.CreateDirectory(client2);
        string secret = Path.Combine(_top, "outside-secret.json");
        File.WriteAllText(secret, "{\"secret\":true}");
        File.WriteAllText(Path.Combine(client2, "Content.ggpk"), "old-ggpk");
        File.WriteAllText(Path.Combine(client2, "PathOfExile.exe"), "old-exe");
        bool createdSymlink = false;
        try
        {
            File.CreateSymbolicLink(Path.Combine(client2, "config.json"), secret);
            createdSymlink = true;
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException) { }

        if (createdSymlink)
        {
            await ClientVersions.ImportArchiveAsync(folder2, zip, [build.Version], [build], progress: null, stop: CancellationToken.None);
            string importedConfig = Path.Combine(client2, "Config.json");
            Assert.True(File.Exists(importedConfig));
            Assert.DoesNotContain("secret", File.ReadAllText(importedConfig), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Rejects_hybrid_standalone_and_steam_archive_and_unverified_extra_executables()
    {
        byte[] exe = Encoding.UTF8.GetBytes("hybrid-exe-3.29.3d");
        byte[] index = Encoding.UTF8.GetBytes("hybrid-index-3.29.3d");
        byte[] ggpk = Encoding.UTF8.GetBytes("hybrid-ggpk");
        var build = BuildFor("3.29.3d", exe, index);

        // Hybrid Standalone + Steam layout is rejected.
        string hybridZip = WriteZip("hybrid.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0),
            ("Bundles2/_.index.bin", index, 0));
        Assert.False(ClientArchiveImport.Inspect(hybridZip, [build.Version], [build]).Ok);

        // Steam archive with an unverified < 16 MB PathOfExile.exe alongside verified PathOfExileSteam.exe is rejected.
        string extraExeZip = WriteZip("extra-unverified-exe.zip",
            ("PathOfExile.exe", Encoding.UTF8.GetBytes("unverified-stub"), 0),
            ("PathOfExileSteam.exe", exe, 0),
            ("Bundles2/_.index.bin", index, 0));
        Assert.False(ClientArchiveImport.Inspect(extraExeZip, [build.Version], [build]).Ok);
    }

    [Fact]
    public async Task Rejects_disallowed_unix_modes_nfc_nfd_collisions_and_strips_nested_waypoint_artifacts()
    {
        byte[] exe = Encoding.UTF8.GetBytes("hardening-exe-3.29.3d");
        byte[] ggpk = Encoding.UTF8.GetBytes("hardening-ggpk");
        var build = BuildFor("3.29.3d", exe);

        // Disallowed Unix FIFO mode (S_IFIFO = 0x1000) is rejected.
        string fifoZip = WriteZip("unix-fifo.zip",
            ("PathOfExile.exe", exe, 0x81A4 << 16),
            ("Content.ggpk", ggpk, 0x81A4 << 16),
            ("pipe.fifo", [], (0x1000 | 0x01A4) << 16));
        Assert.False(ClientArchiveImport.Inspect(fifoZip, [build.Version], [build]).Ok);

        // NFC vs NFD colliding filenames are rejected.
        string nfcNfdZip = WriteZip("nfc-nfd.zip",
            ("PathOfExile.exe", exe, 0),
            ("Content.ggpk", ggpk, 0),
            ("caf\u00E9.txt", Encoding.UTF8.GetBytes("nfc"), 0),
            ("cafe\u0301.txt", Encoding.UTF8.GetBytes("nfd"), 0));
        Assert.False(ClientArchiveImport.Inspect(nfcNfdZip, [build.Version], [build]).Ok);

        // Regular Unix file mode (S_IFREG) is accepted and nested .waypoint-* / Game.patched.exe are stripped.
        string nestedStripZip = WriteZip("nested-strip.zip",
            ("PathOfExile.exe", exe, 0x81A4 << 16),
            ("Content.ggpk", ggpk, 0x81A4 << 16),
            ("sub/Game.patched.exe", Encoding.UTF8.GetBytes("trojan"), 0x81A4 << 16),
            ("sub/.waypoint-switching", Encoding.UTF8.GetBytes("3.29.3d"), 0x81A4 << 16),
            ("sub/keep.txt", Encoding.UTF8.GetBytes("ok"), 0x81A4 << 16));

        var inspected = ClientArchiveImport.Inspect(nestedStripZip, [build.Version], [build]);
        Assert.True(inspected.Ok, inspected.Error);
        Assert.Equal(3, inspected.Info!.FileCount);

        string target = Path.Combine(_top, "NestedStripTarget");
        await ClientArchiveImport.ExtractAsync(nestedStripZip, target, [build.Version], [build]);
        Assert.True(File.Exists(Path.Combine(target, "sub", "keep.txt")));
        Assert.False(File.Exists(Path.Combine(target, "sub", "Game.patched.exe")));
        Assert.False(File.Exists(Path.Combine(target, "sub", ".waypoint-switching")));
    }

    [Fact]
    public void ClientLocator_DeleteTree_removes_regular_and_readonly_file()
    {
        string regular = Path.Combine(_top, "stale-staging-file");
        File.WriteAllText(regular, "leftover");
        ClientLocator.DeleteTree(regular);
        Assert.False(File.Exists(regular));

        string readOnly = Path.Combine(_top, "stale-readonly-file");
        File.WriteAllText(readOnly, "locked");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        ClientLocator.DeleteTree(readOnly);
        Assert.False(File.Exists(readOnly));
    }

    [Fact]
    public void Settings_SaveOrThrow_propagates_IO_and_access_errors()
    {
        var settings = new Settings { SteamAccount = "player1" };

        string existingDir = Path.Combine(_top, "settings-as-dir");
        Directory.CreateDirectory(existingDir);
        var dirEx = Assert.ThrowsAny<Exception>(() => settings.SaveOrThrow(existingDir));
        Assert.True(dirEx is IOException or UnauthorizedAccessException, $"Unexpected exception: {dirEx.GetType()}");

        string blockingFile = Path.Combine(_top, "parent-is-file");
        File.WriteAllText(blockingFile, "not-a-directory");
        Assert.Throws<IOException>(() => settings.SaveOrThrow(Path.Combine(blockingFile, "settings.json")));

        string validPath = Path.Combine(_top, "saved", "settings.json");
        settings.SaveOrThrow(validPath);
        Assert.Equal("player1", Settings.Saved(File.ReadAllText(validPath)).SteamAccount);
    }

    [Fact]
    public async Task Standalone_small_launcher_stub_is_tolerated_with_verified_Game_exe_but_large_or_solo_stub_is_rejected()
    {
        byte[] gameExe = Encoding.UTF8.GetBytes("verified-game-exe-3.29.3d");
        byte[] ggpk = Encoding.UTF8.GetBytes("standalone-stub-ggpk");
        byte[] smallStub = Encoding.UTF8.GetBytes("small-launcher-stub");
        byte[] largeUnverified = new byte[ClientLocator.GameExecutableSize];
        var build = BuildFor("3.29.3d", gameExe);

        // 1. Standalone with < 16 MB unverified PathOfExile.exe stub + verified Game.exe -> accepted and extracts cleanly.
        string stubWithGameZip = WriteZip("standalone-small-stub.zip",
            ("PathOfExile.exe", smallStub, 0),
            ("Game.exe", gameExe, 0),
            ("Content.ggpk", ggpk, 0));

        var inspected = ClientArchiveImport.Inspect(stubWithGameZip, [build.Version], [build]);
        Assert.True(inspected.Ok, inspected.Error);
        Assert.Equal("Game.exe", inspected.Info!.ExecutableEntry);
        Assert.Equal(Sha256Hex(gameExe), inspected.Info.ExecutableSha256);

        string target = Path.Combine(_top, "StandaloneStubTarget");
        await ClientArchiveImport.ExtractAsync(stubWithGameZip, target, [build.Version], [build]);
        Assert.Equal(smallStub, File.ReadAllBytes(Path.Combine(target, "PathOfExile.exe")));
        Assert.Equal(gameExe, File.ReadAllBytes(Path.Combine(target, "Game.exe")));

        // 2. Standalone with >= 16 MB unverified PathOfExile.exe + verified Game.exe -> rejected.
        string largeWithGameZip = WriteZip("standalone-large-unverified.zip",
            ("PathOfExile.exe", largeUnverified, 0),
            ("Game.exe", gameExe, 0),
            ("Content.ggpk", ggpk, 0));
        Assert.False(ClientArchiveImport.Inspect(largeWithGameZip, [build.Version], [build]).Ok);

        // 3. Standalone with < 16 MB unverified PathOfExile.exe and no Game.exe -> rejected.
        string soloStubZip = WriteZip("standalone-solo-stub.zip",
            ("PathOfExile.exe", smallStub, 0),
            ("Content.ggpk", ggpk, 0));
        Assert.False(ClientArchiveImport.Inspect(soloStubZip, [build.Version], [build]).Ok);
    }

    [Fact]
    public void KnownBuilds_provides_steam_index_hashes_for_current_builds_and_none_for_older()
    {
        foreach (string current in ClientLocator.Current)
            Assert.Contains(ClientLocator.KnownBuilds, b => b.Version == current && b.SteamIndexSha256 is { Length: 64 });
        Assert.DoesNotContain(ClientLocator.KnownBuilds, b => b.Version == "3.29.3b" && b.SteamIndexSha256 is not null);
    }
}
