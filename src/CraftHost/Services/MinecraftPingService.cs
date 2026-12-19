using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CraftHost.Models;

namespace CraftHost.Services;

/// <summary>Server List Ping: современный протокол (1.7+) с fallback на legacy (1.6 и ниже).</summary>
public sealed class MinecraftPingService
{
    private const int ModernProtocolVersion = 763;

    public async Task<ServerPingResult?> PingAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        if (port is < 1 or > 65535) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(2500));
        try
        {
            ServerPingResult? modern = await PingModernAsync(host, port, timeout.Token).ConfigureAwait(false);
            if (modern != null) return modern;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Пробуем legacy-протокол.
        }

        using var legacyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        legacyTimeout.CancelAfter(TimeSpan.FromMilliseconds(2000));
        try
        {
            return await PingLegacyAsync(host, port, legacyTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<ServerPingResult?> PingModernAsync(string host, int port, CancellationToken ct)
    {
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
        await using NetworkStream stream = client.GetStream();

        using (var payload = new MemoryStream())
        {
            WriteVarInt(payload, 0x00);
            WriteVarInt(payload, ModernProtocolVersion);
            WriteString(payload, host);
            Span<byte> portBytes = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(portBytes, (ushort)port);
            payload.Write(portBytes);
            WriteVarInt(payload, 1);

            using var packet = new MemoryStream();
            WriteVarInt(packet, (int)payload.Length);
            payload.Position = 0;
            payload.CopyTo(packet);
            await stream.WriteAsync(packet.ToArray(), ct).ConfigureAwait(false);
        }

        await stream.WriteAsync(new byte[] { 0x01, 0x00 }, ct).ConfigureAwait(false);

        int length = await ReadVarIntAsync(stream, ct).ConfigureAwait(false);
        if (length <= 0 || length > 2 * 1024 * 1024) return null;
        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);

        using var packetStream = new MemoryStream(data);
        int packetId = ReadVarInt(packetStream);
        if (packetId != 0) return null;
        string json = ReadString(packetStream);
        return ParseStatusJson(json);
    }

    private static ServerPingResult? ParseStatusJson(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            int online = 0, max = 0;
            if (root.TryGetProperty("players", out JsonElement players))
            {
                if (players.TryGetProperty("online", out JsonElement o) && o.TryGetInt32(out int ov)) online = ov;
                if (players.TryGetProperty("max", out JsonElement m) && m.TryGetInt32(out int mv)) max = mv;
            }

            var sample = new List<string>();
            if (players.ValueKind == JsonValueKind.Object &&
                players.TryGetProperty("sample", out JsonElement sampleEl) &&
                sampleEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in sampleEl.EnumerateArray())
                {
                    if (item.TryGetProperty("name", out JsonElement name) && name.GetString() is { Length: > 0 } s)
                        sample.Add(s);
                }
            }

            string version = root.TryGetProperty("version", out JsonElement v) && v.TryGetProperty("name", out JsonElement vn)
                ? vn.GetString() ?? ""
                : "";
            string motd = root.TryGetProperty("description", out JsonElement d) ? ExtractDescription(d) : "";
            return new ServerPingResult
            {
                OnlinePlayers = online,
                MaxPlayers = max,
                VersionName = version,
                Motd = motd,
                SamplePlayers = sample
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ExtractDescription(JsonElement element)
    {
        var sb = new StringBuilder();
        AppendDescription(element, sb, 0);
        return sb.ToString().Trim();
    }

    private static void AppendDescription(JsonElement element, StringBuilder sb, int depth)
    {
        if (depth > 8) return;
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                sb.Append(element.GetString());
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray()) AppendDescription(item, sb, depth + 1);
                break;
            case JsonValueKind.Object:
                if (element.TryGetProperty("text", out JsonElement text)) AppendDescription(text, sb, depth + 1);
                else if (element.TryGetProperty("translate", out JsonElement translate)) sb.Append(translate.GetString());
                if (element.TryGetProperty("extra", out JsonElement extra)) AppendDescription(extra, sb, depth + 1);
                break;
        }
    }

    private static async Task<ServerPingResult?> PingLegacyAsync(string host, int port, CancellationToken ct)
    {
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
        await using NetworkStream stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 0xFE, 0x01 }, ct).ConfigureAwait(false);

        byte[] buffer = new byte[4096];
        int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        if (read < 5 || buffer[0] != 0xFF) return null;

        int charCount = (buffer[1] << 8) | buffer[2];
        int byteCount = Math.Min(charCount * 2, read - 3);
        if (byteCount <= 0) return null;
        string payload = Encoding.BigEndianUnicode.GetString(buffer, 3, byteCount);
        string[] parts = payload.Split('\0');
        if (parts.Length < 6) return null;

        int.TryParse(parts[4], out int online);
        int.TryParse(parts[5], out int max);
        return new ServerPingResult
        {
            OnlinePlayers = online,
            MaxPlayers = max,
            VersionName = parts[2],
            Motd = parts[3]
        };
    }

    private static void WriteVarInt(Stream stream, int value)
    {
        uint v = unchecked((uint)value);
        do
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) b |= 0x80;
            stream.WriteByte(b);
        } while (v != 0);
    }

    private static int ReadVarInt(Stream stream)
    {
        int result = 0, shift = 0;
        for (int i = 0; i < 5; i++)
        {
            int b = stream.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
        }
        throw new InvalidDataException("Некорректный VarInt");
    }

    private static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken ct)
    {
        int result = 0, shift = 0;
        byte[] one = new byte[1];
        for (int i = 0; i < 5; i++)
        {
            await stream.ReadExactlyAsync(one, ct).ConfigureAwait(false);
            int b = one[0];
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
        }
        throw new InvalidDataException("Некорректный VarInt");
    }

    private static void WriteString(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static string ReadString(Stream stream)
    {
        int length = ReadVarInt(stream);
        if (length < 0 || length > 1024 * 1024) throw new InvalidDataException("Некорректная длина строки");
        byte[] bytes = new byte[length];
        stream.ReadExactly(bytes);
        return Encoding.UTF8.GetString(bytes);
    }
}
