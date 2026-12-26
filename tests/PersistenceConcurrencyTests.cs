using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

internal static partial class HardeningTests
{
    private static void RegisterPersistenceConcurrencyCases(string launcher, string self)
    {
        TestRunner.Add("持久化", "多窗口收藏合并不丢新增、改名与删除", TestConcurrentFavorites);
        TestRunner.Add("持久化", "多窗口历史合并与最近记录限额", TestConcurrentHistory);
        TestRunner.Add("持久化", "双进程收藏与历史保存互斥", delegate { TestPersistenceProcesses(launcher, self); });
        TestRunner.Add("持久化", "连续新增收藏的备份互不覆盖", TestLookupBackupUniqueness);
        TestRunner.Add("持久化", "两个查找窗口并发收藏同一房间只新增一次", TestLookupAddOnce);
        TestRunner.Add("持久化", "读取收藏和历史不阻止另一窗口原子保存", TestLibraryReaderSharing);
    }

    private static bool FavoriteHas(List<KeyValuePair<string, string>> entries, string room, string name)
    {
        foreach (var entry in entries)
        {
            object target = Call("Parse", entry.Value, "bili");
            if (target != null && (string)LookupGet(target, "Platform") == "bili"
                && (string)LookupGet(target, "Room") == room && entry.Key == name) return true;
        }
        return false;
    }

    private static void TestLookupBackupUniqueness()
    {
        string dir = ReviewDirectory(); FieldInfo field = hub.GetField("Favorites", Flags); object old = field.GetValue(null);
        try
        {
            string path = Path.Combine(dir, "favorites.json"); field.SetValue(null, path); File.WriteAllText(path, "[]");
            var favorites = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            for (int i = 0; i < 50; i++) LookupFavoriteForTest(favorites, (1000 + i).ToString(), "synthetic favorite " + i);
            string[] backups = Directory.GetFiles(dir, "*.bak");
            Check(backups.Length == 50 && File.ReadAllText(backups[0]).Length > 0, "快速连续保存为每次操作保留独立备份");
            Check(((List<KeyValuePair<string, string>>)Call("LoadFavorites")).Count == 50, "备份文件名冲突不会中断新增收藏");
        }
        finally { field.SetValue(null, old); Directory.Delete(dir, true); }
    }

