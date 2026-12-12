using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using Preview.Viewer;

namespace Preview;

/// <summary>
/// "나란히 비교": a fixed picture on the left and the current one on the right, at the same zoom and
/// position. Moving to other pictures (←/→, thumbnails) changes the right side, handy for picking the
/// best of several shots or checking an edit against the original.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The picture kept on the left, or null when not comparing.</summary>
    private string? _compareWith;

    private void SyncCompareMenu()
    {
        CompareItem.IsChecked = _compareWith is not null;
        CompareEndItem.IsEnabled = _compareWith is not null;
        CompareButton.Label = _compareWith is null ? "비교" : "비교 중";
    }

    /// <summary>C: starts comparing with this picture on the left (and the next one on the right), or stops.</summary>
    private void ToggleCompare()
    {
        if (_compareWith is not null)
        {
            EndCompare();
            return;
        }

        if (_nav.Current is not { } path) return;
        _compareWith = path;
        SyncCompareMenu();
        if (_nav.Peek(1) is not null) Go(1); else if (_nav.Peek(-1) is not null) Go(-1); else _ = ShowCurrentAsync();
    }

    private void EndCompare()
    {
        if (_compareWith is null) return;
        _compareWith = null;
        SyncCompareMenu();
        if (_nav.Current is not null) _ = ShowCurrentAsync();
    }

    private async Task PickCompareAsync()
    {
        var picker = new FileOpenPicker(AppWindow.Id) { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        foreach (string ext in FolderNavigator.Extensions) picker.FileTypeFilter.Add(ext);
        var result = await picker.PickSingleFileAsync();
        if (result is null || _nav.Current is null) return;
        _compareWith = result.Path;
        SyncCompareMenu();
        await ShowCurrentAsync();
    }

    // The menu item flips its own check mark; ToggleCompare sets it back to the real state.
    private void Compare_Click(object sender, RoutedEventArgs e) => ToggleCompare();

    private void ComparePick_Click(object sender, RoutedEventArgs e) => _ = PickCompareAsync();

    private async void RecognizeText_Click(object sender, RoutedEventArgs e)
    {
        if (_nav.Current is not { } path || Root.XamlRoot is null) return;
        await Imaging.TextRecognition.ShowAsync(Root.XamlRoot, Path.GetFileName(path), () => Imaging.TextRecognition.FromFileAsync(path));
    }

    private void CompareEnd_Click(object sender, RoutedEventArgs e) => EndCompare();

    /// <summary>The left picture for the compare view, or null when not comparing (or it can't be read).</summary>
    private async Task<LoadedImage?> CompareLeftAsync()
    {
        if (_compareWith is not { } left) return null;
        try
        {
            return await _cache.Get(left);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"compare {left}: {ex.Message}");
            return null;
        }
    }
}
