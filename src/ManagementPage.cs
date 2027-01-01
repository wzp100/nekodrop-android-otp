using System.Text.Json.Nodes;

namespace AndroidOtp;

internal sealed class ManagementPage
{
    // NekoDrop allows 16 RFCOMM links. Each phone may use both MAS and MNS.
    public const int MaxPhones = 8;

    private int revision;
    private readonly Dictionary<string, string> targets = [];
    public string Route => $"devices.{revision}";
    public Dictionary<string, MonitorState> Active { get; } = [];
    public Dictionary<string, string> Battery { get; } = [];
    public Phone[] Devices { get; set; } = [];
    public Preferences Options { get; set; } = new();
    public string? MaskedCode { get; set; }
    public bool EnteringAddress { get; set; }
    public string? RadioIssue { get; set; } = "正在检查电脑蓝牙…";
    public bool CanConnect => RadioIssue == null;
    public bool Expanded { get; set; }
    public bool Refreshing { get; set; }
    public bool Testing { get; set; }
    public string? DiscoveryError { get; set; }
    public string? Message { get; set; }
    public string Status => RadioIssue ?? Active.Count switch
    {
        0 => DiscoveryError ?? "请选择一台已配对的安卓手机",
        1 => Active.Values.First().Text,
        _ => $"已连接 {Active.Values.Count(s => s.Connected)}/{Active.Count} 台手机 · {Active.Values.Count(s => s.Events)} 台事件监听"
    };

    public string? Resolve(string id) => targets.GetValueOrDefault(id);

    private JsonObject Page(JsonArray sections, string message, JsonNode footer) => new()
    {
        ["schema"] = "nekopage/1", ["route"] = Route, ["icon"] = "phone",
        ["sections"] = sections, ["message"] = message, ["footer"] = footer
    };

    public JsonObject AddressForm(string? error = null, string? address = null)
    {
        revision++;
        targets.Clear();
        var input = new JsonObject
        {
            ["kind"] = "input", ["id"] = "address", ["title"] = "手机蓝牙地址",
            ["value"] = address is { Length: >= 10 and <= 17 } && address.All(c => Uri.IsHexDigit(c) || c is '-' or ':') ? address : "",
            ["hint"] = "请先在 Windows 与手机配对。地址示例 12:34:56:78:9A:BC。"
        };
        return Page(new JsonArray(Section("手动添加已配对的手机", new JsonArray(input,
            Row("添加后会记住这台手机", "", new JsonArray(Button("add", "添加并连接", true)))))),
            error ?? "请使用安卓手机的蓝牙地址。", Button("cancel", "返回"));
    }

    private static JsonNode AccessGuide(bool first, bool denied = false)
    {
        var rows = new JsonArray();
        if (first) rows.Add(Row("先在 Windows 蓝牙设置中配对安卓手机", "配对后在下方选择手机。已配对的手机无需重新配对。"));
        rows.Add(Row("安卓手机 → 设置 → 蓝牙 → 已配对设备", "点这台电脑旁的齿轮，进入蓝牙设备详情。"));
        rows.Add(Row("开启「读取短信」「共享短信」或「消息访问」",
            denied ? "若曾拒绝，在这里重新允许，再点「已开启，重试」。未授权无法接收验证码。" :
            "如手机弹出访问申请，请选「允许」。未授权无法接收验证码。"));
        return Section(first ? "首次连接" : "在手机上允许短信访问", rows);
    }

