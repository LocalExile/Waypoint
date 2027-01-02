using System.ComponentModel;
using System.Text.RegularExpressions;

namespace Launcher.Core;

/// <summary>
/// Process execution abstraction used by <see cref="DependencyInstaller"/> so unit tests can mock winget.
/// </summary>
public interface IDependencyProcessRunner
{
    Task<int> RunAsync(
        string file,
        IReadOnlyList<string> arguments,
        Action<string> output,
        CancellationToken ct);

    Task<(int Code, string Output)?> AskAsync(string file, params string[] arguments);
}

sealed class ToolProcessRunner : IDependencyProcessRunner
{
    public static readonly ToolProcessRunner Instance = new();

    public Task<int> RunAsync(
        string file,
        IReadOnlyList<string> arguments,
        Action<string> output,
        CancellationToken ct) =>
        ToolProcess.RunAsync(file, arguments, null, output, ct);

    public async Task<(int Code, string Output)?> AskAsync(string file, params string[] arguments)
    {
        var lines = new List<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            int code = await ToolProcess.RunAsync(
                file, arguments, null, line => { lock (lines) lines.Add(line); }, timeout.Token);
            return (code, string.Join("\n", lines));
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            return null;
        }
    }
}

/// <summary>Metadata for a prerequisite tool Waypoint can install or link to.</summary>
/// <param name="Key">Short stable key (<c>dotnet</c>, <c>git</c>, <c>python</c>, <c>node</c>).</param>
/// <param name="DisplayName">Name matching <see cref="Prerequisite.Name"/> and <see cref="Requirement.Name"/>.</param>
/// <param name="WingetId">Exact winget package ID.</param>
/// <param name="ScopeUser">
/// True when <c>--scope user</c> is supported; false for system-wide installers such as the .NET SDK.
/// </param>
/// <param name="WindowsDownloadUrl">Official Windows download page fallback.</param>
/// <param name="LinuxDownloadUrl">Official Linux download page fallback.</param>
/// <param name="LinuxCommand">Copyable distro package-manager command for Linux (Debian/Ubuntu default).</param>
public sealed record DependencyPackage(
    string Key,
    string DisplayName,
    string WingetId,
    bool ScopeUser,
    string WindowsDownloadUrl,
    string LinuxDownloadUrl,
    string LinuxCommand);

public enum DependencyInstallOutcome
{
    Installed,
    AlreadyInstalled,
    Cancelled,
    WingetMissing,
    NetworkError,
    UnknownTool,
    Failed,
}

public sealed record DependencyInstallResult(
    DependencyInstallOutcome Outcome,
    int ExitCode,
    string Message,
    string? DownloadUrl)
{
    public bool Succeeded => Outcome is DependencyInstallOutcome.Installed or DependencyInstallOutcome.AlreadyInstalled;
}

/// <summary>
/// Installs missing development prerequisites via <c>winget</c> on Windows when explicitly triggered by the user.
/// Never called during startup or read-only inspection (see <c>docs/runtime-contract.md</c>).
/// </summary>
public sealed class DependencyInstaller
{
    public const int ExitOk = 0;
    public const int ExitNoApplicableInstaller = unchecked((int)0x8A150010);
    public const int ExitAlreadyInstalledNoUpdate = unchecked((int)0x8A15002B);
    public const int ExitAlreadyInstalled = unchecked((int)0x8A150061);
    public const int ExitUserCancelled = unchecked((int)0x800704C7);
    public const int ExitNetworkNoInternet = unchecked((int)0x80072EE7);
    public const int ExitNetworkConnectionFailed = unchecked((int)0x80072EFD);
    public const int ExitNetworkTlsError = unchecked((int)0x80072F8F);
    public const int ExitNetworkTimeout = unchecked((int)0x80072EE2);
    public const int ExitWingetDownloadError = unchecked((int)0x8A150044);
    public const int ExitWingetSourceFailed = unchecked((int)0x8A150056);

