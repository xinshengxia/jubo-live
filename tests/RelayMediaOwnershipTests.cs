using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

internal static partial class HardeningTests
{
    private static object RelayPolicy(string name)
    {
        return Activator.CreateInstance(hub.GetNestedType(name, BindingFlags.NonPublic), true);
    }

    private static object CallPolicy(object policy, string method, params object[] args)
    {
        return policy.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(policy, args);
    }

    private static void TestPotCandidatePolicy()
    {
        var progress = RelayPolicy("PotProgressGate");
        Check(!(bool)CallPolicy(progress, "Observe", 7L, 2, 0L, 0L)
            && !(bool)CallPolicy(progress, "Observe", 7L, 2, 300L, 100L)
            && !(bool)CallPolicy(progress, "Observe", 7L, 2, 300L, 200L),
            "播放状态为真但缺少进度、只有一次正值或停在同一位置，不写历史");
        Check(!(bool)CallPolicy(progress, "Observe", 7L, 1, 400L, 300L)
            && !(bool)CallPolicy(progress, "Observe", 7L, 2, 550L, 400L)
            && !(bool)CallPolicy(progress, "Observe", 8L, 2, 650L, 500L)
            && !(bool)CallPolicy(progress, "Observe", 8L, 2, 850L, 5700L)
            && !(bool)CallPolicy(progress, "Observe", 8L, 2, 800L, 5800L),
            "暂停、换窗、采样断档及进度回退后重新确认");
        Check((bool)CallPolicy(progress, "Observe", 8L, 2, 980L, 6000L),
            "同一播放器窗口的连续新鲜采样确认播放");
        object source = Call("Parse", "bili:9876", "bili");
        LookupSet(source, "SessionId", Guid.NewGuid().ToString("N"));
        LookupSet(source, "Quality", "smooth");
        LookupSet(source, "BufferMode", "stable");
        LookupSet(source, "Relayed", true);
        LookupSet(source, "RelayBiliFlv", true);
        LookupSet(source, "PotResume", true);
        LookupSet(source, "ActualBiliQuality", 250);
        object retry = Call("AlternateTarget", source, "potplayer", true);
        Check((bool)LookupGet(retry, "KeepPlaybackRoute") && !(bool)LookupGet(retry, "RelayBiliFlv")
            && (bool)LookupGet(source, "RelayBiliFlv") && (string)LookupGet(retry, "Quality") == "smooth"
            && (string)LookupGet(retry, "BufferMode") == "stable" && (int)LookupGet(retry, "ActualBiliQuality") == 0
            && (string)LookupGet(retry, "SessionId") != (string)LookupGet(source, "SessionId"),
            "改用 B 站直连保留本场选项，原会话与原设置均不修改");
        object mpv = Call("AlternateTarget", source, "mpv", false);
        Check(!(bool)LookupGet(mpv, "PotResume") && (bool)LookupGet(mpv, "RelayBiliFlv"),
            "改用 mpv 不继承 PotPlayer 无人值守恢复");
        const string testUrl = "https://media.example.invalid/room.flv?a=1&b=2";
        string direct = (string)Call("PotPlayerArguments", testUrl, "频道 标题", true);
        string normal = (string)Call("PotPlayerArguments", testUrl, "频道 标题", false);
        Check(normal.StartsWith("/new ", StringComparison.Ordinal) && normal.Contains(testUrl)
            && normal.Contains("频道 标题") && !normal.Contains("/referer="),
            "普通流和中转不附加来源参数，保留完整播放地址与标题");
        Check(direct == normal + " /referer=" + (string)Call("QuoteWindowsArg", "https://live.bilibili.com/"),
            "B站 PotPlayer 直连只补公开来源，首选和同档备线共用");
        Type state = hub.GetNestedType("PotStartupState", BindingFlags.NonPublic);
        var ready = Enum.Parse(state, "Ready");
        var noMedia = Enum.Parse(state, "NoMedia");
        var unknown = Enum.Parse(state, "Unknown");
        var first = new IntPtr(10);
        var second = new IntPtr(20);
        var sample = RelayPolicy("PotStartupObservation");
        Check(!(bool)CallPolicy(sample, "ShouldSwitch", IntPtr.Zero, noMedia, 0L), "无归属窗口无法判断线路故障");
        for (long time = 0; time < 3500; time += 500)
            Check(!(bool)CallPolicy(sample, "ShouldSwitch", first, noMedia, time), "开始加载期间不得重开");
        Check((bool)CallPolicy(sample, "ShouldSwitch", first, noMedia, 3500L), "稳定无媒体窗口可请求换线");
        Check(!(bool)CallPolicy(sample, "ShouldSwitch", first, unknown, 3600L)
            && !(bool)CallPolicy(sample, "ShouldSwitch", first, noMedia, 3700L),
            "未知响应中断连续无媒体证明");
        Check(!(bool)CallPolicy(sample, "ShouldSwitch", second, noMedia, 9000L)
            && !(bool)CallPolicy(sample, "ShouldSwitch", second, ready, 12000L),
            "新窗口重新计时，已播放或暂停保持当前播放器");

        Type candidate = hub.GetNestedType("BiliStreamCandidate", BindingFlags.NonPublic);
        Type listType = typeof(System.Collections.Generic.List<>).MakeGenericType(candidate);
        var choices = (System.Collections.IList)Activator.CreateInstance(listType);
        foreach (int quality in new[] { 400, 250, 400, 0, 400, 400 })
        {
            object item = Activator.CreateInstance(candidate, true);
            candidate.GetProperty("Quality").SetValue(item, quality, null);
            choices.Add(item);
        }
        var matching = (System.Collections.IList)Call("SameQualityPotCandidates", choices);
        Check(matching.Count == 3 && matching[0] == choices[0] && matching[1] == choices[2] && matching[2] == choices[4],
            "只尝试相同实际档位，保留顺序且最多三路");

        int closeCalls = 0;
        Func<bool> acknowledged = delegate { closeCalls++; return true; };
        Func<bool> denied = delegate { closeCalls++; return false; };
        Func<bool> stillAlive = delegate { return false; };
        Func<bool> exited = delegate { return true; };
        Check(!(bool)Call("ConfirmPotExitForRetry", denied, exited, CancellationToken.None),
            "未受理关闭请求时不换线");
        Check(!(bool)Call("ConfirmPotExitForRetry", acknowledged, stillAlive, CancellationToken.None),
            "未确认原播放器退出时不换线");
        Check(!(bool)Call("ConfirmPotExitForRetry", acknowledged, exited, new CancellationToken(true)) && closeCalls == 2,
            "取消时不触碰原播放器");
        Check((bool)Call("ConfirmPotExitForRetry", acknowledged, exited, CancellationToken.None),
            "原播放器确认退出才允许下一路");
    }

