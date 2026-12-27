// Relay lifecycle, upstream transport and diagnostics. See livehub-relay-*.cs for parsing and resolution.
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
    // ---------------- 斗鱼专用本地中转 ----------------
    //
    // 为什么需要（2026-09-18 实测结论）：
    //  1) 斗鱼 CDN 的响应是 Connection: keep-alive 且既没有 Content-Length 也没有 chunked，
    //     HTTP/1.1 下 body 没有边界，PotPlayer 会永远停在「即将播放」
    //     （虎牙是 chunked、B站 是 Connection: close，所以它们直接给直链就行；mpv/ffmpeg 不在乎）。
    //  2) 仅带本次会话标记的 PotPlayer HTTP/1.1 请求使用分块传输，规避长响应的 4 GiB 边界。
    //     mpv 和 HTTP/1.0 仍返回连续 FLV。两条路径都只在整场响应结束时断开。
    //  3) PotPlayer 会先开一条连接探测、再开第二条正式播；斗鱼一个直链基本只够喂一条连接，
    //     所以每条连接都要重新解析一次直链（复用旧链接第二条只能收到 ~31KB 就 EOF）。
    // 曾经有个 PickFreePort()（先绑 0 拿端口→立刻释放→把端口交给子进程去绑）。2026-09-20 删掉：
    // 那中间有窗口会被别的进程抢走，而且「端口可用」这件事本来就不该在父进程里猜——
    // 现在由中转自己绑 0 并回报实际端口（见 StartRelay）。

    // 起中转并等它就绪，返回**中转实际绑定到的端口**。
    // 2026-09-20：端口不再由启动器 PickFreePort() 先占后放（探测→释放→子进程再绑，中间有窗口
    // 会被别的进程抢走，多开时偶发；也是起播前要 Thread.Sleep(700) 的原因之一）。现在传 0，
    // 由中转自己绑（系统分配）并把端口写进 READY 状态文件回报。
    private static int StartRelay(Target target)
    {
        string exe = Application.ExecutablePath;
        string token = target.SessionId ?? NewSessionId();
        string statusFile = Path.Combine(RuntimeDir, "relay-" + token + ".status");
        try { if (File.Exists(statusFile)) File.Delete(statusFile); } catch (Exception) { }
        ProcessStartInfo psi = new ProcessStartInfo(exe, "--relay " + target.Platform + " " + target.Room + " 0 " + token
            + " " + NormalizeQuality(target.Quality) + (target.BufferMode == "follow" ? " follow" : "") + ChildProcessPathArguments());
        // Transfer the one pre-resolved address through the child input pipe.
        // It must not appear in process arguments, the environment or relay files.
        string initial = target.Platform == "douyin" && IsDouyinFirstAddress(target.DouyinFirstAddress) ? target.DouyinFirstAddress :
            target.Platform == "bili" && IsBiliFirstAddress(target.BiliFirstAddress) ? target.BiliFirstAddress : null;
        target.DouyinFirstAddress = null;
        target.BiliFirstAddress = null;
        psi.UseShellExecute = initial == null;
        if (initial != null)
        {
            psi.RedirectStandardInput = true;
            psi.CreateNoWindow = true;
            psi.EnvironmentVariables[target.Platform == "bili" ? "JUBO_BILI_FIRST" : "JUBO_DOUYIN_FIRST"] = "native";
        }
        psi.WorkingDirectory = Path.GetDirectoryName(exe);
        Process relay = Process.Start(psi);
        try
        {
            if (initial != null)
            {
                using (StreamWriter writer = relay.StandardInput)
                {
                    byte[] data = Encoding.UTF8.GetBytes(initial);
                    writer.BaseStream.Write(data, 0, data.Length);
                }
            }
            var waiting = Stopwatch.StartNew();
            while (waiting.Elapsed < TimeSpan.FromSeconds(35))
            {
                if (CurrentPlaybackCancellation.IsCancellationRequested)
                {
                    try { relay.Kill(); } catch (Exception) { }
                    throw new OperationCanceledException();
                }
                if (File.Exists(statusFile))
                {
                    string result = File.ReadAllText(statusFile, Encoding.UTF8).Trim();
                    try { File.Delete(statusFile); } catch (Exception) { }
                    if (result == "OFFLINE") throw new InvalidOperationException(OfflinePlaybackMessage(target));
                    // READY <端口>：端口由中转回报，启动器不再自己猜
                    int readyPort = RelayReadyPort(result);
                    if (readyPort != 0 && !relay.HasExited)
                    {
                        target.PendingRelay = relay;
                        relay = null;
                        return readyPort;
                    }
                    break;
                }
                if (relay.HasExited) break;
                Thread.Sleep(50);
            }
        }
        finally { if (relay != null) CloseLaunchRelay(relay, true); }
        // 起不来时先问房间状态：只有真 OFF 才说未开播；重播要明确说明是重播流取不到。
        string reason;
        RoomStateKind state = CheckRoomState(target.Platform, target.Room, out reason);
        if (state == RoomStateKind.Offline)
            throw new InvalidOperationException(OfflinePlaybackMessage(target));
        if (state == RoomStateKind.Replay)
            throw new InvalidOperationException(ReplayUnavailableMessage(reason ?? "中转未能就绪")
                + "：" + target.Platform + ":" + target.Room);
        throw new InvalidOperationException("直播中转未能就绪；请检查 "
            + Path.Combine(RuntimeDir, target.SessionId == null
                ? "relay-" + target.Platform + "-" + target.Room + ".log"
                : "session-" + target.SessionId + ".log"));
    }

    private static int RelayReadyPort(string status)
    {
        int port;
        return status != null && status.StartsWith("READY ", StringComparison.Ordinal)
            && status.Length <= 11
            && int.TryParse(status.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port > 0 && port <= 65535 ? port : 0;
    }

    // 中转状态文件：mpv 的 live-title.lua 和启动器界面都读它。
    //   ONLINE / RECONNECTING / OFFLINE / REPLAY-UNAVAILABLE|原因（空或不存在 = 正常运行/已结束）
    private static int RelayRetrySeconds = 20;   // 下播后每隔多久看一眼是否重新开播（测试可调）

    // 房间是否在播：由启动器写（它能查四家的房间状态接口，B站 这种不走中转的也有提示）
    private static string RoomStatePath(string platform, string room)
    {
        return Path.Combine(RuntimeDir, platform + "-" + room + ".state.txt");
    }

    private static string SessionRoomStatePath(Target target)
    {
        return target.SessionId == null ? RoomStatePath(target.Platform, target.Room)
            : Path.Combine(RuntimeDir, "session-" + target.SessionId + ".state.txt");
    }

    private static void CloseLaunchRelay(Process relay, bool stop)
    {
        using (relay)
        {
            if (!stop) return;
            try { if (!relay.HasExited) relay.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception ex) { Diagnostics.Report("停止本次启动的中转", ex); }
        }
    }

    private static void ReleaseLaunchRelay(Target target, bool stop)
    {
        Process relay = Interlocked.Exchange(ref target.PendingRelay, null);
        if (relay != null) CloseLaunchRelay(relay, stop);
    }

    private static void RunRoomWatcher(string platform, string room, string sessionId, int playerId)
    {
        try
        {
            using (Process player = Process.GetProcessById(playerId)) RunOwnedRoomWatcher(platform, room, sessionId, player, null);
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception ex) { Diagnostics.Report("房态监控进程", ex); }
    }

    private static void RunOwnedRoomWatcher(string platform, string room, string sessionId, Process player, long? startTicks,
        bool mpv = true)
    {
        Target target = Parse(platform + ":" + room, "bili");
        if (target == null || player.HasExited ||
            (startTicks.HasValue && player.StartTime.ToUniversalTime().Ticks != startTicks.Value)) return;
        target.SessionId = sessionId;
        string playerState = mpv && !string.IsNullOrEmpty(sessionId) ? SessionRoomStatePath(target) : null;
        long sequence = 0;
        while (!player.HasExited && !MpvDetached(playerState, player.Id))
        {
            // A fresh relay heartbeat proves playback. When it goes stale,
            // let the normal platform check distinguish offline from a stall.
            RoomStateKind state = platform == "douyin"
                ? DouyinStateFromRelay(ReadRelayDiagText(target), DateTime.UtcNow)
                : RoomStateKind.Unknown;
            if (state != RoomStateKind.Live)
            {
                string note;
                state = QueryRoomState(platform, room, out note);
                // Playback can recover while a room-page request is pending.
                if (platform == "douyin" && state != RoomStateKind.Live)
                    state = DouyinStateAfterPoll(state, ReadRelayDiagText(target), DateTime.UtcNow);
            }
            if (player.HasExited || MpvDetached(playerState, player.Id)) break;
            PlatformHealth.RecordRoomState(platform, room, state);
            string marker = RoomStateFileText(platform, state).Split('|')[0];
            string snapshot = marker + "|" + (++sequence).ToString(CultureInfo.InvariantCulture) +
                "|" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            try { AtomicWriteAllText(SessionRoomStatePath(target), snapshot); }
            catch (IOException ex) { Diagnostics.Report("写入会话房态", ex); }
            catch (UnauthorizedAccessException ex) { Diagnostics.Report("写入会话房态", ex); }
            for (int tick = 0; tick < 10; tick++)
                if (player.WaitForExit(1000) || MpvDetached(playerState, player.Id)) return;
        }
    }

    private static RoomStateKind DouyinStateAfterPoll(RoomStateKind observed, string latest, DateTime now)
    {
        return DouyinStateFromRelay(latest, now) == RoomStateKind.Live ? RoomStateKind.Live : observed;
    }

    private static RoomStateKind ReadSessionRoomState(Target target)
    {
        try
        {
            string[] fields;
            using (var file = File.Open(SessionRoomStatePath(target), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = new StreamReader(file, Encoding.UTF8))
            {
                if (file.Length > 512) return RoomStateKind.Unknown;
                fields = reader.ReadToEnd().Trim().Split('|');
            }
            if (fields.Length == 3)
            {
                long sequence, sampled;
                DateTime now = DateTime.UtcNow;
                if (!long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out sequence) || sequence <= 0
                    || !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out sampled)
                    || sampled > now.Ticks || sampled < now.AddSeconds(-45).Ticks) return RoomStateKind.Unknown;
            }
            else if (fields.Length != 1) return RoomStateKind.Unknown; // 仅兼容旧版单独的房态标记。
            switch (fields[0])
            {
                case "LIVE": return RoomStateKind.Live;
                case "OFFLINE": return RoomStateKind.Offline;
                case "LOOP":
                case "REPLAY":
                case "RECORDING": return RoomStateKind.Replay;
                default: return RoomStateKind.Unknown;
            }
        }
        catch (IOException) { return RoomStateKind.Unknown; }
        catch (UnauthorizedAccessException) { return RoomStateKind.Unknown; }
    }

    private static void StartRoomWatcher(Target target, Process player, string playerKind)
    {
        bool watchRoom = target.MonitorRoom;
        bool pot = playerKind == "potplayer";
        if ((!watchRoom && !pot) || target.SessionId == null) return;
        try
        {
            string role = pot ? (watchRoom ? "pot-room" : "pot") : "room";
            if (pot && target.PotResume && target.Relayed) role += "-resume";
            string extra = " " + role + " " + player.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
            var start = new ProcessStartInfo(Application.ExecutablePath,
                "--watch " + target.Platform + " " + target.Room + " " + target.SessionId + " " + player.Id + extra + ChildProcessPathArguments());
            start.UseShellExecute = true;
            start.WorkingDirectory = Path.GetDirectoryName(Application.ExecutablePath);
            using (Process watcher = Process.Start(start)) { }
        }
        catch (Exception) { }
    }

    // 弹幕覆盖层子进程：只在 B站 且需要时拉起；与 --watch 同构 —— 播放器退出它就自己收工，
    // 关掉启动器窗口也不影响它（用户的实际习惯就是开着播放器把启动器关掉）。
    private static void StartDanmakuHost(Target target, Process player)
    {
        // ⚠️ 这里原来写的是 `target.Platform != "bili"` —— 只给 B站 拉覆盖层。
        //    加虎牙/斗鱼/抖音时漏改了，于是**探针能跑通、实际用却一条弹幕都没有**：
        //    探针是直接调 `--danmaku`，绕过了启动器这条路径。
        //    现在改成问工厂「这个平台接进来了吗」，以后加平台不会再漏。
        if (target.SessionId == null || player == null) return;
        if (!DanmakuClientFactory.IsSupported(target.Platform)) return;
        if (target.DanmakuMode == "off") return;
        try
        {
            if (target.DanmakuMode != "on")
            {
                DanmakuConfig config = DanmakuConfig.Load(DanmakuHost.ConfigPath());
                if (!config.AutoStart) return;
            }
            var start = new ProcessStartInfo(Application.ExecutablePath,
                "--danmaku " + target.Platform + " " + target.Room + " " + target.SessionId
                + " " + player.Id + " " + RoomOverlayMode(target) + ChildProcessPathArguments());
            start.UseShellExecute = true;
            start.WorkingDirectory = Path.GetDirectoryName(Application.ExecutablePath);
            using (Process danmaku = Process.Start(start))
            if (danmaku != null)
                DanmakuHost.Log("会话 " + target.SessionId + " 拉起弹幕进程 pid=" + danmaku.Id
                    + "（跟随播放器 pid=" + player.Id + "）");
        }
        catch (Exception ex) { DanmakuHost.Log("拉起弹幕进程失败: " + ex.Message); }
    }

    // 中转连接状态：由中转进程写
    private static string RelayStatePath(string platform, string room)
    {
        return Path.Combine(RuntimeDir, platform + "-" + room + ".relay.txt");
    }

    private static string SessionRelayStatePath(Target target)
    {
        return target.SessionId == null ? RelayStatePath(target.Platform, target.Room)
            : Path.Combine(RuntimeDir, "session-" + target.SessionId + ".relay.txt");
    }

    private static string ActiveRelayStatePath(string platform, string room)
    {
        return RelaySessionId == null ? RelayStatePath(platform, room)
            : Path.Combine(RuntimeDir, "session-" + RelaySessionId + ".relay.txt");
    }

    // 旧三态兼容入口；新代码一律走 RoomState，避免把重播压成 false/下播。
    private static bool? RoomIsLive(string platform, string room)
    {
        return LegacyRoomState(RoomState(platform, room));
    }

    private static RoomStateKind RoomState(string platform, string room)
    {
        string note;
        return CheckRoomState(platform, room, out note);
    }

    // 四家的房间状态：Live / Offline / Replay / Unknown。
    // note 是给用户看的原因（房间不存在 / 在放重播 / 接口没响应…），免得把"房间没了"说成"网络问题"。
    //
    // 2026-09-27：四段 if (platform == ...) 搬进各自的适配器（src\App\livehub-platforms.cs），
    // 这里只剩派发 —— 「哪家怎么查」从此只有一处定义。
    internal static RoomStateKind CheckRoomState(string platform, string room, out string note)
    {
        RoomStateKind state = QueryRoomState(platform, room, out note);
        PlatformHealth.RecordRoomState(platform, room, state);
        return state;
    }

    // The playback watcher reconciles telemetry before publishing the result.
    private static RoomStateKind QueryRoomState(string platform, string room, out string note)
    {
        IPlatformAdapter adapter = Platforms.Get(platform);
        if (adapter == null) { note = "不认识的平台：" + platform; return RoomStateKind.Unknown; }
        return adapter.GetRoomStateKind(room, out note);
    }


    private static Dictionary<string, object> Field2(Dictionary<string, object> data, string name)
    {
        return NestedDict(data, name);
    }

    internal static string HttpGetText(string url, string referer)
    {
        using (var budget = new MetadataRequestBudget(CurrentPlaybackCancellation, MetadataRequestBudget.TotalTimeoutMs))
            return budget.Read(delegate
            {
                return MetadataRequestBudget.ReadForHost(new Uri(url).Host, delegate
                {
                    using (HttpWebResponse response = OpenScopedGetResolved(url, 6000,
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:154.0) Gecko/20100101 Firefox/154.0", referer,
                        delegate(HttpWebRequest request, Uri destination) { budget.Observe(request); },
                        false, budget.ResolveAddresses))
                    using (Stream body = response.GetResponseStream())
                        return MetadataRequestBudget.ReadText(body, MetadataRequestBudget.PageBytes);
                });
            });
    }

    internal static HttpWebResponse OpenScopedGet(string url, int timeout, string userAgent, string referer,
        Action<HttpWebRequest, Uri> configure, bool useSystemProxy = true)
    {
        return OpenScopedGetResolved(url, timeout, userAgent, referer, configure, useSystemProxy, null);
    }

    private static HttpWebResponse OpenScopedGetResolved(string url, int timeout, string userAgent, string referer,
        Action<HttpWebRequest, Uri> configure, bool useSystemProxy, Func<string, IPAddress[]> resolver)
    {
        Uri logical = new Uri(url);
        for (int redirect = 0; redirect <= 5; redirect++)
        {
            Uri destination = logical;
            // 使用现有公网地址钉扎，防止重定向检查与连接之间再次 DNS 解析到私网。
            Action<HttpWebRequest> configureRequest = delegate(HttpWebRequest request)
                {
                    request.Proxy = useSystemProxy ? WebRequest.DefaultWebProxy : null;
                    request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    string cookies = PlatformLogin.CookieHeaderForUri(destination);
                    if (cookies.Length > 0) request.Headers["Cookie"] = cookies;
                    if (configure != null) configure(request, destination);
                };
            HttpWebResponse response;
            if (ScopedGetTransportForTest != null) response = ScopedGetTransportForTest(destination, configureRequest);
            else if (!useSystemProxy) response = OpenRemoteResponseResolved(logical.AbsoluteUri, timeout, userAgent, referer, configureRequest, false, resolver);
            else
            {
                // 抖音客户端原本使用系统代理；代理负责解析目标，保留该路径的网络行为。
                if (!IsSafeRemoteHttpUrlResolved(logical.AbsoluteUri, resolver)) throw new InvalidDataException("代理请求目标被拒绝");
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(logical);
                request.AllowAutoRedirect = false; request.Timeout = request.ReadWriteTimeout = timeout;
                if (userAgent != null) request.UserAgent = userAgent;
                if (referer != null) request.Referer = referer;
                configureRequest(request);
                response = (HttpWebResponse)request.GetResponse();
            }
            int status = (int)response.StatusCode;
            if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
            {
                try { logical = ScopedRedirectTargetResolved(logical, response.Headers["Location"], resolver); }
                finally { response.Dispose(); }
                continue;
            }
            return response;  // 最终响应所有权交给调用方的 using。
        }
        throw new WebException("重定向次数超限");
    }

    // 仅离线回归设置：保持逻辑 URL，实际连接定向到合成 loopback 服务。
    internal static Func<Uri, Action<HttpWebRequest>, HttpWebResponse> ScopedGetTransportForTest = null;
    internal static Func<string, IPAddress[]> ScopedRedirectResolverForTest = null;

    internal static Uri ScopedRedirectTarget(Uri original, string location)
    {
        return ScopedRedirectTargetResolved(original, location, null);
    }

    private static Uri ScopedRedirectTargetResolved(Uri original, string location, Func<string, IPAddress[]> resolver)
    {
        Uri next;
        if (string.IsNullOrEmpty(location) || !Uri.TryCreate(original, location, out next)
            || (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
            || next.UserInfo.Length > 0 || (original.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
            || !IsSafeRemoteHttpUrlResolved(next.AbsoluteUri, ScopedRedirectResolverForTest ?? resolver)) throw new InvalidDataException("重定向目标被拒绝");
        return next;
    }

    private const string RelayOfflineEnded = "OFFLINE-ENDED";
    private static readonly object relayStateGate = new object();

    private static void PublishRelayState(string platform, string room, string state)
    {
        lock (relayStateGate)
        {
            if (relayTerminalOffline && state != RelayOfflineEnded) return;
            try { AtomicWriteAllText(ActiveRelayStatePath(platform, room), state); }
            catch (IOException ex) { Diagnostics.Report("写入中继状态", ex); }
            catch (UnauthorizedAccessException ex) { Diagnostics.Report("写入中继状态", ex); }
        }
    }

    private static bool RelayVerificationAllowed(long started, long now)
    {
        return now >= started && now - started < 600000;
    }

    private static string ReadActiveRelayState(string platform, string room)
    {
        lock (relayResolveGate)
        {
            if (platform == "douyin" && verifyKey == room && PlaybackMs() < verifyUntil)
                return "VERIFICATION";
            if (RelayReplayRemainingMs(platform + ":" + room + ":" + RelayQuality) > 0)
                return RelayReplayUnavailableState;
        }
        try
        {
            string path = ActiveRelayStatePath(platform, room);
            string state = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() : "";
            // 状态文件只向播放器展示重播提示。下一轮网络失败不能沿用过期的房态。
            // Only Douyin has a short-lived verification result above.
            if (platform == "douyin" && state == "VERIFICATION") return "";
            return state.StartsWith("REPLAY-UNAVAILABLE|", StringComparison.Ordinal) ? "" : state;
        }
        catch (Exception) { return ""; }
    }

    // 播放器是不是已经走了（对方关闭连接时 Poll 返回可读且没有数据）
    private static bool ClientGone(TcpClient client)
    {
        try
        {
            Socket socket = client.Client;
            if (socket == null) return true;
            return socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0;
        }
        catch (Exception) { return true; }
    }

    private static bool WaitRelayRetry(TcpClient client, int milliseconds)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (elapsed.ElapsedMilliseconds < milliseconds)
        {
            if (relayTerminalOffline || ClientGone(client)) return false;
            int remaining = milliseconds - (int)elapsed.ElapsedMilliseconds;
            if (remaining > 0) Thread.Sleep(Math.Min(100, remaining));
        }
        return !relayTerminalOffline && !ClientGone(client);
    }

    private static void PublishRelayStatus(string statusFile, string status)
    {
        if (statusFile == null) return;
        try
        {
            File.WriteAllText(statusFile + ".tmp", status, new UTF8Encoding(false));
            File.Move(statusFile + ".tmp", statusFile);
        }
        catch (Exception) { }
    }

    // 中转的并发上限与存活规则（2026-09-20 抽成常量/纯函数，离线回归直接钉）：
    //   · 并发上限 8：播放器探测 + 正式 + 重连也就 2~3 条，8 是防「本地无关进程把连接占满」；
    //   · 有连接被服务过之后，最后一个连接走了要再等 180 秒才退 —— PotPlayer 缓冲/重连的间隔可能很长，
    //     退出太早它就连不上了；
    //   · 一条连接都没来过时最多等 120 秒，免得留下一个永远没人连的空中转。
    private const int RelayMaxConnections = 8;
    private const int RelayIdleExitSeconds = 180;
    private const int RelayNoClientExitSeconds = 120;
    // 连续这么多次「一个字节都没转发出去」之后：清掉直链复用窗口，强制重新解析一次。
    // 2026-10-16 虎牙 910323：主播下播转重播后直链照样解析得出来，但每次都 403/挂住，
    // 中转拿着同一条地址 0 MB 空转 20 分钟（现在下播判定已修，这条是「地址过期」的兜底）。
    private const int RelayStalledAttemptsBeforeRefresh = 3;

    private static bool RelayAcceptsConnection(int active)
    {
        return active < RelayMaxConnections;
    }

    private static bool RelayShouldExit(bool served, int active, long started, long lastClient, long now)
    {
        if (served) return active == 0 && now - lastClient > RelayIdleExitSeconds * 1000L;
        return now - started > RelayNoClientExitSeconds * 1000L;
    }

    // 中转进程主体：先监听（PotPlayer 可以立刻连上排队），再解析上游地址，然后逐个连接转发
    private static void RunRelay(string platform, string room, int port, string statusFile)
    {
        relayWaitAfterOffline = DanmakuConfig.Load(DanmakuHost.ConfigPath()).WaitAfterOffline;
        RelayLogFile = Path.Combine(RuntimeDir, RelaySessionId == null
            ? "relay-" + platform + "-" + room + ".log"
            : "session-" + RelaySessionId + ".log");
        try { Directory.CreateDirectory(RuntimeDir); File.WriteAllText(RelayLogFile, "", Encoding.UTF8); } catch (Exception) { }
        PublishRelayState(platform, room, "");
        TcpListener listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        int boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;   // 传 0 时这里是系统分配的端口
        bool startupOffline;
        var startup = Stopwatch.StartNew();
        string initial = Environment.GetEnvironmentVariable("JUBO_DOUYIN_FIRST");
        if (platform == "douyin" && RelaySessionId != null && initial == "native")
        {
            Environment.SetEnvironmentVariable("JUBO_DOUYIN_FIRST", null);
            using (var input = Console.OpenStandardInput())
                AcceptDouyinFirstAddress(input, room);
        }
        if (platform == "bili" && RelaySessionId != null && Environment.GetEnvironmentVariable("JUBO_BILI_FIRST") == "native")
        {
            Environment.SetEnvironmentVariable("JUBO_BILI_FIRST", null);
            using (var input = Console.OpenStandardInput())
                AcceptBiliFirstAddress(input, room);
        }
        string upstream = ResolveRelayUrl(platform, room, false, out startupOffline);
        RelayLog("resolve_ms=" + startup.ElapsedMilliseconds);
        var firstAddress = new RelayFirstAddress(RelaySessionId == null && platform == "douyu" ? upstream : null);
        var ownership = new RelayOutputOwnership();
        RelayLog("上游地址=" + (upstream == null ? "(解析失败)" : "解析成功") + "，监听 127.0.0.1:" + boundPort);
        if (upstream == null && startupOffline)
        {
            PublishRelayState(platform, room, "OFFLINE");
            PublishRelayStatus(statusFile, "OFFLINE");
            listener.Stop();
            return;
        }
        if (upstream == null)
        {
            string state = ReadActiveRelayState(platform, room);
            if (!state.StartsWith("REPLAY-UNAVAILABLE|", StringComparison.Ordinal)
                && !(platform == "douyin" && state == "VERIFICATION"))
            { PublishRelayStatus(statusFile, "ERROR"); listener.Stop(); return; }
            PublishRelayState(platform, room, state);
        }
        // 重播暂时取不到流也让播放器连进来：live-title.lua 会显示准确原因，Pump 按 20 秒节流重试。
        // 真 OFF 已在 ResolveRelayUrlFresh 里置 offline，仍走 ERROR，不会打开一个假的播放窗口。
        using (ownership.Startup)
        using (var channel = new RelayChannel(RelaySessionId))
        {
            PublishRelayStatus(statusFile, "READY " + boundPort);
            RelayLog("ready_ms=" + startup.ElapsedMilliseconds);
            if (RelaySessionId != null && upstream != null) ownership.Startup.Start(upstream, platform);
            ServeRelay(listener, platform, room, firstAddress, ownership, channel);
        }
        listener.Stop();
        PublishRelayState(platform, room, "");
    }

    private static void ServeRelay(TcpListener listener, string platform, string room, RelayFirstAddress firstAddress,
        RelayOutputOwnership ownership, RelayChannel channel)
    {
        // Keep the reconnect window independent of wall-clock corrections.
        long started = PlaybackMs();
        long lastClient = started;
        int[] active = new int[1];
        bool served = false;
        bool watchingPlayer = false;
        long lastFlow = -1;
        while (true)
        {
            long now = PlaybackMs();
            if (now / 500 != lastFlow)
            {
                bool? exited = channel.ShouldStop(Volatile.Read(ref active[0]) != 0 || listener.Pending(), now);
                if (exited == true) { RelayLog("本次播放器已退出或切换媒体，中转结束"); break; }
                watchingPlayer = exited.HasValue;
                ownership.Startup.Expire();
                channel.Write(ownership, now);
                lastFlow = now / 500;
            }
            if (!watchingPlayer && RelayShouldExit(served, Volatile.Read(ref active[0]), started,
                Volatile.Read(ref lastClient), now)) break;
            if (!listener.Pending()) { Thread.Sleep(served ? 60 : 15); continue; }
            // PotPlayer 会先开一个连接探测、再开一个正式播放；必须并发服务，否则第二个连接被堵住（表现为有码率但黑屏）
            TcpClient client = listener.AcceptTcpClient();
            if (!RelayAcceptsConnection(Interlocked.CompareExchange(ref active[0], 0, 0)))
            {
                try { client.Close(); } catch (Exception) { }
                RelayLog("连接数达到上限，拒绝新连接");
                continue;
            }
            client.ReceiveTimeout = 5000;  // 空连接不能永久占用工作线程
            client.SendTimeout = 15000;
            served = true;
            Interlocked.Exchange(ref lastClient, PlaybackMs());
            Interlocked.Increment(ref active[0]);
            Thread worker = new Thread(delegate()
            {
                try
                {
                    // 每条连接都在 Pump 里各自解析（斗鱼一个直链基本只喂一条连接），
                    // 并且上游断了会在同一条连接里自动重连。
                    PumpConnection(client, platform, room, delegate(out bool offline)
                    {
                        string first = firstAddress.Take();
                        if (first == null) return ResolveRelayUrl(platform, room, false, out offline);
                        offline = false;
                        return first;
                    }, ownership);
                }
                catch (Exception ex) { RelayLog("连接异常: " + ex.GetType().Name + " HResult=0x" + ex.HResult.ToString("x")); }
                finally
                {
                    try { client.Close(); } catch (Exception) { }
                    Interlocked.Exchange(ref lastClient, PlaybackMs());
                    Interlocked.Decrement(ref active[0]);
                }
            });
            worker.IsBackground = true;
            worker.Start();
        }
    }

    private static string RelayLogFile;

    private static void RelayLog(string line)
    {
        if (RelayLogFile == null) RelayLogFile = Path.Combine(RuntimeDir, "relay.log");
        if (!BoundedLog.TryAppend(RelayLogFile, line)) Diagnostics.ReportLogBroken(null);
    }

    // 中转主体：把上游字节流喂给播放器；**上游断了就重新解析地址、重连，接着喂同一条播放器连接**，
    // 这样 CDN 定期掐连接（实测斗鱼就是这种情况：看一两分钟断一次）在播放器看来是无感的。
    private delegate string RelayResolver(out bool offline);
    private static bool relayWaitAfterOffline = true;
    private static volatile bool relayTerminalOffline;

    // Each worker already has a thread-local cancellation token understood by
    // the platform requests and fallback tools. Disconnect only this caller.
    private static string ResolveRelayForPlayer(TcpClient client, RelayResolver resolve, out bool offline)
    {
        var previous = CurrentPlaybackCancellation;
        using (var source = previous.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(previous, CancellationToken.None)
            : new CancellationTokenSource())
        using (var monitor = new System.Threading.Timer(delegate
        {
            if (!relayTerminalOffline && !ClientGone(client)) return;
            try { source.Cancel(); }
            catch (ObjectDisposedException) { } // The resolver finished during this timer tick.
            catch (AggregateException ex) { Diagnostics.Report("中转取流取消", ex); }
        }, null, 150, 150))
        {
            launchCancellation = source.Token;
            try { return resolve(out offline); }
            catch (OperationCanceledException)
            {
                if (!source.IsCancellationRequested || previous.IsCancellationRequested) throw;
                offline = false;
                return null;
            }
            finally { launchCancellation = previous; }
        }
    }

    private static void Pump(TcpClient client, string platform, string room, RelayResolver resolveUpstream)
    {
        PumpConnection(client, platform, room, resolveUpstream, new RelayOutputOwnership());
    }

    private static void PumpConnection(TcpClient client, string platform, string room, RelayResolver resolveUpstream,
        RelayOutputOwnership ownership)
    {
        NetworkStream output = client.GetStream();
        string firstLine;
        if (!TryReadRelayRequest(output, out firstLine))
        {
            RejectRelayRequest(output, "400 Bad Request");
            return;
        }
        RelayLog("收到播放器连接，平台=" + platform);
        if (!RelayRequestAllowed(firstLine))
        {
            RelayLog("令牌不匹配，拒绝（中转只服务本进程拉起的播放器）");
            RejectRelayRequest(output, "403 Forbidden");
            return;
        }
        if (relayTerminalOffline) { RejectRelayRequest(output, "410 Gone"); return; }
        long connection = ownership.Attach();
        RelayFlow flow = ownership.Counters(connection);
        var body = new RelayBody(output, PotChunkRequest(firstLine), flow);
        try
        {
            body.Headers();
            TransferRelay(client, body, platform, room, resolveUpstream, ownership, connection, flow, PotChunkRequest(firstLine));
            if (!ClientGone(client)) body.Finish();
        }
        finally
        {
            ownership.Detach(connection);
            RelayLog("连接结束 " + flow.Frame(PlaybackMs(), 0).TrimEnd());
        }
    }

    private static void TransferRelay(TcpClient client, RelayBody output, string platform, string room,
        RelayResolver resolveUpstream, RelayOutputOwnership ownership, long connection, RelayFlow flow, bool pot)
    {
        var edge = new VideoEdge();
        var startup = Stopwatch.StartNew();
        bool videoSent = false;
        bool firstUpstream = true;
        long totalBytes = 0;
        long reportBytes = 0;
        DateTime lastReport = DateTime.UtcNow;
        int reconnects = 0;
        // One shared affine clock, with per-track epoch confirmation. An old
        // audio tail must never inherit the new video's clock offset.
        RelayTimeline timeline = new RelayTimeline();
        var mediaTracks = new RelayTrackProgress();
        byte trackFlags = 0;
        Stopwatch consecutiveOutage = Stopwatch.StartNew();
        long verificationStarted = -1;
        // 连续「没有有效媒体进展」预算：CDN 正常分段续接后有效音视频 tag 会复位，
        // 只有反复连上却拿不到可播放音视频才累计失败（替代旧的累计 500 次重连上限）。
        RelayProgressBudget budget = new RelayProgressBudget();
        int droppedTags = 0;
        bool exhausted = false;
        bool forwardedMedia = false;
        string publishedState = null;   // 只在状态变化时写文件，别每轮都写盘
        // CDN 正常切断短连接后通常数百毫秒内续上，不为这些无感续接反复闪重连提示。
        // 以真正转发的音视频 tag 为进展；只有 FLV 头、元数据或重叠片段不能冒充恢复。
        Stopwatch mediaProgress = Stopwatch.StartNew();
        int stalled = 0;                // 连续「一个字节都没转发出去」的上游尝试次数
        int resolveFailures = 0;        // 连续「解析不到上游地址」次数：用于逐步放缓重试
        // 走到循环外时的收尾状态：null = 什么都不写（下播等待超时那条路，保留已写好的 OFFLINE）
        string finalState = "RECONNECTING";
        while (!budget.Exhausted && consecutiveOutage.Elapsed < TimeSpan.FromMinutes(3))
        {
            if (relayTerminalOffline) { flow.State("ended"); return; }
            if (ClientGone(client)) { RelayLog("播放器断开，结束"); return; }
            bool offline = false;
            RelayInput warm = reconnects == 0 ? ownership.Startup.Take(pot) : null;
            string upstream = warm != null ? warm.Url : ResolveRelayForPlayer(client, resolveUpstream, out offline);
            if (warm == null && relayTerminalOffline) { flow.State("ended"); return; }
            if (warm == null && ClientGone(client)) { RelayLog("播放器断开，结束"); return; }
            if (upstream == null && offline)
            {
                if (!relayWaitAfterOffline)
                {
                    flow.State("ended");
                    relayTerminalOffline = true;
                    PublishRelayState(platform, room, RelayOfflineEnded);
                    return;
                }
                // 主播下播：**不要**断掉播放器连接——挂在这里等重开，播放器那边由状态文件显示「已下播」
                flow.State("waiting");
                if (publishedState != "OFFLINE")
                {
                    publishedState = "OFFLINE";
                    ownership.Publish(connection, true, delegate
                    {
                        PublishRelayState(platform, room, "OFFLINE");
                        if (forwardedMedia)
                            PublishRelayDiag(platform, room, "OFFLINE", timeline, reconnects, droppedTags,
                                totalBytes, false, connection);
                    });
                    RelayLog("主播已下播，挂起等待重新开播（播放器已提示）");
                }
                while (upstream == null && offline)
                {
                    if (ClientGone(client)) { RelayLog("播放器断开，结束"); return; }
                    if (!WaitRelayRetry(client, Math.Max(200, RelayRetrySeconds * 1000))) return;
                    upstream = ResolveRelayForPlayer(client, resolveUpstream, out offline);
                    if (relayTerminalOffline || ClientGone(client)) return;
                }
                consecutiveOutage.Restart();
                if (upstream == null) continue;
                RelayLog("主播重新开播，继续接流");
            }
            else if (upstream == null)
            {
                string resolverState = ReadActiveRelayState(platform, room);
                if (resolverState.StartsWith("REPLAY-UNAVAILABLE|", StringComparison.Ordinal))
                {
                    flow.State("waiting");
                    publishedState = "REPLAY-UNAVAILABLE";
                    ownership.Publish(connection, true, delegate { PublishRelayState(platform, room, resolverState); });
                    string reason = resolverState.Substring("REPLAY-UNAVAILABLE|".Length);
                    int remaining;
                    lock (relayResolveGate)
                        remaining = RelayReplayRemainingMs(platform + ":" + room + ":" + RelayQuality);
                    RelayLog(ReplayUnavailableMessage(reason) + "，" + (remaining + 999) / 1000 + " 秒后再试");
                    if (!WaitRelayRetry(client, Math.Max(200, remaining))) return;
                    if (relayWaitAfterOffline) consecutiveOutage.Restart();
                    continue;
                }
                if (platform == "douyin" && resolverState == "VERIFICATION")
                {
                    // Leave a bounded opportunity to finish a human challenge.
                    // Probe failures between challenges must not reset the cap.
                    long now = PlaybackMs();
                    if (verificationStarted < 0) verificationStarted = now;
                    if (!RelayVerificationAllowed(verificationStarted, now)) break;
                    consecutiveOutage.Restart();
                    flow.State("waiting");
                    publishedState = "VERIFICATION";
                    ownership.Publish(connection, true, delegate { PublishRelayState(platform, room, "VERIFICATION"); });
                    if (!WaitRelayRetry(client, 10000)) return;
                    continue;
                }
                flow.State(resolverState.StartsWith("VERIFICATION", StringComparison.Ordinal) ? "waiting" : "retrying");
                if (publishedState != "RECONNECTING")
                {
                    publishedState = "RECONNECTING";
                    ownership.Publish(connection, true,
                        delegate { PublishRelayState(platform, room, "RECONNECTING"); });
                }
                RelayLog("上游地址解析失败，稍后重试");
                reconnects++;
                budget.FailedAttempt();
                // 解析失败多半是平台限流/风控：固定 2 秒重试只会把限制拖长。逐次放缓（2/4/8/16 秒），
                // 解析成功立刻复位；抖音侧另有自己的冷却，这里再兜一层。
                resolveFailures = Math.Min(resolveFailures + 1, 4);
                if (!WaitRelayRetry(client, Math.Min(16000, 2000 << (resolveFailures - 1)))) return;
                continue;
            }
            resolveFailures = 0;
            // 「ONLINE」只表示**真的在转发**（下面拿到上游数据后才发布）：
            // 解析成功、连上但一个字节都取不到（2026-10-16 虎牙下播后的 403/挂起）不算在线，
            // 否则状态文件会一直骗播放器和界面说「正常」。
            bool advancedThisAttempt = false;
            bool attemptConfirmed = false;
            RelayMediaProgress segmentProgress = new RelayMediaProgress();
            var deadline = warm != null ? warm.Deadline : new RelayMediaDeadline(delegate { return ClientGone(client); });
            bool handedBack = false;
            try
            {
                using (HttpWebResponse response = warm == null ? OpenRelayUpstreamWithDeadline(upstream, platform, deadline) : null)
                {
                    Stream input = warm != null ? warm.Open(client) : response.GetResponseStream();
                    if (warm != null && !pot && RelayFollow && (platform == "bili" || platform == "douyu"))
                        input = StartNearLive(input);
                    RelayLog((warm != null ? "预连接 " : firstUpstream ? "上游 " : "重连 ") + "主机=" + RelayHostForLog(upstream));
                    byte[] firstTagHeader = null;
                    if (!firstUpstream)
                    {
                        if (!TrySkipFlvPreambleWithFlags(input, out firstTagHeader, out trackFlags))
                            throw new InvalidDataException("重连后的 FLV 头不完整或无效");
                    }
                    else
                    {
                        byte[] flvHeader = ReadRelayFlvHeader(input);
                        if (flvHeader == null)
                            throw new InvalidDataException("上游没有有效的 FLV 文件头");
                        // 播放器可能在等首包时就断开（实测 PotPlayer 约 1 秒没数据就重连）：
                        // 这里和下面转发 tag 一样按「播放器断开」处理，直接结束这条连接，
                        // 别掉进 catch 被当成上游异常，白解析一次地址再重连。
                        if (warm != null) warm.Remember(flvHeader);
                        try { deadline.Send(output, flvHeader, false); }
                        catch (Exception)
                        {
                            if (warm != null && pot) handedBack = ownership.Startup.ReturnProbe(warm);
                            RelayLog("播放器断开，结束");
                            return;
                        }
                        totalBytes += flvHeader.Length;
                        trackFlags = flvHeader[4];
                    }
                    deadline.Expect(mediaTracks.Begin(trackFlags));
                    firstUpstream = false;
                    timeline.BeginReconnect();
                    while (true)
                    {
                        // 整个 FLV tag 收齐并校验 PreviousTagSize 后才发给播放器。
                        // 若 CDN 在 tag 中间断开，残片留在本进程，不会污染下一条上游流。
                        byte[] tag = ReadCompleteFlvTag(input, firstTagHeader);
                        firstTagHeader = null;
                        if (tag == null) break;
                        if (warm != null) warm.Remember(tag);
                        if (warm != null && warm.Probing && ClientGone(client))
                        {
                            handedBack = ownership.Startup.ReturnProbe(warm);
                            return;
                        }
                        long correctionsBefore = timeline.Corrections;
                        long epochTailsBefore = timeline.EpochTailEpisodes;
                        if (!timeline.Accept(tag))
                        {
                            if (timeline.Exhausted) { exhausted = true; break; }
                            if (timeline.EpochTailEpisodes != epochTailsBefore)
                                RelayLog("时间线代际[" + RelayHostForLog(upstream) + "] 丢弃旧代际尾包（累计已丢 "
                                    + timeline.DiscardedEpochTail + " 个，代际次数 " + timeline.EpochTailEpisodes + "）");
                            droppedTags++;
                            continue;
                        }
                        if (timeline.Corrections != correctionsBefore)
                            RelayLog("时间线修正[" + RelayHostForLog(upstream) + "] 原因=" + timeline.LastReason
                                + " 原始跳变=" + timeline.LastJumpMs + "ms 累计修正=" + timeline.Corrections
                                + " 跨代际跳变=" + timeline.Jumps);
                        int advancedTrack = mediaTracks.Observe(tag);
                        try { deadline.Send(output, tag, advancedTrack == 1); }
                        catch (Exception)
                        {
                            if (warm != null && pot) handedBack = ownership.Startup.ReturnProbe(warm);
                            RelayLog("播放器断开，结束");
                            return;
                        }
                        totalBytes += tag.Length;
                        if (!videoSent && advancedTrack == 1)
                        {
                            videoSent = true;
                            RelayLog("request_to_video_ms=" + startup.ElapsedMilliseconds);
                        }
                        if (advancedTrack == 1 && !pot) edge.Record(tag, connection, reconnects, timeline.Corrections, ownership);
                        if (advancedTrack >= 0)
                        {
                            bool allTracksActive = deadline.Advance(advancedTrack);
                            advancedThisAttempt = forwardedMedia = true;
                            mediaProgress.Restart();
                            if (allTracksActive)
                            {
                                verificationStarted = -1;
                                consecutiveOutage.Restart();
                            }
                            segmentProgress.Observe(tag);
                            if (segmentProgress.Stable && allTracksActive)
                            {
                                budget.Recover();
                                if (!attemptConfirmed) { ownership.Confirm(connection); attemptConfirmed = true; }
                            }
                            bool changed = publishedState != "ONLINE";
                            publishedState = "ONLINE";
                            if (changed || ownership.NeedsPublication(connection)) ownership.Publish(connection, changed, delegate
                            {
                                PublishRelayState(platform, room, "ONLINE");
                                PublishRelayDiag(platform, room, "ONLINE", timeline, reconnects, droppedTags,
                                    totalBytes, segmentProgress.Stable, connection);
                            });
                        }
                        if ((DateTime.UtcNow - lastReport).TotalSeconds >= 30)
                        {
                            RelayLog("已转发 " + (totalBytes / 1024 / 1024) + " MB（最近 30 秒 "
                                + ((totalBytes - reportBytes) / 1024) + " KB）"
                                + "｜丢弃重连重叠 " + droppedTags + " 个 tag");
                            lastReport = DateTime.UtcNow;
                            reportBytes = totalBytes;
                            if (forwardedMedia)
                                ownership.Publish(connection, true, delegate
                                {
                                    PublishRelayDiag(platform, room, publishedState == null ? "UNKNOWN" : publishedState,
                                        timeline, reconnects, droppedTags, totalBytes, segmentProgress.Stable, connection);
                                });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                RelayLog("上游异常: " + ex.GetType().Name + " HResult=0x" + ex.HResult.ToString("x")
                    + " 主机=" + RelayHostForLog(upstream));
            }
            finally
            {
                if (warm == null) deadline.Dispose();
                else if (!handedBack) warm.Dispose();
            }
            if (exhausted)
            {
                // 4 位时间戳能表示的上限到了：继续重连也只会反复超界，明确结束让用户重开会话。
                finalState = "RECONNECTING";
                RelayLog("时间线已超出 FLV 可表示范围，中转结束（需要重新打开会话）");
                break;
            }
            // 连着几次一个字节都没取到 → 直链多半已经作废（CDN 掐流、签名过期），
            // 清掉 20 秒复用窗口，下一轮强制重新解析。
            // （2026-10-16 之前只会拿着同一条地址一直重连：日志里「准备重连 #N（已转发 0 MB）」）
            if (!advancedThisAttempt || deadline.MediaStalled) stalled++; else stalled = 0;
            if (stalled >= RelayStalledAttemptsBeforeRefresh)
            {
                stalled = 0;
                RelayLog("连续 " + RelayStalledAttemptsBeforeRefresh + " 次没取到数据，强制重新解析上游地址");
                DiscardRelayAddress(platform, upstream);
            }
            // 播放器已经走了就别再解析上游地址：解析一次就是一次整页抓取
            // （实测死循环时 25 秒能抓 30 多次抖音房间页），只等新连接进来。
            if (ClientGone(client)) { RelayLog("播放器断开，结束"); return; }
            flow.State("retrying");
            if (publishedState != "RECONNECTING"
                && (publishedState != "ONLINE" || deadline.MediaStalled || mediaProgress.ElapsedMilliseconds >= 1500))
            {
                publishedState = "RECONNECTING";
                ownership.Publish(connection, true, delegate
                {
                    PublishRelayState(platform, room, "RECONNECTING");
                    if (forwardedMedia)
                        PublishRelayDiag(platform, room, "RECONNECTING", timeline, reconnects, droppedTags,
                            totalBytes, segmentProgress.Stable, connection);
                });
            }
            reconnects++;
            if (attemptConfirmed && !deadline.MediaStalled) budget.Recover(); else budget.FailedAttempt();
            RelayLog("准备重连 #" + reconnects + "（已转发 " + (totalBytes / 1024 / 1024) + " MB）");
            if (!WaitRelayRetry(client, segmentProgress.Stable && !deadline.MediaStalled ? 150 : 1000)) return;
        }
        // 以前这里无条件写空串（= 一切正常）。但能走到这一行，要么重连次数打满、要么重开等待超时，
        // 都是「中转要结束了」——写空串等于骗播放器说一切正常：画面停住却没有任何提示。
        // 正常收尾（播放器断开）走的是上面的 return，不会到这里。
        flow.State("ended");
        if (finalState != null) ownership.Publish(connection, true, delegate
        {
            PublishRelayState(platform, room, finalState);
            if (forwardedMedia)
                PublishRelayDiag(platform, room, finalState, timeline, reconnects, droppedTags, totalBytes, false, connection);
        });
        if (budget.Exhausted)
            RelayLog("连续 " + RelayProgressBudget.Limit + " 次没有有效媒体进展，中转结束");
        RelayLog("中转结束，共转发 " + (totalBytes / 1024 / 1024) + " MB");
    }

    private static void RejectRelayRequest(Stream output, string status)
    {
        try
        {
            byte[] deny = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            output.Write(deny, 0, deny.Length);
        }
        catch (IOException) { } // 对端已断开。
    }

    private static bool TryReadRelayRequest(NetworkStream stream, out string firstLine)
    {
        firstLine = "";
        const int limit = 8192;
        byte[] bytes = new byte[limit];
        int count = 0;
        int originalTimeout = stream.ReadTimeout;
        Stopwatch timer = Stopwatch.StartNew();
        try
        {
            while (count < limit && timer.ElapsedMilliseconds < 5000)
            {
                int remainingMs = (int)(5000 - timer.ElapsedMilliseconds);
                stream.ReadTimeout = Math.Max(1, originalTimeout > 0 ? Math.Min(originalTimeout, remainingMs) : remainingMs);
                int read = stream.Read(bytes, count, Math.Min(512, limit - count));
                if (read == 0) return false;
                int end = count + read;
                for (int at = count; at < end; at++)
                {
                    if (bytes[at] != '\n') continue;
                    bool finished = (at >= 3 && bytes[at - 1] == '\r' && bytes[at - 2] == '\n' && bytes[at - 3] == '\r')
                        || (at >= 1 && bytes[at - 1] == '\n');
                    if (!finished) continue;
                    string text = Encoding.ASCII.GetString(bytes, 0, at + 1);
                    int lineEnd = text.IndexOf('\n');
                    firstLine = text.Substring(0, lineEnd).TrimEnd('\r');
                    return firstLine.Length > 0;
                }
                count = end;
            }
            return false;
        }
        catch (IOException) { return false; }
        finally { try { stream.ReadTimeout = originalTimeout; } catch (ObjectDisposedException) { } }
    }

    /// <summary>产品路径的上游地址出口：回环/私网/本地域名一律不接受（返回 null）。
    /// 与 OpenRelayUpstream 的逐跳校验共用 IsSafeRemoteHttpUrl 这一份判据。</summary>
    internal static string GuardRelayUpstream(string url)
    {
        if (url == null) return null;
        return IsSafeRemoteHttpUrl(url) ? url : null;
    }

    /// <summary>逐跳校验 CDN 重定向，防止公开 URL 用 302 把中转引向本机/私网。</summary>
    private static HttpWebResponse OpenRelayUpstream(string url, string platform)
    {
        return OpenRelayUpstreamWithDeadline(url, platform, null);
    }

    private static void DiscardRelayAddress(string platform, string upstream)
    {
        lock (relayResolveGate)
        {
            // 旧连接迟到的错误不能抹掉新连接刚刷新的直链。
            if (RelayUrlCachedUrl != null && RelayUrlCachedUrl != upstream) return;
            RelayUrlCachedUrl = null;
            Uri failed;
            if (platform == "bili" && Uri.TryCreate(upstream, UriKind.Absolute, out failed))
                RelayBiliRouteFailures[failed.Host] = PlaybackMs() + 30000;
        }
    }

    private static HttpWebResponse OpenRelayUpstreamWithDeadline(string url, string platform, RelayMediaDeadline deadline)
    {
        try { return OpenRelayResponse(url, platform, deadline); }
        catch (WebException error)
        {
            // 预连接也可能在播放器认领前失败。明确拒绝的直链不必再试两次，
            // 429 和临时服务故障仍遵循原有重试节流。
            using (var response = error.Response as HttpWebResponse)
            {
                if (response != null && (response.StatusCode == HttpStatusCode.Unauthorized
                    || response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.NotFound
                    || response.StatusCode == HttpStatusCode.Gone))
                    DiscardRelayAddress(platform, url);
            }
            throw;
        }
    }

    private static HttpWebResponse OpenRelayResponse(string url, string platform, RelayMediaDeadline deadline)
    {
        string current = url;
        for (int redirect = 0; redirect <= 5; redirect++)
        {
            // 初始地址已经在各平台解析器里校验；离线中转测试会故意给回环地址。
            // 重定向是新的远端输入，必须逐跳复核，不能 302 回本机/私网。
            if (redirect > 0 && !IsSafeRemoteHttpUrl(current))
            {
                // 拒绝也留脱敏原因：只记主机名，不记完整签名 URL/查询参数。
                RelayLog("上游重定向被拒绝[" + RelayHostForLog(current) + "] 原因=目标不是安全公网地址");
                throw new InvalidDataException("上游返回了不安全的地址，已拒绝连接");
            }
            // 连接目标钉在已校验的公网地址上，Host 头/SNI/证书名校验仍是原域名（TOCTOU 封口）。
            // 初始地址（redirect==0）已由产品出口 GuardRelayUpstream 校验；离线中转测试用注入的
            // RelayResolver 直接给本地服务器地址，所以这里信任字面地址。
            HttpWebResponse response = OpenRemoteResponse(current, 15000, null, null,
                delegate(HttpWebRequest request)
                {
                    if (deadline != null) deadline.Headers(request);
                    request.Proxy = null;   // 上游 CDN 使用直连路径，避免系统代理改变取流连接
                    // 把「实际连到哪个地址、Host 用谁」留在中转日志里：钉扎生效时这里能看到
                    // IP 字面量 + 原域名，出问题时不用猜（离线测试这里会是注入的本地地址）。
                    RelayLog("上游连接目标=" + request.Address.Host
                        + (request.Host == null ? "（未钉扎）" : " Host=" + request.Host));
                    if (platform == "huya")
                    {
                        request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:154.0) Gecko/20100101 Firefox/154.0";
                        request.Referer = "https://www.huya.com/";
                        request.Headers["Origin"] = "https://www.huya.com";
                    }
                    else if (platform == "bili")
                    {
                        request.UserAgent = "Mozilla/5.0";
                        request.Referer = "https://live.bilibili.com/";
                    }
                    else if (platform == "douyin")
                    {
                        request.UserAgent = DouyinUserAgent;
                        request.Referer = DouyinReferer;
                    }
                    else request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
                },
                redirect == 0);
            int status = (int)response.StatusCode;
            if (status < 300 || status >= 400) return response;
            string location = response.Headers["Location"];
            response.Close();
            Uri next;
            if (location == null || !Uri.TryCreate(new Uri(current), location, out next))
            {
                RelayLog("上游重定向被拒绝[" + RelayHostForLog(current) + "] 原因=无效重定向地址");
                throw new InvalidDataException("上游返回了无效重定向");
            }
            current = next.AbsoluteUri;
        }
        RelayLog("上游重定向被拒绝[" + RelayHostForLog(current) + "] 原因=重定向次数过多");
        throw new InvalidDataException("上游重定向次数过多");
    }

    /// 日志里的上游标识：只留主机名，去掉查询参数/路径/令牌，避免签名直链进日志。
    internal static string RelayHostForLog(string url)
    {
        if (string.IsNullOrEmpty(url)) return "(无上游地址)";
        Uri uri;
        if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || string.IsNullOrEmpty(uri.Host))
            return "(无法解析的主机)";
        return uri.Host;
    }

    // 给启动器/工作台只读展示的中继计数。不写 URL、Cookie 或请求头。
    private static string RelayDiagPath(string platform, string room)
    {
        return Path.Combine(RuntimeDir, platform + "-" + room + ".relaydiag");
    }

    private static void PublishRelayDiag(string platform, string room, string state, RelayTimeline timeline,
        int reconnects, int droppedTags, long bytes, bool stable, long connection = 0)
    {
        try
        {
            if (RuntimeDir == null) return;
            StringBuilder text = new StringBuilder();
            text.Append("version=1\n");
            text.Append("connection=").Append(connection.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("state=").Append(state == null ? "UNKNOWN" : state).Append('\n');
            text.Append("updated=").Append(DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)).Append('\n');
            text.Append("reconnects=").Append(reconnects.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("jumps=").Append(timeline == null ? "0" : timeline.Jumps.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("corrections=").Append(timeline == null ? "0" : timeline.Corrections.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("discarded_epoch_tail=").Append(timeline == null ? "0" : timeline.DiscardedEpochTail.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("dropped_tags=").Append(droppedTags.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("bytes=").Append(bytes.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("stable=").Append(stable ? "1" : "0").Append('\n');
            string path = RelaySessionId == null ? RelayDiagPath(platform, room)
                : Path.Combine(RuntimeDir, "session-" + RelaySessionId + ".relaydiag");
            AtomicWriteAllText(path, text.ToString());
        }
        catch (Exception ex) { Diagnostics.Report("中继诊断写入", ex); }
    }

}
