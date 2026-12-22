using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RtxIptvPlayer.Models;

public sealed class JellyfinConfig
{
    public string ServerUrl { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string EncryptedAccessToken { get; set; } = string.Empty;
    public bool SyncWatchProgress { get; set; } = true;
    public bool AutoPlayNextEpisode { get; set; } = true;

    public bool HasSavedSession =>
        !string.IsNullOrWhiteSpace(ServerUrl) &&
        !string.IsNullOrWhiteSpace(UserId) &&
        !string.IsNullOrWhiteSpace(EncryptedAccessToken);
}

public sealed record JellyfinServerPublicInfo(
    string BaseUrl,
    string ServerName,
    string Version,
    string ServerId,
    bool QuickConnectEnabled);

public sealed record JellyfinQuickConnectState(
    string Code,
    string Secret,
    bool Authenticated);

public sealed class JellyfinLibrary
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string CollectionType { get; set; } = string.Empty;
    public bool IsSpecialView { get; set; }

    public override string ToString() => Name;
}

public sealed class JellyfinItem : INotifyPropertyChanged
{
    private bool _isPlaying;

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? SeriesId { get; set; }
    public string? SeriesName { get; set; }
    public string? SeasonId { get; set; }
    public string Type { get; set; } = string.Empty; // Movie, Series, Season, Episode, TvChannel, Video
    public int? ProductionYear { get; set; }
    public int? IndexNumber { get; set; }
    public int? ParentIndexNumber { get; set; }
    public long RunTimeTicks { get; set; }
    public long PlaybackPositionTicks { get; set; }
    public bool Played { get; set; }
    public string? PosterUrl { get; set; }
    public string? MediaSourceId { get; set; }
    public string? ResolutionTag { get; set; }

    public bool IsPlayable => Type is "Movie" or "Episode" or "Video" or "TvChannel" or "MusicVideo";
    public bool IsContainer => Type is "Series" or "Season" or "Folder" or "BoxSet";

    public string DisplayTitle
    {
        get
        {
            if (Type == "Episode" && ParentIndexNumber.HasValue && IndexNumber.HasValue)
            {
                var epCode = $"S{ParentIndexNumber.Value:00}E{IndexNumber.Value:00}";
                return string.IsNullOrWhiteSpace(SeriesName)
                    ? $"{epCode} • {Name}"
                    : $"{SeriesName} — {epCode}";
            }
            return Name;
        }
    }

    public string SubtitleText
    {
        get
        {
            var parts = new List<string>();
            if (Type == "Episode" && !string.IsNullOrWhiteSpace(SeriesName) && !string.IsNullOrWhiteSpace(Name))
                parts.Add(Name);
            else if (Type == "Series")
                parts.Add("TV Series");
            else if (Type == "Season")
                parts.Add("Season");

            if (ProductionYear.HasValue && Type is "Movie" or "Series")
                parts.Add(ProductionYear.Value.ToString());

            if (RunTimeTicks > 0)
            {
                int mins = (int)Math.Round(TimeSpan.FromTicks(RunTimeTicks).TotalMinutes);
                if (mins > 0) parts.Add($"{mins}m");
            }

            if (!string.IsNullOrWhiteSpace(ResolutionTag))
                parts.Add(ResolutionTag);

            if (Played)
                parts.Add("✓ Watched");

            return string.Join("  •  ", parts);
        }
    }

    public double ProgressPercent
    {
        get
        {
            if (RunTimeTicks <= 0 || PlaybackPositionTicks <= 0) return 0;
            return Math.Clamp((double)PlaybackPositionTicks / RunTimeTicks * 100.0, 0, 100);
        }
    }

    public bool HasProgress => ProgressPercent > 1.0 && ProgressPercent < 96.0;

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying != value)
            {
                _isPlaying = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record JellyfinSubtitleTrack(
    int Index,
    string DisplayTitle,
    string Codec,
    string Url);

public sealed record JellyfinPlaybackSession(
    JellyfinItem Item,
    string MediaSourceId,
    string PlaySessionId,
    string DirectPlayUrl,
    IReadOnlyList<JellyfinSubtitleTrack> ExternalSubtitles,
    double ResumeSeconds,
    string DisplayTitle);
