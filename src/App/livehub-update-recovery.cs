using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class LiveHub
{
    private sealed class UpdateHealthRequest
    {
        internal string Journal, Nonce;
        internal int WorkerId;
        internal long WorkerStart;
    }

    private static UpdateHealthRequest updateHealth;

    // The updater uses the same path-scoped gate. Keep this path independent of UI initialization.
    internal static string UpdateMutexName(string root, string role)
    {
        string path = Path.GetFullPath(root).TrimEnd('\\').ToUpperInvariant();
        using (var sha = SHA256.Create())
        {
            string hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(path))).Replace("-", "");
            return "Local\\JuboLive.CSharp." + role + "." + hash.Substring(0, 32);
        }
    }

    private static bool IsBackgroundUpdateCaller(string argument)
    {
        switch (argument)
        {
            case "--relay":
            case "--watch":
            case "--danmaku":
            case "--danmaku-probe":
            case "--bili-native-url":
            case "--bili-native-candidates":
            case "--bili-backup-candidate":
            case "--version":
            case "--check-update":
            case "--update":
            case "--update-mpv":
            case "--self-test":
            case "--ui-probe":
            case "--settings-probe":
            case "--lookup-douyin-probe":
            case "--credential-storage":
            case "--play":
            case "--streaminfo":
            case "--plan":
            case "--qr":
            case "--login":
            case "--douyin-verify":
                return true;
            default:
                return false;
        }
    }

    private static bool AdmitLaunch(string[] args)
    {
        string exe = Application.ExecutablePath;
        string root = Path.GetDirectoryName(exe);
        string exeName = Path.GetFileName(exe);
        bool developer = string.Equals(exeName, "看直播-mpv.exe", StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(Path.Combine(root, "portable.marker"));
        string backup = Path.Combine(root, developer ? @"artifacts\updater" : ".jubo-updates");
        string pending = Path.Combine(backup, "pending.txt");
        string healthId = Environment.GetEnvironmentVariable("JUBO_UPDATE_HEALTH_ID");
        string nonce = Environment.GetEnvironmentVariable("JUBO_UPDATE_HEALTH_NONCE");
        Environment.SetEnvironmentVariable("JUBO_UPDATE_HEALTH_ID", null);
        Environment.SetEnvironmentVariable("JUBO_UPDATE_HEALTH_NONCE", null);
        try
        {
            using (var gate = new Mutex(false, UpdateMutexName(root, "Gate")))
            {
                bool entered;
                try { entered = gate.WaitOne(0); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered)
                {
                    if (!Array.Exists(args, IsBackgroundUpdateCaller) &&
                        AdmitUpdateCandidate(backup, pending, healthId, nonce))
                        return true;
                    Console.Error.WriteLine("程序正在更新，请稍后再打开。");
                    Environment.ExitCode = 2;
                    return false;
                }
                try
                {
                    if (!File.Exists(pending)) return true;
                    if (Array.Exists(args, IsBackgroundUpdateCaller))
                    {
                        Console.Error.WriteLine("更新尚未完成，请先从正常入口打开程序以恢复。");
                        Environment.ExitCode = 2;
                        return false;
                    }
                    string id = File.ReadAllText(pending).Trim();
                    Guid transaction;
                    if (!Guid.TryParseExact(id, "N", out transaction))
                        throw new InvalidDataException("更新事务编号无效。");
                    string journal = Path.Combine(backup, transaction.ToString("N"));
                    string engine = Path.Combine(journal, "engine");
                    if (!Directory.Exists(engine)) engine = Path.Combine(root, @"assets\updater");
                    string script = Path.Combine(engine, "Recover-Update.ps1");
                    foreach (string part in new[] { backup, journal, engine, script })
                        if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("更新恢复文件位于链接上。");
                    using (var owner = Process.GetCurrentProcess())
                    {
                        string command = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script + "\"";
                        string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                        var start = new ProcessStartInfo(powershell, command)
                        {
                            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root
                        };
                        start.EnvironmentVariables["JUBO_RECOVER_ROOT"] = root;
                        start.EnvironmentVariables["JUBO_RECOVER_EXE"] = exeName;
                        start.EnvironmentVariables["JUBO_RECOVER_OWNER"] = owner.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        start.EnvironmentVariables["JUBO_RECOVER_OWNER_START"] = owner.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        start.EnvironmentVariables["JUBO_RECOVER_ID"] = transaction.ToString("N");
                        start.EnvironmentVariables["JUBO_UPDATE_ARGS"] = new JavaScriptSerializer().Serialize(args);
                        using (Process recovery = Process.Start(start))
                            if (recovery == null) throw new IOException("无法启动恢复程序。");
                    }
                    return false;
                }
                finally { gate.ReleaseMutex(); }
            }
        }
        catch (Exception ex)
        {
            string message = "无法恢复未完成的更新。请保留程序目录和回退副本。" + Environment.NewLine + ex.Message;
            if (args.Length == 0) MessageBox.Show(message, JuboBrand.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            else Console.Error.WriteLine(message);
            Environment.ExitCode = 1;
            return false;
        }
    }

    private static bool AdmitUpdateCandidate(string backup, string pending, string id, string nonce)
    {
        Guid transaction, challenge;
        if (!Guid.TryParseExact(id, "N", out transaction) || id != transaction.ToString("N") ||
            !Guid.TryParseExact(nonce, "N", out challenge) || nonce != challenge.ToString("N"))
            return false;
        string journal = Path.Combine(backup, id);
        string request = Path.Combine(journal, "health.request");
        try
        {
            foreach (string part in new[] { backup, pending, journal, request })
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
            if (new FileInfo(pending).Length > 64 || new FileInfo(request).Length > 256 ||
                File.ReadAllText(pending).Trim() != id || File.Exists(Path.Combine(journal, "committed")))
                return false;

            string[] fields = File.ReadAllText(request).Split('\n');
            int workerId;
            long workerStart;
            if (fields.Length != 4 || fields[0] != nonce || fields[1] != typeof(LiveHub).Assembly.GetName().Version.ToString(3) ||
                !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out workerId) ||
                !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out workerStart))
                return false;
            var health = new UpdateHealthRequest { Journal = journal, Nonce = nonce, WorkerId = workerId, WorkerStart = workerStart };
            if (!IsUpdateWorkerRunning(health)) return false;
            updateHealth = health;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static bool IsUpdateWorkerRunning(UpdateHealthRequest request)
    {
        try
        {
            using (Process worker = Process.GetProcessById(request.WorkerId))
                return !worker.HasExited && worker.StartTime.ToUniversalTime().Ticks == request.WorkerStart;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static void AcknowledgeUpdateHealth(Form window)
    {
        UpdateHealthRequest request = updateHealth;
        if (request == null) return;
        updateHealth = null;
        string reply = Path.Combine(request.Journal, "health.ok");
        string temp = reply + "." + Guid.NewGuid().ToString("N") + ".tmp";
        if (window != null) ObserveUpdateCommit(window, request);
        try
        {
            string version = typeof(LiveHub).Assembly.GetName().Version.ToString(3);
            using (Process self = Process.GetCurrentProcess())
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                string message = request.Nonce + "\n" + version + "\n" + self.Id.ToString(CultureInfo.InvariantCulture);
                byte[] bytes = Encoding.UTF8.GetBytes(message);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            File.Move(temp, reply);
        }
        catch (IOException ex) { Diagnostics.Report("确认新版启动", ex); }
        catch (UnauthorizedAccessException ex) { Diagnostics.Report("确认新版启动权限", ex); }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException ex) { Diagnostics.Report("清理新版启动记录", ex); }
            catch (UnauthorizedAccessException ex) { Diagnostics.Report("清理新版启动记录权限", ex); }
        }
    }

    private static void ObserveUpdateCommit(Form window, UpdateHealthRequest request)
    {
        string commit = Path.Combine(request.Journal, "committed");
        bool enabled = window.Enabled;
        window.Enabled = false;
        var timer = new System.Windows.Forms.Timer { Interval = 200 };
        timer.Tick += delegate
        {
            bool confirmed = File.Exists(commit);
            if (!confirmed && IsUpdateWorkerRunning(request)) return;
            timer.Stop();
            timer.Dispose();
            if (confirmed)
            {
                window.Enabled = enabled;
                // Use the installed version's policy even on the first upgrade
                // from an older updater. Cleanup waits for the worker to commit.
                try
                {
                    string script = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath),
                        "assets", "updater", "Retain-Versions.ps1");
                    string args = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File " + "\"" + script + "\""
                        + " -Version " + typeof(LiveHub).Assembly.GetName().Version.ToString(3)
                        + " -Transaction " + Path.GetFileName(request.Journal);
                    var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
                        @"WindowsPowerShell\v1.0\powershell.exe"), args) { UseShellExecute = false, CreateNoWindow = true };
                    using (Process cleanup = Process.Start(start)) { }
                }
                catch (Exception error) { Diagnostics.Report("清理旧版", error); }
            }
            else window.Close();
        };
        window.Disposed += delegate { timer.Dispose(); };
        timer.Start();
    }
}
