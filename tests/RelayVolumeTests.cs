using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal static partial class HardeningTests
{
    // Opt-in real socket transfer. Both producers and consumers have constant
    // space. Only synthetic FLV goes over loopback; no player or files needed.
    private static void TestChunkedRelayVolume()
    {
        const int size = 65536;
        const int packets = 131200;
        var sessionId = hub.GetField("RelaySessionId", Flags);
        object saved = sessionId.GetValue(null);
        var token = Guid.NewGuid().ToString("N");
        var upstream = new TcpListener(IPAddress.Loopback, 0);
        var downstream = new TcpListener(IPAddress.Loopback, 0);
        var clock = Stopwatch.StartNew();
        Exception sourceError = null, relayError = null;
        using (var finished = new ManualResetEvent(false))
        try
        {
            sessionId.SetValue(null, token);
            upstream.Start();
            downstream.Start();
            int port = ((IPEndPoint)upstream.LocalEndpoint).Port;
            var server = new Thread(delegate()
            {
                try
                {
                    using (var tcp = upstream.AcceptTcpClient())
                    using (var send = tcp.GetStream())
                    {
                        ReadRequest(send);
                        send.WriteTimeout = 30000;
                        byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: video/x-flv\r\nConnection: close\r\n\r\n");
                        send.Write(head, 0, head.Length);
                        send.Write(FlvHeader, 0, FlvHeader.Length);
                        byte[] packet = AuditMediaTag(9, 0, size - 15);
                        var pace = Stopwatch.StartNew();
                        for (int n = 0; n < packets; n++)
                        {
                            int ms = (n+1) * 220;
                            packet[0] = (byte)(n % 2 == 0 ? 9 : 8);
                            packet[11] = (byte)(packet[0] == 9 ? 0x17 : 0xaf);
                            packet[4] = (byte)(ms >> 16); packet[5] = (byte)(ms >> 8);
                            packet[6] = (byte)ms; packet[7] = (byte)(ms >> 24);
                            packet[size - 5] = (byte)n;
                            send.Write(packet, 0, size);
                            if ((n & 63) == 63)
                            {
                                int wait = (int)((n+1) * 1000L / 2048 - pace.ElapsedMilliseconds);
                                if (wait > 0) Thread.Sleep(wait);
                            }
                        }
                        if (!finished.WaitOne(12000)) throw new TimeoutException("播放器未确认最终数据");
                    }
                }
                catch (Exception ex) { sourceError = ex; }
            });
            server.IsBackground = true;
            server.Start();
            using (var player = new TcpClient("127.0.0.1", ((IPEndPoint)downstream.LocalEndpoint).Port))
            using (var peer = downstream.AcceptTcpClient())
            {
                var resolver = new FakeResolver { Port = port };
                Delegate resolve = RelayResolverFor(resolver);
                var pump = new Thread(delegate()
                {
                    try { Call("Pump", peer, "douyu", "fixture", resolve); }
                    catch (Exception ex) { relayError = ex; }
                });
                pump.IsBackground = true;
                pump.Start();
                var stream = player.GetStream();
                var request = Encoding.ASCII.GetBytes("GET /live.flv?player=potplayer&t=" + token + " HTTP/1.1\r\nHost: localhost\r\n\r\n");
                stream.Write(request, 0, request.Length);
                ReadRequest(stream);
                stream.ReadTimeout = 15000;
                long bytes = 0;
                byte[] data = new byte[size];
                using (var receive = new BufferedStream(stream, 65536))
                {
                    for (int n = -1; n < packets; n++)
                    {
                        // Back-pressure is downstream work, not missing upstream
                        // media. Hold reads past the 12-second track deadline.
                        if (n == 65536) Thread.Sleep(13000);
                        int length = ReadChunkLength(receive);
                        if (length != (n < 0 ? FlvHeader.Length : size)) throw new InvalidDataException("chunk length");
                        int offset = 0;
                        while (offset < length)
                        {
                            int count = receive.Read(data, offset, length - offset);
                            if (count <= 0) throw new EndOfStreamException();
                            offset += count;
                        }
                        if (receive.ReadByte() != 13 || receive.ReadByte() != 10) throw new InvalidDataException("chunk terminator");
                        bytes += length;
                        if (n < 0) { if (data[0] != 70 || data[1] != 76 || data[2] != 86) throw new InvalidDataException("FLV"); continue; }
                        int ms = (data[7]<<24) | (data[4]<<16) | (data[5]<<8) | data[6];
                        if (ms != (n+1)*220 || data[0] != (n % 2 == 0 ? 9 : 8) || data[length-5] != (byte)n)
                            throw new InvalidDataException("media sequence " + n);
                        if (clock.Elapsed.TotalSeconds > 300) throw new TimeoutException("relay volume test");
                    }
                }
                finished.Set();
                Check(pump.Join(12000) && server.Join(12000), "流量专项结束后回收中转和发送端");
                if (sourceError != null || relayError != null) throw new Exception("relay worker", sourceError ?? relayError);
                Check(bytes == (long)packets * size + FlvHeader.Length && bytes > (8L<<30) && resolver.Phase == 1,
                    "一条 HTTP/1.1 分块响应连续跨越 4 GiB 与 8 GiB，逐包序号和时间戳一致");
                Console.WriteLine("relay_bytes={0} tags={1} paused_ms=13000 elapsed_ms={2}", bytes, packets, clock.ElapsedMilliseconds);
            }
        }
        finally
        {
            finished.Set();
            sessionId.SetValue(null, saved);
            downstream.Stop();
            upstream.Stop();
        }
    }

    private static int ReadChunkLength(Stream input)
    {
        var text = new StringBuilder();
        for (int i = 0; i < 10; i++)
        {
            int ch = input.ReadByte();
            if (ch == 13 && input.ReadByte() == 10) return int.Parse(text.ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (ch < 0) throw new EndOfStreamException();
            text.Append((char)ch);
        }
        throw new InvalidDataException("chunk framing");
    }
}
