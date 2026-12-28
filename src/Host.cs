using System.Text.Json;
using System.Text.Json.Nodes;

namespace AndroidOtp;

internal sealed class Host
{
    private sealed record Request(int Id, TaskCompletionSource<JsonElement> Completion);

    private int sequence;
    private volatile Request? pending;
    private volatile RfcommStream? active;
    private readonly SemaphoreSlim check = new(0, 1);

    public void Dispatch(JsonElement msg)
    {
        switch (msg.GetProperty("do").GetString())
        {
            case "reply":
                var request = pending;
                if (request != null && msg.GetProperty("seq").GetInt32() == request.Id)
                    request.Completion.TrySetResult(msg.Clone());
                break;
            case "rfcomm_data":
            case "rfcomm_closed":
                var link = active;
                if (link == null || msg.GetProperty("conn").GetInt32() != link.Id) return;
                if (msg.GetProperty("do").GetString() == "rfcomm_closed")
                    link.End();
                else
                    link.Receive(msg.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                        ? data.GetString() : null);
                if (link.Closed) Wake();
                break;
            case "ui_action" when msg.GetProperty("source").GetString() == "bar"
                && msg.GetProperty("id").GetString() == "check":
                Wake();
                break;
        }
    }

    private void Wake()
    {
        if (check.CurrentCount == 0) check.Release();
    }

    public Task WaitAsync(int seconds, CancellationToken token) =>
        check.WaitAsync(TimeSpan.FromSeconds(seconds), token);

    private void Send(string name, JsonObject args)
    {
        args["call"] = name;
        args["seq"] = ++sequence;
        Console.WriteLine(args.ToJsonString());
    }

    public void Status(string text, string tone = "neutral", string? action = null)
    {
        var actions = new JsonArray();
        if (action != null)
            actions.Add((JsonNode)new JsonObject { ["id"] = "check", ["label"] = action, ["enabled"] = true });
        Send("set_bar", new() { ["visible"] = true, ["text"] = text, ["tone"] = tone, ["actions"] = actions });
    }

    // The monitor issues one RPC at a time. Bluetooth data can arrive before the send reply.
    public async Task<JsonElement> CallAsync(string name, JsonObject args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = new Request(sequence + 1, new(TaskCreationOptions.RunContinuationsAsynchronously));
        pending = request;
        try
        {
            Send(name, args);
            var reply = await request.Completion.Task.WaitAsync(TimeSpan.FromSeconds(35), token);
            if (reply.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return reply;
            if (reply.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
                error.GetString()!.StartsWith("permission", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException(name);
            throw new IOException();
        }
        finally { pending = null; }
    }

    public async Task<RfcommStream> ConnectAsync(string address, CancellationToken token)
    {
        var reply = await CallAsync("rfcomm_connect", new()
        {
            ["address"] = address,
            ["service"] = "00001132-0000-1000-8000-00805f9b34fb"
        }, token);
        if (!reply.TryGetProperty("conn", out var conn) || conn.ValueKind != JsonValueKind.Number ||
            !conn.TryGetInt32(out int id) || id < 0) throw new IOException();
        return active = new RfcommStream(this, id);
    }

    public void Disconnect(RfcommStream link)
    {
        active = null;
        Send("rfcomm_close", new() { ["conn"] = link.Id });
    }
}
