using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Preview.Shell;

/// <summary>"파일 연결" settings: pick which file types open with Preview.</summary>
public static class FileAssociationDialog
{
    public static async Task ShowAsync(XamlRoot root, nint owner = 0)
    {
        var current = FileAssociation.GetRegisteredExtensions();
        bool firstTime = current.Count == 0;
        var boxes = new List<(CheckBox Box, string Ext)>();

        var panel = new StackPanel { Spacing = 14 };
        panel.Children.Add(new TextBlock
        {
            Text = "Preview로 열 파일 형식을 고르세요. '적용'을 누르면 고른 형식을 한 번에 Preview로 열리게 바꿔요. " +
                   "Windows가 보호하는 몇몇 형식(새 Windows의 .pdf 등)만 따로 한 번씩 골라 주셔야 해요. 체크를 풀면 원래 앱으로 돌아가요.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8,
        });

        foreach (var group in FileAssociation.Groups)
        {
            var groupBox = new CheckBox
            {
                Content = $"{group.Name} ({group.Extensions.Length})",
                IsThreeState = true,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            };

            var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 96, Margin = new Thickness(28, 0, 0, 0) };
            var children = new List<CheckBox>();
            foreach (string ext in group.Extensions)
            {
                var box = new CheckBox { Content = ext, IsChecked = (firstTime && group.ProgId is not ("Preview.Video" or "Preview.Audio" or "Preview.Archive")) || current.Contains(ext), MinWidth = 0 };
                children.Add(box);
                boxes.Add((box, ext));
                grid.Children.Add(box);
            }

            void SyncGroup()
            {
                int on = children.Count(c => c.IsChecked == true);
                groupBox.IsChecked = on == 0 ? false : on == children.Count ? true : null;
            }

            foreach (var child in children)
            {
                child.Click += (_, _) => SyncGroup();
            }

            groupBox.Click += (_, _) =>
            {
                // Clicking the group header toggles all; the indeterminate state is never entered by clicking.
                bool all = children.Any(c => c.IsChecked != true);
                foreach (var child in children) child.IsChecked = all;
                SyncGroup();
            };

            SyncGroup();
            var section = new StackPanel { Spacing = 4 };
            section.Children.Add(groupBox);
            section.Children.Add(grid);
            panel.Children.Add(section);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "파일 연결",
            Content = new ScrollViewer { Content = panel, MaxHeight = 480, Padding = new Thickness(0, 0, 16, 0) },
            PrimaryButtonText = "적용",
            SecondaryButtonText = "모두 해제",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };

        var result = await dialog.ShowAsync();
        try
        {
            switch (result)
            {
                case ContentDialogResult.Primary:
                    var selected = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Ext).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    await Task.Run(() => FileAssociation.Apply(selected));
                    if (selected.Count > 0)
                    {
                        var left = await Task.Run(() => FileAssociation.MakeDefault(selected));
                        await SetDefaultsAsync(root, owner, selected.Count, left);
                    }
                    break;
                case ContentDialogResult.Secondary:
                    await Task.Run(FileAssociation.Unregister);
                    break;
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"file association: {ex}");
            var error = new ContentDialog
            {
                XamlRoot = root,
                Title = "파일 연결",
                Content = $"등록하지 못했어요.\n{ex.Message}",
                CloseButtonText = "확인",
            };
            await error.ShowAsync();
        }
    }

    /// <summary>Asks Windows, one extension at a time, to make Preview the default (only the ones that aren't yet).</summary>
    private static async Task SetDefaultsAsync(XamlRoot root, nint owner, int total, List<string> pending)
    {
        if (pending.Count == 0)
        {
            await Message(root, $"{total}개 형식 모두 이제 Preview로 열려요.");
            return;
        }

        var ask = new ContentDialog
        {
            XamlRoot = root,
            Title = "기본 앱으로 지정",
            Content = new TextBlock
            {
                Text = $"{total - pending.Count}개는 Preview로 바꿨어요. {pending.Count}개 형식은 Windows가 보호해서 아직 다른 앱으로 열려요 ({string.Join(", ", pending.Take(12))}{(pending.Count > 12 ? " …" : "")}).\n\n" +
                       "'시작'을 누르면 Windows 선택 창이 형식마다 차례로 떠요. 목록에서 Preview를 고르고 '항상'(또는 확인)을 누르세요. " +
                       "중간에 창을 닫으면 거기서 멈춰요.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "시작",
            SecondaryButtonText = "설정 화면에서 할게요",
            CloseButtonText = "나중에",
            DefaultButton = ContentDialogButton.Primary,
        };
        switch (await ask.ShowAsync())
        {
            case ContentDialogResult.Secondary:
                await FileAssociation.OpenDefaultAppsSettingsAsync();
                return;
            case ContentDialogResult.None:
                return;
        }

        foreach (string ext in pending)
        {
            // Let the dialog above close before Windows' picker opens.
            await Task.Delay(150);
            if (!DefaultApp.ChooseDefault(ext, owner)) break;
        }

        int done = pending.Count(ext => DefaultApp.For("a" + ext).IsPreview);
        await Message(root, done == pending.Count
            ? $"{done}개 형식 모두 이제 Preview로 열려요."
            : $"{pending.Count}개 중 {done}개를 Preview로 바꿨어요. 나머지는 다시 '파일 연결'에서 '적용'을 누르면 이어서 할 수 있어요.");
    }

    private static async Task Message(XamlRoot root, string text) =>
        await new ContentDialog { XamlRoot = root, Title = "파일 연결", Content = text, CloseButtonText = "확인" }.ShowAsync();
}
