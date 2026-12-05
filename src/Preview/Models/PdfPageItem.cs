using System.ComponentModel;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Preview.Models;

/// <summary>One page placeholder in the PDF view. The image is rendered only while the page is on screen.</summary>
public sealed partial class PdfPageItem : INotifyPropertyChanged
{
    private double _width;
    private double _height;
    private ImageSource? _image;

    public PdfPageItem(int index, Size pointSize)
    {
        Index = index;
        PointSize = pointSize;
    }

    public int Index { get; }

    /// <summary>Page size in points.</summary>
    public Size PointSize { get; }

    public double Width { get => _width; set => Set(ref _width, value, nameof(Width)); }

    public double Height { get => _height; set => Set(ref _height, value, nameof(Height)); }

    public ImageSource? Image
    {
        get => _image;
        set
        {
            if (!ReferenceEquals(_image, value))
            {
                _image = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Image)));
            }
        }
    }

    /// <summary>Scale the current image was rendered at (0 = none).</summary>
    public double RenderedScale { get; set; }

    public int RenderVersion { get; set; }

    public List<Rect>? Highlights { get; set; }

    public IReadOnlyList<Rect>? Current { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref double field, double value, string name)
    {
        if (field != value)
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
