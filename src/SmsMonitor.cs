using System.Text;
using System.Xml;
using OtpClipboard.Drivers;

namespace AndroidOtp;

internal enum LinkPhase { Waiting, Connecting, CheckingAccess, AccessDenied, Unconfirmed, Offline, HostBlocked, Listening }

internal sealed record MonitorState(LinkPhase Phase, string Text, string Tone = "neutral", string? Action = null, bool Events = false)
{
    public static readonly MonitorState Waiting = new(LinkPhase.Waiting, "等待电脑蓝牙就绪", "warn");
    public const string BluetoothBlocked = "NekoDrop 未授予蓝牙权限，请在「插件」中允许 bluetooth。";
    public bool Connected => Phase == LinkPhase.Listening;
    public bool RequiresRetry => Phase is LinkPhase.AccessDenied or LinkPhase.HostBlocked;
    public bool CanCheck => Action != null && !RequiresRetry;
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
            string failure = "未连上手机，请检查蓝牙配对和 MAP 支持";
            var phase = LinkPhase.Offline;
            try
            {
                status(new(LinkPhase.Connecting, "正在连接手机"));
                using var link = await host.ConnectAsync(address, stop);
                failure = "未能确认短信访问，请检查手机授权或连接";
                phase = LinkPhase.Unconfirmed;
                status(new(LinkPhase.CheckingAccess, "正在确认短信访问"));
                var inbox = new MapInbox(link, link);
                await inbox.ConnectAsync(stop);
                delay = 5;
                failure = "蓝牙消息连接已断开";
                phase = LinkPhase.Offline;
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
                        status(new(LinkPhase.Listening, live ? "安卓短信已连接 · 事件监听" : $"安卓短信已连接 · 每 {PollSeconds} 秒检查",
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
            catch (Exception ex) when (ex is MessageAccessDeniedException or UnauthorizedAccessException)
            {
                status(ex is MessageAccessDeniedException
                    ? new(LinkPhase.AccessDenied, "手机未允许消息访问", "warn", "已开启，重试")
                    : new(LinkPhase.HostBlocked, MonitorState.BluetoothBlocked + "授权后重试。", "warn", "授权后重试"));
                return;
            }
            catch (BluetoothConnectionException known) { failure = known.Message; }
            catch (TimeoutException) when (phase == LinkPhase.Offline)
            {
                failure = "蓝牙连接超时，请检查手机蓝牙和距离";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or
                                       DecoderFallbackException or TimeoutException or OperationCanceledException)
            {
                // XML and transport errors can contain the phone's response.
            }
            if (stop.IsCancellationRequested) return;
            pending.Wait(0);
            status(new(phase, $"{failure} · {delay} 秒后重试", "warn", "重新连接"));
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
            status(new(LinkPhase.Listening, message, "ok", "立即检查", live));
        }
        catch (UnauthorizedAccessException)
        {
            status(new(LinkPhase.Listening, "未复制，请在「插件」中允许剪贴板权限 clipboard", "error", "立即检查", live));
        }
        catch (Exception ex) when (!stop.IsCancellationRequested &&
                                   ex is IOException or TimeoutException or OperationCanceledException)
        {
            status(new(LinkPhase.Listening, "写入剪贴板失败，请在手机上查看本次验证码", "error", "立即检查", live));
        }
        return true;
    }
}
