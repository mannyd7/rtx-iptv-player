using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RtxIptvPlayer.Models;

namespace RtxIptvPlayer.Services;

public sealed class JellyfinService
{
    private const string ClientName = "RTX IPTV Player";
    private const string ClientVersion = "1.0.0";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("RtxIptvPlayer.Jellyfin.Token.v1");

    private readonly JellyfinConfig _config;
    private string? _cachedToken;

    public JellyfinConfig Config => _config;
    public bool IsSignedIn => !string.IsNullOrWhiteSpace(GetAccessToken()) && !string.IsNullOrWhiteSpace(_config.UserId);

    public JellyfinService(JellyfinConfig config)
    {
        _config = config;
        if (string.IsNullOrWhiteSpace(_config.DeviceId))
            _config.DeviceId = Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// Normalizes a pasted Jellyfin URL (e.g. "https://jellyfin.example.com/web/#/home")
    /// down to the clean API root ("https://jellyfin.example.com").
    /// </summary>
    public static string NormalizeServerUrl(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return string.Empty;

        var s = rawUrl.Trim();
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            s = "https://" + s;
        }

        int hashIdx = s.IndexOf('#');
        if (hashIdx >= 0)
            s = s[..hashIdx];

        int qIdx = s.IndexOf('?');
        if (qIdx >= 0)
            s = s[..qIdx];

        s = s.TrimEnd('/');

        // Strip trailing /web or /web/index.html if user pasted from browser
        if (s.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase))
            s = s[..^"/web/index.html".Length];
        else if (s.EndsWith("/web", StringComparison.OrdinalIgnoreCase))
            s = s[..^"/web".Length];

