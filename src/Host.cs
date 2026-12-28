using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AndroidOtp;

internal sealed class Host
{
    private int sequence;
    private readonly Lock output = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    private readonly ConcurrentDictionary<int, RfcommStream> links = new();
    public event Action<int, int, string>? Opened;

    public void Dispatch(JsonElement msg)
    {
        switch (msg.GetProperty("do").GetString())
        {
            case "reply":
                if (pending.TryGetValue(msg.GetProperty("seq").GetInt32(), out var request))
                    request.TrySetResult(msg.Clone());
                break;
            case "rfcomm_data":
            case "rfcomm_closed":
                if (!links.TryGetValue(msg.GetProperty("conn").GetInt32(), out var link)) return;
                if (msg.GetProperty("do").GetString() == "rfcomm_closed")
                    link.End();
                else
                    link.Receive(msg.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                        ? data.GetString() : null);
                break;
            case "rfcomm_opened":
                Opened?.Invoke(msg.GetProperty("server").GetInt32(), msg.GetProperty("conn").GetInt32(),
                    msg.GetProperty("address").GetString() ?? "");
                break;
        }
    }

    private int Send(string name, JsonObject args, TaskCompletionSource<JsonElement>? reply = null)
    {
        lock (output)
        {
            args["call"] = name;
            args["seq"] = ++sequence;
            if (reply != null) pending[sequence] = reply;
            Console.WriteLine(args.ToJsonString());
            return sequence;
        }
    }

    public void Render(JsonObject page) => Send("set_page", new() { ["page"] = page });

    public void Status(string text, string tone = "neutral", string? action = null)
    {
        var actions = new JsonArray();
        if (action != null)
            actions.Add((JsonNode)new JsonObject { ["id"] = "check", ["label"] = action, ["enabled"] = true });
        Send("set_bar", new() { ["visible"] = true, ["text"] = text, ["tone"] = tone, ["actions"] = actions });
    }

    public async Task<JsonElement> CallAsync(string name, JsonObject args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int id = Send(name, args, request);
        try
        {
            var reply = await request.Task.WaitAsync(TimeSpan.FromSeconds(35), token);
            if (reply.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return reply;
            if (reply.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
                error.GetString()!.StartsWith("permission", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException(name);
            throw new IOException();
        }
        finally { pending.TryRemove(id, out _); }
    }

    public async Task<RfcommStream> ConnectAsync(string address, CancellationToken token,
        string service = "00001132-0000-1000-8000-00805f9b34fb")
    {
        token.ThrowIfCancellationRequested();
        // Even after switching phones we need the old reply to release its RFCOMM handle.
        var reply = await CallAsync("rfcomm_connect", new()
        {
            ["address"] = address,
            ["service"] = service
        }, CancellationToken.None);
        if (!reply.TryGetProperty("conn", out var conn) || conn.ValueKind != JsonValueKind.Number ||
            !conn.TryGetInt32(out int id) || id < 0) throw new IOException();
        lock (output)
        {
            if (token.IsCancellationRequested)
            {
                Send("rfcomm_close", new() { ["conn"] = id });
                token.ThrowIfCancellationRequested();
            }
            return Attach(id);
        }
    }

    public RfcommStream Attach(int id)
    {
        var link = new RfcommStream(this, id);
        if (!links.TryAdd(id, link)) throw new IOException();
        return link;
    }

    public void Close(int id) => Send("rfcomm_close", new() { ["conn"] = id });
    public void CloseServer(int id) => Send("rfcomm_close", new() { ["server"] = id });

    public void Disconnect(RfcommStream link)
    {
        if (links.TryRemove(new KeyValuePair<int, RfcommStream>(link.Id, link))) Close(link.Id);
    }
}
