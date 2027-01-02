using System.ComponentModel;
using System.Diagnostics;
using Launcher.Core;
using Xunit;

namespace Waypoint.Tests;

public sealed class DependencyInstallerTests
{
    sealed class FakeRunner : IDependencyProcessRunner
    {
        public Func<string, string[], Task<(int Code, string Output)?>> OnAsk { get; set; } =
            (_, _) => Task.FromResult<(int, string)?>(null);

        public Func<string, IReadOnlyList<string>, Action<string>, CancellationToken, Task<int>> OnRun { get; set; } =
            (_, _, _, _) => Task.FromResult(0);

        public int AskCalls { get; private set; }
        public int RunCalls { get; private set; }
        public List<(string File, string[] Args)> RecordedRuns { get; } = [];

        public Task<(int Code, string Output)?> AskAsync(string file, params string[] arguments)
        {
            AskCalls++;
            return OnAsk(file, arguments);
        }

        public Task<int> RunAsync(
            string file,
            IReadOnlyList<string> arguments,
            Action<string> output,
            CancellationToken ct)
        {
            RunCalls++;
            RecordedRuns.Add((file, [.. arguments]));
            return OnRun(file, arguments, output, ct);
        }
    }

    [Fact]
    public void Catalog_ContainsAllFourToolsWithExpectedIdsAndScopes()
    {
        Assert.Equal(4, DependencyInstaller.Catalog.Count);

        var dotnet = DependencyInstaller.Find(".NET 10 SDK");
        Assert.NotNull(dotnet);
        Assert.Equal("Microsoft.DotNet.SDK.10", dotnet.WingetId);
        Assert.False(dotnet.ScopeUser);

        var git = DependencyInstaller.Find("Git");
        Assert.NotNull(git);
        Assert.Equal("Git.Git", git.WingetId);
        Assert.True(git.ScopeUser);

        var python = DependencyInstaller.Find("Python");
        Assert.NotNull(python);
        Assert.Equal("Python.Python.3.12", python.WingetId);
        Assert.True(python.ScopeUser);

        var node = DependencyInstaller.Find("Node.js");
        Assert.NotNull(node);
        Assert.Equal("OpenJS.NodeJS.LTS", node.WingetId);
        Assert.True(node.ScopeUser);
    }

    [Theory]
    [InlineData("dotnet", "Microsoft.DotNet.SDK.10", false)]
    [InlineData(".NET 10 SDK", "Microsoft.DotNet.SDK.10", false)]
    [InlineData("MICROSOFT.DOTNET.SDK.10", "Microsoft.DotNet.SDK.10", false)]
    [InlineData("git", "Git.Git", true)]
    [InlineData("python", "Python.Python.3.12", true)]
    [InlineData("node", "OpenJS.NodeJS.LTS", true)]
    public void BuildWingetArguments_MatchesExpectedContract(string key, string expectedId, bool expectUserScope)
    {
        var package = DependencyInstaller.Find(key);
        Assert.NotNull(package);

        string[] args = DependencyInstaller.BuildWingetArguments(package);
        string[] expectedBase =
        [
            "install",
            "--id", expectedId,
            "-e",
            "--source", "winget",
            "--accept-package-agreements",
            "--accept-source-agreements",
        ];

        string[] expected = expectUserScope ? [.. expectedBase, "--scope", "user"] : expectedBase;
        Assert.Equal(expected, args);
    }

    [Fact]
    public async Task CheckWingetAvailableAsync_ReturnsFalseOnNonWindowsWithoutSpawning()
    {
        var runner = new FakeRunner();
        var installer = new DependencyInstaller(runner, isWindows: () => false);

        bool available = await installer.CheckWingetAvailableAsync();

        Assert.False(available);
        Assert.Equal(0, runner.AskCalls);
    }

