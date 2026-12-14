using System.Collections.ObjectModel;
using System.Diagnostics;
using DevTools.Infrastructure;
using DevTools.Services;
using DevTools.Services.FolderSizes;

namespace DevTools.ViewModels;

public sealed record FolderBrowserDrive(string Path, string Label);

public sealed record FolderBrowserLiveSize(string Name, string Path, string SizeText);

/// <summary>One row of the folder browser: a folder, a file, or the tail of smaller files in a folder.</summary>
public sealed class FolderBrowserRow
{
    private const double IndentPerLevel = 18;

    public FolderBrowserRow(
        string name,
        string path,
        long? sizeBytes,
        string detail,
        double sharePercent,
        int depth,
        bool canOpen,
        bool canExpand,
        bool isExpanded,
        bool isFile,
        long? scannedBytes = null,
        bool canDeleteFile = false)
    {
        Name = name;
        Path = path;
        SizeBytes = sizeBytes;
        ScannedBytes = sizeBytes.HasValue ? null : scannedBytes;
        SizeText = (sizeBytes ?? ScannedBytes) is long bytes ? ByteFormatter.Format(bytes) : "-";
        DetailText = detail;
        SharePercent = sharePercent;
        Depth = depth;
        Indent = new Microsoft.UI.Xaml.Thickness(depth * IndentPerLevel, 0, 0, 0);
        CanOpen = canOpen;
        CanExpand = canExpand;
        IsExpanded = isExpanded;
        IsFile = isFile;
        CanDeleteFile = isFile && canDeleteFile;
        CanDelete = CanDeleteFile || (!isFile && canOpen && Models.DiskUsageEntry.IsDeletablePath(path));
        CanEmptyFolder = !isFile && canOpen && Models.DiskUsageEntry.IsClearableDirectory(path);
        ExpandGlyph = canExpand ? (isExpanded ? "" : "") : string.Empty;
    }

    public string Name { get; }

    public string Path { get; }

    public long? SizeBytes { get; }

    public long? ScannedBytes { get; }

    public bool HasScannedSize => ScannedBytes.HasValue;

    public bool HasMeasuredShare => SizeBytes.HasValue && SharePercent > 0;

    public string SizeText { get; }

    public string DetailText { get; }

    public double SharePercent { get; }

    public int Depth { get; }

    public Microsoft.UI.Xaml.Thickness Indent { get; }

    /// <summary>True when clicking the name navigates into the folder.</summary>
    public bool CanOpen { get; }

    /// <summary>True when the row is a folder with contents that can be expanded in place.</summary>
    public bool CanExpand { get; }

    public bool IsExpanded { get; }

    public bool IsFile { get; }

    public bool CanDeleteFile { get; }

    public bool CanDelete { get; }

    public bool CanEmptyFolder { get; }

    /// <summary>Segoe Fluent chevron: down when expanded, right when collapsed, empty when not expandable.</summary>
    public string ExpandGlyph { get; }

    public Microsoft.UI.Xaml.Visibility ExpandVisibility => CanExpand
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility FileIconVisibility => CanDeleteFile
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility FolderLinkVisibility => CanOpen
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility PlainNameVisibility => CanOpen
        ? Microsoft.UI.Xaml.Visibility.Collapsed
        : Microsoft.UI.Xaml.Visibility.Visible;

    public Microsoft.UI.Xaml.Visibility DeleteFileVisibility => CanDeleteFile
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility DeleteVisibility => CanDelete
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility EmptyFolderVisibility => CanEmptyFolder
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    internal bool HasSamePresentation(FolderBrowserRow other) =>
        SizeBytes == other.SizeBytes && ScannedBytes == other.ScannedBytes && SharePercent == other.SharePercent && Depth == other.Depth &&
        CanOpen == other.CanOpen && CanExpand == other.CanExpand && IsExpanded == other.IsExpanded &&
        IsFile == other.IsFile && CanDeleteFile == other.CanDeleteFile && CanDelete == other.CanDelete &&
        CanEmptyFolder == other.CanEmptyFolder && Name == other.Name && Path == other.Path &&
        SizeText == other.SizeText && DetailText == other.DetailText;
}

public sealed partial class MainViewModel
{
    private const int FolderBrowserMaxRows = 200;
    private const int FolderBrowserLiveSizeLimit = 4;
    private const int FolderBrowserMaxFiles = 100;
    private const int FolderBrowserPreviewSizeLimit = 48;
    private const int FolderBrowserPreviewDirectoryLimit = 8;
    private const int FolderBrowserPreviewEntryLimit = 2048;
    private const int FolderBrowserRecentListingLimit = 32;
    private const int FolderBrowserWideLayoutLimit = 32;

    private readonly ObservableCollection<FolderBrowserRow> _folderBrowserRows = [];
    private readonly ObservableCollection<FolderBrowserDrive> _folderBrowserDrives = [];
    private readonly HashSet<string> _folderBrowserExpanded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CompletedFolderSize> _folderBrowserCompletedSizes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ParallelFolderWalker.LogicalFolderWalk> _folderBrowserLiveWalks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _folderBrowserQuickSizes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FolderFileSnapshot?> _folderBrowserPreviewFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folderBrowserPreviewFilesLoading = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folderBrowserDeletedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, FolderFileSnapshot?> _folderBrowserFiles = [];
    private readonly HashSet<int> _folderBrowserFilesLoading = [];
    private readonly OrderedDictionary<int, FolderFileSnapshot> _recentFolderBrowserFiles = new();
    private IReadOnlyList<string> _allFolderBrowserDriveRoots = [];
    private OrderedDictionary<(int Node, bool Allocation), FolderBrowserLayout>? _folderBrowserLayouts;
    private FolderTree? _folderBrowserFileTree;
    private FolderPreview? _folderBrowserPreview;
    private long _folderBrowserScannedRootBytes;
    private IReadOnlyList<FolderBrowserLiveSize> _folderBrowserLiveSizes = [];
    private string _folderBrowserPath = string.Empty;
    private string _folderBrowserSummary = "Discovering local drives.";
    private bool _showFolderBrowserVolumeSummary;
    private bool _canFolderBrowserGoUp;
    private bool _folderBrowserUseAllocation;
    private bool _folderBrowserShowSystemFiles;
    private bool _folderBrowserPreviewUsesAllocation;
    private CancellationTokenSource? _folderBrowserFileLoadCts;
    private CancellationTokenSource? _folderBrowserPreviewFileLoadCts;
    private CancellationTokenSource? _folderBrowserClickCts;


    /// <summary>Folders can be browsed before measurement. Measured rows are sorted by size.</summary>
    public ObservableCollection<FolderBrowserRow> FolderBrowserRows => _folderBrowserRows;

    /// <summary>Drive roots available in the folder browser.</summary>
    public ObservableCollection<FolderBrowserDrive> FolderBrowserDrives => _folderBrowserDrives;

