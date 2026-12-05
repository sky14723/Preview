using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Preview.Update;

/// <summary>"새 버전이 있어요" prompt, download progress, then hand-off to the updater.</summary>
public static class UpdateDialog
{
    private static bool s_busy;

    /// <summary>Checks for an update. <paramref name="manual"/>: the user asked, so also say when there's none
    /// and ignore "later".</summary>
    public static async Task CheckAsync(XamlRoot root, bool manual)
    {
        if (manual)
        {
            UpdateWindow.Open();
            return;
        }

        if (s_busy || !UpdateService.AutoCheck) return;
        s_busy = true;
        try
        {
            if (!manual) UpdateService.CleanUp();
            var info = await UpdateService.CheckAsync();
            if (info is null)
            {
                if (manual) await MessageAsync(root, "업데이트 확인", $"최신 버전을 쓰고 있어요. (버전 {UpdateService.CurrentText})");
                return;
            }

            if (!manual && UpdateService.IsSnoozed(info.Version)) return;
            if (!UpdateService.CanUpdate)
            {
                if (manual) await MessageAsync(root, "업데이트 확인", $"새 버전 {info.Version.ToString(3)}이 있지만, 이 복사본에는 업데이트 프로그램이 없어요. 설치 프로그램으로 다시 설치해 주세요.");
                return;
            }

            var panel = new StackPanel { Spacing = 10, MaxWidth = 460 };
            panel.Children.Add(new TextBlock
            {
                Text = $"{AppInfo.DisplayName} {info.Version.ToString(3)}이 나왔어요. 지금 쓰는 버전은 {UpdateService.CurrentText}이에요.",
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrWhiteSpace(info.Notes))
            {
                panel.Children.Add(new ScrollViewer
                {
                    MaxHeight = 220,
                    Content = new TextBlock { Text = info.Notes.Trim(), TextWrapping = TextWrapping.Wrap, Opacity = 0.8, IsTextSelectionEnabled = true },
                });
            }

            panel.Children.Add(new TextBlock
            {
                Text = "업데이트하면 열려 있는 미리보기 창이 모두 닫혔다가 새 버전으로 다시 열려요.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.7,
            });

            var ask = new ContentDialog
            {
                XamlRoot = root,
                Title = "새 버전이 있어요",
                Content = panel,
                PrimaryButtonText = "지금 업데이트",
                CloseButtonText = "나중에",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await ask.ShowAsync() != ContentDialogResult.Primary)
            {
                UpdateService.Snooze(info.Version);
                return;
            }

            string? zip = await DownloadAsync(root, info);
            if (zip is null) return;
            UpdateService.LaunchUpdaterAndExit(zip);
        }
        catch (Exception ex)
        {
            await MessageAsync(root, "업데이트하지 못했어요", ex.Message);
        }
        finally
        {
            s_busy = false;
        }
    }

    private static async Task<string?> DownloadAsync(XamlRoot root, UpdateInfo info)
    {
        using var cts = new CancellationTokenSource();
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, IsIndeterminate = true, MinWidth = 320 };
        var label = new TextBlock { Text = info.Size > 0 ? $"{info.Size / 1024.0 / 1024.0:N1} MB" : string.Empty, FontSize = 12, Opacity = 0.7 };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(bar);
        panel.Children.Add(label);
        var dialog = new ContentDialog { XamlRoot = root, Title = $"{info.Version.ToString(3)} 내려받는 중…", Content = panel, CloseButtonText = "취소" };
        bool finished = false;
        dialog.Closing += (_, _) =>
        {
            if (!finished) cts.Cancel();
        };
        var progress = new Progress<double>(v =>
        {
            bar.IsIndeterminate = false;
            bar.Value = v;
            label.Text = $"{v:P0}";
        });

        var shown = dialog.ShowAsync();
        string? zip = null;
        Exception? failure = null;
        try
        {
            zip = await UpdateService.DownloadAsync(info, progress, cts.Token);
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
        if (failure is not null) await MessageAsync(root, "업데이트를 내려받지 못했어요", failure.Message);
        return cts.IsCancellationRequested ? null : zip;
    }

    private static async Task MessageAsync(XamlRoot root, string title, string text)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "확인",
        };
        try { await dialog.ShowAsync(); } catch { }
    }
}
