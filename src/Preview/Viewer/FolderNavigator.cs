namespace Preview.Viewer;

/// <summary>Keeps the sorted list of images in the current folder and the current position.</summary>
public sealed class FolderNavigator
{
    public static readonly string[] Extensions =
    [
        ".jpg", ".jpeg", ".jpe", ".jfif",
        ".png", ".gif", ".bmp", ".dib",
        ".tif", ".tiff", ".webp", ".ico",
        ".jxr", ".wdp", ".heic", ".heif", ".avif",
        .. RawPreview.Extensions,
        .. Psd.Extensions,
    ];

    private static readonly HashSet<string> s_extensions = new(Extensions, StringComparer.OrdinalIgnoreCase);

    private List<string> _files = [];

    public IReadOnlyList<string> Files => _files;

    public int Index { get; private set; } = -1;

    public string? Current => Index >= 0 && Index < _files.Count ? _files[Index] : null;

    public static bool IsSupported(string path) => s_extensions.Contains(Path.GetExtension(path));

    public void OpenFile(string path)
    {
        path = Path.GetFullPath(path);
        _files = Scan(Path.GetDirectoryName(path)!);
        Index = _files.FindIndex(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));
        if (Index < 0)
        {
            // Unknown extension: still try to show the file the user asked for.
            _files.Insert(0, path);
            Index = 0;
        }
    }

    /// <summary>Shows a given list of images, such as the pictures in one folder of an archive.</summary>
    public void OpenList(IReadOnlyList<string> files, int index)
    {
        _files = [.. files];
        Index = _files.Count == 0 ? -1 : Math.Clamp(index, 0, _files.Count - 1);
    }

    public void OpenFolder(string folder)
    {
        _files = Scan(Path.GetFullPath(folder));
        Index = _files.Count > 0 ? 0 : -1;
    }

    public bool MoveTo(int index)
    {
        if (index < 0 || index >= _files.Count) return false;
        Index = index;
        return true;
    }

    /// <summary>Takes a file out of the list (deleted); the position stays on the next one.</summary>
    public void Remove(string path)
    {
        int i = _files.FindIndex(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return;
        _files.RemoveAt(i);
        if (_files.Count == 0) Index = -1;
        else if (i < Index || Index >= _files.Count) Index = Math.Min(Math.Max(0, i < Index ? Index - 1 : Index), _files.Count - 1);
    }

    public string? Peek(int offset)
    {
        int i = Index + offset;
        return i >= 0 && i < _files.Count ? _files[i] : null;
    }

    private static List<string> Scan(string folder)
    {
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder).Where(IsSupported).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            files = [];
        }

        files.Sort(NaturalFileNameComparer.Instance);
        return files;
    }
}
