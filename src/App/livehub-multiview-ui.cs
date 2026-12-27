using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

internal static partial class LiveHub
{
    private sealed partial class LauncherUi
    {
        private int multiLayout;
        private readonly System.Windows.Forms.Timer multiTimer = new System.Windows.Forms.Timer { Interval = 300 };
        private MultiRestore restoring;

        private sealed class MultiRestore
        {
            internal readonly Queue<MultiRoom> Pending = new Queue<MultiRoom>();
            internal readonly List<string> Ids = new List<string>();
            internal int Layout, Failed;
            internal long ArrangeUntil;
            internal CancellationTokenSource Opening;
        }

        private void BuildMultiView()
        {
            var button = WorkbenchButton("workbenchMultiView", "多看管理 ▾", null);
            button.AutoSize = false;
            button.Size = new Size(Px(110), Px(30));
            button.Margin = new Padding(0, 0, Px(8), Px(4));
            WorkbenchFont(button, 12, FontStyle.Regular);
            enhanceTip.SetToolTip(button, "排列 mpv 窗口、只听选中直播或保存多看组合。批量控制不影响 PotPlayer。");
            button.Click += delegate { MultiMenu().Show(button, new Point(0, button.Height)); };
            workbenchSessionActions.Controls.Add(button);
            multiTimer.Tick += delegate { ContinueMultiRestore(); };
            form.FormClosing += delegate { StopMultiRestore(); };
            form.Disposed += delegate { multiTimer.Dispose(); };
            cancelLaunch.Click += delegate { StopMultiRestore(); };
        }

        private static void AddMultiItem(ContextMenuStrip menu, string label, bool enabled, Action action)
        {
            var item = menu.Items.Add(label);
            item.Enabled = enabled;
            if (action != null) item.Click += delegate { action(); };
        }

        private ContextMenuStrip MultiMenu()
        {
            // Bind actions to the set the viewer saw, never a new session that
            // appeared while this menu or the close confirmation was visible.
            var selected = SelectedPlaybackSession();
            var all = sessions.Where(MultiOwned).OrderByDescending(s => s == selected).ToList();
            var playing = all.Where(s => MultiGeneration(s) > 0).ToList();
            bool many = playing.Count >= 2, any = playing.Count != 0;
            bool canFocus = many && playing.Contains(selected);
            var menu = new ContextMenuStrip { ShowImageMargin = false };
            menu.Closed += delegate { menu.Dispose(); };
            AddMultiItem(menu, "可控制的 mpv · " + playing.Count + " 场", false, null);
            AddMultiItem(menu, "双窗并排", many, delegate { ArrangeMulti(playing, 2); });
            AddMultiItem(menu, "四宫格排列", many, delegate { ArrangeMulti(playing, 4); });
            menu.Items.Add(new ToolStripSeparator());
            AddMultiItem(menu, "只听选中直播", canFocus, delegate { MultiSend(playing, selected, "quiet"); });
            AddMultiItem(menu, "只听选中直播，副窗省资源", canFocus, delegate { MultiSend(playing, selected, "economy"); });
            AddMultiItem(menu, "恢复原声音和画质", any, delegate { MultiSend(playing, null, "normal"); });
            AddMultiItem(menu, "全部暂停", any, delegate { MultiSend(playing, null, "pause"); });
            AddMultiItem(menu, "恢复本次暂停", any, delegate { MultiSend(playing, null, "resume"); });
            menu.Items.Add(new ToolStripSeparator());
            AddMultiItem(menu, "保存当前组合…", restoring == null && all.Count >= 2, delegate { SaveMulti(all); });
            if (restoring != null)
                AddMultiItem(menu, "取消后续打开和排列", true, delegate {
                    StopMultiRestore();
                    MultiNotice("已取消后续打开和排列，已启动的直播不受影响。", false);
                });
            else
                AddMultiItem(menu, "打开上次组合…", CanStartPlayback, OpenMulti);
            AddMultiItem(menu, "关闭全部受控 mpv…", any && restoring == null, delegate {
                if (ConfirmMulti("关闭这 " + playing.Count + " 场 mpv 直播？\r\n已切换媒体、含其他播放项的窗口和 PotPlayer 将跳过。"))
                    MultiSend(playing, null, "close");
            });
            if (all.Any(s => s.Player == "potplayer"))
                AddMultiItem(menu, "PotPlayer 可保存组合，暂不批量控制", false, null);
            return menu;
        }

