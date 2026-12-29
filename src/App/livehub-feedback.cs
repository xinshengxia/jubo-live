using System;
using System.Drawing;
using System.Windows.Forms;

internal static partial class LiveHub
{
    private sealed partial class LauncherUi
    {
        // Never concatenate room data, platform messages or raw exceptions.
        private static string SafeSummary(PlaybackSession session)
        {
            string platform = session.Target == null ? "" : session.Target.Platform;
            switch (platform)
            {
                case "bili": case "huya": case "douyu": case "douyin": platform = PlatformName(platform); break;
                default: platform = "未确认"; break;
            }
            string player = session.Player == "mpv" ? "mpv" : session.Player == "potplayer" ? "PotPlayer" : "未确认";
            string phase, category = "暂无已知错误";
            switch (session.PlaybackPhase)
            {
                case "failed": phase = "起播失败"; category = "起播失败"; break;
                case "playing": phase = "播放中"; break;
                case "paused": phase = "已暂停"; break;
                case "retrying": phase = "重连中"; category = "播放中断"; break;
                case "unconfirmed": phase = "未确认起播"; category = "等待媒体进度"; break;
                case "waiting": phase = "等待媒体"; break;
                default: phase = session.HistoryRecorded ? "已确认起播" : "待确认"; break;
            }
            if (session.Ended) phase = "已结束";
            string elapsed = session.PlayerStartedUtc == default(DateTime) || session.Ended ? "不可用" :
                Math.Max(0L, (long)(DateTime.UtcNow - session.PlayerStartedUtc).TotalSeconds) + " 秒";
            return JuboBrand.Title + " " + CurrentVersion.ToString(3) + "\r\n平台 · " + platform + "\r\n播放器 · " + player
                + "\r\n阶段 · " + phase + "\r\n播放器已运行 · " + elapsed + "\r\n类型 · " + category;
        }

        private void ShowFeedbackSummary()
        {
            var session = SelectedPlaybackSession();
            if (session == null) { status.Text = "请先选择要反馈的观看会话。"; return; }
            using (var dialog = new DpiForm { Text = "反馈摘要 · 仅在本机预览", StartPosition = FormStartPosition.CenterParent,
                ShowInTaskbar = false, MinimizeBox = false, ClientSize = new Size(DpiLayout.S(405), DpiLayout.S(265)),
                Padding = new Padding(DpiLayout.S(16)), BackColor = ModernTheme.Surface })
            {
                dialog.HandleCreated += delegate { ModernTheme.ApplyWindowChrome(dialog); };
                var text = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
                    BorderStyle = BorderStyle.None, BackColor = ModernTheme.Surface, ForeColor = ModernTheme.Text,
                    Text = SafeSummary(session), ScrollBars = ScrollBars.Vertical };
                var close = new ModernButton { Text = "关闭", Dock = DockStyle.Bottom, Height = DpiLayout.S(34), DialogResult = DialogResult.Cancel };
                dialog.Controls.Add(text);
                dialog.Controls.Add(close);
                dialog.CancelButton = close;
                dialog.ShowDialog(form);
            }
        }
    }
}
