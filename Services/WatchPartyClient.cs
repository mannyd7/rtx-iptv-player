using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Web;
using RtxIptvPlayer.Models;

namespace RtxIptvPlayer.Services;

/// <summary>
/// WebSocket client for joining a Watch Party (used by both Host and Friends).
/// Handles invite link parsing, RTT/clock calibration, chat, member presence, and sync messages.
/// </summary>
public sealed class WatchPartyClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private double _clockOffsetMs; // serverTimeMs - clientTimeMs
    private double _rttMs;

    public bool IsConnected => _ws?.State == WebSocketState.Open;
    public bool IsHost { get; private set; }
    public string BaseHttpUrl { get; private set; } = string.Empty;
    public string RoomCode { get; private set; } = string.Empty;
    public string Nickname { get; private set; } = string.Empty;
    public string RoomPassword { get; private set; } = string.Empty;
    public bool AllowAnyoneControl { get; private set; }
    public double RttMs => _rttMs;

    public event Action<PartyWireMessage>? SyncReceived;
    public event Action<ChatMessageItem>? ChatReceived;
    public event Action<List<PartyMemberInfo>>? MembersUpdated;
    public event Action<string>? Connected;
    public event Action<string>? Disconnected;

    /// <summary>
    /// Parses a Discord invite link (https://.../join/CODE), deep link (rtxiptv://join?endpoint=...&amp;room=CODE),
    /// or direct ws:// URL into (BaseHttpUrl, RoomCode).
    /// </summary>
    public static bool TryParseInviteLink(string rawInput, out string baseHttpUrl, out string roomCode)
    {
        baseHttpUrl = string.Empty;
        roomCode = string.Empty;
        if (string.IsNullOrWhiteSpace(rawInput)) return false;

        var trimmed = rawInput.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        // 1. Custom protocol: rtxiptv://join?endpoint=https%3A%2F%2F...&room=AB12CD
        if (uri.Scheme.Equals("rtxiptv", StringComparison.OrdinalIgnoreCase))
        {
            var qs = HttpUtility.ParseQueryString(uri.Query);
            var ep = qs["endpoint"];
            var rm = qs["room"];
            if (!string.IsNullOrWhiteSpace(ep) && !string.IsNullOrWhiteSpace(rm))
            {
                baseHttpUrl = ep.TrimEnd('/');
                roomCode = rm.Trim().ToUpperInvariant();
                return true;
            }
            return false;
        }

        // 2. Discord / Web invite link: https://foo.trycloudflare.com/join/AB12CD
        if (uri.Scheme is "http" or "https")
        {
            var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2 && segs[^2].Equals("join", StringComparison.OrdinalIgnoreCase))
            {
                baseHttpUrl = $"{uri.Scheme}://{uri.Authority}";
                roomCode = segs[^1].Trim().ToUpperInvariant();
                return true;
            }
        }

        return false;
    }

    public static async Task<bool> CheckRoomRequiresPasswordAsync(string baseHttpUrl, string roomCode, CancellationToken ct = default)
    {
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            var json = await http.GetStringAsync($"{baseHttpUrl.TrimEnd('/')}/api/info/{Uri.EscapeDataString(roomCode)}", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("requiresPassword", out var rp) && rp.GetBoolean();
        }
        catch
        {
            return false;
        }
    }

    public async Task ConnectAsync(string baseHttpUrl, string roomCode, string nickname, bool isHost, string? password = null, CancellationToken ct = default)
    {
        await DisconnectAsync();

        BaseHttpUrl = baseHttpUrl.TrimEnd('/');
        RoomCode = roomCode.Trim().ToUpperInvariant();
        Nickname = string.IsNullOrWhiteSpace(nickname) ? "Friend" : nickname.Trim();
        RoomPassword = password?.Trim() ?? string.Empty;
        IsHost = isHost;

        string wsBase = BaseHttpUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? "wss://" + BaseHttpUrl["https://".Length..]
            : BaseHttpUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "ws://" + BaseHttpUrl["http://".Length..]
                : "wss://" + BaseHttpUrl;

        string hostFlag = isHost ? "&host=1" : "";
        string pwFlag = !string.IsNullOrEmpty(RoomPassword) ? $"&pw={Uri.EscapeDataString(RoomPassword)}" : "";
        var wsUri = new Uri($"{wsBase}/ws?room={Uri.EscapeDataString(RoomCode)}&name={Uri.EscapeDataString(Nickname)}{hostFlag}{pwFlag}");

        _cts = new CancellationTokenSource();
        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

        await _ws.ConnectAsync(wsUri, ct);

        Connected?.Invoke(RoomCode);

        _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _ = Task.Run(() => PingLoopAsync(_cts.Token));
        await SendPingAsync(_cts.Token);
    }

    /// <summary>
    /// Computes the true current playback position accounting for network latency and host clock offset.
    /// </summary>
    public double ComputeExpectedPosition(PartyWireMessage syncMsg)
    {
        if (syncMsg.IsPaused)
            return syncMsg.PositionSec;

        long nowLocalMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        double estimatedServerNowMs = nowLocalMs + _clockOffsetMs;
        double ageSec = Math.Clamp((estimatedServerNowMs - syncMsg.ServerTimeMs) / 1000.0, -2.0, 10.0);
        return Math.Max(0, syncMsg.PositionSec + ageSec);
    }

    public string ResolveServerPath(string relativeOrAbsolute)
    {
        if (relativeOrAbsolute.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            relativeOrAbsolute.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return relativeOrAbsolute;
        string url = $"{BaseHttpUrl}/{relativeOrAbsolute.TrimStart('/')}";
        if (!string.IsNullOrEmpty(RoomPassword))
        {
            string sep = url.Contains('?') ? "&" : "?";
            url += $"{sep}pw={Uri.EscapeDataString(RoomPassword)}";
        }
        return url;
    }

    public Task SendChatAsync(string text) => SendAsync(new PartyWireMessage
    {
        Type = "chat",
        Text = text
    });

    public Task SendControlAsync(string action, double positionSec, bool isPaused) => SendAsync(new PartyWireMessage
    {
        Type = "control",
        Action = action,
        PositionSec = positionSec,
        IsPaused = isPaused
    });

    public Task SendStatusAsync(string status, double driftSeconds) => SendAsync(new PartyWireMessage
    {
        Type = "status",
        Status = status,
        DriftSeconds = driftSeconds
    });

    private Task SendPingAsync(CancellationToken ct) => SendAsync(new PartyWireMessage
    {
        Type = "ping",
        ClientTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
    }, ct);

    private async Task SendAsync(PartyWireMessage msg, CancellationToken ct = default)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open) return;

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg, JsonOpts));
        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        catch { }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(15000, ct);
                if (IsConnected)
                    await SendPingAsync(ct);
            }
            catch { break; }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var ws = _ws;
        if (ws == null) return;

        var buf = new byte[16 * 1024];
        var ms = new MemoryStream();
        string reason = "Disconnected from watch party.";

        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        reason = "Watch party ended.";
                        return;
                    }
                    ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType != WebSocketMessageType.Text) continue;

                var json = Encoding.UTF8.GetString(ms.ToArray());
                var msg = JsonSerializer.Deserialize<PartyWireMessage>(json, JsonOpts);
                if (msg == null) continue;

                switch (msg.Type)
                {
                    case "pong":
                        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        _rttMs = Math.Max(0, nowMs - msg.ClientTimeMs);
                        _clockOffsetMs = msg.ServerTimeMs - (msg.ClientTimeMs + _rttMs / 2.0);
                        break;

                    case "welcome":
                    case "sync":
                        AllowAnyoneControl = msg.AllowAnyoneControl;
                        SyncReceived?.Invoke(msg);
                        break;

                    case "chat":
                        ChatReceived?.Invoke(new ChatMessageItem
                        {
                            Timestamp = DateTime.Now.ToString("HH:mm"),
                            Sender = msg.Sender ?? "Friend",
                            Text = msg.Text ?? string.Empty,
                            AccentHex = msg.AccentHex ?? "#60A5FA",
                            IsSystem = false
                        });
                        break;

                    case "system":
                        ChatReceived?.Invoke(new ChatMessageItem
                        {
                            Timestamp = DateTime.Now.ToString("HH:mm"),
                            Sender = string.Empty,
                            Text = msg.Text ?? string.Empty,
                            AccentHex = "#9AA4B2",
                            IsSystem = true
                        });
                        break;

                    case "members":
                        if (msg.Members != null)
                            MembersUpdated?.Invoke(msg.Members);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = "Left watch party.";
        }
        catch (Exception ex)
        {
            reason = $"Connection lost: {ex.Message}";
        }
        finally
        {
            Disconnected?.Invoke(reason);
        }
    }

    public async Task DisconnectAsync()
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();

        var ws = _ws;
        _ws = null;
        if (ws != null)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Left", CancellationToken.None);
            }
            catch { }
            ws.Dispose();
        }
        cts?.Dispose();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _ws?.Abort(); _ws?.Dispose(); } catch { }
        _ws = null;
        _cts?.Dispose();
    }
}
