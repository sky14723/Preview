using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace Preview.Viewer;

/// <summary>
/// GPU image surface (Win2D). Zoom, pan and view rotation are applied as a transform,
/// so the decoded bitmap is never copied or re-decoded while you interact with it.
/// </summary>
public sealed partial class ImageView : UserControl
{
    private const double MinZoom = 0.01;
    private const double MaxZoom = 32;
    private const double ZoomStep = 1.25;

    private CanvasBitmap? _bitmap;
    private CanvasBitmap? _second;  // the other page in two-page view
    private bool _rightToLeft;      // two-page view: first page on the right (Japanese comics)
    private bool _compare;          // compare view: _bitmap on the left half, _second on the right, same zoom and pan
    private string _leftLabel = string.Empty, _rightLabel = string.Empty;
    private int _rotation;        // quarter turns, clockwise
    private double _zoom = 1;     // 1.0 = one image pixel per screen pixel
    private bool _fit = true;
    private Vector2 _pan;         // offset from the centre, in DIPs
    private bool _dragging;
    private Point _dragStart;
    private Vector2 _panStart;

    private IReadOnlyList<AnimationFrame>? _frames;
    private int _frameIndex;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _frameTimer;

    public ImageView()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            StopAnimation();
            Surface.RemoveFromVisualTree();
        };
    }

    /// <summary>Plays animation frames (all the same size as the image just set); null stops.</summary>
    public void SetFrames(IReadOnlyList<AnimationFrame>? frames)
    {
        StopAnimation();
        if (frames is not { Count: > 1 }) return;
        _frames = frames;
        _frameIndex = 0;
        _frameTimer ??= DispatcherQueue.CreateTimer();
        _frameTimer.IsRepeating = false;
        _frameTimer.Tick += FrameTimer_Tick;
        _frameTimer.Interval = frames[0].Delay;
        _frameTimer.Start();
    }

    private void FrameTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_frames is null) return;
        _frameIndex = (_frameIndex + 1) % _frames.Count;
        _bitmap = _frames[_frameIndex].Bitmap;
        Surface.Invalidate();
        sender.Interval = _frames[_frameIndex].Delay;
        sender.Start();
    }

    private void StopAnimation()
    {
        if (_frameTimer is not null)
        {
            _frameTimer.Stop();
            _frameTimer.Tick -= FrameTimer_Tick;
        }

        _frames = null;
    }

    public event EventHandler? ZoomChanged;

    public double Zoom => _bitmap is null ? 0 : _zoom;

    public bool IsFitToWindow => _fit;

    public void SetImage(CanvasBitmap bitmap) => SetPages(bitmap, null, false);

    /// <summary>
    /// Shows two pages side by side as one picture, both scaled to the taller one's height.
    /// <paramref name="rightToLeft"/> puts <paramref name="first"/> on the right.
    /// </summary>
    public void SetPages(CanvasBitmap first, CanvasBitmap? second, bool rightToLeft)
    {
        StopAnimation();
        _compare = false;
        _bitmap = first;
        _second = second;
        _rightToLeft = rightToLeft;
        _rotation = 0;
        _pan = Vector2.Zero;
        _fit = true;
        Message.Text = string.Empty;
        UpdateFit();
        Surface.Invalidate();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Two pictures side by side, each in its own half, at the same zoom and moved together, so the
    /// same spot of both can be looked at. When already comparing, the zoom and position stay.
    /// </summary>
    public void SetCompare(CanvasBitmap left, CanvasBitmap right, string leftLabel, string rightLabel)
    {
        StopAnimation();
        bool keep = _compare && _bitmap is not null && !_fit;
        _compare = true;
        _bitmap = left;
        _second = right;
        _leftLabel = leftLabel;
        _rightLabel = rightLabel;
        Message.Text = string.Empty;
        if (keep)
        {
            ClampPan();
        }
        else
        {
            _rotation = 0;
            _pan = Vector2.Zero;
            _fit = true;
            UpdateFit();
        }

        Surface.Invalidate();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Width of the area one picture is shown in (half the view when comparing).</summary>
    private double PaneWidth => _compare && _second is not null ? Surface.ActualWidth / 2 : Surface.ActualWidth;

    public void ShowMessage(string text)
    {
        StopAnimation();
        _bitmap = null;
        _second = null;
        Message.Text = text;
        Surface.Invalidate();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    public void FitToWindow()
    {
        _fit = true;
        UpdateFit();
        Surface.Invalidate();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ShowActualSize() => ZoomAt(1.0, ViewCenter);

    public void ZoomIn() => ZoomAt(_zoom * ZoomStep, ViewCenter);

    public void ZoomOut() => ZoomAt(_zoom / ZoomStep, ViewCenter);

    public void Rotate(int quarterTurns)
    {
        if (_bitmap is null) return;
        _rotation = (((_rotation + quarterTurns) % 4) + 4) % 4;
        if (_fit) UpdateFit(); else ClampPan();
        Surface.Invalidate();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    private float RasterScale => Surface.Dpi / 96f;

    private Point ViewCenter => new(Surface.ActualWidth / 2, Surface.ActualHeight / 2);

    private (double Width, double Height) RotatedSize
    {
        get
        {
            if (_bitmap is null) return (0, 0);
            var (w, h) = ContentSize;
            return _rotation % 2 == 0 ? (w, h) : (h, w);
        }
    }

    /// <summary>Size of what is shown before rotation: one picture, or two pages side by side.</summary>
    private (float Width, float Height) ContentSize
    {
        get
        {
            if (_bitmap is null) return (0, 0);
            var a = _bitmap.SizeInPixels;
            if (_second is null) return (a.Width, a.Height);
            var b = _second.SizeInPixels;
            if (_compare) return (Math.Max(a.Width, b.Width), Math.Max(a.Height, b.Height));
            float h = Math.Max(a.Height, b.Height);
            return ((a.Width * h / Math.Max(1, a.Height)) + (b.Width * h / Math.Max(1, b.Height)), h);
        }
    }

    private void UpdateFit()
    {
        if (_bitmap is null) return;
        var (w, h) = RotatedSize;
        double viewW = (PaneWidth - (_compare ? 8 : 0)) * RasterScale;
        double viewH = Surface.ActualHeight * RasterScale;
        if (viewW <= 0 || viewH <= 0 || w <= 0 || h <= 0) return;

        // Shrink large images to fit, but never enlarge small ones.
        _zoom = Math.Min(1.0, Math.Min(viewW / w, viewH / h));
        _pan = Vector2.Zero;
    }

    private void ZoomAt(double newZoom, Point anchor)
    {
        if (_bitmap is null) return;
        newZoom = Math.Clamp(newZoom, MinZoom, MaxZoom);

        // Keep the image point under the anchor where it is.
        // When comparing, each half has its own centre; zoom around the one under the pointer.
        float centerX = _compare && _second is not null
            ? (float)(anchor.X < Surface.ActualWidth / 2 ? Surface.ActualWidth / 4 : Surface.ActualWidth * 3 / 4)
            : (float)(Surface.ActualWidth / 2);
        var viewCenter = new Vector2(centerX, (float)(Surface.ActualHeight / 2));
        var imageCenter = viewCenter + _pan;
        var p = new Vector2((float)anchor.X, (float)anchor.Y);
        float ratio = (float)(newZoom / _zoom);
        _pan = p - ((p - imageCenter) * ratio) - viewCenter;

        _zoom = newZoom;
        _fit = false;
        ClampPan();
        Surface.Invalidate();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ClampPan()
    {
        if (_bitmap is null) return;
        var (w, h) = RotatedSize;
        float scale = (float)(_zoom / RasterScale);
        float maxX = Math.Max(0, (((float)w * scale) - (float)PaneWidth) / 2);
        float maxY = Math.Max(0, (((float)h * scale) - (float)Surface.ActualHeight) / 2);
        _pan = new Vector2(Math.Clamp(_pan.X, -maxX, maxX), Math.Clamp(_pan.Y, -maxY, maxY));
    }

    /// <summary>The graphics device was lost (driver update, GPU reset, sleep): pictures must be decoded again.</summary>
    public event EventHandler? DeviceLost;

    private void Surface_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        // An exception thrown out of Win2D's Draw ends the whole app (a "stowed exception"),
        // so drawing problems are caught here and the picture is reloaded or a message shown.
        try
        {
            Draw(sender, args);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"image draw: {ex}");
            CrashLog.Write(ex);
            StopAnimation();
            _bitmap = null;
            _second = null;
            if (sender.Device.IsDeviceLost(ex.HResult))
            {
                DispatcherQueue.TryEnqueue(() => DeviceLost?.Invoke(this, EventArgs.Empty));
            }
            else
            {
                Message.Text = $"그림을 그리지 못했어요.\n{ex.Message}";
            }
        }
    }

    private void Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_bitmap is null) return;

        float scale = (float)(_zoom / RasterScale);
        var size = _bitmap.SizeInPixels;
        var (contentW, contentH) = ContentSize;
        var transform =
            Matrix3x2.CreateTranslation(-contentW / 2f, -contentH / 2f) *
            Matrix3x2.CreateRotation(_rotation * MathF.PI / 2) *
            Matrix3x2.CreateScale(scale) *
            Matrix3x2.CreateTranslation((float)(sender.ActualWidth / 2) + _pan.X, (float)(sender.ActualHeight / 2) + _pan.Y);

        var interpolation = _zoom < 1
            ? CanvasImageInterpolation.HighQualityCubic
            : _zoom >= 4 ? CanvasImageInterpolation.NearestNeighbor : CanvasImageInterpolation.Linear;

        var ds = args.DrawingSession;
        if (_compare && _second is not null)
        {
            DrawCompare(sender, ds, scale, interpolation);
            return;
        }

        ds.Transform = transform;
        // Bitmaps are created at 96 DPI, so one DIP in bitmap space equals one image pixel.
        if (_second is null)
        {
            ds.DrawImage(_bitmap, 0, 0, new Rect(0, 0, size.Width, size.Height), 1f, interpolation);
            return;
        }

        var other = _second.SizeInPixels;
        float firstW = size.Width * contentH / Math.Max(1, size.Height);
        float secondW = other.Width * contentH / Math.Max(1, other.Height);
        var firstRect = new Rect(_rightToLeft ? secondW : 0, 0, firstW, contentH);
        var secondRect = new Rect(_rightToLeft ? 0 : firstW, 0, secondW, contentH);
        ds.DrawImage(_bitmap, firstRect, new Rect(0, 0, size.Width, size.Height), 1f, interpolation);
        ds.DrawImage(_second, secondRect, new Rect(0, 0, other.Width, other.Height), 1f, interpolation);
    }

    private void DrawCompare(CanvasControl sender, CanvasDrawingSession ds, float scale, CanvasImageInterpolation interpolation)
    {
        float half = (float)(sender.ActualWidth / 2);
        float height = (float)sender.ActualHeight;
        for (int side = 0; side < 2; side++)
        {
            var bitmap = side == 0 ? _bitmap! : _second!;
            var size = bitmap.SizeInPixels;
            var pane = new Rect(side * half, 0, half, height);
            ds.Transform = Matrix3x2.Identity;
            using (ds.CreateLayer(1f, pane))
            {
                ds.Transform =
                    Matrix3x2.CreateTranslation(-size.Width / 2f, -size.Height / 2f) *
                    Matrix3x2.CreateRotation(_rotation * MathF.PI / 2) *
                    Matrix3x2.CreateScale(scale) *
                    Matrix3x2.CreateTranslation((side * half) + (half / 2) + _pan.X, (height / 2) + _pan.Y);
                ds.DrawImage(bitmap, 0, 0, new Rect(0, 0, size.Width, size.Height), 1f, interpolation);
            }
        }

        ds.Transform = Matrix3x2.Identity;
        ds.DrawLine(half, 0, half, height, Windows.UI.Color.FromArgb(160, 255, 255, 255), 1.5f);

        using var format = new Microsoft.Graphics.Canvas.Text.CanvasTextFormat { FontSize = 13, FontFamily = "Segoe UI", WordWrapping = Microsoft.Graphics.Canvas.Text.CanvasWordWrapping.NoWrap };
        for (int side = 0; side < 2; side++)
        {
            string label = side == 0 ? _leftLabel : _rightLabel;
            if (label.Length == 0) continue;
            using var layout = new Microsoft.Graphics.Canvas.Text.CanvasTextLayout(ds, label, format, half - 32, 24) { TrimmingSign = Microsoft.Graphics.Canvas.Text.CanvasTrimmingSign.Ellipsis };
            layout.TrimmingGranularity = Microsoft.Graphics.Canvas.Text.CanvasTextTrimmingGranularity.Character;
            var box = layout.LayoutBounds;
            float x = (side * half) + 12, y = 12;
            ds.FillRoundedRectangle(x - 6, y - 3, (float)box.Width + 12, (float)box.Height + 6, 4, 4, Windows.UI.Color.FromArgb(170, 0, 0, 0));
            ds.DrawTextLayout(layout, x, y, Windows.UI.Color.FromArgb(255, 255, 255, 255));
        }
    }

    private void Surface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fit) UpdateFit(); else ClampPan();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Surface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Surface.Focus(FocusState.Pointer);
        var point = e.GetCurrentPoint(Surface);
        if (!point.Properties.IsLeftButtonPressed || _bitmap is null) return;
        _dragging = true;
        _dragStart = point.Position;
        _panStart = _pan;
        Surface.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Surface_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetCurrentPoint(Surface).Position;
        _pan = _panStart + new Vector2((float)(p.X - _dragStart.X), (float)(p.Y - _dragStart.Y));
        ClampPan();
        Surface.Invalidate();
        e.Handled = true;
    }

    private void Surface_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Surface.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void Surface_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => _dragging = false;

    private void Surface_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Surface);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0 || _bitmap is null) return;
        ZoomAt(_zoom * Math.Pow(ZoomStep, delta / 120.0), point.Position);
        e.Handled = true;
    }

    private void Surface_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_bitmap is null) return;
        if (_fit) ZoomAt(1.0, e.GetPosition(Surface)); else FitToWindow();
        e.Handled = true;
    }

    /// <summary>Gives keyboard focus to this screen so its shortcuts work right away.</summary>
    public void FocusContent() => Surface.Focus(FocusState.Programmatic);
}
