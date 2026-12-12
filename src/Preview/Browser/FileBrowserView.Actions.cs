using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Preview.Models;
using Preview.Shell;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace Preview.Browser;

/// <summary>Explorer-style file actions: right-click menu, copy/cut/paste, delete, rename, new folder, properties.</summary>
public sealed partial class FileBrowserView
{
    /// <summary>Window handle that owns the shell's progress and confirmation dialogs.</summary>
    public nint OwnerWindow { get; set; }

    // ---- Keyboard ------------------------------------------------------------

    private bool HandleFileKey(VirtualKey key)
    {
        bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);
        switch (key)
        {
            case VirtualKey.A when ctrl:
                ActiveList.SelectAll();
                return true;
            case VirtualKey.C when ctrl:
                _ = SetClipboardAsync(cut: false);
                return true;
            case VirtualKey.X when ctrl:
                _ = SetClipboardAsync(cut: true);
                return true;
            case VirtualKey.V when ctrl:
                _ = PasteAsync();
                return true;
            case VirtualKey.N when ctrl && shift:
                _ = NewFolderAsync();
                return true;
            case VirtualKey.Delete:
                _ = DeleteSelectedAsync(permanent: shift);
                return true;
            case VirtualKey.F2 when SelectedEntries().Count > 0:
                RenameSelected();
                return true;
            default:
                return false;
        }
    }

    // ---- Right-click menu ---------------------------------------------------------

    private static MenuFlyoutItem Item(string text, string glyph, Action click, string? shortcut = null, bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
        if (shortcut is not null) item.KeyboardAcceleratorTextOverride = shortcut;
        item.Click += (_, _) => click();
        return item;
    }

    private void Items_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var list = ActiveList;
        var clicked = (args.OriginalSource as FrameworkElement)?.DataContext as FileEntry;
        MenuFlyout menu;
        if (clicked is null)
        {
            list.SelectedItems.Clear();
            menu = BuildBackgroundMenu();
        }
        else
        {
            // Right-clicking an item that isn't selected selects just that item, as in Explorer.
            if (!list.SelectedItems.Contains(clicked))
            {
                list.SelectedItems.Clear();
                list.SelectedItem = clicked;
            }

            menu = BuildItemMenu(SelectedEntries());
        }

        if (args.TryGetPosition(sender, out var point)) menu.ShowAt(sender, new FlyoutShowOptions { Position = point });
        else menu.ShowAt((FrameworkElement)sender);
        args.Handled = true;
    }

    private MenuFlyout BuildItemMenu(List<FileEntry> entries)
    {
        var menu = new MenuFlyout();
        if (entries.Count == 1)
        {
            var target = entries[0];
            menu.Items.Add(Item("열기", "", () => Open(target), "Enter"));
            if (!target.IsFolder)
            {
                menu.Items.Add(Item("다른 앱으로 열기…", "", () => _ = OpenWithAsync(target)));
            }

            menu.Items.Add(new MenuFlyoutSeparator());
        }

        menu.Items.Add(Item("잘라내기", "", () => _ = SetClipboardAsync(cut: true), "Ctrl+X"));
        menu.Items.Add(Item("복사", "", () => _ = SetClipboardAsync(cut: false), "Ctrl+C"));
        if (entries.Count == 1 && entries[0].IsFolder)
        {
            string folder = entries[0].FullPath;
            menu.Items.Add(Item("이 폴더에 붙여넣기", "", () => _ = PasteAsync(folder), enabled: ClipboardHasFiles()));
        }

        menu.Items.Add(Item("경로 복사", "", () => CopyPaths(entries)));
        menu.Items.Add(new MenuFlyoutSeparator());

        menu.Items.Add(Item("압축하기…", "", () => _ = CompressSelectedAsync()));
        if (entries.Any(x => !x.IsFolder && Imaging.ImageConvertTasks.CanConvert(x.FullPath)))
        {
            menu.Items.Add(Item("이미지 변환…", "\uE8AB", () => _ = ConvertSelectedAsync()));
        }

        int pdfCount = entries.Count(IsPdf);
        if (pdfCount >= 2) menu.Items.Add(Item("PDF 합치기…", "\uEA90", () => _ = MergePdfsAsync()));
        if (pdfCount == 1 && entries.Count == 1)
        {
            menu.Items.Add(Item("쪽 뽑기·나누기…", "\uEA90", () => _ = ExtractPdfAsync()));
            menu.Items.Add(Item("쪽 돌리기…", "\uE7AD", () => _ = RotatePdfAsync()));
        }

        if (entries.Count(IsPicture) >= 1 && entries.All(x => !x.IsFolder)) menu.Items.Add(Item("사진으로 PDF 만들기…", "\uEA90", () => _ = PicturesToPdfAsync()));

        var archives = entries.Where(x => !x.IsFolder && Archives.ArchiveStore.IsArchive(x.FullPath)).ToList();
        if (archives.Count > 0)
        {
            string name = archives.Count == 1 ? Path.GetFileNameWithoutExtension(archives[0].Name) : "각 압축 파일 이름";
            if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            menu.Items.Add(Item($"\"{name}\" 폴더에 풀기", "", () => _ = ExtractSelectedAsync(intoFolder: true)));
            menu.Items.Add(Item("여기에 풀기", "", () => _ = ExtractSelectedAsync(intoFolder: false)));
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("삭제", "", () => _ = DeleteSelectedAsync(permanent: false), "Delete"));
        menu.Items.Add(Item(entries.Count == 1 ? "이름 바꾸기" : "이름 한꺼번에 바꾸기…", "", RenameSelected, "F2"));

        menu.Items.Add(new MenuFlyoutSeparator());
        string first = entries[0].FullPath;
        menu.Items.Add(Item("속성", "", () => FileOperations.ShowProperties(OwnerWindow, first), "Alt+Enter"));
        return menu;
    }

    private MenuFlyout BuildBackgroundMenu()
    {
        var menu = new MenuFlyout();
        var view = new MenuFlyoutSubItem { Text = "보기", Icon = new FontIcon { Glyph = "" } };
        foreach (var source in ViewMenu.Items.OfType<RadioMenuFlyoutItem>())
        {
            var item = new RadioMenuFlyoutItem { Text = source.Text, Tag = source.Tag, GroupName = "ContextViewMode", IsChecked = source.IsChecked };
            item.Click += ViewMode_Click;
            view.Items.Add(item);
        }

        menu.Items.Add(view);
        menu.Items.Add(Item("새로 고침", "", Refresh, "F5"));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("붙여넣기", "", () => _ = PasteAsync(), "Ctrl+V", ClipboardHasFiles()));
        menu.Items.Add(Item("새 폴더", "", () => _ = NewFolderAsync(), "Ctrl+Shift+N"));
        menu.Items.Add(Item("모두 선택", "", () => ActiveList.SelectAll(), "Ctrl+A"));
        if (_current is { } folder)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Item("파일 탐색기에서 열기", "", () => _ = Launcher.LaunchFolderPathAsync(folder)));
            menu.Items.Add(Item("속성", "", () => FileOperations.ShowProperties(OwnerWindow, folder)));
        }

        return menu;
    }

    private async Task OpenWithAsync(FileEntry entry)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(entry.FullPath);
            await Launcher.LaunchFileAsync(file, new LauncherOptions { DisplayApplicationPicker = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    // ---- Clipboard ---------------------------------------------------------------

    private static bool ClipboardHasFiles()
    {
        try { return Clipboard.GetContent().Contains(StandardDataFormats.StorageItems); }
        catch { return false; }
    }

    private void CopyPaths(List<FileEntry> entries)
    {
        var data = new DataPackage();
        data.SetText(string.Join("\r\n", entries.Select(e => e.FullPath)));
        Clipboard.SetContent(data);
        StatusText.Text = "경로를 복사했어요.";
    }

    private async Task SetClipboardAsync(bool cut)
    {
        var entries = SelectedEntries();
        if (entries.Count == 0) return;
        try
        {
            var items = new List<IStorageItem>();
            foreach (var entry in entries)
            {
                items.Add(entry.IsFolder
                    ? await StorageFolder.GetFolderFromPathAsync(entry.FullPath)
                    : await StorageFile.GetFileFromPathAsync(entry.FullPath));
            }

            var data = new DataPackage { RequestedOperation = cut ? DataPackageOperation.Move : DataPackageOperation.Copy };
            data.SetStorageItems(items);
            Clipboard.SetContent(data);
            try { Clipboard.Flush(); } catch { }
            StatusText.Text = cut ? $"{entries.Count}개 항목을 잘라냈어요. 붙여넣을 곳에서 Ctrl+V를 누르세요." : $"{entries.Count}개 항목을 복사했어요.";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async Task PasteAsync(string? into = null)
    {
        string? destination = into ?? _current;
        if (destination is null) return;
        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.StorageItems))
            {
                StatusText.Text = "붙여넣을 파일이 없어요.";
                return;
            }

            var paths = (await content.GetStorageItemsAsync()).Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            bool move = content.RequestedOperation.HasFlag(DataPackageOperation.Move);
            bool ok = move
                ? await FileOperations.MoveAsync(OwnerWindow, paths, destination)
                : await FileOperations.CopyAsync(OwnerWindow, paths, destination);
            if (move && ok) Clipboard.Clear();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }

        Refresh();
    }

    // ---- Delete / rename / new folder ------------------------------------------------

    private async Task DeleteSelectedAsync(bool permanent)
    {
        var paths = SelectedEntries().Select(e => e.FullPath).ToList();
        if (paths.Count == 0) return;
        try
        {
            await FileOperations.DeleteAsync(OwnerWindow, paths, permanent);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }

        Refresh();
    }

    private async Task RenameAsync(FileEntry entry)
    {
        var box = new TextBox { Text = entry.Name };
        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(box);
        panel.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "이름 바꾸기",
            Content = panel,
            PrimaryButtonText = "바꾸기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            int stem = entry.IsFolder ? entry.Name.Length : Path.GetFileNameWithoutExtension(entry.Name).Length;
            box.Select(0, stem);
        };

        string? target = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            string name = box.Text.Trim();
            string folder = Path.GetDirectoryName(entry.FullPath)!;
            string? problem = null;
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) problem = "이름에 쓸 수 없는 글자가 있어요. (\\ / : * ? \" < > |)";
            else if (!string.Equals(name, entry.Name, StringComparison.OrdinalIgnoreCase) && Path.Exists(Path.Combine(folder, name))) problem = "같은 이름이 이미 있어요.";
            if (problem is not null)
            {
                error.Text = problem;
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            target = Path.Combine(folder, name);
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || target is null || target == entry.FullPath) return;
        try
        {
            if (entry.IsFolder) Directory.Move(entry.FullPath, target);
            else File.Move(entry.FullPath, target);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            return;
        }

        if (_current is not null) await LoadItemsAsync(_current, target);
    }

    private async Task NewFolderAsync()
    {
        if (_current is null) return;
        string path = Path.Combine(_current, "새 폴더");
        for (int n = 2; Path.Exists(path); n++) path = Path.Combine(_current, $"새 폴더 ({n})");
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            return;
        }

        await LoadItemsAsync(_current, path);
        if (_items.FirstOrDefault(e => SamePath(e.FullPath, path)) is { } created) await RenameAsync(created);
    }
}
