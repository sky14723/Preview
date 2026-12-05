using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Preview.Archives;

/// <summary>The "압축하기" and "압축 풀기" flows: option dialog, progress dialog, then show the result.</summary>
public static partial class ArchiveTasks
{
    private static readonly (string Label, ArchiveFormat Format)[] s_formats =
    [
        ("7z (권장, 가장 작게)", ArchiveFormat.SevenZip),
        ("zip (어디서나 열림)", ArchiveFormat.Zip),
        ("tar (묶기만)", ArchiveFormat.Tar),
        ("tar.gz", ArchiveFormat.TarGz),
        ("tar.xz", ArchiveFormat.TarXz),
    ];

    private static readonly (string Label, int Level)[] s_levels =
    [
        ("저장 (압축 안 함)", 0),
        ("가장 빠르게", 1),
        ("빠르게", 3),
        ("보통", 5),
        ("최대", 7),
        ("최고 (느림)", 9),
    ];

    private static readonly string[] s_volumes = ["나누지 않음", "10 MB", "100 MB", "700 MB (CD)", "4092 MB (FAT32 USB)", "4480 MB (DVD)"];

    /// <summary>Asks for options and packs <paramref name="items"/>. Returns the archive path, or null if cancelled.</summary>
    public static async Task<string?> CompressAsync(XamlRoot root, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return null;
        if (!SevenZip.IsAvailable)
        {
            await ShowErrorAsync(root, "압축하기", "7-Zip(7za.exe)을 찾을 수 없어요. Preview를 다시 설치해 주세요.");
            return null;
        }

        string folder = Path.GetDirectoryName(Path.GetFullPath(items[0]))!;
        string baseName = items.Count == 1
            ? (Directory.Exists(items[0]) ? Path.GetFileName(items[0].TrimEnd('\\', '/')) : Path.GetFileNameWithoutExtension(items[0]))
            : Path.GetFileName(folder.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "압축";

        var nameBox = new TextBox { Header = "이름", Text = baseName };
        var formatBox = new ComboBox { Header = "형식", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        foreach (var f in s_formats) formatBox.Items.Add(f.Label);
        var levelBox = new ComboBox { Header = "압축 수준", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 3 };
        foreach (var l in s_levels) levelBox.Items.Add(l.Label);
        var volumeBox = new ComboBox { Header = "분할 크기 (직접 입력 가능, 예: 250 MB)", HorizontalAlignment = HorizontalAlignment.Stretch, IsEditable = true, SelectedIndex = 0 };
        foreach (var v in s_volumes) volumeBox.Items.Add(v);
        var passwordBox = new PasswordBox { Header = "암호 (비워 두면 암호 없음)" };
        var confirmBox = new PasswordBox { Header = "암호 확인" };
        var encryptNames = new CheckBox { Content = "파일 이름도 숨기기", IsChecked = true };
        var error = new TextBlock { Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var where = new TextBlock { Text = $"저장 위치: {folder}", Opacity = 0.7, TextWrapping = TextWrapping.Wrap, FontSize = 12 };

        void SyncFormat()
        {
            var format = s_formats[Math.Max(0, formatBox.SelectedIndex)].Format;
            levelBox.IsEnabled = SevenZip.SupportsLevel(format);
            bool pw = SevenZip.SupportsPassword(format);
            passwordBox.IsEnabled = confirmBox.IsEnabled = pw;
            encryptNames.Visibility = format == ArchiveFormat.SevenZip ? Visibility.Visible : Visibility.Collapsed;
        }

        formatBox.SelectionChanged += (_, _) => SyncFormat();
        SyncFormat();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = items.Count == 1 ? Path.GetFileName(items[0].TrimEnd('\\', '/')) : $"{items.Count}개 항목", Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(nameBox);
        panel.Children.Add(formatBox);
        panel.Children.Add(levelBox);
        panel.Children.Add(volumeBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(confirmBox);
        panel.Children.Add(encryptNames);
        panel.Children.Add(where);
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "압축하기",
            Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = "압축",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };

        string? target = null;
        CompressOptions? options = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var format = s_formats[Math.Max(0, formatBox.SelectedIndex)].Format;
            string name = nameBox.Text.Trim();
            string? problem = null;
            long volume = 0;
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) problem = "이름에 쓸 수 없는 글자가 있어요.";
            else if (SevenZip.SupportsPassword(format) && passwordBox.Password != confirmBox.Password) problem = "암호와 암호 확인이 달라요.";
            else if (!TryParseVolume(volumeBox.Text, out volume)) problem = "분할 크기를 알아볼 수 없어요. 예: 250 MB, 1 GB";

            if (problem is null)
            {
                string ext = SevenZip.Extension(format);
                if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) name = name[..^ext.Length];
                target = Path.Combine(folder, name + ext);
                if (File.Exists(target) || File.Exists(target + ".001")) problem = "같은 이름의 파일이 이미 있어요. 이름을 바꿔 주세요.";
            }

            if (problem is not null)
            {
                error.Text = problem;
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            string? password = SevenZip.SupportsPassword(format) && passwordBox.Password.Length > 0 ? passwordBox.Password : null;
            options = new CompressOptions(format, s_levels[Math.Max(0, levelBox.SelectedIndex)].Level, password, encryptNames.IsChecked == true, volume);
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || target is null || options is null) return null;

        string archive = target;
        bool ok = await RunWithProgressAsync(root, "압축하는 중…", Path.GetFileName(archive),
            (progress, token) => SevenZip.CompressAsync(items, archive, options, progress, token));
        if (!ok) return null;
        return options.VolumeBytes > 0 && !File.Exists(archive) ? archive + ".001" : archive;
    }

    /// <summary>Unpacks <paramref name="archive"/>. With <paramref name="intoFolder"/> it goes to a new folder named after
    /// the archive; otherwise straight next to it. Opens the result in Explorer when <paramref name="reveal"/> is set.</summary>
    public static async Task<string?> ExtractAsync(XamlRoot root, string archive, bool intoFolder, bool reveal)
    {
        string parent = Path.GetDirectoryName(archive)!;
        string destination = parent;
        if (intoFolder)
        {
            string name = Path.GetFileNameWithoutExtension(archive);
            if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)) name = Path.GetFileNameWithoutExtension(name);
            destination = Path.Combine(parent, name);
            for (int n = 2; Directory.Exists(destination) || File.Exists(destination); n++) destination = Path.Combine(parent, $"{name} ({n})");
        }

