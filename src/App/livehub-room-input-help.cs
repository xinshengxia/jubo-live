using System;
using System.Drawing;
using System.Windows.Forms;

internal static partial class LiveHub
{
    private static void ShowRoomInputHelp(Form owner)
    {
        using (Form dialog = BuildRoomInputHelpForm()) dialog.ShowDialog(owner);
    }

    private static Form BuildRoomInputHelpForm()
    {
        var dialog = new DpiForm();
        dialog.Name = "roomInputHelpDialog";
        dialog.Text = "房间号 / 链接格式说明";
        dialog.StartPosition = FormStartPosition.CenterParent;
        dialog.ClientSize = new Size(DpiLayout.S(700), DpiLayout.S(480));
        dialog.MinimumSize = new Size(DpiLayout.S(460), DpiLayout.S(320));
        dialog.MinimizeBox = false;
        dialog.MaximizeBox = false;
        dialog.BackColor = ModernTheme.Surface;
        dialog.ForeColor = ModernTheme.Text;
        dialog.HandleCreated += delegate { ModernTheme.ApplyWindowChrome(dialog); };

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            Padding = new Padding(DpiLayout.S(12)) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, DpiLayout.S(44)));
        var content = new ModernInput(true) { Name = "roomInputHelpContent", Dock = DockStyle.Fill, Margin = Padding.Empty };
        content.Inner.ReadOnly = true;
        content.Inner.WordWrap = true;
        content.Inner.ScrollBars = ScrollBars.Vertical;
        content.Text = "只输房号时，先在顶部选平台。选「全部」时沿用最近的平台，初始为 B站。\r\n"
            + "带平台前缀或完整链接时，按输入识别平台，收藏筛选保持不变。\r\n"
            + "链接请包含 http:// 或 https://，可保留 ? 后的分享参数。以下号码仅作格式示例。\r\n\r\n"
            + "【B站】数字直播房间号（含短号）\r\n"
            + "7777  或  bili:7777\r\n"
            + "https://live.bilibili.com/7777\r\n"
            + "https://live.bilibili.com/blanc/7777 或 https://live.bilibili.com/h5/7777\r\n\r\n"
            + "【虎牙】数字房间号或房间别名（字母、数字、下划线、连字符）\r\n"
            + "910323  或  huya:910323  或  clkimmy  或  huya:a16789\r\n"
            + "https://www.huya.com/910323\r\n"
            + "https://www.huya.com/clkimmy\r\n"
            + "也支持 https://huya.com/ 后接房间号或别名。\r\n\r\n"
            + "【斗鱼】房间号或房间别名（字母、数字、下划线、连字符）\r\n"
            + "952595  或  douyu:952595\r\n"
            + "https://www.douyu.com/952595\r\n"
            + "https://m.douyu.com/952595\r\n"
            + "也支持 https://douyu.com/ 后接房间号或别名。\r\n\r\n"
            + "【抖音】直播网页中的数字房间号\r\n"
            + "723910165684  或  douyin:723910165684\r\n"
            + "https://live.douyin.com/723910165684\r\n"
            + "也支持 https://www.douyin.com/ 后接数字房间号。\r\n\r\n"
            + "【昵称、账号主页与分享短链】\r\n"
            + "B 站 b23.tv 和抖音 v.douyin.com 短链、带直播间链接的分享文案可直接粘贴，按回车解析后选择播放或收藏。\r\n"
            + "主播昵称、抖音号和账号主页请使用「查找主播」。";
        layout.Controls.Add(content, 0, 0);
        var close = new ModernButton { Text = "知道了", Name = "roomInputHelpClose", Dock = DockStyle.Right,
            Width = DpiLayout.S(88), Margin = new Padding(0, DpiLayout.S(10), 0, 0), DialogResult = DialogResult.OK };
        layout.Controls.Add(close, 0, 1);
        dialog.AcceptButton = close;
        dialog.CancelButton = close;
        dialog.Shown += delegate { content.Inner.Select(0, 0); close.Focus(); };
        dialog.Controls.Add(layout);
        return dialog;
    }
}
