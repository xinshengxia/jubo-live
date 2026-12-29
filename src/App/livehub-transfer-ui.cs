using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using FavoriteList = System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>;

internal static partial class LiveHub
{
    private sealed class FavoriteUndo
    {
        internal readonly string Key;
        internal readonly List<KeyValuePair<int, KeyValuePair<string, string>>> Removed = new List<KeyValuePair<int, KeyValuePair<string, string>>>();
        internal readonly Stopwatch Age = new Stopwatch();

        internal FavoriteUndo(FavoriteList original, string key)
        {
            Key = key;
            for (int i = 0; i < original.Count; i++)
                if (FavoriteRoomKey(original[i].Value) == key)
                    Removed.Add(new KeyValuePair<int, KeyValuePair<string, string>>(i, original[i]));
        }

        internal FavoriteList Restore()
        {
            FavoriteList latest = null;
            WithDataWriteLock(Favorites, delegate {
                if (!Age.IsRunning || Age.Elapsed >= TimeSpan.FromSeconds(20)) throw new InvalidOperationException("撤销期限已结束。");
                var extra = new List<KeyValuePair<int, Dictionary<string, string>>>();
                latest = ReadFavoriteRows(true, extra);
                if (latest.Any(item => FavoriteRoomKey(item.Value) == Key))
                    throw new InvalidOperationException("该房间已重新收藏，保留最新名称。");
                int previous = latest.Count;
                foreach (var row in Removed) latest.Insert(Math.Min(row.Key, latest.Count), row.Value);
                WriteFavoriteRows(latest, extra, previous, false);
                latest = new FavoriteSnapshot(latest);
            });
            return latest;
        }
    }

