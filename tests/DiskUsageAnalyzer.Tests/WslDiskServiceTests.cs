using DevTools.Services;
using Xunit;

namespace DiskUsageAnalyzer.Tests;

public sealed class WslDiskServiceTests
{
    [Fact]
    public void TrimExtendedPrefix_RemovesWindowsDevicePrefix()
    {
        Assert.Equal(@"C:\wsl\ubuntu", WslDiskService.TrimExtendedPrefix(@"\\?\C:\wsl\ubuntu"));
        Assert.Equal(@"C:\wsl\ubuntu", WslDiskService.TrimExtendedPrefix(@"C:\wsl\ubuntu"));
        Assert.Equal(string.Empty, WslDiskService.TrimExtendedPrefix(null));
    }

    [Fact]
    public void DiscoverDisks_FindsWslAndDockerVhdxDeduplicatedAndSortedLargestFirst()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-wsl-disks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var distroDir = Path.Combine(root, "distros", "lab");
            var dockerDiskDir = Path.Combine(root, "docker", "disk");
            var dockerMainDir = Path.Combine(root, "docker", "main");
            Directory.CreateDirectory(distroDir);
            Directory.CreateDirectory(dockerDiskDir);
            Directory.CreateDirectory(dockerMainDir);

            var distroVhdx = Path.Combine(distroDir, "ext4.vhdx");
            var dockerDataVhdx = Path.Combine(dockerDiskDir, "docker_data.vhdx");
            var dockerMainVhdx = Path.Combine(dockerMainDir, "ext4.vhdx");

            File.WriteAllBytes(distroVhdx, new byte[4096]);
            File.WriteAllBytes(dockerDataVhdx, new byte[8192]);
            File.WriteAllBytes(dockerMainVhdx, new byte[1024]);

            var lxssEntries = new[]
            {
                ("lab-distro", @"\\?\" + distroDir, 2),
                ("docker-desktop", dockerMainDir, 2)
            };

            var disks = WslDiskService.DiscoverDisks(lxssEntries, Path.Combine(root, "docker"));

            Assert.Equal(3, disks.Count);
            Assert.Equal(dockerDataVhdx, disks[0].VhdxPath);
            Assert.True(disks[0].IsDocker);
            Assert.Equal(8192, disks[0].SizeBytes);

            Assert.Equal(distroVhdx, disks[1].VhdxPath);
            Assert.Equal("lab-distro", disks[1].Name);
            Assert.False(disks[1].IsDocker);
            Assert.Equal(4096, disks[1].SizeBytes);

            Assert.Equal(dockerMainVhdx, disks[2].VhdxPath);
            Assert.True(disks[2].IsDocker);
            Assert.Equal(1024, disks[2].SizeBytes);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void FindExistingCompactionScript_PrefersCompactWslScriptAndFallsBackToGeneratedScript()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-wsl-script-" + Guid.NewGuid().ToString("N"));
        try
        {
            var repoRoot = Path.Combine(root, "repos");
            var appBase = Path.Combine(root, "app");
            var generated = Path.Combine(root, "generated", "compact-wsl-disks.ps1");
            Directory.CreateDirectory(repoRoot);
            Directory.CreateDirectory(appBase);

            Assert.Null(WslDiskService.FindExistingCompactionScript(repoRoot, appBase));

            var ensured = WslDiskService.EnsureCompactionScript(repoRoot, appBase, generated);
            Assert.Equal(generated, ensured);
            Assert.True(File.Exists(ensured));
            var content = File.ReadAllText(ensured);
            Assert.Contains("fstrim -av", content);
            Assert.Contains("wsl.exe --shutdown", content);
            Assert.Contains("diskpart", content);
            Assert.Contains("Optimize-VHD", content);
            Assert.DoesNotContain('\u2014', content);
            Assert.DoesNotContain('\u2013', content);

            var repoScript = Path.Combine(repoRoot, "ai-tools", "scripts", "compact-wsl-disks.ps1");
            Directory.CreateDirectory(Path.GetDirectoryName(repoScript)!);
            File.WriteAllText(repoScript, "# test script");

            Assert.Equal(repoScript, WslDiskService.FindExistingCompactionScript(repoRoot, appBase));
            Assert.Equal(repoScript, WslDiskService.EnsureCompactionScript(repoRoot, appBase, generated));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
