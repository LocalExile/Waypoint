using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Launcher.Core;

/// <summary>
/// DepotDownloader (github.com/SteamRE/DepotDownloader, GPL-2.0), the one outside program the Steam download needs. A
/// released Waypoint.exe (and the Linux AppImage) carries its official release for that system, unchanged (<see cref="Bundled"/>; tools/Get-DepotDownloader.ps1
/// fetches it when Waypoint is built, and THIRD-PARTY-NOTICES.md has its licence and where its source is), so a user's
/// Waypoint downloads no tool. The first time it is needed it is unpacked under Waypoint's own folder, held to the SHA-256
/// written here, and it runs as a program of its own. It is self-contained, so nothing else is installed, and neither
/// Steam nor SteamCMD has to be on the PC. Only a Waypoint built without the zip (from source) fetches that same release.
/// </summary>
public static class DepotTool
{
    public const string Version = "3.4.0";
    public const string Page = "https://github.com/SteamRE/DepotDownloader";
    const string Downloads = "https://github.com/SteamRE/DepotDownloader/releases/download/DepotDownloader_3.4.0/";

    /// <summary>The project's own release for one system: where it is, its SHA-256, its size (for the progress before the
    /// server says) and the program in it.</summary>
    public sealed record Release(string Url, string Sha256, long Bytes, string Program);

    /// <summary>The release for Windows x64, which Waypoint.exe carries, or for Linux x64, which the AppImage carries.</summary>
    public static Release For(bool linux) => linux
        ? new(Downloads + "DepotDownloader-linux-x64.zip", "a999dec66b4850fc961bd50366696d23c2d0fad7b18790e6a5647b2f19097a53", 33_442_357, "DepotDownloader")
        : new(Downloads + "DepotDownloader-windows-x64.zip", "41c9e9f0df54b3ad02e67a11726756e5c73283bd7c2e1b04acfa5ae4c2ed3767", 33_474_005, "DepotDownloader.exe");

    /// <summary>The release for the system Waypoint runs on.</summary>
    public static Release Current => For(OperatingSystem.IsLinux());

