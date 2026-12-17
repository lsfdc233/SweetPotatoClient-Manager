using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SweetPotatoManager.Services.Updates;

namespace SweetPotatoManager.Services;

internal sealed record HomeServer(string Name, string Address, bool Maintenance = false, string? Wiki = null)
{
    public const string ConfigName = "home-servers.json";
    public Uri? WikiPage => Uri.TryCreate(Wiki, UriKind.Absolute, out var page)
        && page.Scheme == Uri.UriSchemeHttps && page.Host.Length > 0 && page.UserInfo.Length == 0 ? page : null;

    public static bool Endpoint(string address, out string host, out int port)
    {
        host = ""; port = 25565;
        if (string.IsNullOrWhiteSpace(address) || address.Length > 255 || address.Any(char.IsWhiteSpace) ||
            address.Any(c => char.IsControl(c) || "/\\?#@%".Contains(c)) || address.StartsWith('-') || address.EndsWith(':') ||
            !Uri.TryCreate("tcp://" + address, UriKind.Absolute, out var uri) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)) return false;
        host = uri.IdnHost;
        if (uri.Port != -1) port = uri.Port;
        return port is > 0 and <= 65535;
    }

    public static HomeServer[] Read(UpdateStore store)
    {
        var file = store.Resolve(ConfigName);
        var distributed = File.Exists(file);
        if (!distributed) file = store.Resolve("servers.dat");
        if (!File.Exists(file)) return [];
        if (new FileInfo(file).Length > 4_194_304) throw new InvalidDataException("服务器列表超过 4 MB。");
        var data = File.ReadAllBytes(file);
        var entries = distributed
            ? JsonSerializer.Deserialize<List<HomeServer>>(data, JsonSerializerOptions.Web) ?? []
            : new ServerList(data).Read();
        return entries.Where(v => v != null && Endpoint(v.Address, out _, out _))
            .DistinctBy(v => v.Address, StringComparer.OrdinalIgnoreCase)
            .Select(v => string.IsNullOrWhiteSpace(v.Name) ? v with { Name = v.Address } : v).ToArray();
    }

    // Only the standard uncompressed Java Edition servers.dat is consumed. Skip icons and unknown fields.
    private sealed class ServerList(byte[] data)
    {
        private int _pos;
        private ReadOnlySpan<byte> Take(int size)
        {
            if (size < 0 || size > data.Length - _pos) throw new InvalidDataException("服务器列表不完整。");
            var bytes = data.AsSpan(_pos, size);
            _pos += size;
            return bytes;
        }
        private byte Byte() => Take(1)[0];
        private string Text() => Encoding.UTF8.GetString(Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2))));
        private int Count()
        {
            var count = BinaryPrimitives.ReadInt32BigEndian(Take(4));
            return count is >= 0 and <= 4194304 ? count : throw new InvalidDataException();
        }

        public List<HomeServer> Read()
        {
            List<HomeServer> result = [];
            if (Byte() != 10) throw new InvalidDataException("无法识别 servers.dat");
            Text();
            while (Byte() is var tag && tag != 0)
            {
                if (Text() != "servers" || tag != 9) { Skip(tag, 0); continue; }
                var type = Byte();
                int count = Count();
                if (count > 4096 || count > 0 && type != 10) throw new InvalidDataException();
                for (int i = 0; i < count; i++)
                {
                    string name = "", ip = "";
                    bool hidden = false;
                    while (Byte() is var field && field != 0)
                    {
                        var key = Text();
                        if (field == 8 && key == "name") name = Text();
                        else if (field == 8 && key == "ip") ip = Text();
                        else if (field == 1 && key == "hidden") hidden = Byte() != 0;
                        else Skip(field, 0);
                    }
                    if (!hidden) result.Add(new(name, ip.Trim()));
                }
                break;
            }
            return result;
        }

        private void Skip(int type, int depth)
        {
            if (depth > 16) throw new InvalidDataException();
            switch (type)
            {
                case 1: Take(1); break;
                case 2: Take(2); break;
                case 3 or 5: Take(4); break;
                case 4 or 6: Take(8); break;
                case 7 or 11 or 12: Take(Count() * (type == 7 ? 1 : type == 11 ? 4 : 8)); break;
                case 8: Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2))); break;
                case 9:
                    var child = Byte();
                    for (var n = Count(); n > 0; n--) Skip(child, depth + 1);
                    break;
                case 10:
                    while (Byte() is var tag && tag != 0) { Text(); Skip(tag, depth + 1); }
                    break;
                default: throw new InvalidDataException();
            }
        }
    }

    public async Task<string> StatusAsync(CancellationToken ct)
    {
        if (Maintenance) return "维护中";
        if (!Endpoint(Address, out var host, out var port)) return "地址无效";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var token = timeout.Token;
        using var client = new TcpClient();
        var watch = Stopwatch.StartNew();
        await client.ConnectAsync(host, port, token);
        using var stream = client.GetStream();
        // Java Edition 1.21.1 server list status request. BinaryWriter strings use a VarInt byte length.
        using var message = new MemoryStream();
        using var writer = new BinaryWriter(message, Encoding.UTF8);
        writer.Write((byte)0);
        writer.Write7BitEncodedInt(767);
        writer.Write(host);
        writer.Write(BinaryPrimitives.ReverseEndianness((ushort)port));
        writer.Write((byte)1);
        using var request = new MemoryStream();
        using var packet = new BinaryWriter(request);
        packet.Write7BitEncodedInt((int)message.Length);
        packet.Write(message.ToArray());
        packet.Write((byte)1); packet.Write((byte)0);
        await stream.WriteAsync(request.ToArray(), token);
        var header = new byte[1];
        var length = 0;
        for (int shift = 0; shift <= 14; shift += 7)
        {
            await stream.ReadExactlyAsync(header, token);
            length |= (header[0] & 127) << shift;
            if (header[0] < 128) break;
        }
        if (header[0] >= 128 || length is < 3 or > 1048576) throw new InvalidDataException();
        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer, token);
        watch.Stop();
        using var reader = new BinaryReader(new MemoryStream(buffer));
        if (reader.Read7BitEncodedInt() != 0) throw new InvalidDataException();
        var size = reader.Read7BitEncodedInt();
        if (size != length - reader.BaseStream.Position) throw new InvalidDataException();
        using var status = JsonDocument.Parse(buffer.AsMemory(length - size));
        var players = status.RootElement.TryGetProperty("players", out var p) &&
            p.TryGetProperty("online", out var online) && p.TryGetProperty("max", out var max)
            ? $"{online.GetInt32()} / {max.GetInt32()} 人" : "在线";
        return $"{players} · 响应 {watch.ElapsedMilliseconds} ms";
    }
}
