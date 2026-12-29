using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

internal static partial class HardeningTests
{
    private static string ReadSyntheticLogin(string path)
    {
        Check(File.ReadAllText(path).StartsWith("JUBO-LOGIN-DPAPI-1\n"), "合成登录文件默认以当前用户加密");
        return (string)DanmakuType("PlatformCredentialStorage").GetMethod("ReadText", Flags).Invoke(null, new object[] { path });
    }

    private static void TestBiliQrBackgroundRequest()
    {
        const string url = "https://passport.bilibili.com/h5-app/passport/login/scan?qrcode_key=synthetic";
        int caller = Thread.CurrentThread.ManagedThreadId, calls = 0;
        var jar = new CookieContainer();
        Func<string, CookieContainer, string, string> fetch = delegate(string address, CookieContainer current, string origin)
        {
            if (caller == Thread.CurrentThread.ManagedThreadId || current != jar) throw new InvalidOperationException();
            calls++;
            if (origin == null) return "";
            return "{\"code\":0,\"data\":{\"qrcode_key\":\"synthetic\",\"url\":\"" + url + "\"}}";
        };
        var result = (Task<Tuple<string, string>>)Call("RequestBiliQrAsync", jar, fetch, CancellationToken.None);
        Check(((IAsyncResult)result).AsyncWaitHandle.WaitOne(5000) && calls == 2 && result.Result != null && result.Result.Item1 == "synthetic"
            && result.Result.Item2 == url, "二维码预热和首次申请在后台完成，共用本次独立会话");
        fetch = delegate { throw new TimeoutException(); };
        result = (Task<Tuple<string, string>>)Call("RequestBiliQrAsync", new CookieContainer(), fetch, CancellationToken.None);
        Check(result.Wait(5000) && result.Result == null, "二维码申请超时返回可重试状态");
        using (var cancel = new CancellationTokenSource())
        {
            fetch = delegate(string address, CookieContainer current, string origin)
            {
                if (origin == null) return "";
                cancel.Cancel();
                return "{\"code\":0,\"data\":{\"qrcode_key\":\"synthetic\",\"url\":\"" + url + "\"}}";
            };
            result = (Task<Tuple<string, string>>)Call("RequestBiliQrAsync", jar, fetch, cancel.Token);
            Check(result.Wait(5000) && result.Result == null, "关闭后的迟到申请不再显示二维码");
            fetch = delegate { calls++; return ""; };
            result = (Task<Tuple<string, string>>)Call("RequestBiliQrAsync", jar, fetch, cancel.Token);
            Check(result.Wait(5000) && result.Result == null && calls == 2, "已关闭的窗口不再发出预热或申请请求");
        }
        Check((bool)Call("ValidBiliQr", "https://account.bilibili.com/h5/account-h5/auth/scan-web?navhide=1&qrcode_key=synthetic&from=web", "synthetic"),
            "支持当前账号扫码地址");
        foreach (string address in new[] { url + "&qrcode_key=synthetic", url + "#fragment",
            url.Replace("synthetic", "other"), url.Replace("https:", "http:"), url.Replace("passport.bilibili.com", "example.invalid") })
            Check(!(bool)Call("ValidBiliQr", address, "synthetic"), "二维码必须绑定本次申请的官方地址与唯一标识");
        foreach (string json in new[] { "{\"code\":-1,\"data\":{\"code\":0}}", "{\"data\":{\"code\":0}}",
            "{\"code\":0,\"data\":{\"code\":null}}", "{\"code\":0,\"data\":{\"code\":false}}" })
            Check((int)Call("BiliQrStatus", json, null) == -1, "缺失或含混的扫码结果不触发保存");
        foreach (int code in new[] { 0, 86038, 86090, 86101 })
            Check((int)Call("BiliQrStatus", "{\"code\":0,\"data\":{\"code\":" + code + "}}", null) == code,
                "扫码检查保留官方明确状态");
    }

