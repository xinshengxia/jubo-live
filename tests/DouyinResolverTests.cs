using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

internal static partial class HardeningTests
{
    private static void RegisterDouyinResolverCases()
    {
        TestRunner.Add("抖音恢复", "旧文件不可解密时准确提示，不以游客会话覆盖", TestDouyinStorageDiagnosis);
        TestRunner.Add("抖音恢复", "只接受完整登录标记，保留已有账号", TestDouyinPreserveAccount);
        TestRunner.Add("抖音恢复", "地址校验与清晰度选择", TestDouyinResolverContract);
        TestRunner.Add("抖音恢复", "原生和协助播放可安全复用首次取流", TestDouyinFirstAddress);
        TestRunner.Add("抖音恢复", "转发进度不误报下播", TestDouyinResolverTelemetry);
        TestRunner.Add("抖音恢复", "可关闭本地协助，退出清除授权", TestDouyinCompanionToggle);
        TestRunner.Add("抖音恢复", "协助仅限绑定的旧登录和原程序", TestDouyinCompanionBinding);
        TestRunner.Add("抖音恢复", "尊重弹幕隐藏和逐次开关", TestDouyinOverlayVisibility);
    }

    private static void WithTestDouyinRuntime(Action<string> test)
    {
        string dir = ReviewDirectory();
        FieldInfo runtime = hub.GetField("RuntimeDir", ReviewStatic);
        object previous = runtime.GetValue(null);
        try { runtime.SetValue(null, dir); test(dir); }
        finally
        {
            ReviewCall(DanmakuType("PlatformLogin"), "Invalidate", "douyin");
            runtime.SetValue(null, previous);
            Directory.Delete(dir, true);
        }
    }

    private static void TestDouyinStorageDiagnosis()
    {
        WithTestDouyinRuntime(delegate(string dir)
        {
            Type guard = DanmakuType("DouyinGuard");
            string path = (string)ReviewCall(guard, "CookiesPath");
            Check(!(bool)ReviewCall(hub, "NeedsDouyinLoginRepair"), "未登录不等于不可解密");
            const string fixture = "JUBO-LOGIN-DPAPI-1\nAQIDBA==";
            File.WriteAllText(path, fixture);
            File.WriteAllText(path + ".json", fixture);
            object evidence = ReviewCall(DanmakuType("LoginHealth"), "ReadLocal", "douyin");
            Check(LoginState(evidence) == "unreadable" && (bool)LookupGet(evidence, "CannotDecrypt"), "识别操作系统无法解密旧凭据");
            Check(((string)LookupGet(evidence, "Reason")).Contains("重新登录"), "提供正确的恢复入口");
            Check((bool)ReviewCall(hub, "NeedsDouyinLoginRepair"), "旧凭据读取异常单独处理");
            Check(ReviewCall(hub, "ConfiguredDouyinCompanion") == null, "未授权不调用其他程序");
            Check(!(bool)ReviewCall(guard, "PersistVerifiedCookies", "模拟直播", "ttwid=guest", null),
                "不以临时游客标记覆盖无法解密的登录会话");
            Check(File.ReadAllText(path) == fixture && File.ReadAllText(path + ".json") == fixture, "损坏证据原样保留");
            File.WriteAllText(path + ".json", "{\"cookies\":[{\"name\":\"sessionid_ss\",\"value\":\"fixture\",\"domain\":\".douyin.com\",\"path\":\"/\",\"secure\":true}]}");
            Check(!(bool)ReviewCall(hub, "NeedsDouyinLoginRepair"), "作用域内登录记录可用时保留原生取流");
        });
    }

    private static void TestDouyinPreserveAccount()
    {
        Type guard = DanmakuType("DouyinGuard");
        Check((bool)ReviewCall(guard, "IsLoggedIn", "a=1; sessionid_ss=fixture"), "承认备用登录标记");
        foreach (string cookie in new[] { "sessionid=", "sessionid_ss= ", "foosessionid=fixture", "x=sessionid=fixture" })
            Check(!(bool)ReviewCall(guard, "IsLoggedIn", cookie), "无效或伪装名称不能判定已登录");
        Check(!(bool)ReviewCall(guard, "Passed", "模拟直播", "badttwid=abc"), "设备凭据名完整匹配");
        WithTestDouyinRuntime(delegate(string dir)
        {
            object platform = ReviewCall(DanmakuType("PlatformLogin"), "Get", "douyin");
            object records = NewRecordList(NewRecord("sessionid_ss", "test-session", ".douyin.com", "/", true, true, 0));
            Check((bool)ReviewCall(DanmakuType("LoginCapture"), "Save", platform, records, null), "可通过正常登录恢复");
            Check(!(bool)ReviewCall(hub, "NeedsDouyinLoginRepair"), "有效的本地记录总是优先");
            Check(!(bool)ReviewCall(guard, "PersistVerifiedCookies", "模拟直播", "ttwid=guest", null), "网页游客验证不能替换已登录的账号");
            Check((string)ReviewCall(DanmakuType("PlatformLogin"), "CookieHeaderForUri", new Uri("https://live.douyin.com/123")) ==
                "sessionid_ss=test-session", "原有账号仍可用于直播房间");
        });
    }

