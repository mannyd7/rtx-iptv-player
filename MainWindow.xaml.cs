using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RtxIptvPlayer.Dialogs;
using RtxIptvPlayer.Helpers;
using RtxIptvPlayer.Models;
using RtxIptvPlayer.Mpv;
using RtxIptvPlayer.Services;

namespace RtxIptvPlayer;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly MpvController _mpv = new();
    private readonly RecordingService _recorder;
    private readonly JellyfinService _jellyfin;
    private readonly List<Channel> _allChannels = new();
    private readonly ObservableCollection<Channel> _filteredChannels = new();
    private readonly ObservableCollection<JellyfinItem> _jellyfinItems = new();
    private readonly ObservableCollection<PartyMemberInfo> _partyMembers = new();
    private readonly ObservableCollection<ChatMessageItem> _chatMessages = new();
    private readonly Stack<(string Title, List<JellyfinItem> Items)> _jfNavStack = new();
    private readonly Queue<string> _logLines = new();
    private readonly DispatcherTimer _hudPollTimer;
    private readonly DispatcherTimer _recUiTimer;
    private readonly DispatcherTimer _jfSearchDebounceTimer;
    private readonly DispatcherTimer _jfProgressTimer;

    private WatchPartyServer? _partyServer;
    private QuickTunnelService? _quickTunnel;
    private readonly WatchPartyClient _partyClient = new();
    private string _activeRightDrawerTab = "Settings";
    private string? _lastPartyMediaKey;
    private DateTime _suppressLocalSeekUntilUtc = DateTime.MinValue;
    private DateTime _lastStatusReportUtc = DateTime.MinValue;
    private bool _isApplyingPartySync;
    private bool _isLoadingPartyMedia;
    private string? _activeMediaKind;
    private string? _activeOriginalInputUrl;
    private string? _activeDisplayTitle;

    private FullscreenHudWindow? _hudWindow;
    private Win32Helper.POINT _lastCursorPos;
    private DateTime _lastMouseMoveUtc = DateTime.MinValue;
    private DateTime _lastFullscreenToggleUtc = DateTime.MinValue;
    private bool _lastPausedState;
    private double _lastTimePos;
    private double _lastDuration;
    private bool _isUserSeeking;
    private bool _lastSeekable;
    private string? _activeResolvedVideoUrl;
    private string? _activeResolvedAudioUrl;
    private string? _activeUserAgent;
    private CancellationTokenSource? _ytResolveCts;
    private JellyfinPlaybackSession? _activeJellyfinSession;
    private List<JellyfinItem>? _activeJellyfinEpisodeList;
    private bool _jellyfinLibrariesLoaded;

    private bool _suppressUiEvents;
    private bool _isSidebarVisible = true;
    private bool _isVsrDrawerOpen;
    private bool _isFullscreen;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;
    private Rect _savedNormalBounds;
    private Channel? _activeChannel;

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsStore.Load();
        _jellyfin = new JellyfinService(_settings.Jellyfin);
        _recorder = new RecordingService(_mpv);
        _recorder.RecordingStateChanged += (recording, path) =>
            Dispatcher.BeginInvoke(() => UpdateRecordUi(recording, path));
        ChannelList.ItemsSource = _filteredChannels;
        JellyfinItemList.ItemsSource = _jellyfinItems;
        PartyMembersList.ItemsSource = _partyMembers;
        ChatMessagesList.ItemsSource = _chatMessages;

        App.ExternalUriReceived += uri => Dispatcher.BeginInvoke(async () => await HandleExternalProtocolUriAsync(uri));

        _partyClient.SyncReceived += msg => Dispatcher.BeginInvoke(async () => await HandlePartySyncAsync(msg));
        _partyClient.ChatReceived += msg => Dispatcher.BeginInvoke(() => AppendChatMessage(msg));
        _partyClient.MembersUpdated += list => Dispatcher.BeginInvoke(() => UpdatePartyMembers(list));
        _partyClient.Disconnected += reason => Dispatcher.BeginInvoke(() => HandlePartyDisconnected(reason));

        _hudPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _hudPollTimer.Tick += HudPollTimer_Tick;

        _recUiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _recUiTimer.Tick += (_, _) =>
        {
            if (_recorder.IsRecording)
                UpdateRecordUi(true, _recorder.ActiveOutputPath);
        };

        _jfSearchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _jfSearchDebounceTimer.Tick += async (_, _) =>
        {
            _jfSearchDebounceTimer.Stop();
            await ExecuteJellyfinSearchAsync();
        };

        _jfProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _jfProgressTimer.Tick += async (_, _) =>
        {
            if (_activeJellyfinSession != null)
                await _jellyfin.ReportPlaybackProgressAsync(_activeJellyfinSession, _lastTimePos, _lastPausedState);
        };

        StreamUrlBox.TextChanged += (_, _) =>
            StreamUrlPlaceholder.Visibility = string.IsNullOrEmpty(StreamUrlBox.Text)
                ? Visibility.Visible : Visibility.Collapsed;

        // Wire MpvHost & libmpv native events
        VideoHost.HandleReady += OnVideoHostHandleReady;
        VideoHost.VideoDoubleClicked += () => Dispatcher.BeginInvoke(ToggleFullscreenDebounced);
        VideoHost.VideoClicked += () => Dispatcher.BeginInvoke(() => Keyboard.ClearFocus());
        _mpv.VideoDoubleClicked += () => Dispatcher.BeginInvoke(ToggleFullscreenDebounced);
        _mpv.VideoClicked += () => Dispatcher.BeginInvoke(() => Keyboard.ClearFocus());
        _mpv.PlaybackEndedNaturally += () => Dispatcher.BeginInvoke(async () => await OnPlaybackEndedNaturallyAsync());

        // Wire MpvController events
        _mpv.TelemetryChanged += t => Dispatcher.BeginInvoke(() => ApplyTelemetry(t));
        _mpv.LogReceived += line => Dispatcher.BeginInvoke(() => AppendLog(line));
        _mpv.StreamError += err => Dispatcher.BeginInvoke(() =>
        {
            TelemetryText.Text = err;
            TelemetryText.Foreground = (Brush)FindResource("DangerRedBrush");
        });

        InitializeUiFromSettings();

        Loaded += async (_, _) =>
        {
            UpdateDisplayHeightToMpv();
            if (!string.IsNullOrWhiteSpace(App.StartupArgument))
            {
                var arg = App.StartupArgument.Trim();
                if (arg.StartsWith("rtxiptv://", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleExternalProtocolUriAsync(arg);
                }
                else if (File.Exists(arg) && (arg.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) ||
                                              arg.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)))
                {
                    await LoadPlaylistAsync(Path.GetFileNameWithoutExtension(arg), arg, isUrl: false, saveSource: true);
                }
                else
                {
                    StreamUrlBox.Text = arg;
                    await PlayDirectUrlAsync();
                }
            }
            else
            {
                await TryAutoLoadLastPlaylistAsync();
            }

            ApplySidebarTab(_settings.ActiveSidebarTab, save: false);
            if (_settings.ActiveSidebarTab == "Jellyfin" && _jellyfin.IsSignedIn)
                await LoadJellyfinLibrariesAsync();

            if (_settings.AutoCheckUpdates)
                _ = CheckForUpdatesAsync(silentIfUpToDate: true);
        };

        LocationChanged += (_, _) => UpdateDisplayHeightToMpv();
        SizeChanged += (_, _) => UpdateDisplayHeightToMpv();
    }

    private void InitializeUiFromSettings()
    {
        _suppressUiEvents = true;
        try
        {
            VolumeSlider.Value = Math.Clamp(_settings.Volume, 0, 150);
            VolumeText.Text = $"{VolumeSlider.Value:0}%";
            MuteBtn.Content = _settings.Muted ? "🔇" : "🔊";

            SelectComboByTag(VsrModeCombo, _settings.VsrMode.ToString());
            SelectComboByTag(VsrScaleCombo, _settings.VsrScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            SelectComboByTag(DeintCombo, _settings.Deinterlace.ToString());
            SelectComboByTag(FrameRateCombo, _settings.FrameRate.ToString());
            SelectComboByTag(ShaderUpscalerCombo, _settings.ShaderUpscaler.ToString());
            RtxHdrCheck.IsChecked = _settings.RtxHdrEnabled;

            QuickVsrToggle.IsChecked = _settings.VsrMode != VsrActivationMode.Off;
            QuickHdrToggle.IsChecked = _settings.RtxHdrEnabled;
            FullscreenChatToastCheck.IsChecked = _settings.WatchParty.ShowFullscreenChatToasts;
            AppVersionText.Text = $"v{UpdateService.CurrentVersion}";
            GitHubRepoBox.Text = UpdateService.ResolveEffectiveRepo(_settings.GitHubUpdateRepo);
            if (!string.IsNullOrWhiteSpace(GitHubRepoBox.Text))
                UpdateStatusText.Text = $"OTA repo: github.com/{GitHubRepoBox.Text}";
            UpdateFpsButtonLabel();

            RefreshPlaylistCombo();

            if (_settings.RecentUrls.Count > 0)
                StreamUrlBox.Text = _settings.RecentUrls[0];
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void OnVideoHostHandleReady(IntPtr hwnd)
    {
        try
        {
            int displayH = GetCurrentPhysicalDisplayHeight();
            _mpv.Initialize(hwnd, _settings, displayH);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"Failed to initialize libmpv-2.dll:\n\n{ex.Message}",
                "Engine Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private int GetCurrentPhysicalDisplayHeight()
    {
        var source = PresentationSource.FromVisual(this);
        double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        return Math.Max(720, (int)Math.Round(SystemParameters.PrimaryScreenHeight * dpiY));
    }

    private void UpdateDisplayHeightToMpv()
    {
        if (!_mpv.IsInitialized) return;
        _mpv.UpdateDisplayHeight(GetCurrentPhysicalDisplayHeight());
    }

    // ==================== PLAYBACK ACTIONS ====================

    private async void PlayDirectUrl_Click(object sender, RoutedEventArgs e) => await PlayDirectUrlAsync();

    private async void StreamUrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await PlayDirectUrlAsync();
        }
    }

    private async Task PlayDirectUrlAsync()
    {
        var url = StreamUrlBox.Text.Trim();
        if (string.IsNullOrEmpty(url)) return;

        await EndActiveJellyfinSessionAsync();

        if (_recorder.IsRecording)
            _recorder.StopRecording();

        if (_activeChannel != null)
        {
            _activeChannel.IsPlaying = false;
            _activeChannel = null;
        }

        RecordRecentUrl(url);

        if (YouTubeService.IsYouTubeUrl(url))
        {
            _ytResolveCts?.Cancel();
            _ytResolveCts = new CancellationTokenSource();
            var ct = _ytResolveCts.Token;

            NowPlayingTitle.Text = "Resolving YouTube stream...";
            TelemetryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            TelemetryText.Text = "Fetching best 1080p stream via yt-dlp...";

            try
            {
                var resolved = await YouTubeService.ResolveStreamAsync(url, maxHeight: 1080, ct);
                if (ct.IsCancellationRequested) return;

                _activeResolvedVideoUrl = resolved.VideoUrl;
                _activeResolvedAudioUrl = resolved.AudioUrl;
                _activeUserAgent = null;
                _activeMediaKind = "youtube";
                _activeOriginalInputUrl = url;
                _activeDisplayTitle = resolved.Title;

                NowPlayingTitle.Text = $"▶ YouTube: {resolved.Title}";
                TelemetryText.Text = $"Starting {resolved.Height}p ({resolved.Fps:0.#} fps)...";
                _mpv.PlayUrl(resolved.VideoUrl, audioUrl: resolved.AudioUrl);

                if (!_isLoadingPartyMedia && _partyServer?.IsRunning == true)
                    _partyServer.SetUrlMedia("youtube", url, resolved.Title, resolved.VideoUrl, resolved.AudioUrl);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                TelemetryText.Foreground = (Brush)FindResource("DangerRedBrush");
                TelemetryText.Text = $"YouTube error: {ex.Message}";
            }
            return;
        }

        bool isLocalFile = File.Exists(url);
        _activeResolvedVideoUrl = url;
        _activeResolvedAudioUrl = null;
        _activeUserAgent = null;
        _activeMediaKind = isLocalFile ? "local" : "url";
        _activeOriginalInputUrl = url;
        _activeDisplayTitle = isLocalFile ? Path.GetFileName(url) : url;

        NowPlayingTitle.Text = _activeDisplayTitle;
        TelemetryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        TelemetryText.Text = "Connecting to stream...";
        _mpv.PlayUrl(url);

        if (!_isLoadingPartyMedia && _partyServer?.IsRunning == true)
        {
            if (isLocalFile)
                _partyServer.SetLocalFileMedia(url, _activeDisplayTitle);
            else
                _partyServer.SetUrlMedia("url", url, _activeDisplayTitle);
        }
    }

    private async void PlayChannel(Channel channel)
    {
        await EndActiveJellyfinSessionAsync();

        if (_recorder.IsRecording)
            _recorder.StopRecording();

        if (_activeChannel != null)
            _activeChannel.IsPlaying = false;

        _activeChannel = channel;
        channel.IsPlaying = true;

        _activeResolvedVideoUrl = channel.Url;
        _activeResolvedAudioUrl = null;
        _activeUserAgent = channel.UserAgent;
        _activeMediaKind = "url";
        _activeOriginalInputUrl = channel.Url;
        _activeDisplayTitle = channel.Name;

        StreamUrlBox.Text = channel.Url;
        NowPlayingTitle.Text = $"{channel.Name}  •  {channel.Group}";
        TelemetryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        TelemetryText.Text = "Connecting to channel...";

        _mpv.PlayUrl(channel.Url, channel.UserAgent, channel.Referrer);

        if (!_isLoadingPartyMedia && _partyServer?.IsRunning == true)
            _partyServer.SetUrlMedia("url", channel.Url, channel.Name);
    }

    private void OpenDualPass_Click(object sender, RoutedEventArgs e)
    {
        var currentUrl = StreamUrlBox.Text.Trim();
        var prefillYt = YouTubeService.IsYouTubeUrl(currentUrl) ? currentUrl : null;
        var prefillLocal = _recorder.LastCompletedPath ?? (File.Exists(currentUrl) ? currentUrl : null);

        var dlg = new YouTubeDualPassDialog(prefillYt, prefillLocal, _settings.RtxHdrEnabled) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.OutputVideoPath) && File.Exists(dlg.OutputVideoPath))
        {
            // Switch to Native FPS (file is already 60fps AI); if Pass 2 was baked, AutoBelowDisplay avoids double-upscaling!
            _settings.FrameRate = FrameRateMode.Native;
            if (!dlg.WasPass2Baked && _settings.VsrMode == VsrActivationMode.Off)
                _settings.VsrMode = VsrActivationMode.AutoBelowDisplay;

            _suppressUiEvents = true;
            SelectComboByTag(FrameRateCombo, _settings.FrameRate.ToString());
            SelectComboByTag(VsrModeCombo, _settings.VsrMode.ToString());
            QuickVsrToggle.IsChecked = _settings.VsrMode != VsrActivationMode.Off;
            UpdateFpsButtonLabel();
            _suppressUiEvents = false;

            _mpv.UpdateVsrSettings(
                _settings.VsrMode,
                _settings.VsrScale,
                _settings.RtxHdrEnabled,
                _settings.Deinterlace,
                _settings.FrameRate,
                _settings.ShaderUpscaler);
            SettingsStore.Save(_settings);

            _activeResolvedVideoUrl = dlg.OutputVideoPath;
            _activeResolvedAudioUrl = null;
            _activeUserAgent = null;
            StreamUrlBox.Text = dlg.OutputVideoPath;
            NowPlayingTitle.Text = dlg.WasPass2Baked
                ? $"⚡ Saved Baked 60fps + RTX VSR: {Path.GetFileName(dlg.OutputVideoPath)}"
                : $"⚡ Dual-Pass 60fps + Live RTX VSR: {Path.GetFileName(dlg.OutputVideoPath)}";
            _mpv.PlayUrl(dlg.OutputVideoPath);
            _mpv.ShowOsdMessage(dlg.WasPass2Baked
                ? $"Saved Baked 4K 60fps RTX VSR Clip: {Path.GetFileName(dlg.OutputVideoPath)}"
                : "Pass 2 Active: AI 60fps Clip + Live NVIDIA RTX VSR", 3500);
        }
    }

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder.IsRecording)
        {
            var saved = _recorder.StopRecording();
            if (!string.IsNullOrEmpty(saved))
                _mpv.ShowOsdMessage($"Recording saved: {Path.GetFileName(saved)}", 3000);
            return;
        }

        if (string.IsNullOrWhiteSpace(_activeResolvedVideoUrl))
        {
            MessageBox.Show(this,
                "Start playing an IPTV stream or YouTube clip before recording.",
                "Nothing Playing", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var title = _activeChannel?.Name ?? NowPlayingTitle.Text.Replace("▶ YouTube:", "").Trim();
            var path = _recorder.StartRecording(title, _activeResolvedVideoUrl, _activeResolvedAudioUrl, _activeUserAgent);
            _mpv.ShowOsdMessage($"● Recording started: {Path.GetFileName(path)}", 2500);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not start recording:\n\n{ex.Message}",
                "Recording Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private string GetRecordButtonLabel()
    {
        if (!_recorder.IsRecording) return "● Rec";
        var el = _recorder.Elapsed;
        return el.TotalHours >= 1
            ? $"■ {el:hh\\:mm\\:ss}"
            : $"■ {el:mm\\:ss}";
    }

    private void UpdateRecordUi(bool isRecording, string? path)
    {
        var label = GetRecordButtonLabel();
        RecordBtn.Content = label;
        if (isRecording)
        {
            RecordBtn.Background = new SolidColorBrush(Color.FromRgb(64, 18, 22));
            RecordBtn.BorderBrush = (Brush)FindResource("DangerRedBrush");
            RecordBtn.Foreground = new SolidColorBrush(Color.FromRgb(255, 115, 115));
            if (!_recUiTimer.IsEnabled) _recUiTimer.Start();
        }
        else
        {
            _recUiTimer.Stop();
            RecordBtn.Background = (Brush)FindResource("BgCardBrush");
            RecordBtn.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
            RecordBtn.Foreground = (Brush)FindResource("TextPrimaryBrush");
        }
        SyncHudState();
    }

    private void SeekSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isUserSeeking = true;
    }

    private void SeekSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _isUserSeeking = false;
        double target = SeekSlider.Value;
        _mpv.SeekTo(target);
        if (_activeJellyfinSession != null)
            _ = _jellyfin.ReportPlaybackProgressAsync(_activeJellyfinSession, target, _lastPausedState);
        NotifyPartyControl("seek", target, _lastPausedState);
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "00:00";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    private void RecordRecentUrl(string url)
    {
        _settings.RecentUrls.RemoveAll(u => string.Equals(u, url, StringComparison.OrdinalIgnoreCase));
        _settings.RecentUrls.Insert(0, url);
        if (_settings.RecentUrls.Count > 20)
            _settings.RecentUrls.RemoveRange(20, _settings.RecentUrls.Count - 20);
        SettingsStore.Save(_settings);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        bool nextPaused = !_lastPausedState;
        _mpv.SetPause(nextPaused);
        NotifyPartyControl(nextPaused ? "pause" : "play", _lastTimePos, nextPaused);
    }
    private void Reconnect_Click(object sender, RoutedEventArgs e) => _mpv.ReloadCurrent();
    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        await EndActiveJellyfinSessionAsync();
        if (_recorder.IsRecording)
            _recorder.StopRecording();
        _mpv.Stop();
        SeekBarRow.Visibility = Visibility.Collapsed;
        NowPlayingTitle.Text = "Stopped";
    }

    private void AudioTrack_Click(object sender, RoutedEventArgs e) => _mpv.CycleAudioTrack();
    private void SubTrack_Click(object sender, RoutedEventArgs e) => _mpv.CycleSubtitleTrack();

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        _settings.Muted = !_settings.Muted;
        MuteBtn.Content = _settings.Muted ? "🔇" : "🔊";
        _mpv.SetMute(_settings.Muted);
        SyncHudState();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText == null) return;
        VolumeText.Text = $"{e.NewValue:0}%";
        if (_suppressUiEvents) return;

        _settings.Volume = e.NewValue;
        _mpv.SetVolume(e.NewValue);
        SyncHudState();
    }

    // ==================== PLAYLIST & CHANNEL MANAGEMENT ====================

    private async void OpenLocalFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open Local Video File",
            Filter = "Video Files (*.mp4;*.mkv;*.mov;*.ts;*.webm;*.avi;*.m4v)|*.mp4;*.mkv;*.mov;*.ts;*.webm;*.avi;*.m4v|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            StreamUrlBox.Text = dlg.FileName;
            await PlayDirectUrlAsync();
        }
    }

    private async void OpenM3uFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open M3U / M3U8 Playlist",
            Filter = "M3U Playlists (*.m3u;*.m3u8)|*.m3u;*.m3u8|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            await LoadPlaylistAsync(
                name: Path.GetFileNameWithoutExtension(dlg.FileName),
                location: dlg.FileName,
                isUrl: false,
                saveSource: true);
        }
    }

    private async void OpenM3uUrl_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new M3uUrlDialog { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var url = dlg.PlaylistUrl;
            var name = string.IsNullOrWhiteSpace(dlg.PlaylistName)
                ? (Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "Remote Playlist")
                : dlg.PlaylistName;

            await LoadPlaylistAsync(name, url, isUrl: true, saveSource: true);
        }
    }

    private async Task TryAutoLoadLastPlaylistAsync()
    {
        if (string.IsNullOrWhiteSpace(_settings.LastPlaylistLocation))
            return;

        var src = _settings.SavedPlaylists.FirstOrDefault(p =>
            string.Equals(p.Location, _settings.LastPlaylistLocation, StringComparison.OrdinalIgnoreCase));
        if (src != null)
        {
            await LoadPlaylistAsync(src.Name, src.Location, src.IsUrl, saveSource: false);
        }
    }

    private async Task LoadPlaylistAsync(string name, string location, bool isUrl, bool saveSource)
    {
        ChannelCountText.Text = "Loading playlist...";
        try
        {
            var parsed = isUrl
                ? await M3uParser.LoadFromUrlAsync(location, _settings.DefaultUserAgent)
                : await M3uParser.LoadFromFileAsync(location);

            _allChannels.Clear();
            foreach (var ch in parsed)
            {
                ch.IsFavorite = _settings.FavoriteUrls.Contains(ch.Url);
                _allChannels.Add(ch);
            }

            if (saveSource)
            {
                var existing = _settings.SavedPlaylists.FirstOrDefault(p =>
                    string.Equals(p.Location, location, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.Name = name;
                    existing.LastLoadedUtc = DateTime.UtcNow;
                }
                else
                {
                    _settings.SavedPlaylists.Insert(0, new PlaylistSource
                    {
                        Name = name,
                        Location = location,
                        IsUrl = isUrl,
                        LastLoadedUtc = DateTime.UtcNow
                    });
                }
            }

            _settings.LastPlaylistLocation = location;
            SettingsStore.Save(_settings);

            RefreshPlaylistCombo(location);
            PopulateGroups();
            ApplyChannelFilter();

            if (!_isSidebarVisible && !_isFullscreen)
                ToggleSidebar();
        }
        catch (Exception ex)
        {
            ChannelCountText.Text = "Failed to load playlist";
            MessageBox.Show(this,
                $"Could not load playlist:\n\n{ex.Message}",
                "Playlist Load Error",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void RefreshPlaylistCombo(string? selectLocation = null)
    {
        _suppressUiEvents = true;
        try
        {
            PlaylistCombo.ItemsSource = null;
            PlaylistCombo.ItemsSource = _settings.SavedPlaylists;

            var target = selectLocation ?? _settings.LastPlaylistLocation;
            if (!string.IsNullOrEmpty(target))
            {
                var match = _settings.SavedPlaylists.FirstOrDefault(p =>
                    string.Equals(p.Location, target, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    PlaylistCombo.SelectedItem = match;
            }
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private async void PlaylistCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (PlaylistCombo.SelectedItem is PlaylistSource src)
            await LoadPlaylistAsync(src.Name, src.Location, src.IsUrl, saveSource: false);
    }

    private async void ReloadPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistCombo.SelectedItem is PlaylistSource src)
            await LoadPlaylistAsync(src.Name, src.Location, src.IsUrl, saveSource: false);
    }

    private void RemovePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistCombo.SelectedItem is not PlaylistSource src) return;
        _settings.SavedPlaylists.Remove(src);
        if (string.Equals(_settings.LastPlaylistLocation, src.Location, StringComparison.OrdinalIgnoreCase))
            _settings.LastPlaylistLocation = _settings.SavedPlaylists.FirstOrDefault()?.Location;

        SettingsStore.Save(_settings);
        _allChannels.Clear();
        _filteredChannels.Clear();
        GroupCombo.Items.Clear();
        ChannelCountText.Text = "No playlist loaded";
        RefreshPlaylistCombo();
    }

    private void PopulateGroups()
    {
        _suppressUiEvents = true;
        try
        {
            GroupCombo.Items.Clear();
            GroupCombo.Items.Add("All Channels");
            GroupCombo.Items.Add("★ Favorites");

            var groups = _allChannels
                .Select(c => c.Group)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g, StringComparer.OrdinalIgnoreCase);

            foreach (var g in groups)
                GroupCombo.Items.Add(g);

            GroupCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible : Visibility.Collapsed;
        ApplyChannelFilter();
    }

    private void GroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        ApplyChannelFilter();
    }

    private void ApplyChannelFilter()
    {
        var query = SearchBox.Text.Trim();
        var selectedGroup = GroupCombo.SelectedItem as string ?? "All Channels";

        IEnumerable<Channel> q = _allChannels;

        if (selectedGroup == "★ Favorites")
            q = q.Where(c => c.IsFavorite);
        else if (selectedGroup != "All Channels")
            q = q.Where(c => string.Equals(c.Group, selectedGroup, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(query))
        {
            q = q.Where(c =>
                c.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Group.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        _filteredChannels.Clear();
        foreach (var ch in q)
            _filteredChannels.Add(ch);

        ChannelCountText.Text = _allChannels.Count == 0
            ? "No playlist loaded"
            : $"{_filteredChannels.Count:N0} / {_allChannels.Count:N0} channels";
    }

    private void ChannelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChannelList.SelectedItem is Channel ch && ch != _activeChannel)
            PlayChannel(ch);
    }

    private void ChannelList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ChannelList.SelectedItem is Channel ch)
            PlayChannel(ch);
    }

    private void FavoriteChannel_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is Channel ch)
        {
            ch.IsFavorite = !ch.IsFavorite;
            if (ch.IsFavorite) _settings.FavoriteUrls.Add(ch.Url);
            else _settings.FavoriteUrls.Remove(ch.Url);
            SettingsStore.Save(_settings);

            if ((GroupCombo.SelectedItem as string) == "★ Favorites")
                ApplyChannelFilter();
        }
    }

    // ==================== RTX VSR SETTINGS & TELEMETRY ====================

    private void VsrSetting_Changed(object sender, EventArgs e)
    {
        if (_suppressUiEvents) return;

        if (VsrModeCombo.SelectedItem is ComboBoxItem modeItem &&
            Enum.TryParse<VsrActivationMode>(modeItem.Tag?.ToString(), out var mode))
        {
            _settings.VsrMode = mode;
        }

        if (VsrScaleCombo.SelectedItem is ComboBoxItem scaleItem &&
            double.TryParse(scaleItem.Tag?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var scale))
        {
            _settings.VsrScale = scale;
        }

        if (DeintCombo.SelectedItem is ComboBoxItem deintItem &&
            Enum.TryParse<DeinterlaceMode>(deintItem.Tag?.ToString(), out var deint))
        {
            _settings.Deinterlace = deint;
        }

        if (FrameRateCombo.SelectedItem is ComboBoxItem fpsItem &&
            Enum.TryParse<FrameRateMode>(fpsItem.Tag?.ToString(), out var fpsMode))
        {
            _settings.FrameRate = fpsMode;
        }

        if (ShaderUpscalerCombo.SelectedItem is ComboBoxItem shaderItem &&
            Enum.TryParse<ShaderUpscaleMode>(shaderItem.Tag?.ToString(), out var shaderMode))
        {
            _settings.ShaderUpscaler = shaderMode;
        }

        _settings.RtxHdrEnabled = RtxHdrCheck.IsChecked == true;

        _suppressUiEvents = true;
        QuickVsrToggle.IsChecked = _settings.VsrMode != VsrActivationMode.Off;
        QuickHdrToggle.IsChecked = _settings.RtxHdrEnabled;
        UpdateFpsButtonLabel();
        _suppressUiEvents = false;

        _mpv.UpdateVsrSettings(_settings.VsrMode, _settings.VsrScale, _settings.RtxHdrEnabled, _settings.Deinterlace, _settings.FrameRate, _settings.ShaderUpscaler);
        SettingsStore.Save(_settings);
        SyncHudState();
    }

    private void CycleFrameRate_Click(object sender, RoutedEventArgs e)
    {
        _settings.FrameRate = _settings.FrameRate switch
        {
            FrameRateMode.Native => FrameRateMode.SmoothMotion,
            FrameRateMode.SmoothMotion => _mpv.IsAiRifeAvailable ? FrameRateMode.AiRife60fps : FrameRateMode.Native,
            _ => FrameRateMode.Native
        };

        _suppressUiEvents = true;
        SelectComboByTag(FrameRateCombo, _settings.FrameRate.ToString());
        UpdateFpsButtonLabel();
        _suppressUiEvents = false;

        _mpv.UpdateVsrSettings(_settings.VsrMode, _settings.VsrScale, _settings.RtxHdrEnabled, _settings.Deinterlace, _settings.FrameRate, _settings.ShaderUpscaler);
        _mpv.ShowOsdMessage(_settings.FrameRate switch
        {
            FrameRateMode.SmoothMotion => "Frame Rate: Smooth Motion (GPU + RTX VSR)",
            FrameRateMode.AiRife60fps => "Frame Rate: AI 60fps (RIFE + GPU Neural Shaders)",
            _ => "Frame Rate: Native Stream FPS"
        });
        SettingsStore.Save(_settings);
        SyncHudState();
    }

    private string GetFpsButtonLabel() => _settings.FrameRate switch
    {
        FrameRateMode.SmoothMotion => "FPS: Smooth",
        FrameRateMode.AiRife60fps => "FPS: AI 60",
        _ => "FPS: Native"
    };

    private void UpdateFpsButtonLabel()
    {
        QuickFpsBtn.Content = GetFpsButtonLabel();
        if (_settings.FrameRate == FrameRateMode.AiRife60fps)
        {
            QuickFpsBtn.Background = new SolidColorBrush(Color.FromRgb(18, 43, 66));
            QuickFpsBtn.BorderBrush = (Brush)FindResource("AccentBlueBrush");
            QuickFpsBtn.Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252));
        }
        else if (_settings.FrameRate == FrameRateMode.SmoothMotion)
        {
            QuickFpsBtn.Background = new SolidColorBrush(Color.FromRgb(32, 51, 8));
            QuickFpsBtn.BorderBrush = (Brush)FindResource("NvidiaGreenBrush");
            QuickFpsBtn.Foreground = new SolidColorBrush(Color.FromRgb(180, 240, 60));
        }
        else
        {
            QuickFpsBtn.Background = (Brush)FindResource("BgCardBrush");
            QuickFpsBtn.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
            QuickFpsBtn.Foreground = (Brush)FindResource("TextPrimaryBrush");
        }
    }

    private void QuickVsrToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enable = QuickVsrToggle.IsChecked == true;
        _settings.VsrMode = enable ? VsrActivationMode.AutoBelowDisplay : VsrActivationMode.Off;

        _suppressUiEvents = true;
        SelectComboByTag(VsrModeCombo, _settings.VsrMode.ToString());
        _suppressUiEvents = false;

        _mpv.UpdateVsrSettings(_settings.VsrMode, _settings.VsrScale, _settings.RtxHdrEnabled, _settings.Deinterlace, _settings.FrameRate, _settings.ShaderUpscaler);
        _mpv.ShowOsdMessage(enable ? "RTX Video Super Resolution: ON (Auto)" : "RTX Video Super Resolution: OFF");
        SettingsStore.Save(_settings);
        SyncHudState();
    }

    private void QuickHdrToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.RtxHdrEnabled = QuickHdrToggle.IsChecked == true;

        _suppressUiEvents = true;
        RtxHdrCheck.IsChecked = _settings.RtxHdrEnabled;
        _suppressUiEvents = false;

        _mpv.UpdateVsrSettings(_settings.VsrMode, _settings.VsrScale, _settings.RtxHdrEnabled, _settings.Deinterlace, _settings.FrameRate, _settings.ShaderUpscaler);
        var hdrLabel = _settings.FrameRate == FrameRateMode.AiRife60fps ? "GPU Inverse HDR" : "NVIDIA RTX Video HDR";
        _mpv.ShowOsdMessage(_settings.RtxHdrEnabled ? $"{hdrLabel}: ON" : $"{hdrLabel}: OFF");
        SettingsStore.Save(_settings);
        SyncHudState();
    }

    private void ApplyTelemetry(PlaybackTelemetry t)
    {
        bool pauseChanged = _lastPausedState != t.IsPaused;
        _lastPausedState = t.IsPaused;
        _lastTimePos = t.TimePos;
        _lastDuration = t.Duration;
        _lastSeekable = t.IsSeekable && t.Duration > 5.0;
        PlayPauseBtn.Content = t.IsPaused ? "▶" : "⏸";

        if (pauseChanged && _activeJellyfinSession != null)
            _ = _jellyfin.ReportPlaybackProgressAsync(_activeJellyfinSession, _lastTimePos, _lastPausedState);

        // Keep Watch Party host timeline fresh & report guest status periodically
        if (_partyServer?.IsRunning == true)
        {
            _partyServer.UpdateHostPlaybackState(_lastTimePos, _lastPausedState, broadcastImmediately: false);
        }
        else if (_partyClient.IsConnected && (DateTime.UtcNow - _lastStatusReportUtc).TotalSeconds >= 3.0)
        {
            _lastStatusReportUtc = DateTime.UtcNow;
            string st = t.IsBuffering ? "Buffering" : (t.IsPaused ? "Paused" : "Synced");
            _ = _partyClient.SendStatusAsync(st, 0);
        }

        if (_lastSeekable)
        {
            SeekBarRow.Visibility = Visibility.Visible;
            if (!_isUserSeeking)
            {
                SeekSlider.Maximum = t.Duration;
                SeekSlider.Value = Math.Clamp(t.TimePos, 0, t.Duration);
            }
            TimePosText.Text = FormatTime(t.TimePos);
            DurationText.Text = FormatTime(t.Duration);
        }
        else
        {
            SeekBarRow.Visibility = Visibility.Collapsed;
        }

        // Update RTX VSR Status Pill
        VsrStatusPillText.Text = t.VsrStatusText;
        switch (t.VsrStatus)
        {
            case VsrStatusKind.Active:
                VsrStatusPill.Background = new SolidColorBrush(Color.FromRgb(28, 49, 10));
                VsrStatusPill.BorderBrush = (Brush)FindResource("NvidiaGreenBrush");
                VsrStatusPill.Foreground = new SolidColorBrush(Color.FromRgb(180, 240, 60));
                break;

            case VsrStatusKind.Ai60fpsActive:
                VsrStatusPill.Background = new SolidColorBrush(Color.FromRgb(18, 43, 66));
                VsrStatusPill.BorderBrush = (Brush)FindResource("AccentBlueBrush");
                VsrStatusPill.Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252));
                break;

            case VsrStatusKind.StandbyNativeRes:
                VsrStatusPill.Background = new SolidColorBrush(Color.FromRgb(48, 36, 12));
                VsrStatusPill.BorderBrush = (Brush)FindResource("WarningAmberBrush");
                VsrStatusPill.Foreground = (Brush)FindResource("WarningAmberBrush");
                break;

            case VsrStatusKind.SoftwareDecodeFallback:
                VsrStatusPill.Background = new SolidColorBrush(Color.FromRgb(56, 20, 20));
                VsrStatusPill.BorderBrush = (Brush)FindResource("DangerRedBrush");
                VsrStatusPill.Foreground = (Brush)FindResource("DangerRedBrush");
                break;

            default:
                VsrStatusPill.Background = (Brush)FindResource("BgCardBrush");
                VsrStatusPill.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
                VsrStatusPill.Foreground = (Brush)FindResource("TextSecondaryBrush");
                break;
        }

        // Update Diagnostics Drawer
        DiagGpuText.Text = $"GPU: {t.GpuAdapter}";
        if (t.SourceWidth > 0 && t.SourceHeight > 0)
        {
            string resLine = (t.OutputWidth > 0 && (t.OutputWidth != t.SourceWidth || t.OutputHeight != t.SourceHeight))
                ? $"{t.SourceWidth}×{t.SourceHeight} → {t.OutputWidth}×{t.OutputHeight}"
                : $"{t.SourceWidth}×{t.SourceHeight}";

            DiagResText.Text = $"Resolution: {resLine}";
            DiagDecText.Text = $"Decoder: {t.HwDecCurrent} ({t.VideoCodec})";
            DiagFilterText.Text = string.IsNullOrEmpty(t.ActiveFilter) ? "Filter: passthrough" : $"Filter: {t.ActiveFilter}";

            var parts = new List<string> { resLine };
            if (!string.IsNullOrEmpty(t.VideoCodec)) parts.Add(t.VideoCodec);
            parts.Add(t.HwDecCurrent);
            if (t.Fps > 0.5) parts.Add($"{t.Fps:0.#} fps");
            if (t.IsBuffering) parts.Add($"Buffering {t.BufferingPercent}%");

            TelemetryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            TelemetryText.Text = string.Join("  •  ", parts);
        }
        else if (!t.IsPlaying)
        {
            DiagResText.Text = "Resolution: Idle";
            DiagDecText.Text = "Decoder: —";
            DiagFilterText.Text = "Filter: none";
            TelemetryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            TelemetryText.Text = $"D3D11 Zero-Copy Ready  •  GPU: {t.GpuAdapter}";
        }

        SyncHudState();
    }

    private void AppendLog(string line)
    {
        _logLines.Enqueue(line);
        while (_logLines.Count > 120)
            _logLines.Dequeue();

        var sb = new StringBuilder();
        foreach (var l in _logLines)
            sb.AppendLine(l);

        DiagLogBox.Text = sb.ToString();
        DiagLogBox.ScrollToEnd();
    }

    // ==================== LAYOUT & FULLSCREEN ====================

    private void SidebarToggle_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void ToggleSidebar()
    {
        _isSidebarVisible = !_isSidebarVisible;
        SidebarPanel.Visibility = _isSidebarVisible ? Visibility.Visible : Visibility.Collapsed;
        SidebarCol.Width = _isSidebarVisible ? new GridLength(316) : new GridLength(0);
    }

    private void VsrPanelToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isVsrDrawerOpen && _activeRightDrawerTab == "Settings")
            CloseRightDrawer();
        else
            OpenRightDrawer("Settings");
    }

    private void DrawerPartyTab_Click(object sender, RoutedEventArgs e) => OpenRightDrawer("Party");
    private void DrawerSettingsTab_Click(object sender, RoutedEventArgs e) => OpenRightDrawer("Settings");
    private void CloseRightDrawer_Click(object sender, RoutedEventArgs e) => CloseRightDrawer();

    private void OpenRightDrawer(string tab)
    {
        _activeRightDrawerTab = tab;
        _isVsrDrawerOpen = true;
        VsrDrawer.Visibility = Visibility.Visible;
        VsrDrawerCol.Width = new GridLength(336);

        bool isParty = string.Equals(tab, "Party", StringComparison.OrdinalIgnoreCase);
        PartyDrawerContent.Visibility = isParty ? Visibility.Visible : Visibility.Collapsed;
        SettingsDrawerContent.Visibility = isParty ? Visibility.Collapsed : Visibility.Visible;

        var activeBg = new SolidColorBrush(Color.FromRgb(32, 51, 8));
        var activeFg = new SolidColorBrush(Color.FromRgb(180, 240, 60));
        var inactiveBg = Brushes.Transparent;
        var inactiveFg = (Brush)FindResource("TextSecondaryBrush");

        DrawerPartyTabBtn.Background = isParty ? activeBg : inactiveBg;
        DrawerPartyTabBtn.Foreground = isParty ? activeFg : inactiveFg;
        DrawerSettingsTabBtn.Background = isParty ? inactiveBg : activeBg;
        DrawerSettingsTabBtn.Foreground = isParty ? inactiveFg : activeFg;
    }

    private void CloseRightDrawer()
    {
        _isVsrDrawerOpen = false;
        VsrDrawer.Visibility = Visibility.Collapsed;
        VsrDrawerCol.Width = new GridLength(0);
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreenDebounced()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastFullscreenToggleUtc).TotalMilliseconds < 300) return;
        _lastFullscreenToggleUtc = now;
        ToggleFullscreen();
    }

    private void EnsureHudWindow()
    {
        if (_hudWindow != null) return;
        _hudWindow = new FullscreenHudWindow { Owner = this };
        _hudWindow.PlayPauseRequested += () => PlayPause_Click(this, new RoutedEventArgs());
        _hudWindow.ReconnectRequested += () => _mpv.ReloadCurrent();
        _hudWindow.StopRequested += () => Stop_Click(this, new RoutedEventArgs());
        _hudWindow.RecordRequested += () => Record_Click(this, new RoutedEventArgs());
        _hudWindow.MuteRequested += () => Mute_Click(this, new RoutedEventArgs());
        _hudWindow.VolumeChangedRequested += vol =>
        {
            _suppressUiEvents = true;
            VolumeSlider.Value = vol;
            VolumeText.Text = $"{vol:0}%";
            _suppressUiEvents = false;
            _settings.Volume = vol;
            _mpv.SetVolume(vol);
        };
        _hudWindow.SeekRequested += pos =>
        {
            _mpv.SeekTo(pos);
            if (_activeJellyfinSession != null)
                _ = _jellyfin.ReportPlaybackProgressAsync(_activeJellyfinSession, pos, _lastPausedState);
            NotifyPartyControl("seek", pos, _lastPausedState);
        };
        _hudWindow.VsrToggledRequested += on =>
        {
            QuickVsrToggle.IsChecked = on;
            QuickVsrToggle_Click(this, new RoutedEventArgs());
            SyncHudState();
        };
        _hudWindow.HdrToggledRequested += on =>
        {
            QuickHdrToggle.IsChecked = on;
            QuickHdrToggle_Click(this, new RoutedEventArgs());
            SyncHudState();
        };
        _hudWindow.FrameRateCycleRequested += () => CycleFrameRate_Click(this, new RoutedEventArgs());
        _hudWindow.AudioTrackCycleRequested += () => _mpv.CycleAudioTrack();
        _hudWindow.SubTrackCycleRequested += () => _mpv.CycleSubtitleTrack();
        _hudWindow.ExitFullscreenRequested += ToggleFullscreen;
        _hudWindow.KeyForwarded += e => Window_PreviewKeyDown(this, e);
    }

    private void SyncHudState()
    {
        if (_hudWindow == null) return;
        _hudWindow.SyncState(
            title: NowPlayingTitle.Text,
            telemetry: $"{VsrStatusPillText.Text}  •  {TelemetryText.Text}",
            isPaused: _lastPausedState,
            volume: _settings.Volume,
            muted: _settings.Muted,
            vsrOn: _settings.VsrMode != VsrActivationMode.Off,
            hdrOn: _settings.RtxHdrEnabled,
            fpsButtonLabel: GetFpsButtonLabel(),
            isRecording: _recorder.IsRecording,
            recordLabel: GetRecordButtonLabel(),
            isSeekable: _lastSeekable,
            timePos: _lastTimePos,
            duration: _lastDuration);
    }

    private void ToggleFullscreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Helper.SetTransitionsDisabled(hwnd, true);

        try
        {
            if (!_isFullscreen)
            {
                _isFullscreen = true;
                _savedWindowStyle = WindowStyle;
                _savedWindowState = WindowState;
                _savedResizeMode = ResizeMode;
                _savedNormalBounds = WindowState == WindowState.Normal
                    ? new Rect(Left, Top, Width, Height)
                    : RestoreBounds;

                var mon = Win32Helper.GetMonitorRectForWindow(hwnd);
                var source = PresentationSource.FromVisual(this);
                double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

                // Clear any TextBox focus so Esc / F / Space / A / S work immediately in fullscreen
                Keyboard.ClearFocus();

                // Collapse all docked chrome once so the video viewport fills 100%
                TopBar.Visibility = Visibility.Collapsed;
                TopBarRow.Height = new GridLength(0);
                SidebarPanel.Visibility = Visibility.Collapsed;
                SidebarCol.Width = new GridLength(0);
                VsrDrawer.Visibility = Visibility.Collapsed;
                VsrDrawerCol.Width = new GridLength(0);
                BottomBar.Visibility = Visibility.Collapsed;
                BottomBarRow.Height = new GridLength(0);

                // Clean borderless fullscreen: update BOTH WPF properties and WindowState so WPF layout + HwndHost match 100% of monitor
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                if (WindowState == WindowState.Maximized)
                    WindowState = WindowState.Normal;

                Left = mon.Left / dpiX;
                Top = mon.Top / dpiY;
                Width = mon.Width / dpiX;
                Height = mon.Height / dpiY;
                WindowState = WindowState.Maximized;
                UpdateLayout();

                FullscreenBtn.Content = "⛶ Exit";
                _mpv.SetFullscreenMode(true);

                // Prepare floating translucent HUD (does not resize the D3D11 video viewport)
                EnsureHudWindow();
                SyncHudState();
                _hudWindow!.PositionOnMonitor(
                    mon.Left / dpiX,
                    mon.Top / dpiY,
                    mon.Width / dpiX,
                    mon.Height / dpiY);
                _hudWindow.HideImmediately();

                Win32Helper.GetCursorPos(out _lastCursorPos);
                _lastMouseMoveUtc = DateTime.UtcNow;
                _hudPollTimer.Start();
            }
            else
            {
                _isFullscreen = false;
                _hudPollTimer.Stop();
                _hudWindow?.HideImmediately();
                _mpv.SetFullscreenMode(false);

                WindowState = WindowState.Normal;
                WindowStyle = _savedWindowStyle;
                ResizeMode = _savedResizeMode;

                TopBar.Visibility = Visibility.Visible;
                TopBarRow.Height = new GridLength(54);
                SidebarPanel.Visibility = _isSidebarVisible ? Visibility.Visible : Visibility.Collapsed;
                SidebarCol.Width = _isSidebarVisible ? new GridLength(316) : new GridLength(0);
                VsrDrawer.Visibility = _isVsrDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
                VsrDrawerCol.Width = _isVsrDrawerOpen ? new GridLength(336) : new GridLength(0);
                BottomBar.Visibility = Visibility.Visible;
                BottomBarRow.Height = GridLength.Auto;

                if (_savedNormalBounds.Width > 200 && _savedNormalBounds.Height > 200)
                {
                    Left = _savedNormalBounds.Left;
                    Top = _savedNormalBounds.Top;
                    Width = _savedNormalBounds.Width;
                    Height = _savedNormalBounds.Height;
                }

                if (_savedWindowState == WindowState.Maximized)
                    WindowState = WindowState.Maximized;

                FullscreenBtn.Content = "⛶ Fullscreen";
            }
        }
        finally
        {
            Win32Helper.SetTransitionsDisabled(hwnd, false);
        }
    }

    private void HudPollTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isFullscreen || _hudWindow == null) return;

        if (!Win32Helper.GetCursorPos(out var cur))
            return;

        var fg = Win32Helper.GetForegroundWindow();
        var mainHwnd = new WindowInteropHelper(this).Handle;
        var hudHwnd = new WindowInteropHelper(_hudWindow).Handle;
        bool isOurAppActive = fg == mainHwnd || (hudHwnd != IntPtr.Zero && fg == hudHwnd);

        // Also check if cursor is inside the HUD bounds so it stays open while adjusting controls
        bool cursorOverHud = false;
        if (_hudWindow.IsVisible && hudHwnd != IntPtr.Zero && Win32Helper.GetWindowRect(hudHwnd, out var hudRect))
        {
            cursorOverHud = cur.X >= hudRect.Left && cur.X <= hudRect.Right &&
                            cur.Y >= hudRect.Top && cur.Y <= hudRect.Bottom;
        }

        int dx = Math.Abs(cur.X - _lastCursorPos.X);
        int dy = Math.Abs(cur.Y - _lastCursorPos.Y);

        if (dx > 2 || dy > 2)
        {
            _lastCursorPos = cur;
            _lastMouseMoveUtc = DateTime.UtcNow;

            if (isOurAppActive)
            {
                SyncHudState();
                _hudWindow.FadeIn();
            }
        }
        else if (_hudWindow.IsHudVisible && !cursorOverHud &&
                 (DateTime.UtcNow - _lastMouseMoveUtc).TotalSeconds >= 2.5)
        {
            _hudWindow.FadeOut();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Always allow Escape to exit fullscreen even if a hidden TextBox retained focus
        if (e.Key == Key.Escape && _isFullscreen)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        // Let visible TextBoxes handle typing normally
        if (Keyboard.FocusedElement is TextBox tb && tb.IsVisible)
        {
            if (e.Key == Key.Escape)
                Keyboard.ClearFocus();
            return;
        }

        if (e.Key == Key.Escape && _isFullscreen)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.F || (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Alt))
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Space)
        {
            PlayPause_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.M)
        {
            Mute_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenLocalFile_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.R && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Record_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.R)
        {
            _mpv.ReloadCurrent();
            e.Handled = true;
        }
        else if (e.Key == Key.Left && _lastSeekable)
        {
            _mpv.SeekRelative(-5);
            e.Handled = true;
        }
        else if (e.Key == Key.Right && _lastSeekable)
        {
            _mpv.SeekRelative(5);
            e.Handled = true;
        }
        else if (e.Key == Key.V)
        {
            QuickVsrToggle.IsChecked = !(QuickVsrToggle.IsChecked == true);
            QuickVsrToggle_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.I)
        {
            CycleFrameRate_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.A)
        {
            _mpv.CycleAudioTrack();
            e.Handled = true;
        }
        else if (e.Key == Key.S)
        {
            _mpv.CycleSubtitleTrack();
            e.Handled = true;
        }
    }

    // ==================== DRAG & DROP ====================

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        var file = files[0];
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is ".m3u" or ".m3u8")
        {
            await LoadPlaylistAsync(Path.GetFileNameWithoutExtension(file), file, isUrl: false, saveSource: true);
        }
        else
        {
            StreamUrlBox.Text = file;
            await PlayDirectUrlAsync();
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_activeJellyfinSession != null)
        {
            var sess = _activeJellyfinSession;
            _activeJellyfinSession = null;
            _jfProgressTimer.Stop();
            try { _jellyfin.ReportPlaybackStoppedAsync(sess, _lastTimePos).Wait(1500); } catch { }
        }
        _jfSearchDebounceTimer.Stop();
        _ytResolveCts?.Cancel();
        _partyClient.Dispose();
        _partyServer?.Dispose();
        _quickTunnel?.Dispose();
        _recUiTimer.Stop();
        _recorder.Dispose();
        _hudPollTimer.Stop();
        _hudWindow?.Close();
        SettingsStore.Save(_settings);
        _mpv.Dispose();
    }

    // ==================== JELLYFIN SERVER BROWSER & SYNC ====================

    private void SwitchToIptvTab_Click(object sender, RoutedEventArgs e) => ApplySidebarTab("IPTV", save: true);

    private async void SwitchToJellyfinTab_Click(object sender, RoutedEventArgs e)
    {
        ApplySidebarTab("Jellyfin", save: true);
        if (_jellyfin.IsSignedIn && !_jellyfinLibrariesLoaded)
            await LoadJellyfinLibrariesAsync();
    }

    private void ApplySidebarTab(string tab, bool save)
    {
        bool isJf = string.Equals(tab, "Jellyfin", StringComparison.OrdinalIgnoreCase);
        IptvSidebarGrid.Visibility = isJf ? Visibility.Collapsed : Visibility.Visible;
        JellyfinSidebarGrid.Visibility = isJf ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = new SolidColorBrush(Color.FromRgb(32, 51, 8));
        var activeFg = new SolidColorBrush(Color.FromRgb(180, 240, 60));
        var inactiveBg = Brushes.Transparent;
        var inactiveFg = (Brush)FindResource("TextSecondaryBrush");

        IptvTabBtn.Background = isJf ? inactiveBg : activeBg;
        IptvTabBtn.Foreground = isJf ? inactiveFg : activeFg;
        JellyfinTabBtn.Background = isJf ? activeBg : inactiveBg;
        JellyfinTabBtn.Foreground = isJf ? activeFg : inactiveFg;

        UpdateJellyfinAuthUi();

        if (save)
        {
            _settings.ActiveSidebarTab = isJf ? "Jellyfin" : "IPTV";
            SettingsStore.Save(_settings);
        }
    }

    private void UpdateJellyfinAuthUi()
    {
        bool signedIn = _jellyfin.IsSignedIn;
        JellyfinSignedOutCard.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        JellyfinBrowseGrid.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        JellyfinAccountBtn.Content = signedIn ? "Account" : "Connect";
        JellyfinRefreshBtn.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        JellyfinServerHeaderText.Text = signedIn
            ? $"{(string.IsNullOrWhiteSpace(_jellyfin.Config.ServerName) ? "Jellyfin" : _jellyfin.Config.ServerName)} • {_jellyfin.Config.Username}"
            : "Not connected";
    }

    private async void JellyfinConnect_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new JellyfinLoginDialog(_jellyfin) { Owner = this };
        dlg.ShowDialog();
        SettingsStore.Save(_settings);
        UpdateJellyfinAuthUi();

        if (dlg.SignedInSuccessfully)
        {
            _jellyfinLibrariesLoaded = false;
            await LoadJellyfinLibrariesAsync();
        }
        else if (dlg.SignedOut)
        {
            _jellyfinLibrariesLoaded = false;
            _jellyfinItems.Clear();
            _jfNavStack.Clear();
            JellyfinLibraryCombo.ItemsSource = null;
            JellyfinBreadcrumbBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void JellyfinRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (!_jellyfin.IsSignedIn) return;
        _jellyfinLibrariesLoaded = false;
        await LoadJellyfinLibrariesAsync();
    }

    private async Task LoadJellyfinLibrariesAsync()
    {
        if (!_jellyfin.IsSignedIn) return;
        JellyfinStatusText.Text = "Loading libraries...";
        try
        {
            var views = await _jellyfin.GetViewsAsync();
            _suppressUiEvents = true;
            JellyfinLibraryCombo.ItemsSource = views;
            if (views.Count > 0)
                JellyfinLibraryCombo.SelectedIndex = 0;
            _suppressUiEvents = false;
            _jellyfinLibrariesLoaded = true;

            if (views.Count > 0)
                await LoadJellyfinViewAsync(views[0]);
        }
        catch (Exception ex)
        {
            JellyfinStatusText.Text = $"Error: {ex.Message}";
        }
    }

    private async void JellyfinLibraryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (JellyfinLibraryCombo.SelectedItem is JellyfinLibrary lib)
        {
            if (!string.IsNullOrWhiteSpace(JellyfinSearchBox.Text))
            {
                _suppressUiEvents = true;
                JellyfinSearchBox.Text = string.Empty;
                JellyfinSearchPlaceholder.Visibility = Visibility.Visible;
                _suppressUiEvents = false;
            }
            await LoadJellyfinViewAsync(lib);
        }
    }

    private async Task LoadJellyfinViewAsync(JellyfinLibrary lib)
    {
        _jfNavStack.Clear();
        JellyfinBreadcrumbBar.Visibility = Visibility.Collapsed;
        JellyfinStatusText.Text = $"Loading {lib.Name}...";

        try
        {
            List<JellyfinItem> items = lib.Id switch
            {
                "__resume__" => await _jellyfin.GetResumeItemsAsync(),
                "__nextup__" => await _jellyfin.GetNextUpAsync(),
                "__latest__" => await _jellyfin.GetLatestItemsAsync(),
                _ => await _jellyfin.GetLibraryItemsAsync(lib.Id, lib.CollectionType)
            };

            SetJellyfinItems(items);
            JellyfinStatusText.Text = items.Count == 0
                ? "No items found"
                : $"{items.Count:N0} items  •  Double-click or press Enter to open";
        }
        catch (Exception ex)
        {
            JellyfinStatusText.Text = $"Load failed: {ex.Message}";
        }
    }

    private void JellyfinSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        JellyfinSearchPlaceholder.Visibility = string.IsNullOrEmpty(JellyfinSearchBox.Text)
            ? Visibility.Visible : Visibility.Collapsed;
        if (_suppressUiEvents) return;

        _jfSearchDebounceTimer.Stop();
        _jfSearchDebounceTimer.Start();
    }

    private async Task ExecuteJellyfinSearchAsync()
    {
        if (!_jellyfin.IsSignedIn) return;
        var q = JellyfinSearchBox.Text.Trim();
        if (string.IsNullOrEmpty(q))
        {
            if (JellyfinLibraryCombo.SelectedItem is JellyfinLibrary lib)
                await LoadJellyfinViewAsync(lib);
            return;
        }

        _jfNavStack.Clear();
        JellyfinBreadcrumbBar.Visibility = Visibility.Collapsed;
        JellyfinStatusText.Text = $"Searching \"{q}\"...";
        try
        {
            var results = await _jellyfin.SearchItemsAsync(q);
            SetJellyfinItems(results);
            JellyfinStatusText.Text = $"{results.Count:N0} search result(s)";
        }
        catch (Exception ex)
        {
            JellyfinStatusText.Text = $"Search failed: {ex.Message}";
        }
    }

    private async void JellyfinItemList_Activate(object sender, MouseButtonEventArgs e)
    {
        if (JellyfinItemList.SelectedItem is JellyfinItem item)
            await OpenJellyfinItemAsync(item);
    }

    private async void JellyfinItemList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && JellyfinItemList.SelectedItem is JellyfinItem item)
        {
            e.Handled = true;
            await OpenJellyfinItemAsync(item);
        }
    }

    private async Task OpenJellyfinItemAsync(JellyfinItem item)
    {
        if (item.Type == "Series")
        {
            PushJellyfinNavSnapshot(item.Name);
            JellyfinStatusText.Text = $"Loading seasons for {item.Name}...";
            try
            {
                var seasons = await _jellyfin.GetSeasonsAsync(item.Id);
                SetJellyfinItems(seasons);
                JellyfinStatusText.Text = $"{seasons.Count} season(s)";
            }
            catch (Exception ex)
            {
                JellyfinStatusText.Text = $"Failed: {ex.Message}";
            }
            return;
        }

        if (item.Type == "Season" && !string.IsNullOrEmpty(item.SeriesId))
        {
            PushJellyfinNavSnapshot($"{item.SeriesName} • {item.Name}");
            JellyfinStatusText.Text = $"Loading episodes...";
            try
            {
                var episodes = await _jellyfin.GetEpisodesAsync(item.SeriesId, item.Id);
                SetJellyfinItems(episodes);
                JellyfinStatusText.Text = $"{episodes.Count} episode(s)";
            }
            catch (Exception ex)
            {
                JellyfinStatusText.Text = $"Failed: {ex.Message}";
            }
            return;
        }

        if (item.IsContainer)
        {
            PushJellyfinNavSnapshot(item.Name);
            JellyfinStatusText.Text = $"Loading {item.Name}...";
            try
            {
                var children = await _jellyfin.GetLibraryItemsAsync(item.Id, string.Empty);
                SetJellyfinItems(children);
                JellyfinStatusText.Text = $"{children.Count} item(s)";
            }
            catch (Exception ex)
            {
                JellyfinStatusText.Text = $"Failed: {ex.Message}";
            }
            return;
        }

        // Playable Movie / Episode / Video / TvChannel -> Direct Play!
        await PlayJellyfinItemAsync(item);
    }

    private void PushJellyfinNavSnapshot(string nextTitle)
    {
        _jfNavStack.Push((JellyfinBreadcrumbText.Text, _jellyfinItems.ToList()));
        JellyfinBreadcrumbText.Text = nextTitle;
        JellyfinBreadcrumbBar.Visibility = Visibility.Visible;
    }

    private void JellyfinBack_Click(object sender, RoutedEventArgs e)
    {
        if (_jfNavStack.Count == 0) return;
        var (prevTitle, prevItems) = _jfNavStack.Pop();
        SetJellyfinItems(prevItems);
        JellyfinBreadcrumbText.Text = prevTitle;
        JellyfinBreadcrumbBar.Visibility = _jfNavStack.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        JellyfinStatusText.Text = $"{prevItems.Count:N0} items";
    }

    private void SetJellyfinItems(List<JellyfinItem> items)
    {
        _jellyfinItems.Clear();
        foreach (var it in items)
            _jellyfinItems.Add(it);
    }

    private async Task PlayJellyfinItemAsync(JellyfinItem item)
    {
        await EndActiveJellyfinSessionAsync();

        if (_recorder.IsRecording)
            _recorder.StopRecording();

        if (_activeChannel != null)
        {
            _activeChannel.IsPlaying = false;
            _activeChannel = null;
        }

        NowPlayingTitle.Text = $"Connecting to {item.DisplayTitle}...";
        TelemetryText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        TelemetryText.Text = "Starting Jellyfin Direct Play...";

        try
        {
            var session = await _jellyfin.GetPlaybackSessionAsync(item);
            _activeJellyfinSession = session;

            // Keep season episode list handy for Auto-Play Next Episode
            if (item.Type == "Episode")
            {
                if (_jellyfinItems.All(x => x.Type == "Episode") && _jellyfinItems.Any(x => x.Id == item.Id))
                {
                    _activeJellyfinEpisodeList = _jellyfinItems.ToList();
                }
                else if (!string.IsNullOrEmpty(item.SeriesId) && !string.IsNullOrEmpty(item.SeasonId))
                {
                    _ = Task.Run(async () =>
                    {
                        try { _activeJellyfinEpisodeList = await _jellyfin.GetEpisodesAsync(item.SeriesId, item.SeasonId); }
                        catch { }
                    });
                }
            }
            else
            {
                _activeJellyfinEpisodeList = null;
            }

            _activeResolvedVideoUrl = session.DirectPlayUrl;
            _activeResolvedAudioUrl = null;
            _activeUserAgent = null;
            _activeMediaKind = "jellyfin";
            _activeOriginalInputUrl = session.DirectPlayUrl;
            _activeDisplayTitle = item.DisplayTitle;

            NowPlayingTitle.Text = session.DisplayTitle;
            var subUrls = session.ExternalSubtitles.Select(s => s.Url).ToList();

            _mpv.PlayUrl(
                session.DirectPlayUrl,
                startSeconds: session.ResumeSeconds,
                subtitleUrls: subUrls);

            if (session.ResumeSeconds > 5.0)
                _mpv.ShowOsdMessage($"Resuming at {FormatTime(session.ResumeSeconds)}", 2600);

            await _jellyfin.ReportPlaybackStartAsync(session, session.ResumeSeconds);
            _jfProgressTimer.Start();

            if (!_isLoadingPartyMedia && _partyServer?.IsRunning == true)
            {
                _partyServer.SetJellyfinMedia(
                    _jellyfin.Config.ServerUrl,
                    item.Id,
                    item.DisplayTitle,
                    session.DirectPlayUrl,
                    subUrls,
                    session.ResumeSeconds);
            }
        }
        catch (Exception ex)
        {
            TelemetryText.Foreground = (Brush)FindResource("DangerRedBrush");
            TelemetryText.Text = $"Jellyfin playback error: {ex.Message}";
        }
    }

    private async Task EndActiveJellyfinSessionAsync()
    {
        if (_activeJellyfinSession == null) return;
        var sess = _activeJellyfinSession;
        _activeJellyfinSession = null;
        _jfProgressTimer.Stop();
        await _jellyfin.ReportPlaybackStoppedAsync(sess, _lastTimePos);
    }

    private async Task OnPlaybackEndedNaturallyAsync()
    {
        if (_activeJellyfinSession == null) return;

        var finishedSession = _activeJellyfinSession;
        _activeJellyfinSession = null;
        _jfProgressTimer.Stop();

        // Report completion at full duration so Jellyfin marks item Watched
        double finalPos = _lastDuration > 0 ? _lastDuration : _lastTimePos;
        await _jellyfin.ReportPlaybackStoppedAsync(finishedSession, finalPos);

        if (_settings.Jellyfin.AutoPlayNextEpisode &&
            finishedSession.Item.Type == "Episode" &&
            _activeJellyfinEpisodeList != null)
        {
            int curIdx = _activeJellyfinEpisodeList.FindIndex(ep => ep.Id == finishedSession.Item.Id);
            if (curIdx >= 0 && curIdx + 1 < _activeJellyfinEpisodeList.Count)
            {
                var nextEp = _activeJellyfinEpisodeList[curIdx + 1];
                _mpv.ShowOsdMessage($"Up Next: {nextEp.DisplayTitle}", 3000);
                await PlayJellyfinItemAsync(nextEp);
            }
        }
    }

    // ==================== WATCH PARTY & LIVE CHAT ====================

    private async void WatchPartyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_partyClient.IsConnected || _partyServer?.IsRunning == true)
        {
            if (_isVsrDrawerOpen && _activeRightDrawerTab == "Party")
                CloseRightDrawer();
            else
                OpenRightDrawer("Party");
            return;
        }

        await ShowWatchPartyDialogAsync();
    }

    private async void OpenWatchPartyDialog_Click(object sender, RoutedEventArgs e) => await ShowWatchPartyDialogAsync();

    private async Task ShowWatchPartyDialogAsync(string? prefillJoinLink = null)
    {
        var dlg = new WatchPartyDialog(_settings.WatchParty, prefillJoinLink) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        _settings.WatchParty.Nickname = dlg.Nickname;
        _settings.WatchParty.AllowAnyoneControl = dlg.AllowAnyoneControl;
        _settings.WatchParty.AllowGuestJellyfinProxy = dlg.AllowGuestJellyfinProxy;
        _settings.WatchParty.PauseWhenMemberBuffers = dlg.PauseWhenMemberBuffers;
        _settings.WatchParty.RoomPassword = dlg.HostRoomPassword;
        _settings.WatchParty.CustomPublicUrl = dlg.CustomPublicUrl;
        SettingsStore.Save(_settings);

        if (dlg.IsHostSelected)
            await StartHostingWatchPartyAsync();
        else
            await JoinWatchPartyFromLinkAsync(dlg.InviteLink, dlg.JoinRoomPassword);
    }

    private async Task StartHostingWatchPartyAsync()
    {
        await LeaveWatchPartyAsync(silent: true);

        OpenRightDrawer("Party");
        _chatMessages.Clear();
        _partyMembers.Clear();
        _lastPartyMediaKey = null;

        AppendSystemChat("Starting Watch Party server...");

        try
        {
            _partyServer = new WatchPartyServer();
            _partyServer.RemoteControlRequested += (action, pos, paused) =>
                Dispatcher.BeginInvoke(() => ApplyRemoteHostControl(action, pos, paused));

            _partyServer.Start(
                _settings.WatchParty.Nickname,
                _settings.WatchParty.AllowAnyoneControl,
                _settings.WatchParty.AllowGuestJellyfinProxy,
                _settings.WatchParty.PauseWhenMemberBuffers,
                _settings.WatchParty.RoomPassword);

            if (!string.IsNullOrWhiteSpace(_settings.WatchParty.CustomPublicUrl))
            {
                _partyServer.PublicBaseUrl = _settings.WatchParty.CustomPublicUrl.Trim().TrimEnd('/');
            }
            else if (QuickTunnelService.IsAvailable)
            {
                AppendSystemChat("Opening encrypted Cloudflare Quick Tunnel for Discord link...");
                _quickTunnel = new QuickTunnelService();
                var publicUrl = await _quickTunnel.StartAsync(_partyServer.Port);
                _partyServer.PublicBaseUrl = publicUrl;
            }
            else
            {
                AppendSystemChat("Note: cloudflared.exe not found — using local network link.");
            }

            // Connect host as client to its own server for unified chat & presence
            await _partyClient.ConnectAsync($"http://127.0.0.1:{_partyServer.Port}", _partyServer.RoomCode, _settings.WatchParty.Nickname, isHost: true);

            // Publish currently playing media if any
            PublishCurrentMediaToPartyServer();

            // Copy Discord-ready invite link automatically
            try { Clipboard.SetText(_partyServer.InviteUrl); } catch { }

            UpdatePartyUiState();
            string pwNote = _partyServer.RequiresPassword
                ? $"\nRoom Password: {_partyServer.RoomPassword} (required for iPhone Safari & guests)"
                : "\nRoom Password: None (open room)";
            AppendSystemChat($"Watch Party ready! Discord link copied to clipboard:\n{_partyServer.InviteUrl}{pwNote}");
            _mpv.ShowOsdMessage("👥 Watch Party Live — Discord link copied!", 3200);
        }
        catch (Exception ex)
        {
            await LeaveWatchPartyAsync(silent: true);
            MessageBox.Show(this, $"Could not start Watch Party:\n\n{ex.Message}",
                "Watch Party Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PublishCurrentMediaToPartyServer()
    {
        if (_partyServer?.IsRunning != true || string.IsNullOrWhiteSpace(_activeResolvedVideoUrl))
            return;

        if (_activeMediaKind == "jellyfin" && _activeJellyfinSession != null)
        {
            var subs = _activeJellyfinSession.ExternalSubtitles.Select(s => s.Url).ToList();
            _partyServer.SetJellyfinMedia(
                _jellyfin.Config.ServerUrl,
                _activeJellyfinSession.Item.Id,
                _activeJellyfinSession.Item.DisplayTitle,
                _activeJellyfinSession.DirectPlayUrl,
                subs,
                _lastTimePos);
        }
        else if (_activeMediaKind == "local" && !string.IsNullOrWhiteSpace(_activeOriginalInputUrl) && File.Exists(_activeOriginalInputUrl))
        {
            _partyServer.SetLocalFileMedia(_activeOriginalInputUrl, _activeDisplayTitle ?? Path.GetFileName(_activeOriginalInputUrl));
        }
        else if (_activeMediaKind == "youtube" && !string.IsNullOrWhiteSpace(_activeOriginalInputUrl))
        {
            _partyServer.SetUrlMedia("youtube", _activeOriginalInputUrl, _activeDisplayTitle ?? _activeOriginalInputUrl,
                _activeResolvedVideoUrl, _activeResolvedAudioUrl);
        }
        else if (!string.IsNullOrWhiteSpace(_activeOriginalInputUrl))
        {
            _partyServer.SetUrlMedia("url", _activeOriginalInputUrl, _activeDisplayTitle ?? _activeOriginalInputUrl);
        }

        _partyServer.UpdateHostPlaybackState(_lastTimePos, _lastPausedState, broadcastImmediately: true);
    }

    private async Task JoinWatchPartyFromLinkAsync(string rawLink, string? password = null)
    {
        if (!WatchPartyClient.TryParseInviteLink(rawLink, out var baseHttpUrl, out var roomCode))
        {
            MessageBox.Show(this, "Invalid Watch Party link.", "Watch Party", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            bool needsPw = await WatchPartyClient.CheckRoomRequiresPasswordAsync(baseHttpUrl, roomCode);
            if (needsPw)
            {
                await ShowWatchPartyDialogAsync(prefillJoinLink: rawLink);
                return;
            }
        }

        await LeaveWatchPartyAsync(silent: true);
        OpenRightDrawer("Party");
        _chatMessages.Clear();
        _partyMembers.Clear();
        _lastPartyMediaKey = null;

        AppendSystemChat($"Connecting to Watch Party room {roomCode}...");

        try
        {
            var nick = string.IsNullOrWhiteSpace(_settings.WatchParty.Nickname)
                ? Environment.UserName : _settings.WatchParty.Nickname;
            await _partyClient.ConnectAsync(baseHttpUrl, roomCode, nick, isHost: false, password: password);
            UpdatePartyUiState();
            _mpv.ShowOsdMessage($"👥 Joined Watch Party ({roomCode})", 2800);
        }
        catch (Exception ex)
        {
            UpdatePartyUiState();
            string friendly = ex.Message.Contains("401", StringComparison.OrdinalIgnoreCase)
                ? "Incorrect room password. Please check the password with the Host."
                : ex.Message;
            AppendSystemChat($"Failed to connect: {friendly}");
            MessageBox.Show(this, $"Could not join Watch Party:\n\n{friendly}",
                "Connection Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task HandleExternalProtocolUriAsync(string uri)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;

        if (WatchPartyClient.TryParseInviteLink(uri, out _, out _))
            await JoinWatchPartyFromLinkAsync(uri);
    }

    private async void LeaveWatchParty_Click(object sender, RoutedEventArgs e) => await LeaveWatchPartyAsync(silent: false);

    private async Task LeaveWatchPartyAsync(bool silent)
    {
        await _partyClient.DisconnectAsync();
        _partyServer?.Dispose();
        _partyServer = null;
        _quickTunnel?.Dispose();
        _quickTunnel = null;
        _lastPartyMediaKey = null;
        _mpv.SetPlaybackSpeed(1.0);

        _partyMembers.Clear();
        UpdatePartyUiState();

        if (!silent)
            _mpv.ShowOsdMessage("Left Watch Party", 2000);
    }

    private void HandlePartyDisconnected(string reason)
    {
        _mpv.SetPlaybackSpeed(1.0);
        UpdatePartyUiState();
        if (!string.IsNullOrWhiteSpace(reason))
            AppendSystemChat(reason);
    }

    private void UpdatePartyUiState()
    {
        bool active = _partyClient.IsConnected || _partyServer?.IsRunning == true;
        bool isHost = _partyServer?.IsRunning == true;

        PartyInactiveCard.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        PartyActiveHeader.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        PartyMembersList.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        PartyChatFeedBorder.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        PartyChatInputPanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        if (active)
        {
            string room = isHost ? _partyServer!.RoomCode : _partyClient.RoomCode;
            PartyRoomTitleText.Text = isHost ? $"HOSTING • Room {room}" : $"WATCH PARTY • Room {room}";
            PartyLeaveBtn.Content = isHost ? "End Party" : "Leave";
            CopyInviteBtn.Visibility = Visibility.Visible;
            bool anyone = isHost ? _partyServer!.AllowAnyoneControl : _partyClient.AllowAnyoneControl;
            PartyControlInfoText.Text = anyone
                ? "Everyone can play, pause & seek"
                : (isHost ? "Host-only controls (You are Host)" : "Host-only controls • Synced automatically");

            int count = Math.Max(1, _partyMembers.Count);
            PartyBtn.Content = $"👥 Party ({count})";
            PartyBtn.Background = new SolidColorBrush(Color.FromRgb(28, 49, 10));
            PartyBtn.BorderBrush = (Brush)FindResource("NvidiaGreenBrush");
            PartyBtn.Foreground = new SolidColorBrush(Color.FromRgb(180, 240, 60));
        }
        else
        {
            PartyBtn.Content = "👥 Party";
            PartyBtn.Background = (Brush)FindResource("BgCardBrush");
            PartyBtn.BorderBrush = (Brush)FindResource("BorderSubtleBrush");
            PartyBtn.Foreground = (Brush)FindResource("TextPrimaryBrush");
        }
    }

    private void CopyPartyInvite_Click(object sender, RoutedEventArgs e)
    {
        string link = _partyServer?.IsRunning == true
            ? _partyServer.InviteUrl
            : $"{_partyClient.BaseHttpUrl}/join/{_partyClient.RoomCode}";

        if (string.IsNullOrWhiteSpace(link)) return;
        try
        {
            Clipboard.SetText(link);
            _mpv.ShowOsdMessage("📋 Discord Watch Party link copied!", 2400);
            AppendSystemChat("Invite link copied to clipboard.");
        }
        catch { }
    }

    private void NotifyPartyControl(string action, double positionSec, bool isPaused)
    {
        if (_isApplyingPartySync || DateTime.UtcNow < _suppressLocalSeekUntilUtc)
            return;

        if (_partyServer?.IsRunning == true)
        {
            _partyServer.UpdateHostPlaybackState(positionSec, isPaused, broadcastImmediately: true);
            string desc = action switch
            {
                "pause" => $"{_settings.WatchParty.Nickname} paused at {FormatTime(positionSec)}",
                "play" => $"{_settings.WatchParty.Nickname} resumed at {FormatTime(positionSec)}",
                _ => $"{_settings.WatchParty.Nickname} jumped to {FormatTime(positionSec)}"
            };
            _partyServer.BroadcastSystemNote(desc);
        }
        else if (_partyClient.IsConnected && _partyClient.AllowAnyoneControl)
        {
            _ = _partyClient.SendControlAsync(action, positionSec, isPaused);
        }
    }

    private void ApplyRemoteHostControl(string action, double positionSec, bool isPaused)
    {
        _isApplyingPartySync = true;
        _suppressLocalSeekUntilUtc = DateTime.UtcNow.AddMilliseconds(650);
        try
        {
            if (action == "seek")
                _mpv.SeekTo(positionSec);
            _mpv.SetPause(isPaused);
        }
        finally
        {
            _isApplyingPartySync = false;
        }
    }

    private async Task HandlePartySyncAsync(PartyWireMessage msg)
    {
        // Host is the source of truth — never drift-correct the host against itself
        if (_partyServer?.IsRunning == true)
            return;

        UpdatePartyUiState();

        // 1. Load new media if Host changed video/movie/stream
        if (msg.Media != null && !string.Equals(msg.Media.MediaKey, _lastPartyMediaKey, StringComparison.Ordinal))
        {
            _lastPartyMediaKey = msg.Media.MediaKey;
            await LoadPartyMediaAsGuestAsync(msg.Media, _partyClient.ComputeExpectedPosition(msg), msg.IsPaused);
            return;
        }

        if (_isLoadingPartyMedia) return;

        // 2. Sync pause state + smooth 3-tier drift correction
        _isApplyingPartySync = true;
        try
        {
            if (_lastPausedState != msg.IsPaused)
                _mpv.SetPause(msg.IsPaused);

            if (_lastSeekable && _lastDuration > 5.0)
            {
                double expected = _partyClient.ComputeExpectedPosition(msg);
                double drift = _lastTimePos - expected;
                double absDrift = Math.Abs(drift);

                if (absDrift >= 1.8)
                {
                    _suppressLocalSeekUntilUtc = DateTime.UtcNow.AddMilliseconds(700);
                    _mpv.SeekTo(expected);
                    _mpv.SetPlaybackSpeed(1.0);
                }
                else if (absDrift >= 0.35 && !msg.IsPaused)
                {
                    // Gentle speed nudge eliminates drift smoothly without audio pops or seek stutter
                    _mpv.SetPlaybackSpeed(drift > 0 ? 0.96 : 1.04);
                }
                else
                {
                    _mpv.SetPlaybackSpeed(1.0);
                }

                _ = _partyClient.SendStatusAsync(msg.IsPaused ? "Paused" : "Synced", drift);
            }
        }
        finally
        {
            _isApplyingPartySync = false;
        }
    }

    private async Task LoadPartyMediaAsGuestAsync(WatchPartyMedia media, double startPos, bool startPaused)
    {
        _isLoadingPartyMedia = true;
        _suppressLocalSeekUntilUtc = DateTime.UtcNow.AddSeconds(2);
        try
        {
            await EndActiveJellyfinSessionAsync();
            NowPlayingTitle.Text = $"👥 Syncing: {media.Title}";
            TelemetryText.Text = "Loading watch party stream...";

            if (media.Kind == "local")
            {
                // Stream directly from Host PC via HTTP Range (206) — guest does not need the file!
                var streamUrl = _partyClient.ResolveServerPath(media.Url);
                _activeResolvedVideoUrl = streamUrl;
                _activeResolvedAudioUrl = null;
                _mpv.PlayUrl(streamUrl, startSeconds: startPos);
                NowPlayingTitle.Text = $"👥 Host Stream: {media.Title}";
            }
            else if (media.Kind == "jellyfin")
            {
                // If guest is signed into the same Jellyfin server, play directly; else stream via Host Proxy!
                bool sameJellyfin = _jellyfin.IsSignedIn &&
                                    !string.IsNullOrWhiteSpace(media.JellyfinServerUrl) &&
                                    string.Equals(JellyfinService.NormalizeServerUrl(_jellyfin.Config.ServerUrl),
                                                  JellyfinService.NormalizeServerUrl(media.JellyfinServerUrl),
                                                  StringComparison.OrdinalIgnoreCase);

                if (sameJellyfin && !string.IsNullOrEmpty(media.JellyfinItemId))
                {
                    var stub = new JellyfinItem { Id = media.JellyfinItemId, Name = media.Title, Type = "Movie" };
                    var session = await _jellyfin.GetPlaybackSessionAsync(stub);
                    _activeJellyfinSession = session;
                    _activeResolvedVideoUrl = session.DirectPlayUrl;
                    _mpv.PlayUrl(session.DirectPlayUrl, startSeconds: startPos, subtitleUrls: session.ExternalSubtitles.Select(s => s.Url).ToList());
                    NowPlayingTitle.Text = $"👥 Jellyfin Direct: {media.Title}";
                }
                else if (!string.IsNullOrWhiteSpace(media.FallbackProxyPath))
                {
                    var proxyUrl = _partyClient.ResolveServerPath(media.FallbackProxyPath);
                    var subUrls = media.SubtitlePaths.Select(p => _partyClient.ResolveServerPath(p)).ToList();
                    _activeResolvedVideoUrl = proxyUrl;
                    _mpv.PlayUrl(proxyUrl, startSeconds: startPos, subtitleUrls: subUrls);
                    NowPlayingTitle.Text = $"👥 Guest Stream (via Host): {media.Title}";
                }
                else
                {
                    AppendSystemChat($"Host is watching Jellyfin '{media.Title}'. Sign into {media.JellyfinServerUrl} in the Jellyfin tab to sync.");
                    return;
                }
            }
            else if (media.Kind == "youtube")
            {
                var resolved = await YouTubeService.ResolveStreamAsync(media.Url, maxHeight: 1080);
                _activeResolvedVideoUrl = resolved.VideoUrl;
                _activeResolvedAudioUrl = resolved.AudioUrl;
                _mpv.PlayUrl(resolved.VideoUrl, audioUrl: resolved.AudioUrl, startSeconds: startPos);
                NowPlayingTitle.Text = $"👥 YouTube: {resolved.Title}";
            }
            else
            {
                _activeResolvedVideoUrl = media.Url;
                _activeResolvedAudioUrl = null;
                _mpv.PlayUrl(media.Url, startSeconds: startPos);
                NowPlayingTitle.Text = $"👥 Party: {media.Title}";
            }

            if (startPaused)
                _mpv.SetPause(true);
        }
        catch (Exception ex)
        {
            AppendSystemChat($"Failed to load party video: {ex.Message}");
        }
        finally
        {
            _isLoadingPartyMedia = false;
        }
    }

    private void UpdatePartyMembers(List<PartyMemberInfo> list)
    {
        _partyMembers.Clear();
        foreach (var m in list)
            _partyMembers.Add(m);
        UpdatePartyUiState();
    }

    private void AppendSystemChat(string text) => AppendChatMessage(new ChatMessageItem
    {
        Timestamp = DateTime.Now.ToString("HH:mm"),
        Text = text,
        IsSystem = true
    });

    private void AppendChatMessage(ChatMessageItem msg)
    {
        _chatMessages.Add(msg);
        while (_chatMessages.Count > 200)
            _chatMessages.RemoveAt(0);
        ChatScrollViewer.ScrollToEnd();

        // Show incoming chat message briefly on screen when watching in fullscreen
        if (!msg.IsSystem && _isFullscreen && _settings.WatchParty.ShowFullscreenChatToasts)
        {
            _mpv.ShowOsdMessage($"💬 {msg.Sender}: {msg.Text}", 4000);
        }
    }

    private async void SendChat_Click(object sender, RoutedEventArgs e) => await SendChatMessageAsync();

    private async void ChatInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SendChatMessageAsync();
        }
    }

    private async Task SendChatMessageAsync()
    {
        var text = ChatInputBox.Text.Trim();
        if (string.IsNullOrEmpty(text) || !_partyClient.IsConnected) return;
        ChatInputBox.Text = string.Empty;
        await _partyClient.SendChatAsync(text);
    }

    private async void QuickReaction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Content is string emoji && _partyClient.IsConnected)
            await _partyClient.SendChatAsync(emoji);
    }

    private void FullscreenChatToast_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.WatchParty.ShowFullscreenChatToasts = FullscreenChatToastCheck.IsChecked == true;
        SettingsStore.Save(_settings);
    }

    private void GitHubRepoBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var normalized = UpdateService.NormalizeRepoSlug(GitHubRepoBox.Text);
        GitHubRepoBox.Text = normalized;
        _settings.GitHubUpdateRepo = normalized;
        SettingsStore.Save(_settings);
        UpdateStatusText.Text = string.IsNullOrWhiteSpace(normalized)
            ? "Set GitHub repo (owner/repo) to enable OTA updates."
            : $"OTA repo: github.com/{normalized}";
    }

    private async void CheckUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        var normalized = UpdateService.NormalizeRepoSlug(GitHubRepoBox.Text);
        GitHubRepoBox.Text = normalized;
        _settings.GitHubUpdateRepo = normalized;
        SettingsStore.Save(_settings);
        await CheckForUpdatesAsync(silentIfUpToDate: false);
    }

    private async Task CheckForUpdatesAsync(bool silentIfUpToDate)
    {
        string repo = UpdateService.ResolveEffectiveRepo(_settings.GitHubUpdateRepo);
        if (string.IsNullOrWhiteSpace(repo))
        {
            if (!silentIfUpToDate)
                UpdateStatusText.Text = "Enter a GitHub repository first (e.g. yourname/rtx-iptv-player).";
            return;
        }

        CheckUpdateBtn.IsEnabled = false;
        if (!silentIfUpToDate)
            UpdateStatusText.Text = $"Checking github.com/{repo}...";

        try
        {
            var info = await UpdateService.CheckForUpdateAsync(repo);
            if (!info.IsUpdateAvailable)
            {
                UpdateStatusText.Text = $"Up to date (v{info.CurrentVersion}).";
                return;
            }

            UpdateStatusText.Text = $"Update available: v{info.LatestVersion} (current v{info.CurrentVersion})";
            string notesSnippet = string.IsNullOrWhiteSpace(info.ReleaseNotes)
                ? "New version available on GitHub Releases."
                : (info.ReleaseNotes.Length > 450 ? info.ReleaseNotes[..450] + "..." : info.ReleaseNotes);

            var prompt = $"A new version of RTX IPTV Player is available!\n\n" +
                         $"Current: v{info.CurrentVersion}\n" +
                         $"Latest:  v{info.LatestVersion}\n\n" +
                         $"{notesSnippet}\n\n" +
                         (string.IsNullOrWhiteSpace(info.AssetDownloadUrl)
                             ? "Open the GitHub Releases page in your browser?"
                             : "Download and install the update now? (The app will restart automatically.)");

            var answer = MessageBox.Show(this, prompt, "RTX IPTV Player Update Available",
                MessageBoxButton.YesNo, MessageBoxImage.Information);

            if (answer != MessageBoxResult.Yes) return;

            if (string.IsNullOrWhiteSpace(info.AssetDownloadUrl))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = info.ReleasePageUrl,
                    UseShellExecute = true
                });
                return;
            }

            UpdateStatusText.Text = "Downloading update (0%)...";
            var progress = new Progress<double>(pct =>
                Dispatcher.BeginInvoke(() => UpdateStatusText.Text = $"Downloading update ({pct:0}%)..."));

            await UpdateService.DownloadAndStageWindowsUpdateAsync(info, progress);
            UpdateStatusText.Text = "Applying update & restarting...";
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            if (!silentIfUpToDate)
                UpdateStatusText.Text = $"Update check failed: {ex.Message}";
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
        }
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
        if (combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }
}
