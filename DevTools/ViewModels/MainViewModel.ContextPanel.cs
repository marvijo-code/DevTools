using System.Collections.ObjectModel;
using DevTools.Infrastructure;
using DevTools.Models;
using DevTools.Services;
using DevTools.Services.FolderSizes;

namespace DevTools.ViewModels;

public sealed record StorageDriveSummaryItem(
    string RootPath,
    string Label,
    string FileSystem,
    double UsedPercent,
    string CapacityText);

public sealed partial class MainViewModel
{
    private double _leftPanelWidth = PanelLayoutCalculator.DefaultLeftPanelWidth;
    private double _rightPanelWidth = PanelLayoutCalculator.DefaultRightPanelWidth;

    private readonly ObservableCollection<StorageDriveSummaryItem> _storageDriveSummaries = [];
    private StorageContextSelection? _selectedStorageItem;
    private OpenPullRequestItem? _selectedOpenPullRequest;
    private WorktreeItem? _selectedWorktree;
    private ProjectCleanItem? _selectedProject;

    public ObservableCollection<StorageDriveSummaryItem> StorageDriveSummaries => _storageDriveSummaries;

    public bool HasStorageDriveSummaries => _storageDriveSummaries.Count > 0;

    internal void RefreshStorageDriveSummaries()
    {
        var drives = _diskUsageAnalyzer.GetCurrentDrives(FolderBrowserShowSystemFiles);
        var next = new List<StorageDriveSummaryItem>(drives.Count);
        foreach (var drive in drives)
        {
            double usedPercent = 0;
            string capacityText;
            if (drive.Space is { TotalBytes: > 0 } space)
            {
                usedPercent = Math.Clamp((double)space.UsedBytes * 100.0 / space.TotalBytes, 0, 100);
                capacityText = $"{ByteFormatter.Format(space.UsedBytes)} used / {ByteFormatter.Format(space.TotalBytes)} · {ByteFormatter.Format(space.FreeBytes)} free";
            }
            else
            {
                capacityText = string.IsNullOrWhiteSpace(drive.FileSystem) ? "Capacity unavailable" : drive.FileSystem;
            }

            next.Add(new StorageDriveSummaryItem(
                drive.RootPath,
                drive.FriendlyLabel,
                string.IsNullOrWhiteSpace(drive.FileSystem) ? "Local" : drive.FileSystem,
                usedPercent,
                capacityText));
        }

        if (_storageDriveSummaries.SequenceEqual(next))
        {
            return;
        }

        _storageDriveSummaries.Clear();
        foreach (var item in next)
        {
            _storageDriveSummaries.Add(item);
        }

        RaisePropertyChanged(nameof(HasStorageDriveSummaries));
    }

    public double LeftPanelWidth
    {
        get => _leftPanelWidth;
        private set => SetProperty(ref _leftPanelWidth, value);
    }

    public double RightPanelWidth
    {
        get => _rightPanelWidth;
        private set => SetProperty(ref _rightPanelWidth, value);
    }

    public void UpdatePanelWidths(double leftWidth, double rightWidth, bool persist)
    {
        var normalizedLeft = PanelLayoutCalculator.NormalizeLeftWidth(leftWidth);
        var normalizedRight = PanelLayoutCalculator.NormalizeRightWidth(rightWidth);
        var changed = Math.Abs(_leftPanelWidth - normalizedLeft) > 0.5 ||
                      Math.Abs(_rightPanelWidth - normalizedRight) > 0.5;
        LeftPanelWidth = normalizedLeft;
        RightPanelWidth = normalizedRight;
        if (persist && changed)
        {
            SaveSettings();
        }
    }

    public void RecordFolderAccess(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        FolderPriorityRanker.Shared.RecordAccess(path);
        RaisePropertyChanged(nameof(HotFoldersSummaryText));
        SaveSettings();
    }

    /// <summary>
    /// Only show the middle analysis banner once it holds concrete top-folder findings,
    /// avoiding a duplicate "Sizing folders..." line while the scan status is already shown.
    /// </summary>
    public bool ShowDiskUsageAnalysisBanner =>
        !string.IsNullOrWhiteSpace(_diskUsageAnalysis) &&
        _diskUsageAnalysis.StartsWith("Largest folders:", StringComparison.OrdinalIgnoreCase);

