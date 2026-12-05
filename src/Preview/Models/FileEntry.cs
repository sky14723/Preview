using System.ComponentModel;
using Microsoft.UI.Xaml.Media;

namespace Preview.Models;

/// <summary>A file or folder shown in the browser's right-hand list.</summary>
public sealed partial class FileEntry : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;

    public required string FullPath { get; init; }

    public required string Name { get; init; }

    public bool IsFolder { get; init; }

    public DateTime Modified { get; init; }

    public long Size { get; init; }

    public string TypeName { get; init; } = string.Empty;

    public string ModifiedText => Modified.ToString("yyyy-MM-dd HH:mm");

    public string SizeText => IsFolder ? string.Empty : $"{Math.Ceiling(Size / 1024.0):N0} KB";

    public string ModifiedLabel => $"수정한 날짜: {ModifiedText}";

    public string SizeLabel => IsFolder ? string.Empty : $"크기: {SizeText}";

    public bool IsLoading { get; set; }

    /// <summary>Size of the thumbnail currently loaded (0 = none), so a bigger view can ask for a sharper one.</summary>
    public uint ThumbnailSize { get; set; }

    public ViewLayout Layout => ViewLayout.Current;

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

    public static FileEntry ForFolder(DirectoryInfo dir) => new()
    {
        FullPath = dir.FullName,
        Name = dir.Name,
        IsFolder = true,
        Modified = dir.LastWriteTime,
        TypeName = "파일 폴더",
    };

    public static FileEntry ForFile(FileInfo file) => new()
    {
        FullPath = file.FullName,
        Name = file.Name,
        Modified = file.LastWriteTime,
        Size = file.Length,
        TypeName = string.IsNullOrEmpty(file.Extension) ? "파일" : $"{file.Extension[1..].ToUpperInvariant()} 파일",
    };
}
