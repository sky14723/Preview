using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Preview.Archives;
using Preview.Models;
using Preview.Pdf;

namespace Preview.Browser;

/// <summary>"PDF 도구" in the browser: merge, take pages out / split, rotate, pictures to PDF.</summary>
public sealed partial class FileBrowserView
{
    private static bool IsPdf(FileEntry e) => !e.IsFolder && string.Equals(Path.GetExtension(e.FullPath), ".pdf", StringComparison.OrdinalIgnoreCase);

    private static bool IsPicture(FileEntry e) => !e.IsFolder && Viewer.FolderNavigator.IsSupported(e.FullPath) && !Archives.ArchivePath.IsVirtual(e.FullPath);

    /// <summary>Selected entries in the order they are shown.</summary>
    private List<FileEntry> SelectedInViewOrder() => SelectedEntries().OrderBy(e => _items.IndexOf(e)).ToList();

    private void PdfTools_Opening(object sender, object e)
    {
        var selected = SelectedEntries();
        int pdfs = selected.Count(IsPdf);
        PdfMergeItem.IsEnabled = pdfs >= 2;
        PdfExtractItem.IsEnabled = PdfRotateItem.IsEnabled = pdfs == 1;
        PdfPicturesItem.IsEnabled = selected.Any(IsPicture);
    }

    private void PdfMerge_Click(object sender, RoutedEventArgs e) => _ = MergePdfsAsync();

    private void PdfExtract_Click(object sender, RoutedEventArgs e) => _ = ExtractPdfAsync();

    private void PdfRotate_Click(object sender, RoutedEventArgs e) => _ = RotatePdfAsync();

    private void PdfPictures_Click(object sender, RoutedEventArgs e) => _ = PicturesToPdfAsync();

