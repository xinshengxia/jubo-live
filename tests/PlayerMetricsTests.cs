using System;
using System.IO;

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
            File.WriteAllText(path + ".playback0", "v2 42 3 retrying 1 400\n");
            Check((string)Call("ReadPlaybackPhase", args) == "retrying" && (bool)args[2],
                "退出前快速切入重试仍保留起播确认");
            args[1] = 43;
            Check(Call("ReadPlaybackPhase", args) == null && !(bool)args[2], "拒绝其他播放器身份的播放确认");
        }
        finally { Directory.Delete(directory, true); }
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
        }
        finally { Directory.Delete(directory, true); }
    }
}
