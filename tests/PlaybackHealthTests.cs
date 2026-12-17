using System;
using System.Collections;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

internal static partial class HardeningTests
{
    private static object HealthFrame(long ms, long position, string mode)
    {
        var r = LookupNew("PlaybackReading");
        LookupSet(r, "At", ms); LookupSet(r, "Position", position); LookupSet(r, "Mode", mode);
        LookupSet(r, "Active", 1L); LookupSet(r, "Connection", 1L); LookupSet(r, "State", "streaming");
        LookupSet(r, "Video", 1 + ms / 40); LookupSet(r, "Bytes", 1000 + ms * 700);
        LookupSet(r, "Duration", 600000L); LookupSet(r, "Cache", 1500L);
        LookupSet(r, "VideoAge", 100L); LookupSet(r, "SentAge", 10L);
        return r;
    }

    private static long Prompt(object health, long at)
    {
        return (long)LookupCall(health, "Alert", at);
    }

    private static void TestPlaybackIncidents()
    {
        foreach (string fault in new[] { "pause", "seek", "retry", "stale", "connection", "switch", "waiting",
            "generation", "write", "duplicate", "missing", "probe", "ordinary", "clock", "disconnected" })
        {
            object health = LookupNew("PlaybackHealth");
            bool expected = fault == "ordinary" || fault == "clock" || fault == "disconnected";
            int reports = 0;
            for (long s = 0; s <= 26; s += 2)
            {
                var r = HealthFrame(s * 1000, s < 6 ? s * 1000 : fault == "clock" ? -1 : 4000, "running");
                if (fault == "disconnected" && s >= 6)
                {
                    LookupSet(r, "Active", 0L); LookupSet(r, "State", "disconnected"); LookupSet(r, "Cache", 0L);
                }
                if (s == 16)
                {
                    if (fault == "pause") LookupSet(r, "Mode", "paused");
                    if (fault == "seek") LookupSet(r, "Mode", "seeking");
                    if (fault == "retry") LookupSet(r, "Mode", "retrying");
                    if (fault == "switch") LookupSet(r, "Mode", "detached");
                    if (fault == "waiting") LookupSet(r, "State", "waiting");
                    if (fault == "write") LookupSet(r, "Writing", 3500L);
                    if (fault == "generation") LookupSet(r, "Generation", 2L);
                    if (fault == "connection") LookupSet(r, "Connection", 2L);
                    if (fault == "probe") LookupSet(r, "Active", 2L);
                    if (fault == "missing") r = null;
                    if (fault == "stale") LookupSet(r, "At", 500L);
                }
                if (fault == "duplicate") LookupSet(r, "Stamp", 42L);
                string log = (string)LookupCall(health, "Observe", false, s * 1000, r);
                if (log != null)
                {
                    reports++;
                    Check(log.Contains("issue=") && !log.Contains("http") && s == 26, "连续二十秒后才输出计数");
                }
            }
            long id = Prompt(health, 26000);
            Check((id > 0) == expected && reports == (expected ? 1 : 0), "进度停滞判定 " + fault);
            if (!expected) continue;
            Check(Prompt(health, 32000) == 0 && !(bool)LookupCall(health, "Claim", id + 1, 26000L), "过期或错误事件失效");
            Check((bool)LookupCall(health, "Claim", id, 26000L) && !(bool)LookupCall(health, "Claim", id, 26000L),
                "同一次操作只认领一次");
        }

        var replacement = LookupNew("PlaybackHealth");
        LookupCall(replacement, "Replacement", 0L);
        for (long ms = 0; ms <= 60000; ms += 2000)
        {
            LookupCall(replacement, "Observe", false, ms, HealthFrame(ms, Math.Min(4000, ms), "running"));
            Check((Prompt(replacement, ms) != 0) == (ms == 60000), "替换会话冷却一分钟");
        }
        Check((long)LookupGet(replacement, "RecoveryMs") == 4000, "连续两次进度推进才报告恢复");
    }