    /// <summary>Asks for a file name in the current folder; null when cancelled.</summary>
    private async Task<string?> AskOutputNameAsync(string title, string suggested, string note)
    {
        if (_current is null) return null;
        var box = new TextBox { Header = "새 PDF 이름", Text = suggested };
        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
        panel.Children.Add(box);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = panel,
            PrimaryButtonText = "만들기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.Select(0, Path.GetFileNameWithoutExtension(box.Text).Length);
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        string name = box.Text.Trim();
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) name = suggested;
        if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) name += ".pdf";
        return PdfTools.Unique(Path.Combine(_current, name));
    }

    private async Task MergePdfsAsync()
    {
        var files = SelectedInViewOrder().Where(IsPdf).Select(e => e.FullPath).ToList();
        if (files.Count < 2)
        {
            StatusText.Text = "합칠 PDF를 두 개 이상 고르세요.";
            return;
        }

        string? output = await AskOutputNameAsync("PDF 합치기", $"{Path.GetFileNameWithoutExtension(files[0])} 외 {files.Count - 1}개.pdf",
            $"고른 PDF {files.Count}개를 목록에 보이는 순서대로 이어 붙여요. 순서를 바꾸려면 정렬을 바꾼 뒤 다시 하세요.");
        if (output is null) return;
        if (await ArchiveTasks.RunWithProgressAsync(XamlRoot, "PDF 합치는 중…", Path.GetFileName(output), (_, _) => PdfTools.MergeAsync(files, output)))
        {
            Done(output, $"{Path.GetFileName(output)}을(를) 만들었어요.");
        }
    }

    private async Task ExtractPdfAsync()
    {
        if (SelectedEntries().FirstOrDefault(IsPdf) is not { } entry || _current is null) return;
        string file = entry.FullPath;
        int count;
        try
        {
            count = await PdfTools.PageCountAsync(file);
        }
        catch (Exception ex)
        {
            await ArchiveTasks.ShowErrorAsync(XamlRoot, "쪽 뽑기·나누기", ex.Message);
            return;
        }

        var mode = new RadioButtons { Header = "방법", SelectedIndex = 0 };
        mode.Items.Add("고른 쪽만 새 PDF로");
        mode.Items.Add($"한 쪽씩 따로 나누기 ({count}개 파일)");
        var range = new TextBox { Header = $"쪽 (전체 {count}쪽, 예: 1-3, 5, 8-)", PlaceholderText = "1-3, 5" };
        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        mode.SelectionChanged += (_, _) => range.Visibility = mode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = entry.Name, Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(mode);
        panel.Children.Add(range);
        panel.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "쪽 뽑기·나누기",
            Content = panel,
            PrimaryButtonText = "만들기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        List<int>? pages = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (mode.SelectedIndex != 0) return;
            pages = PdfTools.ParseRange(range.Text, count, out string? problem);
            if (pages is null || pages.Count == 0)
            {
                error.Text = problem ?? "뽑을 쪽을 적어 주세요.";
                args.Cancel = true;
            }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        string name = Path.GetFileNameWithoutExtension(file);
        if (mode.SelectedIndex == 0 && pages is not null)
        {
            string label = range.Text.Trim().Length == 0 ? "전체" : range.Text.Trim().Replace(" ", string.Empty);
            string output = PdfTools.Unique(Path.Combine(_current, $"{name} ({label}쪽).pdf"));
            if (await ArchiveTasks.RunWithProgressAsync(XamlRoot, "쪽 뽑는 중…", Path.GetFileName(output), (_, _) => PdfTools.ExtractAsync(file, pages, output)))
            {
                Done(output, $"{pages.Count}쪽을 {Path.GetFileName(output)}(으)로 만들었어요.");
            }
        }
        else
        {
            string folder = Path.Combine(_current, $"{name} (쪽 나누기)");
            List<string> written = [];
            if (await ArchiveTasks.RunWithProgressAsync(XamlRoot, "쪽 나누는 중…", entry.Name, async (progress, token) =>
            {
                Directory.CreateDirectory(folder);
                written = await PdfTools.SplitAsync(file, folder, progress, token);
            }))
            {
                Done(folder, $"{written.Count}개 파일로 나눠서 '{Path.GetFileName(folder)}' 폴더에 넣었어요.");
            }
        }
    }

    private async Task RotatePdfAsync()
    {
        if (SelectedEntries().FirstOrDefault(IsPdf) is not { } entry || _current is null) return;
        string file = entry.FullPath;
        int count;
        try
        {
            count = await PdfTools.PageCountAsync(file);
        }
        catch (Exception ex)
        {
            await ArchiveTasks.ShowErrorAsync(XamlRoot, "쪽 돌리기", ex.Message);
            return;
        }

        var direction = new RadioButtons { Header = "방향", SelectedIndex = 0 };
        direction.Items.Add("오른쪽으로 90°");
        direction.Items.Add("왼쪽으로 90°");
        direction.Items.Add("180°");
        var range = new TextBox { Header = $"돌릴 쪽 (비우면 전체 {count}쪽, 예: 2, 4-6)" };
        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = $"{entry.Name}\n원본은 그대로 두고 '(회전)' 파일을 새로 만들어요.", Opacity = 0.8, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(direction);
        panel.Children.Add(range);
        panel.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "쪽 돌리기",
            Content = panel,
            PrimaryButtonText = "돌리기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        List<int>? pages = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            pages = PdfTools.ParseRange(range.Text, count, out string? problem);
            if (pages is null)
            {
                error.Text = problem;
                args.Cancel = true;
            }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || pages is null) return;

        int turns = direction.SelectedIndex switch { 1 => 3, 2 => 2, _ => 1 };
        string output = PdfTools.Unique(Path.Combine(_current, $"{Path.GetFileNameWithoutExtension(file)} (회전).pdf"));
        if (await ArchiveTasks.RunWithProgressAsync(XamlRoot, "쪽 돌리는 중…", entry.Name, (_, _) => PdfTools.RotateAsync(file, pages, turns, output)))
        {
            Done(output, $"{pages.Count}쪽을 돌려서 {Path.GetFileName(output)}(으)로 저장했어요.");
        }
    }

    private async Task PicturesToPdfAsync()
    {
        var pictures = SelectedInViewOrder().Where(IsPicture).Select(e => e.FullPath).ToList();
        if (pictures.Count == 0 || _current is null)
        {
            StatusText.Text = "PDF로 만들 사진을 고르세요.";
            return;
        }

        var size = new RadioButtons { Header = "쪽 크기", SelectedIndex = 0 };
        size.Items.Add("A4에 맞추기 (인쇄용)");
        size.Items.Add("사진 크기 그대로");
        var name = new TextBox { Header = "새 PDF 이름", Text = (Path.GetFileName(Path.TrimEndingDirectorySeparator(_current)) is { Length: > 0 } f ? f : "사진") + ".pdf" };
        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = $"사진 {pictures.Count}장을 목록에 보이는 순서대로 한 쪽에 한 장씩 넣어요.", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
        panel.Children.Add(size);
        panel.Children.Add(name);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "사진으로 PDF 만들기",
            Content = panel,
            PrimaryButtonText = "만들기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        string fileName = name.Text.Trim();
        if (fileName.Length == 0 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) fileName = "사진.pdf";
        if (!fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) fileName += ".pdf";
        string output = PdfTools.Unique(Path.Combine(_current, fileName));
        var pageSize = size.SelectedIndex == 1 ? PdfTools.PageSize.Picture : PdfTools.PageSize.A4;
        if (await ArchiveTasks.RunWithProgressAsync(XamlRoot, "PDF 만드는 중…", Path.GetFileName(output), (progress, token) => PdfTools.PicturesAsync(pictures, pageSize, output, progress, token)))
        {
            Done(output, $"사진 {pictures.Count}장으로 {Path.GetFileName(output)}을(를) 만들었어요.");
        }
    }

    private void Done(string select, string message)
    {
        StatusText.Text = message;
        if (_current is not null) _ = LoadItemsAsync(_current, select);
    }
}
