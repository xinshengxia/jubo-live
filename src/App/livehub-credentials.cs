// --------------------------------------------------------------------------------------------
// 凭据：B站扫码登录 + cookie 落盘 + ACL 收紧（partial 的另一半）。
//
// 2026-09-27 从 live-hub-v2.cs 搬出来（评估报告 §7：启动器是个大单体，按职责拆）。
// 这一块单独成文件的理由：它是**唯一**处理账号凭据的地方 ——
//   · 扫码登录（B站 走公开的 H5 接口，二维码用 zxing 渲染）；
//   · cookie 写成 yt-dlp/mpv 能读的 Netscape 格式 + 结构化旁文件；
//   · ACL 收紧与「收不了紧也必须如实说」的三态结果；
//   · zxing.dll 的哈希校验（它在拿着登录 Cookie 的进程里执行代码，必须防替换）。
// --------------------------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class LiveHub
{
    // ---------------- B站扫码登录（便携包里换机器后重新拿 Cookie） ----------------
    //
    // 流程照 B站 官方 H5 扫码接口：预热拿 buvid → generate 取二维码 → 轮询 poll，
    // 登录成功后 Cookie 有两个来源：响应头的 Set-Cookie（CookieContainer 收着）和 poll 返回的
    // data.url 里的 query（B站经常走这条），两个都取，最后写成 yt-dlp 能读的 Netscape 格式。
    private static bool StartBiliQrLogin(IWin32Window owner)
    {
        if (!File.Exists(QrLibrary))
        {
            MessageBox.Show("缺少二维码组件（zxing.dll）：\n" + QrLibrary, "B站扫码登录", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        CookieContainer jar = null;
        string qrKey = null;

        Form dialog = new DpiForm();
        dialog.Text = "B站扫码登录";
        dialog.ClientSize = new Size(DpiLayout.S(400), DpiLayout.S(500));
        dialog.StartPosition = FormStartPosition.CenterParent;
        dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
        dialog.MaximizeBox = false;
        dialog.MinimizeBox = false;
        DpiLayout.SetDesignFont(dialog, new Font("Microsoft YaHei", 9F));
        // 同样要跟着 DPI 缩放（下面二维码/文字/按钮都是 96 DPI 的像素值）
        dialog.AutoScaleDimensions = new SizeF(96F, 96F);
        dialog.AutoScaleMode = AutoScaleMode.None;
        PictureBox picture = new PictureBox();
        picture.SetBounds(20, 16, 360, 360);
        picture.SizeMode = PictureBoxSizeMode.Zoom;
        dialog.Controls.Add(picture);
        Label tip = new ModernLabel();
        tip.SetBounds(20, 386, 360, 44);
        tip.Text = "正在申请二维码…";
        dialog.Controls.Add(tip);
        Label hint = new ModernLabel();
        hint.SetBounds(20, 430, 360, 20);
        hint.ForeColor = ModernTheme.TextSecondary;
        hint.Text = "登录信息只写入本机的 " + Path.GetFileName(Cookie);
        dialog.Controls.Add(hint);
        Button refresh = new ModernButton();
        refresh.Text = "刷新二维码";
        refresh.Enabled = false;
        refresh.SetBounds(88, 456, 108, 30);
        dialog.Controls.Add(refresh);
        Button close = new ModernButton();
        close.Text = "关闭";
        close.SetBounds(204, 456, 108, 30);
        close.Click += delegate { dialog.Close(); };
        dialog.Controls.Add(close);
        dialog.CancelButton = close;

        bool saved = false;
        var lifetime = new CancellationTokenSource();
        CancellationToken token = lifetime.Token;
        int failures = 0;
        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        timer.Interval = 1500;
        bool finished = false;
        Action clearQr = delegate
        {
            qrKey = null;
            Image image = picture.Image;
            picture.Image = null;
            if (image != null) image.Dispose();
        };
        Func<Task> loadQr = async delegate
        {
            if (finished || dialog.IsDisposed) return;
            timer.Stop();
            refresh.Enabled = false;
            clearQr();
            failures = 0;
            jar = new CookieContainer();
            tip.ForeColor = ModernTheme.TextSecondary;
            tip.Text = "正在申请二维码…";
            var challenge = await RequestBiliQrAsync(jar, (address, current, origin) =>
                HttpGetWithJar(address, current, origin, token), token);
            if (finished || dialog.IsDisposed) return;
            refresh.Enabled = true;
            if (challenge == null)
            {
                tip.Text = "二维码申请失败，请检查网络后点「刷新二维码」。";
                return;
            }
            try { picture.Image = RenderQr(challenge.Item2); }
            catch (Exception)
            {
                tip.Text = "二维码显示失败，请检查二维码组件后重试。";
                return;
            }
            qrKey = challenge.Item1;
            tip.Text = "用手机 B站 App 扫码，然后在手机上确认";
            timer.Start();
        };
        refresh.Click += async delegate { await loadQr(); };
        timer.Tick += async delegate
        {
            if (finished || dialog.IsDisposed) return;
            timer.Stop();
            if (qrKey == null) return;
            refresh.Enabled = false;
            string redirect = null;
            int code = await Task.Run(delegate { return PollQrCode(jar, qrKey, out redirect, token); });
            if (finished || dialog.IsDisposed) return;
            failures = code < 0 ? failures + 1 : 0;
            if (code == 0)
            {
                clearQr();
                string file = SaveCookieFile(jar, redirect);
                saved = file != null;
                refresh.Enabled = !saved;
                tip.ForeColor = saved ? ModernTheme.Success : ModernTheme.Danger;
                // 收紧失败（U 盘 / 共享盘）时必须说出来 —— 静默按「已保护」呈现是误导。
                tip.Text = saved
                    ? "扫码已确认，登录信息已保存。"
                        + (CookieAcl == AclOutcome.Applied ? "" : "\r\n⚠ " + DescribeAcl(CookieAcl, CookieAclNote))
                    : "扫码已确认，保存未完成。请点「刷新二维码」重试。";
                if (ShouldCloseBiliQr(file, CookieAcl)) dialog.Close();
                return;
            }
            else if (code == 86038)
            {
                await loadQr();
                return;
            }
            else if (code == 86090) tip.Text = "已扫码，请在手机上点确认";
            else if (code == 86101) tip.Text = "等待扫码…（用手机 B站 App 扫上面的二维码）";
            else if (code < 0 && failures < 3) tip.Text = "暂时无法确认扫码状态，正在重试…";
            else
            {
                clearQr();
                tip.Text = "无法确认扫码状态。请检查网络后点「刷新二维码」。";
                refresh.Enabled = true;
                return;
            }
            refresh.Enabled = true;
            timer.Start();
        };
        dialog.Shown += async delegate { await loadQr(); };
        dialog.FormClosed += delegate
        {
            finished = true;
            timer.Dispose();
            lifetime.Cancel();
            lifetime.Dispose();
            clearQr();
        };
        // 同启动器：DPI 缩放的唯一入口，必须在所有控件建完之后
        DpiLayout.ScaleTree(dialog);
        using (dialog) dialog.ShowDialog(owner);
        return saved;
    }

    internal static bool ShowBiliLogin(IWin32Window owner) { return StartBiliQrLogin(owner); }

    private static Task<Tuple<string, string>> RequestBiliQrAsync(CookieContainer jar,
        Func<string, CookieContainer, string, string> fetch, CancellationToken token)
    {
        return Task.Run(delegate
        {
            string key, url;
            return !token.IsCancellationRequested && RequestQrCode(jar, out key, out url, fetch)
                && !token.IsCancellationRequested ? Tuple.Create(key, url) : null;
        });
    }

    private static bool RequestQrCode(CookieContainer jar, out string qrKey, out string qrUrl,
        Func<string, CookieContainer, string, string> fetch = null)
    {
        qrKey = null;
        qrUrl = null;
        try
        {
            if (fetch == null) fetch = (address, current, origin) => HttpGetWithJar(address, current, origin, CancellationToken.None);
            fetch("https://www.bilibili.com/", jar, null);
            string json = fetch("https://passport.bilibili.com/x/passport-login/web/qrcode/generate", jar, "https://www.bilibili.com/");
            var data = BiliQrData(json);
            if (data == null) return false;
            object key, url;
            if (!data.TryGetValue("url", out url) || !data.TryGetValue("qrcode_key", out key)
                || !ValidBiliQr(url as string, key as string)) return false;
            qrUrl = (string)url;
            qrKey = (string)key;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool ValidBiliQr(string address, string key)
    {
        Uri uri;
        if (string.IsNullOrEmpty(key) || key.Length > 256 || string.IsNullOrEmpty(address) || address.Length > 4096
            || address.IndexOfAny(new[] { '\r', '\n', '\t', '\0' }) >= 0
            || !Uri.TryCreate(address, UriKind.Absolute, out uri) || uri.Scheme != "https"
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || !(uri.Host == "passport.bilibili.com" && uri.AbsolutePath == "/h5-app/passport/login/scan"
                || uri.Host == "account.bilibili.com" && uri.AbsolutePath == "/h5/account-h5/auth/scan-web")) return false;
        foreach (char ch in key)
            if (!(ch >= '0' && ch <= '9' || ch >= 'a' && ch <= 'z' || ch >= 'A' && ch <= 'Z' || ch == '-' || ch == '_')) return false;
        bool matched = false;
        if (uri.Query.Length < 2) return false;
        foreach (string pair in uri.Query.Substring(1).Split('&'))
        {
            string[] parts = pair.Split(new[] { '=' }, 2);
            if (Uri.UnescapeDataString(parts[0]) != "qrcode_key") continue;
            if (matched || parts.Length != 2 || Uri.UnescapeDataString(parts[1]) != key) return false;
            matched = true;
        }
        return matched;
    }

    private static Dictionary<string, object> BiliQrData(string json)
    {
        var root = new JuboJson { MaxJsonLength = 256 * 1024 }.Deserialize<Dictionary<string, object>>(json);
        object code, data;
        return root != null && root.TryGetValue("code", out code) && Convert.ToString(code) == "0"
            && root.TryGetValue("data", out data) ? data as Dictionary<string, object> : null;
    }

    private static int BiliQrStatus(string json, out string redirect)
    {
        redirect = null;
        var data = BiliQrData(json);
        object value;
        int code;
        if (data == null || !data.TryGetValue("code", out value)
            || !int.TryParse(Convert.ToString(value), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out code)) return -1;
        if (code == 0) redirect = Field(data, "url");
        return code;
    }

    // 返回 data.code（0=成功，86101 未扫码，86090 已扫码待确认，86038 已过期）
    private static int PollQrCode(CookieContainer jar, string qrKey, out string redirect, CancellationToken token)
    {
        redirect = null;
        try
        {
            string json = HttpGetWithJar(
                "https://passport.bilibili.com/x/passport-login/web/qrcode/poll?qrcode_key=" + Uri.EscapeDataString(qrKey) + "&source=main-fe-header",
                jar, "https://www.bilibili.com/", token);
            token.ThrowIfCancellationRequested();
            return BiliQrStatus(json, out redirect);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static string HttpGetWithJar(string url, CookieContainer jar, string referer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
        request.CookieContainer = jar;
        request.Timeout = 8000;
        request.ReadWriteTimeout = 8000;
        request.Proxy = null;
        request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";
        if (referer != null) request.Referer = referer;
        request.AllowAutoRedirect = false;
        using (token.Register(request.Abort))
        using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
        {
            // The warm-up needs only the response cookies, never the homepage body.
            if (referer == null) return "";
            if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > 256 * 1024) throw new InvalidDataException();
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                char[] buffer = new char[4096];
                var text = new StringBuilder();
                int count;
                while ((count = reader.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (text.Length + count > 256 * 1024) throw new InvalidDataException();
                    text.Append(buffer, 0, count);
                }
                return text.ToString();
            }
        }
    }

    // Keep the optional QR dependency out of the launcher until its bytes have been verified.
    private static Image RenderQr(string text)
    {
        Assembly assembly = LoadQrLibrary();
        Type writerType = assembly.GetType("ZXing.BarcodeWriterPixelData", true);
        object writer = Activator.CreateInstance(writerType);
        writerType.GetProperty("Format").SetValue(writer, Enum.Parse(assembly.GetType("ZXing.BarcodeFormat", true), "QR_CODE"));
        Type optionsType = assembly.GetType("ZXing.QrCode.QrCodeEncodingOptions", true);
        object options = Activator.CreateInstance(optionsType);
        const int side = 360;
        optionsType.GetProperty("Width").SetValue(options, side);
        optionsType.GetProperty("Height").SetValue(options, side);
        optionsType.GetProperty("Margin").SetValue(options, 2);
        optionsType.GetProperty("CharacterSet").SetValue(options, "UTF-8");
        writerType.GetProperty("Options").SetValue(writer, options);

        // The modern ZXing.Net core returns BGRA pixels instead of a System.Drawing bitmap.
        object data = writerType.GetMethod("Write", new[] { typeof(string) }).Invoke(writer, new object[] { text });
        Type type = data.GetType();
        var pixels = (byte[])type.GetProperty("Pixels").GetValue(data);
        if ((int)type.GetProperty("Width").GetValue(data) != side ||
            (int)type.GetProperty("Height").GetValue(data) != side || pixels?.Length != side * side * 4)
            throw new InvalidDataException("二维码组件返回的图像尺寸无效。");

        var image = new Bitmap(side, side, PixelFormat.Format32bppArgb);
        try
        {
            var bits = image.LockBits(new Rectangle(0, 0, side, side), ImageLockMode.WriteOnly, image.PixelFormat);
            try
            {
                for (int y = 0; y < side; ++y)
                    Marshal.Copy(pixels, y * side * 4, bits.Scan0 + y * bits.Stride, side * 4);
            }
            finally { image.UnlockBits(bits); }
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    // 把登录后的 Cookie 写成 Netscape 格式（yt-dlp 直接能读）。
    // 第 4 列（secure）保留 Cookie 自身的标记：标了 Secure 的凭据不应该允许经明文 HTTP 发送；
    // 只有 poll 跳转 URL 带来、没有元数据的那些才按 TRUE 兜底。
    // 最近一次保存凭据时的 ACL 结论与原因（登录对话框据此显示「保护上了没有」）。
    internal static AclOutcome CookieAcl = AclOutcome.Failed;
    internal static string CookieAclNote = "";

    private static bool ShouldCloseBiliQr(string savedFile, AclOutcome acl)
    {
        return !string.IsNullOrEmpty(savedFile) && acl == AclOutcome.Applied;
    }

    private static bool UsableBiliCookieValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(value.Trim('"'))) return false;
        foreach (char ch in value)
            if (char.IsControl(ch) || ch == ';' || ch == '\u2028' || ch == '\u2029') return false;
        return true;
    }

    private static string SaveCookieFile(CookieContainer jar, string redirectUrl)
    {
        try
        {
            var values = new Dictionary<string, string>();
            var secureFlags = new Dictionary<string, bool>();
            foreach (Cookie cookie in jar.GetCookies(new Uri("https://www.bilibili.com/")))
                if (cookie.Name != null && UsableBiliCookieValue(cookie.Value))
                {
                    values[cookie.Name] = cookie.Value;
                    secureFlags[cookie.Name] = cookie.Secure;
                }
            foreach (Cookie cookie in jar.GetCookies(new Uri("https://passport.bilibili.com/")))
                if (cookie.Name != null && UsableBiliCookieValue(cookie.Value))
                {
                    values[cookie.Name] = cookie.Value;
                    secureFlags[cookie.Name] = cookie.Secure;
                }
            // poll 返回的 data.url 里也带着 Cookie（B站常见做法）
            Uri redirectUri;
            if (redirectUrl != null
                && redirectUrl.IndexOfAny(new[] { '\r', '\n', '\t', '\0' }) < 0
                && Uri.TryCreate(redirectUrl, UriKind.Absolute, out redirectUri)
                && redirectUri.Scheme == Uri.UriSchemeHttps && redirectUri.IsDefaultPort && redirectUri.UserInfo.Length == 0
                && (redirectUri.Host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
                    || redirectUri.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase)))
            {
                // Use the query only. A fragment is not part of the callback parameters.
                if (redirectUri.Query.Length > 1)
                {
                    foreach (string pair in redirectUri.Query.Substring(1).Split('&'))
                    {
                        int eq = pair.IndexOf('=');
                        if (eq <= 0) continue;
                        string name = Uri.UnescapeDataString(pair.Substring(0, eq));
                        string value = Uri.UnescapeDataString(pair.Substring(eq + 1));
                        if (name.Length > 0 && UsableBiliCookieValue(value) && !values.ContainsKey(name))
                        {
                            values[name] = value;
                            if (!secureFlags.ContainsKey(name)) secureFlags[name] = true;
                        }
                    }
                }
            }
            if (!values.ContainsKey("SESSDATA")) return null;   // 没有 SESSDATA 就等于没登录

            var lines = new List<string>();
            lines.Add("# Netscape HTTP Cookie File");
            lines.Add("# 由「聚播」扫码登录生成；只保存在本机，供 yt-dlp 拉 B站 原画用");
            long expires = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds + 30L * 24 * 3600;
            string[] keep = { "SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "sid", "buvid3", "buvid4", "b_nut", "LIVE_BUVID" };
            foreach (string name in keep)
            {
                string value;
                if (!values.TryGetValue(name, out value)) continue;
                bool secure;
                if (!secureFlags.TryGetValue(name, out secure)) secure = true;
                lines.Add(".bilibili.com\tTRUE\t/\t" + (secure ? "TRUE" : "FALSE")
                    + "\t" + expires + "\t" + name + "\t" + value);
            }
            string primary = string.Join(Environment.NewLine, lines.ToArray()) + Environment.NewLine;

            // 同步结构化旁文件，原生播放和弹幕按主文件的作用域读取。
            var records = new List<CookieRecord>();
            foreach (string name in keep)
            {
                string value;
                if (!values.TryGetValue(name, out value)) continue;
                bool secure;
                if (!secureFlags.TryGetValue(name, out secure)) secure = true;
                var record = new CookieRecord();
                record.Name = name;
                record.Value = value;
                record.Domain = ".bilibili.com";
                record.Path = "/";
                record.Secure = secure;
                record.HttpOnly = true;
                record.ExpiresUtc = expires;
                records.Add(record);
            }
            string path = Cookie;
            PlatformCredentialStorage.UpdateLoginPair(path, delegate
            {
                string note;
                var access = PlatformCredentialStorage.WriteText(path, primary, out note);
                if (CredentialCookies.Save(path, records) == null ||
                    PlatformCredentialStorage.ReadText(path) != primary ||
                    LoginCapture.Fingerprint(records) != LoginCapture.Fingerprint(CredentialCookies.Load(path)))
                    throw new IOException("登录资料未能完整保存。");
                CookieAcl = access;
                CookieAclNote = note;
            });
            PlatformHealth.Record("bili", "login", "saved-unverified");
            return Cookie;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Windows 文件权限适用于兼容格式、DPAPI 密文以及交给外部解析器的短期文件。
    /// <summary>ACL 收紧的结果。**必须如实回传**（评估报告 §3）。</summary>
    internal enum AclOutcome { Applied, NotSupported, Failed }

    /// <summary>测试注入点：返回非 null 表示「这个位置不支持 ACL」。</summary>
    /// <remarks>真机没有 FAT/exFAT U 盘时没法端到端验这条路径，所以留一个显式的注入缝，
    /// 让「不支持时必须如实告知」这件事可以被自动化测试钉死，而不是靠人拿 U 盘试。</remarks>
#pragma warning disable 649   // 只由测试通过反射赋值；产品代码只读它
    internal static Func<string, string> AclFailureInjectorForTest;
#pragma warning restore 649

    internal static AclOutcome RestrictToCurrentUser(string path)
    {
        string note;
        return RestrictToCurrentUser(path, out note);
    }

    /// <summary>
    /// 原子写入凭据，并在敏感内容进入临时文件之前先收紧其 ACL。
    /// 普通 AtomicWriteAllText 是先写再改权限，会在共享目录或宽松父目录下留下一个短暂可读窗口。
    /// </summary>
    internal static AclOutcome AtomicWritePrivateText(string path, string content, out string note)
    {
        note = "";
        string degradeNote = null;
        string directory = Path.GetDirectoryName(path);
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, "." + Path.GetFileName(path) + "."
            + Guid.NewGuid().ToString("N") + ".credential.tmp");
        try
        {
            using (FileStream create = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            string tempNote;
            AclOutcome beforeWrite = RestrictToCurrentUser(temp, out tempNote);
            if (beforeWrite == AclOutcome.Failed)
                throw new UnauthorizedAccessException("凭据临时文件权限保护失败：" + tempNote);
            using (FileStream file = new FileStream(temp, FileMode.Truncate, FileAccess.Write, FileShare.None))
            using (StreamWriter writer = new StreamWriter(file, new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                file.Flush(true);
            }
            // Replace 会保留已有目标的 ACL；必须在替换前保护旧目标。
            if (File.Exists(path))
            {
                string existingNote;
                AclOutcome existing = RestrictToCurrentUser(path, out existingNote);
                if (existing == AclOutcome.Failed || (beforeWrite == AclOutcome.Applied && existing != AclOutcome.Applied))
                    throw new UnauthorizedAccessException("现有凭据权限保护失败：" + existingNote);
            }
            try
            {
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (Exception moveFailure)
            {
                // FAT/exFAT、部分网络盘不支持 Replace（Move 覆盖同理）。老版本在这里会让
                // 「保存登录状态」整个失败 —— 宁可退化成就地重写也不能让用户登录一次丢一次；
                // 就地重写也必须先保护目标，再复核并如实报告原子性降级。
                if (!File.Exists(path))
                    using (FileStream create = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                string protectionNote;
                AclOutcome protection = RestrictToCurrentUser(path, out protectionNote);
                if (protection == AclOutcome.Failed || (beforeWrite == AclOutcome.Applied && protection != AclOutcome.Applied))
                    throw new UnauthorizedAccessException("凭据目标权限保护失败：" + protectionNote, moveFailure);
                File.WriteAllText(path, content, new UTF8Encoding(false));
                degradeNote = "原子替换不可用（" + moveFailure.GetType().Name + "），已就地重写：" + moveFailure.Message;
            }
            string finalNote;
            AclOutcome final = RestrictToCurrentUser(path, out finalNote);
            if (final == AclOutcome.Failed)
                throw new UnauthorizedAccessException("凭据权限复核失败：" + finalNote);
            if (beforeWrite != AclOutcome.Applied && final == AclOutcome.Applied)
                note = "最终文件已保护；临时文件预保护未生效：" + tempNote;
            else note = finalNote.Length > 0 ? finalNote : tempNote;
            if (degradeNote != null) note = note.Length > 0 ? degradeNote + "；" + note : degradeNote;
            return final;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
        }
    }

    /// <summary>断开 ACL 继承、只留当前用户与 SYSTEM。</summary>
    ///
    /// 原来这个方法**吞掉所有异常且返回 void** —— 在 FAT/exFAT U 盘、部分共享目录上
    /// cookie 照样「保存成功」，界面却继续声称「仅当前用户可读」。文案强于实际保证，
    /// 比直接失败更糟。现在返回三态结果 + 一句人能看懂的原因。
    internal static AclOutcome RestrictToCurrentUser(string path, out string note)
    {
        note = "";
        if (string.IsNullOrEmpty(path)) { note = "路径为空"; return AclOutcome.Failed; }
        try
        {
            if (!File.Exists(path)) { note = "文件不存在"; return AclOutcome.Failed; }

            // 测试注入：模拟「这个位置根本不支持 Windows ACL」
            Func<string, string> injector = AclFailureInjectorForTest;
            if (injector != null)
            {
                string injected = injector(path);
                if (injected != null) { note = injected; return AclOutcome.NotSupported; }
            }

            string volumeNote;
            if (!VolumeSupportsAcl(path, out volumeNote)) { note = volumeNote; return AclOutcome.NotSupported; }

            WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (identity == null || identity.User == null) { note = "拿不到当前用户标识"; return AclOutcome.Failed; }
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);   // 断开继承，且不把继承来的规则复制过来
            security.AddAccessRule(new FileSystemAccessRule(identity.User,
                FileSystemRights.FullControl, AccessControlType.Allow));
            try
            {
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                security.AddAccessRule(new FileSystemAccessRule(system,
                    FileSystemRights.FullControl, AccessControlType.Allow));
            }
            catch (Exception) { }
            new FileInfo(path).SetAccessControl(security);

            // ⚠️ 写完必须**回读验证**。有些位置会「接受调用但不生效」（第三方文件系统驱动、
            //    某些共享盘），那是最坏的一种失败：界面说收紧了，实际谁都能读。
            FileSecurity check = new FileInfo(path).GetAccessControl();
            if (!check.AreAccessRulesProtected)
            {
                note = "设置权限后 ACL 仍未断开继承（该位置可能不接受权限设置）";
                return AclOutcome.Failed;
            }
            return AclOutcome.Applied;
        }
        catch (PlatformNotSupportedException ex) { note = "该文件系统不支持 Windows ACL：" + ex.Message; return AclOutcome.NotSupported; }
        catch (NotSupportedException ex) { note = "该文件系统不支持 Windows ACL：" + ex.Message; return AclOutcome.NotSupported; }
        catch (Exception ex) { note = ex.GetType().Name + "：" + ex.Message; return AclOutcome.Failed; }
    }

    /// <summary>这个位置的文件系统支不支持 Windows ACL（FAT/exFAT/网络盘都不支持）。</summary>
    private static bool VolumeSupportsAcl(string path, out string note)
    {
        note = "";
        try
        {
            if (path.StartsWith("\\\\", StringComparison.Ordinal))
            {
                note = "网络路径（UNC 共享）不保证支持 Windows ACL";
                return false;
            }
            string root = Path.GetPathRoot(Path.GetFullPath(path));
            string format = new DriveInfo(root).DriveFormat;
            if (!string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(format, "ReFS", StringComparison.OrdinalIgnoreCase))
            {
                note = "卷格式 " + format + " 不支持 Windows ACL";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            note = "判断文件系统失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>给界面用的一句话（凭据保存之后到底保没保护上）。</summary>
    internal static string DescribeAcl(AclOutcome outcome, string note)
    {
        if (outcome == AclOutcome.Applied) return "已收紧为仅当前用户可读";
        if (outcome == AclOutcome.NotSupported)
            return "凭据已保存，但该位置不支持权限保护（" + note + "）—— 同机其它账户可能读到";
        return "凭据已保存，但权限收紧失败（" + note + "）";
    }

    // ZXing.Net 0.16.9, lib/net7.0/zxing.dll. Trust only the digest built into the launcher.
    private const int QrLibraryLength = 505856;
    private const string QrLibrarySha256 = "8D216CD64130B0B4548C718095AB495FE37F494E1F189E50D6FD731CB3C349E9";
    private static readonly object QrAssemblyLock = new object();
    private static Assembly verifiedQrAssembly;

    private static byte[] VerifyQrLibrary()
    {
        using var file = File.OpenRead(QrLibrary);
        if (file.Length == QrLibraryLength)
        {
            var bytes = new byte[QrLibraryLength];
            file.ReadExactly(bytes);
            if (Convert.ToHexString(SHA256.HashData(bytes)) == QrLibrarySha256) return bytes;
        }
        throw new InvalidOperationException("二维码组件校验失败，请从聚播的正式安装包恢复 zxing.dll。");
    }

    private static Assembly LoadQrLibrary()
    {
        // Check the selected file on every attempt, but load the verified bytes only once.
        // Reopening a path here would allow the verified file to be replaced in between.
        byte[] bytes = VerifyQrLibrary();
        lock (QrAssemblyLock) return verifiedQrAssembly ??= Assembly.Load(bytes);
    }
}
