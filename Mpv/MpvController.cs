using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using RtxIptvPlayer.Models;

namespace RtxIptvPlayer.Mpv;

public enum VsrStatusKind
{
    Idle,
    Active,
    StandbyNativeRes,
    Disabled,
    SoftwareDecodeFallback,
    Ai60fpsActive
}

public sealed record PlaybackTelemetry(
    bool IsPlaying,
    bool IsPaused,
    bool IsBuffering,
    int BufferingPercent,
    int SourceWidth,
    int SourceHeight,
    int OutputWidth,
    int OutputHeight,
    string VideoCodec,
    string HwDecCurrent,
    double Fps,
    string MediaTitle,
    string ActiveFilter,
    VsrStatusKind VsrStatus,
    string VsrStatusText,
    string GpuAdapter,
    double TimePos = 0,
    double Duration = 0,
    bool IsSeekable = false);

public sealed class MpvController : IDisposable
{
    private readonly object _lock = new();
    private IntPtr _ctx = IntPtr.Zero;
    private Thread? _eventThread;
    private volatile bool _disposed;

    private string _gpuAdapter = "Auto";
    private bool _isRtxGpu;
    private int _displayHeight = 1440;

    // Live mpv observed state
    private int _sourceW;
    private int _sourceH;
    private int _outW;
    private int _outH;
    private string _videoCodec = string.Empty;
    private string _hwDecCurrent = string.Empty;
    private string _videoGamma = string.Empty;
    private double _fps;
    private double _timePos;
    private double _duration;
    private bool _isSeekable;
    private bool _isPaused;
    private bool _coreIdle = true;
    private int _bufferingPct = 100;
    private string _mediaTitle = string.Empty;
    private string _activeFilter = string.Empty;
    private string _activeShadersKey = string.Empty;
    private bool _gpuInverseHdrActive;
    private string? _lastUrl;
    private string? _lastAudioUrl;
    private string? _lastUserAgent;
    private string? _lastReferrer;

    // VSR & Frame Rate settings
    private VsrActivationMode _vsrMode = VsrActivationMode.AutoBelowDisplay;
    private double _vsrScale = 2.0;
    private bool _rtxHdrEnabled;
    private DeinterlaceMode _deinterlace = DeinterlaceMode.AutoInterlacedOnly;
    private FrameRateMode _frameRateMode = FrameRateMode.Native;
    private ShaderUpscaleMode _shaderUpscaler = ShaderUpscaleMode.FsrcnnxFastCas;
    private string _defaultUserAgent = "VLC/3.0.21 LibVLC/3.0.21";
    private string? _rifeScriptPath;
    private string _shadersDir = string.Empty;
    private bool _vapourSynthReady;

    public event Action<PlaybackTelemetry>? TelemetryChanged;
    public event Action<string>? LogReceived;
    public event Action<string>? StreamError;
    public event Action? VideoDoubleClicked;
    public event Action? VideoClicked;
    public event Action? PlaybackEndedNaturally;

    public string GpuAdapter => _gpuAdapter;
    public bool IsRtxGpu => _isRtxGpu;
    public bool IsInitialized => _ctx != IntPtr.Zero;
    public bool IsAiRifeAvailable => _vapourSynthReady;

    private void ConfigurePortableVapourSynth()
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            var vsRoot = Path.Combine(baseDir, "vapoursynth");
            var vsPkgDir = Path.Combine(vsRoot, "Lib", "site-packages", "vapoursynth");
            var vsScriptDll = Path.Combine(vsPkgDir, "vsscript.dll");
            var rifeScript = Path.Combine(vsRoot, "rife_60fps.vpy");

