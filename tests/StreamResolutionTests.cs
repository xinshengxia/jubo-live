using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;

internal static partial class HardeningTests
{
    private static void RegisterStreamResolutionCases()
    {
        TestRunner.Add("取流", "B站单次响应内选择中转或直连", TestBiliTransportSelection);
        TestRunner.Add("取流", "CDN 明确拒绝时丢弃对应直链", TestRelayRejectedMedia);
        TestRunner.Add("取流", "斗鱼重复档位不偏移高清选择", TestDistinctDouyuRates);
        TestRunner.Add("取流", "重连写入元数据不能冒充视频恢复", TestRelayFreshVideoState);
        TestRunner.Add("取流", "斗鱼错误响应不复用旧房态", TestDouyuRoomStatusErrors);
        TestRunner.Add("取流", "预读前缀及时返回并释放大缓冲", TestStreamPrefixLifetime);
        TestRunner.Add("取流", "旧重播提示不控制新一轮取流", TestReplayWaitFreshness);
        TestRunner.Add("取流", "房态心跳异常时不把直播误判为下播", TestStreamRoomHeartbeat);
        TestRunner.Add("取流", "直链复用使用单调时钟并尊重零时长", TestStreamAddressAge);
        TestRunner.Add("取流", "B站原生播放使用当前 Netscape 记录及其授权范围", TestBiliNativeCookieSource);
        TestRunner.Add("取流", "抖音静默验证不能覆盖已登录账号", TestSilentDouyinIdentity);
        TestRunner.Add("取流", "抖音播放验证等写锁时取消不落盘", TestDouyinVerificationCancellation);
        TestRunner.Add("取流", "抖音播放验证不得回写已换号或退出的记录", TestDouyinVerificationRevision);
    }

