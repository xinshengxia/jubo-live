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
        TestRunner.Add("弹幕-逻辑回归", "F10 隐藏期间保留有效 SC 并补查漏收", TestScResume);
        TestRunner.Add("弹幕-逻辑回归", "B站 SC 数组撤回与非法项隔离", TestLogicAuditScDelete);
        TestRunner.Add("弹幕-逻辑回归", "运行中调节延迟保持消息顺序", TestLogicAuditDelayChanges);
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
