using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Preview.Archives;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Preview.Imaging;

/// <summary>"이미지 변환": change the format (PNG → JPG, …) and/or the size of one or more pictures.</summary>
public static class ImageConvertTasks
{
    private sealed record Format(string Label, string Extension, Guid? EncoderId, bool HasAlpha, bool HasQuality);

    private enum SizeMode { Keep, Percent, LongEdge, Exact }

    private enum SaveMode { NewFile, SubFolder, Replace }

    private sealed record Options(Format Format, double Quality, SizeMode Size, double Percent, uint LongEdge, uint Width, uint Height, bool KeepAspect, bool NoEnlarge, SaveMode Save, Decoration? Decoration);

    private static readonly string[] s_sizeLabels = ["원래 크기 그대로", "비율로 (%)", "긴 쪽 길이 맞추기 (픽셀)", "가로·세로 직접 정하기 (픽셀)"];

    private static readonly string[] s_saveLabels = ["같은 폴더에 새 파일로", "'변환됨' 폴더에 저장", "원본 바꾸기 (원본은 휴지통으로)"];

    public static bool CanConvert(string path) => Viewer.FolderNavigator.IsSupported(path);

    private static List<Format> AvailableFormats()
    {
        var list = new List<Format>
        {
            new("원래 형식 그대로", string.Empty, null, true, true),
            new("JPG (사진, 작은 용량)", ".jpg", BitmapEncoder.JpegEncoderId, false, true),
            new("PNG (손실 없음, 투명 유지)", ".png", BitmapEncoder.PngEncoderId, true, false),
            new("BMP", ".bmp", BitmapEncoder.BmpEncoderId, false, false),
            new("GIF (첫 장면만)", ".gif", BitmapEncoder.GifEncoderId, true, false),
            new("TIFF", ".tif", BitmapEncoder.TiffEncoderId, true, false),
            new("JPEG XR (.jxr)", ".jxr", BitmapEncoder.JpegXREncoderId, true, true),
        };

        try
        {
            // HEIC needs the "HEVC 비디오 확장" from the Store; offer it only when its encoder is installed.
            if (BitmapEncoder.GetEncoderInformationEnumerator().Any(e => e.CodecId == BitmapEncoder.HeifEncoderId))
            {
                list.Add(new("HEIC (아이폰 사진 형식)", ".heic", BitmapEncoder.HeifEncoderId, true, true));
            }
        }
        catch
        {
        }

        return list;
    }

