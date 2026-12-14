using System.ComponentModel;
using System.Diagnostics;
using DevTools.Models;
using DevTools.Infrastructure;
using DevTools.ViewModels;
using DevTools.Services;
using DevTools.Services.DiskCleanup;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Launcher = Windows.System.Launcher;

namespace DevTools;

public sealed partial class MainPage : Page
{
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _refreshTimer;
    private Task? _workflowInitialization;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _liveDisplayTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _resourceTimer;
    private readonly WindowZoomController _windowZoomController;
    private CancellationTokenSource? _selectionCts;
    private bool _isConfirmationDialogOpen;
    private bool _startupRenderRecorded;
    private double _dragStartLeftWidth;
    private double _dragStartRightWidth;

    public MainViewModel ViewModel { get; } = new((Application.Current as App)?.TakeStartupSettingsRead());

    public MainPage()
    {
        this.InitializeComponent();
        DataContext = ViewModel;
        _windowZoomController = new WindowZoomController(RootLayoutGrid);
        RegisterZoomKeyboardAccelerators();
        InitializePanelSplitters();
        ApplyPanelWidths(0);

        ApplyActivePaneState();
        RootLayoutGrid.KeyDown += RootLayoutGrid_KeyDown;

        Loaded += MainPage_Loaded;
        Unloaded += MainPage_Unloaded;
    }

    /// <summary>
    /// Development harness: expands real folders through the same path a click uses and logs how long
    /// the rows take, so folder-expansion speed is measured instead of guessed. Run with --expand-bench.
    /// </summary>
    private async Task RunExpandBenchAsync()
    {
        await Task.Delay(1500);
        string[] targets = [@"C:\Windows", @"C:\Users", @"C:\Program Files"];

        foreach (var path in targets)
        {
            var entry = ViewModel.DiskUsageSections
                .SelectMany(section => section.Entries)
                .FirstOrDefault(candidate => candidate.CanExpand &&
                                             candidate.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                AppLog.Info($"expand-bench: {path} is not listed at top level; skipped.");
                continue;
            }

            var clock = Stopwatch.StartNew();
            entry.ToggleExpanded();
            await ViewModel.EnsureDiskUsageChildrenLoadedAsync(entry, CancellationToken.None);
            clock.Stop();
            AppLog.Info(
                $"expand-bench: {path} -> {entry.Children.Count} children, {entry.FlatChildren.Count} rows " +
                $"in {clock.ElapsedMilliseconds} ms.");

            await Task.Delay(1500);
            AppLog.Info(
                $"expand-bench: {path} still sizing {entry.Children.Count(child => child.IsMeasuring)} of " +
                $"{entry.Children.Count} children.");
            entry.ToggleExpanded();
            await Task.Delay(300);
        }

        // The folder browser path: list a big folder, then expand three of its rows in place.
        var browseClock = Stopwatch.StartNew();
        await ViewModel.BrowseFolderAsync(@"C:\Windows\System32");
        AppLog.Info($"expand-bench: browser listed {ViewModel.FolderBrowserRows.Count} rows in {browseClock.ElapsedMilliseconds} ms.");

        foreach (var row in ViewModel.FolderBrowserRows.Where(candidate => candidate.CanExpand).Take(3).ToList())
        {
            var expandClock = Stopwatch.StartNew();
            ViewModel.ToggleFolderRow(row.Path);
            AppLog.Info(
                $"expand-bench: browser expand '{row.Path}' -> {ViewModel.FolderBrowserRows.Count} rows " +
                $"in {expandClock.ElapsedMilliseconds} ms.");
            await Task.Delay(1200);
        }

        AppLog.Info("expand-bench finished.");
        FolderBrowserCard?.StartBringIntoView();
    }

    private void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppLog.Info("MainPage loaded.");
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        if (!_startupRenderRecorded)
        {
            CompositionTarget.Rendering += MainPage_FirstRendering;
        }

        // Allow pending layout and render work to run before initializing tab data and timers.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!IsLoaded)
            {
                return;
            }

