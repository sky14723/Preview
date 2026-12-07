using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Preview.Imaging;

/// <summary>
/// "QR 코드 만들기": text, a web address or Wi-Fi details to a QR code, shown as you type,
/// copied as a picture or saved as PNG. One window per process; opening it again brings it forward.
/// </summary>
public sealed partial class QrCodeWindow : Window
{
    private static QrCodeWindow? s_open;

    private static readonly string[] s_kinds = ["글자·인터넷 주소", "와이파이 접속 정보"];
    private static readonly (string Label, int Pixels)[] s_sizes = [("작게 (300px)", 300), ("보통 (600px)", 600), ("크게 (1200px)", 1200)];

    private readonly ComboBox _kind = new() { Header = "종류", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
    private readonly TextBox _text = new() { Header = "내용", PlaceholderText = "https://… 또는 아무 글자", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 140 };
    private readonly TextBox _ssid = new() { Header = "와이파이 이름 (SSID)" };
    private readonly TextBox _password = new() { Header = "비밀번호" };
    private readonly ComboBox _security = new() { Header = "보안", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
    private readonly CheckBox _hidden = new() { Content = "숨겨진 네트워크" };
    private readonly ComboBox _size = new() { Header = "저장·복사 크기", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 1 };
    private readonly Image _preview = new() { Width = 280, Height = 280, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform };
    private readonly TextBlock _status = new() { Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 280 };
    private readonly Button _copy = new() { Content = "그림 복사" };
    private readonly Button _save = new() { Content = "PNG로 저장…" };
    private readonly StackPanel _wifiPanel = new() { Spacing = 10 };

    private List<System.Collections.BitArray>? _modules;
    private int _renderToken;

    /// <summary>Opens the window (or brings it forward), optionally starting with <paramref name="text"/>.</summary>
    public static void Open(string? text = null)
    {
        if (s_open is null)
        {
            s_open = new QrCodeWindow();
            s_open.Closed += (_, _) => s_open = null;
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            s_open._kind.SelectedIndex = 0;
            s_open._text.Text = text;
        }

        s_open.Activate();
        s_open._text.Focus(FocusState.Programmatic);
    }

    /// <summary>A web address on the clipboard is a likely thing to turn into a QR code.</summary>
    public static async Task<string?> ClipboardUrlAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text)) return null;
            string text = (await content.GetTextAsync()).Trim();
            return text.Length < 2000 && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? text : null;
        }
        catch
        {
            return null;
        }
    }

    private QrCodeWindow()
    {
        Title = "QR 코드 만들기";
        foreach (var k in s_kinds) _kind.Items.Add(k);
        foreach (var s in new[] { "WPA/WPA2/WPA3", "WEP", "암호 없음" }) _security.Items.Add(s);
        foreach (var (label, _) in s_sizes) _size.Items.Add(label);

        _wifiPanel.Children.Add(_ssid);
        _wifiPanel.Children.Add(_password);
        _wifiPanel.Children.Add(_security);
        _wifiPanel.Children.Add(_hidden);

        var left = new StackPanel { Spacing = 10, Width = 320 };
        left.Children.Add(_kind);
        left.Children.Add(_text);
        left.Children.Add(_wifiPanel);
        left.Children.Add(_size);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(_copy);
        buttons.Children.Add(_save);
        left.Children.Add(buttons);

        var card = new Border
        {
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Child = _preview,
        };
        var right = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        right.Children.Add(card);
        right.Children.Add(_status);

        var root = new Grid { Padding = new Thickness(24), ColumnSpacing = 24 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(right, 1);
        root.Children.Add(left);
        root.Children.Add(right);
        Content = new ScrollViewer { Content = root, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };

        if (Appearance.UseMica(this)) root.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        else root.Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"];
        Appearance.Register(this);
        if (File.Exists(AppInfo.IconPath)) AppWindow.SetIcon(AppInfo.IconPath);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(780, 560));

        _kind.SelectionChanged += (_, _) => Update();
        _text.TextChanged += (_, _) => Update();
        _ssid.TextChanged += (_, _) => Update();
        _password.TextChanged += (_, _) => Update();
        _security.SelectionChanged += (_, _) => Update();
        _hidden.Click += (_, _) => Update();
        _copy.Click += async (_, _) => await CopyAsync();
        _save.Click += async (_, _) => await SaveAsync();
        Update();
    }

    private string Payload()
    {
        if (_kind.SelectedIndex != 1) return _text.Text.Trim();
        if (_ssid.Text.Length == 0) return string.Empty;

        // The format phones understand: WIFI:T:WPA;S:name;P:password;H:true;;
        static string Escape(string s) => s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace(":", "\\:").Replace("\"", "\\\"");
        string type = _security.SelectedIndex switch { 1 => "WEP", 2 => "nopass", _ => "WPA" };
        string text = $"WIFI:T:{type};S:{Escape(_ssid.Text)};";
        if (type != "nopass") text += $"P:{Escape(_password.Text)};";
        if (_hidden.IsChecked == true) text += "H:true;";
        return text + ";";
    }

    private async void Update()
    {
        bool wifi = _kind.SelectedIndex == 1;
        _text.Visibility = wifi ? Visibility.Collapsed : Visibility.Visible;
        _wifiPanel.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;
        _password.IsEnabled = _security.SelectedIndex != 2;

        int token = ++_renderToken;
        string payload = Payload();
        if (payload.Length == 0)
        {
            _modules = null;
            _preview.Source = null;
            _status.Text = wifi ? "와이파이 이름을 넣으세요." : "내용을 넣으면 바로 QR 코드가 만들어져요.";
            _copy.IsEnabled = _save.IsEnabled = false;
            return;
        }

        try
        {
            var modules = await Task.Run(() =>
            {
                using var generator = new QRCodeGenerator();
                using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
                return data.ModuleMatrix.Select(row => new System.Collections.BitArray(row)).ToList();
            });
            if (token != _renderToken) return;
            _modules = modules;
            var source = new SoftwareBitmapSource();
            using (var bitmap = Render(modules, 560)) await source.SetBitmapAsync(bitmap);
            if (token != _renderToken) return;
            _preview.Source = source;
            _status.Text = $"{payload.Length}자 · {modules.Count - 8}x{modules.Count - 8} 칸. 휴대폰 카메라로 비춰 보세요.";
            _copy.IsEnabled = _save.IsEnabled = true;
        }
        catch (Exception)
        {
            if (token != _renderToken) return;
            _modules = null;
            _preview.Source = null;
            _status.Text = "내용이 너무 길어서 QR 코드로 만들 수 없어요. (한글은 약 700자까지)";
            _copy.IsEnabled = _save.IsEnabled = false;
        }
    }

    /// <summary>Black modules on white, each module a whole number of pixels (sharp edges).</summary>
    private static SoftwareBitmap Render(List<System.Collections.BitArray> modules, int targetPixels)
    {
        int count = modules.Count;
        int scale = Math.Max(1, targetPixels / count);
        int size = count * scale;
        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            var row = modules[y / scale];
            for (int x = 0; x < size; x++)
            {
                byte v = row[x / scale] ? (byte)0 : (byte)255;
                int i = ((y * size) + x) * 4;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = v;
                pixels[i + 3] = 255;
            }
        }

        return SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, size, size, BitmapAlphaMode.Premultiplied);
    }

    private async Task<InMemoryRandomAccessStream?> PngAsync()
    {
        if (_modules is null) return null;
        using var bitmap = Render(_modules, s_sizes[Math.Max(0, _size.SelectedIndex)].Pixels);
        var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        stream.Seek(0);
        return stream;
    }

    private async Task CopyAsync()
    {
        try
        {
            var png = await PngAsync();
            if (png is null) return;
            var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            data.SetBitmap(RandomAccessStreamReference.CreateFromStream(png));
            Clipboard.SetContent(data);
            Clipboard.Flush();
            _status.Text = "QR 코드 그림을 복사했어요. 카톡, 한글, 그림판 등에 붙여넣을 수 있어요.";
        }
        catch (Exception ex)
        {
            _status.Text = $"복사하지 못했어요. {ex.Message}";
        }
    }

    private async Task SaveAsync()
    {
        try
        {
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = "QR 코드",
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            };
            picker.FileTypeChoices.Add("PNG 이미지", [".png"]);
            var result = await picker.PickSaveFileAsync();
            if (result is null) return;
            string target = Path.GetExtension(result.Path).Equals(".png", StringComparison.OrdinalIgnoreCase) ? result.Path : result.Path + ".png";

            using var png = await PngAsync();
            if (png is null) return;
            var bytes = new byte[png.Size];
            using (var reader = new DataReader(png.GetInputStreamAt(0)))
            {
                await reader.LoadAsync((uint)png.Size);
                reader.ReadBytes(bytes);
            }

            await File.WriteAllBytesAsync(target, bytes);
            _status.Text = $"{Path.GetFileName(target)}(으)로 저장했어요.";
        }
        catch (Exception ex)
        {
            _status.Text = $"저장하지 못했어요. {ex.Message}";
        }
    }
}
