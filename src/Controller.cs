using System.Text.Json;

namespace AndroidOtp;

internal sealed class Controller(Host host, string? dataFolder, CancellationToken stop)
{
    private sealed record Session(SmsMonitor Monitor, CancellationTokenSource Stop);

    private readonly Lock gate = new();
    private readonly Dictionary<string, Session> sessions = [];
    private readonly ManagementPage page = new();
    private readonly Codes codes = new(host);
    private readonly HfpBattery battery = new(host);
    private readonly Dictionary<string, CancellationTokenSource> readings = [];
    private PendingCode? pending;
    private long serial;
    private sealed record PendingCode(string Value, long Until, CancellationToken Session);
    private readonly MapEvents events = new(host);
    private readonly string? path = dataFolder == null ? null : Path.Combine(dataFolder, "phones.txt");
    private string? fallback;
    private bool autoSelect;
    private bool watching;
    private bool scanning;

    public void Start(string? configured)
    {
        lock (gate)
        {
            page.Options = Preferences.Load(dataFolder);
            fallback = Phone.Normalize(configured);
            autoSelect = fallback == null && string.IsNullOrWhiteSpace(configured);
            try
            {
                if (path != null && File.Exists(path))
                {
                    autoSelect = false;
                    foreach (var line in File.ReadLines(path).Take(ManagementPage.MaxPhones))
                        if (Phone.Normalize(line) is { } address) Connect(address);
                }
                else if (fallback != null) Connect(fallback);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                autoSelect = false;
                page.Message = "读取已选手机失败，请重新选择";
            }
            if (sessions.Count == 0) host.Status(page.Status, "warn");
            _ = RefreshAsync();
        }
    }

    public void Handle(JsonElement msg)
    {
        lock (gate)
        {
            var id = msg.GetProperty("id").GetString() ?? "";
            var source = msg.GetProperty("source").GetString();
            if (source == "bar" && id == "check")
            {
                foreach (var (mac, current) in sessions)
                    if (page.Active[mac].Action != null) current.Monitor.Wake();
                return;
            }
            if (source != "page" || msg.GetProperty("route").GetString() != page.Route) return;
            switch (id)
            {
                case "hfp" or "mask" or "autoCopy" when msg.TryGetProperty("checked", out var flag)
                    && flag.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    ChangeOption(id, flag.GetBoolean());
                    break;
                case "copy" when pending != null:
                    _ = CopyPendingAsync();
                    break;
                case "refresh" when !scanning:
                    page.Message = null;
                    _ = RefreshAsync();
                    break;
                case "expand":
                    page.Expanded = !page.Expanded;
                    Render();
                    break;
                case "test" when !page.Testing:
                    _ = TestAsync();
                    break;
                default:
                    if (page.Resolve(id) is not { } address) return;
                    page.Message = null;
                    if (id.StartsWith("check.", StringComparison.Ordinal)) sessions[address].Monitor.Wake();
                    else if (id.StartsWith("disconnect.", StringComparison.Ordinal))
                    {
                        var session = sessions[address];
                        sessions.Remove(address);
                        page.Active.Remove(address);
                        ClearBattery(address);
                        if (pending?.Session == session.Stop.Token) pending = null;
                        session.Stop.Cancel();
                        session.Stop.Dispose();
                        Save();
                        Update();
                    }
                    else
                    {
                        Connect(address);
                        Save();
                        Render();
                    }
                    break;
            }
        }
    }

    private void Connect(string address)
    {
        if (sessions.ContainsKey(address) || sessions.Count >= ManagementPage.MaxPhones) return;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = cancel.Token;
        var monitor = new SmsMonitor(host, events, (value, token) => DeliverAsync(value, token), state =>
        {
            lock (gate)
            {
                if (token.IsCancellationRequested) return;
                bool linked = state.Connected && page.Active.GetValueOrDefault(address)?.Connected != true;
                page.Active[address] = state;
                if (!state.Connected) ClearBattery(address);
                Update(state);
                if (linked) StartReading(address);
            }
        });
        sessions[address] = new(monitor, cancel);
        _ = monitor.RunAsync(address, token);
    }

