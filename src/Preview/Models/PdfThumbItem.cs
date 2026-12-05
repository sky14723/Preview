using System.ComponentModel;
using Microsoft.UI.Xaml.Media;

namespace Preview.Models;

/// <summary>A small page picture in the PDF page list on the left.</summary>
public sealed partial class PdfThumbItem(int index, double width, double height) : INotifyPropertyChanged
{
    private ImageSource? _image;

    public int Index { get; } = index;

    public string Label { get; } = (index + 1).ToString();

    public double Width { get; } = width;

    public double Height { get; } = height;

    public bool IsLoading { get; set; }

    public int Version { get; set; }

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

    public event PropertyChangedEventHandler? PropertyChanged;
}
