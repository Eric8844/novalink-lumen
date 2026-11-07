using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NovaLink.Lumen.Services.Servers;

/// <summary>
/// 服务器查询服务：Java 版 Server List Ping（TCP + VarInt 协议）、局域网世界发现（UDP 4445 组播）、
/// 可选的完整玩家列表（Minecraft Query，需要服务端开启 enable-query）。
/// 所有方法都把网络失败收敛成状态对象返回，绝不把异常抛给界面线程——离线/超时在服务器世界里是常态。
/// </summary>
public sealed class ServerBrowserService
{
    private const string LogArea = "servers";

    /// <summary>1.21 使用的状态协议号；服务端只把它当版本提示，不会因为这个数字拒绝连接。</summary>
    private const int StatusProtocol = 767;

    private const int DefaultTimeoutMs = 5000;
    private const int LanPort = 4445;
    private const int MaxPacketBytes = 8 * 1024 * 1024;

    /// <summary>Minecraft 局域网广播使用的组播地址（1.6 之后固定为 224.0.2.60:4445）。</summary>
    private static readonly IPAddress LanGroup = IPAddress.Parse("224.0.2.60");

    /// <summary>MOTD 里的 §x 颜色/样式控制符，展示前统一清掉。</summary>
    private static readonly Regex FormattingCode = new("§.", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    /// <summary>共享实例（服务内部没有可变状态，页面与后台任务可以同时用）。</summary>
    public static ServerBrowserService Shared { get; } = new();

    /// <summary>内置推荐服务器清单。</summary>
    public IReadOnlyList<RecommendedServer> Recommended => RecommendedServers.All;

    // ---------------------------------------------------------------- SLP

    /// <summary>
    /// 查询一台服务器的状态：先走 status 请求拿版本/人数/MOTD，再发一个 ping 包量真实 RTT。
    /// 任何失败都返回 <see cref="ServerStatus"/>（State 为超时/离线），不抛异常。
    /// </summary>
    public async Task<ServerStatus> PingAsync(ServerAddress address, int timeoutMs = DefaultTimeoutMs, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var token = cts.Token;

        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(address.Host, address.Port, token).ConfigureAwait(false);
            using var stream = client.GetStream();

            // handshake：协议号 + 主机名 + 端口 + nextState=1(status)
            var handshake = new MemoryStream();
            WriteVarInt(handshake, 0x00);
            WriteVarInt(handshake, StatusProtocol);
            WriteString(handshake, address.Host);
            WriteUInt16(handshake, (ushort)address.Port);
            WriteVarInt(handshake, 1);
            await WritePacketAsync(stream, handshake.ToArray(), token).ConfigureAwait(false);

            // status request：空包体的 0x00
            await WritePacketAsync(stream, new byte[] { 0x00 }, token).ConfigureAwait(false);

            var response = await ReadPacketAsync(stream, token).ConfigureAwait(false);
            var json = ReadStatusJson(response);

            // ping：包体是一个 8 字节 long，服务端原样回传，用它算真实往返延迟。
            int? latency = null;
            try
            {
                var ping = new MemoryStream();
                WriteVarInt(ping, 0x01);
                var stamp = new byte[8];
                BinaryPrimitives.WriteInt64BigEndian(stamp, Stopwatch.GetTimestamp());
                ping.Write(stamp);
                var sentAt = Stopwatch.GetTimestamp();
                await WritePacketAsync(stream, ping.ToArray(), token).ConfigureAwait(false);
                await ReadPacketAsync(stream, token).ConfigureAwait(false);
                latency = (int)Math.Round(Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds);
            }
            catch (Exception)
            {
                // 有些代理只实现 status 不实现 ping；延迟留空，其余信息仍然可用。
            }

            return BuildStatus(address, json, latency);
        }
        catch (OperationCanceledException)
        {
            return Failed(address, ServerPingState.Timeout, "连接超时（" + timeoutMs + " ms）");
        }
        catch (SocketException ex)
        {
            return Failed(address, ServerPingState.Offline, ex.Message);
        }
        catch (Exception ex)
        {
            return Failed(address, ServerPingState.Error, ex.Message);
        }
    }