    /// <summary>Only the builds that were fetched, hashed and run: Windows and Linux, on x64.</summary>
    public static bool Supported => (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && RuntimeInformation.OSArchitecture == Architecture.X64;

    /// <summary>The release's zip as Waypoint.exe carries it; null from a build made without it. Set by the app.</summary>
    public static Func<Stream?>? Bundled { get; set; }

    public static bool IsBundled
    {
        get
        {
            using var zip = Bundled?.Invoke();
            return zip is not null;
        }
    }

    /// <summary>One folder whatever the version: the tool keeps its remembered Steam sign-in by where it runs from, so a
    /// newer version in the same place still has it. <see cref="VersionFile"/> says which version is unpacked there.</summary>
    public static string Folder(string home) => Path.Combine(home, "tools", "DepotDownloader");
    public static string Executable(string home) => Path.Combine(Folder(home), Current.Program);
    const string VersionFile = "waypoint-version.txt";

    public static bool Installed(string home)
    {
        try { return File.Exists(Executable(home)) && File.ReadAllText(Path.Combine(Folder(home), VersionFile)).Trim() == Version; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Unpacks the release Waypoint.exe carries, or from a build without it fetches that release with
    /// <paramref name="http"/>; throws <see cref="IOException"/> for a file that is not the one pinned. A folder is used
    /// only once it is whole: it is unpacked beside its place and renamed into it.</summary>
    public static async Task InstallAsync(string home, Func<HttpClient> http, Action<long, long>? progress, CancellationToken stop)
    {
        if (!Supported) throw new IOException(L.Text("The Steam download works on 64-bit Windows and Linux only."));
        var release = Current;
        if (Installed(home)) return;
        string folder = Folder(home), staging = folder + ".download", zip = Path.Combine(staging, "DepotDownloader.zip");
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        try
        {
            await using (var carried = Bundled?.Invoke())
            {
                if (carried is not null)
                {
                    await using var to = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None);
                    await carried.CopyToAsync(to, stop);
                }
                else
                {
                    using var client = http();
                    using var response = await GitHubDownload.GetAsync(client, release.Url, stop);
                    response.EnsureSuccessStatusCode();
                    long total = response.Content.Headers.ContentLength ?? release.Bytes, done = 0;
                    await using var from = await response.Content.ReadAsStreamAsync(stop);
                    await using var to = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None);
                    byte[] buffer = new byte[1 << 16];
                    int read;
                    while ((read = await from.ReadAsync(buffer, stop)) > 0)
                    {
                        await to.WriteAsync(buffer.AsMemory(0, read), stop);
                        progress?.Invoke(done += read, total);
                    }
                }
            }
            string hash;
            await using (var file = File.OpenRead(zip)) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, stop));
            if (hash != release.Sha256)
                throw new IOException(L.Text("This DepotDownloader is not the release Waypoint expects, so it was not used."));
            string unpacked = Path.Combine(staging, "tool");
            Directory.CreateDirectory(unpacked);
            using (var archive = ZipFile.OpenRead(zip))
                foreach (var entry in archive.Entries)
                {
                    // Its files are at the zip's root; nothing with a folder in its name is wanted.
                    if (entry.Name.Length == 0 || entry.FullName != entry.Name) continue;
                    entry.ExtractToFile(Path.Combine(unpacked, entry.Name), overwrite: true);
                }
            string program = Path.Combine(unpacked, release.Program);
            if (!File.Exists(program)) throw new IOException(L.Text("This DepotDownloader is not the release Waypoint expects, so it was not used."));
            // A zip keeps no Unix mode: the program is made runnable by its user, and by no one else's hand.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(Path.Combine(unpacked, VersionFile), Version, stop);
            Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            Directory.Move(unpacked, folder);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}

public enum SteamLineKind
{
    /// <summary>Nothing Waypoint acts on.</summary>
    Other,
    /// <summary>A file of the depot is whole: how far the depot is, and the file.</summary>
    Progress,
    /// <summary>An already-downloaded file is being verified on resume (or pre-allocated).</summary>
    Validating,
    /// <summary>A new sign-in code follows, row by row.</summary>
    CodeStart,
    /// <summary>One row of the sign-in code.</summary>
    CodeRow,
    /// <summary>The sign-in was approved; the tool names the account it now remembers.</summary>
    SignedIn,
    /// <summary>The account has no Path of Exile, or no account was used.</summary>
    NotAvailable,
    /// <summary>The remembered sign-in is no longer taken, or there is none: sign in again.</summary>
    SignInNeeded,
}

/// <param name="Cells">A row of the sign-in code: true for a dark square.</param>
public readonly record struct SteamLine(SteamLineKind Kind, double Percent = 0, string? File = null, string? Account = null, bool[]? Cells = null);

public enum SteamOutcome
{
    Done,
    /// <summary>Its user stopped it: what was fetched stays, and the next run goes on from it.</summary>
    Stopped,
    /// <summary>No sign-in the tool remembers is taken by Steam.</summary>
    SignInNeeded,
    /// <summary>The Steam account has no Path of Exile in its library.</summary>
    NotAvailable,
    Failed,
}

public sealed record SteamResult(SteamOutcome Outcome, string? Message = null);

/// <param name="Depot">Which of the build's depots is being fetched, from 1.</param>
/// <param name="Percent">How far that depot is.</param>
/// <param name="Validating">True while DepotDownloader is verifying already-downloaded files on resume.</param>
public sealed record SteamProgress(int Depot, int Depots, double Percent, string File, bool Validating = false);

/// <summary>
/// A client build from Steam, through <see cref="DepotTool"/>: which build, and the app, depots and manifests that hold it,
/// are LocalExile's to say (<see cref="ListedBuild"/>, from <c>LocalExile.exe builds</c>).
/// <list type="bullet">
/// <item>Steam's anonymous account cannot fetch the game, so a sign-in is needed once. It is the tool's own QR sign-in:
/// Waypoint shows the code the tool prints and the user approves it in the Steam mobile app. Waypoint sees no password and
/// no token. The tool keeps the sign-in (in the user's isolated storage: Windows', or ~/.local/share on Linux) and reports the account's name, which is
/// all Waypoint keeps, to name that sign-in on later runs.</item>
/// <item>A fetch into a folder that already holds a build downloads only what differs, and removes files the new build no
/// longer has; one that was stopped goes on from what it has.</item>
/// </list>
/// </summary>
public static partial class SteamDownload
{
    /// <summary>Steam store page for Path of Exile (free-to-play; must be in the Steam library for DepotDownloader).</summary>
    public const string StoreUrl = "https://store.steampowered.com/app/238960/";
    public const string SteamStoreUri = "steam://store/238960";

