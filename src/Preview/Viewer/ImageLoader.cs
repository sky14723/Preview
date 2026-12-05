using Microsoft.Graphics.Canvas;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Preview.Viewer;

public sealed class LoadedImage : IDisposable
{
    public required CanvasBitmap Bitmap { get; init; }

    /// <summary>Original size after EXIF orientation.</summary>
    public uint PixelWidth { get; init; }

    public uint PixelHeight { get; init; }

    public long FileSize { get; init; }

    /// <summary>True when the image was larger than the GPU texture limit and was decoded smaller.</summary>
    public bool Downscaled { get; init; }

    public uint FrameCount { get; init; }

    public void Dispose() => Bitmap.Dispose();
}

/// <summary>Decodes files through WIC (the codecs built into Windows) into GPU bitmaps.</summary>
public static class ImageLoader
{
    public static async Task<LoadedImage> LoadAsync(string path, CanvasDevice device)
    {
        long fileSize = new FileInfo(path).Length;

        using IRandomAccessStream stream = await FileRandomAccessStream.OpenAsync(path, FileAccessMode.Read);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);

        uint width = decoder.OrientedPixelWidth;
        uint height = decoder.OrientedPixelHeight;

        var transform = new BitmapTransform();
        bool downscaled = false;
        int maxSize = device.MaximumBitmapSizeInPixels;
        if (width > maxSize || height > maxSize)
        {
            double scale = (double)maxSize / Math.Max(width, height);
            transform.ScaledWidth = (uint)Math.Max(1, Math.Floor(decoder.PixelWidth * scale));
            transform.ScaledHeight = (uint)Math.Max(1, Math.Floor(decoder.PixelHeight * scale));
            transform.InterpolationMode = BitmapInterpolationMode.Fant;
            downscaled = true;
        }

        SoftwareBitmap pixels;
        try
        {
            pixels = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        }
        catch (Exception)
        {
            // Some codecs reject color management; fall back to raw pixels.
            pixels = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        }

        using (pixels)
        {
            return new LoadedImage
            {
                Bitmap = CanvasBitmap.CreateFromSoftwareBitmap(device, pixels),
                PixelWidth = width,
                PixelHeight = height,
                FileSize = fileSize,
                Downscaled = downscaled,
                FrameCount = decoder.FrameCount,
            };
        }
    }
}

/// <summary>
/// Holds the current image and its neighbours so next/previous feels instant.
/// Everything else is released right away to keep memory low.
/// Only used from the UI thread.
/// </summary>
public sealed class ImageCache
{
    private readonly Dictionary<string, Task<LoadedImage>> _entries = new(StringComparer.OrdinalIgnoreCase);

    public Task<LoadedImage> Get(string path)
    {
        if (!_entries.TryGetValue(path, out var task) || task.IsFaulted || task.IsCanceled)
        {
            task = Task.Run(() => ImageLoader.LoadAsync(path, CanvasDevice.GetSharedDevice()));
            _entries[path] = task;
        }

        return task;
    }

    public void Retain(IEnumerable<string> keep)
    {
        var keepSet = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
        foreach (var key in _entries.Keys.Where(k => !keepSet.Contains(k)).ToList())
        {
            var task = _entries[key];
            _entries.Remove(key);
            _ = task.ContinueWith(
                static t =>
                {
                    if (t.IsCompletedSuccessfully) t.Result.Dispose();
                },
                TaskScheduler.Default);
        }
    }

    public void Clear() => Retain([]);
}