    private static void TestLaunchCaptureCancellation()
    {
        FieldInfo field = hub.GetField("launchCancellation", BindingFlags.Static | BindingFlags.NonPublic);
        object previous = field.GetValue(null);
        string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        if (!File.Exists(shell)) TestRunner.Skip("没有可用的合成解析辅助进程");
        using (var request = new CancellationTokenSource())
        {
            try
            {
                field.SetValue(null, request.Token);
                request.CancelAfter(250);
                var clock = Stopwatch.StartNew();
                bool cancelled = false;
                try
                {
                    Call("RunCaptureBounded", shell, "-NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 6\"",
                        8000, 128, -1, false);
                }
                catch (TargetInvocationException ex) { cancelled = ex.InnerException is OperationCanceledException; }
                Check(cancelled && clock.ElapsedMilliseconds < 4000, "取消请求可以中断正在等待的辅助进程");
            }
            finally { field.SetValue(null, previous); }
        }
    }

    private static void TestRelayMediaOwnership()
    {
        TestRelayFlvHeaders();
        var progress = RelayPolicy("RelayTrackProgress");
        Check((int)CallPolicy(progress, "Observe", AuditMediaTag(18, 1, 64)) == -1, "元数据不构成媒体推进");
        Check((int)CallPolicy(progress, "Observe", VideoTag(42, 0)) == -1, "初始化包不构成媒体推进");
        Check((int)CallPolicy(progress, "Observe", VideoTag(42, 1)) == 1, "视频首帧可确认媒体");
        Check((int)CallPolicy(progress, "Observe", VideoTag(42, 1)) == -1, "重复视频时间戳不构成推进");
        Check((int)CallPolicy(progress, "Observe", AuditMediaTag(8, 43, 64)) == 0, "音频独立判断进展");
        Check((int)CallPolicy(progress, "Observe", VideoTag(44, 1)) == 1, "视频只有自己的时间戳变大才推进");

        var output = RelayPolicy("RelayOutputOwnership");
        long older = (long)CallPolicy(output, "Attach");
        long newer = (long)CallPolicy(output, "Attach");
        int writes = 0;
        Action write = delegate { writes++; };
        CallPolicy(output, "Publish", older, true, write);
        CallPolicy(output, "Publish", newer, true, write);
        Check(writes == 1, "仅完成连接的探测不覆盖现有输出");
        CallPolicy(output, "Confirm", newer);
        CallPolicy(output, "Publish", older, true, write);
        CallPolicy(output, "Publish", newer, false, write);
        Check(writes == 2, "新媒体连接取得所有权，旧连接状态被拒绝");
        CallPolicy(output, "Detach", newer);
        CallPolicy(output, "Publish", older, false, write);
        Check(writes == 3, "新连接退出后恢复现有连接的发布权");

        var first = Activator.CreateInstance(hub.GetNestedType("RelayFirstAddress", BindingFlags.NonPublic),
            BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { "fixture-first" }, null);
        Check((string)CallPolicy(first, "Take") == "fixture-first" && CallPolicy(first, "Take") == null,
            "预取斗鱼地址只交给第一条有效连接");
        Check((string)Call("RelayStreamlinkQuality", "best") == "best"
            && ((string)Call("RelayStreamlinkQuality", "high")).StartsWith("1080p")
            && ((string)Call("RelayStreamlinkQuality", "smooth")).EndsWith("worst"), "备用解析保留请求档位");
    }

