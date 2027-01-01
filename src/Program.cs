using System.Text;
using System.Text.Json;

namespace AndroidOtp;

internal static class Program
{
    public static void Main(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        using var stop = new CancellationTokenSource();
        var host = new Host();
        int index = Array.LastIndexOf(args, "--data");
        string? data = index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        Controller? controller = null;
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
                        case "config" when controller == null:
                            var address = msg.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Object &&
                                values.TryGetProperty("phone", out var phone) && phone.ValueKind == JsonValueKind.String
                                ? phone.GetString() : null;
                            controller = new Controller(host, data, stop.Token);
                            controller.Start(address);
                            break;
                        case "ui_action":
                            controller?.Handle(msg);
                            break;
                        default: host.Dispatch(msg); break;
                    }
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    // Host frames can contain an entire SMS.
                }
            }
        }
        finally
        {
            stop.Cancel();
            host.Finish();
        }
    }
}
