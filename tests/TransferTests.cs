using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Linq;

internal static partial class HardeningTests
{
    private static object TransferScopeValue(int flags)
    { return Enum.ToObject(hub.GetNestedType("TransferScope", BindingFlags.NonPublic), flags); }

    private static void TestPortableTransfer()
    {
        string dir = ReviewDirectory();
        var field = hub.GetField("Favorites", ReviewStatic);
        var history = hub.GetField("History", ReviewStatic);
        object previous = field.GetValue(null), previousHistory = history.GetValue(null);
        try
        {
            string path = Path.Combine(dir, "favorites.json"), recent = Path.Combine(dir, "history.json");
            field.SetValue(null, path);
            history.SetValue(null, recent);
            string input = File.ReadAllText(Path.Combine(SourceRoot, "tests", "fixtures", "transfer-v1.json"));
            string cross = Path.Combine(dir, "out.json");
            var plan = Call("PreviewTransfer", input);
            Check(!File.Exists(path) && !File.Exists(recent) && !File.Exists(path + ".rooms.json"), "仅预览不写入任何收藏或偏好");
            Check((int)LookupGet(plan, "Added") == 4, "四平台同房号互相独立");
            Call("CommitTransfer", plan, TransferScopeValue(0));
            Check(File.Exists(path) && !File.Exists(path + ".rooms.json"), "未选偏好时只转入收藏");
            var again = Call("PreviewTransfer", input);
            Check((int)LookupGet(again, "Same") == 4, "相同项不计作覆盖");
            Call("CommitTransfer", again, TransferScopeValue(7));
            Check(File.Exists(path + ".rooms.json"), "中断后可只补交偏好");
            Check(FavoritesTransferFailure(delegate {Call("CommitTransfer", again, TransferScopeValue(7));}) is InvalidOperationException,
                "其他窗口修改偏好后旧预览不得提交");
            var read = new JavaScriptSerializer();
            string prefs = File.ReadAllText(path + ".rooms.json");
            var state = read.Deserialize<Dictionary<string, object>>(prefs);
            var rows = (Dictionary<string,object>)state["rooms"];
            var bili = (Dictionary<string,object>)rows["bili:81001"];
            bili.Add("device","wasapi/{00000000-0000-0000-0000-000000000000}");
            File.WriteAllText(path+".rooms.json", read.Serialize(state));
            Call("ExportTransfer", cross, TransferScopeValue(7));
            string exported = File.ReadAllText(cross);
            Check(!exported.Contains("device") && !exported.Contains("wasapi") && !exported.Contains("history"), "迁移不会导出本机设备和历史");
            var result = read.Deserialize<Dictionary<string,object>>(exported);
            var actual = (Dictionary<string,object>)result["rooms"];
            var expected = (Dictionary<string,object>)read.Deserialize<Dictionary<string,object>>(input)["rooms"];
            foreach (string room in expected.Keys)
            {
                var wanted = (Dictionary<string,object>)expected[room];
                var found = (Dictionary<string,object>)actual[room];
                Check(wanted.Count == found.Count && wanted.All(p => found.ContainsKey(p.Key) && object.Equals(found[p.Key], p.Value)), "统一字段往返 " + room);
            }
            var selective = Call("PreviewTransfer", input.Replace("音乐", "新分组"));
            Call("CommitTransfer", selective, TransferScopeValue(1));
            string kept = File.ReadAllText(path+".rooms.json");
            Check(kept.Contains("wasapi") && kept.Contains("新分组"), "选择性迁移不清空设备");
            string mixed = "{\"favorites\":[{\"name\":\"旧\",\"room\":\"123\"},{\"name\":\"新\",\"room\":\"123\"}],\"history\":[{\"name\":\"示例\",\"target\":{\"platform\":\"bili\",\"room\":\"321\"}}]}";
            var pending = Call("PreviewTransfer", mixed);
            Check((int)LookupGet(pending,"Duplicate")==1, "重复房间单独计数");
            Call("CommitTransfer", pending, TransferScopeValue(0));
            Check(!File.Exists(recent), "默认不合并历史");
            Check(FavoritesTransferFailure(delegate {Call("CommitTransfer", pending, TransferScopeValue(0));}) is InvalidOperationException,"其他窗口收藏变化令旧预览失效");
            Call("CommitTransfer", Call("PreviewTransfer", mixed), TransferScopeValue(8));
            Check(File.ReadAllText(recent).Contains("示例"), "仅显式勾选才会写入历史");
            foreach (var bad in new[]{input.Replace("\"version\": 1","\"version\": 3"),input.Replace("\"high\"", "\"unknown\""),input.Replace("\"group\"", "\"device\"")})
                Check(FavoritesTransferFailure(delegate{Call("PreviewTransfer",bad);}) is InvalidDataException, "不支持的迁移数据在确认前拒绝");
        }
        finally { field.SetValue(null,previous); history.SetValue(null,previousHistory); Directory.Delete(dir,true); }
    }

    private static void TestSafeFeedback()
    {
        var rowType = hub.GetNestedType("PlaybackSession", BindingFlags.NonPublic);
        var row = Activator.CreateInstance(rowType, true);
        LookupSet(row, "Target", Call("Parse", "bili:987654321", "bili"));
        LookupSet(row, "Player", "mpv");
        LookupSet(row, "DisplayState", "Private title");
        LookupSet(row, "PlaybackPhase", "https://example.invalid/private-error");
        LookupSet(row, "PlayerExecutable", "private-program");
        var launcher = hub.GetNestedType("LauncherUi", BindingFlags.NonPublic);
        string safe = (string)launcher.GetMethod("SafeSummary", ReviewStatic).Invoke(null, new object[] { row });
        Check(safe.Contains("mpv") && safe.Contains("聚播") && !safe.Contains("987654321")
            && !safe.Contains("Private") && !safe.Contains("private") && !safe.Contains("https"), "反馈摘要不包含房间号、标题、地址和程序路径");
    }

    private static void TestFavoriteUndo()
    {
        string dir=ReviewDirectory();
        var field=hub.GetField("Favorites", ReviewStatic);
        object original=field.GetValue(null);
        try
        {
            string path=Path.Combine(dir,"favorites.json");
            field.SetValue(null,path);
            var undoType=hub.GetNestedType("FavoriteUndo", BindingFlags.NonPublic);
            var undo=Activator.CreateInstance(undoType,ReviewInstance,null,new object[]{ FavoritesList("示例","123"), "bili:123" },null);
            var restore=undoType.GetMethod("Restore", ReviewInstance);
            Check(FavoritesTransferFailure(delegate{restore.Invoke(undo,null);}) is InvalidOperationException,"不可撤销未提交的删除");
            ((Stopwatch)LookupGet(undo,"Age")).Start();
            restore.Invoke(undo,null);
            Check(File.ReadAllText(path).Contains("示例"),"可撤销最近的收藏删除");
            File.WriteAllText(path,ExportFavorites(FavoritesList("后来名称","123")));
            Check(FavoritesTransferFailure(delegate{restore.Invoke(undo,null);}) is InvalidOperationException && File.ReadAllText(path).Contains("后来名称"),"已重新收藏时不覆盖新名称");
        }
        finally {field.SetValue(null,original); Directory.Delete(dir,true);}
    }
}
