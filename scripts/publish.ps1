param(
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\publish\win-x64'),
    [string]$Version = '',
    [switch]$SingleFile,
    [switch]$BuildInstaller
)

$ErrorActionPreference = 'Stop'

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
if (-not $dotnet) {
    $userDotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
    if (Test-Path $userDotnet) {
        $dotnet = $userDotnet
    } else {
        throw 'dotnet SDK not found in PATH or %USERPROFILE%\.dotnet\dotnet.exe'
    }
}

$project = Join-Path $PSScriptRoot '..\src\Koda.App\Koda.App.csproj'
$resolvedOut = [System.IO.Path]::GetFullPath($OutputDir)

if (Test-Path $resolvedOut) {
    Remove-Item -Recurse -Force $resolvedOut
}

$argsList = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:DebugType=None',
    '-p:DebugSymbols=false',
    '-o', $resolvedOut,
    '--nologo'
)

if (-not [string]::IsNullOrWhiteSpace($Version)) {
    $argsList += "-p:Version=$Version"
}

if ($SingleFile -or $BuildInstaller) {
    $argsList += @(
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true'
    )
}

Write-Host "Publishing Koda ($Configuration, $Runtime, self-contained$(if ($SingleFile -or $BuildInstaller) { ', single-file' })) -> $resolvedOut"
& $dotnet @argsList
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$exePath = Join-Path $resolvedOut 'Koda.exe'
Write-Host "Done: $exePath"

if ($BuildInstaller) {
    $iscc = Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
    if (-not $iscc -and (Test-Path 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe')) {
        $iscc = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
    }
    if (-not $iscc) {
        throw 'Inno Setup 6 (ISCC.exe) not found. Install Inno Setup 6 or build via GitHub Actions Release workflow.'
    }

    $appVer = $Version
    if ([string]::IsNullOrWhiteSpace($appVer)) {
        $propsPath = Join-Path $PSScriptRoot '..\Directory.Build.props'
        [xml]$props = Get-Content $propsPath
        $appVer = ($props.Project.PropertyGroup.Version | Select-Object -First 1)
    }
    $numericVer = ($appVer -split '-')[0]
    $issPath = Join-Path $PSScriptRoot '..\installer\Koda.iss'
    $installerOut = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\publish\installer'))

    & $iscc "/DAppVersion=$numericVer" "/DPublishDir=$resolvedOut" "/DOutputDir=$installerOut" $issPath
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
    Write-Host "Installer: $(Join-Path $installerOut "Koda-Setup-$numericVer-$Runtime.exe")"
}
