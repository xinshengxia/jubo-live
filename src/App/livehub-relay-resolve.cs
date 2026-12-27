using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class LiveHub
{
    // 直链解析：斗鱼自己调公开接口算（2 次 HTTPS，约 0.3~0.6 秒，比拉 streamlink 快 3 秒以上）；
    // 任何一步不对就退回 streamlink。
    // 注意：不能缓存旧链接——实测过期的斗鱼链接照样返回 200，但码率掉到 1Mbps 左右，播放器会一直缓冲。
    private static string ResolveRelayUrl(string platform, string room, bool forceRefresh)
    {
        bool offline;
        return ResolveRelayUrl(platform, room, forceRefresh, out offline);
    }

    // 解析结果短时复用：抖音/虎牙解析一次要抓整页（实测抖音房间页约 1 秒），
    // 而播放器等首包的耐心只有 1 秒左右（实测 PotPlayer 约 1.05 秒没数据就断开重连），
    // 每个连接都重抓一次整页会让它永远拿不到首包。
    // 斗鱼不参与复用：实测过期直链照样返回 200，但码率掉到 1Mbps 左右。
    // 2026-09-20 实测记录（斗鱼这三个数字别随手改）：
    //   ① 中继启动时解析出的那条斗鱼直链，给**第一条连接**用是好的（curl 3 秒收到 7140178 B）；
    //      同一条链接再给第二条连接用，上游几十毫秒就掐断：日志「上游 200」→ 51ms 后
    //      「准备重连 #1（已转发 0 MB）」→「重连 200」才接上——即老文档说的「一个直链基本只喂一条连接」。
    //   ② 所以斗鱼窗口钉死 0（每条连接重新解析，沿用原设计）。
    //   ③ 纠正一次本轮翻车：曾把这里设成 8 秒，看到斗鱼 0 字节就归咎于复用；事后定位真凶是同批改的
    //      SecurityProtocol=SystemDefault（见 InstallSafetyNets），复用被冤枉了。上面的 ① 才是真证据。
    //   ④ 已知未解：PotPlayer 等首包的耐心约 1.05 秒，而斗鱼每条连接重解析要 1~2 秒。要修得走
    //      「启动时预解析 N 条、每条只发一次」的池子，**不是**复用同一条。
    internal const double RelayUrlReuseSeconds = 20;
    internal const double DouyuRelayUrlReuseSeconds = 0;
    private static readonly object relayResolveGate = new object();
    private static readonly Dictionary<string, long> RelayBiliRouteFailures = new Dictionary<string, long>();
    private static string RelayUrlCachedKey;
    private static string RelayUrlCachedUrl;
    private static long RelayUrlCachedAt;
    private static long verifyUntil;
    private static string verifyKey;
    private static string RelayReplayUnavailableKey;
    private static string RelayReplayUnavailableState;
    private static long RelayReplayUnavailableUntil;

    // Called under relayResolveGate. Reconnecting clients share the remaining
    // interval, without starting another full wait from the time of their GET.
    private static int RelayReplayRemainingMs(string key)
    {
        if (RelayReplayUnavailableKey != key) return 0;
        return (int)Math.Max(0, RelayReplayUnavailableUntil - PlaybackMs());
    }

    // The media URL and route cooldown both use the relay's monotonic clock.
    private static bool RelayAddressFresh(long cachedAt, long now, double seconds)
    {
        return now >= cachedAt && now - cachedAt < seconds * 1000;
    }

    /// 复用窗口由平台适配器给（斗鱼是 0：它的直链只够喂一条连接，复用等于第二条连接收 31KB 就 EOF）。
    private static double RelayUrlReuseWindow(string platform)
    {
        IPlatformAdapter adapter = Platforms.Get(platform);
        return adapter == null ? RelayUrlReuseSeconds : adapter.RelayUrlReuseSeconds;
    }

    // offline = 上游明确"没在播"（虎牙/抖音可明确判定）；false 时可能是重播或临时解析失败。
    private static string ResolveRelayUrl(string platform, string room, bool forceRefresh, out bool offline)
    {
        string cacheKey = platform + ":" + room + ":" + RelayQuality;
        double window = RelayUrlReuseWindow(platform);
        if (!forceRefresh)
        {
            lock (relayResolveGate)
            {
                if (RelayReplayRemainingMs(cacheKey) > 0)
                {
                    offline = false;
                    return null;
                }
                if (window > 0 && RelayUrlCachedUrl != null && RelayUrlCachedKey == cacheKey
                    && RelayAddressFresh(RelayUrlCachedAt, PlaybackMs(), window))
                {
                    offline = false;
                    return RelayUrlCachedUrl;
                }
            }
        }
        string resolved = ResolveRelayUrlFresh(platform, room, out offline);
        if (resolved != null && GuardRelayUpstream(resolved) == null)
        {
            // 各平台解析器自己也校验过，但「安全靠每个调用点记得校验」迟早会漏 —— 产品出口再兜一次。
            // 离线测试注入的是 RelayResolver（Pump 的参数），不经过这里，本地测试服务器照常能用。
            RelayLog("上游地址未通过安全校验（回环/私网/本地域名），已拒绝本次解析");
            return null;
        }
        if (resolved != null)
        {
            lock (relayResolveGate)
            {
                RelayReplayUnavailableKey = null;
                RelayReplayUnavailableState = null;
                if (window > 0)
                {
                    RelayUrlCachedKey = cacheKey;
                    RelayUrlCachedUrl = resolved;
                    RelayUrlCachedAt = PlaybackMs();
                }
            }
        }
        return resolved;
    }

    /// 解析上游直链。2026-09-27 起「哪家怎么解析、能不能判下播」交给适配器（评估报告 §7），
    /// 这里只保留**共用**的编排：解析 → 判下播 → 退 streamlink。
    internal static string RelayStreamlinkQuality(string quality)
    {
        if (quality == "smooth") return "540p,480p,360p,2000k,1500k,worst";
        if (quality == "high") return "1080p,1080p60,4000k,3000k,720p,720p60,best";
        return "best";
    }

    private static string ResolveRelayUrlFresh(string platform, string room, out bool offline)
    {
        offline = false;
        IPlatformAdapter adapter = Platforms.Get(platform);
        if (adapter == null) return null;
        Target target = Parse(platform + ":" + room, "bili");
        if (target == null) return null;
        target.Quality = RelayQuality;
        if (platform == "bili")
        {
            List<BiliStreamCandidate> candidates = TryBiliPlaybackCandidates(room, RelayQuality, Cookie, true);
            string flv = candidates.Count == 0 ? null : candidates[0].Url;
            lock (relayResolveGate)
            {
                long now = PlaybackMs();
                var expired = new List<string>();
                foreach (var failure in RelayBiliRouteFailures)
                    if (failure.Value <= now) expired.Add(failure.Key);
                foreach (string host in expired) RelayBiliRouteFailures.Remove(host);
                foreach (BiliStreamCandidate candidate in candidates)
                    if (!RelayBiliRouteFailures.ContainsKey(new Uri(candidate.Url).Host))
                    {
                        flv = candidate.Url;
                        break;
                    }
            }
            if (flv == null) offline = RoomState(platform, room) == RoomStateKind.Offline;
            PlatformHealth.ResolutionResult(platform, flv, offline);
            return flv;
        }

        PlatformHealth.SetRoom(platform, room);
        PlatformHealth.Record(platform, "playback", "connecting");
        RoomStateKind checkedState = RoomStateKind.Unknown;
        string roomNote = null;
        // 虎牙必须在取流前分清 OFF 与 REPLAY：只有 OFF 拒播，REPLAY 继续尝试三条 CDN。
        // 抖音解析器本身会随同一次房间页解析给出 offline，避免在这里重复抓页。
        if (platform == "huya")
        {
            checkedState = CheckRoomState(platform, room, out roomNote);
            if (checkedState == RoomStateKind.Offline)
            {
                offline = true;
                PlatformHealth.ResolutionResult(platform, null, true);
                return null;
            }
        }
        string failureReason;
        string direct = adapter.ResolveStreamUrl(target, out offline, out failureReason);
        if (platform == "douyin")
        {
            lock (relayResolveGate)
            {
                verifyKey = room;
                verifyUntil = failureReason == "VERIFICATION" ? PlaybackMs() + 15000 : 0;
            }
            if (failureReason == "VERIFICATION")
            {
                PlatformHealth.Record(platform, "playback", "auth-required");
                return null;
            }
        }
        PlatformHealth.ResolutionResult(platform, direct, offline);
        if (direct != null) return direct;
        if (offline) return null;      // 上游明确没在播（能判的平台自己会置位）

        if (adapter.NeedsRelay && !adapter.CanTellOffline)
        {
            // 解析不出直链时问一句「到底在不在播」：明确没播 → 让中转挂起等下播重开，而不是反复重试
            checkedState = CheckRoomState(platform, room, out roomNote);
            if (checkedState == RoomStateKind.Offline)
            { offline = true; PlatformHealth.ResolutionResult(platform, null, true); return null; }
        }
        // 抖音的「没有第二条本地路径、失败才退 streamlink」已经由适配器那条解析覆盖（它自带 offline 判定）
        string url = null;
        try
        {
            if (File.Exists(StreamlinkConsole) && MetadataRequestBudget.RemainingHostLimit(new Uri(target.Url).Host) == 0
                && (platform != "douyin" || !IsDouyinRateLimited()))
            {
                int exit; bool truncated;
                string output = RunCaptureBounded(StreamlinkConsole, "--stream-url " + QuoteWindowsArg(target.Url)
                    + " " + RelayStreamlinkQuality(target.Quality), 30000, 65536, out exit, out truncated);
                if (exit == 0 && !truncated) url = FirstUrl(output);
            }
        }
        catch (Exception ex) { RelayLog("备用解析器失败 " + ex.GetType().Name); }
        PlatformHealth.ResolutionResult(platform, url, offline);
        if (url == null && checkedState == RoomStateKind.Replay)
        {
            string reason = failureReason ?? roomNote ?? "未解析到可用直链";
            // 状态文件只写人话原因，不写 URL / 响应正文 / 标头；Pump 据此延长重试间隔并让 mpv 显示 OSD。
            reason = reason.Replace("\r", " ").Replace("\n", " ").Replace("|", "/");
            lock (relayResolveGate)
            {
                RelayReplayUnavailableKey = platform + ":" + room + ":" + RelayQuality;
                RelayReplayUnavailableState = "REPLAY-UNAVAILABLE|" + reason;
                RelayReplayUnavailableUntil = PlaybackMs() + RelayRetrySeconds * 1000L;
            }
        }
        return url;
    }
}
