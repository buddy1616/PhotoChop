using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Chop.Core;
using Microsoft.Win32;

namespace PhotoChop;

public partial class MainWindow
{
    private const string TextLayerGeometry = "M 1,1 L 15,1 15,15 1,15 Z M 4,6 L 4,4 12,4 12,6 M 8,4 L 8,12 M 6,12 L 10,12";
    private static System.Windows.Shapes.Path LayerArt(string geometry) => new()
    {
        Width = 16, Height = 16, Stretch = Stretch.Uniform, Data = Geometry.Parse(geometry),
        Stroke = Brushes.LightGray, StrokeThickness = 1
    };

    private sealed record LayerRow(Layer Layer, string? Parent, int Depth, bool Collapsed, bool EditingMask)
    {
        public double EyeOpacity => Layer.Visible ? 1 : .35;
        public Visibility HiddenEye => Layer.Visible ? Visibility.Collapsed : Visibility.Visible;
        public Visibility GroupVisibility => Layer.Kind == LayerKind.Group ? Visibility.Visible : Visibility.Collapsed;
        public Visibility MaskVisibility => Layer.Mask is null ? Visibility.Collapsed : Visibility.Visible;
        public string GroupGlyph => Collapsed ? "▸" : "▾";
        public string LockGlyph => Layer.Locked ? "\uE72E" : "\uE785";
        public string TransformTip => Layer.TransformsEnabled ? "Bypass unbaked transforms, adjustments, and filters" : "Show unbaked transforms, adjustments, and filters";
        public double TransformIconOpacity => Layer.TransformsEnabled ? 1 : .4;
        public double MaskIconOpacity => Layer.MaskEnabled ? 1 : .4;
        public Brush? MaskBorder => EditingMask ? Brushes.DeepSkyBlue : null;
        public string? TypeIcon => Layer.Kind switch
        {
            LayerKind.Group when Layer.Puppet is not null => "M 8,1 L 10,3 8,5 6,3 Z M 8,5 L 8,9 M 2,7 L 8,6 14,7 M 8,9 L 4,14 M 8,9 L 12,14",
            LayerKind.Group when Layer.PuppetPart is not null => "M 3,2 L 5,4 3,6 1,4 Z M 5,5 L 11,11 M 12,9 L 15,12 12,15 9,12 Z",
            LayerKind.Group => "M 1,4 L 1,13 15,13 15,5 8,5 6,3 1,3 Z",
            LayerKind.Video => "M 2,3 L 14,3 14,13 2,13 Z M 6,5 L 11,8 6,11 Z",
            LayerKind.ParticleEmitter => "M 3,2 L 5,2 4,7 2,7 Z M 8,4 L 10,4 9,10 7,10 Z M 13,7 L 15,7 14,13 12,13 Z",
            LayerKind.Audio => "M 5,12 L 5,4 13,2 13,10 M 5,12 L 1,12 1,15 5,15 Z M 13,10 L 9,10 9,13 13,13 Z",
            LayerKind.Effect => "M 9,1 C 5,1 6,12 2,13 M 3,6 L 10,6 M 10,7 L 15,13 M 15,7 L 10,13",
            LayerKind.Rectangle or LayerKind.Ellipse => "M 8,1 L 15,14 1,14 Z",
            LayerKind.Path => "M 2,13 C 14,12 2,4 14,3 M 1,12 L 3,12 3,14 1,14 Z M 13,2 L 15,2 15,4 13,4 Z",
            LayerKind.Chop => "M 3,1 L 10,1 14,5 14,14 3,14 Z M 10,1 L 10,5 14,5 M 5,9 L 12,9",
            LayerKind.Fill => "M 2,2 L 14,2 14,14 2,14 Z",
            LayerKind.Text => TextLayerGeometry,
            _ => null
        };
        public Visibility TypeVisibility => Layer.IsLayoutGroup || TypeIcon is null ? Visibility.Collapsed : Visibility.Visible;
        public Brush? TypeFill => (Layer.IsLayoutObject ? Layer.Layout!.Fill : Layer.Kind == LayerKind.Fill ? Layer.Color : null) is { } ink
            ? LayoutColor(Format.Color(ink)) : null;
        private static SolidColorBrush LayoutColor(uint ink) =>
            new(Color.FromArgb((byte)(ink >> 24), (byte)(ink >> 16), (byte)(ink >> 8), (byte)ink));
        public System.Windows.Media.Imaging.BitmapSource? QrIcon => Layer.Kind == LayerKind.QrCode ? qrLayerIcon.Value : null;
        public Visibility QrIconVisibility => Layer.Kind == LayerKind.QrCode ? Visibility.Visible : Visibility.Collapsed;
        public Visibility LayoutIconVisibility => Layer.IsLayoutGroup ? Visibility.Visible : Visibility.Collapsed;
        public Thickness Indent => new(Depth * 13, 0, 3, 0);
        public Visibility EffectsVisibility => Layer.Effects.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ClippingVisibility => Layer.Clipped ? Visibility.Visible : Visibility.Collapsed;
        public Visibility VectorMaskVisibility => Layer.VectorMask is null ? Visibility.Collapsed : Visibility.Visible;
        public double VectorMaskOpacity => Layer.VectorMask?.Enabled == true ? 1 : .4;
        public Thickness NameIndent => Layer.Kind == LayerKind.Group ? new(2, 0, 0, 0) : new(Depth * 13 + 16, 0, 0, 0);
    }
    private StackPanel? effectEditor;
    private Window? effectDialog;

    private sealed record LogRow(LogEntry Entry)
    {
        public override string ToString()
        {
            var command = Entry.Command;
            string args = command.Args.ValueKind == JsonValueKind.Object
                ? string.Join("  ", command.Args.EnumerateObject().Select(property =>
                {
                    string value = property.Value.ValueKind switch
                    {
                        JsonValueKind.Array => $"[{property.Value.GetArrayLength()} entries]",
                        JsonValueKind.String when property.Name is "data" or "png" => "[embedded resource]",
                        _ => property.Value.GetRawText()
                    };
                    return $"{property.Name}={value}";
                }))
                : command.Args.GetRawText();
            if (args.Length > 400) args = args[..400] + "…";
            return $"{Entry.Timestamp:HH:mm:ss}  {(Entry.Success ? "✓" : "✗")}  {command.Name}\n" +
                $"Document {Entry.DocumentId ?? "—"}   Target {command.Target ?? "—"}\n{args}\n{Entry.Error}";
        }
    }

    private sealed class HistoryRow(string label)
    {
        public string Label => label;
        public override string ToString() => Label;
    }

