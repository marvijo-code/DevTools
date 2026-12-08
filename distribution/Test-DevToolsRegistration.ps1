param([Parameter(Mandatory)][string]$LauncherPath)
$ErrorActionPreference = 'Stop'

$code = @'
using System;
using System.Runtime.InteropServices;

public static class RegistrationTestShellReader
{
    private static readonly Guid PropertySet = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bind, uint flags, ref Guid iid, out IPropertyStore store);

    public static string GetAppId(string path)
    {
        Guid iid = typeof(IPropertyStore).GUID;
        IPropertyStore store;
        int hr = SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0, ref iid, out store);
        if (hr != 0) throw Marshal.GetExceptionForHR(hr);
        try
        {
            var key = new PropertyKey { Format = PropertySet, Id = 5 };
            PropVariant value;
            hr = store.GetValue(ref key, out value);
            if (hr != 0 || value.Type != 31 || value.Pointer == IntPtr.Zero) return string.Empty;
            return Marshal.PtrToStringUni(value.Pointer);
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }
}
'@
Add-Type -TypeDefinition $code

$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('devtools-register-test-' + [Guid]::NewGuid().ToString('N'))
$installRoot = Join-Path $sandbox 'MarvijoDevTools'
$versionDir = Join-Path $installRoot 'versions\v1.2.1-test'
$startMenu = Join-Path $sandbox 'StartMenu'
$taskBar = Join-Path $sandbox 'TaskBar'

try {
    New-Item -ItemType Directory -Path $versionDir, $startMenu, $taskBar -Force | Out-Null
    Copy-Item -LiteralPath $LauncherPath -Destination (Join-Path $versionDir 'DevTools.Launcher.exe') -Force
    foreach ($script in @('Start-DevTools.ps1', 'Update-DevTools.ps1', 'Register-DevTools.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $script) -Destination (Join-Path $versionDir $script) -Force
    }
    [IO.File]::WriteAllBytes((Join-Path $versionDir 'icon.ico'), [byte[]](0, 0, 1, 0, 1, 0, 16, 16))
    @{ version = 'v1.2.1'; directory = $versionDir } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $installRoot 'current.json') -Encoding utf8

    $shell = New-Object -ComObject WScript.Shell
    $expectedLauncher = Join-Path $installRoot 'DevTools.Launcher.exe'
    $expectedIcon = (Join-Path $installRoot 'DevTools.ico') + ',0'

    # 1. Stale numbered taskbar pin pointing directly into an old version directory.
    $numberedPin = Join-Path $taskBar 'DevTools (2).lnk'
    $sc1 = $shell.CreateShortcut($numberedPin)
    $sc1.TargetPath = Join-Path $installRoot 'versions\v1.0.5-old\DevTools.exe'
    $sc1.IconLocation = (Join-Path $installRoot 'versions\v1.0.5-old\icon.ico') + ',0'
    $sc1.Save()

    # 2. Existing non-admin DevTools taskbar pin.
    $noAdminPin = Join-Path $taskBar 'DevTools (no admin).lnk'
    $sc2 = $shell.CreateShortcut($noAdminPin)
    $sc2.TargetPath = $expectedLauncher
    $sc2.Arguments = '--no-admin'
    $sc2.Save()

    # 3. Unrelated app taskbar pin that must remain untouched.
    $otherPin = Join-Path $taskBar 'Notepad.lnk'
    $sc3 = $shell.CreateShortcut($otherPin)
    $sc3.TargetPath = Join-Path $env:WINDIR 'System32\notepad.exe'
    $sc3.Arguments = 'notes.txt'
    $sc3.Save()

    & (Join-Path $versionDir 'Register-DevTools.ps1') -InstallRoot $installRoot -StartMenuDirectory $startMenu -TaskBarDirectory $taskBar -SkipIconCacheRefresh

    $repaired1 = $shell.CreateShortcut($numberedPin)
    if ($repaired1.TargetPath -ne $expectedLauncher) { throw "Numbered pin target not repaired: $($repaired1.TargetPath)" }
    if ($repaired1.IconLocation -ne $expectedIcon) { throw "Numbered pin icon not repaired: $($repaired1.IconLocation)" }
    if ($repaired1.Arguments -ne '') { throw "Numbered pin arguments unexpected: $($repaired1.Arguments)" }
    if ([RegistrationTestShellReader]::GetAppId($numberedPin) -ne 'Marvijo.DevTools') { throw 'Numbered pin missing AppUserModelID.' }
    Write-Output 'PASS: numbered taskbar pin (DevTools (2).lnk) repaired to permanent launcher, icon, and AppUserModelID'

    $repaired2 = $shell.CreateShortcut($noAdminPin)
    if ($repaired2.TargetPath -ne $expectedLauncher) { throw "No-admin pin target not repaired: $($repaired2.TargetPath)" }
    if ($repaired2.Arguments -ne '--no-admin') { throw "No-admin pin lost --no-admin argument: $($repaired2.Arguments)" }
    if ([RegistrationTestShellReader]::GetAppId($noAdminPin) -ne 'Marvijo.DevTools') { throw 'No-admin pin missing AppUserModelID.' }
    Write-Output 'PASS: non-admin taskbar pin preserved --no-admin and updated identity'

    $otherAfter = $shell.CreateShortcut($otherPin)
    if ($otherAfter.TargetPath -ne (Join-Path $env:WINDIR 'System32\notepad.exe') -or $otherAfter.Arguments -ne 'notes.txt') {
        throw 'Unrelated taskbar shortcut was modified.'
    }
    if (Test-Path -LiteralPath (Join-Path $taskBar 'DevTools.lnk')) {
        throw 'Registration unexpectedly created a new taskbar pin.'
    }
    Write-Output 'PASS: unrelated pins untouched and no new taskbar pins created'

    # 4. Verify updated icon bytes propagate to DevTools.ico on subsequent registration.
    $newIconBytes = [byte[]](0, 0, 1, 0, 1, 0, 32, 32)
    [IO.File]::WriteAllBytes((Join-Path $versionDir 'icon.ico'), $newIconBytes)
    & (Join-Path $versionDir 'Register-DevTools.ps1') -InstallRoot $installRoot -StartMenuDirectory $startMenu -TaskBarDirectory $taskBar -SkipIconCacheRefresh
    $installedHash = (Get-FileHash -LiteralPath (Join-Path $installRoot 'DevTools.ico')).Hash
    $sourceHash = (Get-FileHash -LiteralPath (Join-Path $versionDir 'icon.ico')).Hash
    if ($installedHash -ne $sourceHash) { throw 'Updated icon.ico was not copied to DevTools.ico.' }
    Write-Output 'PASS: icon update propagated to permanent DevTools.ico'
}
finally {
    if (Test-Path -LiteralPath $sandbox) { Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
}
