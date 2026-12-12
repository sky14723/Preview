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

    /// <summary>Animation frames (GIF, animated WebP), already composed to full size; null for a still image.</summary>
    public IReadOnlyList<AnimationFrame>? Frames { get; init; }

    public void Dispose()
    {
        Bitmap.Dispose();
        if (Frames is not null)
        {
            foreach (var f in Frames)
            {
                if (!ReferenceEquals(f.Bitmap, Bitmap)) f.Bitmap.Dispose();
            }
        }
    }
}

public sealed record AnimationFrame(CanvasBitmap Bitmap, TimeSpan Delay);

/// <summary>Decodes files through WIC (the codecs built into Windows) into GPU bitmaps.</summary>
public static partial class ImageLoader
{
    public static async Task<IRandomAccessStream> ToStreamAsync(byte[] data)
    {
        var memory = new InMemoryRandomAccessStream();
        await memory.WriteAsync(data.AsBuffer());
        memory.Seek(0);
        return memory;
    }

    /// <summary>
    /// A stream WIC can decode for <paramref name="path"/>: the file itself, a picture inside an archive,
    /// or a Photoshop file's flattened picture.
    /// </summary>
    public static async Task<IRandomAccessStream> OpenStreamAsync(string path)
    {
        if (Archives.ArchivePath.TryParse(path, out var archive, out var key))
        {
            byte[] data = await Task.Run(() => Archives.ArchiveStore.Read(archive, key));
            return Psd.IsPsd(key) ? await Psd.ToBitmapStreamAsync(data) : await ToStreamAsync(data);
        }

        if (Psd.IsPsd(path)) return await Psd.ToBitmapStreamAsync(await File.ReadAllBytesAsync(path));
        return await FileRandomAccessStream.OpenAsync(path, FileAccessMode.Read);
    }

    /// <summary>A small picture for list thumbnails, decoded straight from bytes.</summary>
    public static async Task<Microsoft.UI.Xaml.Media.ImageSource?> ThumbnailFromBytesAsync(byte[] data, uint size)
    {
        using var stream = await ToStreamAsync(data);
        return await ThumbnailFromStreamAsync(stream, size);
    }

