using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

internal static partial class HardeningTests
{
    private static void RegisterRoomPreferenceCases()
    {
        TestRunner.Add("房间偏好", "按平台读写、合并并发编辑、拒绝损坏文件", TestRoomPreferencePersistence);
        TestRunner.Add("房间偏好", "播放覆盖顺序、设备参数与恢复", TestRoomOptionPlan);
        TestRunner.Add("房间偏好", "本场醒目留言样式、快捷键、双窗隔离和热重载", TestRoomOverlayStyle);
        TestRunner.Add("房间偏好", "开播提醒只在已确认的转换触发", TestRoomReminders);
        TestRunner.Add("房间偏好", "跨平台收藏、搜索、分组、在播筛选与快捷键", TestFavoriteOverview);
        TestRunner.Add("房间偏好", "首页五个互斥平台入口和同号房间", TestFavoritePlatformTabs);
        TestRunner.Add("房间偏好", "长列表增量排序和目标身份", TestFavoriteIncrementalOrder);
        TestRunner.Add("房间偏好", "房间设置的仅本次和重置保持关注", TestRoomPreferenceDialog);
        TestRunner.AddDesktop("房间偏好", "收藏工具栏在窄窗、多倍率和主题下可见", TestFavoriteBarSizing);
    }

    private static object ExampleRoomOptions()
    {
        var options = LookupNew("RoomPreferences");
        LookupSet(options, "Starred", true);
        LookupSet(options, "Notify", true);
        LookupSet(options, "Player", "potplayer");
        LookupSet(options, "Group", "赛事");
        LookupSet(options, "Quality", "high");
        LookupSet(options, "Danmaku", "off");
        LookupSet(options, "Buffer", "follow");
        LookupSet(options, "Enhancement", "economical");
        return options;
    }

