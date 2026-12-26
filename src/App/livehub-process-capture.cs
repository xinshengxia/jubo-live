using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// 从主 partial 原样搬运；仍在同一 net48 编译单元。
internal static partial class LiveHub
{
    private static CancellationTokenRegistration ObservePlaybackRequest(HttpWebRequest request)
    {
        CancellationToken token = CurrentPlaybackCancellation;
        token.ThrowIfCancellationRequested();
        return token.Register(delegate { request.Abort(); });
    }

    private static string FirstUrl(string text)
    {
        if (text == null) return null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("http://") || line.StartsWith("https://")) return line;
        }
        return null;
    }

    // 现有调用方（取 yt-dlp/Streamlink 输出）语义保持不变：不限输出、只按超时结束、不检查退出码。
    private static string RunCapture(string exe, string args, int timeoutMs)
    {
        int exitCode;
        bool truncated;
        return RunCaptureBounded(exe, args, timeoutMs, 0, out exitCode, out truncated);
    }

    // 有界捕获：与 RunCapture 同一套「并发排空 stdout/stderr + 超时自杀」逻辑，额外提供
    // 输出上限（字符数，0 = 不限）与退出码。探测外部程序时用它，防止任意程序把启动器内存撑爆。
    private static string RunCaptureBounded(string exe, string args, int timeoutMs, int maxChars, out int exitCode, out bool truncated)
    {
        return CaptureProcessOutput(new ProcessStartInfo(exe, args), timeoutMs, maxChars, out exitCode, out truncated);
    }

    private static string CaptureProcessOutput(ProcessStartInfo psi, int timeoutMs, int maxChars,
        out int exitCode, out bool truncated, bool measureAfterStart = false)
    {
        exitCode = -1;
        truncated = false;
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.CreateNoWindow = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        CancellationToken token = CurrentPlaybackCancellation;
        token.ThrowIfCancellationRequested();
        using (Process p = new Process())
        {
            p.StartInfo = psi;
            var clock = Stopwatch.StartNew();
            p.Start();
            // A first launch can spend seconds inside Windows' synchronous
            // process creation. Only the audio probe budgets its wait separately.
            if (measureAfterStart) clock.Restart();
            using (OwnCaptureProcessTree(p))
            using (token.Register(delegate { StopCapture(p); }))
            {
                Task<Tuple<string, bool>> stdout = DrainCapture(p.StandardOutput, maxChars, true);
                Task<Tuple<string, bool>> stderr = DrainCapture(p.StandardError, 0, false);
                try
                {
                    while (!p.WaitForExit(Math.Max(0, Math.Min(100, timeoutMs - (int)clock.ElapsedMilliseconds))))
                    {
                        token.ThrowIfCancellationRequested();
                        if (clock.ElapsedMilliseconds >= timeoutMs) throw CaptureTimeout(psi);
                    }
                    token.ThrowIfCancellationRequested();
                    if (!Task.WaitAll(new Task[] { stdout, stderr },
                        Math.Max(0, timeoutMs - (int)clock.ElapsedMilliseconds), token)) throw CaptureTimeout(psi);
                    exitCode = p.ExitCode;
                    truncated = stdout.Result.Item2;
                    return stdout.Result.Item1;
                }
                finally { if (!p.HasExited) StopCapture(p); }
            }
        }
    }

    private static InvalidOperationException CaptureTimeout(ProcessStartInfo start)
    {
        return new InvalidOperationException("解析超时：" + Path.GetFileName(start.FileName));
    }

    private static void StopCapture(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception ex) { Diagnostics.Report("停止解析进程", ex); }
    }

    private static async Task<Tuple<string, bool>> DrainCapture(StreamReader reader, int maxChars, bool retain)
    {
        char[] buffer = new char[4096];
        var output = new StringBuilder();
        bool truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            if (!retain) continue;
            int keep = maxChars == 0 ? count : Math.Min(count, maxChars - output.Length);
            output.Append(buffer, 0, keep);
            truncated |= keep < count;
        }
        return Tuple.Create(output.ToString(), truncated);
    }

    // B站：查一下主播名（公开接口、匿名、不读 Cookie），用作「主播 - 标题」的前缀。
}
