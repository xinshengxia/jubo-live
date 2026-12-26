using System;
using System.IO;
using System.Net;
using System.Reflection;

internal static partial class HardeningTests
{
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
        Check(original.Contains("\tSESSDATA\tsynthetic,active") && !original.Contains("bad") && !side.Contains("bad"),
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
            Check(File.ReadAllText(path).Contains("synthetic-new"), "按确认的最小修复保留裸 Cookie 先写入的原有顺序");
            Check(File.ReadAllText(path + ".json") == originalSidecar, "旁文件写失败不破坏已有旁文件");
            Check(Directory.GetFiles(dir, "*.credential.tmp").Length == 0, "失败后不残留凭据临时文件");
            Check((string)Call("SaveCookieFile", newJar, null) == path, "解锁后重试保存返回成功");
            Check(File.ReadAllText(path).Contains("synthetic-new") && File.ReadAllText(path + ".json").Contains("synthetic-new"),
                "成功重试后两份凭据均为本次登录数据");
        }
        finally
        {
            cookie.SetValue(null, oldCookie); hub.GetField("CookieAcl", ReviewStatic).SetValue(null, oldAcl);
            hub.GetField("CookieAclNote", ReviewStatic).SetValue(null, oldNote); Directory.Delete(dir, true);
        }
    }
}
