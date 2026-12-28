using System.Text.RegularExpressions;

namespace AndroidOtp;

internal sealed class Codes(Host host)
{
    private readonly SemaphoreSlim writing = new(1);
    private readonly Dictionary<string, long> recent = [];
    private static readonly Regex[] Rules = OtpRule.Defaults().Where(r => r.Enabled)
        .Select(r => new Regex(r.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))).ToArray();

    public static string? Extract(string text)
    {
        if (text.Length > OtpParser.MaxInputLength) return null;
        foreach (var rule in Rules)
        {
            try
            {
                var code = rule.Match(text).Groups["code"].Value;
                if (code.Length is >= 4 and <= 8 && code.All(char.IsAsciiDigit)) return code;
            }
            catch (RegexMatchTimeoutException) { return null; }
        }
        return null;
    }

    public async Task<bool> CopyAsync(string code, CancellationToken token, bool test = false)
    {
        await writing.WaitAsync(token);
        try
        {
            long now = Environment.TickCount64;
            foreach (var item in recent)
                if (now - item.Value >= 90_000) recent.Remove(item.Key);
            if (!test && recent.ContainsKey(code)) return false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await host.CallAsync("clipboard", new() { ["text"] = code }, deadline.Token);
            if (!test) recent[code] = Environment.TickCount64;
            return true;
        }
        finally { writing.Release(); }
    }
}