    public IReadOnlyList<FolderBrowserLiveSize> FolderBrowserLiveSizes => _folderBrowserLiveSizes;

    public bool HasLiveFolderSizes => _folderBrowserLiveSizes.Count > 0;

    public string FolderBrowserPath => _folderBrowserPath;

    public string FolderBrowserSummary
    {
        get
        {
            var summary = GetSelectedVolumeNote() ?? _folderBrowserSummary;
            return _folderBrowserScannedRootBytes > 0 && !FolderBrowserUseAllocation
                ? $"{summary} {ByteFormatter.Format(_folderBrowserScannedRootBytes)} scanned."
                : summary;
        }
    }

    private string? GetSelectedVolumeNote()
    {
        if (!_showFolderBrowserVolumeSummary || string.IsNullOrEmpty(_folderBrowserPath))
        {
            return null;
        }

        var index = FindDiskUsageSectionIndex(DiskUsageAnalyzer.DriveSummarySectionTitle);
        return index < 0 ? null : _diskUsageSections[index].Entries.FirstOrDefault(entry =>
            string.Equals(entry.Path, _folderBrowserPath, StringComparison.OrdinalIgnoreCase))?.Note;
    }

    public bool CanFolderBrowserGoUp => _canFolderBrowserGoUp;

    public bool FolderBrowserUseAllocation
    {
        get => _folderBrowserUseAllocation;
        set
        {
            if (!SetProperty(ref _folderBrowserUseAllocation, value))
            {
                return;
            }

            _ = BrowseFolderAsync(_folderBrowserPath);
        }
    }

    public bool FolderBrowserShowSystemFiles
    {
        get => _folderBrowserShowSystemFiles;
        set
        {
            if (!SetProperty(ref _folderBrowserShowSystemFiles, value))
            {
                return;
            }

            RebuildVisibleFolderBrowserDrives();
            CancelPreviewFileLoads();

            if (!value && !string.IsNullOrEmpty(_folderBrowserPath))
            {
                var currentRoot = Path.GetPathRoot(_folderBrowserPath);
                if (currentRoot is not null && _diskUsageAnalyzer.IsHiddenSystemVolume(currentRoot) &&
                    _folderBrowserDrives.Count > 0)
                {
                    _ = BrowseFolderAsync(_folderBrowserDrives[0].Path);
                    return;
                }
            }

            if (_folderBrowserFileTree is { } tree)
            {
                ResetFolderBrowserCaches(tree);
                RebuildFolderBrowserRows();
            }
            else if (!string.IsNullOrEmpty(_folderBrowserPath))
            {
                _folderBrowserFileLoadCts?.Cancel();
                _folderBrowserFileLoadCts?.Dispose();
                _folderBrowserFileLoadCts = new CancellationTokenSource();
                _ = LoadFolderBrowserPreviewAsync(_folderBrowserPath, FolderBrowserUseAllocation, _folderBrowserFileLoadCts.Token);
                RebuildFolderBrowserPreview();
            }
        }
    }

    /// <summary>Opens <paramref name="path"/> in the browser, with nothing expanded.</summary>
    public bool BrowseFolder(string? path) => BrowseFolder(path, skipUnchanged: false);

