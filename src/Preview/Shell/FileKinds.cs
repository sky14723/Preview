using Preview.Documents;
using Preview.Media;
using Preview.Viewer;

namespace Preview.Shell;

public enum FileKind { Other, Image, Pdf, Text, Document, Media, Archive }

/// <summary>Decides which built-in viewer handles a file.</summary>
public static class FileKinds
{
    public static readonly string[] PdfExtensions = [".pdf"];

    public static readonly string[] TextExtensions =
    [
        ".txt", ".log", ".md", ".markdown", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".toml",
        ".ini", ".cfg", ".conf", ".properties", ".env", ".reg", ".srt", ".sql",
        ".html", ".htm", ".css", ".js", ".ts", ".jsx", ".tsx",
        ".c", ".h", ".cpp", ".hpp", ".cc", ".cs", ".java", ".kt", ".py", ".go", ".rs", ".swift", ".php", ".rb",
        ".sh", ".bat", ".cmd", ".ps1", ".xaml", ".csproj", ".sln", ".gitignore",
    ];

    /// <summary>Text types offered in "Open with" (code files are left to editors).</summary>
    public static readonly string[] TextAssociationExtensions = [".txt", ".log", ".md", ".csv", ".json", ".xml", ".ini"];

    private static readonly HashSet<string> s_pdf = new(PdfExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> s_text = new(TextExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> s_media = new([.. MediaView.VideoExtensions, .. MediaView.AudioExtensions, .. MediaView.FfmpegOnlyExtensions], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> s_documents = new(DocumentView.Extensions, StringComparer.OrdinalIgnoreCase);

    public static FileKind Get(string path)
    {
        if (FolderNavigator.IsSupported(path)) return FileKind.Image;
        string ext = Path.GetExtension(path);
        if (s_pdf.Contains(ext)) return FileKind.Pdf;
        if (s_text.Contains(ext)) return FileKind.Text;
        if (s_documents.Contains(ext)) return FileKind.Document;
        if (s_media.Contains(ext)) return FileKind.Media;
        if (Archives.ArchiveStore.IsArchive(path)) return FileKind.Archive;
        return FileKind.Other;
    }

    public static bool IsPreviewable(string path) => Get(path) != FileKind.Other;
}