    private void ChangeOption(string id, bool enabled)
    {
        var old = page.Options;
        var current = id switch
        {
            "autoCopy" when !old.Mask => old with { AutoCopy = enabled },
            "mask" => old with { Mask = enabled },
            "hfp" => old with { Hfp = enabled },
            _ => old
        };
        page.Options = current;
        page.Message = null;
        try { if (dataFolder != null) current.Save(dataFolder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            page.Message = "设置保存失败，本次修改仅在当前运行中生效";
        }
        if (current.Hfp != old.Hfp)
            foreach (var mac in sessions.Keys)
                if (current.Hfp) StartReading(mac); else ClearBattery(mac);
        Render();
    }

    private void ClearBattery(string address)
    {
        if (readings.Remove(address, out var read)) read.Cancel();
        page.Battery.Remove(address);
    }

    private void StartReading(string address)
    {
        if (!page.Options.Hfp || !page.Active[address].Connected || readings.ContainsKey(address) ||
            page.Devices.Any(p => p.Address == address && p.Battery.HasValue)) return;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(sessions[address].Stop.Token);
        readings[address] = cancel;
        page.Battery[address] = "读取中";
        _ = ReadBatteryAsync(address, cancel);
    }

    private async Task ReadBatteryAsync(string address, CancellationTokenSource cancel)
    {
        int? level = null;
        try { level = await battery.ReadAsync(address, cancel.Token); }
        catch (OperationCanceledException) { }
        lock (gate)
        {
            if (readings.GetValueOrDefault(address) == cancel && !cancel.IsCancellationRequested)
            {
                readings.Remove(address);
                page.Battery[address] = level is int n ? $"{n}/5 格 · {DateTime.Now:HH:mm}" : "未知";
                Render();
            }
            cancel.Dispose();
        }
    }

    private void Save()
    {
        autoSelect = false;
        if (path == null) return;
        try
        {
            // An empty file records an explicit choice to stay disconnected.
            File.WriteAllLines(path + ".tmp", sessions.Keys);
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            page.Message = "无法保存选择，本次更改仅在当前运行中生效";
        }
    }

    private void Update(MonitorState? latest = null)
    {
        var active = page.Active.Values;
        if (active.Count == 0) host.Status("已断开，选择手机可重新连接");
        else if (active.Count == 1)
        {
            var state = active.First();
            host.Status(state.Text, state.Tone, state.Action);
        }
        else
        {
            bool copied = latest?.Text.Contains("已复制") == true;
            host.Status(copied || latest?.Tone == "error" ? latest!.Text : page.Status,
                copied ? "ok" : active.Any(s => s.Tone is "warn" or "error") ? "warn" : "ok",
                active.Any(s => s.Action != null) ? "全部检查" : null);
        }
        Render();
    }

    private void DevicesChanged()
    {
        lock (gate)
        {
            if (!stop.IsCancellationRequested && !scanning) _ = RefreshAsync(background: true);
        }
    }

    private async Task RefreshAsync(bool background = false)
    {
        scanning = true;
        page.Refreshing = !background;
        if (!background) Render();
        Phone[] found = [];
        string? error = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            var radio = await host.CallAsync("bluetooth_info", new(), deadline.Token);
            if (!radio.TryGetProperty("on", out var on) || on.ValueKind != JsonValueKind.True)
                error = "请打开电脑蓝牙后刷新列表。";
            else
            {
                found = await Task.Run(Phone.Paired, deadline.Token).WaitAsync(deadline.Token);
                if (!watching)
                {
                    watching = true;
                    _ = Task.Factory.StartNew(() => Phone.Watch(DevicesChanged, stop), stop,
                        TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
            }
        }
        catch (UnauthorizedAccessException) { error = "请在插件设置中允许访问蓝牙。"; }
        catch (Exception) { error = "读取设备失败，请重试或在插件设置中填写备用地址。"; }

        lock (gate)
        {
            if (stop.IsCancellationRequested) return;
            if (fallback != null && !found.Any(p => p.Address == fallback))
                found = [.. found, Phone.Manual(fallback)];
            scanning = false;
            page.Refreshing = false;
            if (background && page.DiscoveryError == error && page.Devices.SequenceEqual(found)) return;
            page.Devices = found;
            page.DiscoveryError = error;
            if (!background)
                foreach (var mac in sessions.Keys) StartReading(mac);
            if (autoSelect && found.Where(p => p.IsPhone && p.Connected && p.Platform != "Apple").ToArray()
                is [{ AndroidCandidate: true } only])
            {
                Connect(only.Address);
                Save();
            }
            Render();
        }
    }

    private static string Masked(string code) => $"{code[0]}{new string('*', code.Length - 2)}{code[^1]}";

    private async Task<string?> DeliverAsync(string code, CancellationToken token, bool test = false)
    {
        Task<bool>? copy = null;
        string notice;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (page.Options.CopyImmediately)
            {
                pending = null;
                copy = codes.CopyAsync(code, token, test);
            }
            else
            {
                if (!test && pending is { } previous && previous.Until > Environment.TickCount64 && previous.Value == code)
                    return null;
                pending = new(code, Environment.TickCount64 + 60_000, token);
                _ = ExpireAsync(++serial);
                page.Message = null;
                Render();
            }
            notice = page.Options.Mask ? $"验证码 {Masked(code)}" : "收到新验证码";
        }
        if (copy != null)
        {
            if (!await copy) return null;
            return test ? "测试码已复制，请按 Ctrl + V 验证" : "安卓短信验证码已复制 · 按 Ctrl + V 粘贴";
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await host.CallAsync("notify", new()
            {
                ["title"] = test ? $"测试 · {notice}" : notice,
                ["text"] = "请在「安卓短信验证码」页面中手动复制，60 秒内有效。"
            }, deadline.Token);
        }
        catch (Exception e) when (!token.IsCancellationRequested &&
            e is UnauthorizedAccessException or IOException or TimeoutException or OperationCanceledException)
        {
            return "通知不可用，请在本页手动复制";
        }
        return (test ? "测试码已生成" : notice) + " · 请在本页手动复制";
    }

    private async Task ExpireAsync(long id)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(60), stop); }
        catch (OperationCanceledException) { return; }
        lock (gate)
        {
            if (id != serial || pending == null) return;
            pending = null;
            page.Message = "待复制的验证码已过期";
            Render();
        }
    }

    private async Task CopyPendingAsync()
    {
        var held = pending;
        pending = null;
        if (held == null || held.Until <= Environment.TickCount64 || held.Session.IsCancellationRequested)
        {
            page.Message = "验证码已失效";
            Render();
            return;
        }
        long id = ++serial;
        page.Message = "正在复制…";
        Render();
        string result;
        try
        {
            await codes.CopyAsync(held.Value, held.Session, test: true);
            result = "已复制，请按 Ctrl + V 粘贴";
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or TimeoutException or OperationCanceledException)
        {
            result = "复制失败，请在手机上查看验证码";
        }
        lock (gate)
        {
            if (stop.IsCancellationRequested || id != serial) return;
            page.Message = result;
            Render();
        }
    }

    private async Task TestAsync()
    {
        page.Testing = true;
        page.Message = "正在检查验证码复制…";
        Render();
        string result;
        try
        {
            var code = Codes.Extract("测试验证码 246810") ?? throw new InvalidOperationException();
            result = await DeliverAsync(code, stop, test: true) ?? "测试已完成";
        }
        catch (UnauthorizedAccessException) { result = "请允许插件写入剪贴板"; }
        catch (Exception) { result = "测试失败，请检查剪贴板后重试"; }
        lock (gate)
        {
            if (stop.IsCancellationRequested) return;
            page.Testing = false;
            page.Message = result;
            Render();
        }
    }

    private void Render()
    {
        page.MaskedCode = pending is { } held && !held.Session.IsCancellationRequested && held.Until > Environment.TickCount64
            ? Masked(held.Value) : null;
        host.Render(page.Build());
    }
}
