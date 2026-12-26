using System;
using System.Collections;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

internal static partial class HardeningTests
{
    private static void RegisterDanmakuLiveRegressionCases()
    {
        TestRunner.Add("弹幕-专项", "测试 SC 可重复预览，关掉或过期后能重开且不挤掉真实留言", TestScPreview);
        TestRunner.Add("弹幕-专项", "自定义区域与速度按方向切到相邻档，边界不反向", TestOverlayPresetSteps);
        TestRunner.Add("弹幕-专项", "斗鱼半开连接与残帧超时，收到有效回执才标记就绪", TestDouyuReadDeadlines);
        TestRunner.Add("弹幕-专项", "mpv 切换媒体只结束原会话的弹幕，重连和其他窗口不受影响", TestOverlayPlaybackDetached);
        TestRunner.Add("弹幕-专项", "竖屏与矮小窗高缩放下 SC 和滚动条留在画面内", TestScViewportFit);
        TestRunner.Add("弹幕-专项", "斗鱼同时间的无编号高能弹幕不互相吞掉，缺失字段回退到外层", TestDouyuScAnonymous);
        TestRunner.Add("弹幕-专项", "满载长时 SC 复用折行并可翻到首条，过期后释放占位", TestScStackReuse);
        TestRunner.Add("弹幕-专项", "快捷键保存合并并发改动，及时解除已被明确修改的临时显示设置", TestOverlayMergedSave);
        TestRunner.Add("弹幕-专项", "关闭 SC 点击后仍可在滚动条上滚轮翻页，画面外区域不抢音量", TestScWheelOnTrack);
        TestRunner.Add("弹幕-专项", "彩色表情单元有完整图像，透明符号、组合和旗帜不留空白", TestOverlayEmojiCells);
        TestRunner.Add("弹幕-专项", "混排字形与 SC 正文逐段回退，图集缺失也能显示", TestOverlayEmojiFallback);
    }

    private static IList OverlaySegments(string text, string font, bool color)
    {
        var method = DanmakuType("DanmakuTextCache").GetMethod("Split", ReviewStatic, null,
            new[] { typeof(string), typeof(string), typeof(bool) }, null);
        return (IList)method.Invoke(null, new object[] { text, font, color });
    }