    [Fact]
    public async Task CheckWingetAvailableAsync_CachesDefinitiveResultsOnly()
    {
        var okRunner = new FakeRunner
        {
            OnAsk = (file, args) =>
            {
                Assert.Equal("winget", file);
                Assert.Equal(["--version"], args);
                return Task.FromResult<(int, string)?>((0, "v1.9.25200"));
            },
        };
        var okInstaller = new DependencyInstaller(okRunner, isWindows: () => true);

        Assert.True(await okInstaller.CheckWingetAvailableAsync());
        Assert.True(await okInstaller.CheckWingetAvailableAsync());
        Assert.Equal(1, okRunner.AskCalls);

        var transientRunner = new FakeRunner
        {
            OnAsk = (_, _) => Task.FromResult<(int, string)?>(null),
        };
        var transientInstaller = new DependencyInstaller(transientRunner, isWindows: () => true);

        Assert.False(await transientInstaller.CheckWingetAvailableAsync());
        Assert.False(await transientInstaller.CheckWingetAvailableAsync());
        Assert.Equal(2, transientRunner.AskCalls);

        var missingRunner = new FakeRunner
        {
            OnAsk = (_, _) => throw new Win32Exception("The system cannot find the file specified."),
        };
        var missingInstaller = new DependencyInstaller(missingRunner, isWindows: () => true);

        Assert.False(await missingInstaller.CheckWingetAvailableAsync());
        Assert.False(await missingInstaller.CheckWingetAvailableAsync());
        Assert.Equal(1, missingRunner.AskCalls);
    }

    [Fact]
    public async Task RunInstallAsync_StreamsOutputAndRefreshesToolsOnSuccess()
    {
        int refreshCount = 0;
        var runner = new FakeRunner
        {
            OnAsk = (_, _) => Task.FromResult<(int, string)?>((0, "v1.9.25200")),
            OnRun = (_, _, output, _) =>
            {
                output("Downloading Git...");
                output("Successfully installed");
                return Task.FromResult(0);
            },
        };
        var installer = new DependencyInstaller(runner, isWindows: () => true, refreshTools: () =>
        {
            refreshCount++;
            return Task.CompletedTask;
        });

        var lines = new List<string>();
        var result = await installer.RunInstallAsync("Git", lines.Add, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(DependencyInstallOutcome.Installed, result.Outcome);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, refreshCount);
        Assert.Equal(["Downloading Git...", "Successfully installed"], lines);
        Assert.Single(runner.RecordedRuns);
        Assert.Equal("winget", runner.RecordedRuns[0].File);
        Assert.Contains("--scope", runner.RecordedRuns[0].Args);
        Assert.Contains("user", runner.RecordedRuns[0].Args);
    }

    [Theory]
    [InlineData(DependencyInstaller.ExitAlreadyInstalledNoUpdate, DependencyInstallOutcome.AlreadyInstalled, true)]
    [InlineData(DependencyInstaller.ExitAlreadyInstalled, DependencyInstallOutcome.AlreadyInstalled, true)]
    [InlineData(DependencyInstaller.ExitUserCancelled, DependencyInstallOutcome.Cancelled, false)]
    [InlineData(DependencyInstaller.ExitNetworkNoInternet, DependencyInstallOutcome.NetworkError, false)]
    [InlineData(DependencyInstaller.ExitWingetDownloadError, DependencyInstallOutcome.NetworkError, false)]
    [InlineData(DependencyInstaller.ExitWingetSourceFailed, DependencyInstallOutcome.NetworkError, false)]
    [InlineData(DependencyInstaller.ExitNoApplicableInstaller, DependencyInstallOutcome.Failed, false)]
    [InlineData(12345, DependencyInstallOutcome.Failed, false)]
    public async Task RunInstallAsync_MapsExitCodesAndRefreshesOnlyOnSuccess(
        int exitCode,
        DependencyInstallOutcome expectedOutcome,
        bool expectRefresh)
    {
        int refreshCount = 0;
        var runner = new FakeRunner
        {
            OnAsk = (_, _) => Task.FromResult<(int, string)?>((0, "v1.9.25200")),
            OnRun = (_, _, _, _) => Task.FromResult(exitCode),
        };
        var installer = new DependencyInstaller(runner, isWindows: () => true, refreshTools: () =>
        {
            refreshCount++;
            return Task.CompletedTask;
        });

        var result = await installer.RunInstallAsync(".NET 10 SDK", null, CancellationToken.None);

        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(expectRefresh, result.Succeeded);
        Assert.Equal(expectRefresh ? 1 : 0, refreshCount);
        Assert.NotNull(result.DownloadUrl);
        Assert.DoesNotContain("--scope", runner.RecordedRuns[0].Args);
    }

