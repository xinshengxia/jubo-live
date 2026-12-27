using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

internal static partial class HardeningTests
{
    private static void RegisterLauncherFlowCases()
    {
        TestRunner.Add("主窗流程", "窄窗最近播放和侧栏标题完整显示", TestLauncherRecentHeading);
        TestRunner.Add("主窗流程", "收藏翻页后清除原房间状态提示", TestLauncherScrollHints);
        TestRunner.Add("主窗流程", "重播等待不报起播超时且迟到确认替换旧提示", TestLauncherPlaybackWait);
        TestRunner.Add("主窗流程", "同步播放与弹幕快捷设置不回写原文件", TestLauncherSharedPreferences);
        TestRunner.Add("主窗流程", "重启时先按真实播放时间排序再限制最近十五条", TestLauncherRecentAfterRestart);
        TestRunner.Add("主窗流程", "旧收藏重复房间不误改也不复活", TestLauncherLegacyDuplicateSnapshot);
        TestRunner.Add("主窗流程", "快速点选共享头像请求并发上限", TestLauncherAvatarQuota);
        TestRunner.Add("主窗流程", "长收藏只解码可见头像", TestLauncherAvatarViewport);
        TestRunner.Add("主窗流程", "旧收藏名称与结构化字段同名", TestLauncherLegacyMapAliases);
        TestRunner.Add("主窗流程", "空会话提示随第一行出现与移除切换", TestLauncherSessionsEmpty);
        TestRunner.Add("主窗流程", "切换媒体后隔离会话操作和历史记录", TestLauncherDetachedMedia);
        TestRunner.Add("主窗流程", "播放器选择期间保留停止操作并拦住重复播放", TestLauncherPickerBusy);
        TestRunner.Add("主窗流程", "并行取消与停止中重选房间不干扰当前操作", TestLauncherActionArbitration);
        TestRunner.Add("主窗流程", "房间双击遇上排序也不误开或重复播放", TestLauncherRoomClickIdentity);
        TestRunner.Add("主窗流程", "首页首帧立即恢复最近播放", TestLauncherInitialHistory);
        TestRunner.Add("主窗流程", "取消安装后忽略迟到的下载进度", TestLauncherUpdateCancellation);
    }

