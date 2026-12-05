using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Preview.Music;

/// <summary>One row of the play list: playing mark, title, artist · album, length.</summary>
public sealed partial class MusicTrackItem : Grid
{
    private readonly FontIcon _mark = new() { FontSize = 12, Glyph = "", Visibility = Visibility.Collapsed };
    private readonly TextBlock _title = new() { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _subtitle = new() { FontSize = 11, Opacity = 0.55, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _duration = new() { FontSize = 11, Opacity = 0.55, VerticalAlignment = VerticalAlignment.Center };
    private MusicTrack? _track;

    public MusicTrackItem()
    {
        Padding = new Thickness(0, 6, 0, 6);
        ColumnSpacing = 10;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var accent) && accent is Microsoft.UI.Xaml.Media.Brush brush)
            _mark.Foreground = brush;
        var text = new StackPanel();
        text.Children.Add(_title);
        text.Children.Add(_subtitle);
        SetColumn(text, 1);
        SetColumn(_duration, 2);
        Children.Add(_mark);
        Children.Add(text);
        Children.Add(_duration);

        DataContextChanged += (_, args) =>
        {
            if (_track is not null) _track.PropertyChanged -= Track_PropertyChanged;
            _track = args.NewValue as MusicTrack;
            if (_track is not null) _track.PropertyChanged += Track_PropertyChanged;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            if (_track is not null) _track.PropertyChanged -= Track_PropertyChanged;
        };
        Loaded += (_, _) =>
        {
            if (_track is not null)
            {
                _track.PropertyChanged -= Track_PropertyChanged;
                _track.PropertyChanged += Track_PropertyChanged;
                Refresh();
            }
        };
    }

    private void Track_PropertyChanged(object? sender, PropertyChangedEventArgs e) => DispatcherQueue.TryEnqueue(Refresh);

    private void Refresh()
    {
        _title.Text = _track?.Title ?? string.Empty;
        _subtitle.Text = _track?.Subtitle ?? string.Empty;
        _duration.Text = _track?.DurationText ?? string.Empty;
        bool current = _track?.IsCurrent == true;
        _mark.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        _title.FontWeight = current ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
    }
}
