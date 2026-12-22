using System.Diagnostics;
using System.IO;
using System.Text;

namespace RtxIptvPlayer.Services;

/// <summary>
/// On-demand FFmpeg live HLS transcoder for iPhone / Safari web Watch Party guests.
/// Consumes 0% CPU until a browser guest requests /web-hls/{room}/{token}/index.m3u8.
/// Converts MKV, DTS/AC3, YouTube split video+audio, Jellyfin streams, or IPTV into
/// Apple-native H.264 (NVENC hardware-accelerated when available) + AAC stereo HLS segments.
/// </summary>
public sealed class WebHlsTranscoder : IDisposable
{
    private readonly object _lock = new();
    private Process? _ffmpeg;
    private string? _activeToken;
    private string? _activeDir;
    private double _streamStartOffsetSec;
    private bool _useNvenc;

    public bool IsFfmpegAvailable => FindFfmpegPath() != null;

    public double StreamStartOffsetSec
    {
        get { lock (_lock) return _streamStartOffsetSec; }
    }

    public static string? FindFfmpegPath()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "tools", "ffmpeg.exe"),
            Path.Combine(baseDir, "libs", "tools", "ffmpeg.exe"),
            Path.Combine(baseDir, "ffmpeg.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public void ResetForNewMedia()
    {
        lock (_lock)
        {
            StopLocked();
        }
    }

    public async Task<string?> EnsureStartedAndGetPlaylistAsync(
        string token,
        string videoInput,
        string? audioInput,
        double startPositionSec,
        CancellationToken ct)
    {
        string? ffmpegPath = FindFfmpegPath();
        if (ffmpegPath == null) return null;

        string dir;
        lock (_lock)
        {
            bool needsStart = _activeToken != token || _ffmpeg == null || _ffmpeg.HasExited ||
                              string.IsNullOrEmpty(_activeDir) || !Directory.Exists(_activeDir);
            if (needsStart)
            {
                StopLocked();
                _activeToken = token;
                _streamStartOffsetSec = Math.Max(0, startPositionSec);
                _activeDir = Path.Combine(Path.GetTempPath(), "RtxWebHls_" + token + "_" + Guid.NewGuid().ToString("N")[..6]);
                Directory.CreateDirectory(_activeDir);
                StartFfmpegLocked(ffmpegPath, _activeDir, videoInput, audioInput, _streamStartOffsetSec, tryNvenc: true);
            }
            dir = _activeDir!;
        }

        string playlistPath = Path.Combine(dir, "index.m3u8");
        var sw = Stopwatch.StartNew();
        bool retriedCpu = false;

        while (sw.ElapsedMilliseconds < 18000 && !ct.IsCancellationRequested)
        {
            if (File.Exists(playlistPath))
            {
                try
                {
                    var text = await File.ReadAllTextAsync(playlistPath, ct).ConfigureAwait(false);
                    if (text.Contains(".ts", StringComparison.OrdinalIgnoreCase))
                        return playlistPath;
                }
                catch { }
            }

            // If NVENC failed immediately (e.g. non-NVIDIA GPU), automatically fall back to libx264 CPU
            bool exitedEarly = false;
            lock (_lock)
            {
                if (_ffmpeg != null && _ffmpeg.HasExited && _useNvenc && !retriedCpu && _activeToken == token)
                {
                    retriedCpu = true;
                    exitedEarly = true;
                    StartFfmpegLocked(ffmpegPath, dir, videoInput, audioInput, _streamStartOffsetSec, tryNvenc: false);
                }
            }
            if (!exitedEarly)
                await Task.Delay(250, ct).ConfigureAwait(false);
        }

        return File.Exists(playlistPath) ? playlistPath : null;
    }

    public string? ResolveSegmentPath(string token, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains("..") || fileName.Contains('/') || fileName.Contains('\\'))
            return null;

        lock (_lock)
        {
            if (_activeToken != token || string.IsNullOrEmpty(_activeDir))
                return null;
            var full = Path.Combine(_activeDir, fileName);
            return File.Exists(full) ? full : null;
        }
    }

    private void StartFfmpegLocked(
        string ffmpegPath,
        string outDir,
        string videoInput,
        string? audioInput,
        double startSec,
        bool tryNvenc)
    {
        _useNvenc = tryNvenc;
        bool isHttpVideo = videoInput.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                           videoInput.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        var args = new StringBuilder();
        args.Append("-hide_banner -loglevel warning -nostdin ");

        if (isHttpVideo)
            args.Append("-reconnect 1 -reconnect_streamed 1 -reconnect_delay_max 5 ");
        if (startSec > 1.0)
            args.Append($"-ss {startSec:0.##} ");
        args.Append($"-i \"{videoInput}\" ");

        bool hasSeparateAudio = !string.IsNullOrWhiteSpace(audioInput);
        if (hasSeparateAudio)
        {
            if (audioInput!.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                args.Append("-reconnect 1 -reconnect_streamed 1 -reconnect_delay_max 5 ");
            if (startSec > 1.0)
                args.Append($"-ss {startSec:0.##} ");
            args.Append($"-i \"{audioInput}\" ");
            args.Append("-map 0:v:0 -map 1:a:0 ");
        }
        else
        {
            args.Append("-map 0:v:0 -map 0:a:0? ");
        }

        // Apple Safari guaranteed compatibility: 8-bit 4:2:0 H.264 (capped at 1080p) + AAC stereo
        args.Append("-vf \"scale='min(1920,iw)':-2,format=yuv420p\" ");
        if (tryNvenc)
            args.Append("-c:v h264_nvenc -preset p4 -tune ll -rc vbr -cq 23 -b:v 6M -maxrate 8M -bufsize 12M -g 48 ");
        else
            args.Append("-c:v libx264 -preset veryfast -crf 23 -maxrate 6M -bufsize 10M -g 48 ");

        args.Append("-c:a aac -ac 2 -b:a 192k -ar 48000 ");
        args.Append("-f hls -hls_time 2 -hls_list_size 0 -hls_playlist_type event -hls_flags independent_segments+append_list ");
        args.Append($"-hls_segment_filename \"{Path.Combine(outDir, "seg_%05d.ts")}\" ");
        args.Append($"\"{Path.Combine(outDir, "index.m3u8")}\"");

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = args.ToString(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        var proc = new Process { StartInfo = psi };
        proc.Start();
        // Drain stderr asynchronously so FFmpeg never deadlocks on full pipe buffer
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();
        _ffmpeg = proc;
    }

    private void StopLocked()
    {
        if (_ffmpeg != null)
        {
            try
            {
                if (!_ffmpeg.HasExited)
                    _ffmpeg.Kill(entireProcessTree: true);
            }
            catch { }
            try { _ffmpeg.Dispose(); } catch { }
            _ffmpeg = null;
        }

        if (!string.IsNullOrEmpty(_activeDir))
        {
            var dirToDelete = _activeDir;
            _activeDir = null;
            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                try { if (Directory.Exists(dirToDelete)) Directory.Delete(dirToDelete, recursive: true); } catch { }
            });
        }

        _activeToken = null;
        _streamStartOffsetSec = 0;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            StopLocked();
        }
    }
}
