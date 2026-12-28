using System.Runtime.InteropServices;

namespace AndroidOtp;

internal sealed partial record Phone(string Address, string Name, string Platform, bool IsPhone, bool Connected, int? Battery)
{
    public string Details(string? estimate = null) =>
        $"{Address}  ·  {Platform}  ·  电量 {(Battery is int pct ? pct + "%" : estimate ?? "未知")}";
    public bool AndroidCandidate => IsPhone && Platform is "安卓候选" or "华为设备";

    public static Phone Manual(string address) => new(address, "已保存的手机", "系统未知", true, false, null);

    public static string? Normalize(string? value)
    {
        var raw = value?.Trim().Replace('-', ':').ToUpperInvariant();
        if (raw is not { Length: 12 or 17 }) return null;
        if (raw.Length == 17 && raw.Split(':').Any(part => part.Length != 2)) return null;
        var digits = raw.Replace(":", "");
        if (digits.Length != 12 || !digits.All(Uri.IsHexDigit) || digits is "000000000000" or "FFFFFFFFFFFF")
            return null;
        return string.Join(':', Enumerable.Range(0, 6).Select(i => digits.Substring(2 * i, 2)));
    }

    private static string Classify(string identity)
    {
        bool Has(params string[] terms) => terms.Any(t => identity.Contains(t, StringComparison.OrdinalIgnoreCase));
        if (Has("iPhone", "iPad", "Apple")) return "Apple";
        if (Has("HUAWEI", "华为", "HarmonyOS", "鸿蒙")) return "华为设备";
        if (Has("Android", "安卓", "Pixel ", "Xiaomi", "Redmi", "小米", "红米", "POCO", "OnePlus",
            "一加", "OPPO", "realme", "vivo", "iQOO", "HONOR", "荣耀", "Samsung", "Galaxy", "三星",
            "Motorola", "魅族", "Meizu", "nubia", "Nothing Phone")) return "安卓候选";
        return "系统未知";
    }

    public static unsafe Phone[] Paired()
    {
        var devices = new List<Phone>();
        var context = GCHandle.Alloc(devices);
        try
        {
            if (EnumeratePaired(GCHandle.ToIntPtr(context), &Report) != 0) throw new IOException();
            return devices.DistinctBy(p => p.Address).OrderByDescending(p => p.AndroidCandidate)
                .ThenByDescending(p => p.IsPhone).ThenByDescending(p => p.Connected)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Address).ToArray();
        }
        finally { context.Free(); }
    }

    [UnmanagedCallersOnly]
    private static unsafe void Report(nint context, char* mac, char* name, char* maker, char* model,
        int major, int connected, int battery)
    {
        if (Normalize(new string(mac)) is not { } address) return;
        var label = DeviceDetails.CleanText(new string(name));
        if (label.Length == 0) label = "已配对设备";
        var platform = Classify($"{label} {new string(maker)} {new string(model)}");
        if (label.Length > 32) label = label[..(char.IsHighSurrogate(label[30]) ? 30 : 31)] + "…";
        ((List<Phone>)GCHandle.FromIntPtr(context).Target!).Add(
            new(address, label, platform, major == 2, connected != 0, battery is >= 0 and <= 100 ? battery : null));
    }

    public static unsafe void Watch(Action changed, CancellationToken stop)
    {
        var context = GCHandle.Alloc(changed);
        try { WatchPaired(stop.WaitHandle.SafeWaitHandle, GCHandle.ToIntPtr(context), &Changed); }
        finally { context.Free(); }
    }

    [UnmanagedCallersOnly]
    private static void Changed(nint context) => ((Action)GCHandle.FromIntPtr(context).Target!)();

    [LibraryImport("AndroidBluetooth")]
    private static unsafe partial void WatchPaired(Microsoft.Win32.SafeHandles.SafeWaitHandle stop, nint context,
        delegate* unmanaged<nint, void> changed);

    [LibraryImport("AndroidBluetooth", EntryPoint = "EnumeratePaired")]
    private static unsafe partial int EnumeratePaired(nint context,
        delegate* unmanaged<nint, char*, char*, char*, char*, int, int, int, void> report);
}
