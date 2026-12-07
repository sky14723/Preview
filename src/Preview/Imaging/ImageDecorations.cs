using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.Foundation;
using Windows.UI;

namespace Preview.Imaging;

public enum WatermarkKind { None, Text, Picture }

public enum WatermarkPlace { BottomRight, BottomLeft, Center, TopRight, TopLeft }

/// <summary>What "이미지 변환" adds to every picture: a text or picture watermark and a frame.</summary>
public sealed record Decoration(
    WatermarkKind Kind,
    string Text,
    string? PicturePath,
    WatermarkPlace Place,
    double SizePercent,
    double Opacity,
    bool DarkText,
    double FramePercent,
    Color FrameColor)
{
    public bool HasWatermark => Kind == WatermarkKind.Text ? Text.Trim().Length > 0 : Kind == WatermarkKind.Picture && PicturePath is not null;

    public bool HasFrame => FramePercent > 0;

    public bool IsEmpty => !HasWatermark && !HasFrame;
}

/// <summary>The watermark and frame part of the "이미지 변환" dialog, and the drawing itself.</summary>
public sealed class ImageDecorations
{
    private static readonly string[] s_kinds = ["워터마크 없음", "글자 워터마크", "그림 워터마크 (로고 등)"];
    private static readonly string[] s_places = ["오른쪽 아래", "왼쪽 아래", "가운데", "오른쪽 위", "왼쪽 위"];
    private static readonly string[] s_frames = ["테두리 없음", "흰색 테두리", "검은색 테두리", "회색 테두리"];
    private static readonly Color[] s_frameColors = [Rgb(255, 255, 255), Rgb(255, 255, 255), Rgb(0, 0, 0), Rgb(128, 128, 128)];

