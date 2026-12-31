using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AetherMC.Services;

public class FavoriteServer
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;

    [JsonIgnore] public bool IsOnline { get; set; }
    [JsonIgnore] public int LatencyMs { get; set; } = -1;
    [JsonIgnore] public string PlayersText { get; set; } = "";
    [JsonIgnore] public string VersionText { get; set; } = "";
    [JsonIgnore] public string MotdText { get; set; } = "";
    [JsonIgnore] public string StatusBadgeText => IsOnline ? $"{LatencyMs} ms" : (LatencyMs == -2 ? "检测中" : "离线");
    [JsonIgnore] public string StatusBadgeColor => IsOnline ? (LatencyMs < 150 ? "#10B981" : (LatencyMs < 280 ? "#F59E0B" : "#F87171")) : (LatencyMs == -2 ? "#38BDF8" : "#64748B");

    [JsonIgnore] public string SignalBar1 => IsOnline ? StatusBadgeColor : "#30888888";
    [JsonIgnore] public string SignalBar2 => IsOnline && LatencyMs < 320 ? StatusBadgeColor : "#30888888";
    [JsonIgnore] public string SignalBar3 => IsOnline && LatencyMs < 180 ? StatusBadgeColor : "#30888888";
    [JsonIgnore] public string SignalBar4 => IsOnline && LatencyMs < 95 ? StatusBadgeColor : "#30888888";
}

/// <summary>
/// Pure native Minecraft Server List Ping (SLP 1.7+ protocol over TCP VarInt).
/// Zero third-party dependencies.
/// </summary>
public static class ServerPingService
{
    public static (string Host, ushort Port) ParseAddress(string address)
    {
        var trimmed = address.Trim();
        int colon = trimmed.LastIndexOf(':');
        if (colon > 0 && ushort.TryParse(trimmed[(colon + 1)..], out ushort port))
        {
            return (trimmed[..colon], port);
        }
        return (trimmed, 25565);
    }

    public static async Task PingAsync(FavoriteServer server, int timeoutMs = 4500, CancellationToken ct = default)
    {
        var (host, port) = ParseAddress(server.Address);
        server.IsOnline = false;
        server.LatencyMs = -1;

        if (string.IsNullOrWhiteSpace(host))
        {
            server.MotdText = "服务器地址无效";
            return;
        }

        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);

            var sw = Stopwatch.StartNew();
            await client.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            int connectMs = (int)sw.ElapsedMilliseconds;

            await using var stream = client.GetStream();

            // 1. Handshake packet (ID 0x00, protocol 765, nextState = 1 Status)
            using (var hs = new MemoryStream())
            {
                WriteVarInt(hs, 0x00);
                WriteVarInt(hs, 765);
                WriteMcString(hs, host);
                hs.WriteByte((byte)(port >> 8));
                hs.WriteByte((byte)(port & 0xFF));
                WriteVarInt(hs, 1);
                await SendPacketAsync(stream, hs.ToArray(), cts.Token);
            }

            // 2. Status Request packet (ID 0x00, empty payload)
            await SendPacketAsync(stream, new byte[] { 0x00 }, cts.Token);

            // 3. Read Status Response packet
            int packetLen = await ReadVarIntAsync(stream, cts.Token);
            if (packetLen <= 0 || packetLen > 2 * 1024 * 1024)
                throw new IOException("Invalid SLP packet length");

            var packetBuf = new byte[packetLen];
            await ReadExactAsync(stream, packetBuf, cts.Token);

            int offset = 0;
            int packetId = ReadVarInt(packetBuf, ref offset);
            if (packetId != 0x00)
                throw new IOException($"Unexpected packet ID: {packetId}");

            int strLen = ReadVarInt(packetBuf, ref offset);
            string json = Encoding.UTF8.GetString(packetBuf, offset, Math.Min(strLen, packetBuf.Length - offset));

