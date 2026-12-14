using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using DevTools.Infrastructure;
using DevTools.Models;
using DevTools.Services.Native;

namespace DevTools.Services;

/// <summary>
/// Finds every git worktree under the repository root, works out whether each one's work is already merged,
/// and removes or prunes them one at a time on request.
/// </summary>
public sealed class WorktreeAnalyzer
{
    private static readonly int GitStatusFallbackConcurrency = Math.Clamp(Environment.ProcessorCount, 8, 16);
    private const int GitHistoryConcurrency = 12;
    private const int PatchComparisonCommitLimit = 300;
    private const int PatchComparisonBehindLimit = 500;
    private const int PatchComparisonTimeoutSeconds = 6;
    private const int RevListBatchMaxCommits = 20_000;
    private const int FetchTimeoutSeconds = 8;
    private static readonly TimeSpan FetchFreshnessWindow = TimeSpan.FromSeconds(120);
    private const long ProgressReportIntervalMs = 150;
    private readonly GitHubApiClient _gitHubApiClient;
    private readonly DiskUsageAnalyzer _diskUsageAnalyzer;

    public WorktreeAnalyzer(GitHubApiClient gitHubApiClient, DiskUsageAnalyzer diskUsageAnalyzer)
    {
        _gitHubApiClient = gitHubApiClient;
        _diskUsageAnalyzer = diskUsageAnalyzer;
    }

    public async Task<WorktreeSnapshot> CaptureAsync(IProgress<WorktreeProgress>? progress, CancellationToken cancellationToken)
    {
        var totalClock = Stopwatch.StartNew();
        var capturedAt = DateTimeOffset.Now;
        var rootPath = await Task.Run(ResolveRepositoryRootPath, cancellationToken);

        var discoveryClock = Stopwatch.StartNew();
        var repositories = await DiscoverRepositoriesAsync(rootPath, cancellationToken);
        discoveryClock.Stop();

        var items = repositories.SelectMany(repo => repo.Items).ToList();
        AppLog.Info(
            $"Worktree discovery: root '{rootPath}', {items.Count} worktrees across {repositories.Count} repositories in {discoveryClock.ElapsedMilliseconds} ms " +
            $"(engine={(NativeFastEngine.IsAvailable ? "Rust native" : "git fallback")}).");

        var lastProgressTick = Environment.TickCount64;
        var progressLock = new object();

        void ReportProgressThrottled(string statusText, bool force = false)
        {
            if (progress is null)
            {
                return;
            }

            if (!force)
            {
                var now = Environment.TickCount64;
                lock (progressLock)
                {
                    if (now - lastProgressTick < ProgressReportIntervalMs)
                    {
                        return;
                    }

                    lastProgressTick = now;
                }
            }
            else
            {
                lock (progressLock)
                {
                    lastProgressTick = Environment.TickCount64;
                }
            }

            progress.Report(new WorktreeProgress(statusText, items, false));
        }

        ReportProgressThrottled(
            $"Found {items.Count} worktrees in {repositories.Count} repositories. Scanning status, sizes, and origin...",
            force: true);

        if (items.Count == 0)
        {
            progress?.Report(new WorktreeProgress(
                $"Last worktree refresh: {capturedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss}.",
                items,
                true));
            return new WorktreeSnapshot(capturedAt, items, rootPath, repositories.Count, string.Empty);
        }

        var pullRequestLookup = new PullRequestLookup(_gitHubApiClient);

        // Apply missing worktrees and already-cached disk sizes immediately; mark uncached folders as measuring.
        foreach (var item in items)
        {
            if (item.IsMissing)
            {
                item.ApplySize(0);
            }
            else if (_diskUsageAnalyzer.TryFindNode(item.Path, out var cachedTree, out var cachedNode))
            {
                item.ApplySize(cachedTree!.GetTotalBytes(cachedNode));
            }
            else
            {
                item.SetMeasuringSize(true);
            }
        }

        // Launch ALL independent phases concurrently:
        // 1. Parallel `git fetch origin --prune --no-tags --quiet` (skipping recently fetched repos) + fast Rust ref reload.
        // 2. Batched `git log --no-walk --format=%H%x09%T%x09%cI` across all repositories (gives both HEAD tree SHA + lastCommitAt!).
        // 3. Per-repository batched GitHub GraphQL PR lookups (never blocking all repos on one global barrier).
        var fetchTasks = repositories.ToDictionary(
            repo => repo.Path,
            repo => FetchAndBuildContextAsync(repo, cancellationToken),
            StringComparer.OrdinalIgnoreCase);

        var commitMetaTasks = repositories.ToDictionary(
            repo => repo.Path,
            repo => LoadCommitMetadataBatchAsync(repo, cancellationToken),
            StringComparer.OrdinalIgnoreCase);

        var prTasksByRepo = StartPullRequestPreloads(repositories, pullRequestLookup, cancellationToken);

        // Wait for batched commit metadata first (~1s) so Rust gets exact HEAD tree SHAs for zero-spawn git status.
        var commitMetaByRepo = new Dictionary<string, Dictionary<string, CommitMetadata>>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in repositories)
        {
            commitMetaByRepo[repo.Path] = await commitMetaTasks[repo.Path];
        }

        // Overlap pure-Rust status scan WITH per-repo fetch + PR preload + git history analysis!
        // ComputeRepositoryAnalysesAsync does not depend on dirtyCounts; we merge dirtyCounts when applying verdicts.
        var scanClock = Stopwatch.StartNew();
        var statusScanTask = ScanAllWorktreesStatusAsync(
            repositories,
            commitMetaByRepo,
            ReportProgressThrottled,
            cancellationToken);

        var repoHistoryTasks = repositories.Select(async repo =>
        {
            var context = await fetchTasks[repo.Path];
            if (prTasksByRepo.TryGetValue(repo.Path, out var prTask))
            {
                await prTask;
            }

            var commitMeta = commitMetaByRepo[repo.Path];
            var analysisResults = await Task.Run(
                () => ComputeRepositoryAnalysesAsync(repo, context, commitMeta, pullRequestLookup, cancellationToken),
                cancellationToken);
            return (Repo: repo, Results: analysisResults);
        }).ToList();

        var (dirtyCounts, rustResolvedCount, gitFallbackCount) = await statusScanTask;
        scanClock.Stop();

        ReportProgressThrottled(
            $"Checked git status for {items.Count} worktrees ({rustResolvedCount} Rust native, {gitFallbackCount} git fallback). Finishing origin & history...",
            force: true);

        var completedCount = 0;
        while (repoHistoryTasks.Count > 0)
        {
            var finishedTask = await Task.WhenAny(repoHistoryTasks);
            repoHistoryTasks.Remove(finishedTask);
            var (_, results) = await finishedTask;

            // Apply analysis verdicts on the caller's SynchronizationContext (UI thread) as each repo finishes.
            foreach (var result in results)
            {
                int? dirtyCount = result.Item.IsMissing
                    ? null
                    : (dirtyCounts.TryGetValue(result.Item.Path, out var dc) ? dc : null);
                result.Item.ApplyAnalysis(
                    result.Verdict,
                    dirtyCount,
                    result.AheadCount,
                    result.LastCommitAt,
                    result.IsHeadOnAnyBranch);
                completedCount++;
            }

            ReportProgressThrottled($"Checked {completedCount} of {items.Count} worktrees.");
        }

        totalClock.Stop();
        AppLog.Info(
            $"Worktree scan completed: {items.Count} worktrees across {repositories.Count} repos in {totalClock.ElapsedMilliseconds} ms " +
            $"(discovery={discoveryClock.ElapsedMilliseconds} ms, statusScan={scanClock.ElapsedMilliseconds} ms, rustStatus={rustResolvedCount}, gitFallback={gitFallbackCount}).");

