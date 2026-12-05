using System.IO.Pipes;
using System.Text;

namespace Preview.Music;

/// <summary>
/// One music player at a time: a second song opened from Explorer or the file list is handed to the
/// player that's already running (over a named pipe for this user) instead of opening another window.
/// </summary>
internal static class MusicPipe
{
    private static CancellationTokenSource? s_cts;

    private static string Name => $"Preview.MusicPlayer.{Environment.UserName}.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";

    /// <summary>Sends <paramref name="path"/> to a running player. False when none is listening.</summary>
    public static bool TrySend(string path)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", Name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(400);
            Native.AllowSetForegroundWindow(-1); // ASFW_ANY: let the player come to the front
            byte[] data = Encoding.UTF8.GetBytes(path + "\n");
            client.Write(data, 0, data.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Start(Action<string> received)
    {
        if (s_cts is not null) return;
        var cts = new CancellationTokenSource();
        s_cts = cts;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(cts.Token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string? line = await reader.ReadLineAsync(cts.Token);
                    if (!string.IsNullOrWhiteSpace(line) && File.Exists(line.Trim())) received(line.Trim());
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Diagnostics.Write($"music pipe: {ex.Message}");
                    try
                    {
                        await Task.Delay(1000, cts.Token);
                    }
                    catch
                    {
                        return;
                    }
                }
            }
        });
    }

    public static void Stop()
    {
        s_cts?.Cancel();
        s_cts = null;
    }
}
