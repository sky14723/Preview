using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Preview.Shell;

/// <summary>
/// Gets thumbnails and icons from Windows (the same cache Explorer uses),
/// so we never decode full images just to show a small preview.
/// Call from the UI thread.
/// </summary>
public static class ThumbnailLoader
{
    private static readonly SemaphoreSlim s_gate = new(6);

    public static async Task<ImageSource?> LoadAsync(string path, bool isFolder, uint size)
    {
        await s_gate.WaitAsync();
        try
        {
            if (!isFolder && (Archives.ArchivePath.TryParse(path, out _, out _) || Viewer.Psd.IsPsd(path)))
            {
                // Windows has no thumbnails for these (Photoshop files only with Photoshop installed).
                using var stream = await Viewer.ImageLoader.OpenStreamAsync(path);
                return await Viewer.ImageLoader.ThumbnailFromStreamAsync(stream, size);
            }

            StorageItemThumbnail? thumb;
            if (isFolder)
            {
                var folder = await StorageFolder.GetFolderFromPathAsync(path);
                thumb = await folder.GetThumbnailAsync(ThumbnailMode.SingleItem, size, ThumbnailOptions.ResizeThumbnail);
            }
            else
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, size, ThumbnailOptions.ResizeThumbnail);
            }

            if (thumb is null) return null;
            using (thumb)
            {
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(thumb);
                return bitmap;
            }
        }
        catch (Exception)
        {
            // Missing codec, file moved, access denied: just show no thumbnail.
            return null;
        }
        finally
        {
            s_gate.Release();
        }
    }
}
