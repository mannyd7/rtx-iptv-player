using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RtxIptvPlayer.Models;

public sealed class Channel : INotifyPropertyChanged
{
    private bool _isFavorite;
    private bool _isPlaying;

    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Group { get; set; } = "Uncategorized";
    public string? LogoUrl { get; set; }
    public string? TvgId { get; set; }
    public string? UserAgent { get; set; }
    public string? Referrer { get; set; }

    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite != value)
            {
                _isFavorite = value;
                OnPropertyChanged();
            }
        }
    }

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

public sealed class PlaylistSource
{
    public string Name { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public bool IsUrl { get; set; }
    public DateTime LastLoadedUtc { get; set; } = DateTime.UtcNow;

    public override string ToString() => Name;
}