    public JsonObject Build()
    {
        revision++;
        targets.Clear();
        var sections = new JsonArray();
        if (MaskedCode != null)
            sections.Add(Section("新验证码", new JsonArray(Row($"验证码 {MaskedCode}", "仅在内存保留 60 秒。复制后系统通知会显示完整验证码。",
                new JsonArray(Button("copy", "复制并显示", primary: true))))));
        if (Active.Count == 0 && CanConnect) sections.Add(AccessGuide(true));
        if (Active.Count != 0)
        {
            var activeRows = new JsonArray();
            foreach (var (mac, state) in Active)
            {
                var phone = Devices.FirstOrDefault(d => d.Address == mac) ?? Phone.Manual(mac);
                var buttons = new JsonArray();
                if (CanConnect && state.Action != null) buttons.Add(Action("check", mac, state.Action, true));
                buttons.Add(Action("disconnect", mac, "断开"));
                string summary = !CanConnect ? MonitorState.Waiting.Text : state.Phase switch
                {
                    LinkPhase.Offline => "连接中断",
                    LinkPhase.Unconfirmed => "短信访问未确认",
                    LinkPhase.HostBlocked => "请检查插件权限",
                    _ => state.Text.Replace("安卓短信已连接 · ", "")
                };
                string hint = phone.Details(Battery.GetValueOrDefault(mac));
                if (CanConnect && state.Phase is (LinkPhase.HostBlocked or LinkPhase.Offline or LinkPhase.Unconfirmed))
                    hint += " · " + state.Text;
                activeRows.Add(Row($"{phone.Name}  ·  {summary}", hint, buttons));
            }
            sections.Add(Section("接收验证码的手机", activeRows));
            if (CanConnect && Active.Values.Any(s => !s.Connected && s.Phase != LinkPhase.HostBlocked))
                sections.Add(AccessGuide(false, Active.Values.Any(s => s.Phase == LinkPhase.AccessDenied)));
        }

        var devices = Devices.Where(d => !Active.ContainsKey(d.Address)).ToArray();
        var filter = new JsonArray();
        if (devices.Any(d => !d.IsPhone || d.Platform == "Apple"))
            filter.Add(Button("expand", Expanded ? "仅看手机" : "其他设备"));
        filter.Add(Button("refresh", Refreshing ? "正在刷新…" : "刷新列表", disabled: Refreshing));
        var visible = devices.Where(d => Expanded || (d.IsPhone && d.Platform != "Apple")).Take(48).ToArray();
        var heading = !CanConnect ? "检查电脑蓝牙" : Refreshing ? "正在查找已配对设备…" : visible.Length > 0
            ? Active.Count == 0 ? "选择接收验证码的手机" : "可以同时连接多台手机"
            : Active.Count == 0 ? "未发现已配对的手机" : "暂无其他手机";
        var rows = new JsonArray(Row(heading, RadioIssue ?? DiscoveryError ??
            (Active.Count >= MaxPhones ? "已达到连接上限。" :
            visible.Length == 0 && !Refreshing && filter.Count > 1 ? "找不到手机时，可展开其他设备。" : ""), filter));

        foreach (var phone in visible)
        {
            var buttons = new JsonArray();
            if (CanConnect && Active.Count < MaxPhones) buttons.Add(Action("connect", phone.Address, "连接", true));
            rows.Add(Row(phone.Name + (phone.Connected ? "  ·  Windows 已连接" : ""), phone.Details(), buttons));
        }

        if (Active.Count < MaxPhones && CanConnect)
            rows.Add(Row("列表中找不到手机？", "可直接输入已配对手机的蓝牙地址。", new JsonArray(Button("manual", "手动添加"))));

        if (CanConnect) sections.Add(Section(Expanded ? "已配对的蓝牙设备" : "已配对的手机", rows));
        else sections.Insert(0, Section("电脑蓝牙", rows));
        sections.Add(Section("接收设置", new JsonArray(
            Switch("autoCopy", "自动复制验证码", Options.CopyImmediately, Options.Mask ?
                "通知打码期间暂停自动复制，防止系统通知泄露验证码。" : "复制后按 Ctrl + V 粘贴。NekoDrop 的复制通知会显示完整验证码。", Options.Mask),
            Switch("mask", "通知验证码打码", Options.Mask, "只显示首尾数字，如 1****6。开启后改为手动复制，复制通知会显示明文。"),
            Switch("hfp", "通过蓝牙免提读取电量", Options.Hfp, "系统未提供百分比时，在连接和刷新时读取 0–5 格电量，不接管通话。"))));
        return Page(sections, Message ?? Status, Button("test", Testing ? "正在测试…" : "测试验证码", disabled: Testing));
    }

    private JsonNode Action(string kind, string mac, string label, bool primary = false)
    {
        string id = $"{kind}.{targets.Count}";
        targets.Add(id, mac);
        return Button(id, label, primary);
    }

    private static JsonNode Switch(string id, string title, bool value, string hint, bool disabled = false) =>
        new JsonObject { ["kind"] = "switch", ["id"] = id, ["title"] = title, ["checked"] = value,
            ["hint"] = hint, ["disabled"] = disabled };

    private static JsonNode Section(string title, JsonArray rows) =>
        new JsonObject { ["title"] = title, ["rows"] = rows };

    private static JsonNode Row(string title, string hint = "", JsonArray? buttons = null) =>
        new JsonObject { ["kind"] = "row", ["title"] = title, ["hint"] = hint, ["buttons"] = buttons ?? new() };

    private static JsonNode Button(string id, string label, bool primary = false, bool disabled = false) =>
        new JsonObject { ["id"] = id, ["label"] = label, ["primary"] = primary, ["disabled"] = disabled };
}
