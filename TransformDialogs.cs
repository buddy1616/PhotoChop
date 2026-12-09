using System.Windows.Input;
using System.Windows;
using System.Windows.Controls;
using Chop.Core;

namespace PhotoChop;

public partial class MainWindow
{
    private void ScaleLayer()
    {
        if (ActiveLayer() is not { } layer || active?.Engine.Current is not { } doc) return;
        bool mask = ActiveRasterMask() is not null;
        if (!mask && layer.Layout is not null) { EditLayout(layer); return; }
        bool scaleSelection = doc.Selection is not null && layer.Kind is not (LayerKind.Chop or LayerKind.Path);
        if (!mask && scaleSelection && layer.Kind != LayerKind.Raster)
        {
            Say("Select a raster layer to scale selected pixels.");
            return;
        }
        var dialog = new Window { Title = scaleSelection ? "Scale Selected Pixels" : "Scale Layer",
            Owner = EditorOwner, Width = 344, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(14) };
        TextBox Field(string caption)
        {
            var value = new TextBox { Text = "1", Margin = new Thickness(0, 4, 0, 8), Padding = new Thickness(5) };
            NumericWheel.Enable(value, .001, 1000);
            panel.Children.Add(new Label { Content = caption, Target = value });
            panel.Children.Add(value);
            return value;
        }
        panel.Children.Add(new TextBlock { Text = "Enter a scale factor. 0.5 is half size.", Margin = new Thickness(3) });
        var horizontal = Field("Horizontal");
        var vertical = Field("Vertical (Shift to unlink)");
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.LeftShift or Key.RightShift) vertical.IsReadOnly = false;
        };
        dialog.PreviewKeyUp += (_, e) =>
        {
            if (e.Key is Key.LeftShift or Key.RightShift) vertical.IsReadOnly = true;
        };
        vertical.IsReadOnly = true;
        bool independent = false;
        horizontal.TextChanged += (_, _) => { if (!independent) vertical.Text = horizontal.Text; };
        vertical.TextChanged += (_, _) => { if (!vertical.IsReadOnly) independent = true; };
        var anchor = new AnchorPicker();
        panel.Children.Add(new Label { Content = "Anchor" });
        panel.Children.Add(anchor);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        ScaleArgs? result = null;
        var apply = Button("Apply", () =>
        {
            if (!double.TryParse(horizontal.Text, out var x) || !double.TryParse(vertical.Text, out var y) ||
                !double.IsFinite(x) || !double.IsFinite(y) || x is < .001 or > 1000 || y is < .001 or > 1000)
            {
                MessageBox.Show(dialog, "Enter scale factors between 0.001 and 1000.");
                return;
            }
            result = new ScaleArgs(x, y, anchor.X, anchor.Y);
            dialog.DialogResult = true;
        });
        apply.IsDefault = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) });
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { horizontal.Focus(); horizontal.SelectAll(); };
        if (dialog.ShowDialog() != true || result is null) return;
        var bounds = mask ? doc.Selection ?? renderer.MaskTransformBounds(doc, layer) : layer.Kind == LayerKind.Text ? renderer.TextTransformBounds(doc, layer) : doc.Selection ?? renderer.VisibleLayerBounds(doc, layer.Id);
        if (bounds is not { } box) return;
        var matrix = Projective.Anchored(result.X, result.Y, box.X + box.Width * result.AnchorX / 2d,
            box.Y + box.Height * result.AnchorY / 2d);
        Run(mask ? "mask.warp" : "layer.warpPixels", new WarpArgs(SpatialKind.Scale, box,
            [matrix.Map(box.X, box.Y), matrix.Map(box.X + box.Width, box.Y),
             matrix.Map(box.X + box.Width, box.Y + box.Height), matrix.Map(box.X, box.Y + box.Height)]), layer.Id);
    }

    private void BitCrush()
    {
        if (ActiveLayer() is null) return;
        if (ActiveRasterMask() is not null || active?.Engine.Current?.Selection is null) { AddEffect(EffectKind.BitCrush, rasterAdjustment: true); return; }
        var values = Form("Bit Crush Selection", ("Pixel size", "8"));
        if (values is not null) Guard(() => RunLayer("layer.crushSelection", Int(values[0])));
    }

    private void FillPixels()
    {
        bool mask = ActiveRasterMask() is not null;
        if ((mask || ActiveLayer()?.Kind == LayerKind.Raster) && ColorPickerDialog.Show(EditorOwner, "Fill color", foreground) is { } ink)
            RunLayer(mask ? "mask.fill" : "layer.fillPixels", ink);
    }

    private void StrokeSelection()
    {
        bool mask = ActiveRasterMask() is not null;
        if ((!mask && ActiveLayer()?.Kind != LayerKind.Raster) || active?.Engine.Current is null) return;
        var dialog = new Window { Title = "Stroke Selection", Owner = EditorOwner, Width = 320, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(14) };
        var thickness = new TextBox { Text = "1", Margin = new Thickness(0, 4, 0, 8) };
        NumericWheel.Enable(thickness, 1);
        var alignment = new ComboBox { ItemsSource = new[] { StrokeAlignment.Inside, StrokeAlignment.Outside, StrokeAlignment.Center },
            SelectedItem = StrokeAlignment.Center, Margin = new Thickness(0, 4, 0, 8) };
        string ink = foreground;
        panel.Children.Add(new Label { Content = "Thickness (pixels)", Target = thickness });
        panel.Children.Add(thickness);
        panel.Children.Add(new Label { Content = "Position", Target = alignment });
        panel.Children.Add(alignment);
        var color = StyleFields.Swatch(dialog, "Stroke color", ink, picked => ink = picked);
        panel.Children.Add(new Label { Content = "Color", Target = color });
        panel.Children.Add(color);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        OutlineArgs? result = null;
        var ok = Button("Apply", () =>
        {
            if (!int.TryParse(thickness.Text, out int pixels) || pixels is < 1 or > 16384)
            {
                MessageBox.Show(dialog, "Enter a thickness from 1 to 16,384 pixels.");
                return;
            }
            result = new OutlineArgs(ink, pixels, (StrokeAlignment)alignment.SelectedItem);
            dialog.DialogResult = true;
        });
        ok.IsDefault = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(2) });
        panel.Children.Add(buttons);
        dialog.Content = panel;
        if (dialog.ShowDialog() == true && result is not null) RunLayer(mask ? "mask.strokeSelection" : "layer.strokeSelection", result);
    }

    private void ResizeDocument(bool canvasOnly)
    {
        if (active?.Engine.Current is not { } doc ||
            DocumentSizeDialog.Show(EditorOwner, doc, canvasOnly) is not { } result) return;
        bool changed = canvasOnly
            ? Run("document.resizeCanvas", new ResizeCanvasArgs(result.Width, result.Height, result.AnchorX, result.AnchorY))
            : Run("document.resizeImage", new ResizeImageArgs(result.Width, result.Height, result.PixelsPerInch));
        if (changed) Fit();
    }
}
