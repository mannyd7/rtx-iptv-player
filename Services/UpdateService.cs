using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace RtxIptvPlayer.Services;

public sealed record AppUpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    string TagName,
    string ReleaseNotes,
    string ReleasePageUrl,
    string? AssetDownloadUrl,
    string? AssetFileName,
    long AssetSizeBytes,
    bool IsUpdateAvailable);

/// <summary>
/// Serverless OTA updater backed by public GitHub Releases:
/// Queries GET https://api.github.com/repos/{owner}/{repo}/releases/latest
/// and downloads/applies the Windows zip package cleanly in place while keeping %AppData% settings intact.
/// </summary>
public static class UpdateService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    static UpdateService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("RtxIptvPlayer-Updater/1.0");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static string CurrentVersion
    {
        get
        {
            var asm = Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
            var ver = asm.GetName().Version;
            return ver != null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "1.0.0";
        }
    }

    public static string CompiledDefaultRepo
    {
        get
        {
            var attrs = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>();
            var val = attrs.FirstOrDefault(a => string.Equals(a.Key, "DefaultGitHubRepo", StringComparison.OrdinalIgnoreCase))?.Value;
            return NormalizeRepoSlug(val);
        }
    }

    public static string ResolveEffectiveRepo(string? userConfiguredRepo)
    {
        var user = NormalizeRepoSlug(userConfiguredRepo);
        return string.IsNullOrWhiteSpace(user) ? CompiledDefaultRepo : user;
    }

    public static string NormalizeRepoSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var s = raw.Trim();
        if (s.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            s = s["https://github.com/".Length..];
        else if (s.StartsWith("http://github.com/", StringComparison.OrdinalIgnoreCase))
            s = s["http://github.com/".Length..];
        else if (s.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase))
            s = s["github.com/".Length..];

        s = s.Trim('/').Replace(".git", "", StringComparison.OrdinalIgnoreCase);
        var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : string.Empty;
    }

    public static int CompareVersions(string latest, string current)
    {
        static int[] Parse(string v)
        {
            var clean = v.Trim().TrimStart('v', 'V');
            int dash = clean.IndexOfAny(new[] { '-', '+' });
            if (dash >= 0) clean = clean[..dash];
            return clean.Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => int.TryParse(p, out var n) ? n : 0)
                .ToArray();
        }

        var a = Parse(latest);
        var b = Parse(current);
        int len = Math.Max(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            int va = i < a.Length ? a[i] : 0;
            int vb = i < b.Length ? b[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }
        return 0;
    }

    public static async Task<AppUpdateInfo> CheckForUpdateAsync(string repoSlug, CancellationToken ct = default)
    {
        string normalized = NormalizeRepoSlug(repoSlug);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new InvalidOperationException("No GitHub repository configured (expected format: owner/repo).");

        string url = $"https://api.github.com/repos/{normalized}/releases/latest";
        using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException($"No public releases found at github.com/{normalized}.");
        resp.EnsureSuccessStatusCode();

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
        string latestVer = tagName.TrimStart('v', 'V');
        string notes = root.TryGetProperty("body", out var b) ? (b.GetString() ?? "") : "";
        string htmlUrl = root.TryGetProperty("html_url", out var h) ? (h.GetString() ?? $"https://github.com/{normalized}/releases") : "";

        string? downloadUrl = null;
        string? assetName = null;
        long assetSize = 0;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            // Prefer Friends-win-x64.zip, fallback to any win-x64.zip or .zip
            JsonElement? best = null;
            int bestScore = -1;
            foreach (var asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;

                int score = 1;
                if (name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)) score = 2;
                if (name.Contains("Friends-win-x64", StringComparison.OrdinalIgnoreCase)) score = 3;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = asset;
                }
            }

            if (best.HasValue)
            {
                assetName = best.Value.TryGetProperty("name", out var n) ? n.GetString() : null;
                downloadUrl = best.Value.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                assetSize = best.Value.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0;
            }
        }

        string current = CurrentVersion;
        bool isNewer = !string.IsNullOrWhiteSpace(latestVer) && CompareVersions(latestVer, current) > 0;

        return new AppUpdateInfo(
            CurrentVersion: current,
            LatestVersion: string.IsNullOrWhiteSpace(latestVer) ? current : latestVer,
            TagName: tagName,
            ReleaseNotes: notes,
            ReleasePageUrl: htmlUrl,
            AssetDownloadUrl: downloadUrl,
            AssetFileName: assetName,
            AssetSizeBytes: assetSize,
            IsUpdateAvailable: isNewer);
    }

    public static async Task DownloadAndStageWindowsUpdateAsync(
        AppUpdateInfo info,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.AssetDownloadUrl))
            throw new InvalidOperationException("This release does not contain a Windows .zip asset.");

        string tempRoot = Path.Combine(Path.GetTempPath(), "RtxIptvPlayerUpdate_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        string zipPath = Path.Combine(tempRoot, info.AssetFileName ?? "update.zip");
        string extractDir = Path.Combine(tempRoot, "extracted");

        using (var resp = await Http.GetAsync(info.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? info.AssetSizeBytes;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            byte[] buf = new byte[81920];
            long readTotal = 0;
            int read;
            while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                readTotal += read;
                if (total > 0)
                    progress?.Report(Math.Clamp((double)readTotal / total * 100.0, 0, 100));
            }
        }

        // Validate and pre-extract zip before closing the current process
        ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
        if (!File.Exists(Path.Combine(extractDir, "RtxIptvPlayer.exe")))
        {
            // Support zips that wrap files in one top-level folder
            var subExe = Directory.GetFiles(extractDir, "RtxIptvPlayer.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (subExe == null)
                throw new InvalidOperationException("Downloaded update archive does not contain RtxIptvPlayer.exe.");
            extractDir = Path.GetDirectoryName(subExe)!;
        }

        string targetDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        string exePath = Path.Combine(targetDir, "RtxIptvPlayer.exe");
        int currentPid = Environment.ProcessId;
        string scriptPath = Path.Combine(tempRoot, "apply_update.ps1");

        string script = $$"""
$ErrorActionPreference = 'SilentlyContinue'
$pidToWait = {{currentPid}}
for ($i = 0; $i -lt 40; $i++) {
    if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 250
}
Start-Sleep -Milliseconds 300
Copy-Item -Path "{{extractDir}}\*" -Destination "{{targetDir}}" -Recurse -Force
Start-Process -FilePath "{{exePath}}" -WorkingDirectory "{{targetDir}}"
Start-Sleep -Seconds 2
Remove-Item -Path "{{tempRoot}}" -Recurse -Force
""";

        await File.WriteAllTextAsync(scriptPath, script, ct).ConfigureAwait(false);

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }
}