    private static void TestBiliNativeCookieSource()
    {
        string directory = ReviewDirectory();
        string path = Path.Combine(directory, "synthetic.txt");
        try
        {
            var cookies = DanmakuType("CredentialCookies");
            var endpoint = new Uri("https://api.live.bilibili.com/room/v1/Room/room_init");
            Func<string> header = delegate
            {
                return (string)ReviewCall(cookies, "HeaderForUri", Call("BiliPlaybackCookies", path), endpoint);
            };
            File.WriteAllText(path + ".json", "{\"cookies\":[{\"name\":\"SESSDATA\",\"value\":\"synthetic-old\","
                + "\"domain\":\".bilibili.com\",\"path\":\"/\"}]}");
            Check(header() == "", "主文件缺失时不回退旧账号镜像");
            File.WriteAllText(path, "# Netscape HTTP Cookie File\n"
                + "#HttpOnly_.bilibili.com\tTRUE\t/\tTRUE\t4102444800\tSESSDATA\tsynthetic-active\n"
                + ".bilibili.com\tTRUE\t/other\tTRUE\t4102444800\twrong-path\tignored\n"
                + "www.bilibili.com\tFALSE\t/\tTRUE\t4102444800\twrong-host\tignored\n"
                + ".bilibili.com\tTRUE\t/\tTRUE\t1\texpired\tignored\n");
            Check(header() == "SESSDATA=synthetic-active", "实际请求只使用主文件中适用的记录");
            ReviewCall(DanmakuType("PlatformCredentialStorage"), "SetMode", "encrypt", new[] { path });
            Check(header() == "SESSDATA=synthetic-active", "受保护的主文件按原范围用于取流");
            File.WriteAllText(path, "JUBO-LOGIN-DPAPI-1\ninvalid");
            Check(header() == "", "主文件损坏时匿名请求，不能改用旧账号");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static string SilentDouyinFixture(string owner, string device)
    {
        string scope = "\",\"domain\":\".douyin.com\",\"path\":\"/\",\"secure\":true}";
        string json = "{\"cookies\":[{\"name\":\"ttwid\",\"value\":\"" + device + scope;
        if (owner != null)
            json += ",{\"name\":\"sessionid\",\"value\":\"synthetic-" + owner + scope
                + ",{\"name\":\"uid_tt\",\"value\":\"fixture-" + owner + scope;
        return json + "]}";
    }

    private static void TestSilentDouyinIdentity()
    {
        WithTestDouyinRuntime(delegate(string directory)
        {
            var guard = DanmakuType("DouyinGuard");
            var health = DanmakuType("LoginHealth");
            Func<object> read = delegate { return ReviewCall(health, "ReadLocal", "douyin"); };
            Func<object, string, bool> silent = delegate(object before, string json)
            {
                return (bool)ReviewCall(guard, "PersistSilentCookies", before, "合成直播", json, CancellationToken.None);
            };
            Func<string, bool> signIn = delegate(string json)
            {
                return CommitDouyinVerification(read(), json, CancellationToken.None) == true;
            };
            string guest = SilentDouyinFixture(null, "guest");
            string a = SilentDouyinFixture("a", "first"), b = SilentDouyinFixture("b", "second");
            Check(silent(read(), guest), "无账号时保留原有的游客验证路径");
            Check(signIn(a), "用户可以主动登录首个账号");
            object initial = read();
            Check(!silent(initial, guest) && !silent(initial, b), "静默游客和其他账号都不能覆盖当前登录");
            Check(Equals(LookupGet(initial, "Stamp"), LookupGet(read(), "Stamp")), "被拒后原登录不变");
            Check(silent(initial, SilentDouyinFixture("a", "renewed")), "同一会话允许刷新设备信息");
            Check(signIn(b), "用户仍可主动更换账号");
            Check(!silent(initial, b), "验证途中换号，过期请求即使带新号也不回写");
            object current = read();
            bool cancelled = false;
            try { ReviewCall(guard, "PersistSilentCookies", current, "合成直播", b, new CancellationToken(true)); }
            catch (TargetInvocationException error) { cancelled = error.InnerException is OperationCanceledException; }
            Check(cancelled && Equals(LookupGet(current, "Stamp"), LookupGet(read(), "Stamp")), "取消操作不写回凭据");
            string path = (string)ReviewCall(guard, "CookiesPath");
            File.Delete(path); File.Delete(path + ".json");
            Check(!silent(current, b) && !File.Exists(path), "验证过程中退出账号后不恢复旧登录");
        });
    }

    private static object DouyinLoginSnapshot()
    {
        return ReviewCall(DanmakuType("LoginHealth"), "ReadLocal", "douyin");
    }

    private static bool? CommitDouyinVerification(object initial, string json, CancellationToken cancel)
    {
        Type guard = DanmakuType("DouyinGuard");
        string raw = (string)ReviewCall(guard, "ExtractCookieHeaderPublic", json);
        return (bool?)ReviewCall(guard, "PersistVerifiedCookies", initial, "合成直播", raw, json, cancel);
    }

    private static void TestDouyinVerificationCancellation()
    {
        WithTestDouyinRuntime(delegate(string directory)
        {
            object before = DouyinLoginSnapshot();
            object gate = DanmakuType("PlatformLogin").GetField("CredentialGate", ReviewStatic).GetValue(null);
            string path = (string)ReviewCall(DanmakuType("DouyinGuard"), "CookiesPath");
            using (var cancel = new CancellationTokenSource())
            {
                bool waiting = false;
                bool? result = false;
                Exception failure = null;
                var writer = new Thread(delegate()
                {
                    try { result = CommitDouyinVerification(before, SilentDouyinFixture("a", "late"), cancel.Token); }
                    catch (Exception error) { failure = error; }
                }) { IsBackground = true };
                ReviewCall(DanmakuType("PlatformCredentialStorage"), "WithLock", (Action)delegate
                {
                    writer.Start();
                    // The writer owns the in-process gate and is waiting on our credential mutex.
                    waiting = SpinWait.SpinUntil(delegate
                    {
                        if ((writer.ThreadState & ThreadState.WaitSleepJoin) == 0) return false;
                        if (!Monitor.TryEnter(gate)) return true;
                        Monitor.Exit(gate);
                        return false;
                    }, 3000);
                    cancel.Cancel();
                });
                Check(writer.Join(5000) && waiting, "验证写入确实在等待凭据互斥量，释放后及时退出");
                if (failure != null) throw failure;
                Check(!File.Exists(path) && !File.Exists(path + ".json"), "取消或启动超时后，旧验证不能在解锁时创建凭据");
                Check(result == null, "已取消不显示保存失败提示");
            }
        });
    }

    private static void TestDouyinVerificationRevision()
    {
        WithTestDouyinRuntime(delegate(string directory)
        {
            string first = SilentDouyinFixture("a", "first"), next = SilentDouyinFixture("b", "second");
            Func<object, string, bool?> save = delegate(object before, string json)
            {
                return CommitDouyinVerification(before, json, CancellationToken.None);
            };
            Check(save(DouyinLoginSnapshot(), first) == true, "首次人工验证可以保存");
            Check(save(DouyinLoginSnapshot(), SilentDouyinFixture("a", "renewed")) == true, "同一账号可以更新验证信息");
            object previous = DouyinLoginSnapshot();
            Check(save(previous, next) == true, "有效的人工验证允许主动更换账号");
            object current = DouyinLoginSnapshot();
            bool? stale = save(previous, first);
            Check(Equals(LookupGet(current, "Stamp"), LookupGet(DouyinLoginSnapshot(), "Stamp")), "旧验证不能覆盖新账号");
            Check(stale == null, "旧验证静默退出");
            string path = (string)ReviewCall(DanmakuType("DouyinGuard"), "CookiesPath");
            File.Delete(path); File.Delete(path + ".json");
            Check(save(current, next) == null && !File.Exists(path) && !File.Exists(path + ".json"), "退出后不恢复旧账号");
        });
    }

    private static void TestStreamAddressAge()
    {
        Check((bool)Call("RelayAddressFresh", 1000L, 1000L, 20d), "首次直链可以立即交接");
        Check((bool)Call("RelayAddressFresh", 1000L, 20999L, 20d), "复用截止前一毫秒仍有效");
        Check(!(bool)Call("RelayAddressFresh", 1000L, 21000L, 20d), "到期重新取流");
        Check(!(bool)Call("RelayAddressFresh", 1000L, 999L, 20d), "时钟倒退不沿用旧地址");
        Check(!(bool)Call("RelayAddressFresh", 1000L, 1000L, 0d), "零复用窗口从不共享媒体地址");
    }

    private static void TestStreamRoomHeartbeat()
    {
        string directory = ReviewDirectory();
        var runtime = hub.GetField("RuntimeDir", Flags);
        object oldRuntime = runtime.GetValue(null);
        try
        {
            runtime.SetValue(null, directory);
            object target = Call("Parse", "huya:fixture", "bili");
            string path = (string)Call("SessionRoomStatePath", target);
            Func<string, string> state = delegate(string text)
            {
                File.WriteAllText(path, text);
                return Call("ReadSessionRoomState", target).ToString();
            };
            var now = DateTime.UtcNow;
            Check(state("OFFLINE|1|" + now.AddHours(1).Ticks) == "Unknown", "系统时钟回调后不复用未来下播标记");
            Check(state("OFFLINE|1|" + now.AddSeconds(-50).Ticks) == "Unknown", "过期状态不作为下播依据");
            foreach (var broken in new[] { "OFFLINE|1", "OFFLINE|0|" + now.Ticks, "OFFLINE|x|" + now.Ticks,
                "OFFLINE|1|" + now.Ticks + "|extra", "OFFLINE" + new string(' ', 512) })
                Check(state(broken) == "Unknown", "损坏的房态快照视作待确认");
            Check(state("LIVE|2|" + now.Ticks) == "Live" && state("OFFLINE|3|" + now.Ticks) == "Offline",
                "有效序号和时间戳仍能确认上下播");
            Check(state("LOOP") == "Replay" && state("RECORDING") == "Replay", "旧版单标记兼容");
        }
        finally
        {
            runtime.SetValue(null, oldRuntime);
            Directory.Delete(directory, true);
        }
    }

    private static void TestReplayWaitFreshness()
    {
        string directory = ReviewDirectory();
        var runtime = hub.GetField("RuntimeDir", Flags);
        var session = hub.GetField("RelaySessionId", Flags);
        object oldRuntime = runtime.GetValue(null), oldSession = session.GetValue(null);
        var key = hub.GetField("RelayReplayUnavailableKey", Flags);
        var state = hub.GetField("RelayReplayUnavailableState", Flags);
        var until = hub.GetField("RelayReplayUnavailableUntil", Flags);
        object oldKey = key.GetValue(null), oldState = state.GetValue(null), oldUntil = until.GetValue(null);
        try
        {
            runtime.SetValue(null, directory);
            session.SetValue(null, null);
            key.SetValue(null, null);
            string path = Path.Combine(directory, "huya-fixture.relay.txt");
            File.WriteAllText(path, "REPLAY-UNAVAILABLE|expired");
            Check((string)Call("ReadActiveRelayState", "huya", "fixture") == "",
                "旧重播状态文件不能把新的网络失败变成长时间等待");
            string identity = "huya:fixture:" + hub.GetField("RelayQuality", Flags).GetValue(null);
            key.SetValue(null, identity);
            state.SetValue(null, "REPLAY-UNAVAILABLE|current");
            long now = (long)Call("PlaybackMs");
            until.SetValue(null, now + 5000);
            int remaining = (int)Call("RelayReplayRemainingMs", identity);
            Check(remaining > 0 && remaining <= 5000, "新连接沿用原剩余等待时间");
            Check((string)Call("ReadActiveRelayState", "huya", "fixture") == "REPLAY-UNAVAILABLE|current",
                "新连接看见本轮确认的重播状态");
            Check((int)Call("RelayReplayRemainingMs", identity + "-other") == 0, "不同档位不继承旧等待");
            until.SetValue(null, now);
            Check((string)Call("ReadActiveRelayState", "huya", "fixture") == "", "冷却到期重新取流");
            File.WriteAllText(path, "VERIFICATION");
            Check((string)Call("ReadActiveRelayState", "huya", "fixture") == "VERIFICATION",
                "保留原有验证状态");
        }
        finally
        {
            key.SetValue(null, oldKey);
            state.SetValue(null, oldState);
            until.SetValue(null, oldUntil);
            runtime.SetValue(null, oldRuntime);
            session.SetValue(null, oldSession);
            Directory.Delete(directory, true);
        }
    }

    private static void TestStreamPrefixLifetime()
    {
        Type type = hub.GetNestedType("PrefixedStream", BindingFlags.NonPublic);
        var held = type.GetField("prefix", BindingFlags.Instance | BindingFlags.NonPublic);
        foreach (bool pending in new[] { false, true })
        {
            byte[] bytes = new byte[2 * 1024 * 1024];
            bytes[0] = 10; bytes[1] = 20;
            using (var source = new MemoryStream(new byte[] { 30, 40, 50 }))
            using (var wrapper = (Stream)Activator.CreateInstance(type, new object[] { bytes, 0, 2, source }))
            {
                if (pending)
                {
                    var continuation = source.BeginRead(bytes, 6, 2, null, null);
                    CallPolicy(wrapper, "ContinueRead", continuation, 6);
                }
                byte[] result = new byte[8];
                Check(wrapper.Read(result, 0, result.Length) == 2 && result[0] == 10 && result[1] == 20,
                    "已有前缀不等待底层补足");
                if (!pending) Check(source.Position == 0, "前缀消费后尚未拉取上游");
                if (pending)
                {
                    Check(held.GetValue(wrapper) != null, "异步读取未取出前保留缓冲");
                    Check(wrapper.Read(result, 2, 0) == 0, "空读取不消费异步结果");
                    Check(wrapper.Read(result, 2, 6) == 2 && result[2] == 30 && result[3] == 40, "异步预读保序交接");
                }
                Check(held.GetValue(wrapper) == null, "前缀消费完成后释放启动大数组");
                int offset = pending ? 4 : 2;
                Check(wrapper.Read(result, offset, 8 - offset) == 5 - offset && result[4] == 50,
                    "释放前缀后继续从原流读取");
                Check(wrapper.Read(result, 0, 8) == 0, "不重复已交接的字节");
            }
        }
        for (int cut = 1; cut < FlvHeader.Length; cut++)
        using (var tail = new MemoryStream(FlvHeader, cut, FlvHeader.Length - cut))
        using (var joined = (Stream)Activator.CreateInstance(type, new object[] { FlvHeader, 0, cut, tail }))
        {
            var header = (byte[])Call("ReadRelayFlvHeader", joined);
            Check(header != null && Convert.ToBase64String(header) == Convert.ToBase64String(FlvHeader),
                "预读末尾在 FLV 文件头内仍能读齐 " + cut);
        }
    }

    private static void TestDouyuRoomStatusErrors()
    {
        var room = new Dictionary<string, object> { { "show_status", 0 } };
        var root = new Dictionary<string, object> { { "room", room } };
        Check(Call("DouyuRoomData", root) == room, "旧版无 error 的房态仍可用");
        foreach (object error in new object[] { 1, "invalid", null })
        {
            root["error"] = error;
            Check(Call("DouyuRoomData", root) == null, "错误响应不作为下播依据");
        }
        root["error"] = "0";
        Check(Call("DouyuRoomData", root) == room, "请求明确成功时保留房态");
    }

    private static void TestRelayFreshVideoState()
    {
        object flow = RelayPolicy("RelayFlow");
        Func<string> state = delegate { return ((string)CallPolicy(flow, "Frame", 2000L, 1)).Split(' ')[4]; };
        Action<bool> send = delegate(bool video)
        {
            CallPolicy(flow, "Begin", 1000L, video);
            CallPolicy(flow, "Complete", 1010L, 30, null);
        };
        send(false);
        Check(state() == "connecting", "首个视频之前仍在连接");
        send(true);
        Check(state() == "streaming", "视频写入成功后进入播放");
        foreach (string prior in new[] { "retrying", "waiting" })
        {
            CallPolicy(flow, "State", prior);
            send(false);
            Check(state() == prior, "旧连接的视频计数不能覆盖当前状态 " + prior);
            send(true);
            Check(state() == "streaming", "写入本段视频后再恢复播放");
        }
    }

    private static void TestDistinctDouyuRates()
    {
        var rows = new[] { Rate("原画", 0, 8000), Rate("流畅", 1, 1000), Rate("高清", 2, 2000),
            Rate("高码率", 3, 4000), Rate("重复高码率", 3, 4000), Rate("重复原画", 0, 7000) };
        object[] args = { rows, "high", 0 };
        Check((int)Call("PickDouyuRate", args) == 2 && (int)args[2] == 2000, "重复的高码率不改变转码档中位数");
        args[1] = "best";
        Check((int)Call("PickDouyuRate", args) == 0 && (int)args[2] == 8000, "原画档和实际码率使用同一行");
        args[1] = "smooth";
        Check((int)Call("PickDouyuRate", args) == 1 && (int)args[2] == 1000, "流畅仍取最低有效转码档");
        var first = new Dictionary<string, object> {
            { "rate", "2" }, { "rtmp_url", "https://198.18.0.2" }, { "rtmp_live", "test.flv" }
        };
        Check((bool)Call("DouyuAlreadySelected", first, 2), "首条已是目标档，不重复请求");
        Check(!(bool)Call("DouyuAlreadySelected", first, 1), "换档时必须重新请求");
        first["rtmp_live"] = "";
        Check(!(bool)Call("DouyuAlreadySelected", first, 2), "无效的首条地址不能直接复用");
    }

    private static void TestRelayRejectedMedia()
    {
        var cache = hub.GetField("RelayUrlCachedUrl", Flags);
        var log = hub.GetField("RelayLogFile", Flags);
        object old = cache.GetValue(null), oldLog = log.GetValue(null);
        string directory = ReviewDirectory();
        int[] replies = { 401, 403, 404, 410, 429, 503, 403 };
        using (var server = new LogicPlaybackServer(delegate(int n, NetworkStream stream)
        {
            LogicPlaybackReply(stream, replies[n - 1], new byte[0]);
        }))
        try
        {
            log.SetValue(null, Path.Combine(directory, "relay.log"));
            string url = "http://127.0.0.1:" + server.Port + "/live.flv";
            for (int n = 0; n < replies.Length; n++)
            {
                string cached = n == replies.Length - 1 ? url + "?new=1" : url;
                cache.SetValue(null, cached);
                bool rejected = false;
                try { using ((HttpWebResponse)Call("OpenRelayUpstream", url, "huya")) { } }
                catch (TargetInvocationException error)
                {
                    var webError = error.InnerException as WebException;
                    rejected = webError != null && webError.Status == WebExceptionStatus.ProtocolError;
                }
                Check(rejected, "向上报告 CDN 请求失败 " + replies[n]);
                bool keep = replies[n] == 429 || replies[n] == 503 || cached != url;
                Check((string)cache.GetValue(null) == (keep ? cached : null),
                    "仅清除被明确拒绝的同一地址 " + replies[n]);
            }
            Check(server.Requests == replies.Length && server.Failure == null, "不向被拒地址追加探测");
        }
        finally
        {
            cache.SetValue(null, old);
            log.SetValue(null, oldLog);
            Directory.Delete(directory, true);
        }
    }

    private static void TestBiliTransportSelection()
    {
        string playlist = "#EXTM3U\n#EXT-X-STREAM-INF:CODECS=\"mp4a.40.2,avc1.640032\",BILI-QN=10000\nhttps://cdn.bilivideo.com/a.m3u8?qn=10000\n";
        Func<string, int, int> parse = (body, qn) => ((IList)Call("GuestBiliMaster", body, 400, qn)).Count;
        Check(parse(playlist, 10000) == 1 && parse(playlist, 400) == 0, "游客仅提升到请求范围内的实际高清档");
        Check(parse(playlist.Replace("qn=10000", "qn=250"), 10000) == 0
            && parse(playlist.Replace(".com/", ".com.example/"), 10000) == 0, "拒绝网关档位冲突和非平台 CDN");
        var hls = BiliFixtureFormat("fmp4", "https://198.18.0.9");
        var flv = BiliFixtureFormat("flv", "https://198.18.0.8");
        ((Dictionary<string, object>[])flv["codec"])[0]["current_qn"] = 250;
        var stream = new Dictionary<string, object> { { "format", new[] { hls } } };
        var play = new Dictionary<string, object> { { "stream", new[] { stream } } };
        var info = new Dictionary<string, object> { { "playurl", play } };
        var data = new Dictionary<string, object> { { "playurl_info", info } };
        var root = new Dictionary<string, object> { { "data", data }, { "code", 0 } };
        Func<bool, bool, string> format = delegate(bool relay, bool fallback)
        {
            var rows = (IList)Call("BiliPlaybackRoutes", root, relay, 400, fallback);
            return rows.Count == 0 ? null : (string)rows[0].GetType().GetProperty("Format").GetValue(rows[0], null);
        };
        Check(format(true, true) == "fmp4", "启动时没有 FLV 直接使用同一响应中的分片流");
        Check(format(true, false) == null, "中转重连不能接收分片流");
        stream["format"] = new[] { hls, flv };
        Check(format(true, true) == "fmp4", "高清分片优先于降档 FLV");
        var video = ((Dictionary<string, object>[])hls["codec"])[0];
        video["codec_name"] = "av1";
        video["base_url"] = "/index.m3u8?fixture=1";
        Check(format(true, true) == "fmp4" && format(true, false) == "flv", "AV1 高清只走直连");
        video["current_qn"] = 250;
        Check(format(true, true) == "flv", "同档保留 FLV");
        video["current_qn"] = 400;
        Check(format(false, true) == "fmp4", "关闭中转时保留直连的档位优先顺序");
        root["code"] = -1;
        Check(format(true, true) == null, "平台拒绝时不使用响应中的候选");
    }
}