        private void MultiNotice(string text, bool failed)
        {
            status.ForeColor = failed ? ModernTheme.Danger : ModernTheme.TextSecondary;
            status.Text = text;
        }

        private bool ConfirmMulti(string text)
        {
            return MessageBox.Show(form, text, "多看管理", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes && !form.IsDisposed;
        }

        private void MultiSend(List<PlaybackSession> rows, PlaybackSession main, string action)
        {
            if (main != null && (!rows.Contains(main) || MultiGeneration(main) <= 0))
            {
                MultiNotice("选中直播状态已变化，未修改其他窗口。", true);
                return;
            }
            int sent = 0;
            long started = PlaybackMs();
            foreach (var row in rows)
            {
                if (PlaybackMs() - started >= 3000) break;
                bool ok = MultiRequest(row, row == main ? "normal" : action);
                if (ok) sent++;
                else if (row == main) { MultiNotice("暂时无法控制选中直播，请稍后再试。", true); return; }
            }
            MultiNotice("已向 " + sent + " / " + rows.Count + " 场 mpv 发送请求。"
                + (action == "close" ? "新媒体和多项播放列表不会被关闭。" : "手动静音或暂停会保留。"), sent == 0);
        }

        private void ArrangeMulti(List<PlaybackSession> rows, int layout)
        {
            if (restoring != null) restoring.Layout = 0; // Explicit placement wins over a queued layout.
            int count = MultiWindows.Arrange(rows, layout);
            if (count >= 2) multiLayout = layout;
            MultiNotice(count < 2 ? "请先打开两个普通 mpv 窗口，退出全屏、最大化或最小化。"
                : "已请求排列 " + count + " 个 mpv 窗口。选中直播优先，其余按最近打开排序。", count < 2);
        }

        private static string MultiNames(MultiGroup group)
        {
            string mode = group.layout == 2 ? "双窗并排" : group.layout == 4 ? "四宫格" : "不自动排列";
            return mode + " · 仅排列普通 mpv 窗口\r\n" + string.Join("\r\n", group.rooms.Select(item => {
                Target target = item.Target();
                return PlatformName(target.Platform) + "  " + target.Room + "  ·  " + item.player;
            }));
        }

        private void SaveMulti(List<PlaybackSession> rows)
        {
            var group = new MultiGroup { version = 1, rooms = new List<MultiRoom>() };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var session in rows)
            {
                if (!MultiOwned(session)) continue;
                var t = session.Target;
                string key = t.Platform + ":" + t.Room;
                if (!seen.Add(key)) continue;
                group.rooms.Add(new MultiRoom {
                    room = key, player = session.Player, quality = t.Quality == "smooth" ? "low" : t.Quality
                });
                if (group.rooms.Count == 4) break;
            }
            if (group.rooms.Count < 2) { MultiNotice("需要至少两个不同的在播房间。", true); return; }
            group.layout = group.rooms.Count(item => item.player == "mpv") >= 2 ? multiLayout : 0;
            if (!ConfirmMulti("按以下顺序保存本地组合，替换上次组合？\r\n\r\n" + MultiNames(group)
                + "\r\n\r\n最多四个房间，优先选中和最近打开的直播。")) return;
            try
            {
                SaveMultiGroup(group);
                MultiNotice("已保存 " + group.rooms.Count + " 场直播。下次在多看管理中打开。", false);
            }
            catch (Exception) { MultiNotice("无法保存组合，原文件已保留。请检查数据目录或已有组合。", true); }
        }

