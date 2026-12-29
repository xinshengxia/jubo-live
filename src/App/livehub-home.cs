using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class LiveHub
{
    // Notifications need a confirmed transition in this process. Never greet
    // users with every already-live room when they open the application.
    private sealed class LiveReminders
    {
        private readonly Dictionary<string, RoomStateKind> states = new Dictionary<string, RoomStateKind>();
        private readonly Dictionary<string, DateTime> sent = new Dictionary<string, DateTime>();

        internal bool Observe(string key, RoomStateKind current, DateTime now)
        {
            RoomStateKind previous;
            states.TryGetValue(key, out previous);
            states[key] = current;
            if (current != RoomStateKind.Live || (previous != RoomStateKind.Offline && previous != RoomStateKind.Replay)) return false;
            DateTime last;
            if (sent.TryGetValue(key, out last) && now - last < TimeSpan.FromMinutes(5)) return false;
            sent[key] = now;
            return true;
        }

        internal void Retain(HashSet<string> keys)
        {
            foreach (string key in states.Keys.Where(k => !keys.Contains(k)).ToList())
            { states.Remove(key); sent.Remove(key); }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    private static extern IntPtr SetInputCue(IntPtr handle, int message, IntPtr show, string prompt);

    private sealed class FavoriteSearchBox : TextBox
    {
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SetInputCue(Handle, 0x1501, IntPtr.Zero, "搜索收藏");
        }

        protected override bool ProcessCmdKey(ref Message message, Keys key)
        {
            if (key == Keys.Escape) { Clear(); return true; }
            // Don't route Enter in the filter to a previously filled room.
            return (key & Keys.KeyCode) == Keys.Enter || base.ProcessCmdKey(ref message, key);
        }
    }

    private sealed partial class LauncherUi
    {
        private readonly ModernInput favoriteSearch = new ModernInput(false, new FavoriteSearchBox());
        private readonly ModernComboBox favoriteGroup = new ModernComboBox();
        private ModernButton allPlatforms, onlyLive, onlyStarred, editRoom, compactOptions;
        private Label favoriteInputPlatform;
        // null shows every favorite. The room parser always needs a concrete
        // platform, even when there is no platform filter on the grid.
        private string favoritePlatform;
        private string filledRoomPlatform;
        private bool fillingGroups, showCompactOptions;
        private readonly List<KeyValuePair<string, string>> allFavorites = new List<KeyValuePair<string, string>>();
        private readonly Dictionary<string, WorkbenchRoomItem> homeItems = new Dictionary<string, WorkbenchRoomItem>();
        private readonly Dictionary<string, DateTime> badgeTimes = new Dictionary<string, DateTime>();
        private DateTime nextBadgeExpiry = DateTime.MaxValue;
        private readonly HashSet<string> watching = new HashSet<string>();
        private readonly List<string> reminderKeys = new List<string>();
        private readonly HashSet<string> reminders = new HashSet<string>();
        private readonly LiveReminders transitions = new LiveReminders();
        private NotifyIcon reminderIcon;
        private readonly Timer hideReminder = new Timer { Interval = 12000 };
        private readonly List<string> groups = new List<string>();
        private Dictionary<string, RoomPreferences> profiles = new Dictionary<string, RoomPreferences>();
        private bool profileLoadFailed, profileEditorBusy;
        private long profileRevision;

        private List<KeyValuePair<string, string>> HomeSource
        {
            get { return favoritePlatform == null ? allFavorites : currentFavorites; }
        }

        private void SelectFavoritePlatform(string chosen)
        {
            if (favoritePlatform == chosen) return;
            favoritePlatform = chosen;
            bool changedDefault = chosen != null && platform != chosen;
            if (changedDefault) platform = chosen;
            // A card filled into the launch box must not turn into a same-number
            // room on another site. Keep a manually typed draft when switching.
            if (chosen != null && filledRoomPlatform != null && filledRoomPlatform != chosen) input.Text = "";
            else if (changedDefault) RoomInputChanged();
            favoritesBrowser.AutoScrollPosition = Point.Empty;
            RefreshLists();
        }

        private void RefreshInputCue()
        {
            string prompt = "房间号（默认" + PlatformName(platform) + "）、直播链接或分享文案";
            input.Inner.AccessibleDescription = prompt;
            if (input.Inner.IsHandleCreated) SetInputCue(input.Inner.Handle, 0x1501, new IntPtr(1), prompt);
        }

        private void BuildFavoriteFilters(Panel page)
        {
            try { profiles = ReadRoomPreferences(RoomPreferencesPath); }
            catch (Exception) { profileLoadFailed = true; }
            onlyLive = WorkbenchButton("favoriteOnlyLive", "只看在播", delegate
            {
                onlyLive.Selected = !onlyLive.Selected;
                FilterHomeCards();
            });
            onlyStarred = WorkbenchButton("favoriteOnlyStarred", "特别关注", delegate
            {
                onlyStarred.Selected = !onlyStarred.Selected;
                FilterHomeCards();
            });
            editRoom = WorkbenchButton("favoriteEditRoom", "房间设置", delegate { EditRoom(RoomForEditor()); });
            compactOptions = WorkbenchButton("homeCompactOptions", "播放选项", delegate
            {
                showCompactOptions = !showCompactOptions;
                LayoutWorkbench(true);
            });
            WorkbenchFont(compactOptions, 12, FontStyle.Regular);
            workbenchLaunch.Controls.Add(compactOptions);
            foreach (var b in new[] { onlyLive, onlyStarred, editRoom }) WorkbenchFont(b, 12, FontStyle.Regular);
            favoriteGroup.Name = "favoriteGroup";
            favoriteGroup.DropDownStyle = ComboBoxStyle.DropDownList;
            favoriteGroup.AccessibleName = "按收藏分组筛选";
            favoriteGroup.SelectedIndexChanged += delegate { if (!fillingGroups) FilterHomeCards(); };
            favoriteGroup.Enter += delegate { if (workbenchPage == "favorites") form.AcceptButton = null; };
            favoriteGroup.Leave += delegate { if (workbenchPage == "favorites") form.AcceptButton = openMpv; };
            favoriteSearch.Name = "favoriteSearch";
            favoriteSearch.Inner.AccessibleName = "搜索收藏名、平台、房间号或分组";
            favoriteSearch.Inner.MaxLength = 256;
            favoriteSearch.TextChanged += delegate { FilterHomeCards(); };
            WorkbenchFont(favoriteGroup, 12, FontStyle.Regular);
            WorkbenchFont(favoriteSearch, 12, FontStyle.Regular);
            page.Controls.AddRange(new Control[] { onlyLive, onlyStarred, favoriteGroup, favoriteSearch, editRoom });
            enhanceTip.SetToolTip(onlyLive, "仅显示已确认在播的房间。其他房间仍按限速规则分批查询。");
            enhanceTip.SetToolTip(favoriteSearch.Inner, "输入收藏名、平台、房间号或分组。Esc 清空。");
            enhanceTip.SetToolTip(editRoom, "选中卡片或输入房间，单独设置关注、提醒、分组和播放选项。");
            favoritesBrowser.EditRequested += delegate(string key) { EditRoom(Parse(key, platform)); };
            favoritesBrowser.DefaultPlayer = PreferredRoomPlayer;
            ((RoomInputTextBox)input.Inner).Submit = delegate(bool potplayer)
            {
                if (workbenchPage != "favorites" || !CanStartPlayback) return;
                Launch(potplayer ? "potplayer" : PreferredRoomPlayer(WorkbenchAvatarService.Key(Parse(input.Text, platform))));
            };
            form.Activated += delegate { ReloadProfiles(); };
            hideReminder.Tick += delegate
            {
                hideReminder.Stop();
                if (reminderIcon != null) reminderIcon.Visible = false;
            };
            form.Disposed += delegate
            {
                hideReminder.Dispose();
                if (reminderIcon != null) reminderIcon.Dispose();
            };
        }

        private async void ReloadProfiles()
        {
            if (!workbenchReady || profileEditorBusy || favoritesTransferBusy || !form.Visible) return;
            long generation = ++profileRevision;
            string path = RoomPreferencesPath;
            var previous = profiles;
            bool failed = profileLoadFailed;
            try
            {
                var updated = await Task.Run(delegate
                {
                    var current = ReadRoomPreferences(path);
                    bool changed = failed || current.Count != previous.Count
                        || current.Any(pair => !previous.ContainsKey(pair.Key)
                            || !pair.Value.Encode().SequenceEqual(previous[pair.Key].Encode()));
                    return changed ? current : null;
                });
                if (form.IsDisposed || generation != profileRevision || profileEditorBusy || updated == null) return;
                profiles = updated;
                profileLoadFailed = false;
                RefreshLists();
            }
            catch (Exception)
            {
                if (!form.IsDisposed && generation == profileRevision) { profileLoadFailed = true; RefreshRoomHint(); }
            }
        }

        private string ApplyRoomPreferences(Target target, string defaultPlayer, bool explicitPlayer)
        {
            RoomPreferences saved;
            return profiles.TryGetValue(WorkbenchAvatarService.Key(target), out saved)
                ? saved.Apply(target, defaultPlayer, explicitPlayer) : defaultPlayer;
        }

        private string PreferredRoomPlayer(string key)
        {
            RoomPreferences saved;
            return key != null && profiles.TryGetValue(key, out saved) && saved.Player == "potplayer" ? "potplayer" : "mpv";
        }

        private Target RoomForEditor()
        {
            string raw = string.IsNullOrWhiteSpace(input.Text) ? favoritesBrowser.SelectedRoomKey : input.Text;
            return FavoriteShareLink(raw) == null ? Parse(raw, platform) : null;
        }

        private async void EditRoom(Target target)
        {
            if (target == null || profileEditorBusy || favoritesTransferBusy || closingFavorites != null) return;
            string key = WorkbenchAvatarService.Key(target);
            string savedName = FavoriteName(target, favorites);
            string caption = PlatformName(target.Platform) + " · " + target.Room + "   " + savedName;
            string path = RoomPreferencesPath;
            profileEditorBusy = true;
            profileRevision++;
            try
            {
                RoomPreferences before;
                if (!profiles.TryGetValue(key, out before)) before = new RoomPreferences();
                RoomPreferences selection;
                using (var dialog = new RoomEditor(caption, before, CanStartPlayback))
                {
                    dialog.SetFavorite(savedName.Length > 0, groups.Skip(2));
                    if (dialog.ShowDialog(form) != DialogResult.OK || form.IsDisposed) return;
                    selection = dialog.Result;
                    if (dialog.PlayOnce)
                    {
                        if (CanStartPlayback)
                        {
                            input.Text = key;
                            LaunchWithRoomOptions("mpv", selection, null);
                        }
                        return;
                    }
                }
                var report = BeginFavoriteTransfer();
                try
                {
                    var result = await Task.Run(() => SaveRoomSelection(target, savedName, path, before, selection));
                    if (form.IsDisposed) return;
                    profiles = result;
                    profileLoadFailed = false;
                    RefreshLists();
                    report(ModernTheme.Success, "已保存 " + caption + " 的房间设置。");
                }
                catch (Exception ex)
                {
                    if (!form.IsDisposed)
                        report(ModernTheme.Danger, ex is InvalidOperationException ? "房间设置保存冲突，请重开后再试。"
                            : "房间设置未保存。请检查磁盘、文件格式或占用。");
                }
                finally { EndFavoriteTransfer(); }
            }
            finally
            {
                profileEditorBusy = false;
                if (!form.IsDisposed) { SyncWorkbenchActions(); ReloadProfiles(); }
            }
        }

        private void RefreshRoomHint()
        {
            if (!workbenchReady || editRoom == null) return;
            bool share = FavoriteShareLink(input.Text) != null;
            var target = share ? null : Parse(input.Text, platform);
            favoriteInputPlatform.Text = share ? "分享链接将自动识别平台"
                : target != null && target.Platform != platform ? "已识别为" + PlatformName(target.Platform) + "房间"
                : target != null && favoritePlatform == null ? "按" + PlatformName(platform) + "房号打开" : "";
            bool pot = PreferredRoomPlayer(WorkbenchAvatarService.Key(target)) == "potplayer";
            openMpv.Text = share ? "解析分享（回车）" : pot ? "用 mpv 打开" : "用 mpv 打开（回车）";
            openPot.Text = pot ? "PotPlayer（回车）" : "用 PotPlayer 打开";
            editRoom.Enabled = !profileEditorBusy && !favoritesTransferBusy && (target != null
                || string.IsNullOrWhiteSpace(input.Text) && favoritesBrowser.SelectedRoomKey != null);
            RoomPreferences saved;
            if (profileLoadFailed)
                workbenchLaunchHint.Text = "房间设置读取失败，已保留原文件。";
            else if (target != null && profiles.TryGetValue(WorkbenchAvatarService.Key(target), out saved) && saved.OverridesPlayback)
                workbenchLaunchHint.Text = "房间设置优先 · " + saved.Summary() + "。可点「房间设置」临时调整。";
            else workbenchLaunchHint.Text = "画质、缓冲、弹幕用于本次播放。可在「房间设置」单独保存。";
        }

        private void ResetHomeIndex()
        {
            allFavorites.Clear();
            reminderKeys.Clear();
            reminders.Clear();
        }

        private void IndexFavorite(string key, Target target, KeyValuePair<string, string> entry)
        {
            if (!favoriteBadgeKeys.Add(key)) return;
            if (target.Platform == (favoritePlatform ?? platform)) currentFavorites.Add(entry);
            allFavorites.Add(entry);
            favoriteKeysByValue[entry.Value] = key;
            RoomPreferences profile;
            if (profiles.TryGetValue(key, out profile) && profile.Notify && reminders.Add(key)) reminderKeys.Add(key);
            if (favoritePlatform == null || target.Platform == favoritePlatform || reminders.Contains(key)) AddBadgeCandidate(target);
        }

        private void RefreshGroups()
        {
            transitions.Retain(reminders);
            string selected = SelectedGroup();
            var values = new SortedSet<string>(StringComparer.CurrentCulture);
            foreach (string key in favoriteBadgeKeys)
            {
                RoomPreferences profile;
                if (profiles.TryGetValue(key, out profile) && profile.Group != "") values.Add(profile.Group);
            }
            if (groups.Count > 0 && groups.Skip(2).SequenceEqual(values)) return;
            fillingGroups = true;
            try
            {
                groups.Clear();
                groups.Add(null);
                groups.Add("");
                groups.AddRange(values);
                favoriteGroup.Items.Clear();
                favoriteGroup.Items.Add("全部分组");
                favoriteGroup.Items.Add("未分组");
                foreach (string name in values) favoriteGroup.Items.Add("组 · " + name);
                favoriteGroup.SelectedIndex = Math.Max(0, groups.IndexOf(selected));
            }
            finally { fillingGroups = false; }
        }

        private string SelectedGroup()
        {
            int index = favoriteGroup.SelectedIndex;
            return index >= 0 && index < groups.Count ? groups[index] : null;
        }

        private bool IsStarred(string key)
        {
            RoomPreferences profile;
            return profiles.TryGetValue(key, out profile) && profile.Starred;
        }

        private void MarkBadgeTime(string key, RoomStateKind state, DateTime observed)
        {
            badgeTimes[key] = observed;
            if (state == RoomStateKind.Live && observed.AddSeconds(150) < nextBadgeExpiry)
                nextBadgeExpiry = observed.AddSeconds(150);
        }

        private void ExpireLiveBadges(DateTime now)
        {
            if (now < nextBadgeExpiry) return;
            nextBadgeExpiry = DateTime.MaxValue;
            foreach (var pair in badgeTimes)
            {
                RoomStateKind state;
                if (!roomBadges.TryGetValue(pair.Key, out state) || state != RoomStateKind.Live) continue;
                var expiry = pair.Value.AddSeconds(150);
                if (now < expiry)
                {
                    if (expiry < nextBadgeExpiry) nextBadgeExpiry = expiry;
                    continue;
                }
                roomBadges[pair.Key] = RoomStateKind.Unknown;
                badgeHints[pair.Key] = "上次开播状态已过期，等待重新查询。";
                dirtyBadgeKeys.Add(pair.Key);
                if (favoriteBadgeKeys.Contains(pair.Key)) badgeOrderChanged = true;
            }
        }

        private void CheckReminder(Target target, string key, RoomStateKind current, DateTime observed)
        {
            if (!reminders.Contains(key) || !transitions.Observe(key, current, observed)
                || !form.Visible || form.Disposing || !Application.MessageLoop) return;
            try
            {
                if (reminderIcon == null)
                    reminderIcon = new NotifyIcon { Icon = form.Icon ?? SystemIcons.Information, Text = JuboBrand.Title };
                string name = FavoriteName(target, favorites);
                reminderIcon.Visible = true;
                reminderIcon.ShowBalloonTip(8000, "关注的主播开播了",
                    PlatformName(target.Platform) + " · " + name, ToolTipIcon.Info);
                hideReminder.Stop();
                hideReminder.Start();
            }
            catch (Exception ex) { Diagnostics.Report("开播提醒", ex); }
        }

        private void RefreshWatching()
        {
            var active = new HashSet<string>(sessions.Where(s => s.Target != null && !s.Ended && !s.UserStopped
                && s.HistoryRecorded && !PlaybackDetached(s)).Select(s => WorkbenchAvatarService.Key(s.Target)));
            if (watching.SetEquals(active)) return;
            active.SymmetricExceptWith(watching);
            watching.SymmetricExceptWith(active);
            foreach (string key in active) UpdateFavoriteDetails(key);
        }

        private string FavoriteMeta(WorkbenchRoomItem room)
        {
            DateTime observed;
            RoomPreferences profile;
            string group = profiles.TryGetValue(room.Key, out profile) ? profile.Group : "";
            string source = PlatformName(room.Key.Substring(0, room.Key.IndexOf(':')));
            return source + " · " + room.Room + (badgeTimes.TryGetValue(room.Key, out observed)
                ? " · " + observed.ToLocalTime().ToString("HH:mm") : "") + (group == "" ? "" : " · " + group);
        }

        private string FavoriteTip(WorkbenchRoomItem room)
        {
            RoomPreferences profile;
            DateTime observed;
            string hint = BadgeHint(room.Key);
            string time = badgeTimes.TryGetValue(room.Key, out observed) ? "上次查询 " + observed.ToLocalTime().ToString("MM-dd HH:mm:ss") : "";
            var lines = new List<string> { room.Name, time, hint };
            if (profiles.TryGetValue(room.Key, out profile))
            {
                if (profile.Group != "") lines.Add("分组 · " + profile.Group);
                if (profile.Notify) lines.Add("已开启开播提醒");
                if (profile.OverridesPlayback) lines.Add("已保存房间播放选项");
            }
            lines.Add("右键修改房间设置");
            return string.Join("\r\n", lines.Where(line => !string.IsNullOrEmpty(line)));
        }

        private void UpdateFavoriteDetails(string key)
        {
            WorkbenchRoomItem room;
            if (!homeItems.TryGetValue(key, out room)) return;
            room.Meta = FavoriteMeta(room);
            room.StateHint = FavoriteTip(room);
            room.Watching = watching.Contains(key);
            favoritesBrowser.RefreshRoom(key);
        }

        private void FilterHomeCards()
        {
            if (!workbenchReady || fillingGroups) return;
            string search = favoriteSearch.Text.Trim(), group = SelectedGroup();
            var result = new List<WorkbenchRoomItem>();
            int pending = 0;
            foreach (var favorite in HomeSource)
            {
                string key = favoriteKeysByValue[favorite.Value];
                WorkbenchRoomItem card;
                if (!homeItems.TryGetValue(key, out card)) continue;
                RoomPreferences profile;
                profiles.TryGetValue(key, out profile);
                string category = profile == null ? "" : profile.Group;
                if (onlyStarred.Selected && !card.Starred || group != null && group != category) continue;
                if (search.Length > 0 && favorite.Key.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0
                    && key.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0
                    && category.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0
                    && PlatformName(key.Substring(0, key.IndexOf(':'))).IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0) continue;
                RoomStateKind state;
                if (!roomBadges.TryGetValue(key, out state) || state == RoomStateKind.Unknown) pending++;
                if (!onlyLive.Selected || card.Live) result.Add(card);
            }
            favLabel.Text = (favoritePlatform == null ? "全部" : PlatformName(favoritePlatform)) + " " + result.Count + "/" + HomeSource.Count;
            enhanceTip.SetToolTip(favLabel, "显示 " + result.Count + " 个收藏，" + pending + " 个房间状态待确认。");
            favoritesBrowser.EmptyText = allFavorites.Count == 0 ? "还没有收藏，输入房间号后可加入收藏。"
                : HomeSource.Count == 0 ? PlatformName(favoritePlatform) + "还没有收藏。点上方「全部」查看其他平台。"
                : onlyLive.Selected && pending > 0 ? "暂无确认在播的房间，另有 " + pending + " 个状态待确认。"
                : "没有符合条件的收藏。可调整平台、分组或搜索条件。";
            favoritesBrowser.SetItems(result);
            SyncWorkbenchActions();
        }

        private int LayoutFavoriteBar(int width, int y)
        {
            bool tight = width < Px(535);
            int gap = Px(tight ? 4 : 6), height = Px(30);
            int button = tight ? Math.Min(Px(58), (width - gap * 4) / 5) : Px(74);
            int actions = 5 * button + gap * 4;
            int x = width - actions;
            bool separateHeader = x < Px(88);
            int header = separateHeader ? width : width >= Px(980) ? Px(108) : x - gap;
            favLabel.SetBounds(0, y, header, height);
            if (separateHeader) y += height;
            editRoom.Text = tight ? "设置" : "房间设置";
            importFav.Text = tight ? "导入" : "导入收藏";
            exportFav.Text = tight ? "导出" : "导出收藏";
            addFav.Text = tight ? "加入" : "加入收藏";
            delFav.Text = tight ? "删除" : "删除收藏";
            foreach (Control action in new Control[] { editRoom, importFav, exportFav, addFav, delFav })
            { action.SetBounds(x, y, button, height); x += button + gap; }

            bool single = width >= Px(980);
            int left = single ? header + gap : 0;
            int right = single ? width - actions - gap : width;
            if (!single) y += height + gap;
            int toggle = Px(tight ? 64 : 70);
            x = left;
            foreach (Control control in new Control[] { onlyLive, onlyStarred })
            { control.SetBounds(x, y, toggle, height); x += toggle + gap; }
            if (right - x < Px(198)) { x = left; y += height + gap; }
            int groupWidth = Math.Min(Px(126), (right - x - gap) / 2);
            favoriteGroup.SetBounds(x, y, groupWidth, height);
            favoriteGroup.DropDownWidth = Math.Max(groupWidth, Px(224));
            x += groupWidth + gap;
            favoriteSearch.SetBounds(x, y, right - x, height);
            return y + height + gap;
        }
    }
}
