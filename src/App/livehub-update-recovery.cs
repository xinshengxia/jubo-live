using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class LiveHub
{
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
        try
        {
            using (var gate = new Mutex(false, UpdateMutexName(root, "Gate")))
            {
                bool entered;
                try { entered = gate.WaitOne(0); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered)
                {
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
            if (args.Length == 0) MessageBox.Show(message, "看直播", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else Console.Error.WriteLine(message);
            Environment.ExitCode = 1;
            return false;
        }
    }
}
