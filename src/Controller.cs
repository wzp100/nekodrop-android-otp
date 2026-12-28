using System.Text.Json;

namespace AndroidOtp;

internal sealed class Controller(Host host, string? dataFolder, CancellationToken stop)
{
    private sealed record Session(SmsMonitor Monitor, CancellationTokenSource Stop);

    private readonly Lock gate = new();
    private readonly Dictionary<string, Session> sessions = [];
    private readonly ManagementPage page = new();
    private readonly Codes codes = new(host);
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
        var monitor = new SmsMonitor(host, events, codes, state =>
        {
            lock (gate)
            {
                if (token.IsCancellationRequested) return;
                page.Active[address] = state;
                Update(state);
            }
        });
        sessions[address] = new(monitor, cancel);
        _ = monitor.RunAsync(address, token);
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
            if (autoSelect && found.Where(p => p.IsPhone && p.Connected && p.Platform != "Apple").ToArray()
                is [{ AndroidCandidate: true } only])
            {
                Connect(only.Address);
                Save();
            }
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
            await codes.CopyAsync(code, stop, test: true);
            result = "测试码已复制，请按 Ctrl + V 验证";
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

    private void Render() => host.Render(page.Build());
}
