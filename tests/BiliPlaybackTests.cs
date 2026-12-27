using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;

internal static partial class HardeningTests
{
    private static Dictionary<string, object> BiliFixtureFormat(string format, string host)
    {
        var route = new Dictionary<string, object> { { "host", host }, { "extra", "?fixture=1" } };
        var codec = new Dictionary<string, object> { { "codec_name", "avc" }, { "base_url", "/live" },
            { "url_info", new[] { route } }, { "current_qn", 400 } };
        return new Dictionary<string, object> { { "format_name", format }, { "codec", new[] { codec } } };
    }

    private static void TestBiliPlaybackUrl()
    {
        using (var waiting = new System.Threading.ManualResetEvent(false))
        using (var second = new System.Threading.ManualResetEvent(false))
        {
            Func<string> anchor = delegate { waiting.Set(); return second.WaitOne(5000) ? "anchor" : null; };
            Func<string> title = delegate { second.Set(); return waiting.WaitOne(5000) ? "room" : null; };
            string[] pair = (string[])Call("BiliLabelPair", anchor, title, true);
            Check(pair[0] == "anchor" && pair[1] == "room", "独立标题查询并发进行，字段不会错位");
        }
        const string first = "https://cdn.bilivideo.com/stream/room.flv?quality=400";
        Check((bool)Call("IsBiliFirstAddress", first), "可经本场管道传递 B 站原生 FLV");
        foreach (string invalid in new[] { null, "", "https://127.0.0.1/r.flv", "https://cdn.bilivideo.com.evil.invalid/r.flv",
            "https://cdn.bilivideo.com/list.m3u8", "https://www.example.invalid/r.flv",
            first + "#x", first + "\n", first + new string('x', 4096), first + new string('中', 1600) })
            Check(!(bool)Call("IsBiliFirstAddress", invalid), "首个中转地址异常时回退完整解析");
        Check(!(bool)Call("IsDouyinFirstAddress", "https://video.douyincdn.com/test.flv?k=" + new string('中', 1600)),
            "发送前按 UTF-8 字节上限校验首个抖音地址");
        using (var pipe = new MemoryStream(Encoding.UTF8.GetBytes(first)))
            Check((string)Call("ReadFirstMediaAddress", pipe) == first, "首个中转地址的字节解码保留查询参数");
        var formats = new[] { BiliFixtureFormat("ts", "https://198.18.0.2"),
            BiliFixtureFormat("flv", "http://127.0.0.1"), BiliFixtureFormat("flv", "https://198.18.0.1"),
            BiliFixtureFormat("flv", "https://198.18.0.3"), BiliFixtureFormat("flv", "https://198.18.0.1") };
        var stream = new Dictionary<string, object> { { "format", formats } };
        var play = new Dictionary<string, object> { { "stream", new[] { stream } } };
        var info = new Dictionary<string, object> { { "playurl", play } };
        var data = new Dictionary<string, object> { { "playurl_info", info } };
        var root = new Dictionary<string, object> { { "data", data }, { "code", 0 } };
        Check((string)Call("BiliPlaybackUrl", root, false) == "https://198.18.0.1/live?fixture=1",
            "优先选择公网 FLV/AVC，保留签名参数");
        var candidates = (System.Collections.IList)Call("BiliPlaybackCandidates", root, true);
        Check(candidates.Count == 2, "保留不同 CDN 并去重");
        var alternative = candidates[1];
        Check((string)alternative.GetType().GetProperty("Url").GetValue(alternative, null) == "https://198.18.0.3/live?fixture=1"
            && (int)alternative.GetType().GetProperty("Quality").GetValue(alternative, null) == 400,
            "下一条线路保留 URL 和实际档位");
        stream["format"] = new[] { formats[0] };
        Check(Call("BiliPlaybackUrl", root, true) == null && Call("BiliPlaybackUrl", root, false) != null,
            "分片流走直连，不交给 FLV 中转");
        var empty = BiliFixtureFormat("flv", "https://198.18.0.4");
        ((Dictionary<string, object>[])empty["codec"])[0]["base_url"] = "/";
        stream["format"] = new[] { empty, formats[2] };
        Check((string)Call("BiliPlaybackUrl", root, true) == "https://198.18.0.1/live?fixture=1",
            "B站跳过没有媒体路径的 CDN 根目录");
        var crowded = new List<Dictionary<string, object>>();
        for (int n = 1; n <= 8; n++) crowded.Add(BiliFixtureFormat("flv", "https://198.18.1." + n));
        var exact = BiliFixtureFormat("flv", "https://198.18.1.9/");
        ((Dictionary<string, object>[])exact["codec"])[0]["current_qn"] = 10000;
        crowded.Add(exact);
        stream["format"] = crowded.ToArray();
        var ordered = (System.Collections.IList)Call("BiliCandidatesForQuality", root, true, 10000);
        Check(ordered.Count == 8 && (string)ordered[0].GetType().GetProperty("Url").GetValue(ordered[0], null)
            == "https://198.18.1.9/live?fixture=1", "B站先匹配清晰度再截取前八条线路");
        Check((string)ordered[1].GetType().GetProperty("Url").GetValue(ordered[1], null)
            == "https://198.18.1.1/live?fixture=1", "B站备用清晰度保留原有 CDN 顺序");
        var low = BiliFixtureFormat("flv", "https://198.18.1.10/");
        ((Dictionary<string, object>[])low["codec"])[0]["current_qn"] = 150;
        stream["format"] = new[] { exact, formats[2], low };
        ordered = (System.Collections.IList)Call("BiliCandidatesForQuality", root, true, 250);
        Check((int)ordered[0].GetType().GetProperty("Quality").GetValue(ordered[0], null) == 150
            && (int)ordered[1].GetType().GetProperty("Quality").GetValue(ordered[1], null) == 400,
            "B站流畅档缺失时先用更低档，再按升序回退，避免直接跳原画");
        stream["format"] = new[] { low, formats[2] };
        ordered = (System.Collections.IList)Call("BiliCandidatesForQuality", root, true, 10000);
        Check((int)ordered[0].GetType().GetProperty("Quality").GetValue(ordered[0], null) == 400,
            "B站原画档缺失时优先可用高清档");
        var lowerHls = BiliFixtureFormat("fmp4", "https://198.18.1.11/");
        ((Dictionary<string, object>[])lowerHls["codec"])[0]["current_qn"] = 150;
        var lowerTs = BiliFixtureFormat("ts", "https://198.18.1.12/");
        ((Dictionary<string, object>[])lowerTs["codec"])[0]["current_qn"] = 150;
        var hevc = BiliFixtureFormat("flv", "https://198.18.1.13/");
        var hevcCodec = ((Dictionary<string, object>[])hevc["codec"])[0];
        hevcCodec["current_qn"] = 150;
        hevcCodec["codec_name"] = "hevc";
        stream["format"] = new[] { hevc, lowerTs, lowerHls, low };
        ordered = (System.Collections.IList)Call("BiliCandidatesForQuality", root, false, 250);
        Check((string)LookupGet(ordered[0], "Format") == "flv" && (string)LookupGet(ordered[0], "Codec") == "avc"
            && (string)LookupGet(ordered[1], "Format") == "fmp4" && (string)LookupGet(ordered[2], "Format") == "ts",
            "同档回退保持 H.264 连续流优先，分片流按格式顺序候补");
        stream["format"] = new[] { hevc, exact };
        ordered = (System.Collections.IList)Call("BiliCandidatesForQuality", root, true, 250);
        Check((string)LookupGet(ordered[0], "Codec") == "avc", "缺档时不因 HEVC 更低而跨编码降级");
        stream["format"] = new[] { hevc };
        ordered = (System.Collections.IList)Call("BiliCandidatesForQuality", root, true, 250);
        Check(ordered.Count == 1 && (string)LookupGet(ordered[0], "Codec") == "hevc", "无 H.264 线路时仍允许 HEVC");
        crowded.Remove(exact);
        crowded.Add(lowerTs); crowded.Add(lowerHls);
        stream["format"] = crowded.ToArray();
        ordered = (System.Collections.IList)Call("BiliCandidatesForQuality", root, false, 250);
        var pot = (System.Collections.IList)Call("SameQualityPotCandidates", ordered);
        Check(ordered.Count == 8 && pot.Count == 2 && (int)LookupGet(pot[0], "Quality") == 150
            && (string)LookupGet(pot[0], "Format") == "fmp4" && (string)LookupGet(pot[1], "Format") == "ts",
            "直连时八条过高档位的 FLV 不会挤掉可用的低档 H.264 和同档备用线路");
        ordered = (System.Collections.IList)Call("BiliCandidatesForQuality", root, true, 250);
        Check(ordered.Count == 8 && (string)LookupGet(ordered[0], "Format") == "flv"
            && (int)LookupGet(ordered[0], "Quality") == 400, "中转仅接受 FLV，分片流不参与降档");
        root["code"] = -1;
        Check(Call("BiliPlaybackUrl", root, false) == null, "平台拒绝时交给备用解析器");
    }

