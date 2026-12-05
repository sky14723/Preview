using System.ComponentModel;
using Microsoft.UI.Xaml.Media;

namespace Preview.Models;

/// <summary>One entry in the thumbnail strip. The thumbnail is loaded lazily and released when scrolled away.</summary>
public sealed partial class ThumbItem : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;

    public ThumbItem(string path)
    {
        FilePath = path;
        Name = System.IO.Path.GetFileName(path);
    }

    public string FilePath { get; }

    public string Name { get; }

    public bool IsLoading { get; set; }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (!ReferenceEquals(_thumbnail, value))
            {
                _thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
