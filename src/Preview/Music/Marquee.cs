using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Preview.Music;

/// <summary>
/// Keeps a TextBlock on one line; when the text is wider than its room it scrolls sideways
/// in a loop (pause, scroll one length plus a gap, start over) instead of wrapping or trimming.
/// </summary>
internal sealed class Marquee
{
    private const double Gap = 48;
    private const double PixelsPerSecond = 32;
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);

    private readonly TextBlock _text;
    private readonly TextBlock _copy;
    private readonly Grid _host;
    private readonly TranslateTransform _shift = new();
    private readonly RectangleGeometry _clip = new();
    private Storyboard? _story;
    private double _lastText = -1, _lastHost = -1;

    private Marquee(TextBlock text, Panel parent)
    {
        _text = text;
        int index = parent.Children.IndexOf(text);
        parent.Children.RemoveAt(index);

        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.None;
        text.MaxLines = 1;

        _copy = new TextBlock
        {
            FontSize = text.FontSize,
            FontWeight = text.FontWeight,
            Opacity = 1,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(Gap, 0, 0, 0),
            Visibility = Visibility.Collapsed,
        };

        // On a Canvas the text is measured at full width and never laid out (or clipped) to the room it has;
        // the host Grid takes the text's height and clips to its own bounds.
        var row = new StackPanel { Orientation = Orientation.Horizontal, RenderTransform = _shift, HorizontalAlignment = HorizontalAlignment.Left };
        row.Children.Add(text);
        row.Children.Add(_copy);

        _host = new Grid { Clip = _clip, Margin = text.Margin, Opacity = text.Opacity };
        text.Margin = new Thickness(0);
        text.Opacity = 1;
        var canvas = new Canvas();
        canvas.Children.Add(row);
        _host.Children.Add(canvas);
        parent.Children.Insert(index, _host);

        _host.SizeChanged += (_, _) => Update();
        text.SizeChanged += (_, _) =>
        {
            _host.Height = _text.ActualHeight;
            Update();
        };
        text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
        {
            _copy.Text = _text.Text;
            _lastText = -1;
            Update();
        });
        _copy.Text = text.Text;
        _host.Height = text.FontSize * 1.4;
    }

    /// <summary>
    /// Call once the window's content is loaded (the element's parent isn't known before that).
    /// Never throws: if anything is off, the text just stays as it was.
    /// </summary>
    public static void Attach(TextBlock text)
    {
        try
        {
            var parent = (text.Parent ?? VisualTreeHelper.GetParent(text)) as Panel;
            if (parent is null || parent.Children.IndexOf(text) < 0)
            {
                Diagnostics.Write("marquee: no panel parent");
                return;
            }

            _ = new Marquee(text, parent);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"marquee: {ex}");
        }
    }

    private void Update()
    {
        try
        {
            UpdateCore();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"marquee update: {ex}");
        }
    }

    private void UpdateCore()
    {
        double hostWidth = _host.ActualWidth;
        double textWidth = _text.ActualWidth;
        _clip.Rect = new Windows.Foundation.Rect(0, 0, Math.Max(0, hostWidth), Math.Max(0, _host.ActualHeight));
        if (Math.Abs(hostWidth - _lastHost) < 0.5 && Math.Abs(textWidth - _lastText) < 0.5) return;
        _lastHost = hostWidth;
        _lastText = textWidth;

        _story?.Stop();
        _story = null;
        _shift.X = 0;

        bool overflow = hostWidth > 0 && textWidth > hostWidth + 1;
        _copy.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        if (!overflow) return;

        double distance = textWidth + Gap;
        var travel = TimeSpan.FromSeconds(distance / PixelsPerSecond);
        var animation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0 });
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(Pause), Value = 0 });
        animation.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(Pause + travel), Value = -distance });
        Storyboard.SetTarget(animation, _shift);
        Storyboard.SetTargetProperty(animation, "X");

        _story = new Storyboard();
        _story.Children.Add(animation);
        _story.Begin();
    }
}
