using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace Preview.Text;

/// <summary>
/// "구조 보기": JSON and XML as a tree. Each level opens and closes with +/-; children are made only
/// when a level is opened, and long lists come in parts so big files stay quick.
/// </summary>
public sealed partial class TextView
{
    private const string TextSettingsKey = @"Software\Preview\Text";
    private const int TreeBatch = 500;
    private const int ExpandAllLimit = 20_000;
    private const int MaxLabel = 300;

    private JsonDocument? _treeJson;
    private XDocument? _treeXml;
    private string? _treeSource;
    private readonly Dictionary<TreeViewNode, StructItem> _treeItems = [];

    private sealed class StructItem
    {
        public string Label = string.Empty;
        public string Path = string.Empty;
        public bool HasChildren;
        public JsonElement Json;
        public bool IsJsonItem;
        public XObject? Xml;

        /// <summary>For the "더 보기" line: whose children continue, and from where.</summary>
        public StructItem? MoreOf;
        public int MoreFrom;
    }

    private bool ShowsTree => ShowsFormatted && _kind == Kind.Code && TreeToggle.IsChecked == true;

    private static bool TreePreferred
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(TextSettingsKey);
                return key?.GetValue("TreeView") is int v && v != 0;
            }
            catch
            {
                return false;
            }
        }
        set
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(TextSettingsKey);
                key.SetValue("TreeView", value ? 1 : 0, RegistryValueKind.DWord);
            }
            catch
            {
            }
        }
    }

    private void ResetTree()
    {
        Tree.RootNodes.Clear();
        _treeItems.Clear();
        _treeJson?.Dispose();
        _treeJson = null;
        _treeXml = null;
        _treeSource = null;
        TreePathText.Text = string.Empty;
    }

    private async void Tree_Click(object sender, RoutedEventArgs e)
    {
        bool on = TreeToggle.IsChecked == true;
        TreePreferred = on;
        if (on && SourceToggle.IsChecked == true)
        {
            SourceToggle.IsChecked = false;
            if (_content is not null && !_editing) SetEditorText(_content.Text);
        }

        await ShowCurrentViewAsync();
    }

    private void ToggleTree()
    {
        if (TreeToggle.Visibility != Visibility.Visible || !TreeToggle.IsEnabled) return;
        TreeToggle.IsChecked = TreeToggle.IsChecked != true;
        Tree_Click(TreeToggle, new RoutedEventArgs());
    }

    /// <summary>Shows the tree. False when the file doesn't parse (the caller shows the text instead).</summary>
    private async Task<bool> ShowTreeAsync(int token)
    {
        if (_content is null || _path is null) return false;
        string text = _content.Text;
        if (!ReferenceEquals(_treeSource, text))
        {
            ResetTree();
            bool json = CodeFormatter.IsJson(_path);
            var (doc, xml, error) = await Task.Run(() => Parse(text, json));
            if (token != _renderToken)
            {
                doc?.Dispose();
                return true;
            }

            if (error is not null)
            {
                StatusNote.Text = "형식 오류가 있어 구조로 보여줄 수 없어요";
                Diagnostics.Write($"tree view: {error}");
                return false;
            }

            _treeJson = doc;
            _treeXml = xml;
            _treeSource = text;
            var root = doc is not null ? JsonRoot(doc.RootElement) : XmlRoot(xml!);
            var tops = root.HasChildren ? Children(root).ToList() : new List<StructItem> { root };
            AddNodes(Tree.RootNodes, root, tops, 0, tops.Count);
            if (Tree.RootNodes.Count == 1) Expand(Tree.RootNodes[0]);
        }

        Tree.FontSize = Editor.FontSize;
        Editor.Visibility = Visibility.Collapsed;
        RichScroller.Visibility = Visibility.Collapsed;
        TreePanel.Visibility = Visibility.Visible;
        return true;
    }

    private static (JsonDocument? Json, XDocument? Xml, string? Error) Parse(string text, bool json)
    {
        try
        {
            if (json)
            {
                var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 512 };
                return (JsonDocument.Parse(text, options), null, null);
            }

            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = true };
            using var reader = XmlReader.Create(new StringReader(text), settings);
            return (null, XDocument.Load(reader, LoadOptions.None), null);
        }
        catch (Exception ex)
        {
            return (null, null, ex.Message);
        }
    }

    // ---- Tree nodes ------------------------------------------------------------

    private void AddNodes(IList<TreeViewNode> target, StructItem parent, IReadOnlyList<StructItem> items, int from, int total)
    {
        int end = Math.Min(items.Count, from + TreeBatch);
        for (int i = from; i < end; i++) target.Add(MakeNode(items[i]));
        if (end < total)
        {
            var more = new StructItem { Label = $"… 나머지 {total - end:N0}개 더 보기", Path = parent.Path, MoreOf = parent, MoreFrom = end };
            target.Add(MakeNode(more));
        }
    }

    private TreeViewNode MakeNode(StructItem item)
    {
        var node = new TreeViewNode { Content = item.Label, HasUnrealizedChildren = item.HasChildren };
        _treeItems[node] = item;
        return node;
    }

    /// <summary>Makes the children of a level the first time it opens.</summary>
    private void Realize(TreeViewNode node)
    {
        if (!node.HasUnrealizedChildren || !_treeItems.TryGetValue(node, out var item)) return;
        node.HasUnrealizedChildren = false;
        var children = Children(item).ToList();
        AddNodes(node.Children, item, children, 0, children.Count);
    }

    private void Expand(TreeViewNode node)
    {
        Realize(node);
        node.IsExpanded = true;
    }

    private void Tree_Expanding(TreeView sender, TreeViewExpandingEventArgs args) => Realize(args.Node);

    private void Tree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is not TreeViewNode node || !_treeItems.TryGetValue(node, out var item)) return;
        if (item.MoreOf is { } owner)
        {
            // "더 보기": replace the line with the next part of the list.
            var list = Tree.RootNodes.Contains(node) ? Tree.RootNodes : node.Parent!.Children;
            int at = list.IndexOf(node);
            list.Remove(node);
            _treeItems.Remove(node);
            var children = Children(owner).ToList();
            var added = new List<TreeViewNode>();
            AddNodes(added, owner, children, item.MoreFrom, children.Count);
            foreach (var n in added) list.Insert(at++, n);
            args.Handled = true;
            return;
        }

        TreePathText.Text = item.Path;
    }

    private StructItem? SelectedItem() =>
        Tree.SelectedNode is { } node && _treeItems.TryGetValue(node, out var item) && item.MoreOf is null ? item : null;

    private void TreeExpandAll_Click(object sender, RoutedEventArgs e)
    {
        // Opens levels breadth first so a huge file still shows its upper levels fully.
        var queue = new Queue<TreeViewNode>(Tree.RootNodes);
        int opened = 0;
        while (queue.Count > 0 && opened < ExpandAllLimit)
        {
            var node = queue.Dequeue();
            if (!node.HasUnrealizedChildren && node.Children.Count == 0) continue;
            Expand(node);
            opened += node.Children.Count;
            foreach (var child in node.Children) queue.Enqueue(child);
        }

        if (queue.Count > 0) StatusNote.Text = "항목이 많아 일부 단계만 펼쳤어요";
    }

    private void TreeCollapseAll_Click(object sender, RoutedEventArgs e)
    {
        var stack = new Stack<TreeViewNode>(Tree.RootNodes);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            node.IsExpanded = false;
            foreach (var child in node.Children) stack.Push(child);
        }

        if (Tree.RootNodes.Count == 1) Tree.RootNodes[0].IsExpanded = true;
    }

    private void TreeCopy_Click(object sender, RoutedEventArgs e) => CopySelected(path: false);

    private void TreeCopyPath_Click(object sender, RoutedEventArgs e) => CopySelected(path: true);

    private void CopySelected(bool path)
    {
        if (SelectedItem() is not { } item)
        {
            StatusNote.Text = "복사할 항목을 먼저 골라 주세요";
            return;
        }

        string text;
        try
        {
            text = path ? item.Path : CopyText(item);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"tree copy: {ex.Message}");
            return;
        }

        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
        StatusNote.Text = path ? "경로를 복사했어요" : "내용을 복사했어요";
    }

    private void Tree_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (ctrl && e.Key == VirtualKey.C)
        {
            CopySelected(path: false);
            e.Handled = true;
        }
    }

    private void Tree_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        DependencyObject? element = e.OriginalSource as DependencyObject;
        while (element is not null and not TreeViewItem) element = VisualTreeHelper.GetParent(element);
        if (element is not TreeViewItem container || Tree.NodeFromContainer(container) is not { } node) return;
        if (!_treeItems.TryGetValue(node, out var item) || item.MoreOf is not null) return;
        Tree.SelectedNode = node;
        TreePathText.Text = item.Path;

        var menu = new MenuFlyout();
        var copy = new MenuFlyoutItem { Text = "내용 복사", Icon = new FontIcon { Glyph = "" } };
        copy.Click += (_, _) => CopySelected(path: false);
        var copyPath = new MenuFlyoutItem { Text = "경로 복사", Icon = new FontIcon { Glyph = "" } };
        copyPath.Click += (_, _) => CopySelected(path: true);
        menu.Items.Add(copy);
        menu.Items.Add(copyPath);
        if (item.HasChildren)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var open = new MenuFlyoutItem { Text = "이 아래 모두 펼치기" };
            open.Click += (_, _) =>
            {
                var queue = new Queue<TreeViewNode>(new[] { node });
                int opened = 0;
                while (queue.Count > 0 && opened < ExpandAllLimit)
                {
                    var n = queue.Dequeue();
                    if (!n.HasUnrealizedChildren && n.Children.Count == 0) continue;
                    Expand(n);
                    opened += n.Children.Count;
                    foreach (var child in n.Children) queue.Enqueue(child);
                }
            };
            var close = new MenuFlyoutItem { Text = "이 아래 모두 접기" };
            close.Click += (_, _) =>
            {
                var stack = new Stack<TreeViewNode>(new[] { node });
                while (stack.Count > 0)
                {
                    var n = stack.Pop();
                    n.IsExpanded = false;
                    foreach (var child in n.Children) stack.Push(child);
                }
            };
            menu.Items.Add(open);
            menu.Items.Add(close);
        }

        menu.ShowAt(container, e.GetPosition(container));
        e.Handled = true;
    }

    // ---- JSON ------------------------------------------------------------------

    private static StructItem JsonRoot(JsonElement root) => JsonItem(root, null, "$");

    private static StructItem JsonItem(JsonElement value, string? key, string path)
    {
        string prefix = key is null ? string.Empty : key;
        string label = value.ValueKind switch
        {
            JsonValueKind.Object => $"{prefix}{(key is null ? "" : " ")}{{{CountProperties(value):N0}}}",
            JsonValueKind.Array => $"{prefix}{(key is null ? "" : " ")}[{value.GetArrayLength():N0}]",
            JsonValueKind.String => $"{prefix}{(key is null ? "" : ": ")}\"{OneLine(value.GetString() ?? string.Empty)}\"",
            _ => $"{prefix}{(key is null ? "" : ": ")}{value.GetRawText()}",
        };
        bool container = value.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
        bool hasChildren = value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().Any(),
            JsonValueKind.Array => value.GetArrayLength() > 0,
            _ => false,
        };
        return new StructItem { Label = Trim(label), Path = path, Json = value, IsJsonItem = true, HasChildren = container && hasChildren };
    }

    private static int CountProperties(JsonElement value)
    {
        int n = 0;
        foreach (var _ in value.EnumerateObject()) n++;
        return n;
    }

    private static IEnumerable<StructItem> JsonChildren(StructItem item)
    {
        var value = item.Json;
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in value.EnumerateObject())
            {
                string path = IsIdentifier(p.Name) ? $"{item.Path}.{p.Name}" : $"{item.Path}[{JsonSerializerString(p.Name)}]";
                yield return JsonItem(p.Value, p.Name, path);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var v in value.EnumerateArray())
            {
                yield return JsonItem(v, $"[{i}]", $"{item.Path}[{i}]");
                i++;
            }
        }
    }

    private static bool IsIdentifier(string name)
    {
        if (name.Length == 0 || char.IsDigit(name[0])) return false;
        foreach (char c in name)
        {
            if (!char.IsLetterOrDigit(c) && c is not '_' and not '$') return false;
        }

        return true;
    }

    private static string JsonSerializerString(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }

        return sb.Append('"').ToString();
    }

    private static string JsonCopyText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? string.Empty;
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return value.GetRawText();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            value.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // ---- XML -------------------------------------------------------------------

    private static StructItem XmlRoot(XDocument doc) =>
        new() { Label = "문서", Path = "/", Xml = doc, HasChildren = doc.Nodes().Any(Shown) };

    /// <summary>Nodes worth a line: not the whitespace between tags.</summary>
    private static bool Shown(XNode node) => node switch
    {
        XText text => !string.IsNullOrWhiteSpace(text.Value),
        XDocumentType => false,
        _ => true,
    };

    /// <summary>An element with only text inside shows the text on its own line and has no children.</summary>
    private static bool IsLeaf(XElement element) => !element.Nodes().Any(n => n is not XText);

    private static IEnumerable<StructItem> XmlChildren(StructItem item)
    {
        if (item.Xml is not XContainer container) yield break;
        if (container is XElement e && IsLeaf(e)) yield break;

        var sameName = new Dictionary<XName, int>();
        var totals = container.Elements().GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Count());
        string basePath = item.Path == "/" ? string.Empty : item.Path;
        foreach (var node in container.Nodes())
        {
            if (!Shown(node)) continue;
            switch (node)
            {
                case XElement child:
                {
                    int index = sameName.TryGetValue(child.Name, out int seen) ? seen + 1 : 1;
                    sameName[child.Name] = index;
                    string name = QualifiedName(child);
                    string path = totals[child.Name] > 1 ? $"{basePath}/{name}[{index}]" : $"{basePath}/{name}";
                    yield return new StructItem { Label = Trim(ElementLabel(child)), Path = path, Xml = child, HasChildren = !IsLeaf(child) };
                    break;
                }
                case XCData cdata:
                    yield return new StructItem { Label = Trim($"<![CDATA[{OneLine(cdata.Value)}]]>"), Path = basePath + "/text()", Xml = cdata };
                    break;
                case XText text:
                    yield return new StructItem { Label = Trim($"\"{OneLine(text.Value.Trim())}\""), Path = basePath + "/text()", Xml = text };
                    break;
                case XComment comment:
                    yield return new StructItem { Label = Trim($"<!-- {OneLine(comment.Value.Trim())} -->"), Path = basePath + "/comment()", Xml = comment };
                    break;
                case XProcessingInstruction pi:
                    yield return new StructItem { Label = Trim($"<?{pi.Target} {OneLine(pi.Data)}?>"), Path = basePath, Xml = pi };
                    break;
            }
        }
    }

    private static string QualifiedName(XElement element)
    {
        string? prefix = element.Name.Namespace == XNamespace.None ? null : element.GetPrefixOfNamespace(element.Name.Namespace);
        return string.IsNullOrEmpty(prefix) ? element.Name.LocalName : $"{prefix}:{element.Name.LocalName}";
    }

    private static string ElementLabel(XElement element)
    {
        var sb = new StringBuilder("<").Append(QualifiedName(element));
        foreach (var attribute in element.Attributes())
        {
            if (sb.Length > MaxLabel) break;
            string name = attribute.IsNamespaceDeclaration
                ? attribute.Name.Namespace == XNamespace.Xmlns ? $"xmlns:{attribute.Name.LocalName}" : "xmlns"
                : attribute.Name.Namespace == XNamespace.None ? attribute.Name.LocalName : $"{element.GetPrefixOfNamespace(attribute.Name.Namespace)}:{attribute.Name.LocalName}";
            sb.Append(' ').Append(name).Append("=\"").Append(OneLine(attribute.Value)).Append('"');
        }

        sb.Append('>');
        if (IsLeaf(element))
        {
            string text = element.Value.Trim();
            if (text.Length > 0) sb.Append("  ").Append(OneLine(text));
        }
        else
        {
            int count = element.Elements().Count();
            if (count > 0) sb.Append("  (").Append(count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)).Append(')');
        }

        return sb.ToString();
    }

    private static string XmlCopyText(XObject xml) => xml switch
    {
        XElement element when IsLeaf(element) && !element.HasAttributes => element.Value,
        XElement element => element.ToString(),
        XDocument doc => doc.ToString(),
        XCData cdata => cdata.Value,
        XText text => text.Value,
        XComment comment => comment.Value,
        _ => xml.ToString() ?? string.Empty,
    };

    // ---- Shared ----------------------------------------------------------------

    private static IEnumerable<StructItem> Children(StructItem item) =>
        item.IsJsonItem ? JsonChildren(item) : XmlChildren(item);

    private static string CopyText(StructItem item) =>
        item.IsJsonItem ? JsonCopyText(item.Json) : item.Xml is { } xml ? XmlCopyText(xml) : item.Label;

    private static string OneLine(string text)
    {
        if (text.Length > MaxLabel) text = text[..MaxLabel];
        return text.Replace("\r\n", " ⏎ ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
    }

    private static string Trim(string label) => label.Length > MaxLabel ? label[..MaxLabel] + "…" : label;
}
