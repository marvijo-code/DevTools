param(
    [Parameter(Mandatory)][string]$LauncherPath,
    [string]$DotnetPath = (Get-Command dotnet -ErrorAction Stop).Source
)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('DevTools launch verification ' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -Force | Out-Null
$launcher = Join-Path $root 'DevTools.Launcher.exe'
Copy-Item -LiteralPath $LauncherPath -Destination $launcher
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Start-DevTools.ps1') -Destination $root
$pwsh = (Get-Command pwsh -ErrorAction Stop).Source
$shellPath = Join-Path $root 'powershell-path.txt'
$updateProof = Join-Path $root 'updated.txt'

# Build a tiny .NET 11 probe executable that writes proof of the launched version without UI.
$probeProjectDir = Join-Path $root 'probe-src'
New-Item -ItemType Directory -Path $probeProjectDir -Force | Out-Null
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net11.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <UseAppHost>true</UseAppHost>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath (Join-Path $probeProjectDir 'LaunchProbe.csproj') -Encoding utf8
@'
using System;
using System.IO;

var proof = Path.Combine(AppContext.BaseDirectory, "launched.txt");
File.WriteAllText(proof + ".tmp", Environment.CurrentDirectory);
File.Move(proof + ".tmp", proof, overwrite: true);
'@ | Set-Content -LiteralPath (Join-Path $probeProjectDir 'Program.cs') -Encoding utf8

$probeOut = Join-Path $root 'probe-bin'
& $DotnetPath build (Join-Path $probeProjectDir 'LaunchProbe.csproj') -c Release -o $probeOut --nologo -p:UseSharedCompilation=false | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Launch probe build failed.' }
$initialHash = (Get-FileHash -LiteralPath $launcher).Hash

function Copy-ProbeTo([string]$Directory) {
    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    Copy-Item -Path (Join-Path $probeOut '*') -Destination $Directory -Recurse -Force
    Move-Item -LiteralPath (Join-Path $Directory 'LaunchProbe.exe') -Destination (Join-Path $Directory 'DevTools.exe') -Force
}

function Invoke-HeadlessLaunch([string]$Directory) {
    # The fixture executable has no windows, and --no-admin suppresses elevation.
    $child = Start-Process -FilePath $launcher -ArgumentList '--no-admin' -WindowStyle Hidden -PassThru
    try {
        if (-not $child.WaitForExit(30000) -or $child.ExitCode -ne 0) { throw "Launcher failed for $Directory" }
    }
    finally {
        $child.Dispose()
    }

    $proof = Join-Path $Directory 'launched.txt'
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (-not (Test-Path -LiteralPath $proof) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
    if (-not (Test-Path -LiteralPath $proof)) { throw "Wrong launch target for $Directory" }
    if ([IO.File]::ReadAllText($proof) -ne $Directory) { throw "Wrong working directory for $Directory" }
    if ((Get-FileHash -LiteralPath $launcher).Hash -ne $initialHash) { throw 'Launcher changed during version transition.' }
}

function Confirm-UpdateVersion([string]$Directory) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (-not (Test-Path -LiteralPath $updateProof) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
    if (-not (Test-Path -LiteralPath $updateProof) -or [IO.File]::ReadAllText($updateProof) -ne $Directory) {
        throw 'The launcher started the wrong version updater.'
    }
}

try {
    foreach ($version in @('v1.0.0', 'v1.0.1')) {
        $directory = Join-Path $root ('versions\' + $version)
        Copy-ProbeTo $directory
        @"
param([string]`$InstallRoot)
`$target = Join-Path `$InstallRoot 'updated.txt'
[IO.File]::WriteAllText(`$target + '.tmp', `$PSScriptRoot)
[IO.File]::Move(`$target + '.tmp', `$target)
"@ | Set-Content -LiteralPath (Join-Path $directory 'Update-DevTools.ps1')
        @{ version = $version; directory = $directory } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'current.json')
        $updateDue = $version -eq 'v1.0.1'
        $checkedAt = [DateTimeOffset]::UtcNow
        if ($updateDue) {
            $checkedAt = $checkedAt.AddHours(-7)
            $pwsh | Set-Content -LiteralPath $shellPath -Encoding utf8NoBOM
        }
        @{ checkedAt = $checkedAt.ToString('o') } | ConvertTo-Json |
            Set-Content -LiteralPath (Join-Path $root 'update-state.json')
        Invoke-HeadlessLaunch $directory
        if ($updateDue) { Confirm-UpdateVersion $directory }
        Write-Output "PASS: permanent .NET 11 launcher started $version"
    }

    # Simulate a missing installation pointer without making any network requests.
    $bootstrapDirectory = Join-Path $root 'versions\v1.0.1'
    [IO.File]::Delete((Join-Path $root 'current.json'))
    [IO.File]::Delete((Join-Path $bootstrapDirectory 'launched.txt'))
    [IO.File]::Delete($updateProof)
    @"
param([string]`$InstallRoot, [switch]`$Force)
if (-not `$Force) { exit 1 }
@{version='v1.0.1'; directory=(Join-Path `$InstallRoot 'versions\v1.0.1')} | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path `$InstallRoot 'current.json')
[IO.File]::WriteAllText((Join-Path `$InstallRoot 'bootstrapped.txt'), 'ready')
"@ | Set-Content -LiteralPath (Join-Path $root 'Update-DevTools.ps1')
    Invoke-HeadlessLaunch $bootstrapDirectory
    Confirm-UpdateVersion $bootstrapDirectory
    if (-not (Test-Path -LiteralPath (Join-Path $root 'bootstrapped.txt'))) { throw 'The installation fallback did not run.' }
    Write-Output 'PASS: PowerShell fallback restored the installation pointer'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
