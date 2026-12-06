using System.Buffers.Binary;
using System.Net.Sockets;
using SideLoad.Core;

namespace SideLoad.Device;

/// <summary>
/// Raw usbmuxd protocol (plist messages over 127.0.0.1:27015) for what the managed wrapper can't do safely:
/// reading the binary pair record, which the iPhone app needs as its "pairing file".
/// </summary>
public static class Usbmux
{
    /// <summary>The pair record for a device (the same thing SideStore calls the pairing file), with "UDID" added.</summary>
    public static byte[] ReadPairingFile(string udid)
    {
        var reply = Request(new Dictionary<string, object>
        {
            ["MessageType"] = "ReadPairRecord",
            ["PairRecordID"] = udid,
            ["ClientVersionString"] = "SideLoad",
            ["ProgName"] = "SideLoad",
            ["kLibUSBMuxVersion"] = 3L,
        });
        var data = reply.Data("PairRecordData")
                   ?? throw new UserException("This computer isn't paired with the iPhone. Unlock the iPhone and confirm “Trust”.");
        var record = Plist.ParseDict(data);
        record["UDID"] = udid;
        return Plist.ToXmlBytes(record);
    }

    private static Dictionary<string, object> Request(Dictionary<string, object> message)
    {
        using var client = new TcpClient();
        client.ReceiveTimeout = client.SendTimeout = 5000;
        client.Connect("127.0.0.1", 27015);
        using var s = client.GetStream();

        var body = Plist.ToXmlBytes(message);
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0), (uint)(16 + body.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 1);   // version: plist
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 8);   // message: plist
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 1);  // tag
        s.Write(header);
        s.Write(body);

        var head = ReadExactly(s, 16);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(head);
        if (length < 16 || length > 4 * 1024 * 1024) throw new UserException("usbmuxd returned an invalid response.");
        var reply = Plist.ParseDict(ReadExactly(s, (int)length - 16));
        if (reply.Str("MessageType") == "Result" && reply.Int("Number") is long n && n != 0)
            throw new UserException($"usbmuxd rejected the request ({n}). Is the iPhone paired with this computer?");
        return reply;
    }

    private static byte[] ReadExactly(NetworkStream s, int count)
    {
        var buf = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buf, read, count - read);
            if (n <= 0) throw new UserException("usbmuxd closed the connection.");
            read += n;
        }
        return buf;
    }
}
