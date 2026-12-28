using System.Xml;
using OtpClipboard.Drivers;

namespace AndroidOtp;

internal sealed class MapEvents
{
    private readonly Host host;
    private readonly SemaphoreSlim registration = new(1);
    private readonly Lock gate = new();
    private readonly Dictionary<string, Subscription> phones = [];
    private int? server;

    public MapEvents(Host host)
    {
        this.host = host;
        host.Opened += Accept;
    }

    public async Task<Subscription?> ListenAsync(string address, Action wake, CancellationToken token)
    {
        await registration.WaitAsync(token);
        try
        {
            lock (gate)
            {
                if (server != null) return Add(address, wake);
            }
            var reply = await host.CallAsync("rfcomm_listen", new()
            {
                ["service"] = "00001133-0000-1000-8000-00805f9b34fb",
                ["name"] = "Android SMS Notifications"
            }, CancellationToken.None);
            if (!reply.TryGetProperty("server", out var id) || id.ValueKind != System.Text.Json.JsonValueKind.Number ||
                !id.TryGetInt32(out int value) || value < 0)
                return null;
            lock (gate)
            {
                server = value;
                return Add(address, wake);
            }
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return null;
        }
        finally { registration.Release(); }
    }

    private Subscription Add(string address, Action wake)
    {
        if (phones.ContainsKey(address)) throw new IOException();
        var sub = new Subscription(this, address, wake);
        phones.Add(address, sub);
        return sub;
    }

    private void Accept(int listener, int conn, string remote)
    {
        lock (gate)
        {
            if (listener != server || Phone.Normalize(remote) is not { } address ||
                !phones.TryGetValue(address, out var sub) || sub.Link != null)
            {
                host.Close(conn);
                return;
            }
            sub.Link = host.Attach(conn);
            _ = sub.ReceiveAsync(sub.Link);
        }
    }

    public sealed class Subscription(MapEvents owner, string address, Action wake) : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        public RfcommStream? Link { get; set; }
        public volatile bool Ready;

        public async Task ReceiveAsync(RfcommStream stream)
        {
            try
            {
                await NotificationServer.ServeAsync(stream, () => { Ready = true; wake(); }, wake, stop.Token);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or XmlException or
                OperationCanceledException or TimeoutException or UnauthorizedAccessException) { }
            finally
            {
                lock (owner.gate)
                {
                    Link = null;
                    stream.Dispose();
                    if (Ready)
                    {
                        Ready = false;
                        if (!stop.IsCancellationRequested) wake();
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                if (owner.phones.GetValueOrDefault(address) != this) return;
                owner.phones.Remove(address);
                stop.Cancel();
                Link?.Dispose();
                stop.Dispose();
                if (owner.phones.Count == 0 && owner.server is int id)
                {
                    owner.server = null;
                    owner.host.CloseServer(id);
                }
            }
        }
    }
}