    private static void TestDouyinResolverContract()
    {
        string data = Path.Combine(Path.GetTempPath(), "fixture profile");
        foreach (string tier in new[] { "smooth", "high", "best", "unexpected" })
        {
            string args = (string)ReviewCall(hub, "DouyinResolverArguments", "1234", tier, data);
            Check(args != null && args.EndsWith(" resolve douyin:1234 --quality " + (tier == "smooth" ? "low" : tier == "high" ? "high" : "best")),
                "清晰度按两端对应枚举传递");
        }
        foreach (string room in new[] { "12 --other", "123\n", "", "１２３", new string('8', 80) })
            Check(ReviewCall(hub, "DouyinResolverArguments", room, "best", data) == null, "房间必须是纯数字");
        string good = "https://video.douyincdn.com/fixture.flv?play=1";
        const string ok = "{\"url\":\"https://video.douyincdn.com/fixture.flv?play=1\",\"headers\":{\"Referer\":\"https://live.douyin.com/\"},\"title\":\"合成直播\"}";
        object[] parameters = new object[] { ok, null };
        Check((string)ReviewCall(hub, "ParseDouyinResolverReply", parameters) == good && (string)parameters[1] == "合成直播", "只读取地址和标题");
        foreach (string address in new[] { "https://evil.invalid/a.flv", "https://x.douyincdn.com.evil.invalid/a.flv",
            "https://guest@x.douyincdn.com/a.flv", "file:///sample.flv", "https://x.douyincdn.com:8080/a.flv",
            "http://127.0.0.1/s.flv", "https://x.douyincdn.com/s.html", good + "#ignored" })
            Check(ReviewCall(hub, "ParseDouyinResolverReply", ok.Replace(good, address), null) == null, "非预期 FLV 来源不使用");
        Check(ReviewCall(hub, "ParseDouyinResolverReply", ok.Replace("Referer", "Cookie"), null) == null, "不接受附带账号请求头的输出");
        Check(ReviewCall(hub, "ParseDouyinResolverReply", new string('x', 17000), null) == null, "限制返回长度");
        using (var input = new MemoryStream(Encoding.UTF8.GetBytes("fixture")))
            Check(!(bool)ReviewCall(hub, "PinnedDouyinResolver", input, new string('0', 64)), "程序内容不匹配时禁止运行");
    }

    private static void TestDouyinFirstAddress()
    {
        const string address = "https://video.douyincdn.com/media.flv?quality=best";
        using (var input = new MemoryStream(Encoding.UTF8.GetBytes(address)))
            Check((string)ReviewCall(hub, "ReadDouyinFirstAddress", input) == address, "原生地址经管道交给中转，无须重新请求房间");
        foreach (string value in new[] { "", address + "\n", "https://127.0.0.1/a.flv", "https://video.douyincdn.com.evil.invalid/a.flv",
            address + new string('a', 4097) })
            using (var input = new MemoryStream(Encoding.UTF8.GetBytes(value)))
                Check(ReviewCall(hub, "ReadDouyinFirstAddress", input) == null, "地址输入异常时回到正常解析路径");
        byte[] bytes = Encoding.UTF8.GetBytes(address);
        bytes[bytes.Length - 1] = 0xff;
        using (var input = new MemoryStream(bytes))
            Check(ReviewCall(hub, "ReadDouyinFirstAddress", input) == null, "拒绝无效的 UTF-8");
    }

    private static void TestDouyinResolverTelemetry()
    {
        DateTime now = DateTime.UtcNow;
        string live = "state=ONLINE\nbytes=2048\nupdated=" + now.ToString("o") + "\n";
        Check(ReviewCall(hub, "DouyinStateFromRelay", live, now.AddSeconds(30)).ToString() == "Live", "及时的中继进度支持开播状态");
        foreach (string text in new[] { "", live.Replace("ONLINE", "RECONNECTING"), live.Replace("2048", "0"), "state=ONLINE\nbytes=7\nupdated=invalid" })
            Check(ReviewCall(hub, "DouyinStateFromRelay", text, now).ToString() == "Unknown", "无进度不能宣告直播或下播");
        Check(ReviewCall(hub, "DouyinStateFromRelay", live, now.AddSeconds(46)).ToString() == "Unknown", "陈旧进度仅记未知");
        Check(ReviewCall(hub, "DouyinStateFromRelay", live, now.AddSeconds(-2)).ToString() == "Unknown", "不接受未来进度");
    }

    private static void TestDouyinOverlayVisibility()
    {
        Type type = DanmakuType("DanmakuConfig");
        object config = Activator.CreateInstance(type, true);
        Func<string, bool> show = delegate(string mode) { return (bool)ReviewCall(hub, "ShouldShowDouyinCompanionOverlay", mode, config); };
        Check(show(null) && show("on") && !show("off"), "尊重本次播放关闭弹幕");
        type.GetField("AutoStart", ReviewInstance).SetValue(config, false);
        Check(!show(null) && show("on") && !show("off"), "不自动启动时允许本次明确开启");
        type.GetField("Enabled", ReviewInstance).SetValue(config, false);
        type.GetField("AutoStart", ReviewInstance).SetValue(config, true);
        Check(!show(null) && !show("on") && !show("off"), "Rust 弹幕无法以隐藏模式启动时避免展示已隐藏的内容");
    }

