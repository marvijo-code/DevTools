param(
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'MarvijoDevTools'),
    [string]$StartMenuDirectory = (Join-Path ([Environment]::GetFolderPath('StartMenu')) 'Programs'),
    [string]$TaskBarDirectory = (Join-Path $env:APPDATA 'Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar'),
    [switch]$SkipIconCacheRefresh
)
$ErrorActionPreference = 'Stop'
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot)
$current = Get-Content -LiteralPath (Join-Path $InstallRoot 'current.json') -Raw | ConvertFrom-Json
$launcher = Join-Path $InstallRoot 'DevTools.Launcher.exe'

function Copy-FileIfChanged([string]$Source, [string]$Destination) {
    if (-not (Test-Path -LiteralPath $Source)) { throw "Missing installation file: $(Split-Path -Leaf $Source)" }
    $changed = (-not (Test-Path -LiteralPath $Destination)) -or
        ((Get-FileHash -LiteralPath $Source).Hash -ne (Get-FileHash -LiteralPath $Destination).Hash)
    if (-not $changed) { return $false }

    for ($attempt = 1; $attempt -le 5; $attempt++) {
        try {
            Copy-Item -LiteralPath $Source -Destination $Destination -Force
            return $true
        }
        catch {
            if ($attempt -eq 5) { throw }
            Start-Sleep -Milliseconds 200
        }
    }
    return $true
}

foreach ($name in @('DevTools.Launcher.exe', 'Start-DevTools.ps1', 'Update-DevTools.ps1', 'Register-DevTools.ps1')) {
    [void](Copy-FileIfChanged (Join-Path $current.directory $name) (Join-Path $InstallRoot $name))
}

$iconTarget = Join-Path $InstallRoot 'DevTools.ico'
$iconChanged = Copy-FileIfChanged (Join-Path $current.directory 'icon.ico') $iconTarget
(Get-Command pwsh -ErrorAction Stop).Source | Set-Content -LiteralPath (Join-Path $InstallRoot 'powershell-path.txt') -Encoding utf8NoBOM

function Set-DevToolsShortcut([string]$Path, [string]$Arguments = '', [string]$Description = 'DevTools - developer tools and process manager') {
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($Path)
    $shortcut.TargetPath = $launcher
    $shortcut.Arguments = $Arguments
    $shortcut.Description = $Description
    $shortcut.WorkingDirectory = $InstallRoot
    $shortcut.WindowStyle = 1
    $shortcut.IconLocation = $iconTarget + ',0'
    $shortcut.Save()
    $register = Start-Process -FilePath $launcher -ArgumentList @('--register-shortcut', ('"' + $Path + '"')) -WindowStyle Hidden -Wait -PassThru
    if ($register.ExitCode -ne 0) { throw 'The Windows shortcut identity could not be registered.' }
}

function Test-IsDevToolsShortcutTarget([string]$TargetPath) {
    if ([string]::IsNullOrWhiteSpace($TargetPath)) { return $false }
    try {
        $resolvedTarget = [IO.Path]::GetFullPath($TargetPath)
        $installBoundary = $InstallRoot.TrimEnd('\') + '\'
        if ($resolvedTarget.StartsWith($installBoundary, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    catch {
    }
    return $TargetPath -like '*\MarvijoDevTools\*'
}

New-Item -ItemType Directory -Path $StartMenuDirectory -Force | Out-Null
Set-DevToolsShortcut (Join-Path $StartMenuDirectory 'DevTools.lnk')
# DevTools starts as administrator. This second shortcut opts out for one launch, so a
# non-elevated session stays possible without changing the stored preference.
Set-DevToolsShortcut (Join-Path $StartMenuDirectory 'DevTools (no admin).lnk') -Arguments '--no-admin' -Description 'DevTools without administrator rights (slower folder scans)'

# Repair all existing DevTools taskbar pins (including numbered pins like "DevTools (2).lnk"),
# without adding new pins or touching other applications.
if (Test-Path -LiteralPath $TaskBarDirectory) {
    $shell = New-Object -ComObject WScript.Shell
    Get-ChildItem -LiteralPath $TaskBarDirectory -Filter '*.lnk' -File | ForEach-Object {
        $old = $shell.CreateShortcut($_.FullName)
        if (Test-IsDevToolsShortcutTarget $old.TargetPath) {
            if ($old.Arguments -match '(^|\s)--no-admin(\s|$)') {
                Set-DevToolsShortcut $_.FullName -Arguments '--no-admin' -Description 'DevTools without administrator rights (slower folder scans)'
            }
            else {
                Set-DevToolsShortcut $_.FullName
            }
        }
    }
}

if ($iconChanged -and -not $SkipIconCacheRefresh) {
    $refresh = Start-Process -FilePath $launcher -ArgumentList @('--refresh-icon', ('"' + $iconTarget + '"')) -WindowStyle Hidden -Wait -PassThru
    if ($refresh.ExitCode -ne 0) { throw 'The Windows icon cache could not be refreshed.' }
}
