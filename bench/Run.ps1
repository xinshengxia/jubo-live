# Run on Windows with PowerShell 7. Inputs and process startup are outside the timed region.
[CmdletBinding()]
param([string]$Output, [string]$Baseline)
$ErrorActionPreference = 'Stop'
function Measure-Batch($rows, $case) {
    $batch = @($rows | Where-Object scenario -CEQ $case)
    $checksum = if ($case -eq 'steady') { 1341521920 } else { 1337163776 }
    if ($batch.Count -ne 31 -or ($batch.round -join ',') -ne ((1..31) -join ',')) { throw "Invalid rounds: $case" }
    $times = @(foreach ($line in $batch) {
        $ms = [double]::Parse($line.ms, [Globalization.CultureInfo]::InvariantCulture)
        if ($line.checksum -ne "$checksum" -or ![double]::IsFinite($ms) -or $ms -le 0) { throw "Incorrect $case output" }
        $ms
    })
    $times = @($times | Sort-Object)
    [pscustomobject]@{ median = $times[15]; p95 = $times[29] }
}
$exe = Join-Path ([IO.Path]::GetTempPath()) ('jubo-bench-' + [guid]::NewGuid().ToString('N') + '.exe')
Push-Location $PSScriptRoot
try {
    & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /r:System.Web.Extensions.dll "/out:$exe" Relay.cs ..\src\App\livehub-relay-flv.cs ..\src\App\livehub-relay-timeline.cs
    if ($LASTEXITCODE) { throw 'Compilation failed' }
    $raw = @(& $exe)
    if ($LASTEXITCODE -or $raw.Count -ne 62) { throw 'Incomplete run' }
} finally {
    Pop-Location
    if (Test-Path -LiteralPath $exe) { Remove-Item -LiteralPath $exe }
}
$records = @($raw | ConvertFrom-Csv -Header round,scenario,ms,checksum)
if ($Baseline) {
    $prior = @(Import-Csv -LiteralPath $Baseline)
    if ($prior.Count -ne 62) { throw 'Invalid baseline' }
}
foreach ($case in 'steady','reconnect') {
    $stats = Measure-Batch $records $case
    $line = "$case / 65536 tags  median $([math]::Round($stats.median,3)) ms  p95 $([math]::Round($stats.p95,3)) ms"
    if ($Baseline) {
        $base = Measure-Batch $prior $case
        $delta = ($stats.median / $base.median - 1) * 100
        $line += "  median change $([math]::Round($delta,1))%"
        if ($delta -gt 10) { Write-Warning "$case median drift exceeds 10%, repeat on the same idle host." }
    }
    Write-Output $line
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value "- $line" }
}
if ($Output) { $records | Export-Csv -LiteralPath $Output -NoClobber -Encoding utf8NoBOM }
