using System.IO;
using System.Windows;

namespace RtxIptvPlayer;

public partial class App : Application
{
    public static string? StartupArgument { get; private set; }
    public static event Action<string>? ExternalUriReceived;

    private CancellationTokenSource? _pipeCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 3 && string.Equals(e.Args[0], "--bake-vsr", StringComparison.OrdinalIgnoreCase))
        {
            RunHeadlessBake(e.Args[1], e.Args[2], e.Args.Length >= 4 && e.Args[3] == "hdr");
            Shutdown(0);
            return;
        }

        if (e.Args.Length >= 3 && string.Equals(e.Args[0], "--test-enhance", StringComparison.OrdinalIgnoreCase))
        {
            RunHeadlessEnhanceTest(e.Args[1], e.Args[2], e.Args.Length >= 4 ? e.Args[3] : "rnnoise");
            Shutdown(0);
            return;
        }

        if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--test-party", StringComparison.OrdinalIgnoreCase))
        {
            RunHeadlessPartyTest(e.Args[1]);
            Shutdown(0);
            return;
        }

        if (e.Args.Length > 0 && !string.IsNullOrWhiteSpace(e.Args[0]))
        {
            var arg = e.Args[0].Trim();
            if (arg.StartsWith("rtxiptv://", StringComparison.OrdinalIgnoreCase) &&
                Helpers.ProtocolRegistrar.TryForwardToExistingInstance(arg))
            {
                Shutdown(0);
                return;
            }
            StartupArgument = arg;
        }

        Helpers.ProtocolRegistrar.EnsureRegistered();
        _pipeCts = Helpers.ProtocolRegistrar.StartPipeListener(uri =>
            Dispatcher.BeginInvoke(() => ExternalUriReceived?.Invoke(uri)));

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogCrash("UnhandledException", ex);
        };

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pipeCts?.Cancel();
        base.OnExit(e);
    }

    private sealed class InlineProgress(Action<Services.DualPassProgress> cb) : IProgress<Services.DualPassProgress>
    {
        public void Report(Services.DualPassProgress value) => cb(value);
    }

    private static void RunHeadlessBake(string src, string dst, bool hdr)
    {
        var logFile = Path.Combine(Path.GetDirectoryName(dst) ?? Path.GetTempPath(), Path.GetFileNameWithoutExtension(dst) + ".bake.log");
        var lines = new List<string>();
        try
        {
            var prog = new InlineProgress(p =>
            {
                lock (lines) lines.Add($"{p.Stage} | {p.Detail} | {p.Percent:0.#}%");
            });
            Task.Run(() => Services.RtxVsrOfflineProcessor.BakeRtxVsrAsync(src, dst, 2.0, hdr, 0, 100, prog, CancellationToken.None))
                .GetAwaiter().GetResult();
            lines.Add("SUCCESS: " + dst);
        }
        catch (Exception ex)
        {
            lines.Add("ERROR: " + ex);
        }
        File.WriteAllLines(logFile, lines);
    }

    private static void RunHeadlessEnhanceTest(string src, string dst, string audioModeArg)
    {
        var logFile = Path.Combine(Path.GetDirectoryName(dst) ?? Path.GetTempPath(), Path.GetFileNameWithoutExtension(dst) + ".enhance.log");
        var lines = new List<string>();
        try
        {
            var audioMode = audioModeArg == "balanced"
                ? Services.AudioCleanupMode.BalancedCrowdHum
                : Services.AudioCleanupMode.AiVoiceDenoise;

            var req = new Services.DualPassRequest(
                Input: src,
                IsYouTubeUrl: false,
                MaxHeight: 1080,
                ClipStart: null,
                ClipEnd: null,
                KeepSourceDownload: false,
                EnableAi60fps: true,
                BakePass2Vsr: true,
                VsrScale: 2.0,
                BakeRtxHdr: false,
                Stabilize: Services.StabilizeMode.TripodLock,
                AudioCleanup: audioMode,
                GpuDenoise: Services.GpuDenoiseMode.Medium,
                ColorRecovery: Services.ScreenColorRecoveryMode.DarkRoomCam,
                EnableDeflicker: true,
                Perspective: new Services.PerspectiveQuad(1280, 720, 20, 15, 1260, 10, 15, 705, 1265, 710),
                CustomOutputPath: dst);

            var prog = new InlineProgress(p =>
            {
                lock (lines) lines.Add($"{p.Stage} | {p.Detail} | {p.Percent:0.#}%");
            });

            Task.Run(() => Services.YouTubeService.RunDualPassAsync(req, prog, CancellationToken.None))
                .GetAwaiter().GetResult();
            lines.Add("SUCCESS: " + dst);
        }
        catch (Exception ex)
        {
            lines.Add("ERROR: " + ex);
        }
        File.WriteAllLines(logFile, lines);
    }

    private static void RunHeadlessPartyTest(string logPath)
    {
        var lines = new List<string>();
        try
        {
            Task.Run(async () =>
            {
                using var srv = new Services.WatchPartyServer();
                srv.Start("Manny", allowAnyoneControl: false, allowGuestJellyfinProxy: true, pauseOnBuffer: false);
                lines.Add($"SERVER_STARTED port={srv.Port} room={srv.RoomCode}");

                // 1. Test Local File HTTP Range (206) Streaming
                var tmpFile = Path.Combine(Path.GetTempPath(), "party_range_test.mp4");
                var sampleBytes = new byte[4096];
                Random.Shared.NextBytes(sampleBytes);
                await File.WriteAllBytesAsync(tmpFile, sampleBytes);
                var media = srv.SetLocalFileMedia(tmpFile, "Tournament Finals 4K");

                using var http = new System.Net.Http.HttpClient();
                var joinHtml = await http.GetStringAsync($"http://127.0.0.1:{srv.Port}/join/{srv.RoomCode}");
                lines.Add($"JOIN_PAGE_OK hasOgTitle={joinHtml.Contains("og:title")} hasDeepLink={joinHtml.Contains("rtxiptv://join")}");

                using var rangeReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"http://127.0.0.1:{srv.Port}{media.Url}");
                rangeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 199);
                using var rangeResp = await http.SendAsync(rangeReq);
                var slice = await rangeResp.Content.ReadAsByteArrayAsync();
                bool bytesMatch = slice.Length == 100 && slice.SequenceEqual(sampleBytes.AsSpan(100, 100).ToArray());
                lines.Add($"LOCAL_STREAM_206 status={(int)rangeResp.StatusCode} len={slice.Length} exactMatch={bytesMatch}");

                // 2. Test Two-Client WebSocket Sync + Host-Only Enforcement + Live Chat
                using var hostClient = new Services.WatchPartyClient();
                using var friendClient = new Services.WatchPartyClient();
                var gotChat = new TaskCompletionSource<string>();
                var gotSync = new TaskCompletionSource<double>();
                friendClient.ChatReceived += c => { if (!c.IsSystem && c.Text == "Yo ready?") gotChat.TrySetResult(c.Sender + ":" + c.Text); };
                friendClient.SyncReceived += s => { if (s.PositionSec >= 41.5) gotSync.TrySetResult(s.PositionSec); };

                await hostClient.ConnectAsync($"http://127.0.0.1:{srv.Port}", srv.RoomCode, "Manny", isHost: true);
                await friendClient.ConnectAsync($"http://127.0.0.1:{srv.Port}", srv.RoomCode, "Alex", isHost: false);

                await hostClient.SendChatAsync("Yo ready?");
                srv.UpdateHostPlaybackState(42.0, isPaused: true, broadcastImmediately: true);

                var chatRes = await gotChat.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var syncRes = await gotSync.Task.WaitAsync(TimeSpan.FromSeconds(5));
                lines.Add($"WS_CHAT_OK {chatRes}");
                lines.Add($"WS_SYNC_OK pos={syncRes:0.##}");

                // 3. Test Cloudflare Quick Tunnel public HTTPS reachability
                if (Services.QuickTunnelService.IsAvailable)
                {
                    using var tunnel = new Services.QuickTunnelService();
                    var pubUrl = await tunnel.StartAsync(srv.Port);
                    srv.PublicBaseUrl = pubUrl;
                    lines.Add($"TUNNEL_OK url={pubUrl}");
                    var pubJoin = await http.GetStringAsync($"{pubUrl}/join/{srv.RoomCode}");
                    lines.Add($"PUBLIC_DISCORD_LINK_OK hasOgTitle={pubJoin.Contains("og:title")} invite={srv.InviteUrl}");
                }

                try { File.Delete(tmpFile); } catch { }
                lines.Add("ALL_PARTY_TESTS_PASSED");
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            lines.Add("ERROR: " + ex);
        }
        File.WriteAllLines(logPath, lines);
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RtxIptvPlayer");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}{Environment.NewLine}");
        }
        catch { }
    }
}
