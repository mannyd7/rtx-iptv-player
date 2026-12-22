using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace RtxIptvPlayer.Dialogs;

public partial class FullscreenHudWindow : Window
{
    private bool _suppressEvents;
    private bool _isShowing;
    private bool _isUserSeeking;

    public event Action? PlayPauseRequested;
    public event Action? ReconnectRequested;
    public event Action? StopRequested;
    public event Action? RecordRequested;
    public event Action? MuteRequested;
    public event Action<double>? VolumeChangedRequested;
    public event Action<double>? SeekRequested;
    public event Action<bool>? VsrToggledRequested;
    public event Action<bool>? HdrToggledRequested;
    public event Action? FrameRateCycleRequested;
    public event Action? AudioTrackCycleRequested;
    public event Action? SubTrackCycleRequested;
    public event Action? ExitFullscreenRequested;
    public event Action<KeyEventArgs>? KeyForwarded;

    public bool IsHudVisible => _isShowing;

    public FullscreenHudWindow()
    {
        InitializeComponent();
    }

    public void SyncState(
        string title,
        string telemetry,
        bool isPaused,
        double volume,
        bool muted,
        bool vsrOn,
        bool hdrOn,
        string fpsButtonLabel,
        bool isRecording,
        string recordLabel,
        bool isSeekable,
        double timePos,
        double duration)
    {
        _suppressEvents = true;
        try
        {
            HudTitleText.Text = title;
            HudTelemetryText.Text = telemetry;
            HudPlayPauseBtn.Content = isPaused ? "▶" : "⏸";
            HudVolumeSlider.Value = Math.Clamp(volume, 0, 150);
            HudVolumeText.Text = $"{HudVolumeSlider.Value:0}%";
            HudMuteBtn.Content = muted ? "🔇" : "🔊";
            HudVsrToggle.IsChecked = vsrOn;
            HudHdrToggle.IsChecked = hdrOn;
            HudFpsBtn.Content = fpsButtonLabel;
            HudRecordBtn.Content = recordLabel;
            HudRecordBtn.Foreground = isRecording
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 95, 95))
                : (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");

            if (isSeekable && duration > 5.0)
            {
                HudSeekRow.Visibility = Visibility.Visible;
                if (!_isUserSeeking)
                {
                    HudSeekSlider.Maximum = duration;
                    HudSeekSlider.Value = Math.Clamp(timePos, 0, duration);
                }
                HudTimePosText.Text = FormatTime(timePos);
                HudDurationText.Text = FormatTime(duration);
            }
            else
            {
                HudSeekRow.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    public void PositionOnMonitor(double leftDip, double topDip, double widthDip, double heightDip)
    {
        double hudWidth = Math.Min(1120, Math.Max(720, widthDip - 60));
        Width = hudWidth;
        Left = leftDip + (widthDip - hudWidth) / 2.0;
        double hudHeight = HudSeekRow.Visibility == Visibility.Visible ? 114 : 88;
        Top = topDip + heightDip - hudHeight;
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "00:00";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    public void FadeIn()
    {
        if (_isShowing) return;
        _isShowing = true;

        if (!IsVisible)
            Show();

        var anim = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, anim);
    }

    public void FadeOut()
    {
        if (!_isShowing) return;
        _isShowing = false;

        var anim = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        anim.Completed += (_, _) =>
        {
            if (!_isShowing && IsVisible)
                Hide();
        };
        BeginAnimation(OpacityProperty, anim);
    }

    public void HideImmediately()
    {
        _isShowing = false;
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        if (IsVisible) Hide();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke();
    private void Reconnect_Click(object sender, RoutedEventArgs e) => ReconnectRequested?.Invoke();
    private void Stop_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke();
    private void Record_Click(object sender, RoutedEventArgs e) => RecordRequested?.Invoke();
    private void Mute_Click(object sender, RoutedEventArgs e) => MuteRequested?.Invoke();
    private void ExitFullscreen_Click(object sender, RoutedEventArgs e) => ExitFullscreenRequested?.Invoke();

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (HudVolumeText != null)
            HudVolumeText.Text = $"{e.NewValue:0}%";
        if (!_suppressEvents)
            VolumeChangedRequested?.Invoke(e.NewValue);
    }

    private void VsrToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_suppressEvents)
            VsrToggledRequested?.Invoke(HudVsrToggle.IsChecked == true);
    }

    private void HdrToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_suppressEvents)
            HdrToggledRequested?.Invoke(HudHdrToggle.IsChecked == true);
    }

    private void FpsCycle_Click(object sender, RoutedEventArgs e) => FrameRateCycleRequested?.Invoke();
    private void AudioTrack_Click(object sender, RoutedEventArgs e) => AudioTrackCycleRequested?.Invoke();
    private void SubTrack_Click(object sender, RoutedEventArgs e) => SubTrackCycleRequested?.Invoke();

    private void HudSeekSlider_MouseDown(object sender, MouseButtonEventArgs e) => _isUserSeeking = true;
    private void HudSeekSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _isUserSeeking = false;
        SeekRequested?.Invoke(HudSeekSlider.Value);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) => KeyForwarded?.Invoke(e);
}