    [GeneratedRegex(@"\A\s*(\d{1,3}\.\d{2})% (.+)\z")]
    private static partial Regex ProgressLine();

    [GeneratedRegex(@"login with -username (\S+) -remember-password")]
    private static partial Regex SignedInLine();

    [GeneratedRegex(@"Total bytes on disk\s*:\s*(\d+)")]
    private static partial Regex DiskBytes();

    /// <summary>What one line of the tool's output says.</summary>
    public static SteamLine Read(string line)
    {
        if (ProgressLine().Match(line) is { Success: true } progress
            && double.TryParse(progress.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double percent))
            return new(SteamLineKind.Progress, percent, progress.Groups[2].Value);
        if (line.StartsWith("Validating ", StringComparison.Ordinal))
            return new(SteamLineKind.Validating, File: line["Validating ".Length..].Trim());
        if (line.StartsWith("Pre-allocating ", StringComparison.Ordinal))
            return new(SteamLineKind.Validating, File: line["Pre-allocating ".Length..].Trim());
        if (line.Contains("sign in with this QR code", StringComparison.Ordinal)) return new(SteamLineKind.CodeStart);
        if (SignedInLine().Match(line) is { Success: true } signedIn) return new(SteamLineKind.SignedIn, Account: signedIn.Groups[1].Value);
        if (line.Contains("is not available from this account", StringComparison.Ordinal)) return new(SteamLineKind.NotAvailable);
        if (line.Contains("Access token was rejected", StringComparison.Ordinal) || line.Contains("Enter account password", StringComparison.Ordinal)
            || line.Contains("Unable to login to Steam3", StringComparison.Ordinal) || line.Contains("has stored credentials", StringComparison.Ordinal))
            return new(SteamLineKind.SignInNeeded);
        // A row of the code is two characters a square and nothing a word is made of.
        if (line.Length >= 42 && line.Length % 2 == 0 && !line.Any(char.IsAsciiLetterOrDigit))
        {
            bool[] cells = new bool[line.Length / 2];
            for (int i = 0; i < cells.Length; i++) cells[i] = line[i * 2] != ' ' || line[i * 2 + 1] != ' ';
            return new(SteamLineKind.CodeRow, Cells: cells);
        }
        return new(SteamLineKind.Other);
    }

    /// <summary>A line for a log: never a row of the sign-in code, and never the account's name.</summary>
    public static string? ForLog(string line, string? account)
    {
        var read = Read(line);
        if (read.Kind is SteamLineKind.CodeRow or SteamLineKind.Progress or SteamLineKind.Validating || line.Trim().Length == 0) return null;
        if (read.Account is { } named) line = line.Replace(named, "<account>");
        if (account is { Length: > 0 }) line = line.Replace(account, "<account>");
        return Regex.Replace(line, @"Logging '[^']*' into", "Logging '<account>' into");
    }

    static string[] Arguments(ListedBuild build, SteamDepot depot, string target) =>
        ["-app", build.SteamApp!, "-depot", depot.Depot, "-manifest", depot.Manifest, "-dir", target];

