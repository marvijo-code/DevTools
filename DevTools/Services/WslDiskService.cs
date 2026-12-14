using Microsoft.Win32;
using DevTools.Services.DiskCleanup;

namespace DevTools.Services;

/// <summary>One discovered WSL2 or Docker Desktop virtual disk file (.vhdx).</summary>
public sealed record WslDiskInfo(
    string Name,
    string VhdxPath,
    long SizeBytes,
    bool IsDocker,
    bool IsWsl2);

/// <summary>
/// Discovers WSL2 and Docker Desktop virtual disk (.vhdx) files dynamically from the Windows Lxss registry
/// and standard Docker Desktop paths, and resolves or writes a self-contained PowerShell compaction script.
/// </summary>
public static class WslDiskService
{
    private const string LxssSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

    public static IReadOnlyList<WslDiskInfo> DiscoverDisks()
    {
        var lxssEntries = ReadLxssRegistryEntries();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dockerRoot = string.IsNullOrWhiteSpace(localAppData)
            ? string.Empty
            : Path.Combine(localAppData, "Docker", "wsl");
        return DiscoverDisks(lxssEntries, dockerRoot);
    }

    internal static IReadOnlyList<WslDiskInfo> DiscoverDisks(
        IEnumerable<(string Name, string BasePath, int Version)> lxssEntries,
        string? dockerWslRoot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var disks = new List<WslDiskInfo>();

        foreach (var (name, rawBasePath, version) in lxssEntries)
        {
            var basePath = TrimExtendedPrefix(rawBasePath);
            if (string.IsNullOrWhiteSpace(basePath) || !Directory.Exists(basePath))
            {
                continue;
            }

            var vhdxPath = FindVhdxInDirectory(basePath);
            if (vhdxPath is null)
            {
                continue;
            }

            var fullPath = Path.GetFullPath(vhdxPath);
            if (!seen.Add(fullPath))
            {
                continue;
            }

            var isDocker = name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase);
            var size = TryGetFileLength(fullPath);
            disks.Add(new WslDiskInfo(
                string.IsNullOrWhiteSpace(name) ? Path.GetFileName(basePath) : name,
                fullPath,
                size,
                isDocker,
                version >= 2));
        }