    private static void TestDouyinCompanionBinding()
    {
        WithTestDouyinRuntime(delegate(string dir)
        {
            string login = (string)ReviewCall(DanmakuType("DouyinGuard"), "CookiesPath");
            string path = (string)ReviewCall(hub, "DouyinCompanionFile");
            string exe = Path.Combine(dir, "live-hub-rust.exe");
            const string broken = "JUBO-LOGIN-DPAPI-1\nAQIDBA==";
            File.WriteAllText(login, broken);
            File.WriteAllText(login + ".json", broken);
            File.WriteAllText(exe, "fixture only, never launched");
            File.WriteAllText(Path.Combine(dir, "state.json"), "{}");
            string digest, scope;
            using (var input = File.OpenRead(exe)) digest = (string)ReviewCall(hub, "DouyinFileDigest", input);
            using (var input = File.OpenRead(login + ".json")) scope = (string)ReviewCall(hub, "DouyinFileDigest", input);
            var record = new Dictionary<string, string> { { "exe", exe }, { "data", dir }, { "sha256", digest }, { "scope", scope } };
            byte[] bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(record));
            byte[] encrypted = ProtectedData.Protect(bytes, Encoding.UTF8.GetBytes("JuboLive.DouyinResolver.v1"), DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path, bytes);
            Check(ReviewCall(hub, "ConfiguredDouyinCompanion") == null, "不接受未加密的设置");
            File.WriteAllBytes(path, encrypted);
            Check(ReviewCall(hub, "ConfiguredDouyinCompanion") != null, "仅在绑定文件存在且旧登录不可读时可用");
            using (var input = File.OpenRead(exe))
                Check((bool)ReviewCall(hub, "PinnedDouyinResolver", input, digest), "识别已核准的程序内容");
            File.AppendAllText(exe, "changed");
            using (var input = File.OpenRead(exe))
                Check(!(bool)ReviewCall(hub, "PinnedDouyinResolver", input, digest), "程序变更后不能运行");
            File.WriteAllText(login + ".json", "JUBO-LOGIN-DPAPI-1\nBAUGBw==");
            Check(ReviewCall(hub, "ConfiguredDouyinCompanion") == null, "替换成另一份同样不可读的旧登录也不复用授权");
            File.WriteAllText(login + ".json", broken);
            object platform = ReviewCall(DanmakuType("PlatformLogin"), "Get", "douyin");
            object records = NewRecordList(NewRecord("sessionid", "fixture", ".douyin.com", "/", true, true, 0));
            Check((bool)ReviewCall(DanmakuType("LoginCapture"), "Save", platform, records, null), "重新登录可替换不可读的旧记录");
            Check(ReviewCall(hub, "ConfiguredDouyinCompanion") == null && !(bool)ReviewCall(hub, "NeedsDouyinLoginRepair"),
                "重新登录后恢复原生播放路径");
        });
    }

    private static void TestDouyinCompanionToggle()
    {
        WithTestDouyinRuntime(delegate(string dir)
        {
            string path = (string)ReviewCall(hub, "DouyinCompanionFile");
            File.WriteAllText(path, "synthetic");
            Type ui = hub.GetNestedType("WorkbenchDataUi", ReviewInstance | BindingFlags.Static);
            using (Form dialog = (Form)ReviewCall(ui, "BuildAccountDetails", "douyin"))
            {
                Control button = dialog.Controls.Find("toggleDouyinCompanion", true)[0];
                Control details = dialog.Controls.Find("workbenchCookieDetails", true)[0];
                MethodInfo click = typeof(Button).GetMethod("OnClick", ReviewInstance);
                Check(button.Text.Contains("停用") && details.Text.Contains("Rust"), "向用户标明协助来源和开关");
                click.Invoke(button, new object[] { EventArgs.Empty });
                Check(!File.Exists(path) && File.Exists(path + ".off") && button.Text.Contains("启用"), "用户可以关闭协助");
                click.Invoke(button, new object[] { EventArgs.Empty });
                Check(File.Exists(path) && !File.Exists(path + ".off") && button.Text.Contains("停用"), "仅恢复已有设置");
            }
            Check(ReviewCall(hub, "ConfiguredDouyinCompanion") == null, "用户没有登录文件时不调用协助");
            ReviewCall(DanmakuType("LocalData"), "Logout", "douyin");
            Check(!File.Exists(path) && !File.Exists(path + ".off"), "主动退出时移除协助设置");
            using (Form dialog = (Form)ReviewCall(ui, "BuildAccountDetails", "douyin"))
                Check(dialog.Controls.Find("toggleDouyinCompanion", true).Length == 0, "未关联时不显示开关");
        });
    }
}
