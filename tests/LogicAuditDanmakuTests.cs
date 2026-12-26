using System;
using System.Collections;
using System.Diagnostics;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;

internal static partial class HardeningTests
{
    private static void RegisterLogicAuditDanmakuCases()
    {
        RegisterDanmakuLiveRegressionCases();
        TestRunner.Add("弹幕-逻辑回归", "F10 隐藏期间保留有效 SC 并补查漏收", TestScResume);
        TestRunner.Add("弹幕-逻辑回归", "SC 重连与 F10 补查沿用相同的截止时间和时长倍率", TestScDeadline);
        TestRunner.Add("弹幕-逻辑回归", "重连重放与补查优先保留较新的 SC", TestScReplayOrder);
        TestRunner.Add("弹幕-逻辑回归", "斗鱼高能弹幕缺少昵称仍正常显示且时长有上限", TestDouyuScFallback);
        TestRunner.Add("弹幕-逻辑回归", "B站 SC 数组撤回与非法项隔离", TestLogicAuditScDelete);
        TestRunner.Add("弹幕-逻辑回归", "运行中调节延迟保持消息顺序", TestLogicAuditDelayChanges);
        TestRunner.Add("弹幕-逻辑回归", "隐藏覆盖层丢弃普通弹幕积压但保留 SC 与撤回", TestOverlayHiddenQueue);
        TestRunner.Add("弹幕-逻辑回归", "修改无关设置保留 F7 到 F10 临时显示状态", TestOverlayReloadShortcuts);
        TestRunner.Add("弹幕-逻辑回归", "SC 中文折行不越界，表情和省略号完整", TestScTextLayout);
    }

    private sealed class LogicAuditScSink
    {
        internal object Renderer;
        internal readonly List<long> Deleted = new List<long>();
        public void Receive(object item)
        {
            Renderer.GetType().GetMethod("AddSuperChat").Invoke(Renderer, new object[] { item });
        }
        public void Delete(long id)
        {
            Deleted.Add(id);
            Renderer.GetType().GetMethod("RemoveSuperChat").Invoke(Renderer, new object[] { id });
        }
    }

