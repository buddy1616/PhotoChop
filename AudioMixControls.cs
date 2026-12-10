using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private AudioMix CurrentAudioMix(string layerId, int? track)
    {
        var layer = active?.Engine.Current?.AllLayers().FirstOrDefault(item => item.Id == layerId);
        return (track is { } index ? layer?.AudioTrackMixes?.GetValueOrDefault(index) : layer?.AudioMix) ?? new();
    }

    private void ChangeAudioMix(string layerId, int? track, Func<AudioMix, AudioMix> change, bool allKeyframes = false)
    {
        var current = CurrentAudioMix(layerId, track);
        var updated = change(current);
        if (updated != current) Run("audio.mix", new AudioMixEdit(updated, track, allKeyframes), layerId);
    }

    private static ToggleButton TrackToggle(string title, string tip, bool selected, Action change)
    {
        var button = new ToggleButton { Content = new TextBlock { Text = title,
            Foreground = selected ? title == "S" ? Brushes.LimeGreen : Brushes.Red : Brushes.Gray },
            ToolTip = tip, IsChecked = selected,
            Width = 23, MinWidth = 0, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 0, 0) };
        button.Click += (_, _) => change();
        return button;
    }

    private void EditAudioMix(string layerId, int? track = null, Window? owner = null, bool allKeyframes = false)
    {
        var initial = CurrentAudioMix(layerId, track);
        var panel = new StackPanel { Margin = new Thickness(14) };
        var dialog = new Window { Owner = owner ?? EditorOwner, Title = track is null ? "Audio Layer Mix" : "Audio Track Mix",
            Width = 390, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Content = panel };
        Slider Field(string title, double value, double minimum, double maximum)
        {
            var field = StyleFields.Range(value, minimum, maximum);
            panel.Children.Add(new Label { Content = title, Target = field.Input });
            panel.Children.Add(field.Row);
            return field.Slider;
        }
        var volume = Field("Volume (%)", initial.Volume * 100, 0, 100);
        var pan = Field("Pan", initial.Pan * 100, -100, 100);
        var bass = Field("Bass (dB)", initial.BassDb, -24, 24);
        var mid = Field("Mid (dB)", initial.MidDb, -24, 24);
        var treble = Field("Treble (dB)", initial.TrebleDb, -24, 24);
        var mute = new CheckBox { Content = "Mute", IsChecked = initial.Mute };
        var solo = new CheckBox { Content = "Solo", IsChecked = initial.Solo };
        if (track is not null)
        {
            var toggles = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
            toggles.Children.Add(mute);
            toggles.Children.Add(solo);
            panel.Children.Add(toggles);
        }
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(status);
        var session = active;
        var save = new PropertyAutoSave(dialog, status, () =>
        {
            if (!ReferenceEquals(active, session)) return;
            ChangeAudioMix(layerId, track, _ => new AudioMix(volume.Value / 100, pan.Value / 100,
                bass.Value, mid.Value, treble.Value, mute.IsChecked == true, solo.IsChecked == true), allKeyframes);
        }, whileChanging: true);
        save.Watch(volume, pan, bass, mid, treble, mute, solo);
        panel.Children.Add(Button("Close", dialog.Close));
        dialog.ShowDialog();
    }
}