        private void OpenMulti()
        {
            if (restoring != null || !CanStartPlayback || favoriteShareRequest != null) return;
            MultiGroup group;
            try { group = ReadMultiGroup(MultiPath); }
            catch (FileNotFoundException) { MultiNotice("请先保存一个多看组合。", true); return; }
            catch (DirectoryNotFoundException) { MultiNotice("请先保存一个多看组合。", true); return; }
            catch (Exception) { MultiNotice("无法读取多看组合，请检查文件是否完整。", true); return; }
            if (!ConfirmMulti("打开以下组合？\r\n\r\n" + MultiNames(group)
                + "\r\n\r\n已在看的房间会复用。新开的房间优先使用各自偏好。")
                || !CanStartPlayback || restoring != null) return;
            BeginMultiRestore(group);
        }

        private void BeginMultiRestore(MultiGroup group)
        {
            restoring = new MultiRestore { Layout = group.layout };
            foreach (MultiRoom item in group.rooms) restoring.Pending.Enqueue(item);
            multiTimer.Start();
            ContinueMultiRestore();
        }

        private void StopMultiRestore()
        {
            multiTimer.Stop();
            restoring = null;
        }

        // Existing launches have a single owner. Do not overlap two C# starts,
        // retry an explicit cancellation, or replace a new individual request.
        private void ContinueMultiRestore()
        {
            var job = restoring;
            if (job == null) return;
            if (form.Disposing || form.IsDisposed || updateClosing || closingSession || pickingPlaybackTool || favoriteShareRequest != null
                || (job.Opening != null && job.Opening.IsCancellationRequested)
                || (currentLaunch != null && currentLaunch != job.Opening))
            {
                StopMultiRestore();
                return;
            }
            if (currentLaunch != null) return;
            job.Opening = null;
            while (job.Pending.Count > 0)
            {
                MultiRoom room = job.Pending.Dequeue();
                Target target = room.Target();
                var active = sessions.FirstOrDefault(s => !s.Ended && !s.UserStopped && !PlaybackDetached(s, true)
                    && s.Target.Platform == target.Platform && s.Target.Room == target.Room);
                if (active != null) { job.Ids.Add(active.Target.SessionId); continue; }
                target.SessionId = NewSessionId();
                target.BufferMode = bufferBox.SelectedIndex == 2 ? "follow" : bufferBox.SelectedIndex == 1 ? "low" : "stable";
                target.DanmakuMode = danmakuBox.SelectedIndex == 1 ? "on" : danmakuBox.SelectedIndex == 2 ? "off" : "auto";
                target.Economical = enhanceBox.SelectedIndex == pqIds.Length;
                string player = ApplyRoomPreferences(target, room.player, false);
                target.PotResume = player == "potplayer" && potResume != null && potResume.SelectedIndex == 1;
                if (!PlayerFileLooksValid(CurrentToolPath(player))) { job.Failed++; continue; }
                LaunchTarget(target, player);
                if (currentLaunch == null) { job.Failed++; continue; }
                job.Ids.Add(target.SessionId);
                job.Opening = currentLaunch;
                return;
            }
            var activeRows = job.Ids.Select(id => sessions.FirstOrDefault(s => s.Target.SessionId == id
                && !s.Ended && !s.UserStopped && !PlaybackDetached(s))).Where(s => s != null).ToList();
            if (job.ArrangeUntil == 0) job.ArrangeUntil = PlaybackMs() + 30000;
            if (job.Layout > 0 && activeRows.Count(s => s.Player == "mpv") >= 2
                && activeRows.Any(s => s.Player == "mpv" && !s.HistoryRecorded) && PlaybackMs() < job.ArrangeUntil)
                return;
            StopMultiRestore();
            if (job.Layout > 0 && activeRows.Count(s => s.Player == "mpv") >= 2) ArrangeMulti(activeRows, job.Layout);
            int skipped = job.Failed + job.Ids.Count - activeRows.Count;
            if (skipped > 0) MultiNotice("组合中有 " + skipped + " 场未打开，请检查播放器设置与直播状态。", true);
            else if (job.Layout == 0 || activeRows.Count(s => s.Player == "mpv") < 2)
                MultiNotice("已处理 " + activeRows.Count + " 场直播，可在列表中查看进度。", false);
        }
    }
}
