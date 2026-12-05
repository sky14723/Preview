using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI.Text;
using Block = Markdig.Syntax.Block;
using Inline = Markdig.Syntax.Inlines.Inline;

namespace Preview.Text;

/// <summary>
/// Shows Markdown as a formatted document with native XAML (no browser): headings, paragraphs,
/// bold/italic/strikethrough, code, links, images, lists, task lists, quotes, tables, rules.
/// </summary>
public sealed class MarkdownRenderer
{
    private static readonly MarkdownPipeline s_pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseTaskLists()
        .UseEmphasisExtras()
        .UseAutoLinks()
        .Build();

    private static readonly FontFamily s_mono = new("Cascadia Mono, Consolas, Malgun Gothic");

    private readonly string? _baseFolder;
    private readonly double _fontSize;

    private MarkdownRenderer(string? baseFolder, double fontSize)
    {
        _baseFolder = baseFolder;
        _fontSize = fontSize;
    }

    public static UIElement Render(string markdown, string? baseFolder, double fontSize)
    {
        var document = Markdown.Parse(markdown, s_pipeline);
        var renderer = new MarkdownRenderer(baseFolder, fontSize);
        var panel = new StackPanel { Spacing = 12, MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var block in document) renderer.AddBlock(panel.Children, block, 0);
        return panel;
    }

    private static Brush Resource(string key) => (Brush)Application.Current.Resources[key];

    private void AddBlock(UIElementCollection target, Block block, int depth)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                double[] sizes = [2.0, 1.6, 1.35, 1.15, 1.0, 0.9];
                var text = NewText(_fontSize * sizes[Math.Clamp(heading.Level, 1, 6) - 1]);
                text.FontWeight = FontWeights.SemiBold;
                text.Margin = new Thickness(0, heading.Level <= 2 ? 8 : 4, 0, 0);
                AddInlines(text, heading.Inline);
                target.Add(text);
                if (heading.Level <= 2)
                {
                    target.Add(new Border { Height = 1, Background = Resource("DividerStrokeColorDefaultBrush"), Margin = new Thickness(0, -6, 0, 0) });
                }

