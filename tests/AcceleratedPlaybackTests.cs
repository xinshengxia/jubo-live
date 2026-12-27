using System;
using System.Reflection;
using System.Diagnostics;
using System.Threading;

internal static partial class HardeningTests
{
    // Drive the installed timeline at 50 audio and 25 video tags per media
    // second. Only timestamps and tag metadata are simulated, no wall sleeps.
    private static void TestEightHourTimeline()
    {
        var clock = Stopwatch.StartNew();
        object timeline = LookupNew("RelayTimeline");
        var accept = (Func<byte[], bool>)Delegate.CreateDelegate(typeof(Func<byte[], bool>), timeline, "Accept");
        var set = (Action<byte[], long>)Delegate.CreateDelegate(typeof(Action<byte[], long>),
            hub.GetMethod("SetFlvTagTimestamp", Flags));
        var get = (Func<byte[], int>)Delegate.CreateDelegate(typeof(Func<byte[], int>),
            hub.GetMethod("FlvTagTimestamp", Flags));
        byte[] audio = AuditMediaTag(8, 0, 4), video = VideoTag(0, 1);
        audio[11] = 0xaf;
        int lastAudio = -1, lastVideo = -1, resets = 0, tags = 0;
        for (int ms = 0; ms < 28800000; ms += 20)
        {
            bool reset = ms >= 18000000 && ms % 60000 == 0;
            int raw = ms < 18000000 ? ms + 5000 : ms % 60000;
            if (reset) { LookupCall(timeline, "BeginReconnect"); resets++; }
            if (ms % 40 == 0)
            {
                set(video, raw);
                if (!accept(video) || get(video) <= lastVideo) throw new Exception("视频时钟未前进 " + ms);
                lastVideo = get(video);
                tags++;
            }
            if (reset)
            {
                set(audio, 59980);
                if (accept(audio)) throw new Exception("旧音频尾包误进入新连接 " + ms);
            }
            set(audio, raw);
            if (!accept(audio) || get(audio) <= lastAudio) throw new Exception("音频时钟未前进 " + ms);
            lastAudio = get(audio);
            if (lastAudio - lastVideo != ms % 40) throw new Exception("音视频偏移异常 " + ms);
            tags++;
        }
        Check(tags == 2160000 && resets == 180 && lastAudio == 28800000 - 20 + 5000 - resets * 19,
            "八小时媒体时间与 24 位时间戳边界，216 万个标签");
        Check((long)LookupGet(timeline, "Corrections") == resets && (long)LookupGet(timeline, "DiscardedEpochTail") == resets
            && !(bool)LookupGet(timeline, "Exhausted"), "180 次重连只修正 180 次，逐次丢弃跨代音频尾包");
        Console.WriteLine("media_ms=28800000 tags={0} resets={1} elapsed_ms={2}", tags, resets, clock.ElapsedMilliseconds);
    }

    private static void TestLongPlaybackHealth()
    {
        object monitor = LookupNew("PlaybackHealth");
        int incidents = 0, restored = 0;
        // 48 cycles: frozen output, interrupted delivery, user pause, seeking,
        // then fully healthy samples. Feed production monotonic times directly.
        for (long s = 0; s <= 28800; s += 2)
        {
            long phase = s % 600;
            bool stuck = phase >= 10 && phase < 40;
            bool disconnected = phase >= 180 && phase < 212;
            bool paused = phase >= 300 && phase < 420;
            long pos = stuck ? 8 : disconnected ? 178 : paused ? 298 : phase;
            if (phase == 40) pos = 10;
            if (phase == 42) pos = 12;
            if (phase == 212) pos = 180;
            if (phase == 214) pos = 182;
            long now = 1000 * s;
            object r = HealthFrame(now, 1000 * pos, paused ? "paused" : phase == 460 ? "seeking" : "running");
            LookupSet(r, "Bytes", s << 20);
            if (disconnected)
            {
                LookupSet(r, "State", "disconnected"); LookupSet(r, "Active", 0L); LookupSet(r, "Cache", 0L);
            }
            string line = (string)LookupCall(monitor, "Observe", false, now, phase == 500 ? null : r);
            if (line != null && line.Contains("issue="))
            {
                if (phase != 30 && phase != 200) throw new Exception("误报 " + s);
                incidents++;
            }
            if (line != null && line.Contains("recovery_ms="))
            {
                if (phase != 42 && phase != 214) throw new Exception("恢复未二次确认 " + s);
                restored++;
            }
            if (!disconnected && !stuck && Prompt(monitor, now) != 0) throw new Exception("旧警告未清空 " + s);
        }
        Check(incidents == 96 && restored == 96, "八小时模拟进度，96 次故障和恢复，主动暂停、回看及空采样均不误报");
        TestTrackTransitions();
        TestSampleWindow();
    }

    private static void TestSampleWindow()
    {
        object trace = LookupNew("PlaybackTrace");
        for (long s = 0; s <= 50; s++)
            LookupCall(trace, "Record", s * 1000, HealthFrame(s * 1000, s * 10, "running"), false);
        string before = (string)LookupCall(trace, "Before", 50000L);
        Check(before.Contains("-30000:running/p200/") && !before.Contains("/p190/") && !before.Contains("/b"),
            "直连保留三十秒，缺少中转时不伪造计数");
        LookupCall(trace, "Mark", 50000L, "abc123");
        string post = (string)LookupCall(trace, "Record", 65000L, HealthFrame(65000, 100, "running"), true);
        Check(post.Contains("incident=abc123 after_ms=15000") && post.Contains("/b")
            && LookupCall(trace, "Record", 65001L, null, true) == null, "仅保存标记后十五秒内的后续采样");
    }

    private static void TestTrackTransitions()
    {
        object tracks = LookupNew("RelayTrackProgress");
        Check((byte)LookupCall(tracks, "Begin", (byte)5) == 0, "仅凭流头不能断言双轨");
        LookupCall(tracks, "Observe", AuditMediaTag(8, 100, 4));
        Check((byte)LookupCall(tracks, "Begin", (byte)5) == 4, "单轨重连只继承工作过的音频");
        LookupCall(tracks, "Observe", VideoTag(100, 1));
        LookupCall(tracks, "Begin", (byte)4);
        LookupCall(tracks, "Observe", AuditMediaTag(8, 100, 4));
        Check((byte)LookupCall(tracks, "Begin", (byte)5) == 5, "重复时间戳不能清掉视频看门狗");
        LookupCall(tracks, "Begin", (byte)4);
        LookupCall(tracks, "Observe", AuditMediaTag(8, 120, 4));
        Check((byte)LookupCall(tracks, "Begin", (byte)5) == 4, "确认单轨后不再误报缺失的视频");
        var deadline = Activator.CreateInstance(LookupType("RelayMediaDeadline"), LookupFlags, null,
            new object[] { new Func<bool>(delegate { return false; }) }, null);
        using ((IDisposable)deadline)
        {
            LookupCall(deadline, "Expect", (byte)0);
            Check((bool)LookupCall(deadline, "Advance", 0), "声明双轨实际纯音频可恢复");
            long[] last = (long[])LookupGet(deadline, "last");
            long next = last[0] + 15000;
            last[0] = next;
            Check(!(bool)LookupCall(deadline, "Stalled", next), "纯音频持续推进时未误判断流");
            last[1] = next - 12000;
            Check((bool)LookupCall(deadline, "Stalled", next), "工作过的视频卡住十二秒独立超时");
        }
    }
}
