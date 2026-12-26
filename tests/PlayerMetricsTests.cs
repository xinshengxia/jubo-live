using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

internal static partial class HardeningTests
{
    private static void TestOwnedPlaybackPhase()
    {
        string directory = ReviewDirectory();
        string path = Path.Combine(directory, "room");
        try
        {
            File.WriteAllText(path + ".playback0", "v2 42 1 loading 0 0\n");
            object[] args = { path, 42, false, 0 };
            Check((string)Call("ReadPlaybackPhase", args) == "loading" && !(bool)args[2],
                "只有加载信号时不计入最近播放");
            File.WriteAllText(path + ".playback1", "v2 42 2 playing 1 400\n");
            Check((string)Call("ReadPlaybackPhase", args) == "playing" && (bool)args[2] && (int)args[3] == 400,
                "读取播放器已确认起播及真实档位");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            File.WriteAllText(path + ".metrics0", "v3 " + now + " 42 - - - - waiting - detached 2\n");
            Check((string)Call("ReadPlaybackPhase", args) == "detached" && (bool)args[2] && (int)args[3] == 400,
                "切换媒体状态槽尚未更新时使用本场新鲜的切离采样，保留原起播记录");
            Check(!(bool)Call("MpvDetached", path, 43), "其他进程的切离采样不影响当前会话");
            File.WriteAllText(path + ".metrics0", "v3 " + (now - 30) + " 42 - - - - waiting - detached 2\n");
            Check(!(bool)Call("MpvDetached", path, 42), "过期切离采样不能覆盖当前播放状态");
            File.WriteAllText(path + ".metrics0", "v3 " + now + " 42 - - - - waiting - detached 2");
            Check(!(bool)Call("MpvDetached", path, 42), "未完整写入的切离采样不能覆盖当前播放状态");
            File.WriteAllText(path + ".playback0", "v2 42 3 retrying 1 400\n");
            Check((string)Call("ReadPlaybackPhase", args) == "retrying" && (bool)args[2],
                "退出前快速切入重试仍保留起播确认");
            File.WriteAllText(path + ".playback1", "v2 42 4 detached 1 400\n");
            Check((string)Call("ReadPlaybackPhase", args) == "detached" && (bool)args[2] && (int)args[3] == 400,
                "切换媒体保留本场已确认状态和清晰度");
            File.WriteAllText(path + ".playback0", "v2 42 5 detached 0 0\n");
            Check((string)Call("ReadPlaybackPhase", args) == "detached" && !(bool)args[2],
                "首帧前切换媒体不能确认原直播起播");
            Check((bool)Call("MpvDetached", path, 42) && !(bool)Call("MpvDetached", path, 43)
                && !(bool)Call("MpvDetached", path + "-other", 42) && !(bool)Call("MpvDetached", null, 42),
                "仅当播放器与会话同时匹配才停止原直播的附属进程");
            args[1] = 43;
            Check(Call("ReadPlaybackPhase", args) == null && !(bool)args[2], "拒绝其他播放器身份的播放确认");
        }
        finally { Directory.Delete(directory, true); }
        TestCancelPendingPlayer();
    }

    private static void TestCancelPendingPlayer()
    {
        string directory = ReviewDirectory();
        FieldInfo runtime = hub.GetField("RuntimeDir", Flags);
        object previous = runtime.GetValue(null);
        try
        {
            runtime.SetValue(null, directory);
            object target = Call("Parse", "douyu:100", "bili");
            LookupSet(target, "SessionId", Guid.NewGuid().ToString("N"));
            var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--hang")
                { UseShellExecute = false, CreateNoWindow = true };
            using (Process child = Process.Start(start))
            {
                if (child == null) throw new Exception("合成进程未启动");
                try
                {
                    string path = (string)Call("SessionRoomStatePath", target);
                    File.WriteAllText(path + ".playback0", "v2 " + child.Id + " 2 loading 0 0\n");
                    File.WriteAllText(path + ".metrics0", "v3 " + DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                        + " " + child.Id + " - - - - waiting - detached 2\n");
                    using (Process pending = Process.GetProcessById(child.Id))
                        Call("CancelPendingPlayer", target, "mpv", pending);
                    Check(!child.WaitForExit(150), "阶段写入暂时失败，切离采样仍应保护替换媒体的播放器");
                    File.Delete(path + ".metrics0");
                    File.WriteAllText(path + ".playback0", "v2 " + child.Id + " 3 detached 0 0\n");
                    using (Process pending = Process.GetProcessById(child.Id))
                        Call("CancelPendingPlayer", target, "mpv", pending);
                    Check(!child.WaitForExit(150), "启动回调晚到时，取消不能终止已切换媒体的进程");
                    LookupSet(target, "SessionId", Guid.NewGuid().ToString("N"));
                    using (Process pending = Process.GetProcessById(child.Id))
                        Call("CancelPendingPlayer", target, "mpv", pending);
                    Check(child.WaitForExit(2000), "其他会话的切离标记不能阻止本次启动取消");
                }
                finally { if (!child.HasExited) child.Kill(); }
            }
        }
        finally { runtime.SetValue(null, previous); Directory.Delete(directory, true); }
    }

    private static void TestPlayerMetrics()
    {
        string directory = ReviewDirectory();
        string state = Path.Combine(directory, "state");
        try
        {
            File.WriteAllText(state + ".metrics0", "v1 100 42 2.630 0 31 1.800\n");
            File.WriteAllText(state + ".metrics1", "v1 101 43 9 9 9 9\n");
            string actual = (string)Call("ReadMpvMetrics", state, 42, 101L);
            Check(actual.Contains("+2.63 ms") && actual.Contains("解码 0 / 输出 31") && actual.Contains("1.80 s"), "计数、单位与 PID 归属");
            File.WriteAllText(state + ".metrics1", "v1 101 42 - - 0 -\n");
            string partial = (string)Call("ReadMpvMetrics", state, 42, 101L);
            Check(partial.Contains("A-V —") && partial.Contains("解码 — / 输出 0"), "缺失与真实零分开");
            File.WriteAllText(state + ".metrics1", "v1 101 42 20 99");
            Check(actual == (string)Call("ReadMpvMetrics", state, 42, 101L), "另一槽写入中仍可取完整样本");
            Check(((string)Call("ReadMpvMetrics", state, 42, 105L)).Contains("暂无"), "过期样本不冒充实时值");
            File.WriteAllText(state + ".metrics1", "v3 101 42 - - - - waiting - detached 2\n");
            Check((string)Call("ReadMpvMetrics", state, 42, 101L) == "mpv 已切换媒体", "切换后不再显示其他媒体计数");
        }
        finally { Directory.Delete(directory, true); }
    }
}
