using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace Preview.Text;

/// <summary>Read-only text viewer with encoding detection.</summary>
public sealed partial class TextView : UserControl
{
    private string? _path;

    public TextView()
    {
        InitializeComponent();
    }

    public event EventHandler? BackRequested;

    /// <summary>In a separate viewer window the back button closes the window instead.</summary>
    public void UseCloseButton()
    {
        BackGlyph.Glyph = "\uE711";
        BackButton.Label = "닫기";
        ToolTipService.SetToolTip(BackButton, "닫기 (Esc)");
    }

    public string? FilePath => _path;

    public async Task OpenAsync(string path)
    {
        _path = path;
        StatusFile.Text = path;
        StatusNote.Text = StatusEncoding.Text = StatusSize.Text = string.Empty;
        Editor.Text = string.Empty;

        TextContent content;
        try
        {
            content = await TextLoader.LoadAsync(path);
        }
        catch (Exception ex)
        {
            if (_path == path) Editor.Text = $"파일을 열 수 없어요.\n{ex.Message}";
            return;
        }

        if (_path != path) return;
        Editor.Text = content.Text;
        StatusEncoding.Text = content.EncodingName;
        StatusSize.Text = $"{Math.Ceiling(content.FileSize / 1024.0):N0} KB";
        StatusNote.Text = content.Truncated ? $"앞부분 {TextLoader.MaxBytes / (1024 * 1024)}MB만 표시" : string.Empty;
        Editor.Focus(FocusState.Programmatic);
    }

    public void Close()
    {
        _path = null;
        Editor.Text = string.Empty;
    }

    /// <summary>Called by the window for every key press while this screen is showing.</summary>
    public void HandleKey(KeyRoutedEventArgs e)
    {
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case VirtualKey.Escape:
                BackRequested?.Invoke(this, EventArgs.Empty);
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

    private void ChangeFontSize(double delta) => Editor.FontSize = Math.Clamp(Editor.FontSize + delta, 8, 48);

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void Wrap_Click(object sender, RoutedEventArgs e) =>
        Editor.TextWrapping = WrapToggle.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;

    private void FontSmaller_Click(object sender, RoutedEventArgs e) => ChangeFontSize(-2);

    private void FontLarger_Click(object sender, RoutedEventArgs e) => ChangeFontSize(2);

    /// <summary>Gives keyboard focus to this screen so its shortcuts work right away.</summary>
    public void FocusContent() => Editor.Focus(FocusState.Programmatic);

    /// <summary>Hides the toolbar and status bar (and page list) while the window is full screen.</summary>
    public void SetFullScreen(bool on)
    {
        var chrome = on ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = chrome;
        StatusBar.Visibility = chrome;
    }
}
