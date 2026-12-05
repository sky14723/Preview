using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Preview.Models;

namespace Preview.Browser;

/// <summary>Icon and name of a folder in the tree; reads its folder from the tree node it's shown for.</summary>
public sealed partial class FolderTreeItem : StackPanel
{
    private readonly FontIcon _icon = new() { FontSize = 14 };
    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis };

    public FolderTreeItem()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 8;
        Children.Add(_icon);
        Children.Add(_name);
        DataContextChanged += (_, args) =>
        {
            var folder = args.NewValue switch
            {
                TreeViewNode n => n.Content as FolderNode,
                FolderNode f => f,
                _ => null,
            };
            _icon.Glyph = folder?.Glyph ?? string.Empty;
            _name.Text = folder?.Name ?? string.Empty;
        };
    }
}