    private static string ConfirmOffline(out bool offline) { offline = true; return null; }

    private static void TestStopAfterOffline()
    {
        string directory = ReviewDirectory();
        var terminal = hub.GetField("relayTerminalOffline", Flags);
        var wait = hub.GetField("relayWaitAfterOffline", Flags);
        var runtime = hub.GetField("RuntimeDir", Flags);
        var session = hub.GetField("RelaySessionId", Flags);
        object oldWait = wait.GetValue(null), oldTerminal = terminal.GetValue(null), oldRuntime = runtime.GetValue(null), oldSession = session.GetValue(null);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            runtime.SetValue(null, directory); session.SetValue(null, null);
            wait.SetValue(null, false); terminal.SetValue(null, false);
            var resolver = Delegate.CreateDelegate(hub.GetNestedType("RelayResolver", BindingFlags.NonPublic),
                typeof(HardeningTests).GetMethod("ConfirmOffline", Flags));
            listener.Start();
            foreach (string status in new[] { "200 OK", "410 Gone" })
            using (var player = new TcpClient("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port))
            {
                player.ReceiveTimeout = 3000;
                byte[] request = Encoding.ASCII.GetBytes("GET /live.flv HTTP/1.1\r\n\r\n");
                player.GetStream().Write(request, 0, request.Length);
                using (var server = listener.AcceptTcpClient()) Call("Pump", server, "bili", "fixture", resolver);
                using (var reader = new StreamReader(player.GetStream())) Check(reader.ReadLine() == "HTTP/1.1 " + status, "下播后会话响应 " + status);
                Check(File.ReadAllText(Path.Combine(directory, "bili-fixture.relay.txt")) == "OFFLINE-ENDED",
                    "终态保持供播放器和启动器消费");
            }
        }
        finally
        {
            listener.Stop(); terminal.SetValue(null, oldTerminal); wait.SetValue(null, oldWait);
            runtime.SetValue(null, oldRuntime); session.SetValue(null, oldSession);
            Directory.Delete(directory, true);
        }
    }
}
