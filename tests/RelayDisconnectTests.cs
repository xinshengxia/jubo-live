using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal static partial class HardeningTests
{
    private static void TestRelayPlayerLifetime()
    {
        var pot = RelayPolicy("PotRelayLifetime");
        Check(CallPolicy(pot, "Observe", false, true, false, 0L) == null,
            "从未观察到本进程播放器窗口，可能发生移交，保留原重连期限");
        Check(CallPolicy(pot, "Observe", true, false, true, 500L) == null
            && CallPolicy(pot, "Observe", false, false, false, 6000L) == null,
            "PotPlayer 进程仍在运行，暂时断流不能触发提前回收");
        Check(Equals(CallPolicy(pot, "Observe", false, true, false, 7000L), false)
            && Equals(CallPolicy(pot, "Observe", false, true, false, 8999L), false),
            "确认进程退出后保留短暂的连接交接窗口");
        Check(CallPolicy(pot, "Observe", false, true, true, 9000L) == null,
            "尚有客户端或待接收请求时不提前回收");
        Check(Equals(CallPolicy(pot, "Observe", false, true, false, 10000L), false)
            && Equals(CallPolicy(pot, "Observe", false, true, false, 12000L), true),
            "最后连接离开满两秒后才允许回收");
        Check((int)Call("RelayReadyPort", "READY 65535") == 65535, "接受中转回报的有效端口上限");
        foreach (string invalid in new[] { "READY 0", "READY 65536", "READY1234", "READY +12", "READY 4 2", "ERROR" })
            Check((int)Call("RelayReadyPort", invalid) == 0, "中转异常就绪消息不启动播放器");
        string id = Guid.NewGuid().ToString("N"), other = Guid.NewGuid().ToString("N");
        var type = LookupType("RelayChannel");
        var start = new ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location, "--relay-test-player")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        using (var relay = Process.GetCurrentProcess())
        using (var player = Process.Start(start))
        using (var channel = (IDisposable)Activator.CreateInstance(type, ReviewInstance, null, new object[] { id }, null))
        using (var separate = (IDisposable)Activator.CreateInstance(type, ReviewInstance, null, new object[] { other }, null))
        {
            object target = Call("Parse", "huya:7777", "bili");
            LookupSet(target, "SessionId", id);
            LookupSet(target, "Relayed", true);
            LookupSet(target, "PendingRelay", player);
            LookupCall(type, "RegisterMpv", target, player);
            Check(LookupCall(channel, "RegisteredPlayerExited") == null, "中转进程不匹配时保持未登记状态");
            LookupSet(target, "PendingRelay", relay);
            using (var potChannel = (IDisposable)Activator.CreateInstance(type, ReviewInstance, null,
                new object[] { Guid.NewGuid().ToString("N") }, null))
            {
                // A separate registration is exercised below using a known id.
                Check(LookupCall(potChannel, "ShouldStop", false, 0L) == null, "独立中转未绑定进程");
            }
            string potId = Guid.NewGuid().ToString("N");
            using (var potChannel = (IDisposable)Activator.CreateInstance(type, ReviewInstance, null,
                new object[] { potId }, null))
            {
                LookupSet(target, "SessionId", potId);
                LookupCall(type, "RegisterPotPlayer", target, player);
                Check(Equals(LookupCall(potChannel, "RegisteredPlayerExited"), false)
                    && LookupGet(potChannel, "pot") != null
                    && LookupCall(potChannel, "ShouldStop", false, 500L) == null,
                    "仅收到 PotPlayer 进程登记，找不到专属窗口时不提前回收");
                LookupSet(target, "SessionId", id);
            }
            LookupCall(type, "RegisterMpv", target, player);
            LookupCall(type, "RegisterMpv", target, relay);
            Check(Equals(LookupCall(channel, "RegisteredPlayerExited"), false), "本次进程句柄已绑定");
            Check(LookupCall(separate, "RegisteredPlayerExited") == null, "其他会话及独立中转继续使用原空闲策略");
            LookupSet(target, "SessionId", other);
            LookupCall(type, "RegisterMpv", target, relay);
            var view = (System.IO.MemoryMappedFiles.MemoryMappedViewAccessor)LookupGet(separate, "view");
            int offset = (int)type.GetField("PlayerCreated", Flags).GetRawConstantValue();
            view.Write(offset, relay.StartTime.ToFileTimeUtc() - 1);
            Check(Equals(LookupCall(separate, "RegisteredPlayerExited"), true) && LookupGet(separate, "player") == null && !relay.HasExited,
                "PID 复用时只结束旧中转，不操作新进程");

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var ownership = LookupNew("RelayOutputOwnership");
            Exception failure = null;
            var server = new Thread(delegate()
            {
                try { Call("ServeRelay", listener, "huya", "7777", null, ownership, channel); }
                catch (Exception ex) { failure = ex; }
            });
            server.IsBackground = true;
            server.Start();
            try
            {
                for (int i = 0; i < 2; i++)
                using (var client = new TcpClient("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port))
                {
                    client.ReceiveTimeout = 3000;
                    // A malformed probe reaches the real accept loop without any upstream lookup.
                    byte[] probe = Encoding.ASCII.GetBytes("\r\n\r\n");
                    client.GetStream().Write(probe, 0, probe.Length);
                    using (var reader = new StreamReader(client.GetStream()))
                        Check(reader.ReadLine() == "HTTP/1.1 400 Bad Request", "播放器存活时探测断开仍可再次连接");
                }
                player.StandardInput.Close();
                Check(player.WaitForExit(3000) && server.Join(2500) && failure == null,
                    "实际播放器进程退出后无须等待通用空闲期限");
                Check(Equals(LookupCall(channel, "RegisteredPlayerExited"), true) && !relay.HasExited,
                    "首次登记后不能将中转转给其他进程");
                string late = Guid.NewGuid().ToString("N");
                using (var lateChannel = (IDisposable)Activator.CreateInstance(type, ReviewInstance, null, new object[] { late }, null))
                {
                    LookupSet(target, "SessionId", late);
                    LookupCall(type, "RegisterMpv", target, player);
                    Check(Equals(LookupCall(lateChannel, "RegisteredPlayerExited"), true), "播放器启动后立即退出也会通知中转");
                }
            }
            finally
            {
                player.StandardInput.Close();
                listener.Stop();
                server.Join(3000);
                player.WaitForExit(3000);
            }
        }
    }

    private sealed class RelayCancellationFixture
    {
        public readonly ManualResetEvent Entered = new ManualResetEvent(false);
        public readonly ManualResetEvent Release = new ManualResetEvent(false);
        public bool Cancelled;

        public string Resolve(out bool offline)
        {
            offline = false;
            var token = (CancellationToken)hub.GetField("launchCancellation", Flags).GetValue(null);
            Entered.Set();
            WaitHandle.WaitAny(new[] { token.WaitHandle, Release }, 5000);
            Cancelled = token.IsCancellationRequested;
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static void TestRelayDisconnectCancelsResolution(TcpListener listener)
    {
        var fixture = new RelayCancellationFixture();
        var resolver = Delegate.CreateDelegate(hub.GetNestedType("RelayResolver", Flags),
            fixture, typeof(RelayCancellationFixture).GetMethod("Resolve"));
        using (fixture.Entered)
        using (fixture.Release)
        using (var player = new TcpClient("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port))
        using (TcpClient relay = listener.AcceptTcpClient())
        {
            Exception failure = null;
            bool restored = false;
            var worker = new Thread(delegate()
            {
                try
                {
                    Call("Pump", relay, "douyin", "7777", resolver);
                    restored = !((CancellationToken)hub.GetField("launchCancellation", Flags).GetValue(null)).CanBeCanceled;
                }
                catch (Exception ex) { failure = ex; }
            });
            worker.IsBackground = true;
            worker.Start();
            try
            {
                byte[] request = Encoding.ASCII.GetBytes("GET /live.flv HTTP/1.1\r\nHost: localhost\r\n\r\n");
                player.GetStream().Write(request, 0, request.Length);
                Check(fixture.Entered.WaitOne(3000), "中转已进入可取消的取流步骤");
                player.Close();
                Check(worker.Join(1800) && fixture.Cancelled, "播放器退出后立即取消尚未完成的取流");
                Check(failure == null && restored, "中转正常退出并还原原有线程取消状态");
            }
            finally { fixture.Release.Set(); worker.Join(3000); }
        }
    }

    private static void TestDisconnectDuringResolveFailure()
    {
        string dir = ReviewDirectory(); object oldRuntime = hub.GetField("RuntimeDir", Flags).GetValue(null);
        object oldLog = hub.GetField("RelayLogFile", Flags).GetValue(null);
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        try
        {
            hub.GetField("RuntimeDir", Flags).SetValue(null, dir);
            string log = Path.Combine(dir, "relay.log"); hub.GetField("RelayLogFile", Flags).SetValue(null, log);
            TestRelayDisconnectCancelsResolution(listener);
            using (var entered = new ManualResetEvent(false))
            using (var release = new ManualResetEvent(false))
            using (var player = new TcpClient("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port))
            using (TcpClient relay = listener.AcceptTcpClient())
            {
                var resolver = new FakeResolver { FailWithoutOffline = true, ResolveEntered = entered, ResolveRelease = release };
                Exception failure = null;
                var worker = new Thread(delegate() { try { Call("Pump", relay, "douyin", "7777", RelayResolverFor(resolver)); } catch (Exception ex) { failure = ex; } });
                worker.IsBackground = true; worker.Start();
                try
                {
                    byte[] request = Encoding.ASCII.GetBytes("GET /live.flv HTTP/1.1\r\nHost: localhost\r\n\r\n");
                    player.GetStream().Write(request, 0, request.Length);
                    Check(entered.WaitOne(3000), "播放器连接保持到上游解析开始");
                    player.Close(); Stopwatch clock = Stopwatch.StartNew();
                    while (!(relay.Client.Poll(1000, SelectMode.SelectRead) && relay.Client.Available == 0) && clock.ElapsedMilliseconds < 1000) Thread.Sleep(10);
                    Check(relay.Client.Poll(0, SelectMode.SelectRead) && relay.Client.Available == 0, "解析返回前已确认播放器 TCP 断开");
                    release.Set();
                    Check(worker.Join(1500), "解析失败且播放器断开时不进入两秒重试等待");
                    Check(failure == null && resolver.Phase == 1, "失败解析只调用一次且中转正常结束");
                    Check(File.ReadAllText(log).Contains("播放器断开"), "失败解析分支如实记录播放器断开");
                }
                finally { release.Set(); }
            }
        }
        finally
        {
            listener.Stop(); hub.GetField("RuntimeDir", Flags).SetValue(null, oldRuntime);
            hub.GetField("RelayLogFile", Flags).SetValue(null, oldLog); Directory.Delete(dir, true);
        }
    }

    private static void TestParallelReconnect()
    {
        // A dedicated thread per client keeps the fixture independent of ThreadPool limits.
        var workers = new Thread[8];
        var errors = new Exception[workers.Length];
        using (var start = new ManualResetEvent(false))
        {
            for (int i = 0; i < workers.Length; i++)
            {
                int slot = i;
                workers[i] = new Thread(delegate()
                {
                    try { start.WaitOne(); TestReconnect(); }
                    catch (Exception error) { errors[slot] = error; }
                });
                workers[i].IsBackground = true;
                workers[i].Start();
            }
            start.Set();
            foreach (Thread worker in workers) Check(worker.Join(20000), "并发重连未超时");
        }
        foreach (Exception error in errors)
            if (error != null) throw new Exception("并发重连失败", error);
    }
}