    [Fact]
    public async Task RunInstallAsync_RetriesWithoutUserScopeOnNoApplicableInstaller()
    {
        int refreshCount = 0;
        var runner = new FakeRunner
        {
            OnAsk = (_, _) => Task.FromResult<(int, string)?>((0, "v1.9.25200")),
            OnRun = (_, args, _, _) => Task.FromResult(
                args.Contains("--scope") ? DependencyInstaller.ExitNoApplicableInstaller : 0),
        };
        var installer = new DependencyInstaller(runner, isWindows: () => true, refreshTools: () =>
        {
            refreshCount++;
            return Task.CompletedTask;
        });

        var result = await installer.RunInstallAsync("Git", null, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(DependencyInstallOutcome.Installed, result.Outcome);
        Assert.Equal(2, runner.RunCalls);
        Assert.Contains("--scope", runner.RecordedRuns[0].Args);
        Assert.DoesNotContain("--scope", runner.RecordedRuns[1].Args);
        Assert.Equal(1, refreshCount);
    }

    [Fact]
    public async Task RunInstallAsync_MapsRepeatedNoApplicableInstallerWithClearMessage()
    {
        var runner = new FakeRunner
        {
            OnAsk = (_, _) => Task.FromResult<(int, string)?>((0, "v1.9.25200")),
            OnRun = (_, _, _, _) => Task.FromResult(DependencyInstaller.ExitNoApplicableInstaller),
        };
        var installer = new DependencyInstaller(runner, isWindows: () => true);

        var result = await installer.RunInstallAsync("Node.js", null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(DependencyInstallOutcome.Failed, result.Outcome);
        Assert.Equal(DependencyInstaller.ExitNoApplicableInstaller, result.ExitCode);
        Assert.Equal(2, runner.RunCalls);
        Assert.Contains("No applicable winget installer", result.Message);
        Assert.Equal("https://nodejs.org/en/download", result.DownloadUrl);
    }

    [Fact]
    public async Task RunInstallAsync_PreRunCancellationReturnsCancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var runner = new FakeRunner
        {
            OnAsk = (_, _) => Task.FromResult<(int, string)?>((0, "v1.9.25200")),
        };
        var installer = new DependencyInstaller(runner, isWindows: () => true);

        var result = await installer.RunInstallAsync("Git", null, cts.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(DependencyInstallOutcome.Cancelled, result.Outcome);
        Assert.Equal(0, runner.AskCalls);
        Assert.Equal(0, runner.RunCalls);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("-", null)]
    [InlineData("\\", null)]
    [InlineData("|", null)]
    [InlineData("/", null)]
    [InlineData("\x1B[32mDownloading Git...\x1B[0m", "Downloading Git...")]
    [InlineData("old\r\x1B[2KInstalling 50%", "Installing 50%")]
    [InlineData("Downloading...\r/", "Downloading...")]
    public void CleanOutputLine_StripsAnsiHandlesCrAndSkipsSpinners(string? input, string? expected)
    {
        Assert.Equal(expected, DependencyInstaller.CleanOutputLine(input));
    }

    [Fact]
    public async Task RunInstallAsync_HandlesCancellationWithoutRefreshing()
    {
        int refreshCount = 0;
        using var cts = new CancellationTokenSource();
        var runner = new FakeRunner
        {
            OnAsk = (_, _) => Task.FromResult<(int, string)?>((0, "v1.9.25200")),
            OnRun = (_, _, _, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(0);
            },
        };
        var installer = new DependencyInstaller(runner, isWindows: () => true, refreshTools: () =>
        {
            refreshCount++;
            return Task.CompletedTask;
        });

        var result = await installer.RunInstallAsync("Python", null, cts.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(DependencyInstallOutcome.Cancelled, result.Outcome);
        Assert.Equal(0, refreshCount);
    }

    [Fact]
    public async Task RunInstallAsync_ReturnsWingetMissingFallbackWhenUnavailable()
    {
        int refreshCount = 0;
        var runner = new FakeRunner
        {
            OnAsk = (_, _) => Task.FromResult<(int, string)?>(null),
        };
        var installer = new DependencyInstaller(runner, isWindows: () => true, refreshTools: () =>
        {
            refreshCount++;
            return Task.CompletedTask;
        });

        var result = await installer.RunInstallAsync("Node.js", null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(DependencyInstallOutcome.WingetMissing, result.Outcome);
        Assert.Equal("https://nodejs.org/en/download", result.DownloadUrl);
        Assert.Equal(0, runner.RunCalls);
        Assert.Equal(0, refreshCount);
    }

    [Fact]
    public async Task RunInstallAsync_MapsWin32ExceptionToWingetMissing()
    {
        int refreshCount = 0;
        var runner = new FakeRunner
        {
            OnAsk = (_, _) => Task.FromResult<(int, string)?>((0, "v1.9.25200")),
            OnRun = (_, _, _, _) => throw new Win32Exception("The system cannot find the file specified."),
        };
        var installer = new DependencyInstaller(runner, isWindows: () => true, refreshTools: () =>
        {
            refreshCount++;
            return Task.CompletedTask;
        });

        var result = await installer.RunInstallAsync("Git", null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(DependencyInstallOutcome.WingetMissing, result.Outcome);
        Assert.Equal("https://git-scm.com/downloads/win", result.DownloadUrl);
        Assert.Equal(0, refreshCount);
    }

    [Fact]
    public async Task RunInstallAsync_ReturnsUnknownToolForUnrecognizedKey()
    {
        var runner = new FakeRunner();
        var installer = new DependencyInstaller(runner, isWindows: () => true);

        var result = await installer.RunInstallAsync("NonExistentTool", null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(DependencyInstallOutcome.UnknownTool, result.Outcome);
        Assert.Equal(0, runner.AskCalls);
        Assert.Equal(0, runner.RunCalls);
    }

    [Fact]
    public void LinuxInstallCommand_AndDownloadUrl_CoverExpectedTools()
    {
        Assert.Equal("sudo apt install dotnet-sdk-10.0", DependencyInstaller.LinuxInstallCommand(".NET 10 SDK"));
        Assert.Equal("sudo apt install git", DependencyInstaller.LinuxInstallCommand("Git"));
        Assert.Equal("sudo apt install python3", DependencyInstaller.LinuxInstallCommand("Python"));
        Assert.Equal("sudo apt install nodejs npm", DependencyInstaller.LinuxInstallCommand("Node.js"));
        Assert.Null(DependencyInstaller.LinuxInstallCommand("umu-launcher"));

        Assert.Equal("https://git-scm.com/downloads/win", DependencyInstaller.DownloadUrl("Git", windows: true));
        Assert.Equal("https://git-scm.com/downloads/linux", DependencyInstaller.DownloadUrl("Git", windows: false));
        Assert.Equal(
            "https://www.python.org/downloads/windows/",
            DependencyInstaller.DownloadUrl("Python", windows: true));
        Assert.Equal("https://www.python.org/downloads/", DependencyInstaller.DownloadUrl("Python", windows: false));
        Assert.Equal(
            "https://github.com/Open-Wine-Components/umu-launcher",
            DependencyInstaller.DownloadUrl("umu-launcher", windows: false));
        Assert.Equal(
            "https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-linux",
            DependencyInstaller.DownloadUrl("PowerShell 7", windows: false));
    }

    [Fact]
    public async Task CaptureBridge_SkipsMicrosoftStoreStubAndSelectsRealPython()
    {
        if (!OperatingSystem.IsWindows()) return;

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string scriptPath = Path.Combine(repoRoot, "scripts", "CaptureBridge.ps1");
        Assert.True(File.Exists(scriptPath), $"CaptureBridge.ps1 not found at {scriptPath}");

        string tempDir = Path.Combine(Path.GetTempPath(), "waypoint-cap-stub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeStub = Path.Combine(tempDir, "store-stub.cmd");
            string fakeReal = Path.Combine(tempDir, "real-python.cmd");
            await File.WriteAllTextAsync(fakeStub, "@echo off\r\nexit /b 9009\r\n");
            await File.WriteAllTextAsync(fakeReal, "@echo off\r\nexit /b 0\r\n");

            string psCommand = """
                $ErrorActionPreference = 'Stop'
                . '__SCRIPT__'
                function Get-Command {
                    param($Name, [switch]$All, $CommandType, $ErrorAction)
                    if ($Name -eq 'python.exe') {
                        if ($All) {
                            return @(
                                [pscustomobject]@{ Source = '__STUB__' },
                                [pscustomobject]@{ Source = '__REAL__' }
                            )
                        }
                        return [pscustomobject]@{ Source = '__STUB__' }
                    }
                    return Microsoft.PowerShell.Core\Get-Command @PSBoundParameters
                }
                $found = Find-CaptureSystemPython
                if (-not $found) { throw 'Expected real Python to be selected' }
                Write-Output $found
                """
                .Replace("__SCRIPT__", scriptPath.Replace("'", "''"))
                .Replace("__STUB__", fakeStub.Replace("'", "''"))
                .Replace("__REAL__", fakeReal.Replace("'", "''"));

            var psi = new ProcessStartInfo("powershell")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(psCommand);

            using var proc = Process.Start(psi)!;
            string stdout = await proc.StandardOutput.ReadToEndAsync();
            string stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.True(proc.ExitCode == 0, $"PowerShell exited with {proc.ExitCode}: {stderr}");
            Assert.Equal(fakeReal, stdout.Trim(), ignoreCase: true);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CaptureBridge_PreservesLastExitCodeWhenOnlyStubExists()
    {
        if (!OperatingSystem.IsWindows()) return;

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string scriptPath = Path.Combine(repoRoot, "scripts", "CaptureBridge.ps1");
        Assert.True(File.Exists(scriptPath), $"CaptureBridge.ps1 not found at {scriptPath}");

        string tempDir = Path.Combine(Path.GetTempPath(), "waypoint-cap-exit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeStub = Path.Combine(tempDir, "store-stub.cmd");
            await File.WriteAllTextAsync(fakeStub, "@echo off\r\nexit /b 9009\r\n");

            string psCommand = """
                $ErrorActionPreference = 'Stop'
                . '__SCRIPT__'
                function Get-Command {
                    param($Name, [switch]$All, $CommandType, $ErrorAction)
                    if ($Name -eq 'python.exe') {
                        return @([pscustomobject]@{ Source = '__STUB__' })
                    }
                    return Microsoft.PowerShell.Core\Get-Command @PSBoundParameters
                }
                $global:LASTEXITCODE = 0
                $found = Find-CaptureSystemPython
                if ($null -ne $found) { throw "Expected null, got $found" }
                if ($LASTEXITCODE -ne 0) { throw "LASTEXITCODE leaked: $LASTEXITCODE" }
                Write-Output 'OK'
                """
                .Replace("__SCRIPT__", scriptPath.Replace("'", "''"))
                .Replace("__STUB__", fakeStub.Replace("'", "''"));

            var psi = new ProcessStartInfo("powershell")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(psCommand);

            using var proc = Process.Start(psi)!;
            string stdout = await proc.StandardOutput.ReadToEndAsync();
            string stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.True(proc.ExitCode == 0, $"PowerShell exited with {proc.ExitCode}: {stderr}");
            Assert.Equal("OK", stdout.Trim());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CaptureBridge_CheckDependenciesSkipsReparsePointStub()
    {
        if (!OperatingSystem.IsWindows()) return;

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string runtimePath = Path.Combine(repoRoot, "scripts", "RuntimeBridge.ps1");
        string capturePath = Path.Combine(repoRoot, "scripts", "CaptureBridge.ps1");
        Assert.True(File.Exists(runtimePath), $"RuntimeBridge.ps1 not found at {runtimePath}");
        Assert.True(File.Exists(capturePath), $"CaptureBridge.ps1 not found at {capturePath}");

        string tempDir = Path.Combine(Path.GetTempPath(), "waypoint-cap-reparse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakeHome = Path.Combine(tempDir, "home");
            string realDir = Path.Combine(tempDir, "real");
            string realTargetDir = Path.Combine(tempDir, "real-target");
            string junctionDir = Path.Combine(tempDir, "junction-dir");
            Directory.CreateDirectory(fakeHome);
            Directory.CreateDirectory(realDir);
            Directory.CreateDirectory(realTargetDir);

            string fakeReal = Path.Combine(realDir, "python.exe");
            await File.WriteAllTextAsync(fakeReal, "@echo off\r\nexit /b 0\r\n");
            string stubTarget = Path.Combine(realTargetDir, "python.exe");
            await File.WriteAllTextAsync(stubTarget, "@echo off\r\nexit /b 9009\r\n");

            // Use a directory junction (works without admin rights) so the stub path has a ReparsePoint ancestor.
            var mklinkArgs = $"/c mklink /J \"{junctionDir}\" \"{realTargetDir}\"";
            var mklink = Process.Start(new ProcessStartInfo("cmd", mklinkArgs)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!;
            await mklink.WaitForExitAsync();
            Assert.True(mklink.ExitCode == 0, "Failed to create test junction");
            string fakeStub = Path.Combine(junctionDir, "python.exe");

            string psCommand = """
                $ErrorActionPreference = 'Stop'
                function Assert-Physical([string]$path) {
                    $current = [IO.Path]::GetFullPath($path)
                    while ($current) {
                        $item = Get-Item -LiteralPath $current -Force -ErrorAction SilentlyContinue
                        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                            throw "Refusing a redirected save/backup path: $current"
                        }
                        $current = Split-Path -Parent $current
                    }
                }
                function Require($ok, [string]$msg) { if (-not $ok) { throw $msg } }
                function Test-CaptureSupport { return $true }
                function Set-Stage([string]$a, [string]$b) {}
                function Get-CaptureHome { return '__HOME__' }
                function At([string]$rel) { return Join-Path '__HOME__' $rel }
                . '__SCRIPT__'
                function Get-Command {
                    param($Name, [switch]$All, $CommandType, $ErrorAction)
                    if ($Name -eq 'python.exe') {
                        return @(
                            [pscustomobject]@{ Source = '__STUB__' },
                            [pscustomobject]@{ Source = '__REAL__' }
                        )
                    }
                    return Microsoft.PowerShell.Core\Get-Command @PSBoundParameters
                }
                # Replace cmd.exe invocation with a shell-free probe via a wrapper script isn't possible for .exe,
                # so verify the reparse-point stub is skipped and Assert-Physical never throws before probing real.
                $threwRedirect = $false
                try {
                    $null = Check-CaptureDependencies
                } catch {
                    if ($_.Exception.Message -like '*Refusing a redirected*') { $threwRedirect = $true }
                }
                if ($threwRedirect) { throw 'Assert-Physical threw on reparse-point stub' }
                Write-Output 'SKIPPED'
                """
                .Replace("__HOME__", fakeHome.Replace("'", "''"))
                .Replace("__SCRIPT__", capturePath.Replace("'", "''"))
                .Replace("__STUB__", fakeStub.Replace("'", "''"))
                .Replace("__REAL__", fakeReal.Replace("'", "''"));

            var psi = new ProcessStartInfo("powershell")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(psCommand);

            using var proc = Process.Start(psi)!;
            string stdout = await proc.StandardOutput.ReadToEndAsync();
            string stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.True(proc.ExitCode == 0, $"PowerShell exited with {proc.ExitCode}: {stderr}");
            Assert.Equal("SKIPPED", stdout.Trim());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
