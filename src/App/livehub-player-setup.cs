using System;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Threading;
using System.Windows.Forms;

internal static partial class LiveHub
{
    private static string FetchVerifiedMpv(CancellationToken cancel, Action<int> progress)
    {
        const string script = @"$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
function Get-PlayerDigest($path) {
    $hash = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($path)
    try { [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
    finally { $stream.Dispose(); $hash.Dispose() }
}
$base = Join-Path $env:LOCALAPPDATA 'JuboLive/Players'
$work = $env:JUBO_MPV_STAGE
$prefix = 'mpv-43692afa'
$expected = '43692AFA32CA24956ABC2EA9C38B01A24EB0181628BBD7BFF10C63D93077C655'
$members = 'bin/mpv/mpv.exe','licenses/mpv-Copyright.txt','licenses/mpv-LICENSE.GPL.txt','licenses/mpv-LICENSE.LGPL.txt','THIRD_PARTY_NOTICES.md'
function Select-Player($directory) {
    if ($directory.Name -cnotmatch '^mpv-43692afa(-[a-f0-9]{32})?$' -or
        ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
    try {
        foreach ($item in $members) {
            $file = Get-Item -LiteralPath (Join-Path $directory.FullName ([IO.Path]::GetFileName($item)))
            if ($file.PSIsContainer -or !$file.Length -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
        }
        if ((Get-PlayerDigest (Join-Path $directory.FullName 'mpv.exe')) -ne $expected) { return $false }
    } catch { return $false }
    [IO.File]::WriteAllText((Join-Path $work 'ready'),$directory.Name)
    return $true
}
foreach ($dir in Get-ChildItem -LiteralPath $base -Directory -Filter 'mpv-43692afa*') {
    if (Select-Player $dir) { return }
}
$zip = Join-Path $work 'package.zip'
$url = 'https://github.com/xinshengxia/jubo-live/releases/download/v1.2.13/jubo-live-1.2.13-win-x64-full.zip'
$size = 82985547
$request = [Net.HttpWebRequest]::Create($url)
$request.Timeout = 30000
$request.ReadWriteTimeout = 30000
$request.UserAgent = 'JuboLive-PlayerSetup'
try { $response = $request.GetResponse() } catch { exit 21 }
try {
    if ($response.ContentLength -ge 0 -and $response.ContentLength -ne $size) { exit 22 }
    $inputStream = $response.GetResponseStream()
    $outputStream = [IO.File]::Open($zip,'CreateNew','Write','Read')
    try {
        $buffer = New-Object byte[] 65536
        while ($true) {
            try { $n = $inputStream.Read($buffer,0,$buffer.Length) } catch { exit 21 }
            if (!$n) { break }
            if ($outputStream.Length + $n -gt $size) { exit 22 }
            $outputStream.Write($buffer,0,$n)
        }
    } finally { $outputStream.Dispose() }
} finally { $response.Dispose() }
if ((Get-Item -LiteralPath $zip).Length -ne $size -or
    (Get-PlayerDigest $zip) -ne '90D9A74F8404ED2EDBE959460EBA233232579AF83FA55F99FA4DBCDE378FA62C') { exit 22 }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$stage = Join-Path $work 'payload'
[void][IO.Directory]::CreateDirectory($stage)
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($name in $members) {
        $file = Join-Path $stage ([IO.Path]::GetFileName($name))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($name), $file)
    }
} finally { $archive.Dispose() }
if ((Get-PlayerDigest (Join-Path $stage 'mpv.exe')) -ne $expected) { exit 22 }
$dest = Join-Path $base $prefix
try { [IO.Directory]::Move($stage, $dest) }
catch {
    # A concurrent installer may have finished first. Never replace a user's existing directory.
    if (!(Test-Path -LiteralPath $dest)) { throw }
    if (Select-Player (Get-Item -LiteralPath $dest)) { return }
    $dest = Join-Path $base ($prefix + '-' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::Move($stage, $dest)
}
if (!(Select-Player (Get-Item -LiteralPath $dest))) { exit 22 }";
        string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(shell, "-NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)));
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        cancel.ThrowIfCancellationRequested();
        var root = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"), "JuboLive", "Players");
        var work = Path.Combine(root, ".setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        start.EnvironmentVariables["JUBO_MPV_STAGE"] = work;
        try
        {
            using (var process = Process.Start(start))
            {
                var clock = Stopwatch.StartNew();
                int last = -1;
                while (!process.WaitForExit(150))
                {
                    if (cancel.IsCancellationRequested || clock.ElapsedMilliseconds > 600000)
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { if (!process.HasExited) throw; }
                        process.WaitForExit();
                        cancel.ThrowIfCancellationRequested();
                        throw new TimeoutException("下载超时，请重试或选择已有播放器。");
                    }
                    // Directory entries can report zero until the writer closes.
                    int percent;
                    try
                    {
                        using (var zip = File.Open(Path.Combine(work, "package.zip"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            percent = (int)Math.Min(100L, zip.Length * 100L / 82985547L);
                    }
                    catch (IOException) { continue; }
                    if (progress != null && percent != last) progress(percent);
                    last = percent;
                }
                cancel.ThrowIfCancellationRequested();
                if (process.ExitCode == 21) throw new IOException("无法连接 GitHub，请检查网络或手动选择播放器。");
                if (process.ExitCode == 22) throw new IOException("下载内容校验失败，未启用。请重试或手动选择播放器。");
                if (process.ExitCode != 0) throw new IOException("无法准备播放器，请检查磁盘空间及写入权限，或手动选择播放器。");
            }
            string name = File.ReadAllText(Path.Combine(work, "ready"));
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\Ampv-43692afa(-[a-f0-9]{32})?\z"))
                throw new InvalidDataException("播放器目录无效");
            return Path.Combine(root, name, "mpv.exe");
        }
        finally
        {
            try { Directory.Delete(work, true); }
            catch (IOException ex) { Diagnostics.Report("清理播放器下载暂存", ex); }
            catch (UnauthorizedAccessException ex) { Diagnostics.Report("清理播放器下载暂存", ex); }
        }
    }

    private sealed partial class LauncherUi
    {
        /// <summary>0 字节 / 非 PE（占位或损坏）都算无效 —— 否则点开只会得到一句 Windows 原始错误。</summary>
        private static bool PlayerFileLooksValid(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                if (new FileInfo(path).Length < 1024) return false;
                using (FileStream stream = File.OpenRead(path))
                {
                    int b0 = stream.ReadByte(), b1 = stream.ReadByte();
                    return b0 == 'M' && b1 == 'Z';
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>选播放器程序：写进 exe 旁边的 live-hub.json（选一次就记住）并立刻生效。</summary>
        private CancellationTokenSource mpvDownload;
        private void CancelMpvDownload(object sender, FormClosedEventArgs e)
        {
            if (mpvDownload != null) mpvDownload.Cancel();
        }

        private async Task<string> DownloadForSetup()
        {
            using (var request = new CancellationTokenSource())
            {
                mpvDownload = request;
                form.FormClosed += CancelMpvDownload;
                SyncWorkbenchActions();
                status.Text = "正在准备 mpv，下载约 83 MB…";
                IProgress<int> progress = new Progress<int>(delegate(int percent)
                {
                    if (!form.IsDisposed && mpvDownload == request && !request.IsCancellationRequested)
                        status.Text = percent < 100 ? "正在下载 mpv  " + percent + "%" : "已下载，正在校验…";
                });
                try
                {
                    string path = await Task.Run(() => FetchVerifiedMpv(request.Token, progress.Report));
                    request.Token.ThrowIfCancellationRequested();
                    return path;
                }
                finally
                {
                    form.FormClosed -= CancelMpvDownload;
                    mpvDownload = null;
                    if (!form.IsDisposed) SyncWorkbenchActions();
                }
            }
        }

        private static string ToolExecutableName(string tool)
        {
            return tool == "yt-dlp" ? "yt-dlp.exe" : tool == "potplayer" ? "PotPlayerMini64.exe" : "mpv.exe";
        }
        internal async void PickPlayerProgram()
        {
            string tool = Convert.ToString(playerBox.SelectedItem).ToLowerInvariant();
            await SelectPlayerProgram(tool);
        }

        private async Task<bool> SelectPlayerProgram(string tool, bool firstPlay = false, bool download = false)
        {
            if (pickingPlaybackTool) return false;
            pickingPlaybackTool = true;
            try
            {
                if (firstPlay && tool == "mpv")
                {
                    var choice = MessageBox.Show(form,
                        "下载并校验 mpv 后继续播放？约 83 MB，来自 GitHub。选“否”可选择已有程序。",
                        "首次使用 mpv", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (choice == DialogResult.Cancel) return false;
                    download = choice == DialogResult.Yes;
                }
                return await PickAndSavePlayer(tool, download);
            }
            finally { pickingPlaybackTool = false; }
        }

        private async Task<bool> PickAndSavePlayer(string tool, bool download)
        {
            using (OpenFileDialog picker = new OpenFileDialog())
            {
                string name = ToolExecutableName(tool);
                picker.Title = "选择 " + name;
                picker.Filter = "程序或快捷方式 (*.exe, *.lnk)|*.exe;*.lnk";
                picker.DereferenceLinks = false;
                picker.CheckFileExists = true;
                string current = LiveHub.CurrentToolPath(tool);
                try { if (!string.IsNullOrEmpty(current) && File.Exists(current)) picker.InitialDirectory = Path.GetDirectoryName(current); }
                catch (Exception ex) { Diagnostics.Report("播放器对话框初始目录", ex); }
                if (!download && picker.ShowDialog(form) != DialogResult.OK) return false;
                string error;
                string path;
                pickPlayer.Enabled = false;
                try
                {
                    path = download ? await DownloadForSetup() : LiveHub.SelectedToolExecutable(tool, picker.FileName);
                    if (form.IsDisposed) return false;
                    error = await Task.Run(delegate
                    {
                        ProbeSelectedTool(tool, path);
                        string failure;
                        return SaveToolPath(tool, path, out failure) ? null : failure ?? "未知原因";
                    });
                    if (form.IsDisposed) return false;
                }
                catch (OperationCanceledException) { if (!form.IsDisposed) status.Text = "已停止下载，原播放器设置未变。"; return false; }
                catch (Exception ex) { if (!form.IsDisposed) { status.ForeColor = ModernTheme.Danger; status.Text = ex.Message; } return false; }
                finally { if (!form.IsDisposed) pickPlayer.Enabled = true; }
                if (error != null)
                {
                    status.ForeColor = ModernTheme.Danger;
                    status.Text = "播放器路径没能保存：" + (error ?? "未知原因");
                    return false;
                }
                LiveHub.ApplyToolPath(tool, path);
                status.ForeColor = ModernTheme.AccentText;
                status.Text = "已记住 " + name + " 的路径：" + path;
                RefreshPlayerRow();
                return true;
            }
        }

    }
}
