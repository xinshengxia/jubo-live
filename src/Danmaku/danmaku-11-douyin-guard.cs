// --------------------------------------------------------------------------------------------
// 2026-09-25：单文件约束解除后本文件**独立参与编译**，所以自带 using。
// （在此之前这些模块是被生成器拼进 live-hub-v2.cs 的，靠宿主文件的 using 才编得过。）
// --------------------------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Web.Script.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
// --------------------------------------------------------------------------------------------
// 抖音人机验证（风控）处理
//
// 背景：抖音的风控会给「不像浏览器」的请求返回一个 6 KB 的**验证码中间页**
// （`sec_sdk_build/*/captcha/index.js`），里面**没有房间数据**，所以取房间号会失败。
// 这个拦截是 **IP + 时间窗** 级别的，改请求头、换 UA、加 sec-ch-ua 都无效（都实测过）。
//
// 为什么不能内嵌验证码：
//   WinForms 自带的 WebBrowser 是 **IE11 内核**，实测能加载这个页面、标题也对，
//   但**永远停在加载动画上** —— 字节的验证码 SDK 是给现代浏览器写的，IE 跑不动。
//
// 所以走这条路（**零依赖**，只用 Windows 自带的 Edge + 它自己的调试协议）：
//   ① 用**独立 user-data-dir** 起一个 Edge 窗口，打开房间页；
//   ② 你在窗口里正常过验证码（滑块/点选，跟平时上网一样）；
//   ③ 程序通过 CDP（`http://127.0.0.1:<port>/json/list` + WebSocket）把 cookie 读出来；
//   ④ 存到 runtime\douyin-cookies.txt，之后的取页面请求带上它，风控就过了。
//
// 为什么不直接读 Chrome/Edge 的 cookie 数据库：那是 SQLite + DPAPI + AES-GCM，
// .NET Framework 4.8 连 `AesGcm` 都没有，得手写 GHASH —— 为了这点事不值得。
// 走 CDP 让浏览器自己把 cookie 交出来，代码量少一个数量级。
// --------------------------------------------------------------------------------------------

internal static class DouyinGuard
{
    /// 验证过的 cookie 存这儿；下次取页面直接带上
    internal static string CookiesPath()
    {
        return Path.Combine(LiveHub.RuntimeDir, "douyin-cookies.txt");
    }

    internal static string LoadCookies()
    {
        return PlatformLogin.LoadCookies("douyin");
    }

    /// 最近一次保存后的 ACL 结论（如实回传，别把「没保护上」说成「已收紧」）
    internal static LiveHub.AclOutcome LastAcl = LiveHub.AclOutcome.Failed;
    internal static string LastAclNote = "";

    /// 存 cookie：**原子写 + ACL 收紧**，并返回是否真的写成功。
    /// 抖音这份尤其敏感 —— 里面有 `sessionid`，是完整的账号登录态。
    internal static bool SaveCookies(string cookies)
    {
        return SaveCookies(cookies, null);
    }

    /// <summary>带 CDP 原始 JSON 的版本：额外落一份结构化旁文件（domain/path/secure/httpOnly/expires），
    /// 并且**只保留 douyin.com 域**的 cookie —— 浏览器上下文里混着的无关域不许进凭据文件。</summary>
    internal static bool SaveCookies(string cookies, string cdpJson)
    {
        lock (PlatformLogin.CredentialGate)
        {
            bool saved = PlatformLogin.Save(PlatformLogin.Get("douyin"), cookies, cdpJson);
            LastAcl = PlatformLogin.LastAcl;
            LastAclNote = PlatformLogin.LastAclNote;
            return saved;
        }
    }

    /// 这页是不是风控的验证码中间页（它的特征很明确：标题「验证码中间页」+ captcha sdk）
    internal static bool IsCaptchaPage(string html)
    {
        if (string.IsNullOrEmpty(html)) return false;
        return html.Contains("验证码中间页")
            || html.Contains("sec_sdk_build")
            || (html.Length < 20000 && html.Contains("captcha"));
    }

    /// 是不是**真的登录了**。
    /// 关键区分：只过滑块（不登录）拿到的 cookie **大约一天就失效** —— 风控从头再来一遍。
    /// 登录态有 `sessionid`，profile 会把它持久化，之后可以**静默自动续**，用户再也不用管。
    internal static bool IsLoggedIn(string cookies)
    {
        return HasCookie(cookies, "sessionid") || HasCookie(cookies, "sessionid_ss");
    }