    /// <summary>并发查询一组服务器（最多 6 条连接同时进行，顺序与输入一致）。</summary>
    public async Task<IReadOnlyList<ServerStatus>> PingManyAsync(
        IEnumerable<ServerAddress> addresses,
        int timeoutMs = 4000,
        CancellationToken ct = default)
    {
        var list = addresses
            .Where(a => !string.IsNullOrWhiteSpace(a.Host))
            .ToList();
        if (list.Count == 0) return Array.Empty<ServerStatus>();

        using var gate = new SemaphoreSlim(Math.Clamp(list.Count, 1, 6));
        var tasks = list.Select(async address =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await PingAsync(address, timeoutMs, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>并发查询内置推荐列表。</summary>
    public Task<IReadOnlyList<ServerStatus>> PingRecommendedAsync(int timeoutMs = 4000, CancellationToken ct = default)
        => PingManyAsync(RecommendedServers.All.Select(x => x.Address), timeoutMs, ct);

    // ------------------------------------------------------------- 局域网

    /// <summary>
    /// 在 4445 端口监听 Minecraft 局域网广播，同时向组播地址与 255.255.255.255 各发一次探测。
    /// 收集窗口默认 4 秒；4445 被正在运行的 Minecraft 客户端占用时返回空列表（不抛异常）。
    /// </summary>
    public async Task<IReadOnlyList<LanServer>> DiscoverLanAsync(int windowMs = 4000, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Clamp(windowMs, 800, 15000));
        var token = cts.Token;

        var found = new Dictionary<string, LanServer>(StringComparer.OrdinalIgnoreCase);
        UdpClient? listener = null;
        try
        {
            listener = new UdpClient();
            listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Client.Bind(new IPEndPoint(IPAddress.Any, LanPort));
            listener.JoinMulticastGroup(LanGroup);
        }
        catch (Exception ex)
        {
            listener?.Dispose();
            AppLog.Warn(LogArea, "监听 4445 端口失败（可能已被 Minecraft 客户端占用）：" + ex.Message);
            return Array.Empty<LanServer>();
        }

        if (listener is null) return Array.Empty<LanServer>();

        try
        {
            try
            {
                using var probe = new UdpClient { EnableBroadcast = true };
                var payload = Encoding.UTF8.GetBytes("[MOTD]NovaLink Lumen[/MOTD]");
                // 组播与广播各发一次；发不出去也不影响被动接收。
                try { await probe.SendAsync(payload, payload.Length, new IPEndPoint(LanGroup, LanPort)).ConfigureAwait(false); }
                catch (Exception ex) { AppLog.Warn(LogArea, "发送组播探测失败：" + ex.Message); }
                try { await probe.SendAsync(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, LanPort)).ConfigureAwait(false); }
                catch (Exception ex) { AppLog.Warn(LogArea, "发送广播探测失败：" + ex.Message); }
            }
            catch (Exception ex)
            {
                AppLog.Warn(LogArea, "创建局域网探测套接字失败：" + ex.Message);
            }

            while (!token.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await listener.ReceiveAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { continue; }
                catch (Exception) { continue; }

                try
                {
                    var text = Encoding.UTF8.GetString(result.Buffer);
                    if (!TryParseLanBroadcast(text, out var motd, out var advertisedPort)) continue;
                    var address = new ServerAddress(result.RemoteEndPoint.Address.ToString(), advertisedPort);
                    found[address.Key] = new LanServer(address, motd);
                }
                catch (Exception)
                {
                    // 单个包解析失败直接跳过，不影响其余结果。
                }
            }
        }
        finally
        {
            listener.Dispose();
        }

        return found.Values
            .OrderBy(x => x.Address.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Address.Port)
            .ToList();
    }

    /// <summary>解析 <c>[MOTD]…[/MOTD][AD]端口[/AD]</c>；没有 [AD] 端口的包直接丢弃。</summary>
    private static bool TryParseLanBroadcast(string text, out string motd, out int port)
    {
        motd = "";
        port = ServerAddress.DefaultPort;
        if (string.IsNullOrEmpty(text)) return false;

        var motdStart = text.IndexOf("[MOTD]", StringComparison.OrdinalIgnoreCase);
        var motdEnd = text.IndexOf("[/MOTD]", StringComparison.OrdinalIgnoreCase);
        if (motdStart >= 0 && motdEnd > motdStart)
            motd = text[(motdStart + 6)..motdEnd].Trim();

        var adStart = text.IndexOf("[AD]", StringComparison.OrdinalIgnoreCase);
        var adEnd = text.IndexOf("[/AD]", StringComparison.OrdinalIgnoreCase);
        if (adStart < 0 || adEnd <= adStart + 4) return false;

        return int.TryParse(text[(adStart + 4)..adEnd].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
            && port > 0 && port <= 65535;
    }

    // --------------------------------------------------------------- Query

    /// <summary>
    /// Minecraft Query（UT3 协议，UDP）查询完整玩家列表。服务端没开 enable-query 时会超时，
    /// 此时返回 null——界面应退回 SLP 的 sample 玩家列表。
    /// </summary>
    public async Task<IReadOnlyList<string>?> QueryPlayersAsync(
        ServerAddress address,
        int timeoutMs = 3000,
        CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var token = cts.Token;

        try
        {
            using var udp = new UdpClient();
            udp.Connect(address.Host, address.Port);

            var session = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(session, unchecked((int)(DateTime.UtcNow.Ticks & 0x0FFFFFFF)));

            // 0xFE 0xFD 0x09 + sessionId：请求 challenge token
            var handshake = new byte[7];
            handshake[0] = 0xFE;
            handshake[1] = 0xFD;
            handshake[2] = 0x09;
            Array.Copy(session, 0, handshake, 3, 4);
            await udp.SendAsync(handshake, handshake.Length).ConfigureAwait(false);

            var reply = await udp.ReceiveAsync(token).ConfigureAwait(false);
            if (reply.Buffer.Length < 5) return null;
            if (reply.Buffer[0] != 0x09 && reply.Buffer[0] != 0x00) return null;

            var challengeText = ReadNullTerminated(reply.Buffer, 5);
            if (!int.TryParse(challengeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var challenge))
                return null;

            // 0xFE 0xFD 0x00 + sessionId + challenge + 4 字节 0（全量玩家，不分页）
            var stat = new byte[15];
            stat[0] = 0xFE;
            stat[1] = 0xFD;
            stat[2] = 0x00;
            Array.Copy(session, 0, stat, 3, 4);
            BinaryPrimitives.WriteInt32BigEndian(stat.AsSpan(7, 4), challenge);
            await udp.SendAsync(stat, stat.Length).ConfigureAwait(false);

            var statReply = await udp.ReceiveAsync(token).ConfigureAwait(false);
            if (statReply.Buffer.Length < 6 || statReply.Buffer[0] != 0x00) return null;

            var players = new List<string>();
            foreach (var (key, value) in ParseQueryPairs(statReply.Buffer, 5))
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (key.StartsWith("player_", StringComparison.OrdinalIgnoreCase)) players.Add(value);
            }
            return players;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogArea, "Query 查询 " + address.Display + " 失败（服务器可能没开 enable-query）：" + ex.Message);
            return null;
        }
    }

