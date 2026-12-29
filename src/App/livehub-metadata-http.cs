using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

internal sealed class PlatformResponseException : IOException
{
    internal readonly int StatusCode;
    internal readonly int RetryAfterMs;

    internal PlatformResponseException(int statusCode, int retryAfterMs)
        : base("平台 HTTP " + statusCode.ToString(CultureInfo.InvariantCulture))
    {
        StatusCode = statusCode;
        RetryAfterMs = retryAfterMs;
    }
}

internal sealed class MetadataRequestBudget : IDisposable
{
    internal const int JsonBytes = 1024 * 1024;
    internal const int PageBytes = 4 * 1024 * 1024;
    internal const int TotalTimeoutMs = 12000;
    private static readonly object RateGate = new object();
    private static readonly Dictionary<string, long> RetryByHost = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    private readonly CancellationToken _caller;
    private readonly CancellationTokenSource _deadline;
    private readonly List<CancellationTokenRegistration> _requests = new List<CancellationTokenRegistration>();
    internal CancellationToken Token { get { return _deadline.Token; } }

    internal MetadataRequestBudget(CancellationToken caller, int timeoutMs)
    {
        _caller = caller;
        _deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _deadline.CancelAfter(timeoutMs);
    }

    internal void Observe(HttpWebRequest request)
    {
        CheckCancellation();
        _requests.Add(_deadline.Token.Register(request.Abort));
    }

    internal IPAddress[] ResolveAddresses(string host)
    {
        CheckCancellation();
        var lookup = Dns.GetHostAddressesAsync(host);
        try { lookup.Wait(_deadline.Token); }
        catch (AggregateException) { return lookup.GetAwaiter().GetResult(); }
        return lookup.GetAwaiter().GetResult();
    }

    internal T Read<T>(Func<T> load)
    {
        try
        {
            CheckCancellation();
            T value = load();
            CheckCancellation();
            return value;
        }
        catch (Exception ex)
        {
            if (!(ex is WebException || ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException)) throw;
            CheckCancellation();
            throw;
        }
    }

    internal void CheckCancellation()
    {
        _caller.ThrowIfCancellationRequested();
        if (_deadline.IsCancellationRequested) throw new TimeoutException("平台元数据请求超过总时限");
    }

    internal static string ReadText(Stream stream, int limit) => ReadBody(stream, limit, CancellationToken.None);

    internal string ReadBudgetedText(Stream stream, int limit) => ReadBody(stream, limit, Token);

    private static string ReadBody(Stream stream, int limit, CancellationToken cancel)
    {
        using (var memory = new MemoryStream())
        {
            byte[] buffer = new byte[8192];
            while (true)
            {
                // On modern .NET, aborting the request alone does not interrupt
                // a pending read after the response headers have arrived.
                int count = Math.Min(buffer.Length, limit - (int)memory.Length + 1);
                int read = stream.ReadAsync(buffer.AsMemory(0, count), cancel).AsTask().GetAwaiter().GetResult();
                if (read == 0) break;
                if (read > limit - memory.Length) throw new InvalidDataException("平台元数据超过正文大小上限");
                memory.Write(buffer, 0, read);
            }
            memory.Position = 0;
            using (var reader = new StreamReader(memory, Encoding.UTF8)) return reader.ReadToEnd();
        }
    }

    internal static string ReadResponse(HttpWebRequest request, CancellationToken cancel, int limit,
        byte[] data = null, Action<HttpWebResponse> inspect = null)
    {
        using (var budget = new MetadataRequestBudget(cancel, TotalTimeoutMs))
            return budget.Read(delegate
            {
                return ReadForHost(request.RequestUri.Host, delegate
                {
                    budget.Observe(request);
                    if (data != null)
                    {
                        request.ContentLength = data.Length;
                        using (Stream output = request.GetRequestStream()) output.Write(data, 0, data.Length);
                    }
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (Stream stream = response.GetResponseStream())
                    {
                        if (inspect != null) inspect(response);
                        return budget.ReadBudgetedText(stream, limit);
                    }
                });
            });
    }

    internal static T ReadForHost<T>(string host, Func<T> load)
    {
        int remaining = RemainingHostLimit(host);
        if (remaining > 0) throw new PlatformResponseException(429, remaining);
        try { return load(); }
        catch (WebException ex)
        {
            using (var response = ex.Response as HttpWebResponse)
            {
                if (response == null) throw;
                int status = (int)response.StatusCode;
                int retryAfter = status == 429 ? Math.Max(1000, RetryAfterMilliseconds(response, DateTimeOffset.UtcNow)) : 0;
                if (retryAfter > 0) LimitHost(host, retryAfter);
                throw new PlatformResponseException(status, retryAfter);
            }
        }
    }

    internal static int RemainingHostLimit(string host)
    {
        lock (RateGate)
        {
            long until;
            if (!RetryByHost.TryGetValue(host, out until)) return 0;
            long remaining = until - Stopwatch.GetTimestamp();
            if (remaining > 0) return (int)Math.Min(int.MaxValue, Math.Ceiling(remaining * (1000.0 / Stopwatch.Frequency)));
            RetryByHost.Remove(host);
            return 0;
        }
    }

    private static void LimitHost(string host, int retryAfterMs)
    {
        lock (RateGate)
        {
            long now = Stopwatch.GetTimestamp();
            long until = now + (long)(retryAfterMs * (Stopwatch.Frequency / 1000.0));
            long previous;
            if (RetryByHost.TryGetValue(host, out previous)) until = Math.Max(until, previous);
            else if (RetryByHost.Count >= 64)
            {
                string earliest = null;
                long first = long.MaxValue;
                foreach (var entry in RetryByHost)
                    if (entry.Value < first) { first = entry.Value; earliest = entry.Key; }
                if (earliest != null) RetryByHost.Remove(earliest);
            }
            RetryByHost[host] = until;
        }
    }

    internal static int RetryAfterMilliseconds(HttpWebResponse response, DateTimeOffset now)
    {
        string value = response == null ? null : response.Headers["Retry-After"];
        int seconds;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
            return (int)Math.Min(int.MaxValue, seconds * 1000L);
        DateTimeOffset until;
        if (DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out until))
            return (int)Math.Max(0, Math.Min(int.MaxValue, (until - now).TotalMilliseconds));
        return 0;
    }

    public void Dispose()
    {
        foreach (CancellationTokenRegistration registration in _requests) registration.Dispose();
        _deadline.Dispose();
    }
}
