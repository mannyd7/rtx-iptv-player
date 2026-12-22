using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace RtxIptvPlayer.Services;

public sealed record ResolvedYouTubeStream(
    string Title,
    string VideoUrl,
    string? AudioUrl,
    int Height,
    double Fps,
    string OriginalUrl);

public enum StabilizeMode
{
    Off,
    Gentle,
    Medium,
    TripodLock
}

public enum AudioCleanupMode
{
    Off,
    BalancedCrowdHum,
    AiVoiceDenoise
}

public enum GpuDenoiseMode
{
    Off,
    Light,
    Medium,
    Strong
}

public enum ScreenColorRecoveryMode
{
    Off,
    DebandOnly,
    ScreenProjector,
    DarkRoomCam
}

public sealed record PerspectiveQuad(
    int VideoWidth,
    int VideoHeight,
    double TlX, double TlY,
    double TrX, double TrY,
    double BlX, double BlY,
    double BrX, double BrY)
{
    public string ToFfmpegPerspectiveFilter()
    {
        string F(double v) => Math.Round(v, 1).ToString("0.#", CultureInfo.InvariantCulture);
        return $"perspective={F(TlX)}:{F(TlY)}:{F(TrX)}:{F(TrY)}:{F(BlX)}:{F(BlY)}:{F(BrX)}:{F(BrY)}:sense=source:interpolation=cubic";
    }
}

public sealed record DualPassRequest(
    string Input,
    bool IsYouTubeUrl,
    int MaxHeight,
    string? ClipStart,
    string? ClipEnd,
    bool KeepSourceDownload,
    bool EnableAi60fps = true,
    bool BakePass2Vsr = true,
    double VsrScale = 2.0,
    bool BakeRtxHdr = false,
    StabilizeMode Stabilize = StabilizeMode.Off,
    AudioCleanupMode AudioCleanup = AudioCleanupMode.Off,
    GpuDenoiseMode GpuDenoise = GpuDenoiseMode.Off,
    ScreenColorRecoveryMode ColorRecovery = ScreenColorRecoveryMode.Off,
    bool EnableDeflicker = false,
    PerspectiveQuad? Perspective = null,
    string? CustomOutputPath = null);

public sealed record DualPassProgress(
    string Stage,
    string Detail,
    double? Percent,
    bool IsIndeterminate = false);

public static partial class YouTubeService
{
    private static readonly string ToolsDir = Path.Combine(AppContext.BaseDirectory, "tools");
    private static readonly string VsRoot = Path.Combine(AppContext.BaseDirectory, "vapoursynth");
    private static readonly string VsPkgDir = Path.Combine(VsRoot, "Lib", "site-packages", "vapoursynth");

    public static string YtDlpPath => Path.Combine(ToolsDir, "yt-dlp.exe");
    public static string FfmpegPath => Path.Combine(ToolsDir, "ffmpeg.exe");
    public static string FfprobePath => Path.Combine(ToolsDir, "ffprobe.exe");
    public static string RnnoiseModelPath => Path.Combine(ToolsDir, "rnnoise.rnnn");
    public static string VspipePath => Path.Combine(VsPkgDir, "vspipe.exe");
    public static string RifeOfflineScript => Path.Combine(VsRoot, "rife_offline.vpy");

