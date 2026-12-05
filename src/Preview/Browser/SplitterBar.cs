using System;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Preview.Browser;

/// <summary>
/// A thin vertical bar that resizes a grid column when dragged left or right.
/// </summary>
public sealed partial class SplitterBar : Grid
{
    private bool _dragging;
    private double _startX;
    private double _startWidth;

    public SplitterBar()
    {
        Width = 6;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        PointerCaptureLost += (_, _) => Finish();
    }

    /// <summary>The column this bar resizes.</summary>
    public ColumnDefinition? Target { get; set; }

    /// <summary>True when the column grows as the bar moves left (a pane on the right side).</summary>
    public bool Invert { get; set; }

    public double MinSize { get; set; } = 120;

    public double MaxSize { get; set; } = 900;

    /// <summary>Raised once a drag ends, with the column's new width.</summary>
    public event EventHandler<double>? Resized;

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Target is null) return;
        _dragging = true;
        _startX = e.GetCurrentPoint(null).Position.X;
        _startWidth = Target.ActualWidth > 0 ? Target.ActualWidth : Target.Width.Value;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || Target is null) return;
        double delta = e.GetCurrentPoint(null).Position.X - _startX;
        if (Invert) delta = -delta;
        double width = Math.Clamp(_startWidth + delta, MinSize, MaxSize);
        Target.Width = new GridLength(width);
        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        ReleasePointerCapture(e.Pointer);
        Finish();
        e.Handled = true;
    }

    private void Finish()
    {
        if (!_dragging) return;
        _dragging = false;
        if (Target is not null) Resized?.Invoke(this, Target.Width.Value);
    }
}
