using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using OtpClipboard.Drivers;

namespace AndroidOtp;

internal sealed class SmsMonitor(Host host)
{
    private const int PollSeconds = 10;
    private readonly Dictionary<string, long> recent = [];
    private static readonly Regex[] Rules = OtpRule.Defaults().Where(r => r.Enabled)
        .Select(r => new Regex(r.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))).ToArray();

    private static string? Address(string? value)
    {
        var raw = value?.Trim().Replace('-', ':').ToUpperInvariant();
        if (raw is not { Length: 12 or 17 }) return null;
        if (raw.Length == 17 && (raw.Split(':').Length != 6 || raw.Split(':').Any(part => part.Length != 2)))
            return null;
        var digits = raw.Replace(":", "");
        if (digits.Length != 12 || !digits.All(Uri.IsHexDigit) || digits is "000000000000" or "FFFFFFFFFFFF")
            return null;
        return string.Join(':', Enumerable.Range(0, 6).Select(i => digits.Substring(2 * i, 2)));
    }

    private static string? Extract(string text)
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

    public async Task RunAsync(string? phone, CancellationToken stop)
    {
        if (Address(phone) is not { } address)
        {
            host.Status("请在插件设置中填写已配对安卓手机的蓝牙地址", "warn");
            return;
        }

        int delay = 5;
        while (!stop.IsCancellationRequested)
        {
            string failure = "无法连接，请检查蓝牙配对和手机的 MAP 支持";
            try
            {
                host.Status($"正在连接安卓手机 · {address[^5..]}");
                using var link = await host.ConnectAsync(address, stop);
                failure = "消息访问失败，请在手机蓝牙设置中允许共享短信";
                host.Status("请在手机上允许这台电脑访问短信");
                var inbox = new MapInbox(link, link);
                await inbox.ConnectAsync(stop);
                delay = 5;
                failure = "蓝牙消息连接已断开";
                string ready = $"安卓短信已连接 · 每 {PollSeconds} 秒检查一次新短信";
                host.Status(ready, "ok", "立即检查");
                bool transient = false;
                while (!link.Closed)
                {
                    await host.WaitAsync(PollSeconds, stop);
                    if (link.Closed) break;
                    if (transient) host.Status(ready, "ok", "立即检查");
                    transient = await PollAsync(inbox, stop);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (UnauthorizedAccessException denied)
            {
                host.Status(denied.Message == "clipboard" ? "未复制，请在插件设置中允许写入剪贴板" : "请在插件设置中允许蓝牙访问", "warn");
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or
                                       DecoderFallbackException or TimeoutException or OperationCanceledException)
            {
                // Show the failed step only. XML exceptions can contain the phone's response.
            }
            if (stop.IsCancellationRequested) return;
            host.Status($"{failure} · {delay} 秒后重试", "warn", "重新连接");
            await host.WaitAsync(delay, stop);
            delay = Math.Min(60, delay * 2);
        }
    }

    private async Task<bool> PollAsync(MapInbox inbox, CancellationToken stop)
    {
        string? newest = null;
        await inbox.PollAsync(sms =>
        {
            newest = Extract(sms.Text.Body) ?? newest;
            return Task.CompletedTask;
        }, stop);

        long now = Environment.TickCount64;
        foreach (var item in recent)
            if (now - item.Value >= 90_000) recent.Remove(item.Key);
        if (newest == null || recent.ContainsKey(newest)) return false;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await host.CallAsync("clipboard", new() { ["text"] = newest }, deadline.Token);
            recent[newest] = Environment.TickCount64;
            host.Status("安卓短信验证码已复制 · 按 Ctrl + V 粘贴", "ok", "立即检查");
        }
        catch (Exception ex) when (!stop.IsCancellationRequested &&
                                   ex is IOException or TimeoutException or OperationCanceledException)
        {
            host.Status("写入剪贴板失败，请在手机上查看本次验证码", "error", "立即检查");
        }
        return true;
    }
}
