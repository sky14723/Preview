using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Preview.Shell;

/// <summary>"파일 연결" settings: pick which file types open with Preview.</summary>
public static class FileAssociationDialog
{
    public static async Task ShowAsync(XamlRoot root)
    {
        var current = FileAssociation.GetRegisteredExtensions();
        bool firstTime = current.Count == 0;
        var boxes = new List<(CheckBox Box, string Ext)>();

        var panel = new StackPanel { Spacing = 14 };
        panel.Children.Add(new TextBlock
        {
            Text = "Preview로 열 파일 형식을 고르세요. '적용'을 누르면 Windows에 등록되고 기본 앱 설정 화면이 열려요. " +
                   "Windows는 앱이 스스로 기본 앱이 되는 걸 막아두어서, 설정 화면에서 Preview를 한 번 골라 주셔야 해요.",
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
            PrimaryButtonText = "적용하고 설정 열기",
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
                    if (selected.Count > 0) await FileAssociation.OpenDefaultAppsSettingsAsync();
                    break;
                case ContentDialogResult.Secondary:
                    await Task.Run(FileAssociation.Unregister);
                    break;
            }
        }
        catch (Exception ex)
        {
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
}