    private static bool HasCookie(string cookies, string name)
    {
        if (string.IsNullOrEmpty(cookies)) return false;
        foreach (string item in cookies.Split(';'))
        {
            int equals = item.IndexOf('=');
            if (equals > 0 && string.Equals(item.Substring(0, equals).Trim(), name, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(item.Substring(equals + 1))) return true;
        }
        return false;
    }

    /// **静默重取**：用常驻的 Edge profile 在屏幕外开一次房间页，把 cookie 收回来。
    /// 登录过的话通常连验证码都不出现 —— 全程无需人工，这是「彻底修好」的关键一环。
    /// 返回 true = 拿到了能用的 cookie。
    internal static bool TryRefreshSilently(string room, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        // ⚠️ 「冷却 + 只允许一次在跑」必须是**原子的 check-then-set**。
        //    原来只有一句无锁的 60 秒冷却判断：多个线程会同时通过 → 同时拉起多个 Edge，
        //    而它们共用同一个 --user-data-dir（第二个实例通常根本起不来），还会把风控惹毛。
        //    2026-09-30 开播标记改成并行查询后，这条路真的会被并发走到（会话轮询那条路本来就会）。
        lock (SilentGate)
        {
            if (_silentRunning) return false;                       // 已经有一次在跑，别叠
            if ((DateTime.UtcNow - _lastSilentAttempt).TotalSeconds < 60) return false;   // 冷却，别把风控惹毛
            _lastSilentAttempt = DateTime.UtcNow;
            _silentRunning = true;
        }
        try
        {
            using (var lease = TryOpenVerificationLease())
                return lease != null && RefreshSilentlyCore(room, cancel);
        }
        finally { lock (SilentGate) { _silentRunning = false; } }
    }

    /// <summary>真正干活那段（屏幕外起 Edge + CDP 收 cookie）。single-flight 与冷却由调用方负责。</summary>
    private static bool RefreshSilentlyCore(string room, CancellationToken cancel)
    {
        var initial = LoginHealth.ReadLocal("douyin");
        if (initial.State == "unreadable" || initial.State == "metadata") return false;
        cancel.ThrowIfCancellationRequested();
        string edge = FindEdge();
        if (edge == null) return false;
        int port = FreePort();
        string profileDir = Path.Combine(LiveHub.RuntimeDir, "douyin-verify-profile");
        Process browser = null;
        try
        {
            Directory.CreateDirectory(profileDir);
            if (!PlatformLogin.RestrictProfile(profileDir)) throw new IOException("验证 profile 权限保护失败");
            var start = new ProcessStartInfo(edge,
                "--user-data-dir=\"" + profileDir + "\""
                + " --remote-debugging-port=" + port
                + " --remote-debugging-address=127.0.0.1"
                + " --no-first-run --no-default-browser-check"
                + " --window-position=-32000,-32000 --window-size=520,700"    // 屏幕外，不打扰用户
                + " --app=\"https://live.douyin.com/" + room + "\"");
            start.UseShellExecute = false;
            cancel.ThrowIfCancellationRequested();
            browser = Process.Start(start);
            if (browser == null) return false;

            DateTime deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline)
            {
                if (cancel.WaitHandle.WaitOne(800)) cancel.ThrowIfCancellationRequested();
                string title = ReadTitleViaCdp(port, null);
                cancel.ThrowIfCancellationRequested();
                string cookieJson = ReadCookiesViaCdpJson(port, "https://live.douyin.com/");
                cancel.ThrowIfCancellationRequested();
                string cookies = ExtractCookieHeader(cookieJson);
                if (Passed(title, cookies))
                {
                    if (!PersistSilentCookies(initial, title, cookieJson, cancel)) return false;
                    DanmakuHost.Log("抖音：静默重取 cookie 成功（登录态=" + IsLoggedIn(cookies) + "）");
                    return true;
                }
            }
            return false;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DanmakuHost.Log("抖音：静默重取出错 " + ex.Message);
            return false;
        }
        finally
        {
            try { if (browser != null && !browser.HasExited) browser.Kill(); } catch (Exception) { }
            if (browser != null) browser.Dispose();
        }
    }

