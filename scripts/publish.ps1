param(
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\publish'),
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

$useSingleFile = (-not $PSBoundParameters.ContainsKey('SingleFile')) -or $SingleFile.IsPresent -or $BuildInstaller.IsPresent

$project = Join-Path $PSScriptRoot '..\src\Koda.App\Koda.App.csproj'
$publishRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\publish'))
$resolvedOut = [System.IO.Path]::GetFullPath($OutputDir)

New-Item -ItemType Directory -Force -Path $resolvedOut | Out-Null

if ($useSingleFile) {
    $stageDir = Join-Path $resolvedOut '_staging'
    if (Test-Path $stageDir) {
        Remove-Item -Recurse -Force $stageDir
    }
    $publishTargetDir = $stageDir
} else {
    if ($resolvedOut -eq $publishRoot) {
        throw 'Multi-file publish (-SingleFile:$false) requires a dedicated -OutputDir subdirectory rather than the publish root.'
    }
    if (Test-Path $resolvedOut) {
        Remove-Item -Recurse -Force $resolvedOut
    }
    $publishTargetDir = $resolvedOut
}

$argsList = @(
    'publish', $project,
    '-c', $Configuration,
    '-r', $Runtime,
    '--self-contained', 'true',
    '-p:DebugType=None',
    '-p:DebugSymbols=false',
    '-o', $publishTargetDir,
    '--nologo'
)

if (-not [string]::IsNullOrWhiteSpace($Version)) {
    $argsList += "-p:Version=$Version"
}

if ($useSingleFile) {
    $argsList += @(
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true'
    )
}

Write-Host "Publishing Koda ($Configuration, $Runtime, self-contained$(if ($useSingleFile) { ', single-file' })) -> $resolvedOut"
& $dotnet @argsList
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$exePath = Join-Path $resolvedOut 'Koda.exe'

if ($useSingleFile) {
    # Best-effort cleanup of any previous locked-exe backups once the old process has exited
    Get-ChildItem -Path $resolvedOut -Filter 'Koda.exe*.old' -ErrorAction SilentlyContinue | ForEach-Object {
        try { Remove-Item -Force $_.FullName -ErrorAction Stop } catch { }
    }

    $stagedExe = Join-Path $stageDir 'Koda.exe'
    if (-not (Test-Path $stagedExe)) {
        throw "Expected single-file binary not found: $stagedExe"
    }

    $movedRunningOld = $false
    if (Test-Path $exePath) {
        try {
            Remove-Item -Force $exePath -ErrorAction Stop
        } catch {
            # On Windows NTFS, a running exe cannot be overwritten directly,
            # but it CAN be renamed aside so the canonical path always holds the latest build.
            $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
            $backupPath = Join-Path $resolvedOut "Koda.exe.$stamp.old"
            Move-Item -Force $exePath $backupPath -ErrorAction Stop
            $movedRunningOld = $true
        }
    }

    Move-Item -Force $stagedExe $exePath

    # Copy any accompanying subdirectories (such as licenses/) if produced
    Get-ChildItem -Path $stageDir -Directory -ErrorAction SilentlyContinue | ForEach-Object {
        $dstSub = Join-Path $resolvedOut $_.Name
        if (Test-Path $dstSub) { Remove-Item -Recurse -Force $dstSub }
        Move-Item -Force $_.FullName $dstSub
    }

    Remove-Item -Recurse -Force $stageDir -ErrorAction SilentlyContinue

    if ($movedRunningOld) {
        Write-Host "Note: Running Koda.exe was renamed to Koda.exe.*.old; restart Koda to launch the new build."
    }
}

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
