using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;

namespace Preview.Documents.Slides;

/// <summary>Decoded pictures of one document, shared by the big view and the thumbnails.</summary>
public sealed class SlideImageCache(IPagedSource doc) : IDisposable
{
    private readonly Dictionary<string, CanvasBitmap?> _bitmaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _pending = new(StringComparer.OrdinalIgnoreCase);

    public CanvasBitmap? Get(string path) => _bitmaps.TryGetValue(path, out var b) ? b : null;

    /// <summary>Decodes the slide's pictures that aren't decoded yet. Call on the UI thread.</summary>
    public async Task EnsureAsync(Slide slide, ICanvasResourceCreator device)
    {
        var tasks = new List<Task>();
        foreach (var path in slide.MediaPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (_bitmaps.ContainsKey(path)) continue;
            if (!_pending.TryGetValue(path, out var task))
            {
                task = LoadAsync(path, device);
                _pending[path] = task;
            }

            tasks.Add(task);
        }

        if (tasks.Count > 0) await Task.WhenAll(tasks);
    }

    private async Task LoadAsync(string path, ICanvasResourceCreator device)
    {
        CanvasBitmap? bitmap = null;
        try
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".emf" or ".wmf" or ".svg" or ".wdp"))
            {
                var data = await Task.Run(() => doc.GetMedia(path));
                if (data is not null)
                {
                    using var stream = new InMemoryRandomAccessStream();
                    using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                    {
                        writer.WriteBytes(data);
                        await writer.StoreAsync();
                        await writer.FlushAsync();
                        writer.DetachStream();
                    }

                    stream.Seek(0);
                    bitmap = await CanvasBitmap.LoadAsync(device, stream);
                }
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"slide image {path}: {ex.Message}");
        }

        _bitmaps[path] = bitmap;
        _pending.Remove(path);
    }

    public void Dispose()
    {
        foreach (var b in _bitmaps.Values) b?.Dispose();
        _bitmaps.Clear();
    }
}

/// <summary>Draws a <see cref="Slide"/> with Win2D. The caller sets the transform from points to pixels.</summary>
public static class SlideRenderer
{
    private static readonly Color Transparent = Color.FromArgb(0, 0, 0, 0);