        return s.TrimEnd('/');
    }

    public string? GetAccessToken()
    {
        if (!string.IsNullOrWhiteSpace(_cachedToken))
            return _cachedToken;

        if (string.IsNullOrWhiteSpace(_config.EncryptedAccessToken))
            return null;

        try
        {
            var cipher = Convert.FromBase64String(_config.EncryptedAccessToken);
            var plain = ProtectedData.Unprotect(cipher, DpapiEntropy, DataProtectionScope.CurrentUser);
            _cachedToken = Encoding.UTF8.GetString(plain);
            return _cachedToken;
        }
        catch
        {
            return null;
        }
    }

    private void SaveAccessToken(string token)
    {
        _cachedToken = token;
        var plain = Encoding.UTF8.GetBytes(token);
        var cipher = ProtectedData.Protect(plain, DpapiEntropy, DataProtectionScope.CurrentUser);
        _config.EncryptedAccessToken = Convert.ToBase64String(cipher);
    }

    public void SignOut()
    {
        _cachedToken = null;
        _config.EncryptedAccessToken = string.Empty;
        _config.UserId = string.Empty;
        _config.Username = string.Empty;
    }

    private string BuildAuthHeader(string? tokenOverride = null)
    {
        var device = Environment.MachineName.Replace("\"", "");
        var sb = new StringBuilder();
        sb.Append($"MediaBrowser Client=\"{ClientName}\", Device=\"{device}\", DeviceId=\"{_config.DeviceId}\", Version=\"{ClientVersion}\"");
        var tok = tokenOverride ?? GetAccessToken();
        if (!string.IsNullOrWhiteSpace(tok))
            sb.Append($", Token=\"{tok}\"");
        return sb.ToString();
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string baseUrl, string relativePath, string? tokenOverride = null)
    {
        var url = $"{baseUrl.TrimEnd('/')}/{relativePath.TrimStart('/')}";
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("Authorization", BuildAuthHeader(tokenOverride));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    // ==================== SERVER PROBE & AUTHENTICATION ====================

    public async Task<JellyfinServerPublicInfo> GetPublicSystemInfoAsync(string rawServerUrl, CancellationToken ct = default)
    {
        var baseUrl = NormalizeServerUrl(rawServerUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new ArgumentException("Server address is required.");

        using var req = CreateRequest(HttpMethod.Get, baseUrl, "System/Info/Public", tokenOverride: "");
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        string serverName = GetStr(root, "ServerName") ?? "Jellyfin Server";
        string version = GetStr(root, "Version") ?? "Unknown";
        string id = GetStr(root, "Id") ?? string.Empty;

        bool qcEnabled = false;
        try
        {
            using var qcReq = CreateRequest(HttpMethod.Get, baseUrl, "QuickConnect/Enabled", tokenOverride: "");
            using var qcResp = await Http.SendAsync(qcReq, ct);
            if (qcResp.IsSuccessStatusCode)
            {
                var txt = (await qcResp.Content.ReadAsStringAsync(ct)).Trim();
                qcEnabled = string.Equals(txt, "true", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }

        return new JellyfinServerPublicInfo(baseUrl, serverName, version, id, qcEnabled);
    }

    public async Task AuthenticateByNameAsync(string rawServerUrl, string username, string password, CancellationToken ct = default)
    {
        var info = await GetPublicSystemInfoAsync(rawServerUrl, ct);

        using var req = CreateRequest(HttpMethod.Post, info.BaseUrl, "Users/AuthenticateByName", tokenOverride: "");
        var payload = JsonSerializer.Serialize(new { Username = username, Pw = password });
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Sign-in failed ({(int)resp.StatusCode}): {(string.IsNullOrWhiteSpace(body) ? resp.ReasonPhrase : body)}");
        }

        ApplyAuthResponse(info, await resp.Content.ReadAsStringAsync(ct));
    }

    public async Task<JellyfinQuickConnectState> InitiateQuickConnectAsync(string rawServerUrl, CancellationToken ct = default)
    {
        var baseUrl = NormalizeServerUrl(rawServerUrl);
        using var req = CreateRequest(HttpMethod.Post, baseUrl, "QuickConnect/Initiate", tokenOverride: "");
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        return new JellyfinQuickConnectState(
            Code: GetStr(root, "Code") ?? string.Empty,
            Secret: GetStr(root, "Secret") ?? string.Empty,
            Authenticated: GetBool(root, "Authenticated"));
    }

    public async Task<bool> PollQuickConnectAsync(string rawServerUrl, string secret, CancellationToken ct = default)
    {
        var baseUrl = NormalizeServerUrl(rawServerUrl);
        using var req = CreateRequest(HttpMethod.Get, baseUrl, $"QuickConnect/Connect?secret={Uri.EscapeDataString(secret)}", tokenOverride: "");
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return false;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return GetBool(doc.RootElement, "Authenticated");
    }

    public async Task AuthenticateWithQuickConnectAsync(string rawServerUrl, string secret, CancellationToken ct = default)
    {
        var info = await GetPublicSystemInfoAsync(rawServerUrl, ct);

        using var req = CreateRequest(HttpMethod.Post, info.BaseUrl, "Users/AuthenticateWithQuickConnect", tokenOverride: "");
        var payload = JsonSerializer.Serialize(new { Secret = secret });
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        ApplyAuthResponse(info, await resp.Content.ReadAsStringAsync(ct));
    }

    private void ApplyAuthResponse(JellyfinServerPublicInfo info, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var token = GetStr(root, "AccessToken");
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("Jellyfin did not return an AccessToken.");

        string userId = string.Empty;
        string userName = string.Empty;
        if (root.TryGetProperty("User", out var userEl))
        {
            userId = GetStr(userEl, "Id") ?? string.Empty;
            userName = GetStr(userEl, "Name") ?? string.Empty;
        }

        _config.ServerUrl = info.BaseUrl;
        _config.ServerName = info.ServerName;
        _config.ServerId = info.ServerId;
        _config.UserId = userId;
        _config.Username = userName;
        SaveAccessToken(token);
    }

    // ==================== LIBRARIES & BROWSING ====================

    public async Task<List<JellyfinLibrary>> GetViewsAsync(CancellationToken ct = default)
    {
        EnsureSignedIn();
        var views = new List<JellyfinLibrary>
        {
            new() { Id = "__resume__", Name = "▶ Continue Watching", IsSpecialView = true },
            new() { Id = "__nextup__", Name = "⏭ Next Up", IsSpecialView = true },
            new() { Id = "__latest__", Name = "✨ Recently Added", IsSpecialView = true }
        };

        using var req = CreateRequest(HttpMethod.Get, _config.ServerUrl, $"Users/{_config.UserId}/Views");
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.TryGetProperty("Items", out var items))
        {
            foreach (var el in items.EnumerateArray())
            {
                var id = GetStr(el, "Id");
                var name = GetStr(el, "Name");
                var colType = GetStr(el, "CollectionType") ?? string.Empty;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;

                // Skip music/books/photos libraries that aren't video-focused unless user wants homevideos/tv/movies/livetv
                if (colType is "music" or "books" or "photos") continue;

                string icon = colType switch
                {
                    "movies" => "🎬 ",
                    "tvshows" => "📺 ",
                    "livetv" => "📡 ",
                    "musicvideos" => "🎵 ",
                    _ => "📁 "
                };

                views.Add(new JellyfinLibrary
                {
                    Id = id,
                    Name = icon + name,
                    CollectionType = colType
                });
            }
        }

        return views;
    }

    public async Task<List<JellyfinItem>> GetResumeItemsAsync(CancellationToken ct = default)
    {
        EnsureSignedIn();
        var path = $"Users/{_config.UserId}/Items/Resume?Limit=30&MediaTypes=Video&Fields=MediaSources,UserData,PrimaryImageAspectRatio";
        return await FetchItemsArrayAsync(path, isWrappedObject: true, ct);
    }

    public async Task<List<JellyfinItem>> GetNextUpAsync(CancellationToken ct = default)
    {
        EnsureSignedIn();
        var path = $"Shows/NextUp?UserId={_config.UserId}&Limit=30&Fields=MediaSources,UserData";
        return await FetchItemsArrayAsync(path, isWrappedObject: true, ct);
    }

    public async Task<List<JellyfinItem>> GetLatestItemsAsync(CancellationToken ct = default)
    {
        EnsureSignedIn();
        var path = $"Users/{_config.UserId}/Items/Latest?Limit=30&IncludeItemTypes=Movie,Episode,Series,Video&Fields=MediaSources,UserData";
        return await FetchItemsArrayAsync(path, isWrappedObject: false, ct);
    }

    public async Task<List<JellyfinItem>> GetLibraryItemsAsync(string parentId, string collectionType, CancellationToken ct = default)
    {
        EnsureSignedIn();
        if (collectionType == "livetv")
        {
            var tvPath = $"LiveTv/Channels?UserId={_config.UserId}&Fields=MediaSources";
            return await FetchItemsArrayAsync(tvPath, isWrappedObject: true, ct);
        }

        var path = $"Users/{_config.UserId}/Items?ParentId={Uri.EscapeDataString(parentId)}&SortBy=SortName&SortOrder=Ascending&Fields=MediaSources,UserData&Limit=250";
        return await FetchItemsArrayAsync(path, isWrappedObject: true, ct);
    }

    public async Task<List<JellyfinItem>> GetSeasonsAsync(string seriesId, CancellationToken ct = default)
    {
        EnsureSignedIn();
        var path = $"Shows/{Uri.EscapeDataString(seriesId)}/Seasons?UserId={_config.UserId}&Fields=UserData";
        return await FetchItemsArrayAsync(path, isWrappedObject: true, ct);
    }

    public async Task<List<JellyfinItem>> GetEpisodesAsync(string seriesId, string seasonId, CancellationToken ct = default)
    {
        EnsureSignedIn();
        var path = $"Shows/{Uri.EscapeDataString(seriesId)}/Episodes?SeasonId={Uri.EscapeDataString(seasonId)}&UserId={_config.UserId}&Fields=MediaSources,UserData";
        return await FetchItemsArrayAsync(path, isWrappedObject: true, ct);
    }

    public async Task<List<JellyfinItem>> SearchItemsAsync(string query, CancellationToken ct = default)
    {
        EnsureSignedIn();
        var path = $"Users/{_config.UserId}/Items?SearchTerm={Uri.EscapeDataString(query)}&Recursive=true&IncludeItemTypes=Movie,Series,Episode,Video&Fields=MediaSources,UserData&Limit=60";
        return await FetchItemsArrayAsync(path, isWrappedObject: true, ct);
    }

    private async Task<List<JellyfinItem>> FetchItemsArrayAsync(string relativePath, bool isWrappedObject, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, _config.ServerUrl, relativePath);
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        JsonElement arrayEl = isWrappedObject
            ? (doc.RootElement.TryGetProperty("Items", out var inner) ? inner : default)
            : doc.RootElement;

        var list = new List<JellyfinItem>();
        if (arrayEl.ValueKind != JsonValueKind.Array)
            return list;

        var token = GetAccessToken() ?? string.Empty;
        foreach (var el in arrayEl.EnumerateArray())
        {
            var item = ParseItem(el, token);
            if (item != null)
                list.Add(item);
        }
        return list;
    }

    private JellyfinItem? ParseItem(JsonElement el, string token)
    {
        var id = GetStr(el, "Id");
        var name = GetStr(el, "Name");
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) return null;

        var type = GetStr(el, "Type") ?? string.Empty;
        long posTicks = 0;
        bool played = false;
        if (el.TryGetProperty("UserData", out var ud))
        {
            posTicks = GetLong(ud, "PlaybackPositionTicks");
            played = GetBool(ud, "Played");
        }

        string? mediaSourceId = null;
        string? resTag = null;
        if (el.TryGetProperty("MediaSources", out var sources) && sources.ValueKind == JsonValueKind.Array && sources.GetArrayLength() > 0)
        {
            var src0 = sources[0];
            mediaSourceId = GetStr(src0, "Id");
            if (src0.TryGetProperty("MediaStreams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in streams.EnumerateArray())
                {
                    if (string.Equals(GetStr(st, "Type"), "Video", StringComparison.OrdinalIgnoreCase))
                    {
                        int h = GetInt(st, "Height");
                        if (h >= 2000) resTag = "4K";
                        else if (h >= 1350) resTag = "1440p";
                        else if (h >= 900) resTag = "1080p";
                        else if (h >= 650) resTag = "720p";
                        else if (h > 0) resTag = $"{h}p";
                        break;
                    }
                }
            }
        }

        // Choose Primary image (or Series Primary for episodes without their own thumb)
        string? posterUrl = null;
        if (el.TryGetProperty("ImageTags", out var imgTags) && imgTags.TryGetProperty("Primary", out var primaryTag))
        {
            var tag = primaryTag.GetString();
            posterUrl = $"{_config.ServerUrl}/Items/{id}/Images/Primary?maxWidth=140&quality=85&tag={Uri.EscapeDataString(tag ?? "")}&api_key={Uri.EscapeDataString(token)}";
        }
        else if (GetStr(el, "SeriesId") is { Length: > 0 } seriesId)
        {
            posterUrl = $"{_config.ServerUrl}/Items/{seriesId}/Images/Primary?maxWidth=140&quality=85&api_key={Uri.EscapeDataString(token)}";
        }

        return new JellyfinItem
        {
            Id = id,
            Name = name,
            SeriesId = GetStr(el, "SeriesId"),
            SeriesName = GetStr(el, "SeriesName"),
            SeasonId = GetStr(el, "SeasonId"),
            Type = type,
            ProductionYear = el.TryGetProperty("ProductionYear", out var yr) && yr.ValueKind == JsonValueKind.Number ? yr.GetInt32() : null,
            IndexNumber = el.TryGetProperty("IndexNumber", out var idx) && idx.ValueKind == JsonValueKind.Number ? idx.GetInt32() : null,
            ParentIndexNumber = el.TryGetProperty("ParentIndexNumber", out var pidx) && pidx.ValueKind == JsonValueKind.Number ? pidx.GetInt32() : null,
            RunTimeTicks = GetLong(el, "RunTimeTicks"),
            PlaybackPositionTicks = posTicks,
            Played = played,
            PosterUrl = posterUrl,
            MediaSourceId = mediaSourceId,
            ResolutionTag = resTag
        };
    }

    // ==================== DIRECT PLAY & PROGRESS SYNC ====================

    public async Task<JellyfinPlaybackSession> GetPlaybackSessionAsync(JellyfinItem item, CancellationToken ct = default)
    {
        EnsureSignedIn();
        var token = GetAccessToken()!;

        string mediaSourceId = item.MediaSourceId ?? item.Id;
        string playSessionId = Guid.NewGuid().ToString("N");
        var externalSubs = new List<JellyfinSubtitleTrack>();
        string? liveTranscodePath = null;

        try
        {
            using var req = CreateRequest(HttpMethod.Post, _config.ServerUrl, $"Items/{Uri.EscapeDataString(item.Id)}/PlaybackInfo?UserId={_config.UserId}");
            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var root = doc.RootElement;
                playSessionId = GetStr(root, "PlaySessionId") ?? playSessionId;

                if (root.TryGetProperty("MediaSources", out var sources) && sources.ValueKind == JsonValueKind.Array && sources.GetArrayLength() > 0)
                {
                    var src0 = sources[0];
                    mediaSourceId = GetStr(src0, "Id") ?? mediaSourceId;
                    liveTranscodePath = GetStr(src0, "TranscodingUrl");

                    if (src0.TryGetProperty("MediaStreams", out var streams) && streams.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var st in streams.EnumerateArray())
                        {
                            if (!string.Equals(GetStr(st, "Type"), "Subtitle", StringComparison.OrdinalIgnoreCase)) continue;
                            if (!GetBool(st, "IsExternal")) continue;

                            int subIdx = GetInt(st, "Index");
                            string codec = (GetStr(st, "Codec") ?? "srt").ToLowerInvariant();
                            string ext = codec switch
                            {
                                "subrip" => "srt",
                                "webvtt" => "vtt",
                                "ssa" => "ass",
                                _ => codec
                            };
                            string title = GetStr(st, "DisplayTitle") ?? GetStr(st, "Language") ?? $"Sub #{subIdx}";
                            string subUrl = $"{_config.ServerUrl}/Videos/{item.Id}/{mediaSourceId}/Subtitles/{subIdx}/Stream.{ext}?api_key={Uri.EscapeDataString(token)}";
                            externalSubs.Add(new JellyfinSubtitleTrack(subIdx, title, ext, subUrl));
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall back cleanly to direct stream URL using item.Id
        }

        string directUrl;
        if (item.Type == "TvChannel" && !string.IsNullOrWhiteSpace(liveTranscodePath))
        {
            directUrl = liveTranscodePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? liveTranscodePath
                : $"{_config.ServerUrl}/{liveTranscodePath.TrimStart('/')}";
        }
        else if (item.Type == "TvChannel")
        {
            directUrl = $"{_config.ServerUrl}/Videos/{item.Id}/master.m3u8?mediaSourceId={Uri.EscapeDataString(mediaSourceId)}&api_key={Uri.EscapeDataString(token)}";
        }
        else
        {
            directUrl = $"{_config.ServerUrl}/Videos/{item.Id}/stream?static=true&mediaSourceId={Uri.EscapeDataString(mediaSourceId)}&api_key={Uri.EscapeDataString(token)}";
        }

        // Only resume if between 5 seconds and 95% watched
        double resumeSec = item.HasProgress ? TimeSpan.FromTicks(item.PlaybackPositionTicks).TotalSeconds : 0.0;
        if (resumeSec < 5.0) resumeSec = 0.0;

        string titleDisplay = item.Type == "Episode" && !string.IsNullOrWhiteSpace(item.SeriesName)
            ? $"🎬 {item.DisplayTitle} — {item.Name}"
            : $"🎬 {item.DisplayTitle}";

        return new JellyfinPlaybackSession(
            Item: item,
            MediaSourceId: mediaSourceId,
            PlaySessionId: playSessionId,
            DirectPlayUrl: directUrl,
            ExternalSubtitles: externalSubs,
            ResumeSeconds: resumeSec,
            DisplayTitle: titleDisplay);
    }

    public async Task ReportPlaybackStartAsync(JellyfinPlaybackSession session, double positionSeconds)
    {
        if (!_config.SyncWatchProgress || !IsSignedIn) return;
        await PostSessionReportAsync("Sessions/Playing", new
        {
            ItemId = session.Item.Id,
            MediaSourceId = session.MediaSourceId,
            PlaySessionId = session.PlaySessionId,
            CanSeek = true,
            IsPaused = false,
            PlayMethod = "DirectPlay",
            PositionTicks = ToTicks(positionSeconds)
        });
    }

    public async Task ReportPlaybackProgressAsync(JellyfinPlaybackSession session, double positionSeconds, bool isPaused)
    {
        if (!_config.SyncWatchProgress || !IsSignedIn) return;
        await PostSessionReportAsync("Sessions/Playing/Progress", new
        {
            ItemId = session.Item.Id,
            MediaSourceId = session.MediaSourceId,
            PlaySessionId = session.PlaySessionId,
            CanSeek = true,
            IsPaused = isPaused,
            PlayMethod = "DirectPlay",
            PositionTicks = ToTicks(positionSeconds)
        });
    }

    public async Task ReportPlaybackStoppedAsync(JellyfinPlaybackSession session, double positionSeconds)
    {
        if (!_config.SyncWatchProgress || !IsSignedIn) return;
        await PostSessionReportAsync("Sessions/Playing/Stopped", new
        {
            ItemId = session.Item.Id,
            MediaSourceId = session.MediaSourceId,
            PlaySessionId = session.PlaySessionId,
            PositionTicks = ToTicks(positionSeconds)
        });
    }

    private async Task PostSessionReportAsync(string endpoint, object body)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, _config.ServerUrl, endpoint);
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req);
        }
        catch
        {
            // Never disrupt playback if progress sync transiently fails
        }
    }

    private void EnsureSignedIn()
    {
        if (!IsSignedIn)
            throw new InvalidOperationException("Not signed in to a Jellyfin server.");
    }

    private static long ToTicks(double seconds) =>
        seconds <= 0 || double.IsNaN(seconds) ? 0 : (long)(seconds * 10_000_000.0);

    private static string? GetStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool GetBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && (p.ValueKind == JsonValueKind.True || (p.ValueKind == JsonValueKind.String && bool.TryParse(p.GetString(), out var b) && b));

    private static int GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;

    private static long GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt64() : 0;
}