    private static int OverlayInk(string text, bool color, bool saturated)
    {
        var method = DanmakuType("DanmakuTextCache").GetMethod("Render", ReviewStatic, null,
            new[] { typeof(string), typeof(Color), typeof(float), typeof(string), typeof(bool), typeof(int), typeof(bool) }, null);
        using (var image = (Bitmap)method.Invoke(null, new object[] { text, Color.White, 32f, "Microsoft YaHei UI", true, 1, color }))
        {
            int count = 0;
            for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                Color pixel = image.GetPixel(x, y);
                if (pixel.A > 80 && (!saturated || Math.Abs(pixel.R - pixel.B) > 35)) count++;
            }
            return count;
        }
    }

    private static void TestOverlayEmojiCells()
    {
        Type sheet = DanmakuType("EmojiSheet");
        string png = Path.Combine(Path.GetDirectoryName(sheet.Assembly.Location), "emoji-sheet.png");
        sheet.GetMethod("SetPath").Invoke(null, new object[] { png });
        Bitmap bitmap = (Bitmap)sheet.GetProperty("Sheet").GetValue(null, null);
        Check(bitmap != null, "随包图集已加载");
        Rectangle rect;
        Check(!TryCell(sheet, 0x2605, false, out rect) && !TryCell(sheet, 0x2606, false, out rect),
            "透明的黑星白星格应进入系统字形回退");
        foreach (int code in new int[] { 0x1F602, 0x1F44D, 0x1F525, 0x1F389, 0x1F970, 0x2764 })
        {
            bool available = TryCell(sheet, code, code == 0x2764, out rect);
            int ink = 0, edge = 0;
            for (int y = rect.Top; y < rect.Bottom; y++)
            for (int x = rect.Left; x < rect.Right; x++)
                if (bitmap.GetPixel(x, y).A > 64)
                {
                    ink++;
                    if (x == rect.Left || x == rect.Right - 1 || y == rect.Top || y == rect.Bottom - 1) edge++;
                }
            Check(available && ink > 80 && edge == 0, "彩色表情可见且未跨格 U+" + code.ToString("X"));
        }
        foreach (string cluster in new[] { "😂", "👍🏽", "👩‍💻", "🏳️‍🌈", "1️⃣" })
        {
            IList runs = OverlaySegments(cluster, "Arial", true);
            Check(runs.Count == 1 && (bool)DanmakuScene.Get(runs[0], "IsEmoji") && OverlayInk(cluster, true, true) > 20,
                "完整着色且只占一个表情单元 " + cluster);
        }
        IList flags = OverlaySegments("🇨🇳🇯🇵", "Arial", true);
        string fallback = "";
        foreach (object run in flags) fallback += (string)DanmakuScene.Get(run, "Text");
        Check(fallback == "[CN][JP]", "缺少专用国旗图时显示可读的成对地区码");
    }

    private static void TestOverlayEmojiFallback()
    {
        Type sheet = DanmakuType("EmojiSheet");
        string png = Path.Combine(Path.GetDirectoryName(sheet.Assembly.Location), "emoji-sheet.png");
        string folder = ReviewDirectory();
        try
        {
            sheet.GetMethod("SetPath").Invoke(null, new object[] { png });
            Check(OverlayInk("★", true, false) > 30 && OverlayInk("★", true, true) == 0,
                "星号仍由本机字体显示，未误取其他格子的彩色碎片");
            IList mixed = OverlaySegments("A中B", "Arial", true);
            Check(mixed.Count == 3 && (string)DanmakuScene.Get(mixed[0], "Family") == "Arial"
                && (string)DanmakuScene.Get(mixed[1], "Family") != "Arial"
                && (string)DanmakuScene.Get(mixed[2], "Family") == "Arial", "回退字体只作用于缺字片段");
            using (var scene = new DanmakuScene(1280, 720))
            {
                scene.Sc(1);
                object item = ((IList)DanmakuScene.Get(scene.Renderer, "_superChats"))[0];
                DanmakuScene.Set(item, "Message", "★👩‍💻中文");
                scene.Draw();
                Check(string.Join("", (string[])DanmakuScene.Get(item, "CachedLines")) == "★👩‍💻中文",
                    "SC 正文保留透明符号、组合表情与中文");
            }
            string testSheet = Path.Combine(folder, "synthetic.png");
            using (var image = new Bitmap(16, 8))
            {
                image.SetPixel(11, 4, Color.Red);
                image.Save(testSheet, System.Drawing.Imaging.ImageFormat.Png);
            }
            File.WriteAllText(Path.ChangeExtension(testSheet, ".txt"),
                "CELL=8\nCOLUMNS=3\nPLAINCOUNT=3\nPLAIN=2605-2607\nFLAGCOUNT=0\nSEQSTART=3\nSEQCOUNT=1\nSEQ=1F469-200D-1F4BB\n");
            sheet.GetMethod("SetPath").Invoke(null, new object[] { testSheet });
            Rectangle rect;
            Check(!TryCell(sheet, 0x2605, false, out rect) && TryCell(sheet, 0x2606, false, out rect)
                && rect.X == 8 && !TryCell(sheet, 0x2607, false, out rect), "透明、稀疏、越界三类单元互不挪用");
            Check(OverlayInk("👩‍💻", true, false) > 20, "缺少 ZWJ 组合格仍有可见内容");
            sheet.GetMethod("SetPath").Invoke(null, new object[] { Path.Combine(folder, "missing.png") });
            Check(OverlayInk("★", true, false) > 30 && OverlayInk("😂", false, false) > 20, "整图缺失或关闭彩色时仍有字形");
        }
        finally
        {
            sheet.GetMethod("SetPath").Invoke(null, new object[] { png });
            Directory.Delete(folder, true);
        }
    }

    private static void TestScWheelOnTrack()
    {
        using (var scene = new DanmakuScene(1280, 720))
        {
            DanmakuScene.Set(scene.Config, "ScClickable", false);
            DanmakuScene.Set(scene.Config, "ScMaxStack", 1);
            scene.Configure();
            for (int i = 1; i <= 6; i++) scene.Sc(i);
            scene.Draw();
            RectangleF bar = (RectangleF)DanmakuScene.Get(scene.Renderer, "_scBarTrack");
            int x = (int)(bar.X + bar.Width / 2), y = (int)(bar.Y + bar.Height / 2);
            Check((bool)scene.Call("TryScrollScAt", x, y, -120)
                && DanmakuScene.Number(scene.Renderer, "_scScroll") > 70, "光标置于滚动条时翻到较早的卡片");
            Check(!(bool)scene.Call("TryScrollScAt", 50, 500, 120)
                && DanmakuScene.Number(scene.Renderer, "_scScroll") > 70, "卡片与滚动条之外的滚轮留给播放器");
            Check((bool)scene.Call("TryScrollScAt", x, y, 120)
                && DanmakuScene.Number(scene.Renderer, "_scScroll") == 0, "向上滚轮回到顶部");
            scene.Call("set_ShortcutScMode", "off");
            Check(!(bool)scene.Call("TryScrollScAt", x, y, -120), "F10 隐藏后旧坐标不再接收滚轮");
        }
    }

    private static void TestOverlayMergedSave()
    {
        string folder = ReviewDirectory();
        try
        {
            string path = Path.Combine(folder, "danmaku.json");
            using (var scene = new DanmakuScene(1280, 720))
            {
                object form = LogicAuditOverlay(scene);
                DanmakuScene.Set(form, "_configPath", path);
                Type type = scene.Config.GetType();
                Func<object, bool> save = value => (bool)type.GetMethod("Save").Invoke(value, new object[] { path });
                Func<object> read = () => type.GetMethod("Load").Invoke(null, new object[] { path });
                Check(save(scene.Config), "保存初始隔离配置");
                object launcher = read();
                scene.Call("set_ShortcutFontScale", 108);
                scene.Call("set_ShortcutScMode", "off");
                scene.Call("set_ShortcutDanmaku", false);
                DanmakuScene.Set(launcher, "FontScalePercent", 150);
                DanmakuScene.Set(launcher, "ScMode", "badge");
                Check(save(launcher), "另一个窗口先保存字号和 SC");
                DanmakuScene.Set(scene.Config, "SpeedPercent", 130);
                Check((bool)form.GetType().GetMethod("TrySaveMergedConfig", ReviewInstance).Invoke(form, null),
                    "当前播放窗口随后保存速度");
                object disk = read();
                Check((int)DanmakuScene.Get(disk, "SpeedPercent") == 130 && (int)DanmakuScene.Get(disk, "FontScalePercent") == 150
                    && (string)DanmakuScene.Get(disk, "ScMode") == "badge", "重新打开时保留两边改动");
                Check((int)scene.Call("get_EffectiveFontScale") == 150 && (string)scene.Call("get_EffectiveScMode") == "badge"
                    && !(bool)scene.Call("get_DanmakuVisible"), "显式修改立即作用于本窗口，保留无关的 F9 临时隐藏");
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void TestScStackReuse()
    {
        using (var scene = new DanmakuScene(640, 480))
        {
            DanmakuScene.Set(scene.Config, "ScMaxStack", 2);
            scene.Configure();
            for (int i = 1; i <= 200; i++) scene.Sc(i);
            scene.Draw();
            IList cards = (IList)DanmakuScene.Get(scene.Renderer, "_superChats");
            var first = DanmakuScene.Get(cards[0], "CachedLines");
            var latest = DanmakuScene.Get(cards[199], "CachedLines");
            scene.Call("ScrollSuperChats", -100000);
            for (int frame = 0; frame < 10; frame++) scene.Draw();
            Check(first != null && latest != null && first == DanmakuScene.Get(cards[0], "CachedLines")
                && latest == DanmakuScene.Get(cards[199], "CachedLines"), "滚动时首尾卡片复用原来的折行结果");
            bool reached = false;
            foreach (object hit in (IList)DanmakuScene.Get(scene.Renderer, "_scHits"))
                if ((long)DanmakuScene.Get(hit, "DismissId") == 1) reached = true;
            Check(reached && cards.Count == 200, "满载仍能翻到最早一条并保留所有未过期留言");
            scene.Call("Advance", DateTime.UtcNow.AddHours(2), 0f);
            scene.Draw();
            Check(cards.Count == 0 && ((IList)DanmakuScene.Get(scene.Renderer, "_scHits")).Count == 0
                && ((RectangleF)DanmakuScene.Get(scene.Renderer, "_scReserved")).IsEmpty, "到期后去掉卡片、鼠标热点和遮挡区域");
        }
    }

    private static void TestDouyuScAnonymous()
    {
        using (var scene = new DanmakuScene(1280, 720))
        {
            Type type = DanmakuType("DouyuDanmakuClient");
            object client = Activator.CreateInstance(type, new object[] { "123" });
            var sink = new LogicAuditScSink { Renderer = scene.Renderer };
            EventInfo received = type.GetEvent("SuperChatReceived");
            received.AddEventHandler(client, Delegate.CreateDelegate(received.EventHandlerType, sink,
                typeof(LogicAuditScSink).GetMethod("Receive")));
            MethodInfo dispatch = type.GetMethod("Dispatch", ReviewInstance);
            const string prefix = "type@=comm_chatmsg/btype@=voiceDanmu/now@=1790161261383/cprice@=3000/nn@=观众/";
            foreach (string body in new[] { "txt@=第一条/", "txt@=第二条/vrid@=0/", "txt@=外层/chatmsg@=/",
                "vrid@=77/chatmsg@=txt@A=内层@S/txt@=忽略/", "vrid@=77/txt@=重放/" })
                dispatch.Invoke(client, new object[] { prefix + body });
            IList cards = (IList)DanmakuScene.Get(scene.Renderer, "_superChats");
            Check(cards.Count == 4 && (long)DanmakuScene.Get(cards[0], "Id") == 0
                && (long)DanmakuScene.Get(cards[1], "Id") == 0, "同时间和昵称的无编号留言各自显示，真实编号只显示一次");
            Check((string)DanmakuScene.Get(cards[2], "Message") == "外层"
                && (string)DanmakuScene.Get(cards[3], "Message") == "内层"
                && (string)DanmakuScene.Get(cards[3], "UserName") == "观众", "内层字段有效时优先使用，空缺时从外层补齐");
        }
    }

    private static void TestScViewportFit()
    {
        using (var scene = new DanmakuScene(240, 540))
        {
            scene.Call("SetDisplayDpi", 192);
            DanmakuScene.Set(scene.Config, "ScaleWithWindow", false);
            DanmakuScene.Set(scene.Config, "ScScalePercent", 200);
            DanmakuScene.Set(scene.Config, "ScMaxStack", 1);
            for (long id = 1; id <= 6; id++) scene.Sc(id);
            foreach (Size size in new[] { new Size(240, 540), new Size(640, 64), new Size(96, 48) })
            foreach (string corner in new[] { "tl", "tr", "bl", "br" })
            foreach (string mode in new[] { "full", "compact", "badge" })
            {
                scene.Resize(size.Width, size.Height);
                DanmakuScene.Set(scene.Config, "ScCorner", corner);
                DanmakuScene.Set(scene.Config, "ScMode", mode);
                scene.Configure(); scene.Draw();
                var bounds = new RectangleF(-0.01f, -0.01f, size.Width + 0.02f, size.Height + 0.02f);
                bool valid = bounds.Contains((RectangleF)DanmakuScene.Get(scene.Renderer, "_scReserved"));
                bool closeVisible = false;
                foreach (object hit in (IList)DanmakuScene.Get(scene.Renderer, "_scHits"))
                {
                    var rect = (RectangleF)DanmakuScene.Get(hit, "Rect");
                    valid &= bounds.Contains(rect);
                    if ((long)DanmakuScene.Get(hit, "DismissId") == 6) closeVisible = true;
                }
                if (mode != "badge")
                {
                    var track = (RectangleF)DanmakuScene.Get(scene.Renderer, "_scBarTrack");
                    var thumb = (RectangleF)DanmakuScene.Get(scene.Renderer, "_scBarThumb");
                    valid &= closeVisible && bounds.Contains(track) && track.Height > thumb.Height && thumb.Height > 0;
                }
                Check(valid, "可见边界和交互范围 " + size.Width + "×" + size.Height + " " + corner + " " + mode);
            }
            scene.Resize(1280, 720);
            DanmakuScene.Set(scene.Config, "ScMode", "full");
            scene.Configure(); scene.Draw();
            Check((int)DanmakuScene.Get(scene.Config, "ScScalePercent") == 200
                && Math.Abs(((RectangleF)DanmakuScene.Get(((IList)DanmakuScene.Get(scene.Renderer, "_scHits"))[0], "Rect")).Width - 1080f) < .1f,
                "恢复足够大的窗口后仍按原本 200% 和 192 DPI 显示");
        }
    }

    private static void TestOverlayPlaybackDetached()
    {
        string folder = ReviewDirectory();
        try
        {
            MethodInfo check = DanmakuType("DanmakuOverlayForm").GetMethod("PlaybackDetached", ReviewStatic);
            string state = Path.Combine(folder, "session-test.state.txt");
            Func<string, int, bool> detached = delegate(string path, int pid)
            { return (bool)check.Invoke(null, new object[] { path, pid }); };
            Check(!detached(null, 17) && !detached(state, 17), "无播放器状态时继续显示");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            File.WriteAllText(state + ".metrics0", "v3 " + now + " 17 - - - - waiting - detached 2\n");
            Check(detached(state, 17) && !detached(state, 18) && !detached(state + "-other", 17),
                "只有新鲜的切离采样时也停止原会话的弹幕");
            File.WriteAllText(state + ".metrics0", "v3 " + (now - 30) + " 17 - - - - waiting - detached 2\n");
            Check(!detached(state, 17), "过期采样不能单独停止弹幕");
            File.Delete(state + ".metrics0");
            File.WriteAllText(state + ".playback0", "v2 17 21 retrying 1 400\n");
            File.WriteAllText(state + ".playback1", "v2 17 20 detached 1 400\n");
            Check(!detached(state, 17), "重连时忽略较旧的切源标记");
            File.WriteAllText(state + ".playback1", "v2 17 22 detached 1 400");
            Check(!detached(state, 17), "写到一半的记录不能触发退出");
            File.WriteAllText(state + ".playback1", "v2 17 22 detached 1 400\n");
            Check(detached(state, 17) && !detached(state, 18) && !detached(state + "-other", 17),
                "只接受本次会话和同一播放器 PID 的切源标记");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void TestDouyuReadDeadlines()
    {
        Type type = DanmakuType("DouyuDanmakuClient");
        MethodInfo receive = type.GetMethod("ReadLoop", ReviewInstance);
        foreach (bool login in new bool[] { false, true })
        {
            object instance = Activator.CreateInstance(type, new object[] { "123" });
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using (var client = new TcpClient())
                {
                    client.Connect((IPEndPoint)listener.LocalEndpoint);
                    using (var server = listener.AcceptTcpClient())
                    {
                        DanmakuScene.Set(instance, "_stream", client.GetStream());
                        if (login)
                        {
                            byte[] body = Encoding.UTF8.GetBytes("type@=loginres/\0");
                            byte[] frame = new byte[12 + body.Length];
                            BitConverter.GetBytes(8 + body.Length).CopyTo(frame, 0);
                            BitConverter.GetBytes(8 + body.Length).CopyTo(frame, 4);
                            BitConverter.GetBytes((ushort)690).CopyTo(frame, 8);
                            body.CopyTo(frame, 12);
                            server.GetStream().Write(frame, 0, frame.Length);
                            server.GetStream().Write(frame, 0, 13);
                        }
                        Exception error = null;
                        int ready = 0;
                        Thread receiveThread = new Thread(delegate()
                        {
                            try
                            {
                                receive.Invoke(instance, new object[] { 200, 200, new Action(delegate { ready++; }) });
                            }
                            catch (TargetInvocationException ex) { error = ex.InnerException; }
                        });
                        receiveThread.IsBackground = true;
                        receiveThread.Start();
                        bool ended = receiveThread.Join(2500);
                        type.GetMethod("Stop").Invoke(instance, null);
                        Check(receiveThread.Join(2000), "关闭斗鱼接收后退出");
                        Check(ended && error is TimeoutException && ready == (login ? 1 : 0),
                            login ? "收到登录回执后半帧停滞能恢复重连" : "未回登录响应时不会永久等待或误报已连接");
                    }
                }
            }
            finally { listener.Stop(); }
        }
    }

    private static void TestOverlayPresetSteps()
    {
        Type form = DanmakuType("DanmakuOverlayForm");
        Check((string)form.GetMethod("AreaLabelOf", ReviewStatic).Invoke(null, new object[] { 40 }) == "40%"
            && (string)form.GetMethod("SpeedLabelOf", ReviewStatic).Invoke(null, new object[] { 215 }) == "215%",
            "托盘保留自定义区域和速度的实际值");
        int[] area = (int[])form.GetField("AreaSteps", ReviewStatic).GetValue(null);
        int[] speed = (int[])form.GetField("SpeedSteps", ReviewStatic).GetValue(null);
        MethodInfo step = form.GetMethod("StepIndex", ReviewStatic);
        Func<int[], int, int, int> next = delegate(int[] values, int current, int direction)
        {
            int index = (int)step.Invoke(null, new object[] { values, current, direction });
            return index < 0 ? current : values[index];
        };
        Check(next(area, 40, 1) == 50 && next(area, 40, -1) == 25 && next(area, 10, -1) == 10,
            "40% 上下各一步分别到 50% 和 25%，10% 缩小保持不变");
        Check(next(speed, 121, 1) == 130 && next(speed, 121, -1) == 100 && next(speed, 215, 1) == 215
            && next(speed, 215, -1) == 170 && next(speed, 25, -1) == 25,
            "速度不跳档，低于或高于所有预设时不反向");
        Check(next(speed, 100, 1) == 130 && next(speed, 100, -1) == 80
            && next(area, 100, 1) == 100 && next(area, 25, -1) == 25, "预设档位保留原来的步进");
    }

    private static void TestScPreview()
    {
        using (var scene = new DanmakuScene(1280, 720))
        {
            object form = LogicAuditOverlay(scene);
            MethodInfo preview = form.GetType().GetMethod("ShowTestSuperChat", ReviewInstance);
            IList cards = (IList)DanmakuScene.Get(scene.Renderer, "_superChats");
            scene.Sc(0);
            object real = cards[0];
            preview.Invoke(form, null);
            Check(cards.Count == 2, "首次显示测试卡片");
            object first = cards[1];
            preview.Invoke(form, null);
            Check(cards.Count == 2 && cards[1] != first && cards[0] == real, "再次预览刷新测试卡片，保留无 ID 的真实留言");
            DanmakuScene.Set(cards[1], "ExpiresAt", DateTime.UtcNow.AddSeconds(-1));
            scene.Step(0);
            Check(cards.Count == 1, "测试卡片到期消失");
            DanmakuScene.Set(scene.Config, "ScDurationScalePercent", 20);
            preview.Invoke(form, null);
            Check(cards.Count == 2 && (double)DanmakuScene.Get(cards[1], "DisplayDurationSec") == 120,
                "到期后可再次预览，测试时长符合提示");
            scene.Draw();
            object close = ((IList)DanmakuScene.Get(scene.Renderer, "_scHits"))[1];
            Check((bool)scene.Call("DismissScHit", close) && cards.Count == 1 && cards[0] == real,
                "关闭预览不会误关无编号的真实卡片");
            scene.Call("set_ShortcutScMode", "off");
            preview.Invoke(form, null);
            Check(cards.Count == 1, "隐藏时不插入测试卡片");
            scene.Call("set_ShortcutScMode", "full");
            preview.Invoke(form, null);
            Check(cards.Count == 2, "切回卡片后可以重开");
            for (int i = 1; i <= 199; i++) scene.Sc(i);
            preview.Invoke(form, null);
            Check(cards.Count == 200 && cards[0] == real && (long)DanmakuScene.Get(cards[199], "Id") == 199,
                "满载时优先移除预览，不淘汰真实卡片");
        }
    }
}
