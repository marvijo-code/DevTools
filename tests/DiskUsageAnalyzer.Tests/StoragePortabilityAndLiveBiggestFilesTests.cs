using System.Text;
using DevTools.Services;
using DevTools.Services.BiggestFiles;
using DevTools.Services.BiggestFiles.Ntfs;
using DevTools.Services.DiskCleanup;
using DevTools.Services.FolderSizes;
using Xunit;

namespace DiskUsageAnalyzer.Tests;

public sealed class StoragePortabilityAndLiveBiggestFilesTests
{
    [Fact]
    public void LiveMftBiggestFilesTracker_MidScanUsesEllipsisAndFinalResolvesExactPaths()
    {
        var tracker = new LiveMftBiggestFilesTracker(capacity: 2);
        const int recordCount = 64;
        var parent = new uint[recordCount];
        var flags = new byte[recordCount];
        var names = new string?[recordCount];

        // Directory 30 is under Root (5), Directory 31 is under 30 (not parsed yet mid-scan).
        flags[5] = MftRecordTable.FlagInUse | MftRecordTable.FlagDirectory | MftRecordTable.FlagHasName;
        parent[5] = 5;

        flags[30] = MftRecordTable.FlagInUse | MftRecordTable.FlagDirectory | MftRecordTable.FlagHasName;
        parent[30] = 5;
        names[30] = "Users";

        // File 40 sits under dir 31 which has not been parsed yet mid-scan.
        flags[40] = MftRecordTable.FlagInUse | MftRecordTable.FlagHasName;
        parent[40] = 31;
        tracker.Consider(40, 31, Encoding.Unicode.GetBytes("movie.mkv"), 500_000, 500_000, 0);

        // File 41 sits under dir 30 (already parsed).
        flags[41] = MftRecordTable.FlagInUse | MftRecordTable.FlagHasName;
        parent[41] = 30;
        tracker.Consider(41, 30, Encoding.Unicode.GetBytes("archive.zip"), 300_000, 300_000, 0);

        // File 42 is orphaned (invalid parent when finalized).
        flags[42] = MftRecordTable.FlagInUse | MftRecordTable.FlagHasName;
        parent[42] = MftRecordTable.InvalidParentRecord;
        tracker.Consider(42, 999, Encoding.Unicode.GetBytes("orphan.bin"), 900_000, 900_000, 0);

        var midScan = tracker.BuildSnapshot(@"C:\", parent, flags, names, isFinal: false);
        Assert.Equal(2, midScan.Count);
        Assert.Contains(@"...", midScan[0].FullPath);
        Assert.EndsWith("orphan.bin", midScan[0].FullPath);
        Assert.Equal(@"C:\...\movie.mkv", midScan[1].FullPath);

        // Now dir 31 finishes parsing.
        flags[31] = MftRecordTable.FlagInUse | MftRecordTable.FlagDirectory | MftRecordTable.FlagHasName;
        parent[31] = 30;
        names[31] = "Videos";

        var final = tracker.BuildSnapshot(@"C:\", parent, flags, names, isFinal: true);
        Assert.Equal(2, final.Count);
        Assert.Equal(@"C:\Users\Videos\movie.mkv", final[0].FullPath);
        Assert.Equal(500_000, final[0].SizeBytes);
        Assert.Equal(@"C:\Users\archive.zip", final[1].FullPath);
        Assert.Equal(300_000, final[1].SizeBytes);
    }

    [Fact]
    public async Task ParallelFolderWalker_StreamsBiggestFilesSoFar()
    {
        var root = Path.Combine(Path.GetTempPath(), "devtools-biggest-walk-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sub = Path.Combine(root, "nested");
            Directory.CreateDirectory(sub);
            var smallFile = Path.Combine(root, "small.bin");
            var bigFile = Path.Combine(sub, "big.bin");
            File.WriteAllBytes(smallFile, new byte[1024]);
            File.WriteAllBytes(bigFile, new byte[16384]);

            IReadOnlyList<FileSizeHit>? latest = null;
            var progress = new InlineProgress<FolderScanProgress>(update =>
            {
                if (update.BiggestFilesSoFar is { Count: > 0 } hits)
                {
                    latest = hits;
                }
            });

            var walker = new ParallelFolderWalker();
            await walker.ScanAsync(root, progress, CancellationToken.None, workerCount: 2, measureAllocation: false);

            Assert.NotNull(latest);
            Assert.Equal(2, latest!.Count);
            Assert.Equal(bigFile, latest[0].FullPath);
            Assert.Equal(16384, latest[0].SizeBytes);
            Assert.Equal(smallFile, latest[1].FullPath);
            Assert.Equal(1024, latest[1].SizeBytes);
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
    public void DiskCleanupService_IsUnavailableByDefaultWithoutEnvVarAndHasNoPersonalPath()
    {
        var previous = Environment.GetEnvironmentVariable(DiskCleanupService.CleanupScriptEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(DiskCleanupService.CleanupScriptEnvironmentVariable, null);
            var service = new DiskCleanupService(powerShellPath: Path.Combine(Environment.SystemDirectory, "cmd.exe"));

            Assert.False(service.IsAvailable);
            Assert.Null(service.ScriptPath);
            var reason = service.GetUnavailableReason();
            Assert.NotNull(reason);
            Assert.Contains(DiskCleanupService.CleanupScriptEnvironmentVariable, reason);
            Assert.DoesNotContain("ai-tools", reason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DiskCleanupService.CleanupScriptEnvironmentVariable, previous);
        }
    }

    [Fact]
    public void RepositoryRootLocator_UsesPortableGenericFallbacks()
    {
        const string profile = @"D:\Users\alex";
        const string sysRoot = @"D:\";

        // 1. Respects REPOS_ROOT override.
        var fromEnv = RepositoryRootLocator.Resolve(
            name => name == "REPOS_ROOT" ? @"E:\workspace" : null,
            profile, sysRoot, _ => false, _ => false);
        Assert.Equal(@"E:\workspace", fromEnv);

        // 2. Prefers a candidate containing git repos.
        var withRepo = RepositoryRootLocator.Resolve(
            _ => null,
            profile, sysRoot,
            path => path.Equals(@"D:\Users\alex\projects", StringComparison.OrdinalIgnoreCase),
            path => path.Equals(@"D:\Users\alex\projects", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"D:\Users\alex\projects", withRepo);

        // 3. Never returns a non-existent C:\dev; falls back to user profile when none exist.
        var fallback = RepositoryRootLocator.Resolve(
            _ => null,
            profile, sysRoot, _ => false, _ => false);
        Assert.Equal(profile, fallback);
    }

    [Fact]
    public void DiskUsageAnalyzer_MergeBiggestFilesRanksAcrossDrives()
    {
        var merged = DevTools.Services.DiskUsageAnalyzer.MergeBiggestFiles(
        [
            [new FileSizeHit(@"C:\a.iso", 100, 100, null), new FileSizeHit(@"C:\b.iso", 500, 500, null)],
            [new FileSizeHit(@"D:\c.iso", 900, 900, null), new FileSizeHit(@"C:\b.iso", 500, 500, null)]
        ], limit: 2);

        Assert.Equal(2, merged.Count);
        Assert.Equal(@"D:\c.iso", merged[0].FullPath);
        Assert.Equal(@"C:\b.iso", merged[1].FullPath);
    }

    [Fact]
    public void LiveMftBiggestFilesTracker_FinalRankedSnapshotIncludesExtensionSizedFilesAndDeferredDetails()
    {
        var tracker = new LiveMftBiggestFilesTracker(capacity: 2);
        const int recordCount = 64;
        var parent = new uint[recordCount];
        var flags = new byte[recordCount];
        var realSize = new long[recordCount];
        var names = new string?[recordCount];

        // Root (5) and Users (30).
        flags[5] = MftRecordTable.FlagInUse | MftRecordTable.FlagDirectory | MftRecordTable.FlagHasName;
        parent[5] = 5;
        flags[30] = MftRecordTable.FlagInUse | MftRecordTable.FlagDirectory | MftRecordTable.FlagHasName;
        parent[30] = 5;
        names[30] = "Users";

        // Record 40: fragmented extension-sized file (like pagefile.sys). Never seen during ParseBlock;
        // size was merged later from an extension record and names[40] is null (keepFileNames == false).
        flags[40] = MftRecordTable.FlagInUse | MftRecordTable.FlagHasName | MftRecordTable.FlagHasSize;
        parent[40] = 5;
        realSize[40] = 20_000_000_000L;

        // Record 41: ordinary large file seen during ParseBlock.
        flags[41] = MftRecordTable.FlagInUse | MftRecordTable.FlagHasName | MftRecordTable.FlagHasSize;
        parent[41] = 30;
        realSize[41] = 800_000_000L;
        tracker.Consider(41, 30, Encoding.Unicode.GetBytes("movie.mkv"), 800_000_000L, 800_000_000L, 0);

        // Record 42: orphaned huge record (must be skipped before deferred read).
        flags[42] = MftRecordTable.FlagInUse | MftRecordTable.FlagHasName | MftRecordTable.FlagHasSize;
        parent[42] = 60;
        realSize[42] = 99_000_000_000L;

        var expectedModified = new DateTimeOffset(2026, 12, 9, 6, 0, 0, TimeSpan.Zero);
        var fileTime = expectedModified.ToFileTime();
        int[]? requestedRecords = null;

        var final = tracker.BuildFinalRankedSnapshot(
            @"C:\",
            recordCount,
            parent,
            flags,
            realSize,
            allocSize: [],
            lastWrite: [],
            names,
            recordAllocation: null,
            loadDeferredDetails: records =>
            {
                requestedRecords = records;
                return new Dictionary<int, MftRankedFileDetails>
                {
                    [40] = new MftRankedFileDetails("pagefile.sys", 20_000_000_000L, fileTime),
                    [41] = new MftRankedFileDetails("movie.mkv", 800_000_000L, fileTime)
                };
            },
            CancellationToken.None);

        Assert.NotNull(requestedRecords);
        Assert.Equal(new[] { 40, 41 }, requestedRecords);
        Assert.Equal(2, final.Count);
        Assert.Equal(@"C:\pagefile.sys", final[0].FullPath);
        Assert.Equal(20_000_000_000L, final[0].SizeBytes);
        Assert.Equal(expectedModified, final[0].ModifiedUtc);
        Assert.Equal(@"C:\Users\movie.mkv", final[1].FullPath);
        Assert.Equal(800_000_000L, final[1].SizeBytes);
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
