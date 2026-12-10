using System.Windows;
using System.Windows.Controls;
using Chop.Core;
using Chop.Rendering;
using Microsoft.Win32;

namespace PhotoChop;

public partial class MainWindow
{
    private Button MediaSourceButton(Window dialog, Layer layer, Action replaced)
    {
        var session = active;
        bool video = layer.Kind == LayerKind.Video;
        var button = new Button
        {
            Content = "Replace Source…", Margin = new Thickness(2), Padding = new Thickness(6, 3, 6, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = video ? "Replace the picture source. The audio layer keeps its own source." : "Replace the audio source."
        };
        button.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog
            {
                Title = video ? "Replace Video Source" : "Replace Audio Source",
                Filter = video ? "MP4 video (*.mp4)|*.mp4" : "Audio (*.mp3;*.wav)|*.mp3;*.wav"
            };
            if (picker.ShowDialog(dialog) != true) return;
            dialog.IsEnabled = false;
            button.Content = "Reading source…";
            bool success = false;
            try
            {
                if (video)
                {
                    var source = await Task.Run(() => VideoMedia.ReadSource(picker.FileName));
                    if (dialog.IsLoaded && ReferenceEquals(active, session))
                        success = Run("video.replaceSource", source, layer.Id);
                }
                else
                {
                    var source = await Task.Run(() =>
                    {
                        var bytes = AudioLayer.Read(picker.FileName);
                        AudioLayer.Identify(bytes);
                        return bytes;
                    });
                    if (dialog.IsLoaded && ReferenceEquals(active, session))
                        success = Run("audio.replaceSource", source, layer.Id);
                }
            }
            catch (Exception error)
            {
                if (dialog.IsLoaded) MessageBox.Show(dialog, error.Message, picker.Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                button.Content = "Replace Source…";
                dialog.IsEnabled = true;
            }
            if (success) replaced();
        };
        return button;
    }
}
