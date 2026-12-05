using System.Collections.Immutable;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Preview.Viewer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace Preview.Editor;

/// <summary>
/// Image editor: crop, rotate/flip, resize, brightness/contrast (applied to the photo),
/// plus pencil strokes, shapes, text and pasted photos as movable objects on top.
/// </summary>
public sealed partial class ImageEditorView : UserControl
{
    private enum Tool { Select, Pencil, Rectangle, Ellipse, Line, Arrow, Text, Crop }

    private const int MaxHistory = 30;
    private const float HandleSize = 10;

    private readonly List<EditorState> _undo = [];
    private readonly List<EditorState> _redo = [];
    private EditorState? _state;
    private EditorState? _preview;      // shown instead of _state while dragging
    private string? _coalesceKey;       // consecutive changes with the same key share one undo step
    private string? _path;
    private bool _dirty;

    private Tool _tool = Tool.Pencil;
    private Color _color = Color.FromArgb(255, 230, 40, 40);
    private float _width = 6;
    private float _fontSize = 48;
    private bool _fill;
    private int _selected = -1;

    // View
    private bool _fit = true;
    private float _scale = 1;           // DIPs per image pixel
    private Vector2 _pan;
    private bool _panning;
    private Point _panStart;
    private Vector2 _panOrigin;

    // Gestures (image coordinates)
    private bool _pointerDown;
    private List<Vector2>? _strokePoints;
    private Vector2 _start;
    private Vector2 _current;
    private EditObject? _dragOriginal;
    private bool _resizing;
    private Rect? _cropRect;
    private int _editingText = -1;
    private Vector2 _textPosition;

    private bool _syncingControls;
    private bool _initialized;

    public ImageEditorView()
    {
        // Sliders raise ValueChanged while XAML is still being built (Minimum/Value are set before
        // later elements exist), so handlers ignore events until construction is finished.
        InitializeComponent();
        Unloaded += (_, _) => Surface.RemoveFromVisualTree();
        _initialized = true;
        SetTool(Tool.Pencil);
        SyncControls();
    }

    /// <summary>Raised when the user leaves the editor. The argument is the saved file path, or null if nothing was saved.</summary>
    public event EventHandler<string?>? CloseRequested;

    /// <summary>Needed for the file pickers.</summary>
    public Microsoft.UI.WindowId OwnerWindow { get; set; }

    private string? _lastSavedPath;

    // ---- Open / close -----------------------------------------------------

    public async Task OpenAsync(string path)
    {
        Reset();
        _path = path;
        _lastSavedPath = null;
        StatusFile.Text = path;
        Message.Text = "불러오는 중…";
        try
        {
            var loaded = await Task.Run(() => ImageLoader.LoadAsync(path, CanvasDevice.GetSharedDevice()));
            if (_path != path)
            {
                loaded.Dispose();
                return;
            }

            _state = new EditorState(loaded.Bitmap, [], 0, 0);
            Message.Text = loaded.Downscaled ? string.Empty : string.Empty;
            if (loaded.Downscaled) StatusHint.Text = "이미지가 너무 커서 줄여서 편집해요";
        }
        catch (Exception ex)
        {
            Message.Text = $"편집할 수 없어요.\n{ex.Message}";
            return;
        }

        _fit = true;
        UpdateStatus();
        UpdateButtons();
        Surface.Invalidate();
        Surface.Focus(FocusState.Programmatic);
    }

    /// <summary>Frees all GPU bitmaps held by the editor.</summary>
    public void Reset()
    {
        CancelText();
        var bitmaps = new HashSet<CanvasBitmap>();
        foreach (var s in _undo.Concat(_redo).Append(_state).Append(_preview))
        {
            if (s is null) continue;
            bitmaps.Add(s.Base);
            foreach (var o in s.Objects.OfType<ImageObject>()) bitmaps.Add(o.Bitmap);
        }

        foreach (var b in bitmaps) b.Dispose();
        _undo.Clear();
        _redo.Clear();
        _state = _preview = null;
        _coalesceKey = null;
        _selected = -1;
        _cropRect = null;
        _dirty = false;
        _path = null;
        _pan = Vector2.Zero;
        CropActions.Visibility = Visibility.Collapsed;
        Message.Text = StatusFile.Text = StatusSize.Text = StatusHint.Text = string.Empty;
        Surface.Invalidate();
    }

