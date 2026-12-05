using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Preview.Shell;

namespace Preview;

/// <summary>Photo viewer extras: delete the photo, set it as the desktop background.</summary>
public sealed partial class MainWindow
{
    private void DeletePhoto_Click(object sender, RoutedEventArgs e) => _ = DeleteCurrentPhotoAsync(permanent: false);

    private void Wallpaper_Click(object sender, RoutedEventArgs e) => _ = SetWallpaperAsync();

    /// <summary>Delete: to the Recycle Bin (Shift: for good), then on to the next photo.</summary>
    private async Task DeleteCurrentPhotoAsync(bool permanent)
    {
        if (_nav.Current is not { } path) return;
        if (Archives.ArchivePath.IsVirtual(path))
        {
            StatusFile.Text = "압축 파일 안의 사진은 지울 수 없어요.";
            return;
        }

        try
        {
            StopSlideshow();
            nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            await FileOperations.DeleteAsync(hwnd, [path], permanent);
            if (File.Exists(path)) return; // cancelled

            _cache.Retain(_nav.Files.Where(f => !string.Equals(f, path, StringComparison.OrdinalIgnoreCase)));
            int thumb = _thumbs.ToList().FindIndex(t => string.Equals(t.FilePath, path, StringComparison.OrdinalIgnoreCase));
            _nav.Remove(path);
            if (thumb >= 0) _thumbs.RemoveAt(thumb);
            if (_nav.Current is null)
            {
                BackToBrowser();
                return;
            }

            await ShowCurrentAsync();
            StatusFile.Text = permanent ? $"{Path.GetFileName(path)}을(를) 지웠어요." : $"{Path.GetFileName(path)}을(를) 휴지통으로 보냈어요.";
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"delete photo: {ex.Message}");
            StatusFile.Text = $"지우지 못했어요. {ex.Message}";
        }
    }

    /// <summary>Makes the current photo the desktop background (formats Windows can't use go through a PNG copy).</summary>
    private async Task SetWallpaperAsync()
    {
        if (_nav.Current is not { } path || _current is not { } image) return;
        try
        {
            string source = path;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (Archives.ArchivePath.IsVirtual(path) || ext is not (".jpg" or ".jpeg" or ".jfif" or ".png" or ".bmp"))
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview");
                Directory.CreateDirectory(folder);
                source = Path.Combine(folder, "wallpaper.png");
                await image.Bitmap.SaveAsync(source, Microsoft.Graphics.Canvas.CanvasBitmapFileFormat.Png);
            }

            bool ok = await Task.Run(() => SystemParametersInfoW(0x0014 /* SPI_SETDESKWALLPAPER */, 0, source, 0x01 | 0x02));
            StatusFile.Text = ok ? "바탕 화면 배경으로 정했어요." : "바탕 화면 배경으로 정하지 못했어요.";
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"wallpaper: {ex.Message}");
            StatusFile.Text = $"바탕 화면 배경으로 정하지 못했어요. {ex.Message}";
        }
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfoW(uint action, uint param, string value, uint winIni);
}
