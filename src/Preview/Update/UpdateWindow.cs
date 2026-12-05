using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Preview.Update;

/// <summary>
/// A small window of its own for updates: current version, "업데이트 확인", what changed, download
/// progress and "지금 업데이트". Opened from 보기 → 업데이트 확인 or "Preview.exe --update".
/// </summary>
public sealed partial class UpdateWindow : Window
{
    public const string Argument = "--update";
    private const string ReleasesUrl = "https://github.com/sky14723/Preview/releases";

    private static UpdateWindow? s_open;

    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 15 };
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12 };
    private readonly TextBlock _notes = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Opacity = 0.85 };
    private readonly ScrollViewer _notesBox;
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed };
    private readonly ProgressRing _ring = new() { Width = 20, Height = 20, IsActive = false };
    private readonly Button _check = new() { Content = "업데이트 확인" };
    private readonly Button _install = new() { Content = "지금 업데이트", Style = (Style)Application.Current.Resources["AccentButtonStyle"], Visibility = Visibility.Collapsed };
    private readonly Button _close = new() { Content = "닫기" };
    private readonly CheckBox _auto = new() { Content = "실행할 때 자동으로 확인" };

    private UpdateInfo? _found;
    private CancellationTokenSource? _download;

    /// <summary>Shows the update window, or brings the open one to the front.</summary>
    public static UpdateWindow Open()
    {
        if (s_open is { } existing)
        {
            existing.Activate();
            return existing;
        }

        var window = new UpdateWindow();
        App.Track(window);
        window.Activate();
        return window;
    }

    private UpdateWindow()
    {
        s_open = this;
        Title = $"{AppInfo.DisplayName} 업데이트";
        if (File.Exists(AppInfo.IconPath)) AppWindow.SetIcon(AppInfo.IconPath);
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(Scale(540), Scale(500)));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
        }

        _notesBox = new ScrollViewer { Content = _notes, Visibility = Visibility.Collapsed, Padding = new Thickness(0, 0, 12, 0) };

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "Assets", "Preview.png")))
        {
            header.Children.Add(new Image { Width = 48, Height = 48, Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Preview.png"))) });
        }

        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = AppInfo.DisplayName, FontSize = 22, FontWeight = FontWeights.SemiBold });
        titles.Children.Add(new TextBlock { Text = $"현재 버전 {UpdateService.CurrentText}", Opacity = 0.7 });
        header.Children.Add(titles);

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        statusRow.Children.Add(_ring);
        statusRow.Children.Add(_status);

        var link = new HyperlinkButton { Content = "모든 릴리스 보기", Padding = new Thickness(0), NavigateUri = new Uri(ReleasesUrl) };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(_check);
        buttons.Children.Add(_install);
        buttons.Children.Add(_close);

        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(_auto);
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(buttons);

        var root = new Grid { Padding = new Thickness(24), RowSpacing = 14 };
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto })
        {
            root.RowDefinitions.Add(new RowDefinition { Height = height });
        }

        void Add(UIElement element, int row)
        {
            Grid.SetRow((FrameworkElement)element, row);
            root.Children.Add(element);
        }

        Add(header, 0);
        Add(statusRow, 1);
        Add(_detail, 2);
        Add(_notesBox, 3);
        Add(_progress, 4);
        Add(link, 5);
        Add(footer, 6);
        Content = root;

        _auto.IsChecked = UpdateService.AutoCheck;
        _auto.Click += (_, _) => UpdateService.AutoCheck = _auto.IsChecked == true;
        _check.Click += (_, _) => _ = CheckAsync();
        _install.Click += (_, _) => _ = InstallAsync();
        _close.Click += (_, _) => Close();
        Closed += (_, _) =>
        {
            _download?.Cancel();
            if (ReferenceEquals(s_open, this)) s_open = null;
        };

        _ = CheckAsync();
    }

    private int Scale(int px)
    {
        double scale = Content?.XamlRoot?.RasterizationScale ?? GetDpiScale();
        return (int)(px * scale);
    }

    private double GetDpiScale()
    {
        try
        {
            uint dpi = Native.GetDpiForWindow(Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id));
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    private void SetBusy(bool busy)
    {
        _ring.IsActive = busy;
        _ring.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _check.IsEnabled = !busy;
    }

    private async Task CheckAsync()
    {
        SetBusy(true);
        _install.Visibility = Visibility.Collapsed;
        _notesBox.Visibility = Visibility.Collapsed;
        _status.Text = "새 버전을 확인하는 중…";
        _detail.Text = string.Empty;

        var result = await UpdateService.CheckDetailedAsync();
        SetBusy(false);
        _found = result.Update;
        _detail.Text = $"마지막 확인: {DateTime.Now:yyyy-MM-dd HH:mm}";

        if (result.Error is { } error)
        {
            _status.Text = "업데이트 정보를 가져오지 못했어요.";
            _detail.Text = $"인터넷 연결을 확인하고 다시 시도해 주세요. ({error})";
            return;
        }

        if (_found is null)
        {
            _status.Text = $"최신 버전을 쓰고 있어요. ({UpdateService.CurrentText})";
            if (result.Latest is { } latest && latest < UpdateService.Current) _detail.Text += $" · 공개된 최신 버전은 {latest.ToString(3)}이에요.";
            return;
        }

        _status.Text = $"새 버전 {_found.Version.ToString(3)}이 있어요.";
        if (_found.Size > 0) _detail.Text = $"내려받을 크기 {_found.Size / 1024.0 / 1024.0:N1} MB · 업데이트하면 열려 있는 {AppInfo.DisplayName} 창이 모두 닫혔다가 다시 열려요.";
        if (!string.IsNullOrWhiteSpace(_found.Notes))
        {
            _notes.Text = _found.Notes.Trim();
            _notesBox.Visibility = Visibility.Visible;
        }

        if (UpdateService.CanUpdate)
        {
            _install.Visibility = Visibility.Visible;
        }
        else
        {
            _detail.Text = "이 복사본에는 업데이트 프로그램이 없어요. 설치 프로그램으로 다시 설치해 주세요.";
        }
    }

    private async Task InstallAsync()
    {
        if (_found is not { } info) return;
        _download?.Cancel();
        var cts = _download = new CancellationTokenSource();
        _install.IsEnabled = false;
        _check.IsEnabled = false;
        _close.Content = "취소";
        _progress.Visibility = Visibility.Visible;
        _progress.IsIndeterminate = true;
        _status.Text = $"{info.Version.ToString(3)} 내려받는 중…";

        RoutedEventHandler cancel = (_, _) => cts.Cancel();
        _close.Click += cancel;
        try
        {
            var progress = new Progress<double>(v =>
            {
                _progress.IsIndeterminate = false;
                _progress.Value = v;
                _detail.Text = $"{v:P0}";
            });
            string zip = await UpdateService.DownloadAsync(info, progress, cts.Token);
            _status.Text = "설치하는 중… 잠시 뒤 새 버전으로 다시 열려요.";
            await Task.Delay(300);
            UpdateService.LaunchUpdaterAndExit(zip);
        }
        catch (OperationCanceledException)
        {
            _status.Text = "업데이트를 취소했어요.";
            _detail.Text = string.Empty;
        }
        catch (Exception ex)
        {
            _status.Text = "업데이트하지 못했어요.";
            _detail.Text = ex.Message;
        }
        finally
        {
            _close.Click -= cancel;
            _close.Content = "닫기";
            _install.IsEnabled = true;
            _check.IsEnabled = true;
            _progress.Visibility = Visibility.Collapsed;
        }
    }
}
