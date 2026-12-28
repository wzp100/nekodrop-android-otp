using System.Text;
using System.Text.Json;

namespace AndroidOtp;

internal static class Program
{
    public static async Task Main()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        using var stop = new CancellationTokenSource();
        var host = new Host();
        Task? worker = null;
        try
        {
            while (Console.ReadLine() is { } line)
            {
                if (line.Length > 131072) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var msg = doc.RootElement;
                    switch (msg.GetProperty("do").GetString())
                    {
                        case "quit": return;
                        case "config" when worker == null:
                            var address = msg.GetProperty("values").TryGetProperty("phone", out var phone)
                                ? phone.GetString() : null;
                            worker = new SmsMonitor(host).RunAsync(address, stop.Token);
                            break;
                        default: host.Dispatch(msg); break;
                    }
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    // Never include host frames in diagnostics. They can contain an entire SMS.
                }
            }
        }
        finally
        {
            stop.Cancel();
            if (worker != null)
            {
                try { await worker; }
                catch (Exception e) when (e is OperationCanceledException or IOException) { }
            }
        }
    }
}