    static readonly Regex AnsiEscapeRegex = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);

    public static readonly IReadOnlyList<DependencyPackage> Catalog =
    [
        new(
            Key: "dotnet",
            DisplayName: ".NET 10 SDK",
            WingetId: "Microsoft.DotNet.SDK.10",
            ScopeUser: false,
            WindowsDownloadUrl: "https://dotnet.microsoft.com/en-us/download/dotnet/10.0",
            LinuxDownloadUrl: "https://dotnet.microsoft.com/en-us/download/dotnet/10.0",
            LinuxCommand: "sudo apt install dotnet-sdk-10.0"),
        new(
            Key: "git",
            DisplayName: "Git",
            WingetId: "Git.Git",
            ScopeUser: true,
            WindowsDownloadUrl: "https://git-scm.com/downloads/win",
            LinuxDownloadUrl: "https://git-scm.com/downloads/linux",
            LinuxCommand: "sudo apt install git"),
        new(
            Key: "python",
            DisplayName: "Python",
            WingetId: "Python.Python.3.12",
            ScopeUser: true,
            WindowsDownloadUrl: "https://www.python.org/downloads/windows/",
            LinuxDownloadUrl: "https://www.python.org/downloads/",
            LinuxCommand: "sudo apt install python3"),
        new(
            Key: "node",
            DisplayName: "Node.js",
            WingetId: "OpenJS.NodeJS.LTS",
            ScopeUser: true,
            WindowsDownloadUrl: "https://nodejs.org/en/download",
            LinuxDownloadUrl: "https://nodejs.org/en/download",
            LinuxCommand: "sudo apt install nodejs npm"),
    ];

    static readonly DependencyInstaller Default = new();

    readonly IDependencyProcessRunner _runner;
    readonly Func<bool> _isWindows;
    readonly Func<Task> _refreshTools;
    readonly SemaphoreSlim _cacheLock = new(1, 1);
    bool? _wingetAvailable;

    public DependencyInstaller(
        IDependencyProcessRunner? runner = null,
        Func<bool>? isWindows = null,
        Func<Task>? refreshTools = null)
    {
        _runner = runner ?? ToolProcessRunner.Instance;
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
        _refreshTools = refreshTools ?? Prerequisites.RefreshToolsAsync;
    }

    public static DependencyPackage? Find(string toolKey)
    {
        if (string.IsNullOrWhiteSpace(toolKey)) return null;
        string normalized = toolKey.Trim();
        return Catalog.FirstOrDefault(p =>
            p.Key.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
            p.DisplayName.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
            p.WingetId.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    public static string? DownloadUrl(string toolKey, bool? windows = null)
    {
        bool isWindows = windows ?? OperatingSystem.IsWindows();
        if (Find(toolKey) is { } package)
            return isWindows ? package.WindowsDownloadUrl : package.LinuxDownloadUrl;
        return toolKey.Trim().ToLowerInvariant() switch
        {
            "powershell 7" => "https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-linux",
            "umu-launcher" => "https://github.com/Open-Wine-Components/umu-launcher",
            _ => null,
        };
    }

    public static string? LinuxInstallCommand(string toolKey) => Find(toolKey)?.LinuxCommand;

    public static string[] BuildWingetArguments(DependencyPackage package) =>
        BuildWingetArguments(package, package.ScopeUser);

    public static string[] BuildWingetArguments(DependencyPackage package, bool includeScopeUser)
    {
        List<string> args =
        [
            "install",
            "--id", package.WingetId,
            "-e",
            "--source", "winget",
            "--accept-package-agreements",
            "--accept-source-agreements",
        ];
        if (includeScopeUser)
        {
            args.Add("--scope");
            args.Add("user");
        }
        return [.. args];
    }

    /// <summary>Strips ANSI CSI sequences, handles CR progress updates, and skips bare spinner frames.</summary>
    public static string? CleanOutputLine(string? line)
    {
        if (string.IsNullOrEmpty(line)) return null;
        string[] parts = line.Split('\r', StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            string cleaned = AnsiEscapeRegex.Replace(parts[i], "").Trim();
            if (cleaned.Length == 0) continue;
            if (cleaned.Length == 1 && cleaned[0] is '-' or '\\' or '|' or '/') continue;
            return cleaned;
        }
        return null;
    }

    public static Task<bool> IsWingetAvailableAsync(CancellationToken ct = default) =>
        Default.CheckWingetAvailableAsync(ct);

    public static Task<DependencyInstallResult> InstallAsync(
        string toolKey,
        Action<string>? onOutput,
        CancellationToken ct) =>
        Default.RunInstallAsync(toolKey, onOutput, ct);

    public async Task<bool> CheckWingetAvailableAsync(CancellationToken ct = default)
    {
        if (!_isWindows()) return false;
        await _cacheLock.WaitAsync(ct);
        try
        {
            if (_wingetAvailable is { } cached) return cached;
            ct.ThrowIfCancellationRequested();
            try
            {
                var answer = await _runner.AskAsync("winget", "--version");
                if (answer is { Code: 0 })
                {
                    _wingetAvailable = true;
                    return true;
                }
                return false;
            }
            catch (Win32Exception)
            {
                _wingetAvailable = false;
                return false;
            }
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<DependencyInstallResult> RunInstallAsync(
        string toolKey,
        Action<string>? onOutput,
        CancellationToken ct)
    {
        var package = Find(toolKey);
        if (package is null)
        {
            return new(
                DependencyInstallOutcome.UnknownTool,
                -1,
                L.Text("Unknown tool: {0}.", toolKey),
                DownloadUrl(toolKey, _isWindows()));
        }

        string url = _isWindows() ? package.WindowsDownloadUrl : package.LinuxDownloadUrl;
        int exitCode;
        try
        {
            if (!_isWindows() || !await CheckWingetAvailableAsync(ct))
            {
                return new(
                    DependencyInstallOutcome.WingetMissing,
                    -1,
                    L.Text(
                        "winget is not available on this PC. Open the download page to install {0}.",
                        package.DisplayName),
                    url);
            }

            string[] args = BuildWingetArguments(package);
            exitCode = await _runner.RunAsync("winget", args, line => onOutput?.Invoke(line), ct);
            if (package.ScopeUser && exitCode == ExitNoApplicableInstaller)
            {
                string[] fallbackArgs = BuildWingetArguments(package, includeScopeUser: false);
                exitCode = await _runner.RunAsync("winget", fallbackArgs, line => onOutput?.Invoke(line), ct);
            }
        }
        catch (OperationCanceledException)
        {
            return new(
                DependencyInstallOutcome.Cancelled,
                ExitUserCancelled,
                L.Text("Installation of {0} was cancelled.", package.DisplayName),
                url);
        }
        catch (Win32Exception)
        {
            return new(
                DependencyInstallOutcome.WingetMissing,
                -1,
                L.Text(
                    "winget is not available on this PC. Open the download page to install {0}.",
                    package.DisplayName),
                url);
        }

        var mapped = MapExitCode(package, exitCode, url);
        if (mapped.Succeeded)
            await _refreshTools();
        return mapped;
    }

    public static DependencyInstallResult MapExitCode(
        DependencyPackage package,
        int exitCode,
        string? downloadUrl) => exitCode switch
    {
        ExitOk => new(
            DependencyInstallOutcome.Installed,
            exitCode,
            L.Text("{0} was installed.", package.DisplayName),
            downloadUrl),
        ExitAlreadyInstalledNoUpdate or ExitAlreadyInstalled => new(
            DependencyInstallOutcome.AlreadyInstalled,
            exitCode,
            L.Text("{0} is already installed.", package.DisplayName),
            downloadUrl),
        ExitUserCancelled => new(
            DependencyInstallOutcome.Cancelled,
            exitCode,
            L.Text("Installation of {0} was cancelled.", package.DisplayName),
            downloadUrl),
        ExitNoApplicableInstaller => new(
            DependencyInstallOutcome.Failed,
            exitCode,
            L.Text(
                "No applicable winget installer was found for {0} (exit 0x{1:X8}). " +
                "Open the download page to install it manually.",
                package.DisplayName,
                unchecked((uint)exitCode)),
            downloadUrl),
        ExitNetworkNoInternet or ExitNetworkConnectionFailed or ExitNetworkTlsError or ExitNetworkTimeout
            or ExitWingetDownloadError or ExitWingetSourceFailed => new(
            DependencyInstallOutcome.NetworkError,
            exitCode,
            L.Text(
                "Could not download {0} (error 0x{1:X8}). Check your connection or use the download page.",
                package.DisplayName,
                unchecked((uint)exitCode)),
            downloadUrl),
        _ => new(
            DependencyInstallOutcome.Failed,
            exitCode,
            L.Text(
                "Installing {0} failed (exit 0x{1:X8}). Open the download page to install it manually.",
                package.DisplayName,
                unchecked((uint)exitCode)),
            downloadUrl),
    };
}
