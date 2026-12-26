using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class HardeningTests
{
    private static void RegisterLoginBrowserCases()
    {
        TestRunner.Add("扫码登录", "斗鱼明确授权跳转、完整SSO与作用域保存", TestDouyuLoginRedirect);
        TestRunner.Add("扫码登录", "慢检测时界面可点击、关闭后不保存、旧账号响应隔离", TestLoginBrowserInteraction);
        TestRunner.Add("扫码登录", "单窗口布局、多倍率、禁止跨平台跳转", TestLoginBrowserLayout);
        TestRunner.Add("扫码登录", "网页统计变化不丢失验证，成功自动关闭，失败保留窗口", TestLoginAutomaticClose);
        TestRunner.Add("扫码登录", "各平台登录身份与读取范围变化隔离", TestLoginIdentityScope);
        TestRunner.Add("扫码登录", "双文件保存失败恢复原登录并可重试", TestLoginPairRollback);
    }
    private static void TestDouyuLoginRedirect()
    {
        Type health = DanmakuType("LoginHealth");
        string redirect = "https://www.douyu.com/api/passport/login?callback=livehubLoginCheck&client_id=&code=synthetic-code&uid=123";
        Check((bool)ReviewCall(health, "DouyuAuthRedirect", redirect), "官方实测空client_id的明确授权成功跳转可识别");
        foreach (string invalid in new[] {
            redirect.Replace("www.douyu.com", "www.douyu.com.evil.example"), redirect.Replace("https:", "http:"),
            redirect.Replace("/api/passport/login", "/member/login"), redirect.Replace("code=synthetic-code", "code="),
            redirect.Replace("uid=123", "uid=0"), redirect.Replace("client_id=", "client_id=999"),
            redirect.Replace("livehubLoginCheck", "otherCallback"), redirect + "&uid=456" })
            Check(!(bool)ReviewCall(health, "DouyuAuthRedirect", invalid), "其他跳转/缺少授权证据/重复字段不能当作成功");
        string dir = ReviewDirectory(); FieldInfo runtime = hub.GetField("RuntimeDir", ReviewStatic);
        object oldRuntime = runtime.GetValue(null); FieldInfo transport = health.GetField("Transport", ReviewStatic); object old = transport.GetValue(null);
        try
        {
            runtime.SetValue(null, dir);
            object records = NewRecordList(NewRecord("acf_auth", "synthetic-business", "www.douyu.com", "/", true, true, 0),
                NewRecord("LTP0", "synthetic-sso", "passport.douyu.com", "/", true, true, 0));
            transport.SetValue(null, LookupMakeDelegate(transport.FieldType, delegate {
                object reply = HealthReply(health, 302, ""); LookupSet(reply, "Location", redirect); return reply; }));
            object result = ReviewCall(health, "CheckRecords", "douyu", records);
            Check(LoginState(result) == "valid", "完整流程明确识别SSO成功，不把302一律判为受限");
            object platform = ReviewCall(DanmakuType("PlatformLogin"), "Get", "douyu");
            Check((bool)ReviewCall(DanmakuType("LoginCapture"), "Save", platform, records, result), "统一保存流程成功写入完整会话");
            string passport = (string)ReviewCall(DanmakuType("PlatformLogin"), "CookieHeaderForUri", new Uri("https://passport.douyu.com/"));
            string business = (string)ReviewCall(DanmakuType("PlatformLogin"), "CookieHeaderForUri", new Uri("https://www.douyu.com/"));
            Check(passport == "LTP0=synthetic-sso" && business == "acf_auth=synthetic-business", "SSO和网页业务凭据均保留且各自只发原域");
            Check(LoginState(ReviewCall(health, "Get", "douyu")) == "valid", "扫码确认结果立即关联新保存凭据，状态无需等待或旧缓存");
            transport.SetValue(null, LookupMakeDelegate(transport.FieldType, delegate { return HealthReply(health, 200, "{\"error\":16,\"data\":{}}"); }));
            object partial = NewRecordList(NewRecord("acf_auth", "synthetic-business", "www.douyu.com", "/", true, true, 0));
            Check(LoginState(ReviewCall(health, "CheckRecords", "douyu", partial)) == "unknown", "只有业务Cookie而缺少SSO时不误判网页账号失效");
            Check(LoginState(ReviewCall(health, "CheckRecords", "douyu", records)) == "invalid", "完整会话被官方明确拒绝仍正确报告失效");
        }
        finally { transport.SetValue(null, old); runtime.SetValue(null, oldRuntime); Directory.Delete(dir, true); }
    }
    private static object CookieTask(object records)
    {
        foreach (MethodInfo method in typeof(Task).GetMethods(BindingFlags.Public | BindingFlags.Static))
            if (method.Name == "FromResult" && method.IsGenericMethodDefinition)
                return method.MakeGenericMethod(records.GetType()).Invoke(null, new[] { records });
        throw new Exception("Task.FromResult缺失");
    }
    private static object NewLoginWindow()
    {
        Type type = DanmakuType("PlatformLoginBrowser").GetNestedType("BrowserWindow", BindingFlags.NonPublic);
        object platform = ReviewCall(DanmakuType("PlatformLogin"), "Get", "douyu");
        return Activator.CreateInstance(type, ReviewInstance, null, new object[] { platform, false }, null);
    }
    private static object ValidLoginResult()
    {
        object result = Activator.CreateInstance(DanmakuType("LoginHealth").GetNestedType("Result", BindingFlags.NonPublic));
        LookupSet(result, "State", "valid"); LookupSet(result, "Reason", "synthetic verified"); return result;
    }
    private static void TestLoginBrowserInteraction()
    {
        Exception failure = null; var thread = new Thread(delegate()
        {
            var entered = new ManualResetEvent(false); var release = new ManualResetEvent(false);
            try
            {
                int writes = 0, beats = 0;
                object records = NewRecordList(NewRecord("acf_auth", "synthetic-A", "www.douyu.com", "/", true, true, 0));
                using (Form form = (Form)NewLoginWindow())
                using (var timer = new System.Windows.Forms.Timer { Interval = 20 })
                {
                    LookupDelegate(form, "ReadCookies", delegate { return CookieTask(records); });
                    LookupDelegate(form, "Verify", delegate { entered.Set(); release.WaitOne(3000); return ValidLoginResult(); });
                    LookupDelegate(form, "Persist", delegate { writes++; return true; });
                    form.StartPosition = FormStartPosition.Manual; form.Left = -20000; form.ShowInTaskbar = false; form.Show();
                    timer.Tick += delegate { beats++; }; timer.Start();
                    Task poll = (Task)LookupCall(form, "Poll", true);
                    Check(entered.WaitOne(1000), "慢检测确实进入后台网络线程");
                    LookupPumpUntil(delegate { return beats >= 3; }, 1000);
                    Check(beats >= 3, "后台请求等待时UI计时器仍持续工作，没有DoEvents/Sleep阻塞循环");
                    Button close = (Button)LookupGet(form, "CloseButton");
                    Check(close.Enabled && !form.TopMost, "关闭按钮可用且窗口不置顶遮挡其他浏览器");
                    close.PerformClick(); release.Set();
                    LookupPumpUntil(delegate { return poll.IsCompleted; }, 1000);
                    Check(poll.IsCompleted && writes == 0 && form.IsDisposed, "关闭按钮实际可点击，迟到的验证结果不能保存或重新弹窗");
                }
                using (Form form = (Form)NewLoginWindow())
                {
                    object current = records; entered.Reset(); release.Reset();
                    LookupDelegate(form, "ReadCookies", delegate { return CookieTask(current); });
                    LookupDelegate(form, "Verify", delegate { entered.Set(); release.WaitOne(3000); return ValidLoginResult(); });
                    LookupDelegate(form, "Persist", delegate { writes++; return true; });
                    form.StartPosition = FormStartPosition.Manual; form.Left = -20000; form.ShowInTaskbar = false; form.Show();
                    Task poll = (Task)LookupCall(form, "Poll", true); Check(entered.WaitOne(1000), "账号A验证已开始");
                    current = NewRecordList(NewRecord("acf_auth", "synthetic-B", "www.douyu.com", "/", true, true, 0)); release.Set();
                    LookupPumpUntil(delegate { return poll.IsCompleted; }, 1000);
                    Check(writes == 0 && !form.IsDisposed, "等待期间切换账号，不保存账号A的旧响应");
                    Task again = (Task)LookupCall(form, "Poll", true);
                    LookupPumpUntil(delegate { return again.IsCompleted; }, 1000);
                    Check(writes == 1 && (bool)LookupGet(form, "Saved"), "账号B确认后自动保存并返回，无需我已完成按钮");
                }
            }
            catch (Exception ex) { failure = ex; }
            finally { release.Set(); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        if (!thread.Join(12000)) throw new Exception("登录窗口交互回归超时");
        if (failure != null) throw failure;
    }
    private static void TestLoginAutomaticClose()
    {
        Exception failure = null;
        var thread = new Thread(delegate()
        {
            try
            {
                foreach (bool saveOk in new[] { true, false })
                using (Form form = (Form)NewLoginWindow())
                {
                    int reads = 0, verifies = 0, saves = 0;
                    object checkedRecords = null, savedRecords = null;
                    LookupDelegate(form, "ReadCookies", delegate {
                        reads++;
                        return CookieTask(NewRecordList(
                            NewRecord("dy_auth", "fixture-A", ".douyu.com", "/", true, true, 0),
                            NewRecord("analytics", "page-" + reads, ".douyu.com", "/", true, false, 0)));
                    });
                    LookupDelegate(form, "Verify", delegate(object[] args) {
                        verifies++; checkedRecords = args[1]; return ValidLoginResult();
                    });
                    LookupDelegate(form, "Persist", delegate(object[] args) {
                        saves++; savedRecords = args[1]; return saveOk;
                    });
                    form.StartPosition = FormStartPosition.Manual; form.Left = -20000; form.ShowInTaskbar = false; form.Show();
                    Task poll = (Task)LookupCall(form, "Poll", false);
                    LookupPumpUntil(delegate { return poll.IsCompleted; }, 2000);
                    Check(poll.IsCompleted && !poll.IsFaulted && reads == 2 && verifies == 1 && saves == 1, "无需点击，自动读取、核验和保存各一次");
                    Check(ReferenceEquals(checkedRecords, savedRecords), "保存刚刚验证过的快照，网页新写入的值不混入");
                    Check((bool)LookupGet(form, "Saved") == saveOk && form.IsDisposed == saveOk, "保存成功才返回，失败保留当前窗口");
                    if (!saveOk)
                    {
                        Task tick = (Task)LookupCall(form, "Poll", false);
                        LookupPumpUntil(delegate { return tick.IsCompleted; }, 500);
                        Check(verifies == 1 && saves == 1, "网页统计连续变化不会重复请求或写入");
                    }
                }
                using (Form form = (Form)NewLoginWindow())
                {
                    object records = NewRecordList(NewRecord("dy_auth", "fixture-A", ".douyu.com", "/", true, true, 0));
                    LookupDelegate(form, "ReadCookies", delegate { return CookieTask(records); });
                    LookupDelegate(form, "Verify", delegate {
                        var reply = ValidLoginResult(); LookupSet(reply, "State", "unknown"); return reply;
                    });
                    int saves = 0;
                    LookupDelegate(form, "Persist", delegate { saves++; return true; });
                    form.StartPosition = FormStartPosition.Manual; form.Left = -20000; form.ShowInTaskbar = false; form.Show();
                    Task poll = (Task)LookupCall(form, "Poll", false);
                    LookupPumpUntil(delegate { return poll.IsCompleted; }, 1000);
                    Check(saves == 0 && !form.IsDisposed && ((Button)LookupGet(form, "SavePending")).Enabled, "未核实的账号不会自动保存");
                    records = NewRecordList(NewRecord("auxiliary", "page", ".douyu.com", "/", true, false, 0));
                    Task signedOut = (Task)LookupCall(form, "Poll", false);
                    LookupPumpUntil(delegate { return signedOut.IsCompleted; }, 1000);
                    Check(!((Button)LookupGet(form, "SavePending")).Enabled && saves == 0, "退出后清除待确认凭据和按钮状态");
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        if (!thread.Join(12000)) throw new Exception("自动关闭回归超时");
        if (failure != null) throw failure;
    }

    private static void TestLoginIdentityScope()
    {
        Type capture = DanmakuType("LoginCapture");
        foreach (var platform in new[] { "douyin", "huya", "douyu" })
        {
            string name = platform == "douyin" ? "sessionid_ss" : platform == "huya" ? "udb_biztoken" : "acf_auth";
            string domain = "." + platform + ".com";
            Func<string, string, string> stamp = delegate(string value, string path)
            {
                return (string)ReviewCall(capture, "SessionStamp", platform, NewRecordList(NewRecord(name, value, domain, path, true, true, 0)));
            };
            string first = stamp("fixture-A", "/");
            Check(!string.IsNullOrEmpty(first) && first != stamp("fixture-B", "/"), "切换登录身份废弃旧核验 " + platform);
            Check(first != stamp("fixture-A", "/restricted"), "作用域改变不能复用验证 " + platform);
            Check(stamp("", "/") == null, "空会话不能触发登录 " + platform);
        }
        Type health = DanmakuType("LoginHealth");
        object result = ReviewCall(health, "Evaluate", "douyin", 200, "{\"status_code\":0,\"data\":{\"user\":{\"uid_str\":\"123\"}}}");
        Check(LoginState(result) == "valid", "抖音嵌套用户字段的有效响应可自动完成");
        result = ReviewCall(health, "Evaluate", "douyin", 200, "{\"status_code\":0,\"data\":{\"user\":{\"uid_str\":\"0\"}}}");
        Check(LoginState(result) != "valid", "缺少有效用户标识不能通过");
    }

    private static void TestLoginPairRollback()
    {
        WithTestDouyinRuntime(delegate(string directory)
        {
            Type store = DanmakuType("PlatformCredentialStorage");
            string path = Path.Combine(directory, "fixture.txt");
            File.WriteAllText(path, "before"); File.WriteAllText(path + ".json", "scope");
            bool failed = false;
            Action write = delegate {
                File.WriteAllText(path, "new");
                File.WriteAllText(path + ".json", "partial");
                throw new IOException("simulated partial write");
            };
            try { ReviewCall(store, "UpdateLoginPair", path, write); }
            catch (Exception ex) { failed = ex.GetBaseException() is IOException; }
            Check(failed && File.ReadAllText(path) == "before" && File.ReadAllText(path + ".json") == "scope", "两个旧文件均已还原");
            File.Delete(path); File.Delete(path + ".json");
            try { ReviewCall(store, "UpdateLoginPair", path, write); } catch (Exception) { }
            Check(!File.Exists(path) && !File.Exists(path + ".json"), "首次写入失败不留下半套记录");
            File.WriteAllText(Path.Combine(directory, ".jubo-live-credential-protection"), "DPAPI CurrentUser v1\n");
            object platform = ReviewCall(DanmakuType("PlatformLogin"), "Get", "douyin");
            string actual = (string)ReviewCall(DanmakuType("DouyinGuard"), "CookiesPath");
            File.WriteAllText(actual, "JUBO-LOGIN-DPAPI-1\nAQIDBA=="); File.WriteAllText(actual + ".json", "JUBO-LOGIN-DPAPI-1\nAQIDBA==");
            object records = NewRecordList(NewRecord("sessionid", "fixture-session", ".douyin.com", "/", true, true, 0));
            Check((bool)ReviewCall(DanmakuType("LoginCapture"), "Save", platform, records, ValidLoginResult()), "重新登录能替换无法解密的旧记录");
            Check(File.ReadAllText(actual).StartsWith("JUBO-LOGIN-DPAPI-1\n") && File.ReadAllText(actual + ".json").StartsWith("JUBO-LOGIN-DPAPI-1\n"), "保持加密保存");
            Check(LoginState(ReviewCall(DanmakuType("LoginHealth"), "Get", "douyin")) == "valid", "已加密的登录可读回并验证");
        });
    }

    private static void TestLoginBrowserLayout()
    {
        Type type = DanmakuType("PlatformLoginBrowser");
        Check((bool)ReviewCall(type, "AllowedPage", "douyu", "https://passport.douyu.com/member/login"), "允许本平台登录子域");
        Check(!(bool)ReviewCall(type, "AllowedPage", "douyu", "https://douyu.com.evil.example/"), "拒绝仿冒登录域");
        Check(!(bool)ReviewCall(type, "AllowedPage", "douyu", "https://www.huya.com/"), "拒绝把其他平台混入本次登录");
        Exception failure = null; var thread = new Thread(delegate()
        {
            try
            {
                using (Form form = (Form)NewLoginWindow())
                {
                    foreach (int dpi in new[] { 96, 144, 192, 240 })
                    {
                        form.GetType().GetMethod("SetTestDpi", ReviewInstance).Invoke(form, new object[] { dpi });
                        form.ClientSize = new System.Drawing.Size(640 * dpi / 96, 480 * dpi / 96); form.PerformLayout();
                        var page = form.Controls.Find("loginWebPage", true)[0];
                        var close = form.Controls.Find("loginBrowserClose", true)[0];
                        Check(page.Width > 0 && page.Height >= 150 * dpi / 96, "DPI=" + dpi + " 官网占据主体空间");
                        Check(close.Parent.ClientRectangle.Contains(close.Bounds), "DPI=" + dpi + " 关闭按钮完整可见");
                        Check(form.Controls.Find("loginBrowserRetry", true).Length == 1 && form.Controls.Find("loginBrowserSavePending", true).Length == 1,
                            "DPI=" + dpi + " 重试与待验证保存均在同一窗口内");
                    }
                }
            }
            catch (Exception ex) { failure = ex; }
        }); thread.SetApartmentState(ApartmentState.STA); thread.Start();
        if (!thread.Join(10000)) throw new Exception("登录布局回归超时"); if (failure != null) throw failure;
    }
}
