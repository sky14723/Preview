using System.Collections.ObjectModel;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using Preview.Browser;
using Preview.Models;
using Preview.Shell;
using Preview.Viewer;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace Preview;

public sealed partial class MainWindow : Window
{
    private bool _closeConfirmed;

    private static readonly string AppName = AppInfo.DisplayName;

    private readonly FolderNavigator _nav = new();
    private readonly ImageCache _cache = new();
    private ObservableCollection<ThumbItem> _thumbs = [];
    private LoadedImage? _current;
    private int _loadToken;
    private bool _syncingSelection;

    private readonly bool _viewerWindow;

    /// <param name="viewerWindow">
    /// True for a window opened from the file list: it only shows that file, and Esc / the back button close it.
    /// </param>
    public MainWindow(bool viewerWindow = false)
    {
        InitializeComponent();
        _viewerWindow = viewerWindow;
        LoadSpreadSettings();
        SyncCompareMenu();

        // Modern window: content under the title bar, Mica behind it (Windows 11), the user's light/dark choice.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppTitleBar.Loaded += (_, _) => UpdateTitleBarInsets();
        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarInsets();
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidSizeChange || args.DidPresenterChange) UpdateTitleBarInsets();
        };
        try
        {
            string png = Path.Combine(AppContext.BaseDirectory, "Assets", "Preview.png");
            if (File.Exists(png)) TitleIcon.Source = new BitmapImage(new Uri(png));
        }
        catch
        {
        }

        if (Appearance.UseMica(this)) Root.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Appearance.Register(this);
        _chromeTimer = DispatcherQueue.CreateTimer();
        _chromeTimer.Interval = TimeSpan.FromSeconds(2.5);
        _chromeTimer.IsRepeating = false;
        _chromeTimer.Tick += (_, _) => HideViewerChrome();

        SetWindowTitle(AppName);
        if (File.Exists(AppInfo.IconPath)) AppWindow.SetIcon(AppInfo.IconPath);
        AppWindow.Resize(viewerWindow ? new Windows.Graphics.SizeInt32(1200, 820) : new Windows.Graphics.SizeInt32(1280, 860));

        if (viewerWindow)
        {
            BackGlyph.Glyph = "\uE711";
            BackButton.Label = "닫기";
            ToolTipService.SetToolTip(BackButton, "닫기 (Esc)");
            PdfViewer.UseCloseButton();
            TextViewer.UseCloseButton();
            DocViewer.UseCloseButton();
            SlideViewer.UseCloseButton();
            MediaViewer.UseCloseButton();
            ArchiveViewer.UseCloseButton();
        }

        var altEnter = new KeyboardAccelerator { Key = VirtualKey.Enter, Modifiers = VirtualKeyModifiers.Menu };
        altEnter.Invoked += (_, args) =>
        {
            if (IsFullScreen || CanGoFullScreen) ToggleFullScreen();
            args.Handled = true;
        };
        Root.KeyboardAccelerators.Add(altEnter);
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

        ThumbList.ItemsSource = _thumbs;
        Viewer.ZoomChanged += (_, _) => UpdateStatus();
        Viewer.DeviceLost += (_, _) =>
        {
            // Pictures decoded for the lost graphics device can't be drawn any more: decode again.
            _cache.Clear();
            if (_nav.Current is not null) _ = ShowCurrentAsync();
        };
        Browser.FileOpenRequested += (_, path) => OpenInNewWindow(path);
        Browser.EditRequested += (_, path) =>
        {
            if (!App.LaunchViewerProcess(path, edit: true)) _ = OpenForEditAsync(path);
        };
        Browser.OwnerWindow = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        TextViewer.OwnerWindow = Browser.OwnerWindow;
        // Unsaved text edits: ask before the window closes.
        AppWindow.Closing += async (_, args) =>
        {
            if (_closeConfirmed || TextViewer.Visibility != Visibility.Visible || !TextViewer.HasUnsavedChanges) return;
            args.Cancel = true;
            if (await TextViewer.ConfirmLeaveAsync())
            {
                _closeConfirmed = true;
                Close();
            }
        };
        Activated += OnActivated;
        PdfViewer.BackRequested += (_, _) => BackToBrowserFrom(PdfViewer.FilePath);
        TextViewer.BackRequested += (_, _) => BackToBrowserFrom(TextViewer.FilePath);
        DocViewer.BackRequested += (_, _) => BackToBrowserFrom(DocViewer.FilePath);
        SlideViewer.BackRequested += (_, _) => BackToBrowserFrom(SlideViewer.FilePath);
        MediaViewer.BackRequested += (_, _) => BackToBrowserFrom(MediaViewer.FilePath);
        MediaViewer.PickerWindow = AppWindow.Id;
        ArchiveViewer.BackRequested += (_, _) =>
        {
            string? archive = ArchiveViewer.FilePath;
            ArchiveViewer.Close();
            BackToBrowserFrom(archive);
        };
        // Like the file list, files opened from an archive get their own window.
        ArchiveViewer.ImagesRequested += (_, request) => OpenInNewWindow(request.Files[request.Index]);
        ArchiveViewer.FileRequested += (_, temp) => OpenInNewWindow(temp);
        SlideViewer.CodeViewRequested += (_, p) =>
        {
            ShowPanel(TextViewer);
            _ = TextViewer.OpenAsync(p);
        };
        SlideViewer.WindowsPreviewRequested += async (_, path) =>
        {
            ShowPanel(DocViewer);
            await DocViewer.OpenAsync(path);
        };
        Editor.OwnerWindow = AppWindow.Id;
        Editor.CloseRequested += (_, saved) => _ = LeaveEditorAsync(saved);
        DocViewer.AttachWindow(Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id));
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange) DocViewer.RefreshPlacement();
        };
        Closed += (_, _) =>
        {
            _justOpened = null;
            _cache.Clear();
            DocViewer.Close();
            SlideViewer.Close();
            MediaViewer.Close();
            ArchiveViewer.Close();
            PdfViewer.Close();
        };
    }

    private bool IsAnyPanelVisible => ((UIElement[])[Browser, ViewerPanel, PdfViewer, TextViewer, DocViewer, SlideViewer, MediaViewer, ArchiveViewer, Editor]).Any(p => p.Visibility == Visibility.Visible);

    private bool IsViewerVisible => ViewerPanel.Visibility == Visibility.Visible;

    private void SetWindowTitle(string title)
    {
        Title = title;
        TitleText.Text = title;
    }

    /// <summary>Keeps the title clear of the system caption buttons (minimize, maximize, close).</summary>
    private void UpdateTitleBarInsets()
    {
        try
        {
            double scale = AppTitleBar.XamlRoot?.RasterizationScale ?? 1;
            if (scale <= 0) scale = 1;
            var bar = AppWindow.TitleBar;
            TitleLeftInset.Width = new GridLength(Math.Max(0, bar.LeftInset / scale));
            TitleRightInset.Width = new GridLength(Math.Max(140, bar.RightInset / scale + 8));
        }
        catch
        {
        }
    }

    // ---- Photo viewer chrome: shows on mouse move, fades out after a moment ----------

    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _chromeTimer;
    private bool _pointerOnChrome;

    private void ViewerPanel_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        ShowViewerChrome();
        _chromeTimer.Stop();
        _chromeTimer.Start();
    }

    private void Chrome_PointerEntered(object sender, PointerRoutedEventArgs e) => _pointerOnChrome = true;

    private void Chrome_PointerExited(object sender, PointerRoutedEventArgs e) => _pointerOnChrome = false;

    private void ShowViewerChrome()
    {
        foreach (var e in (UIElement[])[Toolbar, ThumbList, StatusBar])
        {
            e.Opacity = 1;
            e.IsHitTestVisible = true;
        }
    }

    private void HideViewerChrome()
    {
        // Keep it while the mouse is on it, a menu is open, or no picture is showing.
        if (_pointerOnChrome || Toolbar.IsOpen || _current is null || !IsViewerVisible)
        {
            _chromeTimer.Start();
            return;
        }

        foreach (var e in (UIElement[])[Toolbar, ThumbList, StatusBar])
        {
            e.Opacity = 0;
            e.IsHitTestVisible = false;
        }
    }

    /// <summary>Shows the explorer-style browser, optionally at a folder with a file selected.</summary>
    public void ShowBrowser(string? folder = null, string? select = null)
    {
        if (IsFullScreen) ToggleFullScreen();
        ArchiveViewer.Close();
        ShowPanel(Browser);
        SetWindowTitle(AppName);

        if (folder is not null) Browser.Navigate(folder, select);
        else if (Browser.CurrentFolder is null) Browser.Navigate(FileBrowserView.DefaultFolder);
        Browser.FocusList();

    }

    private void ShowViewer() => ShowPanel(ViewerPanel);

    /// <summary>Shows one of the four screens and releases whatever the others were holding.</summary>
    private void ShowPanel(UIElement panel)
    {
        if (IsFullScreen && (ReferenceEquals(panel, Browser) || ReferenceEquals(panel, Editor) || ReferenceEquals(panel, ArchiveViewer)))
        {
            panel.Visibility = Visibility.Visible; // so CanGoFullScreen reads the new screen
            ToggleFullScreen();
        }

        foreach (UIElement p in (UIElement[])[Browser, ViewerPanel, PdfViewer, TextViewer, DocViewer, SlideViewer, MediaViewer, ArchiveViewer, Editor])
        {
            p.Visibility = ReferenceEquals(p, panel) ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!ReferenceEquals(panel, PdfViewer)) PdfViewer.Close();
        if (!ReferenceEquals(panel, TextViewer)) TextViewer.Close();
        if (!ReferenceEquals(panel, DocViewer)) DocViewer.Close();
        if (!ReferenceEquals(panel, SlideViewer)) SlideViewer.Close();
        if (!ReferenceEquals(panel, MediaViewer)) MediaViewer.Close();
        if (!ReferenceEquals(panel, Editor)) Editor.Reset();
        if (!ReferenceEquals(panel, ViewerPanel))
        {
            _loadToken++;
            _current = null;
            Viewer.ShowMessage(string.Empty);
            _cache.Clear();
        }

        SetWindowIcon(ReferenceEquals(panel, Browser) ? "Preview" : ReferenceEquals(panel, ArchiveViewer) ? "Archive" : "Viewer");
        FocusVisiblePanel();
    }

    private string? _iconName;

    /// <summary>Each kind of screen has its own dinosaur in the title bar and taskbar.</summary>
    private void SetWindowIcon(string name)
    {
        if (_iconName == name) return;
        string path = AppInfo.Icon(name);
        if (!File.Exists(path)) return;
        AppWindow.SetIcon(path);
        _iconName = name;
    }

    /// <summary>Puts keyboard focus inside the screen that is showing, once layout has run.</summary>
    private void FocusVisiblePanel() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        if (Editor.Visibility == Visibility.Visible) Editor.FocusContent();
        else if (PdfViewer.Visibility == Visibility.Visible) PdfViewer.FocusContent();
        else if (TextViewer.Visibility == Visibility.Visible) TextViewer.FocusContent();
        else if (DocViewer.Visibility == Visibility.Visible) DocViewer.FocusContent();
        else if (SlideViewer.Visibility == Visibility.Visible) SlideViewer.FocusContent();
        else if (MediaViewer.Visibility == Visibility.Visible) MediaViewer.FocusContent();
        else if (ArchiveViewer.Visibility == Visibility.Visible) ArchiveViewer.FocusContent();
        else if (IsViewerVisible) Viewer.FocusContent();
    });

    private void BackToBrowserFrom(string? file)
    {
        // Files opened from inside an archive go back to the archive's list.
        if (ArchiveViewer.IsOpen && file is not null && (Archives.ArchivePath.IsVirtual(file) || Archives.ArchiveStore.IsTempFile(file)))
        {
            ShowPanel(ArchiveViewer);
            SetWindowTitle($"{Path.GetFileName(ArchiveViewer.FilePath)} - {AppName}");
            ArchiveViewer.Reveal(file);
            return;
        }

        if (_viewerWindow)
        {
            Close();
            return;
        }

        ShowBrowser(file is null ? null : Path.GetDirectoryName(file), file);
    }

    /// <summary>Files opened from the list get their own window, so the list stays where it was.</summary>
    private MainWindow? _justOpened;
    private DateTime _justOpenedAt;

    /// <summary>
    /// Opens a file in its own viewer window, run as a separate process of this same exe, so a
    /// viewer that crashes (a bad video, a broken document) can't take the list down with it.
    /// </summary>
    private void OpenInNewWindow(string path)
    {
        if (App.LaunchViewerProcess(path)) return;
        OpenInNewWindow(w => w.OpenPathAsync(path)); // couldn't start a process: same-process window
    }

    private async void OpenInNewWindow(Func<MainWindow, Task> open)
    {
        var window = new MainWindow(viewerWindow: true);
        App.Track(window);
        _justOpened = window;
        _justOpenedAt = DateTime.UtcNow;
        window.Activate();
        _ = open(window);

        // The rest of the double-click (mouse up, list focus) lands on the list window after this
        // returns and pulls it back in front. Bring the new window forward once that has settled;
        // OnActivated below also hands focus back if the list grabs it a little later.
        await Task.Delay(150);
        window.BringToFront();
    }

    private void OnActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != Microsoft.UI.Xaml.WindowActivationState.Deactivated
            && Root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is null)
        {
            FocusVisiblePanel();
        }

        if (args.WindowActivationState == Microsoft.UI.Xaml.WindowActivationState.Deactivated || _justOpened is not { } recent) return;
        if (DateTime.UtcNow - _justOpenedAt < TimeSpan.FromMilliseconds(800))
        {
            recent.BringToFront();
        }
        else
        {
            _justOpened = null;
        }
    }

    /// <summary>Looks for a new version in the background once the window is up, and offers it.</summary>
    internal void CheckForUpdateLater()
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            for (int i = 0; i < 50 && Root.XamlRoot is null; i++) await Task.Delay(50);
            if (Root.XamlRoot is null) return;
            await Task.Delay(1500); // let the first file or folder show before the network call
            await Update.UpdateDialog.CheckAsync(Root.XamlRoot, manual: false);
        });
    }

    /// <summary>Tells the user the last run ended unexpectedly, with what we know about why.</summary>
    internal void ShowPreviousCrash(CrashMonitor.PreviousCrash crash)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            // Wait for the window's content to be ready to host a dialog.
            for (int i = 0; i < 50 && Root.XamlRoot is null; i++) await Task.Delay(50);
            if (Root.XamlRoot is null) return;

            string details = crash.LogExcerpt ?? crash.Reason ?? "남은 기록이 없어요. Windows가 앱을 강제로 끝냈거나 시스템 수준 오류였을 수 있어요.";
            var text = new TextBlock
            {
                Text = $"{crash.StartedAt:M월 d일 HH:mm}에 시작한 {AppName}이(가) 오류로 갑자기 닫혔어요.\n문제가 계속되면 아래 내용을 알려주세요.",
                TextWrapping = TextWrapping.Wrap,
            };
            var box = new TextBox
            {
                Text = details,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas, Malgun Gothic"),
                FontSize = 12,
                MaxHeight = 240,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
            var copy = new HyperlinkButton { Content = "내용 복사", Padding = new Thickness(0) };
            copy.Click += (_, _) =>
            {
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(details);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                copy.Content = "복사했어요";
            };
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "지난번에 앱이 비정상 종료됐어요",
                Content = new StackPanel { Spacing = 12, Children = { text, box, copy } },
                PrimaryButtonText = "오류 보고 보내기",
                SecondaryButtonText = "오류 기록 보기",
                CloseButtonText = "확인",
                DefaultButton = ContentDialogButton.Close,
            };
            var result = await dialog.ShowAsync();
            nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            if (result == ContentDialogResult.Primary)
            {
                ErrorReport.Offer($"지난번 비정상 종료 ({crash.StartedAt:yyyy-MM-dd HH:mm})\n{details}", hwnd);
            }
            else if (result == ContentDialogResult.Secondary)
            {
                ErrorDialog.OpenTextFile(CrashLog.FilePath, hwnd);
            }
        });
    }

    public void BringToFront()
    {
        nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        AppWindow.MoveInZOrderAtTop();
        Native.SetForegroundWindow(hwnd);
        Activate();
    }

    /// <summary>A file opens in the viewer; a folder opens in the browser.</summary>
    public async Task OpenPathAsync(string path)
    {
        path = path.Trim().Trim('"');
        if (Archives.ArchivePath.TryParse(path, out var archiveFile, out var entryKey))
        {
            await OpenArchiveImageAsync(archiveFile, entryKey);
            return;
        }

        if (Directory.Exists(path))
        {
            ShowBrowser(path);
            return;
        }

        if (!File.Exists(path))
        {
            if (!IsViewerVisible) ShowBrowser();
            return;
        }

        // Opening something unrelated to the open archive lets go of it.
        if (!Archives.ArchiveStore.IsTempFile(path)) ArchiveViewer.Close();
        if (!Archives.ArchiveStore.IsTempFile(path)) RecentFiles.Add(path);

        switch (FileKinds.Get(path))
        {
            case FileKind.Pdf:
                ShowPanel(PdfViewer);
                SetWindowTitle($"{Path.GetFileName(path)} - {AppName}");
                await PdfViewer.OpenAsync(path);
                return;
            case FileKind.Text when Documents.Paged.HtmlReader.CanOpen(path):
                ShowPanel(SlideViewer);
                SetWindowTitle($"{Path.GetFileName(path)} - {AppName}");
                if (await SlideViewer.OpenAsync(path)) return;
                ShowPanel(TextViewer);
                await TextViewer.OpenAsync(path);
                return;
            case FileKind.Text:
                ShowPanel(TextViewer);
                SetWindowTitle($"{Path.GetFileName(path)} - {AppName}");
                await TextViewer.OpenAsync(path);
                return;
            case FileKind.Archive:
                ShowPanel(ArchiveViewer);
                SetWindowTitle($"{Path.GetFileName(path)} - {AppName}");
                await ArchiveViewer.OpenAsync(path);
                return;
            case FileKind.Media when Music.MusicPlayerWindow.IsAudio(path):
                if (!Music.MusicPipe.TrySend(path)) Music.MusicPlayerWindow.Open(path);
                if (_viewerWindow && !IsAnyPanelVisible) Close();
                return;
            case FileKind.Media:
                ShowPanel(MediaViewer);
                SetWindowTitle($"{Path.GetFileName(path)} - {AppName}");
                MediaViewer.Open(path);
                return;
            case FileKind.Document when Documents.Slides.SlideView.CanOpen(path):
                ShowPanel(SlideViewer);
                SetWindowTitle($"{Path.GetFileName(path)} - {AppName}");
                if (await SlideViewer.OpenAsync(path)) return;
                ShowPanel(DocViewer);
                await DocViewer.OpenAsync(path);
                return;
            case FileKind.Document:
                ShowPanel(DocViewer);
                SetWindowTitle($"{Path.GetFileName(path)} - {AppName}");
                await DocViewer.OpenAsync(path);
                return;
        }

        try
        {
            _nav.OpenFile(path);
        }
        catch (Exception ex)
        {
            ShowViewer();
            Viewer.ShowMessage($"열 수 없어요.\n{ex.Message}");
            return;
        }

        ShowViewer();

        _thumbs = new ObservableCollection<ThumbItem>(_nav.Files.Select(f => new ThumbItem(f)));
        ThumbList.ItemsSource = _thumbs;

        if (_nav.Current is null)
        {
            _current = null;
            _cache.Clear();
            SetWindowTitle(AppName);
            Viewer.ShowMessage("이 폴더에는 볼 수 있는 이미지가 없어요.");
            UpdateStatus();
            return;
        }

        await ShowCurrentAsync();
    }

    /// <summary>A picture inside an archive, paging through the other pictures in the same archive folder.</summary>
    private async Task OpenArchiveImageAsync(string archive, string key)
    {
        string folder = key.Contains('/') ? key[..key.LastIndexOf('/')] : string.Empty;
        List<string> files;
        try
        {
            files = await Task.Run(() => Archives.ArchiveStore.List(archive)
                .Where(i => !i.IsDirectory && FileKinds.Get(i.Name) == FileKind.Image
                    && string.Equals(i.Key.Contains('/') ? i.Key[..i.Key.LastIndexOf('/')] : string.Empty, folder, StringComparison.OrdinalIgnoreCase))
                .OrderBy(i => i.Name, NaturalFileNameComparer.Instance)
                .Select(i => Archives.ArchivePath.Make(archive, i.Key))
                .ToList());
        }
        catch (Exception ex)
        {
            ShowViewer();
            Viewer.ShowMessage($"압축 파일을 열 수 없어요.\n{ex.Message}");
            return;
        }

        int index = files.FindIndex(f => f.EndsWith(Archives.ArchivePath.Separator + key, StringComparison.OrdinalIgnoreCase));
        await ShowImageListAsync(files, Math.Max(0, index));
    }

    /// <summary>Shows a given list of images (pictures inside an archive) in the viewer.</summary>
    private async Task ShowImageListAsync(IReadOnlyList<string> files, int index)
    {
        _nav.OpenList(files, index);
        ShowViewer();
        _thumbs = new ObservableCollection<ThumbItem>(_nav.Files.Select(f => new ThumbItem(f)));
        ThumbList.ItemsSource = _thumbs;
        await ShowCurrentAsync();
    }

    private async Task ShowCurrentAsync()
    {
        string? path = _nav.Current;
        if (path is null) return;

        int token = ++_loadToken;
        SetWindowTitle($"{Path.GetFileName(path)} - {AppName}");
        SyncThumbSelection();

        LoadedImage? image = null;
        string? error = null;
        Microsoft.Graphics.Canvas.CanvasBitmap? quick = null;
        try
        {
            var full = _cache.Get(path);
            if (!full.IsCompleted && !IsAnimated(path))
            {
                // A big photo can take a moment: show a quick, smaller decode first.
                var preview = Task.Run(() => ImageLoader.LoadScaledAsync(path, Microsoft.Graphics.Canvas.CanvasDevice.GetSharedDevice(), 1600));
                if (await Task.WhenAny(full, preview) == preview && preview.IsCompletedSuccessfully && !full.IsCompleted && token == _loadToken)
                {
                    quick = preview.Result;
                    Viewer.SetImage(quick);
                }
                else
                {
                    _ = preview.ContinueWith(static t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); }, TaskScheduler.Default);
                }
            }

            image = await full;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        // Compare view: the fixed picture on the left. Two-page view: the next picture beside this one.
        LoadedImage? compareLeft = image is not null && token == _loadToken ? await CompareLeftAsync() : null;
        LoadedImage? partner = image is not null && compareLeft is null && token == _loadToken ? await SpreadPartnerAsync(image) : null;

        // A newer navigation started while this one was decoding.
        if (token != _loadToken)
        {
            quick?.Dispose();
            return;
        }

        _current = image;
        _shownPages = partner is null ? 1 : 2;
        if (image is not null && compareLeft is not null)
        {
            Viewer.SetCompare(compareLeft.Bitmap, image.Bitmap, Path.GetFileName(_compareWith!), Path.GetFileName(path));
        }
        else if (image is not null && partner is not null)
        {
            Viewer.SetPages(image.Bitmap, partner.Bitmap, _spreadRightToLeft);
        }
        else if (image is not null)
        {
            Viewer.SetImage(image.Bitmap);
            Viewer.SetFrames(image.Frames);
        }
        else
        {
            Viewer.ShowMessage(DescribeError(path, error));
        }

        quick?.Dispose();
        UpdateStatus();
        UpdateInfoPanel();

        // Pre-decode neighbours (two ahead in the direction you're going), release everything else.
        var keep = new List<string>(6) { path };
        if (_compareWith is not null) keep.Add(_compareWith);
        foreach (int offset in _spread
            ? (_direction >= 0 ? (ReadOnlySpan<int>)[1, 2, 3, -1, -2] : (ReadOnlySpan<int>)[1, -1, -2, -3])
            : _direction >= 0 ? (ReadOnlySpan<int>)[1, 2, -1] : (ReadOnlySpan<int>)[-1, -2, 1])
        {
            if (_nav.Peek(offset) is { } neighbour)
            {
                keep.Add(neighbour);
                _ = _cache.Get(neighbour);
            }
        }

        _cache.Retain(keep);
    }

    private static string DescribeError(string path, string? error)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".heic" or ".heif" => "HEIC 사진을 보려면 Microsoft Store에서 'HEIF 이미지 확장'을 설치해 주세요.",
            ".avif" => "AVIF 이미지를 보려면 Microsoft Store에서 'AV1 비디오 확장'을 설치해 주세요.",
            _ => $"이 파일을 열 수 없어요.\n{Path.GetFileName(path)}\n{error}",
        };
    }

    private int _direction = 1;

    private static bool IsAnimated(string path) => Path.GetExtension(path).ToLowerInvariant() is ".gif" or ".webp";

    private void Go(int offset)
    {
        _direction = Math.Sign(offset);
        if (_slideshow is not null && _nav.Files.Count > 0)
        {
            // The slide show goes round and round.
            GoTo(((_nav.Index + offset) % _nav.Files.Count + _nav.Files.Count) % _nav.Files.Count);
            return;
        }

        if (_spread)
        {
            GoTo(offset > 0 ? Math.Min(_nav.Index + _shownPages, _nav.Files.Count - 1) : PreviousSpreadIndex());
            return;
        }

        GoTo(_nav.Index + offset);
    }

    private void GoTo(int index)
    {
        if (index == _nav.Index || !_nav.MoveTo(index)) return;
        _ = ShowCurrentAsync();
    }

    private void SyncThumbSelection()
    {
        int index = _nav.Index;
        _syncingSelection = true;
        ThumbList.SelectedIndex = index;
        _syncingSelection = false;
        if (index >= 0 && index < _thumbs.Count && ThumbList.Visibility == Visibility.Visible)
        {
            ThumbList.ScrollIntoView(_thumbs[index]);
        }
    }

    private void InfoToggle_Click(object sender, RoutedEventArgs e)
    {
        InfoPanel.Visibility = InfoToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        UpdateInfoPanel();
    }

    /// <summary>Fills the photo-info side panel for the current image.</summary>
    private void UpdateInfoPanel()
    {
        if (InfoPanel.Visibility != Visibility.Visible) return;
        InfoList.Children.Clear();
        MapLink.Visibility = Visibility.Collapsed;

        void Row(string label, string value)
        {
            var panel = new StackPanel { Spacing = 2 };
            panel.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            panel.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            InfoList.Children.Add(panel);
        }

        if (_nav.Current is not { } path || _current is not { } image)
        {
            Row("", "표시할 정보가 없어요.");
            return;
        }

        Row("파일", Path.GetFileName(path));
        Row("크기", $"{image.PixelWidth} × {image.PixelHeight} 픽셀 ({image.PixelWidth * (double)image.PixelHeight / 1_000_000:0.#}MP)");
        Row("파일 크기", FormatBytes(image.FileSize));
        if (!Archives.ArchivePath.IsVirtual(path))
        {
            try
            {
                Row("수정한 날짜", File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss"));
            }
            catch (Exception)
            {
            }
        }

        if (image.Metadata.Items.Count == 0)
        {
            Row("EXIF", "이 이미지에는 촬영 정보가 없어요.");
        }

        foreach (var (label, value) in image.Metadata.Items) Row(label, value);

        if (image.Metadata is { Latitude: { } lat, Longitude: { } lon })
        {
            MapLink.NavigateUri = new Uri(FormattableString.Invariant($"https://www.openstreetmap.org/?mlat={lat:0.000000}&mlon={lon:0.000000}#map=16/{lat:0.000000}/{lon:0.000000}"));
            MapLink.Visibility = Visibility.Visible;
        }
    }

    private void UpdateStatus()
    {
        if (_nav.Current is not { } path)
        {
            StatusFile.Text = StatusDimensions.Text = StatusBytes.Text = StatusIndex.Text = StatusZoom.Text = string.Empty;
            return;
        }

        StatusFile.Text = path;
        StatusIndex.Text = _shownPages == 2 ? $"{_nav.Index + 1}-{_nav.Index + 2} / {_nav.Files.Count}" : $"{_nav.Index + 1} / {_nav.Files.Count}";
        if (_current is { } image)
        {
            StatusDimensions.Text = $"{image.PixelWidth} × {image.PixelHeight}" + (image.Downscaled ? " (축소 표시)" : string.Empty) + (image.FromEmbeddedPreview ? " · RAW 내장 미리보기" : string.Empty);
            StatusBytes.Text = FormatBytes(image.FileSize);
            StatusZoom.Text = $"{Viewer.Zoom * 100:0}%";
        }
        else
        {
            StatusDimensions.Text = StatusBytes.Text = StatusZoom.Text = string.Empty;
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    // ---- Thumbnails -------------------------------------------------------

    private void ThumbList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection) return;
        int index = ThumbList.SelectedIndex;
        if (index >= 0) GoTo(index);
    }

    private void ThumbList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not ThumbItem item) return;

        if (args.InRecycleQueue)
        {
            // Scrolled out of view: drop the thumbnail so big folders don't pile up memory.
            item.Thumbnail = null;
            return;
        }

        if (item.Thumbnail is null) _ = LoadThumbnailAsync(item);
    }

    private static async Task LoadThumbnailAsync(ThumbItem item)
    {
        if (item.IsLoading) return;
        item.IsLoading = true;
        try
        {
            item.Thumbnail = await ThumbnailLoader.LoadAsync(item.FilePath, isFolder: false, 96);
        }
        finally
        {
            item.IsLoading = false;
        }
    }

    // ---- Opening files ----------------------------------------------------

    private async Task PickFileAsync()
    {
        var picker = new FileOpenPicker(AppWindow.Id)
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
        };
        foreach (string ext in FolderNavigator.Extensions) picker.FileTypeFilter.Add(ext);

        var result = await picker.PickSingleFileAsync();
        if (result is not null) await OpenPathAsync(result.Path);
    }

    private async Task PickFolderAsync()
    {
        var picker = new FolderPicker(AppWindow.Id)
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
        };

        var result = await picker.PickSingleFolderAsync();
        if (result is not null) await OpenPathAsync(result.Path);
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "열기";
        }
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        string? path = null;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (items.Count > 0) path = items[0].Path;
        }
        catch (Exception)
        {
        }
        finally
        {
            deferral.Complete();
        }

        if (string.IsNullOrEmpty(path)) return;

        // Dropping a file on the list opens it in its own window, like double-clicking it.
        if (!_viewerWindow && Browser.Visibility == Visibility.Visible && File.Exists(path))
        {
            OpenInNewWindow(path);
            return;
        }

        await OpenPathAsync(path);
    }

    // ---- Keyboard ---------------------------------------------------------

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F1)
        {
            _ = AboutDialog.ShowAsync(Root.XamlRoot);
            e.Handled = true;
            return;
        }

        // Full screen works the same in every viewer.
        bool alt = IsDown(VirtualKey.Menu);
        if ((e.Key == VirtualKey.Enter && alt) || e.Key == VirtualKey.F11)
        {
            if (IsFullScreen || CanGoFullScreen)
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }
        }
        else if (e.Key == VirtualKey.Escape && IsFullScreen)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }

        // Every screen's shortcuts are handled here, at the top of the window, so they work
        // wherever focus happens to be (a toolbar button, the canvas, or nothing at all).
        if (Editor.Visibility == Visibility.Visible) { Editor.HandleKey(e); return; }
        if (PdfViewer.Visibility == Visibility.Visible) { PdfViewer.HandleKey(e); return; }
        if (TextViewer.Visibility == Visibility.Visible) { TextViewer.HandleKey(e); return; }
        if (DocViewer.Visibility == Visibility.Visible) { DocViewer.HandleKey(e); return; }
        if (SlideViewer.Visibility == Visibility.Visible) { SlideViewer.HandleKey(e); return; }
        if (MediaViewer.Visibility == Visibility.Visible) { MediaViewer.HandleKey(e); return; }
        if (ArchiveViewer.Visibility == Visibility.Visible) { ArchiveViewer.HandleKey(e); return; }
        if (!IsViewerVisible) return;

        bool ctrl = IsDown(VirtualKey.Control);
        bool shift = IsDown(VirtualKey.Shift);

        switch (e.Key)
        {
            case VirtualKey.Right:
                Go(ArrowStep(right: true));
                break;
            case VirtualKey.Left:
                Go(ArrowStep(right: false));
                break;
            case VirtualKey.PageDown or VirtualKey.Space:
                Go(1);
                break;
            case VirtualKey.PageUp or VirtualKey.Back:
                Go(-1);
                break;
            case VirtualKey.B when !ctrl:
                ToggleSpread();
                break;
            case VirtualKey.C when !ctrl:
                ToggleCompare();
                break;
            case VirtualKey.Escape when _compareWith is not null:
                EndCompare();
                break;
            case VirtualKey.Home:
                GoTo(0);
                break;
            case VirtualKey.End:
                GoTo(_nav.Files.Count - 1);
                break;
            case VirtualKey.Add or (VirtualKey)187: // numpad + or '=/+' key
                Viewer.ZoomIn();
                break;
            case VirtualKey.Subtract or (VirtualKey)189: // numpad - or '-' key
                Viewer.ZoomOut();
                break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0:
                Viewer.FitToWindow();
                break;
            case VirtualKey.Number1 or VirtualKey.NumberPad1:
                Viewer.ShowActualSize();
                break;
            case VirtualKey.L when !ctrl:
                Viewer.Rotate(-1);
                break;
            case VirtualKey.R when !ctrl:
                Viewer.Rotate(1);
                break;
            case VirtualKey.I when !ctrl:
                InfoToggle.IsChecked = InfoToggle.IsChecked != true;
                InfoToggle_Click(InfoToggle, new RoutedEventArgs());
                break;
            case VirtualKey.T when !ctrl:
                SetThumbnailsVisible(ThumbList.Visibility != Visibility.Visible);
                break;
            case VirtualKey.O when ctrl && shift:
                _ = PickFolderAsync();
                break;
            case VirtualKey.O when ctrl:
                _ = PickFileAsync();
                break;
            case VirtualKey.E when !ctrl:
                _ = EditCurrentAsync();
                break;
            case VirtualKey.C when ctrl:
                _ = CopyCurrentAsync();
                break;
            case VirtualKey.P when ctrl:
                _ = PrintCurrentAsync();
                break;
            case VirtualKey.Delete:
                _ = DeleteCurrentPhotoAsync(permanent: shift);
                break;
            case VirtualKey.F5:
                if (_slideshow is null) StartSlideshow(); else StopSlideshow();
                break;
            case VirtualKey.F11:
                ToggleFullScreen();
                break;
            case VirtualKey.Escape when _slideshow is not null:
                StopSlideshow();
                break;
            case VirtualKey.Escape when IsFullScreen:
                ToggleFullScreen();
                break;
            case VirtualKey.Escape:
                BackToBrowser();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    // ---- View -------------------------------------------------------------

    private bool _thumbsVisible = true;

    private bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private void SetThumbnailsVisible(bool visible)
    {
        _thumbsVisible = visible;
        ThumbToggle.IsChecked = visible;
        ThumbList.Visibility = visible && !IsFullScreen ? Visibility.Visible : Visibility.Collapsed;
        if (visible) SyncThumbSelection();
    }

    /// <summary>Full screen for every viewer (image, PDF, text, documents, slides, video): F11 or Alt+Enter.</summary>
    private void ToggleFullScreen()
    {
        bool enter = !IsFullScreen;
        if (enter && !CanGoFullScreen) return;
        AppWindow.SetPresenter(enter ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        var chrome = enter ? Visibility.Collapsed : Visibility.Visible;
        AppTitleBar.Visibility = chrome;
        Toolbar.Visibility = chrome;
        StatusBar.Visibility = chrome;
        ThumbList.Visibility = !enter && _thumbsVisible ? Visibility.Visible : Visibility.Collapsed;
        PdfViewer.SetFullScreen(enter);
        TextViewer.SetFullScreen(enter);
        DocViewer.SetFullScreen(enter);
        SlideViewer.SetFullScreen(enter);
        MediaViewer.SetFullScreen(enter);
    }

    /// <summary>The file list, archive list and editor stay windowed.</summary>
    private bool CanGoFullScreen =>
        Browser.Visibility != Visibility.Visible && Editor.Visibility != Visibility.Visible && ArchiveViewer.Visibility != Visibility.Visible;

    // ---- Toolbar ----------------------------------------------------------

    /// <summary>"Preview.exe --viewer &lt;file&gt; --edit": open straight into the image editor or text edit mode.</summary>
    internal async Task OpenForEditAsync(string path)
    {
        await OpenPathAsync(path);
        if (TextViewer.Visibility == Visibility.Visible) await TextViewer.BeginEditAsync();
        else await EditCurrentAsync();
    }

    private async Task EditCurrentAsync()
    {
        if (_nav.Current is not { } path || FileKinds.Get(path) != FileKind.Image) return;
        if (Archives.ArchivePath.IsVirtual(path))
        {
            StatusFile.Text = "압축 파일 안의 이미지는 편집할 수 없어요. 먼저 압축을 풀어 주세요.";
            return;
        }

        if (IsFullScreen) ToggleFullScreen();
        ShowPanel(Editor);
        SetWindowTitle($"{Path.GetFileName(path)} (편집) - {AppName}");
        await Editor.OpenAsync(path);
    }

    private async Task LeaveEditorAsync(string? savedPath)
    {
        if (savedPath is not null && !string.Equals(savedPath, _nav.Current, StringComparison.OrdinalIgnoreCase))
        {
            // Saved under a new name: show that file (and its folder) in the viewer.
            await OpenPathAsync(savedPath);
            return;
        }

        ShowViewer();
        await ShowCurrentAsync();
    }

    private void Edit_Click(object sender, RoutedEventArgs e) => _ = EditCurrentAsync();

    private void BackToBrowser()
    {
        StopSlideshow();
        BackToBrowserFrom(_nav.Current);
    }

    // ---- Copy, print, slide show -------------------------------------------

    /// <summary>Ctrl+C: the picture (for pasting into chat, Word, Paint) and the file (for pasting in Explorer).</summary>
    private async Task CopyCurrentAsync()
    {
        if (_nav.Current is not { } path || _current is not { } image) return;
        try
        {
            var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            var png = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await image.Bitmap.SaveAsync(png, Microsoft.Graphics.Canvas.CanvasBitmapFileFormat.Png);
            png.Seek(0);
            data.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromStream(png));
            if (!Archives.ArchivePath.IsVirtual(path))
            {
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
                data.SetStorageItems([file]);
            }

            Clipboard.SetContent(data);
            Clipboard.Flush();
            StatusFile.Text = "사진을 복사했어요. 다른 앱이나 탐색기에 붙여넣을 수 있어요.";
        }
        catch (Exception ex)
        {
            StatusFile.Text = $"복사하지 못했어요: {ex.Message}";
        }
    }

    /// <summary>Ctrl+P: Windows' own "사진 인쇄" window (the one Explorer uses).</summary>
    private async Task PrintCurrentAsync()
    {
        if (_nav.Current is not { } path || FileKinds.Get(path) != FileKind.Image) return;
        StopSlideshow();
        string file = path;
        if (Archives.ArchivePath.TryParse(path, out var archive, out var key))
        {
            // A picture inside an archive: print a temporary copy.
            byte[] bytes = await Task.Run(() => Archives.ArchiveStore.Read(archive, key));
            string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Preview", "print")).FullName;
            file = Path.Combine(folder, Path.GetFileName(key));
            await File.WriteAllBytesAsync(file, bytes);
        }

        if (!PrintFile(file)) StatusFile.Text = "이 사진은 인쇄할 수 없어요. Windows에 사진 인쇄 기능이 없거나 이 형식을 지원하지 않아요.";
    }

    internal static bool PrintFile(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true, Verb = "print" })?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"print {path}: {ex.Message}");
            return false;
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _slideshow;
    private double _slideSeconds = 3;
    private bool _slideFullScreen;

    /// <summary>F5: full screen, next picture every few seconds; Esc stops.</summary>
    private void StartSlideshow()
    {
        if (!IsViewerVisible || _nav.Files.Count < 2) return;
        _slideshow?.Stop();
        _slideFullScreen = !IsFullScreen;
        if (_slideFullScreen) ToggleFullScreen();
        _slideshow = DispatcherQueue.CreateTimer();
        _slideshow.Interval = TimeSpan.FromSeconds(_slideSeconds);
        _slideshow.Tick += (_, _) => Go(1);
        _slideshow.Start();
        StatusFile.Text = $"슬라이드 쇼: {_slideSeconds:0}초마다 넘겨요. Esc로 멈춰요.";
    }

    private void StopSlideshow()
    {
        if (_slideshow is null) return;
        _slideshow.Stop();
        _slideshow = null;
        if (_slideFullScreen && IsFullScreen) ToggleFullScreen();
    }

    private void Slideshow_Click(object sender, RoutedEventArgs e) => StartSlideshow();

    private void SlideInterval_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && double.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out double seconds)) _slideSeconds = seconds;
        StartSlideshow();
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => _ = CopyCurrentAsync();

    private void Print_Click(object sender, RoutedEventArgs e) => _ = PrintCurrentAsync();

    private void BackToBrowser_Click(object sender, RoutedEventArgs e) => BackToBrowser();

    private void OpenFile_Click(object sender, RoutedEventArgs e) => _ = PickFileAsync();

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => _ = PickFolderAsync();

    private void Previous_Click(object sender, RoutedEventArgs e) => Go(-1);

    private void Next_Click(object sender, RoutedEventArgs e) => Go(1);

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Viewer.ZoomIn();

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Viewer.ZoomOut();

    private void Fit_Click(object sender, RoutedEventArgs e) => Viewer.FitToWindow();

    private void ActualSize_Click(object sender, RoutedEventArgs e) => Viewer.ShowActualSize();

    private void RotateLeft_Click(object sender, RoutedEventArgs e) => Viewer.Rotate(-1);

    private void RotateRight_Click(object sender, RoutedEventArgs e) => Viewer.Rotate(1);

    private void ThumbToggle_Click(object sender, RoutedEventArgs e) => SetThumbnailsVisible(ThumbToggle.IsChecked == true);

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();
}
