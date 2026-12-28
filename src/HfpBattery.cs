using System.Text;
using System.Text.RegularExpressions;

namespace AndroidOtp;

internal sealed class HfpBattery(Host host)
{
    private const string AudioGateway = "0000111f-0000-1000-8000-00805f9b34fb";
    private readonly SemaphoreSlim opening = new(1);
    private static readonly Regex Indicator = new("""\(\s*"([^"]+)"\s*,\s*\(([0-9,\s-]+)\)\s*\)""",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    public async Task<int?> ReadAsync(string address, CancellationToken token)
    {
        await opening.WaitAsync(token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            using var link = await host.ConnectAsync(address, deadline.Token, AudioGateway);
            // Query only the initial AG indicators. Do not enable call events or open an audio link.
            await QueryAsync(link, "AT+BRSF=0", deadline.Token);
            var descriptor = await QueryAsync(link, "AT+CIND=?", deadline.Token);
            var fields = Indicator.Matches(descriptor);
            int index = -1;
            for (int i = 0; i < fields.Count; ++i)
            {
                if (!fields[i].Groups[1].Value.Equals("battchg", StringComparison.OrdinalIgnoreCase)) continue;
                if (index != -1) return null;
                string range = string.Concat(fields[i].Groups[2].Value.Where(c => !char.IsWhiteSpace(c)));
                if (range is not ("0-5" or "0,1,2,3,4,5")) return null;
                index = i;
            }
            if (index == -1) return null;
            var values = (await QueryAsync(link, "AT+CIND?", deadline.Token)).Split(',', StringSplitOptions.TrimEntries);
            if (values.Length != fields.Count || values[index] is not [>= '0' and <= '5']) return null;
            return values[index][0] - '0';
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or
                                    OperationCanceledException or RegexMatchTimeoutException)
        {
            return null;
        }
        finally { opening.Release(); }
    }

    private static async Task<string> QueryAsync(Stream link, string command, CancellationToken token)
    {
        await link.WriteAsync(Encoding.ASCII.GetBytes(command + "\r"), token);
        var buffer = new byte[2048];
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await link.ReadAsync(buffer.AsMemory(offset), token);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
            var lines = Encoding.ASCII.GetString(buffer, 0, offset)
                .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (lines.Any(line => line.Contains("ERROR", StringComparison.Ordinal))) throw new IOException();
            if (!lines.Contains("OK")) continue;
            return lines.FirstOrDefault(line => line.StartsWith("+CIND:", StringComparison.OrdinalIgnoreCase))?[6..].Trim() ?? "";
        }
        throw new IOException();
    }
}
