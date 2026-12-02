using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;

namespace PhotoChop;

public partial class MainWindow
{
    private bool blockRenderInput;

    private double? baseMenuFontSize;

    private void UpdateGpuPreference()
    {
        foreach (var session in sessions)
        {
            session.ReleaseSharedViewport();
            session.SharedViewportUnavailable = false;
            session.Rendered = null;
        }
        gpu?.Dispose();
        gpu = null;
        GpuStatus.Visibility = preferences.ExperimentalGpu ? Visibility.Visible : Visibility.Collapsed;
        GpuStatus.Content = "CPU";
    }

    private void ApplyControlScale()
    {
        App.ControlScale = double.IsFinite(preferences.UiScale) ? Math.Clamp(preferences.UiScale, .75, 1.25) : 1;
        preferences.UiScale = App.ControlScale;
        Menus.FontSize = (baseMenuFontSize ??= Menus.FontSize) * App.ControlScale;
        App.ScaleControls(ToolOptions);
        App.ScaleControls(WorkspaceStatus);
        foreach (var control in panelContent.Values) App.ScaleControls(control);
    }

    private void EditPreferences()
    {
        var dialog = new Window
        {
            Owner = this, Title = "Preferences", Width = 750, Height = 590, MinWidth = 630, MinHeight = 350,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var root = new DockPanel { Margin = new Thickness(14) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(actions, System.Windows.Controls.Dock.Bottom);
        root.Children.Add(actions);

        var categories = new TreeView { Width = 155, Margin = new Thickness(0, 0, 12, 0) };
        System.Windows.Automation.AutomationProperties.SetName(categories, "Preference categories");
        DockPanel.SetDock(categories, System.Windows.Controls.Dock.Left);
        root.Children.Add(categories);
        var settings = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        root.Children.Add(settings);
        categories.SelectedItemChanged += (_, e) =>
        {
            if (e.NewValue is not TreeViewItem { Tag: Panel page }) return;
            settings.Content = page;
            settings.ScrollToHome();
        };

        StackPanel Page(string name)
        {
            var content = new StackPanel { Margin = new Thickness(3, 3, 12, 10) };
            content.Children.Add(new TextBlock { Text = name, FontSize = 20, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 12) });
            categories.Items.Add(new TreeViewItem { Header = name, Tag = content, Padding = new Thickness(2, 4, 2, 4) });
            return content;
        }

        static StackPanel Section(Panel page, string name)
        {
            var content = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
            page.Children.Add(new GroupBox { Header = name, Content = content, Padding = new Thickness(9, 2, 9, 2),
                Margin = new Thickness(0, 0, 0, 10) });
            return content;
        }

        static CheckBox Check(Panel page, string name, bool value)
        {
            var field = new CheckBox { Content = name, IsChecked = value, Margin = new Thickness(0, 6, 0, 6) };
            page.Children.Add(field);
            return field;
        }
        var appearance = Page("Interface");
        var uiScale = StyleFields.Range(preferences.UiScale * 100, 75, 125);
        appearance.Children.Add(new Label { Content = "UI control scale (%)", Target = uiScale.Input });
        appearance.Children.Add(uiScale.Row);
        var cursorSize = new TextBox { Text = preferences.CursorSize.ToString(), Width = 72, HorizontalAlignment = HorizontalAlignment.Left };
        NumericWheel.Enable(cursorSize, 16, 64);
        appearance.Children.Add(new Label { Content = "Tool cursor size (px)", Target = cursorSize });
        appearance.Children.Add(cursorSize);
        var performance = Page("Performance");
        var gpuSettings = Section(performance, "Graphics processor");
        var useGpu = Check(gpuSettings, "Use experimental GPU compositing", preferences.ExperimentalGpu);
        TextBox CacheBudget(string title, int value)
        {
            var field = new TextBox { Text = Math.Clamp(value, 0, GpuCacheBudget.MaximumOverrideMiB).ToString(),
                Width = 90, HorizontalAlignment = HorizontalAlignment.Left };
            NumericWheel.Enable(field, 0, GpuCacheBudget.MaximumOverrideMiB);
            gpuSettings.Children.Add(new Label { Content = title, Target = field });
            gpuSettings.Children.Add(field);
            return field;
        }
        var textures = CacheBudget("GPU texture cache (MiB)", preferences.GpuTextureCacheMiB);
        var resources = CacheBudget("Skia GPU resource cache (MiB)", preferences.GpuResourceCacheMiB);
        gpuSettings.Children.Add(new TextBlock { Text = "Use 0 for an automatic budget.", Margin = new Thickness(0, 8, 0, 0) });
        var gpuEffects = Section(performance, "GPU Effects");
        gpuEffects.Children.Add(new TextBlock { Text = "Uncheck an effect to evaluate it on the CPU while keeping eligible GPU compositing.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        var effectChecks = new Dictionary<EffectKind, CheckBox>();
        (EffectKind Kind, string Label)[] supported =
        [
            (EffectKind.BrightnessContrast, "Brightness / Contrast"),
            (EffectKind.HueSaturation, "Hue / Saturation"),
            (EffectKind.Grayscale, "Grayscale"),
            (EffectKind.Opacity, "Opacity"),
            (EffectKind.ColorOverlay, "Color Overlay"),
            (EffectKind.GradientOverlay, "Gradient Overlay"),
            (EffectKind.PatternOverlay, "Pattern Overlay"),
            (EffectKind.Stroke, "Solid Stroke"),
            (EffectKind.DropShadow, "Drop Shadow"),
            (EffectKind.GaussianBlur, "Gaussian Blur"),
            (EffectKind.InnerShadow, "Inner Shadow"),
            (EffectKind.Glow, "Inner Glow"),
            (EffectKind.BevelEmboss, "Bevel and Emboss")
        ];
        var switches = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        gpuEffects.Children.Add(switches);
        var policy = new GpuEffectOptions(preferences.CpuOnlyGpuEffects);
        foreach (var (kind, label) in supported)
            effectChecks.Add(kind, Check(switches, label, policy.Allows(kind)));
        var outerGlow = Check(switches, "Outer Glow (Normal blend)", !preferences.CpuOnlyOuterGlow);
        var approximatePage = Section(performance, "GPU Alternatives");
        approximatePage.Children.Add(new TextBlock { Text = "Allow additional GPU settings for these effects. The preview may differ from CPU rendering.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        var alternatives = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        approximatePage.Children.Add(alternatives);
        var approximateChecks = new Dictionary<GpuApproximateEffect, CheckBox>();
        foreach (var (feature, label) in new (GpuApproximateEffect, string)[]
        {
            (GpuApproximateEffect.GaussianBlur, "Gaussian Blur"), (GpuApproximateEffect.DropShadow, "Drop Shadow"),
            (GpuApproximateEffect.InnerShadow, "Inner Shadow"), (GpuApproximateEffect.InnerGlow, "Inner Glow"),
            (GpuApproximateEffect.OuterGlow, "Outer Glow")
        })
            approximateChecks.Add(feature, Check(alternatives, label, preferences.ApproximateGpuEffects?.Contains(feature) == true));
        var rulers = Page("Units and Rulers");
        rulers.Children.Add(new Label { Content = "Ruler units" });
        var units = new ComboBox { ItemsSource = Enum.GetValues<RulerUnit>(), SelectedItem = preferences.RulerUnit };
        rulers.Children.Add(units);
        var showRulers = Check(rulers, "Show rulers", preferences.ShowRulers);
        var horizontal = Check(rulers, "Center horizontal ruler", preferences.CenterHorizontal);
        var vertical = Check(rulers, "Center vertical ruler", preferences.CenterVertical);
        var guides = Page("Guides and Grids");
        var showGuides = Check(guides, "Show guides", preferences.ShowGuides);
        string ink = preferences.GuideColor;
        guides.Children.Add(new Label { Content = "Guide color" });
        guides.Children.Add(StyleFields.Swatch(dialog, "Guide color", ink, value => ink = value));
        var pixelGrid = Check(guides, "Show pixel grid at high zoom", preferences.ShowPixelGrid);
        var size = new TextBox { Text = Math.Clamp(preferences.CheckerSize, 2, 64).ToString(), MaxWidth = 80,
            HorizontalAlignment = HorizontalAlignment.Left };
        NumericWheel.Enable(size, 2, 64);
        guides.Children.Add(new Label { Content = "Transparency checker size", Target = size });
        guides.Children.Add(size);
        var apply = Button("OK", () =>
        {
            if (!int.TryParse(cursorSize.Text, out int cursorPixels) || cursorPixels is < 16 or > 64) return;
            if (!int.TryParse(size.Text, out int tile) || tile is < 2 or > 64) return;
            if (!int.TryParse(textures.Text, out int textureBudget) || textureBudget is < 0 or > GpuCacheBudget.MaximumOverrideMiB ||
                !int.TryParse(resources.Text, out int resourceBudget) || resourceBudget is < 0 or > GpuCacheBudget.MaximumOverrideMiB) return;
            var disabled = effectChecks.Where(entry => entry.Value.IsChecked != true).Select(entry => entry.Key).ToArray();
            bool disableOuter = outerGlow.IsChecked != true;
            var approximate = approximateChecks.Where(entry => entry.Value.IsChecked == true).Select(entry => entry.Key).ToArray();
            bool gpuChanged = !approximate.ToHashSet().SetEquals(preferences.ApproximateGpuEffects ?? []) ||
                preferences.CpuOnlyOuterGlow != disableOuter || !disabled.ToHashSet().SetEquals(preferences.CpuOnlyGpuEffects ?? []) || preferences.ExperimentalGpu != (useGpu.IsChecked == true) ||
                preferences.GpuTextureCacheMiB != textureBudget || preferences.GpuResourceCacheMiB != resourceBudget;
            preferences.CpuOnlyGpuEffects = disabled;
            preferences.CpuOnlyOuterGlow = disableOuter;
            preferences.ApproximateGpuEffects = approximate;
            preferences.GpuTextureCacheMiB = textureBudget;
            preferences.GpuResourceCacheMiB = resourceBudget;
            preferences.ExperimentalGpu = useGpu.IsChecked == true;
            preferences.RulerUnit = (RulerUnit)units.SelectedItem;
            preferences.ShowRulers = showRulers.IsChecked == true;
            preferences.CenterHorizontal = horizontal.IsChecked == true;
            preferences.CenterVertical = vertical.IsChecked == true;
            preferences.ShowGuides = showGuides.IsChecked == true;
            preferences.GuideColor = ink;
            preferences.ShowPixelGrid = pixelGrid.IsChecked == true;
            preferences.CheckerSize = tile;
            preferences.CursorSize = cursorPixels;
            ToolCursors.Size = cursorPixels;
            foreach (var session in sessions) session.View.Cursor = ToolCursor(tool);
            preferences.UiScale = uiScale.Slider.Value / 100;
            ApplyControlScale();
            Guard(SavePreferences);
            if (gpuChanged) UpdateGpuPreference();
            dialog.DialogResult = true;
        });
        apply.IsDefault = true;
        actions.Children.Add(apply);
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(3) });
        dialog.Content = root;
        ((TreeViewItem)categories.Items[0]).IsSelected = true;
        if (dialog.ShowDialog() == true)
        {
            UpdateRulers();
            UpdateCanvas();
        }
    }

    private long lastInfoGpuSample;
    private bool samplingInfoPixel;
    private string lastInfoGpuColor = "—";
    private TextBlock info = new() { Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };

    private FrameworkElement BuildInfo()
    {
        info.Text = "Move across the canvas to inspect pixels.";
        return new ScrollViewer { Content = info, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private async Task SampleSharedInfoPixel(Session session, Document document, WindowsGpuCompositor accelerator, int x, int y)
    {
        samplingInfoPixel = true;
        lastInfoGpuSample = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var sampled = await Task.Run(() => accelerator.ReadViewportPixel(document, session.GpuResources, x, y));
            if (sampled is null || !ReferenceEquals(active, session) || !ReferenceEquals(session.SharedFrameDocument, document)) return;
            var rgba = sampled.Rgba;
            lastInfoGpuColor = $"R {rgba[0]}   G {rgba[1]}   B {rgba[2]}   A {rgba[3]}\n#{rgba[0]:X2}{rgba[1]:X2}{rgba[2]:X2}";
            if (lastCursor is { } cursor) ShowPixelInfo(session, cursor);
        }
        finally { samplingInfoPixel = false; }
    }

    private void ShowPixelInfo(Session session, Point point)
    {
        if (session.Engine.Current is not { } doc) return;
        int x = (int)Math.Floor(point.X), y = (int)Math.Floor(point.Y);
        string color = "—";
        if (session.Composite is { } image && x >= 0 && y >= 0 && x < image.Width && y < image.Height)
        {
            int i = (y * image.Width + x) * 4;
            color = $"R {image.Rgba[i]}   G {image.Rgba[i + 1]}   B {image.Rgba[i + 2]}   A {image.Rgba[i + 3]}\n#{image.Rgba[i]:X2}{image.Rgba[i + 1]:X2}{image.Rgba[i + 2]:X2}";
        }
        else if (session.SharedFrameDocument is { } shared && x >= 0 && y >= 0 && x < doc.Width && y < doc.Height)
        {
            color = lastInfoGpuColor;
            if (info.IsVisible && !samplingInfoPixel && gpu is { } accelerator &&
                (System.Diagnostics.Stopwatch.GetTimestamp() - lastInfoGpuSample) * 30 > System.Diagnostics.Stopwatch.Frequency)
                _ = SampleSharedInfoPixel(session, shared, accelerator, x, y);
        }
        string native = "";
        if (doc.Color.Mode == ChannelColorMode.Cmyk &&
            doc.AllLayers().FirstOrDefault(layer => layer.Id == session.ActiveId) is { } selected &&
            renderer.ResolveRaster(selected) is { Pixels.Native: { Settings.Mode: ChannelColorMode.Cmyk } planes } raster &&
            SkiaRenderer.WorldMatrix(doc.Layers, selected.Id, SKMatrix.Identity) is { } world &&
            world.TryInvert(out var inverse))
        {
            var local = inverse.MapPoint((float)point.X, (float)point.Y);
            int sx = (int)Math.Floor(local.X) - raster.X, sy = (int)Math.Floor(local.Y) - raster.Y;
            if (sx >= 0 && sy >= 0 && sx < planes.Width && sy < planes.Height)
            {
                float Ink(int channel) => ChannelSamples.Read(planes.Planes[channel], planes.Settings.Depth, sy * planes.Width + sx);
                native = $"\nLayer ink   C {Ink(0):P1}   M {Ink(1):P1}   Y {Ink(2):P1}   K {Ink(3):P1}";
            }
        }
        string selection = doc.Selection is { } area ? $"\nSelection   {area.Width} × {area.Height} px" : "";
        info.Text = $"X {x}   Y {y} px\nDisplay   {color}{native}\nDocument   {doc.Width} × {doc.Height} px · {doc.Color.Mode} / {(int)doc.Color.Depth}-bit{selection}";
    }
}
