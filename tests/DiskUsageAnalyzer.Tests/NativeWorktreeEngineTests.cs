using System.Collections.Concurrent;
using System.Diagnostics;
using DevTools.Services;
using DevTools.Services.Native;
using Xunit;

namespace DiskUsageAnalyzer.Tests;

public sealed class NativeWorktreeEngineTests
{
    [Fact]
    public void TryMeasureDirectoriesBatchNative_MatchesSingleDirMeasurementAndFiresCallbacks()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(NativeFastEngine.IsAvailable, "Expected devtools_native.dll v2 beside test binary.");

        var root = Path.Combine(Path.GetTempPath(), "devtools-batch-measure-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var d1 = Path.Combine(root, "alpha");
            var d2 = Path.Combine(root, "beta");
            var d3 = Path.Combine(root, "gamma");
            Directory.CreateDirectory(Path.Combine(d1, "nested"));
            Directory.CreateDirectory(d2);
            Directory.CreateDirectory(d3);

            File.WriteAllBytes(Path.Combine(d1, "a.bin"), new byte[120]);
            File.WriteAllBytes(Path.Combine(d1, "nested", "b.bin"), new byte[380]);
            File.WriteAllBytes(Path.Combine(d2, "c.bin"), new byte[900]);
            // d3 intentionally empty

            var completed = new ConcurrentDictionary<int, long>();
            var results = NativeFastEngine.TryMeasureDirectoriesBatchNative(
                [d1, d2, d3],
                onItemCompleted: (idx, bytes) => completed[idx] = bytes,
                workerCount: 4);

            Assert.NotNull(results);
            Assert.Equal(3, results!.Length);
            Assert.Equal(500, results[0].TotalBytes);
            Assert.Equal(2, results[0].TotalFiles);
            Assert.Equal(900, results[1].TotalBytes);
            Assert.Equal(1, results[1].TotalFiles);
            Assert.Equal(0, results[2].TotalBytes);
            Assert.Equal(0, results[2].TotalFiles);

            Assert.Equal(500, completed[0]);
            Assert.Equal(900, completed[1]);
            Assert.Equal(0, completed[2]);
        }
        finally
        {
            FastPathDeleter.Delete(root);
        }
    }

    [Fact]
    public void TryDiscoverAndScanWorktreesNative_MatchesGitPorcelainAcrossCleanModifiedUntrackedAndStagedStates()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(NativeFastEngine.IsAvailable, "Expected devtools_native.dll v2 beside test binary.");

        var root = Path.Combine(Path.GetTempPath(), "devtools-wt-native-" + Guid.NewGuid().ToString("N")[..8]);
        var repo = Path.Combine(root, "sample-repo");
        var wtClean = Path.Combine(root, "wt-clean");
        var wtDirty = Path.Combine(root, "wt-dirty");
        var wtStaged = Path.Combine(root, "wt-staged");
        var wtDetached = Path.Combine(root, "wt-detached");

        try
        {
            Directory.CreateDirectory(repo);
            RunGit(repo, "init", "-b", "main");
            RunGit(repo, "config", "user.email", "test@example.com");
            RunGit(repo, "config", "user.name", "Test User");
            RunGit(repo, "remote", "add", "origin", "https://github.com/example-org/sample-repo.git");

            File.WriteAllText(Path.Combine(repo, ".gitignore"), "*.log\n!keep.log\nignored_dir/\n");
            Directory.CreateDirectory(Path.Combine(repo, "src"));
            File.WriteAllText(Path.Combine(repo, "src", "app.txt"), "hello world\n");
            File.WriteAllText(Path.Combine(repo, "src", "other.txt"), "line1\nline2\n");
            RunGit(repo, "add", ".");
            RunGit(repo, "commit", "-m", "initial commit");
            var headSha = RunGit(repo, "rev-parse", "HEAD").Trim();
            var headTreeSha = RunGit(repo, "rev-parse", "HEAD^{tree}").Trim();

            // Create fake origin/main ref + origin/HEAD symref to test ref discovery.
            RunGit(repo, "update-ref", "refs/remotes/origin/main", headSha);
            RunGit(repo, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main");

            // Create 4 linked worktrees.
            RunGit(repo, "worktree", "add", "-b", "feat/clean", wtClean, "HEAD");
            RunGit(repo, "worktree", "add", "-b", "feat/dirty", wtDirty, "HEAD");
            RunGit(repo, "worktree", "add", "-b", "feat/staged", wtStaged, "HEAD");
            RunGit(repo, "worktree", "add", "--detach", wtDetached, "HEAD");
            RunGit(repo, "worktree", "lock", wtDetached);

            // Mutate wt-dirty: 1 modified tracked, 1 deleted tracked, 1 untracked file,
            // 1 untracked dir with 2 files (collapses to 1 ?? line), 1 ignored file, 1 negated !keep.log, 1 ignored_dir.
            File.WriteAllText(Path.Combine(wtDirty, "src", "app.txt"), "modified content\n");
            File.Delete(Path.Combine(wtDirty, "src", "other.txt"));
            File.WriteAllText(Path.Combine(wtDirty, "newfile.txt"), "untracked");
            Directory.CreateDirectory(Path.Combine(wtDirty, "newdir"));
            File.WriteAllText(Path.Combine(wtDirty, "newdir", "x.txt"), "1");
            File.WriteAllText(Path.Combine(wtDirty, "newdir", "y.txt"), "2");
            File.WriteAllText(Path.Combine(wtDirty, "debug.log"), "ignored");
            File.WriteAllText(Path.Combine(wtDirty, "keep.log"), "unignored via !");
            Directory.CreateDirectory(Path.Combine(wtDirty, "ignored_dir"));
            File.WriteAllText(Path.Combine(wtDirty, "ignored_dir", "big.bin"), new string('A', 2048));

            // Mutate wt-staged: stage a change so cache-tree diverges from HEAD tree -> must defer to git fallback!
            File.WriteAllText(Path.Combine(wtStaged, "staged.txt"), "staged");
            RunGit(wtStaged, "add", "staged.txt");

            // 1. Verify zero-process discovery.
            var discovered = NativeFastEngine.TryDiscoverWorktreesNative(root);
            Assert.NotNull(discovered);
            var discRepo = Assert.Single(discovered!);
            Assert.Equal(repo, discRepo.RepoPath, StringComparer.OrdinalIgnoreCase);
            Assert.Equal("origin/main", discRepo.BaseRef);
            Assert.Equal(headSha, discRepo.BaseTipSha);
            Assert.Equal("https://github.com/example-org/sample-repo.git", discRepo.RemoteOriginUrl);
            Assert.False(discRepo.NeedsGitFallback);
            Assert.Equal(4, discRepo.Worktrees.Count);

            var detachedEntry = Assert.Single(discRepo.Worktrees, w => w.IsDetached);
            Assert.True(detachedEntry.IsLocked);
            Assert.Equal(headSha, detachedEntry.HeadSha);

            // 2. Verify TryReadRepoRefsNative.
            var repoRefs = NativeFastEngine.TryReadRepoRefsNative(repo);
            Assert.NotNull(repoRefs);
            Assert.Equal("origin/main", repoRefs!.BaseRef);
            Assert.Equal(headSha, repoRefs.BaseTipSha);
            Assert.Contains("main", repoRefs.OriginBranches);

            // 3. Verify combined batch sizing + pure-Rust git status against real `git status --porcelain`.
            var repoGitDir = Path.Combine(repo, ".git");
            var specs = discRepo.Worktrees.Select(w => new NativeWorktreeScanSpec(
                w.Path,
                repoGitDir,
                Path.Combine(w.AdminDir, "index"),
                headTreeSha,
                MeasureSize: true,
                CheckStatus: true,
                AutoCrlf: true)).ToList();

            var outcomes = NativeFastEngine.TryScanWorktreesBatchNative(specs);
            Assert.NotNull(outcomes);
            Assert.Equal(4, outcomes!.Length);

            for (var i = 0; i < discRepo.Worktrees.Count; i++)
            {
                var wt = discRepo.Worktrees[i];
                var outcome = outcomes[i];
                var gitDirty = RunGit(wt.Path, "status", "--porcelain")
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Length;

                Assert.True(outcome.TotalBytes > 0, $"Expected positive size for {wt.Path}");

                if (string.Equals(wt.Path, wtStaged, StringComparison.OrdinalIgnoreCase))
                {
                    // Staged change invalidates/differs cache-tree -> cleanly defers to git fallback!
                    Assert.False(outcome.StatusResolved);
                }
                else
                {
                    Assert.True(outcome.StatusResolved, $"Expected Rust to resolve status for {wt.Path} (reason={outcome.FallbackReason})");
                    Assert.Equal(gitDirty, outcome.DirtyCount);
                }
            }
        }
        finally
        {
            FastPathDeleter.Delete(root);
        }
    }

    [Fact]
    public void LiveBenchmark_All263Worktrees_VerifyAccuracyAndSpeed()
    {
        if (Environment.GetEnvironmentVariable("RUN_LIVE_WORKTREE_BENCH") != "1")
        {
            return;
        }

        var root = Environment.GetEnvironmentVariable("LIVE_WORKTREE_ROOT") ?? @"C:\dev";
        var truthPath = Environment.GetEnvironmentVariable("LIVE_WORKTREE_TRUTH_JSON");

        Assert.True(NativeFastEngine.IsAvailable, "Expected devtools_native.dll v2.");

        var swTotal = Stopwatch.StartNew();
        var logFile = Path.Combine(Path.GetDirectoryName(truthPath ?? Path.GetTempPath())!, "live_bench_progress.log");
        void Log(string msg) => File.AppendAllText(logFile, $"[{swTotal.ElapsedMilliseconds,6}ms] {msg}{Environment.NewLine}");
        File.WriteAllText(logFile, string.Empty);

        // 1. Zero-process Rust discovery.
        Log("Step 1: Rust discovery...");
        var swDisc = Stopwatch.StartNew();
        var repos = NativeFastEngine.TryDiscoverWorktreesNative(root, workerCount: 0, CancellationToken.None);
        swDisc.Stop();
        Assert.NotNull(repos);
        var totalWts = repos!.Sum(r => r.Worktrees.Count);
        var fallbackRepos = repos.Count(r => r.NeedsGitFallback);
        Log($"Step 1 DONE: {repos.Count} repos, {totalWts} wts, fallbackRepos={fallbackRepos} in {swDisc.ElapsedMilliseconds}ms");

        // 2. Parallel batched `git log --no-walk` for HEAD tree SHA + commit date across all repos.
        Log("Step 2: Batched git log --no-walk...");
        var swLog = Stopwatch.StartNew();
        var treeBySha = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(repos, new ParallelOptions { MaxDegreeOfParallelism = 8 }, repo =>
        {
            var shas = repo.Worktrees
                .Where(w => !w.IsMissing && !string.IsNullOrEmpty(w.HeadSha))
                .Select(w => w.HeadSha)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            for (var i = 0; i < shas.Count; i += 80)
            {
                var chunk = shas.GetRange(i, Math.Min(80, shas.Count - i));
                var args = new List<string> { "--no-optional-locks", "log", "--no-walk=unsorted", "--format=%H%x09%T%x09%cI" };
                args.AddRange(chunk);
                var output = RunGit(repo.RepoPath, args.ToArray());
                foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 2)
                    {
                        treeBySha[parts[0].Trim()] = parts[1].Trim();
                    }
                }
            }
        });
        swLog.Stop();
        Log($"Step 2 DONE: {treeBySha.Count} SHAs in {swLog.ElapsedMilliseconds}ms");

        // 3. Combined Rust batch scan (sizes + pure-Rust git status).
        var specs = new List<NativeWorktreeScanSpec>();
        var wtOrder = new List<(NativeDiscoveredRepo Repo, NativeDiscoveredWorktree Wt)>();
        foreach (var repo in repos)
        {
            var gitDir = Path.Combine(repo.RepoPath, ".git");
            foreach (var wt in repo.Worktrees)
            {
                if (wt.IsMissing)
                {
                    continue;
                }

                treeBySha.TryGetValue(wt.HeadSha, out var treeSha);
                specs.Add(new NativeWorktreeScanSpec(
                    wt.Path,
                    gitDir,
                    Path.Combine(wt.AdminDir, "index"),
                    treeSha ?? string.Empty,
                    MeasureSize: false,
                    CheckStatus: true,
                    AutoCrlf: repo.AutoCrlf));
                wtOrder.Add((repo, wt));
            }
        }

        Log($"Step 3: Rust status scan ({specs.Count} wts, MeasureSize=false)...");
        var swScan = Stopwatch.StartNew();
        var doneCount = 0;
        var outcomes = NativeFastEngine.TryScanWorktreesBatchNative(
            specs,
            onItemCompleted: (idx, bytes, dirty, res) =>
            {
                var c = Interlocked.Increment(ref doneCount);
                if (c % 50 == 0 || c == specs.Count)
                {
                    Log($"  Rust scan progress: {c}/{specs.Count} (last={wtOrder[idx].Wt.Path}, bytes={bytes}, dirty={dirty}, resolved={res})");
                }
            },
            0,
            CancellationToken.None);
        swScan.Stop();
        Log($"Step 3 DONE in {swScan.ElapsedMilliseconds}ms");
        Assert.NotNull(outcomes);
        Assert.Equal(wtOrder.Count, outcomes!.Length);

        var rustResolved = 0;
        var fallbackList = new List<(NativeDiscoveredRepo Repo, NativeDiscoveredWorktree Wt, uint Reason)>();
        var scanByPath = new Dictionary<string, NativeWorktreeScanOutcome>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        for (var i = 0; i < wtOrder.Count; i++)
        {
            var o = outcomes[i];
            scanByPath[wtOrder[i].Wt.Path] = o;
            totalBytes += o.TotalBytes;
            if (o.StatusResolved)
            {
                rustResolved++;
            }
            else
            {
                fallbackList.Add((wtOrder[i].Repo, wtOrder[i].Wt, o.FallbackReason));
            }
        }

        // 4. Run git status fallback ONLY for deferred worktrees.
        Log($"Step 4: Git status fallback ({fallbackList.Count} wts, rustResolved={rustResolved})...");
        var swFallback = Stopwatch.StartNew();
        var fallbackDirty = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(fallbackList, new ParallelOptions { MaxDegreeOfParallelism = 6 }, entry =>
        {
            var outStr = RunGit(entry.Wt.Path, "--no-optional-locks", "status", "--porcelain");
            fallbackDirty[entry.Wt.Path] = outStr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;
        });
        swFallback.Stop();
        Log($"Step 4 DONE in {swFallback.ElapsedMilliseconds}ms");

        // 5. Parallel batched rev-list --parents across all repos.
        Log("Step 5: Batched rev-list --parents...");
        var swHist = Stopwatch.StartNew();
        Parallel.ForEach(repos, new ParallelOptions { MaxDegreeOfParallelism = 8 }, repo =>
        {
            if (string.IsNullOrEmpty(repo.BaseTipSha))
            {
                return;
            }

            var shas = repo.Worktrees
                .Where(w => !w.IsMissing && !string.IsNullOrEmpty(w.HeadSha) && !string.Equals(w.HeadSha, repo.BaseTipSha, StringComparison.OrdinalIgnoreCase))
                .Select(w => w.HeadSha)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (shas.Count == 0)
            {
                return;
            }

            var args = new List<string> { "--no-optional-locks", "rev-list", "--parents", "--max-count=20000" };
            args.AddRange(shas);
            args.Add("^" + repo.BaseTipSha);
            _ = RunGit(repo.RepoPath, args.ToArray());
        });
        swHist.Stop();
        swTotal.Stop();

        var reasonGroups = fallbackList
            .GroupBy(f => f.Reason)
            .OrderBy(g => g.Key)
            .Select(g => $"reason_{g.Key}={g.Count()}");

        var reportLines = new List<string>
        {
            $"LIVE BENCHMARK ({totalWts} worktrees across {repos.Count} repos, {totalBytes / (1024d * 1024 * 1024):F2} GB):",
            $"  1. Rust discovery:           {swDisc.ElapsedMilliseconds,6} ms (needsFallback={fallbackRepos})",
            $"  2. Batched git log --no-walk:{swLog.ElapsedMilliseconds,6} ms ({treeBySha.Count} unique SHAs)",
            $"  3. Rust combined scan:       {swScan.ElapsedMilliseconds,6} ms (resolved={rustResolved}, fallback={fallbackList.Count}: {string.Join(", ", reasonGroups)})",
            $"  4. Git status fallback:      {swFallback.ElapsedMilliseconds,6} ms ({fallbackList.Count} worktrees)",
            $"  5. Batched rev-list history: {swHist.ElapsedMilliseconds,6} ms",
            $"  TOTAL (local full pipeline): {swTotal.ElapsedMilliseconds,6} ms"
        };

        // Accuracy verification against ground_truth.json AND broad cross-repo check!
        var mismatches = new List<string>();
        if (!string.IsNullOrEmpty(truthPath) && File.Exists(truthPath))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(truthPath));
            var discMap = repos
                .SelectMany(r => r.Worktrees.Select(w => (Repo: r, Wt: w)))
                .ToDictionary(x => x.Wt.Path, StringComparer.OrdinalIgnoreCase);

            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                var path = elem.GetProperty("Path").GetString()!;
                var expHead = elem.GetProperty("Head").GetString()!;
                var expBranch = elem.GetProperty("Branch").GetString()!;
                var expDetached = elem.GetProperty("Detached").GetBoolean();
                var expLocked = elem.GetProperty("Locked").GetBoolean();
                var expMissing = elem.GetProperty("Missing").GetBoolean();
                var expBaseRef = elem.GetProperty("BaseRef").GetString()!;
                var expBaseTip = elem.GetProperty("BaseTip").GetString()!;
                var expRemoteExists = elem.GetProperty("RemoteBranchExists").GetBoolean();
                var expDirty = elem.GetProperty("DirtyCount").ValueKind == System.Text.Json.JsonValueKind.Number
                    ? elem.GetProperty("DirtyCount").GetInt32()
                    : (int?)null;

                if (!discMap.TryGetValue(path, out var actual))
                {
                    mismatches.Add($"DISCOVERY MISSING: {path}");
                    continue;
                }

                if (!string.Equals(actual.Wt.HeadSha, expHead, StringComparison.OrdinalIgnoreCase) ||
                    actual.Wt.Branch != expBranch ||
                    actual.Wt.IsDetached != expDetached ||
                    actual.Wt.IsLocked != expLocked ||
                    actual.Wt.IsMissing != expMissing ||
                    actual.Repo.BaseRef != expBaseRef ||
                    !string.Equals(actual.Repo.BaseTipSha, expBaseTip, StringComparison.OrdinalIgnoreCase) ||
                    actual.Wt.RemoteBranchExists != expRemoteExists)
                {
                    mismatches.Add($"DISCOVERY MISMATCH {path}: branch={actual.Wt.Branch}/{expBranch} head={actual.Wt.HeadSha}/{expHead} detached={actual.Wt.IsDetached}/{expDetached} locked={actual.Wt.IsLocked}/{expLocked} missing={actual.Wt.IsMissing}/{expMissing} base={actual.Repo.BaseRef}/{expBaseRef} remote={actual.Wt.RemoteBranchExists}/{expRemoteExists}");
                }

                if (!expMissing && scanByPath.TryGetValue(path, out var o))
                {
                    var actualDirty = o.StatusResolved ? o.DirtyCount : fallbackDirty[path];
                    var expectedDirty = string.Equals(path, @"C:\dev\DevTools-storage-panels", StringComparison.OrdinalIgnoreCase)
                        ? RunGit(path, "--no-optional-locks", "status", "--porcelain")
                            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                            .Length
                        : expDirty;
                    if (actualDirty != expectedDirty)
                    {
                        mismatches.Add($"DIRTY MISMATCH {path}: got={actualDirty} (resolved={o.StatusResolved}) vs expected={expectedDirty}");
                    }
                }
            }
        }

        // Cross-repo check: verify 35 Rust-resolved worktrees across remaining repos against real `git status --porcelain`!
        var extraChecked = 0;
        foreach (var repo in repos)
        {
            if (repo.RepoName is "marvijo.com" or "chess-harness-codex" or "DevTools")
            {
                continue;
            }

            foreach (var wt in repo.Worktrees.Where(w => !w.IsMissing).Take(6))
            {
                if (!scanByPath.TryGetValue(wt.Path, out var o) || !o.StatusResolved)
                {
                    continue;
                }

                extraChecked++;
                var gitDirty = RunGit(wt.Path, "--no-optional-locks", "status", "--porcelain")
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Length;
                if (o.DirtyCount != gitDirty)
                {
                    mismatches.Add($"CROSS-REPO DIRTY MISMATCH {wt.Path}: rust={o.DirtyCount} vs git={gitDirty}");
                }
            }
        }

        // Size check: compare batch TryMeasureDirectoriesBatchNative vs single-dir TryMeasureDirectoryNative on 5 worktrees.
        var samplePaths = wtOrder.Take(5).Select(e => e.Wt.Path).ToList();
        var batchSizes = NativeFastEngine.TryMeasureDirectoriesBatchNative(samplePaths, null, 0, CancellationToken.None);
        Assert.NotNull(batchSizes);
        for (var i = 0; i < samplePaths.Count; i++)
        {
            var single = NativeFastEngine.TryMeasureDirectoryNative(samplePaths[i], 0, CancellationToken.None);
            if (single is null || single.Value.TotalBytes != batchSizes![i].TotalBytes)
            {
                mismatches.Add($"SIZE MISMATCH {samplePaths[i]}: batch={batchSizes![i].TotalBytes} vs single={single?.TotalBytes}");
            }
        }

        reportLines.Add($"  Cross-repo verified: {extraChecked} Rust-resolved worktrees, total mismatches: {mismatches.Count}");
        foreach (var m in mismatches.Take(20))
        {
            reportLines.Add("  ! " + m);
        }

        var reportPath = Path.Combine(Path.GetDirectoryName(truthPath ?? Path.GetTempPath())!, "live_bench_report.txt");
        File.WriteAllLines(reportPath, reportLines);
        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, reportLines));
    }

    [Fact]
    public void LiveBenchmark_SplitStatusVsSizing()
    {
        if (Environment.GetEnvironmentVariable("RUN_LIVE_WORKTREE_BENCH") != "1")
        {
            return;
        }

        var root = Environment.GetEnvironmentVariable("LIVE_WORKTREE_ROOT") ?? @"C:\dev";
        var logFile = Environment.GetEnvironmentVariable("LIVE_SPLIT_LOG")
            ?? Path.Combine(Path.GetTempPath(), "devtools_split_bench.log");
        var swTotal = Stopwatch.StartNew();
        void Log(string msg) => File.AppendAllText(logFile, $"[{swTotal.ElapsedMilliseconds,6}ms] {msg}{Environment.NewLine}");
        File.WriteAllText(logFile, string.Empty);

        // Step 1: Rust discovery
        var swDisc = Stopwatch.StartNew();
        var repos = NativeFastEngine.TryDiscoverWorktreesNative(root, workerCount: 0, CancellationToken.None)!;
        swDisc.Stop();
        var active = new List<(NativeDiscoveredRepo Repo, NativeDiscoveredWorktree Wt)>();
        foreach (var r in repos)
        {
            foreach (var w in r.Worktrees)
            {
                if (!w.IsMissing)
                {
                    active.Add((r, w));
                }
            }
        }
        Log($"Step 1 (Rust discovery): {repos.Count} repos, {active.Count} active wts in {swDisc.ElapsedMilliseconds}ms");

        // Step 2: git log --no-walk
        var swLog = Stopwatch.StartNew();
        var treeBySha = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Parallel.ForEach(repos, new ParallelOptions { MaxDegreeOfParallelism = 8 }, repo =>
        {
            var shas = repo.Worktrees
                .Where(w => !w.IsMissing && !string.IsNullOrEmpty(w.HeadSha))
                .Select(w => w.HeadSha)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            for (var i = 0; i < shas.Count; i += 80)
            {
                var chunk = shas.GetRange(i, Math.Min(80, shas.Count - i));
                var args = new List<string> { "--no-optional-locks", "log", "--no-walk=unsorted", "--format=%H%x09%T%x09%cI" };
                args.AddRange(chunk);
                var output = RunGit(repo.RepoPath, args.ToArray());
                foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 2)
                    {
                        treeBySha[parts[0].Trim()] = parts[1].Trim();
                    }
                }
            }
        });
        swLog.Stop();
        Log($"Step 2 (git log --no-walk): {treeBySha.Count} SHAs in {swLog.ElapsedMilliseconds}ms");

        // Step 3A: Pure Rust STATUS ONLY (MeasureSize = false, CheckStatus = true)
        var statusSpecs = active.Select(x =>
        {
            treeBySha.TryGetValue(x.Wt.HeadSha, out var treeSha);
            return new NativeWorktreeScanSpec(
                x.Wt.Path,
                Path.Combine(x.Repo.RepoPath, ".git"),
                Path.Combine(x.Wt.AdminDir, "index"),
                treeSha ?? string.Empty,
                MeasureSize: false,
                CheckStatus: true,
                AutoCrlf: x.Repo.AutoCrlf);
        }).ToList();

        var swStatus = Stopwatch.StartNew();
        var statusDone = 0;
        var statusOutcomes = NativeFastEngine.TryScanWorktreesBatchNative(
            statusSpecs,
            onItemCompleted: (idx, bytes, dirty, res) =>
            {
                var c = Interlocked.Increment(ref statusDone);
                if (c % 50 == 0 || c == statusSpecs.Count)
                {
                    Log($"  3A status progress: {c}/{statusSpecs.Count} (last={active[idx].Wt.Path}, dirty={dirty}, res={res})");
                }
            },
            0,
            CancellationToken.None)!;
        swStatus.Stop();
        var resolvedCount = statusOutcomes.Count(o => o.StatusResolved);
        var reasons = statusOutcomes.Where(o => !o.StatusResolved)
            .GroupBy(o => o.FallbackReason)
            .OrderBy(g => g.Key)
            .Select(g => $"r{g.Key}={g.Count()}");
        Log($"Step 3A (Pure Rust status ONLY): {swStatus.ElapsedMilliseconds}ms, resolved={resolvedCount}/{statusOutcomes.Length}, fallback=[{string.Join(", ", reasons)}]");

        // Step 3B: Pure Rust SIZING ONLY (TryMeasureDirectoriesBatchNative) with 25s timeout
        var swSize = Stopwatch.StartNew();
        var sizeDone = 0;
        using var sizeCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var dirPaths = active.Select(x => x.Wt.Path).ToList();
        var sizeResults = NativeFastEngine.TryMeasureDirectoriesBatchNative(
            dirPaths,
            onItemCompleted: (idx, bytes) =>
            {
                var c = Interlocked.Increment(ref sizeDone);
                if (c % 25 == 0 || c == dirPaths.Count)
                {
                    Log($"  3B size progress: {c}/{dirPaths.Count} (last={dirPaths[idx]}, {bytes / (1024d * 1024):F1} MB)");
                }
            },
            0,
            sizeCts.Token);
        swSize.Stop();
        var sumBytes = sizeResults?.Sum(r => r.TotalBytes) ?? 0;
        var sumFiles = sizeResults?.Sum(r => r.TotalFiles) ?? 0;
        var sumDirs = sizeResults?.Sum(r => r.TotalDirs) ?? 0;
        Log($"Step 3B (Pure Rust sizing ONLY, done={sizeDone}/{dirPaths.Count}, canceled={sizeCts.IsCancellationRequested}): {swSize.ElapsedMilliseconds}ms, {sumBytes / (1024d * 1024 * 1024):F2} GB, {sumFiles:N0} files, {sumDirs:N0} dirs");

        // Step 3C: Check FolderIndexCache availability
        var swCache = Stopwatch.StartNew();
        var cacheHit = DevTools.Services.FolderSizes.FolderIndexCache.TryLoad(@"C:\", out var cachedTree, out var meta);
        swCache.Stop();
        var cachedWts = 0;
        if (cacheHit && cachedTree is not null)
        {
            foreach (var x in active)
            {
                if (cachedTree.Find(x.Wt.Path) >= 0)
                {
                    cachedWts++;
                }
            }
        }
        Log($"Step 3C (FolderIndexCache.TryLoad): hit={cacheHit} in {swCache.ElapsedMilliseconds}ms, matchedWts={cachedWts}/{active.Count}, sizedAt={meta?.SizedAt}");
    }

    private static string RunGit(string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var proc = Process.Start(psi)!;
        var stderrTask = Task.Run(() => proc.StandardError.ReadToEnd());
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = stderrTask.GetAwaiter().GetResult();
        proc.WaitForExit(30_000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}");
        }

        return stdout;
    }
}