    /// <summary>The tool's QR sign-in. Each code it prints goes to <paramref name="code"/>, whole, and again when Steam
    /// changes it. The account's name once the user approved it in the Steam mobile app; null when it ended without one.
    /// Only the manifest of the build's smallest depot is fetched, into <paramref name="scratch"/>.</summary>
    public static async Task<string?> SignInAsync(string tool, ListedBuild build, string scratch, Action<bool[][]> code, Action<string> log, CancellationToken stop)
    {
        if (!build.FromSteam) return null;
        Directory.CreateDirectory(scratch);
        string? account = null;
        var rows = new List<bool[]>();
        void Line(string line)
        {
            var read = Read(line);
            if (ForLog(line, account) is { } text) log(text);
            switch (read.Kind)
            {
                case SteamLineKind.CodeStart: rows.Clear(); break;
                case SteamLineKind.CodeRow:
                    rows.Add(read.Cells!);
                    // A code is square: once it has as many rows as a row has squares it is whole.
                    if (rows.Count == read.Cells!.Length) code([.. rows]);
                    break;
                case SteamLineKind.SignedIn: account = read.Account; break;
            }
        }
        int exit = await ToolProcess.RunAsync(tool, [.. Arguments(build, build.Depots[^1], scratch), "-manifest-only", "-qr", "-remember-password"], scratch, Line, stop, input: "", utf8: true);
        return exit == 0 ? account : null;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_.@-]{2,64}\z")]
    private static partial Regex AccountName();

    /// <summary>Whether a text can be a Steam account's name: it goes on a command line, so nothing else is taken.</summary>
    public static bool IsAccountName(string? name) => name is not null && AccountName().IsMatch(name);

    /// <summary>
    /// The tool's own sign-in with a password, for someone without the Steam mobile app: in a console window of the tool's
    /// own, where it asks for the password (not shown as it is typed) and then for the Steam Guard code. Waypoint is given
    /// the account's name and nothing else: it reads nothing from that window. True when the tool signed in and now
    /// remembers the account. The window stays open after a failure, so that its reason can be read.
    /// </summary>
    public static async Task<bool> PasswordSignInAsync(string tool, ListedBuild build, string account, CancellationToken stop)
    {
        if (!build.FromSteam || !IsAccountName(account) || !OperatingSystem.IsWindows()) return false;
        var depot = build.Depots[^1];
        // Everything on this line is a number LocalExile listed, the checked account name, or a name written here: the
        // tool is named from the working directory, so that no path has to be quoted for cmd. (With the dot: a PC can
        // be set not to look for programs in the current folder.)
        string line = $".\\{Path.GetFileName(tool)} -app {build.SteamApp} -depot {depot.Depot} -manifest {depot.Manifest} -manifest-only"
            + $" -username {account} -remember-password -dir signin && exit /b 0 || (pause & exit /b 1)";
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            WorkingDirectory = Path.GetDirectoryName(tool)!, UseShellExecute = false, CreateNoWindow = false,
            Arguments = $"/d /s /c \"title Steam sign-in & {line}\"",
        };
        using var process = System.Diagnostics.Process.Start(start);
        if (process is null) return false;
        try
        {
            await process.WaitForExitAsync(stop);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return false;
        }
    }

