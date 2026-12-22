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

    public void Start(string hostNickname, bool allowAnyoneControl, bool allowGuestJellyfinProxy, bool pauseOnBuffer)
    {
        if (IsRunning) return;

        HostNickname = string.IsNullOrWhiteSpace(hostNickname) ? "Host" : hostNickname.Trim();
        AllowAnyoneControl = allowAnyoneControl;
        AllowGuestJellyfinProxy = allowGuestJellyfinProxy;
        PauseWhenMemberBuffers = pauseOnBuffer;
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
        string token = Guid.NewGuid().ToString("N")[..12];
        var media = new WatchPartyMedia
        {
            Kind = "local",
            Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(localFilePath) : title,
            Url = $"/media/{RoomCode}/{token}",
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

        string html = $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<title>Watch Party — {{safeTitle}}</title>
<meta property="og:title" content="🎬 Watch Party: {{safeTitle}}"/>
<meta property="og:description" content="Hosted by {{safeHost}} • {{_peers.Count}} watching now • Click to join in RTX IPTV Player!"/>
<meta property="og:type" content="website"/>
<meta name="theme-color" content="#76B900"/>
<style>
  body { margin:0; background:#0E1014; color:#F1F4F8; font-family:Segoe UI,system-ui,sans-serif; display:flex; align-items:center; justify-content:center; min-height:100vh; }
  .card { background:#151820; border:1px solid #2A3040; border-radius:14px; padding:32px; max-width:460px; width:90%; text-align:center; box-shadow:0 18px 48px rgba(0,0,0,.55); }
  .badge { display:inline-block; background:#203308; border:1px solid #76B900; color:#B4F03C; padding:4px 12px; border-radius:99px; font-size:12px; font-weight:700; margin-bottom:14px; }
  h1 { margin:0 0 8px; font-size:21px; }
  p { margin:0 0 22px; color:#9AA4B2; font-size:14px; line-height:1.5; }
  .btn { display:block; width:100%; box-sizing:border-box; background:#76B900; color:#0A0D06; font-weight:700; text-decoration:none; padding:13px 18px; border-radius:8px; font-size:15px; margin-bottom:10px; }
  .btn:hover { background:#8AD400; }
  .code { background:#0E1014; border:1px solid #2A3040; border-radius:8px; padding:10px; font-family:Consolas,monospace; font-size:12px; color:#B4F03C; word-break:break-all; margin-top:12px; }
</style>
</head>
<body>
  <div class="card">
    <div class="badge">● RTX IPTV WATCH PARTY</div>
    <h1>{{safeTitle}}</h1>
    <p>Hosted by <strong>{{safeHost}}</strong> • Synchronized playback &amp; live chat.</p>
    <a class="btn" href="{{deepLink}}">▶ Open in RTX IPTV Player</a>
    <p style="font-size:12px;margin-bottom:6px;">If the app didn't open automatically, paste this link inside <strong>👥 Party → Join</strong>:</p>
    <div class="code">{{WebUtility.HtmlEncode(inviteHttp)}}</div>
  </div>
  <script>setTimeout(function(){ window.location.href = {{JsonSerializer.Serialize(deepLink)}}; }, 250);</script>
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
        _cts.Dispose();
    }
}
