using System.Numerics;
using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;

namespace Preview.Imaging;

/// <summary>
/// "중복 사진 찾기": finds the same picture saved more than once (identical files) and, optionally,
/// pictures that look the same (resized, re-saved, slightly edited) in a folder. The best copy of
/// each group is kept; the others are ticked for the Recycle Bin.
/// </summary>
public sealed partial class DuplicatesWindow : Window
{
    private sealed class Photo
    {
        public required string Path { get; init; }
        public long Size { get; init; }
        public DateTime Modified { get; init; }
        public uint Width { get; set; }
        public uint Height { get; set; }
        public ulong Hash { get; set; }
        public bool HashOk { get; set; }
        public CheckBox? Box { get; set; }
    }

    private sealed record Group(List<Photo> Photos, bool Identical);

    /// <summary>Hamming distance (of 64 bits) still counted as "looks the same".</summary>
    private const int SimilarDistance = 6;

    private readonly nint _owner;
    private readonly TextBox _folder = new() { Header = "폴더", IsReadOnly = true, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _subfolders = new() { Content = "하위 폴더까지", IsChecked = true };
    private readonly CheckBox _similar = new() { Content = "비슷한 사진도 찾기 (크기만 다르거나 다시 저장한 사진)", IsChecked = true };
    private readonly Button _start = new() { Content = "찾기", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
    private readonly Button _cancel = new() { Content = "멈추기", Visibility = Visibility.Collapsed };
    private readonly ProgressBar _progress = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
    private readonly StackPanel _results = new() { Spacing = 12 };
    private readonly Button _delete = new() { Content = "고른 사진 휴지통으로", IsEnabled = false };
    private readonly Button _autoSelect = new() { Content = "자동으로 고르기", IsEnabled = false };
    private List<Group> _groups = [];
    private CancellationTokenSource? _scan;

    public static void Open(string folder, nint owner)
    {
        var window = new DuplicatesWindow(folder, owner);
        window.Activate();
    }

    private DuplicatesWindow(string folder, nint owner)
    {
        _owner = owner;
        Title = "중복 사진 찾기";
        _folder.Text = folder;

        var top = new StackPanel { Spacing = 8 };
        top.Children.Add(_folder);
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        options.Children.Add(_subfolders);
        options.Children.Add(_similar);
        top.Children.Add(options);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(_start);
        actions.Children.Add(_cancel);
        top.Children.Add(actions);
        top.Children.Add(_progress);
        top.Children.Add(_status);

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        bottom.Children.Add(_autoSelect);
        bottom.Children.Add(_delete);

        var root = new Grid { Padding = new Thickness(20), RowSpacing = 12 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scroller = new ScrollViewer { Content = _results };
        Grid.SetRow(scroller, 1);
        Grid.SetRow(bottom, 2);
        root.Children.Add(top);
        root.Children.Add(scroller);
        root.Children.Add(bottom);
        Content = root;

        if (Appearance.UseMica(this)) root.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        else root.Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"];
        Appearance.Register(this);
        if (File.Exists(AppInfo.IconPath)) AppWindow.SetIcon(AppInfo.IconPath);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1000, 760));

        _start.Click += async (_, _) => await ScanAsync();
        _cancel.Click += (_, _) => _scan?.Cancel();
        _autoSelect.Click += (_, _) => AutoSelect();
        _delete.Click += async (_, _) => await DeleteSelectedAsync();
        Closed += (_, _) => _scan?.Cancel();
        _status.Text = "찾기를 누르면 이 폴더의 사진을 비교해요. 같은 파일은 내용으로, 비슷한 사진은 줄인 그림으로 비교해요.";
    }

    private async Task ScanAsync()
    {
        _scan?.Cancel();
        _scan = new CancellationTokenSource();
        var token = _scan.Token;
        string folder = _folder.Text;
        bool recurse = _subfolders.IsChecked == true, similar = _similar.IsChecked == true;

        _results.Children.Clear();
        _groups = [];
        _start.IsEnabled = _delete.IsEnabled = _autoSelect.IsEnabled = false;
        _cancel.Visibility = _progress.Visibility = Visibility.Visible;
        _progress.IsIndeterminate = true;
        _status.Text = "사진을 모으는 중…";

        try
        {
            var photos = await Task.Run(() => Collect(folder, recurse, token), token);
            _status.Text = $"사진 {photos.Count:N0}장을 비교하는 중…";
            _progress.IsIndeterminate = false;
            var progress = new Progress<double>(v => _progress.Value = v * 100);
            _groups = await Task.Run(() => FindAsync(photos, similar, progress, token), token);
            ShowGroups();
            int extra = _groups.Sum(g => g.Photos.Count - 1);
            _status.Text = _groups.Count == 0
                ? $"사진 {photos.Count:N0}장 중에 중복이 없어요."
                : $"사진 {photos.Count:N0}장 중 {_groups.Count:N0}묶음에서 남는 사진 {extra:N0}장을 찾았어요. 묶음마다 가장 좋은 한 장(가장 크고 오래된 것)을 빼고 골라 뒀어요.";
        }
        catch (OperationCanceledException)
        {
            _status.Text = "멈췄어요.";
        }
        catch (Exception ex)
        {
            _status.Text = $"찾지 못했어요. {ex.Message}";
        }
        finally
        {
            _start.IsEnabled = true;
            _cancel.Visibility = _progress.Visibility = Visibility.Collapsed;
            _delete.IsEnabled = _autoSelect.IsEnabled = _groups.Count > 0;
        }
    }

    private static List<Photo> Collect(string folder, bool recurse, CancellationToken token)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = recurse, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        var list = new List<Photo>();
        foreach (var path in Directory.EnumerateFiles(folder, "*", options))
        {
            token.ThrowIfCancellationRequested();
            if (!Viewer.FolderNavigator.IsSupported(path)) continue;
            try
            {
                var info = new FileInfo(path);
                if (info.Length > 0) list.Add(new Photo { Path = path, Size = info.Length, Modified = info.LastWriteTime });
            }
            catch (IOException)
            {
            }
        }

        return list;
    }

