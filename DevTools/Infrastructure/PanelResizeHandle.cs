using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace DevTools.Infrastructure;

/// <summary>
/// Draggable vertical splitter between workspace columns with west-east resize cursor,
/// hover highlight, pointer capture, and double-click reset.
/// </summary>
public sealed class PanelResizeHandle : Grid
{
    private readonly Border _grip;
    private bool _isDragging;
    private double _dragStartX;

    public event EventHandler? DragStarted;
    public event EventHandler<double>? DragDelta;
    public event EventHandler? DragCompleted;
    public event EventHandler? ResetRequested;

    public PanelResizeHandle()
    {
        Width = 10;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        _grip = new Border
        {
            Width = 3,
            Height = 40,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.28,
            Background = TryResolveBrush("TextFillColorSecondaryBrush") ?? new SolidColorBrush(Microsoft.UI.Colors.Gray)
        };
        Children.Add(_grip);

        try
        {
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        }
        catch
        {
            // Ignore on renderers that do not expose system resize cursors.
        }

        PointerEntered += OnPointerEntered;
        PointerExited += OnPointerExited;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerCaptureLost;
        DoubleTapped += OnDoubleTapped;
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging)
        {
            _grip.Opacity = 0.72;
            _grip.Height = 64;
        }
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging)
        {
            _grip.Opacity = 0.28;
            _grip.Height = 40;
        }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var reference = Parent as UIElement ?? this;
        _dragStartX = e.GetCurrentPoint(reference).Position.X;
        _isDragging = CapturePointer(e.Pointer);
        if (_isDragging)
        {
            _grip.Opacity = 1.0;
            _grip.Height = 96;
            DragStarted?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        var reference = Parent as UIElement ?? this;
        var currentX = e.GetCurrentPoint(reference).Position.X;
        DragDelta?.Invoke(this, currentX - _dragStartX);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        EndDrag(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_isDragging)
        {
            EndDrag(pointer: null);
        }
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        ResetRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void EndDrag(Pointer? pointer)
    {
        _isDragging = false;
        if (pointer is not null)
        {
            ReleasePointerCapture(pointer);
        }

        _grip.Opacity = 0.28;
        _grip.Height = 40;
        DragCompleted?.Invoke(this, EventArgs.Empty);
    }

    private static Brush? TryResolveBrush(string resourceKey)
    {
        return Application.Current?.Resources.TryGetValue(resourceKey, out var value) == true
            ? value as Brush
            : null;
    }
}
