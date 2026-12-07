using Microsoft.UI.Xaml;
using Microsoft.Win32;
using Preview.Viewer;

namespace Preview;

/// <summary>
/// Two-page view for comics and scanned books: two pictures side by side, optionally right to left
/// (Japanese comics) and with the cover on its own. Wide pictures (spreads) are shown alone.
/// </summary>
public sealed partial class MainWindow
{
    private const string ViewerSettingsKey = @"Software\Preview\Viewer";

    private bool _spread;
    private bool _spreadRightToLeft;
    private bool _spreadCoverAlone = true;
    private int _shownPages = 1;

    private void LoadSpreadSettings()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ViewerSettingsKey);
            _spread = key?.GetValue("Spread") is int s && s != 0;
            _spreadRightToLeft = key?.GetValue("SpreadRightToLeft") is int r && r != 0;
            _spreadCoverAlone = key?.GetValue("SpreadCoverAlone") is not int c || c != 0;
        }
        catch
        {
        }

        SyncSpreadMenu();
    }

    private void SaveSpreadSettings()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ViewerSettingsKey);
            key.SetValue("Spread", _spread ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("SpreadRightToLeft", _spreadRightToLeft ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("SpreadCoverAlone", _spreadCoverAlone ? 1 : 0, RegistryValueKind.DWord);
        }
        catch
        {
        }
    }

    private void SyncSpreadMenu()
    {
        SpreadItem.IsChecked = _spread;
        SpreadRightToLeftItem.IsChecked = _spreadRightToLeft;
        SpreadCoverItem.IsChecked = _spreadCoverAlone;
        SpreadButton.Label = _spread ? (_spreadRightToLeft ? "두 쪽 (←)" : "두 쪽") : "한 쪽";
    }

    private void ToggleSpread()
    {
        _spread = !_spread;
        SpreadChanged();
    }

    private void SpreadChanged()
    {
        SaveSpreadSettings();
        SyncSpreadMenu();
        if (_nav.Current is not null) _ = ShowCurrentAsync();
    }

    private void Spread_Click(object sender, RoutedEventArgs e)
    {
        _spread = SpreadItem.IsChecked;
        SpreadChanged();
    }

    private void SpreadRightToLeft_Click(object sender, RoutedEventArgs e)
    {
        _spreadRightToLeft = SpreadRightToLeftItem.IsChecked;
        if (_spreadRightToLeft) _spread = true;
        SpreadChanged();
    }

    private void SpreadCover_Click(object sender, RoutedEventArgs e)
    {
        _spreadCoverAlone = SpreadCoverItem.IsChecked;
        if (_spread) SpreadChanged(); else SaveSpreadSettings();
    }

    /// <summary>The page shown next to the current one, or null when it stands alone.</summary>
    private async Task<LoadedImage?> SpreadPartnerAsync(LoadedImage image)
    {
        if (!_spread || _slideshow is not null || _nav.Index < 0) return null;
        if (_spreadCoverAlone && _nav.Index == 0) return null;
        if (IsWide(image) || _nav.Peek(1) is not { } next) return null;
        try
        {
            var other = await _cache.Get(next);
            return IsWide(other) ? null : other;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsWide(LoadedImage image) => image.PixelWidth > image.PixelHeight;

    /// <summary>Where the spread before the current one starts.</summary>
    private int PreviousSpreadIndex()
    {
        int index = _nav.Index;
        if (index <= 0) return 0;
        int target = index - 1;
        bool pairStart = target - 1 >= 0 && !(_spreadCoverAlone && target - 1 == 0);
        return pairStart ? target - 1 : target;
    }

    /// <summary>Left and right arrows follow the reading direction in right-to-left two-page view.</summary>
    private int ArrowStep(bool right) => _spread && _spreadRightToLeft ? (right ? -1 : 1) : (right ? 1 : -1);
}