    private readonly ComboBox _kind = new() { Header = "워터마크", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
    private readonly TextBox _text = new() { Header = "글자", Text = "© " + DateTime.Now.Year };
    private readonly ComboBox _textColor = new() { Header = "글자 색", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
    private readonly Button _pick = new() { Content = "그림 고르기…" };
    private readonly TextBlock _picked = new() { Opacity = 0.7, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ComboBox _place = new() { Header = "위치", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
    private readonly Slider _size = new() { Header = "크기 (사진 대비 %)", Minimum = 1, Maximum = 50, StepFrequency = 1, Value = 5 };
    private readonly Slider _opacity = new() { Header = "불투명도 (%)", Minimum = 10, Maximum = 100, StepFrequency = 5, Value = 60 };
    private readonly ComboBox _frame = new() { Header = "테두리 (액자)", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
    private readonly Slider _frameSize = new() { Header = "테두리 두께 (짧은 쪽의 %)", Minimum = 1, Maximum = 20, StepFrequency = 0.5, Value = 3 };
    private string? _picture;

    private ImageDecorations(Microsoft.UI.WindowId? owner)
    {
        foreach (var k in s_kinds) _kind.Items.Add(k);
        foreach (var p in s_places) _place.Items.Add(p);
        foreach (var f in s_frames) _frame.Items.Add(f);
        _textColor.Items.Add("흰색 (그림자 포함)");
        _textColor.Items.Add("검은색");

        _kind.SelectionChanged += (_, _) => Sync();
        _frame.SelectionChanged += (_, _) => Sync();
        _pick.Click += async (_, _) =>
        {
            if (owner is not { } id) return;
            try
            {
                var picker = new FileOpenPicker(id) { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
                foreach (string ext in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" }) picker.FileTypeFilter.Add(ext);
                var file = await picker.PickSingleFileAsync();
                if (file is null) return;
                _picture = file.Path;
                Sync();
            }
            catch (Exception ex)
            {
                _picked.Text = ex.Message;
            }
        };

        Panel.Children.Add(_kind);
        Panel.Children.Add(_text);
        Panel.Children.Add(_textColor);
        var pickRow = new StackPanel { Spacing = 4 };
        pickRow.Children.Add(_pick);
        pickRow.Children.Add(_picked);
        _pickRow = pickRow;
        Panel.Children.Add(pickRow);
        Panel.Children.Add(_place);
        Panel.Children.Add(_size);
        Panel.Children.Add(_opacity);
        Panel.Children.Add(_frame);
        Panel.Children.Add(_frameSize);
        Sync();
    }

    private readonly StackPanel _pickRow;

    public StackPanel Panel { get; } = new() { Spacing = 10 };

    public static ImageDecorations Create(nint owner) =>
        new(owner == 0 ? null : Microsoft.UI.Win32Interop.GetWindowIdFromWindow(owner));

    private static Color Rgb(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);

    private void Sync()
    {
        var kind = (WatermarkKind)Math.Max(0, _kind.SelectedIndex);
        _text.Visibility = _textColor.Visibility = kind == WatermarkKind.Text ? Visibility.Visible : Visibility.Collapsed;
        _pickRow.Visibility = kind == WatermarkKind.Picture ? Visibility.Visible : Visibility.Collapsed;
        _place.Visibility = _size.Visibility = _opacity.Visibility = kind == WatermarkKind.None ? Visibility.Collapsed : Visibility.Visible;
        _size.Header = kind == WatermarkKind.Picture ? "크기 (사진 너비 대비 %)" : "글자 크기 (사진 짧은 쪽 대비 %)";
        if (kind == WatermarkKind.Picture && _size.Value < 10) _size.Value = 20;
        if (kind == WatermarkKind.Text && _size.Value > 20) _size.Value = 5;
        _picked.Text = _picture is null ? "고른 그림이 없어요. 투명한 PNG가 잘 어울려요." : Path.GetFileName(_picture);
        _frameSize.Visibility = _frame.SelectedIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The chosen options, or null when nothing is added.</summary>
    public Decoration? Result()
    {
        int frame = Math.Max(0, _frame.SelectedIndex);
        var d = new Decoration(
            (WatermarkKind)Math.Max(0, _kind.SelectedIndex),
            _text.Text,
            _picture,
            (WatermarkPlace)Math.Max(0, _place.SelectedIndex),
            _size.Value,
            _opacity.Value / 100.0,
            _textColor.SelectedIndex == 1,
            frame == 0 ? 0 : _frameSize.Value,
            s_frameColors[frame]);
        return d.IsEmpty ? null : d;
    }

    /// <summary>
    /// Draws <paramref name="d"/> onto BGRA pixels (straight alpha). A frame makes the picture bigger,
    /// so the new size is returned.
    /// </summary>
    public static async Task<(byte[] Pixels, uint Width, uint Height)> ApplyAsync(byte[] pixels, uint width, uint height, Decoration d, Dictionary<string, CanvasBitmap> pictures)
    {
        var device = CanvasDevice.GetSharedDevice();
        uint border = d.HasFrame ? (uint)Math.Max(1, Math.Round(Math.Min(width, height) * d.FramePercent / 100)) : 0;
        uint outW = width + (2 * border), outH = height + (2 * border);
        if (outW > device.MaximumBitmapSizeInPixels || outH > device.MaximumBitmapSizeInPixels)
        {
            throw new NotSupportedException($"사진이 너무 커서 워터마크·테두리를 넣을 수 없어요. ({width} x {height})");
        }

        Premultiply(pixels);
        using var source = CanvasBitmap.CreateFromBytes(device, pixels, (int)width, (int)height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied);
        using var target = new CanvasRenderTarget(device, outW, outH, 96);
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(d.HasFrame ? d.FrameColor : Color.FromArgb(0, 0, 0, 0));
            ds.DrawImage(source, border, border);

            var area = new Rect(border, border, width, height);
            double margin = Math.Min(width, height) * 0.03;
            if (d.Kind == WatermarkKind.Text && d.HasWatermark)
            {
                float fontSize = (float)Math.Max(8, Math.Min(width, height) * d.SizePercent / 100);
                using var format = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = fontSize, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, WordWrapping = CanvasWordWrapping.NoWrap };
                using var layout = new CanvasTextLayout(ds, d.Text.Trim(), format, 0, 0);
                var bounds = layout.LayoutBounds;
                var at = Place(area, bounds.Width, bounds.Height, d.Place, margin);
                byte alpha = (byte)Math.Round(255 * d.Opacity);
                if (!d.DarkText)
                {
                    float shadow = Math.Max(1, fontSize / 18);
                    ds.DrawTextLayout(layout, (float)at.X + shadow, (float)at.Y + shadow, Color.FromArgb((byte)(alpha / 2), 0, 0, 0));
                }

                ds.DrawTextLayout(layout, (float)at.X, (float)at.Y, d.DarkText ? Color.FromArgb(alpha, 0, 0, 0) : Color.FromArgb(alpha, 255, 255, 255));
            }
            else if (d.Kind == WatermarkKind.Picture && d.PicturePath is { } path)
            {
                if (!pictures.TryGetValue(path, out var logo))
                {
                    logo = await CanvasBitmap.LoadAsync(device, path, 96);
                    pictures[path] = logo;
                }

                double w = width * d.SizePercent / 100;
                double h = w * logo.SizeInPixels.Height / Math.Max(1, logo.SizeInPixels.Width);
                var at = Place(area, w, h, d.Place, margin);
                ds.DrawImage(logo, new Rect(at.X, at.Y, w, h), new Rect(0, 0, logo.SizeInPixels.Width, logo.SizeInPixels.Height), (float)d.Opacity);
            }
        }

        byte[] result = target.GetPixelBytes();
        Unpremultiply(result);
        return (result, outW, outH);
    }

    private static Point Place(Rect area, double w, double h, WatermarkPlace place, double margin) => place switch
    {
        WatermarkPlace.BottomLeft => new(area.X + margin, area.Bottom - margin - h),
        WatermarkPlace.Center => new(area.X + ((area.Width - w) / 2), area.Y + ((area.Height - h) / 2)),
        WatermarkPlace.TopRight => new(area.Right - margin - w, area.Y + margin),
        WatermarkPlace.TopLeft => new(area.X + margin, area.Y + margin),
        _ => new(area.Right - margin - w, area.Bottom - margin - h),
    };

    private static void Premultiply(byte[] p)
    {
        for (int i = 0; i < p.Length; i += 4)
        {
            int a = p[i + 3];
            if (a == 255) continue;
            p[i] = (byte)(p[i] * a / 255);
            p[i + 1] = (byte)(p[i + 1] * a / 255);
            p[i + 2] = (byte)(p[i + 2] * a / 255);
        }
    }

    private static void Unpremultiply(byte[] p)
    {
        for (int i = 0; i < p.Length; i += 4)
        {
            int a = p[i + 3];
            if (a is 255 or 0) continue;
            p[i] = (byte)Math.Min(255, p[i] * 255 / a);
            p[i + 1] = (byte)Math.Min(255, p[i + 1] * 255 / a);
            p[i + 2] = (byte)Math.Min(255, p[i + 2] * 255 / a);
        }
    }
}