                break;
            }

            case ParagraphBlock paragraph:
            {
                var text = NewText(_fontSize);
                AddInlines(text, paragraph.Inline);
                target.Add(text);
                break;
            }

            case CodeBlock:
            {
                var leaf = (LeafBlock)block;
                var code = new TextBlock
                {
                    Text = leaf.Lines.ToString().TrimEnd('\n', '\r'),
                    FontFamily = s_mono,
                    FontSize = _fontSize * 0.9,
                    IsTextSelectionEnabled = true,
                    TextWrapping = TextWrapping.NoWrap,
                };
                target.Add(new Border
                {
                    Background = Resource("CardBackgroundFillColorSecondaryBrush"),
                    BorderBrush = Resource("CardStrokeColorDefaultBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(14, 10, 14, 10),
                    Child = new ScrollViewer
                    {
                        Content = code,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        HorizontalScrollMode = ScrollMode.Enabled,
                        VerticalScrollMode = ScrollMode.Disabled,
                    },
                });
                break;
            }

            case QuoteBlock quote:
            {
                var inner = new StackPanel { Spacing = 8 };
                foreach (var child in quote) AddBlock(inner.Children, child, depth);
                target.Add(new Border
                {
                    BorderBrush = Resource("AccentFillColorDefaultBrush"),
                    BorderThickness = new Thickness(4, 0, 0, 0),
                    Padding = new Thickness(14, 2, 0, 2),
                    Opacity = 0.85,
                    Child = inner,
                });
                break;
            }

            case ListBlock list:
                AddList(target, list, depth);
                break;

            case ThematicBreakBlock:
                target.Add(new Border { Height = 1, Background = Resource("DividerStrokeColorDefaultBrush"), Margin = new Thickness(0, 6, 0, 6) });
                break;

            case Table table:
                target.Add(BuildTable(table));
                break;

            case HtmlBlock html:
            {
                // Raw HTML isn't rendered; show it as code so nothing is lost.
                var text = NewText(_fontSize * 0.9);
                text.FontFamily = s_mono;
                text.Opacity = 0.7;
                ((Paragraph)text.Blocks[0]).Inlines.Add(new Run { Text = html.Lines.ToString().Trim() });
                target.Add(text);
                break;
            }

            case ContainerBlock container:
                foreach (var child in container) AddBlock(target, child, depth);
                break;

            case LeafBlock leafBlock when leafBlock.Inline is not null:
            {
                var text = NewText(_fontSize);
                AddInlines(text, leafBlock.Inline);
                target.Add(text);
                break;
            }
        }
    }

    private void AddList(UIElementCollection target, ListBlock list, int depth)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(depth == 0 ? 4 : 0, 0, 0, 0) };
        int number = list.IsOrdered && int.TryParse(list.OrderedStart, out int start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            string bullet = list.IsOrdered ? $"{number++}." : depth switch { 0 => "•", 1 => "◦", _ => "▪" };

            // Task list items ("- [ ] 할 일") show a check box instead of a bullet.
            var task = item.Descendants<TaskList>().FirstOrDefault();
            if (task is not null) bullet = task.Checked ? "☑" : "☐";

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(list.IsOrdered ? 28 : 18) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = bullet, FontSize = _fontSize, HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0.8 });

            var body = new StackPanel { Spacing = 6 };
            foreach (var child in item)
            {
                if (child is ListBlock nested) AddList(body.Children, nested, depth + 1);
                else AddBlock(body.Children, child, depth + 1);
            }

            Grid.SetColumn(body, 1);
            row.Children.Add(body);
            panel.Children.Add(row);
        }

        target.Add(panel);
    }

    private UIElement BuildTable(Table table)
    {
        var grid = new Grid();
        int columns = table.ColumnDefinitions.Count;
        foreach (var row in table.OfType<TableRow>()) columns = Math.Max(columns, row.Count);
        for (int c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        int r = 0;
        foreach (var row in table.OfType<TableRow>())
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int c = 0;
            foreach (var cell in row.OfType<TableCell>())
            {
                var text = NewText(_fontSize * 0.95);
                if (row.IsHeader) text.FontWeight = FontWeights.SemiBold;
                foreach (var child in cell)
                {
                    if (child is LeafBlock leaf && leaf.Inline is not null) AddInlines(text, leaf.Inline);
                }

                if (c < table.ColumnDefinitions.Count)
                {
                    text.TextAlignment = table.ColumnDefinitions[c].Alignment switch
                    {
                        TableColumnAlign.Center => TextAlignment.Center,
                        TableColumnAlign.Right => TextAlignment.Right,
                        _ => TextAlignment.Left,
                    };
                }

                var border = new Border
                {
                    Padding = new Thickness(10, 6, 10, 6),
                    BorderBrush = Resource("DividerStrokeColorDefaultBrush"),
                    BorderThickness = new Thickness(c == 0 ? 1 : 0, r == 0 ? 1 : 0, 1, 1),
                    Background = row.IsHeader ? Resource("CardBackgroundFillColorSecondaryBrush") : null,
                    Child = text,
                };
                Grid.SetRow(border, r);
                Grid.SetColumn(border, c);
                grid.Children.Add(border);
                c++;
            }

            r++;
        }

        return new ScrollViewer
        {
            Content = grid,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollMode = ScrollMode.Disabled,
        };
    }

    private static RichTextBlock NewText(double size)
    {
        var text = new RichTextBlock { FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, LineHeight = size * 1.5 };
        text.Blocks.Add(new Paragraph());
        return text;
    }

    private void AddInlines(RichTextBlock text, ContainerInline? container)
    {
        if (container is null) return;
        var paragraph = (Paragraph)text.Blocks[0];
        foreach (var inline in container) AddInline(paragraph.Inlines, inline, text.FontSize);
    }

    private void AddInline(InlineCollection target, Inline inline, double size)
    {
        switch (inline)
        {
            case LiteralInline literal:
                target.Add(new Run { Text = literal.Content.ToString() });
                break;

            case CodeInline code:
                target.Add(new Run { Text = code.Content, FontFamily = s_mono, Foreground = Resource("AccentTextFillColorPrimaryBrush") });
                break;

            case LineBreakInline lineBreak:
                if (lineBreak.IsHard) target.Add(new LineBreak());
                else target.Add(new Run { Text = " " });
                break;

            case EmphasisInline emphasis:
            {
                Span span = emphasis.DelimiterChar switch
                {
                    '~' when emphasis.DelimiterCount >= 2 => new Span { TextDecorations = TextDecorations.Strikethrough },
                    '+' => new Underline(),
                    '=' => new Span { Foreground = Resource("AccentTextFillColorPrimaryBrush") },
                    _ when emphasis.DelimiterCount >= 2 => new Bold(),
                    _ => new Italic(),
                };
                foreach (var child in emphasis) AddInline(span.Inlines, child, size);
                target.Add(span);
                break;
            }

            case LinkInline { IsImage: true } image:
                if (LoadImage(image.Url) is { } source)
                {
                    var picture = new Image { Source = source, Stretch = Stretch.Uniform, MaxWidth = 860, MaxHeight = 640 };
                    ToolTipService.SetToolTip(picture, image.Title ?? image.Url);
                    target.Add(new InlineUIContainer { Child = picture });
                }
                else
                {
                    target.Add(new Run { Text = $"[그림: {image.Url}]", Foreground = Resource("TextFillColorSecondaryBrush") });
                }

                break;

            case LinkInline link:
            {
                var hyperlink = new Hyperlink();
                if (ResolveLink(link.Url) is { } uri) hyperlink.NavigateUri = uri;
                foreach (var child in link) AddInline(hyperlink.Inlines, child, size);
                if (hyperlink.Inlines.Count == 0) hyperlink.Inlines.Add(new Run { Text = link.Url });
                target.Add(hyperlink);
                break;
            }

            case AutolinkInline auto:
            {
                var hyperlink = new Hyperlink();
                if (ResolveLink(auto.IsEmail ? "mailto:" + auto.Url : auto.Url) is { } uri) hyperlink.NavigateUri = uri;
                hyperlink.Inlines.Add(new Run { Text = auto.Url });
                target.Add(hyperlink);
                break;
            }

            case HtmlInline html:
                if (html.Tag.StartsWith("<br", StringComparison.OrdinalIgnoreCase)) target.Add(new LineBreak());
                break;

            case TaskList:
                break; // drawn as the list bullet

            case ContainerInline container:
                foreach (var child in container) AddInline(target, child, size);
                break;
        }
    }

    private Uri? ResolveLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https" or "mailto") return absolute;
        if (_baseFolder is not null && !url.StartsWith('#'))
        {
            string local = Path.GetFullPath(Path.Combine(_baseFolder, Uri.UnescapeDataString(url.Split('#')[0])));
            if (File.Exists(local) || Directory.Exists(local)) return new Uri(local);
        }

        return null;
    }

    private ImageSource? LoadImage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
            {
                return url.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? new SvgImageSource(absolute) : new BitmapImage(absolute);
            }

            if (_baseFolder is null) return null;
            string local = Path.GetFullPath(Path.Combine(_baseFolder, Uri.UnescapeDataString(url)));
            if (!File.Exists(local)) return null;
            var uri = new Uri(local);
            return local.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ? new SvgImageSource(uri) : new BitmapImage(uri);
        }
        catch
        {
            return null;
        }
    }
}