    private bool BrowseFolder(string? path, bool skipUnchanged)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            !_diskUsageAnalyzer.TryFindNode(path, FolderBrowserUseAllocation, out var tree, out var node) || tree is null ||
            (FolderBrowserUseAllocation && !tree.GetAllocatedBytes(node).HasValue))
        {
            return false;
        }

        ShowFolderBrowserLocation(tree, node, skipUnchanged);
        return true;
    }

    private void ShowFolderBrowserLocation(FolderTree tree, int node, bool skipUnchanged)
    {
        var normalized = tree.GetPath(node);
        if (!string.Equals(normalized, _folderBrowserPath, StringComparison.Ordinal))
        {
            _folderBrowserExpanded.Clear();
            CancelFolderBrowserFileLoads();
        }
        else if (skipUnchanged && ReferenceEquals(tree, _folderBrowserFileTree))
        {
            return;
        }

        ClearLiveFolderSizes();
        _folderBrowserPreview = null;
        _folderBrowserQuickSizes.Clear();
        _folderBrowserScannedRootBytes = 0;
        _folderBrowserPath = normalized;
        _canFolderBrowserGoUp = node != 0;
        _showFolderBrowserVolumeSummary = node == 0;
        var logicalComplete = HasExactSize(tree, node, showAllocation: false);
        var allocation = HasExactSize(tree, node, showAllocation: true) && tree.GetAllocatedBytes(node) is long allocatedBytes
            ? $" {ByteFormatter.Format(allocatedBytes)} of attributed allocation."
            : FolderBrowserUseAllocation ? " Exact allocation is unavailable for this scan." : string.Empty;
        var coverage = string.Empty;
        if (tree.HasIncompleteAllocation(node))
        {
            coverage += " Allocation could not be fully measured.";
        }
        if (node == 0)
        {
            coverage += DiskUsageAnalyzer.DescribeIncompleteMftAllocation(tree);
        }

        var logicalSize = logicalComplete
            ? $"{ByteFormatter.Format(tree.GetTotalBytes(node))} of logical file size in {tree.GetFileCount(node):N0} files."
            : $"Scanned {ByteFormatter.Format(tree.GetTotalBytes(node))}. Some folder listings could not be read.";
        _folderBrowserSummary = $"{logicalSize}{allocation}{coverage} Sized by {tree.EngineName} in {tree.Elapsed.TotalSeconds:F1}s.";
        RaisePropertyChanged(nameof(FolderBrowserPath));
        RaisePropertyChanged(nameof(FolderBrowserSummary));
        RaisePropertyChanged(nameof(CanFolderBrowserGoUp));
        RaisePropertyChanged(nameof(StorageContextActiveFolderText));
        if (_activeTab == MainContentTab.DiskUsage && _selectedStorageItem is null)
        {
            RaisePropertyChanged(nameof(ContextPaneSubtitle));
        }

        RebuildFolderBrowserRows(tree, node);
    }

    /// <summary>
    /// Opens a folder, sizing it right now if it or its requested allocation is missing.
    /// A newer click cancels the previous one.
    /// </summary>
    public async Task BrowseFolderAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        RecordFolderAccess(path);
        SelectStoragePathContext(path, "Folder");

        _folderBrowserClickCts?.Cancel();
        var measureAllocation = FolderBrowserUseAllocation;
        if (_diskUsageAnalyzer.TryFindNode(path, measureAllocation, out var tree, out var node) && tree is not null)
        {
            if (!measureAllocation || tree.GetAllocatedBytes(node).HasValue)
            {
                ShowFolderBrowserLocation(tree, node, skipUnchanged: false);
                return;
            }

            if (node == 0)
            {
                // The drive scan already attempted allocation for this volume.
                ShowPendingBrowserDrive(path, scanCompleted: true);
                return;
            }
        }

        if (IsDiskUsageRefreshing && _folderBrowserDrives.Any(drive => path.Equals(drive.Path, StringComparison.OrdinalIgnoreCase)))
        {
            ShowPendingBrowserDrive(path);
            return;
        }

        var cts = _folderBrowserClickCts = new CancellationTokenSource();
        var status = $"Sizing {path} first.";
        ShowFolderBrowserPreview(path, status, showVolumeSummary: false);

        try
        {
            var token = cts.Token;
            var sized = await Task.Run(() => _diskUsageAnalyzer.SizeFolderNowAsync(path, token, measureAllocation), token);
            if (!cts.IsCancellationRequested && (!sized || !BrowseFolder(path)))
            {
                _showFolderBrowserVolumeSummary = false;
                _folderBrowserSummary = $"Folder sizes for {path} are unavailable.";
                RaisePropertyChanged(nameof(FolderBrowserSummary));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error($"Sizing clicked folder '{path}' failed.", ex);
            if (!cts.IsCancellationRequested)
            {
                _showFolderBrowserVolumeSummary = false;
                _folderBrowserSummary = $"Could not size {path}: {ex.Message}";
                RaisePropertyChanged(nameof(FolderBrowserSummary));
            }
        }
        finally
        {
            if (ReferenceEquals(_folderBrowserClickCts, cts))
            {
                _folderBrowserClickCts = null;
            }

            cts.Dispose();
        }
    }

    public void BrowseFolderUp()
    {
        if (!_canFolderBrowserGoUp)
        {
            return;
        }

        var parent = _diskUsageAnalyzer.TryFindNode(_folderBrowserPath, FolderBrowserUseAllocation, out var tree, out var node) &&
            tree is not null && node != 0
            ? tree.GetPath(tree.GetParent(node))
            : GetFolderBrowserParentPath(_folderBrowserPath);
        if (!string.IsNullOrEmpty(parent))
        {
            _ = BrowseFolderAsync(parent);
        }
    }

    /// <summary>Expands or collapses a folder row in place.</summary>
    public void ToggleFolderRow(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        RecordFolderAccess(path);
        SelectStoragePathContext(path, "Folder");

        if (!_folderBrowserExpanded.Remove(path))
        {
            _folderBrowserExpanded.Add(path);
        }

        if (_folderBrowserFileTree is null)
        {
            RebuildFolderBrowserPreview();
        }
        else
        {
            RebuildFolderBrowserRows();
        }
    }

    private void RefreshFolderBrowserDrives(IReadOnlyList<string> roots, string? completedRoot = null, bool scanCompleted = false)
    {
        var selectedRoot = Path.GetPathRoot(_folderBrowserPath);
        if (completedRoot is not null && !string.Equals(selectedRoot, completedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _allFolderBrowserDriveRoots = roots;
        RebuildVisibleFolderBrowserDrives();

        var visibleRoots = _folderBrowserDrives.Select(drive => drive.Path).ToArray();
        if (visibleRoots.Length == 0)
        {
            _folderBrowserClickCts?.Cancel();
            ShowPendingBrowserDrive(string.Empty, scanCompleted);
            return;
        }

        var keepLocation = selectedRoot is not null && visibleRoots.Contains(selectedRoot, StringComparer.OrdinalIgnoreCase);
        if (!keepLocation)
        {
            _folderBrowserClickCts?.Cancel();
        }

        var path = keepLocation ? _folderBrowserPath : visibleRoots[0];
        var driveScanCompleted = scanCompleted || completedRoot is not null;
        var isDriveRoot = string.Equals(path, Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase);
        if (!driveScanCompleted && isDriveRoot)
        {
            ShowPendingBrowserDrive(path);
            return;
        }

        if (BrowseFolder(path, skipUnchanged: true))
        {
            return;
        }

        if (isDriveRoot)
        {
            ShowPendingBrowserDrive(path, driveScanCompleted);
            return;
        }

        var status = _folderBrowserClickCts is { IsCancellationRequested: false } ? _folderBrowserSummary :
            driveScanCompleted ? $"Folder sizes for {path} are unavailable." : $"Waiting for folder sizes in {path}.";
        ShowFolderBrowserPreview(path, status, showVolumeSummary: false);
    }

    private void RebuildVisibleFolderBrowserDrives()
    {
        var includeHidden = FolderBrowserShowSystemFiles;
        var filteredRoots = _allFolderBrowserDriveRoots
            .Where(root => includeHidden || !_diskUsageAnalyzer.IsHiddenSystemVolume(root))
            .ToList();
        if (filteredRoots.Count == 0 && _allFolderBrowserDriveRoots.Count > 0)
        {
            filteredRoots.AddRange(_allFolderBrowserDriveRoots);
        }

        var drives = filteredRoots.Select(root => new FolderBrowserDrive(root, _diskUsageAnalyzer.GetFolderBrowserDriveLabel(root))).ToList();
        if (!drives.SequenceEqual(_folderBrowserDrives))
        {
            _folderBrowserDrives.Clear();
            foreach (var drive in drives)
            {
                _folderBrowserDrives.Add(drive);
            }
        }

        RefreshStorageDriveSummaries();
    }

    private void ShowPendingBrowserDrive(string path, bool scanCompleted = false)
    {
        var status = string.IsNullOrEmpty(path)
            ? "No local volumes are available."
            : scanCompleted
                ? $"Folder sizes for {path} are unavailable."
                : $"Waiting for the drive scan of {path}.";
        ShowFolderBrowserPreview(path, status, showVolumeSummary: true);
    }

    private static string? GetFolderBrowserParentPath(string path) =>
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));

    private void ShowFolderBrowserPreview(string path, string status, bool showVolumeSummary)
    {
        var useAllocation = FolderBrowserUseAllocation;
        var keepPreview = _folderBrowserFileTree is null && _folderBrowserFileLoadCts is not null &&
            _folderBrowserPreviewUsesAllocation == useAllocation && string.Equals(path, _folderBrowserPath, StringComparison.Ordinal);
        if (!keepPreview)
        {
            ClearLiveFolderSizes();
            _folderBrowserPreview = null;
            _folderBrowserQuickSizes.Clear();
            _folderBrowserScannedRootBytes = 0;
            _folderBrowserExpanded.Clear();
            ResetFolderBrowserCaches(null);
            if (_folderBrowserRows.Count > 0)
            {
                _folderBrowserRows.Clear();
            }
        }

        _folderBrowserPath = path;
        _canFolderBrowserGoUp = !showVolumeSummary && !string.IsNullOrEmpty(GetFolderBrowserParentPath(path));
        _showFolderBrowserVolumeSummary = showVolumeSummary;
        _folderBrowserSummary = status;
        RaisePropertyChanged(nameof(FolderBrowserPath));
        RaisePropertyChanged(nameof(FolderBrowserSummary));
        RaisePropertyChanged(nameof(CanFolderBrowserGoUp));
        RaisePropertyChanged(nameof(StorageContextActiveFolderText));
        if (_activeTab == MainContentTab.DiskUsage && _selectedStorageItem is null)
        {
            RaisePropertyChanged(nameof(ContextPaneSubtitle));
        }

        if (!keepPreview && path.Length > 0)
        {
            _folderBrowserPreviewUsesAllocation = useAllocation;
            _folderBrowserFileLoadCts = new CancellationTokenSource();
            _ = LoadFolderBrowserPreviewAsync(path, useAllocation, _folderBrowserFileLoadCts.Token);
        }
    }

    private async Task LoadFolderBrowserPreviewAsync(string path, bool useAllocation, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var includeSystem = FolderBrowserShowSystemFiles;
            var preview = await Task.Run(
                () => FolderFileListing.ReadChildFolders(path, FolderBrowserMaxRows, cancellationToken, includeSystem), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (preview is null)
            {
                return;
            }

            _folderBrowserPreview = preview;
            RebuildFolderBrowserPreview();
            if (!useAllocation && preview.FolderNames.Count > 0)
            {
                await LoadFolderPreviewSizesAsync(path, preview.FolderNames, preview.LastWriteTimesUtc, started, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error($"Loading the folder preview for '{path}' failed.", ex);
        }
    }

    private Task LoadFolderPreviewSizesAsync(string parentPath, IReadOnlyList<string> names,
        IReadOnlyDictionary<string, DateTime>? lastWriteTimesUtc, long started, CancellationToken cancellationToken)
    {
        var firstNonzeroSize = true;
        IProgress<(string Path, long Bytes)> progress = new Progress<(string Path, long Bytes)>(value =>
        {
            if (cancellationToken.IsCancellationRequested || _folderBrowserFileTree is not null || FolderBrowserUseAllocation ||
                _folderBrowserRows.FirstOrDefault(row => row.Path == value.Path)?.SizeBytes.HasValue != false)
            {
                return;
            }

            _folderBrowserQuickSizes[value.Path] = value.Bytes;
            RebuildFolderBrowserPreview();
            if (firstNonzeroSize && value.Bytes > 0)
            {
                firstNonzeroSize = false;
                AppLog.Info($"Folder Browser first nonzero preview size shown after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.");
            }
        });

        return Task.Run(() =>
        {
            // Size frequently accessed, recently modified, and hot user/dev folders first.
            var prioritized = FolderPriorityRanker.Shared.OrderChildNames(parentPath, names, lastWriteTimesUtc);
            var count = Math.Min(prioritized.Count, FolderBrowserPreviewSizeLimit);
            for (var index = 0; index < count; index++)
            {
                var path = Path.Join(parentPath, prioritized[index]);
                var size = FolderFileListing.ReadExactPreviewSize(path, FolderBrowserPreviewDirectoryLimit,
                    FolderBrowserPreviewEntryLimit, cancellationToken);
                if (size is { } measured)
                {
                    progress.Report((path, measured));
                }
            }
        }, cancellationToken);
    }

    private void RebuildFolderBrowserPreview()
    {
        if (_folderBrowserPreview is not { } preview)
        {
            return;
        }

        var includeSystem = FolderBrowserShowSystemFiles;
        var driveRoot = Path.GetPathRoot(_folderBrowserPath);
        var live = !FolderBrowserUseAllocation && driveRoot is not null &&
            _folderBrowserLiveWalks.TryGetValue(driveRoot, out var walk)
            ? walk.Capture(_folderBrowserPath, preview.FolderNames, _folderBrowserExpanded,
                _folderBrowserQuickSizes, FolderBrowserMaxRows, includeSystem)
            : null;

        var pendingFileFolders = new List<string>();
        var rows = new List<FolderBrowserRow>((live?.Rows.Count ?? preview.FolderNames.Count) + 8);
        if (live is not null)
        {
            // Insert direct files for each expanded folder right beneath its child folders (or alone when it has no subfolders).
            var openExpanded = new Stack<(string Path, int Depth)>();
            foreach (var folder in live.Rows)
            {
                while (openExpanded.Count > 0 && openExpanded.Peek().Depth >= folder.Depth)
                {
                    var closing = openExpanded.Pop();
                    AppendPreviewFilesForFolder(closing.Path, closing.Depth + 1, rows, pendingFileFolders, showLoadingPlaceholder: true);
                }

                if (IsDeletedFolderBrowserPath(folder.Path))
                {
                    continue;
                }

                var row = CreatePreviewFolderRow(folder.Name, folder.Path, folder);
                rows.Add(row);
                if (row.IsExpanded)
                {
                    openExpanded.Push((row.Path, row.Depth));
                }
            }

            while (openExpanded.Count > 0)
            {
                var closing = openExpanded.Pop();
                AppendPreviewFilesForFolder(closing.Path, closing.Depth + 1, rows, pendingFileFolders, showLoadingPlaceholder: true);
            }
        }
        else
        {
            var folderRows = new List<FolderBrowserRow>(preview.FolderNames.Count);
            foreach (var name in preview.FolderNames)
            {
                var childPath = Path.Join(_folderBrowserPath, name);
                if (IsDeletedFolderBrowserPath(childPath) || (!includeSystem && SystemPathFilter.IsSystemFolder(childPath)))
                {
                    continue;
                }

                folderRows.Add(CreatePreviewFolderRow(name, childPath));
            }

            folderRows.Sort((left, right) =>
            {
                var bySize = Nullable.Compare(right.SizeBytes, left.SizeBytes);
                return bySize != 0 ? bySize : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            });

            foreach (var row in folderRows)
            {
                rows.Add(row);
                if (row.IsExpanded)
                {
                    AppendPreviewFilesForFolder(row.Path, row.Depth + 1, rows, pendingFileFolders, showLoadingPlaceholder: true);
                }
            }
        }

        if (!string.IsNullOrEmpty(_folderBrowserPath) && !FolderBrowserUseAllocation)
        {
            AppendPreviewFilesForFolder(_folderBrowserPath, 0, rows, pendingFileFolders, showLoadingPlaceholder: false);
        }

        if (live?.HasMore ?? preview.HasMore)
        {
            rows.Add(new FolderBrowserRow("Additional folders", _folderBrowserPath, null,
                $"Preview limited to {FolderBrowserMaxRows:N0} folders", 0, 0,
                canOpen: false, canExpand: false, isExpanded: false, isFile: false));
        }

        UpdateFolderBrowserRows(rows);
        SetProperty(ref _folderBrowserScannedRootBytes, live?.ScannedBytes ?? 0, nameof(FolderBrowserSummary));

        if (pendingFileFolders.Count > 0)
        {
            _folderBrowserPreviewFileLoadCts ??= new CancellationTokenSource();
            _ = LoadPreviewFolderFilesAsync(pendingFileFolders, _folderBrowserPreviewFileLoadCts.Token);
        }
    }

    private void AppendPreviewFilesForFolder(string folderPath, int fileDepth, List<FolderBrowserRow> rows,
        List<string> pendingFileFolders, bool showLoadingPlaceholder)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return;
        }

        if (!_folderBrowserPreviewFiles.TryGetValue(folderPath, out var listing))
        {
            if (_folderBrowserPreviewFilesLoading.Add(folderPath))
            {
                pendingFileFolders.Add(folderPath);
            }

            if (showLoadingPlaceholder)
            {
                rows.Add(new FolderBrowserRow(
                    "[files in this folder]",
                    folderPath,
                    null,
                    "Loading files...",
                    0,
                    fileDepth,
                    canOpen: false,
                    canExpand: false,
                    isExpanded: false,
                    isFile: true,
                    canDeleteFile: false));
            }

            return;
        }

        if (listing is null)
        {
            return;
        }

        var listedBytes = 0L;
        var listedCount = 0;
        foreach (var file in listing.Files)
        {
            if (_folderBrowserDeletedFiles.Contains(file.Path))
            {
                continue;
            }

            listedBytes += file.Bytes;
            listedCount++;
            rows.Add(new FolderBrowserRow(
                file.Name,
                file.Path,
                file.Bytes,
                "file",
                0,
                fileDepth,
                canOpen: false,
                canExpand: false,
                isExpanded: false,
                isFile: true,
                canDeleteFile: true));
        }

        var remaining = listing.VisibleFileCount - listing.Files.Count;
        if (remaining > 0)
        {
            var otherBytes = Math.Max(0, listing.VisibleBytes - listedBytes);
            rows.Add(new FolderBrowserRow(
                "[other files]",
                folderPath,
                otherBytes,
                $"{remaining:N0} smaller files",
                0,
                fileDepth,
                canOpen: false,
                canExpand: false,
                isExpanded: false,
                isFile: true,
                canDeleteFile: false));
        }
        else if (listedCount == 0 && showLoadingPlaceholder && listing.FileCount > 0 && !FolderBrowserShowSystemFiles)
        {
            rows.Add(new FolderBrowserRow(
                "[system files hidden]",
                folderPath,
                null,
                $"{listing.FileCount:N0} system file(s) hidden",
                0,
                fileDepth,
                canOpen: false,
                canExpand: false,
                isExpanded: false,
                isFile: true,
                canDeleteFile: false));
        }
    }

    private async Task LoadPreviewFolderFilesAsync(List<string> folders, CancellationToken cancellationToken)
    {
        var includeSystem = FolderBrowserShowSystemFiles;
        try
        {
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var listing = await Task.Run(
                    () => FolderFileListing.ReadLargest(folder, FolderBrowserMaxFiles, cancellationToken, includeSystem),
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _folderBrowserPreviewFilesLoading.Remove(folder);
                _folderBrowserPreviewFiles[folder] = listing;
                if (_folderBrowserFileTree is null)
                {
                    RebuildFolderBrowserPreview();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("Loading preview folder files failed.", ex);
        }
    }

    private FolderBrowserRow CreatePreviewFolderRow(string name, string path, LiveFolderRow? live = null)
    {
        long? bytes = null;
        var settled = live is { IsSettled: true };
        if (live is { HasExactSize: true } measured)
        {
            bytes = measured.ScannedBytes;
        }
        else if (live is null && _folderBrowserCompletedSizes.TryGetValue(path, out var completed) &&
                 (!FolderBrowserUseAllocation || completed.AllocationAttempted))
        {
            settled = true;
            bytes = FolderBrowserUseAllocation ? completed.AllocatedBytes : completed.LogicalBytes;
        }
        else if (!settled && !FolderBrowserUseAllocation && _folderBrowserQuickSizes.TryGetValue(path, out var previewBytes))
        {
            bytes = previewBytes;
        }

        long? scannedBytes = live is { ScannedBytes: > 0 } running ? running.ScannedBytes : null;
        var detail = settled
            ? bytes.HasValue ? "Verified by drive scan" : "Exact size unavailable"
            : bytes.HasValue ? "Quick scan complete"
            : scannedBytes.HasValue ? "Scanning folder contents" : "Waiting for exact size";
        var canExpand = live?.CanExpand ?? true;
        var isExpanded = live?.IsExpanded ?? (canExpand && _folderBrowserExpanded.Contains(path));
        return new FolderBrowserRow(name, path, bytes, detail, 0, live?.Depth ?? 0, canOpen: true,
            canExpand: canExpand, isExpanded: isExpanded, isFile: false, scannedBytes);
    }

    private bool TryShowLiveFolderSizes(IReadOnlyList<LiveFolderSize> subfolders)
    {
        if (subfolders.Count == 0 || FolderBrowserUseAllocation || _folderBrowserFileTree is not null ||
            _folderBrowserPreview is null || _folderBrowserPath.Length == 0)
        {
            return false;
        }

        var prefix = Path.EndsInDirectorySeparator(_folderBrowserPath)
            ? _folderBrowserPath : _folderBrowserPath + Path.DirectorySeparatorChar;
        var rows = new List<FolderBrowserLiveSize>(FolderBrowserLiveSizeLimit);
        long latestBytes = 0;
        for (var index = subfolders.Count - 1; index >= 0 && rows.Count < FolderBrowserLiveSizeLimit; index--)
        {
            var folder = subfolders[index];
            if (!folder.Path.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (rows.Count == 0)
            {
                latestBytes = folder.Bytes;
            }

            rows.Add(new FolderBrowserLiveSize(folder.Path[prefix.Length..], folder.Path, ByteFormatter.Format(folder.Bytes)));
        }

        if (rows.Count == 0)
        {
            return false;
        }

        var published = rows.Count;
        rows.AddRange(_folderBrowserLiveSizes.Take(FolderBrowserLiveSizeLimit - published));
        RebuildFolderBrowserPreview();
        SetLiveFolderSizes(rows);

        var latest = rows[0];
        var ancestor = _folderBrowserRows.LastOrDefault(row => row.CanOpen && !row.IsFile &&
            latest.Path.StartsWith(row.Path + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        var parentBytes = ancestor?.SizeBytes ?? ancestor?.ScannedBytes;
        var parent = parentBytes is long measured ? $", {measured:N0} B in '{ancestor!.Name}'" : string.Empty;
        var topSizes = _folderBrowserRows.Where(row => row.Depth == 0 && row.CanOpen).Take(3)
            .Select(row => row.SizeBytes ?? row.ScannedBytes ?? -1);
        AppLog.Info($"Folder Browser published {published:N0} live exact subfolder sizes under {_folderBrowserPath} " +
            $"({latestBytes:N0} B in the latest folder{parent}, {_folderBrowserScannedRootBytes:N0} B in its browser root, " +
            $"top folder sizes {string.Join("/", topSizes)} B, {_folderBrowserRows.Count(row => row.IsExpanded)} expanded rows).");
        return true;
    }

    private void ClearLiveFolderSizes()
    {
        if (HasLiveFolderSizes)
        {
            SetLiveFolderSizes([]);
        }
    }

    private void SetLiveFolderSizes(IReadOnlyList<FolderBrowserLiveSize> sizes)
    {
        var wasVisible = HasLiveFolderSizes;
        _folderBrowserLiveSizes = sizes;
        RaisePropertyChanged(nameof(FolderBrowserLiveSizes));
        if (wasVisible != HasLiveFolderSizes)
        {
            RaisePropertyChanged(nameof(HasLiveFolderSizes));
        }
    }

    private void ApplyFolderScanProgress(IReadOnlyList<CompletedFolderSize> completed,
        ParallelFolderWalker.LogicalFolderWalk? live, IReadOnlyList<LiveFolderSize> subfolders)
    {
        foreach (var folder in completed)
        {
            _folderBrowserCompletedSizes[folder.Path] = folder;
        }

        if (live is not null)
        {
            _folderBrowserLiveWalks[live.ScanRoot] = live;
        }

        if (!TryShowLiveFolderSizes(subfolders) && _folderBrowserFileTree is null &&
            (completed.Count > 0 || (live is not null && !FolderBrowserUseAllocation &&
                string.Equals(live.ScanRoot, Path.GetPathRoot(_folderBrowserPath), StringComparison.OrdinalIgnoreCase))))
        {
            RebuildFolderBrowserPreview();
        }
    }

    private void CancelPreviewFileLoads()
    {
        _folderBrowserPreviewFileLoadCts?.Cancel();
        _folderBrowserPreviewFileLoadCts?.Dispose();
        _folderBrowserPreviewFileLoadCts = null;
        _folderBrowserPreviewFiles.Clear();
        _folderBrowserPreviewFilesLoading.Clear();
    }

    private void CancelFolderBrowserFileLoads()
    {
        CancelPreviewFileLoads();
        _folderBrowserFileLoadCts?.Cancel();
        _folderBrowserFileLoadCts?.Dispose();
        _folderBrowserFileLoadCts = null;
        _folderBrowserFiles.Clear();
        _folderBrowserFilesLoading.Clear();
    }

    private void ResetFolderBrowserCaches(FolderTree? tree)
    {
        CancelFolderBrowserFileLoads();
        _recentFolderBrowserFiles.Clear();
        _folderBrowserLayouts?.Clear();
        _folderBrowserFileTree = tree;
    }

    private bool TryGetFolderBrowserListing(int node, out FolderFileSnapshot? listing)
    {
        if (_folderBrowserFiles.TryGetValue(node, out listing))
        {
            return true;
        }

        if (!_recentFolderBrowserFiles.Remove(node, out var recent))
        {
            return false;
        }

        _recentFolderBrowserFiles.Add(node, recent);
        _folderBrowserFiles.Add(node, recent);
        listing = recent;
        return true;
    }

    private void RebuildFolderBrowserRows()
    {
        if (!_diskUsageAnalyzer.TryFindNode(_folderBrowserPath, FolderBrowserUseAllocation, out var tree, out var node) || tree is null)
        {
            return;
        }

        RebuildFolderBrowserRows(tree, node);
    }

    private void RebuildFolderBrowserRows(FolderTree tree, int node)
    {
        if (!ReferenceEquals(tree, _folderBrowserFileTree))
        {
            ResetFolderBrowserCaches(tree);
        }

        var showAllocation = FolderBrowserUseAllocation;
        var total = showAllocation ? tree.GetAllocatedBytes(node) : tree.GetTotalBytes(node);
        if (total is null)
        {
            if (_folderBrowserRows.Count > 0)
            {
                _folderBrowserRows.Clear();
            }

            return;
        }

        var rows = new List<FolderBrowserRow>();
        var pendingFolders = new List<FolderFileRequest>();
        var rootTotal = HasExactSize(tree, node, showAllocation) ? total.Value : 0;
        AppendLevel(tree, node, 0, rootTotal, showAllocation, rows, pendingFolders);

        UpdateFolderBrowserRows(rows);

        if (pendingFolders.Count > 0)
        {
            _folderBrowserFileLoadCts ??= new();
            _ = LoadFolderFilesAsync(pendingFolders, _folderBrowserFileLoadCts.Token);
        }
    }

    private void UpdateFolderBrowserRows(List<FolderBrowserRow> rows)
    {
        // Keep unchanged rows at the edges so listing updates don't recreate the whole view.
        var oldEnd = _folderBrowserRows.Count;
        var newEnd = rows.Count;
        var first = 0;
        while (first < oldEnd && first < newEnd && _folderBrowserRows[first].HasSamePresentation(rows[first]))
        {
            first++;
        }

        while (oldEnd > first && newEnd > first && _folderBrowserRows[oldEnd - 1].HasSamePresentation(rows[newEnd - 1]))
        {
            oldEnd--;
            newEnd--;
        }

        var sharedEnd = Math.Min(oldEnd, newEnd);
        for (var index = first; index < sharedEnd; index++)
        {
            if (!_folderBrowserRows[index].HasSamePresentation(rows[index]))
            {
                _folderBrowserRows[index] = rows[index];
            }
        }

        for (var index = oldEnd - 1; index >= newEnd; index--)
        {
            _folderBrowserRows.RemoveAt(index);
        }

        for (var index = oldEnd; index < newEnd; index++)
        {
            _folderBrowserRows.Insert(index, rows[index]);
        }
    }

    private FolderBrowserLayout GetFolderBrowserLayout(FolderTree tree, int node, bool showAllocation)
    {
        var childCount = tree.GetChildFolderCount(node);
        var key = (node, showAllocation);
        var cache = _folderBrowserLayouts;
        if (childCount > FolderBrowserMaxRows && cache is not null &&
            cache.TryGetValue(key, out var saved, out var position))
        {
            if (position != cache.Count - 1)
            {
                cache.RemoveAt(position);
                cache.Add(key, saved);
            }

            return saved;
        }

        var children = showAllocation
            ? tree.GetChildrenByAllocation(node, FolderBrowserMaxRows)
            : tree.GetChildren(node, FolderBrowserMaxRows);
        var directFiles = showAllocation ? default : tree.GetDirectFileStatistics(node);
        var directBytes = showAllocation ? tree.GetDirectAllocatedBytes(node)!.Value : directFiles.Bytes;
        var otherFolderCount = childCount - children.Count;
        if (otherFolderCount == 0)
        {
            return new FolderBrowserLayout(children, directBytes, directFiles.FileCount, 0, 0);
        }

        var otherFolderBytes = (showAllocation ? tree.GetAllocatedBytes(node)!.Value : tree.GetTotalBytes(node)) - directBytes;
        foreach (var child in children)
        {
            otherFolderBytes -= showAllocation ? tree.GetAllocatedBytes(child)!.Value : tree.GetTotalBytes(child);
        }

        var layout = new FolderBrowserLayout(children, directBytes, directFiles.FileCount,
            otherFolderCount, Math.Max(0, otherFolderBytes));
        var recentLayouts = _folderBrowserLayouts ??= new();
        if (recentLayouts.Count == FolderBrowserWideLayoutLimit)
        {
            recentLayouts.RemoveAt(0);
        }

        recentLayouts.Add(key, layout);
        return layout;
    }

    private static bool HasExactSize(FolderTree tree, int node, bool showAllocation) =>
        !tree.HasIncompleteScan(node) && (!showAllocation || !tree.HasIncompleteAllocation(node));

    /// <summary>Adds the largest entries and recurses into expanded folders.</summary>
    private void AppendLevel(
        FolderTree tree, int node, int depth, long rootTotal, bool showAllocation,
        List<FolderBrowserRow> output, List<FolderFileRequest> pendingFolders)
    {
        var folderPath = tree.GetPath(node);
        var layout = GetFolderBrowserLayout(tree, node, showAllocation);
        var entries = new List<(long Bytes, string Name, FolderBrowserRow Row, int ChildNode)>();
        var exact = HasExactSize(tree, node, showAllocation);
        double Share(long size) => rootTotal > 0 ? size * 100d / rootTotal : 0;
        string ShareText(double share) => rootTotal > 0 ? $" - {share:0.0}%" : string.Empty;

        foreach (var child in layout.Children)
        {
            var size = showAllocation ? tree.GetAllocatedBytes(child)!.Value : tree.GetTotalBytes(child);
            var name = tree.GetName(child);
            var childPath = Path.Join(folderPath, name);
            if (IsDeletedFolderBrowserPath(childPath) || (!FolderBrowserShowSystemFiles && SystemPathFilter.IsSystemFolder(childPath)))
            {
                continue;
            }

            var share = Share(size);
            var expanded = _folderBrowserExpanded.Contains(childPath);
            var hasContent = tree.HasChildFolders(child) || (showAllocation ? size > 0 : tree.GetFileCount(child) > 0);
            var complete = HasExactSize(tree, child, showAllocation);
            var row = new FolderBrowserRow(
                name,
                childPath,
                complete ? size : null,
                complete ? $"{tree.GetFileCount(child):N0} files{ShareText(share)}" : "Exact size unavailable",
                complete ? share : 0,
                depth,
                canOpen: true,
                canExpand: hasContent,
                isExpanded: expanded && hasContent,
                isFile: false,
                scannedBytes: !complete && !showAllocation && size > 0 ? size : null);
            entries.Add((complete || !showAllocation ? size : -1, row.Name, row, expanded && hasContent ? child : -1));
        }

        var directBytes = layout.DirectBytes;
        if (layout.OtherFolderCount > 0)
        {
            var share = exact ? Share(layout.OtherFolderBytes) : 0;
            entries.Add((exact ? layout.OtherFolderBytes : -1, string.Empty, new FolderBrowserRow(
                "[other folders]", folderPath, exact ? layout.OtherFolderBytes : null,
                $"{layout.OtherFolderCount:N0} more folders{(exact ? ShareText(share) : " - exact size unavailable")}",
                share, depth, canOpen: false, canExpand: false, isExpanded: false, isFile: false), -1));
        }

        if (showAllocation)
        {
            if (directBytes > 0)
            {
                var share = exact ? Share(directBytes) : 0;
                entries.Add((exact ? directBytes : -1, string.Empty, new FolderBrowserRow(
                    "Direct allocation", folderPath, exact ? directBytes : null,
                    exact ? $"Files, streams and folder metadata{ShareText(share)}" : "Exact allocation unavailable",
                    share, depth, canOpen: false, canExpand: false, isExpanded: false, isFile: false), -1));
            }
        }
        else if (directBytes > 0 || layout.DirectFileCount > 0)
        {
            long? unfilteredBytes = FolderBrowserShowSystemFiles ? directBytes : null;
            if (!TryGetFolderBrowserListing(node, out var listing))
            {
                if (_folderBrowserFilesLoading.Add(node))
                {
                    pendingFolders.Add(new FolderFileRequest(node, folderPath, directBytes, layout.DirectFileCount));
                }

                AddFileSummary("[files in this folder]", unfilteredBytes, "loading file names");
            }
            else if (listing is null)
            {
                AddFileSummary("[files in this scan]", unfilteredBytes, "live file listing unavailable");
            }
            else if (!listing.Matches(directBytes, layout.DirectFileCount) && !HasDeletedFileUnder(folderPath))
            {
                AddFileSummary("[files in this scan]", unfilteredBytes, "live file listing differs from the scan");
            }
            else
            {
                var listed = 0L;
                foreach (var file in listing.Files)
                {
                    if (_folderBrowserDeletedFiles.Contains(file.Path))
                    {
                        continue;
                    }

                    listed += file.Bytes;
                    var share = Share(file.Bytes);
                    entries.Add((file.Bytes, file.Name, new FolderBrowserRow(
                        file.Name, file.Path, file.Bytes, $"file{ShareText(share)}",
                        share, depth, canOpen: false, canExpand: false, isExpanded: false, isFile: true,
                        canDeleteFile: true), -1));
                }

                var otherFiles = listing.VisibleFileCount - listing.Files.Count;
                if (otherFiles > 0)
                {
                    AddFileSummary("[other files]", Math.Max(0, listing.VisibleBytes - listed), $"{otherFiles:N0} smaller files");
                }
            }
        }

        void AddFileSummary(string title, long? bytes, string detail)
        {
            var measured = exact ? bytes : null;
            var share = measured is long size ? Share(size) : 0;
            entries.Add((measured ?? -1, string.Empty, new FolderBrowserRow(
                title, folderPath, measured, measured.HasValue ? detail + ShareText(share) : detail,
                share, depth, canOpen: false, canExpand: false, isExpanded: false, isFile: true), -1));
        }

        entries.Sort((a, b) =>
        {
            var bySize = b.Bytes.CompareTo(a.Bytes);
            return bySize != 0 ? bySize : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        foreach (var entry in entries)
        {
            output.Add(entry.Row);
            if (entry.ChildNode >= 0)
            {
                AppendLevel(tree, entry.ChildNode, depth + 1, rootTotal, showAllocation, output, pendingFolders);
            }
        }
    }

    private readonly record struct FolderBrowserLayout(
        IReadOnlyList<int> Children, long DirectBytes, long DirectFileCount, int OtherFolderCount, long OtherFolderBytes);

    private async Task LoadFolderFilesAsync(List<FolderFileRequest> folders, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var ready in FolderFileListing.ReadBatchesAsync(folders, FolderBrowserMaxFiles, cancellationToken,
                               includeSystemFiles: FolderBrowserShowSystemFiles))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var (folder, listing) in ready)
                {
                    _folderBrowserFilesLoading.Remove(folder.Node);
                    _folderBrowserFiles[folder.Node] = listing;
                    if (listing is null || !listing.Matches(folder.Bytes, folder.FileCount))
                    {
                        continue;
                    }

                    if (folder.Path == _folderBrowserPath && listing.VisibleFileCount < listing.FileCount)
                    {
                        AppLog.Info($"Folder Browser hid {listing.FileCount - listing.VisibleFileCount:N0} system files under {folder.Path}.");
                    }

                    // Cache matching listings for later visits within the same scan.
                    if (_recentFolderBrowserFiles.Count == FolderBrowserRecentListingLimit)
                    {
                        _recentFolderBrowserFiles.RemoveAt(0);
                    }

                    _recentFolderBrowserFiles.Add(folder.Node, listing);
                }

                RebuildFolderBrowserRows();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private bool HasDeletedFileUnder(string folderPath)
    {
        if (_folderBrowserDeletedFiles.Count == 0)
        {
            return false;
        }

        var normalized = Path.TrimEndingDirectorySeparator(folderPath);
        foreach (var deleted in _folderBrowserDeletedFiles)
        {
            var parent = Path.GetDirectoryName(deleted);
            if (parent is not null &&
                Path.TrimEndingDirectorySeparator(parent).Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsDeletedFolderBrowserPath(string path)
    {
        if (_folderBrowserDeletedFiles.Count == 0 || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = Path.TrimEndingDirectorySeparator(path);
        if (_folderBrowserDeletedFiles.Contains(normalized) || _folderBrowserDeletedFiles.Contains(path))
        {
            return true;
        }

        foreach (var deleted in _folderBrowserDeletedFiles)
        {
            var deletedNorm = Path.TrimEndingDirectorySeparator(deleted);
            if (normalized.StartsWith(deletedNorm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Deletes a file or folder through PathDeletionService (Recycle Bin for user paths, permanent fast delete
    /// for protected paths after administrator + typed DELETE confirmation), then updates the live Folder Browser view.
    /// </summary>
    public async Task<(DeleteOutcome Outcome, string Message)> DeleteStoragePathAsync(
        string? path,
        bool allowProtected,
        CancellationToken cancellationToken,
        bool permanent = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (DeleteOutcome.Failed, "No path provided.");
        }

        var (outcome, message) = await PathDeletionService.DeleteAsync(path, allowProtected, cancellationToken, permanent);
        AppLog.Info($"Delete storage path '{path}': {outcome}. {message}");
        StatusMessage = message;

        if (outcome is DeleteOutcome.Deleted or DeleteOutcome.MovedToRecycleBin)
        {
            MarkStoragePathDeleted(path);
        }

        return (outcome, message);
    }

    /// <summary>
    /// Empties all contents inside a folder while keeping the folder itself, guarded by PathDeletionService,
    /// then refreshes the live Folder Browser view.
    /// </summary>
    public async Task<(DeleteOutcome Outcome, string Message)> EmptyStorageFolderAsync(
        string? path,
        bool allowProtected,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (DeleteOutcome.Failed, "No folder path provided.");
        }

        var (outcome, message) = await PathDeletionService.EmptyFolderAsync(path, allowProtected, cancellationToken);
        AppLog.Info($"Empty storage folder '{path}': {outcome}. {message}");
        StatusMessage = message;

        if (outcome == DeleteOutcome.Deleted)
        {
            MarkStorageFolderEmptied(path);
        }

        return (outcome, message);
    }

    /// <summary>
    /// Deletes a single file shown in the Folder Browser or Storage Context pane,
    /// then refreshes the visible list immediately without requiring a full drive rescan.
    /// </summary>
    public async Task<bool> DeleteStorageFileAsync(string? path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (Directory.Exists(path))
        {
            StatusMessage = "Cannot delete a folder with Delete File.";
            return false;
        }

        var (outcome, _) = await DeleteStoragePathAsync(path, allowProtected: false, cancellationToken);
        return outcome is DeleteOutcome.Deleted or DeleteOutcome.MovedToRecycleBin;
    }

    private void MarkStorageFolderEmptied(string folderPath)
    {
        var normalized = Path.TrimEndingDirectorySeparator(folderPath);
        _folderBrowserExpanded.RemoveWhere(p =>
            p.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        _folderBrowserPreviewFiles.Remove(folderPath);
        _folderBrowserPreviewFiles.Remove(normalized);
        _folderBrowserPreviewFilesLoading.Remove(folderPath);
        _folderBrowserPreviewFilesLoading.Remove(normalized);
        _folderBrowserCompletedSizes[normalized] = new CompletedFolderSize(normalized, 0, 0, 0, AllocationAttempted: true);
        _folderBrowserQuickSizes[normalized] = 0;

        foreach (var item in _allBiggestFiles
            .Where(file => file.Path.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .ToList())
        {
            _allBiggestFiles.Remove(item);
            _biggestFiles.Remove(item);
        }

        RaisePropertyChanged(nameof(VisibleBiggestFilesText));

        if (string.Equals(Path.TrimEndingDirectorySeparator(_folderBrowserPath), normalized, StringComparison.OrdinalIgnoreCase))
        {
            _ = BrowseFolderAsync(_folderBrowserPath);
            return;
        }

        if (_folderBrowserFileTree is null)
        {
            RebuildFolderBrowserPreview();
        }
        else
        {
            RebuildFolderBrowserRows();
        }
    }

    private void MarkStoragePathDeleted(string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(path);
        _folderBrowserDeletedFiles.Add(normalized);
        _folderBrowserExpanded.RemoveWhere(p =>
            p.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        var parent = Path.GetDirectoryName(normalized);
        if (!string.IsNullOrEmpty(parent))
        {
            _folderBrowserPreviewFiles.Remove(parent);
            _folderBrowserPreviewFilesLoading.Remove(parent);
        }

        var matchingBiggest = _allBiggestFiles
            .Where(item =>
                string.Equals(item.Path, normalized, StringComparison.OrdinalIgnoreCase) ||
                item.Path.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matchingBiggest.Count > 0)
        {
            foreach (var item in matchingBiggest)
            {
                _allBiggestFiles.Remove(item);
                _biggestFiles.Remove(item);
            }

            RaisePropertyChanged(nameof(VisibleBiggestFilesText));
        }

        if (_selectedStorageItem is not null &&
            (string.Equals(Path.TrimEndingDirectorySeparator(_selectedStorageItem.Path), normalized, StringComparison.OrdinalIgnoreCase) ||
             _selectedStorageItem.Path.StartsWith(normalized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedStorageItem = null;
        }

        if (string.Equals(Path.TrimEndingDirectorySeparator(_folderBrowserPath), normalized, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(parent))
        {
            _ = BrowseFolderAsync(parent);
            return;
        }

        if (_folderBrowserFileTree is null)
        {
            RebuildFolderBrowserPreview();
        }
        else
        {
            RebuildFolderBrowserRows();
        }
    }
}
