using System.ComponentModel;

namespace Preview.Models;

/// <summary>Sizes shared by every item in the browser list, so icon size changes (Alt/Ctrl + wheel) apply live.</summary>
public sealed partial class ViewLayout : INotifyPropertyChanged
{
    public static ViewLayout Current { get; } = new();

    public const double MinIconSize = 32;
    public const double MaxIconSize = 256;

    private double _iconSize = 96;
    private double _rowWidth = 240;

    public event PropertyChangedEventHandler? PropertyChanged;

    public double IconSize
    {
        get => _iconSize;
        set
        {
            value = Math.Clamp(value, MinIconSize, MaxIconSize);
            if (_iconSize == value) return;
            _iconSize = value;
            Raise(nameof(IconSize));
            Raise(nameof(ItemWidth));
        }
    }

    /// <summary>Width of one cell in the icon views.</summary>
    public double ItemWidth => Math.Max(80, _iconSize + 20);

    /// <summary>Width of one cell in the "작은 아이콘" and "목록" views.</summary>
    public double RowWidth
    {
        get => _rowWidth;
        set
        {
            if (_rowWidth == value) return;
            _rowWidth = value;
            Raise(nameof(RowWidth));
        }
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
