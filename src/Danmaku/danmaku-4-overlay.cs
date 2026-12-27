// --------------------------------------------------------------------------------------------
// 2026-09-25：单文件约束解除后本文件**独立参与编译**，所以自带 using。
// （在此之前这些模块是被生成器拼进 live-hub-v2.cs 的，靠宿主文件的 using 才编得过。）
// --------------------------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Web.Script.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
// --------------------------------------------------------------------------------------------
// 覆盖层窗口：分层 + 点击穿透 + 跟随播放器窗口 + 托盘菜单 + 全局热键
//
// 高 DPI 实现要点：
//  · 必须声明 PerMonitorV2，否则 GetWindowRect 拿到的是被 DPI 虚拟化的坐标（差约 2 倍）。
//  · 取目标矩形用 DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)，它比 GetWindowRect
//    少一圈不可见阴影/边框（实测左右下各少 11px）。
//  · mpv 顶层窗口类名是 "mpv"，PotPlayer 是 "PotPlayer64"；两者都没有「可直接挂载的视频子窗口」
//    或脚本注入通道，所以覆盖层是独立顶层窗口 + 跟随。
// --------------------------------------------------------------------------------------------
internal sealed class DanmakuOverlayForm : Form
{
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTopMost = 0x00000008;
    private const int DwmwaCloaked = 14;

    private const int WmHotkey = 0x0312;
    private const int WmNcHitTest = 0x0084;
    private const int WmMouseWheel = 0x020A;
    private const int WmMouseActivate = 0x0021;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmMouseMove = 0x0200;
    private const int WmSetCursor = 0x0020;
    private const int HtTransparent = -1;
    private const int HtClient = 1;
    private const int MaNoActivate = 3;
    private const uint GwHwndPrev = 3;
    private static readonly IntPtr HwndTopmost = new IntPtr(-1);
    private static readonly IntPtr HwndNotTopmost = new IntPtr(-2);
    private const uint SwpNoZOrder = 0x0004;
    private const int UlwAlpha = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private const int HotkeyToggleDanmaku = 0xA001;
    private const int HotkeyCycleSc = 0xA002;
    private const int HotkeyToggleOverlay = 0xA003;
    private const int HotkeyFontUp = 0xA004;
    private const int HotkeyFontDown = 0xA005;
    private const int HotkeyAreaUp = 0xA006;
    private const int HotkeyAreaDown = 0xA007;
    private const int HotkeySpeedUp = 0xA008;
    private const int HotkeySpeedDown = 0xA009;
    private const int HotkeyDelayLess = 0xA00A;
    private const int HotkeyDelayMore = 0xA00B;
    private const int FixedFontDown = 0xA00C, FixedFontUp = 0xA00D, FixedDanmaku = 0xA00E, FixedSuperChat = 0xA00F;
    private readonly Dictionary<int, int> _registeredHotkeys = new Dictionary<int, int>();

    // B站 播放器的档位：字号「超小 / 小 / 标准 / 大 / 超大」，显示区域「1/4 屏 / 半屏 / 3/4 屏 / 全屏」
    private static readonly int[] FontSteps = new int[] { 60, 80, 100, 130, 170 };
    private static readonly string[] FontLabels = new string[] { "超小", "小", "标准", "大", "超大" };
    private static readonly int[] AreaSteps = new int[] { 25, 50, 75, 100 };
    private static readonly string[] AreaLabels = new string[] { "1/4 屏", "半屏", "3/4 屏", "全屏" };
    private static readonly int[] OpacitySteps = new int[] { 100, 75, 50, 25 };
    private static readonly int[] SpeedSteps = new int[] { 60, 80, 100, 130, 170 };
    private static readonly string[] SpeedLabels = new string[] { "很慢", "慢", "标准", "快", "很快" };
    private static readonly int[] DensitySteps = new int[] { 400, 150, 80, 40 };
    private static readonly string[] DensityLabels = new string[] { "不限", "正常", "较少", "最少" };

