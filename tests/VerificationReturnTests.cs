using System;
using System.IO;
using System.Reflection;

internal static partial class HardeningTests
{
    private static void TestVerificationReturn()
    {
        using (var cts = new System.Threading.CancellationTokenSource())
        {
            var gate = Activator.CreateInstance(LookupType("VerificationAttempt"), LookupFlags, null,
                new object[] { 2, cts }, null);
            LookupCall(gate, "Recheck", 3);
            Check(!cts.IsCancellationRequested, "普通播放不受验证窗口状态影响");
            LookupCall(gate, "Enter");
            LookupCall(gate, "Recheck", 2);
            Check(!cts.IsCancellationRequested, "同一房间可以继续原请求");
            LookupCall(gate, "Recheck", 3);
            Check(cts.IsCancellationRequested, "抖音验证等待期间改房会取消旧请求");
        }
        var retry = LookupNew("VerificationReturn");
        var original = Call("Parse", "douyin:13579", "bili");
        LookupSet(original, "Quality", "high");
        LookupSet(original, "BufferMode", "stable");
        LookupSet(original, "DanmakuMode", "off");
        var copy = Call("ReplacementTarget", original, 0L);
        LookupSet(retry, "Room", copy);
        LookupSet(retry, "Revision", 6);
        LookupSet(retry, "Started", 100L);
        Check(!(bool)LookupCall(retry, "CanResume", 110L, 6, null), "抖音未验证时不能继续");
        LookupSet(retry, "PendingStamp", "verified");
        Check(!(bool)LookupCall(retry, "Confirm", 101L, 6, "checking", null)
            && !(bool)LookupCall(retry, "Confirm", 102L, 6, "valid", "different")
            && (bool)LookupCall(retry, "Confirm", 103L, 6, "valid", "verified"),
            "待确认登录只接受同一次保存的账号，后续验证可继续");
        Check((bool)Call("RelayVerificationAllowed", 1000L, 600999L)
            && !(bool)Call("RelayVerificationAllowed", 1000L, 601000L)
            && !(bool)Call("RelayVerificationAllowed", 1000L, 0L), "抖音网页验证等待十分钟且不接受时钟倒退");
        Check((bool)LookupCall(retry, "CanResume", 110L, 6, "verified")
            && (string)LookupGet(copy, "Quality") == "high" && (string)LookupGet(copy, "BufferMode") == "stable"
            && (string)LookupGet(copy, "DanmakuMode") == "off" && LookupGet(copy, "DouyinFirstAddress") == null,
            "抖音继续原场保留播放选项，不复用媒体地址");
        Check(!(bool)LookupCall(retry, "CanResume", 110L, 7, "verified")
            && !(bool)LookupCall(retry, "CanResume", 110L, 6, "changed")
            && !(bool)LookupCall(retry, "CanResume", 600100L, 6, "verified"),
            "编辑输入、换号或超时作废抖音重试");
        Type guard = hub.Assembly.GetType("DouyinGuard", true);
        Check(!(bool)LookupCall(guard,"Passed","   ","ttwid=demo; sessionid=demo"),
            "抖音验证不能把空白标题视为完成");
        FieldInfo runtime = hub.GetField("RuntimeDir", Flags);
        object initial = runtime.GetValue(null);
        string dir = ReviewDirectory();
        try
        {
            runtime.SetValue(null,dir);
            var key = hub.GetField("verifyKey", Flags);
            var until = hub.GetField("verifyUntil", Flags);
            var oldKey = key.GetValue(null);
            var oldUntil = until.GetValue(null);
            try
            {
                var path = (string)Call("ActiveRelayStatePath", "douyin", "1234");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, "VERIFICATION");
                key.SetValue(null, "1234");
                until.SetValue(null, (long)Call("PlaybackMs") + 15000L);
                Check((string)Call("ReadActiveRelayState", "douyin", "1234") == "VERIFICATION", "当轮抖音验证等待可见");
                until.SetValue(null, 0L);
                Check((string)Call("ReadActiveRelayState", "douyin", "1234") == "", "过期验证文件不能替代新请求结果");
            }
            finally { key.SetValue(null, oldKey); until.SetValue(null, oldUntil); }
            using (var first = (IDisposable)LookupCall(guard,"TryOpenVerificationLease"))
            using (var second = (IDisposable)LookupCall(guard,"TryOpenVerificationLease"))
                Check(first != null && second == null, "抖音同一资料目录只能打开一个验证窗口");
            using (var reopened = (IDisposable)LookupCall(guard,"TryOpenVerificationLease"))
                Check(reopened != null, "抖音验证取消后可再次打开");
        }
        finally { runtime.SetValue(null,initial); Directory.Delete(dir,true); }
    }
}
