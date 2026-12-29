# Resolve stable installations without changing global PATH or fetching code.
function Get-JuboSdk {
    $roots = @(
        if ($env:DOTNET_ROOT) { $env:DOTNET_ROOT }
        foreach ($cmd in Get-Command dotnet.exe -CommandType Application -All -ErrorAction SilentlyContinue) { Split-Path $cmd.Source }
        Join-Path $env:ProgramFiles 'dotnet'
        Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Microsoft/dotnet'
        Join-Path $env:USERPROFILE '.dotnet'
    )
    $available = foreach ($dir in ($roots | Select-Object -Unique)) {
        $hostPath = Join-Path $dir 'dotnet.exe'
        if (!(Test-Path -LiteralPath $hostPath -PathType Leaf)) { continue }
        foreach ($row in & $hostPath --list-sdks) {
            if ($row -match '^(\d+\.\d+\.\d+)\s+\[') {
                [pscustomobject]@{ HostPath = $hostPath; Version = [version]$Matches[1] }
            }
        }
    }
    $sdk = $available | Sort-Object Version -Descending | Select-Object -First 1
    if (!$sdk -or $sdk.Version.Major -lt 10) {
        throw '请安装当前稳定版 .NET SDK（Windows x64），不使用预览版或系统旧编译器。'
    }
    $env:DOTNET_ROOT = Split-Path $sdk.HostPath
    $env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
    $env:PATH = $env:DOTNET_ROOT + ';' + ((@($env:PATH.Split(';') | Where-Object { $_ -ne $env:DOTNET_ROOT })) -join ';')
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    $env:DOTNET_NOLOGO='1'
    $env:DOTNET_CLI_UI_LANGUAGE='en-US'
    Push-Location (Split-Path $PSScriptRoot)
    try {
        $active=(& $sdk.HostPath --version)
        if ($LASTEXITCODE -or $active -cne $sdk.Version.ToString()) { throw 'Stable SDK selection failed. Check global.json.' }
    } finally { Pop-Location }
    return $sdk
}

function Invoke-JuboBuild {
    param([string]$Project,[string]$Destination,[string[]]$Properties=@(),[switch]$Publish)
    $sdk=Get-JuboSdk
    $command=if($Publish){'publish'}else{'build'}
    $projectPath=(Resolve-Path -LiteralPath $Project).Path
    $target=[IO.Path]::GetFullPath($Destination)
    Push-Location (Split-Path $projectPath)
    try {
        & $sdk.HostPath $command $projectPath -c Release --nologo --verbosity quiet --output $target @Properties
        if($LASTEXITCODE -ne 0){throw "SDK $command failed ($LASTEXITCODE)."}
    } finally { Pop-Location }
}

function New-JuboFixture {
    param([Parameter(Mandatory)][string]$Output,[Parameter(Mandatory)][string]$Program,[switch]$Health,[switch]$Console)
    $name=[IO.Path]::GetFileNameWithoutExtension($Output)
    $root=Split-Path $PSScriptRoot
    $folder=Split-Path ([IO.Path]::GetFullPath($Output))
    $properties=@("-p:AssemblyName=$name","-p:FixtureSource=$([IO.Path]::GetFullPath($Program))","-p:Health=$([bool]$Health)","-p:ConsoleHost=$([bool]$Console)")
    # Separate each helper's intermediate outputs to prevent stale version
    # resources when the same executable name is compiled multiple times.
    $intermediate = Join-Path ([IO.Path]::GetTempPath()) ('jubo-host-'+[guid]::NewGuid().ToString('N'))
    $properties += @("-p:BaseIntermediateOutputPath=$intermediate/obj/", "-p:BaseOutputPath=$intermediate/bin/")
    Invoke-JuboBuild -Project "$root/tools/Fixture.csproj" -Destination $folder -Properties $properties -Publish
    if(!(Test-Path -LiteralPath $Output -PathType Leaf)){throw 'SDK fixture not found.'}
}
