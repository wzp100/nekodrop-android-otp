using System.Text.Json;
using System.Text.Json.Nodes;

namespace AndroidOtp;

internal sealed record Preferences(bool Hfp = true, bool AutoCopy = true, bool Mask = false)
{
    public bool CopyImmediately => AutoCopy && !Mask;
    private const string FileName = "options.json";

    public static Preferences Load(string? folder)
    {
        if (folder == null) return new();
        var path = Path.Combine(folder, FileName);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var defaults = new Preferences();
            bool Read(string key, bool fallback) =>
                doc.RootElement.TryGetProperty(key, out var value) ? value.GetBoolean() : fallback;
            return new(Read("hfp", defaults.Hfp), Read("autoCopy", defaults.AutoCopy), Read("mask", defaults.Mask));
        }
        catch (FileNotFoundException) { return new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return new(Hfp: false, AutoCopy: false, Mask: true);
        }
    }

    public void Save(string folder)
    {
        var path = Path.Combine(folder, FileName);
        var doc = new JsonObject { ["hfp"] = Hfp, ["autoCopy"] = AutoCopy, ["mask"] = Mask };
        File.WriteAllText(path + ".tmp", doc.ToJsonString());
        File.Move(path + ".tmp", path, true);
    }
}