    [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
        ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct LayerUpdate
    {
        public uint Size;
        public IntPtr DestinationDc;
        public POINT* Destination;
        public SIZE* Dimensions;
        public IntPtr SourceDc;
        public POINT* Source;
        public uint ColorKey;
        public BLENDFUNCTION* Blend;
        public uint Flags;
        public RECT* Dirty;
    }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindowIndirect(IntPtr window, ref LayerUpdate update);
    [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr memset(IntPtr address, int value, UIntPtr bytes);
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitsPerPixel;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader header,
        uint colorUsage, out IntPtr pixels, IntPtr section, uint offset);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr hwnd, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hWnd, ref POINT point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hWnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out uint value, int size);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObj);
    [DllImport("shcore.dll")] private static extern int SetProcessDpiAwareness(int value);
    /// 彩色 emoji 精灵图（由 scripts\gen-emoji-sheet.ps1 构建期生成）：
    /// 便携包在 exe 旁边或 data\ 下，开发机在 live-hub 根目录。
    public static string EmojiSheetPath()
    {
        string dir = Path.GetDirectoryName(Application.ExecutablePath);
        string[] candidates = new string[]
        {
            Path.Combine(dir, "emoji-sheet.png"),
            Path.Combine(dir, @"data\emoji-sheet.png"),
            Path.Combine(dir, @"lua\emoji-sheet.png")
        };
        for (int i = 0; i < candidates.Length; i++)
            if (File.Exists(candidates[i])) return candidates[i];
        return candidates[0];
    }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x; public int y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx; public int cy; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceAlpha, AlphaFormat; }

    private readonly DanmakuConfig _config;
    private readonly string _configPath;
    private readonly int _targetPid;
    internal string PlaybackStatePath;
    private readonly string _title;
    private readonly DanmakuRenderer _renderer;
    private DanmakuComposition _composition;
    private IntPtr _compositionOwner;
    private IntPtr _checkedCompositionTarget;
    private bool _compositionFailed;
    private bool _loggedComposition;
    private readonly object _gate = new object();
    private readonly OverlayInbox _inbox = new OverlayInbox();
    private const int MaxInbox = 2048;
    // 15 s × 120 messages/s plus room for packet bursts and priority chat.
    private const int MaxPendingDanmaku = 2048;
    private const int DelayBurst = 32, DelayReserve = 64, DelayWarmup = 128;
    private double _delayCredits = DelayBurst;
    private long _lastDelayArrival;
    private long _inboxDropped;
    private long _inboxDropsReported;
    private long _pendingDropped;
    private long _staleDanmaku;
    private readonly long[] _recentDanmakuAges = new long[256];
    private long _ageSamples;
    internal Func<long> ArrivalClock = Stopwatch.GetTimestamp;
    private int _hotkeyFailures;
    private bool _hotkeysActive;
    private DateTime _lastHotkeyRetry;
    private DateTime _lastHotkeyLog;      // 注册失败重试会每 2 秒来一次，日志最多每分钟一行

    private IntPtr _targetHwnd = IntPtr.Zero;
    private Bitmap _canvas;
    private Graphics _canvasGraphics;
    private IntPtr _canvasDc, _dib, _previousBitmap;
    // 弹幕延迟补偿队列。
    //
    // 为什么需要：弹幕是**实时到达**的（平台协议一推就推过来），而视频是**缓冲之后**
    // 才显示的。实测各平台缓冲深度 B站 3.5s / 抖音 3.9s / 虎牙 2.6s / 斗鱼 2.6s ——
    // 不补偿的话弹幕会领先画面 2.5~4 秒，等于**剧透**：
    // 先看到「哈哈哈他没了」，几秒后画面里才没。
    //
    // 记录原始入队时间，释放时使用当前补偿值；实时调节不改变消息到达顺序。
    // 这样防重叠逻辑只看到「真正要显示的」弹幕，不受影响。
    private struct PendingDanmaku
    {
        public DanmakuItem Item;
        public long ArrivedAt;
    }
    private readonly Queue<PendingDanmaku> _pendingDanmaku = new Queue<PendingDanmaku>();
    internal const int DanmakuFreshnessGraceMs = 5000;

    private System.Windows.Forms.Timer _tick;
    private long _lastFrame = Stopwatch.GetTimestamp();
    private const int ScrollingIntervalMs = 15;
    private const int IdleIntervalMs = 33;
    private DateTime _lastConfigCheck = DateTime.MinValue;
    private DateTime _lastConfigWrite = DateTime.MinValue;
    private NotifyIcon _tray;
    private bool _overlayVisible = true;
    private bool _userHidden;                       // 用户用热键/托盘手动隐藏的（与「不在前台」区分开）
    private string _statusText = "";
    private RECT _lastRect;
    private int? _windowMissingTick;
    private bool _loggedWindowMissing;
    private Process _targetProcess;
    private bool _targetProcessMissing;
    private int _lastProcessCheck;
    private bool? _targetProcessAlive;

    /// 开发/验收用：把覆盖层画布按时间点直接存成 PNG。
    /// 好处是**完全不依赖窗口层级**（截图会被别的窗口挡住、SetForegroundWindow 又常被系统拒绝）。
    public string ShotPath;
    private readonly List<int> _shotAtSeconds = new List<int>(new int[] { 5, 12, 20, 40, 60 });
    private int _shotIndex;
    private DateTime _startedAt = DateTime.UtcNow;

    public DanmakuOverlayForm(DanmakuConfig config, string configPath, int targetPid, string title)
    {
        _config = config;
        _configPath = configPath;
        _targetPid = targetPid;
        try { _targetProcess = Process.GetProcessById(targetPid); }
        catch (ArgumentException) { _targetProcessMissing = true; }
        catch (Exception ex) { Diagnostics.Report("播放器进程查询", ex); }
        _title = title;
        _renderer = new DanmakuRenderer(config);
        // 告诉 LiveHub「本进程是覆盖层」：出错时不弹模态框，改成画面顶部飘一行字
        // （模态框会挡住游戏/直播，还会把渲染循环停住等用户点确定）。
        LiveHub.OverlayMessage = _renderer.ShowTransient;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Text = title;
        Bounds = new Rectangle(-4000, -4000, 640, 360);   // 先待在屏幕外，避免闪一下
        BackColor = Color.Black;
        TopMost = true;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            // 注意这里**故意不加**两个东西：
            //  · WS_EX_TRANSPARENT —— 加了整个窗口都收不到鼠标，SC 就没法用鼠标点着折叠。
            //    改成在 WM_NCHITTEST 里对「非 SC 区域」返回 HTTRANSPARENT，把点击放行给下面的播放器，
            //    只有 SC 卡片那几块矩形吃鼠标事件。
            //  · WS_EX_TOPMOST —— 加了会压在所有程序之上。默认改成「贴在播放器正上方」（见 EnsureZOrder），
            //    播放器被别的窗口盖住时弹幕一起被盖住，不会一直霸着最前面。
            parameters.ExStyle |= WsExLayered | WsExToolWindow | WsExNoActivate;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _partialUnavailable = false;
        UpdateHotkeyOwnership();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        CloseComposition();
        UnregisterHotkeys();
        _hotkeysActive = false;
        _overlayVisible = false;
        _submittedBlank = false;
        base.OnHandleDestroyed(e);
    }

    // ------------------------------------------------------------------ 对外接口（可从任意线程调用）
    public void PostDanmaku(DanmakuItem item)
    {
        EnqueueBounded(item);
    }
    public void PostLiveEvent(LiveEvent item) { EnqueueBounded(item); }

    public void PostSuperChat(SuperChatItem item)
    {
        EnqueueBounded(item);
    }

    public void PostSuperChatDelete(long id)
    {
        EnqueueBounded(new ScDelete(id));
    }

    public void PostStatus(string text)
    {
        EnqueueBounded(new StatusNote(text));
    }

    /// 表情字典拉好了。走 inbox 而不是直接调渲染器 —— 字典是在客户端线程填的，
    /// 而 SetEmoticons 会清文本位图缓存，必须在 UI 线程做。
    public void PostEmoticons(EmoticonDictionary dict)
    {
        EnqueueBounded(new EmoticonsNote(dict));
    }

    private static int InboxPriority(object message)
    {
        if (message is ScDelete) return 4;
        if (message is SuperChatItem) return 3;
        if (message is StatusNote || message is EmoticonsNote) return 2;
        return message is LiveEvent ? 1 : 0;
    }

    private struct InboxEntry
    {
        internal object Message;
        internal long ArrivedAt;
        internal long Sequence;
    }

    private sealed class OverlayInbox : System.Collections.IEnumerable
    {
        private readonly LinkedList<InboxEntry>[] _queues = new LinkedList<InboxEntry>[5];
        private LinkedListNode<InboxEntry> _status, _emoticons;
        private long _sequence;
        public int Count { get; private set; }

        public OverlayInbox()
        {
            for (int i = 0; i < _queues.Length; i++) _queues[i] = new LinkedList<InboxEntry>();
        }

        internal bool Add(object message, long arrivedAt)
        {
            if (message is StatusNote && _status != null) Remove(_status);
            if (message is EmoticonsNote && _emoticons != null) Remove(_emoticons);
            int priority = InboxPriority(message);
            bool dropped = Count >= MaxInbox;
            if (dropped)
            {
                int weakest = 0;
                while (_queues[weakest].Count == 0) weakest++;
                // Ordinary comments favor the freshest; retained SC events keep their order.
                if (weakest > priority || (weakest == priority && priority > 0)) return true;
                Remove(_queues[weakest].First);
            }
            var node = _queues[priority].AddLast(new InboxEntry
                { Message = message, ArrivedAt = arrivedAt, Sequence = _sequence++ });
            if (message is StatusNote) _status = node;
            if (message is EmoticonsNote) _emoticons = node;
            Count++;
            return dropped;
        }

        internal InboxEntry Take()
        {
            var paid = _queues[3].First;
            var deleted = _queues[4].First;
            if (paid != null || deleted != null)
                return Remove(deleted == null || (paid != null && paid.Value.Sequence < deleted.Value.Sequence) ? paid : deleted);
            for (int i = 2; i >= 0; i--)
                if (_queues[i].Count > 0) return Remove(_queues[i].First);
            throw new InvalidOperationException("弹幕收件箱为空");
        }

        private InboxEntry Remove(LinkedListNode<InboxEntry> node)
        {
            if (node == _status) _status = null;
            if (node == _emoticons) _emoticons = null;
            node.List.Remove(node);
            Count--;
            return node.Value;
        }

        internal void ClearDanmaku()
        {
            Count -= _queues[0].Count;
            _queues[0].Clear();
        }

        public void Clear()
        {
            foreach (var queue in _queues) queue.Clear();
            _status = _emoticons = null;
            Count = 0;
        }

        public System.Collections.IEnumerator GetEnumerator()
        {
            foreach (var queue in _queues)
                foreach (InboxEntry item in queue) yield return item.Message;
        }
    }

    private void EnqueueBounded(object message)
    {
        if (message == null) return;
        string report = null;
        lock (_gate)
        {
            if (message is DanmakuItem && (_userHidden || !_renderer.DanmakuVisible)) return;
            if (_inbox.Add(message, ArrivalClock()))
            {
                _inboxDropped++;
                if (_inboxDropped == 1 || _inboxDropped - _inboxDropsReported >= 500)
                {
                    _inboxDropsReported = _inboxDropped;
                    report = "弹幕接收队列已满（容量 " + MaxInbox + "），按优先级累计丢弃 "
                        + _inboxDropped + " 条；优先保留 SC/删除等事件，同级满载时仍可能丢弃";
                }
            }
        }
        // 文件日志放在锁外：日志慢不能拖住收包线程，也不能在锁里再抢日志互斥量。
        if (report != null) DanmakuHost.Log(report);
    }
    // Only the overlay whose player owns the foreground holds the shortcuts.
    // This also prevents a hidden first session controlling a second player.
    private bool OwnsForeground()
    {
        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;
        uint pid; GetWindowThreadProcessId(foreground, out pid);
        return pid == (uint)_targetPid && !IsDwmCloaked(foreground);
    }
    private void UpdateHotkeyOwnership()
    {
        bool active = IsHandleCreated && OwnsForeground();
        if (active != _hotkeysActive)
        {
            _hotkeysActive = active;
            if (active) RegisterHotkeys(); else UnregisterHotkeys();
            _lastHotkeyRetry = DateTime.UtcNow;
        }
        else if (active && _hotkeyFailures > 0 && (DateTime.UtcNow - _lastHotkeyRetry).TotalSeconds >= 2)
        {
            // 只在「有组合没注册上」时重试：另一个会话退出后本会话成为前台，
            // 这里补注册；已经全部注册成功就不反复注销/注册（避免按键落在空窗期丢失）。
            _lastHotkeyRetry = DateTime.UtcNow;
            UnregisterHotkeys(); RegisterHotkeys();
        }
    }

    private sealed class ScDelete { public ScDelete(long id) { Id = id; } public long Id; }
    private sealed class StatusNote { public StatusNote(string text) { Text = text; } public string Text; }
    private sealed class EmoticonsNote { public EmoticonsNote(EmoticonDictionary dict) { Dict = dict; } public EmoticonDictionary Dict; }

    // ------------------------------------------------------------------ 启动
    public void Start()
    {
        Show();
        SetTray();

        _tick = new System.Windows.Forms.Timer();
        _tick.Interval = IdleIntervalMs;
        _tick.Tick += delegate { Frame(); };
        _tick.Start();
        _renderer.ShowTransient(_renderer.DanmakuVisible ? "弹幕已开启" : "弹幕已关闭");
    }

    // Apply once at child startup. Use the same per-window overrides as
    // F9/F10, so a global edit of a different field cannot leak this room's
    // initial settings into the shared configuration or another window.
    internal void ApplyRoomOverlayMode(string mode)
    {
        var pieces = (mode ?? "").Split(':');
        if (pieces.Length != 3 || pieces[0] != "overlay" || (pieces[1] != "auto" && pieces[1] != "on")
            || (pieces[2] != "inherit" && !LiveHub.ValidRoomScMode(pieces[2]))) return;
        if (pieces[1] == "on") _renderer.ShortcutDanmaku = true;
        if (pieces[2] == "inherit") return;
        if (pieces[2] != "off") _resumeScMode = pieces[2];
        else if (_config.ScMode != "off") _resumeScMode = _config.ScMode;
        _renderer.ShortcutScMode = pieces[2];
    }

    private string[] ConfiguredHotkeys()
    {
        // Same order as the contiguous configurable WM_HOTKEY ids.
        return new[] { _config.HotkeyToggleDanmaku, _config.HotkeyCycleSc, _config.HotkeyToggleOverlay,
            _config.HotkeyFontUp, _config.HotkeyFontDown, _config.HotkeyAreaUp, _config.HotkeyAreaDown,
            _config.HotkeySpeedUp, _config.HotkeySpeedDown, _config.HotkeyDelayLess, _config.HotkeyDelayMore };
    }

    private static int ConfiguredAction(string[] bindings, uint requiredModifiers, uint key)
    {
        for (int i = 0; i < bindings.Length; i++)
        {
            uint modifiers, configured;
            if (ParseHotkey(bindings[i], out modifiers, out configured) && modifiers == requiredModifiers && configured == key)
                return HotkeyToggleDanmaku + i;
        }
        return 0;
    }

    private void RegisterHotkeys()
    {
        string[] bindings = ConfiguredHotkeys();
        int failures = 0;
        for (int i = 0; i < bindings.Length; i++)
        {
            uint modifiers, key;
            int id = HotkeyToggleDanmaku + i;
            if (ParseHotkey(bindings[i], out modifiers, out key) && ConfiguredAction(bindings, modifiers, key) == id
                && !TryHotkey(id, modifiers, key, bindings[i])) failures++;
        }
        for (int i = 0; i < 4; i++)
        {
            uint key = (uint)Keys.F7 + (uint)i;
            if (ConfiguredAction(bindings, 0, key) == 0
                && !TryHotkey(FixedFontDown + i, 0x4000, key, ((Keys)key).ToString())) failures++;
        }
        _hotkeyFailures = failures;
    }

    private bool TryHotkey(int id, uint modifiers, uint key, string spec)
    {
        if (RegisterHotKey(Handle, id, modifiers, key))
        {
            _registeredHotkeys[id] = (int)(key << 16 | (modifiers & 15));
            return true;
        }
        if ((DateTime.UtcNow - _lastHotkeyLog).TotalSeconds >= 60)
        {
            _lastHotkeyLog = DateTime.UtcNow;
            DanmakuHost.Log("热键注册失败（多半被别的程序占了）：" + spec);
        }
        return false;
    }

    private void UnregisterHotkeys()
    {
        foreach (int id in _registeredHotkeys.Keys) UnregisterHotKey(Handle, id);
        _registeredHotkeys.Clear();
    }

    private static bool ParseHotkey(string spec, out uint modifiers, out uint key)
    {
        modifiers = 0; key = 0;
        if (spec == null) return false;
        string[] parts = spec.Split('+');
        for (int i = 0; i < parts.Length; i++)
        {
            string token = parts[i].Trim();
            if (token.Length == 0) continue;
            string upper = token.ToUpperInvariant();
            if (upper == "CTRL" || upper == "CONTROL") modifiers |= 0x0002;
            else if (upper == "ALT") modifiers |= 0x0001;
            else if (upper == "SHIFT") modifiers |= 0x0004;
            else if (upper == "WIN") modifiers |= 0x0008;
            else if (token.Length == 1)
            {
                char c = char.ToUpperInvariant(token[0]);
                if (c >= 'A' && c <= 'Z') key = (uint)c;
                else if (c >= '0' && c <= '9') key = (uint)c;
                // ⚠️ 方括号必须写在**这个分支里面**：token.Length == 1 会先命中，
                //    写在分支外面（原来那样）永远到不了 → 热键静默失效。
                //    是 TestEnhanceConfig 的解析断言抓出来的。
                else if (token == "[") key = 0xDB;      // VK_OEM_4
                else if (token == "]") key = 0xDD;      // VK_OEM_6
            }
            else if (upper.Length >= 2 && upper[0] == 'F')
            {
                int index;
                if (int.TryParse(upper.Substring(1), out index) && index >= 1 && index <= 24)
                    key = (uint)(0x70 + index - 1);
            }
            else if (upper == "UP") key = 0x26;
            else if (upper == "DOWN") key = 0x28;
            else if (upper == "LEFT") key = 0x25;
            else if (upper == "RIGHT") key = 0x27;
            else if (upper == "PGUP") key = 0x21;
            else if (upper == "PGDN") key = 0x22;
            // 弹幕延迟微调用的方括号。原来只认字母/数字/F 键/方向键，
            // 而 [ ] 在「延迟加减」这个语义上最直观。
        }
        return key != 0;
    }

    private void DispatchHotkey(int id)
    {
        if (id == HotkeyToggleDanmaku) ToggleDanmaku();
        else if (id == FixedDanmaku) ToggleSessionDanmaku();
        else if (id == FixedSuperChat) ToggleSuperChat();
        else if (id == HotkeyCycleSc) CycleSuperChatMode();
        else if (id == HotkeyToggleOverlay) ToggleOverlay();
        else if (id == HotkeyFontUp) StepFont(+1);
        else if (id == HotkeyFontDown) StepFont(-1);
        else if (id == FixedFontUp || id == FixedFontDown)
        {
            // 48–288% of the 25 px reference matches the classic 12–72 px range.
            int current = Math.Max(48, Math.Min(288, _renderer.EffectiveFontScale));
            _renderer.ShortcutFontScale = Math.Max(48, Math.Min(288, current + (id == FixedFontUp ? 8 : -8)));
            _renderer.ApplyConfig();
            ShowShortcutFeedback("字号 " + ShortcutFontPx + " px");
        }
        else if (id == HotkeyAreaUp) StepArea(+1);
        else if (id == HotkeyAreaDown) StepArea(-1);
        else if (id == HotkeySpeedUp) StepSpeed(+1);
        else if (id == HotkeySpeedDown) StepSpeed(-1);
        else if (id == HotkeyDelayLess) StepDelay(-500);
        else if (id == HotkeyDelayMore) StepDelay(+500);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey)
        {
            int id = m.WParam.ToInt32(), chord;
            if (_hotkeysActive && OwnsForeground() && _registeredHotkeys.TryGetValue(id, out chord)
                && (m.LParam.ToInt32() & 0x00ff000f) == chord) DispatchHotkey(id);
        }
        else if (m.Msg == WmNcHitTest)
        {
            // 只有 SC 卡片那几块矩形吃鼠标；其余一律 HTTRANSPARENT 放行给下面的播放器。
            // 这就是「覆盖层不再整窗穿透、但也不挡播放器操作」的实现方式。
            POINT point = MessagePoint(m.LParam);
            ScreenToClient(Handle, ref point);
            // 放行判据 = **能点 或 需要滚**。以前只看 ScClickable，
            // 于是关掉点击后滚轮也一起失效了（用户实测反馈）—— 两件事该分开：
            // 关点击是怕误触，不代表不想用滚轮翻看攒下来的卡片。
            bool interactive = _config.ScClickable || _renderer.SuperChatScrollable;
            // 滚动条也算「我们的区域」—— 不然后面那 8px 会被放行给播放器，根本拖不到
            bool overSc = CanUseScInput() && interactive
                && (_renderer.HitTestSc(point.x, point.y) != null || _renderer.HitTestScBar(point.x, point.y));
            m.Result = new IntPtr(overSc ? HtClient : HtTransparent);
            return;
        }
        else if (m.Msg == WmMouseActivate)
        {
            m.Result = new IntPtr(MaNoActivate);     // 点 SC 也不要抢播放器的焦点
            return;
        }
        else if (m.Msg == WmMouseWheel)
        {
            // 只在光标确实位于 SC 卡片区域时滚动 —— 否则会抢走播放器的音量滚轮。
            // （WM_NCHITTEST 已经把非 SC 区域放行给下面了，所以正常情况下滚轮本来就到不了这里；
            //   这一层判断是兜底，避免边缘情况误吃。）
            POINT wheelPoint;
            if (CanUseScInput() && GetCursorPos(out wheelPoint))
            {
                ScreenToClient(Handle, ref wheelPoint);
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                if (_renderer.TryScrollScAt(wheelPoint.x, wheelPoint.y, delta)) return;
            }
        }
        else if (m.Msg == WmLButtonDown)
        {
            // 滚动条：按下就开始拖（命中轨道会先把滑块跳过去）。吃掉了就不再当点击处理。
            // ⚠️ 2026-09-28 新增：之前滚动条只是画出来的装饰、不参与命中，
            //    用户只能靠滚轮；现在可以按住拖动（用户要求「有个滚动条，我可以控制滚动看」）。
            POINT downPoint = MessagePoint(m.LParam);
            _pressedSc = null;
            if (CanUseScInput() && (_config.ScClickable || _renderer.SuperChatScrollable)
                && _renderer.ScBarMouseDown(downPoint.x, downPoint.y))
            {
                _scBarDragged = true;
                Capture = true;
                return;
            }
            _scBarDragged = false;
            if (CanUseScInput() && _config.ScClickable)
                _pressedSc = _renderer.HitTestSc(downPoint.x, downPoint.y);
        }
        else if (m.Msg == WmMouseMove)
        {
            if (CanUseScInput() && _renderer.ScBarDragging)
            {
                _renderer.ScBarDragTo(MessagePoint(m.LParam).y);
                return;
            }
        }
        else if (m.Msg == WmLButtonUp)
        {
            bool wasBar = _scBarDragged || _renderer.ScBarDragging;
            DanmakuRenderer.ScHit pressed = _pressedSc;
            _pressedSc = null;
            _renderer.ScBarMouseUp();
            if (Capture) Capture = false;
            _scBarDragged = false;
            // 拖过滚动条就不要当点击 —— 否则松开手会顺手把 SC 关掉或切换形态
            if (!wasBar && CanUseScInput() && _config.ScClickable) HandleScClick(pressed, MessagePoint(m.LParam));
            return;
        }
        else if (m.Msg == WmSetCursor)
        {
            POINT point;
            if (CanUseScInput() && GetCursorPos(out point))
            {
                ScreenToClient(Handle, ref point);
                if ((_config.ScClickable || _renderer.SuperChatScrollable)
                    && _renderer.HitTestScBar(point.x, point.y))
                {
                    Cursor.Current = Cursors.SizeNS;     // 竖向滚动条 → 上下箭头
                    m.Result = new IntPtr(1);
                    return;
                }
                if ((_config.ScClickable || _renderer.SuperChatScrollable)
                    && _renderer.HitTestSc(point.x, point.y) != null)
                {
                    Cursor.Current = Cursors.Hand;
                    m.Result = new IntPtr(1);
                    return;
                }
            }
        }
        base.WndProc(ref m);
    }

    /// 本次按下是不是落在滚动条上（松开时据此**不**触发点击）
    private bool _scBarDragged;
    private DanmakuRenderer.ScHit _pressedSc;

    /// 点 SC 面板：点在卡片右上角的 × 上就关掉那一条，点其它地方就切换形态。
    /// 插一条**测试用**的 SC 卡片。
    /// 为什么需要它：SC 有时限（几分钟就消失），想确认「卡片显示是否正常」时
    /// 不可能等别人刚好发一条 —— 用户实测反馈过 SC 里的 emoji 变成豆腐块，
    /// 而那条 SC 转眼就过期了，根本没法复看。有了这个入口随时能验。
    ///
    /// 内置的正文**故意包含 emoji，而且长度刚好让折行卡在 emoji 附近** ——
    /// 那正是当初出豆腐块的场景（折行把 UTF-16 代理对劈开了）。
    private void ShowTestSuperChat()
    {
        if (_userHidden || _renderer.EffectiveScMode == "off" || _renderer.EffectiveScMode == "badge") return;
        SuperChatItem item = new SuperChatItem();
        item.Price = 30;
        item.DurationSec = 120;                         // 给足时间慢慢看
        item.Message = "测试卡片：emoji 🎉🎊😀👍 会不会变成豆腐块？"
            + "这条故意写长一点，让折行正好卡在 emoji 中间，看看还会不会出现那个「口」。🎮🔥";
        item.UserName = "测试用户";
        item.UserLevel = 6;
        _renderer.ShowTransient(_renderer.TryShowScPreview(item)
            ? "已插入测试 SC（含 emoji，2 分钟后消失）" : "当前 SC 已满，请稍后再试");
    }

    private static POINT MessagePoint(IntPtr lParam)
    {
        long packed = lParam.ToInt64();
        return new POINT { x = (short)(packed & 0xffff), y = (short)((packed >> 16) & 0xffff) };
    }

    private void HandleScClick(DanmakuRenderer.ScHit pressed, POINT point)
    {
        DanmakuRenderer.ScHit hit = _renderer.ConfirmScClick(pressed, point.x, point.y);
        if (hit == null) return;
        if (_renderer.DismissScHit(hit))
        {
            _renderer.ShowTransient("已关闭这条 SC");
            return;
        }
        CycleSuperChatMode();
    }

    private void StepFont(int direction)
    {
        // The standard 25 px message changes by 2 px at the reference height.
        int next = Math.Max(50, Math.Min(300, _renderer.EffectiveFontScale + 8 * direction));
        if (next == _renderer.EffectiveFontScale) return;
        _renderer.ShortcutFontScale = null;
        _config.FontScalePercent = next;
        _renderer.ApplyConfig();
        SaveConfig();
        ShowShortcutFeedback("字号 " + ShortcutFontPx + " px");
    }

    /// 弹幕速度：PgUp 更快 / PgDn 更慢（与字号 / 显示区域的热键同一套手感）
    private void StepSpeed(int direction)
    {
        int index = StepIndex(SpeedSteps, _config.SpeedPercent, direction);
        if (index < 0) return;
        _config.SpeedPercent = SpeedSteps[index];
        _renderer.ApplyConfig();
        SaveConfig();
        ShowShortcutFeedback("弹幕速度：" + SpeedLabels[index]);
    }

    /// 按到达顺序释放，统一使用当前延迟。托盘、快捷键和热重载调低延迟时，
    /// 积压消息一起提前；关闭补偿后新消息也不能越过积压队列。
    private void ReleasePendingDanmaku(long now)
    {
        if (_pendingDanmaku.Count == 0) return;
        int delayMs = Math.Max(0, _config.DanmakuDelayMs);
        int released = 0;
        long start = Stopwatch.GetTimestamp();
        while (_pendingDanmaku.Count > 0 && DanmakuAgeMs(now, _pendingDanmaku.Peek().ArrivedAt) >= delayMs)
        {
            PendingDanmaku pending = _pendingDanmaku.Dequeue();
            ShowFreshDanmaku(pending.Item, now, pending.ArrivedAt, delayMs);
            released++;
            if (released >= 32 || Stopwatch.GetTimestamp() - start >= Stopwatch.Frequency / 500) break;
        }
    }

    private static long DanmakuAgeMs(long now, long arrival)
    {
        return (long)Math.Max(0, (now - arrival) * (1000.0 / Stopwatch.Frequency));
    }

    private void ShowFreshDanmaku(DanmakuItem item, long now, long arrival, int delayMs)
    {
        long age = DanmakuAgeMs(now, arrival);
        if (age > delayMs + DanmakuFreshnessGraceMs) { _staleDanmaku++; return; }
        _recentDanmakuAges[_ageSamples % _recentDanmakuAges.Length] = age;
        _ageSamples++;
        _renderer.AddDanmaku(item);
    }

    /// 快捷键每次调整 500ms，托盘菜单和启动器可微调 100ms。
    private void StepDelay(int deltaMs)
    {
        int next = _config.DanmakuDelayMs + deltaMs;
        if (next < 0) next = 0;
        if (next > 15000) next = 15000;
        if (next == _config.DanmakuDelayMs) return;
        _config.DanmakuDelayMs = next;
        SaveConfig();
        if (next == 0) ShowShortcutFeedback("弹幕延迟补偿：关闭");
        else ShowShortcutFeedback("弹幕延迟补偿：" + (next / 1000.0).ToString("0.0") + " 秒（弹幕会等这么久再出现，用来对齐画面）");
    }

    private void StepArea(int direction)
    {
        int index = StepIndex(AreaSteps, _config.DisplayAreaPercent, direction);
        if (index < 0) return;
        _config.DisplayAreaPercent = AreaSteps[index];
        _renderer.ApplyConfig();
        SaveConfig();
        ShowShortcutFeedback("弹幕显示区域：" + AreaLabels[index]);
    }

    // 预设从小到大排列。导入的自定义值可能在两个档位之间，甚至超出所有预设。
    private static int StepIndex(int[] values, int value, int direction)
    {
        return direction > 0 ? Array.FindIndex(values, step => step > value)
            : Array.FindLastIndex(values, step => step < value);
    }

    private static int NearestIndex(int[] values, int value)
    {
        int best = 0;
        int bestDistance = int.MaxValue;
        for (int i = 0; i < values.Length; i++)
        {
            int distance = Math.Abs(values[i] - value);
            if (distance < bestDistance) { bestDistance = distance; best = i; }
        }
        return best;
    }

    // 仅会话专属文件里当前播放器自己的切源信号可以提前结束本层。
    internal static bool PlaybackDetached(string statePath, int pid)
    {
        if (pid <= 0 || string.IsNullOrEmpty(statePath)) return false;
        bool played;
        int quality;
        return LiveHub.ReadPlaybackPhase(statePath, pid, out played, out quality) == "detached";
    }

    // ------------------------------------------------------------------ 每帧
    private void Frame()
    {
        DateTime now = DateTime.UtcNow;
        long stamp = Stopwatch.GetTimestamp();
        float dt = (float)((stamp - _lastFrame) / (double)Stopwatch.Frequency);
        _lastFrame = stamp;
        // After suspend or a modal dialog, freshly drained messages should still enter at the edge.
        bool clockReset = dt > 0.5f;
        if (clockReset) dt = ScrollingIntervalMs / 1000f;

        UpdateHotkeyOwnership();
        DrainInbox();
        ReloadConfigIfChanged();
        // 即使窗口暂时消失也清理过期弹幕，恢复时不会灌出积攒的旧消息。
        ReleasePendingDanmaku(ArrivalClock());
        _renderer.Advance(now, dt);
        int interval = _composition == null && _overlayVisible && _renderer.ActiveCount > 0
            ? ScrollingIntervalMs : IdleIntervalMs;
        if (_tick.Interval != interval) _tick.Interval = interval;

        int tick = Environment.TickCount;
        if (_targetProcessMissing || unchecked(tick - _lastProcessCheck) >= 1000 || _lastProcessCheck == 0)
        {
            _lastProcessCheck = tick;
            if (PlaybackDetached(PlaybackStatePath, _targetPid))
            {
                HideOverlay();
                DanmakuHost.Log("播放器已切换媒体，结束原直播弹幕会话");
                Close();
                return;
            }
            if (_targetProcessMissing) _targetProcessAlive = false;
            else
            {
                try
                {
                    if (_targetProcess == null) _targetProcess = Process.GetProcessById(_targetPid);
                    _targetProcessAlive = !_targetProcess.HasExited;
                }
                catch (ArgumentException) { _targetProcessAlive = false; }
                catch (Exception ex) { _targetProcessAlive = null; Diagnostics.Report("播放器进程查询", ex); }
            }
        }
        if (_targetProcessAlive == false)
        {
            HideOverlay();
            DanmakuHost.Log("播放器进程已退出，弹幕会话结束（pid=" + _targetPid + "）");
            Close();
            return;
        }

        // 目标窗口没了才算「跟丢」；「不在前台」只是暂时藏起来，不能当成退出信号。
        if (!IsEligibleTargetWindow(_targetHwnd, _targetPid)
            || (IsIconic(_targetHwnd) && !IsDwmCloaked(_targetHwnd)))
        {
            // Invalidate the submitted geometry and SC input before switching targets.
            HideOverlay();
            _targetHwnd = FindTargetWindow(_targetPid);
        }
        if (_targetHwnd == IntPtr.Zero)
        {
            HideOverlay();
            if (_windowMissingTick == null) _windowMissingTick = tick;
            int missingMs = unchecked(tick - _windowMissingTick.Value);
            if (!_loggedWindowMissing && missingMs >= 1000)
            {
                _loggedWindowMissing = true;
                DanmakuHost.Log("还没找到播放器窗口（pid=" + _targetPid + "），最多等待 30 秒");
            }
            if (PlayerFollowPolicy.ShouldExit(_targetProcessAlive, missingMs))
            {
                DanmakuHost.Log("播放器窗口消失超过 30 秒，弹幕会话结束（pid=" + _targetPid + "）");
                Close();
            }
            return;
        }
        if (_loggedWindowMissing) DanmakuHost.Log("已重新找到播放器窗口（pid=" + _targetPid + "）");
        _windowMissingTick = null;
        _loggedWindowMissing = false;

        if (_userHidden || IsIconic(_targetHwnd) || IsDwmCloaked(_targetHwnd) || !IsOverlayWanted())
        {
            HideOverlay();
            return;
        }
        RECT rect;
        if (!TryGetTargetRect(out rect) || rect.Right - rect.Left < 16 || rect.Bottom - rect.Top < 16)
        {
            HideOverlay();
            return;
        }

        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (_renderer.WaitForResize(width, height, TimeSpan.FromSeconds(stamp / (double)Stopwatch.Frequency)))
        {
            HideOverlay();
            return;
        }
        int dpi = DpiForm.WindowDpi(this);
        _renderer.SetDisplayDpi(dpi);
        _renderer.Resize(width, height);
        bool composed = TryPresentComposition(rect, stamp, clockReset);
        bool blank = composed ? !_renderer.HasFurniture : !_renderer.HasOverlayContent;
        ExpireShortcutLines(stamp);
        bool hintChanged = _hintInvalid || dpi != _lastDpi || width != _hintWidth;
        float hintScale = Math.Max(0.5f, Math.Min(4f, dpi / 96f));
        int margin = (int)Math.Round(Math.Max(6f, Math.Min(20f, 12f / hintScale)) * hintScale);
        if (hintChanged) UpdateShortcutHint(width, hintScale, margin);
        Rectangle hintBounds = _hintImage == null ? Rectangle.Empty :
            new Rectangle(margin, Math.Max(0, height - margin - _hintImage.Height), _hintImage.Width, _hintImage.Height);
        bool transientHint = _statusUntil != 0 || _feedbackUntil != 0;
        if (composed) hintBounds = _renderer.PlaceOverlayHint(hintBounds, transientHint);
        bool empty = blank && hintBounds.IsEmpty;
        int surfaceWidth = composed && empty ? 1 : width;
        int surfaceHeight = composed && empty ? 1 : ShotPath == null && hintBounds.IsEmpty ? _renderer.OverlaySurfaceHeight : height;
        bool needsBlit = !_overlayVisible || !blank || !_submittedBlank || hintChanged || hintBounds != _paintedHint
            || _canvas == null || _canvas.Width != surfaceWidth || _canvas.Height != surfaceHeight
            || _lastRect.Left != rect.Left || _lastRect.Top != rect.Top || _lastAlpha != LayerAlpha(_config);
        if (needsBlit)
        {
            bool full = !_overlayVisible || _presentFailed || _canvas == null || _canvas.Width != surfaceWidth
                || _canvas.Height != surfaceHeight || _lastRect.Left != rect.Left || _lastRect.Top != rect.Top
                || _lastRect.Right != rect.Right || _lastRect.Bottom != rect.Bottom || _lastDpi != dpi
                || _lastAlpha != LayerAlpha(_config) || _partialUnavailable;
            EnsureCanvas(surfaceWidth, surfaceHeight);
            if (full) _canvasGraphics.Clear(Color.Transparent);
            else if (!_painted.IsEmpty)
            {
                // Top-down PARGB DIB. The preceding successful Blit flushed GDI+.
                // Every non-transparent pixel from the last draw is inside these rows.
                int stride = checked(_canvas.Width * 4);
                memset(IntPtr.Add(_canvasPixels, checked(_painted.Top * stride)), 0,
                    (UIntPtr)(uint)checked(_painted.Height * stride));
            }
            if (!full && !_paintedHint.IsEmpty)
            {
                _canvasGraphics.CompositingMode = CompositingMode.SourceCopy;
                try { _canvasGraphics.FillRectangle(Brushes.Transparent, _paintedHint); }
                finally { _canvasGraphics.CompositingMode = CompositingMode.SourceOver; }
            }
            if (composed) _renderer.DrawFurnitureOnly(_canvasGraphics);
            else
            {
                _renderer.Draw(_canvasGraphics);
                hintBounds = _renderer.PlaceOverlayHint(hintBounds, transientHint);
            }
            if (_hintImage != null && !hintBounds.IsEmpty) _canvasGraphics.DrawImageUnscaled(_hintImage, hintBounds.Location);
            Rectangle next = Rectangle.Intersect(new Rectangle(0, 0, surfaceWidth, surfaceHeight), _renderer.PaintBounds);
            if (next.Width <= 0 || next.Height <= 0) next = Rectangle.Empty;
            Rectangle dirty = _painted.IsEmpty ? next : next.IsEmpty ? _painted : Rectangle.Union(_painted, next);
            // The static hint ends each frame with identical pixels outside the dynamic
            // damage. Include both hint locations only when it actually changes.
            if (hintChanged || hintBounds != _paintedHint)
            {
                if (!_paintedHint.IsEmpty) dirty = dirty.IsEmpty ? _paintedHint : Rectangle.Union(dirty, _paintedHint);
                if (!hintBounds.IsEmpty) dirty = dirty.IsEmpty ? hintBounds : Rectangle.Union(dirty, hintBounds);
            }
            if (!Blit(rect, full, dirty))
            {
                int error = Marshal.GetLastWin32Error();
                if (!_presentFailed) DanmakuHost.Log("弹幕画面提交失败，等待重试。Win32=" + error
                    + " 画布=" + width + "x" + surfaceHeight);
                _presentFailed = true;
                HideOverlay();
                return;
            }
            if (_presentFailed) DanmakuHost.Log("弹幕画面提交已恢复。");
            _presentFailed = false;
            _submittedBlank = blank;
            _painted = next;
            _paintedHint = hintBounds;
            _lastAlpha = LayerAlpha(_config);
            _lastDpi = dpi;
        }
        // Publish a correctly sized transparent frame before exposing the window again.
        if (composed)
        {
            try { _composition.Show(); }
            catch (Exception ex) { UseLayeredFallback(ex); HideOverlay(); return; }
        }
        if (!_overlayVisible) { ShowWindow(Handle, SwShowNoActivate); _overlayVisible = true; }
        EnsureZOrder();

        if (!_loggedFirstBlit)
        {
            _loggedFirstBlit = true;
            DanmakuHost.Log("覆盖层就位：目标 hwnd=0x" + _targetHwnd.ToInt64().ToString("X")
                + " 客户区 " + width + "x" + height + "@" + rect.Left + "," + rect.Top
                + " 弹幕数=" + _renderer.ActiveCount + " 缩放=" + _renderer.UiScale.ToString("0.00"));
        }
        SaveShotIfDue();
        LogBitmapStatsIfDue();
    }

    private bool TryPresentComposition(RECT rect, long stamp, bool clockReset)
    {
        if (_composition != null && _compositionOwner != _targetHwnd) CloseComposition();
        if (_compositionFailed || ShotPath != null) return false;
        try
        {
            if (_composition == null)
            {
                if (_checkedCompositionTarget == _targetHwnd) return false;
                _checkedCompositionTarget = _targetHwnd;
                var className = new StringBuilder(64);
                if (GetClassNameW(_targetHwnd, className, className.Capacity) == 0) return false;
                // Use the same transparent base and resize handling for both video windows.
                string playerClass = className.ToString();
                if (!string.Equals(playerClass, "mpv", StringComparison.OrdinalIgnoreCase)
                    && playerClass != "PotPlayer64" && playerClass != "PotPlayer") return false;
                _composition = DanmakuComposition.Create(_targetHwnd);
                _compositionOwner = _targetHwnd;
                // Force a new layered frame when switching output paths.
                ReleaseCanvas();
            }
            _renderer.PrepareDraw();
            _composition.Present(_renderer, Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom),
                Math.Max(1, Math.Min(255, LayerAlpha(_config))), stamp, clockReset);
            if (!_loggedComposition) { DanmakuHost.Log("外置弹幕使用 DirectComposition 逐条合成。"); _loggedComposition = true; }
            return true;
        }
        catch (Exception ex)
        {
            UseLayeredFallback(ex);
            return false;
        }
    }

    private void CloseComposition()
    {
        if (_composition == null) return;
        _composition.Dispose();
        _composition = null;
        _compositionOwner = IntPtr.Zero;
        _checkedCompositionTarget = IntPtr.Zero;
    }

    private void UseLayeredFallback(Exception error)
    {
        _compositionFailed = true;
        CloseComposition();
        ReleaseCanvas();
        DanmakuHost.Log("DirectComposition 不可用，恢复分层弹幕覆盖层。" + error.Message);
    }

    private void HideOverlay()
    {
        _pressedSc = null;
        if (_composition != null)
        {
            try { _composition.Hide(); }
            catch (Exception ex) { UseLayeredFallback(ex); }
        }
        if (!_overlayVisible) return;
        _overlayVisible = false;
        _renderer.ScBarMouseUp();
        _scBarDragged = false;
        if (Capture) Capture = false;
        ShowWindow(Handle, SwHide);
    }

    /// 每 10 秒记一次「共享位图存活数」——所有权模型下它必须**收敛**（缓存容量有界），
    /// 一路单调涨就是漏还租约。demo 模式实跑时靠这条看趋势（离线回归只看得到单点）。
    private void LogBitmapStatsIfDue()
    {
        if ((DateTime.UtcNow - _lastStatsAt).TotalSeconds < 10) return;
        _lastStatsAt = DateTime.UtcNow;
        DanmakuHost.Log("位图统计：存活=" + SharedBitmap.LiveCount
            + " 累计释放=" + SharedBitmap.FreedTotal
            + " 弹幕数=" + _renderer.ActiveCount);
        DanmakuHost.Log("弹幕统计：" + _renderer.StatisticsText.Replace("\r\n", "；"));
        int inputDepth;
        long inputDropped;
        lock (_gate) { inputDepth = _inbox.Count; inputDropped = _inboxDropped; }
        int count = (int)Math.Min(_recentDanmakuAges.Length, _ageSamples);
        long[] ages = new long[count];
        Array.Copy(_recentDanmakuAges, ages, count);
        Array.Sort(ages);
        long p95 = count == 0 ? 0 : ages[(int)Math.Ceiling(count * 0.95) - 1];
        DanmakuHost.Log("弹幕入箱=" + inputDepth + " 延迟队列=" + _pendingDanmaku.Count
            + " 入箱丢弃=" + inputDropped + " 延迟队列丢弃=" + _pendingDropped
            + " 超龄丢弃=" + _staleDanmaku + " 送入排版 P95=" + p95 + "ms（样本 " + count + "）");
    }

    private DateTime _lastStatsAt = DateTime.UtcNow;

    private void SaveShotIfDue()
    {
        if (ShotPath == null || _shotIndex >= _shotAtSeconds.Count) return;
        double elapsed = (DateTime.UtcNow - _startedAt).TotalSeconds;
        if (elapsed < _shotAtSeconds[_shotIndex]) return;
        try
        {
            string path = _shotIndex == 0
                ? ShotPath
                : Path.Combine(Path.GetDirectoryName(ShotPath),
                    Path.GetFileNameWithoutExtension(ShotPath) + "-" + _shotIndex + Path.GetExtension(ShotPath));
            // 画布是带透明通道的，直接存 PNG 的话看的时候会被合成到白底上，
            // 白色弹幕就「看不见」了。这里先垫一层中灰，跟真实视频画面更接近，也方便看描边。
            using (Bitmap flattened = new Bitmap(_canvas.Width, _canvas.Height,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(flattened))
                {
                    g.Clear(Color.FromArgb(255, 118, 122, 128));
                    g.DrawImage(_canvas, 0, 0, _canvas.Width, _canvas.Height);
                }
                flattened.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
            DanmakuHost.Log("已存帧 " + path + "（t=" + elapsed.ToString("0.0") + "s，弹幕 " + _renderer.ActiveCount
                + " 条，SC " + _renderer.SuperChatActiveCount + " 条）");
        }
        catch (Exception ex) { DanmakuHost.Log("存帧失败: " + ex.Message); }
        _shotIndex++;
    }

    private bool _loggedFirstBlit;
    private bool _submittedBlank;
    private bool _hintInvalid = true;
    private int _hintWidth;
    private Bitmap _hintImage;
    private Rectangle _paintedHint;

    private static string ShortcutLabel(string spec)
    {
        uint mods, key;
        if (!ParseHotkey(spec, out mods, out key)) return "";
        string label = key == 0x28 ? "↓" : key == 0x26 ? "↑" : key == 0x25 ? "←" : key == 0x27 ? "→"
            : key == 0xDB ? "[" : key == 0xDD ? "]" : ((Keys)key).ToString();
        return ((mods & 2) != 0 ? "Ctrl+" : "") + ((mods & 1) != 0 ? "Alt+" : "")
            + ((mods & 4) != 0 ? "Shift+" : "") + ((mods & 8) != 0 ? "Win+" : "") + label;
    }

    private static string HintGroup(string key, string state)
    {
        return key.Length == 0 ? state : key + " " + state;
    }

    private int ShortcutFontPx { get { return (int)Math.Round(25.0 * _renderer.EffectiveFontScale / 100, MidpointRounding.AwayFromZero); } }
    private string _shortcutFeedback;
    private long _feedbackUntil, _statusUntil;

    private void ShowShortcutFeedback(string text)
    {
        _shortcutFeedback = text;
        _feedbackUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5 / 2;
        _hintInvalid = true;
    }

    private void ExpireShortcutLines(long stamp)
    {
        if (_feedbackUntil != 0 && stamp >= _feedbackUntil)
        {
            _feedbackUntil = 0;
            _shortcutFeedback = null;
            _hintInvalid = true;
        }
        if (_statusUntil != 0 && stamp >= _statusUntil)
        {
            _statusUntil = 0;
            _hintInvalid = true;
        }
    }

    private static string ActiveKeyLabel(string[] bindings, Keys key, int equivalentAction)
    {
        int custom = ConfiguredAction(bindings, 0, (uint)key);
        if (custom == 0 || custom == equivalentAction) return key.ToString();
        if (equivalentAction == 0) return "";
        string other = bindings[equivalentAction - HotkeyToggleDanmaku];
        uint modifiers, alternateKey;
        return ParseHotkey(other, out modifiers, out alternateKey) && ConfiguredAction(bindings, modifiers, alternateKey) == equivalentAction
            ? ShortcutLabel(other) : "";
    }

    private string ShortcutHintText()
    {
        string[] bindings = ConfiguredHotkeys();
        string smaller = ActiveKeyLabel(bindings, Keys.F7, HotkeyFontDown);
        string larger = ActiveKeyLabel(bindings, Keys.F8, HotkeyFontUp);
        string fontKeys = smaller.Length == 0 ? larger : larger.Length == 0 ? smaller : smaller + "/" + larger;
        return HintGroup(fontKeys, "字号 " + ShortcutFontPx + "px") + " · " +
            HintGroup(ActiveKeyLabel(bindings, Keys.F9, HotkeyToggleDanmaku), _renderer.DanmakuVisible ? "弹幕开" : "弹幕关") + " · " +
            HintGroup(ActiveKeyLabel(bindings, Keys.F10, 0), _renderer.EffectiveScMode == "off" ? "SC关" : "SC开");
    }

    private void UpdateShortcutHint(int width, float scale, int margin)
    {
        _hintInvalid = false;
        _hintWidth = width;
        if (_hintImage != null) { _hintImage.Dispose(); _hintImage = null; }
        int available = Math.Max(1, width - margin * 2);
        float hintEm = Math.Max(9f, Math.Min(17f, 13f / scale)) * scale;
        float statusEm = Math.Max(10f, Math.Min(19f, 15f / scale)) * scale;
        int gap = (int)Math.Round(3 * scale);
        using (var hint = RenderShortcutLine(_config.ShowShortcutHint ? ShortcutHintText() : null, hintEm, scale, available, Color.FromArgb(150, Color.White)))
        using (var status = RenderShortcutLine(_statusUntil != 0 ? _statusText : null, statusEm, scale, available, Color.FromArgb(200, Color.White)))
        using (var feedback = RenderShortcutLine(_shortcutFeedback, statusEm, scale, available, Color.FromArgb(255, 214, 102)))
        {
            int w = 0, h = 0;
            foreach (Bitmap line in new[] { hint, status, feedback })
            {
                if (line == null) continue;
                w = Math.Max(w, line.Width);
                h += line.Height + (line == hint ? 0 : gap);
            }
            if (h == 0) return;
            _hintImage = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(_hintImage))
            {
                if (feedback != null) g.DrawImageUnscaled(feedback, 0, 0);
                if (status != null) g.DrawImageUnscaled(status, 0, feedback == null ? 0 : feedback.Height + gap);
                if (hint != null) g.DrawImageUnscaled(hint, 0, h - hint.Height);
            }
        }
    }

    private Bitmap RenderShortcutLine(string text, float em, float scale, int available, Color color)
    {
        if (String.IsNullOrEmpty(text)) return null;
        using (var font = new Font(_config.FontFamily, em, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var path = new GraphicsPath())
        using (var shadow = new SolidBrush(Color.FromArgb(230, Color.Black)))
        using (var foreground = new SolidBrush(color))
        {
            int padding = (int)Math.Ceiling(scale) + 1;
            // Wrap long user bindings on narrow players; the text bitmap contains only ink.
            path.AddString(text, font.FontFamily, (int)font.Style, em,
                new RectangleF(0, 0, Math.Max(1, available - 2 * padding), em * 8), StringFormat.GenericTypographic);
            Rectangle bounds = Rectangle.Ceiling(path.GetBounds());
            bounds.Inflate(padding, padding);
            var image = new Bitmap(Math.Min(available, bounds.Width), bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var graphics = Graphics.FromImage(image))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.TranslateTransform(-bounds.X, -bounds.Y);
                // Match the four outline passes and the lower-right shadow in the classic overlay.
                foreach (PointF offset in new[] { new PointF(-scale, 0), new PointF(scale, 0),
                    new PointF(0, -scale), new PointF(0, scale), new PointF(scale, scale) })
                {
                    GraphicsState normal = graphics.Save();
                    graphics.TranslateTransform(offset.X, offset.Y);
                    graphics.FillPath(shadow, path);
                    graphics.Restore(normal);
                }
                graphics.FillPath(foreground, path);
            }
            return image;
        }
    }
    private IntPtr _canvasPixels;
    private Rectangle _painted;
    private int _lastAlpha;
    private int _lastDpi;
    private bool _partialUnavailable;
    private bool _presentFailed;
    private DateTime _lastTopmostAt = DateTime.MinValue;
    private bool _wasTopmost;

    /// 覆盖层的层叠方式。
    ///
    /// 默认 **贴在播放器正上方**（不是 HWND_TOPMOST）：用 `GetWindow(目标, GW_HWNDPREV)` 拿到
    /// 「当前正好压在播放器上面的那个窗口」，把自己插到它后面 —— 结果就是覆盖层紧贴播放器之上，
    /// 而**别的程序盖住播放器时，弹幕也一起被盖住**，不会一直霸着最前面。
    /// 播放器被激活到最前时 `GW_HWNDPREV` 返回 NULL（等价 HWND_TOP），正好又贴回播放器上方。
    ///
    /// 只有 `AlwaysOnTop=true`（放副屏常驻）时才用 HWND_TOPMOST。
    private void EnsureZOrder()
    {
        IntPtr visual = _composition == null ? IntPtr.Zero : _composition.Window;
        const uint positionFlags = SwpNoMove | SwpNoSize | SwpNoActivate | 0x0200; // SWP_NOOWNERZORDER
        if (_config.AlwaysOnTop)
        {
            if (!_wasTopmost || (DateTime.UtcNow - _lastTopmostAt).TotalMilliseconds > 800)
            {
                if (visual != IntPtr.Zero) SetWindowPos(visual, HwndTopmost, 0, 0, 0, 0, positionFlags);
                SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0, positionFlags);
                _wasTopmost = true;
                _lastTopmostAt = DateTime.UtcNow;
            }
            return;
        }
        if (_wasTopmost)
        {
            if (visual != IntPtr.Zero) SetWindowPos(visual, HwndNotTopmost, 0, 0, 0, 0, positionFlags);
            SetWindowPos(Handle, HwndNotTopmost, 0, 0, 0, 0, positionFlags);
            _wasTopmost = false;
        }
        IntPtr above = GetWindow(_targetHwnd, GwHwndPrev);
        if (visual == IntPtr.Zero)
        {
            if (above != Handle) SetWindowPos(Handle, above, 0, 0, 0, 0, positionFlags);
            return;
        }
        if (above == visual && GetWindow(visual, GwHwndPrev) == Handle) return;
        while (above != IntPtr.Zero && (above == Handle || above == visual)) above = GetWindow(above, GwHwndPrev);
        SetWindowPos(Handle, above, 0, 0, 0, 0, positionFlags);
        SetWindowPos(visual, Handle, 0, 0, 0, 0, positionFlags);
    }

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    private void EnsureCanvas(int width, int height)
    {
        if (_canvas != null && _canvas.Width == width && _canvas.Height == height) return;
        ReleaseCanvas();
        try
        {
            var header = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)),
                Width = width, Height = -height, Planes = 1, BitsPerPixel = 32 };
            IntPtr pixels;
            _canvasDc = CreateCompatibleDC(IntPtr.Zero);
            if (_canvasDc == IntPtr.Zero) throw new InvalidOperationException("无法创建弹幕画布 DC");
            _dib = CreateDIBSection(_canvasDc, ref header, 0, out pixels, IntPtr.Zero, 0);
            if (_dib == IntPtr.Zero || pixels == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            _canvasPixels = pixels;
            _previousBitmap = SelectObject(_canvasDc, _dib);
            if (_previousBitmap == IntPtr.Zero) throw new InvalidOperationException("无法选入弹幕画布");
            // GDI+ draws directly into the top-down premultiplied surface used by the layered window.
            _canvas = new Bitmap(width, height, checked(width * 4), System.Drawing.Imaging.PixelFormat.Format32bppPArgb, pixels);
            _canvasGraphics = Graphics.FromImage(_canvas);
            _canvasGraphics.SmoothingMode = SmoothingMode.AntiAlias;
            _canvasGraphics.TextRenderingHint = TextRenderingHint.AntiAlias;
            _canvasGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        }
        catch { ReleaseCanvas(); throw; }
    }

    private void ReleaseCanvas()
    {
        if (_canvasGraphics != null) { _canvasGraphics.Dispose(); _canvasGraphics = null; }
        if (_canvas != null) { _canvas.Dispose(); _canvas = null; }
        if (_previousBitmap != IntPtr.Zero) SelectObject(_canvasDc, _previousBitmap);
        if (_canvasDc != IntPtr.Zero) DeleteDC(_canvasDc);
        if (_dib != IntPtr.Zero) DeleteObject(_dib);
        _previousBitmap = _canvasDc = _dib = IntPtr.Zero;
        _canvasPixels = IntPtr.Zero;
        _painted = Rectangle.Empty;
    }

    // Windows retains the submitted bitmap. Allocate it only when this separate
    // visual window is shown or resized; ordinary animation needs no GDI work.
    internal static void SubmitTransparentBase(IntPtr window, Rectangle bounds)
    {
        var size = new SIZE { cx = bounds.Width, cy = bounds.Height };
        var target = new POINT { x = bounds.X, y = bounds.Y };
        var source = new POINT();
        var blend = new BLENDFUNCTION { SourceAlpha = 255, AlphaFormat = 1 };
        var header = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)),
            Width = size.cx, Height = -size.cy, Planes = 1, BitsPerPixel = 32 };
        int bytes = checked(size.cx * size.cy * 4);
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new InvalidOperationException("无法创建透明底图 DC");
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            IntPtr pixels;
            bitmap = CreateDIBSection(dc, ref header, 0, out pixels, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || pixels == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            memset(pixels, 0, (UIntPtr)(uint)bytes);
            IntPtr previous = SelectObject(dc, bitmap);
            if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw new InvalidOperationException("无法选入透明底图");
            if (!UpdateLayeredWindow(window, IntPtr.Zero, ref target, ref size, dc, ref source, 0, ref blend, UlwAlpha))
                throw new System.ComponentModel.Win32Exception();
        }
        finally
        {
            DeleteDC(dc);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
        }
    }

    internal static int LayerAlpha(DanmakuConfig config)
    {
        return config.SolidText ? 255 : (int)Math.Round(255.0 * config.OpacityPercent / 100.0);
    }

    private unsafe bool Blit(RECT rect, bool full, Rectangle dirty)
    {
        int alpha = LayerAlpha(_config);
        if (alpha < 1) alpha = 1;
        if (alpha > 255) alpha = 255;

        _canvasGraphics.Flush(FlushIntention.Sync);
        SIZE size = new SIZE { cx = _canvas.Width, cy = _canvas.Height };
        POINT dst = new POINT { x = rect.Left, y = rect.Top };
        POINT src = new POINT();
        BLENDFUNCTION blend = new BLENDFUNCTION { SourceAlpha = (byte)alpha, AlphaFormat = 1 };
        bool triedPartial = !full && (long)dirty.Width * dirty.Height < (long)size.cx * size.cy * 3 / 4;
        if (triedPartial)
        {
            if (dirty.IsEmpty) return true;
            RECT bounds = new RECT { Left = dirty.Left, Top = dirty.Top, Right = dirty.Right, Bottom = dirty.Bottom };
            LayerUpdate update = new LayerUpdate { Size = (uint)sizeof(LayerUpdate), Destination = &dst,
                Dimensions = &size, SourceDc = _canvasDc, Source = &src, Blend = &blend, Flags = UlwAlpha, Dirty = &bounds };
            if (UpdateLayeredWindowIndirect(Handle, ref update)) return true;
        }
        if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, _canvasDc, ref src, 0, ref blend, UlwAlpha)) return false;
        // Only turn off the optimization when this HWND accepts a full submission but rejects a partial one.
        if (triedPartial) _partialUnavailable = true;
        _lastRect = rect;
        return true;
    }

    // ------------------------------------------------------------------ 跟随目标窗口
    private bool TryGetTargetRect(out RECT rect)
    {
        rect = new RECT();
        if (_targetHwnd == IntPtr.Zero || !IsWindow(_targetHwnd)) return false;

        // 客户区 = 真正的画面区域（窗口模式下不盖标题栏）
        RECT client;
        if (GetClientRect(_targetHwnd, out client))
        {
            POINT origin = new POINT();
            origin.x = 0; origin.y = 0;
            if (ClientToScreen(_targetHwnd, ref origin))
            {
                rect.Left = origin.x;
                rect.Top = origin.y;
                rect.Right = origin.x + (client.Right - client.Left);
                rect.Bottom = origin.y + (client.Bottom - client.Top);
                if (rect.Right > rect.Left && rect.Bottom > rect.Top) return true;
            }
        }
        // 兜底：DWM 无阴影外框；再不行才用 GetWindowRect（它多一圈不可见边框，实测 11px）
        RECT frame;
        if (DwmGetWindowAttribute(_targetHwnd, 9, out frame, Marshal.SizeOf(typeof(RECT))) == 0
            && frame.Right > frame.Left) { rect = frame; return true; }
        if (GetWindowRect(_targetHwnd, out frame)) { rect = frame; return true; }
        return false;
    }

    // Win+Tab previews can show unowned tool windows on every desktop while
    // the player on the current desktop is still visible and uncloaked.
    private static bool TaskViewActive(IntPtr foreground)
    {
        if (foreground == IntPtr.Zero) return false;
        uint pid, shellPid;
        IntPtr shell = GetShellWindow();
        if (shell == IntPtr.Zero || GetWindowThreadProcessId(shell, out shellPid) == 0
            || GetWindowThreadProcessId(foreground, out pid) == 0 || shellPid != pid) return false;

        var name = new StringBuilder(64);
        RECT rect;
        if (GetClassNameW(foreground, name, name.Capacity) == 0
            || !GetWindowRect(foreground, out rect)) return false;
        Rectangle bounds = Screen.FromHandle(foreground).Bounds;
        bool covers = rect.Left <= bounds.Left && rect.Top <= bounds.Top
            && rect.Right >= bounds.Right && rect.Bottom >= bounds.Bottom;
        return PlayerFollowPolicy.IsTaskView(shellPid, pid, name.ToString(), covers);
    }

    /// 什么时候把覆盖层藏起来。
    /// 默认模式（贴在播放器正上方）**不需要藏** —— 别的程序盖住播放器时，覆盖层自然一起被盖住。
    /// 只有 AlwaysOnTop（HWND_TOPMOST）时才有必要：那种情况下不藏就会一直霸在最前面。
    private bool IsOverlayWanted()
    {
        IntPtr foreground = GetForegroundWindow();
        if (TaskViewActive(foreground)) return false;
        if (!_config.AlwaysOnTop) return true;
        if (!_config.HideWhenNotForeground) return true;
        if (foreground == IntPtr.Zero) return true;
        if (foreground == _targetHwnd) return true;
        // mpv / PotPlayer 的弹窗（右键菜单等）是它自己的子窗口
        IntPtr parent = foreground;
        for (int i = 0; i < 4 && parent != IntPtr.Zero; i++)
        {
            if (parent == _targetHwnd) return true;
            parent = GetParent(parent);
        }
        // 前台是我们自己的托盘/菜单时不隐藏
        if (foreground == Handle) return true;
        return false;
    }

    private bool CanUseScInput()
    {
        return _overlayVisible && !_presentFailed && !_userHidden
            && IsEligibleTargetWindow(_targetHwnd, _targetPid) && !IsIconic(_targetHwnd)
            && !IsDwmCloaked(_targetHwnd) && !TaskViewActive(GetForegroundWindow());
    }

    private static bool IsDwmCloaked(IntPtr hwnd)
    {
        // The Shell cloaks windows on inactive virtual desktops without clearing WS_VISIBLE.
        uint flags;
        return DwmGetWindowAttribute(hwnd, DwmwaCloaked, out flags, sizeof(uint)) >= 0 && flags != 0;
    }

    private static bool IsEligibleTargetWindow(IntPtr hwnd, int pid)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return false;
        uint windowPid;
        return GetWindowThreadProcessId(hwnd, out windowPid) != 0 && windowPid == (uint)pid
            && GetWindow(hwnd, 4) == IntPtr.Zero; // GW_OWNER: exclude owned menus and dialogs.
    }

    private static IntPtr FindTargetWindow(int pid)
    {
        IntPtr best = IntPtr.Zero;
        IntPtr minimized = IntPtr.Zero;
        long bestArea = 0;
        try
        {
            EnumWindows(delegate (IntPtr hwnd, IntPtr param)
            {
                if (!IsEligibleTargetWindow(hwnd, pid)) return true;
                if (IsIconic(hwnd)) { if (minimized == IntPtr.Zero) minimized = hwnd; return true; }
                RECT rect;
                if (!GetWindowRect(hwnd, out rect) || rect.Right - rect.Left < 16 || rect.Bottom - rect.Top < 16) return true;
                long area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                if (area > bestArea) { bestArea = area; best = hwnd; }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception) { }
        return best != IntPtr.Zero ? best : minimized;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    // ------------------------------------------------------------------ 收件箱
    // Dropping the oldest message on each arrival can leave an overlay
    // permanently empty if the queue fills before the chosen delay elapses.
    // Pace extra arrivals by their actual receipt time and preserve deadlines.
    private bool KeepDelayedMessage(DanmakuItem item, long arrivedAt)
    {
        int count = _pendingDanmaku.Count;
        if (count >= MaxPendingDanmaku) return false;
        if (count < DelayWarmup || _config.DanmakuDelayMs <= 0)
        {
            _delayCredits = DelayBurst;
            _lastDelayArrival = arrivedAt;
            return true;
        }
        long elapsed = Math.Max(0, arrivedAt - _lastDelayArrival);
        _lastDelayArrival = Math.Max(_lastDelayArrival, arrivedAt);
        int regular = MaxPendingDanmaku - DelayWarmup - DelayBurst - DelayReserve;
        _delayCredits = Math.Min(DelayBurst, _delayCredits +
            elapsed * (1000.0 / Stopwatch.Frequency) * regular / _config.DanmakuDelayMs);
        if (_delayCredits >= 1 && count < MaxPendingDanmaku - DelayReserve)
        {
            _delayCredits--;
            return true;
        }
        return _renderer.ImportantForDelay(item);
    }

    private void DrainInbox()
    {
        long start = Stopwatch.GetTimestamp();
        for (int guard = 0; guard < 32; guard++)
        {
            if (guard > 0 && Stopwatch.GetTimestamp() - start >= Stopwatch.Frequency / 500) break;
            InboxEntry entry;
            lock (_gate)
            {
                if (_inbox.Count == 0) break;
                entry = _inbox.Take();
            }
            object message = entry.Message;
            DanmakuItem danmaku = message as DanmakuItem;
            if (danmaku != null)
            {
                if (_userHidden || !_renderer.DanmakuVisible) continue;
                if (_config.DanmakuDelayMs > 0 || _pendingDanmaku.Count > 0)
                {
                    PendingDanmaku pending;
                    pending.Item = danmaku;
                    pending.ArrivedAt = entry.ArrivedAt;
                    if (!KeepDelayedMessage(danmaku, entry.ArrivedAt))
                    {
                        // Report together with the periodic counts, never write
                        // diagnostic files repeatedly in the hot frame path.
                        _pendingDropped++;
                        continue;
                    }
                    _pendingDanmaku.Enqueue(pending);
                }
                else ShowFreshDanmaku(danmaku, ArrivalClock(), entry.ArrivedAt, 0);
                continue;
            }
            LiveEvent liveEvent = message as LiveEvent;
            if (liveEvent != null) { _renderer.AddLiveEvent(liveEvent); continue; }
            SuperChatItem sc = message as SuperChatItem;
            if (sc != null) { _renderer.AddSuperChat(sc); continue; }
            ScDelete delete = message as ScDelete;
            if (delete != null) { _renderer.RemoveSuperChat(delete.Id); continue; }
            StatusNote note = message as StatusNote;
            if (note != null)
            {
                _statusText = note.Text;
                _statusUntil = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
                _hintInvalid = true;
                continue;
            }
            EmoticonsNote emoticons = message as EmoticonsNote;
            if (emoticons != null) { _renderer.SetEmoticons(emoticons.Dict); continue; }
        }
    }

    // ------------------------------------------------------------------ 配置热重载
    private bool _configReloadFailed;
    private void ReloadConfigIfChanged()
    {
        if ((DateTime.UtcNow - _lastConfigCheck).TotalSeconds < 1) return;
        _lastConfigCheck = DateTime.UtcNow;
        try
        {
            if (!File.Exists(_configPath)) return;
            DateTime stamp = File.GetLastWriteTimeUtc(_configPath);
            if (stamp <= _lastConfigWrite) return;
            DanmakuConfig fresh;
            if (!DanmakuConfig.TryLoad(_configPath, out fresh))
            {
                if (!_configReloadFailed) _renderer.ShowTransient("弹幕设置读取失败，保留上次设置；文件恢复后自动重试");
                _configReloadFailed = true;
                return; // 不推进成功时间戳，解锁后即使 mtime 不变也会重试。
            }
            ApplyReloadedConfig(fresh);
            ApplyConfigAndHotkeys();
            ShowShortcutFeedback("设置已更新");
            _lastConfigWrite = stamp;
            _configReloadFailed = false;
        }
        catch (Exception ex) { Diagnostics.Report("配置热重载", ex); }
    }

    // F7–F10 are session overrides. An unrelated settings change must not
    // undo them, especially when the user has hidden a busy chat or an SC.
    private void ApplyReloadedConfig(DanmakuConfig fresh)
    {
        lock (_gate)
        {
            if (_config.FontScalePercent != fresh.FontScalePercent) _renderer.ShortcutFontScale = null;
            if (_config.ScMode != fresh.ScMode)
            {
                if (_renderer.EffectiveScMode != "off") _resumeScMode = _renderer.EffectiveScMode;
                _renderer.ShortcutScMode = null;
            }
            if (_config.Enabled != fresh.Enabled) _renderer.ShortcutDanmaku = null;
            CopyInto(_config, fresh);
            DiscardHiddenDanmaku();
        }
    }

    private static void CopyInto(DanmakuConfig target, DanmakuConfig source)
    {
        target.CopyFrom(source);
    }

    private void ApplyConfigAndHotkeys()
    {
        _hintInvalid = true;
        if (IsHandleCreated) { UnregisterHotkeys(); _hotkeysActive = false; UpdateHotkeyOwnership(); }
        _renderer.ApplyConfig();
    }

    private bool TrySaveMergedConfig()
    {
        // 保存会合并另一窗口刚写入的设置。保留旧值直到应用合并结果，才能识别被明确修改的快捷键覆盖项。
        DanmakuConfig merged = _config.Clone();
        if (!merged.Save(_configPath)) return false;
        ApplyReloadedConfig(merged);
        return true;
    }

    private void SaveConfig()
    {
        try
        {
            if (!TrySaveMergedConfig())
            {
                Diagnostics.Report("覆盖层配置保存", null);
                _renderer.ShowTransient("弹幕设置保存失败，本次更改尚未保存");
                return;
            }
            ApplyConfigAndHotkeys();
            _lastConfigWrite = File.GetLastWriteTimeUtc(_configPath);
        }
        catch (Exception ex) { Diagnostics.Report("覆盖层配置保存", ex); _renderer.ShowTransient("弹幕设置保存失败，本次更改尚未保存"); }
    }

    // ------------------------------------------------------------------ 交互
    // Called on the overlay thread with the inbox gate held. SC, deletes and
    // other events continue to run while normal chat is hidden.
    private void DiscardHiddenDanmaku()
    {
        if (!_userHidden && _renderer.DanmakuVisible) return;
        _inbox.ClearDanmaku();
        _pendingDanmaku.Clear();
        _renderer.ClearAdmissionQueue();
    }

    private void ToggleDanmaku()
    {
        lock (_gate)
        {
            _config.Enabled = !_renderer.DanmakuVisible;
            _renderer.ShortcutDanmaku = null;
            DiscardHiddenDanmaku();
        }
        ShowShortcutFeedback(_config.Enabled ? "弹幕已开启" : "弹幕已关闭");
        SaveConfig();
    }

    private void ToggleOverlay()
    {
        lock (_gate)
        {
            _userHidden = !_userHidden;
            DiscardHiddenDanmaku();
        }
        ShowShortcutFeedback(_userHidden ? "覆盖层已隐藏" : "覆盖层已显示");
    }

    private void CycleSuperChatMode()
    {
        string[] order = new string[] { "full", "compact", "badge", "off" };
        string current = _renderer.EffectiveScMode;
        int index = Array.IndexOf(order, current);
        if (current != "off") _resumeScMode = current;
        _renderer.ShortcutScMode = null;
        _config.ScMode = order[(index + 1 + order.Length) % order.Length];
        ShowShortcutFeedback("SC：" + ScModeName(_config.ScMode));
        SaveConfig();
    }

    private void ToggleSessionDanmaku()
    {
        lock (_gate)
        {
            _renderer.ShortcutDanmaku = !_renderer.DanmakuVisible;
            DiscardHiddenDanmaku();
        }
        ShowShortcutFeedback(_renderer.DanmakuVisible ? "弹幕已显示" : "弹幕已隐藏（F9 恢复）");
    }

    internal Action RefreshSuperChats;
    private string _resumeScMode = "full";
    private void ToggleSuperChat()
    {
        if (_renderer.EffectiveScMode == "off")
        {
            _renderer.ShortcutScMode = _resumeScMode;
            if (RefreshSuperChats != null) RefreshSuperChats();
        }
        else
        {
            _resumeScMode = _renderer.EffectiveScMode;
            _renderer.ShortcutScMode = "off";
        }
        ShowShortcutFeedback(_renderer.EffectiveScMode == "off" ? "SC 卡片已隐藏（F10 恢复）" : "SC 卡片已显示");
    }

    private static string ScModeName(string mode)
    {
        if (mode == "compact") return "折叠成一行";
        if (mode == "badge") return "只留计数角标";
        if (mode == "off") return "关闭";
        return "完整卡片";
    }

    private static string CornerName(string corner)
    {
        if (corner == "br") return "右下";
        if (corner == "tl") return "左上";
        if (corner == "bl") return "左下";
        return "右上";
    }

    private static string FontLabelOf(int percent)
    {
        int index = Array.IndexOf(FontSteps, percent);
        return index < 0 ? percent + "%" : FontLabels[index] + "（" + percent + "%）";
    }

    private static string AreaLabelOf(int percent)
    {
        int index = Array.IndexOf(AreaSteps, percent);
        return index < 0 ? percent + "%" : AreaLabels[index];
    }

    private static string SpeedLabelOf(int percent)
    {
        int index = Array.IndexOf(SpeedSteps, percent);
        return index < 0 ? percent + "%" : SpeedLabels[index];
    }

    private static string DensityLabelOf(int max)
    {
        int index = NearestIndex(DensitySteps, max);
        return DensityLabels[index];
    }

    // ------------------------------------------------------------------ 托盘
    private void SetTray()
    {
        try
        {
            _tray = new NotifyIcon();
            _tray.Icon = BuildTrayIcon();
            _tray.Text = _title;
            _tray.Visible = true;
            _tray.ContextMenuStrip = new ContextMenuStrip();
            _tray.ContextMenuStrip.Opening += delegate { RebuildTrayMenu(); };
            RebuildTrayMenu();
            _tray.DoubleClick += delegate { ToggleOverlay(); };
        }
        catch (Exception) { }
    }

    private static Icon BuildTrayIcon()
    {
        using (Bitmap bitmap = new Bitmap(32, 32))
        {
            using (Graphics g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush back = new SolidBrush(Color.FromArgb(255, 0, 161, 214)))
                    g.FillEllipse(back, 0, 0, 31, 31);
                using (Font font = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (SolidBrush brush = new SolidBrush(Color.White))
                using (StringFormat format = new StringFormat())
                {
                    format.Alignment = StringAlignment.Center;
                    format.LineAlignment = StringAlignment.Center;
                    g.DrawString("弹", font, brush, new RectangleF(0, 0, 32, 32), format);
                }
            }
            IntPtr handle = bitmap.GetHicon();
            try { return (Icon)Icon.FromHandle(handle).Clone(); }
            finally { DestroyIcon(handle); }
        }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

    private void RebuildTrayMenu()
    {
        if (_tray == null) return;
        ContextMenuStrip menu = _tray.ContextMenuStrip;
        menu.Items.Clear();

        ToolStripMenuItem header = new ToolStripMenuItem(_statusText.Length == 0 ? _title : _statusText);
        header.Enabled = false;
        menu.Items.Add(header);
        // 静默失败摘要：日志写不进去、配置存不上这类事，用户在这里才看得到。
        // 平时这一行不出现（Summary() 返回 null）。
        string diag = Diagnostics.Summary();
        if (diag != null)
        {
            ToolStripMenuItem diagItem = new ToolStripMenuItem("⚠ " + diag);
            diagItem.ForeColor = Color.Firebrick;
            menu.Items.Add(diagItem);
        }
        menu.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem toggle = new ToolStripMenuItem("显示弹幕", null,
            delegate { ToggleDanmaku(); });
        toggle.Checked = _renderer.DanmakuVisible;
        toggle.CheckOnClick = false;
        menu.Items.Add(toggle);

        ToolStripMenuItem overlay = new ToolStripMenuItem(_userHidden ? "显示覆盖层（Ctrl+Alt+O）" : "隐藏覆盖层（Ctrl+Alt+O）",
            null, delegate { ToggleOverlay(); });
        menu.Items.Add(overlay);

        ToolStripMenuItem sc = new ToolStripMenuItem("SC 醒目留言： " + ScModeName(_renderer.EffectiveScMode));
        string[] modes = new string[] { "full", "compact", "badge", "off" };
        for (int i = 0; i < modes.Length; i++)
        {
            string mode = modes[i];
            ToolStripMenuItem entry = new ToolStripMenuItem(ScModeName(mode), null, delegate
            {
                if (_renderer.EffectiveScMode != "off") _resumeScMode = _renderer.EffectiveScMode;
                _renderer.ShortcutScMode = null;
                _config.ScMode = mode;
                _renderer.ShowTransient("SC：" + ScModeName(mode));
                SaveConfig();
            });
            entry.Checked = _renderer.EffectiveScMode == mode;
            sc.DropDownItems.Add(entry);
        }
        menu.Items.Add(sc);
        ToolStripMenuItem testSc = new ToolStripMenuItem("显示测试 SC（验 emoji 有没有豆腐块）",
            null, delegate { ShowTestSuperChat(); });
        if (_userHidden || _renderer.EffectiveScMode == "off" || _renderer.EffectiveScMode == "badge")
        {
            testSc.Enabled = false;
            testSc.Text = _userHidden ? "测试 SC（请先显示覆盖层）" : "测试 SC（请先切换至完整或折叠卡片）";
        }
        menu.Items.Add(testSc);
        menu.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem size = new ToolStripMenuItem("弹幕字号：" + FontLabelOf(_config.FontScalePercent)
            + "（Ctrl+Alt+↑ / ↓）");
        for (int i = 0; i < FontSteps.Length; i++)
        {
            int value = FontSteps[i];
            ToolStripMenuItem entry = new ToolStripMenuItem(FontLabels[i] + "（" + value + "%）", null, delegate
            {
                _renderer.ShortcutFontScale = null;
                _config.FontScalePercent = value;
                _renderer.ApplyConfig();
                SaveConfig();
                _renderer.ShowTransient("弹幕字号：" + FontLabelOf(value));
            });
            entry.Checked = _config.FontScalePercent == value;
            size.DropDownItems.Add(entry);
        }
        menu.Items.Add(size);

        ToolStripMenuItem area = new ToolStripMenuItem("弹幕显示区域：" + AreaLabelOf(_config.DisplayAreaPercent)
            + "（Ctrl+Alt+← / →）");
        for (int i = 0; i < AreaSteps.Length; i++)
        {
            int value = AreaSteps[i];
            ToolStripMenuItem entry = new ToolStripMenuItem(AreaLabels[i], null, delegate
            {
                _config.DisplayAreaPercent = value;
                _renderer.ApplyConfig();
                SaveConfig();
                _renderer.ShowTransient("弹幕显示区域：" + AreaLabelOf(value));
            });
            entry.Checked = _config.DisplayAreaPercent == value;
            area.DropDownItems.Add(entry);
        }
        menu.Items.Add(area);

        ToolStripMenuItem opacity = new ToolStripMenuItem("不透明度：" + _config.OpacityPercent + "%");
        for (int i = 0; i < OpacitySteps.Length; i++)
        {
            int value = OpacitySteps[i];
            ToolStripMenuItem entry = new ToolStripMenuItem(value + "%", null, delegate
            {
                _config.OpacityPercent = value;
                SaveConfig();
            });
            entry.Checked = _config.OpacityPercent == value;
            opacity.DropDownItems.Add(entry);
        }
        menu.Items.Add(opacity);

        ToolStripMenuItem speed = new ToolStripMenuItem("弹幕速度：" + SpeedLabelOf(_config.SpeedPercent)
            + "（Ctrl+Alt+PgUp 更快 / PgDn 更慢）");
        for (int i = 0; i < SpeedSteps.Length; i++)
        {
            int value = SpeedSteps[i];
            ToolStripMenuItem entry = new ToolStripMenuItem(SpeedLabels[i], null, delegate
            {
                _config.SpeedPercent = value;
                _renderer.ApplyConfig();
                SaveConfig();
            });
            entry.Checked = _config.SpeedPercent == value;
            speed.DropDownItems.Add(entry);
        }
        menu.Items.Add(speed);

        // 弹幕延迟补偿：各平台缓冲深度不同（B站 3.5s / 抖音 3.9s / 虎牙 2.6s / 斗鱼 2.6s），
        // 所以给几个实测值做快捷项，而不是只让用户盲调。
        ToolStripMenuItem delay = new ToolStripMenuItem("弹幕延迟补偿："
            + (_config.DanmakuDelayMs == 0 ? "关闭" : (_config.DanmakuDelayMs / 1000.0).ToString("0.0") + " 秒"));
        delay.DropDownItems.Add("提前 0.1 秒", null, delegate { StepDelay(-100); }).Enabled = _config.DanmakuDelayMs > 0;
        delay.DropDownItems.Add("推迟 0.1 秒", null, delegate { StepDelay(100); }).Enabled = _config.DanmakuDelayMs < 15000;
        delay.DropDownItems.Add(new ToolStripSeparator());
        int[] delaySteps = new int[] { 0, 2000, 2500, 2600, 3000, 3500, 4000, 5000 };
        foreach (int ms in delaySteps)
        {
            int value = ms;
            string label = value == 0 ? "关闭（保持原行为）" : (value / 1000.0).ToString("0.0") + " 秒";
            if (value == 2600) label += "  ← 虎牙/斗鱼实测缓冲";
            if (value == 3500) label += "  ← B站实测缓冲";
            if (value == 4000) label += "  ← 抖音实测缓冲";
            ToolStripMenuItem entry = new ToolStripMenuItem(label, null, delegate
            {
                _config.DanmakuDelayMs = value;
                SaveConfig();
                _renderer.ShowTransient(value == 0 ? "弹幕延迟补偿：关闭"
                    : "弹幕延迟补偿：" + (value / 1000.0).ToString("0.0") + " 秒");
            });
            entry.Checked = _config.DanmakuDelayMs == value;
            delay.DropDownItems.Add(entry);
        }
        menu.Items.Add(delay);

        ToolStripMenuItem density = new ToolStripMenuItem("弹幕密度：" + DensityLabelOf(_config.MaxOnScreen));
        for (int i = 0; i < DensitySteps.Length; i++)
        {
            int value = DensitySteps[i];
            ToolStripMenuItem entry = new ToolStripMenuItem(DensityLabels[i], null, delegate
            {
                _config.MaxOnScreen = value;
                SaveConfig();
            });
            entry.Checked = _config.MaxOnScreen == value;
            density.DropDownItems.Add(entry);
        }
        menu.Items.Add(density);
        menu.Items.Add(new ToolStripMenuItem("弹幕统计…", null, delegate {
            MessageBox.Show(this, _renderer.StatisticsText, "弹幕统计", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }));

        ToolStripMenuItem fontName = new ToolStripMenuItem("字体：" + _config.FontName);
        string[] fonts = new string[] { "微软雅黑", "黑体", "宋体" };
        for (int i = 0; i < fonts.Length; i++)
        {
            string font = fonts[i];
            ToolStripMenuItem entry = new ToolStripMenuItem(font, null, delegate
            {
                _config.FontName = font;
                _config.Normalize();
                _renderer.ApplyConfig();
                SaveConfig();
            });
            entry.Checked = _config.FontName == font;
            fontName.DropDownItems.Add(entry);
        }
        menu.Items.Add(fontName);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Check("显示粉丝勋章", _config.ShowMedal, delegate (bool on)
        { _config.ShowMedal = on; _renderer.ApplyConfig(); SaveConfig(); }));
        menu.Items.Add(Check("显示用户名", _config.ShowUserName, delegate (bool on)
        { _config.ShowUserName = on; _renderer.ApplyConfig(); SaveConfig(); }));
        menu.Items.Add(Check("显示用户等级", _config.ShowUserLevel, delegate (bool on)
        { _config.ShowUserLevel = on; _renderer.ApplyConfig(); SaveConfig(); }));
        menu.Items.Add(Check("显示舰长标记", _config.ShowGuard, delegate (bool on)
        { _config.ShowGuard = on; _renderer.ApplyConfig(); SaveConfig(); }));
        menu.Items.Add(Check("显示表情图片", _config.ShowEmoticon, delegate (bool on)
        { _config.ShowEmoticon = on; _renderer.ApplyConfig(); SaveConfig(); }));
        menu.Items.Add(Check("emoji 用彩色（精灵图）", _config.ShowColorEmoji, delegate (bool on)
        { _config.ShowColorEmoji = on; _renderer.ApplyConfig(); SaveConfig();
          _renderer.ShowTransient(on ? "emoji：彩色" : "emoji：系统字体单色"); }));
        menu.Items.Add(Check("黑色描边", _config.StrokeEnabled, delegate (bool on)
        { _config.StrokeEnabled = on; _renderer.ApplyConfig(); SaveConfig(); }));
        menu.Items.Add(Check("防挡字幕（底部留空）", _config.AntiBlockSubtitle, delegate (bool on)
        { _config.AntiBlockSubtitle = on; _renderer.ApplyConfig(); SaveConfig(); }));
        menu.Items.Add(Check("点 SC 面板可切换形态", _config.ScClickable, delegate (bool on)
        { _config.ScClickable = on; SaveConfig();
          _renderer.ShowTransient(on ? "SC 可点击：开" : "SC 可点击：关（整层点击穿透）"); }));
        menu.Items.Add(Check("始终压在所有窗口之上", _config.AlwaysOnTop, delegate (bool on)
        { _config.AlwaysOnTop = on; _wasTopmost = false; SaveConfig();
          _renderer.ShowTransient(on ? "覆盖层：始终最前" : "覆盖层：贴在播放器上方"); }));
        menu.Items.Add(Check("始终最前时，非前台自动隐藏", _config.HideWhenNotForeground, delegate (bool on)
        { _config.HideWhenNotForeground = on; SaveConfig(); }));
        menu.Items.Add(Check("字号随画面大小缩放", _config.ScaleWithWindow, delegate (bool on)
        { _config.ScaleWithWindow = on; _renderer.ApplyConfig(); SaveConfig(); _renderer.ShowTransient(
            on ? "字号随画面缩放：开" : "字号随画面缩放：关（固定像素）"); }));

        ToolStripMenuItem scCorner = new ToolStripMenuItem("SC 位置：" + CornerName(_config.ScCorner));
        string[] corners = new string[] { "tr", "br", "tl", "bl" };
        for (int i = 0; i < corners.Length; i++)
        {
            string corner = corners[i];
            ToolStripMenuItem entry = new ToolStripMenuItem(CornerName(corner), null, delegate
            {
                _config.ScCorner = corner;
                _renderer.ShowTransient("SC 位置：" + CornerName(corner));
                SaveConfig();
            });
            entry.Checked = _config.ScCorner == corner;
            scCorner.DropDownItems.Add(entry);
        }
        menu.Items.Add(scCorner);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("打开设置文件…", null, delegate
        {
            // 走 LiveHub.OpenInEditor：绝对路径记事本 / 没有就资源管理器选中，
            // **不依赖系统关联**，所以不会把用户丢进「打开方式」选择框（2026-09-27 改）。
            if (LiveHub.OpenInEditor(_configPath)) _renderer.ShowTransient("已打开设置文件");
            else _renderer.ShowTransient("打开失败，设置文件在：" + _configPath);
        }));
        menu.Items.Add(new ToolStripMenuItem("重新加载设置", null, delegate
        {
            DanmakuConfig fresh;
            if (!DanmakuConfig.TryLoad(_configPath, out fresh))
            {
                ShowShortcutFeedback("弹幕设置读取失败，保留上次设置");
                return;
            }
            ApplyReloadedConfig(fresh);
            ApplyConfigAndHotkeys();
            ShowShortcutFeedback("设置已更新");
        }));
        menu.Items.Add(new ToolStripMenuItem("退出弹幕", null, delegate { Close(); }));
    }

    private static ToolStripMenuItem Check(string text, bool value, Action<bool> apply)
    {
        ToolStripMenuItem item = new ToolStripMenuItem(text);
        item.Checked = value;
        item.CheckOnClick = true;
        item.Click += delegate { apply(item.Checked); };
        return item;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_tick != null) { _tick.Stop(); _tick.Dispose(); }
            CloseComposition();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            ReleaseCanvas();
            if (_targetProcess != null) _targetProcess.Dispose();
            if (LiveHub.OverlayMessage == new Action<string>(_renderer.ShowTransient)) LiveHub.OverlayMessage = null;
            _renderer.Dispose();
            if (_hintImage != null) { _hintImage.Dispose(); _hintImage = null; }
        }
        base.Dispose(disposing);
    }
}

