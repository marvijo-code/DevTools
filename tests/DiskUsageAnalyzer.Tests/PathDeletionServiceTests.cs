using DevTools.Services;
using Xunit;

namespace DiskUsageAnalyzer.Tests;

public sealed class PathDeletionServiceTests
{
    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\kernel32.dll")]
    [InlineData(@"C:\Program Files\Something")]
    [InlineData(@"C:\ProgramData\Something")]
    [InlineData(@"C:\pagefile.sys")]
    [InlineData(@"D:\$Recycle.Bin")]
    public void Classify_TreatsSystemLocationsAsProtected(string path)
    {
        Assert.Equal(DeleteRisk.Protected, PathDeletionService.Classify(path));
    }

    [Fact]
    public void Classify_TreatsCurrentUserProfileRootAsProtected()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(DeleteRisk.Protected, PathDeletionService.Classify(profile));
    }

    [Theory]
    [InlineData(@"C:\Users\example\Documents\notes.txt")]
    [InlineData(@"C:\temp\build-output")]
    [InlineData(@"C:\dev\DevTools\README.md")]
    public void Classify_TreatsUserPathsAsNormal(string path)
    {
        Assert.Equal(DeleteRisk.Normal, PathDeletionService.Classify(path));
    }

    [Fact]
    public async Task DeleteAsync_MovesUserFolderToRecycleBin()
    {
        var folder = Path.Combine(Path.GetTempPath(), "devtools-delete-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "hello");

        var (outcome, message) = await PathDeletionService.DeleteAsync(folder, allowProtected: false, CancellationToken.None);

        Assert.True(
            outcome is DeleteOutcome.MovedToRecycleBin or DeleteOutcome.Deleted,
            $"{outcome}: {message}");
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task DeleteAsync_MovesUserFileToRecycleBin()
    {
        var folder = Path.Combine(Path.GetTempPath(), "devtools-delete-file-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "sample.txt");
        await File.WriteAllTextAsync(file, "hello");

        try
        {
            var (outcome, message) = await PathDeletionService.DeleteAsync(file, allowProtected: false, CancellationToken.None);

            Assert.True(
                outcome is DeleteOutcome.MovedToRecycleBin or DeleteOutcome.Deleted,
                $"{outcome}: {message}");
            Assert.False(File.Exists(file));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DeleteAsync_RefusesProtectedPathWithoutAdminConfirmation()
    {
        var protectedFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "devtools-protected-" + Guid.NewGuid().ToString("N"));

        var (outcome, _) = await PathDeletionService.DeleteAsync(protectedFolder, allowProtected: false, CancellationToken.None);

        Assert.Equal(DeleteOutcome.Refused, outcome);
        Assert.False(Directory.Exists(protectedFolder));
    }

    [Fact]
    public async Task EmptyFolderAsync_RemovesContentsAndKeepsRootDirectory()
    {
        var folder = Path.Combine(Path.GetTempPath(), "devtools-empty-dir-" + Guid.NewGuid().ToString("N"));
        var sub = Path.Combine(folder, "nested");
        Directory.CreateDirectory(sub);
        await File.WriteAllTextAsync(Path.Combine(folder, "root.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(sub, "child.txt"), "two");

        try
        {
            var (outcome, message) = await PathDeletionService.EmptyFolderAsync(folder, allowProtected: false, CancellationToken.None);

            Assert.Equal(DeleteOutcome.Deleted, outcome);
            Assert.True(Directory.Exists(folder), message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task EmptyFolderAsync_RefusesProtectedFolderWithoutAdminConfirmation()
    {
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var (outcome, _) = await PathDeletionService.EmptyFolderAsync(windowsDir, allowProtected: false, CancellationToken.None);
        Assert.Equal(DeleteOutcome.Refused, outcome);
    }
}