        if (!string.IsNullOrWhiteSpace(dockerWslRoot) && Directory.Exists(dockerWslRoot))
        {
            var candidates = new List<string>
            {
                Path.Combine(dockerWslRoot, "disk", "docker_data.vhdx"),
                Path.Combine(dockerWslRoot, "data", "ext4.vhdx"),
                Path.Combine(dockerWslRoot, "main", "ext4.vhdx")
            };

            try
            {
                foreach (var found in Directory.EnumerateFiles(dockerWslRoot, "*.vhdx", SearchOption.AllDirectories))
                {
                    candidates.Add(found);
                }
            }
            catch
            {
                // Best-effort enumeration under LocalAppData\Docker\wsl.
            }

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(candidate);
                if (!seen.Add(fullPath))
                {
                    continue;
                }

                var parentName = Path.GetFileName(Path.GetDirectoryName(fullPath) ?? string.Empty);
                var label = string.IsNullOrWhiteSpace(parentName)
                    ? "Docker Desktop"
                    : $"Docker ({parentName})";
                disks.Add(new WslDiskInfo(label, fullPath, TryGetFileLength(fullPath), IsDocker: true, IsWsl2: true));
            }
        }

        return disks
            .OrderByDescending(d => d.SizeBytes)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string? FindExistingCompactionScript(string? repositoryRoot = null, string? appBaseDirectory = null)
    {
        var repoRoot = string.IsNullOrWhiteSpace(repositoryRoot) ? RepositoryRootLocator.Resolve() : repositoryRoot;
        var baseDir = string.IsNullOrWhiteSpace(appBaseDirectory) ? AppContext.BaseDirectory : appBaseDirectory;

        var configuredScript = Environment.GetEnvironmentVariable("DEVTOOLS_WSL_COMPACT_SCRIPT");
        var candidates = new[]
        {
            string.IsNullOrWhiteSpace(configuredScript) ? string.Empty : configuredScript.Trim(),
            Path.Combine(baseDir, "scripts", "compact-wsl-disks.ps1"),
            Path.Combine(repoRoot, "scripts", "compact-wsl-disks.ps1"),
            Path.Combine(repoRoot, "scripts", "free-up-docker-space.ps1")
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns an existing compaction script when available, or writes a self-contained compaction script
    /// to LocalAppData\DevTools\scripts\compact-wsl-disks.ps1 so shrinking works on any Windows machine.
    /// </summary>
    public static string EnsureCompactionScript(
        string? repositoryRoot = null,
        string? appBaseDirectory = null,
        string? generatedScriptPath = null)
    {
        var existing = FindExistingCompactionScript(repositoryRoot, appBaseDirectory);
        if (existing is not null)
        {
            return existing;
        }

        var targetPath = !string.IsNullOrWhiteSpace(generatedScriptPath)
            ? generatedScriptPath
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DevTools",
                "scripts",
                "compact-wsl-disks.ps1");

        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(targetPath, BuiltInCompactionScript);
        return targetPath;
    }

    public static string ResolveInteractivePowerShellPath()
    {
        return DiskCleanupService.ResolvePowerShellPath() ?? "powershell.exe";
    }

    internal static string TrimExtendedPrefix(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim();
        return trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) ? trimmed[4..] : trimmed;
    }

    private static string? FindVhdxInDirectory(string basePath)
    {
        var defaultVhdx = Path.Combine(basePath, "ext4.vhdx");
        if (File.Exists(defaultVhdx))
        {
            return defaultVhdx;
        }

        try
        {
            return Directory.EnumerateFiles(basePath, "*.vhdx", SearchOption.TopDirectoryOnly).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static long TryGetFileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }

    private static List<(string Name, string BasePath, int Version)> ReadLxssRegistryEntries()
    {
        var entries = new List<(string Name, string BasePath, int Version)>();
        try
        {
            using var lxss = Registry.CurrentUser.OpenSubKey(LxssSubKeyPath);
            if (lxss is null)
            {
                return entries;
            }

            foreach (var subKeyName in lxss.GetSubKeyNames())
            {
                try
                {
                    using var subKey = lxss.OpenSubKey(subKeyName);
                    if (subKey is null)
                    {
                        continue;
                    }

                    var name = subKey.GetValue("DistributionName") as string ?? string.Empty;
                    var basePath = subKey.GetValue("BasePath") as string ?? string.Empty;
                    var version = subKey.GetValue("Version") is int v ? v : 2;
                    if (!string.IsNullOrWhiteSpace(basePath))
                    {
                        entries.Add((name, basePath, version));
                    }
                }
                catch
                {
                    // Skip unreadable registry entries.
                }
            }
        }
        catch
        {
            // Registry access is unavailable or WSL is not installed.
        }

        return entries;
    }

    internal const string BuiltInCompactionScript = """
        [CmdletBinding()]
        param(
            [string[]]$Distro,
            [string[]]$VhdxPath,
            [switch]$SkipFstrim,
            [switch]$WhatIf
        )

        Set-StrictMode -Version Latest
        $ErrorActionPreference = 'Stop'

        function Format-Gb([double]$bytes) { '{0,8:N2} GB' -f ($bytes / 1GB) }

        function Test-Elevated {
            ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).
                IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        }

        function Get-WslVhdxPath {
            $paths = [System.Collections.Generic.List[string]]::new()
            $lxss = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss'
            if (Test-Path $lxss) {
                Get-ChildItem $lxss -ErrorAction SilentlyContinue | ForEach-Object {
                    $base = (Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).BasePath
                    if ($base) {
                        $base = $base -replace '^\\\\\?\\', ''
                        $vhd = [IO.Path]::Combine($base, 'ext4.vhdx')
                        if (Test-Path -LiteralPath $vhd) { $paths.Add($vhd) }
                    }
                }
            }

            foreach ($p in @(
                [IO.Path]::Combine($env:LOCALAPPDATA, 'Docker', 'wsl', 'disk', 'docker_data.vhdx'),
                [IO.Path]::Combine($env:LOCALAPPDATA, 'Docker', 'wsl', 'data', 'ext4.vhdx'),
                [IO.Path]::Combine($env:LOCALAPPDATA, 'Docker', 'wsl', 'main', 'ext4.vhdx')
            )) {
                if ((Test-Path -LiteralPath $p) -and ($paths -notcontains $p)) { $paths.Add($p) }
            }

            return $paths
        }

        function Invoke-DiskpartCompact {
            param([Parameter(Mandatory)][string]$Path)
            $script = @"
        select vdisk file="$Path"
        attach vdisk readonly
        compact vdisk
        detach vdisk
        exit
        "@
            $tmp = [IO.Path]::GetTempFileName()
            try {
                Set-Content -LiteralPath $tmp -Value $script -Encoding ASCII
                diskpart /s $tmp 2>&1 | ForEach-Object { Write-Verbose $_ }
            } finally {
                Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
            }
        }

        function Invoke-Compact {
            param([Parameter(Mandatory)][string]$Path)
            if (Get-Command Optimize-VHD -ErrorAction SilentlyContinue) {
                try { Optimize-VHD -Path $Path -Mode Full -ErrorAction Stop; return 'Optimize-VHD' }
                catch { Write-Warning "Optimize-VHD failed ($($_.Exception.Message)); falling back to diskpart." }
            }
            Invoke-DiskpartCompact -Path $Path
            return 'diskpart'
        }

        if (-not $VhdxPath) { $VhdxPath = Get-WslVhdxPath }
        if (-not $VhdxPath) { Write-Host 'No WSL or Docker vhdx files found.'; exit 0 }

        Write-Host '=== BEFORE ===' -ForegroundColor Cyan
        $before = @{}
        foreach ($p in $VhdxPath) {
            $len = (Get-Item -LiteralPath $p).Length
            $before[$p] = $len
            Write-Host ('{0}  {1}' -f (Format-Gb $len), $p)
        }
        Write-Host ('{0}  free on C:' -f (Format-Gb (Get-PSDrive C).Free))

        if ($WhatIf) { Write-Host "`n-WhatIf: stopping here."; exit 0 }

        if (-not (Test-Elevated)) {
            Write-Error 'This script needs an Administrator PowerShell prompt to compact virtual disks.'
            exit 1
        }

        if (-not $SkipFstrim) {
            if (-not $Distro) {
                $Distro = @(wsl.exe -l -q 2>$null | ForEach-Object { ($_ -replace "`0", '').Trim() } | Where-Object { $_ })
            }
            foreach ($d in $Distro) {
                if ($d -like 'docker*') { continue }
                Write-Host "`n=== fstrim in $d ===" -ForegroundColor Cyan
                try { wsl.exe -d $d -u root -- fstrim -av }
                catch { Write-Warning "fstrim failed in ${d}: $($_.Exception.Message)" }
            }
        }

        Write-Host "`n=== Shutting down Docker Desktop and WSL ===" -ForegroundColor Cyan
        Get-Process 'Docker Desktop' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        wsl.exe --shutdown
        Start-Sleep -Seconds 6

        foreach ($p in $VhdxPath) {
            Write-Host "`n=== Compacting $p ===" -ForegroundColor Cyan
            try { $method = Invoke-Compact -Path $p; Write-Host "  method: $method" }
            catch { Write-Warning "  compaction failed: $($_.Exception.Message)" }
        }

        Write-Host "`n=== AFTER ===" -ForegroundColor Cyan
        $totalSaved = 0
        foreach ($p in $VhdxPath) {
            $len = (Get-Item -LiteralPath $p).Length
            $saved = $before[$p] - $len
            $totalSaved += $saved
            Write-Host ('{0}  (saved {1})  {2}' -f (Format-Gb $len), (Format-Gb $saved), $p)
        }
        Write-Host ('{0}  total reclaimed' -f (Format-Gb $totalSaved))
        Write-Host ('{0}  free on C:' -f (Format-Gb (Get-PSDrive C).Free))
        """;
}
