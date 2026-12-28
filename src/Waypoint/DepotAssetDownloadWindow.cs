using System.Windows;
using System.Windows.Controls;
using Launcher.Core.DepotAssets;

namespace Waypoint;

/// <summary>
/// Opt-in consent and live progress dialog for downloading targeted Steam depot assets declared by mods.
/// Never connects to Steam until the user explicitly clicks "Download from Steam".
/// </summary>
sealed class DepotAssetDownloadWindow : FormWindow
{
    readonly string _localExileRoot;
    readonly IReadOnlyList<DepotAssetDownloadRequest> _requests;
    readonly Action<string>? _log;
    readonly StackPanel _consentPanel = new();
    readonly StackPanel _progressPanel = new() { Visibility = Visibility.Collapsed };
    readonly ProgressBar _progressBar = new() { Height = 10, Minimum = 0, Maximum = 100, IsIndeterminate = true, Margin = new Thickness(0, 8, 0, 8) };
    readonly TextBlock _statusText = new() { Margin = new Thickness(0, 4, 0, 4) };
    readonly TextBlock _bytesText = new() { Margin = new Thickness(0, 0, 0, 8) };
    readonly TextBlock _errorText = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
    readonly Button _downloadButton = new() { Margin = new Thickness(0, 0, 8, 0) };
    readonly Button _cancelButton = new();

    CancellationTokenSource? _downloadCts;
    bool _downloading;
    bool _closed;

    public bool DownloadedAll { get; private set; }

    public static bool ShowForMod(Window? owner, string localExileRoot, DepotAssetDownloadRequest request, Action<string>? log = null) =>
        ShowForMods(owner, localExileRoot, [request], log);

    public static bool ShowForMods(Window? owner, string localExileRoot, IReadOnlyList<DepotAssetDownloadRequest> requests, Action<string>? log = null)
    {
        if (requests.Count == 0) return true;
        var window = new DepotAssetDownloadWindow(owner, localExileRoot, requests, log);
        window.ShowDialog();
        return window.DownloadedAll;
    }

    public DepotAssetDownloadWindow(Window? owner, string localExileRoot, IReadOnlyList<DepotAssetDownloadRequest> requests, Action<string>? log = null)
    {
        _localExileRoot = localExileRoot;
        _requests = requests;
        _log = log;

        DialogLayout.Configure(this, owner, L.Text("Download Steam depot assets"), 560);

        int missingCount = requests.Sum(r => r.Plan.MissingAssets.Count);
        long estimatedBytes = DepotAssetPromptFormatter.SumBytes(requests.Select(r => r.Plan.TotalEstimatedBytes));
        string modNames = string.Join(", ", requests.Select(r => r.ModName));
        var manifestLines = DepotAssetPromptFormatter.FormatManifestLines(requests.Select(r => r.Plan));

        var root = new StackPanel { Margin = new Thickness(24) };

        var heading = new TextBlock
        {
            Text = requests.Count == 1
                ? L.Text("{0} needs Steam depot assets", requests[0].ModName)
                : L.Text("{0} mods need Steam depot assets", requests.Count),
            FontSize = ThemeResources.Font(18),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10),
        };
        root.Children.Add(heading);

