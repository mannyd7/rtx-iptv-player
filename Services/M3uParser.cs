using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using RtxIptvPlayer.Models;

namespace RtxIptvPlayer.Services;

public static partial class M3uParser
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    [GeneratedRegex(@"([a-zA-Z0-9_-]+)\s*=\s*""([^""]*)""", RegexOptions.Compiled)]
    private static partial Regex AttrRegex();

    public static async Task<List<Channel>> LoadFromUrlAsync(string url, string? userAgent = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(userAgent) ? "VLC/3.0.21 LibVLC/3.0.21" : userAgent);

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var content = await resp.Content.ReadAsStringAsync(ct);
        return Parse(content, url);
    }

    public static async Task<List<Channel>> LoadFromFileAsync(string path, CancellationToken ct = default)
    {
        var content = await File.ReadAllTextAsync(path, ct);
        return Parse(content, path);
    }

    public static List<Channel> Parse(string content, string? sourceLocation = null)
    {
        var channels = new List<Channel>();
        if (string.IsNullOrWhiteSpace(content))
            return channels;

        string? pendingName = null;
        string? pendingGroup = null;
        string? pendingLogo = null;
        string? pendingTvgId = null;
        string? pendingUserAgent = null;
        string? pendingReferrer = null;

        using var reader = new StringReader(content);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) != null)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                pendingName = null;
                pendingGroup = null;
                pendingLogo = null;
                pendingTvgId = null;

                // Split attributes section from display title after the last unquoted comma
                int commaIdx = FindTitleComma(line);
                string meta = commaIdx >= 0 ? line[..commaIdx] : line;
                string title = commaIdx >= 0 ? line[(commaIdx + 1)..].Trim() : string.Empty;

                foreach (Match m in AttrRegex().Matches(meta))
                {
                    var key = m.Groups[1].Value.ToLowerInvariant();
                    var val = m.Groups[2].Value.Trim();
                    switch (key)
                    {
                        case "group-title":
                            if (!string.IsNullOrEmpty(val)) pendingGroup = val;
                            break;
                        case "tvg-logo":
                            if (!string.IsNullOrEmpty(val)) pendingLogo = val;
                            break;
                        case "tvg-id":
                            if (!string.IsNullOrEmpty(val)) pendingTvgId = val;
                            break;
                        case "tvg-name":
                            if (string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(val))
                                title = val;
                            break;
                    }
                }

                pendingName = string.IsNullOrWhiteSpace(title) ? "Untitled Stream" : title;
            }
            else if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase))
            {
                var grp = line[8..].Trim();
                if (!string.IsNullOrEmpty(grp))
                    pendingGroup = grp;
            }
            else if (line.StartsWith("#EXTVLCOPT:", StringComparison.OrdinalIgnoreCase))
            {
                var opt = line[11..].Trim();
                if (opt.StartsWith("http-user-agent=", StringComparison.OrdinalIgnoreCase))
                    pendingUserAgent = opt[16..].Trim();
                else if (opt.StartsWith("http-referrer=", StringComparison.OrdinalIgnoreCase))
                    pendingReferrer = opt[14..].Trim();
            }
            else if (line.StartsWith("#"))
            {
                // Ignore other comments / HLS directives
                continue;
            }
            else
            {
                var streamUrl = line;

                // Handle inline pipe options common in IPTV playlists: url|User-Agent=...&Referer=...
                int pipeIdx = streamUrl.IndexOf('|');
                if (pipeIdx > 0)
                {
                    var extra = streamUrl[(pipeIdx + 1)..];
                    streamUrl = streamUrl[..pipeIdx].Trim();
                    foreach (var pair in extra.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var eq = pair.IndexOf('=');
                        if (eq <= 0) continue;
                        var k = pair[..eq].Trim().ToLowerInvariant();
                        var v = Uri.UnescapeDataString(pair[(eq + 1)..].Trim());
                        if (k == "user-agent") pendingUserAgent = v;
                        else if (k is "referer" or "referrer") pendingReferrer = v;
                    }
                }

                // Resolve relative paths when loaded from a local file or URL
                if (!Uri.TryCreate(streamUrl, UriKind.Absolute, out _) && !string.IsNullOrEmpty(sourceLocation))
                {
                    if (Uri.TryCreate(sourceLocation, UriKind.Absolute, out var baseUri) &&
                        (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
                    {
                        if (Uri.TryCreate(baseUri, streamUrl, out var resolved))
                            streamUrl = resolved.AbsoluteUri;
                    }
                    else
                    {
                        var dir = Path.GetDirectoryName(sourceLocation);
                        if (!string.IsNullOrEmpty(dir))
                            streamUrl = Path.GetFullPath(Path.Combine(dir, streamUrl));
                    }
                }

                channels.Add(new Channel
                {
                    Name = pendingName ?? InferNameFromUrl(streamUrl),
                    Url = streamUrl,
                    Group = string.IsNullOrWhiteSpace(pendingGroup) ? "Uncategorized" : pendingGroup,
                    LogoUrl = pendingLogo,
                    TvgId = pendingTvgId,
                    UserAgent = pendingUserAgent,
                    Referrer = pendingReferrer
                });

                pendingName = null;
                pendingGroup = null;
                pendingLogo = null;
                pendingTvgId = null;
                pendingUserAgent = null;
                pendingReferrer = null;
            }
        }

        return channels;
    }

    private static int FindTitleComma(string line)
    {
        bool inQuotes = false;
        int lastComma = -1;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"') inQuotes = !inQuotes;
            else if (c == ',' && !inQuotes) lastComma = i;
        }
        return lastComma;
    }

    private static string InferNameFromUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var seg = uri.Segments.LastOrDefault()?.Trim('/');
            if (!string.IsNullOrEmpty(seg))
                return Uri.UnescapeDataString(seg);
            return uri.Host;
        }
        return Path.GetFileNameWithoutExtension(url);
    }
}