    private static void TestPotProgress()
    {
        foreach (long length in new long[] { 90000, 301000, 900000, 2400000 })
        {
            object h = LookupNew("PlaybackHealth");
            for (long s = 0; s <= 24; s += 2)
            {
                object r = HealthFrame(s * 1000, length - 34000 + s % 4 * 50, "running");
                LookupSet(r, "Duration", length);
                LookupCall(h, "Observe", true, s * 1000, r);
            }
            Check((long)LookupGet(h, "Tail") == 34000 && Prompt(h, 24000) == 0, "按实际总长学习滚动窗口");
            object resize = HealthFrame(26000, length - 34000, "running");
            LookupSet(resize, "Duration", length + 8000);
            LookupCall(h, "Observe", true, 26000L, resize);
            Check((long)LookupGet(h, "Tail") == -1, "窗口长度变化后重学");
        }
        foreach (string scenario in new[] { "gap", "write", "rotation", "moving", "boundary4", "boundary8", "alreadyPaused" })
        {
            object h = LookupNew("PlaybackHealth");
            bool boundary = scenario.StartsWith("boundary") || scenario == "alreadyPaused";
            bool alerted = false;
            for (long s = 0; s <= 42; s += 2)
            {
                bool paused = s >= (scenario == "alreadyPaused" ? 6 : 10);
                long pos = paused ? 599900 : 593000 + s * 600;
                object r = HealthFrame(s * 1000, scenario == "moving" && paused ? pos - s : pos, paused ? "paused" : "running");
                if (boundary) LookupSet(r, "Bytes", ((scenario == "boundary8" ? 2L : 1L) << 32) + (s - 8) * 1000000);
                if (s == 6 && !boundary)
                {
                    LookupSet(r, "State", "retrying");
                    if (scenario != "rotation") LookupSet(r, "VideoAge", 4500L);
                    if (scenario == "write") LookupSet(r, "Writing", 5200L);
                }
                LookupCall(h, "Observe", true, s * 1000, r);
                if (Prompt(h, s * 1000) > 0) alerted = true;
            }
            Check(alerted == (scenario == "gap" || scenario == "boundary4" || scenario == "boundary8"),
                "时移尾部和暂停保护 " + scenario);
        }
    }

    private static void TestPotResumeWatch()
    {
        foreach (string scenario in new[] { "recover", "no-gap", "user", "seek", "moving", "missing", "blocked", "away", "new", "probe", "no-video", "no-progress" })
        {
            object watch = LookupNew("PotResumeWatch");
            int hits = 0;
            for (long s = 0; s <= 36; s++)
            {
                bool paused = s >= 7;
                long pos = !paused ? 594000 + (scenario == "no-progress" ? 0 : s * 800) : scenario == "away" ? 598000 : 599900;
                object r = HealthFrame(s * 1000, pos, paused ? "paused" : "running");
                if (s >= 5 && s <= 10 && scenario != "no-gap")
                {
                    LookupSet(r, "State", "retrying"); LookupSet(r, "VideoAge", 3200L);
                    if (scenario == "blocked") LookupSet(r, "Writing", 5100L);
                }
                if (scenario == "new" && s >= 9) LookupSet(r, "Connection", 2L);
                if (scenario == "no-video" && s >= 11) LookupSet(r, "Video", 250L);
                if (s == 12)
                {
                    if (scenario == "seek") LookupSet(r, "Position", 520000L);
                    if (scenario == "moving") LookupSet(r, "Duration", 600050L);
                    if (scenario == "probe") LookupSet(r, "Active", 2L);
                    if (scenario == "missing") r = null;
                }
                if ((bool)LookupCall(watch, "Observe", s * 1000, r, scenario != "user" || s != 12))
                {
                    hits++;
                    Check(s == 15, "时移尾部持续暂停至少八秒并已连续复流");
                }
            }
            Check(hits == (scenario == "recover" ? 1 : 0), "无人值守恢复 " + scenario);
        }
    }

