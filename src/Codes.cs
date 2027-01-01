using System.Text.RegularExpressions;

namespace AndroidOtp;

internal sealed class Codes(Host host)
{
    private readonly HashSet<string> recent = [];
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
        if (!test)
        {
            lock (recent)
                if (recent.Contains(code)) return false;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await host.CallAsync("clipboard", new() { ["text"] = code }, deadline.Token);
        if (!test)
        {
            lock (recent) recent.Add(code);
            _ = ForgetAsync(code);
        }
        return true;
    }

    private async Task ForgetAsync(string code)
    {
        await Task.Delay(TimeSpan.FromSeconds(90));
        lock (recent) recent.Remove(code);
    }
}
