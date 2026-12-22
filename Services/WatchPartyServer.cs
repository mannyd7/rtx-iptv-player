using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Web;
using RtxIptvPlayer.Models;

namespace RtxIptvPlayer.Services;

/// <summary>
/// Embedded HTTP + WebSocket Watch Party Server:
/// - GET /join/{room}                  -> Rich Discord OpenGraph landing page -> rtxiptv:// deep link
/// - GET /media/{room}/{token}         -> Direct Local-File HTTP Range (206) streamer for friends without the file
/// - GET /proxy/{room}/{token}         -> Room-scoped Guest Jellyfin stream proxy (never leaks host credentials)
/// - GET /sub/{room}/{token}/{idx}     -> Guest subtitle proxy
/// - GET /ws?room={room}&amp;name={nick} -> WebSocket sync, presence &amp; chat hub
/// </summary>
public sealed class WatchPartyServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly string[] Palette =
    {
        "#B4F03C", "#60A5FA", "#F472B6", "#FBBF24", "#34D399", "#A78BFA", "#FB923C", "#22D3EE"
    };

    private static readonly HttpClient ProxyHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private sealed class ConnectedPeer
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
        public string Name { get; set; } = "Guest";
        public bool IsHost { get; set; }
        public string AccentHex { get; init; } = "#60A5FA";
        public string Status { get; set; } = "Synced";
        public double DriftSeconds { get; set; }
        public WebSocket Socket { get; init; } = null!;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, ConnectedPeer> _peers = new();
    private readonly ConcurrentDictionary<string, byte> _validSessionTokens = new();
    private readonly WebHlsTranscoder _webHls = new();
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _cts = new();

    private Task? _acceptTask;
    private Task? _heartbeatTask;
    private long _seq;
    private int _colorIdx;

    // Authoritative room state
    private WatchPartyMedia? _currentMedia;
    private bool _isPaused = true;
    private double _positionSec;
    private long _stateTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // Active room-scoped media backing (never leaked outside room/token)
    private string? _activeLocalFilePath;
    private string? _activeProxyUpstreamUrl;
    private string? _activeProxyAudioUpstreamUrl;
    private bool _activeProxyIsPublicRelay;
    private List<string> _activeProxySubtitleUrls = new();
    private string _activeStreamToken = string.Empty;

    public int Port { get; private set; }
    public string RoomCode { get; private set; } = string.Empty;
    public string RoomPassword { get; private set; } = string.Empty;
    public bool RequiresPassword => !string.IsNullOrEmpty(RoomPassword);
    public string HostNickname { get; private set; } = "Host";
    public string PublicBaseUrl { get; set; } = string.Empty;
    public bool AllowAnyoneControl { get; set; }
    public bool AllowGuestJellyfinProxy { get; set; } = true;
    public bool PauseWhenMemberBuffers { get; set; }
    public bool IsRunning { get; private set; }

    public string InviteUrl => string.IsNullOrWhiteSpace(PublicBaseUrl)
        ? $"http://127.0.0.1:{Port}/join/{RoomCode}"
        : $"{PublicBaseUrl.TrimEnd('/')}/join/{RoomCode}";

    public string LocalWsUrl => $"ws://127.0.0.1:{Port}/ws?room={RoomCode}&host=1&name={Uri.EscapeDataString(HostNickname)}";

    public event Action<string, double, bool>? RemoteControlRequested; // action, positionSec, isPaused

    public void Start(string hostNickname, bool allowAnyoneControl, bool allowGuestJellyfinProxy, bool pauseOnBuffer, string? roomPassword = null)
    {
        if (IsRunning) return;

        HostNickname = string.IsNullOrWhiteSpace(hostNickname) ? "Host" : hostNickname.Trim();
        AllowAnyoneControl = allowAnyoneControl;
        AllowGuestJellyfinProxy = allowGuestJellyfinProxy;
        PauseWhenMemberBuffers = pauseOnBuffer;
        RoomPassword = (roomPassword ?? string.Empty).Trim();
        _validSessionTokens.Clear();
        RoomCode = GenerateRoomCode();
        Port = FindFreeTcpPort();
        PublicBaseUrl = $"http://127.0.0.1:{Port}";

        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        IsRunning = true;

        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
    }

    public WatchPartyMedia SetLocalFileMedia(string localFilePath, string title)
    {
        _webHls.ResetForNewMedia();
        string token = Guid.NewGuid().ToString("N")[..12];
        var media = new WatchPartyMedia
        {
            Kind = "local",
            Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(localFilePath) : title,
            Url = $"/media/{RoomCode}/{token}",
            WebHlsPath = _webHls.IsFfmpegAvailable ? $"/web-hls/{RoomCode}/{token}/index.m3u8" : null,
            MediaKey = token
        };

        lock (_stateLock)
        {
            _activeLocalFilePath = localFilePath;
            _activeProxyUpstreamUrl = null;
            _activeProxyAudioUpstreamUrl = null;
            _activeProxyIsPublicRelay = false;
            _activeProxySubtitleUrls = new List<string>();
            _activeStreamToken = token;
            _currentMedia = media;
            _positionSec = 0;
            _isPaused = false;
            _stateTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _seq++;
        }

        _ = BroadcastSyncAsync(HostNickname);
        return media;
    }

    public WatchPartyMedia SetJellyfinMedia(
        string serverUrl,
        string itemId,
        string title,
        string hostDirectPlayUrl,
        IReadOnlyList<string>? hostSubtitleUrls,
        double startSeconds)
    {
        _webHls.ResetForNewMedia();
        string token = Guid.NewGuid().ToString("N")[..12];
        var subPaths = new List<string>();
        var rawSubs = hostSubtitleUrls?.ToList() ?? new List<string>();
        if (AllowGuestJellyfinProxy)
        {
            for (int i = 0; i < rawSubs.Count; i++)
                subPaths.Add($"/sub/{RoomCode}/{token}/{i}");
        }

        var media = new WatchPartyMedia
        {
            Kind = "jellyfin",
            Title = title,
            JellyfinServerUrl = serverUrl,
            JellyfinItemId = itemId,
            FallbackProxyPath = AllowGuestJellyfinProxy ? $"/proxy/{RoomCode}/{token}" : null,
            WebHlsPath = AllowGuestJellyfinProxy && _webHls.IsFfmpegAvailable ? $"/web-hls/{RoomCode}/{token}/index.m3u8" : null,
            SubtitlePaths = subPaths,
            MediaKey = token
        };

        lock (_stateLock)
        {
            _activeLocalFilePath = null;
            _activeProxyUpstreamUrl = AllowGuestJellyfinProxy ? hostDirectPlayUrl : null;
            _activeProxyAudioUpstreamUrl = null;
            _activeProxyIsPublicRelay = false;
            _activeProxySubtitleUrls = AllowGuestJellyfinProxy ? rawSubs : new List<string>();
            _activeStreamToken = token;
            _currentMedia = media;
            _positionSec = startSeconds;
            _isPaused = false;
            _stateTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _seq++;
        }

        _ = BroadcastSyncAsync(HostNickname);
        return media;
    }

    public WatchPartyMedia SetUrlMedia(
        string kind,
        string url,
        string title,
        string? resolvedVideoUrl = null,
        string? resolvedAudioUrl = null)
    {
        _webHls.ResetForNewMedia();
        string token = Guid.NewGuid().ToString("N")[..12];
        bool hasRelay = string.Equals(kind, "youtube", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(resolvedVideoUrl);
        var media = new WatchPartyMedia
        {
            Kind = kind, // "youtube" or "url"
            Title = string.IsNullOrWhiteSpace(title) ? url : title,
            Url = url,
            FallbackProxyPath = hasRelay ? $"/proxy/{RoomCode}/{token}" : null,
            FallbackAudioProxyPath = hasRelay && !string.IsNullOrWhiteSpace(resolvedAudioUrl)
                ? $"/proxy-audio/{RoomCode}/{token}"
                : null,
            WebHlsPath = _webHls.IsFfmpegAvailable ? $"/web-hls/{RoomCode}/{token}/index.m3u8" : null,
            MediaKey = token
        };

        lock (_stateLock)
        {
            _activeLocalFilePath = null;
            _activeProxyUpstreamUrl = hasRelay ? resolvedVideoUrl : null;
            _activeProxyAudioUpstreamUrl = hasRelay ? resolvedAudioUrl : null;
            _activeProxyIsPublicRelay = hasRelay;
            _activeProxySubtitleUrls = new List<string>();
            _activeStreamToken = token;
            _currentMedia = media;
            _positionSec = 0;
            _isPaused = false;
            _stateTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _seq++;
        }

        _ = BroadcastSyncAsync(HostNickname);
        return media;
    }

    public void UpdateHostPlaybackState(double positionSec, bool isPaused, bool broadcastImmediately = false)
    {
        lock (_stateLock)
        {
            _positionSec = Math.Max(0, positionSec);
            _isPaused = isPaused;
            _stateTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (broadcastImmediately)
                _seq++;
        }

        if (broadcastImmediately)
            _ = BroadcastSyncAsync(HostNickname);
    }

    public void BroadcastSystemNote(string text)
    {
        _ = BroadcastAsync(new PartyWireMessage
        {
            Type = "system",
            Text = text,
            ServerTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleHttpContextAsync(ctx, ct), ct);
        }
    }

    private async Task HandleHttpContextAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var resp = ctx.Response;
        string path = req.Url?.AbsolutePath ?? "/";

        try
        {
            if (path.Equals("/ws", StringComparison.OrdinalIgnoreCase) && req.IsWebSocketRequest)
            {
                await HandleWebSocketAsync(ctx, ct);
                return;
            }

            if (path.StartsWith("/join/", StringComparison.OrdinalIgnoreCase))
            {
                ServeInviteLandingPage(ctx);
                return;
            }

            if (path.StartsWith("/api/info/", StringComparison.OrdinalIgnoreCase))
            {
                await ServeRoomInfoAsync(ctx, path, ct);
                return;
            }

            if (path.Equals("/api/auth", StringComparison.OrdinalIgnoreCase))
            {
                await HandleWebAuthAsync(ctx, ct);
                return;
            }

            if (path.StartsWith("/web-hls/", StringComparison.OrdinalIgnoreCase))
            {
                await ServeWebHlsAsync(ctx, path, ct);
                return;
            }

            if (path.StartsWith("/media/", StringComparison.OrdinalIgnoreCase))
            {
                await ServeLocalMediaRangeAsync(ctx, path, ct);
                return;
            }

            if (path.StartsWith("/proxy/", StringComparison.OrdinalIgnoreCase))
            {
                await ServeUpstreamProxyAsync(ctx, path, isAudio: false, ct);
                return;
            }

            if (path.StartsWith("/proxy-audio/", StringComparison.OrdinalIgnoreCase))
            {
                await ServeUpstreamProxyAsync(ctx, path, isAudio: true, ct);
                return;
            }

            if (path.StartsWith("/sub/", StringComparison.OrdinalIgnoreCase))
            {
                await ServeSubtitleProxyAsync(ctx, path, ct);
                return;
            }

            if (path == "/" || path.Equals("/health", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = Encoding.UTF8.GetBytes("RTX IPTV Watch Party Server OK");
                resp.StatusCode = 200;
                resp.ContentType = "text/plain; charset=utf-8";
                resp.ContentLength64 = bytes.Length;
                await resp.OutputStream.WriteAsync(bytes, ct);
                resp.Close();
                return;
            }

            resp.StatusCode = 404;
            resp.Close();
        }
        catch
        {
            try { resp.Abort(); } catch { }
        }
    }

    private bool IsAuthorizedRequest(HttpListenerRequest req, bool allowLocalHostBypass = false)
    {
        var qs = HttpUtility.ParseQueryString(req.Url?.Query ?? string.Empty);
        if (allowLocalHostBypass && req.IsLocal && qs["host"] == "1")
            return true;
        if (!RequiresPassword)
            return true;

        string? st = qs["st"];
        if (!string.IsNullOrWhiteSpace(st) && _validSessionTokens.ContainsKey(st))
            return true;

        string? pw = qs["pw"] ?? req.Headers["X-Party-Password"];
        if (string.IsNullOrEmpty(pw))
            return false;

        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(pw),
            Encoding.UTF8.GetBytes(RoomPassword));
    }

    private async Task ServeRoomInfoAsync(HttpListenerContext ctx, string path, CancellationToken ct)
    {
        var resp = ctx.Response;
        string roomFromPath = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        if (!string.Equals(roomFromPath, RoomCode, StringComparison.OrdinalIgnoreCase))
        {
            resp.StatusCode = 404;
            resp.Close();
            return;
        }

        string mediaTitle;
        lock (_stateLock)
            mediaTitle = string.IsNullOrWhiteSpace(_currentMedia?.Title) ? "Live Watch Party" : _currentMedia.Title;

        var json = JsonSerializer.Serialize(new
        {
            roomCode = RoomCode,
            title = mediaTitle,
            host = HostNickname,
            requiresPassword = RequiresPassword,
            memberCount = _peers.Count
        });
        var bytes = Encoding.UTF8.GetBytes(json);
        resp.StatusCode = 200;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes, ct);
        resp.Close();
    }

    private async Task HandleWebAuthAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var resp = ctx.Response;
        var qs = HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? string.Empty);
        string room = qs["room"] ?? "";
        if (!string.Equals(room, RoomCode, StringComparison.OrdinalIgnoreCase))
        {
            resp.StatusCode = 404;
            resp.Close();
            return;
        }

        string providedPw = string.Empty;
        try
        {
            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await sr.ReadToEndAsync(ct);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("password", out var p))
                    providedPw = p.GetString() ?? string.Empty;
            }
        }
        catch { }

        bool ok = !RequiresPassword || System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(providedPw.Trim()),
            Encoding.UTF8.GetBytes(RoomPassword));

        if (!ok)
        {
            var errBytes = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Incorrect room password.\"}");
            resp.StatusCode = 401;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = errBytes.Length;
            await resp.OutputStream.WriteAsync(errBytes, ct);
            resp.Close();
            return;
        }

        string sessionToken = Guid.NewGuid().ToString("N");
        _validSessionTokens[sessionToken] = 1;
        var okBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ok = true, sessionToken }));
        resp.StatusCode = 200;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = okBytes.Length;
        await resp.OutputStream.WriteAsync(okBytes, ct);
        resp.Close();
    }

    private async Task ServeWebHlsAsync(HttpListenerContext ctx, string path, CancellationToken ct)
    {
        var resp = ctx.Response;
        if (!IsAuthorizedRequest(ctx.Request))
        {
            resp.StatusCode = 401;
            resp.Close();
            return;
        }

        // Expected: /web-hls/{roomCode}/{token}/{fileName}
        var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length < 4 || !string.Equals(segs[1], RoomCode, StringComparison.OrdinalIgnoreCase))
        {
            resp.StatusCode = 404;
            resp.Close();
            return;
        }

        string token = segs[2];
        string fileName = segs[3];

        string? videoSrc = null;
        string? audioSrc = null;
        double currentPos = 0;
        bool validToken = false;

        lock (_stateLock)
        {
            if (string.Equals(token, _activeStreamToken, StringComparison.Ordinal))
            {
                validToken = true;
                currentPos = _isPaused ? _positionSec : Math.Max(0, _positionSec + (NowMs() - _stateTimestampMs) / 1000.0);
                if (!string.IsNullOrEmpty(_activeLocalFilePath) && File.Exists(_activeLocalFilePath))
                {
                    videoSrc = _activeLocalFilePath;
                }
                else if (!string.IsNullOrWhiteSpace(_activeProxyUpstreamUrl) && (_activeProxyIsPublicRelay || AllowGuestJellyfinProxy))
                {
                    videoSrc = _activeProxyUpstreamUrl;
                    audioSrc = _activeProxyAudioUpstreamUrl;
                }
                else if (_currentMedia != null && (_currentMedia.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || _currentMedia.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    videoSrc = _currentMedia.Url;
                }
            }
        }

        if (!validToken || string.IsNullOrWhiteSpace(videoSrc))
        {
            resp.StatusCode = 404;
            resp.Close();
            return;
        }

        if (fileName.Equals("index.m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var playlistPath = await _webHls.EnsureStartedAndGetPlaylistAsync(token, videoSrc, audioSrc, currentPos, ct);
            if (playlistPath == null || !File.Exists(playlistPath))
            {
                resp.StatusCode = 503;
                resp.Close();
                return;
            }

            // Rewrite segment links to preserve the caller's auth query (?st=... or ?pw=...)
            var rawQuery = ctx.Request.Url?.Query ?? string.Empty;
            var lines = await File.ReadAllLinesAsync(playlistPath, ct);
            var sb = new StringBuilder();
            foreach (var line in lines)
            {
                if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith('#') && !string.IsNullOrEmpty(rawQuery))
                    sb.AppendLine(line.Trim() + rawQuery);
                else
                    sb.AppendLine(line);
            }
            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            resp.StatusCode = 200;
            resp.ContentType = "application/vnd.apple.mpegurl";
            resp.Headers["Cache-Control"] = "no-cache, no-store";
            resp.Headers["X-Hls-Start-Offset"] = _webHls.StreamStartOffsetSec.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes, ct);
            resp.Close();
            return;
        }

        var segPath = _webHls.ResolveSegmentPath(token, fileName);
        if (segPath == null)
        {
            resp.StatusCode = 404;
            resp.Close();
            return;
        }

        var segBytes = await File.ReadAllBytesAsync(segPath, ct);
        resp.StatusCode = 200;
        resp.ContentType = "video/mp2t";
        resp.ContentLength64 = segBytes.Length;
        await resp.OutputStream.WriteAsync(segBytes, ct);
        resp.Close();
    }

    private void ServeInviteLandingPage(HttpListenerContext ctx)
    {
        var resp = ctx.Response;
        string roomFromPath = (ctx.Request.Url?.AbsolutePath ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? RoomCode;
        if (!string.Equals(roomFromPath, RoomCode, StringComparison.OrdinalIgnoreCase))
        {
            resp.StatusCode = 404;
            var nf = Encoding.UTF8.GetBytes("Watch Party room not found or ended.");
            resp.OutputStream.Write(nf, 0, nf.Length);
            resp.Close();
            return;
        }

        string mediaTitle;
        lock (_stateLock)
            mediaTitle = string.IsNullOrWhiteSpace(_currentMedia?.Title) ? "Live Watch Party" : _currentMedia.Title;

        string safeTitle = WebUtility.HtmlEncode(mediaTitle);
        string safeHost = WebUtility.HtmlEncode(HostNickname);
        string publicRoot = PublicBaseUrl.TrimEnd('/');
        string deepLink = $"rtxiptv://join?endpoint={Uri.EscapeDataString(publicRoot)}&room={Uri.EscapeDataString(RoomCode)}";
        string inviteHttp = $"{publicRoot}/join/{RoomCode}";
        string reqPwJs = RequiresPassword ? "true" : "false";
        string pwBadgeHtml = RequiresPassword
            ? "<div class=\"lock-badge\">🔒 Password Required</div>"
            : "<div class=\"lock-badge\" style=\"color:#9AA4B2;border-color:#2A3040;\">🔓 Open Room</div>";
        string pwFieldDisplay = RequiresPassword ? "block" : "none";

        string html = $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, viewport-fit=cover"/>
<meta name="apple-mobile-web-app-capable" content="yes"/>
<meta name="apple-mobile-web-app-status-bar-style" content="black-translucent"/>
<title>Watch Party — {{safeTitle}}</title>
<meta property="og:title" content="🎬 Watch Party: {{safeTitle}}"/>
<meta property="og:description" content="Hosted by {{safeHost}} • Join on iPhone Safari, Android, or Windows PC!"/>
<meta property="og:type" content="website"/>
<meta name="theme-color" content="#76B900"/>
<style>
  :root { --bg:#0B0F14; --panel:#131922; --card:#1A222E; --border:#283244; --green:#76B900; --green2:#B4F03C; --text:#F1F5F9; --muted:#9AA4B2; --red:#EF4444; }
  * { box-sizing:border-box; -webkit-tap-highlight-color:transparent; }
  html, body { margin:0; padding:0; background:var(--bg); color:var(--text); font-family:-apple-system,BlinkMacSystemFont,Segoe UI,Roboto,sans-serif; height:100dvh; overflow:hidden; }
  #gate { height:100dvh; display:flex; align-items:center; justify-content:center; padding:18px; overflow-y:auto; }
  .card { background:var(--panel); border:1px solid var(--border); border-radius:16px; padding:26px 22px; max-width:440px; width:100%; box-shadow:0 20px 50px rgba(0,0,0,.6); }
  .top-row { display:flex; align-items:center; justify-content:space-between; gap:8px; margin-bottom:12px; flex-wrap:wrap; }
  .badge { display:inline-block; background:#203308; border:1px solid var(--green); color:var(--green2); padding:4px 10px; border-radius:99px; font-size:11px; font-weight:700; letter-spacing:.5px; }
  .lock-badge { display:inline-block; background:#1B2230; border:1px solid #F59E0B; color:#FBBF24; padding:4px 10px; border-radius:99px; font-size:11px; font-weight:700; }
  h1 { margin:0 0 6px; font-size:20px; line-height:1.25; }
  .sub { margin:0 0 18px; color:var(--muted); font-size:13.5px; }
  label { display:block; font-size:12px; color:var(--muted); margin:0 0 5px; font-weight:600; }
  input[type=text], input[type=password] { width:100%; background:var(--bg); border:1px solid var(--border); color:var(--text); border-radius:10px; padding:12px 13px; font-size:16px; outline:none; margin-bottom:12px; }
  input:focus { border-color:var(--green); }
  .btn { display:block; width:100%; border:0; border-radius:10px; padding:13px 16px; font-size:15px; font-weight:700; cursor:pointer; text-align:center; text-decoration:none; }
  .btn-primary { background:var(--green); color:#0A0D06; margin-bottom:10px; }
  .btn-primary:active { background:var(--green2); }
  .btn-secondary { background:var(--card); color:var(--text); border:1px solid var(--border); font-weight:600; font-size:13.5px; }
  .err { color:var(--red); font-size:13px; margin:-4px 0 10px; min-height:18px; }
  .hint { font-size:11.5px; color:var(--muted); text-align:center; margin-top:12px; word-break:break-all; }

  /* Live Watch Party Player */
  #app { display:none; height:100dvh; flex-direction:column; padding-bottom:env(safe-area-inset-bottom); }
  .video-wrap { position:relative; width:100%; background:#000; flex-shrink:0; aspect-ratio:16/9; max-height:46dvh; }
  video { width:100%; height:100%; background:#000; object-fit:contain; }
  .video-bar { display:flex; align-items:center; justify-content:space-between; gap:8px; padding:8px 12px; background:var(--panel); border-bottom:1px solid var(--border); }
  .v-title { font-size:13px; font-weight:700; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; flex:1; }
  .sync-pill { font-size:11px; font-weight:700; color:var(--green2); background:#203308; border:1px solid var(--green); border-radius:99px; padding:3px 9px; white-space:nowrap; }
  .mini-btn { background:var(--card); color:var(--text); border:1px solid var(--border); border-radius:8px; padding:5px 9px; font-size:11.5px; font-weight:600; cursor:pointer; white-space:nowrap; }
  .members { display:flex; gap:6px; overflow-x:auto; padding:8px 12px; background:var(--panel); border-bottom:1px solid var(--border); flex-shrink:0; }
  .m-pill { background:var(--card); border:1px solid var(--border); border-radius:99px; padding:4px 10px; font-size:11.5px; white-space:nowrap; }
  .m-pill span { color:var(--green2); margin-left:4px; font-size:11px; }
  .chat-feed { flex:1; overflow-y:auto; padding:10px 12px; display:flex; flex-direction:column; gap:7px; -webkit-overflow-scrolling:touch; }
  .msg { font-size:13.5px; line-height:1.35; word-break:break-word; }
  .msg .ts { color:var(--muted); font-size:10.5px; margin-right:5px; }
  .msg .who { font-weight:700; margin-right:5px; }
  .msg.sys { color:var(--muted); font-style:italic; font-size:12px; }
  .reacts { display:flex; gap:6px; padding:6px 12px 2px; background:var(--panel); border-top:1px solid var(--border); }
  .react-btn { background:var(--card); border:1px solid var(--border); border-radius:8px; padding:5px 10px; font-size:15px; cursor:pointer; }
  .composer { display:flex; gap:8px; padding:6px 12px 10px; background:var(--panel); }
  .composer input { margin:0; padding:10px 12px; flex:1; font-size:16px; }
  .composer button { background:var(--green); color:#0A0D06; border:0; border-radius:10px; padding:0 16px; font-weight:700; font-size:14px; cursor:pointer; }

  @media (orientation:landscape) and (min-width:680px) {
    #app { flex-direction:row; }
    .left-pane { flex:1; display:flex; flex-direction:column; background:#000; min-width:0; }
    .video-wrap { flex:1; max-height:none; aspect-ratio:auto; }
    .right-pane { width:330px; display:flex; flex-direction:column; border-left:1px solid var(--border); background:var(--panel); }
  }
  @media not ((orientation:landscape) and (min-width:680px)) {
    .left-pane { display:contents; }
    .right-pane { display:contents; }
  }
</style>
</head>
<body>
  <div id="gate">
    <div class="card">
      <div class="top-row">
        <div class="badge">● RTX IPTV WATCH PARTY</div>
        {{pwBadgeHtml}}
      </div>
      <h1 id="gateTitle">{{safeTitle}}</h1>
      <p class="sub">Hosted by <strong>{{safeHost}}</strong> • Synced video &amp; live chat.</p>

      <label for="nickInput">Your Nickname</label>
      <input id="nickInput" type="text" maxlength="24" placeholder="Enter your name" autocomplete="nickname"/>

      <div id="pwWrap" style="display:{{pwFieldDisplay}};">
        <label for="pwInput">Room Password</label>
        <input id="pwInput" type="password" placeholder="Enter password from Host" autocomplete="current-password"/>
      </div>

      <div id="gateErr" class="err"></div>
      <button id="webJoinBtn" class="btn btn-primary" type="button">▶ Watch in Browser (iPhone / Safari / Web)</button>
      <a class="btn btn-secondary" href="{{deepLink}}">Open in PC / Android App</a>
      <div class="hint">Room: <strong>{{RoomCode}}</strong> • {{WebUtility.HtmlEncode(inviteHttp)}}</div>
    </div>
  </div>

  <div id="app">
    <div class="left-pane">
      <div class="video-wrap">
        <video id="vid" playsinline webkit-playsinline controls autoplay></video>
      </div>
      <div class="video-bar">
        <div class="v-title" id="mediaTitle">{{safeTitle}}</div>
        <div class="sync-pill" id="syncBadge">Connecting...</div>
        <button class="mini-btn" id="resyncBtn" type="button">🔄 Resync</button>
        <button class="mini-btn" id="hlsToggleBtn" type="button" title="Switch between direct &amp; Safari HLS stream">HLS</button>
      </div>
    </div>
    <div class="right-pane">
      <div class="members" id="membersBar"></div>
      <div class="chat-feed" id="chatFeed"></div>
      <div class="reacts">
        <button class="react-btn" data-e="😂">😂</button>
        <button class="react-btn" data-e="🔥">🔥</button>
        <button class="react-btn" data-e="😮">😮</button>
        <button class="react-btn" data-e="👏">👏</button>
        <button class="react-btn" data-e="💀">💀</button>
      </div>
      <form class="composer" id="chatForm">
        <input id="chatInput" type="text" placeholder="Say something..." autocomplete="off"/>
        <button type="submit">Send</button>
      </form>
    </div>
  </div>

<script>
(function(){
  const ROOM = {{JsonSerializer.Serialize(RoomCode)}};
  const REQ_PW = {{reqPwJs}};
  const DEEP_LINK = {{JsonSerializer.Serialize(deepLink)}};
  const isIOS = /iPad|iPhone|iPod/.test(navigator.userAgent) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);

  const nickInput = document.getElementById('nickInput');
  const pwInput = document.getElementById('pwInput');
  const gateErr = document.getElementById('gateErr');
  const webJoinBtn = document.getElementById('webJoinBtn');
  const gate = document.getElementById('gate');
  const app = document.getElementById('app');
  const vid = document.getElementById('vid');
  const mediaTitleEl = document.getElementById('mediaTitle');
  const syncBadge = document.getElementById('syncBadge');
  const membersBar = document.getElementById('membersBar');
  const chatFeed = document.getElementById('chatFeed');
  const chatForm = document.getElementById('chatForm');
  const chatInput = document.getElementById('chatInput');
  const resyncBtn = document.getElementById('resyncBtn');
  const hlsToggleBtn = document.getElementById('hlsToggleBtn');

  nickInput.value = localStorage.getItem('rtx_wp_nick') || '';

  let ws = null;
  let sessionToken = '';
  let clockOffsetMs = 0;
  let rttMs = 0;
  let activeMediaKey = '';
  let lastSyncMsg = null;
  let forceHls = false;
  let hlsOffsetSec = 0;
  let pingTimer = null;
  let statusTimer = null;
  let lastDrift = 0;

  function withAuth(relOrAbs) {
    const base = relOrAbs.startsWith('http') ? relOrAbs : (window.location.origin + (relOrAbs.startsWith('/') ? relOrAbs : '/' + relOrAbs));
    if (!sessionToken) return base;
    return base + (base.includes('?') ? '&' : '?') + 'st=' + encodeURIComponent(sessionToken);
  }

  function addChat(who, text, color, isSys) {
    const d = document.createElement('div');
    d.className = 'msg' + (isSys ? ' sys' : '');
    const ts = new Date().toTimeString().slice(0, 5);
    if (isSys) {
      d.textContent = ts + '  ' + text;
    } else {
      const sTs = document.createElement('span'); sTs.className = 'ts'; sTs.textContent = ts;
      const sWho = document.createElement('span'); sWho.className = 'who'; sWho.style.color = color || '#B4F03C'; sWho.textContent = who;
      const sTxt = document.createElement('span'); sTxt.textContent = text;
      d.append(sTs, sWho, sTxt);
    }
    chatFeed.appendChild(d);
    while (chatFeed.children.length > 200) chatFeed.removeChild(chatFeed.firstChild);
    chatFeed.scrollTop = chatFeed.scrollHeight;
  }

  function renderMembers(list) {
    membersBar.innerHTML = '';
    (list || []).forEach(m => {
      const p = document.createElement('div');
      p.className = 'm-pill';
      p.textContent = m.isHost ? (m.name + ' 👑') : m.name;
      const b = document.createElement('span');
      if (m.status === 'Buffering') b.textContent = 'Buffering';
      else if (m.status === 'Paused') b.textContent = 'Paused';
      else if (m.isHost) b.textContent = 'Host';
      else if (Math.abs(m.driftSeconds || 0) >= 0.3) b.textContent = (m.driftSeconds >= 0 ? '+' : '') + m.driftSeconds.toFixed(1) + 's';
      else b.textContent = 'Synced';
      p.appendChild(b);
      membersBar.appendChild(p);
    });
  }

  function computeTargetPos(msg) {
    if (!msg) return 0;
    if (msg.isPaused) return Math.max(0, msg.positionSec || 0);
    const estServerNow = Date.now() + clockOffsetMs;
    const ageSec = Math.max(-2, Math.min(15, (estServerNow - (msg.serverTimeMs || estServerNow)) / 1000));
    return Math.max(0, (msg.positionSec || 0) + ageSec);
  }

  function shouldUseHls(media) {
    if (!media || !media.webHlsPath) return false;
    if (forceHls) return true;
    const u = (media.url || '').toLowerCase();
    const t = (media.title || '').toLowerCase();
    // Native MP4 plays directly; MKV, YouTube, Jellyfin, and TS streams use Safari-native HLS
    if (media.kind === 'youtube' || media.kind === 'jellyfin') return true;
    if (media.kind === 'local' && !(t.endsWith('.mp4') || t.endsWith('.m4v'))) return true;
    if (media.kind === 'url' && !(u.includes('.m3u8') || u.includes('.mp4'))) return true;
    return false;
  }

  function loadMedia(media, startPos) {
    if (!media) return;
    mediaTitleEl.textContent = media.title || 'Watch Party';
    hlsOffsetSec = 0;

    let src = '';
    const useHls = shouldUseHls(media);
    if (useHls && media.webHlsPath) {
      src = withAuth(media.webHlsPath);
      hlsOffsetSec = startPos;
      hlsToggleBtn.textContent = 'HLS ✓';
      addChat('', 'Starting Safari-compatible HLS stream...', null, true);
    } else if (media.kind === 'local') {
      src = withAuth(media.url);
      hlsToggleBtn.textContent = 'Direct';
    } else if (media.kind === 'jellyfin' && media.fallbackProxyPath) {
      src = withAuth(media.fallbackProxyPath);
      hlsToggleBtn.textContent = 'Direct';
    } else if (media.kind === 'youtube' && media.fallbackProxyPath) {
      src = withAuth(media.fallbackProxyPath);
      hlsToggleBtn.textContent = 'Direct';
    } else {
      src = withAuth(media.url);
      hlsToggleBtn.textContent = 'Direct';
    }

    vid.src = src;
    vid.load();
    vid.onloadedmetadata = () => {
      if (!useHls && startPos > 1 && isFinite(vid.duration)) {
        try { vid.currentTime = Math.min(startPos, Math.max(0, vid.duration - 1)); } catch {}
      }
      if (!lastSyncMsg || !lastSyncMsg.isPaused) {
        vid.play().catch(() => { syncBadge.textContent = 'Tap Play ▶'; });
      }
    };
    vid.onerror = () => {
      if (!forceHls && media.webHlsPath) {
        forceHls = true;
        addChat('', 'Direct format unsupported on this browser — switching to HLS compatibility stream...', null, true);
        loadMedia(media, computeTargetPos(lastSyncMsg));
      }
    };
  }

  function applySync(msg, forceSeek) {
    lastSyncMsg = msg;
    const target = computeTargetPos(msg);

    if (msg.media && msg.media.mediaKey && msg.media.mediaKey !== activeMediaKey) {
      activeMediaKey = msg.media.mediaKey;
      forceHls = false;
      loadMedia(msg.media, target);
      return;
    }

    if (msg.isPaused) {
      if (!vid.paused) vid.pause();
      vid.playbackRate = 1.0;
      syncBadge.textContent = '⏸ Host Paused';
      return;
    }

    if (vid.paused) {
      vid.play().catch(() => { syncBadge.textContent = 'Tap Play ▶'; });
    }

    const effectiveLocalPos = (vid.currentTime || 0) + hlsOffsetSec;
    const drift = effectiveLocalPos - target;
    lastDrift = drift;

    if (forceSeek || Math.abs(drift) > 2.5) {
      vid.playbackRate = 1.0;
      const seekTo = Math.max(0, target - hlsOffsetSec);
      if (isFinite(vid.duration) && seekTo < vid.duration) {
        try { vid.currentTime = seekTo; } catch {}
      }
      syncBadge.textContent = 'Synced';
    } else if (Math.abs(drift) >= 0.25) {
      const delta = Math.max(-0.06, Math.min(0.06, -drift * 0.06));
      vid.playbackRate = +(1.0 + delta).toFixed(3);
      syncBadge.textContent = (drift >= 0 ? '+' : '') + drift.toFixed(1) + 's';
    } else {
      vid.playbackRate = 1.0;
      syncBadge.textContent = 'Synced';
    }
  }

  function connectWs(nick) {
    const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
    const wsUrl = proto + '//' + window.location.host + '/ws?room=' + encodeURIComponent(ROOM) + '&name=' + encodeURIComponent(nick) + (sessionToken ? '&st=' + encodeURIComponent(sessionToken) : '');
    ws = new WebSocket(wsUrl);

    ws.onopen = () => {
      syncBadge.textContent = 'Connected';
      ws.send(JSON.stringify({ type: 'ping', clientTimeMs: Date.now() }));
      pingTimer = setInterval(() => {
        if (ws && ws.readyState === 1) ws.send(JSON.stringify({ type: 'ping', clientTimeMs: Date.now() }));
      }, 15000);
      statusTimer = setInterval(() => {
        if (ws && ws.readyState === 1) {
          const st = vid.readyState < 3 ? 'Buffering' : (vid.paused ? 'Paused' : 'Synced');
          ws.send(JSON.stringify({ type: 'status', status: st, driftSeconds: lastDrift }));
        }
      }, 2500);
    };

    ws.onmessage = ev => {
      let msg;
      try { msg = JSON.parse(ev.data); } catch { return; }
      if (msg.type === 'pong') {
        rttMs = Math.max(0, Date.now() - msg.clientTimeMs);
        clockOffsetMs = msg.serverTimeMs - (msg.clientTimeMs + rttMs / 2);
      } else if (msg.type === 'welcome' || msg.type === 'sync') {
        applySync(msg, false);
      } else if (msg.type === 'members') {
        renderMembers(msg.members);
      } else if (msg.type === 'chat') {
        addChat(msg.sender || 'Friend', msg.text || '', msg.accentHex, false);
      } else if (msg.type === 'system') {
        if (msg.text) addChat('', msg.text, null, true);
      }
    };

    ws.onclose = () => {
      clearInterval(pingTimer);
      clearInterval(statusTimer);
      syncBadge.textContent = 'Disconnected';
      addChat('', 'Disconnected from host. Refresh page to reconnect.', null, true);
    };
  }

  webJoinBtn.addEventListener('click', async () => {
    gateErr.textContent = '';
    const nick = (nickInput.value || '').trim() || (isIOS ? 'iPhone' : 'Web Guest');
    const pw = (pwInput.value || '').trim();
    if (REQ_PW && !pw) {
      gateErr.textContent = 'Please enter the room password from your host.';
      pwInput.focus();
      return;
    }

    webJoinBtn.disabled = true;
    webJoinBtn.textContent = 'Verifying...';
    try {
      const r = await fetch('/api/auth?room=' + encodeURIComponent(ROOM), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ password: pw })
      });
      const data = await r.json();
      if (!r.ok || !data.ok) {
        gateErr.textContent = data.error || 'Incorrect room password.';
        webJoinBtn.disabled = false;
        webJoinBtn.textContent = '▶ Watch in Browser (iPhone / Safari / Web)';
        return;
      }
      sessionToken = data.sessionToken || '';
      localStorage.setItem('rtx_wp_nick', nick);
      // Unlock iOS Safari video playback on direct user gesture
      try { vid.play().catch(() => {}); } catch {}
      gate.style.display = 'none';
      app.style.display = 'flex';
      addChat('', 'Joined Watch Party ' + ROOM + ' as ' + nick, null, true);
      connectWs(nick);
    } catch (e) {
      gateErr.textContent = 'Could not reach host server.';
      webJoinBtn.disabled = false;
      webJoinBtn.textContent = '▶ Watch in Browser (iPhone / Safari / Web)';
    }
  });

  pwInput.addEventListener('keydown', e => { if (e.key === 'Enter') webJoinBtn.click(); });
  nickInput.addEventListener('keydown', e => { if (e.key === 'Enter') (REQ_PW ? pwInput.focus() : webJoinBtn.click()); });

  resyncBtn.addEventListener('click', () => {
    if (lastSyncMsg) applySync(lastSyncMsg, true);
  });

  hlsToggleBtn.addEventListener('click', () => {
    if (!lastSyncMsg || !lastSyncMsg.media) return;
    forceHls = !forceHls;
    loadMedia(lastSyncMsg.media, computeTargetPos(lastSyncMsg));
  });

  chatForm.addEventListener('submit', e => {
    e.preventDefault();
    const txt = (chatInput.value || '').trim();
    if (!txt || !ws || ws.readyState !== 1) return;
    chatInput.value = '';
    ws.send(JSON.stringify({ type: 'chat', text: txt }));
  });

  document.querySelectorAll('.react-btn').forEach(btn => {
    btn.addEventListener('click', () => {
      if (ws && ws.readyState === 1) ws.send(JSON.stringify({ type: 'chat', text: btn.dataset.e }));
    });
  });

  // Never auto-redirect on iOS Safari (avoids "invalid address" error popup)
  if (!isIOS && !REQ_PW) {
    setTimeout(() => { window.location.href = DEEP_LINK; }, 350);
  }
})();
</script>
</body>
</html>
""";

        var bytes = Encoding.UTF8.GetBytes(html);
        resp.StatusCode = 200;
        resp.ContentType = "text/html; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        resp.OutputStream.Write(bytes, 0, bytes.Length);
        resp.Close();
    }

    /// <summary>
    /// Streams the host's active local video file to room members with full HTTP Range (206 Partial Content) seeking.
    /// </summary>
    private async Task ServeLocalMediaRangeAsync(HttpListenerContext ctx, string path, CancellationToken ct)
    {
        var resp = ctx.Response;
        if (!IsAuthorizedRequest(ctx.Request))
        {
            resp.StatusCode = 401;
            resp.Close();
            return;
        }
        var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Expected: /media/{roomCode}/{token}
        string? filePath;
        lock (_stateLock)
        {
            bool valid = segs.Length >= 3 &&
                         string.Equals(segs[1], RoomCode, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(segs[2], _activeStreamToken, StringComparison.Ordinal) &&
                         !string.IsNullOrEmpty(_activeLocalFilePath) &&
                         File.Exists(_activeLocalFilePath);
            filePath = valid ? _activeLocalFilePath : null;
        }

        if (filePath == null)
        {
            resp.StatusCode = 403;
            resp.Close();
            return;
        }

        var fi = new FileInfo(filePath);
        long totalLen = fi.Length;
        long start = 0;
        long end = totalLen - 1;
        bool isRange = false;

        var rangeHeader = ctx.Request.Headers["Range"];
        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var rangeSpec = rangeHeader[6..].Split(',')[0].Trim();
            var parts = rangeSpec.Split('-');
            if (parts.Length == 2)
            {
                if (long.TryParse(parts[0], out var parsedStart))
                    start = Math.Clamp(parsedStart, 0, Math.Max(0, totalLen - 1));
                if (!string.IsNullOrEmpty(parts[1]) && long.TryParse(parts[1], out var parsedEnd))
                    end = Math.Clamp(parsedEnd, start, Math.Max(0, totalLen - 1));
                isRange = true;
            }
        }

        long contentLen = Math.Max(0, end - start + 1);
        resp.ContentType = GuessMimeType(filePath);
        resp.Headers["Accept-Ranges"] = "bytes";
        resp.ContentLength64 = contentLen;

        if (isRange)
        {
            resp.StatusCode = 206;
            resp.Headers["Content-Range"] = $"bytes {start}-{end}/{totalLen}";
        }
        else
        {
            resp.StatusCode = 200;
        }

        if (string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            resp.Close();
            return;
        }

        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 262144, useAsync: true);
        fs.Seek(start, SeekOrigin.Begin);

        byte[] buf = new byte[262144];
        long remaining = contentLen;
        while (remaining > 0 && !ct.IsCancellationRequested)
        {
            int toRead = (int)Math.Min(buf.Length, remaining);
            int read = await fs.ReadAsync(buf.AsMemory(0, toRead), ct);
            if (read <= 0) break;
            await resp.OutputStream.WriteAsync(buf.AsMemory(0, read), ct);
            remaining -= read;
        }
        resp.Close();
    }

    /// <summary>
    /// Proxies ONLY the currently active Jellyfin stream to guests without a Jellyfin login (forwarding Range headers).
    /// </summary>
    private async Task ServeUpstreamProxyAsync(HttpListenerContext ctx, string path, bool isAudio, CancellationToken ct)
    {
        var resp = ctx.Response;
        if (!IsAuthorizedRequest(ctx.Request))
        {
            resp.StatusCode = 401;
            resp.Close();
            return;
        }
        var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? upstreamUrl;
        lock (_stateLock)
        {
            bool allowed = _activeProxyIsPublicRelay || AllowGuestJellyfinProxy;
            string? candidate = isAudio ? _activeProxyAudioUpstreamUrl : _activeProxyUpstreamUrl;
            bool valid = allowed &&
                         segs.Length >= 3 &&
                         string.Equals(segs[1], RoomCode, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(segs[2], _activeStreamToken, StringComparison.Ordinal) &&
                         !string.IsNullOrWhiteSpace(candidate);
            upstreamUrl = valid ? candidate : null;
        }

        if (upstreamUrl == null)
        {
            resp.StatusCode = 403;
            resp.Close();
            return;
        }

        using var upReq = new HttpRequestMessage(
            string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase) ? HttpMethod.Head : HttpMethod.Get,
            upstreamUrl);

        var rangeHeader = ctx.Request.Headers["Range"];
        if (!string.IsNullOrWhiteSpace(rangeHeader))
            upReq.Headers.TryAddWithoutValidation("Range", rangeHeader);

        using var upResp = await ProxyHttp.SendAsync(upReq, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.StatusCode = (int)upResp.StatusCode;
        if (upResp.Content.Headers.ContentType != null)
            resp.ContentType = upResp.Content.Headers.ContentType.ToString();
        if (upResp.Content.Headers.ContentLength.HasValue)
            resp.ContentLength64 = upResp.Content.Headers.ContentLength.Value;
        if (upResp.Content.Headers.ContentRange != null)
            resp.Headers["Content-Range"] = upResp.Content.Headers.ContentRange.ToString();
        resp.Headers["Accept-Ranges"] = "bytes";

        if (!string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            await using var upStream = await upResp.Content.ReadAsStreamAsync(ct);
            await upStream.CopyToAsync(resp.OutputStream, 262144, ct);
        }
        resp.Close();
    }

    private async Task ServeSubtitleProxyAsync(HttpListenerContext ctx, string path, CancellationToken ct)
    {
        var resp = ctx.Response;
        if (!IsAuthorizedRequest(ctx.Request))
        {
            resp.StatusCode = 401;
            resp.Close();
            return;
        }
        var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? subUrl = null;
        lock (_stateLock)
        {
            if (AllowGuestJellyfinProxy &&
                segs.Length >= 4 &&
                string.Equals(segs[1], RoomCode, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(segs[2], _activeStreamToken, StringComparison.Ordinal) &&
                int.TryParse(segs[3], out int idx) &&
                idx >= 0 && idx < _activeProxySubtitleUrls.Count)
            {
                subUrl = _activeProxySubtitleUrls[idx];
            }
        }

        if (subUrl == null)
        {
            resp.StatusCode = 404;
            resp.Close();
            return;
        }

        using var upResp = await ProxyHttp.GetAsync(subUrl, ct);
        resp.StatusCode = (int)upResp.StatusCode;
        resp.ContentType = upResp.Content.Headers.ContentType?.ToString() ?? "text/plain; charset=utf-8";
        var bytes = await upResp.Content.ReadAsByteArrayAsync(ct);
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes, ct);
        resp.Close();
    }

    private async Task HandleWebSocketAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var qs = HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? string.Empty);
        var room = qs["room"] ?? string.Empty;
        var name = (qs["name"] ?? "Friend").Trim();
        if (string.IsNullOrWhiteSpace(name)) name = "Friend";
        if (name.Length > 24) name = name[..24];
        bool isHost = qs["host"] == "1" && ctx.Request.IsLocal;

        if (!string.Equals(room, RoomCode, StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = 403;
            ctx.Response.Close();
            return;
        }

        if (!IsAuthorizedRequest(ctx.Request, allowLocalHostBypass: true))
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Close();
            return;
        }

        var wsCtx = await ctx.AcceptWebSocketAsync(null);
        var peer = new ConnectedPeer
        {
            Name = name,
            IsHost = isHost,
            AccentHex = isHost ? "#B4F03C" : Palette[Interlocked.Increment(ref _colorIdx) % Palette.Length],
            Socket = wsCtx.WebSocket
        };
        _peers[peer.Id] = peer;

        try
        {
            // Send welcome + current room state immediately
            await SendToPeerAsync(peer, BuildSyncSnapshot("welcome", peer.Id, HostNickname), ct);
            await BroadcastMembersAsync(ct);

            if (!isHost)
                await BroadcastAsync(new PartyWireMessage { Type = "system", Text = $"{peer.Name} joined the watch party", ServerTimeMs = NowMs() }, ct);

            var recvBuf = new byte[16 * 1024];
            var msgStream = new MemoryStream();

            while (peer.Socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                msgStream.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await peer.Socket.ReceiveAsync(recvBuf, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    msgStream.Write(recvBuf, 0, result.Count);
                } while (!result.EndOfMessage && msgStream.Length < 256 * 1024);

                if (result.MessageType != WebSocketMessageType.Text) continue;

                var json = Encoding.UTF8.GetString(msgStream.ToArray());
                var msg = JsonSerializer.Deserialize<PartyWireMessage>(json, JsonOpts);
                if (msg == null) continue;

                await ProcessPeerMessageAsync(peer, msg, ct);
            }
        }
        catch
        {
            // Peer disconnected
        }
        finally
        {
            _peers.TryRemove(peer.Id, out _);
            try
            {
                if (peer.Socket.State == WebSocketState.Open)
                    await peer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Bye", CancellationToken.None);
            }
            catch { }
            peer.Socket.Dispose();

            if (!ct.IsCancellationRequested && !peer.IsHost)
            {
                _ = BroadcastMembersAsync(CancellationToken.None);
                _ = BroadcastAsync(new PartyWireMessage { Type = "system", Text = $"{peer.Name} left the watch party", ServerTimeMs = NowMs() });
            }
        }
    }

    private async Task ProcessPeerMessageAsync(ConnectedPeer peer, PartyWireMessage msg, CancellationToken ct)
    {
        switch (msg.Type)
        {
            case "ping":
                await SendToPeerAsync(peer, new PartyWireMessage
                {
                    Type = "pong",
                    ClientTimeMs = msg.ClientTimeMs,
                    ServerTimeMs = NowMs()
                }, ct);
                break;

            case "chat":
                var text = (msg.Text ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(text)) break;
                if (text.Length > 500) text = text[..500];
                await BroadcastAsync(new PartyWireMessage
                {
                    Type = "chat",
                    Sender = peer.Name,
                    AccentHex = peer.AccentHex,
                    Text = text,
                    ServerTimeMs = NowMs()
                }, ct);
                break;

            case "status":
                peer.Status = string.IsNullOrWhiteSpace(msg.Status) ? "Synced" : msg.Status;
                peer.DriftSeconds = msg.DriftSeconds;
                await BroadcastMembersAsync(ct);

                if (PauseWhenMemberBuffers && peer.Status == "Buffering" && !_isPaused)
                {
                    RemoteControlRequested?.Invoke("pause", GetEstimatedPositionNow(), true);
                    await BroadcastAsync(new PartyWireMessage
                    {
                        Type = "system",
                        Text = $"Paused while {peer.Name} buffers...",
                        ServerTimeMs = NowMs()
                    }, ct);
                }
                break;

            case "control":
                if (!peer.IsHost && !AllowAnyoneControl)
                {
                    await SendToPeerAsync(peer, new PartyWireMessage
                    {
                        Type = "system",
                        Text = "Host-only controls are enabled.",
                        ServerTimeMs = NowMs()
                    }, ct);
                    break;
                }

                var action = msg.Action ?? string.Empty;
                if (action is "play" or "pause" or "seek")
                {
                    bool nextPaused = action == "pause" || (action == "seek" && msg.IsPaused);
                    UpdateHostPlaybackState(msg.PositionSec, nextPaused, broadcastImmediately: true);
                    RemoteControlRequested?.Invoke(action, msg.PositionSec, nextPaused);
                    string desc = action switch
                    {
                        "pause" => $"{peer.Name} paused at {FormatPos(msg.PositionSec)}",
                        "play" => $"{peer.Name} resumed at {FormatPos(msg.PositionSec)}",
                        _ => $"{peer.Name} jumped to {FormatPos(msg.PositionSec)}"
                    };
                    await BroadcastAsync(new PartyWireMessage { Type = "system", Text = desc, ServerTimeMs = NowMs() }, ct);
                }
                break;
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(3000, ct);
                if (!_peers.IsEmpty)
                    await BroadcastSyncAsync(HostNickname, ct);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private double GetEstimatedPositionNow()
    {
        lock (_stateLock)
        {
            if (_isPaused) return _positionSec;
            double elapsed = (NowMs() - _stateTimestampMs) / 1000.0;
            return Math.Max(0, _positionSec + elapsed);
        }
    }

    private PartyWireMessage BuildSyncSnapshot(string type, string? targetMemberId, string sender)
    {
        lock (_stateLock)
        {
            double pos = _isPaused ? _positionSec : Math.Max(0, _positionSec + (NowMs() - _stateTimestampMs) / 1000.0);
            return new PartyWireMessage
            {
                Type = type,
                Seq = _seq,
                MemberId = targetMemberId,
                Sender = sender,
                RoomCode = RoomCode,
                AllowAnyoneControl = AllowAnyoneControl,
                IsPaused = _isPaused,
                PositionSec = pos,
                Media = _currentMedia,
                ServerTimeMs = NowMs()
            };
        }
    }

    private Task BroadcastSyncAsync(string sender, CancellationToken ct = default) =>
        BroadcastAsync(BuildSyncSnapshot("sync", null, sender), ct);

    private Task BroadcastMembersAsync(CancellationToken ct = default)
    {
        var list = _peers.Values
            .OrderByDescending(p => p.IsHost)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new PartyMemberInfo
            {
                Id = p.Id,
                Name = p.Name,
                IsHost = p.IsHost,
                AccentHex = p.AccentHex,
                Status = p.Status,
                DriftSeconds = p.DriftSeconds
            })
            .ToList();

        return BroadcastAsync(new PartyWireMessage
        {
            Type = "members",
            Members = list,
            ServerTimeMs = NowMs()
        }, ct);
    }

    private async Task BroadcastAsync(PartyWireMessage msg, CancellationToken ct = default)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg, JsonOpts));
        var tasks = _peers.Values.Select(p => SendBytesAsync(p, bytes, ct));
        await Task.WhenAll(tasks);
    }

    private static Task SendToPeerAsync(ConnectedPeer peer, PartyWireMessage msg, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg, JsonOpts));
        return SendBytesAsync(peer, bytes, ct);
    }

    private static async Task SendBytesAsync(ConnectedPeer peer, byte[] bytes, CancellationToken ct)
    {
        if (peer.Socket.State != WebSocketState.Open) return;
        await peer.SendLock.WaitAsync(ct);
        try
        {
            if (peer.Socket.State == WebSocketState.Open)
                await peer.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        catch { }
        finally
        {
            peer.SendLock.Release();
        }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string FormatPos(double sec)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, sec));
        return ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
    }

    private static string GenerateRoomCode()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var rnd = Random.Shared;
        return new string(Enumerable.Range(0, 6).Select(_ => chars[rnd.Next(chars.Length)]).ToArray());
    }

    private static int FindFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string GuessMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" => "video/mp4",
        ".mkv" => "video/x-matroska",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".ts" => "video/mp2t",
        ".avi" => "video/x-msvideo",
        _ => "application/octet-stream"
    };

    public void Dispose()
    {
        if (!IsRunning) return;
        IsRunning = false;
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        foreach (var p in _peers.Values)
        {
            try { p.Socket.Abort(); p.Socket.Dispose(); } catch { }
        }
        _peers.Clear();
        _validSessionTokens.Clear();
        _webHls.Dispose();
        _cts.Dispose();
    }
}
