using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

internal static partial class HardeningTests
{
    private static void EdgeTag(MemoryStream s, byte kind, int ts, params byte[] data)
    {
        s.Write(new byte[] { kind, 0, 0, (byte)data.Length, (byte)(ts >> 16), (byte)(ts >> 8), (byte)ts, 0, 0, 0, 0 }, 0, 11);
        s.Write(data, 0, data.Length);
        s.Write(new byte[] { 0, 0, 0, (byte)(11 + data.Length) }, 0, 4);
    }

    private static void TestRelayProbeHandoff()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        object slot = RelayPolicy("RelayStart");
        object input = null;
        try
        {
            string url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/fixture";
            var accept = listener.AcceptTcpClientAsync();
            CallPolicy(slot, "Start", url, "douyu");
            Check(accept.Wait(5000), "播放器请求到达前已经预连接");
            using (var upstream = accept.Result)
            {
                var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 17\r\n\r\nFLV0123456789tail");
                upstream.GetStream().Write(bytes, 0, bytes.Length);
                input = CallPolicy(slot, "Take", true);
                var stream = (Stream)CallPolicy(input, "Open", new object[] { null });
                byte[] header = new byte[13];
                Check(stream.Read(header, 0, 13) == 13, "探测完整响应头");
                CallPolicy(input, "Remember", header);
                Check((bool)CallPolicy(slot, "ReturnProbe", input), "短探测归还连接");
                Check(ReferenceEquals(CallPolicy(slot, "Take", true), input), "正片接管原流");
                var next = (Stream)CallPolicy(input, "Open", new object[] { null });
                using (var reader = new StreamReader(next))
                    Check(reader.ReadToEnd() == "FLV0123456789tail", "前缀与剩余字节无缝拼接");
                Check(!(bool)CallPolicy(slot, "ReturnProbe", input) && CallPolicy(slot, "Take", true) == null,
                    "同一前缀不能二次出借");
            }
        }
        finally
        {
            if (input != null) ((IDisposable)input).Dispose();
            ((IDisposable)slot).Dispose();
            listener.Stop();
        }
    }

    private static void TestLiveEdge()
    {
        Check((string)Call("ParseLag", "v1 100 19 3 4100\n", 102L, 19, 3L) == "4.1 秒", "有效样本");
        foreach (var line in new[] { "v1 99 19 3 4100\n", "v1 103 18 3 4100\n", "v1 103 19 2 4100\n",
            "v1 103 19 3 4100", "v1 103 19 3 -1\n", "v1 105 19 3 4100\n" })
            Check((string)Call("ParseLag", line, 103L, 19, 3L) == "—", "拒绝过期、错场和残缺样本");
        var s = new MemoryStream();
        s.Write(new byte[] { 70, 76, 86, 1, 5, 0, 0, 0, 9, 0, 0, 0, 0 }, 0, 13);
        EdgeTag(s, 9, 0, 23, 0, 0, 0, 0, 1, 66, 0, 30, 255, 225, 0, 4, 103, 66, 0, 30, 1, 0, 2, 104, 1);
        EdgeTag(s, 8, 0, 175, 0, 18, 16);
        int cut = (int)s.Position;
        for (int ts = 0; ts <= 4000; ts += 100)
        {
            bool key = ts % 2000 == 0;
            EdgeTag(s, 9, ts, (byte)(key ? 23 : 39), 1, 0, 0, 0, 0, 0, 0, 2, (byte)(key ? 101 : 65), 1);
            EdgeTag(s, 8, ts, 175, 1, 7);
        }
        s.WriteByte(9);
        byte[] data = s.ToArray();
        foreach (int index in new[] { 4, 13 + 11, cut + 11 + 9, cut + 25 })
        {
            byte[] bad = (byte[])data.Clone();
            bad[index] = 0;
            Check((int)Call("TrimLivePrefix", bad, bad.Length) == bad.Length, "不支持的输入保持原样");
        }
        Check((int)Call("TrimLivePrefix", data, cut + 25 * 44) == cut + 25 * 44, "尾部不足时保留");
        int n = (int)Call("TrimLivePrefix", data, data.Length);
        Check(n == data.Length - 20 * 44 && data[n - 1] == 9 && data[cut + 5] == 7 && data[cut + 6] == 208,
            "保留音视频头、2 秒关键帧和最后的残片");
    }
}
