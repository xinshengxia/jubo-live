using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// 从主 partial 原样搬运；仍在同一 net48 编译单元。
internal static partial class LiveHub
{
    private static volatile bool DouyinNeedsProxy;
    private static string[] DouyinIpv4Cache;
    private static DateTime DouyinIpv4CacheAt;

    // ---------------- 限流空壳页 / 请求闸门（2026-10-26） ----------------
    //
    // 背景：抖音在「同一个客户端短时间抓太多房间页」时会返回**空壳页**——RSC 框架和
    // roomStore 都在，但 roomStore.roomInfo 里没有 room（和「房间不存在」的页面同模板）。
    // ParseDouyinRoom 只能返回 null，旧逻辑把它当成「抓不到房间页（网络或页面改版）」直接
    // 报给用户，而且开播标记要等 2 分钟才重查 —— 用户看到的就是一条误导的错误。
    // 实测（2026-10-26，12 路并发走应用同一条 .NET 请求链）：约 1/18 命中空壳页；收藏页一次要查
    // 15 个抖音房间（4 路并行）再叠加头像/预览查询就会触发。空壳页不带验证码，降速/等待即可恢复。
    //
    // 现在的处理：
    //   ① 识别空壳页 → 记 rate-limited 观测，短暂等待后重试一次（重试成功就照常给状态）；
    //   ② 抖音房间页请求统一闸门：最多 2 个在飞、相邻请求开始至少间隔 250 ms；
    //   ③ 同一房间 4 秒内的结果短时复用 + 单飞，合并「开播标记 / 头条 / 头像 / 预览」的重复请求；
    //   ④ TUN 假 IP（198.18.0.0/15）不再连 IP 字面量 —— 没有 SNI，TLS 会被对端掐断；
    //      真 IP 环境仍保留「IPv4 字面量优先」那条老路（绕开 IPv6「验证码中间页」）。
    internal enum DouyinFailureKind { None, Network, Timeout, Http, Parse, Shell, Captcha, RateLimited, CredentialUnavailable }

    internal sealed class DouyinFetchResult
    {
        internal readonly DouyinRoom Room;
        internal readonly DouyinFailureKind Failure;
        internal readonly int RetryAfterMs;

        internal DouyinFetchResult(DouyinRoom room, DouyinFailureKind failure, int retryAfterMs = 0)
        {
            Room = room; Failure = failure; RetryAfterMs = retryAfterMs;
        }

        internal string FailureNote
        {
            get
            {
                if (Failure == DouyinFailureKind.CredentialUnavailable) return "本机登录信息不可读，房态暂不可用。打开直播时可由 Rust 版解析。";
                if (Failure == DouyinFailureKind.Captcha) return "抖音要求网页验证（可点播放触发验证）";
                if (Failure == DouyinFailureKind.Shell || Failure == DouyinFailureKind.RateLimited)
                    return "抖音临时限流，稍后自动重试";
                if (Failure == DouyinFailureKind.Timeout) return "抖音房间页请求超时";
                if (Failure == DouyinFailureKind.Http) return "抖音房间页 HTTP 请求失败";
                if (Failure == DouyinFailureKind.Parse) return "抖音房间页无法解析";
                return "抓不到房间页（网络或页面改版）";
            }
        }
    }

    private sealed class DouyinRoomGate
    {
        internal int Users;
    }

    private static readonly object DouyinGate = new object();
    private static int DouyinInFlight;
    private static long DouyinLastStart;
    private static readonly Dictionary<string, DouyinRoomGate> DouyinRoomLocks = new Dictionary<string, DouyinRoomGate>();
    private static readonly Dictionary<string, Tuple<DouyinRoom, long>> DouyinCachedRooms = new Dictionary<string, Tuple<DouyinRoom, long>>();
    private const int DouyinRoomCacheCapacity = 128;
    private static bool DouyinLiteralBroken;
    private static long DouyinLiteralBrokenAt;
    private static int DouyinLiteralFailures;