    private static async Task<List<Group>> FindAsync(List<Photo> photos, bool similar, IProgress<double> progress, CancellationToken token)
    {
        // 1. Identical files: same size, then same SHA-256.
        var groups = new List<Group>();
        var inGroup = new HashSet<Photo>();
        var sameSize = photos.GroupBy(p => p.Size).Where(g => g.Count() > 1).SelectMany(g => g).ToList();
        int done = 0, total = sameSize.Count + (similar ? photos.Count : 0);
        var hashes = new Dictionary<Photo, string>();
        foreach (var p in sameSize)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using var stream = new FileStream(p.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
                hashes[p] = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            progress.Report(++done / (double)Math.Max(1, total));
        }

        foreach (var g in hashes.GroupBy(kv => kv.Value).Where(g => g.Count() > 1))
        {
            var members = g.Select(kv => kv.Key).ToList();
            foreach (var m in members) inGroup.Add(m);
            groups.Add(new Group(members, true));
        }

        if (!similar) return Ordered(groups);

        // 2. Pictures that look the same: a 64-bit "difference hash" of a 9x8 grey thumbnail.
        using var gate = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 6));
        var tasks = photos.Select(async p =>
        {
            await gate.WaitAsync(token);
            try
            {
                await HashAsync(p);
            }
            catch
            {
                // Unreadable picture: just left out.
            }
            finally
            {
                gate.Release();
                progress.Report(Interlocked.Increment(ref done) / (double)Math.Max(1, total));
            }
        }).ToList();
        await Task.WhenAll(tasks);
        token.ThrowIfCancellationRequested();

        // One representative per identical group, so a copy isn't listed twice.
        var candidates = photos.Where(p => p.HashOk && !inGroup.Contains(p)).ToList();
        foreach (var g in groups) if (g.Photos.FirstOrDefault(p => p.HashOk) is { } rep) candidates.Add(rep);

        var parent = Enumerable.Range(0, candidates.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        for (int i = 0; i < candidates.Count; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            for (int j = i + 1; j < candidates.Count; j++)
            {
                if (BitOperations.PopCount(candidates[i].Hash ^ candidates[j].Hash) <= SimilarDistance) parent[Find(j)] = Find(i);
            }
        }

        foreach (var cluster in Enumerable.Range(0, candidates.Count).GroupBy(Find).Where(c => c.Count() > 1))
        {
            var members = new List<Photo>();
            foreach (int i in cluster)
            {
                var p = candidates[i];
                var identical = groups.FirstOrDefault(g => g.Identical && g.Photos.Contains(p));
                if (identical is not null)
                {
                    members.AddRange(identical.Photos);
                    groups.Remove(identical);
                }
                else
                {
                    members.Add(p);
                }
            }

            groups.Add(new Group(members, false));
        }

        return Ordered(groups);
    }

    private static List<Group> Ordered(List<Group> groups) =>
        groups.Select(g => g with { Photos = [.. g.Photos.OrderByDescending(Score)] }).OrderByDescending(g => g.Photos.Count).ToList();

    /// <summary>Which copy to keep: more pixels, then a bigger file, then the older one.</summary>
    private static (ulong, long, long) Score(Photo p) => ((ulong)p.Width * p.Height, p.Size, -p.Modified.Ticks);

    private static async Task HashAsync(Photo p)
    {
        using var stream = await Viewer.ImageLoader.OpenStreamAsync(p.Path);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        p.Width = decoder.OrientedPixelWidth;
        p.Height = decoder.OrientedPixelHeight;
        bool swapped = decoder.OrientedPixelWidth != decoder.PixelWidth;
        var transform = new BitmapTransform
        {
            ScaledWidth = swapped ? 8u : 9u,
            ScaledHeight = swapped ? 9u : 8u,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        byte[] px = data.DetachPixelData();
        if (px.Length < 9 * 8 * 4) return;

        ulong hash = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                int a = ((y * 9) + x) * 4, b = a + 4;
                int la = (px[a] * 29) + (px[a + 1] * 150) + (px[a + 2] * 77);
                int lb = (px[b] * 29) + (px[b + 1] * 150) + (px[b + 2] * 77);
                if (la > lb) hash |= 1UL << bit;
                bit++;
            }
        }

        p.Hash = hash;
        p.HashOk = true;
    }

    private void ShowGroups()
    {
        _results.Children.Clear();
        int shown = 0;
        foreach (var group in _groups)
        {
            if (++shown > 300)
            {
                _results.Children.Add(new TextBlock { Text = $"… 나머지 {_groups.Count - 300:N0}묶음은 지금 정리한 뒤 다시 찾아 주세요.", Opacity = 0.7 });
                break;
            }

            var header = new TextBlock
            {
                Text = $"{group.Photos.Count}장 · {(group.Identical ? "똑같은 파일" : "비슷한 사진")}",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            for (int i = 0; i < group.Photos.Count; i++)
            {
                var p = group.Photos[i];
                var image = new Image { Width = 160, Height = 120, Stretch = Stretch.Uniform };
                _ = LoadThumbAsync(image, p.Path);
                var box = new CheckBox { IsChecked = i > 0, Content = System.IO.Path.GetFileName(p.Path), MaxWidth = 180 };
                p.Box = box;
                box.Click += (_, _) => UpdateDeleteButton();
                var details = new TextBlock
                {
                    Text = $"{(p.Width > 0 ? $"{p.Width}x{p.Height} · " : string.Empty)}{FormatBytes(p.Size)}\n{p.Modified:yyyy-MM-dd HH:mm}\n{System.IO.Path.GetDirectoryName(p.Path)}",
                    FontSize = 11,
                    Opacity = 0.7,
                    MaxWidth = 180,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                ToolTipService.SetToolTip(details, p.Path);
                var card = new StackPanel { Spacing = 4, Width = 180 };
                card.Children.Add(image);
                card.Children.Add(box);
                card.Children.Add(details);
                row.Children.Add(card);
            }

            var groupPanel = new StackPanel { Spacing = 6, Padding = new Thickness(12), CornerRadius = new CornerRadius(8), Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"] };
            groupPanel.Children.Add(header);
            groupPanel.Children.Add(new ScrollViewer { Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled });
            _results.Children.Add(groupPanel);
        }

        UpdateDeleteButton();
    }

    private static async Task LoadThumbAsync(Image image, string path)
    {
        try
        {
            image.Source = await Shell.ThumbnailLoader.LoadAsync(path, false, 160);
        }
        catch
        {
        }
    }

    private void AutoSelect()
    {
        foreach (var group in _groups)
        {
            for (int i = 0; i < group.Photos.Count; i++)
            {
                if (group.Photos[i].Box is { } box) box.IsChecked = i > 0;
            }
        }

        UpdateDeleteButton();
    }

    private List<Photo> Selected() => _groups.SelectMany(g => g.Photos).Where(p => p.Box?.IsChecked == true).Distinct().ToList();

    private void UpdateDeleteButton()
    {
        var selected = Selected();
        _delete.Content = selected.Count == 0 ? "고른 사진 휴지통으로" : $"고른 사진 {selected.Count:N0}장 휴지통으로 ({FormatBytes(selected.Sum(p => p.Size))})";
        _delete.IsEnabled = selected.Count > 0;
    }

    private async Task DeleteSelectedAsync()
    {
        var selected = Selected();
        if (selected.Count == 0) return;
        if (_groups.Any(g => g.Photos.All(p => p.Box?.IsChecked == true)))
        {
            var confirm = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = "한 묶음을 전부 지우게 돼요",
                Content = "어떤 묶음은 모든 사진이 골라져 있어요. 그래도 휴지통으로 보낼까요?",
                PrimaryButtonText = "보내기",
                CloseButtonText = "취소",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        }

        bool ok = await Shell.FileOperations.DeleteAsync(_owner, selected.Select(p => p.Path).ToList(), permanent: false);
        var gone = selected.Where(p => !File.Exists(p.Path)).ToHashSet();
        foreach (var g in _groups) g.Photos.RemoveAll(gone.Contains);
        _groups = _groups.Where(g => g.Photos.Count > 1).ToList();
        ShowGroups();
        _status.Text = gone.Count > 0 ? $"{gone.Count:N0}장을 휴지통으로 보냈어요." : ok ? "보낸 사진이 없어요." : "휴지통으로 보내지 못했어요.";
        _autoSelect.IsEnabled = _groups.Count > 0;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}
