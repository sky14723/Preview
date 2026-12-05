using System.Collections.Immutable;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.UI;

namespace Preview.Editor;

/// <summary>
/// Something drawn on top of the photo. Objects are immutable: every edit makes a new one,
/// which makes undo/redo a matter of keeping old lists around.
/// </summary>
public abstract class EditObject
{
    public abstract Rect Bounds { get; }

    public virtual bool CanResize => false;

    public abstract void Draw(CanvasDrawingSession ds);

    public abstract EditObject MovedBy(Vector2 delta);

    public virtual EditObject ResizedTo(Rect bounds) => this;

    public virtual EditObject WithColor(Color color) => this;

    public virtual EditObject WithWidth(float width) => this;

    public virtual bool HitTest(Vector2 p, float tolerance) => Inflate(Bounds, tolerance).Contains(p.ToPoint());

    protected static Rect Inflate(Rect r, double by) => new(r.X - by, r.Y - by, r.Width + (2 * by), r.Height + (2 * by));

    protected static readonly CanvasStrokeStyle RoundStroke = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round,
    };
}

public sealed class StrokeObject(ImmutableArray<Vector2> points, Color color, float width) : EditObject
{
    public ImmutableArray<Vector2> Points { get; } = points;

    public Color Color { get; } = color;

    public float Width { get; } = width;

    public override Rect Bounds
    {
        get
        {
            if (Points.IsEmpty) return Rect.Empty;
            float minX = Points.Min(p => p.X), minY = Points.Min(p => p.Y), maxX = Points.Max(p => p.X), maxY = Points.Max(p => p.Y);
            float h = Width / 2;
            return new Rect(minX - h, minY - h, maxX - minX + Width, maxY - minY + Width);
        }
    }

    public override void Draw(CanvasDrawingSession ds)
    {
        if (Points.Length == 1)
        {
            ds.FillCircle(Points[0], Width / 2, Color);
            return;
        }

        using var builder = new CanvasPathBuilder(ds);
        builder.BeginFigure(Points[0]);
        for (int i = 1; i < Points.Length; i++) builder.AddLine(Points[i]);
        builder.EndFigure(CanvasFigureLoop.Open);
        using var geometry = CanvasGeometry.CreatePath(builder);
        ds.DrawGeometry(geometry, Color, Width, RoundStroke);
    }

    public override EditObject MovedBy(Vector2 delta) => new StrokeObject(Points.Select(p => p + delta).ToImmutableArray(), Color, Width);

    public override EditObject WithColor(Color color) => new StrokeObject(Points, color, Width);

    public override EditObject WithWidth(float width) => new StrokeObject(Points, Color, width);
}

public enum ShapeKind { Rectangle, Ellipse, Line, Arrow }

public sealed class ShapeObject(ShapeKind kind, Vector2 a, Vector2 b, Color color, float width, bool fill) : EditObject
{
    public ShapeKind Kind { get; } = kind;

    public Vector2 A { get; } = a;

    public Vector2 B { get; } = b;

    public Color Color { get; } = color;

    public float Width { get; } = width;

    public bool Fill { get; } = fill;

    private Rect Box => new(A.ToPoint(), B.ToPoint());

    public override Rect Bounds => Inflate(Box, Kind is ShapeKind.Arrow ? Width * 3 : Width / 2);

    public override bool CanResize => Kind is ShapeKind.Rectangle or ShapeKind.Ellipse;

    public override void Draw(CanvasDrawingSession ds)
    {
        var box = Box;
        switch (Kind)
        {
            case ShapeKind.Rectangle when Fill:
                ds.FillRectangle(box, Color);
                break;
            case ShapeKind.Rectangle:
                ds.DrawRectangle(box, Color, Width, RoundStroke);
                break;
            case ShapeKind.Ellipse:
                var c = new Vector2((float)(box.X + (box.Width / 2)), (float)(box.Y + (box.Height / 2)));
                if (Fill) ds.FillEllipse(c, (float)box.Width / 2, (float)box.Height / 2, Color);
                else ds.DrawEllipse(c, (float)box.Width / 2, (float)box.Height / 2, Color, Width);
                break;
            case ShapeKind.Line:
                ds.DrawLine(A, B, Color, Width, RoundStroke);
                break;
            case ShapeKind.Arrow:
                ds.DrawLine(A, B, Color, Width, RoundStroke);
                var dir = B - A;
                if (dir.LengthSquared() > 1)
                {
                    dir = Vector2.Normalize(dir);
                    float head = Math.Max(10, Width * 4);
                    var left = Vector2.Transform(-dir, Matrix3x2.CreateRotation(0.5f)) * head;
                    var right = Vector2.Transform(-dir, Matrix3x2.CreateRotation(-0.5f)) * head;
                    ds.DrawLine(B, B + left, Color, Width, RoundStroke);
                    ds.DrawLine(B, B + right, Color, Width, RoundStroke);
                }

                break;
        }
    }

    public override bool HitTest(Vector2 p, float tolerance)
    {
        if (Kind is ShapeKind.Line or ShapeKind.Arrow)
        {
            // Distance from the segment.
            var ab = B - A;
            float t = ab.LengthSquared() > 0 ? Math.Clamp(Vector2.Dot(p - A, ab) / ab.LengthSquared(), 0, 1) : 0;
            return Vector2.Distance(p, A + (ab * t)) <= tolerance + (Width / 2);
        }

        return base.HitTest(p, tolerance);
    }

    public override EditObject MovedBy(Vector2 delta) => new ShapeObject(Kind, A + delta, B + delta, Color, Width, Fill);

    public override EditObject ResizedTo(Rect r) =>
        new ShapeObject(Kind, new Vector2((float)r.X, (float)r.Y), new Vector2((float)(r.X + r.Width), (float)(r.Y + r.Height)), Color, Width, Fill);