    public static void Draw(CanvasDrawingSession ds, Slide slide, double width, double height, SlideImageCache images)
    {
        var baseTransform = ds.Transform;
        var full = new Rect(0, 0, width, height);
        using (ds.CreateLayer(1, full))
        {
            ds.FillRectangle(full, Color.FromArgb(255, 255, 255, 255));
            FillRect(ds, full, slide.Background, images);

            foreach (var element in slide.Elements)
            {
                try
                {
                    switch (element)
                    {
                        case ShapeElement shape:
                            DrawShape(ds, shape, images, baseTransform);
                            break;
                        case PictureElement pic:
                            DrawPicture(ds, pic, images, baseTransform);
                            break;
                        case TableElement table:
                            DrawTable(ds, table, images);
                            break;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    Diagnostics.Write($"slide element: {ex.Message}");
                }
                finally
                {
                    ds.Transform = baseTransform;
                }
            }
        }
    }

    // ---- Transforms -------------------------------------------------------------

    private static Matrix3x2 ElementTransform(SlideElement e, bool includeFlip)
    {
        var c = new Vector2((float)(e.Bounds.X + e.Bounds.Width / 2), (float)(e.Bounds.Y + e.Bounds.Height / 2));
        var m = Matrix3x2.CreateTranslation(-c);
        if (includeFlip && (e.FlipH || e.FlipV)) m *= Matrix3x2.CreateScale(e.FlipH ? -1 : 1, e.FlipV ? -1 : 1);
        if (e.Rotation != 0) m *= Matrix3x2.CreateRotation((float)(e.Rotation * Math.PI / 180));
        m *= Matrix3x2.CreateTranslation(c);
        return m;
    }

    // ---- Shapes -----------------------------------------------------------------

    private static void DrawShape(CanvasDrawingSession ds, ShapeElement shape, SlideImageCache images, Matrix3x2 baseTransform)
    {
        var b = shape.Bounds;
        ds.Transform = ElementTransform(shape, includeFlip: true) * baseTransform;

        bool isLine = IsLineGeometry(shape.Geometry);
        if (isLine)
        {
            if (shape.LineColor is { } lc)
            {
                var p1 = new Vector2((float)b.X, (float)b.Y);
                var p2 = new Vector2((float)(b.X + b.Width), (float)(b.Y + b.Height));
                DrawLine(ds, p1, p2, lc, shape);
            }
        }
        else
        {
            using var geometry = BuildGeometry(ds, shape, out var strokeOnly);
            if (geometry is not null)
            {
                if (shape.Fill is { } fill)
                {
                    if (fill.ImagePath is { } img && images.Get(img) is { } bmp)
                    {
                        using (ds.CreateLayer(1, geometry)) ds.DrawImage(bmp, b, bmp.Bounds);
                    }
                    else if (fill.Gradient is { Count: > 1 })
                    {
                        using var brush = GradientBrush(ds, fill, b);
                        ds.FillGeometry(geometry, brush);
                    }
                    else if (fill.ImagePath is null)
                    {
                        ds.FillGeometry(geometry, fill.Color);
                    }
                }

                if (shape.LineColor is { } lc && shape.LineWidth > 0)
                {
                    using var style = new CanvasStrokeStyle { DashStyle = shape.LineDash ? CanvasDashStyle.Dash : CanvasDashStyle.Solid, LineJoin = CanvasLineJoin.Round };
                    ds.DrawGeometry(geometry, lc, (float)shape.LineWidth, style);
                }

                if (strokeOnly is not null && shape.LineColor is { } slc)
                {
                    ds.DrawGeometry(strokeOnly, slc, (float)Math.Max(0.5, shape.LineWidth));
                }

                strokeOnly?.Dispose();
            }
        }

        if (shape.Text is { IsEmpty: false } text)
        {
            // Text turns with the shape but isn't mirrored.
            ds.Transform = ElementTransform(shape, includeFlip: false) * baseTransform;
            DrawText(ds, text, b);
        }
    }

    private static bool IsLineGeometry(string g) =>
        g is "line" or "straightConnector1" or "lineInv"
        || g.StartsWith("bentConnector", StringComparison.Ordinal)
        || g.StartsWith("curvedConnector", StringComparison.Ordinal);

    private static void DrawLine(CanvasDrawingSession ds, Vector2 p1, Vector2 p2, Color color, ShapeElement shape)
    {
        float w = (float)Math.Max(0.5, shape.LineWidth);
        using var style = new CanvasStrokeStyle { DashStyle = shape.LineDash ? CanvasDashStyle.Dash : CanvasDashStyle.Solid, StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round };
        ds.DrawLine(p1, p2, color, w, style);
        if (shape.TailArrow) DrawArrowHead(ds, p1, p2, color, w);
        if (shape.HeadArrow) DrawArrowHead(ds, p2, p1, color, w);
    }

    private static void DrawArrowHead(CanvasDrawingSession ds, Vector2 from, Vector2 tip, Color color, float width)
    {
        var dir = tip - from;
        if (dir.LengthSquared() < 1e-6) return;
        dir = Vector2.Normalize(dir);
        var normal = new Vector2(-dir.Y, dir.X);
        float size = Math.Max(6, width * 3);
        var basePt = tip - dir * size;
        using var pb = new CanvasPathBuilder(ds);
        pb.BeginFigure(tip);
        pb.AddLine(basePt + normal * size * 0.5f);
        pb.AddLine(basePt - normal * size * 0.5f);
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var geo = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(geo, color);
    }

    private static ICanvasBrush GradientBrush(CanvasDrawingSession ds, Fill fill, Rect b)
    {
        var stops = fill.Gradient!.Select(s => new CanvasGradientStop { Position = (float)s.Pos, Color = s.Color }).ToArray();
        double rad = fill.GradientAngle * Math.PI / 180;
        var dir = new Vector2((float)Math.Cos(rad), (float)Math.Sin(rad));
        float half = (float)(Math.Abs(b.Width * dir.X) / 2 + Math.Abs(b.Height * dir.Y) / 2);
        var c = new Vector2((float)(b.X + b.Width / 2), (float)(b.Y + b.Height / 2));
        return new CanvasLinearGradientBrush(ds, stops) { StartPoint = c - dir * half, EndPoint = c + dir * half };
    }

    /// <summary>The outline of a preset or custom shape, in slide points.</summary>
    private static CanvasGeometry? BuildGeometry(ICanvasResourceCreator rc, ShapeElement shape, out CanvasGeometry? strokeOnly)
    {
        strokeOnly = null;
        var b = shape.Bounds;
        float x = (float)b.X, y = (float)b.Y, w = (float)b.Width, h = (float)b.Height;
        float ss = Math.Min(w, h);
        double Adj(string name, double def) => shape.Adjust.TryGetValue(name, out var v) ? v : def;

        if (shape.Geometry == "custom") return BuildCustom(rc, shape, out strokeOnly);

        switch (shape.Geometry)
        {
            case "ellipse" or "flowChartConnector" or "donut":
                return CanvasGeometry.CreateEllipse(rc, x + w / 2, y + h / 2, w / 2, h / 2);
            case "roundRect" or "flowChartAlternateProcess":
            {
                float r = (float)(ss * Adj("adj", 16667) / 100000);
                return CanvasGeometry.CreateRoundedRectangle(rc, x, y, w, h, r, r);
            }

            case "flowChartTerminator":
                return CanvasGeometry.CreateRoundedRectangle(rc, x, y, w, h, Math.Min(w, h) / 2, h / 2);
            case "triangle" or "flowChartExtract":
            {
                float ax = (float)(w * Adj("adj", 50000) / 100000);
                return Polygon(rc, (x + ax, y), (x + w, y + h), (x, y + h));
            }

            case "rtTriangle":
                return Polygon(rc, (x, y), (x + w, y + h), (x, y + h));
            case "diamond" or "flowChartDecision":
                return Polygon(rc, (x + w / 2, y), (x + w, y + h / 2), (x + w / 2, y + h), (x, y + h / 2));
            case "parallelogram" or "flowChartInputOutput":
            {
                float o = (float)(ss * Adj("adj", 25000) / 100000);
                return Polygon(rc, (x + o, y), (x + w, y), (x + w - o, y + h), (x, y + h));
            }

            case "trapezoid":
            {
                float o = (float)(ss * Adj("adj", 25000) / 100000);
                return Polygon(rc, (x + o, y), (x + w - o, y), (x + w, y + h), (x, y + h));
            }

            case "pentagon" or "homePlate":
            {
                float o = (float)(ss * Adj("adj", 50000) / 100000);
                return Polygon(rc, (x, y), (x + w - o, y), (x + w, y + h / 2), (x + w - o, y + h), (x, y + h));
            }

            case "chevron":
            {
                float o = (float)(ss * Adj("adj", 50000) / 100000);
                return Polygon(rc, (x, y), (x + w - o, y), (x + w, y + h / 2), (x + w - o, y + h), (x, y + h), (x + o, y + h / 2));
            }

            case "hexagon":
            {
                float o = (float)(ss * Adj("adj", 25000) / 100000);
                return Polygon(rc, (x + o, y), (x + w - o, y), (x + w, y + h / 2), (x + w - o, y + h), (x + o, y + h), (x, y + h / 2));
            }

            case "octagon":
            {
                float o = (float)(ss * Adj("adj", 29289) / 100000);
                return Polygon(rc, (x + o, y), (x + w - o, y), (x + w, y + o), (x + w, y + h - o), (x + w - o, y + h), (x + o, y + h), (x, y + h - o), (x, y + o));
            }

            case "plus" or "flowChartSummingJunction":
            {
                float o = (float)(ss * Adj("adj", 25000) / 100000);
                return Polygon(rc, (x + o, y), (x + w - o, y), (x + w - o, y + o), (x + w, y + o), (x + w, y + h - o), (x + w - o, y + h - o),
                    (x + w - o, y + h), (x + o, y + h), (x + o, y + h - o), (x, y + h - o), (x, y + o), (x + o, y + o));
            }

            case "rightArrow" or "leftArrow" or "upArrow" or "downArrow":
                return Arrow(rc, shape.Geometry, x, y, w, h, Adj("adj1", 50000) / 100000, Adj("adj2", 50000) / 100000 * ss);
            case "star5" or "star4" or "star6" or "star8" or "star10" or "star12" or "star16" or "star24" or "star32":
            {
                int n = int.Parse(shape.Geometry[4..], System.Globalization.CultureInfo.InvariantCulture);
                double inner = Adj("adj", n == 5 ? 19098 : n == 4 ? 12500 : 37500) / 50000;
                var pts = new List<(float, float)>();
                for (int i = 0; i < n * 2; i++)
                {
                    double a = -Math.PI / 2 + i * Math.PI / n;
                    double r = i % 2 == 0 ? 1 : inner;
                    pts.Add(((float)(x + w / 2 + Math.Cos(a) * w / 2 * r), (float)(y + h / 2 + Math.Sin(a) * h / 2 * r)));
                }

                return Polygon(rc, [.. pts]);
            }

            default:
                return CanvasGeometry.CreateRectangle(rc, x, y, w, h);
        }
    }

    private static CanvasGeometry Arrow(ICanvasResourceCreator rc, string kind, float x, float y, float w, float h, double shaftRatio, double headLen)
    {
        // Built pointing right in a unit space, then rotated into place.
        bool vertical = kind is "upArrow" or "downArrow";
        float len = vertical ? h : w, thick = vertical ? w : h;
        float head = (float)Math.Min(headLen, len);
        float shaft = (float)(thick * shaftRatio);
        float t0 = (thick - shaft) / 2;
        var pts = new (float X, float Y)[]
        {
            (0, t0), (len - head, t0), (len - head, 0), (len, thick / 2), (len - head, thick), (len - head, t0 + shaft), (0, t0 + shaft),
        };

        (float, float) Map((float X, float Y) p) => kind switch
        {
            "rightArrow" => (x + p.X, y + p.Y),
            "leftArrow" => (x + w - p.X, y + p.Y),
            "downArrow" => (x + p.Y, y + p.X),
            _ => (x + p.Y, y + h - p.X),
        };

        return Polygon(rc, pts.Select(Map).ToArray());
    }

    private static CanvasGeometry Polygon(ICanvasResourceCreator rc, params (float X, float Y)[] pts) =>
        CanvasGeometry.CreatePolygon(rc, pts.Select(p => new Vector2(p.X, p.Y)).ToArray());

    private static CanvasGeometry? BuildCustom(ICanvasResourceCreator rc, ShapeElement shape, out CanvasGeometry? strokeOnly)
    {
        strokeOnly = null;
        var b = shape.Bounds;
        var filled = new List<CanvasGeometry>();
        var open = new List<CanvasGeometry>();
        foreach (var path in shape.Paths)
        {
            double sx = path.Width > 0 ? b.Width / path.Width : 1, sy = path.Height > 0 ? b.Height / path.Height : 1;
            Vector2 Map(Point p) => new((float)(b.X + p.X * sx), (float)(b.Y + p.Y * sy));

            using var pb = new CanvasPathBuilder(rc);
            bool inFigure = false;
            Vector2 current = default;
            bool closedAny = false;
            foreach (var cmd in path.Commands)
            {
                switch (cmd.Kind)
                {
                    case 'M' when cmd.Points.Length > 0:
                        if (inFigure) pb.EndFigure(CanvasFigureLoop.Open);
                        current = Map(cmd.Points[0]);
                        pb.BeginFigure(current);
                        inFigure = true;
                        break;
                    case 'L' when cmd.Points.Length > 0 && inFigure:
                        current = Map(cmd.Points[0]);
                        pb.AddLine(current);
                        break;
                    case 'C' when cmd.Points.Length >= 3 && inFigure:
                        current = Map(cmd.Points[2]);
                        pb.AddCubicBezier(Map(cmd.Points[0]), Map(cmd.Points[1]), current);
                        break;
                    case 'Q' when cmd.Points.Length >= 2 && inFigure:
                        current = Map(cmd.Points[1]);
                        pb.AddQuadraticBezier(Map(cmd.Points[0]), current);
                        break;
                    case 'A' when cmd.Points.Length >= 2 && inFigure:
                    {
                        double wr = cmd.Points[0].X * sx, hr = cmd.Points[0].Y * sy;
                        double st = cmd.Points[1].X * Math.PI / 180, sw = cmd.Points[1].Y * Math.PI / 180;
                        double cx = current.X - wr * Math.Cos(st), cy = current.Y - hr * Math.Sin(st);
                        var end = new Vector2((float)(cx + wr * Math.Cos(st + sw)), (float)(cy + hr * Math.Sin(st + sw)));
                        if (Math.Abs(sw) >= 2 * Math.PI - 1e-3)
                        {
                            // A full circle: split in two so the arc isn't empty.
                            var mid = new Vector2((float)(cx + wr * Math.Cos(st + sw / 2)), (float)(cy + hr * Math.Sin(st + sw / 2)));
                            pb.AddArc(mid, (float)wr, (float)hr, 0, sw > 0 ? CanvasSweepDirection.Clockwise : CanvasSweepDirection.CounterClockwise, CanvasArcSize.Small);
                        }

                        pb.AddArc(end, (float)wr, (float)hr, 0, sw > 0 ? CanvasSweepDirection.Clockwise : CanvasSweepDirection.CounterClockwise,
                            Math.Abs(sw) > Math.PI && Math.Abs(sw) < 2 * Math.PI - 1e-3 ? CanvasArcSize.Large : CanvasArcSize.Small);
                        current = end;
                        break;
                    }

                    case 'Z' when inFigure:
                        pb.EndFigure(CanvasFigureLoop.Closed);
                        inFigure = false;
                        closedAny = true;
                        break;
                }
            }

            if (inFigure) pb.EndFigure(CanvasFigureLoop.Open);
            var geo = CanvasGeometry.CreatePath(pb);
            if (path.Filled && (closedAny || path.Commands.Count > 2)) filled.Add(geo);
            else open.Add(geo);
        }

        if (open.Count > 0) strokeOnly = CanvasGeometry.CreateGroup(rc, [.. open]);
        return filled.Count switch
        {
            0 => null,
            1 => filled[0],
            _ => CanvasGeometry.CreateGroup(rc, [.. filled]),
        };
    }

    // ---- Pictures ---------------------------------------------------------------

    private static void DrawPicture(CanvasDrawingSession ds, PictureElement pic, SlideImageCache images, Matrix3x2 baseTransform)
    {
        if (images.Get(pic.MediaPath) is not { } bmp) return;
        ds.Transform = ElementTransform(pic, includeFlip: true) * baseTransform;
        var src = bmp.Bounds;
        double l = pic.CropLeft * src.Width, t = pic.CropTop * src.Height;
        double r = pic.CropRight * src.Width, btm = pic.CropBottom * src.Height;
        var crop = new Rect(src.X + l, src.Y + t, Math.Max(1, src.Width - l - r), Math.Max(1, src.Height - t - btm));

        if (pic.Geometry is "ellipse" or "roundRect")
        {
            var b = pic.Bounds;
            using var clip = pic.Geometry == "ellipse"
                ? CanvasGeometry.CreateEllipse(ds, (float)(b.X + b.Width / 2), (float)(b.Y + b.Height / 2), (float)b.Width / 2, (float)b.Height / 2)
                : CanvasGeometry.CreateRoundedRectangle(ds, pic.Bounds, (float)(Math.Min(b.Width, b.Height) / 6), (float)(Math.Min(b.Width, b.Height) / 6));
            using (ds.CreateLayer(1, clip)) ds.DrawImage(bmp, pic.Bounds, crop, 1, CanvasImageInterpolation.HighQualityCubic);
        }
        else
        {
            ds.DrawImage(bmp, pic.Bounds, crop, 1, CanvasImageInterpolation.HighQualityCubic);
        }
    }

    private static void FillRect(CanvasDrawingSession ds, Rect r, Fill fill, SlideImageCache images)
    {
        if (fill.ImagePath is { } img)
        {
            if (images.Get(img) is { } bmp) ds.DrawImage(bmp, r, bmp.Bounds, 1, CanvasImageInterpolation.HighQualityCubic);
        }
        else if (fill.Gradient is { Count: > 1 })
        {
            using var brush = GradientBrush(ds, fill, r);
            ds.FillRectangle(r, brush);
        }
        else if (fill.Color.A > 0)
        {
            ds.FillRectangle(r, fill.Color);
        }
    }

    // ---- Tables -----------------------------------------------------------------

    private static void DrawTable(CanvasDrawingSession ds, TableElement table, SlideImageCache images)
    {
        var colX = new List<double> { table.Bounds.X };
        foreach (var w in table.Columns) colX.Add(colX[^1] + w);
        var rowY = new List<double> { table.Bounds.Y };

        // Rows grow to fit their text, like PowerPoint does.
        for (int r = 0; r < table.Rows.Count; r++)
        {
            var row = table.Rows[r];
            double height = row.Height;
            int c = 0;
            foreach (var cell in row.Cells)
            {
                if (!cell.Merged && cell.RowSpan == 1 && cell.Text is { IsEmpty: false } text && c < table.Columns.Count)
                {
                    double width = colX[Math.Min(colX.Count - 1, c + cell.GridSpan)] - colX[c];
                    height = Math.Max(height, MeasureText(ds, text, width) + text.InsetTop + text.InsetBottom);
                }

                c++;
            }

            rowY.Add(rowY[^1] + height);
        }

        var gridColor = Color.FromArgb(255, 255, 255, 255);
        for (int r = 0; r < table.Rows.Count; r++)
        {
            int c = 0;
            foreach (var cell in table.Rows[r].Cells)
            {
                if (c >= table.Columns.Count) break;
                if (!cell.Merged)
                {
                    int c2 = Math.Min(table.Columns.Count, c + Math.Max(1, cell.GridSpan));
                    int r2 = Math.Min(table.Rows.Count, r + Math.Max(1, cell.RowSpan));
                    var rect = new Rect(colX[c], rowY[r], colX[c2] - colX[c], rowY[r2] - rowY[r]);
                    if (cell.Fill is { } fill) FillRect(ds, rect, fill, images);
                    else gridColor = Color.FromArgb(255, 160, 160, 160);
                    if (cell.Borders is { } borders) DrawCellBorders(ds, rect, borders);
                    else ds.DrawRectangle(rect, table.BorderColor ?? gridColor, table.BorderColor is null ? 1 : 0.5f);
                    if (cell.Text is { IsEmpty: false } text)
                    {
                        using (ds.CreateLayer(1, rect)) DrawText(ds, text, rect);
                    }
                }

                c++;
            }
        }
    }

    private static void DrawCellBorders(CanvasDrawingSession ds, Rect r, CellBorders b)
    {
        void Line(BorderLine? line, double x1, double y1, double x2, double y2)
        {
            if (line is null) return;
            float w = (float)Math.Max(0.5, line.Width);
            if (line.Dash)
            {
                using var style = new Microsoft.Graphics.Canvas.Geometry.CanvasStrokeStyle { DashStyle = Microsoft.Graphics.Canvas.Geometry.CanvasDashStyle.Dash };
                ds.DrawLine((float)x1, (float)y1, (float)x2, (float)y2, line.Color, w, style);
            }
            else
            {
                ds.DrawLine((float)x1, (float)y1, (float)x2, (float)y2, line.Color, w);
            }
        }

        Line(b.Top, r.Left, r.Top, r.Right, r.Top);
        Line(b.Bottom, r.Left, r.Bottom, r.Right, r.Bottom);
        Line(b.Left, r.Left, r.Top, r.Left, r.Bottom);
        Line(b.Right, r.Right, r.Top, r.Right, r.Bottom);
    }

    // ---- Text -------------------------------------------------------------------

    internal static double MeasureText(ICanvasResourceCreator ds, TextBody body, double boxWidth)
    {
        double total = 0;
        foreach (var p in body.Paragraphs)
        {
            using var layout = CreateLayout(ds, p, boxWidth - body.InsetLeft - body.InsetRight - p.MarginLeft, body.Wrap);
            total += p.SpaceBefore + ParagraphHeight(layout, p) + p.SpaceAfter;
        }

        return total;
    }

    private static void DrawText(CanvasDrawingSession ds, TextBody body, Rect box)
    {
        double innerWidth = Math.Max(1, box.Width - body.InsetLeft - body.InsetRight);
        var layouts = new List<(TextParagraph P, CanvasTextLayout? Layout, double Height)>();
        double total = 0;
        try
        {
            for (int i = 0; i < body.Paragraphs.Count; i++)
            {
                var p = body.Paragraphs[i];
                var layout = CreateLayout(ds, p, innerWidth - p.MarginLeft, body.Wrap);
                double h = ParagraphHeight(layout, p);
                layouts.Add((p, layout, h));
                total += (i > 0 ? p.SpaceBefore : 0) + h + (i < body.Paragraphs.Count - 1 ? p.SpaceAfter : 0);
            }

            double innerTop = box.Y + body.InsetTop;
            double innerHeight = box.Height - body.InsetTop - body.InsetBottom;
            double y = body.Anchor switch
            {
                TextAnchor.Middle => innerTop + (innerHeight - total) / 2,
                TextAnchor.Bottom => innerTop + innerHeight - total,
                _ => innerTop,
            };

            for (int i = 0; i < layouts.Count; i++)
            {
                var (p, layout, h) = layouts[i];
                if (i > 0) y += p.SpaceBefore;
                double x = box.X + body.InsetLeft + p.MarginLeft;
                if (layout is not null)
                {
                    // Unwrapped text is laid out in a wide box; line it up by hand.
                    double dx = 0;
                    if (!body.Wrap)
                    {
                        double textWidth = layout.LayoutBounds.Width;
                        dx = p.Align switch
                        {
                            TextAlign.Center => (innerWidth - p.MarginLeft - textWidth) / 2,
                            TextAlign.Right => innerWidth - p.MarginLeft - textWidth,
                            _ => 0,
                        };
                    }

                    if (p.Bullet is not null)
                    {
                        using var bulletFormat = new CanvasTextFormat
                        {
                            FontFamily = p.BulletFont ?? p.Runs.FirstOrDefault()?.FontFamily ?? "Malgun Gothic",
                            FontSize = (float)Math.Max(1, p.BulletSize),
                            WordWrapping = CanvasWordWrapping.NoWrap,
                        };
                        double bx = x + dx + Math.Min(0, p.Indent);
                        var lines = layout.LineMetrics;
                        double baselineShift = lines.Length > 0 ? lines[0].Baseline - p.BulletSize * 0.95 : 0;
                        ds.DrawText(p.Bullet, (float)bx, (float)(y + Math.Max(0, baselineShift)), p.BulletColor ?? Color.FromArgb(255, 0, 0, 0), bulletFormat);
                    }

                    ds.DrawTextLayout(layout, (float)(x + dx), (float)y, Color.FromArgb(255, 0, 0, 0));
                }

                y += h + p.SpaceAfter;
            }
        }
        finally
        {
            foreach (var (_, layout, _) in layouts) layout?.Dispose();
        }
    }

    internal static double ParagraphHeight(CanvasTextLayout? layout, TextParagraph p) =>
        layout is null ? p.EmptySize * 1.2 * p.LineSpacing : layout.LayoutBounds.Height;

    internal static CanvasTextLayout? CreateLayout(ICanvasResourceCreator rc, TextParagraph p, double width, bool wrap)
    {
        var sb = new System.Text.StringBuilder();
        var spans = new List<(int Start, int Length, TextRun Run)>();
        foreach (var run in p.Runs)
        {
            if (run.Text.Length == 0) continue;
            spans.Add((sb.Length, run.Text.Length, run));
            sb.Append(run.Text);
        }

        if (sb.Length == 0) return null;
        string text = sb.ToString();
        var first = spans[0].Run;
        using var format = new CanvasTextFormat
        {
            FontFamily = first.FontFamily,
            FontSize = (float)first.Size,
            WordWrapping = wrap ? CanvasWordWrapping.Wrap : CanvasWordWrapping.NoWrap,
            HorizontalAlignment = wrap
                ? p.Align switch
                {
                    TextAlign.Center => CanvasHorizontalAlignment.Center,
                    TextAlign.Right => CanvasHorizontalAlignment.Right,
                    TextAlign.Justify => CanvasHorizontalAlignment.Justified,
                    _ => CanvasHorizontalAlignment.Left,
                }
                : CanvasHorizontalAlignment.Left,
        };

        var layout = new CanvasTextLayout(rc, text, format, wrap ? (float)Math.Max(1, width) : 100000f, 100000f);
        foreach (var (start, length, run) in spans)
        {
            layout.SetFontSize(start, length, (float)(run.Baseline != 0 ? run.Size * 0.65 : run.Size));
            layout.SetFontFamily(start, length, run.FontFamily);
            layout.SetFontWeight(start, length, run.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal);
            layout.SetFontStyle(start, length, run.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal);
            if (run.Underline) layout.SetUnderline(start, length, true);
            if (run.Strike) layout.SetStrikethrough(start, length, true);
            layout.SetColor(start, length, run.Color);

            // Hangul and other East Asian characters use the East Asian font of the run.
            if (!string.Equals(run.EastAsianFontFamily, run.FontFamily, StringComparison.OrdinalIgnoreCase))
            {
                int i = 0;
                while (i < length)
                {
                    if (!IsEastAsian(text[start + i])) { i++; continue; }
                    int j = i;
                    while (j < length && (IsEastAsian(text[start + j]) || text[start + j] == ' ')) j++;
                    layout.SetFontFamily(start + i, j - i, run.EastAsianFontFamily);
                    i = j;
                }
            }
        }

        if (Math.Abs(p.LineSpacing - 1) > 0.01)
        {
            layout.LineSpacingMode = CanvasLineSpacingMode.Proportional;
            layout.LineSpacing = (float)p.LineSpacing;
            layout.LineSpacingBaseline = (float)p.LineSpacing;
        }

        return layout;
    }

    private static bool IsEastAsian(char ch) =>
        ch is >= 'ᄀ' and <= 'ᇿ'   // Hangul Jamo
            or >= '　' and <= 'ヿ'   // CJK punctuation, kana
            or >= '㄰' and <= '㆏'   // Hangul compatibility Jamo
            or >= '㐀' and <= '鿿'   // CJK ideographs
            or >= '가' and <= '힯'   // Hangul syllables
            or >= '豈' and <= '﫿'
            or >= '＀' and <= '￯';
}
