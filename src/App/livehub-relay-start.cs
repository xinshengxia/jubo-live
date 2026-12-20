// Startup response handoff. The launcher has already resolved and checked
// the URL. Only an authenticated media request can take the reserved stream.
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

internal static partial class LiveHub
{
    internal sealed class RelayStart : IDisposable
    {
        private readonly object gate = new object();
        private RelayInput waiting;
        private long expires;
        private bool closed;
        private int claims;

        internal void Start(string url, string platform)
        {
            lock (gate)
            {
                waiting = new RelayInput(url, platform);
                expires = PlaybackMs() + 4000;
            }
        }

        internal void Expire()
        {
            lock (gate)
            {
                if (waiting != null && PlaybackMs() >= expires)
                {
                    waiting.Dispose();
                    waiting = null;
                }
            }
        }

        internal RelayInput Take(bool pot)
        {
            Expire();
            lock (gate)
            {
                claims++;
                RelayInput source = waiting;
                waiting = null;
                if (source != null && pot && claims == 1) source.BeginProbe();
                return source;
            }
        }

        internal bool ReturnProbe(RelayInput source)
        {
            lock (gate)
            {
                if (claims != 1 || closed || waiting != null || !source.RewindProbe()) return false;
                waiting = source;
                expires = PlaybackMs() + 4000;
                RelayLog("复用播放器探测连接");
                return true;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                closed = true;
                if (waiting != null) waiting.Dispose();
                waiting = null;
            }
        }
    }

    internal sealed class RelayInput : IDisposable
    {
        internal readonly string Url;
        internal readonly RelayMediaDeadline Deadline;
        private readonly Task<HttpWebResponse> opening;
        private volatile TcpClient client;
        private volatile bool disposed;
        private Stream stream;
        private MemoryStream prefix;
        private volatile bool probing;
        private long until;

        internal RelayInput(string url, string platform)
        {
            Url = url;
            Deadline = new RelayMediaDeadline(delegate
            {
                var attached = client;
                return disposed || (attached != null && (!probing || PlaybackMs() > until) && ClientGone(attached));
            });
            opening = Task.Run(delegate { return OpenRelayUpstreamWithDeadline(url, platform, Deadline); });
        }

        internal Stream Open(TcpClient player)
        {
            client = player;
            if (stream == null) stream = opening.GetAwaiter().GetResult().GetResponseStream();
            return stream;
        }

        internal bool Probing { get { return prefix != null; } }

        internal void BeginProbe()
        {
            prefix = new MemoryStream();
            until = PlaybackMs() + 2000;
            probing = true;
        }

        // Save complete, original tags before timeline remapping. The network
        // reader is positioned immediately after this prefix on a failed write.
        internal void Remember(byte[] data)
        {
            if (prefix == null) return;
            if (PlaybackMs() > until || prefix.Length + data.Length > 4 * 1024 * 1024)
            {
                prefix = null;
                return;
            }
            prefix.Write(data, 0, data.Length);
        }

        internal bool RewindProbe()
        {
            if (prefix == null || prefix.Length < 13 || PlaybackMs() > until || Deadline.MediaStalled) return false;
            client = null;
            probing = false;
            stream = new PrefixedStream(prefix.GetBuffer(), 0, (int)prefix.Length, stream);
            prefix = null;
            return true;
        }

        public void Dispose()
        {
            disposed = true;
            Deadline.Dispose();
            opening.ContinueWith(delegate(Task<HttpWebResponse> task)
            {
                if (task.IsFaulted) { task.Exception.Handle(delegate { return true; }); }
                else if (!task.IsCanceled) task.Result.Close();
            }, TaskContinuationOptions.ExecuteSynchronously);
        }
    }
}