    private static void TestRoomPreferencePersistence()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            string favorites = (string)hub.GetField("Favorites", ReviewStatic).GetValue(null);
            string file = favorites + ".rooms.json";
            string snapshot = File.ReadAllText(favorites);
            string key = "bili:123456";
            object initial = LookupNew("RoomPreferences"), left = LookupNew("RoomPreferences"), right = LookupNew("RoomPreferences");
            LookupSet(left, "Group", "比赛");
            LookupSet(right, "Notify", true);
            Check(!File.Exists(file) && ((IDictionary)Call("ReadRoomPreferences", file)).Count == 0, "打开旧收藏不创建或改写本地设置文件");
            Call("WriteRoomPreferences", file, key, initial, left);
            Call("WriteRoomPreferences", file, "huya:123456", initial, ExampleRoomOptions());
            Call("WriteRoomPreferences", file, key, initial, right);
            var saved = (IDictionary)Call("ReadRoomPreferences", file);
            Check(saved.Count == 2 && (bool)LookupGet(saved[key], "Notify") && (string)LookupGet(saved[key], "Group") == "比赛"
                && (string)LookupGet(saved["huya:123456"], "Group") == "赛事", "同号不同平台隔离，同房不同字段并发保留");
            Check((string)LookupGet(saved[key], "ScMode") == "", "旧偏好没有 SC 条目时继承全局设置");
            var styled = ExampleRoomOptions();
            LookupSet(styled, "ScMode", "compact");
            Call("WriteRoomPreferences", file, "huya:123456", saved["huya:123456"], styled);
            var reloaded = (IDictionary)Call("ReadRoomPreferences", file);
            Check((string)LookupGet(reloaded["huya:123456"], "ScMode") == "compact"
                && (string)LookupGet(reloaded[key], "ScMode") == "", "SC 设置仅写入对应平台与房间");
            string before = File.ReadAllText(file);
            bool conflict = false;
            try { Call("WriteRoomPreferences", file, key, initial, ExampleRoomOptions()); }
            catch (TargetInvocationException ex) { conflict = ex.InnerException is InvalidOperationException; }
            Check(conflict && File.ReadAllText(file) == before, "同字段并发冲突时保护原保存结果");
            conflict = false;
            try { Call("SaveRoomSelection", Call("Parse", key, "bili"), "已过期的备注", file, saved[key], initial); }
            catch (TargetInvocationException ex) { conflict = ex.InnerException is InvalidOperationException; }
            Check(conflict && File.ReadAllText(file) == before, "其他窗口已变更收藏后拒绝写入旧编辑结果");
            bool blocked = false;
            try { Call("ExportFavoritesFile", file); }
            catch (TargetInvocationException ex) { blocked = ex.InnerException is IOException; }
            Check(blocked && File.ReadAllText(file) == before, "禁止收藏导出覆盖房间偏好");
            string exported = Path.Combine(Path.GetDirectoryName(favorites), "export.json");
            Call("ExportFavoritesFile", exported);
            string data = File.ReadAllText(exported);
            Check(!data.Contains("比赛") && !data.Contains("notify") && File.ReadAllText(favorites) == snapshot, "普通收藏导出不附带房间设置，不影响旧收藏");
            Call("WriteRoomPreferences", file, key, saved[key], initial);
            Check(!((IDictionary)Call("ReadRoomPreferences", file)).Contains(key), "恢复所有默认项会移除空记录");
            foreach (var damaged in new[] { "{", "{\"version\":2,\"rooms\":{}}", "{\"version\":1,\"rooms\":{\"bili:123456\":{\"player\":\"invalid\"}}}",
                "{\"version\":1,\"rooms\":{\"bili:123456\":{\"future\":true}}}" })
            {
                File.WriteAllText(file, damaged);
                bool rejected = false;
                try { Call("WriteRoomPreferences", file, key, initial, left); }
                catch (TargetInvocationException) { rejected = true; }
                Check(rejected && File.ReadAllText(file) == damaged, "损坏或非兼容设置不会被覆盖");
            }
            string example = string.Concat(Enumerable.Repeat("🌏", 24));
            Check((bool)LookupCall(LookupType("RoomPreferences"), "ValidGroup", example)
                && !(bool)LookupCall(LookupType("RoomPreferences"), "ValidGroup", example + "多")
                && !(bool)LookupCall(LookupType("RoomPreferences"), "ValidGroup", "群\n组"), "分组长度按字符计并拒绝控制字符");
        });
    }

    private static void TestRoomOptionPlan()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            object ui = form.Tag;
            var prefs = (IDictionary)LookupGet(ui, "profiles");
            var options = ExampleRoomOptions();
            string device = "wasapi/" + Guid.NewGuid().ToString("B");
            LookupSet(options, "Device", device);
            prefs.Add("huya:456789", options);
            object target = Call("Parse", "huya:456789", "bili");
            Check((string)LookupCall(ui, "ApplyRoomPreferences", target, "mpv", false) == "potplayer"
                && (string)LookupGet(target, "DanmakuMode") == "off" && (string)LookupGet(target, "Quality") == "high"
                && (string)LookupGet(target, "BufferMode") == "follow", "未指定播放器时应用六项房间设置");
            Check((string)LookupCall(ui, "ApplyRoomPreferences", target, "mpv", true) == "mpv", "手动选择播放器优先");
            string args = (string)Call("MpvBufferArgs", target);
            Check(args.Contains("--ao=wasapi") && args.Contains("--audio-device=" + device)
                && !args.Contains("--ao=openal") && args.Contains("--scale=bilinear") && args.Contains("--cache-secs=3"), "增强、设备、缓冲进入 mpv 实际参数");
            object replay = Call("ReplacementTarget", target, 1234L);
            Check((string)LookupGet(replay, "MpvOutputDevice") == device && (bool)LookupGet(replay, "Economical"), "恢复只带原会话的播放选项");
            string help = "  '" + device + "' (耳机)\r\n  '" + device + "' (重复)\n  'wasapi/bad --x' (无效)\n  'auto' (default)";
            var parsed = (IDictionary)Call("ParseRoomDevices", help);
            Check(parsed.Count == 1 && (string)parsed[device] == "耳机", "仅接受 mpv 列出的本机设备形式");
            LookupSet(target, "MpvOutputDevice", device + " --bad");
            Call("CheckRoomDevice", target, "absent.exe");
            Check((bool)LookupGet(target, "MpvDeviceUnavailable") && ((string)Call("MpvBufferArgs", target)).Contains("--ao=openal")
                && !((string)Call("MpvBufferArgs", target)).Contains("--audio-device"), "无效设备回退默认输出，参数不外泄");
            object other = Call("Parse", "bili:456789", "bili");
            Check((string)LookupCall(ui, "ApplyRoomPreferences", other, "mpv", false) == "mpv"
                && (string)LookupGet(other, "Quality") == "best", "不同平台的同号房间不带入旧选项");
        });
    }

    private static void TestRoomOverlayStyle()
    {
        using (var left = new DanmakuScene(960, 540))
        using (var right = new DanmakuScene(960, 540))
        {
            object first = LogicAuditOverlay(left), other = LogicAuditOverlay(right);
            var target = Call("Parse", "bili:123456", "bili");
            var alternate = Call("Parse", "huya:123456", "huya");
            Check((string)Call("RoomOverlayMode", target) == "overlay", "旧设置的子进程参数保持不变");
            var settings = ExampleRoomOptions();
            LookupSet(settings, "Danmaku", "on");
            LookupSet(settings, "ScMode", "compact");
            LookupCall(settings, "Apply", target, "mpv", true);
            LookupSet(settings, "ScMode", "off");
            LookupSet(settings, "Danmaku", "auto");
            LookupCall(settings, "Apply", alternate, "mpv", true);
            LookupSet(left.Config, "Enabled", false);
            string mode = (string)Call("RoomOverlayMode", target);
            Check(mode == "overlay:on:compact" && mode == (string)Call("RoomOverlayMode", Call("ReplacementTarget", target, 2L)),
                "覆盖层仅携带本场白名单参数，重新打开沿用原选择");
            LookupCall(first, "ApplyRoomOverlayMode", mode);
            LookupCall(other, "ApplyRoomOverlayMode", Call("RoomOverlayMode", alternate));
            left.Sc(1); right.Sc(1); left.Draw(); right.Draw();
            Check((bool)left.Call("get_DanmakuVisible") && !(bool)LookupGet(left.Config, "Enabled")
                && (string)left.Call("get_EffectiveScMode") == "compact" && (string)right.Call("get_EffectiveScMode") == "off"
                && !((RectangleF)LookupGet(left.Renderer, "_scReserved")).IsEmpty && ((RectangleF)LookupGet(right.Renderer, "_scReserved")).IsEmpty,
                "两个渲染器分别显示紧凑和隐藏，同一时间互不影响");
            Check((string)LookupGet(left.Config, "ScMode") == "full" && (string)LookupGet(right.Config, "ScMode") == "full",
                "两个窗口的原始设置均未改写");
            LookupCall(first, "ToggleSuperChat");
            Check((string)left.Call("get_EffectiveScMode") == "off", "F10 可临时收起本场样式");
            var fresh = LookupCall(left.Config, "Clone");
            LookupSet(fresh, "OpacityPercent", 60);
            LookupCall(first, "ApplyReloadedConfig", fresh);
            Check((string)left.Call("get_EffectiveScMode") == "off", "无关热更新不打断本次隐藏");
            LookupCall(first, "ToggleSuperChat");
            Check((string)left.Call("get_EffectiveScMode") == "compact", "再次 F10 恢复原房间紧凑模式");
            LookupSet(fresh, "ScMode", "badge");
            LookupCall(first, "ApplyReloadedConfig", fresh);
            Check((string)left.Call("get_EffectiveScMode") == "badge" && (string)right.Call("get_EffectiveScMode") == "off",
                "显式修改 SC 模式优先，未收到更新的其他窗口不变");
            LookupSet(target, "RoomScMode", "invalid --unknown");
            Check((string)Call("RoomOverlayMode", target) == "overlay:on:inherit", "不把未识别的模式拼入命令");
        }
    }

    private static void TestRoomReminders()
    {
        object notices = LookupNew("LiveReminders");
        DateTime now = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Func<string, int, bool> observe = (state, seconds) => (bool)LookupCall(notices, "Observe", "huya:123456",
            Enum.Parse(DanmakuType("RoomStateKind"), state), now.AddSeconds(seconds));
        Check(!observe("Live", 0) && !observe("Unknown", 1) && !observe("Live", 2), "第一次看到开播或状态未知时不误报");
        Check(!observe("Offline", 3) && observe("Live", 4) && !observe("Live", 5), "上次已确认下播后只提醒一次");
        Check(!observe("Replay", 20) && !observe("Live", 21), "房态短时抖动不过度提醒");
        Check(!observe("Replay", 400) && observe("Live", 401), "下一场恢复提醒");
        observe("Offline", 800);
        LookupCall(notices, "Retain", new HashSet<string>());
        Check(!observe("Live", 801), "删除收藏或关掉提醒后不沿用旧状态");
        var scheduler = Activator.CreateInstance(DanmakuType("BadgeScheduler"), true);
        var optedIn = new HashSet<string> { "huya:456789" };
        var rooms = new List<string> { "bili:123456", "huya:456789", "douyu:113377" };
        Func<int, string> pick = seconds => (string)LookupCall(scheduler, "TryStartWithReminders",
            rooms, new HashSet<string>(), optedIn, now.AddSeconds(seconds));
        Check(pick(0) == "huya:456789", "大量未展示收藏时开播提醒不必等全表轮询");
        LookupCall(scheduler, "Finish", "huya:456789", now, now.AddSeconds(1), false, false, true);
        Check(pick(121) == "bili:123456" && pick(122) == "huya:456789", "普通首次检查与到期提醒轮流获得机会");
    }

    private static void TestFavoriteOverview()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            string key = "huya:456789";
            var profiles = (IDictionary)LookupGet(ui, "profiles");
            profiles[key] = ExampleRoomOptions();
            LookupCall(ui, "RefreshLists");
            var browser = WorkbenchFind(form, "favoritesBrowser");
            var cards = (IList)LookupGet(browser, "Items");
            Check(cards.Count == 2 && (string)LookupGet(cards[0], "Key") == key && (bool)LookupGet(cards[0], "Starred"),
                "初次汇总多个平台，特别关注置顶");
            LookupSet(browser, "SelectedIndex", 0);
            Check(WorkbenchField(form, "input").Text == key && (string)LookupGet(ui, "platform") == "bili", "跨平台回填保留房间前缀且不更改输入默认平台");
            string requested = "";
            LookupSet(browser, "OpenRequested", (Action<string, string>)((room, player) => requested = room + "/" + player));
            LookupCall(browser, "OnKeyDown", new KeyEventArgs(Keys.Enter));
            Check(requested == key + "/potplayer", "回车遵从房间首选播放器");
            var roomInput = LookupGet(WorkbenchField(form, "input"), "Inner");
            Check(WorkbenchField(form, "openPot").Text.Contains("回车") && !WorkbenchField(form, "openMpv").Text.Contains("回车"),
                "输入区回车图示跟随房间首选");
            var submitted = new List<bool>();
            LookupSet(roomInput, "Submit", (Action<bool>)(specific => submitted.Add(specific)));
            LookupCall(roomInput, "OnKeyDown", new KeyEventArgs(Keys.Enter));
            LookupCall(roomInput, "OnKeyDown", new KeyEventArgs(Keys.Shift | Keys.Enter));
            LookupCall(roomInput, "OnKeyDown", new KeyEventArgs(Keys.Control | Keys.Enter));
            LookupSet(roomInput, "composing", true);
            LookupCall(roomInput, "OnKeyDown", new KeyEventArgs(Keys.Enter));
            LookupSet(roomInput, "composing", false);
            Check(submitted.SequenceEqual(new[] { false, true }), "输入区仅正常回车和 Shift+回车提交，输入法组字期间不误播");
            Control search = WorkbenchFind(form, "favoriteSearch");
            search.Text = "赛事";
            Check(cards.Count == 1 && (string)LookupGet(cards[0], "Key") == key, "搜索按分组过滤");
            search.Text = "";
            var groups = (ComboBox)WorkbenchFind(form, "favoriteGroup");
            groups.SelectedIndex = 1;
            Check(cards.Count == 1 && (string)LookupGet(cards[0], "Key") == "bili:123456", "筛选未分组房间");
            groups.SelectedIndex = 2;
            Check(cards.Count == 1 && (string)LookupGet(cards[0], "Key") == key, "单独选择已有分组");
            groups.SelectedIndex = 0;
            LookupCall(WorkbenchFind(form, "favoriteOnlyLive"), "OnClick", EventArgs.Empty);
            Check(cards.Count == 0 && ((IList)LookupGet(ui, "badgeKeys")).Count == 2, "待查项暂时隐藏但继续排队");
            object target = Call("Parse", key, "huya");
            LookupCall(ui, "UpdateBadge", target, Enum.Parse(DanmakuType("RoomStateKind"), "Live"));
            Check(cards.Count == 1 && (string)LookupGet(cards[0], "State") == "直播中"
                && ((string)LookupGet(cards[0], "StateHint")).Contains("上次查询"), "在播状态更新添加卡片并提供查询时刻");
            DateTime stamp = (DateTime)((IDictionary)LookupGet(ui, "badgeTimes"))[key];
            LookupCall(ui, "ExpireLiveBadges", stamp.AddSeconds(149));
            LookupCall(ui, "RefreshRoomBadges");
            Check(cards.Count == 1, "重查宽限期内保留开播标记");
            LookupCall(ui, "ExpireLiveBadges", stamp.AddSeconds(150));
            LookupCall(ui, "RefreshRoomBadges");
            Check(cards.Count == 0, "过期房态退出只看在播，不伪造下播");
            LookupCall(ui, "UpdateBadge", target, Enum.Parse(DanmakuType("RoomStateKind"), "Replay"));
            Check(cards.Count == 0, "重播不冒充在播");
            LookupCall(WorkbenchFind(form, "favoriteOnlyLive"), "OnClick", EventArgs.Empty);
            LookupCall(WorkbenchFind(form, "favoriteOnlyStarred"), "OnClick", EventArgs.Empty);
            Check(cards.Count == 1 && (string)LookupGet(cards[0], "State") == "重播", "跨平台状态按房间自己的平台显示");
            LookupCall(((IDictionary)LookupGet(ui, "platformButtons"))["bili"], "OnClick", EventArgs.Empty);
            Check(cards.Count == 0 && ((IList)LookupGet(ui, "reminderKeys")).Count == 1, "切回单平台，其他平台自选提醒不丢失");
            LookupCall(WorkbenchFind(form, "favoriteOnlyStarred"), "OnClick", EventArgs.Empty);
            Check(cards.Count == 1 && (string)LookupGet(cards[0], "Key") == "bili:123456", "单平台入口保留");
        });
    }

    private static void TestFavoritePlatformTabs()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            var entries = (IList<KeyValuePair<string, string>>)LookupGet(ui, "favorites");
            entries.Clear();
            string[] keys = { "bili", "huya", "douyu", "douyin" };
            foreach (string source in keys)
                entries.Add(new KeyValuePair<string, string>("合成" + source, source + ":123456"));
            LookupCall(ui, "RefreshLists");
            Control strip = WorkbenchFind(form, "workbenchPlatformStrip");
            var tabs = strip.Controls.Cast<Control>().ToArray();
            var cards = WorkbenchFind(form, "favoritesBrowser");
            var items = (IList)LookupGet(cards, "Items");
            var input = WorkbenchField(form, "input");
            Func<Control, bool> selected = tab => (bool)LookupGet(tab, "Selected");
            Action<int> pick = index => LookupCall(tabs[index], "OnClick", EventArgs.Empty);
            Check(tabs.Select(tab => tab.Text).SequenceEqual(new[] { "全部", "B站", "虎牙", "斗鱼", "抖音" })
                && tabs.Count(selected) == 1 && selected(tabs[0]) && items.Count == 4, "默认只选全部，四站同号都显示");
            for (int i = 1; i < tabs.Length; i++)
            {
                pick(i);
                pick(i);
                string key = keys[i - 1] + ":123456";
                Check(tabs.Count(selected) == 1 && selected(tabs[i]) && items.Count == 1
                    && (string)LookupGet(items[0], "Key") == key, "直接切换或重复点击 " + tabs[i].Text);
                LookupSet(cards, "SelectedIndex", 0);
                Check((string)LookupGet(LookupCall(ui, "RoomForEditor"), "Platform") == keys[i - 1], "回填同号房间仍属于 " + tabs[i].Text);
            }
            pick(0);
            pick(0);
            Check(items.Count == 4 && tabs.Count(selected) == 1 && selected(tabs[0])
                && (string)LookupGet(ui, "platform") == "douyin", "重选全部保留房号默认平台");
            pick(1);
            Check(input.Text == "" && LookupGet(cards, "SelectedRoomKey") == null && !WorkbenchField(form, "delFav").Enabled,
                "换台清除已隐藏卡片的回填和删除目标");
            input.Text = "123456";
            pick(3);
            Check(input.Text == "123456" && (string)LookupGet(LookupCall(ui, "RoomForEditor"), "Platform") == "douyu",
                "手输数字后可以改选平台");
            input.Text = "https://www.huya.com/123456";
            Check((string)LookupGet(LookupCall(ui, "RoomForEditor"), "Platform") == "huya" && selected(tabs[3])
                && WorkbenchFind(form, "favoriteInputPlatform").Text.Contains("虎牙"),
                "完整链接按自身平台打开，不改变收藏筛选");
            var search = WorkbenchFind(form, "favoriteSearch");
            search.Text = "huya";
            pick(0);
            Check(items.Count == 1 && search.Text == "huya", "全部与搜索条件同时生效");
            pick(4);
            Check(items.Count == 0 && selected(tabs[4]), "没有匹配时保留单平台选择");
            search.Text = "";
            WorkbenchShowPage(form, "recent");
            LookupCall(WorkbenchFind(form, "recentPlatform_huya"), "OnClick", EventArgs.Empty);
            WorkbenchShowPage(form, "favorites");
            Check(selected(tabs[4]) && items.Count == 1 && (string)LookupGet(items[0], "Key") == "douyin:123456",
                "最近播放的切换不改变收藏平台");
            LookupSet(cards, "SelectedIndex", 0);
            search.Text = "bili";
            pick(1);
            Check(input.Text == "" && items.Count == 1, "经过搜索隐藏的旧卡片不会变成同号新房间");
            Check(((Control)LookupGet(input, "Inner")).AccessibleDescription.Contains("B站"), "输入提示跟随当前平台");
            entries.RemoveAt(3);
            search.Text = "";
            pick(4);
            Check(items.Count == 0 && ((string)LookupGet(cards, "EmptyText")).Contains("全部"), "空平台提示可返回全部");
            pick(0);
            Check(items.Count == 3, "可以直接从空平台恢复全部");
        });
    }

    private static void TestFavoriteIncrementalOrder()
    {
        WithWorkbenchForm(1, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            var entries = (IList<KeyValuePair<string, string>>)LookupGet(ui, "favorites");
            var profiles = (IDictionary)LookupGet(ui, "profiles");
            entries.Clear();
            var states = new[] { "Live", "Replay", "Offline", "Unknown" };
            for (int i = 0; i < 360; i++)
            {
                string key = (i % 2 == 0 ? "bili:" : "douyu:") + (300000 + i);
                entries.Add(new KeyValuePair<string, string>("合成" + i % 37, key));
                if (i % 23 == 0) profiles[key] = ExampleRoomOptions();
            }
            LookupCall(ui, "RefreshLists");
            var browser = WorkbenchFind(form, "favoritesBrowser");
            var cards = (IList)LookupGet(browser, "Items");
            LookupSet(browser, "SelectedIndex", 27);
            var selected = (string)LookupGet(browser, "SelectedRoomKey");
            for (int tick = 0; tick < 15; tick++)
            {
                for (int k = 0; k < 4; k++)
                {
                    int i = (tick * 13 + k * 23) % entries.Count;
                    LookupCall(ui, "RecordBadge", Call("Parse", entries[i].Value, "bili"),
                        Enum.Parse(DanmakuType("RoomStateKind"), states[(k + tick) % 4]), null);
                }
                LookupCall(ui, "RefreshRoomBadges");
            }
            string[] ordered = cards.Cast<object>().Select(row => (string)LookupGet(row, "Key")).ToArray();
            LookupCall(ui, "RefreshLists");
            Check(ordered.Length == 360 && cards.Cast<object>().Select(row => (string)LookupGet(row, "Key")).SequenceEqual(ordered),
                "长列表分批状态返回后顺序和全量重建一致");
            Check((string)LookupGet(browser, "SelectedRoomKey") == selected, "长列表增量重排保留选择的房间");
        });
    }

    private static void SaveRoomPreview(Form form, string name)
    {
        string folder = Environment.GetEnvironmentVariable("LIVEHUB_HOME_PREVIEW");
        if (string.IsNullOrEmpty(folder)) return;
        using (var image = new Bitmap(form.Width, form.Height))
        {
            form.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            using (var canvas = Graphics.FromImage(image))
            {
                // Native owner-drawn combo boxes do not reliably print with
                // their parent. Ask each one's actual draw handler for its row.
                int edge = (form.Width - form.ClientSize.Width) / 2;
                foreach (var combo in WorkbenchDescendants(form).OfType<ComboBox>().Where(WorkbenchActive))
                {
                    Point point = new Point(edge, form.Height - form.ClientSize.Height - edge);
                    for (Control item = combo; item != null && item != form; item = item.Parent)
                        point.Offset(item.Left, item.Top);
                    using (var row = RenderDpiControl(combo))
                        canvas.DrawImageUnscaled(row, point.X, point.Y);
                }
            }
            image.Save(Path.Combine(folder, name + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    private static void TestRoomPreferenceDialog()
    {
        RunUiPolish(delegate
        {
            foreach (bool temporary in new[] { false, true })
            using (var editor = (Form)Activator.CreateInstance(LookupType("RoomEditor"), LookupFlags, null,
                new object[] { "虎牙 · 456789  合成主播", ExampleRoomOptions(), true }, null))
            {
                LookupCall(editor, "SetFavorite", true, new[] { "赛事", "音乐" });
                var sc = (ComboBox)WorkbenchFind(editor, "roomScMode");
                Check(!sc.Enabled && sc.Items.Count == 5, "本场关闭覆盖层时不提供误导性的 SC 操作");
                ((ComboBox)WorkbenchFind(editor, "roomChat")).SelectedIndex = 1;
                sc.SelectedIndex = 2;
                Check(sc.Enabled, "开启弹幕后可选择房间 SC 样式");
                var group = (ComboBox)WorkbenchFind(editor, "roomExistingGroups");
                group.SelectedIndex = 3;
                Check(WorkbenchFind(editor, "roomGroup").Text == "音乐", "无需重复输入已有分组");
                group.SelectedIndex = 2;
                LookupSet(editor, "FitWorkingArea", false);
                foreach (int dpi in new[] { 96, 144, 192, 96 })
                {
                    SetDpi(editor, dpi);
                    WorkbenchCheckViewport(editor, dpi);
                    if (!temporary && dpi <= 144) SaveRoomPreview(editor, "editor-" + dpi);
                }
                if (!temporary) LookupCall(WorkbenchFind(editor, "roomReset"), "OnClick", EventArgs.Empty);
                LookupCall(WorkbenchFind(editor, temporary ? "roomOnce" : "roomSave"), "OnClick", EventArgs.Empty);
                object edited = LookupGet(editor, "Result");
                Check(edited != null && (bool)LookupGet(edited, "Starred") && (bool)LookupGet(edited, "Notify")
                    && (string)LookupGet(edited, "Group") == "赛事" && (bool)LookupGet(editor, "PlayOnce") == temporary
                    && (bool)LookupGet(edited, "OverridesPlayback") == temporary
                    && (string)LookupGet(edited, "ScMode") == (temporary ? "compact" : ""), "恢复全局保留关注，临时播放保留本次选项");
            }
        });
    }

    private static void TestFavoriteBarSizing()
    {
        foreach (int theme in new[] { -1, 1 }) WithWorkbenchForm(theme, delegate(Form form)
        {
            StopWorkbenchTimers(form);
            object ui = form.Tag;
            var entries = (IList<KeyValuePair<string, string>>)LookupGet(ui, "favorites");
            entries.Clear();
            var profiles = (IDictionary)LookupGet(ui, "profiles");
            profiles["huya:456789"] = ExampleRoomOptions();
            string[] ids = { "bili:123456", "huya:456789", "douyin:551711", "douyu:113377", "douyu:880032", "bili:920224" };
            string[] names = { "午后现场", "周末赛事", "逛逛城市", "游戏时光", "演播室", "画室日记" };
            for (int i = 0; i < ids.Length; i++) entries.Add(new KeyValuePair<string, string>(names[i], ids[i]));
            LookupCall(ui, "RefreshLists");
            for (int i = 0; i < ids.Length; i++)
                LookupCall(ui, "UpdateBadge", Call("Parse", ids[i], "bili"),
                    Enum.Parse(DanmakuType("RoomStateKind"), i < 4 ? "Live" : i == 4 ? "Replay" : "Offline"));
            foreach (int dpi in new[] { 96, 144, 192 })
            {
                SetDpi(form, dpi);
                foreach (var size in new[] { new Size(1240, 720), new Size(1024, 800), new Size(800, 610), new Size(620, 500) })
                {
                    form.ClientSize = new Size(size.Width * dpi / 96, size.Height * dpi / 96);
                    WorkbenchShowPage(form, "favorites");
                    WorkbenchForceLayout(form);
                    if (size.Width == 620 || size.Width == 1240)
                        foreach (string section in WorkbenchPageKeys)
                        {
                            var nav = WorkbenchFind(form, "workbenchNav_" + section);
                            string caption = (string)LookupGet(nav, "DisplayCaption");
                            Check((size.Width == 620 ? caption.Length <= 3 : caption == nav.Text)
                                && nav.AccessibleName == nav.Text, "窄栏短标题保留完整辅助名称 " + section + " " + dpi);
                        }
                    var page = (ScrollableControl)WorkbenchFind(form, "workbenchPage_favorites");
                    page.AutoScrollPosition = Point.Empty;
                    var controls = new List<Control>();
                    var strip = WorkbenchFind(page, "workbenchPlatformStrip");
                    var tabs = strip.Controls.Cast<Control>().ToArray();
                    var targetHint = WorkbenchFind(page, "favoriteInputPlatform");
                    if (WorkbenchActive(targetHint))
                        Check(strip.Right < targetHint.Left && targetHint.Right < WorkbenchField(form, "inputHelp").Left
                            && targetHint.Bottom < WorkbenchField(form, "input").Top
                            && Math.Abs((2 * strip.Top + strip.Height) - (2 * targetHint.Top + targetHint.Height)) <= 1,
                            "来源提示在平台栏同行并避开输入框 " + dpi + " DPI " + size.Width);
                    Check(WorkbenchActive(strip) && tabs.Length == 5 && strip.Top >= 0
                        && strip.Right < WorkbenchField(form, "inputHelp").Left
                        && strip.Bottom < WorkbenchField(form, "input").Top
                        && tabs.All(tab => WorkbenchActive(tab) && strip.ClientRectangle.Contains(tab.Bounds)
                            && tab.Top == tabs[0].Top && tab.Width >= TextRenderer.MeasureText(tab.Text, tab.Font).Width)
                        && tabs.Skip(1).Select((tab, index) => tab.Left > tabs[index].Right).All(v => v),
                        "五个平台选项首行完整可点 " + dpi + " DPI " + size.Width);
                    foreach (string id in new[] { "favoriteOnlyLive", "favoriteOnlyStarred", "favoriteSearch",
                        "favoriteGroup", "favoriteEditRoom", "importFav", "exportFav" }) controls.Add(WorkbenchFind(page, id));
                    controls.Add(WorkbenchField(form, "addFav"));
                    controls.Add(WorkbenchField(form, "delFav"));
                    controls.Add(WorkbenchField(form, "favLabel"));
                    controls.Add(WorkbenchFind(page, "favoritesBrowser"));
                    bool fits = true;
                    for (int i = 0; i < controls.Count; i++)
                    {
                        var a = controls[i];
                        fits &= a.Left >= 0 && a.Right <= page.ClientSize.Width + 1 && a.Width > 0;
                        for (int j = i + 1; j < controls.Count; j++) fits &= !a.Bounds.IntersectsWith(controls[j].Bounds);
                    }
                    Check(fits, "工具栏可达且控件不交叠 " + dpi + " DPI " + size.Width);
                    if (dpi == 96 || dpi == 144 && size.Width == 1240) SaveRoomPreview(form, "home-" + (theme == 1 ? "dark" : "light") + "-" + size.Width + "-" + dpi);
                    if (size.Width != 620) continue;
                    var options = WorkbenchFind(form, "homeCompactOptions");
                    var launch = WorkbenchFind(form, "workbenchLaunch");
                    var cards = WorkbenchFind(page, "favoritesBrowser");
                    Check(WorkbenchActive(options) && cards.Bottom <= page.ClientSize.Height + 1
                        && strip.Right < options.Left && !options.Bounds.IntersectsWith(WorkbenchField(form, "inputHelp").Bounds), "窄窗首屏保留一排完整卡片");
                    int height = launch.Height;
                    LookupCall(options, "OnClick", EventArgs.Empty);
                    Check(launch.Height > height && WorkbenchActive(WorkbenchField(form, "qualityBox")), "展开后仍可调整全套播放选项");
                    LookupCall(options, "OnClick", EventArgs.Empty);
                    Check(launch.Height == height, "再次收起后高度不漂移");
                }
            }
        });
    }
}