    private static void TestRelayFraming()
    {
        var id = hub.GetField("RelaySessionId", Flags);
        object saved = id.GetValue(null);
        try
        {
            object target = Call("Parse", "huya:7777", "bili");
            string token = new string('b', 32);
            LookupSet(target, "SessionId", token);
            id.SetValue(null, token);
            string url = (string)Call("PotRelayUrl", target);
            string request = "GET " + url.Substring(url.IndexOf("/live.flv", StringComparison.Ordinal)) + " HTTP/1.1";
            Check((bool)Call("RelayRequestAllowed", request) && (bool)Call("PotChunkRequest", request), "会话鉴权后才采用 PotPlayer 分块");
            Check(!(bool)Call("PotChunkRequest", request.Replace("HTTP/1.1", "HTTP/1.0"))
                && !(bool)Call("PotChunkRequest", request.Replace("player=potplayer&", ""))
                && !(bool)Call("RelayRequestAllowed", request.Replace(token, new string('c', 32))), "旧协议与错误令牌不进入分块路径");
        }
        finally { id.SetValue(null, saved); }

        foreach (bool chunks in new[] { true, false })
        using (var bytes = new MemoryStream())
        {
            object flow = LookupNew("RelayFlow");
            LookupSet(flow, "Id", 7L);
            Type body = LookupType("RelayBody");
            object writer = Activator.CreateInstance(body, ReviewInstance, null, new object[] { bytes, chunks, flow }, null);
            LookupCall(writer, "Headers");
            LookupCall(writer, "Send", Encoding.ASCII.GetBytes("FLV"), false);
            LookupCall(writer, "Send", new byte[0], false);
            LookupCall(writer, "Send", Encoding.ASCII.GetBytes("1234567890123456"), true);
            LookupCall(writer, "Finish");
            string[] parts = Encoding.ASCII.GetString(bytes.ToArray()).Split(new[] { "\r\n\r\n" }, 2, StringSplitOptions.None);
            Check(parts[0].Contains("Transfer-Encoding: chunked") == chunks &&
                parts[1] == (chunks ? "3\r\nFLV\r\n10\r\n1234567890123456\r\n0\r\n\r\n" : "FLV1234567890123456"), "传输格式及结束块");
            long now = (long)Call("PlaybackMs");
            string raw = (string)LookupCall(flow, "Frame", now, 1);
            object reading = Call("ParseRelayFlow", raw, now);
            Check((long)LookupGet(reading, "Video") == 1 && (long)LookupGet(reading, "Bytes") == 19, "流量不含 HTTP 帧");
            Check(Call("ParseRelayFlow", raw, now + 2100) == null && Call("ParseRelayFlow", raw.Trim(), now) == null, "截断和陈旧数据无效");
            LookupCall(flow, "Begin", now, true);
            object pending = Call("ParseRelayFlow", LookupCall(flow, "Frame", now + 1100, 1), now + 1100);
            Check((long)LookupGet(pending, "Writing") == 1100, "写入阻塞期间可以读取计数");
            LookupCall(flow, "Complete", now + 15000, 0, "timeout");
            object failed = Call("ParseRelayFlow", LookupCall(flow, "Frame", now + 15000, 0), now + 15000);
            Check((long)LookupGet(failed, "Timeouts") == 1 && (long)LookupGet(failed, "MaxWrite") == 15000, "写入超时和最长耗时");
        }
    }

    private static void TestRelayChannel()
    {
        var type = LookupType("RelayChannel");
        string id = Guid.NewGuid().ToString("N");
        object owner = LookupNew("RelayOutputOwnership");
        using (var channel = (IDisposable)Activator.CreateInstance(type, ReviewInstance, null, new object[] { id }, null))
        {
            long one = (long)LookupCall(owner, "Attach");
            object output = LookupCall(owner, "Counters", one);
            long now = (long)Call("PlaybackMs");
            LookupCall(output, "Begin", now, true);
            LookupCall(output, "Complete", now, 80, null);
            LookupCall(channel, "Write", owner, now);
            object frame = Call("ReadRelayFlow", id);
            Check(frame != null && (long)LookupGet(frame, "Video") == 1 && (long)LookupGet(frame, "Bytes") == 80
                && (string)LookupGet(frame, "State") == "streaming", "只有本次会话可获取中转内存计数");
            Check(Call("ReadRelayFlow", Guid.NewGuid().ToString("N")) == null, "其他会话不混用中转数据");
            long probe = (long)LookupCall(owner, "Attach");
            LookupCall(channel, "Write", owner, now);
            Check(Call("ReadRelayFlow", id) == null, "播放器同时探测多条连接时暂停判定");
            LookupCall(owner, "Detach", probe);
            LookupCall(channel, "Write", owner, now);
            Check((long)LookupGet(Call("ReadRelayFlow", id), "Connection") == one, "探测结束后恢复主连接");
            LookupCall(owner, "Detach", one);
            LookupCall(channel, "Write", owner, now);
            Check((bool)LookupGet(Call("ReadRelayFlow", id), "Disconnected"), "回报断开原因");
        }
        Check(Call("ReadRelayFlow", id) == null, "中转退出后共享计数自动释放");
    }