    private sealed class RelayShortInput : MemoryStream
    {
        internal RelayShortInput(byte[] data) : base(data) { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            return base.Read(buffer, offset, Math.Min(count, 1));
        }
    }

    private static void TestRelayFlvHeaders()
    {
        byte[] extended = { 70, 76, 86, 1, 5, 0, 0, 0, 12, 1, 2, 3, 0, 0, 0, 0 };
        byte[] frame = VideoTag(2000, 1);
        using (var input = new RelayShortInput(Join(extended, MetaTag, frame)))
        {
            object[] skip = { input, null };
            Check((bool)Call("TrySkipFlvPreamble", skip), "FLV 重连识别扩展头并支持每次仅读一个字节");
            Check(Convert.ToBase64String((byte[])Call("ReadCompleteFlvTag", input, skip[1]))
                == Convert.ToBase64String(frame), "跳过扩展头后首个视频包完整");
        }
        using (var input = new RelayShortInput(Join(extended, frame)))
        {
            var header = (byte[])Call("ReadRelayFlvHeader", input);
            Check(Convert.ToBase64String(header) == Convert.ToBase64String(extended) && input.ReadByte() == 9,
                "FLV 首连转发完整扩展头，不提前消费视频包");
        }
        foreach (int field in new[] { 4, 5, 8, 12 })
        {
            byte[] malformed = (byte[])FlvHeader.Clone();
            malformed[field] = 255;
            using (var input = new MemoryStream(Join(malformed, frame)))
                Check(Call("ReadRelayFlvHeader", input) == null, "无效 FLV 标志、偏移或首包长度被拒绝");
        }
        using (var input = new MemoryStream(extended, 0, extended.Length - 1))
            Check(Call("ReadRelayFlvHeader", input) == null, "扩展 FLV 头被截断时不转发残片");
    }
}