        string? password = null;
        while (true)
        {
            try
            {
                bool ok;
                if (SevenZip.CanExtract(archive))
                {
                    string? pw = password;
                    ok = await RunWithProgressAsync(root, "압축 푸는 중…", Path.GetFileName(archive),
                        (progress, token) => SevenZip.ExtractAsync(archive, destination, pw, progress, token), throwPassword: true);
                }
                else
                {
                    ok = await RunWithProgressAsync(root, "압축 푸는 중…", Path.GetFileName(archive),
                        (progress, token) => Task.Run(() => ArchiveStore.ExtractAll(archive, null, destination, progress, token), token));
                }

                if (!ok) return null;
                if (reveal) await Launcher.LaunchFolderPathAsync(destination);
                return destination;
            }
            catch (ArchivePasswordException ex)
            {
                password = await AskPasswordAsync(root, ex.Message);
                if (password is null) return null;
            }
        }
    }

    private static async Task<string?> AskPasswordAsync(XamlRoot root, string message)
    {
        var box = new PasswordBox { Header = "암호" };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "암호 입력",
            Content = panel,
            PrimaryButtonText = "확인",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) => box.Focus(FocusState.Programmatic);
        return await dialog.ShowAsync() == ContentDialogResult.Primary && box.Password.Length > 0 ? box.Password : null;
    }

    /// <summary>Shows a progress dialog with a cancel button while <paramref name="work"/> runs. False if cancelled or failed.</summary>
    internal static async Task<bool> RunWithProgressAsync(XamlRoot root, string title, string subject, Func<IProgress<double>, CancellationToken, Task> work, bool throwPassword = false)
    {
        using var cts = new CancellationTokenSource();
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, IsIndeterminate = true, MinWidth = 320 };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = subject, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(bar);
        var dialog = new ContentDialog { XamlRoot = root, Title = title, Content = panel, CloseButtonText = "취소" };
        bool finished = false;
        dialog.Closing += (_, args) =>
        {
            if (!finished) cts.Cancel();
        };

        var progress = new Progress<double>(v =>
        {
            bar.IsIndeterminate = false;
            bar.Value = v;
        });

        var shown = dialog.ShowAsync();
        Exception? failure = null;
        try
        {
            await work(progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        finished = true;
        dialog.Hide();
        try { await shown; } catch { }

        if (cts.IsCancellationRequested) return false;
        if (failure is ArchivePasswordException && throwPassword) throw failure;
        if (failure is not null)
        {
            await ShowErrorAsync(root, title.TrimEnd('…').Replace(" 중", string.Empty), failure.Message);
            return false;
        }

        return true;
    }

    internal static async Task ShowErrorAsync(XamlRoot root, string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "확인",
        };
        await dialog.ShowAsync();
    }

    private static bool TryParseVolume(string? text, out long bytes)
    {
        bytes = 0;
        text = text?.Trim() ?? string.Empty;
        if (text.Length == 0 || text == s_volumes[0]) return true;
        var m = VolumeRegex().Match(text);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out double n) || n <= 0) return false;
        double unit = m.Groups[2].Value.ToUpperInvariant() switch
        {
            "K" or "KB" => 1024d,
            "G" or "GB" => 1024d * 1024 * 1024,
            _ => 1024d * 1024,
        };
        bytes = (long)(n * unit);
        return bytes >= 64 * 1024;
    }

    [GeneratedRegex(@"^\s*([0-9]+(?:\.[0-9]+)?)\s*(KB|K|MB|M|GB|G)?", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeRegex();
}
