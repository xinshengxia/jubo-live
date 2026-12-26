using System;
using System.IO;
using System.Reflection;
using System.Text;

internal static partial class HardeningTests
{
    private static void RegisterDouyinResolverCases()
    {
        TestRunner.Add("抖音恢复", "旧文件不可解密时准确提示，不以游客会话覆盖", TestDouyinStorageDiagnosis);
        TestRunner.Add("抖音恢复", "只接受完整登录标记，保留已有账号", TestDouyinPreserveAccount);
        TestRunner.Add("抖音恢复", "独立播放可安全复用首次取流", TestDouyinFirstAddress);
        TestRunner.Add("抖音恢复", "转发进度不误报下播", TestDouyinResolverTelemetry);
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
            Check(!(bool)ReviewCall(guard, "PersistVerifiedCookies", DouyinLoginSnapshot(), "模拟直播", "ttwid=guest", null, System.Threading.CancellationToken.None),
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
            Check(!(bool)ReviewCall(guard, "PersistVerifiedCookies", DouyinLoginSnapshot(), "模拟直播", "ttwid=guest", null, System.Threading.CancellationToken.None), "网页游客验证不能替换已登录的账号");
            Check((string)ReviewCall(DanmakuType("PlatformLogin"), "CookieHeaderForUri", new Uri("https://live.douyin.com/123")) ==
                "sessionid_ss=test-session", "原有账号仍可用于直播房间");
        });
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
        object offline = Enum.Parse(ReviewCall(hub, "DouyinStateFromRelay", live, now).GetType(), "Offline");
        Check(ReviewCall(hub, "DouyinStateAfterPoll", offline, live, now).ToString() == "Live",
            "房态请求期间中转恢复出流，不被晚到的下播响应覆盖");
        Check(ReviewCall(hub, "DouyinStateAfterPoll", offline, live, now.AddSeconds(46)).ToString() == "Offline",
            "过期转发进度不覆盖平台房态");
    }
}
