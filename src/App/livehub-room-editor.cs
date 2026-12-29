using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class LiveHub
{
    // Construct at 96 DPI. DpiForm owns scaling and keeps the action row
    // reachable in a short work area. No setting is written by preview.
    private sealed class RoomEditor : DpiForm
    {
        private readonly ModernInput group = new ModernInput(false);
        private readonly ModernCheckBox star = new ModernCheckBox(), notify = new ModernCheckBox();
        private readonly ModernComboBox player, quality, buffer, chat, scMode, enhancement, device;
        private readonly List<string> devices = new List<string> { "" };
        private readonly ModernButton refreshDevices, save, once;
        private readonly Label hint, groupInformation, scope;
        private static readonly string[] PlayerIds = { "", "mpv", "potplayer" };
        private static readonly string[] QualityIds = { "", "best", "high", "smooth" };
        private static readonly string[] BufferIds = { "", "stable", "low", "follow" };
        private static readonly string[] ChatIds = { "", "on", "off", "auto" };
        private static readonly string[] ScIds = { "", "full", "compact", "badge", "off" };
        private static readonly string[] EnhancementIds = { "", "off", "light", "high", "economical" };

        internal RoomPreferences Result;
        internal bool PlayOnce;

        internal RoomEditor(string caption, RoomPreferences source, bool canPlay)
        {
            Text = "房间设置";
            Name = "roomEditor";
            BackColor = ModernTheme.Surface;
            ForeColor = ModernTheme.Text;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            AutoScroll = true;
            ClientSize = new Size(532, 518);
            AutoScrollMinSize = new Size(508, 516);
            HandleCreated += delegate { ModernTheme.ApplyWindowChrome(this); };

            Caption("roomName", caption, 20, 12, 486, false);
            scope = Caption("roomScope", "普通导出只含收藏。跨版本保留偏好请选「保存迁移文件」。", 20, 36, 486, true);
            star.Text = "特别关注并置顶"; star.Checked = source.Starred;
            notify.Text = "开播提醒（Windows 通知）"; notify.Checked = source.Notify;
            Place(star, "roomStarred", 20, 68, 205, 26);
            Place(notify, "roomNotify", 248, 68, 258, 26);
            Caption("roomGroupCaption", "收藏分组", 20, 105, 80, false);
            group.Inner.AccessibleName = "收藏分组";
            group.Inner.MaxLength = 48;
            group.Text = source.Group;
            Place(group, "roomGroup", 106, 101, 228, 31);
            groupInformation = Caption("roomGroupInfo", "留空取消，最多 24 字", 346, 105, 160, true);

            player = Choice("roomPlayer", "首选播放器", 20, 149, 149, source.Player, PlayerIds,
                "默认 mpv", "mpv", "PotPlayer");
            quality = Choice("roomQuality", "直播画质", 186, 149, 149, source.Quality, QualityIds,
                "跟随面板", "原画优先", "高清优先", "流畅优先");
            chat = Choice("roomChat", "弹幕", 352, 149, 154, source.Danmaku, ChatIds,
                "跟随面板", "开启", "关闭", "跟随弹幕总开关");
            buffer = Choice("roomBuffer", "mpv 缓冲", 20, 217, 149, source.Buffer, BufferIds,
                "跟随面板", "播放更稳定", "延迟更低", "跟紧直播");
            enhancement = Choice("roomEnhance", "mpv 画质增强", 186, 217, 149, source.Enhancement, EnhancementIds,
                "跟随面板", "无增强", "轻度", "高质量", "多开省资源");
            scMode = Choice("roomScMode", "SC 醒目留言", 352, 217, 154, source.ScMode, ScIds,
                "跟随全局", "完整卡片", "紧凑模式", "只留角标", "关闭");
            scMode.Enabled = chat.SelectedIndex != 2;
            chat.SelectedIndexChanged += delegate { scMode.Enabled = chat.SelectedIndex != 2; };

            device = Choice("roomDevice", "mpv 音频输出", 20, 285, 355, "", new[] { "" }, "跟随系统默认设备");
            if (source.Device != "")
            {
                devices.Add(source.Device);
                device.Items.Add("已指定设备（点读取设备核对名称）");
                device.SelectedIndex = 1;
            }
            refreshDevices = Button("roomDevices", "读取设备", 388, 310, 118);
            refreshDevices.Click += delegate { ReadDevices(); };
            Caption("roomAudioHint", "指定设备用 WASAPI，设备不可用时回到系统默认。PotPlayer 使用自身设置。", 20, 351, 486, true);
            Caption("roomLaunchHint", "指定播放器按钮优先。仅这次播放按上面的选项打开，不保存改动。", 20, 375, 486, true);
            hint = Caption("roomEditorHint", "", 20, 406, 486, true);

            var clear = Button("roomReset", "恢复全局播放设置", 20, 456, 139);
            clear.Click += delegate
            {
                foreach (var combo in new[] { player, quality, buffer, chat, scMode, enhancement, device }) combo.SelectedIndex = 0;
                Feedback("仅重置播放选项。保存后生效，分组与提醒不变。", false);
            };
            once = Button("roomOnce", "仅这次播放", 192, 456, 110);
            once.Enabled = canPlay;
            once.Click += delegate { AcceptSelection(true); };
            var cancel = Button("roomCancel", "取消", 314, 456, 84);
            cancel.DialogResult = DialogResult.Cancel;
            save = Button("roomSave", "保存", 410, 456, 96);
            save.Style = ModernButton.Kind.Primary;
            save.Click += delegate { AcceptSelection(false); };
            AcceptButton = save;
            CancelButton = cancel;
        }

        internal void SetFavorite(bool saved, IEnumerable<string> categories)
        {
            if (!saved) scope.Text = "可先保存播放偏好。加入收藏后启用分组、特别关注和开播提醒。";
            var existing = new ModernComboBox { AccessibleName = "选择已有分组", DropDownStyle = ComboBoxStyle.DropDownList };
            existing.Items.Add("选择已有分组");
            existing.Items.Add("清空分组");
            foreach (string name in categories) existing.Items.Add(name);
            if (existing.Items.Count == 2) { existing.Dispose(); return; }
            groupInformation.Visible = false;
            existing.SelectedIndex = 0;
            existing.SelectedIndexChanged += delegate
            {
                if (existing.SelectedIndex <= 0) return;
                group.Text = existing.SelectedIndex == 1 ? "" : (string)existing.SelectedItem;
                existing.SelectedIndex = 0;
            };
            Place(existing, "roomExistingGroups", 346, 101, 160, 31);
        }

        private void Place(Control control, string name, int x, int y, int width, int height)
        {
            control.Name = name;
            control.SetBounds(x, y, width, height);
            Controls.Add(control);
        }

        private Label Caption(string name, string text, int x, int y, int width, bool quiet)
        {
            var label = new ModernLabel { Text = text, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false, Role = quiet ? ModernLabel.RoleKind.Secondary : ModernLabel.RoleKind.Normal };
            Place(label, name, x, y, width, 23);
            return label;
        }

        private ModernButton Button(string name, string label, int x, int y, int width)
        {
            var button = new ModernButton { Text = label };
            Place(button, name, x, y, width, 32);
            return button;
        }

        private ModernComboBox Choice(string name, string label, int x, int y, int width,
            string selected, string[] ids, params string[] choices)
        {
            Caption(name + "Caption", label, x, y, width, false);
            var box = new ModernComboBox { AccessibleName = label, DropDownStyle = ComboBoxStyle.DropDownList };
            box.Items.AddRange(choices);
            box.SelectedIndex = Math.Max(0, Array.IndexOf(ids, selected));
            Place(box, name, x, y + 25, width, 30);
            return box;
        }

        private void Feedback(string text, bool error)
        {
            hint.ForeColor = error ? ModernTheme.Danger : ModernTheme.TextSecondary;
            hint.Text = text;
        }

        private async void ReadDevices()
        {
            string executable = CurrentToolPath("mpv");
            if (!LooksLikeExecutable(executable)) { Feedback("请先在播放器与画质页配置 mpv。", true); return; }
            refreshDevices.Enabled = false;
            Feedback("正在查询 mpv 可用的音频设备…", false);
            try
            {
                Dictionary<string, string> available = await Task.Run(() => ListRoomDevices(executable));
                if (IsDisposed || Disposing) return;
                string previous = devices[device.SelectedIndex];
                devices.Clear();
                devices.Add("");
                device.Items.Clear();
                device.Items.Add("跟随系统默认设备");
                int selected = 0;
                foreach (var pair in available)
                {
                    if (string.Equals(previous, pair.Key, StringComparison.OrdinalIgnoreCase)) selected = devices.Count;
                    devices.Add(pair.Key);
                    device.Items.Add((devices.Count - 1) + " · " + pair.Value);
                }
                if (previous != "" && selected == 0)
                {
                    selected = devices.Count;
                    devices.Add(previous);
                    device.Items.Add("原设备暂不可用（保留选择）");
                }
                device.SelectedIndex = selected;
                Feedback(available.Count == 0 ? "没有找到可用设备。" : "已读取 " + available.Count + " 个设备。", false);
            }
            catch (Exception) { if (!IsDisposed && !Disposing) Feedback("设备读取失败，已保留原选项。", true); }
            finally { if (!IsDisposed && !Disposing) refreshDevices.Enabled = true; }
        }

        private void AcceptSelection(bool temporary)
        {
            string name = group.Text.Trim();
            if (!temporary && name != "" && !RoomPreferences.ValidGroup(name))
            {
                Feedback("请输入最多 24 个字的分组名，不含换行或控制字符。", true);
                group.Inner.Focus();
                return;
            }
            Result = new RoomPreferences {
                Starred = star.Checked, Notify = notify.Checked, Group = name,
                Player = PlayerIds[player.SelectedIndex], Quality = QualityIds[quality.SelectedIndex],
                Buffer = BufferIds[buffer.SelectedIndex], Danmaku = ChatIds[chat.SelectedIndex],
                ScMode = ScIds[scMode.SelectedIndex],
                Enhancement = EnhancementIds[enhancement.SelectedIndex], Device = devices[device.SelectedIndex]
            };
            PlayOnce = temporary;
            DialogResult = DialogResult.OK;
        }
    }
}
