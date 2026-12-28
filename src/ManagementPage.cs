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
    public Phone[] Devices { get; set; } = [];
    public bool Expanded { get; set; }
    public bool Refreshing { get; set; }
    public bool Testing { get; set; }
    public string? DiscoveryError { get; set; }
    public string? Message { get; set; }
    public string Status => Active.Count switch
    {
        0 => "请选择一台已配对的安卓手机",
        1 => Active.Values.First().Text,
        _ => $"已连接 {Active.Values.Count(s => s.Tone == "ok")}/{Active.Count} 台手机 · {Active.Values.Count(s => s.Events)} 台事件监听"
    };

    public string? Resolve(string id) => targets.GetValueOrDefault(id);

    public JsonObject Build()
    {
        revision++;
        targets.Clear();
        var sections = new JsonArray();
        if (Active.Count != 0)
        {
            var activeRows = new JsonArray();
            foreach (var (mac, state) in Active)
            {
                var phone = Devices.FirstOrDefault(d => d.Address == mac) ?? Phone.Manual(mac);
                var buttons = new JsonArray();
                if (state.Action != null) buttons.Add(Action("check", mac, state.Action, true));
                buttons.Add(Action("disconnect", mac, "断开"));
                activeRows.Add(Row($"{phone.Name}  ·  {state.Text.Replace("安卓短信已连接 · ", "")}", phone.Details, buttons));
            }
            sections.Add(Section("接收验证码的手机", activeRows));
        }

        var devices = Devices.Where(d => !Active.ContainsKey(d.Address)).ToArray();
        var filter = new JsonArray();
        if (devices.Any(d => !d.IsPhone || d.Platform == "Apple"))
            filter.Add(Button("expand", Expanded ? "仅看手机" : "其他设备"));
        filter.Add(Button("refresh", Refreshing ? "正在刷新…" : "刷新列表", disabled: Refreshing));
        var visible = devices.Where(d => Expanded || (d.IsPhone && d.Platform != "Apple")).Take(48).ToArray();
        var heading = Refreshing ? "正在查找已配对设备…" : visible.Length > 0
            ? Active.Count == 0 ? "选择接收验证码的手机" : "可以同时连接多台手机"
            : Active.Count == 0 ? "未发现已配对的手机" : "暂无其他手机";
        var rows = new JsonArray(Row(heading, DiscoveryError ??
            (Active.Count >= MaxPhones ? "已达到连接上限。" :
            visible.Length == 0 && !Refreshing && filter.Count > 1 ? "找不到手机时，可展开其他设备。" : ""), filter));

        foreach (var phone in visible)
        {
            var buttons = new JsonArray();
            if (Active.Count < MaxPhones) buttons.Add(Action("connect", phone.Address, "连接", true));
            rows.Add(Row(phone.Name + (phone.Connected ? "  ·  Windows 已连接" : ""), phone.Details, buttons));
        }

        sections.Add(Section(Expanded ? "已配对的蓝牙设备" : "已配对的手机", rows));
        sections.Add(Section(Active.Count == 0 ? "首次连接" : "使用说明", Active.Count == 0
            ? new JsonArray(
                Row("1. 在 Windows 蓝牙设置中配对安卓手机"),
                Row("2. 选择手机，在手机上允许这台电脑访问短信", "需要支持蓝牙消息访问（MAP），无需安装应用。"),
                Row("3. 收到新验证码后按 Ctrl + V 粘贴", "下方测试按钮会复制虚构的验证码，覆盖当前剪贴板。"))
            : new JsonArray(
                Row("收到新短信后自动复制验证码", "按 Ctrl + V 粘贴。重连时跳过已有短信，手机未上报电量时显示未知。"),
                Row("优先使用事件通知", "通知不可用时自动定时检查。下方测试按钮会复制虚构的验证码。"))));

        return new()
        {
            ["schema"] = "nekopage/1", ["route"] = Route, ["icon"] = "phone",
            ["sections"] = sections, ["message"] = Message ?? Status,
            ["footer"] = Button("test", Testing ? "正在测试…" : "测试验证码", disabled: Testing)
        };
    }

    private JsonNode Action(string kind, string mac, string label, bool primary = false)
    {
        string id = $"{kind}.{targets.Count}";
        targets.Add(id, mac);
        return Button(id, label, primary);
    }

    private static JsonNode Section(string title, JsonArray rows) =>
        new JsonObject { ["title"] = title, ["rows"] = rows };

    private static JsonNode Row(string title, string hint = "", JsonArray? buttons = null) =>
        new JsonObject { ["kind"] = "row", ["title"] = title, ["hint"] = hint, ["buttons"] = buttons ?? new() };

    private static JsonNode Button(string id, string label, bool primary = false, bool disabled = false) =>
        new JsonObject { ["id"] = id, ["label"] = label, ["primary"] = primary, ["disabled"] = disabled };
}