    // ---- Storage right-panel context ----

    public StorageContextSelection? SelectedStorageItem
    {
        get => _selectedStorageItem;
        private set
        {
            if (SetProperty(ref _selectedStorageItem, value))
            {
                RaisePropertyChanged(nameof(HasSelectedStorageItem));
                RaisePropertyChanged(nameof(HasNoSelectedStorageItem));
                if (_activeTab == MainContentTab.DiskUsage)
                {
                    RaisePropertyChanged(nameof(ContextPaneTitle));
                    RaisePropertyChanged(nameof(ContextPaneSubtitle));
                }
            }
        }
    }

    public bool HasSelectedStorageItem => _selectedStorageItem is not null;

    public bool HasNoSelectedStorageItem => _selectedStorageItem is null;

    public string StorageContextActiveFolderText =>
        string.IsNullOrWhiteSpace(_folderBrowserPath) ? "No folder selected yet." : _folderBrowserPath;

    public string HotFoldersSummaryText
    {
        get
        {
            var history = FolderPriorityRanker.Shared.ExportHistory();
            if (history.Count == 0)
            {
                return "Prioritizing user profile, Downloads, Desktop, Documents, AppData, and dev repos ahead of Windows system folders.";
            }

            var top = history
                .OrderByDescending(item => item.AccessCount)
                .ThenByDescending(item => item.LastAccessedUtc)
                .Take(4)
                .Select(item =>
                {
                    var label = Path.GetFileName(item.Path);
                    return $"{(string.IsNullOrEmpty(label) ? item.Path : label)} ({item.AccessCount}x)";
                });
            return "Hot folders sized first: " + string.Join(", ", top);
        }
    }

    public void SelectStorageEntry(DiskUsageEntry? entry)
    {
        if (entry is null)
        {
            SelectedStorageItem = null;
            return;
        }

        var path = entry.Path;
        var existsDir = Directory.Exists(path);
        var existsFile = !existsDir && File.Exists(path);
        var priority = FolderPriorityRanker.Shared.Classify(path);
        var secondary = BuildStorageSecondaryMetrics(path, entry.SizeBytes);

        if (existsDir)
        {
            RecordFolderAccess(path);
        }

        SelectedStorageItem = new StorageContextSelection
        {
            Title = entry.DisplayName,
            Path = path,
            Kind = existsFile ? "File" : (existsDir ? "Folder" : "Storage Item"),
            SizeText = entry.Usage,
            SecondaryMetricText = secondary,
            DetailText = entry.Note,
            PriorityText = existsDir ? StorageContextSelection.FormatPriorityLabel(priority) : string.Empty,
            CanOpenInExplorer = existsDir || existsFile,
            CanBrowseHere = existsDir,
            CanClearFolder = entry.CanClear,
            CanDeleteFile = existsFile,
            CanDeletePath = (existsFile || existsDir) && DiskUsageEntry.IsDeletablePath(path)
        };
    }

