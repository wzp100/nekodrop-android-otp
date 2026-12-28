using System.Text;
using System.Xml;
using OtpClipboard.Drivers;

namespace AndroidOtp;

internal sealed record MonitorState(string Text, string Tone = "neutral", string? Action = null, bool Events = false)
{
    public bool Connected => Tone is "ok" or "error" && Action != null;
}

internal sealed class SmsMonitor(Host host, MapEvents events, Func<string, CancellationToken, Task<string?>> deliver,
    Action<MonitorState> status)
{
    private const int PollSeconds = 10;
    private readonly SemaphoreSlim pending = new(0, 1);

    public void Wake()
    {
        try { pending.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task RunAsync(string address, CancellationToken stop)
    {
        int delay = 5;
        bool tryEvents = true;
        while (!stop.IsCancellationRequested)
        {
            string failure = "无法连接，请检查蓝牙配对和手机的 MAP 支持";
            try
            {
                status(new("正在连接手机"));
                using var link = await host.ConnectAsync(address, stop);
                failure = "消息访问失败，请在手机蓝牙设置中允许共享短信";
                status(new("请在手机上允许这台电脑访问短信"));
                var inbox = new MapInbox(link, link);
                await inbox.ConnectAsync(stop);
                delay = 5;
                failure = "蓝牙消息连接已断开";
                using var subscription = tryEvents ? await events.ListenAsync(address, Wake, stop) : null;
                if (subscription != null)
                {
                    // Some phones drop the entire MAP session on registration. Retry once without it.
                    tryEvents = false;
                    if (!await inbox.SubscribeAsync(stop)) subscription.Dispose();
                    tryEvents = true;
                }
                link.OnClosed = Wake;
                bool? previous = null;
                bool transient = false;
                while (!link.Closed)
                {
                    bool live = subscription?.Ready == true;
                    if (previous != live || transient)
                    {
                        status(new(live ? "安卓短信已连接 · 事件监听" : $"安卓短信已连接 · 每 {PollSeconds} 秒检查",
                            "ok", "立即检查", live));
                        previous = live;
                        transient = false;
                    }
                    await pending.WaitAsync(live ? Timeout.Infinite : PollSeconds * 1000, stop);
                    if (link.Closed) break;
                    transient = await CheckAsync(inbox, live, stop);
                    if (transient && await pending.WaitAsync(3000, stop)) Wake();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (UnauthorizedAccessException denied)
            {
                status(new(denied.Message == "clipboard" ? "未复制，请在插件设置中允许写入剪贴板" : "请在插件设置中允许蓝牙访问", "warn"));
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or
                                       DecoderFallbackException or TimeoutException or OperationCanceledException)
            {
                // XML and transport errors can contain the phone's response.
            }
            if (stop.IsCancellationRequested) return;
            pending.Wait(0);
            status(new($"{failure} · {delay} 秒后重试", "warn", "重新连接"));
            await pending.WaitAsync(delay * 1000, stop);
            delay = Math.Min(60, delay * 2);
        }
    }

    private async Task<bool> CheckAsync(MapInbox inbox, bool live, CancellationToken stop)
    {
        string? newest = null;
        await inbox.PollAsync(sms =>
        {
            newest = Codes.Extract(sms.Text.Body) ?? newest;
            return Task.CompletedTask;
        }, stop);
        if (newest == null) return false;
        try
        {
            var message = await deliver(newest, stop);
            if (message == null) return false;
            status(new(message, "ok", "立即检查", live));
        }
        catch (Exception ex) when (!stop.IsCancellationRequested &&
                                   ex is IOException or TimeoutException or OperationCanceledException)
        {
            status(new("写入剪贴板失败，请在手机上查看本次验证码", "error", "立即检查", live));
        }
        return true;
    }
}
