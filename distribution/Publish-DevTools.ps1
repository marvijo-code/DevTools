param([Parameter(Mandatory)][ValidatePattern('^v\d+\.\d+\.\d+$')][string]$Version)
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$output = Join-Path $repositoryRoot ('artifacts\releases\' + $Version)
$app = Join-Path $output 'app'
New-Item -ItemType Directory -Path $app -Force | Out-Null
$nativeManifest = Join-Path $repositoryRoot 'native\devtools_native\Cargo.toml'
if ((Test-Path -LiteralPath $nativeManifest) -and (Get-Command cargo -ErrorAction SilentlyContinue)) {
    cargo build --release --manifest-path $nativeManifest
    if ($LASTEXITCODE -ne 0) { throw 'Native Rust engine build failed.' }
}
dotnet publish (Join-Path $repositoryRoot 'DevTools\DevTools.csproj') -c Release -f net11.0-windows10.0.26100 -r win-x64 --self-contained true -p:PublishProfile=win-x64 -p:PublishTrimmed=false -p:PublishReadyToRun=true -p:PublishReadyToRunComposite=false -p:WindowsAppSDKSelfContained=true -p:WindowsPackageType=None -p:AppxPackageSigningEnabled=false -p:UseSharedCompilation=false -m:1 -o $app
if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
if (-not (Test-Path -LiteralPath (Join-Path $app 'DevTools.exe'))) { throw 'Release executable is missing.' }
$nativeDll = Join-Path $repositoryRoot 'native\devtools_native\target\release\devtools_native.dll'
if ((Test-Path -LiteralPath $nativeDll) -and -not (Test-Path -LiteralPath (Join-Path $app 'devtools_native.dll'))) {
    Copy-Item -LiteralPath $nativeDll -Destination (Join-Path $app 'devtools_native.dll') -Force
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Start-DevTools.ps1'),(Join-Path $PSScriptRoot 'Update-DevTools.ps1'),(Join-Path $PSScriptRoot 'Install-DevTools.ps1'),(Join-Path $PSScriptRoot 'Register-DevTools.ps1') -Destination $app
$launcherStage = Join-Path $output 'launcher-publish'
New-Item -ItemType Directory -Path $launcherStage -Force | Out-Null
dotnet publish (Join-Path $repositoryRoot 'DevTools.Launcher\DevTools.Launcher.csproj') -c Release -f net11.0-windows -r win-x64 -p:PublishAot=true -p:DebugType=None ('-p:ApplicationIcon=' + (Join-Path $app 'icon.ico')) -p:UseSharedCompilation=false -m:1 -o $launcherStage
if ($LASTEXITCODE -ne 0) { throw 'Stable .NET 11 NativeAOT launcher build failed.' }
Copy-Item -LiteralPath (Join-Path $launcherStage 'DevTools.Launcher.exe') -Destination (Join-Path $app 'DevTools.Launcher.exe') -Force
Remove-Item -LiteralPath $launcherStage -Recurse -Force
$commit = git -C $repositoryRoot rev-parse HEAD
@{ version=$Version; repository='marvijo-code/DevTools'; commit=$commit } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $app 'release.json') -Encoding utf8
$zip = Join-Path $output 'DevTools-win-x64.zip'
Compress-Archive -Path (Join-Path $app '*') -DestinationPath $zip -Force
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
($hash + '  DevTools-win-x64.zip') | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Encoding ascii
Write-Output $output