    internal static int DouyinMaxInFlight = 2;
    internal static int DouyinFetchSpacingMs = 250;
    internal static int DouyinShellRetryDelayMs = 800;
    internal static int DouyinRoomCacheSeconds = 4;
    private const int DouyinLiteralBrokenMinutes = 10;

    // 限流按进程内同一平台请求共享，不把某个请求的失败原因或验证码共享给其他请求。
    private static long DouyinCooldownUntil;
    private static int DouyinShellStreak;
    private static long DouyinCooldownRevision;
    internal static int DouyinCooldownMs = 6000;
    private const int DouyinCooldownMaxMs = 18000;

    internal static bool IsDouyinRateLimited()
    {
        lock (DouyinGate) return Stopwatch.GetTimestamp() < DouyinCooldownUntil;
    }

    private static double DouyinMilliseconds(long elapsed)
    {
        return elapsed * (1000.0 / Stopwatch.Frequency);
    }

    private static long DouyinTicks(int milliseconds)
    {
        return (long)(milliseconds * (Stopwatch.Frequency / 1000.0));
    }

    /// <summary>按 198.18.0.0/15 识别 TUN / 透明代理给的假 IP：连字面量没有 SNI，TLS 会被掐断。</summary>
    internal static bool DouyinIsFakeAddress(IPAddress address)
    {
        if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] bytes = address.GetAddressBytes();
        return bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19);
    }

    private static bool DouyinLiteralUsable()
    {
        lock (DouyinGate)
        {
            if (DouyinLiteralBroken && DouyinMilliseconds(Stopwatch.GetTimestamp() - DouyinLiteralBrokenAt)
                >= DouyinLiteralBrokenMinutes * 60000)
            {
                DouyinLiteralBroken = false;
                DouyinLiteralFailures = 0;
            }
            return !DouyinLiteralBroken;
        }
    }

    private static void DouyinNoteLiteralFailure()
    {
        lock (DouyinGate)
        {
            if (++DouyinLiteralFailures < 2) return;
            DouyinLiteralBroken = true;
            DouyinLiteralBrokenAt = Stopwatch.GetTimestamp();
            DouyinLiteralFailures = 0;
        }
    }

    private static void DouyinNoteLiteralSuccess()
    {
        lock (DouyinGate) { DouyinLiteralFailures = 0; DouyinLiteralBroken = false; }
    }

    internal static void DouyinEnterFetch()
    {
        EnterDouyinFetch(CurrentPlaybackCancellation);
    }

    private static void EnterDouyinFetch(CancellationToken cancel)
    {
        lock (DouyinGate)
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                long now = Stopwatch.GetTimestamp();
                double since = DouyinMilliseconds(now - DouyinLastStart);
                if (DouyinInFlight < DouyinMaxInFlight && since >= DouyinFetchSpacingMs)
                {
                    DouyinInFlight++;
                    DouyinLastStart = now;
                    return;
                }
                int wait = DouyinInFlight >= DouyinMaxInFlight
                    ? 60 : Math.Max(10, DouyinFetchSpacingMs - (int)since);
                Monitor.Wait(DouyinGate, Math.Min(wait, 200));
            }
        }
    }

    internal static void DouyinLeaveFetch()
    {
        lock (DouyinGate)
        {
            if (DouyinInFlight > 0) DouyinInFlight--;
            Monitor.PulseAll(DouyinGate);
        }
    }

    private static void PruneDouyinCache(long now)
    {
        var expired = new List<string>();
        foreach (var entry in DouyinCachedRooms)
            if (DouyinMilliseconds(now - entry.Value.Item2) >= DouyinRoomCacheSeconds * 1000.0)
                expired.Add(entry.Key);
        foreach (string room in expired) DouyinCachedRooms.Remove(room);
    }

    private static DouyinRoom ReadDouyinCache(string room)
    {
        lock (DouyinGate)
        {
            PruneDouyinCache(Stopwatch.GetTimestamp());
            Tuple<DouyinRoom, long> entry;
            return DouyinCachedRooms.TryGetValue(room, out entry) ? entry.Item1 : null;
        }
    }

    private static void CacheDouyinRoom(string room, DouyinRoom info)
    {
        if (DouyinRoomCacheSeconds <= 0) return;
        lock (DouyinGate)
        {
            long now = Stopwatch.GetTimestamp();
            PruneDouyinCache(now);
            if (!DouyinCachedRooms.ContainsKey(room) && DouyinCachedRooms.Count >= DouyinRoomCacheCapacity)
            {
                string oldest = null;
                long oldestAt = long.MaxValue;
                foreach (var entry in DouyinCachedRooms)
                    if (entry.Value.Item2 < oldestAt) { oldestAt = entry.Value.Item2; oldest = entry.Key; }
                if (oldest != null) DouyinCachedRooms.Remove(oldest);
            }
            DouyinCachedRooms[room] = Tuple.Create(info, now);
        }
    }

    internal static void ResetDouyinFetchStateForTest()
    {
        lock (DouyinGate)
        {
            DouyinCachedRooms.Clear();
            DouyinRoomLocks.Clear();
            DouyinInFlight = 0;
            DouyinLastStart = 0;
            DouyinLiteralFailures = 0;
            DouyinLiteralBroken = false;
            DouyinCooldownUntil = 0;
            DouyinCooldownRevision = 0;
            DouyinShellStreak = 0;
            DouyinNeedsProxy = false;
        }
    }

    private static DouyinRoom FetchDouyinRoom(string room)
    {
        return FetchDouyinRoomResult(room, true, "playback", CurrentPlaybackCancellation).Room;
    }

    private static DouyinFetchResult FetchDouyinRoomResult(string room, bool allowCache, string channel, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(room)) return new DouyinFetchResult(null, DouyinFailureKind.Parse);
        DouyinRoom cached = allowCache ? ReadDouyinCache(room) : null;
        if (cached != null) return new DouyinFetchResult(cached, DouyinFailureKind.None);
        // Account-assisted playback is an explicit action. Badge/title refreshes
        // must not start a resolver, retry a broken login or overwrite playback health.
        if (allowCache && ConfiguredDouyinCompanion() != null)
            return new DouyinFetchResult(null, DouyinFailureKind.CredentialUnavailable);
        DouyinRoomGate gate;
        lock (DouyinGate)
        {
            if (!DouyinRoomLocks.TryGetValue(room, out gate)) DouyinRoomLocks[room] = gate = new DouyinRoomGate();
            gate.Users++;
        }
        bool ownsGate = false;
        try
        {
            while (!(ownsGate = Monitor.TryEnter(gate, 100))) cancel.ThrowIfCancellationRequested();
            cancel.ThrowIfCancellationRequested();
            cached = allowCache ? ReadDouyinCache(room) : null;
            if (cached != null) return new DouyinFetchResult(cached, DouyinFailureKind.None);
            int initialStreak;
            long revision;
            lock (DouyinGate)
            {
                long remaining = DouyinCooldownUntil - Stopwatch.GetTimestamp();
                if (remaining > 0) return new DouyinFetchResult(null, DouyinFailureKind.RateLimited,
                    (int)Math.Min(int.MaxValue, Math.Ceiling(DouyinMilliseconds(remaining))));
                initialStreak = DouyinShellStreak;
                revision = DouyinCooldownRevision;
            }

            DouyinFetchResult result = FetchDouyinRoomRound(room, channel, cancel);
            if (result.Failure == DouyinFailureKind.Captcha && channel == "playback")
            {
                cancel.ThrowIfCancellationRequested();
                if (!NeedsDouyinLoginRepair() && DouyinGuard.TryRefreshSilently(room))
                    result = MergeDouyinResults(result, FetchDouyinRoomRound(room, channel, cancel));
            }
            if (result.Failure == DouyinFailureKind.Shell && initialStreak == 0)
            {
                if (cancel.WaitHandle.WaitOne(Math.Max(0, DouyinShellRetryDelayMs))) cancel.ThrowIfCancellationRequested();
                // A concurrent request may have begun a cooldown during the delay.
                lock (DouyinGate)
                    if (Stopwatch.GetTimestamp() < DouyinCooldownUntil) return result;
                result = MergeDouyinResults(result, FetchDouyinRoomRound(room, channel, cancel));
            }

            lock (DouyinGate)
            {
                long now = Stopwatch.GetTimestamp();
                if (result.Failure == DouyinFailureKind.Shell || result.Failure == DouyinFailureKind.RateLimited)
                {
                    DouyinShellStreak = Math.Min(DouyinShellStreak + 1, 3);
                    int delay = Math.Max(result.RetryAfterMs, Math.Min(DouyinCooldownMaxMs, DouyinCooldownMs * DouyinShellStreak));
                    DouyinCooldownUntil = Math.Max(DouyinCooldownUntil, now + DouyinTicks(delay));
                    DouyinCooldownRevision++;
                }
                else if (result.Room != null && revision == DouyinCooldownRevision && now >= DouyinCooldownUntil)
                    DouyinShellStreak = 0;
            }
            // 弹幕响应含握手用的临时标识，仍在弹幕本次请求内消化。
            if (result.Room != null && channel == "playback") CacheDouyinRoom(room, result.Room);
            return result;
        }
        finally
        {
            if (ownsGate) Monitor.Exit(gate);
            lock (DouyinGate)
            {
                if (--gate.Users == 0) DouyinRoomLocks.Remove(room);
            }
        }
    }

    internal static DouyinFetchResult FetchDouyinDanmakuRoom(string room, CancellationToken cancel)
    {
        return FetchDouyinRoomResult(room, false, "danmaku", cancel);
    }

    private static DouyinFetchResult MergeDouyinResults(DouyinFetchResult first, DouyinFetchResult next)
    {
        if (next.Room != null || first == null) return next;
        // Preserve the most informative result from alternate routes, with rate limits
        // preceding challenge, shell, parse, HTTP and ordinary connection failures.
        return next.Failure > first.Failure ? next : first;
    }

    private static DouyinFetchResult FetchDouyinRoomRound(string room, string channel, CancellationToken cancel)
    {
        try { return FetchDouyinRoomOnce(room, channel, cancel); }
        catch (TimeoutException ex)
        {
            PlatformHealth.RecordForRoom("douyin", channel, "timeout", room);
            Diagnostics.Report("抖音房间获取", ex);
            return new DouyinFetchResult(null, DouyinFailureKind.Timeout);
        }
    }

    private static DouyinFetchResult FetchDouyinRoomOnce(string room, string channel, CancellationToken cancel)
    {
        string page = DouyinPagePrefix + room;
        bool triedProxy = DouyinNeedsProxy;
        DouyinFetchResult result = null;
        using (var budget = new MetadataRequestBudget(cancel, MetadataRequestBudget.TotalTimeoutMs))
        {
            if (triedProxy)
            {
                result = FetchDouyinRoomUrl(page, true, room, channel, cancel, budget);
                if (result.Room != null || result.Failure == DouyinFailureKind.RateLimited) return result;
            }
            if (DouyinLiteralUsable())
                foreach (string host in DouyinIpv4Hosts(budget))
                {
                    var attempt = FetchDouyinRoomUrl("https://" + host + "/" + room, false, room, channel, cancel, budget);
                    result = MergeDouyinResults(result, attempt);
                    if (result.Room != null || result.Failure == DouyinFailureKind.RateLimited) return result;
                    if (attempt.Failure == DouyinFailureKind.Shell) break;
                }
            result = MergeDouyinResults(result, FetchDouyinRoomUrl(page, false, room, channel, cancel, budget));
            if (result.Room != null || result.Failure == DouyinFailureKind.RateLimited || triedProxy) return result;
            return MergeDouyinResults(result, FetchDouyinRoomUrl(page, true, room, channel, cancel, budget));
        }
    }

    // 解析 A 记录并缓存 5 分钟（CDN 地址本来就会轮换）；取前两个就够，同一个池子。
    // TUN / 透明代理给的假 IP 直接跳过：连字面量没有 SNI，抖音会掐断 TLS（实测 2026-10-26）。
    private static string[] DouyinIpv4Hosts(MetadataRequestBudget budget)
    {
        if (!DouyinLiteralUsable()) return new string[0];
        if (DouyinIpv4Cache != null && (DateTime.UtcNow - DouyinIpv4CacheAt).TotalMinutes < 5) return DouyinIpv4Cache;
        var hosts = new List<string>();
        try
        {
            foreach (IPAddress address in budget.ResolveAddresses("live.douyin.com"))
            {
                if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (DouyinIsFakeAddress(address)) continue;
                hosts.Add(address.ToString());
                if (hosts.Count >= 2) break;
            }
        }
        catch (Exception) { budget.CheckCancellation(); }
        DouyinIpv4Cache = hosts.ToArray();
        DouyinIpv4CacheAt = DateTime.UtcNow;
        return DouyinIpv4Cache;
    }

    private static DouyinFetchResult FetchDouyinRoomUrl(string url, bool viaSystemProxy, string room,
        string channel, CancellationToken cancel, MetadataRequestBudget budget)
    {
        Uri logical = new Uri("https://live.douyin.com" + new Uri(url).PathAndQuery);
        bool viaIpv4Literal = false;
        try
        {
            return budget.Read(delegate
            {
                for (int redirects = 0; redirects <= 5; redirects++)
                {
                    var request = (HttpWebRequest)WebRequest.Create(url);
                    request.Host = logical.Host;
                    request.Timeout = request.ReadWriteTimeout = 8000;
                    request.Proxy = viaSystemProxy ? WebRequest.GetSystemWebProxy() : null;
                    request.UserAgent = DouyinUserAgent;
                    request.Accept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
                    request.Headers["Accept-Language"] = "zh-CN,zh;q=0.9";
                    string savedCookies = PlatformLogin.CookieHeaderForUri(logical);
                    request.AllowAutoRedirect = false;
                    request.Headers["Cookie"] = savedCookies.Length > 0
                        ? "__ac_nonce=" + DouyinNonce() + "; " + savedCookies
                        : "__ac_nonce=" + DouyinNonce();
                    request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    viaIpv4Literal = Uri.CheckHostName(new Uri(url).Host) == UriHostNameType.IPv4;

                    string html = null;
                    string redirectLocation = null;
                    string setCookieHeader;
                    EnterDouyinFetch(budget.Token);
                    try
                    {
                        budget.Observe(request);
                        using (HttpWebResponse response = ScopedGetTransportForTest == null
                            ? (HttpWebResponse)request.GetResponse()
                            : ScopedGetTransportForTest(logical, delegate(HttpWebRequest fixture)
                                {
                                    budget.Observe(fixture);
                                    fixture.Proxy = request.Proxy;
                                    fixture.Headers["Cookie"] = request.Headers["Cookie"];
                                }))
                        {
                            setCookieHeader = response.Headers["Set-Cookie"];
                            int status = (int)response.StatusCode;
                            if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                                redirectLocation = response.Headers["Location"];
                            else
                                using (Stream stream = response.GetResponseStream())
                                    html = MetadataRequestBudget.ReadText(stream, MetadataRequestBudget.PageBytes);
                        }
                    }
                    finally { DouyinLeaveFetch(); }
                    if (redirectLocation != null)
                    {
                        logical = ScopedRedirectTargetResolved(logical, redirectLocation, budget.ResolveAddresses);
                        url = logical.AbsoluteUri;
                        continue;
                    }

                    DouyinRoom parsed = ParseDouyinRoom(html);
                    if (parsed != null)
                    {
                        Match user = Regex.Match(html, @"user_unique_id\\?"":\s*\\?""?(\d{6,})");
                        parsed.UserUniqueId = user.Success ? user.Groups[1].Value : "";
                        CookieContainer cookies = new CookieContainer();
                        if (!string.IsNullOrEmpty(setCookieHeader))
                        {
                            try { cookies.SetCookies(logical, setCookieHeader); }
                            catch (CookieException ex) { Diagnostics.Report("抖音响应 Cookie", ex); }
                        }
                        Cookie ttwid = cookies.GetCookies(new Uri(DouyinPagePrefix))["ttwid"];
                        parsed.Ttwid = ttwid == null ? "" : ttwid.Value;
                        if (viaIpv4Literal) DouyinNoteLiteralSuccess();
                        PlatformHealth.RecordForRoom("douyin", channel, channel == "danmaku" ? "connecting" : "ready", room);
                        return new DouyinFetchResult(parsed, DouyinFailureKind.None);
                    }

                    bool captcha = DouyinGuard.IsCaptchaPage(html);
                    bool shell = !captcha && DouyinPageMissingRoom(html);
                    if (!viaSystemProxy && captcha) DouyinNeedsProxy = true;
                    PlatformHealth.RecordForRoom("douyin", channel, shell ? "rate-limited" : captcha ? "auth-required" : "parse-error", room);
                    if (!BoundedLog.TryAppend(Path.Combine(RuntimeDir, "logs", "relay.log"), PlatformHealth.ResponseSummary(html)))
                        Diagnostics.ReportLogBroken(null);
                    return new DouyinFetchResult(null, shell ? DouyinFailureKind.Shell
                        : captcha ? DouyinFailureKind.Captcha : DouyinFailureKind.Parse);
                }
                throw new InvalidDataException("重定向次数超限");
            });
        }
        catch (Exception ex)
        {
            cancel.ThrowIfCancellationRequested();
            if (ex is OperationCanceledException) ex = new TimeoutException("抖音房间请求超过总时限", ex);
            string state = PlatformHealth.Classify(ex);
            PlatformHealth.RecordForRoom("douyin", channel, state, room);
            var web = ex as WebException;
            using (var response = web == null ? null : web.Response as HttpWebResponse)
            {
                if (state == "rate-limited")
                    return new DouyinFetchResult(null, DouyinFailureKind.RateLimited,
                        MetadataRequestBudget.RetryAfterMilliseconds(response, DateTimeOffset.UtcNow));
            }
            Diagnostics.Report("抖音房间获取", ex);
            if (viaIpv4Literal && (state == "timeout" || state == "network-error")) DouyinNoteLiteralFailure();
            DouyinFailureKind failure = state == "timeout" ? DouyinFailureKind.Timeout
                : state == "http-error" || state == "auth-required" ? DouyinFailureKind.Http
                : state == "parse-error" ? DouyinFailureKind.Parse : DouyinFailureKind.Network;
            return new DouyinFetchResult(null, failure);
        }
    }

    // 中转每次连接都调它，拿到的必须是"当下有效"的直链，所以这里不缓存
    private static string ResolveDouyinUrl(string room)
    {
        bool offline;
        return ResolveDouyinUrl(room, out offline);
    }

    private static string ResolveDouyinUrl(string room, out bool offline)
    {
        offline = false;
        string ignoredTitle;
        string companion = ResolveDouyinWithCompanion(room, RelayQuality, out ignoredTitle);
        if (companion != null) return companion;
        DouyinRoom info = FetchDouyinRoomResult(room, false, "playback", CurrentPlaybackCancellation).Room;
        if (info == null) return null;                       // 页面没抓到：临时故障
        if (info.Status == 4) { offline = true; return null; }   // 只有已知状态 4 才明确下播
        if (info.Status != 2)
        {
            PlatformHealth.Record("douyin", "playback", "parse-error");
            return null;
        }
        return PickDouyinFlvUrlForQuality(info.FlvUrls, RelayQuality);
    }

    // 一次抓取同时得到标题和直链（房间页 1.1 MB，别为标题、取流各抓一遍）
    private static string PrepareDouyin(Target target, out string title)
    {
        string roomTitle;
        return PrepareDouyinWithMediaTitle(target, out title, out roomTitle);
    }

    private static bool InteractivePlaybackVerification = true;

    private static string PrepareDouyinWithMediaTitle(Target target, out string title, out string roomTitle)
    {
        target.DouyinFirstAddress = null;
        target.DouyinViaCompanion = false;
        string media = ResolveDouyinWithCompanion(target.Room, target.Quality, out title);
        if (media != null)
        {
            if (string.IsNullOrWhiteSpace(title)) title = "抖音直播 " + target.Room;
            roomTitle = CreatePlaybackTitleInfo(title, null).RoomTitle;
            target.DouyinFirstAddress = media;
            target.DouyinViaCompanion = true;
            CacheDouyinRoom(target.Room, new DouyinRoom { Status = 2, Title = title });
            PlatformHealth.RecordForRoom("douyin", "playback", "ready", target.Room);
            QueueBitrateHint(target, media);
            return media;
        }
        var result = FetchDouyinRoomResult(target.Room, false, "playback", CurrentPlaybackCancellation);
        if (result.Failure == DouyinFailureKind.Captcha)
        {
            if (NeedsDouyinLoginRepair()) throw new InvalidOperationException(DouyinLoginRepairMessage);
            if (!InteractivePlaybackVerification)
                throw new InvalidOperationException("抖音需要网页验证，请在启动器账号页完成验证后重试。");
            CurrentPlaybackCancellation.ThrowIfCancellationRequested();
            if (DouyinGuard.Verify(null, target.Room))
                result = FetchDouyinRoomResult(target.Room, false, "playback", CurrentPlaybackCancellation);
        }
        DouyinRoom info = result.Room;
        if (info == null)
            throw new InvalidOperationException("没能从抖音解析出房间信息（" + target.Room + "）：" + result.FailureNote);

        title = info.Owner != null && info.Title != null ? info.Owner + " - " + info.Title
            : info.Owner != null ? info.Owner
            : info.Title != null ? info.Title
            : "抖音直播 " + target.Room;
        roomTitle = CreatePlaybackTitleInfo(title, info.Title).RoomTitle;
        if (info.Status == 4) throw new InvalidOperationException(OfflinePlaybackMessage(target));
        if (info.Status != 2)
        {
            PlatformHealth.Record("douyin", "playback", "parse-error");
            throw new InvalidOperationException("抖音 " + target.Room + " 房间状态无法确认（status=" + info.Status + "），请稍后重试");
        }
        string url = PickDouyinFlvUrlForQuality(info.FlvUrls, target.Quality);
        if (url == null) throw new InvalidOperationException("抖音 " + target.Room + " 没解析出可用的直播地址");
        // The native resolver already obtained a fresh, usable address. A
        // second page load at relay startup can get a challenge or time out.
        if (IsDouyinFirstAddress(url)) target.DouyinFirstAddress = url;
        QueueBitrateHint(target, url);
        return url;
    }

    private static string FetchDouyinTitle(string room)
    {
        DouyinRoom info = FetchDouyinRoom(room);
        if (info != null)
        {
            if (info.Owner != null && info.Title != null) return info.Owner + " - " + info.Title;
            if (info.Owner != null) return info.Owner;
            if (info.Title != null) return info.Title;
        }
        return "抖音直播 " + room;
    }

}