    public static string OutputRootDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "RtxIptvPlayer");

    [GeneratedRegex(@"(youtube\.com|youtu\.be|music\.youtube\.com)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex YouTubeHostRegex();

    [GeneratedRegex(@"\[download\]\s+(\d+(?:\.\d+)?)%", RegexOptions.Compiled)]
    private static partial Regex YtDlpPctRegex();

    [GeneratedRegex(@"frame=\s*(\d+).*?fps=\s*(\d+(?:\.\d+)?)", RegexOptions.Compiled)]
    private static partial Regex FfmpegProgressRegex();

    public static bool IsYouTubeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               YouTubeHostRegex().IsMatch(uri.Host);
    }

    public static bool AreToolsReady(out string missingMessage)
    {
        var missing = new List<string>();
        if (!File.Exists(YtDlpPath)) missing.Add("tools/yt-dlp.exe");
        if (!File.Exists(FfmpegPath)) missing.Add("tools/ffmpeg.exe");
        if (!File.Exists(VspipePath)) missing.Add("vapoursynth/vspipe.exe");
        if (!File.Exists(RifeOfflineScript)) missing.Add("vapoursynth/rife_offline.vpy");

        missingMessage = missing.Count == 0 ? string.Empty : "Missing bundled components: " + string.Join(", ", missing);
        return missing.Count == 0;
    }

    /// <summary>
    /// Resolves direct playable video (+ optional split audio) URLs for a YouTube video/clip/short via yt-dlp.
    /// </summary>
    public static async Task<ResolvedYouTubeStream> ResolveStreamAsync(
        string youtubeUrl,
        int maxHeight = 1080,
        CancellationToken ct = default)
    {
        if (!File.Exists(YtDlpPath))
            throw new FileNotFoundException("yt-dlp.exe not found in tools/ directory.", YtDlpPath);

        string fmt = $"bestvideo[height<={maxHeight}]+bestaudio/best[height<={maxHeight}]/best";
        var psi = new ProcessStartInfo
        {
            FileName = YtDlpPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(fmt);
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(title)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(height)s");
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add("%(fps)s");
        psi.ArgumentList.Add("-g");
        psi.ArgumentList.Add(youtubeUrl.Trim());

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start yt-dlp.exe.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var reg = ct.Register(() => TryKill(proc));
        await proc.WaitForExitAsync(ct);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"yt-dlp failed: {stderr.Trim()}");

        var lines = stdout
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .ToList();

        // Output order: title, height, fps, videoUrl, [audioUrl]
        if (lines.Count < 4)
            throw new InvalidOperationException("yt-dlp did not return playable stream URLs for this link.");

        string title = lines[0];
        int.TryParse(lines[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int height);
        double.TryParse(lines[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double fps);
        string videoUrl = lines[3];
        string? audioUrl = lines.Count >= 5 ? lines[4] : null;

        return new ResolvedYouTubeStream(title, videoUrl, audioUrl, height, fps, youtubeUrl.Trim());
    }

    /// <summary>
    /// Dual-Pass Enhancement:
    /// Pass 1: Downloads YouTube clip (or uses local clip), runs AI 60fps RIFE v4.6 Vulkan via vspipe,
    ///         and encodes an NVENC H.264 60fps master MP4 with audio preserved.
    /// Pass 2: Caller loads the 60fps MP4 directly in libmpv with zero-copy d3d11va + NVIDIA RTX VSR + RTX HDR!
    /// </summary>
    public static async Task<string> RunDualPassAsync(
        DualPassRequest req,
        IProgress<DualPassProgress> progress,
        CancellationToken ct)
    {
        if (!AreToolsReady(out var missing))
            throw new InvalidOperationException(missing);

        Directory.CreateDirectory(OutputRootDir);
        string tempDir = Path.Combine(OutputRootDir, "_temp");
        Directory.CreateDirectory(tempDir);

        string sourcePath;
        string baseTitle;
        bool downloadedTemp = false;

        // Calculate clean dynamic progress weights across enabled stages
        bool hasScreenCleanup = req.GpuDenoise != GpuDenoiseMode.Off
                             || req.ColorRecovery != ScreenColorRecoveryMode.Off
                             || req.EnableDeflicker
                             || req.Perspective != null;
        bool hasVideoCleanupStage = req.Stabilize != StabilizeMode.Off || hasScreenCleanup;

        double wDl = req.IsYouTubeUrl ? 15.0 : 0.0;
        double wCleanup = hasVideoCleanupStage ? 28.0 : 0.0;
        double wP1 = req.EnableAi60fps ? 28.0 : 0.0;
        double wP2 = req.BakePass2Vsr ? 29.0 : 0.0;
        double wAudioOnly = (!hasVideoCleanupStage && wP1 == 0 && wP2 == 0 && req.AudioCleanup != AudioCleanupMode.Off) ? 85.0 : 0.0;
        double wTotal = Math.Max(1.0, wDl + wCleanup + wP1 + wP2 + wAudioOnly);

        double curPct = 0.0;
        double NextSpan(double w) => (w / wTotal) * 100.0;

        int totalSteps = (req.IsYouTubeUrl ? 1 : 0)
                       + (hasVideoCleanupStage ? 1 : 0)
                       + (req.EnableAi60fps ? 1 : 0)
                       + (req.BakePass2Vsr ? 1 : 0)
                       + (wAudioOnly > 0 ? 1 : 0);
        int stepIdx = 0;

        if (req.IsYouTubeUrl)
        {
            stepIdx++;
            double dlSpan = NextSpan(wDl);
            string stepTag = $"Step {stepIdx} / {totalSteps} — Downloading YouTube Clip";
            progress.Report(new DualPassProgress(stepTag, "Fetching metadata & streams via yt-dlp...", curPct, true));

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string outTemplate = Path.Combine(tempDir, $"yt_{stamp}_%(title).60B.%(ext)s");
            string fmt = $"bestvideo[height<={req.MaxHeight}]+bestaudio/best[height<={req.MaxHeight}]/best";

            var psi = new ProcessStartInfo
            {
                FileName = YtDlpPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--newline");
            psi.ArgumentList.Add("--ffmpeg-location");
            psi.ArgumentList.Add(ToolsDir);
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(fmt);
            psi.ArgumentList.Add("--merge-output-format");
            psi.ArgumentList.Add("mp4");

            if (!string.IsNullOrWhiteSpace(req.ClipStart) || !string.IsNullOrWhiteSpace(req.ClipEnd))
            {
                string start = string.IsNullOrWhiteSpace(req.ClipStart) ? "00:00:00" : req.ClipStart.Trim();
                string end = string.IsNullOrWhiteSpace(req.ClipEnd) ? "inf" : req.ClipEnd.Trim();
                psi.ArgumentList.Add("--download-sections");
                psi.ArgumentList.Add($"*{start}-{end}");
                psi.ArgumentList.Add("--force-keyframes-at-cuts");
            }

            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("after_move:filepath");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(outTemplate);
            psi.ArgumentList.Add(req.Input.Trim());

            string? finalFilePath = null;
            var errBuf = new StringBuilder();

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start yt-dlp.exe.");
            using var reg = ct.Register(() => TryKill(proc));

            var stderrTask = Task.Run(async () =>
            {
                while (await proc.StandardError.ReadLineAsync(ct) is { } line)
                    errBuf.AppendLine(line);
            }, ct);

            while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                var m = YtDlpPctRegex().Match(trimmed);
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                {
                    progress.Report(new DualPassProgress(stepTag, trimmed, curPct + pct * (dlSpan / 100.0)));
                }
                else if (File.Exists(trimmed))
                {
                    finalFilePath = trimmed;
                }
            }

            await stderrTask;
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode != 0 || string.IsNullOrEmpty(finalFilePath) || !File.Exists(finalFilePath))
            {
                finalFilePath = Directory.GetFiles(tempDir, $"yt_{stamp}_*.mp4").FirstOrDefault()
                                ?? Directory.GetFiles(tempDir, $"yt_{stamp}_*.*").FirstOrDefault();
                if (proc.ExitCode != 0 || string.IsNullOrEmpty(finalFilePath))
                    throw new InvalidOperationException($"YouTube download failed:\n{errBuf.ToString().Trim()}");
            }

            sourcePath = finalFilePath;
            baseTitle = SanitizeFilename(Path.GetFileNameWithoutExtension(sourcePath).Replace($"yt_{stamp}_", ""));
            downloadedTemp = true;
            curPct += dlSpan;
        }
        else
        {
            if (!File.Exists(req.Input))
                throw new FileNotFoundException("Selected video clip not found.", req.Input);

            sourcePath = req.Input;
            baseTitle = SanitizeFilename(Path.GetFileNameWithoutExtension(sourcePath));
        }

        string outStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var suffixParts = new List<string>();
        if (req.Perspective != null) suffixParts.Add("Straight");
        if (req.Stabilize != StabilizeMode.Off) suffixParts.Add("Stab");
        if (req.GpuDenoise != GpuDenoiseMode.Off || req.ColorRecovery != ScreenColorRecoveryMode.Off || req.EnableDeflicker)
            suffixParts.Add("GpuClean");
        if (req.AudioCleanup != AudioCleanupMode.Off) suffixParts.Add("CleanAudio");
        if (req.EnableAi60fps) suffixParts.Add("AI60fps");
        if (req.BakePass2Vsr) suffixParts.Add(req.BakeRtxHdr ? "RTX4K_HDR" : "RTX4K");
        string suffix = suffixParts.Count > 0 ? "_" + string.Join('_', suffixParts) : "_Enhanced";

        string finalOutputPath = !string.IsNullOrWhiteSpace(req.CustomOutputPath)
            ? req.CustomOutputPath.Trim()
            : Path.Combine(OutputRootDir, $"{baseTitle}{suffix}_{outStamp}.mp4");

        var finalDir = Path.GetDirectoryName(finalOutputPath);
        if (!string.IsNullOrEmpty(finalDir))
            Directory.CreateDirectory(finalDir);

        string? pendingAudioFilter = BuildAudioCleanupFilter(req.AudioCleanup);
        string currentInput = sourcePath;
        var tempFilesToClean = new List<string>();
        if (downloadedTemp && !req.KeepSourceDownload)
            tempFilesToClean.Add(sourcePath);

        try
        {
            // STAGE A: Fused Video Cleanup (Perspective + Stabilization + Deflicker + Vulkan NLMeans Denoise + libplacebo Deband/Color)
            if (hasVideoCleanupStage)
            {
                stepIdx++;
                double cleanSpan = NextSpan(wCleanup);
                bool isFinalStage = !req.EnableAi60fps && !req.BakePass2Vsr;
                string cleanOut = isFinalStage
                    ? finalOutputPath
                    : Path.Combine(tempDir, $"{baseTitle}_clean_{outStamp}.mp4");

                if (!isFinalStage)
                    tempFilesToClean.Add(cleanOut);

                string stageLabel = BuildCleanupStageLabel(req);
                string stageTitle = $"Step {stepIdx} / {totalSteps} — {stageLabel}";

                await RunFusedVideoCleanupAsync(
                    currentInput,
                    cleanOut,
                    req,
                    pendingAudioFilter,
                    curPct,
                    cleanSpan,
                    stageTitle,
                    progress,
                    ct);

                pendingAudioFilter = null; // Audio already cleaned in this stage
                currentInput = cleanOut;
                curPct += cleanSpan;
            }

            // STAGE B: Audio-Only Cleanup (if video stabilization, AI 60fps, and RTX VSR are all off)
            if (wAudioOnly > 0 && !string.IsNullOrWhiteSpace(pendingAudioFilter))
            {
                stepIdx++;
                double audioSpan = NextSpan(wAudioOnly);
                string stageTitle = $"Step {stepIdx} / {totalSteps} — Cleaning Audio ({req.AudioCleanup})";
                await RunAudioOnlyCleanupAsync(
                    currentInput,
                    finalOutputPath,
                    pendingAudioFilter,
                    curPct,
                    audioSpan,
                    stageTitle,
                    progress,
                    ct);

                progress.Report(new DualPassProgress("Complete — Audio Cleaned & Saved!", Path.GetFileName(finalOutputPath), 100));
                return finalOutputPath;
            }

            // STAGE C: Pass 1 — AI 60fps RIFE v4.6 -> NVENC
            if (req.EnableAi60fps)
            {
                stepIdx++;
                double p1Span = NextSpan(wP1);
                bool isFinalStage = !req.BakePass2Vsr;
                string p1Out = isFinalStage
                    ? finalOutputPath
                    : Path.Combine(tempDir, $"{baseTitle}_pass1_{outStamp}.mp4");

                if (!isFinalStage)
                    tempFilesToClean.Add(p1Out);

                var (srcFps, durationSec) = await ProbeVideoAsync(currentInput, ct);
                double outMultiplier = srcFps >= 48.0 ? 1.0 : (srcFps >= 21.0 && srcFps <= 24.5 ? 2.5 : 2.0);
                int estimatedOutFrames = Math.Max(1, (int)Math.Round(durationSec * srcFps * outMultiplier));

                string p1Stage = $"Step {stepIdx} / {totalSteps} — Pass 1: AI 60fps RIFE → NVENC";
                progress.Report(new DualPassProgress(
                    p1Stage,
                    $"Processing {srcFps:0.##} fps → {srcFps * outMultiplier:0.##} fps on RTX GPU...",
                    curPct,
                    IsIndeterminate: durationSec <= 0));

                await RunVspipeToNvencAsync(
                    currentInput,
                    p1Out,
                    estimatedOutFrames,
                    basePct: curPct,
                    pctSpan: p1Span,
                    stageTitle: p1Stage,
                    audioFilter: pendingAudioFilter,
                    progress,
                    ct);

                pendingAudioFilter = null;
                currentInput = p1Out;
                curPct += p1Span;
            }

            // STAGE D: Pass 2 — Baked Real NVIDIA RTX VSR (+ Optional 10-bit RTX HDR)
            if (req.BakePass2Vsr)
            {
                stepIdx++;
                double p2Span = NextSpan(wP2);
                await RtxVsrOfflineProcessor.BakeRtxVsrAsync(
                    currentInput,
                    finalOutputPath,
                    req.VsrScale,
                    req.BakeRtxHdr,
                    basePct: curPct,
                    pctSpan: p2Span,
                    progress,
                    ct,
                    audioFilter: pendingAudioFilter);

                progress.Report(new DualPassProgress("Complete — Enhanced Clip Exported!", Path.GetFileName(finalOutputPath), 100));
                return finalOutputPath;
            }

            progress.Report(new DualPassProgress("Complete — Enhanced Clip Saved!", Path.GetFileName(finalOutputPath), 100));
            return finalOutputPath;
        }
        finally
        {
            foreach (var tmp in tempFilesToClean)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    public static string EscapeFfmpegFilterPath(string path) =>
        path.Replace("\\", "/").Replace(":", "\\:").Replace("'", "\\'");

    public static string? BuildAudioCleanupFilter(AudioCleanupMode mode) => mode switch
    {
        AudioCleanupMode.BalancedCrowdHum =>
            "highpass=f=80,afftdn=nr=14:nf=-30:tn=1,acompressor=threshold=-18dB:ratio=3:attack=10:release=120,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=48000",
        AudioCleanupMode.AiVoiceDenoise when File.Exists(RnnoiseModelPath) =>
            $"highpass=f=90,arnndn=m='{EscapeFfmpegFilterPath(RnnoiseModelPath)}':mix=0.85,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=48000",
        AudioCleanupMode.AiVoiceDenoise =>
            "highpass=f=90,afftdn=nr=20:nf=-25:tn=1,anlmdn=s=0.002,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=48000",
        _ => null
    };

    private static string BuildCleanupStageLabel(DualPassRequest req)
    {
        var tags = new List<string>();
        if (req.Perspective != null) tags.Add("Straighten");
        if (req.Stabilize != StabilizeMode.Off) tags.Add($"Stabilize ({req.Stabilize})");
        if (req.EnableDeflicker) tags.Add("De-Flicker");
        if (req.GpuDenoise != GpuDenoiseMode.Off) tags.Add("Vulkan Denoise");
        if (req.ColorRecovery != ScreenColorRecoveryMode.Off) tags.Add("GPU Color/Deband");
        return tags.Count > 0 ? string.Join(" + ", tags) : "GPU Cleanup";
    }

    /// <summary>
    /// Extracts a single JPEG preview frame at the specified normalized time (0.0 - 0.95) for the 4-corner perspective picker.
    /// </summary>
    public static async Task<(string ImagePath, int Width, int Height, double DurationSec)> ExtractPreviewFrameAsync(
        string videoPath,
        double normalizedPos = 0.15,
        CancellationToken ct = default)
    {
        var info = await RtxVsrOfflineProcessor.ProbeFullAsync(videoPath, ct);
        double seekSec = Math.Max(0, info.DurationSec * Math.Clamp(normalizedPos, 0.0, 0.95));
        string jpgPath = Path.Combine(Path.GetTempPath(), $"rtx_preview_{Guid.NewGuid():N}.jpg");

        var psi = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(seekSec.ToString("0.###", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("-frames:v");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-q:v");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add(jpgPath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.exe.");
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0 || !File.Exists(jpgPath))
            throw new InvalidOperationException("Could not extract preview frame from video.");

        return (jpgPath, info.Width, info.Height, info.DurationSec);
    }

    /// <summary>
    /// Uses FFmpeg's cropdetect on a few seconds of video to auto-detect dark borders/letterboxing around a recorded screen.
    /// </summary>
    public static async Task<PerspectiveQuad?> DetectCropQuadAsync(string videoPath, CancellationToken ct = default)
    {
        var info = await RtxVsrOfflineProcessor.ProbeFullAsync(videoPath, ct);
        if (info.Width <= 0 || info.Height <= 0) return null;

        double startSec = Math.Max(0, info.DurationSec * 0.10);
        var psi = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(startSec.ToString("0.##", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add("4");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add("cropdetect=limit=28:round=2:reset=0");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("null");
        psi.ArgumentList.Add("-");

        using var proc = Process.Start(psi);
        if (proc == null) return null;
        string stderr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        var matches = Regex.Matches(stderr, @"crop=(\d+):(\d+):(\d+):(\d+)");
        if (matches.Count == 0) return null;

        var last = matches[^1];
        int cw = int.Parse(last.Groups[1].Value, CultureInfo.InvariantCulture);
        int ch = int.Parse(last.Groups[2].Value, CultureInfo.InvariantCulture);
        int cx = int.Parse(last.Groups[3].Value, CultureInfo.InvariantCulture);
        int cy = int.Parse(last.Groups[4].Value, CultureInfo.InvariantCulture);

        if (cw < 160 || ch < 120) return null;
        return new PerspectiveQuad(info.Width, info.Height, cx, cy, cx + cw, cy, cx, cy + ch, cx + cw, cy + ch);
    }

    private static async Task RunFusedVideoCleanupAsync(
        string sourcePath,
        string outputPath,
        DualPassRequest req,
        string? audioFilter,
        double basePct,
        double pctSpan,
        string stageTitle,
        IProgress<DualPassProgress> progress,
        CancellationToken ct)
    {
        var (fps, durationSec) = await ProbeVideoAsync(sourcePath, ct);
        int estFrames = Math.Max(1, (int)Math.Round(durationSec * fps));

        string? trfPath = null;
        string? trfEscaped = null;
        bool doStab = req.Stabilize != StabilizeMode.Off;

        try
        {
            double mainBase = basePct;
            double mainSpan = pctSpan;

            if (doStab)
            {
                trfPath = Path.Combine(Path.GetTempPath(), $"rtx_stab_{Guid.NewGuid():N}.trf");
                trfEscaped = EscapeFfmpegFilterPath(trfPath);

                int shakiness = req.Stabilize switch
                {
                    StabilizeMode.Gentle => 5,
                    StabilizeMode.TripodLock => 8,
                    _ => 7
                };

                var detectChain = new List<string>();
                if (req.Perspective != null)
                    detectChain.Add(req.Perspective.ToFfmpegPerspectiveFilter());
                detectChain.Add($"vidstabdetect=shakiness={shakiness}:accuracy=15:result='{trfEscaped}'");

                progress.Report(new DualPassProgress(stageTitle, "Analyzing camera shake (vidstabdetect)...", basePct));
                await RunFfmpegWithFrameProgressAsync(
                    new[]
                    {
                        "-y", "-i", sourcePath,
                        "-vf", string.Join(',', detectChain),
                        "-f", "null", "-"
                    },
                    estFrames,
                    basePct,
                    pctSpan * 0.35,
                    stageTitle,
                    "Analyzing shake",
                    progress,
                    ct);

                mainBase = basePct + pctSpan * 0.35;
                mainSpan = pctSpan * 0.65;
            }

            // Build fused CPU + Vulkan GPU filter graph
            var filters = new List<string>();

            if (req.Perspective != null)
                filters.Add(req.Perspective.ToFfmpegPerspectiveFilter());

            if (doStab && trfEscaped != null)
            {
                string transformOpts = req.Stabilize switch
                {
                    StabilizeMode.Gentle => $"input='{trfEscaped}':smoothing=10:optzoom=1:interpol=bicubic",
                    StabilizeMode.TripodLock => $"input='{trfEscaped}':tripod=1:optzoom=1:interpol=bicubic",
                    _ => $"input='{trfEscaped}':smoothing=20:optzoom=1:interpol=bicubic"
                };
                filters.Add($"vidstabtransform={transformOpts}");
                filters.Add("unsharp=5:5:0.6:3:3:0.3");
            }

            if (req.EnableDeflicker)
                filters.Add("deflicker=mode=pm:size=5");

            bool useVulkanGpu = req.GpuDenoise != GpuDenoiseMode.Off || req.ColorRecovery != ScreenColorRecoveryMode.Off;
            if (useVulkanGpu)
            {
                filters.Add("format=nv12");
                filters.Add("hwupload");

                if (req.GpuDenoise != GpuDenoiseMode.Off)
                {
                    string nlFilter = req.GpuDenoise switch
                    {
                        GpuDenoiseMode.Light => "nlmeans_vulkan=s=2.0:p=5:r=9:t=16",
                        GpuDenoiseMode.Strong => "nlmeans_vulkan=s=6.0:p=5:r=13:t=16",
                        _ => "nlmeans_vulkan=s=3.8:p=5:r=11:t=16"
                    };
                    filters.Add(nlFilter);
                }

                if (req.ColorRecovery != ScreenColorRecoveryMode.Off)
                {
                    string placeboFilter = req.ColorRecovery switch
                    {
                        ScreenColorRecoveryMode.DebandOnly =>
                            "libplacebo=deband=true:deband_iterations=2:deband_threshold=4.5",
                        ScreenColorRecoveryMode.DarkRoomCam =>
                            "libplacebo=deband=true:deband_iterations=3:deband_threshold=5.5:contrast=1.22:brightness=-0.07:saturation=1.16:gamma=0.90",
                        _ =>
                            "libplacebo=deband=true:deband_iterations=2:deband_threshold=4.5:contrast=1.14:brightness=-0.04:saturation=1.12:gamma=0.94"
                    };
                    filters.Add(placeboFilter);
                }

                filters.Add("hwdownload");
                filters.Add("format=nv12");
            }

            var args = new List<string> { "-y" };
            if (useVulkanGpu)
            {
                string gpuIdx = Environment.GetEnvironmentVariable("RTX_IPTV_VULKAN_GPU_ID") ?? "0";
                args.AddRange(new[] { "-init_hw_device", $"vulkan=vk:{gpuIdx}", "-filter_hw_device", "vk" });
            }

            args.AddRange(new[]
            {
                "-i", sourcePath,
                "-vf", string.Join(',', filters),
                "-c:v", "h264_nvenc", "-preset", "p5", "-cq", "16", "-pix_fmt", "yuv420p"
            });

            if (!string.IsNullOrWhiteSpace(audioFilter))
                args.AddRange(new[] { "-af", audioFilter, "-c:a", "aac", "-b:a", "192k" });
            else
                args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k" });

            args.AddRange(new[] { "-movflags", "+faststart", outputPath });

            progress.Report(new DualPassProgress(stageTitle, "Running GPU screen cleanup & NVENC encode...", mainBase));
            await RunFfmpegWithFrameProgressAsync(
                args,
                estFrames,
                mainBase,
                mainSpan,
                stageTitle,
                useVulkanGpu ? "GPU Cleaning" : "Stabilizing",
                progress,
                ct);
        }
        finally
        {
            try { if (trfPath != null && File.Exists(trfPath)) File.Delete(trfPath); } catch { }
        }
    }

    private static async Task RunAudioOnlyCleanupAsync(
        string sourcePath,
        string outputPath,
        string audioFilter,
        double basePct,
        double pctSpan,
        string stageTitle,
        IProgress<DualPassProgress> progress,
        CancellationToken ct)
    {
        var (fps, durationSec) = await ProbeVideoAsync(sourcePath, ct);
        int estFrames = Math.Max(1, (int)Math.Round(durationSec * fps));

        progress.Report(new DualPassProgress(stageTitle, "Removing background noise & normalizing audio...", basePct));

        await RunFfmpegWithFrameProgressAsync(
            new[]
            {
                "-y", "-i", sourcePath,
                "-c:v", "copy",
                "-af", audioFilter,
                "-c:a", "aac", "-b:a", "192k",
                "-movflags", "+faststart",
                outputPath
            },
            estFrames,
            basePct,
            pctSpan,
            stageTitle,
            "Cleaning audio",
            progress,
            ct);
    }

    private static async Task RunFfmpegWithFrameProgressAsync(
        IEnumerable<string> arguments,
        int estimatedFrames,
        double basePct,
        double pctSpan,
        string stageTitle,
        string verb,
        IProgress<DualPassProgress> progress,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.exe.");
        using var reg = ct.Register(() => TryKill(proc));

        var errBuf = new StringBuilder();
        using var reader = proc.StandardError;
        var buf = new char[512];
        var lineBuf = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buf, 0, buf.Length)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                char c = buf[i];
                if (c == '\r' || c == '\n')
                {
                    var line = lineBuf.ToString().Trim();
                    lineBuf.Clear();
                    if (string.IsNullOrEmpty(line)) continue;
                    errBuf.AppendLine(line);

                    var m = FfmpegProgressRegex().Match(line);
                    if (m.Success && int.TryParse(m.Groups[1].Value, out int frame))
                    {
                        double ratio = Math.Clamp((double)frame / Math.Max(1, estimatedFrames), 0.0, 0.99);
                        progress.Report(new DualPassProgress(
                            stageTitle,
                            $"{verb}: Frame {frame:N0} / ~{estimatedFrames:N0}  •  {m.Groups[2].Value} fps",
                            basePct + ratio * pctSpan));
                    }
                }
                else
                {
                    lineBuf.Append(c);
                }
            }
        }

        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{stageTitle} failed (ffmpeg exit {proc.ExitCode}):\n{TailLines(errBuf.ToString(), 8)}");
    }

    private static async Task RunVspipeToNvencAsync(
        string sourcePath,
        string outputPath,
        int estimatedOutFrames,
        double basePct,
        double pctSpan,
        string stageTitle,
        string? audioFilter,
        IProgress<DualPassProgress> progress,
        CancellationToken ct)
    {
        var vsPsi = new ProcessStartInfo
        {
            FileName = VspipePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        vsPsi.ArgumentList.Add("-c");
        vsPsi.ArgumentList.Add("y4m");
        vsPsi.ArgumentList.Add("-a");
        vsPsi.ArgumentList.Add($"source={sourcePath}");
        vsPsi.ArgumentList.Add(RifeOfflineScript);
        vsPsi.ArgumentList.Add("-");

        // Ensure bundled Python 3.12 + VapourSynth DLLs are resolved
        var curPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        vsPsi.Environment["PATH"] = $"{VsRoot};{VsPkgDir};{curPath}";
        vsPsi.Environment["PYTHONHOME"] = VsRoot;

        var ffPsi = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        ffPsi.ArgumentList.Add("-y");
        ffPsi.ArgumentList.Add("-f");
        ffPsi.ArgumentList.Add("yuv4mpegpipe");
        ffPsi.ArgumentList.Add("-i");
        ffPsi.ArgumentList.Add("-");
        ffPsi.ArgumentList.Add("-i");
        ffPsi.ArgumentList.Add(sourcePath);
        ffPsi.ArgumentList.Add("-map");
        ffPsi.ArgumentList.Add("0:v:0");
        ffPsi.ArgumentList.Add("-map");
        ffPsi.ArgumentList.Add("1:a?");
        ffPsi.ArgumentList.Add("-c:v");
        ffPsi.ArgumentList.Add("h264_nvenc");
        ffPsi.ArgumentList.Add("-preset");
        ffPsi.ArgumentList.Add("p5");
        ffPsi.ArgumentList.Add("-cq");
        ffPsi.ArgumentList.Add("17");
        ffPsi.ArgumentList.Add("-pix_fmt");
        ffPsi.ArgumentList.Add("yuv420p");
        if (!string.IsNullOrWhiteSpace(audioFilter))
        {
            ffPsi.ArgumentList.Add("-af");
            ffPsi.ArgumentList.Add(audioFilter);
        }
        ffPsi.ArgumentList.Add("-c:a");
        ffPsi.ArgumentList.Add("aac");
        ffPsi.ArgumentList.Add("-b:a");
        ffPsi.ArgumentList.Add("192k");
        ffPsi.ArgumentList.Add("-shortest");
        ffPsi.ArgumentList.Add("-movflags");
        ffPsi.ArgumentList.Add("+faststart");
        ffPsi.ArgumentList.Add(outputPath);

        using var vsProc = Process.Start(vsPsi) ?? throw new InvalidOperationException("Failed to start vspipe.exe.");
        using var ffProc = Process.Start(ffPsi) ?? throw new InvalidOperationException("Failed to start ffmpeg.exe.");

        using var reg = ct.Register(() =>
        {
            TryKill(vsProc);
            TryKill(ffProc);
        });

        var vsErr = new StringBuilder();
        var ffErr = new StringBuilder();

        // Pipe raw Y4M bytes directly from vspipe stdout to ffmpeg stdin
        var pipeTask = Task.Run(async () =>
        {
            try
            {
                await vsProc.StandardOutput.BaseStream.CopyToAsync(ffProc.StandardInput.BaseStream, 262144, ct);
            }
            catch { }
            finally
            {
                try { ffProc.StandardInput.Close(); } catch { }
            }
        }, ct);

        var vsErrTask = Task.Run(async () =>
        {
            while (await vsProc.StandardError.ReadLineAsync(ct) is { } line)
                vsErr.AppendLine(line);
        }, ct);

        var ffErrTask = Task.Run(async () =>
        {
            using var reader = ffProc.StandardError;
            var buf = new char[512];
            var lineBuf = new StringBuilder();
            int read;
            while ((read = await reader.ReadAsync(buf, 0, buf.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    char c = buf[i];
                    if (c == '\r' || c == '\n')
                    {
                        var line = lineBuf.ToString().Trim();
                        lineBuf.Clear();
                        if (string.IsNullOrEmpty(line)) continue;
                        ffErr.AppendLine(line);

                        var m = FfmpegProgressRegex().Match(line);
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int frame))
                        {
                            double ratio = Math.Clamp((double)frame / estimatedOutFrames, 0.0, 0.99);
                            double pct = basePct + ratio * pctSpan;
                            string fpsStr = m.Groups[2].Value;
                            progress.Report(new DualPassProgress(
                                stageTitle,
                                $"Frame {frame:N0} / ~{estimatedOutFrames:N0}  •  Speed: {fpsStr} fps",
                                pct));
                        }
                    }
                    else
                    {
                        lineBuf.Append(c);
                    }
                }
            }
        }, ct);

        await Task.WhenAll(pipeTask, vsErrTask, ffErrTask);
        await vsProc.WaitForExitAsync(ct);
        await ffProc.WaitForExitAsync(ct);

        if (vsProc.ExitCode != 0 || ffProc.ExitCode != 0 || !File.Exists(outputPath))
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            throw new InvalidOperationException(
                $"Pass 1 AI 60fps encode failed (vspipe={vsProc.ExitCode}, ffmpeg={ffProc.ExitCode}).\n\n" +
                $"vspipe: {vsErr.ToString().Trim()}\nffmpeg: {TailLines(ffErr.ToString(), 8)}");
        }
    }

    private static async Task<(double Fps, double DurationSec)> ProbeVideoAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(FfprobePath))
            return (30.0, 0.0);

        var psi = new ProcessStartInfo
        {
            FileName = FfprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-select_streams");
        psi.ArgumentList.Add("v:0");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("stream=avg_frame_rate:format=duration");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(path);

        using var proc = Process.Start(psi);
        if (proc == null) return (30.0, 0.0);
        var outText = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        double fps = 30.0;
        double dur = 0.0;
        var lines = outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length >= 1)
        {
            var parts = lines[0].Split('/');
            if (parts.Length == 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                den > 0)
            {
                fps = num / den;
            }
            else if (double.TryParse(lines[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double direct))
            {
                fps = direct;
            }
        }
        if (lines.Length >= 2)
            double.TryParse(lines[1], NumberStyles.Float, CultureInfo.InvariantCulture, out dur);

        return (fps > 1.0 ? fps : 30.0, dur);
    }

    public static string SanitizeFilename(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "clip";
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length > 60 ? clean[..60].Trim() : clean;
    }

    private static string TailLines(string text, int count)
    {
        var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(Environment.NewLine, lines.TakeLast(count));
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }
}