    private static Format ForExtension(string path, List<Format> formats)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpeg" or ".jpe" or ".jfif" => ".jpg",
            ".tiff" => ".tif",
            ".wdp" => ".jxr",
            ".heif" => ".heic",
            var e => e,
        };
        return formats.FirstOrDefault(f => f.Extension == ext) ?? formats.First(f => f.Extension == ".png");
    }

    /// <summary>Asks for options and converts <paramref name="files"/>. Returns the files written (empty if cancelled).</summary>
    public static async Task<IReadOnlyList<string>> ConvertAsync(XamlRoot root, IReadOnlyList<string> files, nint owner)
    {
        files = files.Where(CanConvert).ToList();
        if (files.Count == 0)
        {
            await ArchiveTasks.ShowErrorAsync(root, "이미지 변환", "변환할 사진을 고르세요. (JPG, PNG, BMP, GIF, TIFF, HEIC, WebP 등)");
            return [];
        }

        var formats = AvailableFormats();
        var formatBox = new ComboBox { Header = "바꿀 형식", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 1 };
        foreach (var f in formats) formatBox.Items.Add(f.Label);
        var quality = new Slider { Header = "품질", Minimum = 10, Maximum = 100, StepFrequency = 1, Value = 90 };
        var qualityText = new TextBlock { Opacity = 0.7, FontSize = 12 };

        var sizeBox = new ComboBox { Header = "크기", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        foreach (var s in s_sizeLabels) sizeBox.Items.Add(s);
        var percentBox = new NumberBox { Header = "비율 (%)", Minimum = 1, Maximum = 1000, Value = 50, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var longEdgeBox = new NumberBox { Header = "긴 쪽 (픽셀)", Minimum = 1, Maximum = 30000, Value = 1920, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var widthBox = new NumberBox { Header = "가로 (픽셀)", Minimum = 1, Maximum = 30000, Value = 1920, MinWidth = 150 };
        var heightBox = new NumberBox { Header = "세로 (픽셀)", Minimum = 1, Maximum = 30000, Value = 1080, MinWidth = 150 };
        var exactPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        exactPanel.Children.Add(widthBox);
        exactPanel.Children.Add(heightBox);
        var keepAspect = new CheckBox { Content = "가로세로 비율 유지 (정한 크기 안에 맞추기)", IsChecked = true };
        var noEnlarge = new CheckBox { Content = "원본보다 크게 만들지 않기", IsChecked = true };

        var decorations = ImageDecorations.Create(owner);

        var saveBox = new ComboBox { Header = "저장", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        foreach (var s in s_saveLabels) saveBox.Items.Add(s);
        var note = new TextBlock { Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap };

        void Sync()
        {
            var format = formats[Math.Max(0, formatBox.SelectedIndex)];
            bool q = format.HasQuality;
            quality.Visibility = qualityText.Visibility = q ? Visibility.Visible : Visibility.Collapsed;
            qualityText.Text = $"{quality.Value:0} (높을수록 화질이 좋고 용량이 커요. 보통 85~92)";
            var size = (SizeMode)Math.Max(0, sizeBox.SelectedIndex);
            percentBox.Visibility = size == SizeMode.Percent ? Visibility.Visible : Visibility.Collapsed;
            longEdgeBox.Visibility = size == SizeMode.LongEdge ? Visibility.Visible : Visibility.Collapsed;
            exactPanel.Visibility = keepAspect.Visibility = size == SizeMode.Exact ? Visibility.Visible : Visibility.Collapsed;
            noEnlarge.Visibility = size is SizeMode.LongEdge or SizeMode.Exact ? Visibility.Visible : Visibility.Collapsed;
            note.Text = "회전 정보는 사진에 바로 적용되고, 촬영 정보(EXIF)는 새 파일에 옮겨지지 않아요."
                + (format.HasAlpha ? string.Empty : " 투명한 부분은 흰색이 돼요.");
        }

        formatBox.SelectionChanged += (_, _) => Sync();
        sizeBox.SelectionChanged += (_, _) => Sync();
        quality.ValueChanged += (_, _) => Sync();
        Sync();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = files.Count == 1 ? Path.GetFileName(files[0]) : $"사진 {files.Count}개", Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(formatBox);
        panel.Children.Add(quality);
        panel.Children.Add(qualityText);
        panel.Children.Add(sizeBox);
        panel.Children.Add(percentBox);
        panel.Children.Add(longEdgeBox);
        panel.Children.Add(exactPanel);
        panel.Children.Add(keepAspect);
        panel.Children.Add(noEnlarge);
        panel.Children.Add(decorations.Panel);
        panel.Children.Add(saveBox);
        panel.Children.Add(note);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "이미지 변환",
            Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = "변환",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };

        Options? options = null;
        dialog.PrimaryButtonClick += (_, _) =>
        {
            static uint Px(NumberBox box) => (uint)Math.Clamp(double.IsNaN(box.Value) ? 1 : Math.Round(box.Value), 1, 30000);
            options = new Options(
                formats[Math.Max(0, formatBox.SelectedIndex)],
                quality.Value / 100.0,
                (SizeMode)Math.Max(0, sizeBox.SelectedIndex),
                double.IsNaN(percentBox.Value) ? 100 : Math.Clamp(percentBox.Value, 1, 1000),
                Px(longEdgeBox),
                Px(widthBox),
                Px(heightBox),
                keepAspect.IsChecked == true,
                noEnlarge.IsChecked == true,
                (SaveMode)Math.Max(0, saveBox.SelectedIndex),
                decorations.Result());
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || options is null) return [];
        if (options.Format.EncoderId is null && options.Size == SizeMode.Keep && options.Decoration is null)
        {
            await ArchiveTasks.ShowErrorAsync(root, "이미지 변환", "형식도 크기도 그대로이고 워터마크·테두리도 없어서 바꿀 게 없어요.");
            return [];
        }

        var pictures = new Dictionary<string, Microsoft.Graphics.Canvas.CanvasBitmap>(StringComparer.OrdinalIgnoreCase);
        var written = new List<string>();
        var replaced = new List<string>();
        var failures = new List<string>();
        bool ok = await ArchiveTasks.RunWithProgressAsync(root, "변환하는 중…", files.Count == 1 ? Path.GetFileName(files[0]) : $"사진 {files.Count}개", async (progress, token) =>
        {
            for (int i = 0; i < files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                string source = files[i];
                try
                {
                    var format = options.Format.EncoderId is null ? ForExtension(source, formats) : options.Format;
                    string output = await ConvertOneAsync(source, format, options, pictures);
                    written.Add(output);
                    if (options.Save == SaveMode.Replace && !string.Equals(output, source, StringComparison.OrdinalIgnoreCase)) replaced.Add(source);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failures.Add($"{Path.GetFileName(source)}: {ex.Message}");
                }

                progress.Report((i + 1) / (double)files.Count);
            }
        });

        foreach (var picture in pictures.Values) picture.Dispose();

        // A different format got a new name; the original goes to the recycle bin.
        if (replaced.Count > 0) await Shell.FileOperations.DeleteAsync(owner, replaced, permanent: false);

        if (failures.Count > 0)
        {
            await ArchiveTasks.ShowErrorAsync(root, "이미지 변환", $"{failures.Count}개는 변환하지 못했어요.\n\n" + string.Join("\n", failures.Take(10)) + (failures.Count > 10 ? "\n…" : string.Empty));
        }

        return ok || written.Count > 0 ? written : [];
    }

    private static (uint Width, uint Height) TargetSize(uint w, uint h, Options o)
    {
        double sx = 1, sy = 1;
        switch (o.Size)
        {
            case SizeMode.Percent:
                sx = sy = o.Percent / 100.0;
                break;
            case SizeMode.LongEdge:
                sx = sy = o.LongEdge / (double)Math.Max(w, h);
                break;
            case SizeMode.Exact when o.KeepAspect:
                sx = sy = Math.Min(o.Width / (double)w, o.Height / (double)h);
                break;
            case SizeMode.Exact:
                sx = o.Width / (double)w;
                sy = o.Height / (double)h;
                break;
        }

        if (o.NoEnlarge && o.Size is SizeMode.LongEdge or SizeMode.Exact)
        {
            sx = Math.Min(sx, 1);
            sy = Math.Min(sy, 1);
        }

        return ((uint)Math.Max(1, Math.Round(w * sx)), (uint)Math.Max(1, Math.Round(h * sy)));
    }

    private static async Task<string> ConvertOneAsync(string source, Format format, Options o, Dictionary<string, Microsoft.Graphics.Canvas.CanvasBitmap> pictures)
    {
        byte[] pixels;
        uint width, height;
        double dpiX, dpiY;
        using (IRandomAccessStream input = await Viewer.ImageLoader.OpenStreamAsync(source))
        {
            var decoder = await BitmapDecoder.CreateAsync(input);
            dpiX = decoder.DpiX > 0 ? decoder.DpiX : 96;
            dpiY = decoder.DpiY > 0 ? decoder.DpiY : 96;

            // Work out the size the user sees (after EXIF rotation), then map it back onto the stored pixels.
            uint ow = decoder.OrientedPixelWidth, oh = decoder.OrientedPixelHeight;
            (uint tw, uint th) = TargetSize(ow, oh, o);
            bool swapped = ow != decoder.PixelWidth;
            var transform = new BitmapTransform
            {
                ScaledWidth = swapped ? th : tw,
                ScaledHeight = swapped ? tw : th,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            pixels = data.DetachPixelData();
            width = tw;
            height = th;
        }

        if (o.Decoration is { } decoration)
        {
            (pixels, width, height) = await ImageDecorations.ApplyAsync(pixels, width, height, decoration, pictures);
        }

        if (!format.HasAlpha)
        {
            // JPG/BMP have no transparency: blend onto white instead of leaving black.
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int a = pixels[i + 3];
                if (a == 255) continue;
                pixels[i] = (byte)((pixels[i] * a + 255 * (255 - a)) / 255);
                pixels[i + 1] = (byte)((pixels[i + 1] * a + 255 * (255 - a)) / 255);
                pixels[i + 2] = (byte)((pixels[i + 2] * a + 255 * (255 - a)) / 255);
                pixels[i + 3] = 255;
            }
        }

        string folder = Path.GetDirectoryName(source)!;
        string name = Path.GetFileNameWithoutExtension(source);
        bool sameFormat = string.Equals(ForExtension(source, AvailableFormats()).Extension, format.Extension, StringComparison.Ordinal);
        string target = o.Save switch
        {
            SaveMode.SubFolder => Unique(Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "변환됨")).FullName, name + format.Extension)),
            SaveMode.Replace when sameFormat => source,
            SaveMode.Replace => Unique(Path.Combine(folder, name + format.Extension)),
            _ => Unique(Path.Combine(folder, name + (sameFormat ? " (변환)" : string.Empty) + format.Extension)),
        };

        string temp = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new InMemoryRandomAccessStream())
            {
                var props = new BitmapPropertySet();
                if (format.HasQuality) props.Add("ImageQuality", new BitmapTypedValue((float)o.Quality, Windows.Foundation.PropertyType.Single));
                var encoder = props.Count > 0
                    ? await BitmapEncoder.CreateAsync(format.EncoderId!.Value, stream, props)
                    : await BitmapEncoder.CreateAsync(format.EncoderId!.Value, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, format.HasAlpha ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore, width, height, dpiX, dpiY, pixels);
                await encoder.FlushAsync();

                stream.Seek(0);
                var bytes = new byte[stream.Size];
                using var reader = new DataReader(stream.GetInputStreamAt(0));
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
                await File.WriteAllBytesAsync(temp, bytes);
            }

            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }

        return target;
    }

    private static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
