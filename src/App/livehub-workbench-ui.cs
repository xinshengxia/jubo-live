using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

internal static partial class LiveHub
{
    // The workbench routes room commands by room key.
    private sealed partial class LauncherUi
    {
        internal readonly Dictionary<string, Panel> workbenchPages = new Dictionary<string, Panel>();
        private readonly Dictionary<string, WorkbenchNavigationButton> workbenchNavigation = new Dictionary<string, WorkbenchNavigationButton>();
        private readonly Dictionary<string, ModernButton> recentPlatformButtons = new Dictionary<string, ModernButton>();
        private readonly List<Font> workbenchFonts = new List<Font>();
        private bool workbenchReady, workbenchLayoutBusy, syncingWorkbench;
        // 导入/导出进行中：两个批量按钮防重入，完成后由 SyncWorkbenchActions 恢复。
        private bool favoritesTransferBusy;
        internal string workbenchPage = "favorites";
        private string workbenchIdleHint;
        private WorkbenchPanel workbenchContent, workbenchLaunch, workbenchFooter;
        private Panel workbenchHost, workbenchModels;
        private ModernButton lightTheme, darkTheme;
        private readonly ModernButton jumpLive = new ModernButton();

        private void SelectTheme(bool dark)
        {
            if (dark == ModernTheme.IsDark) return;
            try
            {
                if (WorkbenchDanmakuUi.SelectTheme(appearancePage, dark)) return;
            }
            catch (Exception ex) { Diagnostics.Report("保存主题", ex); }
            status.Text = "主题未保存，请稍后重试。";
        }

        private void HighlightTheme()
        {
            lightTheme.Selected = !ModernTheme.IsDark;
            darkTheme.Selected = ModernTheme.IsDark;
        }

        private FlowLayoutPanel workbenchSessionActions;
        // 观看会话页的同步基线/中继计数（只读）与「标记音画异常」入口。
        private Label workbenchSessionSync;
        private Button avSyncMark = new ModernButton();
        private WorkbenchStrip workbenchChrome, workbenchSidebar, workbenchSidebarFooter;
        private Label workbenchTitle, workbenchSubtitle, workbenchBrand;
        private WorkbenchBrandMark workbenchBrandMark, workbenchChromeIcon;
        private Label workbenchChromeBrand, workbenchChromeHint;
        private TrafficDot workbenchChromeMin, workbenchChromeMax, workbenchChromeClose;
        private Label workbenchWatchGroup, workbenchSettingsGroup, workbenchSessionsEmpty;
        private WorkbenchGlyph workbenchHomeIcon, workbenchHomeAvatar;
        private WorkbenchFillStrip workbenchPlatformStrip, recentPlatformStrip;
        private readonly List<Label> workbenchScopeLabels = new List<Label>();
        private Label workbenchLaunchHint, workbenchFavoritesHint, workbenchRecentHint, workbenchSessionHint;
        private Label workbenchPlayerHelp;
        private WorkbenchRoomBrowser favoritesBrowser, recentBrowser;
        private ModernButton recentOpenMpv, recentOpenPot, workbenchStatusCancel;
        private bool workbenchStatusCancelVisible;
        private ModernButton workbenchHomeSessions;
        private WorkbenchPanel workbenchHomeCard;
        private Label workbenchHomeHeader, workbenchHomeTitle, workbenchHomeMeta, workbenchHomeState;
        private AntdUI.Button workbenchHomeReopen;
        private Panel workbenchHomeList;
        private sealed class HomeSessionRow
        {
            internal WorkbenchPanel Card;
            internal WorkbenchGlyph Avatar;
            internal Label Title, Meta, State;
            internal AntdUI.Button Reopen;
            internal PlaybackSession Session;
            internal Target Target;
            internal bool Active = true;
        }
        private readonly List<HomeSessionRow> workbenchHomeRows = new List<HomeSessionRow>();
        private WorkbenchPanel workbenchPlayerCard, workbenchPlayerPreferences;
        private ComboBox workbenchQuality, workbenchBuffer, workbenchDanmaku, workbenchEnhance;
        private ComboBox mpvStyle, potStyle;
        private ComboBox waitAfterOffline, monitorRoom, biliRelay, potResume;
        private ModernButton getMpv, getYtdlp, getUpdate, sidebarMpv;
        private System.Threading.CancellationTokenSource toolDownload;
        private System.Threading.CancellationTokenSource potStylePreparation;
        private readonly List<Label> workbenchPlayerCaptions = new List<Label>();
        private LookupUi workbenchLookup;
        private Control workbenchDanmakuPage, appearancePage;

        private Label WorkbenchLabel(string name, string text, bool secondary)
        {
            ModernLabel label = new ModernLabel(); label.Name = name; label.Text = text;
            label.TextAlign = ContentAlignment.MiddleLeft; label.AutoEllipsis = true;
            label.Role = secondary ? ModernLabel.RoleKind.Secondary : ModernLabel.RoleKind.Normal;
            WorkbenchFont(label, 12, FontStyle.Regular);
            return label;
        }

        private void WorkbenchFont(Control control, float pixels, FontStyle style)
        {
            Font font = WorkbenchFonts.Create(pixels, style);
            workbenchFonts.Add(font); DpiLayout.SetDesignFont(control, font);
        }

        private ModernButton WorkbenchButton(string name, string text, Action click)
        {
            ModernButton button = new ModernButton(); button.Name = name; button.Text = text;
            if (click != null) button.Click += delegate { click(); };
            return button;
        }

        private Label ChromeButton(string name, string text, Action click)
        {
            Label button = WorkbenchLabel(name, text, true);
            button.AutoSize = false; button.TextAlign = ContentAlignment.MiddleCenter;
            button.Cursor = Cursors.Hand;
            button.Click += delegate { if (click != null) click(); };
            return button;
        }

        private AntdUI.Button WorkbenchAntdButton(string name, string text, Action click)
        {
            Font font = WorkbenchFonts.Create(12f, FontStyle.Regular);
            workbenchFonts.Add(font);
            AntdUI.Button button = new AntdUI.Button { Name = name, Text = text, AutoSize = false,
                Height = Px(30), Radius = 7, Font = font };
            DpiLayout.SetDesignFont(button, font);
            if (click != null) button.Click += delegate { click(); };
            return button;
        }

