param(
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\publish\win-x64'),
    [switch]$SingleFile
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

if ($SingleFile) {
    $argsList += @(
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true'
    )
}

Write-Host "Publishing Koda ($Configuration, $Runtime, self-contained) -> $resolvedOut"
& $dotnet @argsList
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host "Done: $(Join-Path $resolvedOut 'Koda.exe')"
