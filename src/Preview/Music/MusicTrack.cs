using System.ComponentModel;
using Microsoft.UI.Xaml;

namespace Preview.Music;

/// <summary>One song in the play list. Tags fill in lazily after the list shows.</summary>
public sealed partial class MusicTrack : INotifyPropertyChanged
{
    private string _title;
    private string _subtitle = string.Empty;
    private string _durationText = string.Empty;
    private bool _isCurrent;

    public MusicTrack(string path)
    {
        FilePath = path;
        _title = Path.GetFileNameWithoutExtension(path);
    }

    public string FilePath { get; }

    public bool TagsLoaded { get; set; }

    public MusicInfo? Info { get; set; }

    public string Title
    {
        get => _title;
        set => Set(ref _title, value, nameof(Title));
    }

    public string Subtitle
    {
        get => _subtitle;
        set => Set(ref _subtitle, value, nameof(Subtitle));
    }

    public string DurationText
    {
        get => _durationText;
        set => Set(ref _durationText, value, nameof(DurationText));
    }

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TitleWeight)));
        }
    }

    public Visibility CurrentVisibility => _isCurrent ? Visibility.Visible : Visibility.Collapsed;

    public Windows.UI.Text.FontWeight TitleWeight => _isCurrent ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref string field, string value, string name)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