    /// <summary>A small picture for list thumbnails.</summary>
    public static async Task<Microsoft.UI.Xaml.Media.ImageSource?> ThumbnailFromStreamAsync(IRandomAccessStream stream, uint size)
    {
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

        if (Psd.IsPsd(path))
        {
            // Photoshop: Windows has no codec, so the flattened picture is turned into a BMP first.
            byte[] data = inMemory ?? await File.ReadAllBytesAsync(path);
            stream.Dispose();
            stream = await Psd.ToBitmapStreamAsync(data);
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

        IReadOnlyList<AnimationFrame>? frames = null;
        if (decoder.FrameCount > 1 && !downscaled && (decoder.DecoderInformation?.CodecId == BitmapDecoder.GifDecoderId || decoder.DecoderInformation?.CodecId == BitmapDecoder.WebpDecoderId))
        {
            try
            {
                frames = await LoadFramesAsync(decoder, device);
            }
            catch (Exception ex)
            {
                Diagnostics.Write($"animation frames {path}: {ex.Message}");
            }
        }

        using (pixels)
        {
            return new LoadedImage
            {
                Bitmap = frames is { Count: > 1 } ? frames[0].Bitmap : FromPixels(device, pixels),
                Frames = frames is { Count: > 1 } ? frames : null,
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

public static partial class ImageLoader
{
    /// <summary>
    /// A GPU bitmap at 96 DPI whatever the file says, so one unit is one pixel everywhere we draw.
    /// (A 72-DPI PNG otherwise came out enlarged and cut off.)
    /// </summary>
    private static CanvasBitmap FromPixels(CanvasDevice device, SoftwareBitmap pixels)
    {
        if (pixels.DpiX != 96 || pixels.DpiY != 96)
        {
            pixels.DpiX = 96;
            pixels.DpiY = 96;
        }

        return CanvasBitmap.CreateFromSoftwareBitmap(device, pixels);
    }

    /// <summary>Animations bigger than this (all frames together) only show their first frame.</summary>
    private const long MaxAnimationBytes = 400L * 1024 * 1024;

    private static async Task<T?> PropertyAsync<T>(BitmapPropertiesView props, string name)
    {
        try
        {
            var found = await props.GetPropertiesAsync([name]);
            if (found.TryGetValue(name, out var value) && value.Value is not null)
            {
                return (T)Convert.ChangeType(value.Value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch (Exception)
        {
        }

        return default;
    }

    /// <summary>
    /// Composes every frame onto the logical screen the way browsers do: each frame is drawn at its
    /// offset, then cleared (disposal 2) or restored (disposal 3) before the next one.
    /// </summary>
    private static async Task<IReadOnlyList<AnimationFrame>?> LoadFramesAsync(BitmapDecoder decoder, CanvasDevice device)
    {
        uint width = await PropertyAsync<uint>(decoder.BitmapContainerProperties, "/logscrdesc/Width");
        uint height = await PropertyAsync<uint>(decoder.BitmapContainerProperties, "/logscrdesc/Height");
        if (width == 0 || height == 0)
        {
            width = decoder.PixelWidth;
            height = decoder.PixelHeight;
        }

        long frameBytes = (long)width * height * 4;
        if (frameBytes <= 0) return null;
        int count = (int)Math.Min(decoder.FrameCount, Math.Max(1, MaxAnimationBytes / frameBytes));
        if (count < 2) return null;

        var frames = new List<AnimationFrame>(count);
        using var canvas = new CanvasRenderTarget(device, width, height, 96);
        using (var clear = canvas.CreateDrawingSession()) clear.Clear(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        try
        {
            for (uint i = 0; i < count; i++)
            {
                var frame = await decoder.GetFrameAsync(i);
                var props = frame.BitmapProperties;
                float left = await PropertyAsync<ushort>(props, "/imgdesc/Left");
                float top = await PropertyAsync<ushort>(props, "/imgdesc/Top");
                int delay = await PropertyAsync<ushort>(props, "/grctlext/Delay");
                int disposal = await PropertyAsync<byte>(props, "/grctlext/Disposal");

                using var pixels = await frame.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                using var part = FromPixels(device, pixels);

                CanvasBitmap? saved = disposal == 3 ? CanvasBitmap.CreateFromBytes(device, canvas.GetPixelBytes(), (int)width, (int)height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized) : null;
                using (var ds = canvas.CreateDrawingSession()) ds.DrawImage(part, left, top);

                var snapshot = CanvasBitmap.CreateFromBytes(device, canvas.GetPixelBytes(), (int)width, (int)height, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized);

                // Browsers treat 0 and 1 (hundredths of a second) as 100 ms.
                frames.Add(new AnimationFrame(snapshot, TimeSpan.FromMilliseconds(delay <= 1 ? 100 : delay * 10)));

                using (var ds = canvas.CreateDrawingSession())
                {
                    ds.Blend = CanvasBlend.Copy;
                    if (disposal == 2) ds.FillRectangle(left, top, part.SizeInPixels.Width, part.SizeInPixels.Height, Windows.UI.Color.FromArgb(0, 0, 0, 0));
                    else if (saved is not null) ds.DrawImage(saved);
                }

                saved?.Dispose();
            }
        }
        catch
        {
            foreach (var f in frames) f.Bitmap.Dispose();
            throw;
        }

        return frames;
    }

    /// <summary>A quick, smaller decode shown while the full picture is still loading.</summary>
    public static async Task<CanvasBitmap> LoadScaledAsync(string path, CanvasDevice device, uint maxEdge)
    {
        using (var stream = await OpenStreamAsync(path))
        {
            var decoder = await BitmapDecoder.CreateAsync(stream);
            double scale = Math.Min(1.0, (double)maxEdge / Math.Max(1, Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight)));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, decoder.PixelWidth * scale),
                ScaledHeight = (uint)Math.Max(1, decoder.PixelHeight * scale),
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            using var pixels = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            return FromPixels(device, pixels);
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
