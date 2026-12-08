using DevTools.Models;
using DevTools.Services.FolderSizes;
using Xunit;

namespace DiskUsageAnalyzer.Tests;

public sealed class FolderPriorityRankerTests
{
    [Fact]
    public void Classify_PrioritizesUserAccessedFoldersAndAncestorsAboveColdSystemTrees()
    {
        var now = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var ranker = new FolderPriorityRanker([@"C:\Users\marvi\Downloads", @"C:\dev"]);
        ranker.RecordAccess(@"C:\dev\MyHotRepo", now.AddMinutes(-10));
        ranker.RecordAccess(@"C:\dev\MyHotRepo", now.AddMinutes(-5));

        var hotRepo = ranker.Classify(@"C:\dev\MyHotRepo", utcNow: now);
        var devAncestor = ranker.Classify(@"C:\dev", utcNow: now);
        var winSxs = ranker.Classify(@"C:\Windows\WinSxS", utcNow: now);
        var recycle = ranker.Classify(@"C:\$Recycle.Bin", utcNow: now);

        Assert.Equal(FolderPriorityTier.High, hotRepo.Tier);
        Assert.Equal(FolderPriorityTier.High, devAncestor.Tier);
        Assert.Equal(FolderPriorityTier.Low, winSxs.Tier);
        Assert.Equal(FolderPriorityTier.Low, recycle.Tier);
        Assert.True(hotRepo.Score > devAncestor.Score);
        Assert.True(devAncestor.Score > winSxs.Score);
    }

    [Fact]
    public void OrderChildNames_RanksFrequentlyAccessedAndRecentlyModifiedFirst()
    {
        var now = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var ranker = new FolderPriorityRanker();
        ranker.RecordAccess(@"D:\Root\ZebraProject", now.AddMinutes(-15));

        var timestamps = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
        {
            ["AlphaArchive"] = now.AddYears(-2).UtcDateTime,
            ["RecentWork"] = now.AddHours(-2).UtcDateTime,
            ["Windows"] = now.AddDays(-100).UtcDateTime,
            ["ZebraProject"] = now.AddDays(-10).UtcDateTime
        };

        var ordered = ranker.OrderChildNames(
            @"D:\Root",
            ["AlphaArchive", "RecentWork", "Windows", "ZebraProject"],
            timestamps,
            now);

        Assert.Equal("ZebraProject", ordered[0]);
        Assert.Equal("RecentWork", ordered[1]);
        Assert.Equal("Windows", ordered[^1]);
    }

    [Fact]
    public void LoadAndExportHistory_PreservesCountsAndCapsEntries()
    {
        var now = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var ranker = new FolderPriorityRanker();
        var records = Enumerable.Range(1, 80)
            .Select(i => new FolderAccessRecord
            {
                Path = $@"C:\Work\Folder{i}",
                AccessCount = i,
                LastAccessedUtc = now.AddMinutes(-i)
            })
            .ToList();

        ranker.LoadHistory(records);
        var exported = ranker.ExportHistory();

        Assert.Equal(64, exported.Count);
        Assert.Equal(@"C:\Work\Folder1", exported[0].Path);
    }

    [Fact]
    public async Task ParallelFolderWalker_WalksHighPriorityBranchBeforeColdBranch()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"devtools-priority-{Guid.NewGuid():N}");
        var coldDir = Path.Combine(tempRoot, "Windows");
        var normalDir = Path.Combine(tempRoot, "Archive");
        var hotDir = Path.Combine(tempRoot, "ZetaHotProject");
        try
        {
            Directory.CreateDirectory(coldDir);
            Directory.CreateDirectory(normalDir);
            Directory.CreateDirectory(hotDir);
            File.WriteAllBytes(Path.Combine(coldDir, "cold.bin"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(normalDir, "normal.bin"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(hotDir, "hot.bin"), new byte[4096]);

            var ranker = new FolderPriorityRanker();
            ranker.RecordAccess(hotDir);

            var completionOrder = new List<string>();
            var sync = new object();
            var progress = new SyncProgress<FolderScanProgress>(update =>
            {
                lock (sync)
                {
                    foreach (var item in update.CompletedFolders)
                    {
                        completionOrder.Add(Path.GetFileName(item.Path));
                    }
                }
            });

            var walker = new ParallelFolderWalker();
            var tree = await walker.ScanAsync(
                tempRoot,
                progress,
                CancellationToken.None,
                workerCount: 1,
                prioritize: true,
                measureAllocation: false,
                priorityRanker: ranker);

            Assert.Equal(7168, tree.GetTotalBytes(0));
            Assert.Equal(3, completionOrder.Count);
            Assert.Equal("ZetaHotProject", completionOrder[0]);
            Assert.Equal("Windows", completionOrder[^1]);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
