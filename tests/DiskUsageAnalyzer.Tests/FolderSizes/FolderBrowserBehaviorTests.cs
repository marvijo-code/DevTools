using DevTools.Services.FolderSizes;
using Xunit;
using DiskUsage = DevTools.Services.DiskUsageAnalyzer;

namespace DiskUsageAnalyzer.Tests.FolderSizes;

public sealed class FolderBrowserBehaviorTests
{
    [Theory]
    [InlineData(@"C:\Windows", true)]
    [InlineData(@"C:\$Recycle.Bin", true)]
    [InlineData(@"C:\System Volume Information", true)]
    [InlineData(@"C:\Recovery", true)]
    [InlineData(@"C:\ProgramData", true)]
    [InlineData(@"C:\PerfLogs", true)]
    [InlineData(@"C:\Users", false)]
    [InlineData(@"C:\dev", false)]
    [InlineData(@"C:\wsl", false)]
    [InlineData(@"C:\Program Files", false)]
    [InlineData(@"C:\dev\project\windows", false)]
    public void SystemPathFilter_ClassifiesRootSystemFoldersAccurately(string path, bool expectedSystem)
    {
        Assert.Equal(expectedSystem, SystemPathFilter.IsSystemFolder(path));
    }

    [Fact]
    public void SystemPathFilter_HonoursSystemFileAttributeOnAnyFolder()
    {
        Assert.True(SystemPathFilter.IsSystemFolder(@"C:\dev\custom-sys", FileAttributes.Directory | FileAttributes.System));
        Assert.False(SystemPathFilter.IsSystemFolder(@"C:\dev\custom-normal", FileAttributes.Directory));
    }

    [Fact]
    public void ReadChildFolders_FiltersSystemFoldersWhenDisabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("devtools-sysdir-");
        var normalDir = root.CreateSubdirectory("projects");
        var systemDir = root.CreateSubdirectory("hidden-sys");
        try
        {
            File.SetAttributes(systemDir.FullName, FileAttributes.Directory | FileAttributes.System | FileAttributes.Hidden);

            var filtered = Assert.IsType<FolderPreview>(
                FolderFileListing.ReadChildFolders(root.FullName, 20, CancellationToken.None, includeSystemFolders: false));
            Assert.Equal(["projects"], filtered.FolderNames);

            var all = Assert.IsType<FolderPreview>(
                FolderFileListing.ReadChildFolders(root.FullName, 20, CancellationToken.None, includeSystemFolders: true));
            Assert.Equal(["hidden-sys", "projects"], all.FolderNames);
        }
        finally
        {
            File.SetAttributes(systemDir.FullName, FileAttributes.Directory);
            systemDir.Delete();
            normalDir.Delete();
            root.Delete();
        }
    }

    [Fact]
    public void LogicalWalk_MarksLeafFolderWithDirectFilesAsExpandable()
    {
        var root = @"C:\";
        var builder = new FolderTreeBuilder(root);
        var walk = new ParallelFolderWalker.LogicalFolderWalk(root, 0, builder, new object());
        var expanded = new HashSet<string> { @"C:\wsl" };

        var first = builder.AppendEnumeratedChildren(0, ["wsl", "Windows", "empty"]);
        walk.FinishListing(0, first, 3, bytes: 0, incomplete: false, directFiles: 0);

        var masBench = builder.AppendEnumeratedChildren(first, ["mas-bench"]);
        walk.FinishListing(first, masBench, 1, bytes: 0, incomplete: false, directFiles: 0);
        // mas-bench has 0 subfolders but 64 GB of direct files (for example ext4.vhdx).
        walk.FinishListing(masBench, 0, 0, bytes: 64_000_000_000L, incomplete: false, directFiles: 1);
        walk.FinishListing(first + 1, 0, 0, bytes: 50_000_000_000L, incomplete: false, directFiles: 100);
        walk.FinishListing(first + 2, 0, 0, bytes: 0, incomplete: false, directFiles: 0);

        var filteredView = walk.Capture(root, ["wsl", "Windows", "empty"], expanded,
            new Dictionary<string, long>(), 200, includeSystemFolders: false);

        Assert.DoesNotContain(filteredView.Rows, row => row.Name.Equals("Windows", StringComparison.OrdinalIgnoreCase));
        var masBenchRow = Assert.Single(filteredView.Rows, row => row.Name == "mas-bench");
        Assert.True(masBenchRow.CanExpand);
        var emptyRow = Assert.Single(filteredView.Rows, row => row.Name == "empty");
        Assert.False(emptyRow.CanExpand);

        var allView = walk.Capture(root, ["wsl", "Windows", "empty"], expanded,
            new Dictionary<string, long>(), 200, includeSystemFolders: true);
        Assert.Contains(allView.Rows, row => row.Name.Equals("Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DriveLabels_IdentifyUnmountedHiddenPartitionsLogicallyAndHideByDefault()
    {
        const string efiRoot = @"\\?\Volume{06a8f1d3-590e-434e-9c9a-111111111111}\";
        const string oemRoot = @"\\?\Volume{07cfa74d-b993-4b2e-8a11-222222222222}\";
        var space256 = new VolumeSpace(268_435_456L, 188_000_000L, 80_435_456L, 0, 0, IsVolumeWide: true);
        var osDrive = new DriveDescriptor(@"C:\", "OS", "NTFS", new VolumeSpace(1_000_000_000_000L, 50_000_000_000L, 950_000_000_000L, 0, 0, IsVolumeWide: true), HasDriveLetter: true);
        var efiDrive = new DriveDescriptor(efiRoot, "SYSTEM", "FAT32", space256, HasDriveLetter: false) { VolumeName = efiRoot };
        var oemDrive = new DriveDescriptor(oemRoot, "MYASUS", "FAT32", space256, HasDriveLetter: false) { VolumeName = oemRoot };

        var analyzer = new DiskUsage();
        analyzer.ReplaceVolumeInventory([osDrive, efiDrive, oemDrive], []);

        Assert.False(analyzer.IsHiddenSystemVolume(@"C:\"));
        Assert.True(analyzer.IsHiddenSystemVolume(efiRoot));
        Assert.True(analyzer.IsHiddenSystemVolume(oemRoot));

        Assert.Equal(@"C:\ (OS)", analyzer.GetFolderBrowserDriveLabel(@"C:\"));
        Assert.Equal("SYSTEM (256.00 MB, hidden partition)", analyzer.GetFolderBrowserDriveLabel(efiRoot));
        Assert.Equal("MYASUS (256.00 MB, hidden partition)", analyzer.GetFolderBrowserDriveLabel(oemRoot));

        var summary = DiskUsage.BuildDriveSummarySection([osDrive, efiDrive, oemDrive], new Dictionary<string, DriveScanResult>());
        Assert.Contains(summary.Entries, entry => entry.DisplayName == @"C:\ (OS, NTFS)");
        Assert.Contains(summary.Entries, entry => entry.DisplayName == "SYSTEM (hidden partition, FAT32)");
        Assert.Contains(summary.Entries, entry => entry.DisplayName == "MYASUS (hidden partition, FAT32)");
    }
}
