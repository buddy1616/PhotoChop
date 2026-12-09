using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace PhotoChop;

internal sealed class PropertyAutoSave
{
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly TextBlock status;
    private readonly Action save;
    private bool updatingControls;
    private readonly bool whileChanging;
    public event Action? Saved;

    public PropertyAutoSave(Window window, TextBlock status, Action save, bool whileChanging = false)
    {
        this.status = status;
        this.save = save;
        this.whileChanging = whileChanging;
        timer.Tick += (_, _) => Flush();
        window.Closing += (_, _) => Flush();
    }

    public void Watch(params Control[] controls)
    {
        foreach (var control in controls)
            switch (control)
            {
                case TextBox text: text.TextChanged += (_, _) => Queue(); break;
                case ComboBox choice: choice.SelectionChanged += (_, _) => Queue(); break;
                case CheckBox check: check.Click += (_, _) => Queue(); break;
                case Slider slider: slider.ValueChanged += (_, _) => Queue(); break;
            }
    }

    public void Queue()
    {
        if (updatingControls || whileChanging && timer.IsEnabled) return;
        timer.Stop();
        timer.Start();
    }

    public void UpdateControls(Action update)
    {
        updatingControls = true;
        try { update(); }
        finally { updatingControls = false; }
    }

    public void Flush()
    {
        if (!timer.IsEnabled) return;
        timer.Stop();
        try { save(); status.Text = ""; Saved?.Invoke(); }
        catch (Exception error) when (error is FormatException or InvalidDataException or OverflowException)
        { status.Text = error.Message; }
    }
}