            ApplyLiveDisplayTimerSettings();
            ApplyRefreshTimerSettings();
            ApplyResourceTimerSettings();
            _ = InitializePageAsync();
        });
    }

    private void MainPage_FirstRendering(object? sender, object args)
    {
        CompositionTarget.Rendering -= MainPage_FirstRendering;
        _startupRenderRecorded = true;
        var elapsed = Stopwatch.GetElapsedTime(App.StartupTimestamp);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => AppLog.Info($"Startup first render pass: {elapsed.TotalMilliseconds:F1} ms from app construction."));
    }

    private void MainPage_Unloaded(object sender, RoutedEventArgs e)
    {
        CompositionTarget.Rendering -= MainPage_FirstRendering;
        AppLog.Info("MainPage unloaded.");
        _refreshTimer?.Stop();
        _liveDisplayTimer?.Stop();
        _resourceTimer?.Stop();
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _selectionCts?.Cancel();
        _selectionCts?.Dispose();
    }

    private async void RefreshTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        await ViewModel.RefreshOnTimerAsync(CancellationToken.None);
    }

    private void LiveDisplayTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        ViewModel.RefreshLiveDisplay();
    }

    private async void ResourceTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        await ViewModel.SampleResourcesAsync();
    }

    private async Task InitializePageAsync()
    {
        try
        {
            if (ViewModel.IsWorkflowExplorerVisible)
            {
                await EnsureWorkflowExplorerInitializedAsync();
            }
            else if (ViewModel.IsKillProcessesVisible)
            {
                await ViewModel.EnsureKillProcessesLoadedAsync(CancellationToken.None);
            }
            else if (ViewModel.IsDiskUsageVisible)
            {
                await ViewModel.EnsureDiskUsageLoadedAsync(CancellationToken.None);
            }
            else if (ViewModel.IsOpenWorkVisible)
            {
                await ViewModel.EnsureOpenWorkLoadedAsync(CancellationToken.None);
            }
            else if (ViewModel.IsWorktreesVisible)
            {
                await ViewModel.EnsureWorktreesLoadedAsync(CancellationToken.None);
            }
            else if (ViewModel.IsProjectsVisible)
            {
                await ViewModel.EnsureProjectsLoadedAsync(CancellationToken.None);
            }

            AppLog.Info("InitializePageAsync completed.");

            if (Environment.GetCommandLineArgs().Any(argument =>
                    argument.Equals("--expand-bench", StringComparison.OrdinalIgnoreCase)))
            {
                _ = RunExpandBenchAsync();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("InitializePageAsync failed.", ex);
            ViewModel.StatusMessage = ex.Message;
        }
    }

    private async Task EnsureWorkflowExplorerInitializedAsync()
    {
        if (_workflowInitialization is not null)
        {
            await _workflowInitialization;
            return;
        }

        _workflowInitialization = InitializeWorkflowExplorerAsync();
        await _workflowInitialization;
        ApplyRefreshTimerSettings();
    }

    private async Task InitializeWorkflowExplorerAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await ViewModel.InitializeAsync(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            ViewModel.AuthMessage = "GitHub auth check timed out. Click Reload Auth.";
            ViewModel.StatusMessage = "Workflow Explorer initialization timed out.";
            AppLog.Info("InitializeWorkflowExplorerAsync timed out.");
        }
        catch (Exception ex)
        {
            AppLog.Error("InitializeWorkflowExplorerAsync failed.", ex);
            ViewModel.StatusMessage = ex.Message;
        }
    }

    private async void RefreshNow_Click(object sender, RoutedEventArgs e)
    {
        AppLog.Info("Refresh Now clicked.");
        await ViewModel.RefreshAsync(CancellationToken.None);

        if (ViewModel.IsKillProcessesVisible)
        {
            await ViewModel.RefreshKillProcessesAsync(CancellationToken.None);
        }
        else if (ViewModel.IsDiskUsageVisible)
        {
            await ViewModel.RefreshDiskUsageAsync(CancellationToken.None);
        }
        else if (ViewModel.IsOpenWorkVisible)
        {
            await ViewModel.RefreshOpenWorkAsync(CancellationToken.None);
        }
        else if (ViewModel.IsWorktreesVisible)
        {
            await ViewModel.RefreshWorktreesAsync(CancellationToken.None);
        }
        else if (ViewModel.IsProjectsVisible)
        {
            await ViewModel.RefreshProjectsAsync(CancellationToken.None);
        }
    }

    private void GhLogin_Click(object sender, RoutedEventArgs e)
    {
        AppLog.Info("Sign In With gh clicked.");
        ViewModel.LaunchGhLogin();
    }

    private async void ReloadAuth_Click(object sender, RoutedEventArgs e)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        try
        {
            AppLog.Info("Reload Auth clicked.");
            await ViewModel.ReloadAuthAsync(cts.Token);
            await ViewModel.RefreshAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            ViewModel.AuthMessage = "GitHub auth check timed out. Try Sign In With gh.";
            ViewModel.StatusMessage = "Reload Auth timed out.";
            AppLog.Info("Reload Auth timed out.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Reload Auth failed.", ex);
            ViewModel.StatusMessage = ex.Message;
        }
    }

    private async void AddRepository_Click(object sender, RoutedEventArgs e)
    {
        AppLog.Info("Add Repository clicked.");
        if (!ViewModel.AddRepository())
        {
            return;
        }

        await ViewModel.RefreshAsync(CancellationToken.None);
    }

    private async void RemoveRepository_Click(object sender, RoutedEventArgs e)
    {
        AppLog.Info("Remove Repository clicked.");
        if (sender is not FrameworkElement element || element.Tag is not RepositoryDefinition repository)
        {
            return;
        }

        if (ViewModel.RemoveRepository(repository))
        {
            await ViewModel.RefreshAsync(CancellationToken.None);
        }
    }

    private async void RunsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListView list) ViewModel.SelectedRun = list.SelectedItem as WorkflowRunItem;
        _selectionCts?.Cancel();
        _selectionCts?.Dispose();
        _selectionCts = new CancellationTokenSource();

        try
        {
            AppLog.Info("RunsList selection changed.");
            UpdateRunDetailsExpanders();
            await ViewModel.ResolveSelectedRunAsync(_selectionCts.Token);
            UpdateRunDetailsExpanders();
        }
        catch (OperationCanceledException)
        {
            AppLog.Info("RunsList selection change canceled.");
        }
        catch (Exception ex)
        {
            AppLog.Error("RunsList selection handling failed.", ex);
            ViewModel.StatusMessage = ex.Message;
        }
    }

    private async void UsePat_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.ApplyPersonalAccessToken(PatInputBox.Text))
        {
            return;
        }

        PatInputBox.Text = string.Empty;
        await ViewModel.RefreshAsync(CancellationToken.None);
    }

    private async void ClearPat_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearPersonalAccessToken();
        PatInputBox.Text = string.Empty;
        await ViewModel.RefreshAsync(CancellationToken.None);
    }

    private async void UseGhToken_Click(object sender, RoutedEventArgs e)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        try
        {
            await ViewModel.UseGhTokenAsync(cts.Token);
            await ViewModel.RefreshAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            ViewModel.StatusMessage = "Using gh token timed out.";
            AppLog.Info("Use gh token timed out.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Use gh token failed.", ex);
            ViewModel.StatusMessage = ex.Message;
        }
    }

    private async void OpenLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not string url || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            await Launcher.LaunchUriAsync(uri);
            AppLog.Info($"Opened link: {url}");
        }
    }

    private async void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        var directory = await AppLog.GetLogDirectoryAsync();
        if (directory is null)
        {
            ViewModel.StatusMessage = "No writable log folder was found.";
            return;
        }

        AppLog.Info($"Open Logs clicked. Folder={directory}");
        await Launcher.LaunchFolderPathAsync(directory);
    }

    private void NavigateToResources_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowResources();
        ResourcesScroll.ChangeView(null, 0, null, true);
        ResourcesScroll.Focus(FocusState.Programmatic);
    }

    private void ClearResourceHistory_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ResetResourceHistory();
    }

    private void ToggleAgentSession_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not AgentSessionEntry session)
        {
            return;
        }

        session.ToggleExpanded();
    }

    private async void NavigateToKillProcesses_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowKillProcesses();
        ProcessFilterBox.Focus(FocusState.Programmatic);
        KillProcessesScroll.ChangeView(null, 0, null, true);
        KillProcessesScroll.Focus(FocusState.Programmatic);
        await ViewModel.EnsureKillProcessesLoadedAsync(CancellationToken.None);
    }

    private async void NavigateToRuns_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowWorkflowExplorer();
        RunFilterBox.Focus(FocusState.Programmatic);
        await EnsureWorkflowExplorerInitializedAsync();
    }

    private async void NavigateToDisk_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowDiskUsage();
        await ViewModel.EnsureDiskUsageLoadedAsync(CancellationToken.None);
    }

    private async void NavigateToOpenWork_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowOpenWork();
        OpenWorkScroll.ChangeView(null, 0, null, true);
        OpenWorkScroll.Focus(FocusState.Programmatic);
        await ViewModel.EnsureOpenWorkLoadedAsync(CancellationToken.None);
    }

    private async void NavigateToWorktrees_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowWorktrees();
        ScrollWorktreesToTop();
        WorktreesScroll.Focus(FocusState.Programmatic);
        await ViewModel.EnsureWorktreesLoadedAsync(CancellationToken.None);
    }

    private void ScrollWorktreesToTop()
    {
        if (ViewModel.Worktrees.FirstOrDefault() is { } first)
        {
            WorktreesScroll.ScrollIntoView(first);
        }
    }

    private async void NavigateToProjects_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowProjects();
        ProjectsScroll.ChangeView(null, 0, null, true);
        ProjectsScroll.Focus(FocusState.Programmatic);
        await ViewModel.EnsureProjectsLoadedAsync(CancellationToken.None);
    }

    private async void RefreshProjects_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RefreshProjectsAsync(CancellationToken.None);
    }

    private void CancelProjectsOperation_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelProjectsOperation();
    }

    private void SelectAllProjects_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectAllVisibleProjects();
    }

    private void SelectBuildOutputProjects_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectBuildOutputProjectsOnly();
    }

    private void ClearProjectSelection_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearProjectSelection();
    }

    private async void CleanSelectedProjects_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.GetSelectedProjects();
        if (selected.Count == 0)
        {
            ViewModel.StatusMessage = "No projects selected to clean.";
            return;
        }

        await ConfirmAndCleanProjectsAsync(selected);
    }

    private async void CleanSingleProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ProjectCleanItem item } || !item.CanClean)
        {
            return;
        }

        await ConfirmAndCleanProjectsAsync([item]);
    }

    private async Task ConfirmAndCleanProjectsAsync(IReadOnlyList<ProjectCleanItem> targets)
    {
        var includeDeps = ViewModel.ProjectsIncludeDependencies;
        var totalBytes = targets.Sum(t => t.ReclaimableBytes);
        var folderCount = targets.Sum(t => t.Project.GetTargetArtifacts(includeDeps).Count);

        var lines = new List<string>
        {
            includeDeps
                ? $"Clean build outputs AND dependencies (node_modules, .venv, packages) for {targets.Count} project(s)?"
                : $"Clean safe build outputs (bin, obj, target, .next, dist, __pycache__) for {targets.Count} project(s)?",
            $"Total: {folderCount} folder(s), {CleanupRules.FormatBytes(totalBytes)}.",
            string.Empty
        };

        foreach (var item in targets.Take(12))
        {
            lines.Add($"  [{item.EcosystemLabel}] {item.Name} ({item.SizeDisplay}) - {item.BreakdownText}");
        }

        if (targets.Count > 12)
        {
            lines.Add($"  ...and {targets.Count - 12} more project(s).");
        }

        lines.Add(string.Empty);
        lines.Add(includeDeps
            ? "Dependencies will need npm/bun/pip/dotnet restore before building again. Junctions are skipped."
            : "Source code and dependencies are untouched. Build folders regenerate on your next build.");

        var confirm = await ShowConfirmationDialogAsync(() => new ContentDialog
        {
            Title = $"Clean {targets.Count} Project(s)?",
            Content = new ScrollViewer
            {
                MaxHeight = 340,
                Content = new TextBlock
                {
                    Text = string.Join(Environment.NewLine, lines),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            },
            PrimaryButtonText = $"Clean ({CleanupRules.FormatBytes(totalBytes)})",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        });

        if (confirm != ContentDialogResult.Primary)
        {
            return;
        }

        await ViewModel.CleanProjectsAsync(targets, includeDeps);
    }

    private async void RefreshOpenWork_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RefreshOpenWorkAsync(CancellationToken.None);
    }

    private async void RefreshCleanupOptions_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RefreshCleanupOptionsAsync(CancellationToken.None);
    }

    private async void RunCleanupOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not CleanupOption option || !option.CanRun)
        {
            return;
        }

        switch (option.ActionKind)
        {
            case CleanupActionKind.Navigate:
                if (option.Key == CleanupAdvisor.ProjectsKey)
                {
                    ViewModel.ShowProjects();
                    ProjectsScroll.ChangeView(null, 0, null, true);
                    await ViewModel.EnsureProjectsLoadedAsync(CancellationToken.None);
                    return;
                }

                ViewModel.WorktreeFilter = "Safe to remove";
                ViewModel.ShowWorktrees();
                ScrollWorktreesToTop();
                await ViewModel.EnsureWorktreesLoadedAsync(CancellationToken.None);
                return;

            case CleanupActionKind.OpenFolder:
                if (option.TargetPath is { } folder && Directory.Exists(folder))
                {
                    Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
                }

                return;
        }

        // Every delete is confirmed, with the verdict and exactly what will happen, even for safe options.
        var result = await ShowConfirmationDialogAsync(() => new ContentDialog
        {
            Title = $"{option.Title}?",
            Content = $"{option.WhatHappens}\n\nVerdict: {option.VerdictText}. {option.Reason}\n\nExpected: {option.SizeText}",
            PrimaryButtonText = option.ActionText,
            CloseButtonText = "Cancel",
            DefaultButton = option.Verdict == CleanupVerdict.Safe ? ContentDialogButton.Primary : ContentDialogButton.Close,
            XamlRoot = XamlRoot
        });

        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        await ViewModel.RunCleanupOptionAsync(option, CancellationToken.None);
    }

    private async void RefreshWorktrees_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RefreshWorktreesAsync(CancellationToken.None);
    }

    private async void PruneWorktrees_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.PruneStaleWorktreesAsync(CancellationToken.None);
    }

    private void WorktreeRepository_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WorktreeRepositoryFilter repository })
        {
            ViewModel.SelectWorktreeRepository(repository);
            ScrollWorktreesToTop();
        }
    }

    private async void RemoveWorktree_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not WorktreeItem item || !item.CanRemove)
        {
            return;
        }

        // The default button is always Cancel, and a row with uncommitted files names the loss on its own button,
        // so a stray Enter can never delete work.
        var result = await ShowConfirmationDialogAsync(() => new ContentDialog
        {
            Title = item.IsMissing ? "Prune Worktree Record?" : item.IsDirty ? "Force Remove Worktree?" : "Remove Worktree?",
            Content = new ScrollViewer
            {
                Content = new TextBlock
                {
                    Text = item.BuildRemovalWarning(),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            },
            PrimaryButtonText = item.IsDirty ? "Discard Changes and Remove" : item.RemoveButtonText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        });

        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        AppLog.Info($"Remove worktree confirmed: {item.Path}");
        await ViewModel.RemoveWorktreeAsync(item, CancellationToken.None);
    }

    private void WorktreeSelection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: WorktreeItem item } checkBox)
        {
            item.IsSelected = checkBox.IsChecked == true;
        }
    }

    private void FilterSafeWorktrees_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.FilterToSafeAndSelectAll();
    }

    private void SelectAllWorktrees_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectAllVisibleWorktrees();
    }

    private void SelectSafeWorktrees_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectSafeVisibleWorktrees();
    }

    private void ClearWorktreeSelection_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearWorktreeSelection();
    }

    private void CancelBulkWorktreeRemoval_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelBulkWorktreeRemoval();
    }

    private async void RemoveAllSafeWorktrees_Click(object sender, RoutedEventArgs e)
    {
        var safeItems = ViewModel.GetVisibleSafeWorktrees();
        if (safeItems.Count == 0)
        {
            ViewModel.StatusMessage = "No visible safe-to-remove worktrees.";
            return;
        }

        await ConfirmAndRemoveWorktreesBulkAsync(safeItems);
    }

    private async void RemoveSelectedWorktrees_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.GetSelectedWorktrees();
        if (selected.Count == 0)
        {
            ViewModel.StatusMessage = "No worktrees selected.";
            return;
        }

        await ConfirmAndRemoveWorktreesBulkAsync(selected);
    }

    private async Task ConfirmAndRemoveWorktreesBulkAsync(IReadOnlyList<WorktreeItem> items)
    {
        var plan = WorktreeBulkPolicy.Plan(items.Select(item => item.ToBulkCandidate()));
        if (plan.SafeItems.Count == 0 && plan.ApprovalRequiredItems.Count == 0)
        {
            ViewModel.StatusMessage = "None of the selected worktrees can be bulk-removed.";
            return;
        }

        // Case 1: Only safe worktrees selected (all merged & clean or folder missing).
        if (!plan.RequiresExplicitApproval)
        {
            var deleteMergedBranchesBox = new CheckBox
            {
                Content = "Also delete merged local git branches (safe git branch -d only)",
                IsChecked = false
            };

            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new ScrollViewer
            {
                MaxHeight = 320,
                Content = new TextBlock
                {
                    Text = plan.BuildConfirmationSummary(includeApprovalRequired: false),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                }
            });
            body.Children.Add(deleteMergedBranchesBox);

            var anySafeUnknownSize = plan.SafeItems.Any(i => !i.IsMissing && !i.IsSizeKnown);
            var safeButtonLabel = plan.SafeBytes == 0 && anySafeUnknownSize
                ? $"Remove {plan.SafeItems.Count} Safe"
                : $"Remove {plan.SafeItems.Count} Safe ({WorktreeItem.FormatBytes(plan.SafeBytes)})";

            var confirm = await ShowConfirmationDialogAsync(() => new ContentDialog
            {
                Title = $"Remove {plan.SafeItems.Count} Safe Worktree(s)?",
                Content = body,
                PrimaryButtonText = safeButtonLabel,
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            });

            if (confirm != ContentDialogResult.Primary)
            {
                return;
            }

            await ViewModel.RemoveWorktreesBulkAsync(
                items,
                explicitApprovalGranted: false,
                deleteBranches: deleteMergedBranchesBox.IsChecked == true,
                allowUnmergedBranchDelete: false);
            return;
        }

        // Case 2: Selection contains unmerged branches, open PRs, dirty files, or detached commits.
        // Safety rule: disallow deleting unmerged/unsafe worktrees by default; require explicit approval.
        var guardBody = new StackPanel { Spacing = 10 };
        guardBody.Children.Add(new TextBlock
        {
            Text = "Some selected worktrees have unmerged branches, open pull requests, or uncommitted files. Bulk removal blocks them by default.",
            TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        guardBody.Children.Add(new ScrollViewer
        {
            MaxHeight = 300,
            Content = new TextBlock
            {
                Text = plan.BuildConfirmationSummary(includeApprovalRequired: false),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            }
        });

        if (plan.SafeItems.Count > 0)
        {
            var guardResult = await ShowConfirmationDialogAsync(() => new ContentDialog
            {
                Title = "Unmerged or Dirty Worktrees Selected",
                Content = guardBody,
                PrimaryButtonText = $"Remove Safe Only ({plan.SafeItems.Count})",
                SecondaryButtonText = "Approve Unmerged Removal...",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            });

            if (guardResult == ContentDialogResult.Primary)
            {
                await ViewModel.RemoveWorktreesBulkAsync(
                    items,
                    explicitApprovalGranted: false,
                    deleteBranches: false,
                    allowUnmergedBranchDelete: false);
                return;
            }

            if (guardResult != ContentDialogResult.Secondary)
            {
                return;
            }

            // Allow WinUI/Uno to finish tearing down Dialog 1 before opening Dialog 2.
            await Task.Delay(50);
        }

        // Explicit approval prompt for unmerged/dirty/unsafe worktrees.
        var ackCheckBox = new CheckBox
        {
            Content = $"I approve removing {plan.ApprovalRequiredItems.Count} unmerged/unsafe worktree folder(s).",
            IsChecked = false
        };
        var deleteUnmergedBranchCheckBox = new CheckBox
        {
            Content = "Also force-delete their unmerged local branches (git branch -D - cannot be undone)",
            IsChecked = false
        };
        var phraseBox = new TextBox
        {
            Header = "Type APPROVE to unlock removal",
            PlaceholderText = "APPROVE"
        };

        var approvalPanel = new StackPanel { Spacing = 10 };
        approvalPanel.Children.Add(new ScrollViewer
        {
            MaxHeight = 260,
            Content = new TextBlock
            {
                Text = plan.BuildConfirmationSummary(includeApprovalRequired: true),
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            }
        });
        approvalPanel.Children.Add(ackCheckBox);
        approvalPanel.Children.Add(deleteUnmergedBranchCheckBox);
        approvalPanel.Children.Add(phraseBox);

        var totalTargets = plan.SafeItems.Count + plan.ApprovalRequiredItems.Count;
        var approvalResult = await ShowConfirmationDialogAsync(() =>
        {
            var dialog = new ContentDialog
            {
                Title = $"Approve Removing {totalTargets} Worktree(s)?",
                Content = approvalPanel,
                PrimaryButtonText = $"Remove All ({totalTargets})",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false,
                XamlRoot = XamlRoot
            };

            void UpdateEnabled()
            {
                dialog.IsPrimaryButtonEnabled =
                    ackCheckBox.IsChecked == true &&
                    string.Equals(phraseBox.Text?.Trim(), "APPROVE", StringComparison.OrdinalIgnoreCase);
            }

            ackCheckBox.Checked += (_, _) => UpdateEnabled();
            ackCheckBox.Unchecked += (_, _) => UpdateEnabled();
            phraseBox.TextChanged += (_, _) => UpdateEnabled();
            return dialog;
        });

        if (approvalResult != ContentDialogResult.Primary)
        {
            return;
        }

        var deleteUnmergedBranches = deleteUnmergedBranchCheckBox.IsChecked == true;
        await ViewModel.RemoveWorktreesBulkAsync(
            items,
            explicitApprovalGranted: true,
            deleteBranches: deleteUnmergedBranches,
            allowUnmergedBranchDelete: deleteUnmergedBranches);
    }

    private async Task<ContentDialogResult> ShowConfirmationDialogAsync(Func<ContentDialog> createDialog)
    {
        // WinUI throws if another dialog is open, including a second click on the same row.
        // All cleanup confirmations share this guard until the active dialog has closed.
        if (_isConfirmationDialogOpen)
        {
            AppLog.Info("Confirmation skipped because a dialog is already open.");
            return ContentDialogResult.None;
        }

        _isConfirmationDialogOpen = true;
        try
        {
            var dialog = createDialog();
            AppLog.Info($"Opening confirmation: {dialog.Title}");
            return await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("Confirmation dialog failed.", ex);
            ViewModel.StatusMessage = $"Could not open confirmation. Nothing was removed. {ex.Message}";
            return ContentDialogResult.None;
        }
        finally
        {
            _isConfirmationDialogOpen = false;
        }
    }

    private async void RefreshKillProcesses_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RefreshKillProcessesAsync(CancellationToken.None);
    }

    private void OpenSystemInformer_Click(object sender, RoutedEventArgs e) => OpenInspector(null);

    private async void ConnectFirefox_Click(object sender, RoutedEventArgs e)
    {
        var port = new NumberBox { Header = "Local Firefox port", Value = 63419, Minimum = 1024, Maximum = 65535 };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = "Connect to Firefox's local developer server to show tab names beside process memory. Enable the developer server in Firefox first. Private and unloaded tabs are excluded.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 460
        });
        content.Children.Add(port);
        content.Children.Add(new TextBlock { Text = FirefoxTabBridge.Status, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 });
        var dialog = new ContentDialog
        {
            Title = "Connect Firefox tabs", Content = content,
            PrimaryButtonText = "Connect", CloseButtonText = "Cancel", XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await FirefoxTabBridge.ConnectAsync((int)port.Value);
            await ViewModel.RefreshKillProcessesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppLog.Error("Firefox connection failed.", ex);
            await new ContentDialog
            {
                Title = "Firefox connection", Content = FirefoxTabBridge.Status,
                CloseButtonText = "Close", XamlRoot = XamlRoot
            }.ShowAsync();
        }
    }

    private void InspectProcess_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int processId } && processId > 0)
            OpenInspector(processId);
    }

    private async void OpenInspector(int? processId)
    {
        try
        {
            new SystemInformerIntegration().Open(processId);
            AppLog.Info($"Opened official System Informer. ProcessId={processId}");
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not open System Informer.", ex);
            await new ContentDialog
            {
                Title = "System Informer", Content = ex.Message,
                CloseButtonText = "Close", XamlRoot = XamlRoot
            }.ShowAsync();
        }
    }

    private void SortProcesses_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.Tag is string tag &&
            Enum.TryParse<ProcessSortColumn>(tag, out var column))
            ViewModel.SortProcesses(column);
    }

    private void SelectActivity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: AppActivityEntry activity }) ViewModel.SelectedActivity = activity;
    }

    private async void EndActivityProcess_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AppActivityEntry activity } || !activity.CanEndProcess) return;
        ViewModel.SelectedActivity = activity;
        var processId = activity.ProcessId!.Value;
        DateTime? processStartedAt = null;
        async Task<bool> StillMatchesAsync()
        {
            if (activity.ProcessId != processId) return false;
            var titles = await FirefoxTabBridge.ReadProcessTitlesAsync();
            if (!titles.TryGetValue(processId, out var names) ||
                !names.Split(Environment.NewLine).Contains(activity.Title, StringComparer.Ordinal)) return false;
            try
            {
                using var process = Process.GetProcessById(processId);
                if (!process.ProcessName.Equals("firefox", StringComparison.OrdinalIgnoreCase)) return false;
                var startedAt = process.StartTime;
                if (processStartedAt is not null && processStartedAt != startedAt) return false;
                processStartedAt = startedAt;
                return true;
            }
            catch (ArgumentException) { return false; }
        }
        try
        {
            if (!await StillMatchesAsync())
            {
                await new ContentDialog { Title = "Tab process changed", Content = "Refresh or reconnect Firefox before ending this process.",
                    CloseButtonText = "Close", XamlRoot = XamlRoot }.ShowAsync();
                return;
            }
            var dialog = new ContentDialog
            {
                Title = "End shared Firefox process?",
                Content = $"End PID {processId} for '{activity.Title}'? Other tabs sharing this process will also stop. If this is Firefox's main process, Firefox will close.",
                PrimaryButtonText = "End process", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (!await StillMatchesAsync()) { ViewModel.StatusMessage = "The tab process changed. Nothing was ended."; return; }
            await ViewModel.KillProcessAsync(processId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not end the Firefox tab process.", ex);
            ViewModel.StatusMessage = "Could not end the tab process. Refresh Firefox and try again.";
        }
    }

    private void SelectProcess_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProcessKillEntry entry }) ViewModel.SelectedProcess = entry;
    }

    private void ProcessActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ProcessKillEntry entry } anchor) return;
        ViewModel.SelectedProcess = entry;
        var menu = new MenuFlyout();
        var details = new MenuFlyoutItem { Text = "Show details", Tag = entry };
        details.Click += SelectProcess_Click;
        var inspect = new MenuFlyoutItem { Text = "Inspect in System Informer", Tag = entry.ProcessId, IsEnabled = entry.CanKill };
        inspect.Click += InspectProcess_Click;
        var copy = new MenuFlyoutItem { Text = "Copy name, PID and full path", Tag = entry };
        copy.Click += CopyProcessInfo_Click;
        var end = new MenuFlyoutItem { Text = "End process...", Tag = entry.ProcessId, IsEnabled = entry.CanKill };
        end.Click += KillProcess_Click;
        menu.Items.Add(details);
        menu.Items.Add(inspect);
        menu.Items.Add(copy);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(end);
        menu.ShowAt(anchor);
    }

    private void ProcessGroupActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ProcessKillSection section } anchor) return;
        var menu = new MenuFlyout();
        var end = new MenuFlyoutItem { Text = "End all processes...", Tag = section,
            IsEnabled = section.Entries.Any(entry => entry.CanKill) };
        end.Click += KillProcessSection_Click;
        menu.Items.Add(end);
        menu.ShowAt(anchor);
    }

    private void ToggleProcessSection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not ProcessKillSection section)
        {
            return;
        }

        ViewModel.ToggleProcessSection(section);
    }

    private async void ToggleDiskEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not DiskUsageEntry entry)
        {
            return;
        }

        ViewModel.SelectStorageEntry(entry);

        if (!entry.IsExpanded && entry.CanExpand && !entry.HasLoadedChildren)
        {
            await ViewModel.EnsureDiskUsageChildrenLoadedAsync(entry, CancellationToken.None);
        }

        entry.ToggleExpanded();
    }

    private void BrowseDrive_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string root })
        {
            _ = ViewModel.BrowseFolderAsync(root);
        }
    }

    private void OpenFolderInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path })
        {
            return;
        }

        if (!Directory.Exists(path))
        {
            ViewModel.StatusMessage = $"Folder could not be resolved: {path}";
            return;
        }

        OpenExistingPath(path);
    }

    private void StorageRowPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args) =>
        ApplyStorageRowShade(args.Element, args.Index);

    private void StorageRowIndexChanged(ItemsRepeater sender, ItemsRepeaterElementIndexChangedEventArgs args) =>
        ApplyStorageRowShade(args.Element, args.NewIndex);

    private static void ApplyStorageRowShade(UIElement element, int index)
    {
        if (element is FrameworkElement row && row.FindName("AlternateRowShade") is Border shade)
        {
            shade.Visibility = index % 2 == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void ToggleFolderRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string path })
        {
            ViewModel.ToggleFolderRow(path);
        }
    }

    private void BrowseUp_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.BrowseFolderUp();
    }

    private void CopyProcessInfo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not ProcessKillEntry entry)
        {
            return;
        }

        var dataPackage = new DataPackage();
        dataPackage.SetText(entry.CopyText);
        Clipboard.SetContent(dataPackage);
        ViewModel.StatusMessage = $"Copied process details for PID {entry.ProcessId}.";
        AppLog.Info($"Copied process details for PID {entry.ProcessId}.");
    }

    private void RegisterZoomKeyboardAccelerators()
    {
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        RegisterZoomAccelerator(VirtualKey.Add, VirtualKeyModifiers.Control, zoomIn: true);
        RegisterZoomAccelerator(VirtualKey.Subtract, VirtualKeyModifiers.Control, zoomIn: false);
    }

    private void RootLayoutGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var controlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if (!controlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            return;
        }

        switch (e.Key)
        {
            case (VirtualKey)187:
            case (VirtualKey)107:
                ApplyWindowZoom(zoomIn: true);
                e.Handled = true;
                break;
            case (VirtualKey)189:
            case (VirtualKey)109:
                ApplyWindowZoom(zoomIn: false);
                e.Handled = true;
                break;
        }
    }

    private void ApplyWindowZoom(bool zoomIn)
    {
        if (zoomIn)
        {
            _windowZoomController.Increase();
        }
        else
        {
            _windowZoomController.Decrease();
        }

        ViewModel.StatusMessage = $"Window zoom: {_windowZoomController.Scale:P0}";
    }

    private void RegisterZoomAccelerator(VirtualKey key, VirtualKeyModifiers modifiers, bool zoomIn)
    {
        var accelerator = new KeyboardAccelerator
        {
            Key = key,
            Modifiers = modifiers
        };
        accelerator.Invoked += (_, args) =>
        {
            ApplyWindowZoom(zoomIn);
            args.Handled = true;
        };
        KeyboardAccelerators.Add(accelerator);
    }

    private async void KillProcess_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not int processId || processId <= 0)
        {
            return;
        }

        var entry = ViewModel.KillProcessSections.SelectMany(section => section.Entries).FirstOrDefault(item => item.ProcessId == processId);
        if (entry is not null) ViewModel.SelectedProcess = entry;
        var name = entry?.DisplayName ?? "Process";
        var dialog = new ContentDialog
        {
            Title = "End process?",
            Content = $"End {name} (PID {processId}) and all of its subprocesses?",
            PrimaryButtonText = "End process",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        await ViewModel.KillProcessAsync(processId, CancellationToken.None);
    }

    private async void KillProcessSection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not ProcessKillSection section)
        {
            return;
        }

        var killableCount = section.Entries.Count(entry => entry.CanKill);
        if (killableCount == 0)
        {
            ViewModel.StatusMessage = $"No killable processes in {section.Title}.";
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Kill Process Group?",
            Content = $"Kill all {killableCount} process(es) in {section.Title} and their subprocess trees?",
            PrimaryButtonText = "Kill All",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        await ViewModel.KillProcessSectionAsync(section, CancellationToken.None);
    }

    private async void RefreshDiskUsage_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RefreshDiskUsageAsync(CancellationToken.None);
    }

    private async void StartBiggestFilesScan_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.StartBiggestFilesScanAsync();
    }

    private void CancelBiggestFilesScan_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelBiggestFilesScan();
    }

    /// <summary>
    /// Bulk Cleanup measures first, shows what would go, and only deletes after the user
    /// confirms. The measured pass deletes nothing.
    /// </summary>
    private async void BulkCleanup_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBulkCleanupRunning)
        {
            ViewModel.StatusMessage = "A bulk cleanup is already running.";
            return;
        }

        if (!ViewModel.IsBulkCleanupAvailable)
        {
            ViewModel.StatusMessage = ViewModel.BulkCleanupAvailabilityText;
            return;
        }

        var preview = await ViewModel.PreviewBulkCleanupAsync();
        if (!preview.Started)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = preview.Succeeded ? "Run the cleanup for real?" : "Cleanup preview failed",
            Content = BuildBulkCleanupDialogText(preview),
            PrimaryButtonText = preview.Succeeded ? "Clean Up Now" : null,
            CloseButtonText = preview.Succeeded ? "Cancel" : "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (!preview.Succeeded)
        {
            await dialog.ShowAsync();
            return;
        }

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            ViewModel.StatusMessage = "Bulk cleanup canceled. Nothing was deleted.";
            return;
        }

        await ViewModel.RunBulkCleanupAsync();
    }

    private void CancelBulkCleanup_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.CancelBulkCleanup();
    }

    private static string BuildBulkCleanupDialogText(DiskCleanupResult preview)
    {
        if (!preview.Succeeded)
        {
            return $"{preview.Message}\n\nOpen the Cleanup report in the Storage pane for the full output.";
        }

        var lines = new List<string>
        {
            "A dry run already measured this machine. These lanes would be deleted:",
            string.Empty
        };

        foreach (var lane in preview.Report.Lanes)
        {
            var items = lane.ItemCount is null ? string.Empty : $" ({lane.ItemCount} items)";
            lines.Add($"  {DiskCleanupService.FormatSize(lane.Bytes),10}  {lane.Lane}{items}");
        }

        lines.Add(string.Empty);
        lines.Add($"Total reclaimable: {DiskCleanupService.FormatSize(preview.Report.TotalReclaimableBytes)}");
        lines.Add(string.Empty);
        lines.Add("This runs your configured cleanup script with -Execute. Deleted caches and build outputs cannot be undone.");
        return string.Join(Environment.NewLine, lines);
    }

    private void SetBiggestFilesRootSystem_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.BiggestFilesScanRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
    }

    private void SetBiggestFilesRootActiveFolder_Click(object sender, RoutedEventArgs e)
    {
        var active = ViewModel.FolderBrowserPath;
        ViewModel.BiggestFilesScanRoot = !string.IsNullOrWhiteSpace(active)
            ? active
            : Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
    }

    private void SetBiggestFilesRootUserProfile_Click(object sender, RoutedEventArgs e)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        ViewModel.BiggestFilesScanRoot = !string.IsNullOrWhiteSpace(profile)
            ? profile
            : Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
    }

    private async void RestartAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBiggestFilesScanning)
        {
            ViewModel.StatusMessage = "Cancel the running scan before restarting as admin.";
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Restart as Administrator?",
            Content = "DevTools will close and relaunch with administrator rights so it can read the NTFS Master File Table directly. A Windows UAC prompt will appear.",
            PrimaryButtonText = "Restart",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        if (ViewModel.RequestRestartAsAdmin())
        {
            Application.Current.Exit();
        }
    }

    private void RevealBiggestFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not string rawPath || string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        if (File.Exists(rawPath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{rawPath}\"",
                UseShellExecute = true
            });
            AppLog.Info($"Revealed file in Explorer: {rawPath}");
            return;
        }

        ViewModel.StatusMessage = $"File no longer exists: {rawPath}";
    }

    private void CopyBiggestFilePath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not BiggestFileEntry entry)
        {
            return;
        }

        var dataPackage = new DataPackage();
        dataPackage.SetText(entry.CopyText);
        Clipboard.SetContent(dataPackage);
        ViewModel.StatusMessage = $"Copied path: {entry.Path}";
    }

    private async void DeleteBiggestFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not BiggestFileEntry entry)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Delete File?",
            Content = $"Permanently delete this file?\n\n{entry.Path}\n\nSize: {entry.Usage}",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        await ViewModel.DeleteBiggestFileAsync(entry, CancellationToken.None);
    }

    private void RepositoryExpander_Expanding(Expander sender, ExpanderExpandingEventArgs args) =>
        EnsureRepositorySetupLoaded();

    private void EnsureRepositorySetupLoaded()
    {
        if (RepositorySetupContent is null)
        {
            FindName(nameof(RepositorySetupContent));
        }
    }

    private async void NavigateToRepos_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowWorkflowExplorer();
        EnsureRepositorySetupLoaded();
        RepositoryExpander.IsExpanded = true;
        OwnerInputBox.Focus(FocusState.Programmatic);
        await EnsureWorkflowExplorerInitializedAsync();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ProcessFilterText))
            KillProcessesScroll?.ChangeView(null, 0, null, true);

        if (e.PropertyName is nameof(MainViewModel.AutoRefreshEnabled) or nameof(MainViewModel.RefreshIntervalSeconds))
        {
            ApplyRefreshTimerSettings();
        }

        if (e.PropertyName is nameof(MainViewModel.ResourceIntervalSeconds) or
            nameof(MainViewModel.ResourceMonitoringEnabled))
        {
            ApplyResourceTimerSettings();
        }

        if (e.PropertyName == nameof(MainViewModel.ActiveTab))
        {
            ApplyActivePaneState();
        }

        if (ViewModel.IsKillProcessesVisible &&
            e.PropertyName is nameof(MainViewModel.HasSelectedActivity) or nameof(MainViewModel.HasSelectedProcess))
        {
            EnsureSelectedProcessDetailsLoaded();
        }

        if (e.PropertyName == nameof(MainViewModel.NeedsLiveDisplayUpdates))
        {
            ApplyLiveDisplayTimerSettings();
        }

        if (e.PropertyName is nameof(MainViewModel.SelectedRun))
        {
            UpdateRunDetailsExpanders();
            RunStatusBadge.Visibility = ViewModel.IsWorkflowExplorerVisible && ViewModel.HasSelectedRun ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ApplyRefreshTimerSettings()
    {
        if (_workflowInitialization?.IsCompletedSuccessfully != true)
        {
            return;
        }

        _refreshTimer?.Stop();
        if (!IsLoaded || !ViewModel.AutoRefreshEnabled)
        {
            AppLog.Info("Refresh timer paused.");
            return;
        }

        if (_refreshTimer is null)
        {
            _refreshTimer = DispatcherQueue.CreateTimer();
            _refreshTimer.Tick += RefreshTimer_Tick;
        }

        _refreshTimer.Interval = TimeSpan.FromSeconds(ViewModel.RefreshIntervalSeconds);
        _refreshTimer.Start();
        AppLog.Info($"Refresh timer active. Interval={ViewModel.RefreshIntervalSeconds}s");
    }

    private void ApplyLiveDisplayTimerSettings()
    {
        if (!IsLoaded || !ViewModel.NeedsLiveDisplayUpdates)
        {
            _liveDisplayTimer?.Stop();
            return;
        }

        if (_liveDisplayTimer is null)
        {
            _liveDisplayTimer = DispatcherQueue.CreateTimer();
            _liveDisplayTimer.Interval = TimeSpan.FromMilliseconds(500);
            _liveDisplayTimer.Tick += LiveDisplayTimer_Tick;
        }

        if (!_liveDisplayTimer.IsRunning)
        {
            _liveDisplayTimer.Start();
        }
    }

    /// <summary>
    /// Sampling runs regardless of which tab is showing so the history is already populated when the user
    /// switches to Resources after noticing the machine struggling.
    /// </summary>
    private void ApplyResourceTimerSettings()
    {
        _resourceTimer?.Stop();

        if (!IsLoaded || !ViewModel.ResourceMonitoringEnabled)
        {
            AppLog.Info("Resource monitor paused.");
            return;
        }

        if (_resourceTimer is null)
        {
            _resourceTimer = DispatcherQueue.CreateTimer();
            _resourceTimer.Tick += ResourceTimer_Tick;
        }

        _resourceTimer.Interval = TimeSpan.FromSeconds(ViewModel.ResourceIntervalSeconds);
        _resourceTimer.Start();
        AppLog.Info($"Resource monitor active. Interval={ViewModel.ResourceIntervalSeconds}s");
    }

    private void ApplyActivePaneState()
    {
        var context = WorkspaceContext.For(ViewModel.ActiveTab);
        var isKillVisible = context.ShowProcesses;
        var isWorkflowVisible = context.ShowRuns;
        var isDiskVisible = context.ShowStorage;
        var isResourcesVisible = context.ShowSystem;
        var isOpenWorkVisible = context.ShowOpenWork;
        var isWorktreesVisible = context.ShowWorktrees;
        var isProjectsVisible = context.ShowProjects;

        SetDeferredPaneVisibility(KillProcessesContentPane, nameof(KillProcessesContentPane), isKillVisible);
        SetDeferredPaneVisibility(WorkflowContentPane, nameof(WorkflowContentPane), isWorkflowVisible);
        SetDeferredPaneVisibility(DiskContentPane, nameof(DiskContentPane), isDiskVisible);
        SetDeferredPaneVisibility(ResourcesContentPane, nameof(ResourcesContentPane), isResourcesVisible);
        SetDeferredPaneVisibility(OpenWorkContentPane, nameof(OpenWorkContentPane), isOpenWorkVisible);
        SetDeferredPaneVisibility(WorktreesContentPane, nameof(WorktreesContentPane), isWorktreesVisible);
        SetDeferredPaneVisibility(ProjectsContentPane, nameof(ProjectsContentPane), isProjectsVisible);

        RunDetailsBorder.Visibility = Visibility.Visible;
        Grid.SetColumnSpan(MainContentBorder, 1);
        var firstRunDetailsLoad = isWorkflowVisible && DetailsScroll is null;
        SetDeferredPaneVisibility(DetailsScroll, nameof(DetailsScroll), isWorkflowVisible);
        SetDeferredPaneVisibility(ProcessDetailsScroll, nameof(ProcessDetailsScroll), isKillVisible);
        SetDeferredPaneVisibility(StorageOverviewScroll, nameof(StorageOverviewScroll), isDiskVisible);
        SetDeferredPaneVisibility(OpenWorkDetailsScroll, nameof(OpenWorkDetailsScroll), isOpenWorkVisible);
        SetDeferredPaneVisibility(WorktreesDetailsScroll, nameof(WorktreesDetailsScroll), isWorktreesVisible);
        SetDeferredPaneVisibility(ProjectsDetailsScroll, nameof(ProjectsDetailsScroll), isProjectsVisible);
        SetDeferredPaneVisibility(SystemOverviewScroll, nameof(SystemOverviewScroll), isResourcesVisible);
        if (isKillVisible)
        {
            EnsureSelectedProcessDetailsLoaded();
        }

        if (firstRunDetailsLoad)
        {
            UpdateRunDetailsExpanders();
        }
        RunStatusBadge.Visibility = isWorkflowVisible && ViewModel.HasSelectedRun ? Visibility.Visible : Visibility.Collapsed;

        ApplyTabButtonState(ResourcesNavigationButton, ResourcesActiveBackdrop, ResourcesActiveIndicator, isResourcesVisible);
        ApplyTabButtonState(ProcessesNavigationButton, ProcessesActiveBackdrop, ProcessesActiveIndicator, isKillVisible);
        ApplyTabButtonState(RunsNavigationButton, RunsActiveBackdrop, RunsActiveIndicator, isWorkflowVisible);
        ApplyTabButtonState(StorageNavigationButton, StorageActiveBackdrop, StorageActiveIndicator, isDiskVisible);
        ApplyTabButtonState(OpenWorkNavigationButton, OpenWorkActiveBackdrop, OpenWorkActiveIndicator, isOpenWorkVisible);
        ApplyTabButtonState(WorktreesNavigationButton, WorktreesActiveBackdrop, WorktreesActiveIndicator, isWorktreesVisible);
        ApplyTabButtonState(ProjectsNavigationButton, ProjectsActiveBackdrop, ProjectsActiveIndicator, isProjectsVisible);
    }

    private void EnsureSelectedProcessDetailsLoaded()
    {
        if (ViewModel.HasSelectedActivity && SelectedActivityDetails is null)
        {
            FindName(nameof(SelectedActivityDetails));
        }

        if (ViewModel.HasSelectedProcess && SelectedProcessDetails is null)
        {
            FindName(nameof(SelectedProcessDetails));
        }
    }

    private void SetDeferredPaneVisibility(FrameworkElement? pane, string name, bool visible)
    {
        if (pane is null && visible)
        {
            pane = (FrameworkElement)FindName(name);
        }

        if (pane is not null)
        {
            pane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void InitializePanelSplitters()
    {
        LeftPanelSplitter.DragStarted += (_, _) =>
        {
            _dragStartLeftWidth = LeftNavColumn.Width.Value;
        };
        LeftPanelSplitter.DragDelta += (_, deltaX) =>
        {
            var nextLeft = PanelLayoutCalculator.ApplyLeftSplitterDelta(
                WorkspaceContentGrid.ActualWidth,
                _dragStartLeftWidth,
                DetailsColumn.Width.Value,
                deltaX);
            LeftNavColumn.Width = new GridLength(nextLeft, GridUnitType.Pixel);
            ViewModel.UpdatePanelWidths(nextLeft, DetailsColumn.Width.Value, persist: false);
        };
        LeftPanelSplitter.DragCompleted += (_, _) =>
        {
            ViewModel.UpdatePanelWidths(LeftNavColumn.Width.Value, DetailsColumn.Width.Value, persist: true);
        };
        LeftPanelSplitter.ResetRequested += (_, _) =>
        {
            ViewModel.UpdatePanelWidths(PanelLayoutCalculator.DefaultLeftPanelWidth, ViewModel.RightPanelWidth, persist: true);
            ApplyPanelWidths(WorkspaceContentGrid.ActualWidth);
        };

        RightPanelSplitter.DragStarted += (_, _) =>
        {
            _dragStartRightWidth = DetailsColumn.Width.Value;
        };
        RightPanelSplitter.DragDelta += (_, deltaX) =>
        {
            var nextRight = PanelLayoutCalculator.ApplyRightSplitterDelta(
                WorkspaceContentGrid.ActualWidth,
                LeftNavColumn.Width.Value,
                _dragStartRightWidth,
                deltaX);
            DetailsColumn.Width = new GridLength(nextRight, GridUnitType.Pixel);
            ViewModel.UpdatePanelWidths(LeftNavColumn.Width.Value, nextRight, persist: false);
        };
        RightPanelSplitter.DragCompleted += (_, _) =>
        {
            ViewModel.UpdatePanelWidths(LeftNavColumn.Width.Value, DetailsColumn.Width.Value, persist: true);
        };
        RightPanelSplitter.ResetRequested += (_, _) =>
        {
            ViewModel.UpdatePanelWidths(ViewModel.LeftPanelWidth, PanelLayoutCalculator.DefaultRightPanelWidth, persist: true);
            ApplyPanelWidths(WorkspaceContentGrid.ActualWidth);
        };
    }

    private void WorkspaceContentGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyPanelWidths(e.NewSize.Width);
    }

    private void ApplyPanelWidths(double availableWidth)
    {
        var resolved = PanelLayoutCalculator.ResolveWidths(
            availableWidth,
            ViewModel.LeftPanelWidth,
            ViewModel.RightPanelWidth);
        LeftNavColumn.Width = new GridLength(resolved.LeftWidth, GridUnitType.Pixel);
        DetailsColumn.Width = new GridLength(resolved.RightWidth, GridUnitType.Pixel);
    }

    private void SelectFolderBrowserRow_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FolderBrowserRow row } container)
        {
            return;
        }

        if (IsInsideInteractiveButton(e.OriginalSource as DependencyObject, container))
        {
            return;
        }

        ViewModel.SelectStorageFolderRow(row);
        if (row.CanExpand)
        {
            ViewModel.ToggleFolderRow(row.Path);
        }
    }

    private static bool IsInsideInteractiveButton(DependencyObject? source, DependencyObject stopAt)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, stopAt))
        {
            if (current is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private async void DeleteFolderBrowserPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FolderBrowserRow row } || !row.CanDelete)
        {
            return;
        }

        await ConfirmAndDeleteStoragePathAsync(row.Path, row.SizeText);
    }

    private async void DeleteSelectedStoragePath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: StorageContextSelection selection } || !selection.CanDeletePath)
        {
            return;
        }

        await ConfirmAndDeleteStoragePathAsync(selection.Path, selection.SizeText);
    }

    private async void DeletePath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not string rawPath || string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        await ConfirmAndDeleteStoragePathAsync(rawPath, sizeText: null);
    }

    private async Task ConfirmAndDeleteStoragePathAsync(string rawPath, string? sizeText)
    {
        var targetPath = rawPath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(targetPath) || (!Directory.Exists(targetPath) && !File.Exists(targetPath)))
        {
            ViewModel.StatusMessage = $"Nothing to delete at {rawPath}; it no longer exists.";
            return;
        }

        var isDirectory = Directory.Exists(targetPath);
        var kind = isDirectory ? "folder" : "file";

        if (PathDeletionService.Classify(targetPath) == DeleteRisk.Protected)
        {
            await DeleteProtectedPathAsync(targetPath, kind, emptyOnly: false);
            return;
        }

        var sizeLine = string.IsNullOrWhiteSpace(sizeText) || sizeText == "-" ? string.Empty : $"\n\nSize: {sizeText}";
        var permanentCheckBox = new CheckBox
        {
            Content = "Delete permanently (fast, frees disk space immediately)",
            IsChecked = false
        };
        var explanationText = new TextBlock
        {
            Text = $"{targetPath}{sizeLine}\n\nBy default, it moves to the Recycle Bin so it can still be restored.",
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(explanationText);
        body.Children.Add(permanentCheckBox);

        var result = await ShowConfirmationDialogAsync(() =>
        {
            var dialog = new ContentDialog
            {
                Title = $"Delete this {kind}?",
                Content = body,
                PrimaryButtonText = "Delete",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };

            void UpdateDeleteLabel()
            {
                var isPermanent = permanentCheckBox.IsChecked == true;
                dialog.PrimaryButtonText = isPermanent ? "Delete permanently" : "Delete";
                explanationText.Text = isPermanent
                    ? $"{targetPath}{sizeLine}\n\nPermanent fast delete skips the Recycle Bin and frees disk space right away. This cannot be undone."
                    : $"{targetPath}{sizeLine}\n\nBy default, it moves to the Recycle Bin so it can still be restored.";
            }

            permanentCheckBox.Checked += (_, _) => UpdateDeleteLabel();
            permanentCheckBox.Unchecked += (_, _) => UpdateDeleteLabel();
            return dialog;
        });

        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        await ViewModel.DeleteStoragePathAsync(
            targetPath,
            allowProtected: false,
            CancellationToken.None,
            permanent: permanentCheckBox.IsChecked == true);
    }

    /// <summary>
    /// A system file or folder is never deleted or emptied on one click. It needs the app to run as administrator
    /// and an explicit typed DELETE confirmation in the dialog.
    /// </summary>
    private async Task DeleteProtectedPathAsync(string targetPath, string kind, bool emptyOnly)
    {
        var verb = emptyOnly ? "empty" : "delete";
        var actionTitle = emptyOnly ? $"Empty this system {kind}?" : $"Delete this system {kind}?";
        var primaryText = emptyOnly ? "Empty permanently" : "Delete permanently";

        if (!PathDeletionService.IsElevated)
        {
            await ShowConfirmationDialogAsync(() => new ContentDialog
            {
                Title = "Administrator rights required",
                Content = $"{targetPath} is a protected system {kind}. DevTools will not {verb} it without administrator rights.\n\n" +
                          "Close DevTools and open it from the administrator shortcut, then try again.",
                PrimaryButtonText = "OK",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            });
            return;
        }

        var confirmationBox = new TextBox { PlaceholderText = "Type DELETE" };
        var dialog = new ContentDialog
        {
            Title = actionTitle,
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"{targetPath}\n\nThis is a protected system location. Changes are permanent, not moved to the " +
                               "Recycle Bin, and Windows may stop working correctly.\n\nType DELETE to allow it.",
                        TextWrapping = TextWrapping.Wrap
                    },
                    confirmationBox
                }
            },
            PrimaryButtonText = primaryText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!string.Equals(confirmationBox.Text.Trim(), "DELETE", StringComparison.Ordinal))
            {
                args.Cancel = true;
                confirmationBox.Header = "Type DELETE exactly to allow this.";
            }
        };

        var result = await ShowConfirmationDialogAsync(() => dialog);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        if (emptyOnly)
        {
            await ViewModel.EmptyStorageFolderAsync(targetPath, allowProtected: true, CancellationToken.None);
        }
        else
        {
            await ViewModel.DeleteStoragePathAsync(targetPath, allowProtected: true, CancellationToken.None);
        }
    }

    private void SelectDiskUsageEntry_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DiskUsageEntry entry })
        {
            ViewModel.SelectStorageEntry(entry);
        }
    }

    private void SelectBiggestFile_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BiggestFileEntry file })
        {
            ViewModel.SelectBiggestFile(file);
        }
    }

    private void BrowseSelectedStorage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string path } && !string.IsNullOrWhiteSpace(path))
        {
            _ = ViewModel.BrowseFolderAsync(path);
        }
    }

    private void SelectOpenPullRequest_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OpenPullRequestItem item })
        {
            ViewModel.SelectOpenPullRequest(item);
        }
    }

    private void SelectPreviewOpenPullRequest_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: OpenPullRequestItem item })
        {
            ViewModel.SelectOpenPullRequest(item);
        }
    }

    private void SelectWorktree_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WorktreeItem item })
        {
            ViewModel.SelectWorktree(item);
        }
    }

    private void SelectPreviewWorktree_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WorktreeItem item })
        {
            ViewModel.SelectWorktree(item);
        }
    }

    private void SelectProject_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProjectCleanItem item })
        {
            ViewModel.SelectProject(item);
        }
    }

    private void SelectPreviewProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProjectCleanItem item })
        {
            ViewModel.SelectProject(item);
        }
    }

    private void CopyText_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string text } || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        ViewModel.StatusMessage = $"Copied: {text}";
    }

    private static void ApplyTabButtonState(Button button, Border activeBackdrop, Border activeIndicator, bool isActive)
    {
        activeBackdrop.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        activeIndicator.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        button.Opacity = isActive ? 1.0 : 0.80;
        button.FontWeight = isActive ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
    }

    private void UpdateRunDetailsExpanders()
    {
        if (TriggerDetailsExpander is not { } trigger || PullRequestDescriptionExpander is not { } pullRequest)
        {
            return;
        }

        var selectedRun = ViewModel.SelectedRun;
        trigger.IsExpanded = selectedRun?.HasTriggerDetails == true;
        pullRequest.IsExpanded = selectedRun?.HasRunDescription == true;
    }

    private void OpenPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not string rawPath || string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        var targetPath = FindExistingPath(rawPath);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            ViewModel.StatusMessage = $"Path could not be resolved: {rawPath}";
            return;
        }

        OpenExistingPath(targetPath);
    }

    private void OpenExistingPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            AppLog.Info($"Opened path: {path}");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ViewModel.StatusMessage = $"Could not open {path}: {ex.Message}";
            AppLog.Error($"Could not open {path}.", ex);
        }
    }

    private async void ClearFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.Tag is not string rawPath || string.IsNullOrWhiteSpace(rawPath))
        {
            return;
        }

        var targetPath = rawPath.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(targetPath) || !Directory.Exists(targetPath))
        {
            ViewModel.StatusMessage = $"Folder could not be resolved: {rawPath}";
            return;
        }

        if (!DiskUsageEntry.IsClearableDirectory(targetPath))
        {
            ViewModel.StatusMessage = $"Empty Folder is disabled for {targetPath}.";
            return;
        }

        if (PathDeletionService.Classify(targetPath) == DeleteRisk.Protected)
        {
            await DeleteProtectedPathAsync(targetPath, "folder", emptyOnly: true);
            return;
        }

        var result = await ShowConfirmationDialogAsync(() => new ContentDialog
        {
            Title = "Empty Folder Contents?",
            Content = $"Permanently delete everything inside this folder and keep the folder itself?\n\n{targetPath}",
            PrimaryButtonText = "Empty Folder",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        });
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        var (outcome, _) = await ViewModel.EmptyStorageFolderAsync(targetPath, allowProtected: false, CancellationToken.None);
        if (outcome == DeleteOutcome.Deleted && ViewModel.IsDiskUsageVisible)
        {
            await ViewModel.RefreshDiskUsageAsync(CancellationToken.None);
        }
    }

    private static string? FindExistingPath(string rawPath)
    {
        var candidate = rawPath.Trim().Trim('"');
        while (!string.IsNullOrWhiteSpace(candidate))
        {
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                return candidate;
            }

            candidate = Path.GetDirectoryName(candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        return null;
    }
}
