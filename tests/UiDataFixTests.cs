using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal static partial class HardeningTests
{
    private static void RegisterUiDataFixCases()
    {
        TestRunner.Add("界面与数据", "播放器路径写入保留无法解析的原文件及未知键", TestUiDataPathConfig);
        TestRunner.Add("界面与数据", "收藏备份读取最新磁盘快照，覆盖失败保留原文件", TestUiDataFavoriteExport);
        TestRunner.Add("界面与数据", "收藏导出不能覆盖各平台登录文件与旁文件", TestUiDataFavoriteExportDestinations);
        TestRunner.Add("界面与数据", "历史保留事件时间、跨年排序及旧格式原顺序", TestUiDataHistoryClock);
        TestRunner.Add("界面与数据", "房态限速和失败重试下首次检查仍可遍历队尾", TestUiDataBadgeFairness);
        TestRunner.Add("界面与数据", "DPI 窗口四边约束适用于负坐标目标工作区", TestUiDataFitBounds);
        TestRunner.Add("界面与数据", "辅助播放对象重排后仍绑定同一房间，删除后失效", TestUiDataAccessibleRoom);
        TestRunner.Add("界面与数据", "主按钮普通交互态的文字颜色对比度", TestUiDataAccentContrast);
    }

    private static void TestUiDataPathConfig()
    {
        string directory = ReviewDirectory();
        FieldInfo field = hub.GetField("PathConfigFile", ReviewStatic);
        var paths = (Dictionary<string, string>)hub.GetField("PathConfigValues", ReviewStatic).GetValue(null);
        object originalPath = field.GetValue(null);
        string previous;
        bool hadPath = paths.TryGetValue("mpv", out previous);
        try
        {
            string path = Path.Combine(directory, "settings.json"), player = Path.Combine(directory, "mpv.exe");
            File.WriteAllBytes(player, new byte[0]);
            field.SetValue(null, path);
            byte[] original = System.Text.Encoding.UTF8.GetBytes("{格式有损坏");
            File.WriteAllBytes(path, original);
            object[] arguments = { "mpv", player, null };
            MethodInfo save = hub.GetMethod("SaveToolPath", ReviewStatic);
            Check(!(bool)save.Invoke(null, arguments), "坏配置保存返回失败");
            Check(Convert.ToBase64String(File.ReadAllBytes(path)) == Convert.ToBase64String(original), "坏配置字节完整保留");
            File.WriteAllText(path, "{\"unknown\":{\"enabled\":true},\"MPV\":\"old.exe\"}");
            Check((bool)save.Invoke(null, arguments), "有效配置可保存");
            string json = File.ReadAllText(path);
            Check(json.Contains("\"unknown\":{\"enabled\":true}") && !json.Contains("old.exe")
                && json.Contains("mpv.exe"), "保留未知嵌套值，统一更新同一个工具键");
        }
        finally
        {
            field.SetValue(null, originalPath);
            if (hadPath) paths["mpv"] = previous; else paths.Remove("mpv");
            Directory.Delete(directory, true);
        }
    }

    private static void TestUiDataFavoriteExport()
    {
        string directory = ReviewDirectory();
        FieldInfo field = hub.GetField("Favorites", Flags);
        object old = field.GetValue(null);
        try
        {
            string source = Path.Combine(directory, "favorites.json"), backup = Path.Combine(directory, "backup.json");
            field.SetValue(null, source);
            File.WriteAllText(source, "{\"旧快照\":\"101\"}");
            var stale = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            File.WriteAllText(source, "{\"旧快照\":\"101\",\"另一实例新增\":\"102\"}");
            Check((int)Call("ExportFavoritesFile", backup) == 2 && stale.Count == 1
                && File.ReadAllText(backup).Contains("另一实例新增"), "导出包括旧窗口尚未读取的新收藏");
            string previous = File.ReadAllText(backup);
            File.WriteAllText(source, "{\"另一实例新增\":\"103\"}");
            bool failed = false;
            using (File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { Call("ExportFavoritesFile", backup); }
                catch (TargetInvocationException ex) { failed = ex.InnerException is IOException; }
            }
            Check(failed && File.ReadAllText(backup) == previous, "备份被占用时保留原内容");
            failed = false;
            try { Call("ExportFavoritesFile", source); }
            catch (TargetInvocationException ex) { failed = ex.InnerException is IOException; }
            Check(failed && File.ReadAllText(source).Contains("103"), "导出不能覆盖活动的收藏源文件");
        }
        finally { field.SetValue(null, old); Directory.Delete(directory, true); }
    }

    private static void TestUiDataFavoriteExportDestinations()
    {
        string directory = ReviewDirectory();
        FieldInfo favorites = hub.GetField("Favorites", Flags), runtime = hub.GetField("RuntimeDir", Flags),
            cookie = hub.GetField("Cookie", Flags);
        object savedFavorites = favorites.GetValue(null), savedRuntime = runtime.GetValue(null), savedCookie = cookie.GetValue(null);
        try
        {
            string source = Path.Combine(directory, "favorites.json");
            favorites.SetValue(null, source);
            runtime.SetValue(null, directory);
            cookie.SetValue(null, Path.Combine(directory, "custom-bili.txt"));
            File.WriteAllText(source, "{\"示例\":\"123\"}");
            foreach (string name in new[] { "custom-bili.txt", "douyu-cookies.txt", "huya-cookies.txt", "douyin-cookies.txt" })
            foreach (string suffix in new[] { "", ".json" })
            {
                string target = Path.Combine(directory, name + suffix);
                File.WriteAllText(target, "原内容");
                bool blocked = false;
                try { Call("ExportFavoritesFile", Path.Combine(directory, ".", name.ToUpperInvariant() + suffix)); }
                catch (TargetInvocationException ex) { blocked = ex.InnerException is IOException; }
                Check(blocked && File.ReadAllText(target) == "原内容", "保护 " + name + suffix);
            }
            string unrelated = Path.Combine(directory, "settings.json");
            Check((int)Call("ExportFavoritesFile", unrelated) == 1 && File.ReadAllText(unrelated).Contains("示例"),
                "仅保护实际配置路径，允许另外目录的同名文件");
            string custom = Path.Combine(directory, "library");
            File.Copy(source, custom);
            favorites.SetValue(null, custom);
            Check((int)Call("ExportFavoritesFile", custom + ".json") == 1 && File.ReadAllText(custom) == File.ReadAllText(source),
                "自定义无扩展名的收藏与同名 JSON 备份可并存");
        }
        finally
        {
            favorites.SetValue(null, savedFavorites);
            runtime.SetValue(null, savedRuntime);
            cookie.SetValue(null, savedCookie);
            Directory.Delete(directory, true);
        }
    }

    private static void TestUiDataHistoryClock()
    {
        string directory = ReviewDirectory();
        FieldInfo field = hub.GetField("History", Flags);
        object old = field.GetValue(null);
        try
        {
            string path = Path.Combine(directory, "history.json");
            field.SetValue(null, path);
            File.WriteAllText(path, "{\"bili\":[{\"Room\":\"104\",\"At\":\"01-01 00:01\"},{\"Room\":\"105\",\"At\":\"12-31 23:55\"}]}");
            DateTime prior = new DateTime(2025, 12, 31, 23, 59, 59, DateTimeKind.Utc);
            DateTime next = prior.AddSeconds(1);
            object older = Call("LoadHistory"), newer = Call("LoadHistory");
            object oldEvent = Call("CreateHistoryEntry", "101", "旧名称", prior);
            object newEvent = Call("CreateHistoryEntry", "101", "新名称", next);
            object sameTime = Call("CreateHistoryEntry", "102", "同刻第二条", next);
            Call("UpsertHistory", older, "bili", oldEvent);
            Call("UpsertHistory", newer, "bili", newEvent);
            Call("UpsertHistory", newer, "bili", sameTime);
            Check((bool)Call("SaveHistory", newer) && (bool)Call("SaveHistory", older), "跨年历史可逆序落盘");
            var list = (IList)((IDictionary)Call("LoadHistory"))["bili"];
            Check((string)LookupGet(list[0], "Room") == "102" && (string)LookupGet(list[1], "Name") == "新名称"
                && (long)LookupGet(list[1], "AtUtcTicks") == next.Ticks, "迟到的旧会话不会替换新时间，同刻稳定排序");
            Check((int)Call("CompareHistory", newEvent, oldEvent) < 0 && (string)LookupGet(list[2], "Room") == "104"
                && (string)LookupGet(list[3], "Room") == "105", "跨年按 UTC 事件排序，遗留项保持原序");
        }
        finally { field.SetValue(null, old); Directory.Delete(directory, true); }
    }

    private static void TestUiDataBadgeFairness()
    {
        Type type = DanmakuType("BadgeScheduler");
        object scheduler = Activator.CreateInstance(type, true);
        MethodInfo start = type.GetMethod("TryStart", ReviewInstance), finish = type.GetMethod("Finish", ReviewInstance);
        var keys = new List<string>();
        for (int i = 0; i < 100; i++) keys.Add("bili:" + (100 + i));
        var seen = new HashSet<string>();
        var visible = new HashSet<string> { keys[99] };
        var pending = new List<Tuple<string, DateTime>>();
        DateTime clock = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        int max = 0;
        for (int i = 0; i < 360 && seen.Count < 100; i++, clock = clock.AddMilliseconds(250))
        {
            for (int j = pending.Count - 1; j >= 0; j--)
            {
                var request = pending[j];
                if (clock - request.Item2 < TimeSpan.FromSeconds(2.5)) continue;
                finish.Invoke(scheduler, new object[] { request.Item1, request.Item2, clock, true, false, true });
                pending.RemoveAt(j);
            }
            string key = (string)start.Invoke(scheduler, new object[] { keys, visible, clock });
            if (i == 0) Check(key == keys[99], "优先检查当前可见且从未检查的房间");
            if (key == null) continue;
            seen.Add(key);
            pending.Add(Tuple.Create(key, clock));
            max = Math.Max(max, pending.Count);
        }
        Check(seen.Count == 100 && max <= 4, "全部持续失败时 90 秒内每个房间仍获得首次检查");
        scheduler = Activator.CreateInstance(type, true);
        string first = (string)start.Invoke(scheduler, new object[] { keys, visible, clock });
        finish.Invoke(scheduler, new object[] { first, clock, clock.AddSeconds(1), true, true, true });
        keys.Add("huya:200");
        string other = (string)start.Invoke(scheduler, new object[] { keys, visible, clock.AddSeconds(1) });
        Check(other == "huya:200" && !(bool)finish.Invoke(scheduler, new object[] { other, clock.AddSeconds(1),
            clock.AddSeconds(2), false, false, false }), "单平台限流不阻塞其他平台，旧页面结果被丢弃");
    }

    private static void TestUiDataFitBounds()
    {
        Type type = DanmakuType("DpiForm");
        MethodInfo fit = type.GetMethod("FitWindowBounds", ReviewStatic);
        var work = new Rectangle(-1920, 48, 1920, 1032);
        var requested = new Rectangle(-50, -100, 2480, 1440);
        Check((Rectangle)fit.Invoke(null, new object[] { requested, work }) == work, "大窗口四边夹到负坐标目标显示器");
        requested = new Rectangle(-80, 930, 640, 480);
        Check((Rectangle)fit.Invoke(null, new object[] { requested, work }) == new Rectangle(-640, 600, 640, 480),
            "小窗口保持用户宽高并避让任务栏");
    }

    private static void TestUiDataAccessibleRoom()
    {
        Exception failure = null;
        var thread = new Thread(delegate()
        {
            try
            {
                Type type = DanmakuType("WorkbenchRoomBrowser"), rowType = DanmakuType("WorkbenchRoomItem");
                using (Control browser = (Control)Activator.CreateInstance(type))
                {
                    var rows = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowType));
                    object first = Activator.CreateInstance(rowType), second = Activator.CreateInstance(rowType);
                    rowType.GetField("Key", ReviewInstance).SetValue(first, "bili:101");
                    rowType.GetField("Key", ReviewInstance).SetValue(second, "bili:102");
                    rowType.GetField("Name", ReviewInstance).SetValue(first, "合成 A");
                    rowType.GetField("Name", ReviewInstance).SetValue(second, "合成 B");
                    rows.Add(first); rows.Add(second);
                    MethodInfo set = type.GetMethod("SetItems");
                    set.Invoke(browser, new object[] { rows });
                    AccessibleObject before = browser.AccessibilityObject.GetChild(0).GetChild(1);
                    string opened = null;
                    type.GetEvent("OpenRequested").AddEventHandler(browser, (Action<string, string>)((room, player) => opened = room + "/" + player));
                    rows.Clear(); rows.Add(second); rows.Add(first);
                    set.Invoke(browser, new object[] { rows });
                    before.DoDefaultAction();
                    Check(opened == "bili:101/potplayer" && before.Name.Contains("合成 A")
                        && (before.State & (AccessibleStates.Focused | AccessibleStates.Selected)) == 0, "重排后辅助子操作的身份与焦点正确");
                    rows.Remove(first);
                    set.Invoke(browser, new object[] { rows });
                    rows.Add(first);
                    set.Invoke(browser, new object[] { rows });
                    opened = null;
                    before.DoDefaultAction();
                    Check(opened == null && (before.State & AccessibleStates.Unavailable) != 0, "删除后即便重新加入也不复用旧对象");
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Check(thread.Join(10000), "房间辅助对象隐藏夹具结束");
        if (failure != null) throw failure;
    }

    private static double UiDataLuminance(Color color)
    {
        Func<byte, double> linear = value => {
            double channel = value / 255.0;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + .055) / 1.055, 2.4);
        };
        return .2126 * linear(color.R) + .7152 * linear(color.G) + .0722 * linear(color.B);
    }

    private static void TestUiDataAccentContrast()
    {
        Type type = DanmakuType("ModernTheme");
        foreach (bool dark in new[] { false, true })
        {
            Color foreground = (Color)type.GetField(dark ? "DOnAccent" : "LOnAccent", ReviewStatic).GetValue(null);
            double front = UiDataLuminance(foreground);
            foreach (string state in new[] { "Accent", "AccentHover", "AccentPressed" })
            {
                Color background = (Color)type.GetField((dark ? "D" : "L") + state, ReviewStatic).GetValue(null);
                double back = UiDataLuminance(background);
                Check((Math.Max(front, back) + .05) / (Math.Min(front, back) + .05) >= 4.5,
                    "主按钮文字达到 4.5:1 " + (dark ? "深色 " : "浅色 ") + state);
            }
        }
    }
}