// --------------------------------------------------------------------------------------------
// 子命令入口：--danmaku（带界面）与 --danmaku-probe（无界面自检）
// --------------------------------------------------------------------------------------------
internal static class DanmakuHost
{
    /// 弹幕进程自己的日志：runtime\logs\danmaku-<会话>.log（janitor 不动 logs 目录）
    public static void Log(string line)
    {
        if (!LogQuiet(line)) Diagnostics.ReportLogBroken(null);
    }

    /// 写日志，返回是否成功。**不抛、不登记** —— 供 Diagnostics 自己用（否则会递归）。
    /// 日志绝不能拖垮主流程，所以这里允许失败；但调用方要拿得到「失败了」这件事。
    internal static bool LogQuiet(string line)
    {
        return BoundedLog.TryAppend(Path.Combine(LiveHub.RuntimeDir ?? ".", "logs", LogSessionFile), line);
    }

    private static string LogSessionFile = "danmaku.log";

    public static void EnableDpiAwareness()
    {
        // 实测：不声明 DPI 感知时，GetWindowRect 拿到的是被虚拟化的坐标（200% 缩放下差约 2 倍）。
        // legacy csc 不方便嵌 manifest，直接调 API（Win10 1703+）。
        try { DpiAwareness.Enable(); }
        catch (Exception)
        {
            try { SetProcessDpiAwareness(2); } catch (Exception) { }
        }
    }

