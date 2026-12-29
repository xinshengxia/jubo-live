using System;
using System.IO;
using System.Drawing;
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
$base = Join-Path $env:LOCALAPPDATA 'JuboLive/Players'
$work = $env:JUBO_MPV_STAGE
$tag = '20261210'
$asset = 'mpv-x86_64-20261210-git-afd386480c.7z'
$size = 34578079
$digest = 'f91b579ecbbf620c7dcd4de100e5a79589fb5ea224e9d2e95c78c792d5eea63a'
$expected = '96339a3869bdbaeb4dde87bd38bada73dfdd7ac36a9b8b3139a27d947e5dc1f0'
function Get-PlayerDigest($path) {
    $hash = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($path)
    try { [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
    finally { $stream.Dispose(); $hash.Dispose() }
}
# A daily release may have only logs, other architectures or x86_64-v3.
# Choose a stable plain x64 asset, retaining the pinned build on API failure.
$releases = $null
try {
    $releases = Invoke-RestMethod -Uri 'https://api.github.com/repos/shinchiro/mpv-winbuild-cmake/releases?per_page=30' -UserAgent 'JuboLive-PlayerSetup' -TimeoutSec 10 -MaximumRedirection 0
} catch { Write-Verbose 'Using the bundled Release metadata' }
foreach ($release in ($releases | Sort-Object tag_name -Descending)) {
    $candidate = [string]$release.tag_name
    if ($release.draft -or $release.prerelease -or $candidate -cnotmatch '^[0-9]{8}\z' -or
        [int]$candidate -le [int]$tag) { continue }
    $available = @($release.assets | Where-Object {
        $_.name -cmatch ('^mpv-x86_64-' + $candidate + '-git-[0-9a-f]{7,40}\.7z\z')
    })
    if (!$available.Count) { continue }
    # Missing x64 is expected. An ambiguous or unverifiable x64 is an error.
    if ($available.Count -ne 1 -or $available[0].digest -cnotmatch '^sha256:[0-9a-f]{64}\z') { exit 22 }
    $size = [long]$available[0].size
    if ($size -lt 1MB -or $size -gt 128MB) { exit 22 }
    $tag = $candidate
    $asset = $available[0].name
    $digest = $available[0].digest.Substring(7)
    $expected = $null
    break
}
$prefix = 'mpv-' + $tag + '-' + $digest.Substring(0,8)
$cache = @(Get-ChildItem -LiteralPath $base -Directory -Filter 'mpv-*')
foreach ($dir in $cache) {
    if ($dir.Name -cmatch '^mpv-([0-9]{8})-[a-f0-9]{8}(-[a-f0-9]{32})?$' -and [int]$Matches[1] -gt [int]$tag) { exit 24 }
}
function Select-Player($directory) {
    if ($directory.Name -cnotmatch ('^' + $prefix + '(-[a-f0-9]{32})?$') -or
        ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
    try {
        $file = Get-Item -LiteralPath (Join-Path $directory.FullName 'mpv.exe')
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-PlayerDigest $file.FullName) -ne $expected) { return $false }
    } catch { return $false }
    [IO.File]::WriteAllText((Join-Path $work 'ready'),$directory.Name)
    return $true
}
if ($expected) {
    if ($env:JUBO_MPV_CURRENT -and [IO.File]::Exists($env:JUBO_MPV_CURRENT)) {
        try {
            if ((Get-PlayerDigest $env:JUBO_MPV_CURRENT) -eq $expected) {
                [IO.File]::WriteAllText((Join-Path $work 'ready'),'current')
                return
            }
        } catch { Write-Verbose 'Current player is inaccessible' }
    }
    foreach ($dir in $cache) { if (Select-Player $dir) { return } }
}
$archive = Join-Path $work 'package.7z'
[IO.File]::WriteAllText((Join-Path $work 'size'),[string]$size)
$url = 'https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/' + $tag + '/' + $asset
$request = [Net.HttpWebRequest]::Create($url)
$request.Timeout = 30000
$request.ReadWriteTimeout = 30000
$request.UserAgent = 'JuboLive-PlayerSetup'
try { $response = $request.GetResponse() } catch { exit 21 }
try {
    if ($response.ContentLength -ge 0 -and $response.ContentLength -ne $size) { exit 22 }
    $inputStream = $response.GetResponseStream()
    $outputStream = [IO.File]::Open($archive,'CreateNew','Write','Read')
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
if ((Get-Item -LiteralPath $archive).Length -ne $size -or (Get-PlayerDigest $archive) -ne $digest) { exit 22 }
$stage = Join-Path $work 'payload'
[void][IO.Directory]::CreateDirectory($stage)
$tar = Join-Path ([Environment]::SystemDirectory) 'tar.exe'
if (![IO.File]::Exists($tar)) { exit 23 }
& $tar -xf $archive -C $stage mpv.exe
if ($LASTEXITCODE) { exit 23 }
$file = Get-Item -LiteralPath (Join-Path $stage 'mpv.exe')
if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { exit 22 }
$actual = Get-PlayerDigest $file.FullName
if ($expected -and $actual -ne $expected) { exit 22 }
$expected = $actual
foreach ($dir in $cache) { if (Select-Player $dir) { return } }
$dest = Join-Path $base $prefix
try { [IO.Directory]::Move($stage, $dest) }
catch {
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
        string current = CurrentToolPath("mpv");
        start.EnvironmentVariables["JUBO_MPV_CURRENT"] = current ?? "";
        try
        {
            using (var process = Process.Start(start))
            {
                var clock = Stopwatch.StartNew();
                int last = -1;
                long total = 0;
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
                        if (total <= 0 && (!long.TryParse(File.ReadAllText(Path.Combine(work, "size")), out total) || total <= 0)) continue;
                        using (var zip = File.Open(Path.Combine(work, "package.7z"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            percent = (int)Math.Min(100L, zip.Length * 100L / total);
                    }
                    catch (IOException) { continue; }
                    if (progress != null && percent != last) progress(percent);
                    last = percent;
                }
                cancel.ThrowIfCancellationRequested();
                if (process.ExitCode == 21) throw new IOException("无法连接 GitHub，请检查网络或手动选择播放器。");
                if (process.ExitCode == 22) throw new IOException("下载内容校验失败，未启用。请重试或手动选择播放器。");
                if (process.ExitCode == 23) throw new IOException("Windows 无法解压 7z，请更新系统或手动选择 mpv.exe。");
                if (process.ExitCode == 24) throw new IOException("已有更新的 mpv，请稍后重试检查。");
                if (process.ExitCode != 0) throw new IOException("无法准备播放器，请检查磁盘空间及写入权限，或手动选择播放器。");
            }
            string name = File.ReadAllText(Path.Combine(work, "ready"));
            if (name == "current" && File.Exists(current)) return current;
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\Ampv-[0-9]{8}-[a-f0-9]{8}(-[a-f0-9]{32})?\z"))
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
                status.Text = "正在检查 shinchiro 最新正式版…";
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

        private static Form BuildFirstPlayerChoice()
        {
            var dialog = new DpiForm {
                Name = "firstPlayerChoice", Text = JuboBrand.Title + " · 首次使用 mpv",
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
                BackColor = ModernTheme.Surface, ForeColor = ModernTheme.Text,
                ClientSize = new Size(DpiLayout.S(406), DpiLayout.S(244))
            };
            dialog.HandleCreated += delegate { ModernTheme.ApplyWindowChrome(dialog); };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                Padding = new Padding(DpiLayout.S(18)) };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 31));
            for (int i = 0; i < 3; i++) layout.RowStyles.Add(new RowStyle(SizeType.Percent, 23));
            layout.Controls.Add(new Label { Text = "播放需要 mpv。可从 GitHub 下载约 35 MB 并校验，或选择本机已有的程序或快捷方式。", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = ModernTheme.Text }, 0, 0);
            var download = new ModernButton { Name = "downloadAndPlay", Dock = DockStyle.Fill, Style = ModernButton.Kind.Primary, Text = "下载并校验 mpv 后继续", DialogResult = DialogResult.Yes };
            var select = new ModernButton { Name = "selectAndPlay", Dock = DockStyle.Fill, Text = "选择已有播放器并继续", DialogResult = DialogResult.No };
            var cancel = new ModernButton { Name = "cancelFirstPlay", Dock = DockStyle.Fill, Text = "取消", DialogResult = DialogResult.Cancel };
            layout.Controls.Add(download, 0, 1);
            layout.Controls.Add(select, 0, 2);
            layout.Controls.Add(cancel, 0, 3);
            dialog.Controls.Add(layout);
            dialog.AcceptButton = download;
            dialog.CancelButton = cancel;
            return dialog;
        }

        private async Task<bool> SelectPlayerProgram(string tool, bool firstPlay = false, bool download = false)
        {
            if (pickingPlaybackTool || form.IsDisposed || form.Disposing) return false;
            try
            {
                SetPickingPlaybackTool(true);
                if (firstPlay && tool == "mpv")
                {
                    DialogResult choice;
                    using (var prompt = BuildFirstPlayerChoice()) choice = prompt.ShowDialog(form);
                    if (choice != DialogResult.Yes && choice != DialogResult.No) return false;
                    download = choice == DialogResult.Yes;
                }
                return await PickAndSavePlayer(tool, download);
            }
            finally { SetPickingPlaybackTool(false); }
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
                status.Text = download
                    ? (string.Equals(path, current, StringComparison.OrdinalIgnoreCase) ? "已在使用推荐的 mpv，校验通过。" : "已启用 shinchiro mpv，OpenAL 检测通过。")
                    : "已记住 " + name + " 的路径：" + path;
                RefreshPlayerRow();
                return true;
            }
        }

    }
}
