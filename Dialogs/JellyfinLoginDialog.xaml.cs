using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using RtxIptvPlayer.Services;

namespace RtxIptvPlayer.Dialogs;

public partial class JellyfinLoginDialog : Window
{
    private readonly JellyfinService _jellyfin;
    private CancellationTokenSource? _qcCts;

    public bool SignedInSuccessfully { get; private set; }
    public bool SignedOut { get; private set; }

    public JellyfinLoginDialog(JellyfinService jellyfin)
    {
        InitializeComponent();
        _jellyfin = jellyfin;

        ServerUrlBox.Text = _jellyfin.Config.ServerUrl ?? string.Empty;
        UsernameBox.Text = _jellyfin.Config.Username;
        SyncProgressCheck.IsChecked = _jellyfin.Config.SyncWatchProgress;
        AutoNextEpCheck.IsChecked = _jellyfin.Config.AutoPlayNextEpisode;

        if (_jellyfin.IsSignedIn)
            SignOutBtn.Visibility = Visibility.Visible;

        Loaded += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(ServerUrlBox.Text))
                await TestServerAsync();
            else
                ServerStatusText.Text = "Enter your Jellyfin server URL (e.g. https://jellyfin.example.com).";
        };
    }

    private void AuthMode_Changed(object sender, RoutedEventArgs e)
    {
        if (QuickConnectPanel == null || PasswordPanel == null) return;
        bool qc = QuickConnectRadio.IsChecked == true;
        QuickConnectPanel.Visibility = qc ? Visibility.Visible : Visibility.Collapsed;
        PasswordPanel.Visibility = qc ? Visibility.Collapsed : Visibility.Visible;
        if (!qc)
        {
            _qcCts?.Cancel();
            UsernameBox.Focus();
        }
    }

    private async void TestServer_Click(object sender, RoutedEventArgs e) => await TestServerAsync();

    private async Task TestServerAsync()
    {
        var raw = ServerUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            ServerStatusText.Text = "Enter your Jellyfin server URL.";
            return;
        }

        TestBtn.IsEnabled = false;
        ServerStatusText.Foreground = (Brush)FindResource("TextMutedBrush");
        ServerStatusText.Text = "Contacting server...";
        try
        {
            var info = await _jellyfin.GetPublicSystemInfoAsync(raw);
            ServerUrlBox.Text = info.BaseUrl;
            ServerStatusText.Foreground = (Brush)FindResource("NvidiaGreenBrush");
            ServerStatusText.Text = $"✓ Connected to {info.ServerName}  •  Jellyfin {info.Version}  •  Quick Connect: {(info.QuickConnectEnabled ? "Enabled" : "Off")}";

            if (!info.QuickConnectEnabled)
                PasswordRadio.IsChecked = true;
        }
        catch (Exception ex)
        {
            ServerStatusText.Foreground = (Brush)FindResource("DangerRedBrush");
            ServerStatusText.Text = $"Could not reach server: {ex.Message}";
        }
        finally
        {
            TestBtn.IsEnabled = true;
        }
    }

    private async void StartQuickConnect_Click(object sender, RoutedEventArgs e)
    {
        _qcCts?.Cancel();
        _qcCts = new CancellationTokenSource();
        var ct = _qcCts.Token;

        var url = ServerUrlBox.Text.Trim();
        StartQcBtn.IsEnabled = false;
        StartQcBtn.Content = "Connecting...";

        try
        {
            var qc = await _jellyfin.InitiateQuickConnectAsync(url, ct);
            var formattedCode = qc.Code.Length == 6 ? $"{qc.Code[..3]} {qc.Code[3..]}" : qc.Code;
            QcCodeText.Text = formattedCode;
            QcCodeBox.Visibility = Visibility.Visible;
            QcPollStatusText.Text = "Approve this code in Jellyfin → Quick Connect...";
            StartQcBtn.Content = "Generate New Code";
            StartQcBtn.IsEnabled = true;

            // Poll every 2 seconds up to 3 minutes
            for (int i = 0; i < 90 && !ct.IsCancellationRequested; i++)
            {
                await Task.Delay(2000, ct);
                bool approved = await _jellyfin.PollQuickConnectAsync(url, qc.Secret, ct);
                if (approved)
                {
                    QcPollStatusText.Text = "Approved! Signing in...";
                    await _jellyfin.AuthenticateWithQuickConnectAsync(url, qc.Secret, ct);
                    SavePreferences();
                    SignedInSuccessfully = true;
                    DialogResult = true;
                    return;
                }
            }

            QcPollStatusText.Text = "Code expired. Click 'Generate New Code' to try again.";
        }
        catch (OperationCanceledException)
        {
            // Cancelled by user switching tabs or closing
        }
        catch (Exception ex)
        {
            QcPollStatusText.Text = $"Quick Connect error: {ex.Message}";
            MessageBox.Show(this, ex.Message, "Quick Connect Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            StartQcBtn.IsEnabled = true;
            if (StartQcBtn.Content?.ToString() == "Connecting...")
                StartQcBtn.Content = "Generate Quick Connect Code";
        }
    }

    private async void PasswordSignIn_Click(object sender, RoutedEventArgs e) => await SignInWithPasswordAsync();

    private async void PasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SignInWithPasswordAsync();
        }
    }

    private async Task SignInWithPasswordAsync()
    {
        var url = ServerUrlBox.Text.Trim();
        var user = UsernameBox.Text.Trim();
        var pass = PasswordBox.Password;

        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(user))
        {
            MessageBox.Show(this, "Please enter your Jellyfin server URL and username.",
                "Missing Details", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PasswordSignInBtn.IsEnabled = false;
        PasswordSignInBtn.Content = "Signing in...";
        try
        {
            await _jellyfin.AuthenticateByNameAsync(url, user, pass);
            SavePreferences();
            SignedInSuccessfully = true;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Sign-In Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            PasswordSignInBtn.IsEnabled = true;
            PasswordSignInBtn.Content = "Sign In";
        }
    }

    private void SavePreferences()
    {
        _jellyfin.Config.SyncWatchProgress = SyncProgressCheck.IsChecked == true;
        _jellyfin.Config.AutoPlayNextEpisode = AutoNextEpCheck.IsChecked == true;
    }

    private void SignOut_Click(object sender, RoutedEventArgs e)
    {
        _jellyfin.SignOut();
        SignedOut = true;
        DialogResult = true;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _qcCts?.Cancel();
        SavePreferences();
    }
}
