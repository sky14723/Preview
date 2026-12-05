using System.Collections.ObjectModel;
using System.ComponentModel;

namespace Preview.Models;

/// <summary>A folder in the left-hand tree. Subfolders are read only when the node is expanded.</summary>
public sealed partial class FolderNode : INotifyPropertyChanged
{
    public const string FolderGlyph = "";

    private bool _hasUnrealizedChildren = true;
    private bool _loaded;

    public FolderNode(string name, string path, string glyph = FolderGlyph)
    {
        Name = name;
        FullPath = path;
        Glyph = glyph;
    }

    public string Name { get; }

    public string FullPath { get; }

    public string Glyph { get; }

    public ObservableCollection<FolderNode> Children { get; } = [];

    public bool HasUnrealizedChildren
    {
        get => _hasUnrealizedChildren;
        private set
        {
            if (_hasUnrealizedChildren != value)
            {
                _hasUnrealizedChildren = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasUnrealizedChildren)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public async Task LoadChildrenAsync()
    {
        if (_loaded) return;
        _loaded = true;

        string path = FullPath;
        var folders = await Task.Run(() => ListSubfolders(path));
        foreach (var folder in folders)
        {
            Children.Add(new FolderNode(Path.GetFileName(folder), folder));
        }

        HasUnrealizedChildren = false;
    }

    /// <summary>True while the tree is reading this folder's subfolders.</summary>
    public bool IsLoading { get; set; }

    /// <summary>Subfolders as new nodes, read on a background thread.</summary>
    public async Task<List<FolderNode>> ListSubfoldersAsync()
    {
        string path = FullPath;
        var folders = await Task.Run(() => ListSubfolders(path));
        return folders.Select(f => new FolderNode(Path.GetFileName(f), f)).ToList();
    }

    private static List<string> ListSubfolders(string path)
    {
        try
        {
            var options = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
                IgnoreInaccessible = true,
            };
            var list = Directory.EnumerateDirectories(path, "*", options).ToList();
            list.Sort(NaturalFileNameComparer.Instance);
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
