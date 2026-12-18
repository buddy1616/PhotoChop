using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Chop.Core;
using Microsoft.Win32;

namespace PhotoChop;

public partial class MainWindow
{
    private double? emitterTestTime;

    private void EditParticleEmitter(Layer layer)
    {
        if (layer.Emitter is { } emitter)
            EditReplicator(new Effect("emitter-settings", EffectKind.Replicator) { Replication = emitter.Options }, layer);
    }

    private Effect? EditReplicator(Effect effect, Layer? emitterLayer = null)
    {
        var layer = emitterLayer ?? ActiveLayer();
        var session = active;
        if (layer is null || session is null) return null;
        var initial = effect.Replication ?? new();
        var panel = new StackPanel { Margin = new Thickness(14) };
        var dialog = new Window { Title = emitterLayer is null ? "Replicator" : "Particle Emitter", Owner = effectDialog ?? EditorOwner, Width = 358,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, MaxHeight = SystemParameters.WorkArea.Height * .88,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        var type = Choice(emitterLayer is null ? panel : new StackPanel(), "Type", initial.Type);
        if (initial.Type != ReplicationType.ParticleEmitter)
        {
            type.ItemsSource = Enum.GetValues<ReplicationType>().Where(item => item != ReplicationType.ParticleEmitter);
            type.SelectedItem = initial.Type;
        }
        var axisPanel = new StackPanel();
        panel.Children.Add(axisPanel);
        var axis = Choice(axisPanel, "Axis", initial.Axis);
        var horizontal = Axis("Horizontal", ["None", "Left", "Right", "Both"], initial.Horizontal, initial.Columns, initial.HorizontalSpacing);
        var vertical = Axis("Vertical", ["None", "Up", "Down", "Both"], initial.Vertical, initial.Rows, initial.VerticalSpacing);
        var radial = new StackPanel();
        panel.Children.Add(radial);
        var spokes = Number(radial, "Spokes", initial.Spokes, 1, 128);
        var radius = Number(radial, "Distance from center (px)", initial.Radius, 0, Format.MaxDimension);
        var center = new TextBox { Text = initial.RadialAngle().ToString("0.###"), Width = 72,
            HorizontalAlignment = HorizontalAlignment.Left };
        NumericWheel.Enable(center, 0, 360);
        radial.Children.Add(new Label { Content = "Center angle (degrees)", Target = center });
        radial.Children.Add(AngleRow(center));
        center.TextChanged += (_, _) => { timer.Stop(); timer.Start(); };
        var random = new StackPanel();
        panel.Children.Add(random);
        var randomCopies = Number(random, "Copies", initial.RandomCopies, 0, 128);
        var spread = Number(random, "Spread (px)", initial.RandomSpread, 0, Format.MaxDimension);
        var seed = Number(random, "Seed", initial.Seed, 0, int.MaxValue);
        var fractal = new StackPanel();
        panel.Children.Add(fractal);
        var depth = Number(fractal, "Levels", initial.FractalDepth, 0, 5);
        var distance = Number(fractal, "Branch distance (px)", initial.FractalDistance, 0, Format.MaxDimension);
        var scale = Number(fractal, "Copy scale (%)", initial.FractalScalePercent, 10, 90);
        var particle = new StackPanel();
        panel.Children.Add(particle);
        ComboBox? sprites = null;
        if (emitterLayer?.Emitter is { } currentEmitter)
        {
            var picker = new ComboBox { DisplayMemberPath = nameof(ParticleAsset.Name), SelectedValuePath = nameof(ParticleAsset.Id) };
            sprites = picker;
            void SelectSprite(string id)
            {
                picker.ItemsSource = session.Engine.Current!.ParticleCatalog().ToArray();
                picker.SelectedValue = id;
            }
            particle.Children.Add(new Label { Content = "Particle Image", Target = picker });
            var choiceRow = new DockPanel();
            var spriteImage = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(5) };
            var spriteBox = new Border { Width = 62, Height = 55, Margin = new Thickness(8, 0, 0, 0),
                Background = Brushes.DarkSlateGray, BorderBrush = Brushes.SlateGray, BorderThickness = new Thickness(1), Child = spriteImage };
            DockPanel.SetDock(spriteBox, System.Windows.Controls.Dock.Right);
            choiceRow.Children.Add(spriteBox);
            picker.VerticalAlignment = VerticalAlignment.Center;
            choiceRow.Children.Add(picker);
            particle.Children.Add(choiceRow);
            picker.SelectionChanged += (_, _) =>
            {
                spriteImage.Source = picker.SelectedItem is ParticleAsset asset && renderer.ParticleSprite(asset) is { } pixels
                    ? EditorCanvas.Bitmap(pixels) : null;
                timer.Start();
            };
            SelectSprite(currentEmitter.AssetId);
            particle.Children.Add(Button("Import Particle Image…", () =>
            {
                var file = new OpenFileDialog { Filter = "Particle images (*.png;*.webp)|*.png;*.webp" };
                if (file.ShowDialog(dialog) != true) return;
                Guard(() =>
                {
                    using var input = System.IO.File.OpenRead(file.FileName);
                    if (input.Length is < 12 or > ParticleAsset.MaxBytes)
                        throw new System.IO.InvalidDataException("Choose a PNG or WebP image up to 32 MiB.");
                    var data = new byte[(int)input.Length];
                    input.ReadExactly(data);
                    string id = Format.Id();
                    if (Run("particle.import", new ParticleImport(id, System.IO.Path.GetFileNameWithoutExtension(file.FileName), data),
                        updateProperties: false)) SelectSprite(id);
                });
            }));
        }
        var emitter = Choice(particle, "Emitter", initial.Emitter);
        var rainSeed = Number(particle, "Seed", initial.Seed, 0, int.MaxValue);
        var direction = new TextBox { Text = initial.RainDirection.ToString("0.###"), Width = 72, HorizontalAlignment = HorizontalAlignment.Left };
        NumericWheel.Enable(direction, 0, 360);
        var rain = new StackPanel();
        particle.Children.Add(rain);
        rain.Children.Add(new Label { Content = "Travel direction (degrees)", Target = direction });
        rain.Children.Add(AngleRow(direction));
        var wobble = SliderField(rain, "Wobble (%)", initial.Wobble * 100, 0, 100);
        var flame = new StackPanel();
        particle.Children.Add(flame);
        var flameWidth = Number(flame, "Flame width (px)", (int)initial.FlameWidth, 0, 2048);
        var lifetime = SliderField(flame, "Lifetime (seconds)", initial.FlameLifetime, .1, 12);
        var fade = SliderField(flame, "Fade (% of lifetime)", initial.FlameFade * 100, 0, 100);
        var sway = SliderField(flame, "Sway (%)", initial.FlameSway * 100, 0, 100);
        var flicker = SliderField(flame, "Flicker (%)", initial.FlameFlicker * 100, 0, 100);
        var flickerRate = SliderField(flame, "Flicker rate (Hz)", initial.FlameFlickerRate, .1, 30);
        var wobbleRate = SliderField(particle, "Wobble / sway rate (Hz)", initial.WobbleRate, .1, 8);
        var rotation = new TextBox { Text = initial.ParticleRotation.ToString("0.###"), Width = 72, HorizontalAlignment = HorizontalAlignment.Left };
        NumericWheel.Enable(rotation, 0, 360);
        particle.Children.Add(new Label { Content = "Particle rotation (degrees)", Target = rotation });
        particle.Children.Add(AngleRow(rotation));
        rotation.TextChanged += (_, _) => timer.Start();
        var speed = Number(particle, "Speed (px/s)", (int)initial.Speed, 1, 10000);
        var rainDepth = Number(particle, "Depth (%)", (int)Math.Round(initial.Depth * 100), 0, 100);
        var particleSize = Number(particle, "Particle size (%)", initial.ParticleSizePercent, 1, 400);
        var density = Number(particle, "Density (particles/s)", initial.Density, 1, 250);
        direction.TextChanged += (_, _) => timer.Start();
        void ShowEmitterOptions()
        {
            bool showFlame = emitter.SelectedItem is ParticleEmitterKind.Flame;
            flame.Visibility = showFlame ? Visibility.Visible : Visibility.Collapsed;
            rain.Visibility = showFlame ? Visibility.Collapsed : Visibility.Visible;
        }
        emitter.SelectionChanged += (_, _) => ShowEmitterOptions();
        ShowEmitterOptions();
        void ShowOptions()
        {
            var selected = (ReplicationType)type.SelectedItem;
            bool linear = selected == ReplicationType.Linear;
            axisPanel.Visibility = linear ? Visibility.Visible : Visibility.Collapsed;
            horizontal.Panel.Visibility = selected == ReplicationType.Grid || linear && (ReplicationAxis)axis.SelectedItem == ReplicationAxis.Horizontal
                ? Visibility.Visible : Visibility.Collapsed;
            vertical.Panel.Visibility = selected == ReplicationType.Grid || linear && (ReplicationAxis)axis.SelectedItem == ReplicationAxis.Vertical
                ? Visibility.Visible : Visibility.Collapsed;
            particle.Visibility = selected == ReplicationType.ParticleEmitter ? Visibility.Visible : Visibility.Collapsed;
            radial.Visibility = selected == ReplicationType.Radial ? Visibility.Visible : Visibility.Collapsed;
            random.Visibility = selected == ReplicationType.Random ? Visibility.Visible : Visibility.Collapsed;
            fractal.Visibility = selected == ReplicationType.Fractal ? Visibility.Visible : Visibility.Collapsed;
            timer.Stop();
            timer.Start();
        }
        type.SelectionChanged += (_, _) => ShowOptions();
        axis.SelectionChanged += (_, _) => ShowOptions();
        ShowOptions();
        timer.Stop();
        var live = new CheckBox { Content = "Live preview", IsChecked = true, Margin = new Thickness(0, 10, 0, 3) };
        panel.Children.Add(live);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(error);
        Effect? result = null;
        Document? draft = null;
        Effect Read()
        {
            var settings = initial with
            {
                Type = (ReplicationType)type.SelectedItem,
                Axis = (ReplicationAxis)axis.SelectedItem
            };
            if (horizontal.Panel.Visibility == Visibility.Visible)
                settings = settings with { Horizontal = (ReplicationDirection)horizontal.Direction.SelectedIndex,
                    Columns = Int(horizontal.Count.Text), HorizontalSpacing = Int(horizontal.Gap.Text) };
            if (vertical.Panel.Visibility == Visibility.Visible)
                settings = settings with { Vertical = (ReplicationDirection)vertical.Direction.SelectedIndex,
                    Rows = Int(vertical.Count.Text), VerticalSpacing = Int(vertical.Gap.Text) };
            if (radial.Visibility == Visibility.Visible)
                settings = settings with { Spokes = Int(spokes.Text), Radius = Int(radius.Text),
                    CenterAngle = double.Parse(center.Text, System.Globalization.CultureInfo.CurrentCulture) };
            if (random.Visibility == Visibility.Visible)
                settings = settings with { RandomCopies = Int(randomCopies.Text), RandomSpread = Int(spread.Text), Seed = Int(seed.Text) };
            if (fractal.Visibility == Visibility.Visible)
                settings = settings with { FractalDepth = Int(depth.Text), FractalDistance = Int(distance.Text), FractalScalePercent = Int(scale.Text) };
            if (particle.Visibility == Visibility.Visible)
                settings = settings with { Emitter = (ParticleEmitterKind)emitter.SelectedItem, Seed = Int(rainSeed.Text),
                    RainDirection = double.Parse(direction.Text, System.Globalization.CultureInfo.CurrentCulture), Speed = Int(speed.Text),
                    Depth = Int(rainDepth.Text) / 100d, Density = Int(density.Text), ParticleSizePercent = Int(particleSize.Text),
                    ParticleRotation = double.Parse(rotation.Text, System.Globalization.CultureInfo.CurrentCulture),
                    Wobble = wobble.Value / 100, WobbleRate = wobbleRate.Value, FlameWidth = Int(flameWidth.Text),
                    FlameLifetime = lifetime.Value, FlameFade = fade.Value / 100, FlameSway = sway.Value / 100,
                    FlameFlicker = flicker.Value / 100, FlameFlickerRate = flickerRate.Value };
            settings.Validate();
            return effect with { Replication = settings };
        }
        ParticleEmitterSettings ReadEmitter(Effect configuration) =>
            new(sprites?.SelectedValue as string ?? throw new System.IO.InvalidDataException("Choose a particle image."),
                configuration.Replication!);

        var animation = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        void UpdatePreview()
        {
            timer.Stop();
            try
            {
                if (live.IsChecked == true)
                {
                    var next = Read();
                    string action = layer.Effects.Any(item => item.Id == effect.Id) ? "effect.update" : "effect.add";
                    var command = emitterLayer is not null ? Command.Of("particle.emitter", ReadEmitter(next), layer.Id) :
                        Command.Of(action, next, layer.Id);
                    preview = draft = session.Engine.Preview(command);
                    if (next.Replication?.Type == ReplicationType.ParticleEmitter)
                    {
                        emitterTestTime = elapsed.Elapsed.TotalSeconds;
                        animation.Start();
                    }
                    else
                    {
                        animation.Stop();
                        emitterTestTime = null;
                    }
                }
                else
                {
                    if (ReferenceEquals(preview, draft)) preview = draft = null;
                    animation.Stop();
                    emitterTestTime = null;
                }
                error.Text = "";
                UpdateCanvas();
            }
            catch (Exception failure) when (failure is FormatException or OverflowException or System.IO.InvalidDataException)
            { error.Text = failure.Message; }
        }
        animation.Tick += (_, _) =>
        {
            if (rendering || !ReferenceEquals(preview, draft)) return;
            emitterTestTime = elapsed.Elapsed.TotalSeconds;
            UpdateCanvas();
        };
        timer.Tick += (_, _) => UpdatePreview();
        live.Click += (_, _) => UpdatePreview();
        dialog.Loaded += (_, _) => UpdatePreview();
        dialog.Closed += (_, _) =>
        {
            timer.Stop();
            animation.Stop();
            emitterTestTime = null;
            if (draft is null || !ReferenceEquals(preview, draft)) return;
            preview = null;
            if (result is null) UpdateCanvas();
        };
        var buttons = new WrapPanel();
        buttons.Children.Add(Button("Apply", () => Guard(() => { result = Read(); dialog.DialogResult = true; })));
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true });
        panel.Children.Add(buttons);
        if (dialog.ShowDialog() != true || result is null) return null;
        if (emitterLayer is not null)
        {
            if (!Run("particle.emitter", ReadEmitter(result), layer.Id)) UpdateCanvas();
            return null;
        }
        return result;

        ComboBox Choice<T>(Panel parent, string title, T selected) where T : struct, Enum
        {
            var choice = new ComboBox { ItemsSource = Enum.GetValues<T>(), SelectedItem = selected };
            parent.Children.Add(new Label { Content = title, Target = choice });
            parent.Children.Add(choice);
            choice.SelectionChanged += (_, _) => { timer.Stop(); timer.Start(); };
            return choice;
        }

        Slider SliderField(Panel parent, string title, double value, double min, double max)
        {
            var field = StyleFields.Range(value, min, max);
            parent.Children.Add(new Label { Content = title, Target = field.Input });
            parent.Children.Add(field.Row);
            field.Slider.ValueChanged += (_, _) => timer.Start();
            return field.Slider;
        }

        TextBox Number(Panel parent, string title, int value, int minimum, int maximum)
        {
            var input = new TextBox { Text = value.ToString(), Width = maximum == int.MaxValue ? 135 : 55, HorizontalAlignment = HorizontalAlignment.Left };
            NumericWheel.Enable(input, minimum, maximum);
            parent.Children.Add(new Label { Content = title, Target = input });
            parent.Children.Add(input);
            input.TextChanged += (_, _) => { timer.Stop(); timer.Start(); };
            return input;
        }

        (StackPanel Panel, ComboBox Direction, TextBox Count, TextBox Gap) Axis(
            string label, string[] options, ReplicationDirection direction, int count, int gap)
        {
            var section = new StackPanel();
            panel.Children.Add(section);
            var choice = new ComboBox { ItemsSource = options, SelectedIndex = (int)direction };
            section.Children.Add(new Label { Content = label + " direction", Target = choice });
            section.Children.Add(choice);
            var row = new WrapPanel();
            section.Children.Add(row);
            var copies = Number(row, "Copies per side", count, 0, 32);
            var spacing = Number(row, "Spacing (px)", gap, 0, Format.MaxDimension);
            void Enable() => copies.IsEnabled = spacing.IsEnabled = choice.SelectedIndex != 0;
            Enable();
            choice.SelectionChanged += (_, _) => { Enable(); timer.Stop(); timer.Start(); };
            return (section, choice, copies, spacing);
        }
    }
}
