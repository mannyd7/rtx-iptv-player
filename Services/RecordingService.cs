using System.Diagnostics;
using System.IO;
using RtxIptvPlayer.Mpv;

namespace RtxIptvPlayer.Services;

/// <summary>
/// Records active streams losslessly:
/// - Single-URL streams (IPTV / direct URLs): uses libmpv's stream-record (zero extra server connections!).
/// - Split Video+Audio streams (YouTube DASH): uses bundled ffmpeg to mux both tracks cleanly to MKV.
/// </summary>
public sealed class RecordingService : IDisposable
{
    private readonly MpvController _mpv;
    private Process? _ffmpegProc;
    private bool _usingMpvRecord;
    private string? _activeOutputPath;
    private DateTime _startedUtc;

    public bool IsRecording => _activeOutputPath != null;
    public string? ActiveOutputPath => _activeOutputPath;
    public string? LastCompletedPath { get; private set; }
    public TimeSpan Elapsed => IsRecording ? DateTime.UtcNow - _startedUtc : TimeSpan.Zero;

    public event Action<bool, string?>? RecordingStateChanged;

    public RecordingService(MpvController mpv)
    {
        _mpv = mpv;
    }

    public string StartRecording(string title, string? videoUrl, string? audioUrl, string? userAgent = null)
    {
        if (IsRecording)
            return _activeOutputPath!;

        Directory.CreateDirectory(YouTubeService.OutputRootDir);
        string safe = YouTubeService.SanitizeFilename(string.IsNullOrWhiteSpace(title) ? "recording" : title);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string outPath = Path.Combine(YouTubeService.OutputRootDir, $"{safe}_{stamp}.mkv");

        // Split A/V (YouTube DASH) -> capture both streams via ffmpeg so audio is preserved
        if (!string.IsNullOrWhiteSpace(videoUrl) && !string.IsNullOrWhiteSpace(audioUrl) && File.Exists(YouTubeService.FfmpegPath))
        {
            var psi = new ProcessStartInfo
            {
                FileName = YouTubeService.FfmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("-y");
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                psi.ArgumentList.Add("-user_agent");
                psi.ArgumentList.Add(userAgent);
            }
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(videoUrl);
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(audioUrl);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("1:a:0");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("copy");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("matroska");
            psi.ArgumentList.Add(outPath);

            _ffmpegProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.exe for recording.");
            _ffmpegProc.BeginErrorReadLine();
            _usingMpvRecord = false;
        }
        else
        {
            // Single-URL IPTV/stream -> lossless libmpv stream-record (zero extra server connections)
            _mpv.StartStreamRecord(outPath);
            _usingMpvRecord = true;
        }

        _activeOutputPath = outPath;
        _startedUtc = DateTime.UtcNow;
        RecordingStateChanged?.Invoke(true, outPath);
        return outPath;
    }

    public string? StopRecording()
    {
        if (!IsRecording) return null;

        string? finishedPath = _activeOutputPath;
        _activeOutputPath = null;

        if (_usingMpvRecord)
        {
            _mpv.StopStreamRecord();
            _usingMpvRecord = false;
        }
        else if (_ffmpegProc != null)
        {
            try
            {
                if (!_ffmpegProc.HasExited)
                {
                    _ffmpegProc.StandardInput.WriteLine("q");
                    _ffmpegProc.StandardInput.Flush();
                    if (!_ffmpegProc.WaitForExit(3000))
                        _ffmpegProc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally
            {
                _ffmpegProc.Dispose();
                _ffmpegProc = null;
            }
        }

        LastCompletedPath = finishedPath;
        RecordingStateChanged?.Invoke(false, finishedPath);
        return finishedPath;
    }

    public void Dispose()
    {
        if (IsRecording)
            StopRecording();
    }
}
