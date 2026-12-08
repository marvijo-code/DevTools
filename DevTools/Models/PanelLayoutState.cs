namespace DevTools.Models;

/// <summary>
/// Pure width calculation and clamping for the three-column workspace layout
/// (left navigation rail, middle main workspace, and right context panel).
/// </summary>
public static class PanelLayoutCalculator
{
    public const double DefaultLeftPanelWidth = 124.0;
    public const double MinLeftPanelWidth = 96.0;
    public const double MaxLeftPanelWidth = 300.0;

    public const double DefaultRightPanelWidth = 420.0;
    public const double MinRightPanelWidth = 240.0;
    public const double MaxRightPanelWidth = 960.0;

    public const double MinMiddlePanelWidth = 320.0;
    public const double SplitterWidth = 10.0;

    public static double NormalizeLeftWidth(double? value)
    {
        if (value is not double width || double.IsNaN(width) || double.IsInfinity(width) || width <= 0)
        {
            return DefaultLeftPanelWidth;
        }

        return Math.Clamp(Math.Round(width), MinLeftPanelWidth, MaxLeftPanelWidth);
    }

    public static double NormalizeRightWidth(double? value)
    {
        if (value is not double width || double.IsNaN(width) || double.IsInfinity(width) || width <= 0)
        {
            return DefaultRightPanelWidth;
        }

        return Math.Clamp(Math.Round(width), MinRightPanelWidth, MaxRightPanelWidth);
    }

    /// <summary>
    /// Resolves safe pixel widths for left, middle, and right panels within <paramref name="availableWidth"/>
    /// so no panel collapses or clips when the window is resized.
    /// </summary>
    public static PanelWidths ResolveWidths(double availableWidth, double preferredLeftWidth, double preferredRightWidth)
    {
        var left = NormalizeLeftWidth(preferredLeftWidth);
        var right = NormalizeRightWidth(preferredRightWidth);

        if (double.IsNaN(availableWidth) || double.IsInfinity(availableWidth) || availableWidth <= 0)
        {
            return new PanelWidths(left, MinMiddlePanelWidth, right);
        }

        var usable = Math.Max(0, availableWidth - (2 * SplitterWidth));
        var minTotal = MinLeftPanelWidth + MinMiddlePanelWidth + MinRightPanelWidth;
        if (usable <= minTotal)
        {
            var scale = usable > 0 ? usable / minTotal : 0;
            return new PanelWidths(
                Math.Round(MinLeftPanelWidth * scale),
                Math.Round(MinMiddlePanelWidth * scale),
                Math.Round(MinRightPanelWidth * scale));
        }

        // First cap left so middle + right can at least meet their minimums.
        var maxAllowedLeft = Math.Min(MaxLeftPanelWidth, usable - MinMiddlePanelWidth - MinRightPanelWidth);
        left = Math.Clamp(left, MinLeftPanelWidth, Math.Max(MinLeftPanelWidth, maxAllowedLeft));

        // Next cap right so middle stays at least MinMiddlePanelWidth.
        var maxAllowedRight = Math.Min(MaxRightPanelWidth, usable - left - MinMiddlePanelWidth);
        right = Math.Clamp(right, MinRightPanelWidth, Math.Max(MinRightPanelWidth, maxAllowedRight));

        var middle = Math.Max(MinMiddlePanelWidth, usable - left - right);
        return new PanelWidths(Math.Round(left), Math.Round(middle), Math.Round(right));
    }

    /// <summary>Applies a horizontal drag delta to the left splitter without moving the right panel.</summary>
    public static double ApplyLeftSplitterDelta(double availableWidth, double startLeftWidth, double currentRightWidth, double deltaX)
    {
        var usable = availableWidth > 0 ? Math.Max(0, availableWidth - (2 * SplitterWidth)) : double.PositiveInfinity;
        var right = NormalizeRightWidth(currentRightWidth);
        var maxLeft = double.IsInfinity(usable)
            ? MaxLeftPanelWidth
            : Math.Min(MaxLeftPanelWidth, Math.Max(MinLeftPanelWidth, usable - right - MinMiddlePanelWidth));
        return Math.Clamp(Math.Round(startLeftWidth + deltaX), MinLeftPanelWidth, Math.Max(MinLeftPanelWidth, maxLeft));
    }

    /// <summary>Applies a horizontal drag delta to the right splitter without moving the left panel.</summary>
    public static double ApplyRightSplitterDelta(double availableWidth, double currentLeftWidth, double startRightWidth, double deltaX)
    {
        var usable = availableWidth > 0 ? Math.Max(0, availableWidth - (2 * SplitterWidth)) : double.PositiveInfinity;
        var left = NormalizeLeftWidth(currentLeftWidth);
        var maxRight = double.IsInfinity(usable)
            ? MaxRightPanelWidth
            : Math.Min(MaxRightPanelWidth, Math.Max(MinRightPanelWidth, usable - left - MinMiddlePanelWidth));
        return Math.Clamp(Math.Round(startRightWidth - deltaX), MinRightPanelWidth, Math.Max(MinRightPanelWidth, maxRight));
    }
}

public readonly record struct PanelWidths(double LeftWidth, double MiddleWidth, double RightWidth);