            if (File.Exists(vsScriptDll) && File.Exists(rifeScript))
            {
                var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                var extraPath = $"{vsRoot};{vsPkgDir}";
                if (!currentPath.Contains(vsRoot, StringComparison.OrdinalIgnoreCase))
                    Environment.SetEnvironmentVariable("PATH", $"{extraPath};{currentPath}");

                Environment.SetEnvironmentVariable("VSSCRIPT_PATH", vsScriptDll);
                Environment.SetEnvironmentVariable("PYTHONHOME", vsRoot);

                _rifeScriptPath = rifeScript;
                _vapourSynthReady = true;
                Log($"[init] Portable VapourSynth + RIFE ready: {vsScriptDll}");
            }
            else
            {
                _vapourSynthReady = false;
                Log("[init] Portable VapourSynth bundle not found (AI 60fps disabled).");
            }
        }
        catch (Exception ex)
        {
            _vapourSynthReady = false;
            Log($"[warn] VapourSynth environment setup failed: {ex.Message}");
        }
    }

    public void Initialize(IntPtr hwnd, AppSettings settings, int displayHeight)
    {
        lock (_lock)
        {
            if (_ctx != IntPtr.Zero) return;

            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RtxIptvPlayer");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "engine.log"), string.Empty);
            }
            catch { }

            ConfigurePortableVapourSynth();
            _shadersDir = Path.Combine(AppContext.BaseDirectory, "shaders");

            _displayHeight = Math.Max(720, displayHeight);
            _vsrMode = settings.VsrMode;
            _vsrScale = settings.VsrScale;
            _rtxHdrEnabled = settings.RtxHdrEnabled;
            _deinterlace = settings.Deinterlace;
            _frameRateMode = settings.FrameRate;
            _shaderUpscaler = settings.ShaderUpscaler;
            _defaultUserAgent = string.IsNullOrWhiteSpace(settings.DefaultUserAgent)
                ? "VLC/3.0.21 LibVLC/3.0.21"
                : settings.DefaultUserAgent;

            _ctx = LibMpv.mpv_create();
            if (_ctx == IntPtr.Zero)
                throw new InvalidOperationException("Failed to create libmpv context.");

            // Detect NVIDIA GPU so multi-GPU systems (Intel iGPU + RTX) always use the RTX card;
            // safely handle AMD/Intel/GTX PCs (for friends without an RTX card)
            var nvidiaGpu = LibMpv.FindNvidiaGpuName();
            if (!string.IsNullOrEmpty(nvidiaGpu))
            {
                _gpuAdapter = nvidiaGpu;
                _isRtxGpu = nvidiaGpu.Contains("RTX", StringComparison.OrdinalIgnoreCase);
                SetOption("d3d11-adapter", nvidiaGpu);
                Log($"[init] Selected NVIDIA D3D11 adapter: {nvidiaGpu} (RTX VSR supported: {_isRtxGpu})");
            }
            else
            {
                _gpuAdapter = "System Default";
                _isRtxGpu = false;
                Log("[init] Non-NVIDIA GPU detected; RTX VSR hardware path disabled automatically (GLSL shaders available).");
            }

            // Core D3D11 zero-copy pipeline required for NVIDIA RTX VSR (d3d11vpp)
            SetOption("wid", hwnd.ToInt64().ToString(CultureInfo.InvariantCulture));
            SetOption("vo", "gpu-next");
            SetOption("gpu-api", "d3d11");
            SetOption("hwdec", _frameRateMode == FrameRateMode.AiRife60fps && _vapourSynthReady ? "d3d11va-copy" : "d3d11va");
            SetOption("hwdec-codecs", "all");

            // Smooth Motion (GPU temporal interpolation) defaults
            SetOption("tscale", "oversample");
            if (_frameRateMode == FrameRateMode.SmoothMotion)
            {
                SetOption("video-sync", "display-resample");
                SetOption("interpolation", "yes");
            }
            else
            {
                SetOption("video-sync", "audio");
                SetOption("interpolation", "no");
            }

            // UI & playback ergonomics
            SetOption("idle", "yes");
            SetOption("keep-open", "no");
            SetOption("osc", "no");
            SetOption("osd-level", "1");
            SetOption("input-default-bindings", "no");
            SetOption("input-vo-keyboard", "no");
            SetOption("cursor-autohide", "no");
            SetOption("ytdl", "no");
            SetOption("volume-max", "150");
            SetOption("volume", Math.Clamp(settings.Volume, 0, 150).ToString("0", CultureInfo.InvariantCulture));
            SetOption("mute", settings.Muted ? "yes" : "no");

            // IPTV / live network stream resilience
            SetOption("cache", "yes");
            SetOption("demuxer-max-bytes", "64MiB");
            SetOption("demuxer-max-back-bytes", "16MiB");
            SetOption("network-timeout", "15");
            SetOption("user-agent", _defaultUserAgent);
            SetOption("stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_delay_max=5");

            // High-quality scaling, downscaling, and HDR colorspace signaling
            SetOption("scale", "ewa_lanczossharp");
            SetOption("dscale", "mitchell");
            SetOption("correct-downscaling", "yes");
            SetOption("target-colorspace-hint", "yes");
            SetOption("tone-mapping", "bt.2446a");
            SetOption("tone-mapping-max-boost", "1.5");

            LibMpv.mpv_request_log_messages(_ctx, "info");

            int initErr = LibMpv.mpv_initialize(_ctx);
            if (initErr < 0)
            {
                var errMsg = LibMpv.GetErrorString(initErr);
                LibMpv.mpv_terminate_destroy(_ctx);
                _ctx = IntPtr.Zero;
                throw new InvalidOperationException($"libmpv initialization failed: {errMsg}");
            }

            Observe("video-params/w", LibMpv.MPV_FORMAT_INT64);
            Observe("video-params/h", LibMpv.MPV_FORMAT_INT64);
            Observe("video-out-params/w", LibMpv.MPV_FORMAT_INT64);
            Observe("video-out-params/h", LibMpv.MPV_FORMAT_INT64);
            Observe("video-codec", LibMpv.MPV_FORMAT_STRING);
            Observe("hwdec-current", LibMpv.MPV_FORMAT_STRING);
            Observe("video-params/gamma", LibMpv.MPV_FORMAT_STRING);
            Observe("estimated-vf-fps", LibMpv.MPV_FORMAT_DOUBLE);
            Observe("pause", LibMpv.MPV_FORMAT_FLAG);
            Observe("core-idle", LibMpv.MPV_FORMAT_FLAG);
            Observe("cache-buffering-state", LibMpv.MPV_FORMAT_INT64);
            Observe("media-title", LibMpv.MPV_FORMAT_STRING);
            Observe("time-pos", LibMpv.MPV_FORMAT_DOUBLE);
            Observe("duration", LibMpv.MPV_FORMAT_DOUBLE);
            Observe("seekable", LibMpv.MPV_FORMAT_FLAG);

            // Forward video-surface clicks & double-clicks to host app (focus clear + fullscreen toggle)
            LibMpv.Command(_ctx, "keybind", "MBTN_LEFT", "script-message video-clicked");
            LibMpv.Command(_ctx, "keybind", "MBTN_LEFT_DBL", "script-message toggle-fullscreen");

            _eventThread = new Thread(EventLoop)
            {
                IsBackground = true,
                Name = "libmpv-event-loop"
            };
            _eventThread.Start();

            Log($"[init] libmpv initialized (vo=gpu-next, gpu-api=d3d11, hwdec=d3d11va, displayH={_displayHeight}p)");
            EmitTelemetry();
        }
    }

    public void UpdateDisplayHeight(int displayHeight)
    {
        if (displayHeight < 480) return;
        bool changed;
        lock (_lock)
        {
            changed = _displayHeight != displayHeight;
            _displayHeight = displayHeight;
        }
        if (changed)
            RecomputeAndApplyFilter();
    }

    public void UpdateVsrSettings(
        VsrActivationMode mode,
        double scale,
        bool rtxHdr,
        DeinterlaceMode deint,
        FrameRateMode frameRate,
        ShaderUpscaleMode shaderUpscaler)
    {
        bool needHwDecSwitch;
        bool useCopyHwDec;
        bool useSmoothMotion;

        lock (_lock)
        {
            bool prevAi = _frameRateMode == FrameRateMode.AiRife60fps && _vapourSynthReady;
            _vsrMode = mode;
            _vsrScale = scale;
            _rtxHdrEnabled = rtxHdr;
            _deinterlace = deint;
            _frameRateMode = frameRate;
            _shaderUpscaler = shaderUpscaler;

            useCopyHwDec = _frameRateMode == FrameRateMode.AiRife60fps && _vapourSynthReady;
            needHwDecSwitch = prevAi != useCopyHwDec;
            useSmoothMotion = _frameRateMode == FrameRateMode.SmoothMotion;

            if (_ctx != IntPtr.Zero)
            {
                if (useSmoothMotion)
                {
                    LibMpv.mpv_set_property_string(_ctx, "video-sync", "display-resample");
                    LibMpv.mpv_set_property_string(_ctx, "interpolation", "yes");
                }
                else
                {
                    LibMpv.mpv_set_property_string(_ctx, "interpolation", "no");
                    LibMpv.mpv_set_property_string(_ctx, "video-sync", "audio");
                }

                if (needHwDecSwitch)
                {
                    // Clear existing filter before switching hwdec mode so d3d11vpp/vapoursynth never mismatch frames
                    LibMpv.mpv_set_property_string(_ctx, "vf", string.Empty);
                    _activeFilter = string.Empty;
                    LibMpv.mpv_set_property_string(_ctx, "hwdec", useCopyHwDec ? "d3d11va-copy" : "d3d11va");
                    Log($"[fps] Switched hwdec to {(useCopyHwDec ? "d3d11va-copy (AI 60fps RIFE)" : "d3d11va (zero-copy RTX VSR)")}");
                }
            }
        }

        RecomputeAndApplyFilter();
    }

    public void PlayUrl(
        string url,
        string? userAgent = null,
        string? referrer = null,
        string? audioUrl = null,
        double startSeconds = 0,
        IReadOnlyList<string>? subtitleUrls = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return;

        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;

            _lastUrl = url.Trim();
            _lastAudioUrl = string.IsNullOrWhiteSpace(audioUrl) ? null : audioUrl.Trim();
            _lastUserAgent = userAgent;
            _lastReferrer = referrer;

            // Reset stream state before load
            _sourceW = 0;
            _sourceH = 0;
            _outW = 0;
            _outH = 0;
            _videoCodec = string.Empty;
            _hwDecCurrent = string.Empty;
            _videoGamma = string.Empty;
            _fps = 0;
            _timePos = 0;
            _duration = 0;
            _isSeekable = false;
            _bufferingPct = 0;

            var ua = string.IsNullOrWhiteSpace(userAgent) ? _defaultUserAgent : userAgent;
            LibMpv.mpv_set_property_string(_ctx, "user-agent", ua);
            LibMpv.mpv_set_property_string(_ctx, "referrer", referrer ?? string.Empty);

            // Seek straight to resume timestamp if provided (e.g. Jellyfin Continue Watching)
            LibMpv.mpv_set_property_string(_ctx, "start",
                startSeconds > 1.0 ? startSeconds.ToString("0.###", CultureInfo.InvariantCulture) : "none");

            // Attach or clear external audio track (used for YouTube DASH streams)
            LibMpv.Command(_ctx, "change-list", "audio-files", "clr", "");
            if (!string.IsNullOrEmpty(_lastAudioUrl))
                LibMpv.Command(_ctx, "change-list", "audio-files", "append", _lastAudioUrl);

            // Attach or clear external subtitles (used for Jellyfin external SRT/ASS tracks)
            LibMpv.Command(_ctx, "change-list", "sub-files", "clr", "");
            if (subtitleUrls != null)
            {
                foreach (var subUrl in subtitleUrls)
                {
                    if (!string.IsNullOrWhiteSpace(subUrl))
                        LibMpv.Command(_ctx, "change-list", "sub-files", "append", subUrl.Trim());
                }
            }

            // Clear old filter before stream probe so non-d3d11va streams don't fail on startup
            LibMpv.mpv_set_property_string(_ctx, "vf", string.Empty);
            _activeFilter = string.Empty;

            // Ensure playback is unpaused when loading a new channel
            LibMpv.mpv_set_property_string(_ctx, "pause", "no");

            Log($"[play] Loading stream: {(_lastUrl.Length > 140 ? _lastUrl[..140] + "..." : _lastUrl)}");
            int err = LibMpv.Command(_ctx, "loadfile", _lastUrl, "replace");
            if (err < 0)
            {
                var msg = $"Failed to open stream: {LibMpv.GetErrorString(err)}";
                Log($"[error] {msg}");
                StreamError?.Invoke(msg);
            }
        }

        EmitTelemetry();
    }

    public void CycleAudioTrack()
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.Command(_ctx, "cycle", "audio");
            var aid = LibMpv.GetPropertyString(_ctx, "aid");
            var title = LibMpv.GetPropertyString(_ctx, "current-tracks/audio/title");
            var lang = LibMpv.GetPropertyString(_ctx, "current-tracks/audio/lang");
            var codec = LibMpv.GetPropertyString(_ctx, "current-tracks/audio/codec");

            string desc = string.Equals(aid, "no", StringComparison.OrdinalIgnoreCase)
                ? "Audio: Off"
                : BuildTrackLabel("Audio", aid, lang, title, codec);
            LibMpv.Command(_ctx, "show-text", desc, "2400");
        }
    }

    public void CycleSubtitleTrack()
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.Command(_ctx, "cycle", "sub");
            var sid = LibMpv.GetPropertyString(_ctx, "sid");
            var title = LibMpv.GetPropertyString(_ctx, "current-tracks/sub/title");
            var lang = LibMpv.GetPropertyString(_ctx, "current-tracks/sub/lang");
            var codec = LibMpv.GetPropertyString(_ctx, "current-tracks/sub/codec");

            string desc = string.Equals(sid, "no", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(sid)
                ? "Subtitles: Off"
                : BuildTrackLabel("Subtitles", sid, lang, title, codec);
            LibMpv.Command(_ctx, "show-text", desc, "2400");
        }
    }

    private static string BuildTrackLabel(string kind, string? id, string? lang, string? title, string? codec)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(title)) parts.Add(title);
        if (!string.IsNullOrWhiteSpace(lang) && (string.IsNullOrWhiteSpace(title) || !title.Contains(lang, StringComparison.OrdinalIgnoreCase)))
            parts.Add(lang.ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(codec)) parts.Add(codec.ToUpperInvariant());
        string detail = parts.Count > 0 ? string.Join(" • ", parts) : $"Track #{id}";
        return $"{kind}: {detail}";
    }

    public void ReloadCurrent()
    {
        if (!string.IsNullOrWhiteSpace(_lastUrl))
            PlayUrl(_lastUrl, _lastUserAgent, _lastReferrer, _lastAudioUrl);
    }

    public void SeekTo(double seconds)
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.Command(_ctx, "seek", Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture), "absolute");
        }
    }

    public void SeekRelative(double deltaSeconds)
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.Command(_ctx, "seek", deltaSeconds.ToString("0.###", CultureInfo.InvariantCulture), "relative");
        }
    }

    public void StartStreamRecord(string outputPath)
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            int err = LibMpv.mpv_set_property_string(_ctx, "stream-record", outputPath);
            if (err < 0)
                Log($"[warn] stream-record failed: {LibMpv.GetErrorString(err)}");
            else
                Log($"[rec] Recording started: {outputPath}");
        }
    }

    public void StopStreamRecord()
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.mpv_set_property_string(_ctx, "stream-record", string.Empty);
            Log("[rec] Recording stopped.");
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.Command(_ctx, "stop");
            _sourceW = 0;
            _sourceH = 0;
            _outW = 0;
            _outH = 0;
            _videoCodec = string.Empty;
            _hwDecCurrent = string.Empty;
            _videoGamma = string.Empty;
            _fps = 0;
            _activeFilter = string.Empty;
            _coreIdle = true;
        }
        EmitTelemetry();
    }

    public void TogglePause()
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.Command(_ctx, "cycle", "pause");
        }
    }

    public void SetPause(bool paused)
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.mpv_set_property_string(_ctx, "pause", paused ? "yes" : "no");
        }
    }

    public void SetPlaybackSpeed(double speed)
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            var clamped = Math.Clamp(speed, 0.5, 2.0);
            LibMpv.mpv_set_property_string(_ctx, "speed", clamped.ToString("0.###", CultureInfo.InvariantCulture));
        }
    }

    public void SetVolume(double volume)
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.mpv_set_property_string(_ctx, "volume",
                Math.Clamp(volume, 0, 150).ToString("0", CultureInfo.InvariantCulture));
        }
    }

    public void SetMute(bool muted)
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.mpv_set_property_string(_ctx, "mute", muted ? "yes" : "no");
        }
    }

    public void ShowOsdMessage(string text, int durationMs = 2200)
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.Command(_ctx, "show-text", text, durationMs.ToString(CultureInfo.InvariantCulture));
        }
    }

    public void SetFullscreenMode(bool isFullscreen)
    {
        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;
            LibMpv.mpv_set_property_string(_ctx, "cursor-autohide", isFullscreen ? "2500" : "no");
        }
    }

    private void RecomputeAndApplyFilter()
    {
        var logs = new List<string>();

        lock (_lock)
        {
            if (_ctx == IntPtr.Zero) return;

            var (desiredFilter, status) = ComputeDesiredFilterLocked();

            if (!string.Equals(desiredFilter, _activeFilter, StringComparison.Ordinal))
            {
                int err = LibMpv.mpv_set_property_string(_ctx, "vf", desiredFilter);
                if (err < 0)
                {
                    logs.Add($"[warn] Failed to set vf='{desiredFilter}': {LibMpv.GetErrorString(err)}");
                }
                else
                {
                    _activeFilter = desiredFilter;
                    logs.Add(string.IsNullOrEmpty(desiredFilter)
                        ? "[vsr] Cleared video filter chain (native passthrough)."
                        : $"[vsr] Applied filter: {desiredFilter}");
                }
            }

            // Apply alternative GPU GLSL neural upscaling shaders when AI 60fps RIFE pauses RTX VSR,
            // OR on non-RTX GPUs when the user has VSR enabled (universal GPU upscaler fallback!)
            bool inAi60Mode = status == VsrStatusKind.Ai60fpsActive;
            bool nonRtxShaderFallback = !_isRtxGpu && _vsrMode != VsrActivationMode.Off && _sourceH > 0 && _sourceH < _displayHeight;
            bool shouldUseShaders = (inAi60Mode || nonRtxShaderFallback) && _shaderUpscaler != ShaderUpscaleMode.Off && _sourceH > 0;
            string desiredShadersKey = shouldUseShaders ? _shaderUpscaler.ToString() : string.Empty;

            if (!string.Equals(desiredShadersKey, _activeShadersKey, StringComparison.Ordinal))
            {
                LibMpv.Command(_ctx, "change-list", "glsl-shaders", "clr", "");
                if (shouldUseShaders)
                {
                    var shaderFiles = GetShaderFilesForMode(_shaderUpscaler);
                    var applied = new List<string>();
                    foreach (var file in shaderFiles)
                    {
                        var fullPath = Path.Combine(_shadersDir, file);
                        if (File.Exists(fullPath))
                        {
                            LibMpv.Command(_ctx, "change-list", "glsl-shaders", "append", fullPath);
                            applied.Add(file);
                        }
                    }
                    logs.Add(applied.Count > 0
                        ? $"[shader] Active GPU neural shaders: {string.Join(" + ", applied)}"
                        : "[warn] Selected GLSL shaders not found in shaders/ folder.");
                }
                else if (!string.IsNullOrEmpty(_activeShadersKey))
                {
                    logs.Add("[shader] Cleared GLSL shaders (RTX VSR / passthrough active).");
                }
                _activeShadersKey = desiredShadersKey;
            }

            // Apply alternative GPU Inverse Tone Mapping (SDR -> HDR) in AI 60fps mode when HDR is toggled ON
            bool isNativeHdr = string.Equals(_videoGamma, "pq", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(_videoGamma, "hlg", StringComparison.OrdinalIgnoreCase);
            bool wantGpuInverseHdr = inAi60Mode && _rtxHdrEnabled && !isNativeHdr && _sourceH > 0;

            if (wantGpuInverseHdr != _gpuInverseHdrActive)
            {
                if (wantGpuInverseHdr)
                {
                    LibMpv.mpv_set_property_string(_ctx, "target-trc", "pq");
                    LibMpv.mpv_set_property_string(_ctx, "target-prim", "bt.2020");
                    LibMpv.mpv_set_property_string(_ctx, "target-peak", "1000");
                    LibMpv.mpv_set_property_string(_ctx, "inverse-tone-mapping", "yes");
                    logs.Add("[hdr] Enabled GPU Inverse Tone Mapping (SDR -> PQ/BT.2020 HDR for AI 60fps).");
                }
                else
                {
                    LibMpv.mpv_set_property_string(_ctx, "inverse-tone-mapping", "no");
                    LibMpv.mpv_set_property_string(_ctx, "target-trc", "auto");
                    LibMpv.mpv_set_property_string(_ctx, "target-prim", "auto");
                    LibMpv.mpv_set_property_string(_ctx, "target-peak", "auto");
                    logs.Add("[hdr] Disabled GPU Inverse Tone Mapping.");
                }
                _gpuInverseHdrActive = wantGpuInverseHdr;
            }
        }

        foreach (var l in logs)
            Log(l);

        EmitTelemetry();
    }

    private static string[] GetShaderFilesForMode(ShaderUpscaleMode mode) => mode switch
    {
        ShaderUpscaleMode.FsrcnnxFastCas => new[] { "FSRCNNX_x2_8-0-4-1.glsl", "CAS-scaled.glsl", "SSimDownscaler.glsl" },
        ShaderUpscaleMode.FsrcnnxHqCas => new[] { "KrigBilateral.glsl", "FSRCNNX_x2_16-0-4-1.glsl", "CAS-scaled.glsl", "SSimDownscaler.glsl" },
        ShaderUpscaleMode.ArtCnn => new[] { "ArtCNN_C4F16.glsl", "SSimDownscaler.glsl" },
        ShaderUpscaleMode.CasOnly => new[] { "CAS-scaled.glsl" },
        _ => Array.Empty<string>()
    };

    private (string Filter, VsrStatusKind Status) ComputeDesiredFilterLocked()
    {
        if (_sourceH <= 0 || _sourceW <= 0)
            return (string.Empty, VsrStatusKind.Idle);

        // AI 60fps RIFE via portable VapourSynth (Vulkan on RTX GPU)
        if (_frameRateMode == FrameRateMode.AiRife60fps && _vapourSynthReady && !string.IsNullOrEmpty(_rifeScriptPath))
        {
            var utf8ByteLen = System.Text.Encoding.UTF8.GetByteCount(_rifeScriptPath);
            var vsFilter = $"vapoursynth=file=%{utf8ByteLen}%{_rifeScriptPath}:buffered-frames=12:concurrent-frames=8";
            return (vsFilter, VsrStatusKind.Ai60fpsActive);
        }

        // Non-RTX GPUs (AMD, Intel, GTX): never request NVIDIA VSR D3D11 extension so friends' PCs never error
        if (!_isRtxGpu)
        {
            return (string.Empty, VsrStatusKind.Disabled);
        }

        bool hasD3d11HwDec = string.Equals(_hwDecCurrent, "d3d11va", StringComparison.OrdinalIgnoreCase);

        if (!hasD3d11HwDec)
        {
            // Never attach d3d11vpp to software-decoded frames (prevents freezes/errors)
            return (string.Empty, _vsrMode == VsrActivationMode.Off
                ? VsrStatusKind.Disabled
                : VsrStatusKind.SoftwareDecodeFallback);
        }

        bool wantVsr = _vsrMode switch
        {
            VsrActivationMode.Off => false,
            VsrActivationMode.AlwaysOn => true,
            VsrActivationMode.AutoBelowDisplay => _sourceH < _displayHeight,
            VsrActivationMode.AutoBelow4K => _sourceH < 2160,
            _ => false
        };

        if (!wantVsr && !_rtxHdrEnabled)
        {
            var status = _vsrMode == VsrActivationMode.Off
                ? VsrStatusKind.Disabled
                : VsrStatusKind.StandbyNativeRes;

            // Keep lightweight hardware deinterlacing on D3D11 if enabled
            if (_deinterlace != DeinterlaceMode.Off)
            {
                var deintPart = _deinterlace == DeinterlaceMode.AutoInterlacedOnly
                    ? "deint=yes:interlaced-only=yes"
                    : "deint=yes:interlaced-only=no";
                return ($"d3d11vpp={deintPart}", status);
            }

            return (string.Empty, status);
        }

        var parts = new List<string>();

        if (wantVsr)
        {
            double scale = _vsrScale > 0.0
                ? Math.Clamp(_vsrScale, 1.25, 4.0)
                : Math.Clamp(Math.Round((double)_displayHeight / _sourceH, 2), 1.25, 4.0);

            parts.Add($"scale={scale.ToString("0.##", CultureInfo.InvariantCulture)}");
            parts.Add("scaling-mode=nvidia");
        }

        if (_rtxHdrEnabled)
        {
            parts.Add("nvidia-true-hdr=yes");
        }

        switch (_deinterlace)
        {
            case DeinterlaceMode.AutoInterlacedOnly:
                parts.Add("deint=yes");
                parts.Add("interlaced-only=yes");
                parts.Add("mode=adaptive");
                break;
            case DeinterlaceMode.ForceOn:
                parts.Add("deint=yes");
                parts.Add("interlaced-only=no");
                parts.Add("mode=adaptive");
                break;
            case DeinterlaceMode.Off:
                parts.Add("deint=no");
                break;
        }

        var filterString = "d3d11vpp=" + string.Join(':', parts);
        return (filterString, wantVsr ? VsrStatusKind.Active : VsrStatusKind.StandbyNativeRes);
    }

    private void EventLoop()
    {
        while (!_disposed)
        {
            IntPtr ctx = _ctx;
            if (ctx == IntPtr.Zero) break;

            IntPtr eventPtr = LibMpv.mpv_wait_event(ctx, 0.25);
            if (eventPtr == IntPtr.Zero) continue;

            var ev = Marshal.PtrToStructure<LibMpv.MpvEvent>(eventPtr);
            if (ev.EventId == LibMpv.MPV_EVENT_NONE) continue;
            if (ev.EventId == LibMpv.MPV_EVENT_SHUTDOWN) break;

            switch (ev.EventId)
            {
                case LibMpv.MPV_EVENT_LOG_MESSAGE:
                    HandleLogEvent(ev.Data);
                    break;

                case LibMpv.MPV_EVENT_PROPERTY_CHANGE:
                    HandlePropertyChange(ev.Data);
                    break;

                case LibMpv.MPV_EVENT_CLIENT_MESSAGE:
                    HandleClientMessage(ev.Data);
                    break;

                case LibMpv.MPV_EVENT_VIDEO_RECONFIG:
                    RecomputeAndApplyFilter();
                    break;

                case LibMpv.MPV_EVENT_FILE_LOADED:
                    Log("[play] Stream opened.");
                    RecomputeAndApplyFilter();
                    break;

                case LibMpv.MPV_EVENT_END_FILE:
                    HandleEndFile(ev.Data);
                    break;

                case LibMpv.MPV_EVENT_IDLE:
                    lock (_lock)
                    {
                        _coreIdle = true;
                        _sourceW = 0;
                        _sourceH = 0;
                        _outW = 0;
                        _outH = 0;
                        _fps = 0;
                    }
                    EmitTelemetry();
                    break;
            }
        }
    }

    private void HandleClientMessage(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        var cm = Marshal.PtrToStructure<LibMpv.MpvEventClientMessage>(data);
        if (cm.NumArgs <= 0 || cm.Args == IntPtr.Zero) return;
        var arg0Ptr = Marshal.ReadIntPtr(cm.Args);
        var msg = LibMpv.PtrToUtf8(arg0Ptr);
        if (string.Equals(msg, "toggle-fullscreen", StringComparison.OrdinalIgnoreCase))
            VideoDoubleClicked?.Invoke();
        else if (string.Equals(msg, "video-clicked", StringComparison.OrdinalIgnoreCase))
            VideoClicked?.Invoke();
    }

    private void HandleLogEvent(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        var msg = Marshal.PtrToStructure<LibMpv.MpvEventLogMessage>(data);
        var prefix = LibMpv.PtrToUtf8(msg.Prefix) ?? "mpv";
        var level = LibMpv.PtrToUtf8(msg.Level) ?? "info";
        var text = (LibMpv.PtrToUtf8(msg.Text) ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text)) return;

        // Filter out overly noisy messages while keeping d3d11 / d3d11vpp / errors / warnings
        bool isImportant =
            level is "error" or "fatal" or "warn" ||
            prefix.Contains("d3d11", StringComparison.OrdinalIgnoreCase) ||
            prefix.Contains("vapoursynth", StringComparison.OrdinalIgnoreCase) ||
            prefix.Contains("vd", StringComparison.OrdinalIgnoreCase) ||
            prefix.Contains("vo", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("VO:", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("d3d11", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("vapoursynth", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("rife", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("nvidia", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("super", StringComparison.OrdinalIgnoreCase);

        if (isImportant)
            Log($"[{prefix}/{level}] {text}");
    }

    private void HandleEndFile(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        var end = Marshal.PtrToStructure<LibMpv.MpvEventEndFile>(data);
        // Reason 0 = MPV_END_FILE_REASON_EOF (finished playing naturally)
        if (end.Reason == 0)
        {
            PlaybackEndedNaturally?.Invoke();
        }
        // Reason 4 = MPV_END_FILE_REASON_ERROR
        else if (end.Reason == 4 && end.Error < 0)
        {
            var errText = LibMpv.GetErrorString(end.Error);
            Log($"[error] Stream ended with error: {errText}");
            StreamError?.Invoke($"Stream error: {errText}");
        }
    }

    private void HandlePropertyChange(IntPtr data)
    {
        if (data == IntPtr.Zero) return;
        var prop = Marshal.PtrToStructure<LibMpv.MpvEventProperty>(data);
        var name = LibMpv.PtrToUtf8(prop.Name);
        if (string.IsNullOrEmpty(name)) return;

        bool needFilterRecalc = false;

        lock (_lock)
        {
            switch (name)
            {
                case "video-params/w":
                    _sourceW = prop.Format == LibMpv.MPV_FORMAT_INT64 && prop.Data != IntPtr.Zero
                        ? (int)Marshal.ReadInt64(prop.Data) : 0;
                    needFilterRecalc = true;
                    break;

                case "video-params/h":
                    _sourceH = prop.Format == LibMpv.MPV_FORMAT_INT64 && prop.Data != IntPtr.Zero
                        ? (int)Marshal.ReadInt64(prop.Data) : 0;
                    needFilterRecalc = true;
                    break;

                case "video-out-params/w":
                    _outW = prop.Format == LibMpv.MPV_FORMAT_INT64 && prop.Data != IntPtr.Zero
                        ? (int)Marshal.ReadInt64(prop.Data) : 0;
                    break;

                case "video-out-params/h":
                    _outH = prop.Format == LibMpv.MPV_FORMAT_INT64 && prop.Data != IntPtr.Zero
                        ? (int)Marshal.ReadInt64(prop.Data) : 0;
                    break;

                case "video-codec":
                    _videoCodec = ReadStringProp(prop);
                    break;

                case "hwdec-current":
                    _hwDecCurrent = ReadStringProp(prop);
                    needFilterRecalc = true;
                    break;

                case "video-params/gamma":
                    _videoGamma = ReadStringProp(prop);
                    needFilterRecalc = true;
                    break;

                case "estimated-vf-fps":
                    var newFps = prop.Format == LibMpv.MPV_FORMAT_DOUBLE && prop.Data != IntPtr.Zero
                        ? BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.Data)) : 0;
                    if (Math.Abs(newFps - _fps) >= 5.0 && newFps > 1.0)
                        Log($"[fps] Pipeline output framerate: {newFps:0.##} fps");
                    _fps = newFps;
                    break;

                case "pause":
                    _isPaused = prop.Format == LibMpv.MPV_FORMAT_FLAG && prop.Data != IntPtr.Zero
                        && Marshal.ReadInt32(prop.Data) != 0;
                    break;

                case "core-idle":
                    _coreIdle = prop.Format == LibMpv.MPV_FORMAT_FLAG && prop.Data != IntPtr.Zero
                        && Marshal.ReadInt32(prop.Data) != 0;
                    break;

                case "cache-buffering-state":
                    _bufferingPct = prop.Format == LibMpv.MPV_FORMAT_INT64 && prop.Data != IntPtr.Zero
                        ? (int)Marshal.ReadInt64(prop.Data) : 100;
                    break;

                case "media-title":
                    _mediaTitle = ReadStringProp(prop);
                    break;

                case "time-pos":
                    _timePos = prop.Format == LibMpv.MPV_FORMAT_DOUBLE && prop.Data != IntPtr.Zero
                        ? BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.Data)) : 0;
                    break;

                case "duration":
                    _duration = prop.Format == LibMpv.MPV_FORMAT_DOUBLE && prop.Data != IntPtr.Zero
                        ? BitConverter.Int64BitsToDouble(Marshal.ReadInt64(prop.Data)) : 0;
                    break;

                case "seekable":
                    _isSeekable = prop.Format == LibMpv.MPV_FORMAT_FLAG && prop.Data != IntPtr.Zero
                        && Marshal.ReadInt32(prop.Data) != 0;
                    break;
            }
        }

        if (needFilterRecalc)
            RecomputeAndApplyFilter();
        else
            EmitTelemetry();
    }

    private static string ReadStringProp(LibMpv.MpvEventProperty prop)
    {
        if (prop.Format != LibMpv.MPV_FORMAT_STRING || prop.Data == IntPtr.Zero)
            return string.Empty;
        var strPtr = Marshal.ReadIntPtr(prop.Data);
        return LibMpv.PtrToUtf8(strPtr) ?? string.Empty;
    }

    private void EmitTelemetry()
    {
        PlaybackTelemetry snap;
        lock (_lock)
        {
            var (_, status) = ComputeDesiredFilterLocked();
            bool isPlaying = !_coreIdle || _sourceH > 0;
            bool isBuffering = isPlaying && _bufferingPct < 100 && !_isPaused;

            string smoothTag = _frameRateMode == FrameRateMode.SmoothMotion ? " + Smooth" : "";
            string aiShaderLabel = _shaderUpscaler switch
            {
                ShaderUpscaleMode.FsrcnnxFastCas => "FSRCNNX+CAS",
                ShaderUpscaleMode.FsrcnnxHqCas => "FSRCNNX HQ",
                ShaderUpscaleMode.ArtCnn => "ArtCNN",
                ShaderUpscaleMode.CasOnly => "CAS",
                _ => "RIFE"
            };
            string aiHdrTag = _gpuInverseHdrActive ? " + GPU HDR" : "";

            string statusText = status switch
            {
                VsrStatusKind.Ai60fpsActive => $"AI 60FPS • {aiShaderLabel}{aiHdrTag}",
                VsrStatusKind.Active => (_vsrScale > 0
                    ? $"RTX VSR ACTIVE • {_vsrScale:0.##}x"
                    : "RTX VSR ACTIVE • Auto") + (_rtxHdrEnabled ? " + HDR" : "") + smoothTag,
                VsrStatusKind.StandbyNativeRes => $"RTX VSR STANDBY • {_sourceH}p" + smoothTag,
                VsrStatusKind.SoftwareDecodeFallback => "VSR N/A • SW Decode" + smoothTag,
                VsrStatusKind.Disabled => _frameRateMode == FrameRateMode.SmoothMotion ? "SMOOTH MOTION ON" : "RTX VSR OFF",
                _ => _frameRateMode == FrameRateMode.AiRife60fps ? "AI 60FPS READY" : "RTX VSR READY"
            };

            string activePipelineDesc = status == VsrStatusKind.Ai60fpsActive
                ? $"RIFE v4.6 + {aiShaderLabel}{aiHdrTag}"
                : _activeFilter;

            snap = new PlaybackTelemetry(
                IsPlaying: isPlaying,
                IsPaused: _isPaused,
                IsBuffering: isBuffering,
                BufferingPercent: _bufferingPct,
                SourceWidth: _sourceW,
                SourceHeight: _sourceH,
                OutputWidth: _outW,
                OutputHeight: _outH,
                VideoCodec: SimplifyCodec(_videoCodec),
                HwDecCurrent: string.IsNullOrEmpty(_hwDecCurrent) ? "sw" : _hwDecCurrent,
                Fps: _fps,
                MediaTitle: _mediaTitle,
                ActiveFilter: activePipelineDesc,
                VsrStatus: status,
                VsrStatusText: statusText,
                GpuAdapter: _gpuAdapter,
                TimePos: _timePos,
                Duration: _duration,
                IsSeekable: _isSeekable);
        }

        TelemetryChanged?.Invoke(snap);
    }

    private static string SimplifyCodec(string codec)
    {
        if (string.IsNullOrWhiteSpace(codec)) return string.Empty;
        int paren = codec.IndexOf('(');
        var clean = paren > 0 ? codec[..paren].Trim() : codec.Trim();
        return clean.Length > 24 ? clean[..24] : clean;
    }

    private void SetOption(string name, string value)
    {
        int err = LibMpv.mpv_set_option_string(_ctx, name, value);
        if (err < 0)
            Log($"[warn] Option {name}={value} failed: {LibMpv.GetErrorString(err)}");
    }

    private void Observe(string name, int format)
    {
        LibMpv.mpv_observe_property(_ctx, 0, name, format);
    }

    private void Log(string line)
    {
        var formatted = $"{DateTime.Now:HH:mm:ss} {line}";
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RtxIptvPlayer");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "engine.log"), formatted + Environment.NewLine);
        }
        catch { }
        LogReceived?.Invoke(formatted);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        IntPtr ctx;
        lock (_lock)
        {
            ctx = _ctx;
            _ctx = IntPtr.Zero;
        }

        if (ctx != IntPtr.Zero)
        {
            LibMpv.mpv_wakeup(ctx);
            _eventThread?.Join(1200);
            LibMpv.mpv_terminate_destroy(ctx);
        }
    }
}