    private static string ReadNullTerminated(byte[] data, int start)
    {
        var end = start;
        while (end < data.Length && data[end] != 0) end++;
        return Encoding.UTF8.GetString(data, start, end - start);
    }

    private static List<(string Key, string Value)> ParseQueryPairs(byte[] data, int start)
    {
        var pairs = new List<(string, string)>();
        var index = start;
        while (index < data.Length)
        {
            var keyEnd = index;
            while (keyEnd < data.Length && data[keyEnd] != 0) keyEnd++;
            if (keyEnd >= data.Length) break;
            var key = Encoding.UTF8.GetString(data, index, keyEnd - index);
            index = keyEnd + 1;
            if (key.Length == 0) break;

            var valueEnd = index;
            while (valueEnd < data.Length && data[valueEnd] != 0) valueEnd++;
            var value = Encoding.UTF8.GetString(data, index, valueEnd - index);
            index = valueEnd + 1;
            pairs.Add((key, value));
        }
        return pairs;
    }

    // ------------------------------------------------------------- 解析辅助

    private static ServerStatus Failed(ServerAddress address, ServerPingState state, string error)
        => new(address, state, Error: error);

    private static string ReadStatusJson(byte[] packet)
    {
        var offset = 0;
        var packetId = ReadVarInt(packet, ref offset);
        if (packetId != 0x00) throw new InvalidDataException("状态响应包 id 不是 0x00：" + packetId);
        return ReadString(packet, ref offset);
    }

