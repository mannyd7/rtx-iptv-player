using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RtxIptvPlayer.Services;

namespace RtxIptvPlayer.Dialogs;

public partial class YouTubeDualPassDialog : Window
{
    private CancellationTokenSource? _cts;
    private bool _isRunning;
    private PerspectiveQuad? _perspectiveQuad;

    public string? OutputVideoPath { get; private set; }
    public bool WasPass2Baked { get; private set; }

    public YouTubeDualPassDialog(string? prefillYouTubeUrl = null, string? prefillLocalPath = null, bool defaultHdr = false)
    {
        InitializeComponent();
        BakeHdrCheck.IsChecked = defaultHdr;

        if (!string.IsNullOrWhiteSpace(prefillYouTubeUrl) && YouTubeService.IsYouTubeUrl(prefillYouTubeUrl))
        {
            YouTubeUrlBox.Text = prefillYouTubeUrl.Trim();
            YouTubeModeRadio.IsChecked = true;
        }
        else if (!string.IsNullOrWhiteSpace(prefillLocalPath) && File.Exists(prefillLocalPath))
        {
            LocalPathBox.Text = prefillLocalPath;
            LocalModeRadio.IsChecked = true;
        }

        Loaded += (_, _) =>
        {
            if (YouTubeModeRadio.IsChecked == true)
                YouTubeUrlBox.Focus();
            else
                LocalPathBox.Focus();
        };
    }

    private void SourceMode_Changed(object sender, RoutedEventArgs e)
    {
        if (YouTubeInputPanel == null || LocalInputPanel == null) return;
        bool yt = YouTubeModeRadio.IsChecked == true;
        YouTubeInputPanel.Visibility = yt ? Visibility.Visible : Visibility.Collapsed;
        LocalInputPanel.Visibility = yt ? Visibility.Collapsed : Visibility.Visible;
        if (yt)
            SetPerspectiveQuad(null);
    }

