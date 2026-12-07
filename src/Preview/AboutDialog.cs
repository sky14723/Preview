using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Preview;

/// <summary>F1: program information plus the licenses of the open-source components shipped with the app.</summary>
public static class AboutDialog
{
    private const string RepoUrl = "https://github.com/sky14723/Preview";

    private sealed record Component(string Name, string Version, string License, string Url, string File, string? Note = null);

    private static readonly Component[] Components =
    [
        new("Windows App SDK (WinUI 3)", "2.7.0", "MIT", "https://github.com/microsoft/WindowsAppSDK", "Licenses\\WindowsAppSDK.txt"),
        new("Win2D", "1.4.0", "MIT", "https://github.com/microsoft/Win2D", "Licenses\\Win2D.txt"),
        new(".NET Runtime", Environment.Version.ToString(3), "MIT", "https://github.com/dotnet/runtime", "Licenses\\DotNet.txt"),
        new("SharpCompress", "1.0.0", "MIT", "https://github.com/adamhathcock/sharpcompress", "Licenses\\SharpCompress.txt"),
        new("Html Agility Pack", "1.13.1", "MIT", "https://github.com/zzzprojects/html-agility-pack", "Licenses\\HtmlAgilityPack.txt"),
        new("QRCoder", "1.9.0", "MIT", "https://github.com/Shane32/QRCoder", "Licenses\\QRCoder.txt"),
        new("Markdig", "1.6.0", "BSD 2-Clause", "https://github.com/xoofx/markdig", "Licenses\\Markdig.txt"),
        new("PDFium", "160.0.8193", "BSD 3-Clause", "https://pdfium.googlesource.com/pdfium/", "Licenses\\PDFium.txt"),
        new("7-Zip (7za.exe)", "", "GNU LGPL", "https://www.7-zip.org/", "7-Zip-License.txt"),
        new("FFmpeg", Media.Ffmpeg.PinnedVersion, "GNU LGPL 3.0", "https://ffmpeg.org/", "Licenses\\FFmpeg.txt"),
    ];

    private static bool s_open;

    public static async Task ShowAsync(XamlRoot? root)
    {
        if (root is null || s_open) return;
        s_open = true;
        try
        {
            var host = new Grid { Width = 520 };
            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = "프로그램 정보",
                CloseButtonText = "닫기",
                DefaultButton = ContentDialogButton.Close,
                Content = host,
                RequestedTheme = (root.Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default,
            };
            dialog.Resources["ContentDialogMaxWidth"] = 640.0;

            UIElement main = BuildMain(dialog, host);
            host.Children.Add(main);
            await dialog.ShowAsync();
        }
        catch { }
        finally { s_open = false; }
    }

    private static UIElement BuildMain(ContentDialog dialog, Grid host)
    {
        var panel = new StackPanel { Spacing = 14 };

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        string png = Path.Combine(AppContext.BaseDirectory, "Assets", "Preview.png");
        if (File.Exists(png))
            header.Children.Add(new Image { Source = new BitmapImage(new Uri(png)), Width = 56, Height = 56 });
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        titles.Children.Add(new TextBlock { Text = AppInfo.DisplayName, FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        titles.Children.Add(new TextBlock { Text = $"버전 {Update.UpdateService.CurrentText} ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()})", Opacity = 0.75 });
        titles.Children.Add(new TextBlock { Text = $"© {DateTime.Now.Year} sky14723", Opacity = 0.75, FontSize = 12 });
        header.Children.Add(titles);
        panel.Children.Add(header);

        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        links.Children.Add(new HyperlinkButton { Content = "GitHub", NavigateUri = new Uri(RepoUrl), Padding = new Thickness(0, 4, 8, 4) });
        var update = new HyperlinkButton { Content = "업데이트 확인", Padding = new Thickness(8, 4, 8, 4) };
        update.Click += async (_, _) =>
        {
            var root = dialog.XamlRoot;
            dialog.Hide();
            await Task.Delay(100);
            await Update.UpdateDialog.CheckAsync(root, manual: true);
        };
        links.Children.Add(update);
        panel.Children.Add(links);

        panel.Children.Add(new TextBlock { Text = "오픈 소스 라이선스", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        panel.Children.Add(new TextBlock
        {
            Text = "이 프로그램은 아래 공개 소프트웨어를 함께 배포해요. 각 라이선스 전문은 '라이선스 보기'에서 볼 수 있어요.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            FontSize = 12,
        });

        var list = new StackPanel { Spacing = 6 };
        foreach (var c in Components)
        {
            string file = Path.Combine(AppContext.BaseDirectory, c.File);
            var row = new Grid
            {
                Padding = new Thickness(12, 8, 8, 8),
                CornerRadius = new CornerRadius(6),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                ColumnSpacing = 8,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 1 };
            info.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(c.Version) ? c.Name : $"{c.Name}  {c.Version}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            var sub = new HyperlinkButton { Content = $"{c.License} · {c.Url}", NavigateUri = new Uri(c.Url), Padding = new Thickness(0), FontSize = 12 };
            info.Children.Add(sub);
            row.Children.Add(info);

            var view = new Button { Content = "라이선스 보기", VerticalAlignment = VerticalAlignment.Center, IsEnabled = File.Exists(file) };
            Grid.SetColumn(view, 1);
            view.Click += (_, _) => ShowLicense(dialog, host, c, file);
            row.Children.Add(view);
            list.Children.Add(row);
        }
        panel.Children.Add(list);

        panel.Children.Add(new TextBlock
        {
            Text = "FFmpeg는 설치 파일에 들어 있지 않아요. Windows가 직접 못 트는 동영상·음악을 처음 열 때 LGPL 빌드(BtbN/FFmpeg-Builds)를 %LOCALAPPDATA%\\Preview\\ffmpeg에 한 번 내려받아 따로 실행해요. PC에 FFmpeg가 이미 있으면 그것을 써요. 소스: " + Media.Ffmpeg.SourceUrl,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
            FontSize = 12,
        });

        return new ScrollViewer { Content = panel, MaxHeight = 520, Padding = new Thickness(0, 0, 14, 0) };
    }

    private static void ShowLicense(ContentDialog dialog, Grid host, Component c, string file)
    {
        string text;
        try { text = File.ReadAllText(file); }
        catch (Exception ex) { text = ex.Message; }

        var main = host.Children[0];
        main.Visibility = Visibility.Collapsed;

        var page = new Grid { RowSpacing = 8 };
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var back = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 }, Padding = new Thickness(8, 6, 8, 6) };
        ToolTipService.SetToolTip(back, "뒤로");
        top.Children.Add(back);
        top.Children.Add(new TextBlock { Text = $"{c.Name} — {c.License}", VerticalAlignment = VerticalAlignment.Center, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        page.Children.Add(top);

        var body = new ScrollViewer
        {
            Height = 460,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Text = text,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        Grid.SetRow(body, 1);
        page.Children.Add(body);
        host.Children.Add(page);

        back.Click += (_, _) =>
        {
            host.Children.Remove(page);
            main.Visibility = Visibility.Visible;
        };
    }
}
