using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Preview.Models;

namespace Preview.Browser;

/// <summary>Renaming many files at once: name + number, adding text before/after, or replacing text.</summary>
public sealed partial class FileBrowserView
{
    private static readonly string[] s_renameModes = ["새 이름 + 번호", "앞·뒤에 글자 붙이기", "글자 찾아 바꾸기"];

    private static readonly string[] s_renameOrders = ["지금 보이는 순서", "이름순", "수정한 날짜순 (오래된 것부터)"];

    /// <summary>F2, the toolbar button and the menu: one item gets the simple box, several get this.</summary>
    private void RenameSelected()
    {
        var selected = SelectedEntries();
        if (selected.Count == 1) _ = RenameAsync(selected[0]);
        else if (selected.Count > 1) _ = RenameManyAsync(selected);
    }

    private async Task RenameManyAsync(List<FileEntry> entries)
    {
        if (_current is null) return;
        string folder = _current;

        var modeBox = new ComboBox { Header = "바꾸는 방법", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        foreach (var m in s_renameModes) modeBox.Items.Add(m);
        var orderBox = new ComboBox { Header = "번호 순서", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        foreach (var o in s_renameOrders) orderBox.Items.Add(o);

        string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        var nameBox = new TextBox { Header = "새 이름 (#은 번호, ###처럼 여러 개면 001로 채워요)", Text = (folderName.Length > 0 ? folderName : "사진") + "_###" };
        var startBox = new NumberBox { Header = "시작 번호", Minimum = 0, Maximum = 999999, Value = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, MinWidth = 150 };
        var stepBox = new NumberBox { Header = "증가", Minimum = 1, Maximum = 1000, Value = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, MinWidth = 150 };
        var numberPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        numberPanel.Children.Add(startBox);
        numberPanel.Children.Add(stepBox);

        var prefixBox = new TextBox { Header = "앞에 붙일 글자" };
        var suffixBox = new TextBox { Header = "뒤에 붙일 글자 (확장자 앞)" };
        var findBox = new TextBox { Header = "찾을 글자" };
        var replaceBox = new TextBox { Header = "바꿀 글자 (비우면 지워요)" };
        var lowerExt = new CheckBox { Content = "확장자를 소문자로 (.JPG → .jpg)" };

        var preview = new ListView { MaxHeight = 220, SelectionMode = ListViewSelectionMode.None, BorderThickness = new Thickness(1), BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"] };
        var problemText = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"이름 한꺼번에 바꾸기 ({entries.Count}개)",
            PrimaryButtonText = "바꾸기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };

        List<(FileEntry Entry, string NewName)> plan = [];

        void Update()
        {
            int mode = Math.Max(0, modeBox.SelectedIndex);
            nameBox.Visibility = numberPanel.Visibility = orderBox.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
            prefixBox.Visibility = suffixBox.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
            findBox.Visibility = replaceBox.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;

            var ordered = Math.Max(0, orderBox.SelectedIndex) switch
            {
                1 => entries.OrderBy(e => e.Name, NaturalFileNameComparer.Instance).ToList(),
                2 => entries.OrderBy(e => e.Modified).ThenBy(e => e.Name, NaturalFileNameComparer.Instance).ToList(),
                _ => entries.OrderBy(e => _items.IndexOf(e)).ToList(),
            };
            if (mode != 0) ordered = entries.OrderBy(e => _items.IndexOf(e)).ToList();

            int start = double.IsNaN(startBox.Value) ? 1 : (int)startBox.Value;
            int step = double.IsNaN(stepBox.Value) ? 1 : Math.Max(1, (int)stepBox.Value);
            plan = ordered.Select((e, i) => (e, NewName(e, mode, start + (i * step)))).ToList();

            preview.Items.Clear();
            foreach (var (entry, name) in plan.Take(300))
            {
                bool same = entry.Name == name;
                preview.Items.Add(new TextBlock { Text = same ? $"{entry.Name}  (그대로)" : $"{entry.Name}  →  {name}", Opacity = same ? 0.6 : 1, TextTrimming = TextTrimming.CharacterEllipsis });
            }

            string? problem = Check(plan, folder);
            problemText.Text = problem ?? string.Empty;
            problemText.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
            dialog.IsPrimaryButtonEnabled = problem is null && plan.Any(p => p.Entry.Name != p.NewName);
        }

        string NewName(FileEntry e, int mode, int number)
        {
            string stem = e.IsFolder ? e.Name : Path.GetFileNameWithoutExtension(e.Name);
            string ext = e.IsFolder ? string.Empty : Path.GetExtension(e.Name);
            if (lowerExt.IsChecked == true) ext = ext.ToLowerInvariant();
            switch (mode)
            {
                case 0:
                {
                    string pattern = nameBox.Text.Trim();
                    if (!pattern.Contains('#')) pattern += "_#";

                    // The longest run of # is the number, padded with zeros to that width.
                    int run = 0, best = 0;
                    foreach (char c in pattern)
                    {
                        run = c == '#' ? run + 1 : 0;
                        best = Math.Max(best, run);
                    }

                    string digits = number.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(best, '0');
                    string hashes = new('#', best);
                    int at = pattern.IndexOf(hashes, StringComparison.Ordinal);
                    stem = pattern[..at] + digits + pattern[(at + best)..].Replace("#", string.Empty, StringComparison.Ordinal);
                    break;
                }

                case 1:
                    stem = prefixBox.Text + stem + suffixBox.Text;
                    break;

                default:
                    if (findBox.Text.Length > 0) stem = stem.Replace(findBox.Text, replaceBox.Text, StringComparison.OrdinalIgnoreCase);
                    break;
            }

            return stem.Trim() + ext;
        }

        modeBox.SelectionChanged += (_, _) => Update();
        orderBox.SelectionChanged += (_, _) => Update();
        nameBox.TextChanged += (_, _) => Update();
        startBox.ValueChanged += (_, _) => Update();
        stepBox.ValueChanged += (_, _) => Update();
        prefixBox.TextChanged += (_, _) => Update();
        suffixBox.TextChanged += (_, _) => Update();
        findBox.TextChanged += (_, _) => Update();
        replaceBox.TextChanged += (_, _) => Update();
        lowerExt.Click += (_, _) => Update();

        var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
        panel.Children.Add(modeBox);
        panel.Children.Add(nameBox);
        panel.Children.Add(numberPanel);
        panel.Children.Add(orderBox);
        panel.Children.Add(prefixBox);
        panel.Children.Add(suffixBox);
        panel.Children.Add(findBox);
        panel.Children.Add(replaceBox);
        panel.Children.Add(lowerExt);
        panel.Children.Add(new TextBlock { Text = "미리 보기", Opacity = 0.8 });
        panel.Children.Add(preview);
        panel.Children.Add(problemText);
        dialog.Content = new ScrollViewer { Content = panel };
        dialog.Opened += (_, _) =>
        {
            nameBox.Focus(FocusState.Programmatic);
            nameBox.SelectAll();
        };
        Update();

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var changes = plan.Where(p => p.Entry.Name != p.NewName).ToList();
        if (changes.Count == 0 || Check(plan, folder) is not null) return;

        string? error = await Task.Run(() => Apply(folder, changes));
        StatusText.Text = error ?? $"{changes.Count}개의 이름을 바꿨어요.";
        if (_current is not null && SamePath(_current, folder)) await LoadItemsAsync(folder, Path.Combine(folder, changes[0].NewName));
    }

    /// <summary>Why the plan can't run, or null when it can.</summary>
    private static string? Check(List<(FileEntry Entry, string NewName)> plan, string folder)
    {
        var mine = new HashSet<string>(plan.Select(p => p.Entry.Name), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, name) in plan)
        {
            if (name.Length == 0 || (!entry.IsFolder && Path.GetFileNameWithoutExtension(name).Length == 0)) return $"{entry.Name}: 이름이 비어요.";
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "이름에 쓸 수 없는 글자가 있어요. (\\ / : * ? \" < > |)";
            if (name.EndsWith('.') || name.EndsWith(' ')) return $"{name}: 이름 끝에 점이나 빈칸은 쓸 수 없어요.";
            if (!seen.Add(name)) return $"{name}: 같은 이름이 두 번 나와요. 번호를 넣어 주세요.";
            if (!mine.Contains(name) && Path.Exists(Path.Combine(folder, name))) return $"{name}: 폴더에 같은 이름이 이미 있어요.";
        }

        return null;
    }

    /// <summary>
    /// Renames in two steps (first to temporary names) so swaps like a→b, b→a work.
    /// If something fails, what was already renamed is put back. Returns an error message or null.
    /// </summary>
    private static string? Apply(string folder, List<(FileEntry Entry, string NewName)> changes)
    {
        static void Move(bool folderItem, string from, string to)
        {
            if (folderItem) Directory.Move(from, to);
            else File.Move(from, to);
        }

        var temps = new List<(FileEntry Entry, string Temp, string Final)>();
        var done = new List<(FileEntry Entry, string Temp, string Final)>();
        try
        {
            foreach (var (entry, name) in changes)
            {
                string temp = Path.Combine(folder, $".rename-{Guid.NewGuid():N}");
                Move(entry.IsFolder, entry.FullPath, temp);
                temps.Add((entry, temp, Path.Combine(folder, name)));
            }

            foreach (var t in temps)
            {
                Move(t.Entry.IsFolder, t.Temp, t.Final);
                done.Add(t);
            }

            return null;
        }
        catch (Exception ex)
        {
            // Put everything back where it was.
            foreach (var t in temps)
            {
                try
                {
                    Move(t.Entry.IsFolder, done.Contains(t) ? t.Final : t.Temp, t.Entry.FullPath);
                }
                catch
                {
                }
            }

            return $"이름을 바꾸지 못했어요. 원래대로 돌려놨어요. ({ex.Message})";
        }
    }
}