    private async Task RequestCloseAsync()
    {
        CommitText();
        if (_dirty)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "저장하지 않은 변경 사항이 있어요",
                Content = "편집한 내용을 저장할까요?",
                PrimaryButtonText = "저장",
                SecondaryButtonText = "저장 안 함",
                CloseButtonText = "취소",
                DefaultButton = ContentDialogButton.Primary,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None) return;
            if (result == ContentDialogResult.Primary && !await SaveAsync()) return;
        }

        string? saved = _lastSavedPath;
        Reset();
        CloseRequested?.Invoke(this, saved);
    }

    // ---- History ----------------------------------------------------------

    private EditorState? Shown => _preview ?? _state;

    private void Commit(EditorState next, string? coalesceKey = null)
    {
        if (_state is null) return;
        _preview = null;
        if (coalesceKey is not null && coalesceKey == _coalesceKey)
        {
            // Same continuous change (e.g. dragging a slider): replace the last step.
            var replaced = _state;
            _state = next;
            ReleaseUnreferenced([replaced]);
        }
        else
        {
            _undo.Add(_state);
            _state = next;
            var dropped = new List<EditorState>(_redo);
            _redo.Clear();
            if (_undo.Count > MaxHistory)
            {
                dropped.Add(_undo[0]);
                _undo.RemoveAt(0);
            }

            ReleaseUnreferenced(dropped);
        }

        _coalesceKey = coalesceKey;
        _dirty = true;
        if (_selected >= _state.Objects.Count) _selected = -1;
        UpdateStatus();
        UpdateButtons();
        Surface.Invalidate();
    }

    private void ReleaseUnreferenced(IEnumerable<EditorState> removed)
    {
        var live = new HashSet<CanvasBitmap>();
        foreach (var s in _undo.Concat(_redo).Append(_state))
        {
            if (s is null) continue;
            live.Add(s.Base);
            foreach (var o in s.Objects.OfType<ImageObject>()) live.Add(o.Bitmap);
        }

        foreach (var s in removed)
        {
            if (!live.Contains(s.Base)) s.Base.Dispose();
            foreach (var o in s.Objects.OfType<ImageObject>())
            {
                if (!live.Contains(o.Bitmap)) o.Bitmap.Dispose();
            }
        }
    }

    private void Undo()
    {
        CommitText();
        if (_undo.Count == 0 || _state is null) return;
        _redo.Add(_state);
        _state = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        AfterHistoryJump();
    }

    private void Redo()
    {
        CommitText();
        if (_redo.Count == 0 || _state is null) return;
        _undo.Add(_state);
        _state = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        AfterHistoryJump();
    }

    private void AfterHistoryJump()
    {
        _preview = null;
        _coalesceKey = null;
        _selected = -1;
        _cropRect = null;
        CropActions.Visibility = Visibility.Collapsed;
        _dirty = true;
        UpdateStatus();
        UpdateButtons();
        Surface.Invalidate();
    }

    private void UpdateButtons()
    {
        UndoButton.IsEnabled = _undo.Count > 0;
        RedoButton.IsEnabled = _redo.Count > 0;
    }

    private void UpdateStatus()
    {
        StatusSize.Text = _state is null ? string.Empty : $"{_state.Width} × {_state.Height}";
    }

    // ---- View transform ---------------------------------------------------

    private Vector2 ViewSize => new((float)Surface.ActualWidth, (float)Surface.ActualHeight);

    private void UpdateScale()
    {
        var s = Shown;
        if (s is null) return;
        var view = ViewSize;
        if (_fit && view.X > 0 && view.Y > 0)
        {
            _scale = Math.Min(1f, Math.Min((view.X - 40) / s.Width, (view.Y - 40) / s.Height));
            _scale = Math.Max(_scale, 0.01f);
            _pan = Vector2.Zero;
        }
    }

    private Vector2 Origin
    {
        get
        {
            var s = Shown!;
            return (ViewSize / 2) + _pan - (new Vector2(s.Width, s.Height) * _scale / 2);
        }
    }

    private Vector2 ToImage(Point p) => (new Vector2((float)p.X, (float)p.Y) - Origin) / _scale;

    private Vector2 ToScreen(Vector2 p) => Origin + (p * _scale);

    private void Surface_SizeChanged(object sender, SizeChangedEventArgs e) => Surface.Invalidate();

    private void Surface_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (Shown is null) return;
        var pt = e.GetCurrentPoint(Surface);
        int delta = pt.Properties.MouseWheelDelta;
        if (delta == 0) return;
        var before = ToImage(pt.Position);
        UpdateScale();
        _fit = false;
        _scale = Math.Clamp(_scale * MathF.Pow(1.2f, delta / 120f), 0.01f, 32f);
        // Keep the point under the cursor fixed.
        var after = ToScreen(before);
        _pan += new Vector2((float)pt.Position.X, (float)pt.Position.Y) - after;
        CommitTextPositionOnly();
        Surface.Invalidate();
        e.Handled = true;
    }

    // ---- Drawing ----------------------------------------------------------

    private void Surface_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var s = Shown;
        if (s is null) return;
        UpdateScale();
        var ds = args.DrawingSession;
        var origin = Origin;

        // Checkerboard-ish backdrop so transparent areas are visible.
        ds.FillRectangle(origin.X, origin.Y, s.Width * _scale, s.Height * _scale, Color.FromArgb(255, 235, 235, 235));

        ds.Transform = Matrix3x2.CreateScale(_scale) * Matrix3x2.CreateTranslation(origin);
        ds.Antialiasing = CanvasAntialiasing.Antialiased;
        if (_editingText >= 0 && _editingText < s.Objects.Count)
        {
            (s with { Objects = s.Objects.RemoveAt(_editingText) }).Draw(ds);
        }
        else
        {
            s.Draw(ds);
        }

        // In-progress gestures.
        if (_pointerDown && _strokePoints is { Count: > 0 })
        {
            new StrokeObject([.. _strokePoints], _color, _width).Draw(ds);
        }
        else if (_pointerDown && ShapeFor(_tool) is { } kind)
        {
            new ShapeObject(kind, _start, _current, _color, _width, _fill && kind is ShapeKind.Rectangle or ShapeKind.Ellipse).Draw(ds);
        }

        ds.Transform = Matrix3x2.Identity;

        // Crop overlay.
        if (_cropRect is { } crop && _tool == Tool.Crop)
        {
            var tl = ToScreen(new Vector2((float)crop.X, (float)crop.Y));
            var br = ToScreen(new Vector2((float)(crop.X + crop.Width), (float)(crop.Y + crop.Height)));
            var all = new Rect(origin.ToPoint(), ToScreen(new Vector2(s.Width, s.Height)).ToPoint());
            var shade = Color.FromArgb(140, 0, 0, 0);
            ds.FillRectangle(new Rect(all.X, all.Y, all.Width, Math.Max(0, tl.Y - all.Y)), shade);
            ds.FillRectangle(new Rect(all.X, br.Y, all.Width, Math.Max(0, all.Bottom - br.Y)), shade);
            ds.FillRectangle(new Rect(all.X, tl.Y, Math.Max(0, tl.X - all.X), br.Y - tl.Y), shade);
            ds.FillRectangle(new Rect(br.X, tl.Y, Math.Max(0, all.Right - br.X), br.Y - tl.Y), shade);
            ds.DrawRectangle(new Rect(tl.ToPoint(), br.ToPoint()), Colors.White, 1.5f);
        }

        // Selection box.
        if (_tool == Tool.Select && _selected >= 0 && _selected < s.Objects.Count)
        {
            var obj = s.Objects[_selected];
            var b = obj.Bounds;
            var tl = ToScreen(new Vector2((float)b.X, (float)b.Y));
            var br = ToScreen(new Vector2((float)(b.X + b.Width), (float)(b.Y + b.Height)));
            using var dash = new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash };
            ds.DrawRectangle(new Rect(tl.ToPoint(), br.ToPoint()), Color.FromArgb(255, 0, 120, 215), 1.5f, dash);
            if (obj.CanResize)
            {
                ds.FillRectangle(br.X - (HandleSize / 2), br.Y - (HandleSize / 2), HandleSize, HandleSize, Color.FromArgb(255, 0, 120, 215));
            }
        }
    }

    private static ShapeKind? ShapeFor(Tool tool) => tool switch
    {
        Tool.Rectangle => ShapeKind.Rectangle,
        Tool.Ellipse => ShapeKind.Ellipse,
        Tool.Line => ShapeKind.Line,
        Tool.Arrow => ShapeKind.Arrow,
        _ => null,
    };

    // ---- Pointer ----------------------------------------------------------

    private void Surface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var s = _state;
        if (s is null) return;
        var pt = e.GetCurrentPoint(Surface);
        Surface.Focus(FocusState.Pointer);

        if (pt.Properties.IsMiddleButtonPressed)
        {
            BeginPan(pt.Position);
            Surface.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        if (!pt.Properties.IsLeftButtonPressed) return;
        CommitText();
        var p = ToImage(pt.Position);
        _start = _current = p;
        _coalesceKey = null;

        switch (_tool)
        {
            case Tool.Select:
                if (_selected >= 0 && _selected < s.Objects.Count && s.Objects[_selected].CanResize && OnHandle(s.Objects[_selected], pt.Position))
                {
                    _resizing = true;
                    _dragOriginal = s.Objects[_selected];
                }
                else
                {
                    _selected = HitTest(s, p);
                    _dragOriginal = _selected >= 0 ? s.Objects[_selected] : null;
                    _resizing = false;
                    if (_selected >= 0) SyncControlsFromSelection();
                    else BeginPan(pt.Position);   // drag on empty area moves the view
                }

                break;
            case Tool.Pencil:
                _strokePoints = [p];
                break;
            case Tool.Text:
                int hit = HitTest(s, p);
                if (hit >= 0 && s.Objects[hit] is TextObject) BeginText(hit);
                else BeginText(-1, p);
                return;
            case Tool.Crop:
                _cropRect = new Rect(p.ToPoint(), p.ToPoint());
                break;
        }

        _pointerDown = true;
        Surface.CapturePointer(e.Pointer);
        Surface.Invalidate();
        e.Handled = true;
    }

    private void Surface_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var s = _state;
        if (s is null) return;
        var pt = e.GetCurrentPoint(Surface);

        if (_panning)
        {
            _fit = false;
            _pan = _panOrigin + new Vector2((float)(pt.Position.X - _panStart.X), (float)(pt.Position.Y - _panStart.Y));
            Surface.Invalidate();
            return;
        }

        if (!_pointerDown) return;
        var p = ToImage(pt.Position);
        _current = p;

        switch (_tool)
        {
            case Tool.Select when _dragOriginal is not null && _selected >= 0:
                EditObject updated;
                if (_resizing)
                {
                    var b = _dragOriginal.Bounds;
                    updated = _dragOriginal.ResizedTo(new Rect(b.X, b.Y, Math.Max(4, p.X - b.X), Math.Max(4, p.Y - b.Y)));
                }
                else
                {
                    updated = _dragOriginal.MovedBy(p - _start);
                }

                _preview = s with { Objects = s.Objects.SetItem(_selected, updated) };
                break;
            case Tool.Pencil when _strokePoints is not null:
                if (Vector2.Distance(_strokePoints[^1], p) * _scale >= 1.5f) _strokePoints.Add(p);
                break;
            case Tool.Crop when _cropRect is not null:
                _cropRect = ClampToImage(new Rect(_start.ToPoint(), p.ToPoint()), s);
                break;
        }

        Surface.Invalidate();
    }

    private void Surface_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        Surface.ReleasePointerCapture(e.Pointer);
        EndGesture();
    }

    private void Surface_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndGesture();

    private void EndGesture()
    {
        if (_panning)
        {
            _panning = false;
            return;
        }

        if (!_pointerDown || _state is not { } s) return;
        _pointerDown = false;

        switch (_tool)
        {
            case Tool.Select:
                if (_preview is not null) Commit(_preview);
                _dragOriginal = null;
                _resizing = false;
                break;
            case Tool.Pencil when _strokePoints is { Count: > 0 }:
                Commit(s with { Objects = s.Objects.Add(new StrokeObject([.. _strokePoints], _color, _width)) });
                break;
            case Tool.Rectangle or Tool.Ellipse or Tool.Line or Tool.Arrow:
                if (Vector2.Distance(_start, _current) * _scale > 3)
                {
                    var kind = ShapeFor(_tool)!.Value;
                    bool fill = _fill && kind is ShapeKind.Rectangle or ShapeKind.Ellipse;
                    Commit(s with { Objects = s.Objects.Add(new ShapeObject(kind, _start, _current, _color, _width, fill)) });
                }

                break;
            case Tool.Crop:
                if (_cropRect is { } r && r.Width >= 2 && r.Height >= 2)
                {
                    CropActions.Visibility = Visibility.Visible;
                }
                else
                {
                    _cropRect = null;
                    CropActions.Visibility = Visibility.Collapsed;
                }

                break;
        }

        _strokePoints = null;
        Surface.Invalidate();
    }

    private void Surface_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_state is not { } s || _tool != Tool.Select) return;
        int hit = HitTest(s, ToImage(e.GetPosition(Surface)));
        if (hit >= 0 && s.Objects[hit] is TextObject)
        {
            BeginText(hit);
            e.Handled = true;
        }
    }

    private void BeginPan(Point at)
    {
        _panning = true;
        _panStart = at;
        _panOrigin = _pan;
        UpdateScale();
    }

    private int HitTest(EditorState s, Vector2 p)
    {
        float tolerance = 6 / _scale;
        for (int i = s.Objects.Count - 1; i >= 0; i--)
        {
            if (s.Objects[i].HitTest(p, tolerance)) return i;
        }

        return -1;
    }

    private bool OnHandle(EditObject obj, Point screen)
    {
        var b = obj.Bounds;
        var br = ToScreen(new Vector2((float)(b.X + b.Width), (float)(b.Y + b.Height)));
        return Math.Abs(screen.X - br.X) <= HandleSize && Math.Abs(screen.Y - br.Y) <= HandleSize;
    }

    private static Rect ClampToImage(Rect r, EditorState s)
    {
        double x0 = Math.Clamp(r.X, 0, s.Width), y0 = Math.Clamp(r.Y, 0, s.Height);
        double x1 = Math.Clamp(r.X + r.Width, 0, s.Width), y1 = Math.Clamp(r.Y + r.Height, 0, s.Height);
        return new Rect(new Point(x0, y0), new Point(x1, y1));
    }

    // ---- Text -------------------------------------------------------------

    private void BeginText(int index, Vector2 position = default)
    {
        if (_state is not { } s) return;
        _editingText = index;
        string text = string.Empty;
        if (index >= 0 && s.Objects[index] is TextObject t)
        {
            position = t.Position;
            text = t.Text;
            _color = t.Color;
            _fontSize = t.FontSize;
            SyncControls();
        }

        _textPosition = position;
        TextInput.Text = text;
        TextInput.FontFamily = new FontFamily(TextObject.FontFamily);
        TextInput.Foreground = new SolidColorBrush(_color);
        TextInput.Visibility = Visibility.Visible;
        PositionTextInput();
        TextInput.Focus(FocusState.Programmatic);
        TextInput.SelectAll();
        Surface.Invalidate();
    }

    private void PositionTextInput()
    {
        if (TextInput is null || TextInput.Visibility != Visibility.Visible || _state is null) return;
        var screen = ToScreen(_textPosition);
        Canvas.SetLeft(TextInput, screen.X - 4);
        Canvas.SetTop(TextInput, screen.Y - 6);
        TextInput.FontSize = Math.Max(8, _fontSize * _scale);
    }

    private void CommitTextPositionOnly() => PositionTextInput();

    private void CommitText()
    {
        if (TextInput.Visibility != Visibility.Visible || _state is not { } s) return;
        string text = TextInput.Text.TrimEnd();
        int index = _editingText;
        TextInput.Visibility = Visibility.Collapsed;
        _editingText = -1;

        if (index >= 0 && index < s.Objects.Count && s.Objects[index] is TextObject existing)
        {
            if (text.Length == 0) Commit(s with { Objects = s.Objects.RemoveAt(index) });
            else if (text != existing.Text || existing.Color != _color || existing.FontSize != _fontSize)
                Commit(s with { Objects = s.Objects.SetItem(index, new TextObject(text, existing.Position, _color, _fontSize)) });
        }
        else if (text.Length > 0)
        {
            Commit(s with { Objects = s.Objects.Add(new TextObject(text, _textPosition, _color, _fontSize)) });
        }

        Surface.Invalidate();
        Surface.Focus(FocusState.Programmatic);
    }

    private void CancelText()
    {
        TextInput.Visibility = Visibility.Collapsed;
        _editingText = -1;
        Surface.Invalidate();
    }

    private void TextInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && IsDown(VirtualKey.Control))
        {
            CommitText();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            CancelText();
            Surface.Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void TextInput_LostFocus(object sender, RoutedEventArgs e) => CommitText();

    // ---- Whole-image operations ------------------------------------------

    private void ApplyCrop()
    {
        if (_state is not { } s || _cropRect is not { } r) return;
        int x = (int)Math.Round(r.X), y = (int)Math.Round(r.Y);
        int w = Math.Max(1, (int)Math.Round(r.Width)), h = Math.Max(1, (int)Math.Round(r.Height));
        using var flat = s.Flatten();
        var target = new CanvasRenderTarget(flat.Device, w, h, 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Colors.Transparent);
            ds.DrawImage(flat, 0, 0, new Rect(x, y, w, h));
        }

        _cropRect = null;
        CropActions.Visibility = Visibility.Collapsed;
        _selected = -1;
        _fit = true;
        Commit(new EditorState(target, [], 0, 0));
        SetTool(Tool.Select);
    }

    private void CancelCrop()
    {
        _cropRect = null;
        CropActions.Visibility = Visibility.Collapsed;
        Surface.Invalidate();
    }

    /// <summary>Rotations and flips bake the objects into the photo first.</summary>
    private void Transform(bool swapSize, Func<float, float, Matrix3x2> matrix)
    {
        CommitText();
        if (_state is not { } s) return;
        using var flat = s.Flatten();
        float w = s.Width, h = s.Height;
        var target = new CanvasRenderTarget(flat.Device, swapSize ? h : w, swapSize ? w : h, 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Colors.Transparent);
            ds.Transform = matrix(w, h);
            ds.DrawImage(flat);
        }

        _selected = -1;
        _fit = true;
        Commit(new EditorState(target, [], 0, 0));
    }

    private void RotateRight() => Transform(true, (w, h) => Matrix3x2.CreateRotation(MathF.PI / 2) * Matrix3x2.CreateTranslation(h, 0));

    private void RotateLeft() => Transform(true, (w, h) => Matrix3x2.CreateRotation(-MathF.PI / 2) * Matrix3x2.CreateTranslation(0, w));

    private void FlipHorizontal() => Transform(false, (w, h) => Matrix3x2.CreateScale(-1, 1) * Matrix3x2.CreateTranslation(w, 0));

    private void FlipVertical() => Transform(false, (w, h) => Matrix3x2.CreateScale(1, -1) * Matrix3x2.CreateTranslation(0, h));

    private async Task ResizeAsync()
    {
        CommitText();
        if (_state is not { } s) return;
        double aspect = s.Height / (double)s.Width;
        var widthBox = new NumberBox { Header = "너비 (px)", Value = s.Width, Minimum = 1, Maximum = 16384, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var heightBox = new NumberBox { Header = "높이 (px)", Value = s.Height, Minimum = 1, Maximum = 16384, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var keep = new CheckBox { Content = "비율 유지", IsChecked = true };
        bool syncing = false;
        widthBox.ValueChanged += (_, _) =>
        {
            if (syncing || keep.IsChecked != true || double.IsNaN(widthBox.Value)) return;
            syncing = true;
            heightBox.Value = Math.Max(1, Math.Round(widthBox.Value * aspect));
            syncing = false;
        };
        heightBox.ValueChanged += (_, _) =>
        {
            if (syncing || keep.IsChecked != true || double.IsNaN(heightBox.Value)) return;
            syncing = true;
            widthBox.Value = Math.Max(1, Math.Round(heightBox.Value / aspect));
            syncing = false;
        };

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(widthBox);
        panel.Children.Add(heightBox);
        panel.Children.Add(keep);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "크기 조절",
            Content = panel,
            PrimaryButtonText = "적용",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (double.IsNaN(widthBox.Value) || double.IsNaN(heightBox.Value)) return;

        int nw = (int)Math.Clamp(widthBox.Value, 1, 16384), nh = (int)Math.Clamp(heightBox.Value, 1, 16384);
        if (nw == s.Width && nh == s.Height) return;
        using var flat = s.Flatten();
        var target = new CanvasRenderTarget(flat.Device, nw, nh, 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Colors.Transparent);
            ds.DrawImage(flat, new Rect(0, 0, nw, nh), flat.Bounds, 1f, CanvasImageInterpolation.HighQualityCubic);
        }

        _selected = -1;
        _fit = true;
        Commit(new EditorState(target, [], 0, 0));
    }

    private async Task AddPhotoAsync()
    {
        CommitText();
        if (_state is null) return;
        var picker = new FileOpenPicker(OwnerWindow) { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        foreach (string ext in FolderNavigator.Extensions) picker.FileTypeFilter.Add(ext);
        var result = await picker.PickSingleFileAsync();
        if (result is null || _state is not { } s) return;

        LoadedImage loaded;
        try
        {
            loaded = await Task.Run(() => ImageLoader.LoadAsync(result.Path, CanvasDevice.GetSharedDevice()));
        }
        catch (Exception ex)
        {
            StatusHint.Text = $"사진을 열 수 없어요: {ex.Message}";
            return;
        }

        // Fit inside half of the canvas, centred.
        var size = loaded.Bitmap.SizeInPixels;
        double fit = Math.Min(1, Math.Min(s.Width * 0.5 / size.Width, s.Height * 0.5 / size.Height));
        double w = size.Width * fit, h = size.Height * fit;
        var dest = new Rect((s.Width - w) / 2, (s.Height - h) / 2, w, h);
        Commit(s with { Objects = s.Objects.Add(new ImageObject(loaded.Bitmap, dest)) });
        SetTool(Tool.Select);
        _selected = _state!.Objects.Count - 1;
        Surface.Invalidate();
    }

    // ---- Saving -----------------------------------------------------------

    private static CanvasBitmapFileFormat? FormatFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => CanvasBitmapFileFormat.Jpeg,
        ".png" => CanvasBitmapFileFormat.Png,
        ".bmp" or ".dib" => CanvasBitmapFileFormat.Bmp,
        ".tif" or ".tiff" => CanvasBitmapFileFormat.Tiff,
        ".gif" => CanvasBitmapFileFormat.Gif,
        ".jxr" or ".wdp" => CanvasBitmapFileFormat.JpegXR,
        _ => null,
    };

    private bool _overwriteConfirmed;

    /// <summary>Saves over the original (after asking once). Returns false if cancelled or failed.</summary>
    private async Task<bool> SaveAsync()
    {
        CommitText();
        if (_path is null) return false;
        if (FormatFor(_path) is null) return await SaveAsAsync();

        if (!_overwriteConfirmed)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "원본에 저장",
                Content = $"{Path.GetFileName(_path)} 파일을 편집한 내용으로 덮어써요. 계속할까요?",
                PrimaryButtonText = "덮어쓰기",
                SecondaryButtonText = "다른 이름으로 저장",
                CloseButtonText = "취소",
                DefaultButton = ContentDialogButton.Primary,
            };
            var answer = await dialog.ShowAsync();
            if (answer == ContentDialogResult.Secondary) return await SaveAsAsync();
            if (answer != ContentDialogResult.Primary) return false;
            _overwriteConfirmed = true;
        }

        return await SaveToAsync(_path);
    }

    private async Task<bool> SaveAsAsync()
    {
        CommitText();
        if (_path is null) return false;
        var picker = new FileSavePicker(OwnerWindow)
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(_path) + "_편집",
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
        };
        picker.FileTypeChoices.Add("PNG 이미지", [".png"]);
        picker.FileTypeChoices.Add("JPEG 이미지", [".jpg", ".jpeg"]);
        picker.FileTypeChoices.Add("BMP 이미지", [".bmp"]);
        picker.FileTypeChoices.Add("TIFF 이미지", [".tif", ".tiff"]);
        picker.FileTypeChoices.Add("GIF 이미지", [".gif"]);

        var result = await picker.PickSaveFileAsync();
        if (result is null) return false;
        string target = result.Path;
        if (FormatFor(target) is null) target = Path.ChangeExtension(target, ".png");
        if (!await SaveToAsync(target)) return false;
        _path = target;
        _overwriteConfirmed = true;
        StatusFile.Text = target;
        return true;
    }

    private async Task<bool> SaveToAsync(string path)
    {
        if (_state is not { } s || FormatFor(path) is not { } format) return false;
        string temp = path + ".preview-saving";
        try
        {
            using var flat = s.Flatten();
            bool opaque = format is CanvasBitmapFileFormat.Jpeg or CanvasBitmapFileFormat.Bmp;
            if (opaque)
            {
                // No transparency in JPEG/BMP: put the image on white.
                using var onWhite = new CanvasRenderTarget(flat.Device, s.Width, s.Height, 96);
                using (var ds = onWhite.CreateDrawingSession())
                {
                    ds.Clear(Colors.White);
                    ds.DrawImage(flat);
                }

                await onWhite.SaveAsync(temp, format, 0.92f);
            }
            else
            {
                await flat.SaveAsync(temp, format, 0.92f);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception)
            {
            }

            var error = new ContentDialog { XamlRoot = XamlRoot, Title = "저장하지 못했어요", Content = ex.Message, CloseButtonText = "확인" };
            await error.ShowAsync();
            return false;
        }

        _dirty = false;
        _lastSavedPath = path;
        StatusHint.Text = $"저장했어요: {Path.GetFileName(path)}";
        return true;
    }

    // ---- Tool options -----------------------------------------------------

    private void SetTool(Tool tool)
    {
        if (_tool == Tool.Crop && tool != Tool.Crop) CancelCrop();
        CommitText();
        _tool = tool;
        foreach (var (button, t) in new (AppBarToggleButton, Tool)[]
                 {
                     (SelectTool, Tool.Select), (PencilTool, Tool.Pencil), (RectTool, Tool.Rectangle), (EllipseTool, Tool.Ellipse),
                     (LineTool, Tool.Line), (ArrowTool, Tool.Arrow), (TextTool, Tool.Text), (CropTool, Tool.Crop),
                 })
        {
            button.IsChecked = t == tool;
        }

        if (tool != Tool.Select) _selected = -1;
        StatusHint.Text = tool switch
        {
            Tool.Select => "개체를 눌러 선택하고 끌어서 옮겨요. 파란 네모를 끌면 크기가 바뀌어요. Delete로 지워요.",
            Tool.Pencil => "끌어서 그려요.",
            Tool.Rectangle or Tool.Ellipse or Tool.Line or Tool.Arrow => "끌어서 그려요.",
            Tool.Text => "글자를 넣을 곳을 누르세요.",
            Tool.Crop => "남길 영역을 끌어서 고른 뒤 Enter를 누르세요.",
            _ => string.Empty,
        };
        Surface.Invalidate();
    }

    private void SyncControlsFromSelection()
    {
        if (_state is null || _selected < 0) return;
        switch (_state.Objects[_selected])
        {
            case StrokeObject st:
                _color = st.Color;
                _width = st.Width;
                break;
            case ShapeObject sh:
                _color = sh.Color;
                _width = sh.Width;
                _fill = sh.Fill;
                break;
            case TextObject tx:
                _color = tx.Color;
                _fontSize = tx.FontSize;
                break;
        }

        SyncControls();
    }

    private void SyncControls()
    {
        _syncingControls = true;
        WidthSlider.Value = _width;
        FontSizeSlider.Value = _fontSize;
        FillToggle.IsChecked = _fill;
        ColorPickerControl.Color = _color;
        _syncingControls = false;
        UpdateColorSwatch();
    }

    private void UpdateColorSwatch() => ColorSwatch.Background = new SolidColorBrush(_color);

    /// <summary>Applies a property change to the selected object, if any.</summary>
    private void ApplyToSelection(Func<EditObject, EditObject> change, string key)
    {
        if (_tool != Tool.Select || _state is not { } s || _selected < 0 || _selected >= s.Objects.Count) return;
        var updated = change(s.Objects[_selected]);
        if (!ReferenceEquals(updated, s.Objects[_selected]))
        {
            Commit(s with { Objects = s.Objects.SetItem(_selected, updated) }, $"{key}:{_selected}");
        }
    }

    private void ColorPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (!_initialized) return;
        if (_syncingControls) return;
        _color = args.NewColor;
        UpdateColorSwatch();
        if (TextInput.Visibility == Visibility.Visible) TextInput.Foreground = new SolidColorBrush(_color);
        ApplyToSelection(o => o.WithColor(_color), "color");
    }

    private void WidthSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized) return;
        if (_syncingControls || WidthSlider is null) return;
        _width = (float)e.NewValue;
        ApplyToSelection(o => o.WithWidth(_width), "width");
    }

    private void FontSizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized) return;
        if (_syncingControls || FontSizeSlider is null) return;
        _fontSize = (float)e.NewValue;
        PositionTextInput();
        ApplyToSelection(o => o is TextObject t ? t.WithFontSize(_fontSize) : o, "font");
    }

    private void FillToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _fill = FillToggle.IsChecked == true;
        ApplyToSelection(o => o is ShapeObject sh && sh.Kind is ShapeKind.Rectangle or ShapeKind.Ellipse ? sh.WithFill(_fill) : o, "fill");
    }

    private void AdjustFlyout_Opening(object sender, object e)
    {
        _syncingControls = true;
        BrightnessSlider.Value = _state?.Brightness ?? 0;
        ContrastSlider.Value = _state?.Contrast ?? 0;
        _syncingControls = false;
        _coalesceKey = null;
    }

    private void Adjust_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized) return;
        if (_syncingControls || _state is not { } s || BrightnessSlider is null || ContrastSlider is null) return;
        Commit(s with { Brightness = (float)BrightnessSlider.Value, Contrast = (float)ContrastSlider.Value }, "adjust");
    }

    private void AdjustFlyout_Closed(object sender, object e) => _coalesceKey = null;

    private void HdrFlyout_Opening(object sender, object e)
    {
        _syncingControls = true;
        HdrSlider.Value = _state?.Hdr ?? 0;
        _syncingControls = false;
        _coalesceKey = null;
    }

    private void Hdr_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized) return;
        if (_syncingControls || _state is not { } s || HdrSlider is null) return;
        Commit(s with { Hdr = (float)HdrSlider.Value }, "hdr");
    }

    private void HdrPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && double.TryParse(tag, out double value)) HdrSlider.Value = value;
    }

    private void AdjustReset_Click(object sender, RoutedEventArgs e)
    {
        BrightnessSlider.Value = 0;
        ContrastSlider.Value = 0;
    }

    // ---- Keyboard & buttons -----------------------------------------------

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>Called by the window for every key press while this screen is showing.</summary>
    public void HandleKey(KeyRoutedEventArgs e)
    {
        // Let text boxes and sliders keep their own keys.
        if (TextInput.Visibility == Visibility.Visible) return;
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or NumberBox) return;

        bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);
        switch (e.Key)
        {
            case VirtualKey.Z when ctrl && shift:
            case VirtualKey.Y when ctrl:
                Redo();
                break;
            case VirtualKey.Z when ctrl:
                Undo();
                break;
            case VirtualKey.S when ctrl && shift:
                _ = SaveAsAsync();
                break;
            case VirtualKey.S when ctrl:
                _ = SaveAsync();
                break;
            case VirtualKey.Delete when _selected >= 0 && _state is { } s && _selected < s.Objects.Count:
                Commit(s with { Objects = s.Objects.RemoveAt(_selected) });
                _selected = -1;
                break;
            case VirtualKey.Enter when _tool == Tool.Crop && _cropRect is not null:
                ApplyCrop();
                break;
            case VirtualKey.Escape when _tool == Tool.Crop && _cropRect is not null:
                CancelCrop();
                break;
            case VirtualKey.Escape when _selected >= 0:
                _selected = -1;
                Surface.Invalidate();
                break;
            case VirtualKey.Escape:
                _ = RequestCloseAsync();
                break;
            case VirtualKey.V when !ctrl:
                SetTool(Tool.Select);
                break;
            case VirtualKey.P when !ctrl:
                SetTool(Tool.Pencil);
                break;
            case VirtualKey.R when !ctrl:
                SetTool(Tool.Rectangle);
                break;
            case VirtualKey.O when !ctrl:
                SetTool(Tool.Ellipse);
                break;
            case VirtualKey.L when !ctrl:
                SetTool(Tool.Line);
                break;
            case VirtualKey.A when !ctrl:
                SetTool(Tool.Arrow);
                break;
            case VirtualKey.T when !ctrl:
                SetTool(Tool.Text);
                break;
            case VirtualKey.C when !ctrl:
                SetTool(Tool.Crop);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<Tool>(tag, out var tool)) SetTool(tool);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => _ = RequestCloseAsync();

    private void Save_Click(object sender, RoutedEventArgs e) => _ = SaveAsync();

    private void SaveAs_Click(object sender, RoutedEventArgs e) => _ = SaveAsAsync();

    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();

    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();

    private void AddPhoto_Click(object sender, RoutedEventArgs e) => _ = AddPhotoAsync();

    private void RotateLeft_Click(object sender, RoutedEventArgs e) => RotateLeft();

    private void RotateRight_Click(object sender, RoutedEventArgs e) => RotateRight();

    private void FlipH_Click(object sender, RoutedEventArgs e) => FlipHorizontal();

    private void FlipV_Click(object sender, RoutedEventArgs e) => FlipVertical();

    private void Resize_Click(object sender, RoutedEventArgs e) => _ = ResizeAsync();

    private void ApplyCrop_Click(object sender, RoutedEventArgs e) => ApplyCrop();

    private void CancelCrop_Click(object sender, RoutedEventArgs e) => CancelCrop();

    /// <summary>Gives keyboard focus to this screen so its shortcuts work right away.</summary>
    public void FocusContent() => Surface.Focus(FocusState.Programmatic);
}