        private void BuildWorkbench()
        {
            AntdUiBridge.Initialize();
            List<Control> oldControls = new List<Control>();
            foreach (Control child in form.Controls) oldControls.Add(child);
            form.SuspendLayout();
            try
            {
                form.Controls.Clear(); form.Tag = this; form.AutoScroll = false; form.AutoScrollMinSize = Size.Empty;
                // ⚠️ 原来是 Px(1024) × Px(866)：1.18 的竖长比例，正是用户说的「上下太长、
                //    左右宽度不够」的结构性根因（200% 下 = 2048×1732，比 2560×1504 的工作区
                //    还高，底部被任务栏裁掉）。现在用宽扁的设计基准 1240×720；真实启动时
                //    Load 里再按当前显示器工作区自适应一次（ApplyWorkbenchDefaultBounds）。
                form.ClientSize = new Size(Px(1240), Px(720));
                form.MinimumSize = new Size(Px(760), Px(520));
                form.Load += delegate { ApplyWorkbenchDefaultBounds(); };
                // Draft shell: a 34px chrome strip across the top, then the flat
                // sidebar (own surface tone, hairline right border) and content.
                workbenchChrome = new WorkbenchStrip { Name = "workbenchChrome", Edge = WorkbenchStrip.EdgeKind.Bottom };
                workbenchSidebar = new WorkbenchStrip { Name = "workbenchSidebar", Edge = WorkbenchStrip.EdgeKind.Right, AutoScroll = true };
                workbenchSidebarFooter = new WorkbenchStrip { Name = "workbenchSidebarFooter", Edge = WorkbenchStrip.EdgeKind.Right };
                workbenchContent = new WorkbenchPanel { Name = "workbenchContent" };
                workbenchHost = new WorkbenchPanel { Name = "workbenchPageHost" };
                workbenchFooter = new WorkbenchPanel { Name = "workbenchFooter" };
                workbenchModels = new WorkbenchPanel { Name = "workbenchModels", Visible = false };
                form.Controls.Add(workbenchChrome); form.Controls.Add(workbenchSidebar); form.Controls.Add(workbenchSidebarFooter);
                form.Controls.Add(workbenchContent); form.Controls.Add(workbenchModels);
                workbenchTitle = WorkbenchLabel("workbenchTitle", "我的收藏", false);
                WorkbenchFont(workbenchTitle, 23, FontStyle.Bold);
                workbenchSubtitle = WorkbenchLabel("workbenchSubtitle", "在播放窗口按 Ctrl+R 刷新直播流（mpv / PotPlayer）。", true);
                workbenchContent.Controls.Add(workbenchTitle); workbenchContent.Controls.Add(workbenchSubtitle);
                workbenchContent.Controls.Add(workbenchHost); workbenchContent.Controls.Add(workbenchFooter);
                workbenchBrandMark = new WorkbenchBrandMark { Name = "workbenchBrandMark" };
                workbenchBrand = WorkbenchLabel("workbenchBrand", JuboBrand.Short, false); WorkbenchFont(workbenchBrand, 19, FontStyle.Bold);
                workbenchWatchGroup = WorkbenchLabel("workbenchWatchGroup", "观看", true);
                workbenchSettingsGroup = WorkbenchLabel("workbenchSettingsGroup", "设置与账号", true);
                getUpdate = WorkbenchButton("workbenchCheckAppUpdate", "检查更新", OpenUpdatesFromSidebar);
                getUpdate.Style = ModernButton.Kind.Secondary;
                getUpdate.ShowUpdateIcon = true;
                WorkbenchFont(getUpdate, 12, FontStyle.Regular);
                workbenchSidebarFooter.Controls.Add(getUpdate);
                sidebarMpv = WorkbenchButton("workbenchUpdateMpv", "更新 mpv", RunMpvSetup);
                sidebarMpv.Style = ModernButton.Kind.Secondary;
                WorkbenchFont(sidebarMpv, 12, FontStyle.Regular);
                workbenchSidebarFooter.Controls.Add(sidebarMpv);
                workbenchChromeIcon = new WorkbenchBrandMark { Name = "workbenchChromeIcon" };
                workbenchChromeBrand = WorkbenchLabel("workbenchChromeBrand", JuboBrand.Title, true);
                workbenchChromeHint = WorkbenchLabel("workbenchChromeHint", "本地播放器 · 四平台", true);
                workbenchChromeHint.TextAlign = ContentAlignment.MiddleRight;
                workbenchChromeClose = new TrafficDot("close", delegate { form.Close(); }) { Name = "workbenchChromeClose" };
                workbenchChromeMin = new TrafficDot("min", delegate { form.WindowState = FormWindowState.Minimized; }) { Name = "workbenchChromeMin" };
                workbenchChromeMax = new TrafficDot("max", delegate { WorkbenchWindowDrag.ToggleMaximize(form); }) { Name = "workbenchChromeMax" };
                enhanceTip.SetToolTip(workbenchChromeMin, "最小化");
                enhanceTip.SetToolTip(workbenchChromeMax, "最大化 / 还原");
                enhanceTip.SetToolTip(workbenchChromeClose, "关闭");
                form.SizeChanged += delegate { workbenchChromeMax.Restore = form.WindowState == FormWindowState.Maximized; };
                WorkbenchFont(workbenchWatchGroup, 10, FontStyle.Regular);
                WorkbenchFont(workbenchSettingsGroup, 10, FontStyle.Regular);
                WorkbenchFont(workbenchChromeBrand, 11, FontStyle.Regular);
                WorkbenchFont(workbenchChromeHint, 11, FontStyle.Regular);
                workbenchChrome.Controls.AddRange(new Control[] { workbenchChromeIcon, workbenchChromeBrand, workbenchChromeHint, workbenchChromeMin, workbenchChromeMax, workbenchChromeClose });
                workbenchChrome.MouseDown += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) WorkbenchWindowDrag.Begin(form); };
                workbenchChrome.DoubleClick += delegate { WorkbenchWindowDrag.ToggleMaximize(form); };
                foreach (Control drag in new Control[] { workbenchChromeIcon, workbenchChromeBrand, workbenchChromeHint })
                {
                    drag.MouseDown += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) WorkbenchWindowDrag.Begin(form); };
                    drag.DoubleClick += delegate { WorkbenchWindowDrag.ToggleMaximize(form); };
                }
                lightTheme = WorkbenchButton("sidebarLight", "☀ 浅色", delegate { SelectTheme(false); });
                darkTheme = WorkbenchButton("sidebarDark", "☾ 深色", delegate { SelectTheme(true); });
                foreach (var button in new[] { lightTheme, darkTheme })
                {
                    button.Tab = true;
                    WorkbenchFont(button, 12, FontStyle.Regular);
                    workbenchSidebar.Controls.Add(button);
                }
                HighlightTheme();
                ModernTheme.Changed += HighlightTheme;
                form.Disposed += delegate { ModernTheme.Changed -= HighlightTheme; };
                workbenchSidebar.Controls.AddRange(new Control[] { workbenchBrandMark, workbenchBrand,
                    workbenchWatchGroup, workbenchSettingsGroup });
                string[] keys = { "favorites", "recent", "lookup", "sessions", "players", "appearance", "danmaku", "accounts", "data" };
                string[] titles = { "我的收藏", "最近播放", "查找主播", "观看会话", "播放器与画质", "界面与字体", "弹幕与 SC 设置", "账号与登录", "本地数据 / 平台状态" };
                string[] compactTitles = { "收藏", "最近", "搜索", "会话", "播放器", "字体", "弹幕", "账号", "数据" };
                string[] glyphs = { "star", "history", "search", "monitor", "settings", "type", "chat", "user", "folder" };
                for (int i = 0; i < keys.Length; i++)
                {
                    string key = keys[i];
                    WorkbenchNavigationButton nav = new WorkbenchNavigationButton { Name = "workbenchNav_" + key, Text = titles[i],
                        AccessibleName = titles[i], ShortTitle = compactTitles[i], Glyph = glyphs[i] };
                    enhanceTip.SetToolTip(nav, titles[i]);
                    nav.Click += delegate { SelectWorkbenchPage(key); };
                    WorkbenchFont(nav, 11f, FontStyle.Bold);
                    workbenchNavigation.Add(key, nav); workbenchSidebar.Controls.Add(nav);
                    WorkbenchPanel page = new WorkbenchPanel { Name = "workbenchPage_" + key, AutoScroll = true, Visible = false };
                    page.HandleCreated += delegate { ModernTheme.ApplyScrollbarTheme(page); };
                    workbenchPages.Add(key, page); workbenchHost.Controls.Add(page);
                }
                BuildUpdatesPage();
                status.Parent = workbenchFooter; status.AutoEllipsis = true;
                WorkbenchFont(status, 11, FontStyle.Regular);
                workbenchFooter.Paint += delegate(object sender, PaintEventArgs e)
                {
                    using (Pen line = new Pen(ModernTheme.Border))
                        e.Graphics.DrawLine(line, 0, 0, workbenchFooter.Width, 0);
                    int size = Px(13), top = Math.Max(0, (workbenchFooter.Height - size) / 2);
                    using (Pen pen = new Pen(ModernTheme.TextSecondary, Math.Max(1f, DpiLayout.For(workbenchFooter))))
                    {
                        pen.StartCap = pen.EndCap = LineCap.Round;
                        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                        e.Graphics.DrawEllipse(pen, 0, top, size, size);
                        e.Graphics.DrawLines(pen, new[] { new Point(Px(3), top + size / 2), new Point(Px(5), top + size - Px(4)), new Point(Px(10), top + Px(4)) });
                    }
                };
                workbenchStatusCancel = WorkbenchButton("workbenchStatusCancel", "取消启动", CancelWorkbenchLaunch);
                workbenchFooter.Controls.Add(workbenchStatusCancel);
                InitFavoriteUndo();
                BuildWorkbenchFavorites(); BuildWorkbenchRecent(); BuildWorkbenchSessions();
                BuildWorkbenchPlayers(); BuildWorkbenchLookup();
                appearancePage = WorkbenchDanmakuUi.BuildAppearance(form, RefreshWorkbenchSavedPreferences, delegate { SelectWorkbenchPage("danmaku"); });
                workbenchPages["appearance"].Controls.Add(appearancePage);
                workbenchDanmakuPage = WorkbenchDanmakuUi.Build(form, RefreshWorkbenchSavedPreferences);
                workbenchDanmakuPage.Dock = DockStyle.Fill; workbenchPages["danmaku"].Controls.Add(workbenchDanmakuPage);
                Control accounts = WorkbenchDataUi.BuildAccounts(form); accounts.Dock = DockStyle.Fill; workbenchPages["accounts"].Controls.Add(accounts);
                Control data = WorkbenchDataUi.BuildData(form); data.Dock = DockStyle.Fill; workbenchPages["data"].Controls.Add(data);
                foreach (Control child in oldControls)
                    if (child.Parent == null) { workbenchModels.Controls.Add(child); child.Visible = false; }
                foreach (Control child in workbenchModels.Controls) child.Visible = false;
                ((ModernButton)openMpv).Style = ModernButton.Kind.Primary;
                ((ModernButton)inputHelp).Style = ModernButton.Kind.Subtle;
                ((ModernButton)danmakuSettings).Style = ModernButton.Kind.Subtle;
                WorkbenchFont(inputHelp, 11, FontStyle.Regular);
                WorkbenchFont(openMpv, 13, FontStyle.Regular);
                WorkbenchFont(openPot, 13, FontStyle.Regular);
                WorkbenchFont(cancelLaunch, 13, FontStyle.Regular);
                WorkbenchFont(addFav, 12, FontStyle.Regular);
                WorkbenchFont(delFav, 12, FontStyle.Regular);
                WorkbenchFont(importFav, 12, FontStyle.Regular);
                WorkbenchFont(exportFav, 12, FontStyle.Regular);
                WorkbenchFont(danmakuSettings, 11, FontStyle.Regular);
                WorkbenchFont(workbenchStatusCancel, 12, FontStyle.Regular);
                WorkbenchFont(qualityBox, 12, FontStyle.Regular);
                WorkbenchFont(bufferBox, 12, FontStyle.Regular);
                WorkbenchFont(danmakuBox, 12, FontStyle.Regular);
                WorkbenchFont(scBox, 12, FontStyle.Regular);
                WorkbenchFont(enhanceBox, 12, FontStyle.Regular);
                cancelLaunch.EnabledChanged += delegate { SyncWorkbenchActions(); };
                openMpv.EnabledChanged += delegate { SyncWorkbenchActions(); };
                form.Disposed += delegate
                {
                    if (workbenchLookup != null) workbenchLookup.Dispose();
                    workbenchAvatars.Dispose();
                    foreach (Font font in workbenchFonts) font.Dispose();
                };
                workbenchReady = true;
                SelectWorkbenchPage("favorites");
            }
            finally { form.ResumeLayout(false); }
        }

        private void BuildWorkbenchFavorites()
        {
            Panel page = workbenchPages["favorites"];
            workbenchLaunch = new WorkbenchPanel { Name = "workbenchLaunch", IsCard = true };
            page.Controls.Add(workbenchLaunch);
            workbenchPlatformStrip = new WorkbenchFillStrip { Name = "workbenchPlatformStrip",
                AccessibleName = "收藏平台", AccessibleRole = AccessibleRole.PageTabList };
            workbenchLaunch.Controls.Add(workbenchPlatformStrip);
            allPlatforms = WorkbenchButton("favoriteAllPlatforms", "全部", delegate { SelectFavoritePlatform(null); });
            allPlatforms.AccessibleName = "全部平台";
            workbenchPlatformStrip.Controls.Add(allPlatforms);
            foreach (string p in platforms)
            {
                ModernButton tab = platformButtons[p];
                tab.Name = "favoritePlatform_" + p;
                tab.AccessibleName = "收藏平台 " + PlatformName(p);
                workbenchPlatformStrip.Controls.Add(tab);
            }
            foreach (ModernButton tab in workbenchPlatformStrip.Controls)
            {
                tab.Tab = true;
                WorkbenchFont(tab, 12, FontStyle.Regular);
            }
            favoriteInputPlatform = WorkbenchLabel("favoriteInputPlatform", "", true);
            WorkbenchFont(favoriteInputPlatform, 11, FontStyle.Regular);
            workbenchLaunch.Controls.Add(favoriteInputPlatform);
            foreach (Control child in new Control[] { input, inputHelp, openMpv, openPot, cancelLaunch,
                qualityLabel, qualityBox, bufferLabel, bufferBox, danmakuLabel, danmakuBox,
                scLabel, scBox, enhanceLabel, enhanceBox, danmakuSettings }) child.Parent = workbenchLaunch;
            input.Inner.AccessibleName = "房间号、直播链接或分享文案";
            input.Inner.HandleCreated += delegate { RefreshInputCue(); };
            workbenchLaunchHint = WorkbenchLabel("workbenchLaunchHint", "画质、缓冲、弹幕用于本次播放。多开省资源仅本次运行有效。", true);
            WorkbenchFont(workbenchLaunchHint, 11, FontStyle.Regular);
            workbenchLaunch.Controls.Add(workbenchLaunchHint);
            // Draft quick settings: an 11px label with a 10px scope hint on the
            // right ("本次" / "保存 / 实时" / "保存 / mpv") and a 12px select.
            Control[] launchLabels = { qualityLabel, bufferLabel, danmakuLabel, scLabel, enhanceLabel };
            string[] scopes = { "本次", "本次", "本次", "保存 / 实时", "保存 / mpv" };
            for (int i = 0; i < launchLabels.Length; i++)
            {
                WorkbenchFont(launchLabels[i], 11, FontStyle.Regular);
                Label scope = WorkbenchLabel("workbenchScope" + i, scopes[i], true);
                scope.TextAlign = ContentAlignment.MiddleRight;
                WorkbenchFont(scope, 10, FontStyle.Regular);
                workbenchScopeLabels.Add(scope);
                workbenchLaunch.Controls.Add(scope);
            }
            favoritesBrowser = new WorkbenchRoomBrowser { Name = "favoritesBrowser", Cards = true, AccessibleName = "收藏房间" };
            favoritesBrowser.SelectionChanged += SelectWorkbenchRoom;
            favoritesBrowser.OpenRequested += LaunchWorkbenchRoom;
            favoritesBrowser.ChooseRequested += SelectWorkbenchRoom;
            favoritesBrowser.DeleteRequested += delegate(string key) { if (!favoritesTransferBusy) DeleteFavorite(key); };
            page.Controls.Add(favoritesBrowser);
            // 批量导入/导出与加入/删除同排；文案与按钮状态随收藏数量在布局/同步里维护。
            importFav.Name = "importFav"; importFav.Text = "导入收藏";
            exportFav.Name = "exportFav"; exportFav.Text = "导出收藏";
            favLabel.Parent = page; addFav.Parent = page; delFav.Parent = page;
            importFav.Parent = page; exportFav.Parent = page;
            // Draft section head: 14px semibold ink title, quiet secondary count.
            ModernLabel favoritesHeading = favLabel as ModernLabel;
            if (favoritesHeading != null) favoritesHeading.Role = ModernLabel.RoleKind.Normal;
            WorkbenchFont(favLabel, 14, FontStyle.Bold);
            workbenchFavoritesHint = WorkbenchLabel("workbenchFavoritesHint", "双击或回车按房间偏好播放，Shift+回车用 PotPlayer。右键修改房间设置。", true);
            WorkbenchFont(workbenchFavoritesHint, 12, FontStyle.Regular);
            page.Controls.Add(workbenchFavoritesHint);
            BuildFavoriteFilters(page);
            workbenchHomeIcon = new WorkbenchGlyph { Name = "workbenchHomeIcon", Tiled = false, IconSize = 16, Glyph = "monitor-play" };
            page.Controls.Add(workbenchHomeIcon);
            workbenchHomeHeader = WorkbenchLabel("workbenchHomeHeader", "正在观看 / 最近打开", false);
            WorkbenchFont(workbenchHomeHeader, 14, FontStyle.Bold);
            page.Controls.Add(workbenchHomeHeader);
            workbenchHomeSessions = WorkbenchButton("workbenchHomeSessions", "全部会话 →", delegate { SelectWorkbenchPage("sessions"); });
            workbenchHomeSessions.Style = ModernButton.Kind.Subtle;
            WorkbenchFont(workbenchHomeSessions, 12, FontStyle.Regular);
            page.Controls.Add(workbenchHomeSessions);
            workbenchHomeList = new Panel { Name = "workbenchHomeList", AutoScroll = true };
            workbenchHomeList.HandleCreated += delegate { ModernTheme.ApplyScrollbarTheme(workbenchHomeList); };
            page.Controls.Add(workbenchHomeList);
            HomeSessionRow first = CreateHomeSessionRow();
            workbenchHomeCard = first.Card;
            workbenchHomeAvatar = first.Avatar;
            workbenchHomeTitle = first.Title;
            workbenchHomeMeta = first.Meta;
            workbenchHomeState = first.State;
            workbenchHomeReopen = first.Reopen;
            // DpiForm captures the control tree once. Reserve every row before
            // that capture so sessions opened later inherit the same scaling.
            while (workbenchHomeRows.Count < 24) CreateHomeSessionRow();
        }

        private HomeSessionRow CreateHomeSessionRow()
        {
            int index = workbenchHomeRows.Count;
            string suffix = index == 0 ? "" : index.ToString();
            HomeSessionRow row = new HomeSessionRow();
            row.Active = index == 0;
            row.Card = new WorkbenchPanel { Name = "workbenchHomeSession" + suffix, IsCard = true, Visible = row.Active };
            row.Avatar = new WorkbenchGlyph { Name = "workbenchHomeAvatar" + suffix, Tiled = true, IconSize = 15, Glyph = "monitor-play" };
            row.Title = WorkbenchLabel("workbenchHomeTitle" + suffix, "暂无播放记录", false);
            WorkbenchFont(row.Title, 13, FontStyle.Bold);
            row.Meta = WorkbenchLabel("workbenchHomeMeta" + suffix, "打开房间后，这里保留最近播放。", true);
            WorkbenchFont(row.Meta, 11, FontStyle.Regular);
            row.State = WorkbenchLabel("workbenchHomeState" + suffix, "", true);
            WorkbenchFont(row.State, 11, FontStyle.Regular);
            row.Reopen = WorkbenchAntdButton("workbenchHomeReopen" + suffix, "重新打开", delegate
            {
                if (row.Target == null || !CanStartPlayback) return;
                RefreshWorkbenchAvatar(row.Target);
                input.Text = row.Target.Platform + ":" + row.Target.Room;
                if (row.Session != null)
                {
                    qualityBox.SelectedIndex = row.Target.Quality == "smooth" ? 2 : row.Target.Quality == "high" ? 1 : 0;
                    bufferBox.SelectedIndex = BufferIndex(row.Target);
                    danmakuBox.SelectedIndex = row.Target.DanmakuMode == "on" ? 1 : row.Target.DanmakuMode == "off" ? 2 : 0;
                }
                if (row.Session != null) LaunchWithRoomOptions(row.Session.Player, null, row.Target);
                else Launch(PreferredRoomPlayer(WorkbenchAvatarService.Key(row.Target)));
            });
            row.Card.Controls.AddRange(new Control[] { row.Avatar, row.Title, row.Meta, row.State, row.Reopen });
            workbenchHomeRows.Add(row);
            workbenchHomeList.Controls.Add(row.Card);
            return row;
        }

        private void BuildWorkbenchRecent()
        {
            Panel page = workbenchPages["recent"];
            foreach (string p in platforms)
            {
                string chosen = p;
                ModernButton button = WorkbenchButton("recentPlatform_" + p, PlatformName(p), delegate { SetWorkbenchPlatform(chosen); });
                button.Tab = true;
                recentPlatformButtons.Add(p, button); page.Controls.Add(button);
            }
            recentPlatformStrip = new WorkbenchFillStrip { Name = "recentPlatformStrip", Visible = false };
            page.Controls.Add(recentPlatformStrip);
            recentLabel.Parent = page;
            recentLabel.TextAlign = ContentAlignment.MiddleLeft;
            ModernLabel recentHeading = recentLabel as ModernLabel;
            if (recentHeading != null) recentHeading.Role = ModernLabel.RoleKind.Normal;
            WorkbenchFont(recentLabel, 14, FontStyle.Bold);
            workbenchRecentHint = WorkbenchLabel("workbenchRecentHint", "双击按房间偏好播放，Shift+回车用 PotPlayer。", true);
            WorkbenchFont(workbenchRecentHint, 12, FontStyle.Regular);
            recentOpenMpv = WorkbenchButton("recentOpenMpv", "用 mpv 打开选中房间", delegate { LaunchWorkbenchRoom(recentBrowser.SelectedRoomKey, "mpv"); });
            recentOpenPot = WorkbenchButton("recentOpenPot", "用 PotPlayer 打开选中房间", delegate { LaunchWorkbenchRoom(recentBrowser.SelectedRoomKey, "potplayer"); });
            WorkbenchFont(recentOpenMpv, 12, FontStyle.Regular); WorkbenchFont(recentOpenPot, 12, FontStyle.Regular);
            recentBrowser = new WorkbenchRoomBrowser { Name = "recentBrowser", Cards = false, AccessibleName = "最近播放记录" };
            recentBrowser.DefaultPlayer = PreferredRoomPlayer;
            recentBrowser.SelectionChanged += SelectWorkbenchRoom;
            recentBrowser.OpenRequested += LaunchWorkbenchRoom;
            page.Controls.AddRange(new Control[] { workbenchRecentHint, recentOpenMpv, recentOpenPot, recentBrowser });
        }

        private void BuildWorkbenchSessions()
        {
            Panel page = workbenchPages["sessions"];
            sessionsLabel.Parent = page; reopen.Parent = page; sessionsList.Parent = page;
            workbenchSessionActions = new FlowLayoutPanel { Name = "workbenchSessionActions", WrapContents = true, AutoSize = false, Margin = Padding.Empty, Padding = Padding.Empty };
            stopSession.Name = "workbenchStopSession"; stopSession.Text = "停止此会话";
            jumpLive.Name = "workbenchJumpLive"; jumpLive.Text = "追到直播";
            jumpLive.Enabled = false;
            jumpLive.Click += delegate { status.Text = RequestLiveJump(SelectedPlaybackSession()); };
            enhanceTip.SetToolTip(jumpLive, "仅 mpv 中转直播，快捷键 Ctrl+L。只在当前连续缓存内快进。");
            resyncSession.Name = "workbenchResyncSession"; resyncSession.Text = "重新同步";
            avSyncMark.Name = "workbenchAvSyncMark"; avSyncMark.Text = "标记音画异常";
            enhanceTip.SetToolTip(avSyncMark, "记录选中会话的最新播放器采样和中继计数。");
            alternativePlayback.Name = "workbenchAlternative"; alternativePlayback.Text = "换个方式";
            enhanceTip.SetToolTip(alternativePlayback, "换播放器或切换 B 站直连与中转。另开窗口，保留原会话。");
            alternativePlayback.Click += delegate { ShowAlternativePlayback(); };
            var feedback = WorkbenchButton("workbenchFeedback", "反馈摘要", ShowFeedbackSummary);
            foreach (Button action in new[] { reopen, alternativePlayback, jumpLive, resyncSession, stopSession, avSyncMark, feedback })
            {
                action.AutoSize = false;
                action.Size = new Size(Px(action == reopen ? 190 : action == avSyncMark ? 140 : 110), Px(30));
                action.Margin = new Padding(0, 0, Px(8), Px(4));
                WorkbenchFont(action, 12, FontStyle.Regular);
                workbenchSessionActions.Controls.Add(action);
            }
            BuildMultiView();
            page.Controls.Add(workbenchSessionActions);
            BuildPlaybackHealth(page);
            stopSession.Click += delegate { CloseSelectedPlayback(false); };
            resyncSession.Click += delegate { CloseSelectedPlayback(true); };
            avSyncMark.Click += delegate { MarkSelectedAvSyncIssue(); };
            sessionsList.SelectedIndexChanged += delegate { UpdateSessionActions(); };
            UpdateSessionActions();
            sessionsList.Name = "workbenchSessions";
            ModernLabel sessionsHeading = sessionsLabel as ModernLabel;
            if (sessionsHeading != null) sessionsHeading.Role = ModernLabel.RoleKind.Normal;
            WorkbenchFont(sessionsLabel, 14, FontStyle.Bold);
            WorkbenchFont(reopen, 12, FontStyle.Regular);
            workbenchSessionHint = WorkbenchLabel("workbenchSessionHint", "追到直播只快进 mpv 中转缓存。重新同步会重开会话。本机积压不含平台延迟。", true);
            WorkbenchFont(workbenchSessionHint, 12, FontStyle.Regular);
            page.Controls.Add(workbenchSessionHint);
            // 只读：本程序显式传给 mpv 的同步参数 + 中继进程写下的时间线计数。
            workbenchSessionSync = WorkbenchLabel("workbenchSessionSync",
                "选择会话后显示：mpv 同步参数（video-sync/framedrop/autosync/audio-delay/缓存档）与中继时间线计数。", true);
            workbenchSessionSync.AutoSize = false; workbenchSessionSync.AutoEllipsis = false;
            WorkbenchFont(workbenchSessionSync, 11, FontStyle.Regular);
            page.Controls.Add(workbenchSessionSync);
            workbenchSessionsEmpty = WorkbenchLabel("workbenchSessionsEmpty", "暂无观看会话\r\n打开一个房间后，这里会显示会话记录。", true);
            workbenchSessionsEmpty.AutoSize = false; workbenchSessionsEmpty.TextAlign = ContentAlignment.MiddleCenter;
            WorkbenchFont(workbenchSessionsEmpty, 13, FontStyle.Regular);
            page.Controls.Add(workbenchSessionsEmpty);
            // 控件都建好后重算一次按钮可用性/诊断文案（构造期间列表可能还没有选中项）。
            UpdateSessionActions();
        }

        private ComboBox WorkbenchPreference(string name, ComboBox source, Action changed)
        {
            ModernComboBox box = new ModernComboBox { Name = name };
            foreach (object item in source.Items) box.Items.Add(item);
            box.SelectedIndex = source.SelectedIndex;
            box.SelectedIndexChanged += delegate { if (!syncingWorkbench && box.SelectedIndex >= 0) { source.SelectedIndex = box.SelectedIndex; if (changed != null) changed(); } };
            source.SelectedIndexChanged += delegate
            {
                if (box.SelectedIndex != source.SelectedIndex)
                { bool previous = syncingWorkbench; syncingWorkbench = true; box.SelectedIndex = source.SelectedIndex; syncingWorkbench = previous; }
            };
            return box;
        }

        private void BuildWorkbenchPlayers()
        {
            Panel page = workbenchPages["players"];
            workbenchPlayerCard = new WorkbenchPanel { Name = "workbenchPlayerCard", IsCard = true };
            workbenchPlayerPreferences = new WorkbenchPanel { Name = "workbenchPlayerPreferences", IsCard = true };
            page.Controls.Add(workbenchPlayerCard); page.Controls.Add(workbenchPlayerPreferences);
            foreach (Control child in new Control[] { playerLabel, playerBox, pickPlayer, playerHint }) child.Parent = workbenchPlayerCard;
            playerHint.AutoEllipsis = true;
            workbenchPlayerHelp = WorkbenchLabel("workbenchPlayerHelp", "推荐 shinchiro 普通 x64 正式版（约 35 MB）。检测通过后切换，保留原播放器。", true);
            WorkbenchFont(workbenchPlayerHelp, 12, FontStyle.Regular);
            WorkbenchFont(playerLabel, 14, FontStyle.Bold);
            WorkbenchFont(playerHint, 11, FontStyle.Regular);
            WorkbenchFont(pickPlayer, 12, FontStyle.Regular);
            WorkbenchFont(playerBox, 12, FontStyle.Regular);
            workbenchPlayerCard.Controls.Add(workbenchPlayerHelp);
            getMpv = WorkbenchButton("workbenchGetMpv", "安装或更新 mpv", RunMpvSetup);
            getYtdlp = WorkbenchButton("workbenchGetYtdlp", "下载备用 yt-dlp", FetchYtdlp);
            workbenchPlayerCard.Controls.AddRange(new Control[] { getMpv, getYtdlp });
            form.FormClosed += delegate
            {
                if (toolDownload != null) toolDownload.Cancel();
                if (potStylePreparation != null) potStylePreparation.Cancel();
            };
            workbenchQuality = WorkbenchPreference("workbenchPlayerQuality", qualityBox, null);
            workbenchBuffer = WorkbenchPreference("workbenchPlayerBuffer", bufferBox, null);
            workbenchDanmaku = WorkbenchPreference("workbenchPlayerDanmaku", danmakuBox, null);
            workbenchEnhance = WorkbenchPreference("workbenchPlayerEnhance", enhanceBox, null);
            DanmakuConfig config = DanmakuHost.LoadOrCreateConfig();
            mpvStyle = PlaybackPreferenceBox("workbenchMpvStyle", config.CustomMpvStyle, "沿用播放器设置", "ModernZ ＋ 缩略图", (c,v) => c.CustomMpvStyle = v);
            potStyle = PlaybackPreferenceBox("workbenchPotPlayerStyle", config.CustomPotPlayerStyle, "沿用播放器设置", "Fluent Glass", (c,v) => c.CustomPotPlayerStyle = v);
            potStyle.SelectedIndexChanged += delegate
            {
                if (syncingWorkbench) return;
                if (potStyle.SelectedIndex == 0 && potStylePreparation != null) potStylePreparation.Cancel();
                if (potStyle.SelectedIndex == 1 && System.IO.File.Exists(PotPlayer)) PreparePotStyleInBackground(PotPlayer);
            };
            waitAfterOffline = PlaybackPreferenceBox("workbenchWaitAfterOffline", config.WaitAfterOffline, "结束此会话", "等待重新开播", (c,v) => c.WaitAfterOffline = v);
            monitorRoom = PlaybackPreferenceBox("workbenchMonitorRoom", config.MonitorPlaybackRoom, "关闭", "开启", (c,v) => c.MonitorPlaybackRoom = v);
            biliRelay = PlaybackPreferenceBox("workbenchBiliRelay", config.RelayBiliFlv, "直连", "FLV 使用中转", (c,v) => c.RelayBiliFlv = v);
            potResume = new ModernComboBox { Name = "workbenchPotResume", DropDownStyle = ComboBoxStyle.DropDownList };
            potResume.Items.AddRange(new object[] { "关闭", "开启（仅本次运行）" });
            potResume.SelectedIndex = 0;
            enhanceTip.SetToolTip(potResume, "仅对新开的 PotPlayer 中转生效。断流后长时间停在时移尾部时尝试重开，可能跳过部分内容。");
            potResume.SelectedIndexChanged += delegate
            {
                status.Text = potResume.SelectedIndex == 1
                    ? "新开的 PotPlayer 中转直播将尝试无人值守恢复，重开时可能跳过内容。退出聚播后设置重置。"
                    : "新开的 PotPlayer 直播将不再自动重开。";
            };
            string[] captions = { "画质 · 本次播放", "mpv 缓冲 · 本次播放", "弹幕 · 本次播放", "mpv 画质增强", "mpv 播放外观", "PotPlayer 播放外观",
                "中转确认下播后", "观看时轮询房态", "B站断流恢复", "PotPlayer 无人值守恢复" };
            foreach (string caption in captions)
            {
                Label label = WorkbenchLabel("workbenchPlayerCaption" + workbenchPlayerCaptions.Count, caption, true);
                WorkbenchFont(label, 11, FontStyle.Regular);
                workbenchPlayerCaptions.Add(label); workbenchPlayerPreferences.Controls.Add(label);
            }
            workbenchPlayerPreferences.Controls.AddRange(new Control[] { workbenchQuality, workbenchBuffer, workbenchDanmaku, workbenchEnhance, mpvStyle, potStyle, waitAfterOffline, monitorRoom, biliRelay, potResume });
        }

        private ComboBox PlaybackPreferenceBox(string name, bool enabled, string off, string on, Action<DanmakuConfig, bool> set)
        {
            var box = new ModernComboBox { Name = name,
                DropDownStyle = ComboBoxStyle.DropDownList };
            box.Items.Add(off);
            box.Items.Add(on);
            box.SelectedIndex = enabled ? 1 : 0;
            box.SelectedIndexChanged += delegate
            {
                if (syncingWorkbench || box.SelectedIndex < 0) return;
                SaveWorkbenchPreference("播放设置", "播放设置已保存，下次播放时生效。", config => set(config, box.SelectedIndex == 1));
            };
            return box;
        }

        private async void FetchYtdlp()
        {
            if (toolDownload != null) { toolDownload.Cancel(); return; }
            using (var download = new System.Threading.CancellationTokenSource())
            {
                toolDownload = download;
                getYtdlp.Text = "取消下载";
                status.Text = "正在下载并校验官方 yt-dlp…";
                try
                {
                    string directory = System.IO.Path.GetDirectoryName(DanmakuHost.ConfigPath());
                    string path = await System.Threading.Tasks.Task.Run(() => DownloadYtdlp(directory, download.Token));
                    if (form.IsDisposed || download.IsCancellationRequested) return;
                    await System.Threading.Tasks.Task.Run(delegate
                    {
                        string error;
                        if (!SaveToolPath("yt-dlp", path, out error)) throw new System.IO.IOException(error);
                    });
                    if (form.IsDisposed) return;
                    ApplyToolPath("yt-dlp", path);
                    RefreshPlayerRow();
                    status.Text = "yt-dlp 已通过 SHA-256 校验并设为备用解析器。";
                }
                catch (Exception ex) { if (!form.IsDisposed) status.Text = download.IsCancellationRequested ? "下载已取消。" : "配置 yt-dlp 失败：" + ex.Message; }
                finally { toolDownload = null; if (!form.IsDisposed) getYtdlp.Text = "下载备用 yt-dlp"; }
            }
        }

        private void BuildWorkbenchLookup()
        {
            workbenchLookup = new LookupUi("all", "", null, SharedLookupService, SharedLookupVerifier, form);
            workbenchLookup.SaveAsync = SaveFavoriteFromLookup;
            workbenchLookup.LocalDouyin = delegate(string keyword)
            {
                var rows = new List<LookupCandidate>();
                if (string.IsNullOrWhiteSpace(keyword)) return rows;
                var seen = new HashSet<string>();
                Action<string, string> match = delegate(string name, string room)
                {
                    if (rows.Count >= 20 || string.IsNullOrWhiteSpace(name) || !LookupData.Digits(room)
                        || name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 || !seen.Add(room)) return;
                    rows.Add(new LookupCandidate {
                        platform = "douyin", room_id = room, display_name = name,
                        room_url = "https://live.douyin.com/" + room, provider = "local", source = "local",
                        match_reasons = new[] { "本机收藏或最近播放匹配，名称可能是备注，房间待核验" }
                    });
                };
                foreach (var item in favorites)
                {
                    Target saved = Parse(item.Value, "bili");
                    if (saved != null && saved.Platform == "douyin") match(item.Key, saved.Room);
                }
                List<HistoryEntry> recent;
                if (history.TryGetValue("douyin", out recent))
                    foreach (var item in recent) match(item.Name, item.Room);
                return rows;
            };
            workbenchLookup.View.Dock = DockStyle.Top;
            workbenchPages["lookup"].Controls.Add(workbenchLookup.View);
        }

        private void LayoutWorkbenchLookup()
        {
            // Wrapped search actions, filters and favorite controls must leave
            // a usable result list, even in a short, high-DPI workbench.
            Panel page = workbenchPages["lookup"];
            var table = (TableLayoutPanel)workbenchLookup.View;
            int room = page.ClientSize.Height;
            for (int pass = 0; pass < 2; pass++)
            {
                table.PerformLayout();
                int[] rows = table.GetRowHeights();
                int minimum = table.Padding.Vertical + Px(180);
                for (int i = 0; i < rows.Length; i++)
                    if (i != 4) minimum += rows[i];
                table.Height = Math.Max(room, minimum);
                page.AutoScrollMinSize = minimum > room ? new Size(0, minimum) : Size.Empty;
            }
        }

        internal void SelectWorkbenchPage(string key)
        {
            if (!workbenchPages.ContainsKey(key)) return;
            if (workbenchPage != key)
            {
                badgeGeneration++; playbackInputRevision++;
                verificationReturn = null;
                InvalidateRoomPreview();
            }
            if (key != "favorites") CancelFavoriteShare();
            workbenchPage = key;
            if (key == "favorites" && favoritePlatform != null && platform != favoritePlatform)
            {
                platform = favoritePlatform;
                RoomInputChanged();
                RefreshLists();
            }
            foreach (KeyValuePair<string, Panel> pair in workbenchPages) pair.Value.Visible = pair.Key == key;
            foreach (KeyValuePair<string, WorkbenchNavigationButton> pair in workbenchNavigation) pair.Value.Selected = pair.Key == key;
            getUpdate.Style = key == "updates" ? ModernButton.Kind.Primary : ModernButton.Kind.Secondary;
            workbenchTitle.Text = key == "updates" ? "检查更新" : workbenchNavigation[key].Text;
            string subtitle = key == "favorites" ? "在播放窗口按 Ctrl+R 刷新直播流（mpv / PotPlayer）。"
                : key == "recent" ? "选择熟悉的播放器，从最近的房间继续。"
                : key == "lookup" ? "查询、核验、收藏，找到喜欢的主播。"
                : key == "sessions" ? "查看正在观看的房间，按上次选项重新打开。"
                : key == "players" ? "选择程序路径，管理画质和播放偏好。"
                : key == "appearance" ? "选择主界面正文，标题和导航始终使用标准粗体。"
                : key == "danmaku" ? "弹幕字体、显示、过滤与 SC 设置。"
                : key == "accounts" ? "四个平台的登录与 Cookie 状态，一处管理。"
                : key == "updates" ? "查看正式版并管理更新。"
                : "浏览本地数据，查看解析、取流和弹幕运行状态。";
            workbenchSubtitle.Text = subtitle;
            if (key == "accounts") RefreshLoginSummaries();
            if (key == "lookup") workbenchLookup.BindLookupKeys();
            else
            {
                form.AcceptButton = key == "favorites" ? openMpv : key == "recent" ? recentOpenMpv : null;
                form.CancelButton = null;
            }
            if (key == "danmaku" && workbenchDanmakuPage != null) WorkbenchDanmakuUi.Refresh(workbenchDanmakuPage);
            if (currentLaunch == null && (string.IsNullOrEmpty(status.Text)
                || status.Text.StartsWith("选房间", StringComparison.Ordinal) || status.Text == workbenchIdleHint))
            {
                workbenchIdleHint = key == "favorites" ? "输入房间或选择收藏，回车按房间偏好打开。"
                    : key == "recent" ? "选择一条记录，可用 mpv 或 PotPlayer 打开。"
                    : key == "lookup" ? "输入昵称、房间链接或抖音号，回车查询。"
                    : key == "sessions" ? "选择会话后可按原播放器和参数重新打开。"
                    : key == "players" ? "两种播放器分别指定路径；画质增强仅对 mpv 生效。"
                    : key == "appearance" ? "修改正文后可直接点重启启动器，自动保存并应用。"
                    : key == "danmaku" ? "编辑后保存，运行中的覆盖层会读取更新。"
                    : key == "accounts" ? "登录与 Cookie 检测按平台独立管理。"
                    : key == "updates" ? "安装更新会等待当前观看会话结束。"
                    : "只读查看本地数据；清理仅作用于缓存和日志。";
                status.ForeColor = ModernTheme.TextSecondary; status.Text = workbenchIdleHint;
            }
            SyncWorkbenchActions(); LayoutWorkbench(true);
        }

        private static Color PlatformAccent(string platform)
        {
            switch (platform)
            {
                case "bili": return Color.FromArgb(0x7A, 0x5C, 0xFF);
                case "huya": return Color.FromArgb(0xF5, 0xA6, 0x23);
                case "douyu": return Color.FromArgb(0xFF, 0x6B, 0x35);
                case "douyin": return Color.FromArgb(0x22, 0xD3, 0xEE);
                default: return ModernTheme.Accent;
            }
        }

        private void SetWorkbenchPlatform(string chosen)
        {
            if (platform == chosen) return;
            platform = chosen; RefreshAll(); SelectWorkbenchPage(workbenchPage);
        }

        private void SelectWorkbenchRoom(string key)
        {
            Target target = Parse(key, platform);
            if (target != null && CanUseRoomKey(key, target))
            {
                input.Text = target.Platform == "bili" && platform == "bili" && (favoritePlatform == null || favoritePlatform == "bili")
                    ? target.Room : key;
                filledRoomPlatform = target.Platform;
                RefreshWorkbenchAvatar(target);
            }
            SyncWorkbenchActions();
        }

        private bool CanUseRoomKey(string key, Target target)
        {
            return workbenchPage == "favorites" ? favoritesBrowser.Room(key) != null : target.Platform == platform;
        }

        private void LaunchWorkbenchRoom(string key, string player)
        {
            if (!CanStartPlayback) return;
            Target target = Parse(key, platform);
            if (target == null || !CanUseRoomKey(key, target)) return;
            RefreshWorkbenchAvatar(target);
            input.Text = key;
            filledRoomPlatform = target.Platform;
            Launch(player);
        }

        private void PreparePotStyleInBackground(string player)
        {
            if (potStylePreparation != null || form.IsDisposed) return;
            var preparation = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
            potStylePreparation = preparation;
            workbenchPlayerHelp.Text = "正在后台准备 Fluent Glass。";
            SyncWorkbenchActions();
            LayoutWorkbench(false);
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                string message = "Fluent Glass 已准备好，下次用 PotPlayer 打开时生效。";
                try
                {
                    launchCancellation = preparation.Token;
                    PrepareStyledPotPlayer(player);
                }
                catch (OperationCanceledException) { message = "已取消 Fluent Glass 准备，仍可使用原外观。"; }
                catch (Exception ex)
                {
                    message = "Fluent Glass 准备失败，仍可使用原外观。";
                    Diagnostics.Report("后台准备 Fluent Glass", ex);
                }
                finally { launchCancellation = default(System.Threading.CancellationToken); }
                try
                {
                    form.BeginInvoke((MethodInvoker)delegate
                    {
                        potStylePreparation = null;
                        preparation.Dispose();
                        workbenchPlayerHelp.Text = message;
                        SyncWorkbenchActions();
                        LayoutWorkbench(false);
                    });
                }
                catch (InvalidOperationException) { preparation.Dispose(); }
            });
        }

        private bool FooterCancelsLaunch { get { return currentLaunch != null && workbenchPage != "favorites"; } }

        private void CancelWorkbenchLaunch()
        {
            if (FooterCancelsLaunch)
            {
                currentLaunch.Cancel(); cancelLaunch.Enabled = false; status.Text = "正在取消启动…";
            }
            else if (mpvDownload != null)
            {
                CancelMpvSetupDownload(); return;
            }
            else if (potStylePreparation != null) potStylePreparation.Cancel();
            else if (OfferPlaybackLogin) { RequestPlaybackLogin(); return; }
            SyncWorkbenchActions();
        }

        private void CancelMpvSetupDownload()
        {
            mpvDownload.Cancel();
            if (currentLaunch == null) status.Text = "正在停止下载…";
            SyncWorkbenchActions();
        }

        private async void RunMpvSetup()
        {
            if (mpvDownload != null) { CancelMpvSetupDownload(); return; }
            await SelectPlayerProgram("mpv", false, true);
        }

        private bool CanStartPlayback { get { return currentLaunch == null && !closingSession && !pickingPlaybackTool; } }

        private void SetPickingPlaybackTool(bool active)
        {
            pickingPlaybackTool = active;
            if (form.IsDisposed || form.Disposing || !workbenchReady) return;
            UpdateSessionActions();
            SyncWorkbenchActions();
        }

        private void SyncWorkbenchActions()
        {
            if (!workbenchReady) return;
            bool canLaunch = CanStartPlayback;
            bool offerLogin = OfferPlaybackLogin;
            bool showCancel = FooterCancelsLaunch || mpvDownload != null || potStylePreparation != null || offerLogin;
            bool visibilityChanged = workbenchStatusCancelVisible != showCancel;
            workbenchStatusCancelVisible = showCancel;
            if (visibilityChanged) RefreshHealthActions(SelectedPlaybackSession());
            workbenchStatusCancel.Text = FooterCancelsLaunch ? "取消启动" : mpvDownload != null ? "取消下载"
                : potStylePreparation != null ? "取消外观准备"
                : offerLogin ? (verificationReturn != null && verificationReturn.Stamp != null ? "继续原房间" : "验证抖音") : "取消启动";
            sidebarMpv.Text = mpvDownload != null ? "取消下载" : "更新 mpv";
            getMpv.Text = mpvDownload != null ? "取消下载" : "安装或更新 mpv";
            sidebarMpv.Enabled = getMpv.Enabled = mpvDownload != null ? !mpvDownload.IsCancellationRequested : !pickingPlaybackTool;
            pickPlayer.Enabled = playerBox.Enabled = !pickingPlaybackTool;
            workbenchStatusCancel.Visible = showCancel;
            workbenchStatusCancel.Enabled = FooterCancelsLaunch ? cancelLaunch.Enabled : mpvDownload != null
                ? !mpvDownload.IsCancellationRequested : potStylePreparation != null ? !potStylePreparation.IsCancellationRequested : offerLogin;
            recentOpenMpv.Enabled = recentOpenPot.Enabled = canLaunch && recentBrowser.SelectedRoomKey != null;
            favoritesBrowser.Enabled = recentBrowser.Enabled = canLaunch;
            addFav.Enabled = importFav.Enabled = exportFav.Enabled = !favoritesTransferBusy;
            delFav.Enabled = !favoritesTransferBusy && favoritesBrowser.SelectedRoomKey != null;
            RefreshRoomHint();
            foreach (HomeSessionRow row in workbenchHomeRows) row.Reopen.Enabled = canLaunch && row.Target != null;
            foreach (KeyValuePair<string, ModernButton> pair in recentPlatformButtons) pair.Value.Selected = pair.Key == platform;
            if (visibilityChanged) LayoutWorkbench(true);
        }

        private void SaveWorkbenchPreference(string name, string success, Action<DanmakuConfig> change)
        {
            bool saved = false;
            try
            {
                var config = DanmakuHost.LoadOrCreateConfig();
                change(config);
                saved = config.Save(DanmakuHost.ConfigPath());
            }
            catch (Exception ex) { Diagnostics.Report("保存" + name, ex); }
            if (!saved) RefreshWorkbenchSavedPreferences();
            if (saved && currentLaunch != null) return;
            status.ForeColor = saved ? ModernTheme.Success : ModernTheme.Danger;
            status.Text = saved ? success : name + "保存失败，请检查配置文件是否被占用。";
        }

        private void RefreshWorkbenchSavedPreferences()
        {
            bool previous = syncingWorkbench; syncingWorkbench = true;
            try
            {
                DanmakuConfig config = DanmakuHost.LoadOrCreateConfig();
                int sc = Math.Max(0, Array.IndexOf(scIds, config.ScMode));
                mpvStyle.SelectedIndex = config.CustomMpvStyle ? 1 : 0;
                potStyle.SelectedIndex = config.CustomPotPlayerStyle ? 1 : 0;
                waitAfterOffline.SelectedIndex = config.WaitAfterOffline ? 1 : 0;
                monitorRoom.SelectedIndex = config.MonitorPlaybackRoom ? 1 : 0;
                biliRelay.SelectedIndex = config.RelayBiliFlv ? 1 : 0;
                int enhance = Math.Max(0, Array.IndexOf(pqIds, config.MpvQuality));
                // Reflect external edits without triggering another save.
                if (scBox.SelectedIndex != sc) scBox.SelectedIndex = sc;
                if (enhanceBox.SelectedIndex != pqIds.Length && enhanceBox.SelectedIndex != enhance) enhanceBox.SelectedIndex = enhance;
            }
            finally { syncingWorkbench = previous; }
        }

        /// <summary>
        /// 最新会话在前，并补充跨平台历史；每个房间只显示一条快捷入口。
        /// </summary>
        private void RefreshWorkbenchHomeSession()
        {
            if (!workbenchReady) return;
            RefreshWatching();
            List<PlaybackSession> recentSessions = new List<PlaybackSession>();
            List<KeyValuePair<string, HistoryEntry>> recentHistory = new List<KeyValuePair<string, HistoryEntry>>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PlaybackSession session in sessions)
            {
                if (session.Target != null && seen.Add(session.Target.Platform + ":" + session.Target.Room)) recentSessions.Add(session);
            }
            foreach (string source in platforms)
            {
                List<HistoryEntry> entries;
                if (history.TryGetValue(source, out entries))
                    foreach (HistoryEntry entry in entries) recentHistory.Add(new KeyValuePair<string, HistoryEntry>(source, entry));
            }
            recentHistory = recentHistory.OrderBy(row => row.Value, Comparer<HistoryEntry>.Create(CompareHistory)).ToList();
            recentHistory.RemoveAll(delegate(KeyValuePair<string, HistoryEntry> entry)
                { return !seen.Add(entry.Key + ":" + entry.Value.Room); });
            int count = Math.Min(24, recentSessions.Count + recentHistory.Count);
            while (workbenchHomeRows.Count < Math.Max(1, count)) CreateHomeSessionRow();
            for (int i = 0; i < workbenchHomeRows.Count; i++)
            {
                HomeSessionRow row = workbenchHomeRows[i];
                row.Active = i < Math.Max(1, count);
                row.Card.Visible = row.Active;
                row.Session = i < recentSessions.Count ? recentSessions[i] : null;
                row.Target = row.Session == null ? null : row.Session.Target;
                row.State.ForeColor = ModernTheme.TextSecondary;
                if (count == 0)
                {
                    row.Title.Text = "暂无播放记录";
                    row.Meta.Text = "打开房间后，这里保留最近播放。";
                    row.State.Text = "";
                }
                else if (row.Session != null)
                {
                    PlaybackSession session = row.Session;
                    row.Title.Text = PlatformName(session.Target.Platform) + " " + session.Target.Room;
                    row.Meta.Text = (session.Player == "potplayer" ? "PotPlayer" : "mpv") + " · "
                        + (session.Target.Quality == "smooth" ? "流畅" : session.Target.Quality == "high" ? "高清" : "原画")
                        + " · " + (session.Player == "potplayer" ? "播放器默认" : BufferCaption(session.Target));
                    row.State.Text = "● " + session.DisplayState;
                    if (!session.Ended && session.DisplayState == "播放中") row.State.ForeColor = ModernTheme.Success;
                }
                else if (i < count)
                {
                    var entry = recentHistory[i - recentSessions.Count];
                    row.Target = Parse(entry.Key + ":" + entry.Value.Room, entry.Key);
                    row.Title.Text = string.IsNullOrEmpty(entry.Value.Name) ? PlatformName(entry.Key) + " " + entry.Value.Room : entry.Value.Name;
                    row.Meta.Text = PlatformName(entry.Key) + " · " + entry.Value.Room;
                    row.State.Text = "最近 · " + HistoryTimestamp(entry.Value);
                }
                row.Avatar.SetAvatar(row.Target == null ? null : workbenchAvatars.ImageBytes(WorkbenchAvatarService.Key(row.Target)));
                row.Reopen.Enabled = row.Target != null && CanStartPlayback;
            }
            if (!workbenchLayoutBusy && previousHomeRowCount != Math.Max(1, count)) LayoutWorkbenchFavorites();
            previousHomeRowCount = Math.Max(1, count);
        }

        private int previousHomeRowCount;

        /// <summary>
        /// 启动时按当前显示器工作区把窗口调成宽扁比例（第一次显示前执行，不会闪）。
        /// 尺寸规则在 <see cref="LiveHub.WorkbenchDesignSize"/>；这里只负责换算物理像素、
        /// 居中，并夹在工作区内（DpiForm 的 FitWorkingArea 仍是兜底）。
        /// 这个 Load 处理器在 DpiForm.OnLoad → InitializeDpi 之后才跑（base.OnLoad 才触发
        /// Load 事件），所以 RenderScale 已经是当前显示器的真实倍率。
        /// </summary>
        private void ApplyWorkbenchDefaultBounds()
        {
            if (form == null || form.IsDisposed) return;
            DpiForm dpiForm = form as DpiForm;
            float scale = dpiForm != null && dpiForm.RenderScale > 0.01f ? dpiForm.RenderScale : 1f;
            Rectangle work;
            try { work = Screen.FromControl(form).WorkingArea; }
            catch (Exception) { work = Screen.PrimaryScreen.WorkingArea; }
            Size design = LiveHub.WorkbenchDesignSize(
                (int)Math.Round(work.Width / scale), (int)Math.Round(work.Height / scale));
            form.ClientSize = new Size(DpiForm.Scale(design.Width, scale), DpiForm.Scale(design.Height, scale));
            int windowWidth = form.Width, windowHeight = form.Height;
            int left = work.Left + Math.Max(0, (work.Width - windowWidth) / 2);
            int top = work.Top + Math.Max(0, (work.Height - windowHeight) / 2);
            form.Location = new Point(
                Math.Max(work.Left, Math.Min(left, Math.Max(work.Left, work.Right - windowWidth))),
                Math.Max(work.Top, Math.Min(top, Math.Max(work.Top, work.Bottom - windowHeight))));
        }

        private void RefreshWorkbenchRooms()
        {
            if (!workbenchReady) return;
            homeItems.Clear();
            foreach (KeyValuePair<string, string> entry in HomeSource)
            {
                string key = favoriteKeysByValue[entry.Value];
                Target target = badgeCandidates[key];
                RoomStateKind kind; bool known = roomBadges.TryGetValue(key, out kind);
                var card = new WorkbenchRoomItem { Key = key, Name = entry.Key, Room = target.Room,
                    AvatarUrl = workbenchAvatars.Get(key), AvatarPng = workbenchAvatars.ImageBytes(key),
                    State = known ? RoomStateLabel(target.Platform, kind) : badgeScheduler.IsPending(key) ? "查询中" : "待检测",
                    Starred = IsStarred(key), Watching = watching.Contains(key), Live = known && kind == RoomStateKind.Live,
                    Accent = PlatformAccent(target.Platform) };
                card.Meta = FavoriteMeta(card);
                card.StateHint = FavoriteTip(card);
                homeItems.Add(key, card);
            }
            List<WorkbenchRoomItem> recentItems = new List<WorkbenchRoomItem>();
            foreach (HistoryEntry entry in currentHistory)
            {
                RoomStateKind kind; bool known = roomBadges.TryGetValue(platform + ":" + entry.Room, out kind);
                recentItems.Add(new WorkbenchRoomItem { Key = platform + ":" + entry.Room, Name = string.IsNullOrEmpty(entry.Name) ? entry.Room : entry.Name,
                    AvatarUrl = workbenchAvatars.Get(platform + ":" + entry.Room),
                    AvatarPng = workbenchAvatars.ImageBytes(platform + ":" + entry.Room),
                    Room = entry.Room, Meta = PlatformName(platform) + " · " + entry.Room + " · " + HistoryTimestamp(entry),
                    State = known ? RoomStateLabel(platform, kind) : badgeScheduler.IsPending(platform + ":" + entry.Room) ? "查询中" : "待检测",
                    StateHint = BadgeHint(platform + ":" + entry.Room), Live = known && kind == RoomStateKind.Live,
                    Accent = PlatformAccent(platform) });
            }
            recentBrowser.SetItems(recentItems);
            FilterHomeCards();
            PumpWorkbenchAvatars();
        }

        private void FitWorkbenchPageScroll(Panel page)
        {
            if (page == null || page.IsDisposed || !page.AutoScroll || !page.Visible) return;
            // WinForms child bounds include the scroll offset, but AutoScrollMinSize does not.
            int origin = page.AutoScrollPosition.Y;
            int bottom = 0;
            foreach (Control child in page.Controls)
            {
                if (!child.Visible || child.Dock == DockStyle.Fill) continue;
                bottom = Math.Max(bottom, child.Bottom - origin);
            }
            page.AutoScrollMinSize = bottom > page.ClientSize.Height + Px(2)
                ? new Size(0, bottom + Px(8)) : Size.Empty;
        }

        private Size lastWorkbenchSize;
        private float lastWorkbenchScale;
        private void RefreshWorkbenchStatusLayout()
        {
            if (!workbenchReady || workbenchLayoutBusy) return;
            int textHeight = TextRenderer.MeasureText(status.Text, status.Font,
                new Size(Math.Max(Px(100), status.Width + Px(16)), int.MaxValue), TextFormatFlags.WordBreak).Height;
            int expected = Math.Max(Px(32), Math.Min(Px(54), textHeight + Px(8)));
            if (expected != workbenchFooter.Height) LayoutWorkbench(true);
        }

        private void LayoutWorkbench() { LayoutWorkbench(false); }
        private void LayoutWorkbench(bool force)
        {
            if (!workbenchReady || workbenchLayoutBusy || ((DpiForm)form).ApplyingDpi || ((DpiForm)form).MinimizedLayout) return;
            float scale = DpiLayout.For(form);
            if (!force && lastWorkbenchSize == form.ClientSize && lastWorkbenchScale == scale) return;
            lastWorkbenchSize = form.ClientSize; lastWorkbenchScale = scale;
            workbenchLayoutBusy = true; form.SuspendLayout();
            try
            {
                int width = form.ClientSize.Width, height = form.ClientSize.Height;
                int chromeHeight = Px(34); // custom title strip (the native title bar is hidden)
                // 侧栏按宽度三档收窄：窄窗把像素让给内容，宽窗保留可读的导航文字。
                int sidebar = Px(width < Px(760) ? 124 : width < Px(1000) ? 144 : 164);
                int pad = Px(width < Px(900) ? 20 : 24);
                workbenchChrome.SetBounds(0, 0, width, chromeHeight);
                int shellHeight = Math.Max(Px(160), height - chromeHeight);
                int sidebarFooterHeight = Px(98);
                workbenchSidebar.SetBounds(0, chromeHeight, sidebar, shellHeight - sidebarFooterHeight);
                workbenchSidebarFooter.SetBounds(0, height - sidebarFooterHeight, sidebar, sidebarFooterHeight);
                sidebarMpv.SetBounds(Px(8), Px(8), sidebar - Px(16), Px(36));
                getUpdate.SetBounds(Px(8), Px(50), sidebar - Px(16), Px(36));
                workbenchContent.SetBounds(sidebar, chromeHeight, Math.Max(Px(300), width - sidebar), shellHeight);
                int dot = Px(30), dotGap = Px(4);
                int dotY = Math.Max(0, (chromeHeight - dot) / 2);
                workbenchChromeClose.SetBounds(width - Px(8) - dot, dotY, dot, dot);
                workbenchChromeMax.SetBounds(workbenchChromeClose.Left - dotGap - dot, dotY, dot, dot);
                workbenchChromeMin.SetBounds(workbenchChromeMax.Left - dotGap - dot, dotY, dot, dot);
                workbenchChromeIcon.SetBounds(Px(14), Math.Max(0, (chromeHeight - Px(18)) / 2), Px(18), Px(18));
                workbenchChromeBrand.SetBounds(workbenchChromeIcon.Right + Px(8), 0, Math.Min(Px(245), Math.Max(Px(175), workbenchChromeMin.Left - Px(295))), chromeHeight);
                workbenchChromeHint.SetBounds(Math.Max(Px(150), workbenchChromeMin.Left - Px(252)), 0, Px(240), chromeHeight);
                // Keep the entire navigation available in a short window. Retain native scrolling
                // for oversized fonts and very small work areas.
                bool shortNavigation = workbenchSidebar.Height < Px(500);
                int sidebarWidth = workbenchSidebar.ClientSize.Width;
                int sidebarTop = workbenchSidebar.AutoScrollPosition.Y;
                // 侧栏也压扁一档：品牌区从 26→22，导航从 121→100 起排，底部提示贴底。
                int themeWidth = (sidebarWidth - Px(16)) / 2;
                bool compact = themeWidth < Px(58);
                int brandWidth = TextRenderer.MeasureText(workbenchBrand.Text, workbenchBrand.Font).Width;
                int brandLeft = Math.Max(Px(24), Math.Min(Px(50), sidebarWidth - brandWidth - Px(4)));
                int markSize = Math.Min(Px(30), brandLeft - Px(8));
                workbenchBrandMark.SetBounds((brandLeft - markSize) / 2, sidebarTop + Px(37) - markSize / 2, markSize, markSize);
                workbenchBrand.SetBounds(brandLeft, sidebarTop + Px(24), sidebarWidth - brandLeft - Px(4), Px(26));
                lightTheme.Text = compact ? "浅色" : "☀ 浅色";
                darkTheme.Text = compact ? "深色" : "☾ 深色";
                lightTheme.SetBounds(Px(6), sidebarTop + Px(58), themeWidth, Px(28));
                darkTheme.SetBounds(Px(10) + themeWidth, sidebarTop + Px(58), themeWidth, Px(28));
                workbenchWatchGroup.SetBounds(Px(12), sidebarTop + Px(94), Math.Max(Px(56), sidebarWidth - Px(24)), Px(16));
                int navY = sidebarTop + Px(shortNavigation ? 112 : 116), index = 0;
                int compactHeight = Math.Max(Px(25), Math.Min(Px(33), (workbenchSidebar.Height - Px(152)) / 9));
                foreach (string key in new[] { "favorites", "recent", "lookup", "sessions", "players", "appearance", "danmaku", "accounts", "data" })
                {
                    if (index == 4) { workbenchSettingsGroup.SetBounds(Px(12), navY + Px(shortNavigation ? 3 : 10), Math.Max(Px(56), sidebarWidth - Px(24)), Px(16)); navY += Px(shortNavigation ? 21 : 29); }
                    int navHeight = shortNavigation ? compactHeight : key == "data" ? Px(52) : Px(36);
                    workbenchNavigation[key].SetBounds(Px(8), navY, Math.Max(Px(80), sidebarWidth - Px(16)), navHeight);
                    navY += navHeight + Px(shortNavigation ? 1 : 4); index++;
                }
                workbenchSidebar.AutoScrollMinSize = new Size(0, navY - sidebarTop + Px(8));
                int inner = Math.Max(Px(240), workbenchContent.ClientSize.Width - pad * 2);
                int contentHeight = workbenchContent.ClientSize.Height;
                // 标题与副标题原来是竖排（host 从 y=99 起）；改成同一行横排后页面从 50 起，
                // 纵向多出约 50px 给页面内容 —— 这是「上下太长」的又一处来源。
                // Modern WinForms includes overhang padding in Label's renderer.
                // Reserve the same padding so four-character page titles do not elide.
                int titleWidth = TextRenderer.MeasureText(workbenchTitle.Text, workbenchTitle.Font,
                    Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + Px(10);
                workbenchTitle.AutoEllipsis = false;
                titleWidth = Math.Max(Px(90), Math.Min(inner, titleWidth));
                workbenchTitle.SetBounds(pad, Px(8), titleWidth, Px(32));
                int subtitleLeft = pad + titleWidth + Px(14);
                workbenchSubtitle.SetBounds(subtitleLeft, Px(15), Math.Max(Px(60), pad + inner - subtitleLeft), Px(18));
                bool undoVisible = favoriteUndo != null && !workbenchStatusCancelVisible && !showHealthLink;
                undoFavoriteButton.Visible = undoVisible;
                int statusWidth = inner - (workbenchStatusCancelVisible || showHealthLink || undoVisible ? Px(126) : 0);
                int statusText = TextRenderer.MeasureText(status.Text, status.Font,
                    new Size(Math.Max(Px(100), statusWidth), int.MaxValue), TextFormatFlags.WordBreak).Height;
                int footerHeight = Math.Max(Px(32), Math.Min(Px(54), statusText + Px(8)));
                workbenchFooter.SetBounds(pad, Math.Max(Px(180), contentHeight - footerHeight - Px(8)), inner, footerHeight);
                status.SetBounds(Px(16), 0, statusWidth - Px(16), footerHeight);
                workbenchStatusCancel.SetBounds(inner - Px(118), Math.Max(0, (footerHeight - Px(29)) / 2), Px(118), Px(29));
                healthLink.Bounds = workbenchStatusCancel.Bounds;
                undoFavoriteButton.Bounds = workbenchStatusCancel.Bounds;
                int hostTop = Px(50);
                workbenchHost.SetBounds(pad, hostTop, inner, Math.Max(Px(120), workbenchFooter.Top - hostTop - Px(10)));
                foreach (Panel page in workbenchPages.Values) page.SetBounds(0, 0, workbenchHost.ClientSize.Width, workbenchHost.ClientSize.Height);
                LayoutWorkbenchFavorites(); LayoutWorkbenchRecent(); LayoutWorkbenchSessions(); LayoutWorkbenchPlayers();
                // The other pages will be measured when they become active.
                workbenchPages[workbenchPage].PerformLayout();
                LayoutWorkbenchFavorites(); LayoutWorkbenchRecent(); LayoutWorkbenchSessions(); LayoutWorkbenchPlayers();
                Panel dataPage;
                if (workbenchPage == "data" && workbenchPages.TryGetValue("data", out dataPage)) WorkbenchDataUi.Relayout(dataPage, form);
                if (workbenchPage == "lookup") LayoutWorkbenchLookup();
                else if (workbenchPage != "sessions") FitWorkbenchPageScroll(workbenchPages[workbenchPage]);
                SyncWorkbenchActions();
                form.AutoScroll = false;
                form.AutoScrollMinSize = Size.Empty;
            }
            finally { form.ResumeLayout(true); workbenchLayoutBusy = false; }
        }

        private void LayoutWorkbenchFavorites()
        {
            Panel page = workbenchPages["favorites"];
            int width = Math.Max(Px(260), page.ClientSize.Width);
            int pageHeight = Math.Max(Px(220), page.ClientSize.Height);
            int pad = Px(16), gap = Px(8);
            int inner = width - pad * 2;
            int y = Px(8), x = pad;
            // Platform bar inside the launch card (draft: 30px pills, quiet help link).
            bool compact = inner < Px(700);
            bool fold = compact && form.ClientSize.Height < Px(680) && inner >= Px(350);
            bool expanded = !fold || showCompactOptions;
            int helpWidth = Px(fold ? 66 : 88);
            inputHelp.SetBounds(width - pad - helpWidth, y, helpWidth, Px(30));
            compactOptions.Visible = fold;
            compactOptions.Text = expanded ? "收起选项" : "播放选项";
            compactOptions.SetBounds(inputHelp.Left - gap - Px(76), y, Px(76), Px(30));
            int actionsLeft = fold ? compactOptions.Left : inputHelp.Left;
            int count = workbenchPlatformStrip.Controls.Count, inset = Px(3);
            int tabGap = Px(compact ? 3 : 6);
            int tabWidth = Math.Min(Px(72), (actionsLeft - pad - gap - inset - (count - 1) * tabGap) / count);
            workbenchPlatformStrip.SetBounds(pad - inset, y - inset,
                count * tabWidth + (count - 1) * tabGap + inset * 2, Px(30) + inset * 2);
            x = inset;
            foreach (Control tab in workbenchPlatformStrip.Controls)
            {
                tab.SetBounds(x, inset, tabWidth, Px(30));
                x += tabWidth + tabGap;
            }
            int hintLeft = workbenchPlatformStrip.Right + Px(12);
            int hintRoom = actionsLeft - gap - hintLeft;
            favoriteInputPlatform.Visible = hintRoom >= Px(134);
            favoriteInputPlatform.SetBounds(hintLeft, y, Math.Max(0, hintRoom), Px(30));
            y += Px(30) + Px(8);
            if (!compact)
            {
                int cancelWidth = Px(72), potWidth = Px(160), mpvWidth = Px(155);
                input.SetBounds(pad, y, Math.Max(Px(120), inner - mpvWidth - potWidth - cancelWidth - gap * 3), Px(38));
                openMpv.SetBounds(input.Right + gap, y, mpvWidth, Px(38));
                openPot.SetBounds(openMpv.Right + gap, y, potWidth, Px(38));
                cancelLaunch.SetBounds(openPot.Right + gap, y, Math.Max(Px(56), width - pad - openPot.Right - gap), Px(38));
                y += Px(38) + Px(10);
            }
            else
            {
                input.SetBounds(pad, y, inner, Px(36)); y += Px(36) + Px(6);
                int cancelWidth = Px(70);
                int playWidth = Math.Max(Px(110), (inner - gap * 2 - cancelWidth) / 2);
                openMpv.SetBounds(pad, y, playWidth, Px(32)); openPot.SetBounds(openMpv.Right + gap, y, playWidth, Px(32));
                cancelLaunch.SetBounds(openPot.Right + gap, y, Math.Max(Px(48), width - pad - openPot.Right - gap), Px(32));
                y += Px(32) + (expanded ? Px(10) : 0);
            }
            Control[] labels = { qualityLabel, bufferLabel, danmakuLabel, scLabel, enhanceLabel };
            ComboBox[] boxes = { qualityBox, bufferBox, danmakuBox, scBox, enhanceBox };
            int columns = inner >= Px(680) ? 5 : inner >= Px(380) ? 3 : 2;
            int columnGap = Px(10), cell = (inner - columnGap * (columns - 1)) / columns;
            int labelHeight = Px(14), comboHeight = Px(27);
            for (int i = 0; i < boxes.Length; i++)
            {
                boxes[i].Visible = labels[i].Visible = workbenchScopeLabels[i].Visible = expanded;
                if (!expanded) continue;
                int left = pad + (i % columns) * (cell + columnGap);
                int top = y + (i / columns) * (labelHeight + Px(3) + comboHeight + Px(8));
                ((Label)labels[i]).TextAlign = ContentAlignment.MiddleLeft;
                int scopeWidth = 0;
                if (i < workbenchScopeLabels.Count)
                {
                    Label scope = workbenchScopeLabels[i];
                    scopeWidth = Math.Min(cell / 2, TextRenderer.MeasureText(scope.Text, scope.Font).Width + Px(4));
                    scope.SetBounds(left + cell - scopeWidth, top, scopeWidth, labelHeight);
                }
                labels[i].SetBounds(left, top, Math.Max(Px(40), cell - scopeWidth - Px(4)), labelHeight);
                boxes[i].SetBounds(left, top + labelHeight + Px(3), cell, comboHeight);
            }
            int collapsedBottom = y + Px(8);
            workbenchLaunchHint.Visible = danmakuSettings.Visible = expanded;
            int rows = (boxes.Length + columns - 1) / columns;
            y += rows * (labelHeight + Px(3) + comboHeight) + (rows - 1) * Px(8) + Px(6);
            int hintWidth = Math.Max(Px(100), inner - Px(140));
            int hintHeight = Math.Max(Px(18), Math.Min(Px(34), TextRenderer.MeasureText(workbenchLaunchHint.Text,
                workbenchLaunchHint.Font, new Size(hintWidth, int.MaxValue), TextFormatFlags.WordBreak).Height + Px(1)));
            workbenchLaunchHint.SetBounds(pad, y, hintWidth, hintHeight);
            int noteHeight = Math.Max(hintHeight, Px(24));
            danmakuSettings.SetBounds(width - pad - Px(104), y + Math.Max(0, (noteHeight - Px(24)) / 2), Px(104), Px(24));
            int launchBottom = expanded ? y + noteHeight + Px(8) : collapsedBottom;
            int origin = page.AutoScrollPosition.Y;
            workbenchLaunch.SetBounds(0, origin, width, launchBottom);
            y = origin + launchBottom + Px(expanded ? 12 : 6);
            y = LayoutFavoriteBar(width, y);
            // 宽窗口把「正在观看 / 最近打开」放到收藏卡右侧：横向用满宽度、纵向省掉一整段
            // （用户原话「上下太长、左右宽度不够」）。窄窗口保持原来的上下堆叠。
            bool wideTail = inner >= Px(960);
            int homeWidth = wideTail ? Math.Min(Px(320), Math.Max(Px(280), inner / 4)) : width;
            int browserWidth = wideTail ? width - homeWidth - Px(16) : width;
            int hintLine = Px(18);
            int browserHeight = favoritesBrowser.CardsRowHeight;
            int availableHeight = pageHeight - (y - origin) - Px(4) - hintLine - Px(4) - (wideTail ? 0 : Px(200));
            if (availableHeight >= favoritesBrowser.CardsTwoRowsHeight)
                browserHeight = availableHeight;
            favoritesBrowser.SetBounds(0, y, browserWidth, browserHeight);
            workbenchFavoritesHint.SetBounds(0, favoritesBrowser.Bottom + Px(4), browserWidth, hintLine);
            int homeBottom;
            if (wideTail) homeBottom = LayoutWorkbenchHomeBand(width - homeWidth, y, homeWidth, browserHeight);
            else homeBottom = LayoutWorkbenchHomeBand(0, workbenchFavoritesHint.Bottom + Px(10), width, Px(190));
            page.AutoScrollMinSize = new Size(0, Math.Max(workbenchFavoritesHint.Bottom, homeBottom) - origin + Px(4));
        }

        /// <summary>「正在观看 / 最近打开」小节：标题行 + 会话卡片；返回卡片底边。窄宽度时卡片内部改成两行排布。</summary>
        private int LayoutWorkbenchHomeBand(int left, int top, int width, int height)
        {
            int sessionsWidth = Math.Min(Px(100), Math.Max(Px(76), width / 3));
            workbenchHomeIcon.SetBounds(left, top + Px(3), Px(16), Px(16));
            workbenchHomeHeader.SetBounds(left + Px(22), top, Math.Max(Px(80), width - sessionsWidth - Px(26)), Px(20));
            workbenchHomeSessions.SetBounds(left + width - sessionsWidth, top - Px(2), sessionsWidth, Px(24));
            int cardTop = top + Px(20) + Px(5);
            bool compactCard = width < Px(420);
            int cardHeight = compactCard ? Px(94) : Px(64);
            workbenchHomeList.SetBounds(left, cardTop, width, Math.Max(cardHeight, height - Px(25)));
            int visibleCount = 0;
            foreach (HomeSessionRow row in workbenchHomeRows) if (row.Active) visibleCount++;
            int contentHeight = visibleCount * (cardHeight + Px(8)) - Px(8);
            workbenchHomeList.AutoScrollMinSize = new Size(0, contentHeight);
            int rowWidth = workbenchHomeList.ClientSize.Width;
            int rowIndex = 0;
            foreach (HomeSessionRow row in workbenchHomeRows)
            {
                if (!row.Active) continue;
                width = rowWidth;
                row.Card.SetBounds(workbenchHomeList.AutoScrollPosition.X,
                    workbenchHomeList.AutoScrollPosition.Y + rowIndex++ * (cardHeight + Px(8)), width, cardHeight);
                int cardPad = Px(12), avatarSize = Px(32);
                int textLeft = cardPad + avatarSize + Px(10);
                int titleHeight = Px(19), metaHeight = Px(17);
                int reopenWidth = compactCard ? Math.Min(Px(84), width / 3) : Math.Min(Px(92), width / 4);
                if (compactCard)
                {
                    row.Avatar.SetBounds(cardPad, Px(8), avatarSize, avatarSize);
                    row.Title.SetBounds(textLeft, Px(7), Math.Max(Px(60), width - textLeft - Px(10)), titleHeight);
                    row.Meta.SetBounds(textLeft, Px(26), Math.Max(Px(60), width - textLeft - Px(10)), metaHeight);
                    row.State.SetBounds(cardPad, Px(46), Math.Max(Px(70), width - cardPad * 2), Px(18));
                    row.Reopen.SetBounds(width - cardPad - reopenWidth, Px(66), reopenWidth, Px(24));
                }
                else
                {
                    int stateWidth = Math.Min(Px(150), Math.Max(Px(96), width / 4));
                    int textWidth = Math.Max(Px(80), width - textLeft - reopenWidth - stateWidth - Px(26));
                    row.Avatar.SetBounds(cardPad, (cardHeight - avatarSize) / 2, avatarSize, avatarSize);
                    row.Title.SetBounds(textLeft, Px(9), textWidth, titleHeight);
                    row.Meta.SetBounds(textLeft, Px(29), textWidth, metaHeight);
                    row.State.SetBounds(width - cardPad - reopenWidth - Px(10) - stateWidth, Px(21), stateWidth, Px(20));
                    row.Reopen.SetBounds(width - cardPad - reopenWidth, Px(17), reopenWidth, Px(28));
                }
            }
            return workbenchHomeList.Bottom;
        }

        private void LayoutWorkbenchRecent()
        {
            Panel page = workbenchPages["recent"];
            int width = Math.Max(Px(240), page.ClientSize.Width);
            int height = Math.Max(Px(140), page.ClientSize.Height);
            int y = Px(6);
            int tabGap = Px(8), tabWidth = Math.Min(Px(76), Math.Max(Px(58), width / 6));
            int tabsWidth = platforms.Length * tabWidth + (platforms.Length - 1) * tabGap;
            int actionWidth = Math.Max(Px(120), Math.Min(Px(210), (width - Px(10)) / 2));
            bool singleRow = width >= tabsWidth + Px(24) + actionWidth * 2 + Px(10);
            int x = 0;
            foreach (string p in platforms) { recentPlatformButtons[p].SetBounds(x, y, tabWidth, Px(32)); x += tabWidth + tabGap; }
            recentPlatformStrip.SetBounds(-Px(2), y - Px(2), tabsWidth + Px(4), Px(36));
            if (singleRow)
            {
                recentOpenMpv.SetBounds(width - actionWidth * 2 - Px(10), y, actionWidth, Px(32));
                recentOpenPot.SetBounds(width - actionWidth, y, actionWidth, Px(32));
                y += Px(32) + Px(8);
            }
            else
            {
                y += Px(32) + Px(8);
                recentOpenMpv.SetBounds(0, y, actionWidth, Px(32));
                recentOpenPot.SetBounds(actionWidth + Px(10), y, actionWidth, Px(32));
                y += Px(32) + Px(8);
            }
            int labelWidth = Math.Min(Px(150), width / 2);
            recentLabel.SetBounds(0, y, labelWidth, Px(24));
            workbenchRecentHint.SetBounds(labelWidth + Px(12), y, Math.Max(Px(80), width - labelWidth - Px(12)), Px(24));
            y += Px(24) + Px(8);
            // The record list owns its own scrollbar; the page itself must not
            // also grow, otherwise wheel input at the list end scrolls the whole
            // page down into empty space.
            page.AutoScroll = false;
            page.AutoScrollMinSize = Size.Empty;
            recentBrowser.SetBounds(0, y, width, Math.Max(Px(150), height - y - Px(2)));
        }

        private void LayoutWorkbenchSessions()
        {
            Panel page = workbenchPages["sessions"];
            // A diagnostics refresh can change both scrollbars without resizing the window.
            for (int pass = 0; pass < 3; pass++)
            {
                Size viewport = page.ClientSize;
                LayoutSessionRows(page);
                if (page.ClientSize == viewport) break;
            }
        }

        private void LayoutSessionRows(Panel page)
        {
            int width = Math.Max(Px(240), page.ClientSize.Width);
            int height = Math.Max(Px(140), page.ClientSize.Height);
            int origin = page.AutoScrollPosition.Y;
            int y = origin + Px(2);
            sessionsLabel.SetBounds(0, y, width, Px(26));
            y += Px(26) + Px(4);
            int actionRows = 1, used = 0;
            foreach (Control button in workbenchSessionActions.Controls)
            {
                int cell = button.Width + button.Margin.Horizontal;
                if (used > 0 && used + cell > width) { actionRows++; used = 0; }
                used += cell;
            }
            workbenchSessionActions.SetBounds(0, y, width, Px(34) * actionRows);
            y += workbenchSessionActions.Height + Px(4);
            y = LayoutHealthActions(y, width);
            int hintWidth = Math.Max(Px(80), width - Px(12));
            int hintHeight = Math.Max(Px(18), Math.Min(Px(44), TextRenderer.MeasureText(workbenchSessionHint.Text,
                workbenchSessionHint.Font, new Size(hintWidth, int.MaxValue), TextFormatFlags.WordBreak).Height + Px(2)));
            workbenchSessionHint.SetBounds(0, y, hintWidth, hintHeight);
            y += hintHeight + Px(8);
            if (workbenchSessionSync != null)
            {
                // 两行摘要（同步基线 / 中继计数）；窄窗口允许折成三行，列表仍由页面滚动兜底。
                int syncHeight = Math.Max(Px(36), Math.Min(Px(144), TextRenderer.MeasureText(workbenchSessionSync.Text,
                    workbenchSessionSync.Font, new Size(Math.Max(Px(100), width), int.MaxValue),
                    TextFormatFlags.WordBreak).Height + Px(2)));
                workbenchSessionSync.SetBounds(0, y, width, syncHeight);
                y += syncHeight + Px(8);
            }
            // A viewport-filling list must not demand more space than the viewport.
            // Base scrolling on its minimum height, not its expanded height.
            int minimumListHeight = Px(150), footer = Px(4);
            int requiredHeight = y - origin + minimumListHeight + footer;
            sessionsList.SetBounds(0, y, width, Math.Max(minimumListHeight, height - (y - origin) - footer));
            if (sessionsList.Width > 2 && sessionsList.Height > 2)
            {
                using (System.Drawing.Drawing2D.GraphicsPath path = ModernTheme.RoundRect(
                    new Rectangle(0, 0, sessionsList.Width, sessionsList.Height), DpiLayout.S(sessionsList, 8)))
                {
                    Region previous = sessionsList.Region;
                    sessionsList.Region = new Region(path);
                    if (previous != null) previous.Dispose();
                }
            }
            if (workbenchSessionsEmpty != null)
            {
                workbenchSessionsEmpty.SetBounds(Px(8), sessionsList.Top + Px(80), Math.Max(Px(120), width - Px(16)), Px(64));
                workbenchSessionsEmpty.Visible = sessionsList.Items.Count == 0;
                workbenchSessionsEmpty.BringToFront();
            }
            LayoutSessionColumns();
            page.AutoScrollMinSize = requiredHeight > height ? new Size(0, requiredHeight) : Size.Empty;
        }

        private void LayoutWorkbenchPlayers()
        {
            Panel page = workbenchPages["players"];
            int width = Math.Max(Px(240), page.ClientSize.Width);
            int pad = Px(16);
            int inner = Math.Max(Px(200), width - pad * 2);
            playerLabel.SetBounds(pad, Px(12), inner, Px(26));
            playerBox.SetBounds(pad, Px(46), Math.Min(Px(120), Math.Max(Px(90), inner / 3)), Px(28));
            pickPlayer.SetBounds(playerBox.Right + Px(10), Px(44), Math.Min(Px(140), Math.Max(Px(90), inner / 3)), Px(32));
            int pathHeight = Math.Max(Px(40), TextRenderer.MeasureText(playerHint.Text, playerHint.Font,
                new Size(Math.Max(Px(100), inner), int.MaxValue), TextFormatFlags.WordBreak).Height + Px(8));
            pathHeight = Math.Min(Px(88), pathHeight);
            playerHint.SetBounds(pad, Px(84), inner, pathHeight);
            int helpHeight = Math.Max(Px(26), Math.Min(Px(46), TextRenderer.MeasureText(workbenchPlayerHelp.Text,
                workbenchPlayerHelp.Font, new Size(Math.Max(Px(100), inner), int.MaxValue), TextFormatFlags.WordBreak).Height + Px(4)));
            workbenchPlayerHelp.SetBounds(pad, playerHint.Bottom + Px(8), inner, helpHeight);
            int toolWidth = Math.Min(Px(150), (inner - Px(8)) / 2);
            getMpv.SetBounds(pad, workbenchPlayerHelp.Bottom + Px(6), toolWidth, Px(32));
            getYtdlp.SetBounds(getMpv.Right + Px(8), getMpv.Top, toolWidth, Px(32));
            int origin = page.AutoScrollPosition.Y;
            workbenchPlayerCard.SetBounds(0, origin, width, getMpv.Bottom + Px(12));
            int columns = inner >= Px(760) ? 4 : inner >= Px(600) ? 3 : 2;
            int gap = Px(16), cell = (inner - gap * (columns - 1)) / columns;
            ComboBox[] boxes = { workbenchQuality, workbenchBuffer, workbenchDanmaku, workbenchEnhance, mpvStyle, potStyle, waitAfterOffline, monitorRoom, biliRelay, potResume };
            int prefTop = workbenchPlayerCard.Bottom + Px(14);
            int prefHeight = Px(16) + ((boxes.Length + columns - 1) / columns) * Px(76);
            workbenchPlayerPreferences.SetBounds(0, prefTop, width, prefHeight);
            for (int i = 0; i < boxes.Length; i++)
            {
                // 说明和下拉都是 workbenchPlayerPreferences 的子控件，坐标相对它（不是页面）。
                int left = pad + (i % columns) * (cell + gap);
                int top = Px(12) + (i / columns) * Px(76);
                workbenchPlayerCaptions[i].SetBounds(left, top, cell, Px(22));
                boxes[i].SetBounds(left, top + Px(26), cell, Px(30));
            }
            page.AutoScrollMinSize = new Size(0, workbenchPlayerPreferences.Bottom - origin + Px(8));
        }
    }

    /// <summary>
    /// 工作台默认窗口尺寸（96 DPI 逻辑单位）的纯函数：按可用工作区取「宽扁」，
    /// 左右各留 20、上下各留 16，宽上限 1400、高上限 880，且高不超过宽的 72%。
    /// 这样 1280×752 的逻辑工作区 → 1240×720（1.72），不会再出现 1024×866（1.18）
    /// 那种底部压到任务栏下面的竖长窗口。真实启动时由 ApplyWorkbenchDefaultBounds
    /// 乘 RenderScale 落成物理尺寸；测试用合成工作区直接断言规则。
    /// </summary>
    internal static Size WorkbenchDesignSize(int workWidth, int workHeight)
    {
        const int minWidth = 760, minHeight = 520, maxWidth = 1400, maxHeight = 880;
        int width = Math.Min(maxWidth, workWidth - 40);
        int height = Math.Min(maxHeight, workHeight - 32);
        if (width < minWidth) width = Math.Min(workWidth, minWidth);
        if (height < minHeight) height = Math.Min(workHeight, minHeight);
        int ratioCap = width * 72 / 100;
        if (height > ratioCap) height = Math.Max(Math.Min(workHeight, minHeight), ratioCap);
        return new Size(Math.Max(320, width), Math.Max(240, height));
    }
}