    /// <summary>How much room the build takes on disk, from its manifests (a few seconds, nothing else is fetched); null
    /// when it cannot be told, with why in <paramref name="result"/>.</summary>
    public static async Task<(long? Bytes, SteamResult Result)> SizeAsync(string tool, ListedBuild build, string account, string scratch, Action<string> log, CancellationToken stop)
    {
        Directory.CreateDirectory(scratch);
        long bytes = 0;
        foreach (var depot in build.Depots)
        {
            var result = await RunAsync(tool, [.. Arguments(build, depot, scratch), "-manifest-only", "-username", account, "-remember-password"], scratch, account, null, log, stop);
            if (result.Outcome != SteamOutcome.Done) return (null, result);
            string listing = Path.Combine(scratch, $"manifest_{depot.Depot}_{depot.Manifest}.txt");
            if (!File.Exists(listing) || DiskBytes().Match(await File.ReadAllTextAsync(listing, stop)) is not { Success: true } size) return (null, new(SteamOutcome.Failed));
            bytes += long.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        return (bytes, new(SteamOutcome.Done));
    }

    /// <summary>Fetches the build into <paramref name="target"/>, depot after depot: a folder that holds another build of
    /// the game from Steam is brought to this one, and a stopped fetch is gone on with.</summary>
    public static async Task<SteamResult> FetchAsync(string tool, ListedBuild build, string account, string target, Action<SteamProgress>? progress, Action<string> log, CancellationToken stop)
    {
        if (!build.FromSteam) return new(SteamOutcome.Failed, L.Text("LocalExile names no Steam download for this version."));
        Directory.CreateDirectory(target);
        for (int i = 0; i < build.Depots.Count; i++)
        {
            int depot = i + 1;
            var result = await RunAsync(tool, [.. Arguments(build, build.Depots[i], target), "-username", account, "-remember-password"], target, account,
                progress is null ? null : (percent, file) => progress(new(depot, build.Depots.Count, Math.Max(0, percent), file, Validating: percent < 0)), log, stop);
            if (result.Outcome != SteamOutcome.Done) return result;
        }
        return new(SteamOutcome.Done);
    }

    static async Task<SteamResult> RunAsync(string tool, string[] arguments, string directory, string account, Action<double, string>? progress, Action<string> log, CancellationToken stop)
    {
        bool notAvailable = false, signIn = false;
        string? last = null;
        long lastReport = 0;
        void Line(string line)
        {
            var read = Read(line);
            if (ForLog(line, account) is { } text)
            {
                log(text);
                last = text;
            }
            switch (read.Kind)
            {
                case SteamLineKind.Progress:
                {
                    long now = Environment.TickCount64;
                    if (read.Percent >= 100 || now - lastReport >= 100)
                    {
                        lastReport = now;
                        progress?.Invoke(read.Percent, Path.GetFileName(read.File!));
                    }
                    break;
                }
                case SteamLineKind.Validating:
                {
                    long now = Environment.TickCount64;
                    if (now - lastReport >= 150)
                    {
                        lastReport = now;
                        progress?.Invoke(-1, Path.GetFileName(read.File ?? ""));
                    }
                    break;
                }
                case SteamLineKind.NotAvailable: notAvailable = true; break;
                case SteamLineKind.SignInNeeded: signIn = true; break;
            }
        }
        try
        {
            int exit = await ToolProcess.RunAsync(tool, arguments, directory, Line, stop, input: "", utf8: true);
            if (exit == 0) return new(SteamOutcome.Done);
        }
        catch (OperationCanceledException) { return new(SteamOutcome.Stopped); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { return new(SteamOutcome.Failed, e.Message); }
        return signIn ? new(SteamOutcome.SignInNeeded) : notAvailable ? new(SteamOutcome.NotAvailable) : new(SteamOutcome.Failed, last);
    }

    /// <summary>What an outcome that is not Done means, for its user.</summary>
    public static string Explain(SteamResult result) => result.Outcome switch
    {
        SteamOutcome.NotAvailable => L.Text("Path of Exile (AppID 238960) is not available on this Steam account. It may not be in your Steam library yet, or it may be region-locked in your account's Steam store region (CN, HK, KR, MO, TW, VN). Add it to your library if available, switch to another eligible Steam account, or import a local client folder or .zip archive."),
        SteamOutcome.SignInNeeded => L.Text("Steam asks for the sign-in again."),
        SteamOutcome.Stopped => L.Text("Stopped. What was downloaded is kept, and the next try goes on from it."),
        _ => result.Message is { Length: > 0 } message ? L.Text("The Steam download did not finish: {0}", message) : L.Text("The Steam download did not finish."),
    };
}
