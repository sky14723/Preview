using Microsoft.Graphics.Canvas;
using Windows.Graphics.Imaging;
using Windows.Storage;
using System.Runtime.InteropServices.WindowsRuntime;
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

    /// <summary>True for a camera RAW shown through the JPEG the camera embedded in it.</summary>
    public bool FromEmbeddedPreview { get; init; }

    /// <summary>EXIF and other photo details; empty when the file has none.</summary>
    public ImageMetadata Metadata { get; init; } = new();

    public void Dispose() => Bitmap.Dispose();
}

/// <summary>Decodes files through WIC (the codecs built into Windows) into GPU bitmaps.</summary>
public static class ImageLoader
{
    public static async Task<IRandomAccessStream> ToStreamAsync(byte[] data)
    {
        var memory = new InMemoryRandomAccessStream();
        await memory.WriteAsync(data.AsBuffer());
        memory.Seek(0);
        return memory;
    }

    /// <summary>A small picture for list thumbnails, decoded straight from bytes.</summary>
    public static async Task<Microsoft.UI.Xaml.Media.ImageSource?> ThumbnailFromBytesAsync(byte[] data, uint size)
    {
        using var stream = await ToStreamAsync(data);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        double scale = Math.Min(1.0, (double)size / Math.Max(1, Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight)));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale),
            ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale),
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        using var pixels = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        var source = new Microsoft.UI.Xaml.Media.Imaging.SoftwareBitmapSource();
        await source.SetBitmapAsync(pixels);
        return source;
    }

    public static async Task<LoadedImage> LoadAsync(string path, CanvasDevice device)
    {
        long fileSize;
        byte[]? inMemory = null;
        IRandomAccessStream stream;
        if (Archives.ArchivePath.TryParse(path, out var archive, out var key))
        {
            // A picture inside a zip/7z/rar: read it into memory, no unpacking to disk.
            inMemory = Archives.ArchiveStore.Read(archive, key);
            fileSize = inMemory.Length;
            stream = await ToStreamAsync(inMemory);
        }
        else
        {
            fileSize = new FileInfo(path).Length;
            stream = await FileRandomAccessStream.OpenAsync(path, FileAccessMode.Read);
        }

        BitmapDecoder decoder;
        bool embedded = false;
        int rawOrientation = 1;
        try
        {
            decoder = await BitmapDecoder.CreateAsync(stream);
        }
        catch (Exception) when (RawPreview.IsRaw(path))
        {
            // No RAW codec installed (Store: "Raw Image Extension"): use the camera's embedded JPEG.
            stream.Dispose();
            byte[] data = inMemory ?? await File.ReadAllBytesAsync(path);
            byte[] jpeg = RawPreview.ExtractJpeg(data) ?? throw new NotSupportedException(
                "이 RAW 파일을 열 수 없어요. Microsoft Store의 \"Raw Image Extension\"(무료)을 설치하면 볼 수 있어요.");
            rawOrientation = RawPreview.ReadOrientation(data);
            stream = await ToStreamAsync(jpeg);
            decoder = await BitmapDecoder.CreateAsync(stream);
            embedded = true;
        }

        using var streamScope = stream;
        var metadata = await ImageMetadata.ReadAsync(decoder);
        uint width = decoder.OrientedPixelWidth;
        uint height = decoder.OrientedPixelHeight;

        var transform = new BitmapTransform();
        if (embedded && rawOrientation is 3 or 6 or 8)
        {
            // The embedded JPEG usually has no orientation of its own; apply the RAW's.
            transform.Rotation = rawOrientation switch
            {
                3 => BitmapRotation.Clockwise180Degrees,
                6 => BitmapRotation.Clockwise90Degrees,
                _ => BitmapRotation.Clockwise270Degrees,
            };
            if (rawOrientation is 6 or 8) (width, height) = (decoder.PixelHeight, decoder.PixelWidth);
        }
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
                FromEmbeddedPreview = embedded,
                Metadata = metadata,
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
