using System;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class LiveHub
{
    private static string FetchVerifiedMpv()
    {
        // Only the fixed script is sent to PowerShell. No user input is interpolated.
        const string script = @"$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
function Get-PlayerDigest($path) {
    $hash = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($path)
    try { [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
    finally { $stream.Dispose(); $hash.Dispose() }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$base = Join-Path $env:LOCALAPPDATA 'JuboLive/Players'
$dest = Join-Path $base 'mpv-43692afa'
$expected = '43692AFA32CA24956ABC2EA9C38B01A24EB0181628BBD7BFF10C63D93077C655'
if (Test-Path -LiteralPath $dest) {
    if ((Get-PlayerDigest (Join-Path $dest 'mpv.exe')) -ne $expected) { throw 'Unexpected mpv binary' }
    return
}
$stage = Join-Path $base ([Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stage)
$zip = Join-Path $stage 'package.zip'
try {
    $url = 'https://github.com/xinshengxia/jubo-live/releases/download/v1.2.13/jubo-live-1.2.13-win-x64-full.zip'
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip -TimeoutSec 150
    if ((Get-Item -LiteralPath $zip).Length -ne 82985547 -or
        (Get-PlayerDigest $zip) -ne '90D9A74F8404ED2EDBE959460EBA233232579AF83FA55F99FA4DBCDE378FA62C') { throw 'Archive mismatch' }
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($name in 'bin/mpv/mpv.exe','licenses/mpv-Copyright.txt','licenses/mpv-LICENSE.GPL.txt','licenses/mpv-LICENSE.LGPL.txt','THIRD_PARTY_NOTICES.md') {
            $file = Join-Path $stage ([IO.Path]::GetFileName($name))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($name), $file)
        }
    } finally { $archive.Dispose() }
    Remove-Item -LiteralPath $zip
    if ((Get-PlayerDigest (Join-Path $stage 'mpv.exe')) -ne $expected) { throw 'Player mismatch' }
    [IO.Directory]::Move($stage, $dest)
} finally {
    if ((Split-Path $stage -Parent) -eq $base -and (Test-Path -LiteralPath $stage)) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}";
        string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(shell, "-NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)));
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        using (var process = Process.Start(start))
        {
            if (!process.WaitForExit(180000))
            {
                process.Kill();
                throw new TimeoutException("下载超时，请重试或选择已有播放器。");
            }
            if (process.ExitCode != 0) throw new IOException("获取或校验失败，请检查 GitHub 连接或手动选择 mpv。");
        }
        return Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA"), "JuboLive", "Players", "mpv-43692afa", "mpv.exe");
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
                    if (download) status.Text = "正在从 GitHub 下载并校验 mpv…";
                    path = download ? await Task.Run((Func<string>)FetchVerifiedMpv) : LiveHub.SelectedToolExecutable(tool, picker.FileName);
                    if (form.IsDisposed) return false;
                    error = await Task.Run(delegate
                    {
                        ProbeSelectedTool(tool, path);
                        string failure;
                        return SaveToolPath(tool, path, out failure) ? null : failure ?? "未知原因";
                    });
                    if (form.IsDisposed) return false;
                }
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