        var note = pullRequestLookup.FailureMessage is null
            ? string.Empty
            : $" Pull request status was unavailable ({pullRequestLookup.FailureMessage}), so only git history was used.";
        progress?.Report(new WorktreeProgress($"Last worktree refresh: {capturedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss}.{note}", items, true));
        return new WorktreeSnapshot(capturedAt, items, rootPath, repositories.Count, note);
    }

    /// <summary>
    /// Removes one worktree folder using the fast parallel native deleter (safe junction unlinking +
    /// POSIX semantics) followed by <c>git worktree prune</c>, falling back to <c>git worktree remove</c>
    /// if locked files remain. The branch stays unless explicitly requested and permitted by
    /// <see cref="WorktreeBulkPolicy"/>.
    /// </summary>
    public async Task<(bool Success, string Message)> RemoveAsync(
        WorktreeItem item,
        bool force,
        CancellationToken cancellationToken,
        bool deleteBranch = false,
        bool allowUnmergedBranchDelete = false,
        bool pruneImmediately = true)
    {
        if (item.IsAppManaged)
        {
            return (false, $"Refused to remove app-managed worktree {item.Path}.");
        }

        if (item.IsDirty && !force)
        {
            return (false, $"Refused to remove dirty worktree {item.Path} without explicit force approval.");
        }

        var clock = Stopwatch.StartNew();
        if (item.IsLocked)
        {
            await RunGitAsync(item.RepositoryPath, ["worktree", "unlock", item.Path], cancellationToken);
        }

        if (item.IsMissing || !Directory.Exists(item.Path))
        {
            if (pruneImmediately)
            {
                var prune = await RunGitAsync(item.RepositoryPath, ["worktree", "prune"], cancellationToken);
                if (prune.ExitCode != 0)
                {
                    return (false, $"Prune failed for {item.Path}: {prune.Error}");
                }
            }

            var branchNote = await TryDeleteWorktreeBranchAsync(item, deleteBranch, allowUnmergedBranchDelete, cancellationToken);
            return (true, $"Pruned the leftover record for {item.Path}.{branchNote}");
        }

        // Fast path: delete the folder using our multi-threaded Rust/native deleter (safely unlinks
        // junctions without recursing into targets), then prune git's worktree metadata.
        var deleteOutcome = await FastPathDeleter.DeleteAsync(item.Path, keepRoot: false, workerCount: 0, cancellationToken);
        if (deleteOutcome.RootRemoved || !Directory.Exists(item.Path))
        {
            if (pruneImmediately)
            {
                var prune = await RunGitAsync(item.RepositoryPath, ["worktree", "prune"], cancellationToken);
                if (prune.ExitCode != 0)
                {
                    AppLog.Info($"git worktree prune after fast delete returned {prune.ExitCode}: {prune.Error}");
                }
            }

            clock.Stop();
            var branchNote = await TryDeleteWorktreeBranchAsync(item, deleteBranch, allowUnmergedBranchDelete, cancellationToken);
            var engine = deleteOutcome.UsedNative ? "Rust native" : "parallel";
            AppLog.Info($"Fast worktree remove ({engine}) {item.Path}: {deleteOutcome.FilesDeleted:N0} files, {CleanupRules.FormatBytes(deleteOutcome.BytesFreed)} in {clock.ElapsedMilliseconds} ms.");
            return (true, $"Removed {item.Path} ({CleanupRules.FormatBytes(deleteOutcome.BytesFreed)}) in {clock.Elapsed.TotalSeconds:F2}s ({engine}).{branchNote}");
        }

        // Fallback to git worktree remove if any files remained locked.
        var arguments = new List<string> { "worktree", "remove" };
        if (force)
        {
            arguments.Add("--force");
        }

        arguments.Add(item.Path);
        var result = await RunGitAsync(item.RepositoryPath, arguments, cancellationToken, timeoutSeconds: 30);
        AppLog.Info($"git worktree remove fallback {(force ? "--force " : string.Empty)}{item.Path} => {result.ExitCode}. {result.Error}");
        if (result.ExitCode == 0)
        {
            var branchNote = await TryDeleteWorktreeBranchAsync(item, deleteBranch, allowUnmergedBranchDelete, cancellationToken);
            return (true, $"Removed worktree {item.Path}.{branchNote}");
        }

        return (false, $"Could not remove {item.Path}: {FirstLine(result.Error)}");
    }

    /// <summary>
    /// Removes multiple worktrees in parallel while enforcing <see cref="WorktreeBulkPolicy"/>.
    /// Unmerged/dirty/unsafe worktrees are refused unless <paramref name="explicitApprovalGranted"/> is true.
    /// </summary>
    public async Task<WorktreeBulkResult> RemoveBulkAsync(
        IReadOnlyList<WorktreeItem> selectedItems,
        bool explicitApprovalGranted,
        bool deleteBranches,
        bool allowUnmergedBranchDelete,
        IProgress<WorktreeBulkProgress>? progress,
        CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var uniqueItems = new List<WorktreeItem>(selectedItems.Count);
        var itemByPath = new Dictionary<string, WorktreeItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in selectedItems)
        {
            if (itemByPath.TryAdd(item.Path, item))
            {
                uniqueItems.Add(item);
            }
        }

        var plan = WorktreeBulkPolicy.Plan(uniqueItems.Select(item => item.ToBulkCandidate()));
        var targets = plan.GetApprovedTargets(explicitApprovalGranted)
            .Select(candidate => itemByPath[candidate.Path])
            .OrderByDescending(item => item.SizeBytes ?? 0)
            .ToList();

        var removed = new List<WorktreeItem>();
        var failed = new List<(WorktreeItem Item, string Error)>();
        var skippedUnsafe = explicitApprovalGranted
            ? new List<WorktreeItem>()
            : plan.ApprovalRequiredItems.Select(blocked => itemByPath[blocked.Item.Path]).ToList();
        long bytesFreed = 0;
        var completed = 0;
        var resultsLock = new object();
        var touchedRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var lockedTargets = targets.Where(item => item.IsLocked).ToList();
            if (lockedTargets.Count > 0)
            {
                await Task.WhenAll(lockedTargets.Select(item =>
                    RunGitAsync(item.RepositoryPath, ["worktree", "unlock", item.Path], cancellationToken)));
            }

            var missingTargets = new List<WorktreeItem>();
            var existingTargets = new List<WorktreeItem>();
            foreach (var item in targets)
            {
                if (item.IsMissing || !Directory.Exists(item.Path))
                {
                    missingTargets.Add(item);
                }
                else
                {
                    existingTargets.Add(item);
                }
            }

            foreach (var item in missingTargets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (resultsLock)
                {
                    removed.Add(item);
                    touchedRepos.Add(item.RepositoryPath);
                    completed++;
                    progress?.Report(new WorktreeBulkProgress(completed, targets.Count, bytesFreed, item.Path, item, Succeeded: true));
                }
            }

            if (existingTargets.Count > 0)
            {
                var existingPaths = existingTargets.Select(item => item.Path).ToList();
                var needsFallback = new List<(WorktreeItem Item, FastDeleteOutcome Outcome)>();
                var handled = new bool[existingTargets.Count];

                var batchOutcomes = await FastPathDeleter.DeleteBatchAsync(
                    existingPaths,
                    keepRoot: false,
                    onItemCompleted: (idx, outcome) =>
                    {
                        if ((uint)idx >= (uint)existingTargets.Count)
                        {
                            return;
                        }

                        var item = existingTargets[idx];
                        var gone = outcome.RootRemoved || !Directory.Exists(item.Path);
                        lock (resultsLock)
                        {
                            if (handled[idx])
                            {
                                return;
                            }

                            handled[idx] = true;
                            if (gone)
                            {
                                removed.Add(item);
                                bytesFreed += outcome.BytesFreed > 0 ? outcome.BytesFreed : (item.SizeBytes ?? 0);
                                touchedRepos.Add(item.RepositoryPath);
                                completed++;
                                progress?.Report(new WorktreeBulkProgress(completed, targets.Count, bytesFreed, item.Path, item, Succeeded: true));
                            }
                            else
                            {
                                needsFallback.Add((item, outcome));
                            }
                        }
                    },
                    workerCount: 0,
                    cancellationToken);

                for (var i = 0; i < existingTargets.Count && i < batchOutcomes.Length; i++)
                {
                    var item = existingTargets[i];
                    var outcome = batchOutcomes[i];
                    lock (resultsLock)
                    {
                        if (handled[i])
                        {
                            continue;
                        }

                        handled[i] = true;
                        var gone = outcome.RootRemoved || !Directory.Exists(item.Path);
                        if (gone)
                        {
                            removed.Add(item);
                            bytesFreed += outcome.BytesFreed > 0 ? outcome.BytesFreed : (item.SizeBytes ?? 0);
                            touchedRepos.Add(item.RepositoryPath);
                            completed++;
                            progress?.Report(new WorktreeBulkProgress(completed, targets.Count, bytesFreed, item.Path, item, Succeeded: true));
                        }
                        else if (!cancellationToken.IsCancellationRequested)
                        {
                            needsFallback.Add((item, outcome));
                        }
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (needsFallback.Count > 0)
                {
                    using var fallbackGate = new SemaphoreSlim(4, 4);
                    var fallbackTasks = needsFallback.Select(async entry =>
                    {
                        var (item, outcome) = entry;
                        await fallbackGate.WaitAsync(cancellationToken);
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var force = item.IsDirty && explicitApprovalGranted;
                            var arguments = new List<string> { "worktree", "remove" };
                            if (force)
                            {
                                arguments.Add("--force");
                            }

                            arguments.Add(item.Path);
                            var fallbackResult = await RunGitAsync(item.RepositoryPath, arguments, cancellationToken, timeoutSeconds: 30);
                            var fallbackGone = fallbackResult.ExitCode == 0 || !Directory.Exists(item.Path);

                            lock (resultsLock)
                            {
                                if (fallbackGone)
                                {
                                    removed.Add(item);
                                    bytesFreed += outcome.BytesFreed > 0 ? outcome.BytesFreed : (item.SizeBytes ?? 0);
                                    touchedRepos.Add(item.RepositoryPath);
                                    completed++;
                                    progress?.Report(new WorktreeBulkProgress(completed, targets.Count, bytesFreed, item.Path, item, Succeeded: true));
                                }
                                else
                                {
                                    var detail = string.IsNullOrWhiteSpace(fallbackResult.Error)
                                        ? $"{outcome.Skipped:N0} locked or protected item(s) remained."
                                        : FirstLine(fallbackResult.Error);
                                    failed.Add((item, $"Could not remove {item.Path}: {detail}"));
                                    completed++;
                                    progress?.Report(new WorktreeBulkProgress(completed, targets.Count, bytesFreed, item.Path, item, Succeeded: false));
                                }
                            }
                        }
                        finally
                        {
                            fallbackGate.Release();
                        }
                    });
                    await Task.WhenAll(fallbackTasks);
                }
            }
        }
        finally
        {
            List<string> reposToPrune;
            lock (resultsLock)
            {
                reposToPrune = touchedRepos.ToList();
            }

            if (reposToPrune.Count > 0)
            {
                await Task.WhenAll(reposToPrune.Select(repoPath =>
                    RunGitAsync(repoPath, ["worktree", "prune"], CancellationToken.None)));
            }
        }

        // Batch delete eligible local branches per repository after worktree prune.
        var branchesDeleted = 0;
        if (deleteBranches && removed.Count > 0)
        {
            var branchGroups = new Dictionary<(string RepoPath, bool UseForce), List<string>>();
            foreach (var item in removed)
            {
                var (allowed, useForce, _) = WorktreeBulkPolicy.EvaluateBranchDeletion(
                    item.ToBulkCandidate(),
                    deleteBranchesRequested: true,
                    allowUnmergedBranchDelete: allowUnmergedBranchDelete && explicitApprovalGranted);
                if (!allowed)
                {
                    continue;
                }

                var key = (item.RepositoryPath, useForce);
                if (!branchGroups.TryGetValue(key, out var list))
                {
                    list = [];
                    branchGroups[key] = list;
                }

                if (!list.Contains(item.Branch, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(item.Branch);
                }
            }

            var branchTasks = branchGroups.Select(async kvp =>
            {
                var (repoPath, useForce) = kvp.Key;
                var branches = kvp.Value;
                var flag = useForce ? "-D" : "-d";
                var deletedInGroup = 0;

                const int chunkSize = 50;
                for (var i = 0; i < branches.Count; i += chunkSize)
                {
                    var chunk = branches.GetRange(i, Math.Min(chunkSize, branches.Count - i));
                    var args = new List<string>(chunk.Count + 2) { "branch", flag };
                    args.AddRange(chunk);
                    var batchRes = await RunGitAsync(repoPath, args, CancellationToken.None);
                    if (batchRes.ExitCode == 0)
                    {
                        deletedInGroup += chunk.Count;
                    }
                    else
                    {
                        foreach (var branch in chunk)
                        {
                            var single = await RunGitAsync(repoPath, ["branch", flag, branch], CancellationToken.None);
                            if (single.ExitCode == 0)
                            {
                                deletedInGroup++;
                            }
                        }
                    }
                }

                return deletedInGroup;
            });

            var counts = await Task.WhenAll(branchTasks);
            branchesDeleted = counts.Sum();
        }

        clock.Stop();
        AppLog.Info(
            $"Bulk worktree remove finished: {removed.Count}/{targets.Count} removed ({CleanupRules.FormatBytes(bytesFreed)}), " +
            $"{failed.Count} failed, {branchesDeleted} branch(es) deleted in {clock.Elapsed.TotalSeconds:F2}s.");
        return new WorktreeBulkResult(removed, failed, skippedUnsafe, bytesFreed, branchesDeleted, clock.Elapsed);
    }

    private static async Task<string> TryDeleteWorktreeBranchAsync(
        WorktreeItem item,
        bool deleteBranch,
        bool allowUnmergedBranchDelete,
        CancellationToken cancellationToken)
    {
        var (allowed, useForce, _) = WorktreeBulkPolicy.EvaluateBranchDeletion(
            item.ToBulkCandidate(),
            deleteBranch,
            allowUnmergedBranchDelete);
        if (!allowed)
        {
            return string.Empty;
        }

        var flag = useForce ? "-D" : "-d";
        var res = await RunGitAsync(item.RepositoryPath, ["branch", flag, item.Branch], cancellationToken);
        return res.ExitCode == 0
            ? $" Deleted local branch '{item.Branch}'."
            : $" Local branch '{item.Branch}' was kept ({FirstLine(res.Error)}).";
    }

    /// <summary>Clears git's records of worktrees whose folders no longer exist, across every repository.</summary>
    public async Task<int> PruneAllAsync(CancellationToken cancellationToken)
    {
        var pruned = 0;
        foreach (var repositoryPath in EnumerateRepositoryPaths(ResolveRepositoryRootPath()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await RunGitAsync(repositoryPath, ["worktree", "prune", "--verbose"], cancellationToken);
            if (result.ExitCode == 0)
            {
                pruned += result.Lines.Concat(result.Error.Split('\n')).Count(line => line.Contains("Removing", StringComparison.OrdinalIgnoreCase));
            }
        }

        return pruned;
    }

    private async Task<List<RepositoryWorktrees>> DiscoverRepositoriesAsync(string rootPath, CancellationToken cancellationToken)
    {
        if (NativeFastEngine.IsAvailable)
        {
            var nativeRepos = await Task.Run(
                () => NativeFastEngine.TryDiscoverWorktreesNative(rootPath, workerCount: 0, cancellationToken),
                cancellationToken);
            if (nativeRepos is not null)
            {
                var result = new List<RepositoryWorktrees>(nativeRepos.Count);
                foreach (var repo in nativeRepos)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (repo.NeedsGitFallback)
                    {
                        var fallback = await DiscoverSingleRepositoryViaGitAsync(repo.RepoPath, cancellationToken);
                        if (fallback is not null)
                        {
                            result.Add(fallback);
                        }
                        continue;
                    }

                    if (repo.Worktrees.Count == 0)
                    {
                        continue;
                    }

                    var adminDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var items = new List<WorktreeItem>(repo.Worktrees.Count);
                    foreach (var entry in repo.Worktrees)
                    {
                        adminDirs[entry.Path] = entry.AdminDir;
                        items.Add(new WorktreeItem
                        {
                            RepositoryName = repo.RepoName,
                            RepositoryPath = repo.RepoPath,
                            Path = entry.Path,
                            Branch = entry.Branch,
                            HeadSha = entry.HeadSha,
                            IsDetached = entry.IsDetached,
                            IsLocked = entry.IsLocked,
                            IsMissing = entry.IsMissing
                        });
                    }

                    var parsedRemote = WorktreeGit.ParseGitHubRemote(repo.RemoteOriginUrl);
                    var ghRepo = parsedRemote is null ? null : new RepositoryDefinition(parsedRemote.Value.Owner, parsedRemote.Value.Name);

                    result.Add(new RepositoryWorktrees(
                        repo.RepoPath,
                        items,
                        adminDirs,
                        repo.AutoCrlf,
                        ghRepo,
                        repo.BaseRef,
                        repo.BaseTipSha,
                        repo.OriginBranches,
                        repo.AllRefShas));
                }

                return result;
            }
        }

        // Managed parallel fallback when native DLL is absent.
        var repositoryPaths = await Task.Run(() => EnumerateRepositoryPaths(rootPath), cancellationToken);
        using var gate = new SemaphoreSlim(8, 8);
        var tasks = repositoryPaths.Select(async repoPath =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await DiscoverSingleRepositoryViaGitAsync(repoPath, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        });

        var discovered = await Task.WhenAll(tasks);
        return discovered.Where(r => r is not null).Cast<RepositoryWorktrees>().ToList();
    }

    private static async Task<RepositoryWorktrees?> DiscoverSingleRepositoryViaGitAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        var listing = await RunGitAsync(repositoryPath, ["--no-optional-locks", "worktree", "list", "--porcelain"], cancellationToken);
        if (listing.ExitCode != 0)
        {
            return null;
        }

        var entries = WorktreeGit.ParseWorktreeList(listing.Lines);
        if (entries.Count < 2)
        {
            return null;
        }

        var repositoryItems = entries
            .Skip(1)
            .Select(entry => new WorktreeItem
            {
                RepositoryName = Path.GetFileName(repositoryPath),
                RepositoryPath = repositoryPath,
                Path = entry.Path,
                Branch = entry.Branch,
                HeadSha = entry.HeadSha,
                IsDetached = entry.IsDetached,
                IsLocked = entry.IsLocked,
                IsMissing = entry.IsPrunable || !Directory.Exists(entry.Path)
            })
            .ToList();

        var remoteUrl = await RunGitAsync(repositoryPath, ["--no-optional-locks", "remote", "get-url", "origin"], cancellationToken);
        var parsedRemote = remoteUrl.ExitCode == 0 ? WorktreeGit.ParseGitHubRemote(remoteUrl.Lines.FirstOrDefault()) : null;
        var ghRepo = parsedRemote is null ? null : new RepositoryDefinition(parsedRemote.Value.Owner, parsedRemote.Value.Name);

        return new RepositoryWorktrees(
            repositoryPath,
            repositoryItems,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            AutoCrlf: true,
            ghRepo,
            InitialBaseRef: string.Empty,
            InitialBaseTipSha: string.Empty,
            InitialOriginBranches: null,
            InitialAllRefShas: null);
    }

    private static async Task<Dictionary<string, CommitMetadata>> LoadCommitMetadataBatchAsync(
        RepositoryWorktrees repository,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, CommitMetadata>(StringComparer.OrdinalIgnoreCase);
        var uniqueShas = repository.Items
            .Where(item => !item.IsMissing && !string.IsNullOrWhiteSpace(item.HeadSha))
            .Select(item => item.HeadSha)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (uniqueShas.Count == 0)
        {
            return map;
        }

        const int chunkSize = 80;
        for (var i = 0; i < uniqueShas.Count; i += chunkSize)
        {
            var chunk = uniqueShas.GetRange(i, Math.Min(chunkSize, uniqueShas.Count - i));
            var args = new List<string>(chunk.Count + 4) { "--no-optional-locks", "log", "--no-walk=unsorted", "--format=%H%x09%T%x09%cI" };
            args.AddRange(chunk);

            var batchResult = await RunGitAsync(repository.Path, args, cancellationToken);
            if (batchResult.ExitCode == 0)
            {
                ParseCommitMetadataLines(batchResult.Lines, map);
            }
            else
            {
                // Fallback per SHA if one SHA in the chunk was invalid/dangling.
                foreach (var sha in chunk)
                {
                    var single = await RunGitAsync(repository.Path, ["--no-optional-locks", "log", "-1", "--format=%H%x09%T%x09%cI", sha], cancellationToken);
                    if (single.ExitCode == 0)
                    {
                        ParseCommitMetadataLines(single.Lines, map);
                    }
                }
            }
        }

        return map;
    }

    private static void ParseCommitMetadataLines(IReadOnlyList<string> lines, Dictionary<string, CommitMetadata> map)
    {
        foreach (var line in lines)
        {
            var parts = line.Split('\t');
            if (parts.Length < 3)
            {
                continue;
            }

            var sha = parts[0].Trim();
            var treeSha = parts[1].Trim();
            DateTimeOffset? commitDate = DateTimeOffset.TryParse(
                parts[2].Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed)
                ? parsed
                : null;

            if (!string.IsNullOrEmpty(sha))
            {
                map[sha] = new CommitMetadata(treeSha, commitDate);
            }
        }
    }

    private static Dictionary<string, Task> StartPullRequestPreloads(
        IReadOnlyList<RepositoryWorktrees> repositories,
        PullRequestLookup pullRequestLookup,
        CancellationToken cancellationToken)
    {
        var tasksByRepo = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
        var repoRequests = repositories
            .Where(repo => repo.GitHubRepository is not null)
            .Select(repo => (
                RepoPath: repo.Path,
                Repo: repo.GitHubRepository!,
                Branches: repo.Items
                    .Where(item => !item.IsMissing && !item.IsDetached && !string.IsNullOrWhiteSpace(item.Branch))
                    .Select(item => item.Branch)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()))
            .Where(entry => entry.Branches.Count > 0)
            .ToList();

        if (repoRequests.Count == 0)
        {
            return tasksByRepo;
        }

        // Probe the first repository so a missing token or outage fails once cleanly without firing N concurrent errors,
        // while allowing every subsequent repo's PR preload & history analysis to proceed independently as soon as ready.
        var first = repoRequests[0];
        var firstTask = pullRequestLookup.PreloadRepositoryAsync(first.Repo, first.Branches, cancellationToken);
        tasksByRepo[first.RepoPath] = firstTask;

        if (repoRequests.Count == 1)
        {
            return tasksByRepo;
        }

        var gate = new SemaphoreSlim(4, 4);
        var remaining = repoRequests.Count - 1;
        foreach (var entry in repoRequests.Skip(1))
        {
            var captured = entry;
            tasksByRepo[captured.RepoPath] = Task.Run(async () =>
            {
                try
                {
                    await firstTask;
                    if (pullRequestLookup.FailureMessage is not null)
                    {
                        return;
                    }

                    await gate.WaitAsync(cancellationToken);
                    try
                    {
                        if (pullRequestLookup.FailureMessage is null)
                        {
                            await pullRequestLookup.PreloadRepositoryAsync(captured.Repo, captured.Branches, cancellationToken);
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
                finally
                {
                    if (Interlocked.Decrement(ref remaining) == 0)
                    {
                        gate.Dispose();
                    }
                }
            }, cancellationToken);
        }

        return tasksByRepo;
    }

    /// <summary>
    /// Streams exact disk sizes for any active worktrees whose size is not yet cached, using ONE shared
    /// Rust work-stealing directory pool so the UI stays interactive while large folders are measured.
    /// </summary>
    public async Task MeasureSizesAsync(
        IReadOnlyList<WorktreeItem> items,
        Action<WorktreeItem, long?> onMeasured,
        CancellationToken cancellationToken)
    {
        var needMeasure = new List<WorktreeItem>();
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.IsMissing || item.SizeBytes is not null)
            {
                continue;
            }

            if (_diskUsageAnalyzer.TryFindNode(item.Path, out var cachedTree, out var cachedNode))
            {
                onMeasured(item, cachedTree!.GetTotalBytes(cachedNode));
            }
            else
            {
                needMeasure.Add(item);
            }
        }

        if (needMeasure.Count == 0)
        {
            return;
        }

        if (NativeFastEngine.IsAvailable)
        {
            var paths = needMeasure.Select(item => item.Path).ToList();
            var reported = new bool[needMeasure.Count];
            var batch = await Task.Run(
                () => NativeFastEngine.TryMeasureDirectoriesBatchNative(
                    paths,
                    onItemCompleted: (idx, bytes) =>
                    {
                        if ((uint)idx < (uint)needMeasure.Count)
                        {
                            reported[idx] = true;
                            onMeasured(needMeasure[idx], bytes);
                        }
                    },
                    workerCount: 0,
                    cancellationToken),
                cancellationToken);

            if (batch is not null && batch.Length == needMeasure.Count)
            {
                for (var i = 0; i < needMeasure.Count; i++)
                {
                    if (!reported[i])
                    {
                        onMeasured(needMeasure[i], batch[i].TotalBytes);
                    }
                }

                return;
            }
        }

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = needMeasure.Select(async item =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var bytes = await _diskUsageAnalyzer.MeasureDirectoryBytesAsync(item.Path, cancellationToken);
                onMeasured(item, bytes);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    private async Task<(Dictionary<string, int?> DirtyCounts, int RustResolved, int GitFallback)>
        ScanAllWorktreesStatusAsync(
            IReadOnlyList<RepositoryWorktrees> repositories,
            Dictionary<string, Dictionary<string, CommitMetadata>> commitMetaByRepo,
            Action<string, bool> reportProgress,
            CancellationToken cancellationToken)
    {
        var dirtyCounts = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        var activeWorktrees = new List<(WorktreeItem Item, RepositoryWorktrees Repo, string AdminDir, string HeadTreeSha)>();

        foreach (var repo in repositories)
        {
            var metaMap = commitMetaByRepo[repo.Path];
            foreach (var item in repo.Items)
            {
                if (item.IsMissing)
                {
                    continue;
                }

                repo.AdminDirsByWorktreePath.TryGetValue(item.Path, out var adminDir);
                var headTreeSha = metaMap.TryGetValue(item.HeadSha, out var cm) ? cm.TreeSha : string.Empty;
                activeWorktrees.Add((item, repo, adminDir ?? string.Empty, headTreeSha));
            }
        }

        if (activeWorktrees.Count == 0)
        {
            return (dirtyCounts, 0, 0);
        }

        var fallbackItems = new List<WorktreeItem>();
        var rustResolved = 0;

        if (NativeFastEngine.IsAvailable)
        {
            var specs = new List<NativeWorktreeScanSpec>(activeWorktrees.Count);
            foreach (var entry in activeWorktrees)
            {
                var repoGitDir = Path.Combine(entry.Repo.Path, ".git");
                var indexPath = !string.IsNullOrEmpty(entry.AdminDir)
                    ? Path.Combine(entry.AdminDir, "index")
                    : string.Empty;
                specs.Add(new NativeWorktreeScanSpec(
                    entry.Item.Path,
                    repoGitDir,
                    indexPath,
                    entry.HeadTreeSha,
                    MeasureSize: false,
                    CheckStatus: !string.IsNullOrEmpty(indexPath),
                    AutoCrlf: entry.Repo.AutoCrlf));
            }

            var scannedCount = 0;
            var totalActive = activeWorktrees.Count;
            var scanOutcomes = await Task.Run(
                () => NativeFastEngine.TryScanWorktreesBatchNative(
                    specs,
                    onItemCompleted: (idx, _, _, _) =>
                    {
                        var done = Interlocked.Increment(ref scannedCount);
                        reportProgress($"Checked status for {done} of {totalActive} worktrees (Rust native)...", false);
                    },
                    workerCount: 0,
                    cancellationToken),
                cancellationToken);

            if (scanOutcomes is not null && scanOutcomes.Length == activeWorktrees.Count)
            {
                for (var i = 0; i < activeWorktrees.Count; i++)
                {
                    var entry = activeWorktrees[i];
                    var outcome = scanOutcomes[i];
                    if (outcome.StatusResolved && outcome.DirtyCount >= 0)
                    {
                        dirtyCounts[entry.Item.Path] = outcome.DirtyCount;
                        rustResolved++;
                    }
                    else
                    {
                        fallbackItems.Add(entry.Item);
                    }
                }
            }
            else
            {
                fallbackItems.AddRange(activeWorktrees.Select(e => e.Item));
            }
        }
        else
        {
            fallbackItems.AddRange(activeWorktrees.Select(e => e.Item));
        }

        // Run parallel `git --no-optional-locks status --porcelain` ONLY for the worktrees Rust deferred
        // (staged changes, submodules, gitattributes filters, untracked junctions, or native unavailable).
        if (fallbackItems.Count > 0)
        {
            var fallbackDone = 0;
            var dirtyBag = new ConcurrentDictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
            using var gate = new SemaphoreSlim(GitStatusFallbackConcurrency, GitStatusFallbackConcurrency);
            var tasks = fallbackItems.Select(async item =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    var status = await RunGitAsync(item.Path, ["--no-optional-locks", "status", "--porcelain"], cancellationToken);
                    dirtyBag[item.Path] = status.ExitCode == 0
                        ? status.Lines.Count(line => !string.IsNullOrWhiteSpace(line))
                        : null;
                }
                finally
                {
                    gate.Release();
                    var done = Interlocked.Increment(ref fallbackDone);
                    reportProgress($"Verifying git status ({done} of {fallbackItems.Count} staged/edge worktrees)...", false);
                }
            });
            await Task.WhenAll(tasks);

            foreach (var (path, count) in dirtyBag)
            {
                dirtyCounts[path] = count;
            }
        }

        return (dirtyCounts, rustResolved, fallbackItems.Count);
    }

    private static async Task<List<ComputedWorktreeAnalysis>> ComputeRepositoryAnalysesAsync(
        RepositoryWorktrees repository,
        RepositoryContext context,
        Dictionary<string, CommitMetadata> commitMeta,
        PullRequestLookup pullRequestLookup,
        CancellationToken cancellationToken)
    {
        var results = new List<ComputedWorktreeAnalysis>(repository.Items.Count);
        var activeItems = repository.Items.Where(item => !item.IsMissing).ToList();

        // Missing worktrees need zero git history calls.
        foreach (var item in repository.Items.Where(item => item.IsMissing))
        {
            results.Add(new ComputedWorktreeAnalysis(
                item,
                WorktreeGit.Classify(true, item.IsDetached, item.HeadSha, context.BaseReference, context.BaseTipSha, null, null, null, false, []),
                null,
                null,
                null,
                true));
        }

        if (activeItems.Count == 0)
        {
            return results;
        }

        // Batch `containedIn` + `aheadCount` against `context.BaseReference` in ONE `git rev-list --parents` call!
        var baseHistoryBySha = await ComputeBatchedBaseHistoryAsync(context, activeItems, cancellationToken);

        // Precompute PR lists per item.
        var prsByItem = new Dictionary<string, IReadOnlyList<BranchPullRequest>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in activeItems)
        {
            prsByItem[item.Path] = item.IsDetached || context.GitHubRepository is null
                ? []
                : await pullRequestLookup.GetAsync(context.GitHubRepository, item.Branch, cancellationToken);
        }

        // Check secondary merged-PR base branches (e.g. release branches) ONLY for items not yet contained in baseReference.
        var containedInByPath = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in activeItems)
        {
            string? containedIn = null;
            if (!string.IsNullOrEmpty(context.BaseReference))
            {
                if (baseHistoryBySha.TryGetValue(item.HeadSha, out var hist) && hist.IsContainedInBase)
                {
                    containedIn = context.BaseReference;
                }
                else
                {
                    var extraCandidates = prsByItem[item.Path]
                        .Where(pr => pr.IsMerged && !string.IsNullOrWhiteSpace(pr.BaseBranch))
                        .Select(pr => $"origin/{pr.BaseBranch}")
                        .Where(cand => !string.Equals(cand, context.BaseReference, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    foreach (var candidate in extraCandidates)
                    {
                        var ancestor = await RunGitAsync(context.Path, ["--no-optional-locks", "merge-base", "--is-ancestor", item.HeadSha, candidate], cancellationToken);
                        if (ancestor.ExitCode == 0)
                        {
                            containedIn = candidate;
                            break;
                        }
                    }
                }
            }

            containedInByPath[item.Path] = containedIn;
        }

        // Run `git cherry` ONLY for unique SHAs where WorktreeGit.Classify actually consults uniqueCommitCount!
        var cherryNeededShas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(context.BaseReference))
        {
            foreach (var item in activeItems)
            {
                if (containedInByPath[item.Path] is not null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(context.BaseTipSha) &&
                    string.Equals(item.HeadSha, context.BaseTipSha, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var aheadCount = baseHistoryBySha.TryGetValue(item.HeadSha, out var h) ? h.AheadCount : null;
                if (aheadCount is not (> 0 and <= PatchComparisonCommitLimit))
                {
                    continue;
                }

                // If a merged PR already matches HeadSha, Classify returns Merged before checking uniqueCommitCount!
                var mergedAtHead = prsByItem[item.Path].Any(pr =>
                    pr.IsMerged &&
                    !string.IsNullOrEmpty(pr.HeadSha) &&
                    string.Equals(pr.HeadSha, item.HeadSha, StringComparison.OrdinalIgnoreCase));
                if (mergedAtHead)
                {
                    continue;
                }

                cherryNeededShas.Add(item.HeadSha);
            }
        }

        var uniqueCountBySha = new ConcurrentDictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        var cherryWorkTask = cherryNeededShas.Count == 0
            ? Task.CompletedTask
            : Task.Run(async () =>
            {
                using var cherryGate = new SemaphoreSlim(GitHistoryConcurrency, GitHistoryConcurrency);
                var cherryTasks = cherryNeededShas.Select(async sha =>
                {
                    await cherryGate.WaitAsync(cancellationToken);
                    try
                    {
                        // `git cherry` hashes every upstream commit in merge-base..base, so a branch thousands of
                        // commits behind base (e.g. an old fork/detached worktree) can stall for minutes. Cap the
                        // behind distance first with a bounded `--max-count` probe (leaving uniqueCommitCount=null
                        // safely refuses to mark the worktree merged).
                        var behind = await RunGitAsync(
                            context.Path,
                            ["--no-optional-locks", "rev-list", "--count", $"--max-count={PatchComparisonBehindLimit + 1}", $"{sha}..{context.BaseReference}"],
                            cancellationToken,
                            timeoutSeconds: PatchComparisonTimeoutSeconds);
                        if (behind.ExitCode == 0 &&
                            int.TryParse(behind.Lines.FirstOrDefault(), out var behindCount) &&
                            behindCount > PatchComparisonBehindLimit)
                        {
                            AppLog.Info(
                                $"Skipped git cherry for {sha[..Math.Min(10, sha.Length)]} in {context.Path}: " +
                                $"more than {PatchComparisonBehindLimit} commits behind {context.BaseReference}.");
                            return;
                        }

                        var cherry = await RunGitAsync(
                            context.Path,
                            ["--no-optional-locks", "cherry", context.BaseReference, sha],
                            cancellationToken,
                            timeoutSeconds: PatchComparisonTimeoutSeconds);
                        uniqueCountBySha[sha] = cherry.ExitCode == 0
                            ? cherry.Lines.Count(line => line.StartsWith('+'))
                            : null;
                    }
                    finally
                    {
                        cherryGate.Release();
                    }
                });
                await Task.WhenAll(cherryTasks);
            }, cancellationToken);

        // Check detached `isHeadOnAnyBranch` concurrently with `git cherry` ONLY for detached worktrees not already contained in base or directly at a ref tip.
        var detachedCheckShas = activeItems
            .Where(item =>
                item.IsDetached &&
                containedInByPath[item.Path] is null &&
                (context.AllRefShas is null || !context.AllRefShas.Contains(item.HeadSha)))
            .Select(item => item.HeadSha)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var isHeadOnAnyBranchBySha = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var detachedWorkTask = detachedCheckShas.Count == 0
            ? Task.CompletedTask
            : Task.Run(async () =>
            {
                using var detachedGate = new SemaphoreSlim(GitHistoryConcurrency, GitHistoryConcurrency);
                var detachedTasks = detachedCheckShas.Select(async sha =>
                {
                    await detachedGate.WaitAsync(cancellationToken);
                    try
                    {
                        var containing = await RunGitAsync(
                            context.Path,
                            ["--no-optional-locks", "for-each-ref", "--count=1", "--contains", sha, "refs/heads", "refs/remotes"],
                            cancellationToken);
                        isHeadOnAnyBranchBySha[sha] = containing.ExitCode != 0 || containing.Lines.Any(line => !string.IsNullOrWhiteSpace(line));
                    }
                    finally
                    {
                        detachedGate.Release();
                    }
                });
                await Task.WhenAll(detachedTasks);
            }, cancellationToken);

        await Task.WhenAll(cherryWorkTask, detachedWorkTask);

        // Assemble final verdicts.
        foreach (var item in activeItems)
        {
            var containedIn = containedInByPath[item.Path];
            var aheadCount = baseHistoryBySha.TryGetValue(item.HeadSha, out var hist) ? hist.AheadCount : null;
            uniqueCountBySha.TryGetValue(item.HeadSha, out var uniqueCommitCount);

            var remoteBranchExists = false;
            if (!item.IsDetached && !string.IsNullOrWhiteSpace(item.Branch))
            {
                if (context.OriginBranches is not null)
                {
                    remoteBranchExists = context.OriginBranches.Contains(item.Branch);
                }
                else
                {
                    var remote = await RunGitAsync(context.Path, ["--no-optional-locks", "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{item.Branch}"], cancellationToken);
                    remoteBranchExists = remote.ExitCode == 0;
                }
            }

            var isHeadOnAnyBranch = true;
            if (item.IsDetached)
            {
                if (containedIn is not null || (context.AllRefShas is not null && context.AllRefShas.Contains(item.HeadSha)))
                {
                    isHeadOnAnyBranch = true;
                }
                else if (isHeadOnAnyBranchBySha.TryGetValue(item.HeadSha, out var foundOnBranch))
                {
                    isHeadOnAnyBranch = foundOnBranch;
                }
            }

            var lastCommitAt = commitMeta.TryGetValue(item.HeadSha, out var cm) ? cm.CommitDate : null;

            var verdict = WorktreeGit.Classify(
                false,
                item.IsDetached,
                item.HeadSha,
                context.BaseReference,
                context.BaseTipSha,
                containedIn,
                aheadCount,
                uniqueCommitCount,
                remoteBranchExists,
                prsByItem[item.Path]);

            results.Add(new ComputedWorktreeAnalysis(item, verdict, null, aheadCount, lastCommitAt, isHeadOnAnyBranch));
        }

        return results;
    }

    /// <summary>
    /// Computes both <c>merge-base --is-ancestor</c> and <c>rev-list --count base..sha</c> for every unique worktree SHA
    /// in a repository using ONE <c>git rev-list --parents</c> invocation and an in-memory DAG BFS (mathematically identical).
    /// Falls back cleanly to per-SHA git commands if truncated or if any SHA fails.
    /// </summary>
    internal static async Task<Dictionary<string, BaseHistoryResult>> ComputeBatchedBaseHistoryAsync(
        RepositoryContext context,
        IReadOnlyList<WorktreeItem> activeItems,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, BaseHistoryResult>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(context.BaseReference))
        {
            return results;
        }

        var uniqueShas = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in activeItems)
        {
            if (string.IsNullOrWhiteSpace(item.HeadSha) || !seen.Add(item.HeadSha))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(context.BaseTipSha) &&
                string.Equals(item.HeadSha, context.BaseTipSha, StringComparison.OrdinalIgnoreCase))
            {
                results[item.HeadSha] = new BaseHistoryResult(IsContainedInBase: true, AheadCount: 0);
            }
            else
            {
                uniqueShas.Add(item.HeadSha);
            }
        }

        if (uniqueShas.Count == 0)
        {
            return results;
        }

        var excludeSpec = !string.IsNullOrEmpty(context.BaseTipSha) ? $"^{context.BaseTipSha}" : $"^{context.BaseReference}";
        const int maxShasPerCall = 300;
        var unresolved = new List<string>();

        for (var i = 0; i < uniqueShas.Count; i += maxShasPerCall)
        {
            var chunk = uniqueShas.GetRange(i, Math.Min(maxShasPerCall, uniqueShas.Count - i));
            var args = new List<string>(chunk.Count + 5)
            {
                "--no-optional-locks",
                "rev-list",
                "--parents",
                $"--max-count={RevListBatchMaxCommits}"
            };
            args.AddRange(chunk);
            args.Add(excludeSpec);

            var revList = await RunGitAsync(context.Path, args, cancellationToken);
            if (revList.ExitCode == 0 && revList.Lines.Count < RevListBatchMaxCommits)
            {
                var parentsByCommit = ParseRevListParents(revList.Lines);
                foreach (var sha in chunk)
                {
                    if (!parentsByCommit.ContainsKey(sha))
                    {
                        results[sha] = new BaseHistoryResult(IsContainedInBase: true, AheadCount: 0);
                    }
                    else
                    {
                        var aheadCount = CountReachableInGraph(sha, parentsByCommit);
                        results[sha] = new BaseHistoryResult(IsContainedInBase: false, AheadCount: aheadCount);
                    }
                }
            }
            else
            {
                unresolved.AddRange(chunk);
            }
        }

        if (unresolved.Count > 0)
        {
            var fallbackBag = new ConcurrentDictionary<string, BaseHistoryResult>(StringComparer.OrdinalIgnoreCase);
            using var gate = new SemaphoreSlim(GitHistoryConcurrency, GitHistoryConcurrency);
            var tasks = unresolved.Select(async sha =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    var ancestor = await RunGitAsync(context.Path, ["--no-optional-locks", "merge-base", "--is-ancestor", sha, context.BaseReference], cancellationToken);
                    var isContained = ancestor.ExitCode == 0;
                    int? aheadCount = null;
                    if (isContained)
                    {
                        aheadCount = 0;
                    }
                    else
                    {
                        var ahead = await RunGitAsync(context.Path, ["--no-optional-locks", "rev-list", "--count", $"{context.BaseReference}..{sha}"], cancellationToken);
                        if (ahead.ExitCode == 0 && int.TryParse(ahead.Lines.FirstOrDefault(), out var parsed))
                        {
                            aheadCount = parsed;
                        }
                    }

                    fallbackBag[sha] = new BaseHistoryResult(isContained, aheadCount);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(tasks);
            foreach (var (sha, hist) in fallbackBag)
            {
                results[sha] = hist;
            }
        }

        return results;
    }

    internal static Dictionary<string, string[]> ParseRevListParents(IReadOnlyList<string> lines)
    {
        var map = new Dictionary<string, string[]>(lines.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            if (parts.Length == 1)
            {
                map[parts[0]] = [];
            }
            else
            {
                var parents = new string[parts.Length - 1];
                Array.Copy(parts, 1, parents, 0, parents.Length);
                map[parts[0]] = parents;
            }
        }

        return map;
    }

    internal static int CountReachableInGraph(string startSha, Dictionary<string, string[]> parentsByCommit)
    {
        if (!parentsByCommit.ContainsKey(startSha))
        {
            return 0;
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(startSha);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!parentsByCommit.TryGetValue(cur, out var parents) || !visited.Add(cur))
            {
                continue;
            }

            foreach (var parent in parents)
            {
                if (parentsByCommit.ContainsKey(parent) && !visited.Contains(parent))
                {
                    stack.Push(parent);
                }
            }
        }

        return visited.Count;
    }

    private static bool IsFetchHeadFresh(string repositoryPath)
    {
        try
        {
            var fetchHead = Path.Combine(repositoryPath, ".git", "FETCH_HEAD");
            if (!File.Exists(fetchHead))
            {
                return false;
            }

            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(fetchHead);
            return age >= TimeSpan.Zero && age < FetchFreshnessWindow;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<RepositoryContext> FetchAndBuildContextAsync(RepositoryWorktrees repository, CancellationToken cancellationToken)
    {
        // Merged-or-not is judged against origin, so stale remote refs would only ever under-report merges.
        // Skip network fetch when .git/FETCH_HEAD is already fresh (< 120s) so back-to-back refreshes are instant;
        // otherwise fetch concurrently with --no-tags and a tight timeout (offline/VPN failures are safe to ignore).
        if (!IsFetchHeadFresh(repository.Path))
        {
            await RunGitAsync(repository.Path, ["fetch", "origin", "--prune", "--no-tags", "--quiet"], cancellationToken, timeoutSeconds: FetchTimeoutSeconds);
        }

        if (NativeFastEngine.IsAvailable)
        {
            var refreshed = await Task.Run(() => NativeFastEngine.TryReadRepoRefsNative(repository.Path), cancellationToken);
            if (refreshed is not null && !refreshed.NeedsGitFallback)
            {
                var parsedRemote = WorktreeGit.ParseGitHubRemote(refreshed.RemoteOriginUrl);
                var gitHubRepo = parsedRemote is null
                    ? repository.GitHubRepository
                    : new RepositoryDefinition(parsedRemote.Value.Owner, parsedRemote.Value.Name);

                return new RepositoryContext(
                    repository.Path,
                    refreshed.BaseRef,
                    refreshed.BaseTipSha,
                    gitHubRepo,
                    refreshed.OriginBranches,
                    refreshed.AllRefShas);
            }
        }

        return await BuildRepositoryContextViaGitAsync(repository.Path, cancellationToken);
    }

    private static async Task<RepositoryContext> BuildRepositoryContextViaGitAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        var baseReference = string.Empty;
        var head = await RunGitAsync(repositoryPath, ["--no-optional-locks", "symbolic-ref", "--quiet", "refs/remotes/origin/HEAD"], cancellationToken);
        if (head.ExitCode == 0 && head.Lines.FirstOrDefault() is { Length: > 0 } headReference)
        {
            baseReference = headReference.Replace("refs/remotes/", string.Empty, StringComparison.Ordinal);
        }
        else
        {
            foreach (var candidate in new[] { "origin/master", "origin/main" })
            {
                var verify = await RunGitAsync(repositoryPath, ["--no-optional-locks", "rev-parse", "--verify", "--quiet", candidate], cancellationToken);
                if (verify.ExitCode == 0)
                {
                    baseReference = candidate;
                    break;
                }
            }
        }

        var baseTipSha = string.Empty;
        if (!string.IsNullOrEmpty(baseReference))
        {
            var tip = await RunGitAsync(repositoryPath, ["--no-optional-locks", "rev-parse", baseReference], cancellationToken);
            baseTipSha = tip.ExitCode == 0 ? tip.Lines.FirstOrDefault() ?? string.Empty : string.Empty;
        }

        var remoteUrl = await RunGitAsync(repositoryPath, ["--no-optional-locks", "remote", "get-url", "origin"], cancellationToken);
        var parsedRemote = remoteUrl.ExitCode == 0 ? WorktreeGit.ParseGitHubRemote(remoteUrl.Lines.FirstOrDefault()) : null;
        var gitHubRepository = parsedRemote is null ? null : new RepositoryDefinition(parsedRemote.Value.Owner, parsedRemote.Value.Name);

        return new RepositoryContext(repositoryPath, baseReference, baseTipSha, gitHubRepository, OriginBranches: null, AllRefShas: null);
    }

    private static List<string> EnumerateRepositoryPaths(string rootPath)
    {
        if (!Directory.Exists(rootPath))
        {
            return [];
        }

        try
        {
            // Only main checkouts own worktrees. A linked worktree has a .git file, not a .git folder.
            return Directory.EnumerateDirectories(rootPath)
                .Where(path => Directory.Exists(Path.Combine(path, ".git")))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string ResolveRepositoryRootPath()
    {
        return RepositoryRootLocator.Resolve();
    }

    private static async Task<GitResult> RunGitAsync(string workingDirectory, IEnumerable<string> arguments, CancellationToken cancellationToken, int timeoutSeconds = 60)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // Never let git stop to ask for credentials: there is no console for it to ask on.
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return new GitResult(-1, [], "git could not be started.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                cancellationToken.ThrowIfCancellationRequested();
                return new GitResult(-1, [], $"git timed out after {timeoutSeconds} seconds.");
            }

            var output = await outputTask;
            var error = await errorTask;
            var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            return new GitResult(process.ExitCode, lines, error.Trim());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new GitResult(-1, [], ex.Message);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    private static string FirstLine(string text)
    {
        return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "git gave no reason.";
    }

    private sealed record GitResult(int ExitCode, IReadOnlyList<string> Lines, string Error);

    private sealed record CommitMetadata(string TreeSha, DateTimeOffset? CommitDate);

    internal readonly record struct BaseHistoryResult(bool IsContainedInBase, int? AheadCount);

    private sealed record ComputedWorktreeAnalysis(
        WorktreeItem Item,
        WorktreeVerdict Verdict,
        int? DirtyCount,
        int? AheadCount,
        DateTimeOffset? LastCommitAt,
        bool IsHeadOnAnyBranch);

    private sealed record RepositoryWorktrees(
        string Path,
        IReadOnlyList<WorktreeItem> Items,
        Dictionary<string, string> AdminDirsByWorktreePath,
        bool AutoCrlf,
        RepositoryDefinition? GitHubRepository,
        string InitialBaseRef,
        string InitialBaseTipSha,
        HashSet<string>? InitialOriginBranches,
        HashSet<string>? InitialAllRefShas);

    internal sealed record RepositoryContext(
        string Path,
        string BaseReference,
        string BaseTipSha,
        RepositoryDefinition? GitHubRepository,
        HashSet<string>? OriginBranches,
        HashSet<string>? AllRefShas);

    /// <summary>
    /// Looks up pull requests in batches per repository (via GitHub GraphQL), caches results in memory,
    /// and stops asking after the first failure so a missing token or outage costs one failed call.
    /// </summary>
    private sealed class PullRequestLookup(GitHubApiClient gitHubApiClient)
    {
        private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<BranchPullRequest>>> _repoCache =
            new(StringComparer.OrdinalIgnoreCase);

        public string? FailureMessage { get; private set; }

        public async Task PreloadRepositoryAsync(
            RepositoryDefinition repository,
            IReadOnlyList<string> branches,
            CancellationToken cancellationToken)
        {
            if (FailureMessage is not null || branches.Count == 0 || _repoCache.ContainsKey(repository.FullName))
            {
                return;
            }

            try
            {
                var map = await gitHubApiClient.GetPullRequestsForBranchesAsync(repository, branches, cancellationToken);
                _repoCache[repository.FullName] = map;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Error($"Batched pull request lookup failed for {repository.FullName}.", ex);
                FailureMessage ??= FirstLine(ex.Message);
            }
        }

        public async Task<IReadOnlyList<BranchPullRequest>> GetAsync(RepositoryDefinition repository, string branch, CancellationToken cancellationToken)
        {
            if (FailureMessage is not null || string.IsNullOrWhiteSpace(branch))
            {
                return [];
            }

            if (_repoCache.TryGetValue(repository.FullName, out var cachedMap))
            {
                return cachedMap.TryGetValue(branch, out var found) ? found : [];
            }

            try
            {
                return await gitHubApiClient.GetPullRequestsForBranchAsync(repository, branch, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Error($"Pull request lookup failed for {repository.FullName} {branch}.", ex);
                FailureMessage ??= FirstLine(ex.Message);
                return [];
            }
        }
    }
}

public sealed record WorktreeSnapshot(DateTimeOffset CapturedAt, IReadOnlyList<WorktreeItem> Items, string RootPath, int RepositoryCount, string Note);

public sealed record WorktreeProgress(string StatusText, IReadOnlyList<WorktreeItem> Items, bool IsCompleted);

public sealed record WorktreeBulkProgress(
    int Completed,
    int Total,
    long BytesFreed,
    string CurrentPath,
    WorktreeItem? CompletedItem = null,
    bool Succeeded = false);

public sealed record WorktreeBulkResult(
    IReadOnlyList<WorktreeItem> Removed,
    IReadOnlyList<(WorktreeItem Item, string Error)> Failed,
    IReadOnlyList<WorktreeItem> SkippedUnsafe,
    long BytesFreed,
    int BranchesDeleted,
    TimeSpan Elapsed);