    // The automatic verification profile and the explicit login window can
    // hold different accounts. Recheck the stored revision under the same
    // lock order as Save and Logout, after the browser work has finished.
    internal static bool PersistSilentCookies(LoginHealth.Evidence initial, string title, string cookieJson,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var captured = CredentialCookies.FilterByPlatform(CredentialCookies.ParseCdp(cookieJson), "douyin");
        string header = CredentialCookies.HeaderForUri(captured, new Uri("https://live.douyin.com/"));
        if (!Passed(title, header)) return false;
        bool saved = false;
        lock (PlatformLogin.CredentialGate)
        {
            PlatformCredentialStorage.WithLock(delegate
            {
                cancel.ThrowIfCancellationRequested();
                var current = LoginHealth.ReadLocal("douyin");
                if (current.State == "unreadable" || current.State == "metadata"
                    || current.State != initial.State || current.Stamp != initial.Stamp) return;
                if (current.State == "saved")
                {
                    string identity = LoginCapture.SessionStamp("douyin", current.Records);
                    if (identity == null || identity != LoginCapture.SessionStamp("douyin", captured)) return;
                }
                cancel.ThrowIfCancellationRequested();
                saved = SaveCookies(header, cookieJson);
            });
        }
        return saved;
    }

    private static DateTime _lastSilentAttempt = DateTime.MinValue;

    /// <summary>静默重取的 single-flight：同一时刻只允许一个线程真正去拉起 Edge。</summary>
    private static readonly object SilentGate = new object();
    private static bool _silentRunning;

    /// 验证过没过，**不能只看 cookie** —— 实测没过验证时 `ttwid` / `s_v_web_id` 就已经有了，
    /// 只看它们会在验证码还挂着的时候就误判成功。
    /// 可靠信号是**页面标题**：风控页标题固定是「验证码中间页」，过了就变成房间标题。
    internal static bool Passed(string title, string cookies)
    {
        if (string.IsNullOrEmpty(cookies)) return false;
        // **必须**有 ttwid —— 它是真正的设备 cookie，风控认它。
        // 踩过：只拿到 `__ac_referer=__ac_blank` 也算「有 cookie」，于是误判成功，
        // 存下一份完全没用的 cookie，下次照样被拦。
        if (!HasCookie(cookies, "ttwid")) return false;
        if (!string.IsNullOrEmpty(title) && title.Contains("验证码中间页")) return false;
        // Saved credentials can already be present on about:blank. Wait for the page.
        return !string.IsNullOrWhiteSpace(title);
    }

