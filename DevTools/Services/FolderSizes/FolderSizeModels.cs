using DevTools.Services.BiggestFiles;

namespace DevTools.Services.FolderSizes;

/// <summary>A directory ranked by the total size of the files beneath it.</summary>
public sealed record FolderSizeHit(
    string FullPath,
    long SizeBytes,
    IReadOnlyList<FolderSizeHit> Children);

/// <summary>Parameters for a largest-folders scan.</summary>
public sealed record FolderSizeRequest(
    string ScanRoot,
    int TopCount,
    int ChildrenPerFolder = 10,
    bool AllowMft = true);

/// <summary>Streaming progress snapshot published during a folder-size scan.</summary>
public sealed record FolderSizeProgress(
    string Phase,
    long RecordsParsed,
    long RecordCount,
    TimeSpan Elapsed,
    IReadOnlyList<FolderSizeHit> CurrentTop,
    bool IsCompleted)
{
    public IReadOnlyList<FileSizeHit>? BiggestFilesSoFar { get; init; }
}

/// <summary>Final result of a folder-size scan.</summary>
public sealed record FolderSizeResult(
    IReadOnlyList<FolderSizeHit> Top,
    long RecordsParsed,
    TimeSpan Elapsed,
    string EngineName,
    string? Warning);

/// <summary>Describes which engine a folder-size scan will use and why.</summary>
public sealed record FolderSizeEngineSelection(bool UseMft, string EngineName, string Reason);

internal readonly record struct CompletedFolderSize(
    string Path, long? LogicalBytes, long? AllocatedBytes, long FileCount, bool AllocationAttempted);

internal readonly record struct LiveFolderSize(string Path, long Bytes);

internal readonly record struct LiveFolderRow(string Name, string Path, int Depth, long ScannedBytes,
    bool IsSettled, bool HasExactSize, bool CanExpand, bool IsExpanded);

internal sealed record LiveFolderView(long ScannedBytes, IReadOnlyList<LiveFolderRow> Rows, bool? HasMore);

/// <summary>Progress of an all-folders scan of one drive.</summary>
public sealed record FolderScanProgress(
    string DriveRoot,
    string EngineName,
    string Message,
    long ItemsSeen,
    TimeSpan Elapsed)
{
    public IReadOnlyList<FileSizeHit>? BiggestFilesSoFar { get; init; }
    internal IReadOnlyList<CompletedFolderSize> CompletedFolders { get; init; } = [];
    internal IReadOnlyList<LiveFolderSize> LiveSubfolders { get; init; } = [];
    internal ParallelFolderWalker.LogicalFolderWalk? LiveWalk { get; init; }
}
