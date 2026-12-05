using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Win32;

namespace Preview.Music;

/// <summary>The ten-band equalizer: presets, on/off, and the panel opened from the ⋯ menu.</summary>
public sealed partial class MusicPlayerWindow
{
    private const string CustomPreset = "사용자 설정";

    private static readonly (string Name, double[] Gains)[] Presets =
    [
        ("기본 (평탄)", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
        ("저음 강조", [6, 5, 4, 2, 0, 0, 0, 0, 0, 0]),
        ("고음 강조", [0, 0, 0, 0, 0, 1, 2, 4, 5, 6]),
        ("보컬", [-2, -2, -1, 1, 3, 4, 3, 1, 0, -1]),
        ("록", [5, 4, 2, 0, -1, -1, 1, 3, 4, 5]),
        ("팝", [-1, 1, 3, 4, 3, 0, -1, -1, 0, 1]),
        ("재즈", [3, 2, 1, 2, -1, -1, 0, 1, 2, 3]),
        ("클래식", [4, 3, 2, 1, 0, 0, 0, 2, 3, 4]),
        ("댄스", [6, 5, 2, 0, 0, -1, 0, 2, 4, 4]),
        ("작은 스피커", [4, 4, 3, 2, 1, 0, 0, 1, 2, 2]),
    ];

    private string _eqPreset = Presets[0].Name;

    private void LoadEqualizerSettings(RegistryKey? key)
    {
        try
        {
            if (key?.GetValue("EqGains") is string gains)
            {
                var parts = gains.Split(';');
                for (int i = 0; i < parts.Length && i < AudioEngine.BandFrequencies.Length; i++)
                {
                    if (double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var db)) _player.SetBandGain(i, db);
                }
            }

            if (key?.GetValue("EqPreset") is string preset && preset.Length > 0) _eqPreset = preset;
            _player.EqualizerEnabled = key?.GetValue("EqOn") is int on && on != 0;
        }
        catch
        {
        }
    }

    private void SaveEqualizerSettings(RegistryKey key)
    {
        var gains = Enumerable.Range(0, AudioEngine.BandFrequencies.Length)
            .Select(i => _player.GetBandGain(i).ToString("0.#", CultureInfo.InvariantCulture));
        key.SetValue("EqGains", string.Join(';', gains), RegistryValueKind.String);
        key.SetValue("EqPreset", _eqPreset, RegistryValueKind.String);
        key.SetValue("EqOn", _player.EqualizerEnabled ? 1 : 0, RegistryValueKind.DWord);
    }

    private void ShowEqualizer(FrameworkElement anchor)
    {
        var bands = AudioEngine.BandFrequencies.Length;
        var sliders = new Slider[bands];
        var values = new TextBlock[bands];
        bool applyingPreset = false;

        var toggle = new ToggleSwitch { Header = null, OnContent = "켬", OffContent = "끔", IsOn = _player.EqualizerEnabled, MinWidth = 0 };
        var presets = new ComboBox { MinWidth = 150, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (name, _) in Presets) presets.Items.Add(name);
        presets.Items.Add(CustomPreset);
        presets.SelectedItem = presets.Items.Contains(_eqPreset) ? _eqPreset : CustomPreset;

        var grid = new Grid { ColumnSpacing = 2, Margin = new Thickness(0, 8, 0, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(150) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < bands; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            int band = i;

            var value = new TextBlock { FontSize = 10, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center };
            values[i] = value;
            Grid.SetColumn(value, i);
            grid.Children.Add(value);

            var slider = new Slider
            {
                Orientation = Orientation.Vertical,
                Minimum = -AudioEngine.MaxGainDb,
                Maximum = AudioEngine.MaxGainDb,
                StepFrequency = 0.5,
                SmallChange = 0.5,
                LargeChange = 3,
                Value = _player.GetBandGain(i),
                HorizontalAlignment = HorizontalAlignment.Center,
                IsThumbToolTipEnabled = false,
            };
            sliders[i] = slider;
            slider.ValueChanged += (_, e) =>
            {
                _player.SetBandGain(band, e.NewValue);
                values[band].Text = FormatDb(e.NewValue);
                if (!applyingPreset)
                {
                    _eqPreset = CustomPreset;
                    presets.SelectedItem = CustomPreset;
                    if (!toggle.IsOn) toggle.IsOn = true; // moving a band means you want to hear it
                }
            };
            value.Text = FormatDb(slider.Value);
            Grid.SetRow(slider, 1);
            Grid.SetColumn(slider, i);
            grid.Children.Add(slider);

            float hz = AudioEngine.BandFrequencies[i];
            var label = new TextBlock
            {
                Text = hz >= 1000 ? $"{hz / 1000:0.#}k" : $"{hz:0}",
                FontSize = 11,
                Opacity = 0.6,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetRow(label, 2);
            Grid.SetColumn(label, i);
            grid.Children.Add(label);
        }

        void SetEnabledLook() => grid.Opacity = toggle.IsOn ? 1 : 0.45;
        SetEnabledLook();
        toggle.Toggled += (_, _) =>
        {
            _player.EqualizerEnabled = toggle.IsOn;
            SetEnabledLook();
        };

        presets.SelectionChanged += (_, _) =>
        {
            if (presets.SelectedItem is not string name || name == CustomPreset) return;
            var preset = Presets.FirstOrDefault(p => p.Name == name);
            if (preset.Gains is null) return;
            _eqPreset = name;
            applyingPreset = true;
            for (int i = 0; i < bands; i++) sliders[i].Value = preset.Gains[i];
            applyingPreset = false;
            if (!toggle.IsOn) toggle.IsOn = true;
        };

        var reset = new Button { Content = "초기화", VerticalAlignment = VerticalAlignment.Center };
        reset.Click += (_, _) => presets.SelectedItem = Presets[0].Name;

        var top = new Grid { ColumnSpacing = 8 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock { Text = "이퀄라이저", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        titleRow.Children.Add(toggle);
        top.Children.Add(titleRow);
        Grid.SetColumn(presets, 1);
        top.Children.Add(presets);
        Grid.SetColumn(reset, 2);
        top.Children.Add(reset);

        var panel = new StackPanel { Spacing = 4, Width = 360 };
        panel.Children.Add(top);
        panel.Children.Add(grid);
        panel.Children.Add(new TextBlock { Text = "각 밴드 ±12dB", FontSize = 11, Opacity = 0.45, HorizontalAlignment = HorizontalAlignment.Right });

        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Top };
        flyout.Closed += (_, _) => SaveSettings();
        flyout.ShowAt(anchor);
    }

    private static string FormatDb(double db) => db == 0 ? "0" : db.ToString("+0.#;-0.#", CultureInfo.InvariantCulture);
}
