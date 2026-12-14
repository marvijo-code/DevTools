param(
    [string]$OutFile = "",
    [int]$Seconds = 6
)

if (-not $OutFile) { $OutFile = Join-Path $PSScriptRoot "..\tmp\cpu.nettrace" }

# Collects a CPU sampling trace from the running DevTools so the busy threads are named by
# managed frame instead of guessed. Run elevated (the app runs elevated).

$ErrorActionPreference = "Stop"
$log = Join-Path $PSScriptRoot "..\tmp\collect-cpu-trace.log"
New-Item -ItemType Directory -Force -Path (Split-Path $OutFile -Parent) | Out-Null
"start $(Get-Date -Format o)" | Set-Content $log
try {
    $tool = Join-Path $env:USERPROFILE ".dotnet\tools\dotnet-trace.exe"
    "tool=$tool exists=$(Test-Path $tool)" | Add-Content $log
    $process = Get-Process DevTools -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $process) { throw "DevTools is not running." }
    "pid=$($process.Id)" | Add-Content $log
    & $tool collect --process-id $process.Id --providers "Microsoft-DotNETCore-SampleProfiler" --duration "00:00:$('{0:00}' -f $Seconds)" --output $OutFile 2>&1 | Add-Content $log
    "exit=$LASTEXITCODE" | Add-Content $log
}
catch {
    "ERROR: $_" | Add-Content $log
}