    /// 彩色 emoji 精灵图（由 scripts\gen-emoji-sheet.ps1 构建期生成）：
    /// 便携包在 exe 旁边或 data\ 下，开发机在 live-hub 根目录。
    public static string EmojiSheetPath()
    {
        string dir = Path.GetDirectoryName(Application.ExecutablePath);
        string[] candidates = new string[]
        {
            Path.Combine(dir, "emoji-sheet.png"),
            Path.Combine(dir, @"data\emoji-sheet.png"),
            Path.Combine(dir, @"lua\emoji-sheet.png")
        };
        for (int i = 0; i < candidates.Length; i++)
            if (File.Exists(candidates[i])) return candidates[i];
        return candidates[0];
    }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("shcore.dll")] private static extern int SetProcessDpiAwareness(int value);

    public static string ConfigPath()
    {
        return DanmakuConfig.DefaultPath();
    }

    public static DanmakuConfig LoadOrCreateConfig()
    {
        string path = ConfigPath();
        if (!File.Exists(path))
        {
            DanmakuConfig fresh = new DanmakuConfig();
            fresh.Save(path);
            return fresh;
        }
        return DanmakuConfig.Load(path);
    }

    /// --danmaku <平台> <房间> <会话号> <播放器pid> [overlay|demo] [存帧路径]
    /// mode=demo 时不连直播，改灌合成数据 —— 用来快速验收观感（颜色 / 顶部底部 / 表情 / SC 各档）。
    public static int Run(string platform, string room, string sessionId, int playerPid, string mode, string shotPath)
    {
        EnableDpiAwareness();
        EmojiSheet.SetPath(EmojiSheetPath());
        DanmakuConfig config = LoadOrCreateConfig();
        string configPath = ConfigPath();
        string title = "弹幕 · " + LiveHub.PlatformName(platform) + " " + room + (mode == "demo" ? "（演示）" : "");

        DanmakuOverlayForm form = new DanmakuOverlayForm(config, configPath, playerPid, title);
        form.ApplyRoomOverlayMode(mode);
        form.ShotPath = shotPath;

        if (mode == "demo")
        {
            form.Start();
            Thread demo = new Thread(delegate () { DemoLoop(form); });
            demo.IsBackground = true;
            demo.Start();
            Application.Run(form);
            return 0;
        }

        if (Regex.IsMatch(sessionId ?? "", @"\A[a-f0-9]{32}\z"))
        {
            LogSessionFile = "danmaku-" + sessionId + ".log";
            if (!string.IsNullOrEmpty(LiveHub.RuntimeDir))
                form.PlaybackStatePath = Path.Combine(LiveHub.RuntimeDir, "session-" + sessionId + ".state.txt");
        }
        IDanmakuClient client = DanmakuClientFactory.Create(platform, room);
        PlatformHealth.SetRoom(platform, room);
        client.DanmakuReceived += delegate (DanmakuItem item) { PlatformHealth.Record(platform, "danmaku", "ready"); form.PostDanmaku(item); };
        BiliDanmakuClient bili = client as BiliDanmakuClient;
        if (bili != null) form.RefreshSuperChats = bili.RefreshActiveSuperChats;
        client.SuperChatReceived += delegate (SuperChatItem item) { form.PostSuperChat(item); };
        client.SuperChatDeleted += delegate (long id) { form.PostSuperChatDelete(id); };
        ILiveEventSource eventSource = client as ILiveEventSource;
        if (eventSource != null) eventSource.LiveEventReceived += delegate (LiveEvent item) { form.PostLiveEvent(item); };
        client.StatusChanged += delegate (string text) { form.PostStatus(text); };
        client.RoomInfo += delegate (string text) { form.PostStatus(text); };
        // 平台表情字典（B站 `[大笑]` 这类）。拉好之后要让渲染器换字典并丢掉旧的文本位图缓存，
        // 所以走 PostEmoticons 到 UI 线程 —— 客户端线程不能碰渲染器状态。
        client.EmoticonsLoaded += delegate () { form.PostEmoticons(client.Emoticons); };

        PlatformHealth.Record(platform, "danmaku", "connecting");
        Thread worker = new Thread(delegate ()
        {
            try { client.Run(); PlatformHealth.Record(platform, "danmaku", "stopped"); }
            catch (Exception ex) { PlatformHealth.Record(platform, "danmaku", PlatformHealth.Classify(ex)); Diagnostics.Report("弹幕工作线程", ex); }
        });
        worker.IsBackground = true;
        worker.Name = "danmaku-client";

        form.Start();
        worker.Start();
        try { Application.Run(form); }
        finally { client.Stop(); }
        return 0;
    }

    // ------------------------------------------------------------------ 演示数据
    private static readonly string[] DemoSentences = new string[]
    {
        "哈哈哈哈哈", "这波可以", "主播看看我", "6666666", "批发极品S在哪里批发",
        "帮帮我，史瓦象先生！", "上号上号", "这段太顶了", "签到", "德云色永远的神",
        "这个弹幕有点长啊，测试一下长弹幕的滚动速度和轨道占用情况",
        "笑死我了🤣🤣🤣", "跳舞💃", "爱了爱了❤", "恭喜🎉🎉", "这也太强了吧👍", "🔥🔥🔥",
        "生僻字测试：𠮷㍿①②Ⅲ", "混合测试 abc → ★ ① 中文",
        "新增区段：🀄🎴🃏⏰⌚", "变体选择符：❤️ vs ❤ 和 ☀️ vs ☀", "扑克麻将：🀄🎴🃏🀅", "ZWJ组合：👨‍👩‍👧 👩‍💻 🧑‍🚀 ❤️‍🔥 🏳️‍🌈", "键帽：1️⃣2️⃣3️⃣#️⃣", "肤色：👍🏽👌🏻",
        "？", "啊？", "标记了一处地点", "1234567890"
    };

    private static readonly int[] DemoColors = new int[]
    {
        16777215, 16777215, 16777215, 16711680, 16776960, 65280, 65535, 16711935, 14893055, 16744192
    };

    private static void DemoLoop(DanmakuOverlayForm form)
    {
        Random random = new Random(20260922);
        int tick = 0;
        try
        {
            while (true)
            {
                tick++;
                int count = 1 + random.Next(3);
                for (int i = 0; i < count; i++)
                {
                    DanmakuItem item = new DanmakuItem();
                    item.Text = DemoSentences[random.Next(DemoSentences.Length)];
                    item.Color = DemoColors[random.Next(DemoColors.Length)];
                    item.FontSize = 25;
                    item.Mode = 1;
                    if (tick % 23 == 0) item.Mode = 5;                 // 顶部弹幕
                    if (tick % 31 == 0) item.Mode = 4;                 // 底部弹幕
                    if (tick % 17 == 0) item.Mode = 6;                 // 逆向弹幕
                    item.UserName = "观众" + random.Next(1000, 9999);
                    item.UserLevel = random.Next(0, 40);
                    item.MedalLevel = random.Next(0, 35);
                    item.MedalName = "德云色";
                    item.TimestampMs = BiliDanmakuClient.ToUnixSeconds(DateTime.UtcNow) * 1000L;
                    form.PostDanmaku(item);
                }

                // 第 2 秒：三档 SC 各来一条（颜色全部由服务端下发的那套字段驱动）
                // 配色沿用 B站 的服务端规则：background_color 是卡片上半部、background_bottom_color 是下半部，
                // message_font_color 是正文色（要和下半部有对比度）。
                if (tick == 6)
                {
                    form.PostSuperChat(DemoSuperChat(1, 30, 60, "明明就是颜值哥", "今天有没有水滴石穿环节？", "#EDF5FF", "#2A60B2", "#7497CD", "#A3F6FF", "#666666"));
                    form.PostSuperChat(DemoSuperChat(2, 100, 120, "卜一杉嗯", "帮帮我，史瓦象先生！大象：我没招啊", "#FFF6E0", "#C8871A", "#E8B44A", "#FFFDF6", "#8A5A00"));
                    form.PostSuperChat(DemoSuperChat(3, 2000, 300, "土豪本豪", "这个月的生活费就靠这一条了，主播加油！这是一条很长的醒目留言，用来测试自动换行与卡片高度。", "#FFE9E6", "#A81E1E", "#D4574F", "#FFEDEA", "#8C1A1A"));
                }
                // 第 9 秒：一条表情弹幕（用 B站 官方表情图，验证内联图片）
                if (tick == 27)
                {
                    DanmakuItem emote = new DanmakuItem();
                    emote.Text = "你知道吗";
                    emote.IsEmoticon = true;
                    emote.EmoticonUrl = "http://i0.hdslb.com/bfs/live/bf42aa51842a7a0005545de05d0b59081b8ce4ff.png";
                    emote.FontSize = 25;
                    emote.Mode = 1;
                    emote.Color = 16777215;
                    emote.LargeEmoticon = true;
                    form.PostDanmaku(emote);
                }
                // 第 12 秒：带勋章 / 舰队 / 用户名的弹幕（验证前缀拼接）
                if (tick == 36)
                {
                    DanmakuItem fancy = new DanmakuItem();
                    fancy.Text = "带勋章和舰长标记的弹幕";
                    fancy.Color = 16776960;
                    fancy.FontSize = 25;
                    fancy.Mode = 1;
                    fancy.UserName = "舰长大人";
                    fancy.UserLevel = 42;
                    fancy.MedalLevel = 30;
                    fancy.MedalName = "德云色";
                    fancy.GuardLevel = 3;
                    form.PostDanmaku(fancy);
                }
                Thread.Sleep(320);
            }
        }
        catch (Exception) { }
    }

    private static SuperChatItem DemoSuperChat(long id, int price, int seconds, string name, string message,
        string background, string bottom, string priceColor, string font, string nameColor)
    {
        SuperChatItem item = new SuperChatItem();
        item.Id = id;
        item.Price = price;
        item.DurationSec = seconds;
        item.Message = message;
        item.UserName = name;
        item.UserLevel = 17;
        item.MedalLevel = 30;
        item.MedalName = "德云色";
        item.NameColor = BiliDanmakuClient.HexColor(nameColor, item.NameColor);
        item.BackgroundColor = BiliDanmakuClient.HexColor(background, item.BackgroundColor);
        item.BackgroundBottomColor = BiliDanmakuClient.HexColor(bottom, item.BackgroundBottomColor);
        item.BackgroundPriceColor = BiliDanmakuClient.HexColor(priceColor, item.BackgroundPriceColor);
        item.MessageFontColor = BiliDanmakuClient.HexColor(font, item.MessageFontColor);
        item.ExpiresAt = DateTime.UtcNow.AddSeconds(seconds);
        // 演示用头像：B站 站内一张公开头像，验证圆角裁切与下载占位
        item.Face = "https://i2.hdslb.com/bfs/face/f68991aafc03f94d32eb550c6f2f74053a26bd8a.jpg";
        return item;
    }

    /// --danmaku-probe 平台:房间 输出文件 [秒数]
    /// 无界面：把「能不能连、能不能解压、能不能解析」证死，并落一份报告。
    public static int Probe(string spec, string outFile, int seconds)
    {
        List<string> report = new List<string>();
        int exitCode = 0;
        string platform = "bili";
        string room = spec;
        int colon = spec.IndexOf(':');
        if (colon > 0) { platform = spec.Substring(0, colon); room = spec.Substring(colon + 1); }

        report.Add("PLATFORM=" + platform);
        report.Add("ROOM=" + room);
        if (!DanmakuClientFactory.IsSupported(platform))
        {
            report.Add("UNSUPPORTED=这个平台还没接入弹幕（" + platform + "），当前支持："
                + string.Join("/", DanmakuClientFactory.SupportedPlatforms()));
            File.WriteAllLines(outFile, report.ToArray(), new UTF8Encoding(false));
            return 2;
        }

        IDanmakuClient client = DanmakuClientFactory.Create(platform, room);
        int danmakuCount = 0, scCount = 0, total = 0;
        int eventCount = 0;
        var kinds = new Dictionary<string, int>();
        string sampleDanmaku = null, sampleSuperChat = null;
        // 含「方括号代码」的弹幕（B站 `[大笑]` 这类）。用来判断**这个平台到底有没有**
        // 表情代码机制 —— 有才需要做字典，没有就别白费劲。
        // 只看形态，不判断是否真能查到图：`[1楼]` 这种普通文本也会被算进来，
        // 所以它是**上界**，不是精确数。
        int bracketCount = 0;
        string sampleBracket = null;
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds > 0 ? seconds : 20);
        object gate = new object();

        client.StatusChanged += delegate (string text)
        { lock (gate) { report.Add("STATUS=" + text); } };
        client.RoomInfo += delegate (string text)
        { lock (gate) { report.Add("ROOMINFO=" + text); } };
        client.DanmakuReceived += delegate (DanmakuItem item)
        {
            lock (gate)
            {
                danmakuCount++; total++;
                if (sampleDanmaku == null) sampleDanmaku = DescribeDanmaku(item);
                if (item.Text != null && HasBracketCode(item.Text))
                {
                    bracketCount++;
                    if (sampleBracket == null) sampleBracket = item.Text;
                }
            }
        };
        client.SuperChatReceived += delegate (SuperChatItem item)
        {
            lock (gate)
            {
                scCount++; total++;
                if (sampleSuperChat == null) sampleSuperChat = DescribeSuperChat(item);
            }
        };

        ILiveEventSource eventSource = client as ILiveEventSource;
        if (eventSource != null) eventSource.LiveEventReceived += delegate (LiveEvent item) {
            lock (gate) { eventCount++; total++; string name = item.Kind.ToString(); int count; kinds.TryGetValue(name, out count); kinds[name] = count + 1; }
        };
        Thread worker = new Thread(delegate () { client.Run(); });
        worker.IsBackground = true;
        worker.Start();
        while (DateTime.UtcNow < deadline) Thread.Sleep(200);
        client.Stop();
        Thread.Sleep(600);

        lock (gate)
        {
            report.Add("DANMU=" + danmakuCount);
            report.Add("SUPERCHAT=" + scCount);
            report.Add("EVENTS=" + eventCount);
            foreach (KeyValuePair<string, int> kind in kinds) report.Add("EVENT-" + kind.Key.ToUpperInvariant() + "=" + kind.Value);
            report.Add("TOTAL=" + total);
            report.Add("SAMPLE-DANMU=" + (sampleDanmaku == null ? "(无)" : sampleDanmaku));
            report.Add("BRACKET=" + bracketCount + "/" + danmakuCount
                + (sampleBracket == null ? "" : "  例：" + sampleBracket));
            report.Add("EMOTICONS=" + client.Emoticons.Count);
            report.Add("SAMPLE-SC=" + (sampleSuperChat == null ? "(无)" : sampleSuperChat));
            report.Add("AUTH-OK=" + (danmakuCount > 0 || scCount > 0 || total > 0));
        }
        if (danmakuCount == 0) exitCode = 1;
        report.Add("RESULT=" + (exitCode == 0 ? "OK" : "NO-DANMAKU"));
        try { File.WriteAllLines(outFile, report.ToArray(), new UTF8Encoding(false)); }
        catch (Exception) { return 3; }
        return exitCode;
    }

    /// 文本里有没有 `[xxx]` 形态的片段（不看能否查到图 —— 那是字典的事）。
    /// 长度上限 24 与 EmoticonDictionary.MaxCodeLength 一致：`[这是一句很长的话]` 不算代码。
    private static bool HasBracketCode(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '[') continue;
            int close = text.IndexOf(']', i + 1);
            if (close < 0) return false;
            if (close - i <= 24) return true;
        }
        return false;
    }

    private static string DescribeDanmaku(DanmakuItem item)
    {
        return "\"" + item.Text + "\" mode=" + item.Mode + " color=#" + item.Color.ToString("X6")
            + " size=" + item.FontSize + " user=" + item.UserName + " lv=" + item.UserLevel
            + " medal=" + item.MedalName + item.MedalLevel
            + (item.IsEmoticon ? " emote=" + item.EmoticonUrl : "");
    }

    private static string DescribeSuperChat(SuperChatItem item)
    {
        return "¥" + item.Price + " " + item.DurationSec + "s user=" + item.UserName
            + " face=" + (item.Face == null ? "" : "有")
            + " bg=" + ColorTranslator.ToHtml(item.BackgroundColor)
            + " bottom=" + ColorTranslator.ToHtml(item.BackgroundBottomColor)
            + " \"" + item.Message + "\"";
    }
}