    private static void TestTelemetryAndOptions()
    {
        string directory = ReviewDirectory(), path = Path.Combine(directory, "synthetic");
        try
        {
            string metrics = "v3 101 42 1 0 3 1.234 playing 13000 running 4\n";
            File.WriteAllText(path + ".metrics0", metrics);
            var reading = LookupNew("PlaybackReading");
            Check((bool)Call("ReadMpvClock", reading, path, 42, 102L)
                && (long)LookupGet(reading, "Generation") == 4 && (long)LookupGet(reading, "Position") == 13000
                && (long)LookupGet(reading, "Cache") == 1234, "mpv v3 独立读取代际、缓存、位置");
            Check(!(bool)Call("ReadMpvClock", reading, path, 43, 102L)
                && !(bool)Call("ReadMpvClock", reading, path, 42, 107L), "身份错误和过期样本无效");
            File.WriteAllText(path + ".metrics0", metrics.Replace("13000", "-").Replace("running", "idle"));
            Check((bool)Call("ReadMpvClock", reading, path, 42, 102L) && (long)LookupGet(reading, "Position") < 0,
                "缺失时钟不同于零位置");
            File.WriteAllText(path + ".metrics0", metrics.Replace("13000", "unknown"));
            Check(!(bool)Call("ReadMpvClock", reading, path, 42, 102L), "坏时钟不得触发恢复");
        }
        finally { Directory.Delete(directory, true); }

        object original = Call("Parse", "bili:7777", "bili");
        Check(!(bool)LookupGet(original, "Economical") && !(bool)LookupGet(original, "PotResume"), "两项新选项默认关闭");
        LookupSet(original, "Quality", "high"); LookupSet(original, "BufferMode", "stable");
        LookupSet(original, "MpvEnhancement", "high"); LookupSet(original, "DanmakuMode", "off");
        LookupSet(original, "Economical", true); LookupSet(original, "SessionId", new string('a', 32));
        object copy = Call("ReplacementTarget", original, 5000L);
        string args = (string)Call("MpvBufferArgs", copy);
        Check(args.Contains("--hwdec=auto-safe") && args.Contains("--scale=bilinear") && args.Contains("--video-sync=audio")
            && args.Contains("--cache-secs=15") && !args.Contains("--profile=high-quality"), "省资源保留硬解、音频时钟与缓存档");
        Check((string)LookupGet(copy, "MpvEnhancement") == "high" && (string)LookupGet(copy, "Quality") == "high"
            && (string)LookupGet(copy, "DanmakuMode") == "off" && (string)LookupGet(copy, "SessionId") != (string)LookupGet(original, "SessionId"),
            "重开沿用原选项且生成新会话");
    }

    private static void TestHealthWorkbench()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            object ui = form.Tag;
            var enhance = (ComboBox)WorkbenchField(form, "enhanceBox");
            var pot = (ComboBox)WorkbenchFind(form, "workbenchPotResume");
            string config = Path.Combine(Path.GetDirectoryName((string)hub.GetField("Favorites", Flags).GetValue(null)), "danmaku.json");
            string before = File.Exists(config) ? File.ReadAllText(config) : "";
            Check(pot.SelectedIndex == 0 && enhance.SelectedIndex < 3, "恢复和省资源默认为关闭");
            enhance.SelectedIndex = 3;
            pot.SelectedIndex = 1;
            WorkbenchShowPage(form, "players");
            LookupCall(ui, "RefreshWorkbenchSavedPreferences");
            Check(((ComboBox)WorkbenchFind(form, "workbenchPlayerEnhance")).SelectedIndex == 3 && pot.SelectedIndex == 1,
                "切页和设置刷新保留本次选择");
            Check((File.Exists(config) ? File.ReadAllText(config) : "") == before, "临时选项不写入个人偏好");