    private sealed partial class LauncherUi
    {
        // A modal gives users an explicit boundary between inspection and commit.
        // Nothing in the dialog writes to disk, starts a player or opens a URL.
        private static bool ChooseTransferScope(Form owner, TransferPlan plan, out TransferScope scope)
        {
            scope = TransferScope.None;
            bool importing = plan != null;
            using (var dialog = new DpiForm {
                Text = JuboBrand.Title + (importing ? " · 导入预览" : " · 导出收藏"),
                Name = "transferScope", MinimizeBox = false, MaximizeBox = false,
                StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
                BackColor = ModernTheme.Surface, ForeColor = ModernTheme.Text,
                ClientSize = new Size(DpiLayout.S(490), DpiLayout.S(importing ? 380 : 306))
            })
            {
                dialog.HandleCreated += delegate { ModernTheme.ApplyWindowChrome(dialog); };
                var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                    WrapContents = false, AutoScroll = true, Padding = new Padding(DpiLayout.S(14)) };
                dialog.Controls.Add(panel);
                Action<string> append = text => panel.Controls.Add(new Label { AutoSize = true,
                    MaximumSize = new Size(DpiLayout.S(434),0), Margin = new Padding(3,4,3,6), Text = text, UseMnemonic = false });
                if (importing)
                {
                    append(plan.Summary());
                    if (plan.ChangedNames.Count != 0)
                    {
                        var updated = new ListBox { Name = "changedNames", Width = DpiLayout.S(430), Height = DpiLayout.S(74),
                            ForeColor = ModernTheme.Text, BackColor = ModernTheme.Surface, HorizontalScrollbar = true };
                        updated.Items.AddRange(plan.ChangedNames.Cast<object>().ToArray());
                        panel.Controls.Add(updated);
                    }
                    if (plan.Duplicate > 0) append("文件内重复的房间使用最后一个名称。");
                    if (plan.LegacyQuality > 0) append("普通收藏中的画质标记无法保存，请使用来源程序的迁移文件。");
                    if (plan.Patches.Count > 0) append(plan.Patches.Count + " 个房间有偏好。只覆盖勾选且文件中给出的项目。");
                    if (plan.Added + plan.Updated + plan.Same == 0) append("只有播放历史，勾选下方选项才会写入。");
                }
                else append("原地更新无需迁移。普通收藏只含名称、平台和房号。换电脑或切换到 Rust 版时，可另外保存下列偏好。");
                var group = new CheckBox { AutoSize = true, Name = "transferGroups", Checked = !importing, Text = "分组与特别关注" };
                var remind = new CheckBox { AutoSize = true, Name = "transferNotify", Checked = !importing, Text = "开播提醒" };
                var playback = new CheckBox { AutoSize = true, Name = "transferPlayback", Checked = !importing, Text = "播放偏好（播放器、画质、缓冲、弹幕、SC 与增强）" };
                if (!importing || plan.Patches.Count > 0) panel.Controls.AddRange(new Control[] { group, remind, playback });
                var historyOpt = new CheckBox { AutoSize = true, Name = "transferHistory", Checked = false };
                if (importing && plan.HistoryRows.Count > 0)
                {
                    historyOpt.Text = "单独导入历史 " + plan.HistoryRows.Count + " 条（默认关闭，每平台最多 15 条）";
                    panel.Controls.Add(historyOpt);
                }
                append(importing ? "保留未列出的本地房间和设备设置。取消不会写入文件。" :
                    "不包含历史、账号、设备标识和程序路径。文件含收藏资料，请妥善保管。");
                var controls = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(DpiLayout.S(450),0) };
                var cancel = new ModernButton { Text = "取消", Width = DpiLayout.S(80), Height = DpiLayout.S(34), DialogResult = DialogResult.Cancel };
                var basic = new ModernButton { Text = "导出普通收藏", Width = DpiLayout.S(134), Height = DpiLayout.S(34), DialogResult = DialogResult.No };
                var ok = new ModernButton { Text = importing ? "确认导入" : "保存迁移文件", Style = ModernButton.Kind.Primary, Width = DpiLayout.S(150), Height = DpiLayout.S(34), DialogResult = DialogResult.OK };
                controls.Controls.Add(cancel);
                if (!importing) controls.Controls.Add(basic);
                controls.Controls.Add(ok);
                panel.Controls.Add(controls);
                Action update = delegate {
                    ok.Enabled = importing ? plan.Added + plan.Updated + plan.Same > 0 || historyOpt.Checked :
                        group.Checked || remind.Checked || playback.Checked;
                };
                group.CheckedChanged += delegate { update(); };
                remind.CheckedChanged += delegate { update(); };
                playback.CheckedChanged += delegate { update(); };
                historyOpt.CheckedChanged += delegate { update(); };
                update();
                dialog.CancelButton = cancel;
                dialog.Shown += delegate { cancel.Focus(); };
                DialogResult result = dialog.ShowDialog(owner);
                if (!importing && result == DialogResult.No) return true;
                if (result != DialogResult.OK) return false;
                if (group.Checked) scope |= TransferScope.Groups;
                if (remind.Checked) scope |= TransferScope.Reminders;
                if (playback.Checked) scope |= TransferScope.Playback;
                if (historyOpt.Checked) scope |= TransferScope.History;
                return true;
            }
        }


        private FavoriteUndo favoriteUndo;
        private ModernButton undoFavoriteButton;
        private System.Windows.Forms.Timer undoExpiration;

        private void InitFavoriteUndo()
        {
            undoFavoriteButton = WorkbenchButton("undoFavorite", "撤销删除", RestoreLastFavorite);
            undoFavoriteButton.Visible = false;
            workbenchFooter.Controls.Add(undoFavoriteButton);
            undoExpiration = new System.Windows.Forms.Timer { Interval = 200 };
            undoExpiration.Tick += delegate {
                if (favoriteUndo != null && favoriteUndo.Age.Elapsed < TimeSpan.FromSeconds(20)) return;
                favoriteUndo = null;
                undoExpiration.Stop();
                LayoutWorkbench(true);
            };
            form.Disposed += delegate { undoExpiration.Dispose(); };
        }

        private async void RestoreLastFavorite()
        {
            if (favoriteUndo == null || favoritesTransferBusy) return;
            var undo = favoriteUndo;
            var notify = BeginFavoriteTransfer();
            try
            {
                var restored = await Task.Run(() => undo.Restore());
                if (form.IsDisposed) return;
                favorites = restored;
                favoriteUndo = null;
                RefreshLists();
                notify(ModernTheme.Success, "已撤销删除。");
            }
            catch (Exception ex)
            {
                if (!form.IsDisposed) notify(ModernTheme.Danger, ex.Message);
            }
            finally { EndFavoriteTransfer(); if (!form.IsDisposed) LayoutWorkbench(true); }
        }

        private async void DeleteFavorite(string key)
        {
            if (key == null || favoritesTransferBusy) return;
            Target target = Parse(key, platform);
            if (target == null || !CanUseRoomKey(key, target)) return;
            string name = FavoriteName(target, favorites);
            if (name.Length == 0) return;
            var next = CreateFavoritesUpdate(favorites);
            int count = next.RemoveAll(favorite => FavoriteRoomKey(favorite.Value) == key);
            if (count == 0) return;
            string prompt = "删除收藏「" + name + "」？\n" + PlatformName(target.Platform) + " · 房间 " + target.Room;
            if (count > 1) prompt += "\n此房间有 " + count + " 条收藏，将一并删除。";
            if (MessageBox.Show(form, prompt, JuboBrand.Title, MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            var undo = new FavoriteUndo(favorites, key);
            if (await CommitFavorites(next, "删除收藏", "已删除 " + name + " · 20 秒内可撤销") && !form.IsDisposed)
            {
                favoriteUndo = undo;
                undo.Age.Start();
                undoExpiration.Start();
                LayoutWorkbench(true);
            }
        }

        private Action<Color, string> BeginFavoriteTransfer()
        {
            InvalidateRoomPreview();
            favoritesTransferBusy = true;
            SyncWorkbenchActions();
            int revision = playbackInputRevision;
            string previous = status.Text, previousPlatform = platform;
            return delegate(Color color, string message)
            {
                if (revision != playbackInputRevision || previousPlatform != platform || status.Text != previous || currentLaunch != null) return;
                status.ForeColor = color;
                status.Text = message;
            };
        }

        private void EndFavoriteTransfer()
        {
            favoritesTransferBusy = false;
            if (closingFavorites != null) closingFavorites.TrySetResult(true);
            else if (!form.IsDisposed) SyncWorkbenchActions();
        }

        private async Task<bool> CommitFavorites(List<KeyValuePair<string, string>> next, string action, string message)
        {
            var notify = BeginFavoriteTransfer();
            try
            {
                await Task.Run(() => SaveFavorites(next));
                if (form.IsDisposed) return false;
                favorites = next;
                RefreshLists();
                notify(ModernTheme.Success, message);
                return true;
            }
            catch (Exception ex)
            {
                if (!form.IsDisposed) FavoritesTransferFailed(action, ex);
                return false;
            }
            finally { EndFavoriteTransfer(); }
        }

        private async Task<bool> SaveFavoriteFromLookup(LookupCandidate candidate, string name)
        {
            if (favoritesTransferBusy) throw new InvalidOperationException("收藏数据正在保存，请稍后重试。");
            var notify = BeginFavoriteTransfer();
            try
            {
                var result = await Task.Run(delegate
                {
                    var snapshot = new List<KeyValuePair<string, string>>();
                    return Tuple.Create(SaveLookupFavorite(candidate, name, snapshot), snapshot);
                });
                if (form.IsDisposed) return result.Item1;
                favorites = result.Item2;
                RefreshLists();
                notify(result.Item1 ? ModernTheme.Success : ModernTheme.TextSecondary,
                    result.Item1 ? "已收藏 " + name : "该房间已经在收藏中");
                return result.Item1;
            }
            catch
            {
                if (!form.IsDisposed && closingFavorites == null)
                    notify(ModernTheme.Danger, "未能收藏 " + PlatformName(candidate.platform) + " 房间 " + candidate.room_id + "。");
                throw;
            }
            finally { EndFavoriteTransfer(); }
        }

        /// <summary>收藏页「导入收藏」：选 JSON → 解析合并 → 原子写回 → 刷新列表与状态行。</summary>
        private async void ImportFavoritesFromFile()
        {
            if (favoritesTransferBusy) return;
            var notify = BeginFavoriteTransfer();
            try
            {
                string path;
                using (OpenFileDialog picker = new OpenFileDialog())
                {
                    picker.Title = "导入收藏或聚播迁移文件";
                    picker.Filter = FavoritesJsonFilter;
                    picker.CheckFileExists = true;
                    picker.RestoreDirectory = true;
                    if (picker.ShowDialog(form) != DialogResult.OK)
                    {
                        status.ForeColor = ModernTheme.TextSecondary;
                        status.Text = "已取消导入。";
                        return;
                    }
                    path = picker.FileName;
                }
                var plan = await Task.Run(() => PreviewTransfer(ReadLibraryJson(path, FavoritesTransferMaxBytes, "收藏")));
                if (form.IsDisposed || closingFavorites != null) return;
                TransferScope scope;
                if (!ChooseTransferScope(form, plan, out scope))
                {
                    notify(ModernTheme.TextSecondary, "已取消，未更改数据。");
                    return;
                }
                await Task.Run(() => CommitTransfer(plan, scope));
                if (form.IsDisposed) return;
                favorites = plan.After;
                if ((scope & TransferScope.Preferences) != 0 && plan.Patches.Count > 0)
                {
                    profileRevision++;
                    profiles = ReadRoomPreferences(RoomPreferencesPath);
                    profileLoadFailed = false;
                }
                if ((scope & TransferScope.History) != 0 && PendingHistory().ChangedRooms.Count == 0)
                    history = LoadHistory();
                RefreshLists();
                notify(ModernTheme.Success, "已导入 · " + plan.Summary());
            }
            catch (Exception ex)
            {
                if (!form.IsDisposed) FavoritesTransferFailed("导入收藏", ex);
            }
            finally { EndFavoriteTransfer(); }
        }

        /// <summary>收藏页「导出收藏」：序列化全部收藏 → 选保存路径 → 写 UTF-8（无 BOM）→ 状态行。</summary>
        private async void ExportFavoritesToFile()
        {
            if (favoritesTransferBusy) return;
            var notify = BeginFavoriteTransfer();
            try
            {
                TransferScope scope;
                if (!ChooseTransferScope(form, null, out scope)) { notify(ModernTheme.TextSecondary, "已取消导出。"); return; }
                using (SaveFileDialog dialog = new SaveFileDialog())
                {
                    dialog.Title = "导出收藏";
                    dialog.Filter = FavoritesJsonFilter;
                    dialog.FileName = scope == TransferScope.None ? FavoritesExportFileName(DateTime.Now)
                        : JuboBrand.TransferPrefix + DateTime.Now.ToString("yyyyMMdd-HHmm", System.Globalization.CultureInfo.InvariantCulture) + ".json";
                    dialog.DefaultExt = "json";
                    dialog.AddExtension = true;
                    dialog.OverwritePrompt = true;
                    dialog.RestoreDirectory = true;
                    if (dialog.ShowDialog(form) != DialogResult.OK)
                    {
                        status.ForeColor = ModernTheme.TextSecondary;
                        status.Text = "已取消导出。";
                        return;
                    }
                    string destination = dialog.FileName;
                    int exported = await Task.Run(() => ExportTransfer(destination, scope));
                    if (form.IsDisposed) return;
                    notify(ModernTheme.Success, "已导出 " + exported + " 条收藏。文件含个人资料，请妥善保管。");
                }
            }
            catch (Exception ex)
            {
                if (!form.IsDisposed) FavoritesTransferFailed("导出收藏", ex);
            }
            finally { EndFavoriteTransfer(); }
        }

        /// <summary>批量导入/导出失败：状态行红字 + 弹窗（取消走上面的「已取消」分支，不算失败）。</summary>
        private void FavoritesTransferFailed(string action, Exception error)
        {
            if (closingFavorites != null) { Diagnostics.Report(action, error); return; }
            status.ForeColor = ModernTheme.Danger;
            status.Text = action + "失败：" + error.Message;
            MessageBox.Show(action + "失败：\n" + error.Message, JuboBrand.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

    }
}