    private static void TestLauncherUpdateCancellation()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            string request = ReviewDirectory();
            try
            {
                File.WriteAllText(Path.Combine(request, "cancel"), "cancel");
                LookupSet(form.Tag, "installingUpdate", true);
                LookupSet(form.Tag, "onlineInstall", true);
                LookupCall(form.Tag, "UpdateDownloadDisplay", request, "正在下载更新包…", false);
                var label = WorkbenchFind(form, "updateResult");
                Check(label.Text == "正在取消安装…", "不回到下载状态");
                LookupCall(form.Tag, "UpdateDownloadDisplay", request, "已取消更新", true);
                Check(label.Text == "已取消更新", "保留更新器最终结果");
            }
            finally
            {
                LookupSet(form.Tag, "installingUpdate", false);
                LookupSet(form.Tag, "onlineInstall", false);
                Directory.Delete(request, true);
            }
        });
    }

    private static void TestLauncherInitialHistory()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            Control title = WorkbenchFind(form, "workbenchHomeTitle");
            Control reopen = WorkbenchFind(form, "workbenchHomeReopen");
            Check(title.Text == "合成主播" && reopen.Enabled, "无需等第一次后台轮询即可使用最近播放");
            LookupCall(form.Tag, "RefreshSessions");
            Check(title.Text == "合成主播" && reopen.Enabled, "空会话刷新不会清掉已有播放历史");
            LookupCall(form.Tag, "SetWorkbenchPlatform", "huya");
            Check(WorkbenchFind(form, "workbenchHomeMeta").Text.Contains("123456")
                && title.Text == "合成主播" && reopen.Enabled, "切换平台时首页仍保留跨平台最近房间");
        });
    }

    private static void TestLauncherRoomClickIdentity()
    {
        RunUiPolish(delegate
        {
            Type browserType = DanmakuType("WorkbenchRoomBrowser"), rowType = DanmakuType("WorkbenchRoomItem");
            foreach (bool cards in new[] { true, false })
            using (var owner = new Form())
            using (var browser = (Control)Activator.CreateInstance(browserType))
            {
                owner.Controls.Add(browser); browser.Size = new Size(720, 350);
                LookupSet(browser, "Cards", cards);
                var items = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowType));
                foreach (string key in new[] { "bili:1001", "bili:1002" })
                {
                    object row = Activator.CreateInstance(rowType);
                    LookupSet(row, "Key", key); items.Add(row);
                }
                LookupCall(browser, "SetItems", items);
                string draft = null;
                var opened = new List<string>();
                Action<string> choose = key => draft = key;
                browserType.GetEvent("SelectionChanged").AddEventHandler(browser, choose);
                browserType.GetEvent("ChooseRequested").AddEventHandler(browser, choose);
                browserType.GetEvent("OpenRequested").AddEventHandler(browser,
                    (Action<string, string>)((key, player) => opened.Add(key + "/" + player)));
                Action<Point, int> click = delegate(Point point, int count)
                {
                    var args = new MouseEventArgs(MouseButtons.Left, count, point.X, point.Y, 0);
                    LookupCall(browser, "OnMouseDown", args);
                    if (count == 2) LookupCall(browser, "OnMouseDoubleClick", args);
                    LookupCall(browser, "OnMouseUp", args);
                };
                Point body = new Point(24, 24);
                click(body, 1);
                object first = items[0]; items.RemoveAt(0); items.Add(first); LookupCall(browser, "SetItems", items);
                click(body, 2);
                Check(opened.Count == 0 && draft == "bili:1001", "双击两次之间重排，不能打开或选中原位置的新房间");
                click(body, 1); click(body, 2);
                Check(opened.Count == 1 && opened[0] == "bili:1002/mpv", "同一目标的双击仍正常打开一次");
                draft = "正在手动编辑";
                LookupCall(browser, "SetItems", items);
                Check(draft == "正在手动编辑", "后台刷新不重填输入框");
                click(body, 1);
                Check(draft == "bili:1002", "主动再点已选卡片可以重新回填");
                object geometry = ((IList)LookupGet(browser, "layouts"))[0];
                var button = (Rectangle)LookupGet(geometry, "PotPlayer");
                var center = new Point(button.Left + button.Width / 2, button.Top + button.Height / 2);
                click(center, 1); click(center, 2);
                Check(opened.Count == 2 && opened[1] == "bili:1002/potplayer", "双击播放器按钮只发出一次请求");
            }
        });
    }

    private static void TestLauncherActionArbitration()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            Control draft = (Control)LookupGet(ui, "input");
            Control cards = WorkbenchFind(form, "favoritesBrowser"), recent = WorkbenchFind(form, "recentBrowser");
            Control home = WorkbenchFind(form, "workbenchHomeReopen");
            draft.Text = "合成草稿";
            LookupSet(ui, "closingSession", true);
            LookupCall(ui, "UpdateSessionActions"); LookupCall(ui, "RefreshWorkbenchHomeSession");
            Check(!cards.Enabled && !recent.Enabled && !home.Enabled, "等待停止或重新同步时不显示可用的快捷启动入口");
            LookupCall(ui, "LaunchWorkbenchRoom", "bili:701201", "mpv");
            Check(draft.Text == "合成草稿", "停止期间到达的旧启动事件不能覆盖手动输入");
            LookupSet(ui, "closingSession", false); LookupCall(ui, "UpdateSessionActions");
            Check(cards.Enabled && recent.Enabled && home.Enabled, "停止完成可立即选择房间");
            using (var launch = new CancellationTokenSource())
            using (var download = new CancellationTokenSource())
            {
                try
                {
                    LookupSet(ui, "currentLaunch", launch); LookupSet(ui, "mpvDownload", download);
                    LookupSet(ui, "pickingPlaybackTool", true);
                    ((Control)LookupGet(ui, "cancelLaunch")).Enabled = true;
                    WorkbenchShowPage(form, "sessions");
                    Control footer = WorkbenchFind(form, "workbenchStatusCancel");
                    Control sidebar = WorkbenchFind(form, "workbenchUpdateMpv");
                    Check(footer.Text == "取消启动" && sidebar.Text == "取消下载", "播放和下载并行时两项都可分别取消");
                    LookupCall(footer, "OnClick", EventArgs.Empty);
                    Check(launch.IsCancellationRequested && !download.IsCancellationRequested && !footer.Enabled,
                        "启动取消只影响本次启动");
                    LookupSet(ui, "currentLaunch", null); LookupCall(ui, "SyncWorkbenchActions");
                    Check(footer.Text == "取消下载" && footer.Enabled, "启动结束后底栏恢复下载操作");
                    LookupCall(sidebar, "OnClick", EventArgs.Empty);
                    Check(download.IsCancellationRequested && !footer.Enabled && !sidebar.Enabled,
                        "任意下载按钮取消后各入口同步禁用");
                    LookupSet(ui, "mpvDownload", null); LookupCall(ui, "SyncWorkbenchActions");
                    Check(!sidebar.Enabled, "下载已结束但路径保存仍在进行时禁止重新进入");
                    LookupCall(ui, "SetPickingPlaybackTool", false);
                    Check(sidebar.Enabled && sidebar.Text == "更新 mpv", "下载收尾后更新按钮恢复");
                }
                finally
                {
                    LookupSet(ui, "currentLaunch", null); LookupSet(ui, "mpvDownload", null);
                    LookupSet(ui, "pickingPlaybackTool", false);
                }
            }
        });
    }

    private static void TestLauncherPickerBusy()
    {
        WithWorkbenchForm(-1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            object room = Call("Parse", "bili:701302", "bili");
            LookupSet(room, "MonitorRoom", false);
            ((IList)LookupGet(ui, "sessions")).Add(NewWorkbenchSession(LookupType("PlaybackSession"), room, "mpv", false));
            var list = (ListView)LookupGet(ui, "sessionsList");
            IntPtr handle = list.Handle;
            LookupCall(ui, "RefreshSessions"); list.Items[0].Selected = true;
            Func<string, bool> enabled = field => ((Control)LookupGet(ui, field)).Enabled;
            Action<bool> picking = state => LookupCall(ui, "SetPickingPlaybackTool", state);
            picking(true);
            Check(!enabled("openMpv") && !enabled("openPot") && !enabled("favoritesBrowser")
                && !enabled("recentBrowser") && !enabled("workbenchHomeReopen"), "选择程序时所有启动入口状态一致");
            Check(!enabled("reopen") && !enabled("resyncSession") && enabled("stopSession"),
                "选择程序期间仍可停止已有会话，但不能重开或重同步");
            Check(!enabled("pickPlayer") && !enabled("sidebarMpv") && !enabled("getMpv"),
                "保存程序路径期间不能重复发起设置");
            LookupCall(ui, "RefreshSessions");
            LookupCall(ui, "RefreshWorkbenchHomeSession");
            Check(!enabled("workbenchHomeReopen") && !enabled("resyncSession"), "刷新会话不提前解除限制");
            picking(false);
            Check(enabled("openMpv") && enabled("openPot") && enabled("pickPlayer") && enabled("reopen")
                && enabled("resyncSession") && enabled("sidebarMpv"), "退出程序选择后恢复入口");
            LookupSet(ui, "closingSession", true); picking(true); picking(false);
            Check(!enabled("openMpv") && !enabled("workbenchHomeReopen"), "选择结束仍遵守停止会话的限制");
            form.Dispose();
            picking(false);
            Check(!(bool)LookupGet(ui, "pickingPlaybackTool"), "关闭后仍能完成选择收尾");
        });
    }

    private static void TestLauncherDetachedMedia()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            var list = (ListView)LookupGet(ui, "sessionsList");
            IntPtr handle = list.Handle;
            WorkbenchShowPage(form, "sessions");
            var sessions = (IList)LookupGet(ui, "sessions");
            var status = (Control)LookupGet(ui, "status");
            using (var process = new System.Diagnostics.Process())
            {
                object target = Call("Parse", "bili:701320", "bili");
                LookupSet(target, "MonitorRoom", false); LookupSet(target, "Relayed", true);
                LookupSet(target, "SessionId", Guid.NewGuid().ToString("N"));
                object session = NewWorkbenchSession(LookupType("PlaybackSession"), target, "mpv", false);
                LookupSet(session, "Process", process); LookupSet(session, "PlayerProcessId", 77);
                LookupSet(session, "LaunchAt", System.Diagnostics.Stopwatch.GetTimestamp() - 60L * System.Diagnostics.Stopwatch.Frequency);
                sessions.Add(session);
                string state = (string)Call("SessionRoomStatePath", target);
                File.WriteAllText(state + ".playback0", "v2 77 8 loading 0 0\n");
                status.Text = "播放器已启动，等待媒体";
                LookupCall(ui, "RefreshSessions"); list.Items[0].Selected = true;
                Check((bool)Call("CanJumpLive", session), "原中转会话可用");
                File.WriteAllText(state + ".playback1", "v2 77 9 detached 0 0\n");
                object[] stop = { session, null };
                Check(!(bool)Call("StopOwnedPlayback", stop) && !(bool)LookupGet(session, "Ended"),
                    "界面轮询之前也重新核对媒体，禁止关闭已切换的播放器");
                Check(((string)Call("RequestLiveJump", session)).Contains("已切换"), "迟到的追直播请求不会发送给新媒体");
                File.WriteAllText((string)Call("SessionRelayStatePath", target), "OFFLINE-ENDED");
                LookupCall(ui, "RefreshSessions");
                Check(list.Items[0].SubItems[2].Text == "已切换媒体" && !(bool)LookupGet(session, "HistoryRecorded"),
                    "切离状态优先于旧中转下播和起播超时，未起播不写历史");
                Check(status.Text.Contains("已切换媒体"), "切离后底栏不再提示起播超时");
                Func<string, bool> enabled = field => ((Control)LookupGet(ui, field)).Enabled;
                Check(!enabled("jumpLive") && !enabled("stopSession") && !enabled("resyncSession")
                    && !enabled("avSyncMark") && enabled("reopen"), "切离后只允许另开原房间，不干预新媒体");
                Check(((Control)LookupGet(ui, "workbenchSessionSync")).Text.Contains("已切换")
                    && !WorkbenchActive((Control)LookupGet(ui, "recoverPlayer")), "停止展示旧直播采样和恢复操作");
                LookupCall(ui, "PollPlaybackHealth");
                Check(!(bool)LookupGet(session, "SamplingHealth"), "切离后不再轮询直播健康状态");
                File.Delete(state + ".playback1");
                File.WriteAllText(state + ".playback0", "v2 77 7 playing 1 400\n");
                LookupCall(ui, "RefreshSessions");
                Check(!enabled("stopSession") && !(bool)LookupGet(session, "HistoryRecorded"),
                    "状态槽清理后不会从另一份旧样本恢复控制或补记历史");
                LookupSet(session, "Ended", true); LookupCall(ui, "RefreshSessions");
                Check(list.Items[0].SubItems[2].Text == "播放器已退出", "已切离的窗口退出不算起播失败");

                object played = NewWorkbenchSession(LookupType("PlaybackSession"), target, "mpv", false);
                LookupSet(played, "Process", process); LookupSet(played, "PlayerProcessId", 77);
                File.WriteAllText(state + ".playback1", "v2 77 9 detached 1 400\n");
                sessions[0] = played; LookupCall(ui, "RefreshSessions");
                var writes = (SemaphoreSlim)LookupGet(ui, "historyWrites");
                LookupPumpUntil(delegate { return writes.CurrentCount == 1; }, 5000);
                var saved = (IList)((IDictionary)Call("LoadHistory"))["bili"];
                Check((bool)LookupGet(played, "HistoryRecorded") && (string)LookupGet(saved[0], "Room") == "701320"
                    && list.Items[0].SubItems[2].Text == "已切换媒体", "先确认播放再切离，保留真实播放历史");
            }
        });
    }

    private static void TestLauncherSessionsEmpty()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            WorkbenchShowPage(form, "sessions");
            var empty = WorkbenchFind(form, "workbenchSessionsEmpty");
            var list = (ListView)LookupGet(ui, "sessionsList");
            var sessions = (IList)LookupGet(ui, "sessions");
            Check(list.Items.Count == 0 && WorkbenchActive(empty), "空列表可见说明");
            object room = Call("Parse", "bili:701300", "bili");
            sessions.Add(NewWorkbenchSession(LookupType("PlaybackSession"), room, "mpv", true));
            LookupCall(ui, "RefreshSessions");
            Check(list.Items.Count == 1 && !WorkbenchActive(empty), "首行出现后空白提示无需调整窗口即可消失");
            sessions.Clear(); LookupCall(ui, "RefreshSessions");
            Check(list.Items.Count == 0 && WorkbenchActive(empty), "移除最后一行后空白提示恢复");
        });
    }

    private static void TestLauncherLegacyMapAliases()
    {
        var none = FavoritesList();
        var imported = ImportFavoritesText("{\"history\":\"123456\",\"favorites\":\"huya:456789\",\"普通\":\"douyu:45\"}", none);
        Check(imported.Added == 3 && FavoritesHas(imported.Favorites, "history", "123456")
            && FavoritesHas(imported.Favorites, "favorites", "huya:456789")
            && FavoritesHas(imported.Favorites, "普通", "douyu:45"), "旧名称不受字段名影响");
        imported = ImportFavoritesText("{\"history\":\"123456\",\"非法\":[]}", none);
        Check(imported.Added == 1 && imported.Skipped == 1, "旧格式仍按条目跳过无效值");
        foreach (string json in new[] { "{\"favorites\":null,\"history\":\"123456\"}",
            "{\"history\":[],\"favorites\":\"123456\"}", "{\"history\":[],\"普通\":\"123456\"}" })
        {
            Exception error = FavoritesTransferFailure(delegate { ImportFavoritesText(json, none); });
            Check(error is InvalidDataException, "结构化的空收藏或错误字段不能转作旧格式导入");
        }
    }

    private static void TestLauncherAvatarViewport()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            IntPtr handle = form.Handle;
            form.GetType().GetMethod("SetTestDpi", ReviewInstance).Invoke(form, new object[] { 96 });
            byte[] bytes;
            using (var bitmap = new Bitmap(8, 8))
            using (var stream = new MemoryStream())
            {
                using (Graphics graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.CornflowerBlue);
                bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                bytes = stream.ToArray();
            }
            var browser = (ScrollableControl)WorkbenchFind(form, "favoritesBrowser");
            typeof(Control).GetMethod("CreateControl", ReviewInstance, null, new[] { typeof(bool) }, null)
                .Invoke(browser, new object[] { true });
            Type rowType = DanmakuType("WorkbenchRoomItem");
            var items = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowType));
            for (int i = 0; i < 300; i++)
            {
                object row = Activator.CreateInstance(rowType);
                LookupSet(row, "Key", "bili:" + (701400 + i));
                LookupSet(row, "AvatarUrl", "https://i0.hdslb.com/synthetic-" + i + ".png");
                LookupSet(row, "AvatarPng", bytes);
                items.Add(row);
            }
            object cache = LookupGet(browser, "Avatars");
            int downloads = 0;
            LookupDelegate(cache, "Download", delegate { Interlocked.Increment(ref downloads); return bytes; });
            browser.Size = new Size(760, 345);
            LookupCall(browser, "SetItems", items);
            Check(WorkbenchAvatarPixel(browser, 34, 34, Color.CornflowerBlue), "列表超过位图缓存时首屏仍优先绘制本地头像");
            var images = (IDictionary)LookupGet(cache, "images");
            Check(images.Count > 0 && images.Count <= 6 && downloads == 0, "仅解码可见两行，无重复下载");
            for (int page = 1; page <= 8; page++)
            {
                browser.AutoScrollPosition = new Point(0, 172 * page * 10);
                Check(browser.AutoScrollPosition.Y < 0 && WorkbenchAvatarPixel(browser, 34, 34, Color.CornflowerBlue),
                    "滚到远端直接绘制已有缩略图 " + page);
            }
            Check(images.Count == 32 && !images.Contains("https://i0.hdslb.com/synthetic-0.png"), "长期滚动后首张位图已淘汰");
            browser.AutoScrollPosition = Point.Empty;
            Check(WorkbenchAvatarPixel(browser, 34, 34, Color.CornflowerBlue) && downloads == 0, "返回顶部不联网补图");
        });
    }

    private static void TestLauncherAvatarQuota()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            IntPtr handle = form.Handle;
            object service = LookupGet(form.Tag, "workbenchAvatars");
            object gate = LookupGet(service, "gate");
            var pending = (ICollection<string>)LookupGet(service, "pending");
            using (var release = new ManualResetEvent(false))
            {
                LookupDelegate(service, "Resolve", delegate { release.WaitOne(4000); return null; });
                try
                {
                    for (int i = 0; i < 6; i++)
                        LookupCall(service, "Refresh", Call("Parse", "bili:" + (701800 + i), "bili"), form, null);
                    lock (gate) Check(pending.Count == 3, "连续点选不会超过三次在途资料请求");
                }
                finally
                {
                    release.Set();
                    LookupPumpUntil(delegate { lock (gate) return pending.Count == 0; }, 5000);
                }
            }
        });
    }

    private static void TestLauncherLegacyDuplicateSnapshot()
    {
        string directory = ReviewDirectory();
        var field = hub.GetField("Favorites", ReviewStatic);
        object previous = field.GetValue(null);
        try
        {
            string path = Path.Combine(directory, "favorites.json");
            field.SetValue(null, path);
            File.WriteAllText(path, "{\"旧名称\":\"c:bad\",\"首个\":\"101\",\"别名\":\"bili:101\"}");
            Func<List<KeyValuePair<string, string>>> read = () =>
                (List<KeyValuePair<string, string>>)Call("LoadFavoritesCore", true);
            var stale = read();
            Check(stale.Count == 2, "合成旧收藏含同一房间的不同名称");
            var edited = read();
            edited.Add(new KeyValuePair<string, string>("新增", "102"));
            Call("SaveFavorites", edited);
            var disk = read();
            Check(disk.Count == 3 && disk[0].Key == "首个" && disk[1].Key == "别名"
                && disk[2].Key == "新增", "普通新增不删除旧文件中未编辑的同房间别名");
            disk.RemoveAll(row => row.Key != "新增");
            Call("SaveFavorites", disk);
            stale.Add(new KeyValuePair<string, string>("另一新增", "103"));
            Call("SaveFavorites", stale);
            disk = read();
            Check(disk.Count == 2 && FavoritesHas(disk, "新增", "102") && FavoritesHas(disk, "另一新增", "103")
                && File.ReadAllText(path).Contains("旧名称"), "旧窗口新增时不会复活已删除的重复收藏或丢掉未知条目");
        }
        finally { field.SetValue(null, previous); Directory.Delete(directory, true); }
    }

    private static void TestLauncherRecentAfterRestart()
    {
        string directory = ReviewDirectory();
        var field = hub.GetField("History", ReviewStatic);
        object previous = field.GetValue(null);
        try
        {
            string path = Path.Combine(directory, "history.json");
            field.SetValue(null, path);
            var rows = new List<string>();
            for (int i = 1; i <= 16; i++)
                rows.Add("{\"Room\":\"" + (700100 + i) + "\",\"AtUtcTicks\":" + i + "}");
            rows.Add("{\"Room\":\"bili:700101\",\"Name\":\"较新记录\",\"AtUtcTicks\":20}");
            File.WriteAllText(path, "{\"bili\":[" + string.Join(",", rows) + "]}");
            object history = Call("LoadHistory");
            var disk = (IList)((IDictionary)history)["bili"];
            Check(disk.Count == 15 && (string)LookupGet(disk[0], "Name") == "较新记录"
                && (string)LookupGet(disk[1], "Room") == "700116", "乱序文件先核对同房间最近时间，尾部新记录不丢失");
            Check((string)LookupGet(disk[14], "Room") == "700103", "按时间淘汰最早的唯一房间");
            Check((bool)Call("SaveHistory", history), "能够保存整理后的历史");
            disk = (IList)((IDictionary)Call("LoadHistory"))["bili"];
            Check(disk.Count == 15 && (string)LookupGet(disk[0], "Name") == "较新记录", "保存并重载后保持最近一次播放");
        }
        finally { field.SetValue(null, previous); Directory.Delete(directory, true); }
    }

    private static void TestLauncherSharedPreferences()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            var sc = (ComboBox)LookupGet(ui, "scBox");
            var enhance = (ComboBox)LookupGet(ui, "enhanceBox");
            var mirror = (ComboBox)WorkbenchFind(form, "workbenchPlayerEnhance");
            string config = Path.Combine(Path.GetDirectoryName((string)hub.GetField("Favorites", Flags).GetValue(null)), "danmaku.json");
            string updated = "{\"ScMode\":\"compact\",\"MpvQuality\":\"light\",\"ShowScrolling\":false}";
            File.WriteAllText(config, updated);
            LookupCall(ui, "RefreshWorkbenchSavedPreferences");
            Check(sc.SelectedIndex == 1 && enhance.SelectedIndex == 1 && mirror.SelectedIndex == 1,
                "弹幕页已保存的 SC 与增强选项反映到主窗和播放器页");
            Check(File.ReadAllText(config) == updated, "读取新的 SC 模式不会触发主窗的二次保存");
            Control status = (Control)LookupGet(ui, "status");
            using (File.Open(config, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                sc.SelectedIndex = 2;
                Check(sc.SelectedIndex == 1 && status.Text.Contains("SC 设置保存失败"), "SC 写入失败后提示并恢复原值");
                mirror.SelectedIndex = 2;
                Check(enhance.SelectedIndex == 1 && mirror.SelectedIndex == 1 && status.Text.Contains("画质档位保存失败"),
                    "画质写入失败时主窗和播放器页一同恢复");
                Check(File.ReadAllText(config) == updated, "写入失败保持原配置不变");
            }
            sc.SelectedIndex = 2;
            mirror.SelectedIndex = 2;
            Check(File.ReadAllText(config).Contains("\"ScMode\":\"badge\"")
                && File.ReadAllText(config).Contains("\"MpvQuality\":\"high\"")
                && !status.Text.Contains("失败"), "占用解除后同一选项可重新选择并保存");
        });
    }

    private static void TestLauncherPlaybackWait()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            var status = (Control)LookupGet(ui, "status");
            var sessions = (IList)LookupGet(ui, "sessions");
            var list = (ListView)LookupGet(ui, "sessionsList");
            using (var process = new System.Diagnostics.Process())
            {
                object room = Call("Parse", "huya:701905", "huya");
                LookupSet(room, "Relayed", true); LookupSet(room, "MonitorRoom", false);
                LookupSet(room, "SessionId", Guid.NewGuid().ToString("N"));
                object session = NewWorkbenchSession(LookupType("PlaybackSession"), room, "mpv", false);
                LookupSet(session, "Process", process); LookupSet(session, "PlayerProcessId", 79);
                sessions.Add(session);
                string state = (string)Call("SessionRoomStatePath", room);
                string relay = (string)Call("SessionRelayStatePath", room);
                File.WriteAllText(state + ".playback0", "v2 79 8 loading 0 0\n");
                Action age = delegate { LookupSet(session, "LaunchAt", System.Diagnostics.Stopwatch.GetTimestamp()
                    - 60L * System.Diagnostics.Stopwatch.Frequency); };
                status.Text = "播放器已启动，等待媒体";
                foreach (string waiting in new[] { "OFFLINE", "REPLAY-UNAVAILABLE|unavailable" })
                {
                    age();
                    File.WriteAllText(relay, waiting);
                    LookupCall(ui, "RefreshSessions");
                    Check((string)LookupGet(session, "PlaybackPhase") != "unconfirmed"
                        && !status.Text.Contains("未确认") && !(bool)LookupGet(session, "HistoryRecorded"),
                        "显式等待期间不误报起播超时或写入历史 " + waiting);
                }
                File.WriteAllText(relay, "ONLINE"); LookupCall(ui, "RefreshSessions");
                Check(list.Items[0].SubItems[2].Text == "等待媒体" && !status.Text.Contains("未确认"), "恢复中转后保留加载时间");
                age(); LookupCall(ui, "RefreshSessions");
                Check(status.Text.Contains("仍未确认"), "非等待状态仍按原有起播限时报告");
                File.WriteAllText(state + ".playback1", "v2 79 9 playing 1 0\n");
                LookupCall(ui, "RefreshSessions");
                var writes = (SemaphoreSlim)LookupGet(ui, "historyWrites");
                LookupPumpUntil(delegate { return writes.CurrentCount == 1; }, 5000);
                Check(status.Text.Contains("已确认播放") && (bool)LookupGet(session, "HistoryRecorded"),
                    "起播迟于超时提示时更新确认结果和历史");
                status.Text = "新的操作反馈";
                File.WriteAllText(state + ".playback0", "v2 79 10 detached 1 0\n");
                LookupCall(ui, "RefreshSessions");
                Check(status.Text == "新的操作反馈", "旧会话状态不覆盖用户后续操作");
            }
        });
    }

    private static void TestPotLauncherRequiresProgress()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            var sessions = (IList)LookupGet(ui, "sessions");
            using (var process = new System.Diagnostics.Process())
            {
                object target = Call("Parse", "bili:777777", "bili");
                LookupSet(target, "SessionId", Guid.NewGuid().ToString("N"));
                LookupSet(target, "MonitorRoom", false);
                object session = NewWorkbenchSession(LookupType("PlaybackSession"), target, "potplayer", false);
                LookupSet(session, "Process", process);
                LookupSet(session, "PlayerProcessId", 79);
                sessions.Add(session);
                foreach (string stale in new[] { "播放中 · 播放位置 0.0 s", "暂停 · 播放位置 3.0 s", "状态不可用" })
                {
                    LookupSet(session, "PotStatusAt", System.Diagnostics.Stopwatch.GetTimestamp());
                    LookupSet(session, "PotStatus", stale);
                    LookupSet(session, "PotPaused", stale.StartsWith("暂停", StringComparison.Ordinal));
                    LookupCall(ui, "RefreshSessions");
                    Check(!(bool)LookupGet(session, "HistoryRecorded"), "缓存文案不能单独确认起播 " + stale);
                }
                LookupSet(session, "PotAdvanced", true);
                LookupCall(ui, "RefreshSessions");
                var writes = (SemaphoreSlim)LookupGet(ui, "historyWrites");
                LookupPumpUntil(delegate { return writes.CurrentCount == 1; }, 5000);
                Check((bool)LookupGet(session, "HistoryRecorded") && (string)LookupGet(session, "PlaybackPhase") == "playing",
                    "确认本场进度后写入历史");
            }
        });
    }

    private static void TestLauncherScrollHints()
    {
        RunUiPolish(delegate
        {
            Type browserType = DanmakuType("WorkbenchRoomBrowser"), rowType = DanmakuType("WorkbenchRoomItem");
            using (var browser = (ScrollableControl)Activator.CreateInstance(browserType))
            {
                browser.ClientSize = new Size(760, 290);
                browser.CreateControl();
                var items = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowType));
                for (int i = 0; i < 80; i++)
                {
                    object row = Activator.CreateInstance(rowType);
                    LookupSet(row, "Key", "bili:" + (701600 + i));
                    LookupSet(row, "StateHint", "原房间提示" + i);
                    items.Add(row);
                }
                LookupCall(browser, "SetItems", items);
                var tip = (ToolTip)LookupGet(browser, "stateTip");
                Action<int> point = y => LookupCall(browser, "OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, 24, y, 0));
                point(24);
                Check(tip.GetToolTip(browser) == "原房间提示0", "首个房间状态提示就绪");
                LookupCall(browser, "OnKeyDown", new KeyEventArgs(Keys.End));
                Check(browser.AutoScrollPosition.Y < 0 && string.IsNullOrEmpty(tip.GetToolTip(browser)),
                    "键盘翻到底部不残留首个房间提示");
                point(browser.ClientSize.Height - 24);
                Check(!string.IsNullOrEmpty(tip.GetToolTip(browser)) && tip.GetToolTip(browser) != "原房间提示0",
                    "移动鼠标重新命中滚动后的房间");
                browser.AutoScrollPosition = Point.Empty;
                LookupCall(browser, "OnScroll", new ScrollEventArgs(ScrollEventType.First, 0, ScrollOrientation.VerticalScroll));
                Check(string.IsNullOrEmpty(tip.GetToolTip(browser)), "拖动滚动条清理旧提示");
                point(24);
                LookupCall(browser, "OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, 24, 24, -120));
                Check(browser.AutoScrollPosition.Y < 0 && string.IsNullOrEmpty(tip.GetToolTip(browser)), "滚轮滚动清理旧提示");
            }
        });
    }

    private static void TestLauncherRecentHeading()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            foreach (int dpi in new[] { 96, 144, 192, 288, 96 })
            {
                SetDpi(form, dpi);
                form.ClientSize = new Size(620 * dpi / 96, 500 * dpi / 96);
                WorkbenchShowPage(form, "recent");
                foreach (Control label in new[] { WorkbenchField(form, "recentLabel"), WorkbenchFind(form, "workbenchRecentHint"),
                    WorkbenchFind(form, "workbenchBrand") })
                {
                    Size text = TextRenderer.MeasureText(label.Text, label.Font, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    Check(text.Width <= label.ClientSize.Width && text.Height <= label.ClientSize.Height,
                        "窄窗标题可单行显示 DPI=" + dpi + " " + label.Text + " " + text + " " + label.ClientSize);
                }
            }
        });
    }
}
