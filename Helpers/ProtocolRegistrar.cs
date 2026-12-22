using System.IO;
using System.IO.Pipes;
using System.Text;
using Microsoft.Win32;

namespace RtxIptvPlayer.Helpers;

/// <summary>
/// Registers the per-user rtxiptv:// URL protocol (no admin/UAC required) so Discord Watch Party
/// invite pages can open/focus RTX IPTV Player in one click, and forwards links to an existing instance via Named Pipe.
/// </summary>
public static class ProtocolRegistrar
{
    private const string Scheme = "rtxiptv";
    private const string PipeName = "RtxIptvPlayer.ProtocolPipe.v1";

    public static void EnsureRegistered()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

            using var root = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{Scheme}");
            root.SetValue(string.Empty, "URL:RTX IPTV Player Watch Party");
            root.SetValue("URL Protocol", string.Empty);

            using var iconKey = root.CreateSubKey("DefaultIcon");
            iconKey.SetValue(string.Empty, $"\"{exePath}\",0");

            using var cmdKey = root.CreateSubKey(@"shell\open\command");
            cmdKey.SetValue(string.Empty, $"\"{exePath}\" \"%1\"");
        }
        catch
        {
            // Never block app startup if registry is restricted
        }
    }

    /// <summary>
    /// Attempts to pass an incoming rtxiptv:// URI to an already-running player window.
    /// Returns true if forwarded to an existing instance.
    /// </summary>
    public static bool TryForwardToExistingInstance(string uriArg)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(350);
            var bytes = Encoding.UTF8.GetBytes(uriArg);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static CancellationTokenSource StartPipeListener(Action<string> onUriReceived)
    {
        var cts = new CancellationTokenSource();
        Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(cts.Token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var msg = (await reader.ReadToEndAsync(cts.Token)).Trim();
                    if (!string.IsNullOrWhiteSpace(msg))
                        onUriReceived(msg);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(300, cts.Token).ContinueWith(_ => { });
                }
            }
        });
        return cts;
    }
}
