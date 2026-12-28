using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace OtpClipboard.Drivers;

internal static class NotificationServer
{
    private static readonly byte[] Target = Convert.FromHexString("BB582B41420C11DBB0DE0800200C9A66");

    public static async Task ServeAsync(Stream stream, Action connected, Action newSms, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var hello = await ObexReader.ReadPacketAsync(stream, deadline.Token);
        if (hello.Code != 0x80 || hello.Data.Length < 4 ||
            !ObexReader.Headers(hello.Data, 4).Any(h => h.Id == 0x46 && h.Value.SequenceEqual(Target)))
        {
            await stream.WriteAsync(ObexReader.Header(0xC0, []), deadline.Token);
            return;
        }
        await stream.WriteAsync(ObexReader.Header(0xA0,
            [0x10, 0, 0x20, 0, 0xCB, 0, 0, 0, 1, .. ObexReader.Header(0x4A, Target)]), deadline.Token);
        connected();

        using var body = new MemoryStream();
        bool eventReport = false;
        int parts = 0;
        while (true)
        {
            deadline.CancelAfter(parts == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(15));
            var packet = await ObexReader.ReadPacketAsync(stream, deadline.Token);
            if (packet.Code is 0x81 or 0xFF)
            {
                await stream.WriteAsync(ObexReader.Header(0xA0, []), token);
                if (packet.Code == 0x81) return;
            }
            else if (packet.Code is 0x02 or 0x82)
            {
                if (++parts > 64) throw new InvalidDataException();
                foreach (var field in ObexReader.Headers(packet.Data, 0))
                {
                    if (field.Id == 0x42)
                        eventReport = Encoding.ASCII.GetString(field.Value).TrimEnd('\0')
                            .Equals("x-bt/MAP-event-report", StringComparison.OrdinalIgnoreCase);
                    if (field.Id is not (0x48 or 0x49)) continue;
                    if (body.Length + field.Value.Length > 65536) throw new InvalidDataException();
                    body.Write(field.Value);
                }
                if (packet.Code == 0x02)
                {
                    await stream.WriteAsync(ObexReader.Header(0x90, []), token);
                    continue;
                }
                bool incoming = eventReport && IsIncomingSms(body);
                await stream.WriteAsync(ObexReader.Header(eventReport ? (byte)0xA0 : (byte)0xC0, []), token);
                if (incoming) newSms();
            }
            else
            {
                await stream.WriteAsync(ObexReader.Header(0xC0, []), token);
                return;
            }
            eventReport = false;
            parts = 0;
            body.SetLength(0);
        }
    }

    private static bool IsIncomingSms(MemoryStream body)
    {
        body.Position = 0;
        using var reader = XmlReader.Create(body, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536
        });
        var root = XElement.Load(reader);
        if (root.Name.LocalName != "MAP-event-report") return false;
        return root.Elements("event").Any(e =>
            (string?)e.Attribute("type") == "NewMessage" &&
            (string?)e.Attribute("msg_type") is "SMS_GSM" or "SMS_CDMA" &&
            ((string?)e.Attribute("folder") ?? "inbox").Split('/')[^1].Equals("inbox", StringComparison.OrdinalIgnoreCase));
    }
}