    public void SelectStorageFolderRow(FolderBrowserRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.Path))
        {
            SelectedStorageItem = null;
            return;
        }

        var path = row.Path;
        var existsDir = !row.IsFile && Directory.Exists(path);
        var existsFile = row.IsFile && row.CanDeleteFile && File.Exists(path);
        var priority = existsDir ? FolderPriorityRanker.Shared.Classify(path) : default;
        var secondary = BuildStorageSecondaryMetrics(path, row.SizeBytes ?? row.ScannedBytes);
        if (row.HasMeasuredShare && secondary.Length > 0)
        {
            secondary += $" - {row.SharePercent:F1}% of parent";
        }
        else if (row.HasMeasuredShare)
        {
            secondary = $"{row.SharePercent:F1}% of parent";
        }

        SelectedStorageItem = new StorageContextSelection
        {
            Title = row.Name,
            Path = path,
            Kind = row.IsFile ? "File" : "Folder",
            SizeText = row.SizeText,
            SecondaryMetricText = secondary,
            DetailText = row.DetailText,
            PriorityText = existsDir ? StorageContextSelection.FormatPriorityLabel(priority) : string.Empty,
            CanOpenInExplorer = existsDir || existsFile,
            CanBrowseHere = existsDir,
            CanClearFolder = existsDir && DiskUsageEntry.IsClearableDirectory(path),
            CanDeleteFile = existsFile,
            CanDeletePath = (existsFile || existsDir) && DiskUsageEntry.IsDeletablePath(path)
        };
    }

    public void SelectBiggestFile(BiggestFileEntry? file)
    {
        if (file is null)
        {
            SelectedStorageItem = null;
            return;
        }

        var exists = File.Exists(file.Path);
        SelectedStorageItem = new StorageContextSelection
        {
            Title = file.FileName,
            Path = file.Path,
            Kind = "Large File",
            SizeText = file.Usage,
            SecondaryMetricText = file.Note,
            DetailText = file.DirectoryPath,
            CanOpenInExplorer = exists || Directory.Exists(file.DirectoryPath),
            CanBrowseHere = Directory.Exists(file.DirectoryPath),
            CanClearFolder = false,
            CanDeleteFile = exists,
            CanDeletePath = exists
        };
    }

    public void SelectStoragePathContext(string? path, string kind)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var existsDir = Directory.Exists(path);
        var existsFile = !existsDir && File.Exists(path);
        long? measuredBytes = null;
        var detail = string.Empty;

        if (_diskUsageAnalyzer.TryFindNode(path, FolderBrowserUseAllocation, out var tree, out var node) && tree is not null)
        {
            measuredBytes = FolderBrowserUseAllocation
                ? (tree.GetAllocatedBytes(node) ?? tree.GetTotalBytes(node))
                : tree.GetTotalBytes(node);
            var files = tree.GetFileCount(node);
            detail = $"{files:N0} file(s) indexed by {tree.EngineName}.";
        }

        var title = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(title))
        {
            title = path;
        }

        var priority = existsDir ? FolderPriorityRanker.Shared.Classify(path) : default;
        SelectedStorageItem = new StorageContextSelection
        {
            Title = title,
            Path = path,
            Kind = kind,
            SizeText = measuredBytes is long bytes ? ByteFormatter.Format(bytes) : "Measuring...",
            SecondaryMetricText = BuildStorageSecondaryMetrics(path, measuredBytes),
            DetailText = detail,
            PriorityText = existsDir ? StorageContextSelection.FormatPriorityLabel(priority) : string.Empty,
            CanOpenInExplorer = existsDir || existsFile,
            CanBrowseHere = existsDir,
            CanClearFolder = existsDir && DiskUsageEntry.IsClearableDirectory(path),
            CanDeleteFile = existsFile,
            CanDeletePath = (existsFile || existsDir) && DiskUsageEntry.IsDeletablePath(path)
        };
        RaisePropertyChanged(nameof(StorageContextActiveFolderText));
    }

    private string BuildStorageSecondaryMetrics(string path, long? knownBytes)
    {
        var parts = new List<string>();
        if (_diskUsageAnalyzer.TryFindNode(path, preferAllocation: false, out var tree, out var node) && tree is not null)
        {
            var logical = tree.GetTotalBytes(node);
            var allocated = tree.GetAllocatedBytes(node);
            var files = tree.GetFileCount(node);
            if (files > 0)
            {
                parts.Add($"{files:N0} files");
            }

            if (allocated.HasValue && allocated.Value != logical)
            {
                parts.Add($"Logical {ByteFormatter.Format(logical)} / On disk {ByteFormatter.Format(allocated.Value)}");
            }

            var rootBytes = tree.GetTotalBytes(0);
            var basis = knownBytes ?? logical;
            if (rootBytes > 0 && basis > 0 && node != 0)
            {
                var share = Math.Min(100.0, (double)basis * 100.0 / rootBytes);
                if (share >= 0.1)
                {
                    parts.Add($"{share:F1}% of {tree.RootPath}");
                }
            }
        }

        return string.Join(" - ", parts);
    }

    // ---- Open Work right-panel context ----

    public OpenPullRequestItem? SelectedOpenPullRequest
    {
        get => _selectedOpenPullRequest;
        set
        {
            if (SetProperty(ref _selectedOpenPullRequest, value))
            {
                RaisePropertyChanged(nameof(HasSelectedOpenPullRequest));
                RaisePropertyChanged(nameof(HasNoSelectedOpenPullRequest));
                if (_activeTab == MainContentTab.OpenWork)
                {
                    RaisePropertyChanged(nameof(ContextPaneTitle));
                    RaisePropertyChanged(nameof(ContextPaneSubtitle));
                }
            }
        }
    }

    public bool HasSelectedOpenPullRequest => _selectedOpenPullRequest is not null;

    public bool HasNoSelectedOpenPullRequest => _selectedOpenPullRequest is null;

    public string OpenWorkBreakdownText
    {
        get
        {
            if (OpenPullRequests.Count == 0)
            {
                return _hasOpenWorkSnapshot ? "No open pull requests found." : "Refresh Open Work to inspect pull requests.";
            }

            var approved = OpenPullRequests.Count(item => item.ReviewState == PullRequestReviewState.Approved);
            var changes = OpenPullRequests.Count(item => item.ReviewState == PullRequestReviewState.ChangesRequested);
            var awaiting = OpenPullRequests.Count(item => item.ReviewState == PullRequestReviewState.AwaitingReview && !item.IsDraft);
            var drafts = OpenPullRequests.Count(item => item.IsDraft);
            return $"{approved} approved - {changes} changes requested - {awaiting} awaiting review - {drafts} draft";
        }
    }

    public void SelectOpenPullRequest(OpenPullRequestItem? item) => SelectedOpenPullRequest = item;

    public IReadOnlyList<OpenPullRequestItem> TopActionablePullRequestsPreview =>
        OpenPullRequests
            .OrderBy(static pr => pr.ReviewState == PullRequestReviewState.ChangesRequested ? 0
                : pr.ReviewState == PullRequestReviewState.Approved ? 1
                : pr.IsDraft ? 3 : 2)
            .Take(5)
            .ToArray();

    public bool HasTopActionablePullRequestsPreview => OpenPullRequests.Count > 0;

    // ---- Worktrees right-panel context ----

    public WorktreeItem? SelectedWorktree
    {
        get => _selectedWorktree;
        set
        {
            if (SetProperty(ref _selectedWorktree, value))
            {
                RaisePropertyChanged(nameof(HasSelectedWorktree));
                RaisePropertyChanged(nameof(HasNoSelectedWorktree));
                RaisePropertyChanged(nameof(SelectedWorktreeSafetyText));
                if (_activeTab == MainContentTab.Worktrees)
                {
                    RaisePropertyChanged(nameof(ContextPaneTitle));
                    RaisePropertyChanged(nameof(ContextPaneSubtitle));
                }
            }
        }
    }

    public bool HasSelectedWorktree => _selectedWorktree is not null;

    public bool HasNoSelectedWorktree => _selectedWorktree is null;

    public string SelectedWorktreeSafetyText => _selectedWorktree is null
        ? string.Empty
        : _selectedWorktree.IsSafeToRemove
            ? "Safe to remove: merged with no uncommitted files."
            : _selectedWorktree.IsAppManaged
                ? "Managed by the Claude app. Removal is blocked here."
                : _selectedWorktree.IsDirty
                    ? $"Contains {_selectedWorktree.DirtyCount} uncommitted file(s). Removal requires Force Remove."
                    : "Not proven merged. Check commits before removing.";

    public string WorktreesContextSummaryText
    {
        get
        {
            if (_allWorktrees.Count == 0)
            {
                return _hasWorktreeSnapshot ? "No extra worktrees found." : "Scan worktrees to see reclaimable space.";
            }

            var totalBytes = _allWorktrees.Sum(item => item.SizeBytes ?? 0);
            var safeCount = _allWorktrees.Count(item => item.IsSafeToRemove);
            var safeBytes = _allWorktrees.Where(item => item.IsSafeToRemove).Sum(item => item.SizeBytes ?? 0);
            var dirtyCount = _allWorktrees.Count(item => item.IsDirty);
            return $"{_allWorktrees.Count} total ({WorktreeItem.FormatBytes(totalBytes)}) - {safeCount} safe ({WorktreeItem.FormatBytes(safeBytes)}) - {dirtyCount} dirty";
        }
    }

    public void SelectWorktree(WorktreeItem? item) => SelectedWorktree = item;

    public IReadOnlyList<WorktreeItem> TopWorktreesPreview =>
        _allWorktrees
            .OrderByDescending(static item => item.SizeBytes ?? 0)
            .ThenBy(static item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();

    public bool HasTopWorktreesPreview => _allWorktrees.Count > 0;

    // ---- Projects right-panel context ----

    public ProjectCleanItem? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (SetProperty(ref _selectedProject, value))
            {
                RaisePropertyChanged(nameof(HasSelectedProject));
                RaisePropertyChanged(nameof(HasNoSelectedProject));
                RaisePropertyChanged(nameof(SelectedProjectBuildOutputText));
                RaisePropertyChanged(nameof(SelectedProjectDependencyText));
                RaisePropertyChanged(nameof(SelectedProjectArtifactsDetailText));
                if (_activeTab == MainContentTab.Projects)
                {
                    RaisePropertyChanged(nameof(ContextPaneTitle));
                    RaisePropertyChanged(nameof(ContextPaneSubtitle));
                }
            }
        }
    }

    public bool HasSelectedProject => _selectedProject is not null;

    public bool HasNoSelectedProject => _selectedProject is null;

    public string SelectedProjectBuildOutputText =>
        _selectedProject is null ? string.Empty : CleanupRules.FormatBytes(_selectedProject.BuildOutputBytes);

    public string SelectedProjectDependencyText =>
        _selectedProject is null ? string.Empty : CleanupRules.FormatBytes(_selectedProject.DependencyBytes);

    public string SelectedProjectArtifactsDetailText
    {
        get
        {
            if (_selectedProject is null)
            {
                return string.Empty;
            }

            var artifacts = _selectedProject.Project.GetTargetArtifacts(_projectsIncludeDependencies);
            if (artifacts.Count == 0)
            {
                return "No cleanable folders match the current mode (enable dependencies to include node_modules/.venv).";
            }

            return string.Join(Environment.NewLine,
                artifacts.Take(12).Select(a => $"- {a.RelativePath}: {CleanupRules.FormatBytes(a.SizeBytes)}")
                .Concat(artifacts.Count > 12 ? [$"+ {artifacts.Count - 12} more artifact folder(s)"] : []));
        }
    }

    public string ProjectsContextSummaryText
    {
        get
        {
            if (_allProjects.Count == 0)
            {
                return _hasProjectsSnapshot ? "No cleanable projects found under scan root." : "Scan projects to inspect build outputs and dependencies.";
            }

            var buildBytes = _allProjects.Sum(item => item.BuildOutputBytes);
            var depBytes = _allProjects.Sum(item => item.DependencyBytes);
            var ecosystems = _allProjects
                .GroupBy(item => item.EcosystemLabel)
                .OrderByDescending(g => g.Count())
                .Take(4)
                .Select(g => $"{g.Key} ({g.Count()})");
            return $"{_allProjects.Count} project(s) - Build outputs: {CleanupRules.FormatBytes(buildBytes)} - Dependencies: {CleanupRules.FormatBytes(depBytes)}" +
                   Environment.NewLine + string.Join(", ", ecosystems);
        }
    }

    public void SelectProject(ProjectCleanItem? item) => SelectedProject = item;

    public IReadOnlyList<ProjectCleanItem> TopCleanableProjectsPreview =>
        _allProjects
            .OrderByDescending(static item => item.ReclaimableBytes)
            .ThenBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();

    public bool HasTopCleanableProjectsPreview => _allProjects.Count > 0;

    internal void NotifyContextPanelSummariesChanged()
    {
        RefreshStorageDriveSummaries();
        RaisePropertyChanged(nameof(OpenWorkBreakdownText));
        RaisePropertyChanged(nameof(TopActionablePullRequestsPreview));
        RaisePropertyChanged(nameof(HasTopActionablePullRequestsPreview));
        RaisePropertyChanged(nameof(WorktreesContextSummaryText));
        RaisePropertyChanged(nameof(TopWorktreesPreview));
        RaisePropertyChanged(nameof(HasTopWorktreesPreview));
        RaisePropertyChanged(nameof(ProjectsContextSummaryText));
        RaisePropertyChanged(nameof(TopCleanableProjectsPreview));
        RaisePropertyChanged(nameof(HasTopCleanableProjectsPreview));
        RaisePropertyChanged(nameof(StorageContextActiveFolderText));
        RaisePropertyChanged(nameof(HotFoldersSummaryText));
        RaisePropertyChanged(nameof(SelectedProjectArtifactsDetailText));
        RaisePropertyChanged(nameof(SelectedWorktreeSafetyText));
    }
}
