namespace Preview.Documents.Slides;

/// <summary>Anything the slide/page view can show: PowerPoint slides or paginated Word/Hangul pages.</summary>
public interface IPagedSource : IDisposable
{
    /// <summary>Page width in points.</summary>
    double Width { get; }

    /// <summary>Page height in points.</summary>
    double Height { get; }

    int SlideCount { get; }

    Slide GetSlide(int index);

    byte[]? GetMedia(string partPath);
}
