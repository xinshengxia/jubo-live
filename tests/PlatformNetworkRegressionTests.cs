using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static partial class HardeningTests
{
    private static void RegisterPlatformNetworkRegressionCases()
    {
        TestRunner.Add("平台链路", "B站认证、缺心跳、发送超时与停止", TestBiliConnectionDeadline);
        TestRunner.Add("平台链路", "抖音并发请求保留独立结果", TestDouyinConcurrentFailures);
        TestRunner.Add("平台链路", "抖音遵守 HTTP 429 Retry-After", TestDouyinRetryAfter);
        TestRunner.Add("平台链路", "元数据读取限制覆盖正文与取消", TestMetadataRequestDeadline);
        TestRunner.Add("平台链路", "房间状态和播放观测各自保留房间", TestPlatformHealthRoomIsolation);
        TestRunner.Add("平台链路", "虎牙与斗鱼画质回退保持实际档", TestNativeQualityFallback);
        TestRunner.Add("弹幕资源", "延迟从接收计时且保留 SC 创建撤回顺序", TestOverlayArrivalAndPriority);
        TestRunner.Add("弹幕资源", "热门位图保留，失败记录有上限和 TTL", TestImageCacheBounds);
    }

    private sealed class BiliFixtureSocket : WebSocket
    {
        private readonly CancellationTokenSource _abort = new CancellationTokenSource();
        private readonly BlockingCollection<byte[]> _incoming = new BlockingCollection<byte[]>();
        private readonly TaskCompletionSource<bool> _stalled = new TaskCompletionSource<bool>();
        internal readonly ManualResetEventSlim FirstHeartbeat = new ManualResetEventSlim();
        internal bool ReplyAuth, ReplyHeartbeat, StallSend;
        internal int Sends, Heartbeats;
        public override WebSocketCloseStatus? CloseStatus { get { return null; } }
        public override string CloseStatusDescription { get { return null; } }
        public override string SubProtocol { get { return null; } }
        public override WebSocketState State { get { return _abort.IsCancellationRequested ? WebSocketState.Aborted : WebSocketState.Open; } }

        public override void Abort()
        {
            _abort.Cancel();
            _stalled.TrySetCanceled();
        }
        public override void Dispose() { Abort(); FirstHeartbeat.Dispose(); _incoming.Dispose(); _abort.Dispose(); }
        public override Task CloseAsync(WebSocketCloseStatus status, string description, CancellationToken cancel)
        { Abort(); return Task.FromResult(true); }
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string description, CancellationToken cancel)
        { Abort(); return Task.FromResult(true); }

        internal static byte[] Packet(int operation, string payload)
        {
            byte[] body = Encoding.UTF8.GetBytes(payload);
            byte[] packet = new byte[16 + body.Length];
            packet[3] = (byte)packet.Length; packet[5] = 16; packet[7] = 1; packet[11] = (byte)operation;
            Buffer.BlockCopy(body, 0, packet, 16, body.Length);
            return packet;
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken cancel)
        {
            Sends++;
            if (StallSend) return _stalled.Task;
            int operation = buffer.Array[buffer.Offset + 11];
            if (operation == 7 && ReplyAuth) _incoming.Add(Packet(8, "{\"code\":0}"));
            if (operation == 2)
            {
                Heartbeats++;
                if (ReplyHeartbeat) _incoming.Add(Packet(3, "ok"));
                FirstHeartbeat.Set();
            }
            return Task.FromResult(true);
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancel)
        {
            return Task.Run(delegate
            {
                byte[] packet = _incoming.Take(_abort.Token);
                Buffer.BlockCopy(packet, 0, buffer.Array, buffer.Offset, packet.Length);
                return new WebSocketReceiveResult(packet.Length, WebSocketMessageType.Binary, true);
            });
        }
    }

    private static Exception RunFixtureBiliSocket(object client, BiliFixtureSocket socket)
    {
        try { LookupCall(client, "RunConnected", socket, 180, 200, 120, 75); return null; }
        catch (TargetInvocationException ex) { return ex.InnerException; }
    }

    private static void TestBiliConnectionDeadline()
    {
        Type type = DanmakuType("BiliDanmakuClient");
        string dir = ReviewDirectory();
        FieldInfo runtime = hub.GetField("RuntimeDir", ReviewStatic);
        object oldRuntime = runtime.GetValue(null);
        runtime.SetValue(null, dir);
        try
        {
            Func<object> newClient = delegate { return Activator.CreateInstance(type, new object[] { "1", Path.Combine(dir, "synthetic-cookie") }); };
            using (var silent = new BiliFixtureSocket())
            {
                Exception result = RunFixtureBiliSocket(newClient(), silent);
                Check(result is TimeoutException && result.Message.Contains("认证") && silent.Sends == 1,
                    "缺认证回执时结束连接，未提前发送心跳");
            }
            using (var stalled = new BiliFixtureSocket { StallSend = true })
            {
                Exception result = RunFixtureBiliSocket(newClient(), stalled);
                Check(result is TimeoutException && result.Message.Contains("发送") && stalled.Sends == 1,
                    "未完成的认证发送触发断开，第二次发送未启动");
            }
            using (var missing = new BiliFixtureSocket { ReplyAuth = true })
            {
                Exception result = RunFixtureBiliSocket(newClient(), missing);
                Check(result is TimeoutException && result.Message.Contains("心跳") && missing.Heartbeats == 2,
                    "认证后确实等待两个心跳回包再重连");
            }
            using (var quiet = new BiliFixtureSocket { ReplyAuth = true, ReplyHeartbeat = true })
            {
                object client = newClient();
                Task<Exception> run = Task.Run(delegate { return RunFixtureBiliSocket(client, quiet); });
                try
                {
                    Check(quiet.FirstHeartbeat.Wait(3000), "安静房间收到认证并进入心跳");
                    Thread.Sleep(320);
                    Check(!run.IsCompleted && quiet.Heartbeats >= 2, "无弹幕但有回包时持续连接");
                }
                finally
                {
                    LookupCall(client, "Stop");
                    Check(run.Wait(2000) && run.Result == null, "停止能打断挂起接收并正常收尾");
                }
            }
        }
        finally { runtime.SetValue(null, oldRuntime); Directory.Delete(dir, true); }
    }

    private static void WithDouyinFixture(Action<FieldInfo> action)
    {
        string dir = ReviewDirectory();
        string[] names = { "RuntimeDir", "ScopedGetTransportForTest", "DouyinIpv4Cache", "DouyinIpv4CacheAt",
            "DouyinFetchSpacingMs", "DouyinShellRetryDelayMs", "DouyinRoomCacheSeconds" };
        var saved = new Dictionary<FieldInfo, object>();
        foreach (string name in names)
        {
            FieldInfo field = hub.GetField(name, ReviewStatic);
            saved.Add(field, field.GetValue(null));
        }
        try
        {
            Call("ResetDouyinFetchStateForTest");
            hub.GetField("RuntimeDir", ReviewStatic).SetValue(null, dir);
            hub.GetField("DouyinIpv4Cache", ReviewStatic).SetValue(null, new string[0]);
            hub.GetField("DouyinIpv4CacheAt", ReviewStatic).SetValue(null, DateTime.UtcNow);
            hub.GetField("DouyinFetchSpacingMs", ReviewStatic).SetValue(null, 0);
            hub.GetField("DouyinShellRetryDelayMs", ReviewStatic).SetValue(null, 0);
            hub.GetField("DouyinRoomCacheSeconds", ReviewStatic).SetValue(null, 0);
            action(hub.GetField("ScopedGetTransportForTest", ReviewStatic));
        }
        finally
        {
            Call("ResetDouyinFetchStateForTest");
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            Directory.Delete(dir, true);
        }
    }

    private static HttpWebResponse PlatformFixtureResponse(int port, string path, Action<HttpWebRequest> configure)
    {
        var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + path);
        request.Timeout = request.ReadWriteTimeout = 3000;
        configure(request);
        request.Proxy = null;
        return (HttpWebResponse)request.GetResponse();
    }

    private static void TestDouyinConcurrentFailures()
    {
        WithDouyinFixture(delegate(FieldInfo transport)
        {
            using (var server = new TinyHttpServer())
            using (var nextPath = new ManualResetEventSlim())
            using (var secondDone = new ManualResetEventSlim())
            {
                server.Add("/captcha", Encoding.UTF8.GetBytes("<html><title>验证码中间页</title>sec_sdk_build captcha</html>"));
                server.Add("/bad", Encoding.UTF8.GetBytes("<html>unexpected public page</html>"));
                int attempts = 0;
                transport.SetValue(null, new Func<Uri, Action<HttpWebRequest>, HttpWebResponse>(delegate(Uri logical, Action<HttpWebRequest> configure)
                {
                    if (logical.AbsolutePath != "/111") return PlatformFixtureResponse(server.Port, "/bad", configure);
                    if (Interlocked.Increment(ref attempts) == 1) return PlatformFixtureResponse(server.Port, "/captcha", configure);
                    nextPath.Set();
                    if (!secondDone.Wait(3000)) throw new TimeoutException("fixture convergence");
                    return PlatformFixtureResponse(server.Port, "/bad", configure);
                }));
                Task<object> danmaku = Task.Run(delegate { return Call("FetchDouyinDanmakuRoom", "111", CancellationToken.None); });
                try
                {
                    Check(nextPath.Wait(3000), "弹幕请求已取得验证码并进入备用路径");
                    object other = Call("FetchDouyinRoomResult", "222", false, "playback", CancellationToken.None);
                    Check(LookupGet(other, "Failure").ToString() == "Parse", "并发播放的解析失败保留自己的分类");
                }
                finally { secondDone.Set(); }
                Check(danmaku.Wait(3000) && LookupGet(danmaku.Result, "Failure").ToString() == "Captcha",
                    "备用路径解析失败及另一个请求均不覆盖当前请求的明确验证码");
                Check(((IDictionary)hub.GetField("DouyinRoomLocks", ReviewStatic).GetValue(null)).Count == 0, "完成后移除房间单飞记录");
            }
        });
    }

    private static void TestDouyinRetryAfter()
    {
        WithDouyinFixture(delegate(FieldInfo transport)
        {
            using (var server = new LogicPlaybackServer(delegate(int count, NetworkStream stream)
            {
                byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 429 Too Many Requests\r\nRetry-After: 45\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                stream.Write(headers, 0, headers.Length);
            }))
            {
                transport.SetValue(null, new Func<Uri, Action<HttpWebRequest>, HttpWebResponse>(
                    delegate(Uri uri, Action<HttpWebRequest> configure) { return PlatformFixtureResponse(server.Port, "/", configure); }));
                object first = Call("FetchDouyinDanmakuRoom", "111", CancellationToken.None);
                object next = Call("FetchDouyinRoomResult", "222", false, "playback", CancellationToken.None);
                Check((int)LookupGet(first, "RetryAfterMs") == 45000 && LookupGet(first, "Failure").ToString() == "RateLimited",
                    "HTTP 429 及 Retry-After 进入结构化结果");
                Check((int)LookupGet(next, "RetryAfterMs") >= 40000 && server.Requests == 1,
                    "共享线路在服务端要求的期限内不再发起请求");

                Type budget = DanmakuType("MetadataRequestBudget");
                MethodInfo fetch = budget.GetMethod("ReadForHost", ReviewStatic).MakeGenericMethod(typeof(string));
                Func<string> request = delegate
                {
                    using (PlatformFixtureResponse(server.Port, "/", delegate(HttpWebRequest ignored) { }))
                        return "unexpected success";
                };
                object[] args = { "synthetic-metadata-rate.invalid", request };
                for (int retry = 0; retry < 2; retry++)
                {
                    try { fetch.Invoke(null, args); Check(false, "共用 HTTP 处理返回限流"); }
                    catch (TargetInvocationException ex)
                    {
                        Check((int)LookupGet(ex.InnerException, "StatusCode") == 429
                            && (int)LookupGet(ex.InnerException, "RetryAfterMs") >= 40000, "共用 HTTP 处理保留限流期限");
                    }
                }
                Check(server.Requests == 2, "第二次元数据读取在本地冷却停下");
            }
        });
    }

    private static void TestMetadataRequestDeadline()
    {
        Type budgetType = DanmakuType("MetadataRequestBudget");
        MethodInfo read = budgetType.GetMethod("ReadText", ReviewStatic);
        var readBody = budgetType.GetMethod("ReadBudgetedText", ReviewInstance);
        using (var exact = new MemoryStream(Encoding.UTF8.GetBytes("正常")))
            Check((string)read.Invoke(null, new object[] { exact, 6 }) == "正常", "按解压后的字节接收完整 UTF-8");
        using (var excess = new MemoryStream(Encoding.UTF8.GetBytes("正常")))
        {
            try { read.Invoke(null, new object[] { excess, 5 }); Check(false, "超预算正文被拒绝"); }
            catch (TargetInvocationException ex) { Check(ex.InnerException is InvalidDataException, "超预算正文被拒绝"); }
        }
        foreach (bool callerCancels in new[] { false, true })
        using (var server = new LogicPlaybackServer(delegate(int count, NetworkStream stream)
        {
            byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\na");
            stream.Write(head, 0, head.Length);
            Thread.Sleep(1400);
        }))
        using (var revocation = new CancellationTokenSource())
        using (var budget = (IDisposable)Activator.CreateInstance(budgetType, ReviewInstance, null,
            new object[] { revocation.Token, callerCancels ? 5000 : 450 }, null))
        {
            var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + server.Port + "/");
            request.Proxy = null;
            request.Timeout = request.ReadWriteTimeout = 5000;
            LookupCall(budget, "Observe", request);
            var readUnwrapped = (Func<Stream, int, string>)Delegate.CreateDelegate(typeof(Func<Stream, int, string>), budget, readBody);
            Func<string> body = delegate
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var stream = response.GetResponseStream())
                {
                    if (callerCancels) revocation.CancelAfter(200);
                    return readUnwrapped(stream, 64);
                }
            };
            string expected = callerCancels ? "调用者取消能中断正文读取" : "慢正文计入整体期限";
            Stopwatch time = Stopwatch.StartNew();
            try
            {
                budgetType.GetMethod("Read", ReviewInstance).MakeGenericMethod(typeof(string)).Invoke(budget, new object[] { body });
                Check(false, expected);
            }
            catch (TargetInvocationException ex)
            {
                bool kind = callerCancels ? ex.InnerException is OperationCanceledException : ex.InnerException is TimeoutException;
                Check(kind && time.ElapsedMilliseconds < 1300, expected);
            }
        }
    }

    private static void TestNativeQualityFallback()
    {
        const string huya = "{\"data\":[]}";
        foreach (string key in new[] { "stream:", "\"stream\" : ", "'stream': " })
        {
            string page = "hyPlayerConfig = {upstream: {}, " + key + huya + "}";
            Check((string)Call("HuyaStreamObject", page, 0) == huya, "虎牙识别完整流配置字段 " + key);
        }
        Check(Call("HuyaStreamObject", "hyPlayerConfig = {stream: null, next: {}}", 0) == null,
            "虎牙空流配置不借用后一个字段");
        var rates = new List<int> { 0, 3000, 1000, 2000 };
        Check((int)Call("PickHuyaRate", rates, "best") == 0
            && (int)Call("PickHuyaRate", rates, "high") == 2000
            && (int)Call("PickHuyaRate", rates, "smooth") == 1000, "虎牙原画、高清和流畅分别匹配可用档");
        Check(((string)Call("HuyaQualitySort", "smooth")).Contains("+res")
            && ((string)Call("HuyaQualitySort", "high")).Contains("res:720"), "虎牙备用工具也接收画质策略");

        var original = new Dictionary<string, object> {
            { "rtmp_url", "https://example.invalid" }, { "rtmp_live", "original.flv" },
            { "multirates", new object[] { new Dictionary<string, object> { { "rate", 0 }, { "bit", 8000 } } } }
        };
        var bad = new Dictionary<string, object> { { "error", 3 }, { "data", original } };
        Check(Call("DouyuPlayData", bad) == null, "斗鱼非成功响应即使带 data 也不能成为已确认的选档");
        MethodInfo pick = hub.GetMethod("PickDouyuPlayback", ReviewStatic);
        object[] fallback = { original, null, 2, 2000, 0, 0 };
        Check(((string)pick.Invoke(null, fallback)).EndsWith("original.flv") && (int)fallback[4] == 8000 && (int)fallback[5] == 0,
            "斗鱼指定档缺数据时，原画 URL 对应原画码率");
        var chosen = new Dictionary<string, object> { { "rtmp_url", "https://example.invalid" }, { "rtmp_live", "selected.flv" }, { "rate", 2 } };
        object[] selected = { original, chosen, 2, 2000, 0, 0 };
        Check(((string)pick.Invoke(null, selected)).EndsWith("selected.flv") && (int)selected[4] == 2000 && (int)selected[5] == 2,
            "斗鱼验证通过时码率与选中直链一致");
        chosen["multirates"] = new object[] { Rate("合成高清", 2, 1650) };
        pick.Invoke(null, selected);
        Check((int)selected[4] == 1650, "斗鱼指定档返回更新码率时优先使用实际响应");
        original["rate"] = 3;
        original["multirates"] = new object[] { Rate("合成原画", 0, 8000), Rate("合成回退档", 3, 3300) };
        pick.Invoke(null, fallback);
        Check((int)fallback[4] == 3300 && (int)fallback[5] == 3,
            "斗鱼首条地址已经降档时回退保留实际档位和码率");
        chosen["rtmp_live"] = "/?placeholder=1";
        Check(((string)pick.Invoke(null, selected)).EndsWith("original.flv") && (int)selected[4] == 3300,
            "斗鱼指定档缺少媒体路径时退回同次取流的有效地址");
        chosen["rtmp_url"] = "https://example.invalid/";
        chosen["rtmp_live"] = "/selected.flv?test=1";
        Check((string)pick.Invoke(null, selected) == "https://example.invalid/selected.flv?test=1",
            "斗鱼组合路径不产生额外斜杠且保留查询参数");
    }

    private static void TestPlatformHealthRoomIsolation()
    {
        string dir = ReviewDirectory();
        FieldInfo runtime = hub.GetField("RuntimeDir", ReviewStatic);
        object oldRuntime = runtime.GetValue(null);
        runtime.SetValue(null, dir);
        try
        {
            Type health = DanmakuType("PlatformHealth");
            Type state = DanmakuType("RoomStateKind");
            LookupCall(health, "SetRoom", "bili", "101");
            LookupCall(health, "RecordRoomState", "bili", "202", Enum.Parse(state, "Live"));
            LookupCall(health, "Record", "bili", "danmaku", "ready");
            Check(File.ReadAllText(Path.Combine(dir, "health-bili-room.state.txt")).EndsWith("|live|202")
                && File.ReadAllText(Path.Combine(dir, "health-bili-danmaku.state.txt")).EndsWith("|ready|101"),
                "后台查询另一房间不会覆盖播放会话的房间归属");
        }
        finally { runtime.SetValue(null, oldRuntime); Directory.Delete(dir, true); }
    }

    private static void TestOverlayArrivalAndPriority()
    {
        using (var scene = new DanmakuScene(1280, 720))
        {
            object form = LogicAuditOverlay(scene);
            DanmakuScene.Set(scene.Config, "DanmakuDelayMs", 2000);
            const long started = 1000;
            LogicAuditClock(form, started);
            object message = Activator.CreateInstance(DanmakuType("DanmakuItem"));
            DanmakuScene.Set(message, "Text", "synthetic aged comment"); DanmakuScene.Set(message, "Mode", 1);
            LookupCall(form, "PostDanmaku", message);
            long now = started + LogicAuditMs(2300);
            LogicAuditClock(form, now);
            LookupCall(form, "DrainInbox");
            LogicAuditRelease(form, now);
            Check(scene.Flying.Count == 1, "UI 暂停 2.3 秒后立即释放已到补偿时刻的消息");

            for (int i = 0; i < 50; i++) LookupCall(form, "PostDanmaku", message);
            object card = Activator.CreateInstance(DanmakuType("SuperChatItem"));
            DanmakuScene.Set(card, "Id", 42L);
            LookupCall(form, "PostSuperChat", card);
            LookupCall(form, "PostSuperChatDelete", 42L);
            object inbox = DanmakuScene.Get(form, "_inbox");
            object first = LookupGet(LookupCall(inbox, "Take"), "Message");
            object second = LookupGet(LookupCall(inbox, "Take"), "Message");
            Check(first.GetType().Name == "SuperChatItem" && second.GetType().Name == "ScDelete", "SC 提前处理且撤回不越过创建");

            now += LogicAuditMs(10000);
            LogicAuditClock(form, now);
            LookupCall(form, "DrainInbox");
            LogicAuditRelease(form, now);
            Check((long)DanmakuScene.Get(form, "_staleDanmaku") > 0, "过期弹幕无法在长暂停后集中重放");
        }
    }

    private static void TestImageCacheBounds()
    {
        Type type = DanmakuType("DanmakuImageCache");
        using (var cache = (IDisposable)Activator.CreateInstance(type))
        {
            int now = int.MaxValue - 10;
            type.GetField("TickCount", ReviewInstance).SetValue(cache, (Func<int>)delegate { return now; });
            int negativeCap = (int)type.GetField("NegativeCapacity", ReviewStatic).GetValue(null);
            for (int i = 0; i < negativeCap + 40; i++)
                LookupCall(cache, "Complete", "missing" + i, null);
            Check((int)LookupGet(cache, "BackoffCount") == negativeCap, "过量唯一路径的失败记录受容量限制");
            now = unchecked(now + (int)type.GetField("NegativeTtlMs", ReviewStatic).GetValue(null));
            Check((int)LookupGet(cache, "BackoffCount") == 0, "失败记录在单调期限到期后移除");

            int capacity = (int)type.GetField("Capacity", ReviewStatic).GetValue(null);
            LookupCall(cache, "Complete", "hot", new Bitmap(1, 1));
            for (int i = 1; i < capacity; i++) LookupCall(cache, "Complete", "cold" + i, new Bitmap(1, 1));
            object borrowed = LookupCall(cache, "TryGet", "hot");
            LookupCall(borrowed, "Release");
            LookupCall(cache, "Complete", "new", new Bitmap(1, 1));
            borrowed = LookupCall(cache, "TryGet", "hot");
            Check(borrowed != null, "再次访问让最早插入的热门图保留");
            if (borrowed != null) LookupCall(borrowed, "Release");
            Check(LookupCall(cache, "TryGet", "cold1") == null, "被淘汰的是最久未访问的普通图");
        }
    }
}