    private static ServerStatus BuildStatus(ServerAddress address, string json, int? latency)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var version = "";
        if (root.TryGetProperty("version", out var versionEl) && versionEl.TryGetProperty("name", out var nameEl))
            version = nameEl.GetString() ?? "";

        var online = 0;
        var max = 0;
        var players = new List<string>();
        if (root.TryGetProperty("players", out var playersEl))
        {
            if (playersEl.TryGetProperty("online", out var onlineEl) && onlineEl.TryGetInt32(out var onlineValue))
                online = onlineValue;
            if (playersEl.TryGetProperty("max", out var maxEl) && maxEl.TryGetInt32(out var maxValue))
                max = maxValue;
            if (playersEl.TryGetProperty("sample", out var sampleEl) && sampleEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sampleEl.EnumerateArray())
                {
                    var name = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var playerNameEl)
                        ? playerNameEl.GetString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(name)) players.Add(name!);
                }
            }
        }

        var motd = root.TryGetProperty("description", out var descEl) ? FlattenText(descEl) : "";
        motd = StripFormatting(motd).Trim();

        return new ServerStatus(address, ServerPingState.Online, version, motd, online, max, latency, players);
    }

    /// <summary>MOTD 的 description 既可能是字符串，也可能是 {text, extra} 树，这里递归拼回纯文本。</summary>
    private static string FlattenText(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString() ?? "";
            case JsonValueKind.Array:
            {
                var builder = new StringBuilder();
                foreach (var child in element.EnumerateArray()) builder.Append(FlattenText(child));
                return builder.ToString();
            }
            case JsonValueKind.Object:
            {
                var builder = new StringBuilder();
                if (element.TryGetProperty("text", out var textEl)) builder.Append(FlattenText(textEl));
                if (element.TryGetProperty("extra", out var extraEl)) builder.Append(FlattenText(extraEl));
                return builder.ToString();
            }
            default:
                return "";
        }
    }

    private static string StripFormatting(string text)
        => string.IsNullOrEmpty(text) ? "" : FormattingCode.Replace(text, "");

    // --------------------------------------------------------- VarInt / 封包

    private static void WriteVarInt(Stream stream, int value)
    {
        var remaining = (uint)value;
        while (remaining >= 0x80)
        {
            stream.WriteByte((byte)(remaining | 0x80));
            remaining >>= 7;
        }
        stream.WriteByte((byte)remaining);
    }

    private static int ReadVarInt(ReadOnlySpan<byte> buffer, ref int offset)
    {
        var result = 0;
        var shift = 0;
        while (true)
        {
            if (offset >= buffer.Length) throw new InvalidDataException("VarInt 数据不完整");
            var current = buffer[offset++];
            result |= (current & 0x7F) << shift;
            if ((current & 0x80) == 0) return result;
            shift += 7;
            if (shift > 35) throw new InvalidDataException("VarInt 过长");
        }
    }

    private static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[1];
        var result = 0;
        var shift = 0;
        while (true)
        {
            await stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
            result |= (buffer[0] & 0x7F) << shift;
            if ((buffer[0] & 0x80) == 0) return result;
            shift += 7;
            if (shift > 35) throw new InvalidDataException("VarInt 过长");
        }
    }

    private static void WriteString(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(stream, bytes.Length);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string ReadString(ReadOnlySpan<byte> buffer, ref int offset)
    {
        var length = ReadVarInt(buffer, ref offset);
        if (length < 0 || length > buffer.Length - offset) throw new InvalidDataException("字符串长度越界：" + length);
        var text = Encoding.UTF8.GetString(buffer.Slice(offset, length));
        offset += length;
        return text;
    }

    private static void WriteUInt16(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static async Task WritePacketAsync(Stream stream, byte[] payload, CancellationToken ct)
    {
        var frame = new MemoryStream();
        WriteVarInt(frame, payload.Length);
        frame.Write(payload, 0, payload.Length);
        var bytes = frame.ToArray();
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        var length = await ReadVarIntAsync(stream, ct).ConfigureAwait(false);
        if (length <= 0 || length > MaxPacketBytes) throw new InvalidDataException("状态包长度异常：" + length);
        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
        return buffer;
    }
}