    private static void TestScResume()
    {
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            Type type = DanmakuType("BiliDanmakuClient");
            object client = Activator.CreateInstance(type, new object[] { "123", null });
            var sink = new LogicAuditScSink { Renderer = scene.Renderer };
            EventInfo received = type.GetEvent("SuperChatReceived");
            received.AddEventHandler(client, Delegate.CreateDelegate(received.EventHandlerType, sink,
                typeof(LogicAuditScSink).GetMethod("Receive")));
            scene.Sc(1);
            scene.Call("set_ShortcutScMode", "off");
            scene.Sc(2); scene.Sc(3); scene.Sc(4); scene.Draw();
            IList cards = (IList)DanmakuScene.Get(scene.Renderer, "_superChats");
            DateTime expiry = (DateTime)DanmakuScene.Get(cards[1], "ExpiresAt");
            DanmakuScene.Set(cards[2], "ExpiresAt", DateTime.UtcNow.AddSeconds(-1));
            scene.Step(0); sink.Delete(4); sink.Delete(5);
            Check(((System.Drawing.RectangleF)DanmakuScene.Get(scene.Renderer, "_scReserved")).IsEmpty, "隐藏时没有卡片占位");
            scene.Call("set_ShortcutScMode", "full");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var rows = new List<object>();
            foreach (int id in new int[] { 1, 2, 3, 4, 5, 6, 7 })
                rows.Add(new Dictionary<string, object> { { "id", id }, { "time", 40 }, { "message", "synthetic" },
                    { "start_time", now - 20 }, { "end_time", id == 7 ? now - 1 : now + 40 } });
            var body = new Dictionary<string, object> { { "code", 0 }, { "data", new Dictionary<string, object> { { "list", rows } } } };
            MethodInfo refresh = type.GetMethod("AcceptActiveSuperChats", ReviewInstance);
            refresh.Invoke(client, new object[] { body });
            refresh.Invoke(client, new object[] { body });
            scene.Draw();
            Check(cards.Count == 3 && (long)DanmakuScene.Get(cards[2], "Id") == 6
                && (DateTime)DanmakuScene.Get(cards[1], "ExpiresAt") == expiry
                && (int)DanmakuScene.Get(cards[2], "DurationSec") == 60
                && !((System.Drawing.RectangleF)DanmakuScene.Get(scene.Renderer, "_scReserved")).IsEmpty,
                "补回有效 SC，既有卡片不续期，过期、撤回、关闭的卡片不恢复");
            scene.Call("Advance", DateTime.UtcNow.AddSeconds(41), 0f);
            Check(cards.Count == 2, "补回的留言按原截止时间过期");
        }
    }

    private static void TestScDeadline()
    {
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            Type type = DanmakuType("BiliDanmakuClient");
            object client = Activator.CreateInstance(type, new object[] { "123", null });
            var sink = new LogicAuditScSink { Renderer = scene.Renderer };
            EventInfo received = type.GetEvent("SuperChatReceived");
            received.AddEventHandler(client, Delegate.CreateDelegate(received.EventHandlerType, sink,
                typeof(LogicAuditScSink).GetMethod("Receive")));
            MethodInfo emit = type.GetMethod("EmitSuperChat", ReviewInstance);
            IList cards = (IList)DanmakuScene.Get(scene.Renderer, "_superChats");
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            DateTime start = DateTimeOffset.FromUnixTimeSeconds(now - 20).UtcDateTime;
            Action<long, long, long, bool> send = delegate(long id, long from, long to, bool restored)
            {
                var row = new Dictionary<string, object> { { "id", id }, { "time", 40 }, { "message", "synthetic" },
                    { "start_time", from }, { "end_time", to } };
                emit.Invoke(client, new object[] { row, restored });
            };
            send(1, now - 20, now + 40, false);
            Check(cards.Count == 1 && (DateTime)DanmakuScene.Get(cards[0], "ExpiresAt") == start.AddSeconds(60),
                "直播推送按服务端截止秒结束，不额外带入本机毫秒");
            DanmakuScene.Set(scene.Config, "ScDurationScalePercent", 50);
            send(2, now - 20, now + 40, true);
            send(3, now - 20, now + 40, false);
            Check(cards.Count == 3 && (DateTime)DanmakuScene.Get(cards[1], "ExpiresAt") == start.AddSeconds(30)
                && (DateTime)DanmakuScene.Get(cards[2], "ExpiresAt") == start.AddSeconds(30),
                "补查与重连都从原始开始时间计算倍率，已有卡片不变");
            send(4, now - 40, now + 20, true);
            send(5, now - 60, now, false);
            send(6, now + 10, now + 70, true);
            send(7, 0, 0, true);
            Check(cards.Count == 3, "补查不会复活已过期、尚未开始或时间戳无效的留言");
            DanmakuScene.Set(scene.Config, "ScDurationScalePercent", 100);
            send(8, long.MaxValue - 60, long.MaxValue, false);
            send(9, 0, 0, false);
            Check(cards.Count == 5 && (DateTime)DanmakuScene.Get(cards[3], "ExpiresAt") <= DateTime.UtcNow.AddSeconds(60)
                && (DateTime)DanmakuScene.Get(cards[4], "ExpiresAt") <= DateTime.UtcNow.AddSeconds(40),
                "直播推送时钟超前或缺失时，最多保留一次完整时长");
            scene.Call("Advance", start.AddSeconds(30).AddTicks(-1), 0f);
            Check(cards.Count == 5, "不足一秒的有效尾段仍可显示");
            scene.Call("Advance", start.AddSeconds(30), 0f);
            Check(cards.Count == 3, "按精确截止时间清除卡片");
        }
    }

    private static void TestScReplayOrder()
    {
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            Type type = DanmakuType("BiliDanmakuClient");
            object client = Activator.CreateInstance(type, new object[] { "123", null });
            var sink = new LogicAuditScSink { Renderer = scene.Renderer };
            EventInfo received = type.GetEvent("SuperChatReceived");
            received.AddEventHandler(client, Delegate.CreateDelegate(received.EventHandlerType, sink,
                typeof(LogicAuditScSink).GetMethod("Receive")));
            MethodInfo emit = type.GetMethod("EmitSuperChat", ReviewInstance);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Func<int, int, Dictionary<string, object>> row = delegate(int id, int age)
            {
                return new Dictionary<string, object> { { "id", id }, { "message", "synthetic" },
                    { "start_time", now - age }, { "end_time", now - age + 300 } };
            };
            IList cards = (IList)DanmakuScene.Get(scene.Renderer, "_superChats");
            for (int i = 1; i <= 200; i++) emit.Invoke(client, new object[] { row(i, 10), false });
            DanmakuScene.Set(scene.Renderer, "_scScroll", 75f);
            emit.Invoke(client, new object[] { row(201, 60), false });
            Check(cards.Count == 200 && (long)DanmakuScene.Get(cards[0], "Id") == 1,
                "满栈收到旧推送时保留已有较新卡片");
            DanmakuScene.Set(cards[0], "ExpiresAt", DateTime.UtcNow.AddSeconds(-1));
            var rows = new List<object> { row(202, 50), row(203, 20) };
            var body = new Dictionary<string, object> { { "code", 0 }, { "data", new Dictionary<string, object> { { "list", rows } } } };
            type.GetMethod("AcceptActiveSuperChats", ReviewInstance).Invoke(client, new object[] { body });
            Check(cards.Count == 200 && (long)DanmakuScene.Get(cards[0], "Id") == 203
                && DanmakuScene.Number(scene.Renderer, "_scScroll") == 75f,
                "补查利用过期位置优先补回较新留言且不打断翻阅");
        }
    }

    private static void TestDouyuScFallback()
    {
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            Type type = DanmakuType("DouyuDanmakuClient");
            object client = Activator.CreateInstance(type, new object[] { "123" });
            var sink = new LogicAuditScSink { Renderer = scene.Renderer };
            EventInfo received = type.GetEvent("SuperChatReceived");
            received.AddEventHandler(client, Delegate.CreateDelegate(received.EventHandlerType, sink,
                typeof(LogicAuditScSink).GetMethod("Receive")));
            type.GetMethod("HandleCommChat", ReviewInstance).Invoke(client, new object[] {
                "btype@=voiceDanmu/txt@=synthetic/cet@=2147483647/now@=1000/" });
            IList cards = (IList)DanmakuScene.Get(scene.Renderer, "_superChats");
            Check(cards.Count == 1 && (int)DanmakuScene.Get(cards[0], "DurationSec") == 3600
                && (DateTime)DanmakuScene.Get(cards[0], "ExpiresAt") <= DateTime.UtcNow.AddHours(1),
                "缺少昵称和消息 ID 不抛异常，异常时长最多保留一小时");
        }
    }

    private static void TestLogicAuditScDelete()
    {
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            scene.Sc(101); scene.Sc(202); scene.Sc(303); scene.Sc(4294967297L);
            Type clientType = DanmakuType("BiliDanmakuClient");
            object client = Activator.CreateInstance(clientType, new object[] { "123", null });
            var sink = new LogicAuditScSink { Renderer = scene.Renderer };
            EventInfo deleted = clientType.GetEvent("SuperChatDeleted");
            deleted.AddEventHandler(client, Delegate.CreateDelegate(deleted.EventHandlerType, sink,
                typeof(LogicAuditScSink).GetMethod("Delete")));
            MethodInfo dispatch = clientType.GetMethod("Dispatch", ReviewInstance);
            dispatch.Invoke(client, new object[] {
                "{\"cmd\":\"SUPER_CHAT_MESSAGE_DELETE\",\"data\":{\"ids\":[101,\"202\",4294967297,null,\"bad\",0,-1,true,1.5,\"9223372036854775808\",101]}}" });
            Check(sink.Deleted.Count == 3 && sink.Deleted[0] == 101 && sink.Deleted[1] == 202 && sink.Deleted[2] == 4294967297L,
                "SC 撤回遍历 64 位与字符串 ID，跳过非法与重复项");
            Check((int)scene.RendererType.GetProperty("SuperChatActiveCount").GetValue(scene.Renderer, null) == 1,
                "SC 数组撤回删除对应卡片并保留其它卡片");
            foreach (string message in new[] {
                "{\"cmd\":\"SUPER_CHAT_MESSAGE_DELETE\",\"data\":{}}",
                "{\"cmd\":\"SUPER_CHAT_MESSAGE_DELETE\",\"data\":{\"ids\":303}}",
                "{\"cmd\":\"SUPER_CHAT_MESSAGE_DELETE\"}" })
                dispatch.Invoke(client, new object[] { message });
            Check(sink.Deleted.Count == 3, "SC 撤回缺失或非数组字段不误删");
            dispatch.Invoke(client, new object[] {
                "{\"cmd\":\"SUPER_CHAT_MESSAGE_DELETE\",\"data\":{\"ids\":[303]}}" });
            Check((int)scene.RendererType.GetProperty("SuperChatActiveCount").GetValue(scene.Renderer, null) == 0,
                "非法撤回之后下一条正常撤回仍可生效");
        }
    }

    // Exercise the real inbox and renderer without constructing or showing a native window.
    private static object LogicAuditOverlay(DanmakuScene scene)
    {
        Type overlay = DanmakuType("DanmakuOverlayForm");
        object form = FormatterServices.GetUninitializedObject(overlay);
        DanmakuScene.Set(form, "_config", scene.Config);
        DanmakuScene.Set(form, "_renderer", scene.Renderer);
        DanmakuScene.Set(form, "_gate", new object());
        DanmakuScene.Set(form, "_recentDanmakuAges", new long[256]);
        DanmakuScene.Set(form, "ArrivalClock", new Func<long>(Stopwatch.GetTimestamp));
        foreach (string field in new[] { "_inbox", "_pendingDanmaku" })
            DanmakuScene.Set(form, field, Activator.CreateInstance(overlay.GetField(field, ReviewInstance).FieldType));
        return form;
    }

    private static void LogicAuditPost(object form, string text)
    {
        object item = Activator.CreateInstance(DanmakuType("DanmakuItem"));
        DanmakuScene.Set(item, "Text", text); DanmakuScene.Set(item, "Mode", 1);
        form.GetType().GetMethod("PostDanmaku").Invoke(form, new[] { item });
        form.GetType().GetMethod("DrainInbox", ReviewInstance).Invoke(form, null);
    }

    private static void LogicAuditClock(object form, long tick)
    { DanmakuScene.Set(form, "ArrivalClock", new Func<long>(delegate { return tick; })); }

    private static long LogicAuditMs(int ms)
    { return (long)(Stopwatch.Frequency * (ms / 1000.0)); }

    private static void LogicAuditRelease(object form, long now)
    {
        MethodInfo release = form.GetType().GetMethod("ReleasePendingDanmaku", ReviewInstance);
        // A first-time font render can use the entire frame budget. Advance multiple UI
        // ticks at the same synthetic time to test scheduling independently of the host CPU.
        for (int frame = 0; frame < 4; frame++) release.Invoke(form, new object[] { now });
    }

    private static string LogicAuditFlyingText(DanmakuScene scene, int index)
    { return (string)DanmakuScene.Get(DanmakuScene.Get(scene.Flying[index], "Source"), "Text"); }

    private static void TestOverlayHiddenQueue()
    {
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            object form = LogicAuditOverlay(scene);
            Type type = form.GetType();
            MethodInfo toggle = type.GetMethod("ToggleOverlay", ReviewInstance);
            DanmakuScene.Set(scene.Config, "DanmakuDelayMs", 2000);
            LogicAuditClock(form, 1000);
            LogicAuditPost(form, "waiting");
            scene.Sc(101);
            type.GetMethod("PostSuperChatDelete").Invoke(form, new object[] { 101L });
            toggle.Invoke(form, null);
            object sc = Activator.CreateInstance(DanmakuType("SuperChatItem"));
            DanmakuScene.Set(sc, "Id", 202L);
            DanmakuScene.Set(sc, "DurationSec", 60);
            type.GetMethod("PostSuperChat").Invoke(form, new[] { sc });
            LogicAuditPost(form, "hidden");
            type.GetMethod("DrainInbox", ReviewInstance).Invoke(form, null);
            toggle.Invoke(form, null);
            LogicAuditClock(form, 1000 + LogicAuditMs(100));
            LogicAuditPost(form, "fresh");
            LogicAuditRelease(form, 1000 + LogicAuditMs(2500));
            Check(scene.Flying.Count == 1 && LogicAuditFlyingText(scene, 0) == "fresh",
                "恢复时不补发隐藏前排队和隐藏期间的普通弹幕");
            IList cards = (IList)DanmakuScene.Get(scene.Renderer, "_superChats");
            Check(cards.Count == 1 && (long)DanmakuScene.Get(cards[0], "Id") == 202,
                "整层隐藏期间继续接收和撤回 SC");
        }
    }

    private static void TestOverlayReloadShortcuts()
    {
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            object form = LogicAuditOverlay(scene);
            MethodInfo reload = form.GetType().GetMethod("ApplyReloadedConfig", ReviewInstance);
            MethodInfo chat = form.GetType().GetMethod("ToggleSessionDanmaku", ReviewInstance);
            MethodInfo sc = form.GetType().GetMethod("ToggleSuperChat", ReviewInstance);
            DanmakuScene.Set(scene.Config, "ScMode", "compact");
            scene.Call("set_ShortcutFontScale", 108);
            scene.Sc(101);
            chat.Invoke(form, null);
            sc.Invoke(form, null);
            object fresh = scene.Config.GetType().GetMethod("Clone").Invoke(scene.Config, null);
            DanmakuScene.Set(fresh, "OpacityPercent", 60);
            reload.Invoke(form, new[] { fresh });
            Check(!(bool)scene.Call("get_DanmakuVisible") && (string)scene.Call("get_EffectiveScMode") == "off"
                && (int)scene.Call("get_EffectiveFontScale") == 108, "只改透明度不会重置字号或重新打开已隐藏内容");
            sc.Invoke(form, null);
            Check((string)scene.Call("get_EffectiveScMode") == "compact"
                && (int)scene.Call("get_SuperChatActiveCount") == 1 && !(bool)scene.Call("get_DanmakuVisible"),
                "F10 单独恢复原有折叠形式，F9 仍保持关闭");
            sc.Invoke(form, null);
            DanmakuScene.Set(fresh, "ScMode", "badge");
            DanmakuScene.Set(fresh, "FontScalePercent", 150);
            reload.Invoke(form, new[] { fresh });
            Check((string)scene.Call("get_EffectiveScMode") == "badge" && (int)scene.Call("get_EffectiveFontScale") == 150,
                "显式更改 SC 形式和字号仍然生效");
            chat.Invoke(form, null);
            DanmakuScene.Set(scene.Config, "DanmakuDelayMs", 2000);
            LogicAuditClock(form, 1000);
            LogicAuditPost(form, "waiting");
            DanmakuScene.Set(fresh, "Enabled", false);
            reload.Invoke(form, new[] { fresh });
            DanmakuScene.Set(fresh, "Enabled", true);
            reload.Invoke(form, new[] { fresh });
            LogicAuditRelease(form, 1000 + LogicAuditMs(2500));
            Check((bool)scene.Call("get_DanmakuVisible") && scene.Flying.Count == 0,
                "设置关闭再开启普通弹幕时不补发旧消息");
        }
    }

    private static void TestScTextLayout()
    {
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            const float size = 18f;
            const string four = "合成留言";
            Func<string, float> width = text => (float)scene.Call("MeasureWidth", text, size);
            float limit = width(four) + 1f;
            string[] lines = (string[])scene.Call("WrapLinesRich", four + four, limit, size);
            Check(lines.Length == 2 && lines[0] == four && lines[1] == four, "超出宽度的汉字移到下一行");
            string exact = new string('播', 32);
            float exactWidth = width("播播播播");
            lines = (string[])scene.Call("WrapLinesRich", exact, exactWidth, size);
            Check(lines.Length == 8 && string.Concat(lines) == exact, "恰好八行时不丢字也不加省略号");
            lines = (string[])scene.Call("WrapLinesRich", exact + "多", exactWidth, size);
            Check(lines.Length == 8 && lines[7].EndsWith("…") && width(lines[7]) <= exactWidth,
                "真正超过八行才添加省略号，并为省略号留出宽度");
            MethodInfo shorten = scene.RendererType.GetMethod("Shorten", ReviewStatic);
            foreach (string emoji in new[] { "😀", "👍🏽", "👩‍💻", "🇨🇳", "e\u0301" })
            {
                string shortened = (string)shorten.Invoke(null, new object[] { "甲" + emoji + "乙丙", emoji.Length + 1 });
                Check(shortened == "甲…", "角标裁切避免拆分组合字符 " + emoji);
            }
            scene.Sc(10);
            object card = ((IList)DanmakuScene.Get(scene.Renderer, "_superChats"))[0];
            DanmakuScene.Set(card, "Message", exact);
            scene.Draw();
            object cached = DanmakuScene.Get(card, "CachedLines");
            scene.Draw();
            Check(cached != null && object.ReferenceEquals(cached, DanmakuScene.Get(card, "CachedLines")),
                "连续绘制复用相同折行结果");
            DanmakuScene.Set(scene.Config, "ScScalePercent", 150);
            scene.Configure();
            scene.Draw();
            Check(!object.ReferenceEquals(cached, DanmakuScene.Get(card, "CachedLines")), "更改缩放重新计算行宽");
        }
    }

    private static void TestLogicAuditDelayChanges()
    {
        const long start = 1000;
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            object form = LogicAuditOverlay(scene);
            DanmakuScene.Set(scene.Config, "DanmakuDelayMs", 5000);
            LogicAuditClock(form, start); LogicAuditPost(form, "first");
            DanmakuScene.Set(scene.Config, "DanmakuDelayMs", 2000);
            LogicAuditClock(form, start + LogicAuditMs(100)); LogicAuditPost(form, "second");
            LogicAuditRelease(form, start + LogicAuditMs(2500));
            Check(scene.Flying.Count == 2 && ((ICollection)DanmakuScene.Get(form, "_pendingDanmaku")).Count == 0,
                "延迟从 5 秒降低到 2 秒，原积压与新消息按新延迟准时释放");
            Check(LogicAuditFlyingText(scene, 0) == "first" && LogicAuditFlyingText(scene, 1) == "second",
                "降低延迟保持原始消息顺序");
        }
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            object form = LogicAuditOverlay(scene);
            DanmakuScene.Set(scene.Config, "DanmakuDelayMs", 5000);
            LogicAuditClock(form, start); LogicAuditPost(form, "old");
            DanmakuScene.Set(scene.Config, "DanmakuDelayMs", 0);
            LogicAuditClock(form, start + LogicAuditMs(100)); LogicAuditPost(form, "new");
            LogicAuditRelease(form, start + LogicAuditMs(200));
            Check(scene.Flying.Count == 2 && LogicAuditFlyingText(scene, 0) == "old"
                && LogicAuditFlyingText(scene, 1) == "new", "关闭延迟先释放积压，再显示新消息，不丢失或倒序");
            LogicAuditPost(form, "immediate");
            Check(scene.Flying.Count == 3 && LogicAuditFlyingText(scene, 2) == "immediate",
                "延迟关闭且无积压时仍立即显示");
        }
        using (DanmakuScene scene = new DanmakuScene(1280, 720))
        {
            object form = LogicAuditOverlay(scene);
            DanmakuScene.Set(scene.Config, "DanmakuDelayMs", 2000);
            LogicAuditClock(form, start); LogicAuditPost(form, "reload");
            object fresh = Activator.CreateInstance(DanmakuType("DanmakuConfig"));
            DanmakuScene.Set(fresh, "DanmakuDelayMs", 5000);
            form.GetType().GetMethod("CopyInto", ReviewStatic).Invoke(null, new[] { scene.Config, fresh });
            LogicAuditRelease(form, start + LogicAuditMs(3000));
            Check(scene.Flying.Count == 0, "配置热重载增加延迟后，积压消息使用新延迟");
            LogicAuditRelease(form, start + LogicAuditMs(5500));
            Check(scene.Flying.Count == 1 && LogicAuditFlyingText(scene, 0) == "reload",
                "增加延迟后到点继续释放，保留积压消息");
        }
    }
}
