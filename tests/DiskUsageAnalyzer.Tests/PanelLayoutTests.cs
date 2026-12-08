using System.Text.Json;
using DevTools.Models;
using Xunit;

namespace DiskUsageAnalyzer.Tests;

public sealed class PanelLayoutTests
{
    [Fact]
    public void NormalizeWidths_ClampsInvalidAndOutOfRangeValues()
    {
        Assert.Equal(PanelLayoutCalculator.DefaultLeftPanelWidth, PanelLayoutCalculator.NormalizeLeftWidth(null));
        Assert.Equal(PanelLayoutCalculator.DefaultLeftPanelWidth, PanelLayoutCalculator.NormalizeLeftWidth(double.NaN));
        Assert.Equal(PanelLayoutCalculator.MinLeftPanelWidth, PanelLayoutCalculator.NormalizeLeftWidth(10));
        Assert.Equal(PanelLayoutCalculator.MaxLeftPanelWidth, PanelLayoutCalculator.NormalizeLeftWidth(999));

        Assert.Equal(PanelLayoutCalculator.DefaultRightPanelWidth, PanelLayoutCalculator.NormalizeRightWidth(null));
        Assert.Equal(PanelLayoutCalculator.MinRightPanelWidth, PanelLayoutCalculator.NormalizeRightWidth(50));
        Assert.Equal(PanelLayoutCalculator.MaxRightPanelWidth, PanelLayoutCalculator.NormalizeRightWidth(4000));
    }

    [Fact]
    public void ResolveWidths_PreservesSavedPreferencesWhenWindowHasRoom()
    {
        var resolved = PanelLayoutCalculator.ResolveWidths(1600, preferredLeftWidth: 210, preferredRightWidth: 520);

        Assert.Equal(210, resolved.LeftWidth);
        Assert.Equal(520, resolved.RightWidth);
        Assert.Equal(1600 - (2 * PanelLayoutCalculator.SplitterWidth) - 210 - 520, resolved.MiddleWidth);
    }

    [Fact]
    public void ResolveWidths_ClampsRightSoMiddleNeverCollapsesOnNarrowWindow()
    {
        var resolved = PanelLayoutCalculator.ResolveWidths(900, preferredLeftWidth: 220, preferredRightWidth: 650);

        Assert.Equal(220, resolved.LeftWidth);
        Assert.True(resolved.MiddleWidth >= PanelLayoutCalculator.MinMiddlePanelWidth);
        Assert.True(resolved.RightWidth >= PanelLayoutCalculator.MinRightPanelWidth);
        Assert.Equal(900 - (2 * PanelLayoutCalculator.SplitterWidth), resolved.LeftWidth + resolved.MiddleWidth + resolved.RightWidth);
    }

    [Fact]
    public void ApplySplitterDeltas_RespectBoundsAndProtectMiddlePanel()
    {
        var widenedLeft = PanelLayoutCalculator.ApplyLeftSplitterDelta(1400, startLeftWidth: 124, currentRightWidth: 420, deltaX: 80);
        Assert.Equal(204, widenedLeft);

        var clampedLeft = PanelLayoutCalculator.ApplyLeftSplitterDelta(1400, startLeftWidth: 124, currentRightWidth: 420, deltaX: 500);
        Assert.Equal(PanelLayoutCalculator.MaxLeftPanelWidth, clampedLeft);

        var widenedRight = PanelLayoutCalculator.ApplyRightSplitterDelta(1400, currentLeftWidth: 124, startRightWidth: 420, deltaX: -120);
        Assert.Equal(540, widenedRight);

        var narrowedRight = PanelLayoutCalculator.ApplyRightSplitterDelta(1400, currentLeftWidth: 124, startRightWidth: 420, deltaX: 400);
        Assert.Equal(PanelLayoutCalculator.MinRightPanelWidth, narrowedRight);
    }

    [Fact]
    public void AppSettings_RoundTripsPanelWidthsAndRecentAccessedFolders()
    {
        var when = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        var original = new AppSettings
        {
            LeftPanelWidth = 188,
            RightPanelWidth = 510,
            RecentAccessedFolders =
            [
                new FolderAccessRecord { Path = @"C:\dev\DevTools", AccessCount = 7, LastAccessedUtc = when }
            ]
        };

        var file = Path.GetTempFileName();
        try
        {
            var json = JsonSerializer.Serialize(original, AppSettingsJsonContext.Default.AppSettings);
            File.WriteAllText(file, json);

            var loaded = Assert.IsType<AppSettings>(AppSettings.Read(file));
            Assert.Equal(188, loaded.LeftPanelWidth);
            Assert.Equal(510, loaded.RightPanelWidth);
            var folder = Assert.Single(loaded.RecentAccessedFolders!);
            Assert.Equal(@"C:\dev\DevTools", folder.Path);
            Assert.Equal(7, folder.AccessCount);
            Assert.Equal(when, folder.LastAccessedUtc);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