            // 4. Optional Ping packet for precise RTT
            int rttMs = connectMs;
            try
            {
                var pingSw = Stopwatch.StartNew();
                using var pingMs = new MemoryStream();
                WriteVarInt(pingMs, 0x01);
                var tsBytes = BitConverter.GetBytes(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (BitConverter.IsLittleEndian) Array.Reverse(tsBytes);
                pingMs.Write(tsBytes, 0, 8);
                await SendPacketAsync(stream, pingMs.ToArray(), cts.Token);
                _ = await ReadVarIntAsync(stream, cts.Token);
                pingSw.Stop();
                rttMs = (int)pingSw.ElapsedMilliseconds;
            }
            catch { }

            ParseSlpJson(server, json, rttMs);
        }
        catch (Exception ex)
        {
            server.IsOnline = false;
            server.LatencyMs = -1;
            server.PlayersText = "-- / --";
            server.VersionText = "";
            server.MotdText = ex is OperationCanceledException ? "连接超时" : $"无法连接: {ex.Message}";
        }
    }

    public static void ParseSlpJson(FavoriteServer server, string json, int latencyMs)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        server.IsOnline = true;
        server.LatencyMs = Math.Max(1, latencyMs);

        if (root.TryGetProperty("players", out var players))
        {
            int online = players.TryGetProperty("online", out var o) ? o.GetInt32() : 0;
            int max = players.TryGetProperty("max", out var m) ? m.GetInt32() : 0;
            server.PlayersText = $"{online} / {max}";
        }

        if (root.TryGetProperty("version", out var ver) && ver.TryGetProperty("name", out var vName))
        {
            server.VersionText = StripMcFormatting(vName.GetString() ?? "");
        }

        if (root.TryGetProperty("description", out var desc))
        {
            server.MotdText = StripMcFormatting(ExtractChatComponentText(desc)).Replace("\r", "").Replace("\n", "  ").Trim();
        }
        else
        {
            server.MotdText = "Minecraft 服务器";
        }
    }

    private static string ExtractChatComponentText(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String)
            return el.GetString() ?? "";

        var sb = new StringBuilder();
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                sb.Append(t.GetString());
            if (el.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in extra.EnumerateArray())
                    sb.Append(ExtractChatComponentText(child));
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in el.EnumerateArray())
                sb.Append(ExtractChatComponentText(child));
        }
        return sb.ToString();
    }

    public static string StripMcFormatting(string input)
    {
        return Regex.Replace(input, @"§[0-9a-fk-orA-FK-OR]", "").Trim();
    }

    private static async Task SendPacketAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        WriteVarInt(ms, payload.Length);
        ms.Write(payload, 0, payload.Length);
        var bytes = ms.ToArray();
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    private static void WriteVarInt(Stream ms, int value)
    {
        uint v = (uint)value;
        while ((v & ~0x7Fu) != 0)
        {
            ms.WriteByte((byte)((v & 0x7Fu) | 0x80u));
            v >>= 7;
        }
        ms.WriteByte((byte)v);
    }

    private static void WriteMcString(Stream ms, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        WriteVarInt(ms, bytes.Length);
        ms.Write(bytes, 0, bytes.Length);
    }

    private static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken ct)
    {
        int numRead = 0, result = 0;
        var b = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(b.AsMemory(0, 1), ct);
            if (n == 0) throw new EndOfStreamException();
            int value = b[0] & 0x7F;
            result |= value << (7 * numRead);
            numRead++;
            if (numRead > 5) throw new IOException("VarInt too big");
            if ((b[0] & 0x80) == 0) break;
        }
        return result;
    }

    private static int ReadVarInt(byte[] buf, ref int offset)
    {
        int numRead = 0, result = 0;
        while (true)
        {
            byte read = buf[offset++];
            result |= (read & 0x7F) << (7 * numRead);
            numRead++;
            if (numRead > 5) throw new IOException("VarInt too big");
            if ((read & 0x80) == 0) break;
        }
        return result;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buf, CancellationToken ct)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct);
            if (n == 0) throw new EndOfStreamException();
            total += n;
        }
    }
}
