using DevTools.Services.FolderSizes;

namespace DevTools.Models;

/// <summary>
/// Context card payload for the Storage right-hand inspector panel.
/// </summary>
public sealed class StorageContextSelection
{
    public required string Title { get; init; }

    public required string Path { get; init; }

    public required string Kind { get; init; }

    public required string SizeText { get; init; }

    public string SecondaryMetricText { get; init; } = string.Empty;

    public string DetailText { get; init; } = string.Empty;

    public string PriorityText { get; init; } = string.Empty;

    public bool CanOpenInExplorer { get; init; }

    public bool CanBrowseHere { get; init; }

    public bool CanClearFolder { get; init; }

    public bool CanDeleteFile { get; init; }

    public bool CanDeletePath { get; init; }

    public string DeleteActionText => CanDeleteFile ? "Delete File" : "Delete Folder";

    public bool HasSecondaryMetric => !string.IsNullOrWhiteSpace(SecondaryMetricText);

    public bool HasDetail => !string.IsNullOrWhiteSpace(DetailText);

    public bool HasPriority => !string.IsNullOrWhiteSpace(PriorityText);

    public static string FormatPriorityLabel(FolderPriorityResult priority) => priority.Tier switch
    {
        FolderPriorityTier.High => "High priority (sized first)",
        FolderPriorityTier.Low => "Low priority (sized after hot folders)",
        _ => "Normal priority"
    };
}
