param(
    [string]$Exe = "",
    [string]$OutFile = "",
    [int]$Samples = 16,
    [int]$IntervalMs = 500
)

if (-not $Exe) { $Exe = Join-Path $PSScriptRoot "..\DevTools\bin\Release\net11.0-windows10.0.26100\DevTools.exe" }
if (-not $OutFile) { $OutFile = Join-Path $PSScriptRoot "..\tmp\startup-stacks.txt" }

# Captures managed stacks of the UI thread during startup, to prove what the freeze is
# actually doing. Must run elevated (the app runs elevated, and dotnet-stack needs the same
# or higher rights to attach).

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path (Split-Path $OutFile -Parent) | Out-Null
Set-Content -Path $OutFile -Value "startup stack capture $(Get-Date -Format o)"

Get-Process DevTools -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 700

Start-Process -FilePath $Exe -WorkingDirectory (Split-Path $Exe -Parent)
$deadline = (Get-Date).AddSeconds(15)
do {
    Start-Sleep -Milliseconds 100
    $process = Get-Process DevTools -ErrorAction SilentlyContinue | Select-Object -First 1
} while (-not $process -and (Get-Date) -lt $deadline)

if (-not $process) { throw "DevTools did not start." }

$clock = [System.Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt $Samples; $i++) {
    Add-Content -Path $OutFile -Value "`n===== SAMPLE $i at $($clock.ElapsedMilliseconds) ms (pid $($process.Id)) ====="
    & dotnet-stack report -p $process.Id 2>&1 | Add-Content -Path $OutFile
    Start-Sleep -Milliseconds $IntervalMs
}

Add-Content -Path $OutFile -Value "`n===== capture finished at $($clock.ElapsedMilliseconds) ms ====="
Write-Host "Stacks written to $OutFile"
