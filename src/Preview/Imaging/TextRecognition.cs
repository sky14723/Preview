using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Preview.Imaging;

/// <summary>
/// "글자 인식": reads the text in a picture or a scanned PDF page with the OCR built into Windows
/// (Korean when its recognizer is installed, otherwise the user's languages).
/// </summary>
public static class TextRecognition
{
    public const string MissingLanguage =
        "Windows의 글자 인식 기능을 쓸 수 없어요.\n설정 > 시간 및 언어 > 언어 및 지역 > 한국어 > 언어 옵션에서 '광학 문자 인식'을 설치해 주세요.";

    private static OcrEngine? CreateEngine()
    {
        try
        {
            var korean = new Language("ko");
            if (OcrEngine.IsLanguageSupported(korean) && OcrEngine.TryCreateFromLanguage(korean) is { } engine) return engine;
        }
        catch
        {
        }

        return OcrEngine.TryCreateFromUserProfileLanguages();
    }

    /// <summary>Text of a picture file (or a picture inside an archive / PSD).</summary>
    public static async Task<string> FromFileAsync(string path)
    {
        using var stream = await Viewer.ImageLoader.OpenStreamAsync(path);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        uint w = decoder.OrientedPixelWidth, h = decoder.OrientedPixelHeight;
        double scale = Math.Min(1.0, OcrEngine.MaxImageDimension / (double)Math.Max(w, h));
        var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
        if (scale < 1)
        {
            transform.ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale);
            transform.ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale);
        }

        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        return await RecognizeAsync(bitmap);
    }

    /// <summary>Text of a BGRA picture (a rendered PDF page).</summary>
    public static async Task<string> FromPixelsAsync(byte[] bgra, int width, int height)
    {
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(bgra.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
        return await RecognizeAsync(bitmap);
    }

    /// <summary>The largest page size (in pixels) worth rendering for OCR.</summary>
    public static int MaxDimension => (int)OcrEngine.MaxImageDimension;

    private static async Task<string> RecognizeAsync(SoftwareBitmap bitmap)
    {
        var engine = CreateEngine() ?? throw new NotSupportedException(MissingLanguage);
        var result = await engine.RecognizeAsync(bitmap);
        return string.Join("\r\n", result.Lines.Select(l => KoreanSpacing(l)));
    }

    /// <summary>
    /// Windows puts a space between every Japanese/Chinese character; joins those back when they sit
    /// close together. Other text (Korean, English) keeps one space between words.
    /// </summary>
    private static string KoreanSpacing(OcrLine line)
    {
        var words = line.Words;
        if (words.Count == 0) return line.Text;
        var text = new System.Text.StringBuilder(words[0].Text);
        for (int i = 1; i < words.Count; i++)
        {
            var a = words[i - 1].BoundingRect;
            var b = words[i].BoundingRect;
            double gap = b.X - (a.X + a.Width);
            double height = Math.Max(1, Math.Max(a.Height, b.Height));
            bool cjk = IsCjk(words[i - 1].Text) && IsCjk(words[i].Text);
            if (!cjk || gap > height * 0.25) text.Append(' ');
            text.Append(words[i].Text);
        }

        return text.ToString();
    }

    /// <summary>Japanese kana or Chinese characters (written without spaces). Korean keeps its spaces.</summary>
    private static bool IsCjk(string s) => s.Length > 0 && IsCjkChar(s[0]) && IsCjkChar(s[^1]);

    private static bool IsCjkChar(char c) => c is (>= '\u3040' and <= '\u30FF') or (>= '\u4E00' and <= '\u9FFF');

    /// <summary>Runs <paramref name="recognize"/> with a "읽는 중" dialog and shows the text, ready to copy.</summary>
    public static async Task ShowAsync(XamlRoot root, string title, Func<Task<string>> recognize)
    {
        var progress = new ContentDialog
        {
            XamlRoot = root,
            Title = "글자 인식",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new ProgressBar { IsIndeterminate = true },
                    new TextBlock { Text = $"{title}에서 글자를 찾는 중이에요…" },
                },
            },
        };
        var showing = progress.ShowAsync();

        string? text = null, error = null;
        try
        {
            text = await recognize();
        }
        catch (Exception ex)
        {
            error = ex is NotSupportedException ? ex.Message : $"글자를 인식하지 못했어요.\n{ex.Message}";
        }
        finally
        {
            progress.Hide();
            try { await showing; } catch { }
        }

        var box = new TextBox
        {
            Text = error ?? (string.IsNullOrWhiteSpace(text) ? "글자를 찾지 못했어요." : text),
            IsReadOnly = error is not null || string.IsNullOrWhiteSpace(text),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinWidth = 520,
            MinHeight = 160,
            MaxHeight = 420,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        bool hasText = error is null && !string.IsNullOrWhiteSpace(text);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = hasText ? $"인식한 글자 ({text!.Length:N0}자)" : "글자 인식",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    box,
                    new TextBlock { Text = hasText ? "틀린 글자는 여기서 고친 뒤 복사할 수 있어요." : string.Empty, Opacity = 0.7, FontSize = 12 },
                },
            },
            PrimaryButtonText = hasText ? "모두 복사" : string.Empty,
            CloseButtonText = "닫기",
            DefaultButton = hasText ? ContentDialogButton.Primary : ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var data = new DataPackage();
            data.SetText(box.Text);
            Clipboard.SetContent(data);
            Clipboard.Flush();
        }
    }
}