        // Consent panel
        _consentPanel.Children.Add(new TextBlock
        {
            Text = L.Text("Mods: {0}", modNames),
            Margin = new Thickness(0, 0, 0, 4),
        });
        _consentPanel.Children.Add(new TextBlock
        {
            Text = L.Text("Missing files: {0} · Estimated download: {1}", missingCount, DepotAssetPromptFormatter.FormatEstimatedSize(estimatedBytes)),
            Margin = new Thickness(0, 0, 0, 10),
        });
        _consentPanel.Children.Add(new TextBlock
        {
            Text = L.Text("Steam depot sources:"),
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4),
        });

        var sourcesBox = new TextBox
        {
            IsReadOnly = true,
            Text = string.Join("\n", manifestLines),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = ThemeResources.Font(12),
            MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 10),
        };
        _consentPanel.Children.Add(sourcesBox);

        var note = new TextBlock
        {
            Text = L.Text("Targeted Steam chunk downloads use a separate Steam login (SteamKit2) when needed. Clicking Cancel leaves the mod installed without these assets."),
            Margin = new Thickness(0, 0, 0, 4),
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _consentPanel.Children.Add(note);
        root.Children.Add(_consentPanel);

        // Progress panel
        _bytesText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _errorText.SetResourceReference(TextBlock.ForegroundProperty, "Error");
        _progressPanel.Children.Add(_statusText);
        _progressPanel.Children.Add(_progressBar);
        _progressPanel.Children.Add(_bytesText);
        _progressPanel.Children.Add(_errorText);
        root.Children.Add(_progressPanel);

        // Action buttons
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        _downloadButton.Content = L.Text("Download from Steam");
        _downloadButton.SetResourceReference(StyleProperty, "Primary");
        _downloadButton.IsDefault = true;
        _downloadButton.Click += (_, _) => _ = RunDownloadAsync();

        _cancelButton.Content = L.Text("Cancel");
        _cancelButton.IsCancel = true;
        _cancelButton.Click += (_, _) =>
        {
            if (_downloading)
            {
                _cancelButton.IsEnabled = false;
                _statusText.Text = L.Text("Cancelling download …");
                _downloadCts?.Cancel();
            }
            else
            {
                Close();
            }
        };

        buttons.Children.Add(_downloadButton);
        buttons.Children.Add(_cancelButton);
        root.Children.Add(buttons);

        Content = root;
        Closed += (_, _) =>
        {
            _closed = true;
            _downloadCts?.Cancel();
        };
    }

    async Task RunDownloadAsync()
    {
        if (_downloading) return;
        _downloading = true;
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;

        _consentPanel.Visibility = Visibility.Collapsed;
        _downloadButton.Visibility = Visibility.Collapsed;
        _progressPanel.Visibility = Visibility.Visible;
        _errorText.Visibility = Visibility.Collapsed;
        _progressBar.IsIndeterminate = true;
        _statusText.Text = L.Text("Connecting to Steam …");
        _bytesText.Text = "";

        try
        {
            await using var session = new SteamDepotSession();
            var authStore = new SteamChunkAuthStore();

            bool signedIn = false;
            if (authStore.Load() is { } saved)
            {
                _statusText.Text = L.Text("Signing in to Steam as {0} …", saved.AccountName);
                try
                {
                    await session.LogOnWithRefreshTokenAsync(saved.AccountName, saved.RefreshToken, ct);
                    signedIn = true;
                }
                catch (OperationCanceledException) { throw; }
                catch (DepotAccessException ex) when (ex.IsAuthRejected)
                {
                    _log?.Invoke($"[depot-assets] saved Steam session expired or rejected ({ex.Message}); clearing token.");
                    authStore.Clear();
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"[depot-assets] saved Steam session sign-in failed transiently ({ex.Message}); keeping saved token.");
                }
            }

            if (!signedIn)
            {
                if (_closed) return;
                _statusText.Text = L.Text("Waiting for Steam sign-in …");
                var signIn = new SteamChunkSignInWindow(this, session);
                if (signIn.ShowDialog() != true || signIn.Credentials is null)
                {
                    ShowFailure(L.Text("Steam sign-in was cancelled."));
                    return;
                }

                if (signIn.RememberSession)
                {
                    try { authStore.Save(signIn.Credentials); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        _log?.Invoke($"[depot-assets] could not save Steam session: {ex.Message}");
                    }
                }
            }

            var downloader = new DepotAssetDownloader();
            int totalFiles = _requests.Sum(r => r.Assets.Count);
            int completedBeforeCurrentMod = 0;

            foreach (var req in _requests)
            {
                ct.ThrowIfCancellationRequested();
                var progress = new Progress<DepotAssetProgress>(p =>
                {
                    if (_closed) return;
                    int overallDone = completedBeforeCurrentMod + p.CompletedAssets;
                    _progressBar.IsIndeterminate = totalFiles <= 0;
                    if (totalFiles > 0)
                    {
                        _progressBar.Maximum = totalFiles;
                        _progressBar.Value = Math.Min(overallDone, totalFiles);
                    }
                    _statusText.Text = string.IsNullOrWhiteSpace(p.CurrentAsset)
                        ? p.Message
                        : L.Text("{0}: {1} ({2}/{3})", req.ModName, p.CurrentAsset, overallDone, totalFiles);
                    _bytesText.Text = p.TotalEstimatedBytes > 0
                        ? L.Text("Downloaded {0} / {1}", DepotAssetPromptFormatter.FormatBytes(p.DownloadedBytes), DepotAssetPromptFormatter.FormatBytes(p.TotalEstimatedBytes))
                        : L.Text("Downloaded {0}", DepotAssetPromptFormatter.FormatBytes(p.DownloadedBytes));
                });

                var result = await downloader.DownloadAndDeployAsync(
                    _localExileRoot,
                    req.ModId,
                    req.ModName,
                    req.Assets,
                    session,
                    progress: progress,
                    ct: ct);

                completedBeforeCurrentMod += req.Assets.Count;

                if (!result.Succeeded)
                {
                    string message = FormatFailureMessage(result);
                    _log?.Invoke($"[depot-assets] {req.ModId}: {result.Message}");
                    ShowFailure(message);
                    return;
                }

                _log?.Invoke($"[depot-assets] {req.ModId}: {result.Message}");
            }

            if (_closed) return;
            DownloadedAll = true;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException)
        {
            ShowFailure(L.Text("Download cancelled."));
        }
        catch (DepotAccessException ex)
        {
            _log?.Invoke($"[depot-assets] Steam denied depot access: {ex.Message}");
            ShowFailure(FormatDepotAccessError(ex.IsRegionLocked, ex.IsNotAvailable, ex.Message));
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[depot-assets] download failed: {ex.Message}");
            ShowFailure(ex.Message);
        }
        finally
        {
            _downloading = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    void ShowFailure(string message)
    {
        if (_closed) return;
        _progressBar.IsIndeterminate = false;
        _statusText.Text = L.Text("Depot asset download did not complete.");
        _errorText.Text = message;
        _errorText.Visibility = Visibility.Visible;
        _cancelButton.Content = L.Text("Close");
        _cancelButton.IsEnabled = true;
    }

    static string FormatFailureMessage(DepotAssetResult result) =>
        result.RegionLocked || result.NotAvailable
            ? FormatDepotAccessError(result.RegionLocked, result.NotAvailable, result.Message)
            : result.Message;

    static string FormatDepotAccessError(bool regionLocked, bool notAvailable, string details) =>
        regionLocked || notAvailable
            ? L.Text("Steam denied access to this historical depot. It may be region-locked or unavailable on the signed-in Steam account.\n\n{0}", details)
            : details;
}