    private static void TestLibraryReaderSharing()
    {
        string directory = ReviewDirectory();
        try
        {
            string file = Path.Combine(directory, "library.json");
            File.WriteAllText(file, "{\"旧\":\"1\"}");
            using (var reader = new StreamReader((Stream)Call("OpenLibrarySnapshot", file)))
            {
                Call("AtomicWriteAllText", file, "{\"新\":\"2\"}");
                Check(reader.ReadToEnd() == "{\"旧\":\"1\"}" && File.ReadAllText(file) == "{\"新\":\"2\"}",
                    "已有读取保持原快照，新读取获得完整新内容");
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void TestLookupAddOnce()
    {
        string dir = ReviewDirectory(); FieldInfo field = hub.GetField("Favorites", Flags); object old = field.GetValue(null);
        try
        {
            string path = Path.Combine(dir, "favorites.json");
            field.SetValue(null, path);
            const string original = "[{\"name\":\"旧版记录\",\"room\":\"unknown:1\",\"extra\":\"保留\"}]";
            File.WriteAllText(path, original);
            var first = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            var second = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            object candidate = LookupCandidate("bili", "123", "456");
            LookupSet(candidate, "verification", "verified"); LookupSet(candidate, "user_confirmed", true);
            var a = System.Threading.Tasks.Task.Run(() => (bool)Call("SaveLookupFavorite", candidate, "名称甲", first));
            var b = System.Threading.Tasks.Task.Run(() => (bool)Call("SaveLookupFavorite", candidate, "名称乙", second));
            System.Threading.Tasks.Task.WaitAll(a, b);
            string winner = a.Result ? "名称甲" : "名称乙";
            Check(a.Result != b.Result && first.Count == 1 && second.Count == 1
                && first[0].Key == winner && second[0].Key == winner,
                "同房间只有先写入者成功，另一个窗口获取实际名称");
            string[] backups = Directory.GetFiles(dir, "*.bak");
            Check(backups.Length == 1 && File.ReadAllText(backups[0]) == original
                && File.ReadAllText(path).Contains("保留") && File.ReadAllText(path).Contains(winner),
                "不做重复备份，完整保存旧版记录和新增前的原件");
            File.WriteAllText(path, "[]");
            Check((bool)Call("SaveLookupFavorite", candidate, "重新收藏", first) && first[0].Key == "重新收藏",
                "其他窗口删除后可从旧快照重新收藏");
        }
        finally { field.SetValue(null, old); Directory.Delete(dir, true); }
    }

    private static void LookupFavoriteForTest(List<KeyValuePair<string, string>> entries, string room, string name)
    {
        object candidate = LookupCandidate("bili", room, room);
        LookupSet(candidate, "verification", "verified"); LookupSet(candidate, "user_confirmed", true);
        Check((bool)Call("SaveLookupFavorite", candidate, name, entries), "核验收藏保存成功：" + room);
    }

    private static void TestConcurrentFavorites()
    {
        string dir = ReviewDirectory(); FieldInfo field = hub.GetField("Favorites", Flags); object old = field.GetValue(null);
        try
        {
            string path = Path.Combine(dir, "favorites.json"); field.SetValue(null, path); File.WriteAllText(path, "[]");
            var first = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            var second = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            LookupFavoriteForTest(first, "101", "窗口A"); LookupFavoriteForTest(second, "102", "窗口B");
            var saved = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            Check(FavoriteHas(saved, "101", "窗口A") && FavoriteHas(saved, "102", "窗口B"),
                "两个旧快照顺序新增收藏后保留双方记录");

            var rename = (List<KeyValuePair<string, string>>)Call("CreateFavoritesUpdate", second);
            rename.RemoveAll(delegate(KeyValuePair<string, string> e) { return e.Value == "bili:101"; });
            rename.Add(new KeyValuePair<string, string>("新名称", "bili:101")); Call("SaveFavorites", rename);
            LookupFavoriteForTest(first, "103", "另一个新增");
            saved = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            Check(FavoriteHas(saved, "101", "新名称"), "旧窗口新增其它房间不会撤销另一个窗口的改名");

            var sameName = (List<KeyValuePair<string, string>>)Call("CreateFavoritesUpdate", second);
            Call("MarkFavoriteChanged", sameName, "bili:101"); Call("SaveFavorites", sameName);
            saved = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            Check(FavoriteHas(saved, "101", "窗口A"), "显式保存同一房间的旧名称仍按最后保存生效");

            var deletion = (List<KeyValuePair<string, string>>)Call("CreateFavoritesUpdate", first);
            deletion.RemoveAll(delegate(KeyValuePair<string, string> e) { return (string)LookupGet(Call("Parse", e.Value, "bili"), "Room") == "101"; });
            Call("SaveFavorites", deletion);
            LookupFavoriteForTest(second, "104", "删除后的新增");
            saved = (List<KeyValuePair<string, string>>)Call("LoadFavorites");
            Check(!FavoriteHas(saved, "101", "新名称") && !FavoriteHas(saved, "101", "窗口A")
                && FavoriteHas(saved, "102", "窗口B") && FavoriteHas(saved, "103", "另一个新增")
                && FavoriteHas(saved, "104", "删除后的新增"), "删除只作用选中房间，旧快照不会复活已删除收藏");
            Check(second.Count == saved.Count, "保存后的窗口快照更新为磁盘合并结果");
        }
        finally { field.SetValue(null, old); Directory.Delete(dir, true); }
    }

    private static void TestConcurrentHistory()
    {
        string dir = ReviewDirectory(); FieldInfo field = hub.GetField("History", Flags); object old = field.GetValue(null);
        try
        {
            string path = Path.Combine(dir, "history.json"); field.SetValue(null, path);
            File.WriteAllText(path, "{\"bili\":[{\"Room\":\"100\",\"Name\":\"原历史\"}]}");
            object first = Call("LoadHistory"), second = Call("LoadHistory");
            Call("AddHistory", first, Call("Parse", "bili:101", "bili"), "窗口A");
            Check((bool)Call("SaveHistory", first), "窗口A保存历史");
            Call("AddHistory", second, Call("Parse", "bili:102", "bili"), "窗口B");
            Check((bool)Call("SaveHistory", second), "窗口B保存历史");
            IList entries = (IList)((IDictionary)Call("LoadHistory"))["bili"];
            Check(entries.Count == 3 && (string)LookupGet(entries[0], "Room") == "102"
                && (string)LookupGet(entries[1], "Room") == "101" && (string)LookupGet(entries[2], "Room") == "100",
                "两个旧历史快照保存后按保存先后保留双方及原记录");
            for (int room = 200; room < 220; room++)
                Call("AddHistory", first, Call("Parse", "bili:" + room, "bili"), "连续播放");
            Check((bool)Call("SaveHistory", first), "批量本次记录合并保存成功");
            entries = (IList)((IDictionary)Call("LoadHistory"))["bili"];
            Check(entries.Count == 15 && (string)LookupGet(entries[0], "Room") == "219"
                && (string)LookupGet(entries[14], "Room") == "205", "合并仍保留最近十五条且顺序正确");
        }
        finally { field.SetValue(null, old); Directory.Delete(dir, true); }
    }

    private static int RunPersistenceWriter(string[] args)
    {
        try
        {
            hub = Assembly.LoadFrom(args[1]).GetType("LiveHub", true);
            string kind = args[2], path = args[3], room = args[4];
            object snapshot = null;
            if (kind == "tools") hub.GetField("PathConfigFile", ReviewStatic).SetValue(null, path);
            else
            {
                hub.GetField(kind == "favorites" ? "Favorites" : "History", Flags).SetValue(null, path);
                snapshot = Call(kind == "favorites" ? "LoadFavorites" : "LoadHistory");
            }
            File.WriteAllText(args[5], "ready"); Stopwatch clock = Stopwatch.StartNew();
            while (!File.Exists(args[6]) && clock.ElapsedMilliseconds < 10000) Thread.Sleep(10);
            if (!File.Exists(args[6])) return 2;
            if (kind == "tools")
            {
                string player = Path.Combine(Path.GetDirectoryName(path), room + ".exe");
                File.WriteAllBytes(player, new byte[0]);
                if (!(bool)hub.GetMethod("SaveToolPath", ReviewStatic).Invoke(null,
                    new object[] { room == "101" ? "mpv" : "potplayer", player, null })) return 3;
            }
            else if (kind == "favorites")
            {
                ((List<KeyValuePair<string, string>>)snapshot).Add(new KeyValuePair<string, string>(room, "bili:" + room));
                Call("SaveFavorites", snapshot);
            }
            else
            {
                Call("AddHistory", snapshot, Call("Parse", "bili:" + room, "bili"), room);
                if (!(bool)Call("SaveHistory", snapshot)) return 3;
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 4; }
    }

    private static void TestPersistenceProcesses(string launcher, string self)
    {
        string dir = ReviewDirectory();
        try
        {
            foreach (string kind in new[] { "favorites", "history", "tools" })
            {
                string path = Path.Combine(dir, kind + ".json"), go = Path.Combine(dir, kind + ".go");
                File.WriteAllText(path, kind == "favorites" ? "[]" : kind == "tools" ? "{\"other\":true}" : "{}");
                string readyA = path + ".a", readyB = path + ".b";
                string common = "--persistence-writer " + (string)Call("QuoteWindowsArg", launcher) + " " + kind
                    + " " + (string)Call("QuoteWindowsArg", path);
                using (Process a = Process.Start(new ProcessStartInfo(self, common + " 101 " + (string)Call("QuoteWindowsArg", readyA)
                    + " " + (string)Call("QuoteWindowsArg", go)) { UseShellExecute = false, CreateNoWindow = true }))
                using (Process b = Process.Start(new ProcessStartInfo(self, common + " 102 " + (string)Call("QuoteWindowsArg", readyB)
                    + " " + (string)Call("QuoteWindowsArg", go)) { UseShellExecute = false, CreateNoWindow = true }))
                {
                    Stopwatch clock = Stopwatch.StartNew();
                    while ((!File.Exists(readyA) || !File.Exists(readyB)) && clock.ElapsedMilliseconds < 5000) Thread.Sleep(10);
                    bool ready = File.Exists(readyA) && File.Exists(readyB); File.WriteAllText(go, "go");
                    Check(a.WaitForExit(8000) && b.WaitForExit(8000) && ready && a.ExitCode == 0 && b.ExitCode == 0,
                        kind + " 两个独立进程从同一快照并发保存成功");
                }
                string json = File.ReadAllText(path);
                Check(json.Contains("101") && json.Contains("102"), kind + " 并发保存保留双方记录");
                if (kind == "tools")
                    Check(json.Contains("\"mpv\"") && json.Contains("\"potplayer\"") && json.Contains("\"other\":true"),
                        "跨进程播放器路径保存保留双方字段及未知键");
            }
        }
        finally { Directory.Delete(dir, true); }
    }
}
