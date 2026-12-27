using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

internal static partial class HardeningTests
{
    private static void TestMultiWorkbench()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            WorkbenchShowPage(form, "sessions");
            object ui = form.Tag;
            Control button = WorkbenchFind(form, "workbenchMultiView");
            Check(button.Enabled, "无活动窗口时仍可从会话页恢复组合");
            form.GetType().GetMethod("InitializeDpi", ReviewInstance).Invoke(form, null);
            foreach (int dpi in new[] { 96, 144, 192, 96 })
            {
                SendTransition(form, dpi, new Size(760 * dpi / 96, 520 * dpi / 96));
                WorkbenchForceLayout(form);
                Check(button.Parent.ClientRectangle.Contains(button.Bounds), "多看入口留在小窗会话操作区 " + dpi);
                foreach (Control other in button.Parent.Controls)
                    if (other != button && WorkbenchLocallyVisible(other))
                        Check(!other.Bounds.IntersectsWith(button.Bounds), "多看入口避开相邻操作 " + dpi);
            }
            using (var menu = (ContextMenuStrip)LookupCall(ui, "MultiMenu"))
            {
                bool opened = false;
                foreach (ToolStripItem item in menu.Items)
                {
                    if (item is ToolStripSeparator) continue;
                    if (item.Text == "打开上次组合…")
                    {
                        opened = item.Enabled;
                        item.PerformClick();
                    }
                    else Check(!item.Enabled, "无确认播放的场次不可批量控制");
                }
                Check(opened && ((Control)LookupGet(ui, "status")).Text.Contains("先保存"), "组合不存在时给出下一步");
            }
            var pair = Call("ParseMultiGroup", "{\"version\":1,\"layout\":0,\"rooms\":["
                + "{\"room\":\"bili:1001\",\"player\":\"mpv\",\"quality\":\"best\"},"
                + "{\"room\":\"huya:demo\",\"player\":\"potplayer\",\"quality\":\"low\"}]}");
            var active = (System.Collections.IList)LookupGet(ui, "sessions");
            foreach (var room in new[] {"bili:1001", "huya:demo"})
            {
                object target = Call("Parse", room, "bili");
                LookupSet(target, "SessionId", Guid.NewGuid().ToString("N"));
                active.Add(NewWorkbenchSession(LookupType("PlaybackSession"), target, "mpv", false));
            }
            LookupCall(ui, "BeginMultiRestore", pair);
            Check(active.Count == 2 && LookupGet(ui, "restoring") == null && LookupGet(ui, "currentLaunch") == null,
                "已打开的房间不重复启动");
            Check(((Control)LookupGet(ui, "status")).Text.Contains("已处理 2"), "复用两场正在打开的直播");
            LookupSet(active[0], "PlaybackPhase", "detached");
            LookupCall(ui, "BeginMultiRestore", pair);
            Check(((Control)LookupGet(ui, "status")).Text.Contains("1 场未打开"), "切片后不复用旧房间，缺失播放器仅跳过该项");
        });
    }

    private static void TestMultiView()
    {
        foreach (var bounds in new[] {
            new Rectangle(-1921, 32, 1921, 1041), new Rectangle(1771, -401, 1081, 1841)
        })
        {
            foreach (int layout in new[] { 2, 4 })
            {
                long total = 0;
                var cells = new Rectangle[layout];
                for (int i = 0; i < layout; i++)
                {
                    var rect = (Rectangle)Call("MultiCell", bounds, layout, i);
                    Check(!rect.IsEmpty && bounds.Contains(rect), "多看窗口在工作区内");
                    for (int prior = 0; prior < i; prior++)
                        Check(!cells[prior].IntersectsWith(rect), "多看排列互不重叠");
                    total += (long)rect.Width * rect.Height;
                    cells[i] = rect;
                }
                Check(total == (long)bounds.Width * bounds.Height, "不丢弃奇数屏幕的边缘像素");
                Check(((Rectangle)Call("MultiCell", bounds, layout, layout)).IsEmpty, "拒绝超出网格的索引");
            }
        }
        Check(((Rectangle)Call("MultiCell", new Rectangle(0, 0, 100, 100), 4, 0)).IsEmpty, "过小工作区不移动窗口");
        Check((int)Call("MultiSlot", "economy") == 1 && (int)Call("MultiSlot", "resume") == 2
            && (int)Call("MultiSlot", "close") == 3, "声音、暂停与关闭互不覆盖");
        Check(FavoritesTransferFailure(delegate { Call("MultiSlot", "seek"); }) is ArgumentException, "拒绝未知命令");
        Check((long)Call("MultiGeneration", new object[] { null }) == 0L, "没有绑定播放器时拒绝控制");

        const string group = "{\"version\":1,\"layout\":2,\"rooms\":["
            + "{\"room\":\"bili:1001\",\"player\":\"mpv\",\"quality\":\"best\"},"
            + "{\"room\":\"huya:demo\",\"player\":\"potplayer\",\"quality\":\"low\"}]}";
        var parsed = Call("ParseMultiGroup", group);
        Check(parsed != null, "可读取含两个播放器的本地组合");
        foreach (var bad in new[] {
            group.Replace("huya:demo", "bili:1001"), group.Replace("huya:demo", "file:///test"),
            group.Replace("huya:demo", "huya:demo/../../"), group.Replace("mpv", "other"),
            group.Replace("best", "65535"), group.Replace("layout\":2", "layout\":99"),
            group.Replace("layout\":2", "layout\":\"2\""), group.Replace("layout\":2", "other\":2,\"layout\":2"),
            group.Replace("player\":\"mpv\"", "unknown\":\"value\",\"player\":\"mpv\""),
            group.Replace("version\":1", "version\":2"), new string(' ', 8193)
        })
            Check(FavoritesTransferFailure(delegate { Call("ParseMultiGroup", bad); }) != null, "拒绝异常组合");
        string dir = Path.Combine(Path.GetTempPath(), "live-multiview-" + Guid.NewGuid().ToString("N"));
        var field = hub.GetField("Favorites", Flags);
        var before = field.GetValue(null);
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "bookmarks.json");
            field.SetValue(null, path);
            string state = Path.Combine(dir, "synthetic");
            foreach (string phase in new[] { "loading", "playing", "retrying", "ended", "detached" })
            foreach (string sample in new[] { "waiting", "playing" })
            foreach (string mode in new[] { "running", "paused", "buffering", "detached" })
            {
                File.WriteAllText(state + ".playback0", "v2 101 7 " + phase + " 1 0\n");
                File.WriteAllText(state + ".metrics0", "v3 " + DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    + " 101 - - - - " + sample + " 1000 " + mode + " 2\n");
                bool allowed = phase == "playing" && sample == "playing" && mode != "detached";
                Check((long)Call("ActiveMultiGeneration", state, 101) == (allowed ? 2L : 0L),
                    "同时核对相位与播放采样 " + phase + "/" + sample + "/" + mode);
            }
            string combo = path + ".multi.json";
            Check((bool)Call("IsActiveFavoriteExportPath", combo), "导出收藏不能覆盖多看组合");
            Call("SaveMultiGroup", parsed);
            Check(Call("ReadMultiGroup", combo) != null && !File.Exists(path), "只写独立的组合文件");
            File.WriteAllText(combo, "damaged");
            Check(FavoritesTransferFailure(delegate { Call("SaveMultiGroup", parsed); }) != null
                && File.ReadAllText(combo) == "damaged", "保留已损坏的原文件");
        }
        finally
        {
            field.SetValue(null, before);
            File.Delete(Path.Combine(dir, "synthetic.playback0"));
            File.Delete(Path.Combine(dir, "synthetic.metrics0"));
            File.Delete(Path.Combine(dir, "bookmarks.json.multi.json"));
            Directory.Delete(dir);
        }
    }
}
