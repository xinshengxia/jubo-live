using System;
using System.Collections.Generic;
using System.Reflection;

internal static partial class HardeningTests
{
    private static void RegisterLauncherBadgeCases()
    {
        TestRunner.Add("启动器-开播标记", "限制启动频率、在途数及同一房间新鲜度", TestBadgeScheduler);
    }

    private static void TestBadgeScheduler()
    {
        Type type = DanmakuType("BadgeScheduler");
        MethodInfo start = type.GetMethod("TryStart", ReviewInstance), finish = type.GetMethod("Finish", ReviewInstance);
        object scheduler = Activator.CreateInstance(type, true);
        var rooms = new List<string> { "bili:101", "bili:101", "huya:102", "douyu:103", "douyin:104", "bili:105" };
        var visible = new HashSet<string>();
        DateTime now = new DateTime(2026, 9, 30, 20, 0, 0, DateTimeKind.Utc);
        Func<int, string> at = offset => (string)start.Invoke(scheduler, new object[] { rooms, visible, now.AddMilliseconds(offset) });
        Check(at(0) == "bili:101" && at(100) == null, "按候选顺序首次检查并限制全局启动频率");
        Check(at(150) == "huya:102" && at(300) == "douyu:103" && at(450) == "douyin:104",
            "已在途或达到平台速率的房间让出位置");
        Check(at(1000) == null, "四个在途房间时不会启动第五个");
        Check((bool)finish.Invoke(scheduler, new object[] { "bili:101", now, now.AddSeconds(1), false, false, true })
            && at(1000) == "bili:105", "完成释放在途名额且成功房间保持新鲜");
        rooms = new List<string> { "bili:101" };
        finish.Invoke(scheduler, new object[] { "bili:105", now.AddSeconds(1), now.AddSeconds(2), false, false, true });
        Check(at(120000) == null && at(121000) == "bili:101", "成功结果在完成满两分钟后允许重查");
    }
}
