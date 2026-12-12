using System.Text;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Preview.Shell;
using Windows.System;
using Windows.UI.Core;

namespace Preview.Text;

/// <summary>
/// Text viewer with encoding detection. Markdown shows as a formatted document and XML/JSON with
/// colors and indentation; "편집" switches to an editor that saves in the file's own encoding.
/// </summary>
public sealed partial class TextView : UserControl
{
    private enum Kind { Plain, Markdown, Code }

    private string? _path;
    private TextContent? _content;
    private Kind _kind;
    private string _newline = "\r\n";
    private bool _editing;
    private bool _dirty;
    private bool _settingText;
    private int _renderToken;

    public TextView()
    {
        InitializeComponent();
    }

    public event EventHandler? BackRequested;

    /// <summary>Window handle for Windows' "open with" picker.</summary>
    public nint OwnerWindow { get; set; }

    /// <summary>In a separate viewer window the back button closes the window instead.</summary>
    public void UseCloseButton()
    {
        BackGlyph.Glyph = "";
        BackButton.Label = "닫기";
        ToolTipService.SetToolTip(BackButton, "닫기 (Esc)");
    }

    public string? FilePath => _path;

    /// <summary>True while there are edits that haven't been saved.</summary>
    public bool HasUnsavedChanges => _editing && _dirty;