    // null means the launch or the login snapshot was superseded. Only an
    // active verification that failed to save should show a storage warning.
    internal static bool? PersistVerifiedCookies(LoginHealth.Evidence initial, string title, string cookies,
        string cookieJson, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested) return null;
        if (!Passed(title, cookies)) return false;
        bool? saved = null;
        lock (PlatformLogin.CredentialGate)
        {
            if (cancel.IsCancellationRequested) return null;
            PlatformCredentialStorage.WithLock(delegate
            {
                if (cancel.IsCancellationRequested) return;
                var current = LoginHealth.ReadLocal("douyin");
                if (current.State != initial.State || current.Stamp != initial.Stamp) return;
                // A device-only verification cannot replace an account, even
                // if the original file cannot be decrypted.
                if ((current.State == "saved" || current.State == "unreadable") && !IsLoggedIn(cookies))
                {
                    saved = false;
                    return;
                }
                if (!cancel.IsCancellationRequested) saved = SaveCookies(cookies, cookieJson);
            });
        }
        return saved;
    }

    // Both the user window and a background attempt use the same browser
    // profile. A per-data-root lease also covers a separate relay process.
    private static FileStream TryOpenVerificationLease()
    {
        try
        {
            if (string.IsNullOrEmpty(LiveHub.RuntimeDir)) return null;
            Directory.CreateDirectory(LiveHub.RuntimeDir);
            return new FileStream(Path.Combine(LiveHub.RuntimeDir, "douyin-verification.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// 启动 Edge 让用户过验证码，成功后把 cookie 取回来。
    /// 返回 true = 拿到了可用 cookie。
    internal static bool Verify(IWin32Window owner, string room, CancellationToken cancel = default(CancellationToken))
    {
        if (cancel.IsCancellationRequested) return false;
        using (var lease = TryOpenVerificationLease())
            return lease != null && VerifyOwned(owner, room, cancel);
    }

    private static bool VerifyOwned(IWin32Window owner, string room, CancellationToken cancel)
    {
        var initial = LoginHealth.ReadLocal("douyin");
        string edge = FindEdge();
        if (cancel.IsCancellationRequested) return false;
        if (edge == null)
        {
            MessageBox.Show(owner,
                "没找到 Microsoft Edge，无法打开验证窗口。\r\n"
                + "请手动在浏览器里打开一次 https://live.douyin.com/" + room + " 并完成验证，然后再试。",
                "抖音验证", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        int port = FreePort();
        string profileDir = Path.Combine(LiveHub.RuntimeDir, "douyin-verify-profile");
        try
        {
            Directory.CreateDirectory(profileDir);
            if (!PlatformLogin.RestrictProfile(profileDir)) throw new IOException("验证 profile 权限保护失败");
        }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) return false;
            MessageBox.Show(owner, "建不了验证用的临时目录：" + ex.Message, "抖音验证",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        string url = "https://live.douyin.com/" + room;
        Process browser = null;
        Form prompt = null;
        try
        {
            var start = new ProcessStartInfo(edge,
                "--user-data-dir=\"" + profileDir + "\""
                + " --remote-debugging-port=" + port
                + " --remote-debugging-address=127.0.0.1"
                + " --no-first-run --no-default-browser-check --disable-features=Translate"
                + " --disable-extensions --disable-sync --disable-component-extensions-with-background-pages"
                + " --window-size=560,760 --app=\"" + url + "\"");
            start.UseShellExecute = false;
            if (cancel.IsCancellationRequested) return false;
            browser = Process.Start(start);
            if (browser == null) throw new Exception("Edge 没能启动");
            if (cancel.IsCancellationRequested) return false;

            // Keep the official browser available while the user confirms the challenge.
            prompt = BuildPromptForm(room);
            prompt.Show(owner);

            DateTime deadline = DateTime.UtcNow.AddMinutes(10);
            Func<bool> stopped = delegate
            {
                Application.DoEvents();
                return cancel.IsCancellationRequested || prompt.IsDisposed || browser.HasExited || DateTime.UtcNow >= deadline;
            };
            string cookies = null;
            string cookieJson = null;
            while (!stopped())
            {
                if (cancel.WaitHandle.WaitOne(700) || stopped()) return false;
                string title = ReadTitleViaCdp(port, url);
                if (stopped()) return false;
                cookieJson = ReadCookiesViaCdpJson(port, url);
                cookies = ExtractCookieHeader(cookieJson);
                if (Passed(title, cookies)) break;
            }

            if (stopped()) return false;
            string verifiedTitle = ReadTitleViaCdp(port, url);
            if (stopped()) return false;
            if (Passed(verifiedTitle, cookies))
            {
                bool? saved = PersistVerifiedCookies(initial, verifiedTitle, cookies, cookieJson, cancel);
                if (!saved.HasValue || stopped()) return false;
                if (!saved.Value)
                {
                    MessageBox.Show(owner, "验证已通过，但 cookie 保存失败。请检查目录权限后重试。",
                        "抖音验证", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return false;
                }
                bool loggedIn = IsLoggedIn(cookies);
                DanmakuHost.Log("抖音：验证完成（已登录=" + loggedIn + "）");
                return true;
            }
            DanmakuHost.Log("抖音：验证窗口没等到有效 cookie");
            return false;
        }
        catch (Exception ex)
        {
            DanmakuHost.Log("抖音：验证流程出错 " + ex.Message);
            return false;
        }
        finally
        {
            if (prompt != null && !prompt.IsDisposed) { try { prompt.Close(); } catch (Exception) { } }
            // 只关我们自己起的那个 Edge 实例（用户平时开的 Edge 不受影响）
            try { if (browser != null && !browser.HasExited) browser.Kill(); } catch (Exception) { }
            if (browser != null) browser.Dispose();
        }
    }

    private sealed class VerificationProgress : Form
    {
        protected override bool ShowWithoutActivation { get { return true; } }
    }

    private static Form BuildPromptForm(string room)
    {
        var form = new VerificationProgress
        {
            Text = "抖音人机验证",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(410, 150)
        };
        var text = new Label { Text = "请在抖音官网窗口完成房间 " + room + " 的验证。\r\n"
            + "验证成功后会自动保存并返回播放。需要登录时，请按平台提示在手机上确认。" };
        text.SetBounds(18, 16, 374, 85);
        form.Controls.Add(text);
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel };
        cancel.SetBounds(304, 105, 88, 28);
        cancel.Click += delegate { form.Close(); };
        form.Controls.Add(cancel);
        form.CancelButton = cancel;
        return form;
    }

    internal static string FindEdge()
    {
        string[] candidates = new string[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"Microsoft\Edge\Application\msedge.exe")
        };
        for (int i = 0; i < candidates.Length; i++)
            if (File.Exists(candidates[i])) return candidates[i];
        return null;
    }

    internal static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// 用 CDP 把 cookie 读出来。
    /// ⚠️ 必须走 CDP，不能在页面里 `document.cookie` —— `ttwid` / `__ac_signature` 都是 HttpOnly。
    private static string ReadCookiesViaCdp(int port, string pageUrl)
    {
        return ExtractCookieHeader(ReadCookiesViaCdpJson(port, pageUrl));
    }

    /// 同上，但返回**原始 JSON** —— 结构化旁文件要靠它拿到 domain/path/secure/httpOnly/expires。
    internal static string ReadCookiesViaCdpJson(int port, string pageUrl)
    {
        try
        {
            return CdpCall(port, pageUrl,
                "{\"id\":1,\"method\":\"Network.getCookies\",\"params\":{\"urls\":[\"" + pageUrl + "\"]}}");
        }
        catch (Exception) { return null; }
    }

    /// 找那个抖音页面 target 的调试 WebSocket 地址
    /// 找页面 target 的调试 WebSocket。
    /// ⚠️ 独立 profile 也可能包含与目标平台无关的**扩展欢迎页 / 广告页**，
    /// 所以「随便挑一个非 edge:// 的页面」是错的 —— 会对着无关页面读标题和 cookie。
    /// 现在：给了 domainHint 就优先匹配它的页面；扩展页/欢迎页一律跳过。
    private static string FindPageSocket(int port, string domainHint)
    {
        string listJson = ReadLocalTargets(port);
        if (string.IsNullOrEmpty(listJson)) return null;
        var targets = new JavaScriptSerializer().Deserialize<List<Dictionary<string, object>>>(
            listJson.Replace("\r", "").Replace("\n", ""));
        if (targets == null) return null;
        string fallback = null;
        foreach (Dictionary<string, object> target in targets)
        {
            object type, url, ws;
            if (!target.TryGetValue("type", out type) || Convert.ToString(type) != "page") continue;
            if (!target.TryGetValue("webSocketDebuggerUrl", out ws)) continue;
            Uri socketUri;
            if (!Uri.TryCreate(Convert.ToString(ws), UriKind.Absolute, out socketUri)
                || socketUri.Scheme != "ws" || socketUri.Host != "127.0.0.1" || socketUri.Port != port
                || socketUri.UserInfo.Length > 0 || socketUri.Query.Length > 0 || socketUri.Fragment.Length > 0
                || !socketUri.AbsolutePath.StartsWith("/devtools/page/", StringComparison.Ordinal)) continue;
            target.TryGetValue("url", out url);
            string pageUrl = Convert.ToString(url);
            if (pageUrl == null) continue;
            if (pageUrl.StartsWith("edge://", StringComparison.OrdinalIgnoreCase)) continue;
            if (pageUrl.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)) continue;
            if (pageUrl.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) continue;
            if (domainHint != null && string.Equals(HostOf(pageUrl), domainHint, StringComparison.OrdinalIgnoreCase))
                return Convert.ToString(ws);
            if (fallback == null) fallback = Convert.ToString(ws);
        }
        return domainHint == null ? fallback : null;
    }

    // 本程序启动的 Edge CDP 是本机接口，不经过公网 HTTP 出口。
    // 固定回环地址/路径，无代理、Cookie 或重定向；端口由登录流程分配。
    private static string ReadLocalTargets(int port)
    {
        if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException("port");
        HttpWebRequest request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/json/list");
        request.Proxy = null;
        request.AllowAutoRedirect = false;
        request.Timeout = request.ReadWriteTimeout = 4000;
        using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
        {
            if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("本机 CDP 列表响应无效");
            using (Stream stream = response.GetResponseStream())
            using (MemoryStream memory = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int read;
                const int limit = 1024 * 1024;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (read > limit - memory.Length) throw new InvalidDataException("本机 CDP 列表超过 1 MiB");
                    memory.Write(buffer, 0, read);
                }
                return Encoding.UTF8.GetString(memory.ToArray());
            }
        }
    }

    private static string HostOf(string url)
    {
        try { return new Uri(url).Host; } catch (Exception) { return null; }
    }

    /// 发一条 CDP 命令，返回原始 JSON 响应
    internal static string CdpCall(int port, string pageUrl, string request)
    {
        try
        {
            string wsUrl = FindPageSocket(port, pageUrl == null ? null : HostOf(pageUrl));
            return wsUrl == null ? null : CdpCallOn(wsUrl, request);
        }
        catch (Exception ex)
        {
            // Edge 启动尚未监听时返回空，让原登录轮询继续；不能一次连接失败就退出。
            Diagnostics.Report("本机 CDP 列表读取", ex);
            return null;
        }
    }

    private static string CdpCallOn(string wsUrl, string request)
    {
        try
        {
            using (ClientWebSocket socket = new ClientWebSocket())
            using (CancellationTokenSource cts = new CancellationTokenSource(4000))
            using (MemoryStream collected = new MemoryStream())
            {
                socket.Options.Proxy = null;
                socket.ConnectAsync(new Uri(wsUrl), cts.Token).Wait();
                byte[] payload = Encoding.UTF8.GetBytes(request);
                socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, cts.Token).Wait();
                byte[] buffer = new byte[64 * 1024];
                while (true)
                {
                    WebSocketReceiveResult result = socket.ReceiveAsync(
                        new ArraySegment<byte>(buffer), cts.Token).Result;
                    if (result.MessageType == WebSocketMessageType.Close) return null;
                    if (result.Count > 8 * 1024 * 1024 - collected.Length) throw new InvalidDataException("本机 CDP 响应超过 8 MiB");
                    collected.Write(buffer, 0, result.Count);
                    if (result.EndOfMessage) break;
                }
                return Encoding.UTF8.GetString(collected.ToArray());
            }
        }
        catch (Exception) { return null; }
    }

    /// 用 CDP 读页面标题 —— 判断验证过没过的可靠信号
    private static string ReadTitleViaCdp(int port, string pageUrl)
    {
        try
        {
            string response = CdpCall(port, pageUrl,
                "{\"id\":2,\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":\"document.title\",\"returnByValue\":true}}");
            if (response == null) return null;
            int at = response.IndexOf("\"value\"", StringComparison.Ordinal);
            if (at < 0) return null;
            int start = response.IndexOf('"', at + 7);
            if (start < 0) return null;
            int end = start + 1;
            while (end < response.Length && response[end] != '"')
            {
                if (response[end] == '\\') end++;
                end++;
            }
            return response.Substring(start + 1, end - start - 1);
        }
        catch (Exception) { return null; }
    }

    /// 取这个浏览器上下文里的**全部** cookie（扫码登录用 —— 登录态可能挂在别的域名下，
    /// 按 url 过滤会漏）。取不到页面 target 时返回 null。
    internal static string CdpCallCookies(int port)
    {
        return ExtractCookieHeader(CdpCallCookiesJson(port));
    }

    /// 同上，但返回**原始 JSON**（调用方要落结构化旁文件）。
    internal static string CdpCallCookiesJson(int port)
    {
        return CdpCall(port, null, "{\"id\":1,\"method\":\"Storage.getCookies\"}");
    }

    /// ExtractCookieHeader 的对外入口：登录流程要**同一份 JSON**既取裸头、又落结构化旁文件。
    internal static string ExtractCookieHeaderPublic(string json)
    {
        return ExtractCookieHeader(json);
    }

    /// 从 CDP 的 JSON 响应里拼出 `k=v; k=v` 形式的 Cookie 头
    private static string ExtractCookieHeader(string json)
    {
        return ExtractPlatformCookieHeader(json, "douyin");
    }

    internal static string ExtractPlatformCookieHeader(string json, string platformId)
    {
        List<CookieRecord> records = CredentialCookies.FilterByPlatform(CredentialCookies.ParseCdp(json), platformId);
        string header = CredentialCookies.RawHeader(records);
        return header.Length == 0 ? null : header;
    }
}
