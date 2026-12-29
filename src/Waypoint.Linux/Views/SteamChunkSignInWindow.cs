using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Launcher.Core.DepotAssets;
using SteamKit2.Authentication;

namespace Waypoint;

/// <summary>
/// Interactive SteamKit2 sign-in dialog for targeted depot chunk downloads on Linux/Avalonia:
/// supports QR code approval and username/password + Steam Guard code / mobile confirmation,
/// with opt-in session persistence.
/// </summary>
sealed class SteamChunkSignInWindow : FormWindow
{
    readonly SteamDepotSession _session;
    readonly StackPanel _qrPanel = new() { Spacing = 10 };
    readonly StackPanel _passwordPanel = new() { IsVisible = false, Spacing = 6 };
    readonly StackPanel _guardPanel = new() { IsVisible = false, Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
    readonly QrCode _code = new() { Width = 280, Height = 280 };
    readonly TextBlock _qrStatus = new() { TextAlignment = TextAlignment.Center };
    readonly Button _newCode = new() { IsVisible = false };
    readonly Button _switchMode = new();
    readonly TextBox _username = new();
    readonly TextBox _password = new() { PasswordChar = '•' };
    readonly Button _signInButton = new() { IsVisible = false };
    readonly TextBlock _passwordStatus = new() { Margin = new Thickness(0, 6, 0, 0) };
    readonly TextBlock _guardPrompt = new();
    readonly TextBox _guardCode = new();
    readonly Button _guardSubmit = new();
    readonly CheckBox _remember = new() { IsChecked = false, Margin = new Thickness(0, 12, 0, 0) };

    CancellationTokenSource? _authCts;
    TaskCompletionSource<string>? _guardTcs;
    bool _passwordMode;
    bool _closed;

    public SteamChunkCredentials? Credentials { get; private set; }
    public bool RememberSession => _remember.IsChecked == true;

    public SteamChunkSignInWindow(Window? owner, SteamDepotSession session)
    {
        _session = session;
        DialogLayout.Configure(this, owner, L.Text("Sign in to Steam"), 460);

        var root = new StackPanel { Margin = new Thickness(24) };

        // QR mode panel
        _qrPanel.Children.Add(new TextBlock
        {
            TextAlignment = TextAlignment.Center,
            Text = L.Text("Scan with the Steam mobile app (Steam Guard) to download the mod's Steam depot assets."),
        });
        _qrPanel.Children.Add(new Border
        {
            Background = Brushes.White,
            Padding = new Thickness(10),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _code,
        });
        _qrPanel.Children.Add(_qrStatus);
        root.Children.Add(_qrPanel);

        // Password mode panel
        _passwordPanel.Children.Add(new TextBlock
        {
            Text = L.Text("Sign in with your Steam account name and password for targeted depot asset downloads."),
        });
        _passwordPanel.Children.Add(new TextBlock { Text = L.Text("Steam account name") });
        _passwordPanel.Children.Add(_username);
        _passwordPanel.Children.Add(new TextBlock { Text = L.Text("Password") });
        _passwordPanel.Children.Add(_password);

        _guardPanel.Children.Add(_guardPrompt);
        _guardPanel.Children.Add(_guardCode);
        _guardSubmit.Content = L.Text("Submit code");
        _guardSubmit.Classes.Add("accent");
        _guardSubmit.HorizontalAlignment = HorizontalAlignment.Left;
        _guardSubmit.Click += (_, _) => SubmitGuardCode();
        _guardPanel.Children.Add(_guardSubmit);
        _passwordPanel.Children.Add(_guardPanel);

        _passwordPanel.Children.Add(_passwordStatus);
        root.Children.Add(_passwordPanel);

        // Remember session checkbox
        _remember.Content = new TextBlock { Text = L.Text("Remember Steam session") };
        root.Children.Add(_remember);

        // Buttons row
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        _switchMode.Content = L.Text("Sign in with password");
        _switchMode.Click += (_, _) => ToggleMode();
        _newCode.Content = L.Text("New code");
        _newCode.Click += (_, _) => _ = RunQrAsync();
        _signInButton.Content = L.Text("Sign in");
        _signInButton.Classes.Add("accent");
        _signInButton.Click += (_, _) => _ = RunPasswordAsync();

        buttons.Children.Add(_switchMode);
        buttons.Children.Add(_newCode);
        buttons.Children.Add(_signInButton);
        buttons.Children.Add(Dismiss(L.Text("Cancel")));
        root.Children.Add(buttons);

        Content = root;
        Closed += (_, _) =>
        {
            _closed = true;
            _password.Text = "";
            _guardCode.Text = "";
            CancelCurrentAuth();
        };
        Opened += (_, _) => _ = RunQrAsync();
    }

    void CancelCurrentAuth()
    {
        _guardTcs?.TrySetCanceled();
        _guardTcs = null;
        var cts = _authCts;
        _authCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    void ToggleMode()
    {
        CancelCurrentAuth();
        _password.Text = "";
        _guardCode.Text = "";
        _passwordMode = !_passwordMode;
        _qrPanel.IsVisible = !_passwordMode;
        _passwordPanel.IsVisible = _passwordMode;
        _guardPanel.IsVisible = false;
        _newCode.IsVisible = false;
        _signInButton.IsVisible = _passwordMode;
        _switchMode.Content = _passwordMode ? L.Text("Sign in with QR code") : L.Text("Sign in with password");
        _passwordStatus.Text = "";
        if (_passwordMode)
        {
            _signInButton.IsEnabled = true;
            _username.IsEnabled = true;
            _password.IsEnabled = true;
            _username.Focus();
        }
        else
            _ = RunQrAsync();
    }

    async Task RunQrAsync()
    {
        CancelCurrentAuth();
        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        _authCts = cts;
        _newCode.IsVisible = false;
        _qrStatus.Text = L.Text("Asking Steam for a code …");
        bool shown = false;

        try
        {
            var creds = await _session.AuthenticateViaQrAsync(url =>
            {
                bool[][] rows;
                try { rows = SteamQrEncoder.Encode(url); }
                catch (Exception ex)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_closed || token.IsCancellationRequested) return;
                        _code.Opacity = 0.15;
                        _qrStatus.Text = L.Text("Steam sign-in failed: {0}", ex.Message);
                        _newCode.IsVisible = true;
                    });
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (_closed || token.IsCancellationRequested) return;
                    shown = true;
                    _code.Rows = rows;
                    _code.Opacity = 1;
                    _newCode.IsVisible = false;
                    _qrStatus.Text = L.Text("Waiting for you to scan and approve …");
                });
            }, token);

            if (_closed || token.IsCancellationRequested) return;
            Credentials = creds;
            Accept();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_closed || token.IsCancellationRequested) return;
            _code.Opacity = 0.15;
            _qrStatus.Text = shown
                ? L.Text("Code expired or sign-in failed: {0}", ex.Message)
                : L.Text("Could not connect to Steam: {0}", ex.Message);
            _newCode.IsVisible = true;
        }
        finally
        {
            if (ReferenceEquals(_authCts, cts))
                _authCts = null;
            cts.Dispose();
        }
    }

    async Task RunPasswordAsync()
    {
        string user = (_username.Text ?? "").Trim();
        string pass = _password.Text ?? "";
        if (user.Length == 0 || pass.Length == 0)
        {
            _passwordStatus.Text = L.Text("Enter your Steam account name and password.");
            return;
        }

        CancelCurrentAuth();
        var cts = new CancellationTokenSource();
        CancellationToken token = cts.Token;
        _authCts = cts;
        _signInButton.IsEnabled = false;
        _username.IsEnabled = false;
        _password.IsEnabled = false;
        _guardPanel.IsVisible = false;
        _passwordStatus.Text = L.Text("Signing in to Steam …");

        try
        {
            var authenticator = new WindowAuthenticator(this, token);
            var creds = await _session.AuthenticateViaCredentialsAsync(user, pass, authenticator, token);
            if (_closed || token.IsCancellationRequested) return;
            Credentials = creds;
            Accept();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_closed || token.IsCancellationRequested) return;
            _guardPanel.IsVisible = false;
            _passwordStatus.Text = L.Text("Steam sign-in failed: {0}", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_authCts, cts))
            {
                _authCts = null;
                if (!_closed)
                {
                    _signInButton.IsEnabled = true;
                    _username.IsEnabled = true;
                    _password.IsEnabled = true;
                }
            }
            cts.Dispose();
        }
    }

    async Task<string> PromptGuardCodeAsync(string prompt, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration reg;
        try
        {
            reg = ct.Register(() => tcs.TrySetCanceled(ct));
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException();
        }

        using (reg)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }
                _guardTcs?.TrySetCanceled();
                _guardTcs = tcs;
                _guardPrompt.Text = prompt;
                _guardCode.Text = "";
                _guardPanel.IsVisible = true;
                _guardCode.Focus();
            });
            return await tcs.Task;
        }
    }

    void SubmitGuardCode()
    {
        string code = (_guardCode.Text ?? "").Trim();
        if (code.Length == 0) return;
        _guardCode.Text = "";
        _guardPanel.IsVisible = false;
        _passwordStatus.Text = L.Text("Verifying Steam Guard code …");
        _guardTcs?.TrySetResult(code);
        _guardTcs = null;
    }

    void SetDeviceConfirmationStatus(CancellationToken ct)
    {
        if (_closed || ct.IsCancellationRequested) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || ct.IsCancellationRequested) return;
            _guardPanel.IsVisible = false;
            _passwordStatus.Text = L.Text("Approve the sign-in in your Steam mobile app …");
        });
    }

    sealed class WindowAuthenticator(SteamChunkSignInWindow owner, CancellationToken ct) : IAuthenticator
    {
        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) =>
            owner.PromptGuardCodeAsync(
                previousCodeWasIncorrect
                    ? L.Text("Previous Steam Guard code was incorrect. Enter the code from your Steam mobile app:")
                    : L.Text("Enter the Steam Guard code from your Steam mobile app:"),
                ct);

        public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) =>
            owner.PromptGuardCodeAsync(
                previousCodeWasIncorrect
                    ? L.Text("Previous code was incorrect. Enter the Steam Guard code sent to {0}:", email)
                    : L.Text("Enter the Steam Guard code sent to {0}:", email),
                ct);

        public Task<bool> AcceptDeviceConfirmationAsync()
        {
            if (ct.IsCancellationRequested) return Task.FromResult(false);
            owner.SetDeviceConfirmationStatus(ct);
            return Task.FromResult(true);
        }
    }

    sealed class QrCode : Control
    {
        bool[][] _rows = [];

        public bool[][] Rows
        {
            get => _rows;
            set { _rows = value; InvalidateVisual(); }
        }

        public override void Render(DrawingContext context)
        {
            int height = _rows.Length, width = height == 0 ? 0 : _rows.Max(row => row.Length);
            if (width == 0) return;
            double cell = Math.Floor(Math.Min(Bounds.Width / width, Bounds.Height / height));
            if (cell < 1) cell = Math.Min(Bounds.Width / width, Bounds.Height / height);
            double left = (Bounds.Width - cell * width) / 2, top = (Bounds.Height - cell * height) / 2;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < _rows[y].Length; x++)
                    if (_rows[y][x]) context.FillRectangle(Brushes.Black, new Rect(left + x * cell, top + y * cell, cell, cell));
        }
    }
}