    private static Kind KindOf(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" or ".mdown" or ".mkd" ? Kind.Markdown
        : CodeFormatter.CanFormat(path) ? Kind.Code
        : Kind.Plain;

    public async Task OpenAsync(string path)
    {
        _path = path;
        _content = null;
        _kind = KindOf(path);
        SetEditing(false);
        StatusFile.Text = path;
        StatusType.Text = FileTypeNames.For(path);
        StatusNote.Text = StatusEncoding.Text = StatusSize.Text = string.Empty;
        SetEditorText(string.Empty);
        RichScroller.Content = null;
        SourceToggle.IsChecked = false;
        SourceToggle.Visibility = _kind == Kind.Plain ? Visibility.Collapsed : Visibility.Visible;
        SourceToggle.Label = _kind == Kind.Markdown ? "원문 보기" : "원본 그대로 보기";
        ResetTree();
        TreeToggle.Visibility = _kind == Kind.Code ? Visibility.Visible : Visibility.Collapsed;
        TreeToggle.IsChecked = _kind == Kind.Code && TreePreferred;
        UpdateOpenInAppButton(path);

        TextContent content;
        try
        {
            content = await TextLoader.LoadAsync(path);
        }
        catch (Exception ex)
        {
            if (_path == path) SetEditorText($"파일을 열 수 없어요.\n{ex.Message}");
            ShowEditor();
            return;
        }

        if (_path != path) return;
        _content = content;
        _newline = content.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : content.Text.Contains('\n') ? "\n" : "\r\n";
        StatusEncoding.Text = content.EncodingName;
        StatusSize.Text = $"{Math.Ceiling(content.FileSize / 1024.0):N0} KB";
        StatusNote.Text = content.Truncated ? $"앞부분 {TextLoader.MaxBytes / (1024 * 1024)}MB만 표시" : string.Empty;
        SetEditorText(content.Text);
        await ShowCurrentViewAsync();
    }

    private void UpdateOpenInAppButton(string path)
    {
        var app = DefaultApp.For(path);
        bool usable = app.Executable is not null && !app.IsPreview;
        string label = usable ? $"{app.Name ?? Path.GetFileNameWithoutExtension(app.Executable)}에서 열기" : "다른 앱으로 열기";
        OpenInAppButton.Label = label;
        ToolTipService.SetToolTip(OpenInAppButton, usable ? $"{label} (Windows 기본 앱)" : "열 앱을 골라서 열기");
    }

    private void SetEditorText(string text)
    {
        _settingText = true;
        Editor.Text = text;
        _settingText = false;
        _dirty = false;
    }

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingText || !_editing) return;
        if (!_dirty)
        {
            _dirty = true;
            UpdateTitleNote();
        }
    }

    private void UpdateTitleNote()
    {
        if (_editing) StatusNote.Text = _dirty ? "편집 중 · 저장 안 됨" : "편집 중";
    }

    // ---- Formatted / raw view -------------------------------------------------

    private bool ShowsFormatted => _kind != Kind.Plain && !_editing && SourceToggle.IsChecked != true && _content is not null;

    private void ShowEditor()
    {
        Editor.Visibility = Visibility.Visible;
        RichScroller.Visibility = Visibility.Collapsed;
        TreePanel.Visibility = Visibility.Collapsed;
    }

    private async Task ShowCurrentViewAsync()
    {
        int token = ++_renderToken;
        if (SourceToggle.IsChecked == true) TreeToggle.IsChecked = false;
        if (!ShowsFormatted)
        {
            ShowEditor();
            return;
        }

        if (ShowsTree)
        {
            try
            {
                if (await ShowTreeAsync(token)) return;
            }
            catch (Exception ex)
            {
                Diagnostics.Write($"tree view: {ex.Message}");
            }

            if (token != _renderToken) return;
            TreeToggle.IsChecked = false;
        }

        TreePanel.Visibility = Visibility.Collapsed;

        string text = Editor.Text.Replace("\r\n", "\n").Replace('\r', '\n');
        string? folder = _path is null ? null : Path.GetDirectoryName(_path);
        double size = Editor.FontSize;
        try
        {
            if (_kind == Kind.Markdown)
            {
                RichScroller.Content = MarkdownRenderer.Render(text, folder, size + 1);
            }
            else
            {
                bool json = _path is not null && CodeFormatter.IsJson(_path);
                var (indented, error) = await Task.Run(() => CodeFormatter.Indent(text, json));
                if (token != _renderToken) return;
                if (error is not null) StatusNote.Text = "형식 오류가 있어 들여쓰기 없이 보여줘요";
                if (indented.Length > CodeFormatter.MaxColoredChars)
                {
                    // Too big to color quickly: show the tidy text in the plain viewer.
                    SetEditorText(indented);
                    ShowEditor();
                    StatusNote.Text = "파일이 커서 색 없이 들여쓰기만 해서 보여줘요";
                    return;
                }

                bool dark = ActualTheme == ElementTheme.Dark;
                RichScroller.Content = CodeFormatter.Colorize(indented, json, dark, Editor.FontFamily, size);
            }

            Editor.Visibility = Visibility.Collapsed;
            RichScroller.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"formatted view: {ex.Message}");
            ShowEditor();
        }
    }

    private async void Source_Click(object sender, RoutedEventArgs e)
    {
        if (_content is not null && !_editing) SetEditorText(_content.Text);
        await ShowCurrentViewAsync();
    }

    // ---- Editing -------------------------------------------------------------

    private void SetEditing(bool on)
    {
        _editing = on;
        EditToggle.IsChecked = on;
        Editor.IsReadOnly = !on;
        SaveButton.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        SourceToggle.IsEnabled = !on;
        TreeToggle.IsEnabled = !on;
        if (!on) _dirty = false;
        if (on) UpdateTitleNote();
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        bool wantEdit = EditToggle.IsChecked == true;
        EditToggle.IsChecked = _editing; // decided below
        if (wantEdit) await StartEditingAsync();
        else await StopEditingAsync();
    }

    /// <summary>Switches to edit mode (used by "편집하기" in the file list).</summary>
    public Task BeginEditAsync() => StartEditingAsync();

    private async Task StartEditingAsync()
    {
        if (_editing || _content is null || _path is null) return;
        if (_content.Truncated)
        {
            StatusNote.Text = "파일이 너무 커서 앞부분만 열었기 때문에 편집할 수 없어요";
            return;
        }

        // Edit the file as it is on disk, not the re-indented view.
        SetEditorText(_content.Text);
        SetEditing(true);
        await ShowCurrentViewAsync();
        Editor.Focus(FocusState.Programmatic);
    }

    private async Task StopEditingAsync()
    {
        if (!_editing) return;
        if (!await ConfirmLeaveAsync()) return;
        SetEditing(false);
        if (_content is not null) SetEditorText(_content.Text);
        StatusNote.Text = string.Empty;
        await ShowCurrentViewAsync();
    }

    /// <summary>Asks to save unsaved edits. False means "cancel, stay here".</summary>
    public async Task<bool> ConfirmLeaveAsync()
    {
        if (!HasUnsavedChanges) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "저장하지 않은 내용이 있어요",
            Content = $"{Path.GetFileName(_path)}의 바뀐 내용을 저장할까요?",
            PrimaryButtonText = "저장",
            SecondaryButtonText = "저장 안 함",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        switch (await dialog.ShowAsync())
        {
            case ContentDialogResult.Primary:
                return await SaveAsync();
            case ContentDialogResult.Secondary:
                _dirty = false;
                return true;
            default:
                return false;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();

    private async Task<bool> SaveAsync()
    {
        if (!_editing || _path is not { } path || _content is not { } content) return false;
        // TextBox uses '\r' for line breaks; write the file's own line ending style back.
        string text = Editor.Text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (_newline != "\n") text = text.Replace("\n", _newline);
        var encoding = content.SaveEncoding;
        try
        {
            await Task.Run(() =>
            {
                byte[] preamble = encoding.GetPreamble();
                byte[] body = encoding.GetBytes(text);
                string temp = path + ".preview-save";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(preamble);
                    stream.Write(body);
                }

                File.Move(temp, path, overwrite: true);
            });
        }
        catch (Exception ex)
        {
            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "저장하지 못했어요",
                Content = ex.Message,
                CloseButtonText = "확인",
            }.ShowAsync();
            return false;
        }

        _content = content with { Text = text, FileSize = new FileInfo(path).Length };
        _dirty = false;
        StatusSize.Text = $"{Math.Ceiling(_content.FileSize / 1024.0):N0} KB";
        StatusNote.Text = $"저장했어요 ({DateTime.Now:HH:mm:ss})";
        return true;
    }

    public void Close()
    {
        _path = null;
        _content = null;
        SetEditing(false);
        SetEditorText(string.Empty);
        RichScroller.Content = null;
        ResetTree();
    }

    // ---- Keys and toolbar ---------------------------------------------------------

    /// <summary>Called by the window for every key press while this screen is showing.</summary>
    public void HandleKey(KeyRoutedEventArgs e)
    {
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case VirtualKey.F when ctrl:
                _ = OpenFindAsync();
                break;
            case VirtualKey.F3:
                Find(forward: !shift);
                break;
            case VirtualKey.T when ctrl:
                ToggleTree();
                break;
            case VirtualKey.G when ctrl:
                _ = GoToLineAsync();
                break;
            case VirtualKey.Escape when FindBar.Visibility == Visibility.Visible:
                CloseFind();
                break;
            case VirtualKey.Escape when _editing:
                _ = StopEditingAsync();
                break;
            case VirtualKey.Escape:
                BackRequested?.Invoke(this, EventArgs.Empty);
                break;
            case VirtualKey.S when ctrl && _editing:
                _ = SaveAsync();
                break;
            case VirtualKey.E when ctrl:
                if (_editing) _ = StopEditingAsync();
                else _ = StartEditingAsync();
                break;
            case (VirtualKey)187 or VirtualKey.Add when ctrl:
                ChangeFontSize(2);
                break;
            case (VirtualKey)189 or VirtualKey.Subtract when ctrl:
                ChangeFontSize(-2);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // ---- Go to line ------------------------------------------------------------

    private void GoToLine_Click(object sender, RoutedEventArgs e) => _ = GoToLineAsync();

    /// <summary>Ctrl+G: asks for a line number and puts the cursor at the start of that line.</summary>
    private async Task GoToLineAsync()
    {
        if (ShowsFormatted)
        {
            SourceToggle.IsChecked = true;
            if (_content is not null) SetEditorText(_content.Text);
            await ShowCurrentViewAsync();
        }

        string text = Editor.Text;
        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' || (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))) lines++;
        }

        int current = 1;
        for (int i = 0; i < Math.Min(Editor.SelectionStart, text.Length); i++)
        {
            if (text[i] == '\r' || (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))) current++;
        }

        var box = new TextBox
        {
            Header = $"줄 번호 (1 - {lines:N0})",
            Text = current.ToString(System.Globalization.CultureInfo.InvariantCulture),
            InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } },
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "줄로 이동",
            Content = box,
            PrimaryButtonText = "이동",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        bool go = false;
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            go = true;
            dialog.Hide();
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary && !go) return;
        if (!int.TryParse(box.Text.Trim().Replace(",", ""), out int target)) return;
        target = Math.Clamp(target, 1, lines);

        int offset = 0, line = 1;
        for (int i = 0; i < text.Length && line < target; i++)
        {
            if (text[i] == '\r' || (text[i] == '\n' && (i == 0 || text[i - 1] != '\r')))
            {
                line++;
                offset = i + 1;
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') offset = i + 2;
            }
        }

        int end = offset;
        while (end < text.Length && text[end] != '\r' && text[end] != '\n') end++;
        Editor.Focus(FocusState.Programmatic);
        Editor.Select(offset, end - offset); // highlights the line; the caret scrolls into view
    }

    // ---- Find ------------------------------------------------------------------

    private int _findFrom;

    private async Task OpenFindAsync()
    {
        // The formatted view can't be searched: switch to the plain text first.
        if (ShowsFormatted)
        {
            SourceToggle.IsChecked = true;
            if (_content is not null) SetEditorText(_content.Text);
            await ShowCurrentViewAsync();
        }

        FindBar.Visibility = Visibility.Visible;
        if (Editor.SelectionLength > 0 && Editor.SelectionLength < 200 && !Editor.SelectedText.Contains('\r')) FindBox.Text = Editor.SelectedText;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();
        UpdateFindCount();
    }

    private void CloseFind()
    {
        FindBar.Visibility = Visibility.Collapsed;
        FindCount.Text = string.Empty;
        Editor.Focus(FocusState.Programmatic);
    }

    private void UpdateFindCount()
    {
        string term = FindBox.Text;
        if (term.Length == 0)
        {
            FindCount.Text = string.Empty;
            return;
        }

        int count = 0;
        string text = Editor.Text;
        for (int i = text.IndexOf(term, StringComparison.CurrentCultureIgnoreCase); i >= 0 && count < 10000; i = text.IndexOf(term, i + term.Length, StringComparison.CurrentCultureIgnoreCase)) count++;
        FindCount.Text = count == 0 ? "없음" : $"{count:N0}개";
    }

    private void Find(bool forward)
    {
        string term = FindBox.Text;
        if (term.Length == 0)
        {
            _ = OpenFindAsync();
            return;
        }

        string text = Editor.Text;
        int start = forward ? Editor.SelectionStart + Math.Max(Editor.SelectionLength, 0) : Editor.SelectionStart - 1;
        int found = forward
            ? text.IndexOf(term, Math.Clamp(start, 0, text.Length), StringComparison.CurrentCultureIgnoreCase)
            : start < 0 ? -1 : text.LastIndexOf(term, Math.Clamp(start, 0, Math.Max(0, text.Length - 1)), StringComparison.CurrentCultureIgnoreCase);

        // Wrap around at the end (or start).
        if (found < 0) found = forward ? text.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) : text.LastIndexOf(term, StringComparison.CurrentCultureIgnoreCase);
        if (found < 0)
        {
            FindCount.Text = "없음";
            return;
        }

        bool keepFocus = FindBox.FocusState != FocusState.Unfocused;
        Editor.Focus(FocusState.Programmatic);
        Editor.Select(found, term.Length);
        if (keepFocus) FindBox.Focus(FocusState.Programmatic);
        _findFrom = found;
    }

    private void FindBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            Find(forward: !shift);
            e.Handled = true;
        }
    }

    private void FindBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateFindCount();
        if (FindBox.Text.Length > 0)
        {
            // Search as you type, from where the last match started.
            Editor.Select(Math.Min(_findFrom, Editor.Text.Length), 0);
            Find(forward: true);
        }
    }

    private void Find_Click(object sender, RoutedEventArgs e) => _ = OpenFindAsync();

    private void FindNext_Click(object sender, RoutedEventArgs e) => Find(forward: true);

    private void FindPrevious_Click(object sender, RoutedEventArgs e) => Find(forward: false);

    private void FindClose_Click(object sender, RoutedEventArgs e) => CloseFind();

    private void ChangeFontSize(double delta)
    {
        Editor.FontSize = Math.Clamp(Editor.FontSize + delta, 8, 48);
        if (ShowsFormatted) _ = ShowCurrentViewAsync();
    }

    private async void Back_Click(object sender, RoutedEventArgs e)
    {
        if (await ConfirmLeaveAsync()) BackRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OpenInApp_Click(object sender, RoutedEventArgs e)
    {
        if (_path is { } path) DefaultApp.Open(path, OwnerWindow);
    }

    private void Wrap_Click(object sender, RoutedEventArgs e) =>
        Editor.TextWrapping = WrapToggle.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;

    private void FontSmaller_Click(object sender, RoutedEventArgs e) => ChangeFontSize(-2);

    private void FontLarger_Click(object sender, RoutedEventArgs e) => ChangeFontSize(2);

    /// <summary>Gives keyboard focus to this screen so its shortcuts work right away.</summary>
    public void FocusContent()
    {
        if (TreePanel.Visibility == Visibility.Visible) Tree.Focus(FocusState.Programmatic);
        else if (RichScroller.Visibility == Visibility.Visible) RichScroller.Focus(FocusState.Programmatic);
        else Editor.Focus(FocusState.Programmatic);
    }

    /// <summary>Hides the toolbar and status bar (and page list) while the window is full screen.</summary>
    public void SetFullScreen(bool on)
    {
        var chrome = on ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = chrome;
        StatusBar.Visibility = chrome;
    }
}