    public override EditObject WithColor(Color color) => new ShapeObject(Kind, A, B, color, Width, Fill);

    public override EditObject WithWidth(float width) => new ShapeObject(Kind, A, B, Color, width, Fill);

    public ShapeObject WithFill(bool fill) => new(Kind, A, B, Color, Width, fill);
}

public sealed class TextObject(string text, Vector2 position, Color color, float fontSize) : EditObject
{
    public const string FontFamily = "Malgun Gothic";

    public string Text { get; } = text;

    public Vector2 Position { get; } = position;

    public Color Color { get; } = color;

    public float FontSize { get; } = fontSize;

    public override Rect Bounds
    {
        get
        {
            using var layout = CreateLayout(CanvasDevice.GetSharedDevice());
            var r = layout.LayoutBounds;
            return new Rect(Position.X, Position.Y, r.Width, r.Height);
        }
    }

    public CanvasTextLayout CreateLayout(ICanvasResourceCreator device) =>
        new(device, Text, new CanvasTextFormat { FontFamily = FontFamily, FontSize = FontSize, WordWrapping = CanvasWordWrapping.NoWrap }, 0, 0);

    public override void Draw(CanvasDrawingSession ds)
    {
        using var layout = CreateLayout(ds);
        ds.DrawTextLayout(layout, Position, Color);
    }

    public override EditObject MovedBy(Vector2 delta) => new TextObject(Text, Position + delta, Color, FontSize);

    public override EditObject WithColor(Color color) => new TextObject(Text, Position, color, FontSize);

    public TextObject WithText(string text) => new(text, Position, Color, FontSize);

    public TextObject WithFontSize(float size) => new(Text, Position, Color, size);
}

public sealed class ImageObject(CanvasBitmap bitmap, Rect destination) : EditObject
{
    public CanvasBitmap Bitmap { get; } = bitmap;

    public Rect Destination { get; } = destination;

    public override Rect Bounds => Destination;

    public override bool CanResize => true;

    public override void Draw(CanvasDrawingSession ds) =>
        ds.DrawImage(Bitmap, Destination, Bitmap.Bounds, 1f, CanvasImageInterpolation.HighQualityCubic);

    public override EditObject MovedBy(Vector2 delta) =>
        new ImageObject(Bitmap, new Rect(Destination.X + delta.X, Destination.Y + delta.Y, Destination.Width, Destination.Height));

    /// <summary>Photos keep their aspect ratio; the width decides.</summary>
    public override EditObject ResizedTo(Rect r)
    {
        double aspect = Bitmap.SizeInPixels.Height / (double)Bitmap.SizeInPixels.Width;
        return new ImageObject(Bitmap, new Rect(r.X, r.Y, Math.Max(4, r.Width), Math.Max(4, r.Width) * aspect));
    }
}

/// <summary>One snapshot of the document: the photo, brightness/contrast/HDR, and the objects on top.</summary>
public sealed record EditorState(CanvasBitmap Base, ImmutableList<EditObject> Objects, float Brightness, float Contrast, float Hdr = 0)
{
    public uint Width => Base.SizeInPixels.Width;

    public uint Height => Base.SizeInPixels.Height;

    public bool HasAdjustments => Brightness != 0 || Contrast != 0 || Hdr != 0;

    /// <summary>Draws everything in image pixel coordinates.</summary>
    public void Draw(CanvasDrawingSession ds)
    {
        if (HasAdjustments)
        {
            var disposables = new List<IDisposable>();
            try
            {
                ICanvasImage image = Base;
                if (Hdr > 0)
                {
                    // "HDR 효과": lift shadows, pull down highlights and boost local contrast (clarity),
                    // then add a little saturation so the result looks like a tone-mapped HDR photo.
                    float k = Math.Clamp(Hdr / 100f, 0, 1);
                    var tone = new HighlightsAndShadowsEffect
                    {
                        Source = image,
                        Shadows = 0.75f * k,
                        Highlights = -0.6f * k,
                        Clarity = 0.8f * k,
                        MaskBlurAmount = 2.5f,
                    };
                    disposables.Add(tone);
                    var saturation = new SaturationEffect { Source = tone, Saturation = 1 + (0.35f * k) };
                    disposables.Add(saturation);
                    var sharpen = new SharpenEffect { Source = saturation, Amount = 2.5f * k, Threshold = 0 };
                    disposables.Add(sharpen);
                    image = sharpen;
                }

                if (Brightness != 0 || Contrast != 0)
                {
                    // Contrast scales around mid-grey, brightness shifts. Both in -100..100.
                    float c = 1 + (Contrast / 100f);
                    float o = (Brightness / 100f) + (0.5f * (1 - c));
                    var matrix = new ColorMatrixEffect
                    {
                        Source = image,
                        ClampOutput = true,
                        ColorMatrix = new Matrix5x4
                        {
                            M11 = c, M22 = c, M33 = c, M44 = 1,
                            M51 = o, M52 = o, M53 = o,
                        },
                    };
                    disposables.Add(matrix);
                    image = matrix;
                }

                ds.DrawImage(image);
            }
            finally
            {
                foreach (var d in disposables) d.Dispose();
            }
        }
        else
        {
            ds.DrawImage(Base);
        }

        foreach (var obj in Objects) obj.Draw(ds);
    }

    /// <summary>Bakes everything into a single bitmap.</summary>
    public CanvasRenderTarget Flatten()
    {
        var target = new CanvasRenderTarget(Base.Device, Width, Height, 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Color.FromArgb(0, 0, 0, 0));
            Draw(ds);
        }

        return target;
    }
}