    private void LocalPathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Clear stale corner coordinates if the user chooses a different file
        if (_perspectiveQuad != null)
            SetPerspectiveQuad(null);
    }

    private void BakePass2_Changed(object sender, RoutedEventArgs e)
    {
        if (Pass2SubOptions == null) return;
        bool bake = BakePass2Check.IsChecked == true;
        Pass2SubOptions.IsEnabled = bake;
        Pass2SubOptions.Opacity = bake ? 1.0 : 0.45;
    }

    private void TournamentPreset_Click(object sender, RoutedEventArgs e)
    {
        LocalModeRadio.IsChecked = true;
        SelectComboByTag(StabilizeCombo, nameof(StabilizeMode.TripodLock));
        SelectComboByTag(AudioCleanupCombo, nameof(AudioCleanupMode.BalancedCrowdHum));
        SelectComboByTag(GpuDenoiseCombo, nameof(GpuDenoiseMode.Light));
        SelectComboByTag(ColorRecoveryCombo, nameof(ScreenColorRecoveryMode.ScreenProjector));
        DeflickerCheck.IsChecked = true;
        EnableAi60Check.IsChecked = true;
        BakePass2Check.IsChecked = true;
        SelectComboByTag(BakeScaleCombo, "2.0");
    }

    private void DarkCamPreset_Click(object sender, RoutedEventArgs e)
    {
        LocalModeRadio.IsChecked = true;
        SelectComboByTag(StabilizeCombo, nameof(StabilizeMode.Gentle));
        SelectComboByTag(AudioCleanupCombo, nameof(AudioCleanupMode.BalancedCrowdHum));
        SelectComboByTag(GpuDenoiseCombo, nameof(GpuDenoiseMode.Medium));
        SelectComboByTag(ColorRecoveryCombo, nameof(ScreenColorRecoveryMode.DarkRoomCam));
        DeflickerCheck.IsChecked = true;
        EnableAi60Check.IsChecked = false; // Keeps native 24fps cinema cadence by default
        BakePass2Check.IsChecked = true;
        SelectComboByTag(BakeScaleCombo, "2.0");
    }

    private void StraightenScreen_Click(object sender, RoutedEventArgs e)
    {
        var path = LocalPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            MessageBox.Show(this, "Please select a local video file first before straightening its corners.",
                "Select Video File", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new PerspectivePickerDialog(path, _perspectiveQuad) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            SetPerspectiveQuad(dlg.Cleared ? null : dlg.ResultQuad);
        }
    }

    private void SetPerspectiveQuad(PerspectiveQuad? quad)
    {
        _perspectiveQuad = quad;
        if (PerspectiveStatusText != null)
            PerspectiveStatusText.Text = quad != null ? "✓ 4-Corner Straighten Set" : string.Empty;
    }

    private void BrowseLocal_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Local or Recorded Video Clip",
            InitialDirectory = Directory.Exists(YouTubeService.OutputRootDir)
                ? YouTubeService.OutputRootDir
                : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Filter = "Video Files (*.mp4;*.mkv;*.mov;*.ts;*.webm;*.avi;*.m4v)|*.mp4;*.mkv;*.mov;*.ts;*.webm;*.avi;*.m4v|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
            LocalPathBox.Text = dlg.FileName;
    }

    private void BrowseSaveAs_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(YouTubeService.OutputRootDir);
        var dlg = new SaveFileDialog
        {
            Title = "Save Enhanced Clip As",
            InitialDirectory = YouTubeService.OutputRootDir,
            Filter = "MP4 Video (*.mp4)|*.mp4",
            DefaultExt = ".mp4",
            FileName = $"clip_enhanced_{DateTime.Now:yyyyMMdd_HHmmss}.mp4"
        };

        if (dlg.ShowDialog(this) == true)
            SaveAsPathBox.Text = dlg.FileName;
    }

    private void OpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(YouTubeService.OutputRootDir);
        Process.Start(new ProcessStartInfo
        {
            FileName = YouTubeService.OutputRootDir,
            UseShellExecute = true
        });
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_isRunning && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isRunning || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0 && File.Exists(files[0]))
        {
            LocalModeRadio.IsChecked = true;
            LocalPathBox.Text = files[0];
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;

        bool isYt = YouTubeModeRadio.IsChecked == true;
        string input = isYt ? YouTubeUrlBox.Text.Trim() : LocalPathBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(input))
        {
            MessageBox.Show(this,
                isYt ? "Please paste a YouTube URL." : "Please select or drag & drop a local video file.",
                "Missing Input", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (isYt && !YouTubeService.IsYouTubeUrl(input))
        {
            MessageBox.Show(this,
                "Please enter a valid YouTube link (youtube.com or youtu.be).",
                "Invalid YouTube URL", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        StabilizeMode stabMode = ParseComboEnum<StabilizeMode>(StabilizeCombo);
        AudioCleanupMode audioMode = ParseComboEnum<AudioCleanupMode>(AudioCleanupCombo);
        GpuDenoiseMode denoiseMode = ParseComboEnum<GpuDenoiseMode>(GpuDenoiseCombo);
        ScreenColorRecoveryMode colorMode = ParseComboEnum<ScreenColorRecoveryMode>(ColorRecoveryCombo);
        bool deflicker = DeflickerCheck.IsChecked == true;
        bool enableAi60 = EnableAi60Check.IsChecked == true;
        bool bakePass2 = BakePass2Check.IsChecked == true;

        bool anyCleanup = stabMode != StabilizeMode.Off || audioMode != AudioCleanupMode.Off ||
                          denoiseMode != GpuDenoiseMode.Off || colorMode != ScreenColorRecoveryMode.Off ||
                          deflicker || _perspectiveQuad != null;

        if (!isYt && !anyCleanup && !enableAi60 && !bakePass2)
        {
            MessageBox.Show(this,
                "Please enable at least one cleanup or enhancement option.",
                "No Enhancements Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int maxHeight = 1080;
        if (QualityCombo.SelectedItem is ComboBoxItem item &&
            int.TryParse(item.Tag?.ToString(), out int parsedH))
        {
            maxHeight = parsedH;
        }

        double bakeScale = 2.0;
        if (BakeScaleCombo.SelectedItem is ComboBoxItem scaleItem &&
            double.TryParse(scaleItem.Tag?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedScale))
        {
            bakeScale = parsedScale;
        }

        bool bakeHdr = BakeHdrCheck.IsChecked == true;
        string? customOut = string.IsNullOrWhiteSpace(SaveAsPathBox.Text) ? null : SaveAsPathBox.Text.Trim();
        if (customOut != null && !customOut.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            customOut += ".mp4";

        var req = new DualPassRequest(
            Input: input,
            IsYouTubeUrl: isYt,
            MaxHeight: maxHeight,
            ClipStart: ClipStartBox.Text.Trim(),
            ClipEnd: ClipEndBox.Text.Trim(),
            KeepSourceDownload: false,
            EnableAi60fps: enableAi60,
            BakePass2Vsr: bakePass2,
            VsrScale: bakeScale,
            BakeRtxHdr: bakeHdr,
            Stabilize: stabMode,
            AudioCleanup: audioMode,
            GpuDenoise: denoiseMode,
            ColorRecovery: colorMode,
            EnableDeflicker: deflicker,
            Perspective: isYt ? null : _perspectiveQuad,
            CustomOutputPath: customOut);

        SetRunningState(true);
        _cts = new CancellationTokenSource();

        var progress = new Progress<DualPassProgress>(p =>
        {
            StageText.Text = p.Stage;
            DetailText.Text = p.Detail;
            ProgressBar.IsIndeterminate = p.IsIndeterminate;
            if (p.Percent.HasValue)
                ProgressBar.Value = Math.Clamp(p.Percent.Value, 0, 100);
        });

        try
        {
            OutputVideoPath = await YouTubeService.RunDualPassAsync(req, progress, _cts.Token);
            WasPass2Baked = bakePass2;
            _isRunning = false;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            StageText.Text = "Cancelled";
            DetailText.Text = "Processing was cancelled.";
            ProgressBar.IsIndeterminate = false;
            SetRunningState(false);
        }
        catch (Exception ex)
        {
            ProgressBar.IsIndeterminate = false;
            StageText.Text = "Error";
            DetailText.Text = ex.Message;
            SetRunningState(false);
            MessageBox.Show(this, ex.Message, "Enhancer Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetRunningState(bool running)
    {
        _isRunning = running;
        StartBtn.IsEnabled = !running;
        TournamentPresetBtn.IsEnabled = !running;
        DarkCamPresetBtn.IsEnabled = !running;
        YouTubeInputPanel.IsEnabled = !running;
        LocalInputPanel.IsEnabled = !running;
        CleanupOptionsPanel.IsEnabled = !running;
        ExportOptionsPanel.IsEnabled = !running;
        YouTubeModeRadio.IsEnabled = !running;
        LocalModeRadio.IsEnabled = !running;
        ProgressPanel.Visibility = Visibility.Visible;
        CancelBtn.Content = running ? "Cancel" : "Close";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning)
            _cts?.Cancel();
        else
            DialogResult = false;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isRunning)
            _cts?.Cancel();
    }

    private static T ParseComboEnum<T>(ComboBox combo) where T : struct, Enum
    {
        if (combo.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<T>(item.Tag?.ToString(), out var val))
        {
            return val;
        }
        return default;
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }
}
