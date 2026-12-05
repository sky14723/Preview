using Preview.Archives;

namespace Preview.Models;

/// <summary>A row in the archive file list.</summary>
public sealed class ArchiveRow(ArchiveItem item, string glyph, string typeName)
{
    public ArchiveItem Item { get; } = item;

    public string Name => Item.Name;

    public string Glyph { get; } = glyph;

    public string TypeName { get; } = typeName;

    public string SizeText => Item.IsDirectory ? string.Empty : FormatSize(Item.Size);

    public string ModifiedText => Item.Modified is { } m ? m.ToString("yyyy-MM-dd HH:mm") : string.Empty;

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };
}
