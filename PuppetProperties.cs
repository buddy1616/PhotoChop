using System.IO;
using System.Windows.Threading;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Chop.Core;
using Chop.Rendering;

namespace PhotoChop;

public partial class MainWindow
{
    private void CreatePuppetGroup()
    {
        string id = Format.Id();
        Run("puppet.create", new PuppetCreate(id, "Puppet"), selectId: id);
    }

    private static bool PuppetArtwork(Layer layer) =>
        layer.Layout is null && layer.Kind is LayerKind.Raster or LayerKind.Text or LayerKind.Path
            or LayerKind.Rectangle or LayerKind.Ellipse or LayerKind.Chop;

    private void ConvertPuppetArtwork(Layer artwork, bool variant)
    {
        if (active?.Engine.Current is not { } doc) return;
        var targets = doc.AllLayers().Where(layer => variant
            ? layer.PuppetPart is not null && !layer.Children.Any(child => child.Id == artwork.Id)
            : layer.Puppet is not null).ToArray();
        var choice = new ComboBox { ItemsSource = targets, DisplayMemberPath = nameof(Layer.Name), SelectedIndex = 0 };
        var panel = new StackPanel { Margin = new Thickness(16) };
        var dialog = PuppetWindow(variant ? "Add Artwork Variant" : "Create Puppet Part", panel);
        panel.Children.Add(choice);
        panel.Children.Add(Button("Apply", () =>
        {
            if (choice.SelectedItem is not Layer target) return;
            string newId = Format.Id();
            PointD? pivot = SkiaRenderer.MoveBounds(doc, artwork) is { } bounds ? new(bounds.MidX, bounds.MidY) : null;
            if (variant ? Run("puppet.addVariant", artwork.Id, target.Id, target.Id)
                : Run("puppet.wrap", new PuppetWrap(newId, target.Id, CanvasPivot: pivot), artwork.Id, newId)) dialog.Close();
        }));
        dialog.ShowDialog();
    }

