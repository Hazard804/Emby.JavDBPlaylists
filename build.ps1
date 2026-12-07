param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root "src\Emby.JavDBPlaylists\Emby.JavDBPlaylists.csproj"
$outputDir = Join-Path $root "dist\JavDBPlaylists"
$zipPath = Join-Path $root "dist\JavDBPlaylists.zip"

$localDotnet = Join-Path $root ".tools\dotnet\dotnet.exe"
if (Test-Path $localDotnet) {
    $dotnet = $localDotnet
} else {
    $dotnet = "dotnet"
}

Write-Host "Using dotnet: $dotnet"
& $dotnet --version

Write-Host "Building $project ($Configuration) ..."
& $dotnet build $project -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE"
}

$binDir = Join-Path $root "src\Emby.JavDBPlaylists\bin\$Configuration\net8.0"
$dll = Join-Path $binDir "Emby.JavDBPlaylists.dll"
if (-not (Test-Path $dll)) {
    throw "Plugin dll not found: $dll"
}

if (Test-Path $outputDir) {
    Remove-Item -LiteralPath $outputDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null

Copy-Item -LiteralPath $dll -Destination $outputDir -Force

if (Test-Path $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
Compress-Archive -Path (Join-Path $outputDir "*") -DestinationPath $zipPath -Force

Write-Host ""
Write-Host "Output: $outputDir"
Write-Host "Zip   : $zipPath"
Write-Host ""
Write-Host "Deploy: copy the folder (or the dll) into Emby's plugins directory, then restart Emby:"
Write-Host "  Windows : %AppData%\Emby-Server\programdata\plugins\JavDBPlaylists\"
Write-Host "  Linux   : /var/lib/emby/plugins/JavDBPlaylists/"
Write-Host "  Docker  : /config/plugins/JavDBPlaylists/"