    private static void TestBiliQrSessionValues(string path)
    {
        var empty = new CookieContainer();
        empty.Add(new Cookie("SESSDATA", "", "/", ".bilibili.com") { Secure = true });
        var spaces = new CookieContainer();
        spaces.Add(new Cookie("SESSDATA", "   ", "/", ".bilibili.com") { Secure = true });
        const string callback = "https://passport.bilibili.com/login/crossDomain?";
        object applied = Enum.Parse(hub.GetNestedType("AclOutcome", BindingFlags.NonPublic), "Applied");
        foreach (var jar in new[] { empty, spaces })
        {
            string missing = (string)Call("SaveCookieFile", jar, null);
            Check(missing == null && !File.Exists(path) && !File.Exists(path + ".json"), "缺少有效会话不创建凭据");
            Check(!(bool)Call("ShouldCloseBiliQr", missing, applied), "空会话不触发自动关窗");
        }

        string saved = (string)Call("SaveCookieFile", empty, callback + "SESSDATA=synthetic%2Cactive&sid=bad%0Aline&bili_jct=bad%09field");
        Check(saved == path && (bool)Call("ShouldCloseBiliQr", saved, applied), "官方回调可补齐容器空值并触发关窗");
        Check(!(bool)Call("ShouldCloseBiliQr", saved, Enum.Parse(applied.GetType(), "NotSupported")), "保留权限保护降级提示");
        string original = File.ReadAllText(path), side = File.ReadAllText(path + ".json");
        string decoded = ReadSyntheticLogin(path), decodedSide = ReadSyntheticLogin(path + ".json");
        Check(decoded.Contains("\tSESSDATA\tsynthetic,active") && !decoded.Contains("bad") && !decodedSide.Contains("bad"),
            "保留合法转义值，换行和制表字段不进入主文件或旁文件");
        foreach (string invalid in new[] { null, callback + "SESSDATA=", callback + "SESSDATA=%20%20",
            callback + "SESSDATA=bad%0D%0Aline", callback + "SESSDATA=bad%09field",
            callback + "SESSDATA=bad\tfield", callback + "SESSDATA=bad\r\nline",
            callback + "SESSDATA=%22%20%22", callback + "SESSDATA=bad%00field",
            callback + "SESSDATA=bad%3Bfield", "https://passport.bilibili.com:444/?SESSDATA=wrong",
            "http://passport.bilibili.com/?SESSDATA=insecure", "https://other.invalid/?SESSDATA=wrong",
            "https://passport.bilibili.com/#?SESSDATA=fragment" })
        {
            string failed = (string)Call("SaveCookieFile", spaces, invalid);
            Check(failed == null && !(bool)Call("ShouldCloseBiliQr", failed, applied), "无可用会话的回调不能关窗");
            Check(File.ReadAllText(path) == original && File.ReadAllText(path + ".json") == side, "无效回调保留原账号");
        }
    }

    private static void TestBiliSidecarSaveFailure()
    {
        string dir = ReviewDirectory(); FieldInfo cookie = hub.GetField("Cookie", ReviewStatic);
        object oldCookie = cookie.GetValue(null), oldAcl = hub.GetField("CookieAcl", ReviewStatic).GetValue(null);
        object oldNote = hub.GetField("CookieAclNote", ReviewStatic).GetValue(null);
        try
        {
            string path = Path.Combine(dir, "bili-cookies.txt"); cookie.SetValue(null, path);
            TestBiliQrSessionValues(path);
            var oldJar = new CookieContainer();
            oldJar.Add(new Cookie("SESSDATA", "synthetic-old", "/", ".bilibili.com") { Secure = true });
            Check((string)Call("SaveCookieFile", oldJar, null) == path, "建立合成 B站凭据及旁文件");
            string originalSidecar = File.ReadAllText(path + ".json");
            var newJar = new CookieContainer();
            newJar.Add(new Cookie("SESSDATA", "synthetic-new", "/", ".bilibili.com") { Secure = true });
            string saved;
            using (FileStream locked = File.Open(path + ".json", FileMode.Open, FileAccess.Read, FileShare.None))
                saved = (string)Call("SaveCookieFile", newJar, null);
            Check(saved == null, "旁文件被占用时向登录调用方返回保存失败");
            Check(ReadSyntheticLogin(path).Contains("synthetic-old"), "旁文件写入失败时保留完整的旧登录资料");
            Check(File.ReadAllText(path + ".json") == originalSidecar, "旁文件写失败不破坏已有旁文件");
            Check(Directory.GetFiles(dir, "*.credential.tmp").Length == 0, "失败后不残留凭据临时文件");
            Check((string)Call("SaveCookieFile", newJar, null) == path, "解锁后重试保存返回成功");
            Check(ReadSyntheticLogin(path).Contains("synthetic-new") && ReadSyntheticLogin(path + ".json").Contains("synthetic-new"),
                "成功重试后两份凭据均为本次登录数据");
        }
        finally
        {
            cookie.SetValue(null, oldCookie); hub.GetField("CookieAcl", ReviewStatic).SetValue(null, oldAcl);
            hub.GetField("CookieAclNote", ReviewStatic).SetValue(null, oldNote); Directory.Delete(dir, true);
        }
    }
}