    private Window PuppetWindow(string title, StackPanel fields) => new()
    {
        Title = title, Owner = this, Width = 420, SizeToContent = SizeToContent.Height,
        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height * .85), WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Content = new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
    };

    private bool puppetPropertiesPreviewOpen;

    private void EditPuppet(Layer selected)
    {
        StopTimeline();
        SnapTimelineToKey();
        if (active is not { } session || session.Engine.Current is not { } doc) return;
        var group = selected.Puppet is not null ? selected :
            doc.AllLayers().FirstOrDefault(item => item.Puppet is not null && item.Children.Any(part => part.Id == selected.Id));
        if (group?.Puppet is not { } rig) return;
        var fields = new StackPanel { Margin = new Thickness(16) };
        var dialog = PuppetWindow("Puppet Properties", fields);
        void Label(string title) => fields.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 7, 0, 3) });
        void Save(string name, Func<bool> execute) => fields.Children.Add(Button(name, () => { if (execute()) dialog.Close(); }));
        ComboBox Choice(string title, System.Collections.IEnumerable entries, object? value, string? display = null)
        {
            Label(title);
            var combo = new ComboBox { ItemsSource = entries };
            if (display is not null) combo.DisplayMemberPath = display;
            combo.SelectedItem = value;
            if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
            fields.Children.Add(combo);
            return combo;
        }
        CheckBox Toggle(string title, bool value)
        {
            var check = new CheckBox { Content = title, IsChecked = value, Margin = new Thickness(0, 4, 0, 0) };
            fields.Children.Add(check);
            return check;
        }
        TextBox Input(string title, string text, bool rotary = false)
        {
            Label(title);
            var box = new TextBox { Text = text };
            fields.Children.Add(rotary ? AngleRow(box, signed: true) : box);
            return box;
        }
        TextBox Number(string title, double? value, bool rotary = false,
            double minimum = double.NegativeInfinity, double maximum = double.PositiveInfinity)
        {
            string format = minimum == PuppetJoint.MinScale && value is { } scale && scale == Math.Truncate(scale) ? "F2" : "G";
            var box = Input(title, value?.ToString(format, CultureInfo.CurrentCulture) ?? "", rotary);
            NumericWheel.Enable(box, minimum, maximum);
            return box;
        }
        static double Read(TextBox box) => double.Parse(box.Text, CultureInfo.CurrentCulture);
        static double? Optional(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : Read(box);

        if (selected.PuppetPart is { } part)
        {
            if (rig.Mode == PuppetMode.Rig)
            {
                var root = new Layer("", "(Root joint)", LayerKind.Group);
                var parents = new[] { root }.Concat(group.Children.Where(layer => layer.Id != selected.Id)).ToArray();
                var parent = Choice("Parent joint", parents, parents.FirstOrDefault(layer => layer.Id == part.ParentId), nameof(Layer.Name));
                Save("Set Parent", () => Run("puppet.reparent",
                    new PuppetReparent(parent.SelectedItem is Layer layer && layer.Id.Length > 0 ? layer.Id : null), selected.Id));
                var px = Number("Pivot X", part.Pivot.X);
                var py = Number("Pivot Y", part.Pivot.Y);
                var ax = Number("Attachment X", part.Attachment.X);
                var ay = Number("Attachment Y", part.Attachment.Y);
                var min = Number("Minimum rotation (optional)", part.Minimum);
                var max = Number("Maximum rotation (optional)", part.Maximum);
                var positionLock = Toggle("Lock position", part.LockPosition);
                var rotationLock = Toggle("Lock rotation", part.LockRotation);
                var scaleLock = Toggle("Lock scale", part.LockScale);
                fields.Children.Add(Button("Apply Joint Settings", () => Guard(() =>
                {
                    if (Run("puppet.configure", part with
                    {
                        Pivot = new(Read(px), Read(py)), Attachment = new(Read(ax), Read(ay)), Minimum = Optional(min), Maximum = Optional(max),
                        LockPosition = positionLock.IsChecked == true, LockRotation = rotationLock.IsChecked == true, LockScale = scaleLock.IsChecked == true
                    }, selected.Id)) dialog.Close();
                })));
            }
            var x = Number("Local X", part.Joint.Position.X);
            var y = Number("Local Y", part.Joint.Position.Y);
            var angle = Number("Local rotation (degrees)", part.Joint.Rotation, rotary: true);
            var sx = Number("Scale X", part.Joint.ScaleX, minimum: PuppetJoint.MinScale, maximum: PuppetJoint.MaxScale);
            var sy = Number("Scale Y", part.Joint.ScaleY, minimum: PuppetJoint.MinScale, maximum: PuppetJoint.MaxScale);
            x.IsEnabled = y.IsEnabled = !part.LockPosition;
            ((FrameworkElement)angle.Parent).IsEnabled = !part.LockRotation;
            sx.IsEnabled = sy.IsEnabled = !part.LockScale;
            // A dial edit should reuse the exact saved values from all untouched fields.
            var initial = new[] { x.Text, y.Text, angle.Text, sx.Text, sy.Text };
            static double ReadEdit(TextBox field, string original, double current, string label,
                double min = double.NegativeInfinity, double max = double.PositiveInfinity)
            {
                if (!field.IsEnabled || field.Text == original) return current;
                if (!double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
                    !double.IsFinite(value) || value < min || value > max)
                    throw new InvalidDataException(double.IsFinite(min) && double.IsFinite(max)
                        ? $"{label} must be between {min:G} and {max:G}." : $"Enter a valid number for {label}.");
                return value;
            }

            PuppetJoint ReadJoint() => part.Joint with
            {
                Position = new(ReadEdit(x, initial[0], part.Joint.Position.X, "Local X"),
                    ReadEdit(y, initial[1], part.Joint.Position.Y, "Local Y")),
                Rotation = ReadEdit(angle, initial[2], part.Joint.Rotation, "Local rotation"),
                ScaleX = ReadEdit(sx, initial[3], part.Joint.ScaleX, "Scale X", PuppetJoint.MinScale, PuppetJoint.MaxScale),
                ScaleY = ReadEdit(sy, initial[4], part.Joint.ScaleY, "Scale Y", PuppetJoint.MinScale, PuppetJoint.MaxScale)
            };
            var live = Toggle("Live preview", true);
            var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
            fields.Children.Add(validation);
            var originalPreview = preview;
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(45) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!ReferenceEquals(active, session) || !ReferenceEquals(session.Engine.Current, doc)) return;
                try
                {
                    preview = live.IsChecked == true
                        ? session.Engine.Preview(doc, Command.Of("puppet.joint", ReadJoint(), selected.Id))
                        : originalPreview;
                    validation.Text = "";
                    UpdateCanvas();
                }
                catch (Exception error) when (error is FormatException or InvalidDataException or OverflowException)
                { validation.Text = error.Message; }
            };
            void QueuePreview() { timer.Stop(); timer.Start(); }
            foreach (var box in new[] { x, y, angle, sx, sy }) box.TextChanged += (_, _) => QueuePreview();
            live.Click += (_, _) => QueuePreview();
            dialog.Loaded += (_, _) => puppetPropertiesPreviewOpen = true;
            dialog.Closed += (_, _) =>
            {
                timer.Stop();
                puppetPropertiesPreviewOpen = false;
                if (ReferenceEquals(active, session))
                {
                    preview = originalPreview;
                    UpdateCanvas();
                }
            };
            fields.Children.Add(Button("Apply Local Transform", () => Guard(() =>
            {
                var joint = ReadJoint();
                timer.Stop();
                preview = originalPreview;
                if (Run("puppet.joint", joint, selected.Id)) dialog.Close();
            })));
            if (selected.Children.Any(art => art.Id == part.ActiveVariant && art.Kind == LayerKind.Raster))
            {
                fields.Children.Add(Button("Edit Mesh on Canvas", () =>
                {
                    dialog.Close();
                    EditPuppetMesh(selected.Id);
                }));
                if (part.Mesh is not null) Save("Reset Mesh", () => Run<PuppetMesh?>("puppet.mesh", null, selected.Id));
            }
            var variant = Choice("Active artwork", selected.Children,
                selected.Children.FirstOrDefault(layer => layer.Id == part.ActiveVariant), nameof(Layer.Name));
            Save("Switch Artwork", () => variant.SelectedItem is Layer layer && Run("puppet.variant", layer.Id, selected.Id));
            Save("Reset Joint to Rest", () => Run("puppet.pose", new PuppetPoseAction("reset", PartId: selected.Id), group.Id));
        }
        else
        {
            Label("Alt-drag a limb to pose its chain. Right-drag a joint to rotate it in either mode. Left-drag to edit its pivot in Rig or move the joint in Pose.");
            var mode = Choice("Mode", Enum.GetValues<PuppetMode>(), rig.Mode);
            var show = Toggle("Show joints on canvas", rig.ShowRig);
            Save("Apply Mode", () => Run("puppet.options", new PuppetOptions((PuppetMode)mode.SelectedItem, show.IsChecked == true), group.Id));
            Save("Set Current as Rest Pose", () => Run("puppet.pose", new PuppetPoseAction("setRest"), group.Id));
            Save("Restore Rest Pose", () => Run("puppet.pose", new PuppetPoseAction("reset"), group.Id));
            var poses = Choice("Saved poses", rig.Poses?.Keys.ToArray() ?? [], null);
            var name = Input("Pose name", "");
            Save("Save or Update Pose", () => Run("puppet.pose", new PuppetPoseAction("save", name.Text), group.Id));
            foreach (string action in new[] { "Recall", "Duplicate", "Rename", "Delete" })
                Save(action + " Pose", () => poses.SelectedItem is string old &&
                    Run("puppet.pose", new PuppetPoseAction(action.ToLowerInvariant(), old, name.Text), group.Id));
        }
        fields.Children.Add(GroupPassThrough(selected));
        fields.Children.Add(Button("Close", dialog.Close));
        var effects = new StackPanel();
        fields.Children.Insert(0, new Expander { Header = "Layer Effects", Content = effects, Margin = new Thickness(0, 8, 0, 0) });
        var previousEditor = effectEditor;
        var previousDialog = effectDialog;
        effectEditor = effects;
        effectDialog = dialog;
        PopulateEffects(selected);
        try { dialog.ShowDialog(); }
        finally { effectEditor = previousEditor; effectDialog = previousDialog; }
    }
}