    private void RestoreHistoryScroll()
    {
        var session = active;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(session, active) || !history.IsVisible) return;
            if (session?.HistoryScrollOffset is { } offset && HistoryScrollViewer(history) is { } scroll)
                scroll.ScrollToVerticalOffset(offset);
            else if (history.SelectedItem is { } step)
                history.ScrollIntoView(step);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static ScrollViewer? HistoryScrollViewer(DependencyObject node)
    {
        if (node is ScrollViewer scroll) return scroll;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (HistoryScrollViewer(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }

    private Point layerDragStart;
    private LayerRow[]? layerDrag;

    private void BuildPanels()
    {
        var layerButtons = new WrapPanel { Margin = new Thickness(3, 1, 3, 1) };
        var rasterButton = LayerIconButton("+", "New Layer", () => { if (SelectedLayoutGroup() is not null) CreateLayoutObject(); else CreateLayer(LayerKind.Raster); }, glyph: false);
        var groupButton = LayerArtButton("New Group", () =>
        {
            if (SelectedLayers().Length == 0) CreateLayer(LayerKind.Group);
            else Group();
        },
            "M 0,2 L 7,2 9,4 19,4 19,6 3,6 0,14 Z M 3.5,7 L 21,7 18,15 0,15 Z");
        var deleteButton = LayerIconButton("\uE74D", "Delete Layer or Group", DeleteLayer);
        layerButtons.Children.Add(rasterButton);
        layerButtons.Children.Add(groupButton);
        BindLayerDrop(rasterButton, "Copy here", DuplicateDropped);
        BindLayerDrop(groupButton, "Copy here", DuplicateDropped);
        BindLayerDrop(deleteButton, "Delete here", rows =>
        {
            if (Confirm($"Delete the {rows.Length} dropped layer(s) or group(s)?"))
                Run("layers.delete", new LayerBatch(rows.Select(row => row.Layer.Id).ToArray()));
        }, copy: false);
        var maskButton = LayerMaskButton();
        maskButton.ContextMenu = new ContextMenu();
        maskButton.ContextMenuOpening += OpenMaskMenu;
        BindLayerDrop(maskButton, "Add mask here", rows => Run("mask.add", 0, rows[0].Layer.Id, rows[0].Layer.Id), copy: false, single: true);
        layerButtons.Children.Add(maskButton);
        layerButtons.Children.Add(deleteButton);
        DockPanel.SetDock(properties, System.Windows.Controls.Dock.Top);
        DockPanel.SetDock(layerButtons, System.Windows.Controls.Dock.Bottom);
        layersPanel.Children.Add(properties);
        layersPanel.Children.Add(layerButtons);
        layers.ItemTemplate = (DataTemplate)FindResource("LayerRowTemplate");
        var itemStyle = new Style(typeof(ListBoxItem));
        itemStyle.Setters.Add(new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        layers.ItemContainerStyle = itemStyle;
        layersPanel.Children.Add(layers);
        layers.SelectionChanged += (_, e) =>
        {
            if (syncing || active is null) return;
            CancelTransform();
            CancelPathEditing();
            active.ActiveId = (e.AddedItems.OfType<LayerRow>().LastOrDefault() ?? layers.SelectedItem as LayerRow)?.Layer.Id;
            if (active.VectorMaskTarget != active.ActiveId)
            {
                active.VectorMaskTarget = null;
                active.VectorMaskOnly = false;
            }
            RefreshChannels();
            if (active.ChannelView != "composite") UpdateCanvas();
            if (active.Engine.Current?.Floating is { } floating && floating.LayerId != active.ActiveId)
            {
                Run("selection.commitFloating", 0);
                return;
            }
            if (active.MaskTarget != active.ActiveId) { active.MaskTarget = null; active.MaskOnly = null; UpdateCanvas(); }
            RefreshProperties();
            RefreshTools();
            RefreshPathOverlay();
            Say();
        };
        layers.MouseDoubleClick += (_, e) =>
        {
            if (RowAt(e.OriginalSource) is not { Layer: var clicked } || IsButton(e.OriginalSource) || active is null) return;
            active.ActiveId = clicked.Id;
            if (clicked.Puppet is not null || clicked.PuppetPart is not null) EditPuppet(clicked);
            else if (clicked.Layout is not null) EditLayout(clicked);
            else if (clicked.Kind == LayerKind.Text) EditText(clicked);
            else Rename();
            e.Handled = true;
        };
        layers.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (TryToggleClipping(e)) { layerDrag = null; e.Handled = true; return; }
            layerDragStart = layers.PointToScreen(e.GetPosition(layers));
            layerDrag = IsButton(e.OriginalSource) || RowAt(e.OriginalSource) is not { } row ? null :
                layers.SelectedItems.Contains(row) ? DragRoots(layers.SelectedItems.OfType<LayerRow>()) : [row];
        };
        layers.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => layerDrag = null), true);
        layers.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) { layerDrag = null; return; }
            if (layerDrag is not { } row || RowAt(e.OriginalSource) is null ||
                (layers.PointToScreen(e.GetPosition(layers)) - layerDragStart).Length < 8) return;
            layerDrag = null;
            DragLayer(row);
        };
        layers.QueryCursor += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Alt || ClippingUpperAt(Mouse.GetPosition(layers)) is null) return;
            e.Cursor = ToolCursors.Clipping;
            e.Handled = true;
        };
        layers.DragOver += (_, e) =>
        {
            var hint = GetDrop(e);
            e.Effects = hint is null ? DragDropEffects.None : DragDropEffects.Move;
            if (layerDragAdorner is { } adorner)
            {
                adorner.Pointer = e.GetPosition(layers);
                adorner.Hint = hint;
                adorner.InvalidateVisual();
            }
            e.Handled = true;
        };
        layers.DragLeave += (_, _) =>
        {
            if (layerDragAdorner is { } adorner) { adorner.Hint = null; adorner.InvalidateVisual(); }
        };
        layers.Drop += (_, e) =>
        {
            if (active is null || GetDrop(e) is not { } hint) return;
            if (hint.IntoGroup && hint.Order.Parent is { } parent) active.Collapsed.Remove(parent);
            var ids = hint.Source.Select(row => row.Layer.Id).ToArray();
            if (Run("layers.move", new LayerBatch(ids, hint.Order), selectId: ids[0]))
                SelectRows(ids);
            e.Handled = true;
        };

        BuildLayerMenu();
        history.Margin = new Thickness(4);
        history.SelectionChanged += (_, _) =>
        {
            if (!syncing && history.SelectedIndex >= 0 && active is { } session)
                Run("history.go", session.Engine.HistoryBase + history.SelectedIndex);
        };

        history.IsVisibleChanged += (_, _) => { if (history.IsVisible) RestoreHistoryScroll(); };
        history.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (!syncing && history.IsVisible && e.VerticalChange != 0 && e.ExtentHeightChange == 0 &&
                e.ViewportHeightChange == 0 && active is { } session)
                session.HistoryScrollOffset = e.VerticalOffset;
        }));
        BuildHistoryMenu();

        var logActions = new WrapPanel { Margin = new Thickness(5) };
        logActions.Children.Add(Button("Copy selected", () => ExportLog(true, true)));
        logActions.Children.Add(Button("Export script", () => ExportLog(false, false)));
        logActions.Children.Add(Button("Export script with outputs", () => ExportLog(false, false, includeOutputs: true),
            "Use output1, output2, and so on to supply new paths when replaying"));
        logActions.Children.Add(Button("Clear display", () =>
        {
            if (active is null) return;
            active.LogStart = DisplayLog(active).Count();
            RefreshLog();
        }));
        var recording = new CheckBox { Content = "Record", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5) };
        recording.Click += (_, _) => { if (active is not null) active.Recording = recording.IsChecked == true; };
        recording.Tag = "Recording";
        logActions.Children.Add(recording);
        DockPanel.SetDock(logActions, System.Windows.Controls.Dock.Top);
        logPanel.Children.Add(logActions);
        commandLog.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        logPanel.Children.Add(commandLog);
        panelContent.Add("Tools", new ScrollViewer { Content = toolStack, MinWidth = 51, MaxWidth = 86,
            HorizontalAlignment = HorizontalAlignment.Left, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        panelContent.Add(PalettePane, toolColors);
        panelContent.Add("Navigation", BuildNavigation());
        panelContent.Add("Info", BuildInfo());
        panelContent.Add(LightingPaneName, BuildLightingPane());
        panelContent.Add("Layers", layersPanel);
        panelContent.Add("Channels", BuildChannels());
        panelContent.Add("History", history);
        panelContent.Add("Command Log", logPanel);
        panelContent.Add(TimelinePaneName, BuildTimelinePane());
        panelContent.Add(AutoMatrixPaneName, BuildAutoMatrixPane());
    }

    private static bool IsButton(object original)
    {
        for (var element = original as DependencyObject; element is Visual; element = VisualTreeHelper.GetParent(element))
            if (element is ButtonBase) return true;
        return false;
    }

    private void ToggleRowVisibility(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LayerRow row })
            Run("layer.visibility", !row.Layer.Visible, row.Layer.Id);
    }

    private void ToggleRowLock(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LayerRow row })
            Run("layer.lock", !row.Layer.Locked, row.Layer.Id);
    }

    private void ToggleRowGroup(object sender, RoutedEventArgs e)
    {
        if (active is null || sender is not FrameworkElement { DataContext: LayerRow row }) return;
        if (!active.Collapsed.Add(row.Layer.Id)) active.Collapsed.Remove(row.Layer.Id);
        else if (active.ActiveId is { } selected && !Rows(active.Engine.Current!.Layers, null, 0).Any(item => item.Layer.Id == selected))
            active.ActiveId = row.Layer.Id;
        Refresh();
    }

    private void ToggleRowMask(object sender, RoutedEventArgs e)
    {
        if (active is null || sender is not FrameworkElement { DataContext: LayerRow row }) return;
        CancelTransform();
        CancelGesture();
        active.ActiveId = row.Layer.Id;
        if (active.VectorMaskTarget is not null) CancelPathEditing();
        active.VectorMaskTarget = null;
        active.VectorMaskOnly = false;
        bool isolated = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        if (isolated)
        {
            active.MaskOnly = active.MaskOnly == row.Layer.Id ? null : row.Layer.Id;
            active.MaskTarget = row.Layer.Id;
        }
        else
        {
            active.MaskOnly = null;
            active.MaskTarget = active.MaskTarget == row.Layer.Id ? null : row.Layer.Id;
        }
        Refresh();
    }

    private void AddOrSelectMask()
    {
        if (active is null || ActiveLayer() is not { } layer) return;
        if (layer.Mask is null && !Run("mask.add", 0, layer.Id)) return;
        if (active.VectorMaskTarget is not null) CancelPathEditing();
        active.VectorMaskTarget = null;
        active.VectorMaskOnly = false;
        active.MaskTarget = layer.Id;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
            active.MaskOnly = active.MaskOnly == layer.Id ? null : layer.Id;
        Refresh();
    }

    private string? DestinationGroup()
    {
        if (ActiveLayer() is not { } layer || active?.Engine.Current is not { } doc) return null;
        var puppet = ActivePuppet(doc, layer.Id);
        if (puppet is not null)
            return doc.AllLayers().FirstOrDefault(group => group.Children.Any(child => child.Id == puppet.Id))?.Id;
        return layer.Kind == LayerKind.Group ? layer.Id :
            doc.AllLayers().FirstOrDefault(group => group.Children.Any(child => child.Id == layer.Id))?.Id;
    }

    private ReorderArgs NewLayerPosition()
    {
        if (active?.Engine.Current is not { } doc || ActiveLayer() is not { } anchor) return new(null, null);
        var all = doc.AllLayers().ToArray();
        Layer? Parent(Layer child) => all.FirstOrDefault(group => group.Children.Any(item => item.Id == child.Id));
        var parent = Parent(anchor);
        // Regular layers cannot be inserted inside a layout or into the structure of a puppet.
        while (parent is not null && (parent.IsLayoutGroup || parent.Puppet is not null || parent.PuppetPart is not null))
        {
            anchor = parent;
            parent = Parent(anchor);
        }
        var siblings = parent?.Children ?? doc.Layers;
        string? before = siblings.SkipWhile(item => item.Id != anchor.Id).Skip(1).FirstOrDefault()?.Id;
        return new(parent?.Id, before);
    }

    private LayerRow? RowAt(object original) => original is DependencyObject element &&
        ItemsControl.ContainerFromElement(layers, element) is ListBoxItem item ? item.Content as LayerRow : null;

    private void RefreshLayers()
    {
        if (active?.Engine.Current is not { } doc) { layers.ItemsSource = null; return; }
        var selection = layers.SelectedItems.OfType<LayerRow>().Select(row => row.Layer.Id).ToHashSet();
        var previous = active.ActiveId;
        var rows = Rows(doc.Layers, null, 0).ToArray();
        layers.ItemsSource = rows;
        var selected = rows.FirstOrDefault(row => row.Layer.Id == active.ActiveId) ?? rows.FirstOrDefault();
        active.ActiveId = selected?.Layer.Id;
        if (selected is null) return;
        layers.SelectedItem = selected;
        if (previous is not null && selection.Contains(previous))
            foreach (var row in rows.Where(row => row != selected && selection.Contains(row.Layer.Id))) layers.SelectedItems.Add(row);
    }

    private IEnumerable<LayerRow> Rows(IEnumerable<Layer> items, string? parent, int depth)
    {
        foreach (var layer in items.Reverse())
        {
            bool collapsed = active?.Collapsed.Contains(layer.Id) == true;
            yield return new(layer, parent, depth, collapsed, active?.MaskTarget == layer.Id);
            if (!collapsed)
                foreach (var child in Rows(layer.Children, layer.Id, depth + 1)) yield return child;
        }
    }

    private Layer? ActiveLayer() => active?.Engine.Current?.AllLayers().FirstOrDefault(layer => layer.Id == active.ActiveId);

    private void CreateLayer(LayerKind kind, PointD? point = null, int width = 100, int height = 100, RichText? typography = null, double cornerRadius = 0)
    {
        var origin = point ?? new PointD(0, 0);
        string id = Format.Id();
        string text = "Text", font = "Liberation Sans", color = foreground;
        double size = 48;
        if (kind == LayerKind.Fill)
        {
            if (ColorPickerDialog.Show(this, "Fill layer color", foreground) is not { } fill) return;
            color = fill;
        }
        var placement = NewLayerPosition();
        string? parent = placement.Parent;
        if (active?.Engine.Current is not { } doc) return;
        if (kind == LayerKind.ParticleEmitter && point is null)
            origin = new((doc.Width - ParticleAsset.Raindrop.Width) / 2d, (doc.Height - ParticleAsset.Raindrop.Height) / 2d);
        if (parent is not null)
        {
            active.Collapsed.Remove(parent);
            if (typography is null && (point is not null || kind == LayerKind.ParticleEmitter) && Chop.Rendering.SkiaRenderer.WorldMatrix(doc.Layers, parent, SkiaSharp.SKMatrix.Identity) is { } matrix &&
                matrix.TryInvert(out var inverse))
            {
                var local = inverse.MapPoint((float)origin.X, (float)origin.Y);
                origin = new(local.X, local.Y);
            }
        }
        string name = kind switch { LayerKind.Raster => NextLayerName("Layer"), LayerKind.Fill => NextLayerName("Fill"), LayerKind.Group => NextLayerName("Group"), LayerKind.Effect => NextLayerName("Effect"), LayerKind.ParticleEmitter => NextLayerName("Particle Emitter"), _ => kind.ToString() };
        var args = new LayerArgs(id, name, kind, Parent: parent, Transform: new(origin.X, origin.Y),
            Width: width, Height: height, Text: text, Font: font, Size: size, Color: color, Typography: typography,
            CanvasAlignedText: typography is not null, CornerRadius: cornerRadius,
            EmitterSeed: kind == LayerKind.ParticleEmitter ? Random.Shared.Next() : 0, Before: placement.Before);
        if (kind == LayerKind.Text) { BeginTextEdit(args, null); return; }
        Run("layer.create", args, selectId: id);
    }

    private void Duplicate() { if (active?.ActiveId is { } source) Duplicate(source); }

    private void Duplicate(string source)
    {
        string id = Format.Id();
        Run("layer.duplicate", id, source, id);
    }

    private void Rename(bool returnToText = false, string? pendingName = null)
    {
        if (ActiveLayer() is not { } layer) return;
        var session = active;
        var dialog = new Window { Owner = EditorOwner, Title = "Layer Properties", Width = 460, Height = layer.Kind is LayerKind.Audio or LayerKind.Video ? 650 : layer.Kind == LayerKind.QrCode ? 620 : 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var shell = new DockPanel { Margin = new Thickness(14) };
        var header = new StackPanel();
        var name = new TextBox { Text = pendingName ?? layer.Name, Margin = new Thickness(2, 2, 2, 6) };
        header.Children.Add(new Label { Content = "Name", Target = name });
        header.Children.Add(name);
        header.Children.Add(LayerDataButton(dialog, layer.Id));
        if (layer.Kind == LayerKind.Group) header.Children.Add(GroupPassThrough(layer));
        bool sourceReplaced = false;
        if (layer.Kind is LayerKind.Audio or LayerKind.Video)
            header.Children.Add(MediaSourceButton(dialog, layer, () => { sourceReplaced = true; dialog.Close(); }));
        if (layer.Kind == LayerKind.Audio) AddAudioProperties(dialog, layer, header);
        if (layer.Kind == LayerKind.Video) AddVideoProperties(dialog, layer, header);
        if (layer.Kind == LayerKind.ParticleEmitter)
            header.Children.Add(Button("Emitter Settings…", () =>
            {
                if (session?.Engine.Current?.AllLayers().FirstOrDefault(item => item.Id == layer.Id) is { } current)
                    EditParticleEmitter(current);
            }));
        if (layer.Kind == LayerKind.QrCode) AddQrProperties(dialog, layer, header);
        var done = Button("Rename and close", () =>
        {
            if (name.Text == ActiveLayer()?.Name || Run("layer.rename", name.Text, layer.Id)) dialog.DialogResult = true;
        });
        done.IsDefault = true;
        DockPanel.SetDock(header, System.Windows.Controls.Dock.Top);
        DockPanel.SetDock(done, System.Windows.Controls.Dock.Bottom);
        shell.Children.Add(header);
        shell.Children.Add(done);
        effectEditor = new StackPanel();
        shell.Children.Add(new ScrollViewer { Content = effectEditor, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = shell;
        PopulateEffects(layer);
        dialog.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        effectDialog = dialog;
        try { dialog.ShowDialog(); }
        finally { effectEditor = null; effectDialog = null; }
        if (sourceReplaced && ReferenceEquals(active, session) && ActiveLayer()?.Id == layer.Id)
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(active, session) && ActiveLayer()?.Id == layer.Id) Rename(returnToText, name.Text);
            });
            return;
        }
        if (returnToText && ReferenceEquals(active, session) && ActiveLayer() is { Kind: LayerKind.Text } text &&
            text.Id == layer.Id)
            BeginTextEdit(null, text);
    }

    private string NextLayerName(string prefix)
    {
        var names = active?.Engine.Current?.AllLayers().Select(layer => layer.Name).ToHashSet() ?? [];
        int number = 1;
        while (names.Contains($"{prefix} {number}")) number++;
        return $"{prefix} {number}";
    }

    private void MergeDown()
    {
        if (ActiveLayer() is not { } upper || active?.Engine.Current is not { } doc) return;
        var parent = doc.AllLayers().FirstOrDefault(item => item.Children.Any(child => child.Id == upper.Id));
        var siblings = parent?.Children ?? doc.Layers;
        int index = Array.FindIndex(siblings, item => item.Id == upper.Id);
        if (index < 1) { Say("There is no layer underneath in the same group."); return; }
        Run("layer.mergeDown", 0, upper.Id, siblings[index - 1].Id);
    }

    private void DeleteLayer() => RunLayer("layer.delete", 0);

    private string[] SelectedLayers() => layers.SelectedItems.OfType<LayerRow>().Select(row => row.Layer.Id).ToArray();

    private void Group()
    {
        var ids = SelectedLayers();
        if (ids.Length == 0) return;
        string id = Format.Id();
        Run("layer.group", new GroupArgs(id, NextLayerName("Group"), ids, active?.ActiveId), selectId: id);
    }

    private void MoveToGroup()
    {
        if (ActiveLayer() is not { } layer || active?.Engine.Current is not { } doc) return;
        var dialog = new Window { Owner = this, Title = "Move layer", Width = 360, Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var options = new ListBox { SelectedIndex = 0, DisplayMemberPath = "Name" };
        options.Items.Add(new Layer("", "Canvas root", LayerKind.Group));
        foreach (var group in doc.AllLayers().Where(item => item.Kind == LayerKind.Group && item.Id != layer.Id)) options.Items.Add(group);
        options.SelectedIndex = 0;
        var ok = Button("Move", () => dialog.DialogResult = true);
        ok.IsDefault = true;
        DockPanel.SetDock(ok, System.Windows.Controls.Dock.Bottom);
        panel.Children.Add(ok);
        panel.Children.Add(options);
        dialog.Content = panel;
        if (dialog.ShowDialog() == true && options.SelectedItem is Layer selected)
            RunLayer("layer.reorder", new ReorderArgs(selected.Id == "" ? null : selected.Id, null));
    }

    private bool Confirm(string action) => MessageBox.Show(this, action, "CHOP", MessageBoxButton.OKCancel,
        MessageBoxImage.Warning) == MessageBoxResult.OK;

    private void Merge()
    {
        var ids = SelectedLayers();
        if (ids.Length < 2) { Say("Select at least two adjacent sibling layers."); return; }
        if (!Confirm("Merge selected layers into one raster layer?")) return;
        string id = Format.Id();
        Run("layer.merge", new MergeArgs(id, "Merged", ids), selectId: id);
    }

    private void Flatten()
    {
        if (active is null || !Confirm("Flatten all layers into a single raster layer?")) return;
        string id = Format.Id();
        Run("document.flatten", id, selectId: id);
    }

    private CheckBox GroupPassThrough(Layer layer)
    {
        var check = new CheckBox { Content = "Pass through", IsChecked = layer.PassThrough,
            Margin = new Thickness(0, 6, 0, 6),
            ToolTip = "Blend children with layers below when the group is fully opaque and has no active masks or effects." };
        check.Click += (_, _) =>
        {
            if (!Run("layer.passThrough", check.IsChecked == true, layer.Id))
                check.IsChecked = ActiveLayer()?.PassThrough ?? layer.PassThrough;
        };
        return check;
    }

    private void RefreshProperties()
    {
        properties.Children.Clear();
        if (ActiveLayer() is not { } layer) return;

        void AddLabel(DockPanel row, string text)
        {
            var label = new TextBlock { Text = text, Width = 48, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(label, System.Windows.Controls.Dock.Left);
            row.Children.Add(label);
        }

        var blendRow = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        AddLabel(blendRow, "Blend");
        var modes = new ComboBox { ItemsSource = Enum.GetValues<Blend>(), SelectedItem = layer.Blend,
            MinHeight = 0, Padding = new Thickness(4, 1, 4, 1), ToolTip = "Blend mode" };
        System.Windows.Automation.AutomationProperties.SetName(modes, "Blend mode");
        LiveComboNavigation.Enable(modes);
        modes.SelectionChanged += (_, _) =>
        {
            if (modes.SelectedItem is Blend blend && ActiveLayer()?.Id == layer.Id)
                Run("layer.blend", blend, layer.Id, updateProperties: false);
        };
        blendRow.Children.Add(modes);
        properties.Children.Add(blendRow);

        var opacityRow = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        opacityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        opacityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        void AddOpacity(string label, string name, string command, double value, int column)
        {
            var row = new DockPanel { Margin = new Thickness(column == 0 ? 0 : 8, 0, 0, 0), ToolTip = name };
            row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center });
            var control = StyleFields.Range(value * 100, 0, 100);
            control.Row.Margin = new Thickness(0);
            control.Input.Width = 52;
            control.Input.MinHeight = 0;
            control.Input.Padding = new Thickness(3, 1, 3, 1);
            control.Input.TextAlignment = TextAlignment.Right;
            control.Slider.MinHeight = 0;
            System.Windows.Automation.AutomationProperties.SetName(control.Input, name);
            System.Windows.Automation.AutomationProperties.SetName(control.Slider, name);
            void Save()
            {
                var selected = ActiveLayer();
                if (selected?.Id != layer.Id) return;
                double current = command == "layer.opacity" ? selected.Opacity : selected.FillOpacity;
                if (Math.Abs(control.Slider.Value / 100 - current) > 1e-8)
                    Run(command, control.Slider.Value / 100, layer.Id, updateProperties: false);
            }
            control.Slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => Save()));
            control.Slider.PreviewKeyUp += (_, _) => Save();
            control.Slider.PreviewMouseLeftButtonUp += (_, _) => Save();
            control.Input.LostKeyboardFocus += (_, _) => Save();
            control.Input.AddHandler(UIElement.PreviewMouseWheelEvent, new System.Windows.Input.MouseWheelEventHandler((_, _) => Save()), true);
            row.Children.Add(control.Row);
            Grid.SetColumn(row, column);
            opacityRow.Children.Add(row);
        }
        AddOpacity("Opacity", "Opacity (%)", "layer.opacity", layer.Opacity, 0);
        AddOpacity("Fill", "Fill opacity (%)", "layer.fillOpacity", layer.FillOpacity, 1);
        properties.Children.Add(opacityRow);
        if (effectEditor is not null) PopulateEffects(layer);
    }

    private void PopulateEffects(Layer layer)
    {
        if (effectEditor is not { } panel) return;
        panel.Children.Clear();
        if (layer.Puppet is null && layer.PuppetPart is null)
        {
            AddChopProperties(layer, panel);
            if (layer.Layout is not null) panel.Children.Add(Button("Layout Properties…", () => EditLayout(layer)));
            if (layer.Kind == LayerKind.Fill)
                panel.Children.Add(Button("Fill color…", () =>
                {
                    if (ColorPickerDialog.Show(effectDialog ?? EditorOwner, "Fill layer color", layer.Color) is { } color)
                        Run("layer.fill", color, layer.Id);
                }));
            var transformRow = new WrapPanel();
            transformRow.Children.Add(Button("Transform…", EditTransform, "Edit the layer’s combined transform"));
            transformRow.Children.Add(Button("Reset Transform", () =>
            {
                if (Confirm("Reset the layer transform to its defaults?")) RunLayer("layer.resetTransform", 0);
            }));
            if (layer.Kind is not (LayerKind.Effect or LayerKind.Fill)) panel.Children.Add(transformRow);
        }
        panel.Children.Add(new TextBlock { Text = "Effects", FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 8, 2, 4) });
        var effectKinds = new ComboBox
        {
            ItemsSource = Enum.GetValues<EffectKind>()
                .Where(kind => CommandEngine.SupportsEffect(layer, kind) && kind != EffectKind.BlendMode && !Chop.Core.Effect.IsLegacyNoise(kind) && (kind != EffectKind.PathFill || layer.Kind == LayerKind.Path) &&
                    (kind != EffectKind.Transform || layer.Kind is not (LayerKind.Effect or LayerKind.Fill)))
                .Select(kind => new { Kind = kind, Name = EffectName(kind) })
                .OrderBy(effect => effect.Name, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            DisplayMemberPath = "Name", SelectedValuePath = "Kind", SelectedIndex = 0, Margin = new Thickness(2)
        };
        var add = Button("Add effect", () => { if (effectKinds.SelectedValue is EffectKind kind) AddEffect(kind); });
        var row = new DockPanel();
        DockPanel.SetDock(add, System.Windows.Controls.Dock.Right);
        row.Children.Add(add);
        row.Children.Add(effectKinds);
        panel.Children.Add(row);

        for (int i = 0; i < layer.Effects.Length; i++)
        {
            var effect = layer.Effects[i];
            int index = i;
            var rowActions = new WrapPanel { Margin = new Thickness(0, 3, 0, 3) };
            var enabled = new CheckBox { Content = EffectName(effect.Kind), IsChecked = effect.Enabled,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 6, 0) };
            enabled.Click += (_, _) => RunLayer("effect.update", effect with { Enabled = enabled.IsChecked == true });
            rowActions.Children.Add(enabled);
            if (effect.Kind != EffectKind.Grayscale)
                rowActions.Children.Add(Button("Edit", () => { if (EffectForm(effect) is { } edited) RunLayer("effect.update", edited); }));
            if (i > 0) rowActions.Children.Add(Button("↑", () => RunLayer("effect.reorder", new EffectOrder(effect.Id, index - 1)), "Move effect up"));
            if (i + 1 < layer.Effects.Length) rowActions.Children.Add(Button("↓", () => RunLayer("effect.reorder", new EffectOrder(effect.Id, index + 1)), "Move effect down"));
            var bake = Button("Bake", async () =>
            {
                if (active is not { } session) return;
                StartWaiting();
                try
                {
                    await session.Engine.ExecuteEffectBakeAsync(effect.Id, layer.Id);
                    if (ReferenceEquals(active, session)) Refresh();
                }
                catch (Exception error) { Guard(() => throw error); }
                finally { StopWaiting(); }
            }, "Bake the first enabled effect into the layer pixels");
            bake.IsEnabled = CommandEngine.CanBakeEffect(layer, effect.Id);
            ToolTipService.SetShowOnDisabled(bake, true);
            rowActions.Children.Add(bake);
            rowActions.Children.Add(Button("🗑", () => RunLayer("effect.remove", effect.Id), "Remove effect"));
            panel.Children.Add(rowActions);
        }
    }

    private void EditTransform()
    {
        if (ActiveLayer() is not { } layer || layer.Kind is LayerKind.Effect or LayerKind.Fill) return;
        if (layer.Layout is not null) { EditLayout(layer); return; }
        if (layer.RotationPivot is not null)
        {
            var local = layer.Transform;
            var fields = Form("Layer Transform", ("Local X (pixels)", local.X.ToString()), ("Local Y (pixels)", local.Y.ToString()),
                ("Scale X", local.ScaleX.ToString()), ("Scale Y", local.ScaleY.ToString()), ("Rotation around saved pivot (degrees)", local.Rotation.ToString()));
            if (fields is not null) Guard(() => Run("layer.transform", local with
            {
                X = Number(fields[0]), Y = Number(fields[1]), ScaleX = Number(fields[2]), ScaleY = Number(fields[3]),
                Rotation = Number(fields[4])
            }, layer.Id));
            return;
        }
        var p = layer.Placement;
        var placement = new Projective(p.ScaleX, 0, p.X, 0, p.ScaleY, p.Y);
        var matrix = layer.Transform.NativeMatrix().Then(placement)
            .Then(layer.Transform.Warp ?? Projective.Identity);
        double w = Math.Abs(matrix.I) > .000001 ? matrix.I : 1;
        double x = matrix.C / w, y = matrix.F / w;
        double a = matrix.A / w, b = matrix.B / w, d = matrix.D / w, e = matrix.E / w;
        double g = matrix.G / w, h = matrix.H / w;
        double sx = Math.Sqrt(a * a + d * d);
        if (sx < .000001) { Say("The layer transform is too small to edit numerically."); return; }
        double angle = Math.Atan2(d, a), cos = Math.Cos(angle), sin = Math.Sin(angle);
        double sy = -sin * b + cos * e, skew = cos * b + sin * e;
        var values = Form("Layer Transform", ("X (pixels)", x.ToString()), ("Y (pixels)", y.ToString()),
            ("Scale X", sx.ToString()), ("Scale Y", sy.ToString()), ("Rotation (degrees)", (angle * 180 / Math.PI).ToString()),
            ("Shear", skew.ToString()), ("Perspective X", g.ToString()), ("Perspective Y", h.ToString()));
        if (values is null) return;
        Guard(() =>
        {
            double radians = Number(values[4]) * Math.PI / 180;
            double c = Math.Cos(radians), s = Math.Sin(radians);
            double scaleX = Number(values[2]), scaleY = Number(values[3]), shear = Number(values[5]);
            var updated = new Projective(c * scaleX, c * shear - s * scaleY, Number(values[0]),
                s * scaleX, s * shear + c * scaleY, Number(values[1]), Number(values[6]), Number(values[7]), matrix.I / w);
            var warp = placement.Inverse().Then(updated);
            Run("layer.transform", new Chop.Core.Transform(Warp: warp), layer.Id);
        });
    }

    private Window EditorOwner => Window.GetWindow(canvas) ?? this;

    private void EditText()
    {
        if (ActiveLayer() is { Kind: LayerKind.Text } layer) EditText(layer);
    }

    private void EditText(Layer layer) => BeginTextEdit(null, layer);

    private void EditTextAt(Document doc, PointD point)
    {
        Layer? Hit(IEnumerable<Layer> layers)
        {
            foreach (var layer in layers.Reverse())
            {
                if (!layer.Visible || layer.Opacity == 0) continue;
                if (layer.Kind == LayerKind.Group && Hit(layer.Children) is { } child) return child;
                if (renderer.HitsText(doc, layer, point)) return layer;
            }
            return null;
        }

        if (Hit(doc.Layers) is { } text)
        {
            if (active?.ActiveId != text.Id) SelectLayer(text.Id);
            EditText(text);
        }
        else if (doc.Selection is { } bounds && doc.Selected((int)Math.Floor(point.X), (int)Math.Floor(point.Y)))
        {
            Guard(() =>
            {
                if (doc.SelectionMask is null) { CreateBoundedText(bounds); return; }
                var regions = SelectionContours.Trace(doc);
                if (regions.Length == 1)
                {
                    var shape = regions[0].Select(contour => contour.Nodes.Select(node =>
                        new PointD(node.Point.X - bounds.X, node.Point.Y - bounds.Y)).ToArray()).ToArray();
                    CreateBoundedText(bounds, shape);
                }
                else Say("Text wrapping requires a single connected selection.");
            });
        }
        else CreateLayer(LayerKind.Text, new PointD(Math.Floor(point.X), Math.Floor(point.Y)));
    }

    private void CreateBoundedText(Area area, PointD[][]? shape = null)
    {
        var typography = RichText.FromPlain("", textDefaults) with { Width = area.Width, Height = area.Height, Shape = shape };
        Guard(() =>
        {
            RichText.Check(typography);
            CreateLayer(LayerKind.Text, new PointD(area.X, area.Y), typography: typography);
        });
    }

    private void EditShape()
    {
        if (ActiveLayer() is not { } layer) return;
        if (layer.IsLayoutObject) { EditLayout(layer); return; }
        var fields = new List<(string, string)> { ("Width", layer.Width.ToString()), ("Height", layer.Height.ToString()), ("Fill #AARRGGBB", layer.Color) };
        if (layer.Kind == LayerKind.Rectangle) fields.Add(("Corner radius (px)", layer.CornerRadius.ToString()));
        var v = Form("Edit shape", fields.ToArray());
        if (v is not null) Guard(() => RunLayer("layer.shape", new ShapeArgs(Int(v[0]), Int(v[1]), v[2], v.Length > 3 ? double.Parse(v[3]) : null)));
    }

    private async void AddEffect(EffectKind kind, bool rasterAdjustment = false, bool destructiveAdjustment = false)
    {
        if (ActiveLayer() is null) return;
        var effect = new Effect(Format.Id(), kind,
            A: kind switch { EffectKind.GaussianBlur => 2, EffectKind.MotionBlur => 12, EffectKind.BitCrush => 8,
                EffectKind.Noise => .2, EffectKind.Sharpen => 1,
                EffectKind.Burn or EffectKind.Dodge => .35, EffectKind.Opacity => 1, EffectKind.Stroke => 2, EffectKind.DropShadow or EffectKind.InnerShadow or EffectKind.BevelEmboss => 135, _ => 0 },
            B: kind == EffectKind.Sharpen ? 1 : kind == EffectKind.Extrude ? 16 : kind == EffectKind.BevelEmboss ? 30 : kind is EffectKind.DropShadow or EffectKind.InnerShadow ? 5 : 0, Spatial: kind == EffectKind.Transform ? new() : null,
            Ink: kind is EffectKind.Stroke or EffectKind.PathFill or EffectKind.ColorOverlay or EffectKind.Extrude ? foreground : "#FF000000", Size: kind is EffectKind.DropShadow or EffectKind.InnerShadow or EffectKind.BevelEmboss or EffectKind.Glow ? 4 : 0,
            Opacity: kind == EffectKind.DropShadow ? .7 : 1);
        if (Chop.Core.Effect.UsesLight(kind))
            effect = effect with { UseGlobalLight = true, A = Chop.Core.Effect.LightAngle(kind, active?.Engine.Current?.GlobalLightAngle ?? 225) };
        if (kind == EffectKind.Glow) effect = effect with { Ink = "#FFFFFFFF", Mode = Blend.Screen };
        if (kind == EffectKind.BevelEmboss) effect = effect with { Alignment = StrokeAlignment.Inside, Lighting = new(HighlightMode: Blend.Screen, ShadowMode: Blend.Multiply) };
        bool mask = (rasterAdjustment || destructiveAdjustment) && ActiveRasterMask() is not null;
        var session = active;
        var target = ActiveLayer();
        var snapshot = session?.Engine.Current;
        if (EffectForm(effect, mask, destructiveAdjustment) is not { } configured || session is null || target is null) return;
        if (!destructiveAdjustment) { RunLayer(mask ? "mask.filter" : "effect.add", configured); return; }
        if (!ReferenceEquals(active, session) || !ReferenceEquals(session.Engine.Current, snapshot)) return;
        StartWaiting();
        try
        {
            if (!ReferenceEquals(timelinePlaying, session)) SnapTimelineToKey();
            if (interactiveTransform is not null) CancelTransform();
            await session.Engine.ExecuteAdjustmentAsync(configured, target.Id, mask);
            if (ReferenceEquals(active, session)) Refresh();
        }
        catch (Exception error) { Guard(() => throw error); }
        finally { StopWaiting(); }
    }

    private Effect? EffectForm(Effect effect, bool mask = false, bool destructive = false)
    {
        effect = effect.NormalizeNoise();
        if (effect.Kind == EffectKind.Replicator) return EditReplicator(effect);
        if (effect.Kind == EffectKind.Noise) return EditNoiseEffect(effect, mask);
        if (effect.Kind == EffectKind.Grayscale) return effect;
        if (effect.Kind is EffectKind.Glow or EffectKind.InnerShadow or EffectKind.BevelEmboss or
            EffectKind.GradientOverlay or EffectKind.PatternOverlay) return EditAdvancedStyle(effect);
        if (effect.Kind == EffectKind.PathFill)
            return ColorPickerDialog.Show(effectDialog ?? EditorOwner, "Path Fill Color", effect.Ink) is { } color
                ? effect with { Ink = color } : null;
        if (effect.Kind is EffectKind.Stroke or EffectKind.DropShadow or EffectKind.ColorOverlay or EffectKind.Extrude) return EditStyleEffect(effect);
        if (effect.Kind == EffectKind.Transform)
        {
            var t = effect.Spatial!;
            var input = Form("Effect transform", ("X", t.X.ToString()), ("Y", t.Y.ToString()),
                ("Scale X", t.ScaleX.ToString()), ("Scale Y", t.ScaleY.ToString()), ("Rotation", t.Rotation.ToString()));
            Effect? spatial = null;
            if (input is not null) Guard(() => spatial = effect with { Spatial = new(Number(input[0]), Number(input[1]),
                Number(input[2]), Number(input[3]), Number(input[4])) });
            return spatial;
        }
        if (effect.Kind == EffectKind.BlendMode)
        {
            var dialog = new Window { Owner = effectDialog ?? EditorOwner, Title = "Effect Blend Mode", Width = 280,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize };
            var panel = new StackPanel { Margin = new Thickness(12) };
            var modes = new ComboBox { ItemsSource = Enum.GetValues<Blend>(), SelectedItem = effect.Mode, Margin = new Thickness(2) };
            panel.Children.Add(modes);
            var apply = Button("Apply", () => dialog.DialogResult = true);
            apply.IsDefault = true;
            panel.Children.Add(apply);
            panel.Children.Add(new Button { Content = "Cancel", IsCancel = true });
            dialog.Content = panel;
            return dialog.ShowDialog() == true && modes.SelectedItem is Blend blend ? effect with { Mode = blend } : null;
        }

        (string Label, string Initial)[] fields = effect.Kind switch
        {
            EffectKind.BrightnessContrast => [("Brightness (-1 to 1)", effect.A.ToString()), ("Contrast (-1 to 1)", effect.B.ToString())],
            EffectKind.HueSaturation => [("Hue (-180° to 180°)", effect.A.ToString()), ("Saturation adjustment (-1 to 1)", effect.B.ToString())],
            EffectKind.Sharpen => [("Amount", effect.A.ToString()), ("Radius (px)", effect.B.ToString())],
            EffectKind.BitCrush => [("Pixel size", effect.A.ToString())],
            EffectKind.Burn or EffectKind.Dodge => [("Strength (0 to 1)", effect.A.ToString())],
            EffectKind.Opacity => [("Opacity multiplier (0 to 1)", effect.A.ToString())],
            EffectKind.MotionBlur => [("Distance (px)", effect.A.ToString()), ("Angle (degrees)", effect.B.ToString())],
            _ => [("Blur sigma (0–100 px)", effect.A.ToString())]
        };
        (double Min, double Max)[] ranges = effect.Kind switch
        {
            EffectKind.BrightnessContrast => [(-1, 1), (-1, 1)],
            EffectKind.HueSaturation => [(-180, 180), (-1, 1)],
            EffectKind.BitCrush => [(1, 512)],
            EffectKind.Sharpen => [(0, 5), (.1, 20)],
            EffectKind.Opacity or EffectKind.Burn or EffectKind.Dodge => [(0, 1)],
            EffectKind.MotionBlur => [(0, 200), (-180, 180)],
            _ => [(0, 100)]
        };
        var documentEngine = active?.Engine;
        var target = ActiveLayer();
        var source = documentEngine?.Current;
        int previewVersion = 0;
        bool previewBusy = false;
        string[]? queuedPreview = null;
        async void Live(string[]? values)
        {
            int version = ++previewVersion;
            if (values is null)
            {
                queuedPreview = null;
                preview = null;
                UpdateCanvas();
                return;
            }
            if (documentEngine is null || target is null || source is null ||
                !values.All(value => double.TryParse(value, out double number) && double.IsFinite(number))) return;
            if (previewBusy) { queuedPreview = values; return; }
            previewBusy = true;
            try
            {
                var edited = effect with { A = Number(values[0]), B = values.Length == 2 ? Number(values[1]) : 0 };
                bool exists = target.Effects.Any(item => item.Id == effect.Id);
                string action = mask ? "mask.filter" : destructive ? "layer.filter" : exists ? "effect.update" : "effect.add";
                var command = Command.Of(action, edited, target.Id);
                var result = destructive || mask
                    ? await Task.Run(() => documentEngine.Preview(source, command))
                    : documentEngine.Preview(source, command);
                if (version != previewVersion || !ReferenceEquals(active?.Engine, documentEngine) ||
                    !ReferenceEquals(documentEngine.Current, source)) return;
                preview = result;
                UpdateCanvas();
            }
            catch (Exception error) when (error is InvalidDataException or FormatException or OverflowException) { }
            finally
            {
                previewBusy = false;
                if (queuedPreview is { } next)
                {
                    queuedPreview = null;
                    Live(next);
                }
            }
        }
        var v = BuildForm(EffectName(effect.Kind), fields, ranges, Live, effect.Kind == EffectKind.HueSaturation ? 0 : null);
        previewVersion++;
        queuedPreview = null;
        if (v is not null) preview = null;
        Effect? result = null;
        if (v is not null) Guard(() => result = effect with { A = Number(v[0]), B = v.Length == 2 ? Number(v[1]) : 0 });
        return result;
    }

    private static string EffectName(EffectKind kind) => CommandEngine.EffectLabel(kind);

    private void RefreshLog()
    {
        commandLog.ItemsSource = active is { } session
            ? DisplayLog(session).Skip(session.LogStart).Select(entry => new LogRow(entry)).ToArray() : null;
        var recording = ((WrapPanel)logPanel.Children[0]).Children.OfType<CheckBox>().Single();
        recording.IsEnabled = active is not null;
        recording.IsChecked = active?.Recording == true;
    }

    private void ExportLog(bool selection, bool clipboard, bool includeOutputs = false)
    {
        if (active is null) return;
        var entries = selection ? commandLog.SelectedItems.OfType<LogRow>().Select(row => row.Entry) : active.Log;
        var commands = Scripts.FromRecording(entries, includeOutputs);
        if (commands.Count == 0) { Say("There are no editing commands to copy or export."); return; }
        Guard(() =>
        {
            if (clipboard) Clipboard.SetText(JsonSerializer.Serialize(commands, Format.Json));
            else
            {
                var picker = new SaveFileDialog { Filter = "JSON script (*.json)|*.json", DefaultExt = ".json", AddExtension = true };
                if (picker.ShowDialog(this) != true) return;
                using var file = File.Create(picker.FileName);
                JsonSerializer.Serialize(file, commands, Format.Json);
            }
        });
    }
}
