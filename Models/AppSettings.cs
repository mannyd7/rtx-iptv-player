namespace RtxIptvPlayer.Models;

public enum VsrActivationMode
{
    AutoBelowDisplay,
    AutoBelow4K,
    AlwaysOn,
    Off
}

public enum DeinterlaceMode
{
    AutoInterlacedOnly,
    ForceOn,
    Off
}

public enum FrameRateMode
{
    Native,
    SmoothMotion,
    AiRife60fps
}

public enum ShaderUpscaleMode
{
    FsrcnnxFastCas,
    FsrcnnxHqCas,
    ArtCnn,
    CasOnly,
    Off
}

public sealed class AppSettings
{
    public VsrActivationMode VsrMode { get; set; } = VsrActivationMode.AutoBelowDisplay;
    public double VsrScale { get; set; } = 2.0; // 0 = Auto match display height, else fixed multiplier (e.g. 2.0)
    public bool RtxHdrEnabled { get; set; } = false;
    public DeinterlaceMode Deinterlace { get; set; } = DeinterlaceMode.AutoInterlacedOnly;
    public FrameRateMode FrameRate { get; set; } = FrameRateMode.Native;
    public ShaderUpscaleMode ShaderUpscaler { get; set; } = ShaderUpscaleMode.FsrcnnxFastCas;
    public double Volume { get; set; } = 100.0;
    public bool Muted { get; set; } = false;
    public string DefaultUserAgent { get; set; } = "VLC/3.0.21 LibVLC/3.0.21";
    public List<PlaylistSource> SavedPlaylists { get; set; } = new();
    public List<string> RecentUrls { get; set; } = new();
    public HashSet<string> FavoriteUrls { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? LastPlaylistLocation { get; set; }
    public string ActiveSidebarTab { get; set; } = "IPTV";
    public JellyfinConfig Jellyfin { get; set; } = new();
    public WatchPartySettings WatchParty { get; set; } = new();
    public string GitHubUpdateRepo { get; set; } = string.Empty; // e.g. "owner/rtx-iptv-player"
    public bool AutoCheckUpdates { get; set; } = true;
}