            IList sessions = (IList)LookupGet(ui, "sessions");
            object target = Call("Parse", "huya:7777", "bili");
            LookupSet(target, "Relayed", true);
            LookupSet(target, "SessionId", new string('f', 32));
            object session = NewWorkbenchSession(LookupType("PlaybackSession"), target, "potplayer", false);
            sessions.Add(NewWorkbenchSession(LookupType("PlaybackSession"), Call("Parse", "bili:7777", "bili"), "mpv", false));
            sessions.Add(session);
            object health = LookupGet(session, "Health");
            long start = (long)Call("PlaybackMs") - 34000;
            for (long s = 0; s <= 34; s += 2)
            {
                long ms = start + s * 1000;
                var r = HealthFrame(ms, Math.Min(s * 1000, 8000), s < 8 ? "running" : "paused");
                if (s == 6) { LookupSet(r, "State", "retrying"); LookupSet(r, "VideoAge", 5000L); }
                LookupCall(health, "Observe", true, ms, r);
            }
            var list = (ListView)WorkbenchFind(form, "workbenchSessions");
            IntPtr handle = list.Handle;
            LookupCall(ui, "RefreshSessions");
            Check(WorkbenchActive(WorkbenchFind(form, "workbenchHealthLink")) && list.Items[1].SubItems[2].Text == "播放异常",
                "非首行异常出现底部入口");
            LookupCall(ui, "ShowFirstAlert");
            Control recover = WorkbenchFind(form, "workbenchRecoverPlayer");
            Control ignore = WorkbenchFind(form, "workbenchIgnorePlayer");
            Check(ReferenceEquals(LookupCall(ui, "SelectedPlaybackSession"), session) && WorkbenchActive(recover)
                && ignore.Text == "保持暂停" && recover.Right <= ignore.Left && ignore.Bottom <= list.Top,
                "定位异常会话并提供互不重叠的恢复与保持暂停按钮");
            LookupCall(ui, "ResolveAlert", false);
            Check(!WorkbenchActive(recover) && !WorkbenchActive(WorkbenchFind(form, "workbenchHealthLink"))
                && !(bool)LookupGet(session, "UserStopped") && sessions.Count == 2, "保持暂停不关闭也不重开");
        });
    }

    private static void TestWideComposition()
    {
        var assembly = hub.Assembly;
        Type composition = assembly.GetType("DanmakuComposition", true);
        Type renderer = assembly.GetType("DanmakuRenderer", true);
        object config = Activator.CreateInstance(assembly.GetType("DanmakuConfig", true), true);
        using (var engine = (IDisposable)Activator.CreateInstance(renderer, new[] { config }))
        {
            const int width = 17013;
            var message = Activator.CreateInstance(assembly.GetType("FlyingDanmaku", true), true);
            LookupSet(message, "VisualWidth", (float)width);
            LookupSet(message, "Height", 16f);
            var source = new Bitmap(width, 16);
            using (Graphics g = Graphics.FromImage(source)) g.Clear(Color.Coral);
            for (int i = 2048; i < width; i += 2048) source.SetPixel(i - 3, 6, Color.Blue);
            var handle = Activator.CreateInstance(assembly.GetType("SharedBitmap", true), ReviewInstance, null, new object[] { source }, null);
            LookupSet(message, "Handle", handle);
            try
            {
                int total = (int)LookupCall(renderer, "CompositionWidth", message);
                int x = 0;
                for (int i = 0; x < total; i++)
                {
                    var tile = (Rectangle)LookupCall(composition, "TileBounds", total, i, 22);
                    Check(tile.X == x && tile.Width <= 2048 && tile.Width > 0, "超宽弹幕各块连续且不超过单面上限");
                    using (var bitmap = (Bitmap)LookupCall(engine, "RenderCompositionTile", message, tile))
                    {
                        int first = i == 0 ? 3 : 0;
                        var pixel = bitmap.GetPixel(first, 9);
                        Check(bitmap.Width == tile.Width && (i == 0 ? pixel.R > pixel.B : pixel.B > pixel.R),
                            "分块起点像素及颜色与原图一致");
                    }
                    x = tile.Right;
                }
                Check(x == total && total == width + 6, "分块无缝覆盖内容与外边距");
            }
            finally { LookupCall(handle, "DropFromCache"); }
        }
    }
}
