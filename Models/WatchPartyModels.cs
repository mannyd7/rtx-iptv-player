using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RtxIptvPlayer.Models;

public sealed class WatchPartySettings
{
    public string Nickname { get; set; } = Environment.UserName;
    public bool AllowAnyoneControl { get; set; } = false; // Host-only by default
    public bool AllowGuestJellyfinProxy { get; set; } = true;
    public bool ShowFullscreenChatToasts { get; set; } = true;
    public bool PauseWhenMemberBuffers { get; set; } = false;
    public string CustomPublicUrl { get; set; } = string.Empty;
    public string RoomPassword { get; set; } = string.Empty; // Host-provided password for Web/iPhone & guest access
}

public sealed class WatchPartyMedia
{
    public string Kind { get; set; } = "url"; // "url", "youtube", "jellyfin", "local"
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty; // Direct URL, YouTube URL, or host-streamed /media or /proxy relative path
    public string? FallbackProxyPath { get; set; } // Relative path on host server for guests without Jellyfin login or mobile YouTube relay
    public string? FallbackAudioProxyPath { get; set; } // Relative path on host server for separate YouTube audio stream relay
    public string? WebHlsPath { get; set; } // Relative Apple-Safari-compatible HLS endpoint (/web-hls/{room}/{token}/index.m3u8)
    public string? JellyfinServerUrl { get; set; }
    public string? JellyfinItemId { get; set; }
    public List<string> SubtitlePaths { get; set; } = new();
    public string MediaKey { get; set; } = string.Empty; // Unique token per media load so clients detect changes cleanly
}

public sealed class PartyMemberInfo : INotifyPropertyChanged
{
    private string _status = "Synced";
    private double _driftSeconds;

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsHost { get; set; }
    public string AccentHex { get; set; } = "#76B900";

    public string Status
    {
        get => _status;
        set { if (_status != value) { _status = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayBadge)); } }
    }

    public double DriftSeconds
    {
        get => _driftSeconds;
        set { if (Math.Abs(_driftSeconds - value) > 0.05) { _driftSeconds = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayBadge)); } }
    }

    public string DisplayName => IsHost ? $"{Name} 👑" : Name;

    public string DisplayBadge
    {
        get
        {
            if (Status == "Buffering") return "🟡 Buffering";
            if (Status == "Paused") return "⏸ Paused";
            if (IsHost) return "🟢 Host";
            return Math.Abs(DriftSeconds) >= 0.3 ? $"🟢 {DriftSeconds:+0.0;-0.0}s" : "🟢 Synced";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed class ChatMessageItem
{
    public string Timestamp { get; set; } = DateTime.Now.ToString("HH:mm");
    public string Sender { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string AccentHex { get; set; } = "#9AA4B2";
    public bool IsSystem { get; set; }
}

public sealed class PartyWireMessage
{
    public string Type { get; set; } = string.Empty; // hello, welcome, sync, control, chat, ping, pong, status, members, system, error
    public long Seq { get; set; }
    public long ServerTimeMs { get; set; }
    public long ClientTimeMs { get; set; }
    public string? MemberId { get; set; }
    public string? Sender { get; set; }
    public string? AccentHex { get; set; }
    public string? Text { get; set; }
    public string? Action { get; set; } // play, pause, seek
    public bool IsPaused { get; set; }
    public double PositionSec { get; set; }
    public string? Status { get; set; }
    public double DriftSeconds { get; set; }
    public bool AllowAnyoneControl { get; set; }
    public string? RoomCode { get; set; }
    public WatchPartyMedia? Media { get; set; }
    public List<PartyMemberInfo>? Members { get; set; }
}
