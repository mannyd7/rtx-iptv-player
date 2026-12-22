using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace RtxIptvPlayer.Services;

/// <summary>
/// Launches bundled cloudflared.exe to create an instant zero-config HTTPS/WSS Quick Tunnel
/// (https://*.trycloudflare.com) pointing to the local WatchPartyServer.
/// </summary>
public sealed partial class QuickTunnelService : IDisposable
{
    private Process? _proc;

    public static string CloudflaredPath => Path.Combine(AppContext.BaseDirectory, "tools", "cloudflared.exe");
    public static bool IsAvailable => File.Exists(CloudflaredPath);
    public string? PublicUrl { get; private set; }

    [GeneratedRegex(@"https://[a-zA-Z0-9-]+\.trycloudflare\.com", RegexOptions.Compiled)]
    private static partial Regex TunnelUrlRegex();

    public async Task<string> StartAsync(int localPort, CancellationToken ct = default)
    {
        Stop();

        if (!IsAvailable)
            throw new FileNotFoundException("cloudflared.exe was not found in the tools/ folder.", CloudflaredPath);

        var psi = new ProcessStartInfo
        {
            FileName = CloudflaredPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("tunnel");
        psi.ArgumentList.Add("--no-autoupdate");
        psi.ArgumentList.Add("--url");
        psi.ArgumentList.Add($"http://127.0.0.1:{localPort}");

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cloudflared.exe.");

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled());

        void HandleLine(string? line)
        {
            if (string.IsNullOrEmpty(line)) return;
            var m = TunnelUrlRegex().Match(line);
            if (m.Success)
                tcs.TrySetResult(m.Value);
        }

        _proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
        _proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
        _proc.BeginErrorReadLine();
        _proc.BeginOutputReadLine();

        try
        {
            PublicUrl = await tcs.Task;

            // Wait until Cloudflare edge DNS + TLS actually resolves and serves /health (200 OK)
            using var checkHttp = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            for (int attempt = 0; attempt < 25 && !ct.IsCancellationRequested; attempt++)
            {
                try
                {
                    using var resp = await checkHttp.GetAsync($"{PublicUrl}/health", ct);
                    if (resp.IsSuccessStatusCode)
                        return PublicUrl;
                }
                catch
                {
                    // DNS still propagating
                }
                await Task.Delay(600, ct);
            }

            return PublicUrl;
        }
        catch
        {
            Stop();
            throw new InvalidOperationException("Timed out creating a Cloudflare Quick Tunnel. Check your internet connection or use a custom host URL.");
        }
    }

    public void Stop()
    {
        PublicUrl = null;
        if (_proc != null)
        {
            try
            {
                if (!_proc.HasExited)
                    _proc.Kill(entireProcessTree: true);
            }
            catch { }
            finally
            {
                _proc.Dispose();
                _proc = null;
            }
        }
    }

    public void Dispose() => Stop();
}
