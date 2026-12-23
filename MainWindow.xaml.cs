using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AvalonDock.Layout;
using AvalonDock.Layout.Serialization;
using Chop.Core;
using Chop.Rendering;
using Microsoft.Win32;

namespace PhotoChop;

public partial class MainWindow : Window
{
    private void LoadWindowIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "PhotoChop.ico");
        try
        {
            using var file = File.OpenRead(path);
            Icon = BitmapFrame.Create(file, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            SourceInitialized += (_, _) => TaskbarIcon.Apply(this, path);
            Closing += (_, args) => { if (!args.Cancel) TaskbarIcon.Clear(this); };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load the window icon: {error.Message}");
        }
    }

    private sealed record ViewportPatch(Area Area, byte[] Bgra);
    private sealed record ViewportRender(Pixels? Pixels, System.Windows.Media.Imaging.BitmapSource? Bitmap, string? Backend,
        WindowsGpuPresentation.Frame? Shared = null, System.Windows.Media.Imaging.BitmapSource? Thumbnail = null, ViewportPatch? Patch = null);

    private sealed class Session(CommandEngine engine)
    {
        public DocumentViewport Viewport { get; } = new();
        public EditorCanvas View => Viewport.Canvas;
        public LayoutDocument? Tab { get; set; }
        public string? InitialTitle { get; set; }
        public string? MaskOnly { get; set; }
        public string? VectorMaskTarget { get; set; }
        public bool VectorMaskOnly { get; set; }
        public string? ChannelView { get; set; }
        public CommandEngine Engine { get; } = engine;
        public List<LogEntry> Log { get; } = [];
        public int LogStart { get; set; }
        public bool Recording { get; set; } = true;
        public bool HistoryEdited { get; set; }
        public double? HistoryScrollOffset { get; set; }
        public string? ActiveId { get; set; }
        public Document? TimelineTween { get; set; }
        public int TimelineDisplayFrame { get; set; }
        public (string LayerId, bool Mask, PointD End)? LastPaintStroke { get; set; }
        public HashSet<string> Collapsed { get; } = [];
        public string? MaskTarget { get; set; }
        public double Zoom { get; set; } = 1;
        public Point Offset { get; set; }
        public Pixels? Composite { get; set; }
        public string? RenderBackend { get; set; }
        public bool CpuPreview { get; set; }
        public FloatingGesture? FloatingGesture { get; set; }
        public WindowsGpuCompositor.DocumentResources GpuResources { get; } = new();
        public System.Windows.Media.Imaging.BitmapSource? Frame { get; set; }
        public Document? Rendered { get; set; }
        public Document? RenderedVisual { get; set; }
        public SharedViewportImage? SharedViewport { get; set; }
        public bool SharedViewportUnavailable { get; set; }
        public Document? SharedFrameDocument { get; set; }
        public System.Windows.Media.Imaging.BitmapSource? NavigationThumbnail { get; set; }

        public void ReleaseSharedViewport()
        {
            View.SharedFrame = null;
            SharedFrameDocument = null;
            SharedViewport?.Dispose();
            SharedViewport = null;
            NavigationThumbnail = null;
        }
        public bool NeedsFit { get; set; } = true;
        public bool KeepPaintFrame { get; set; }
        public bool KeepMoveFrame { get; set; }
        public bool KeepTextFrame { get; set; }
        public System.Windows.Media.Imaging.BitmapSource? CommittedTonalFrame { get; set; }
        public Document? TonalDocument { get; set; }
        public string Title => (Engine.Path is { } path ? Path.GetFileName(path) : InitialTitle ?? "Untitled") + (Engine.Dirty ? " *" : "");
    }

    private sealed class Preferences
    {
        public bool StarterLayers { get; set; } = true;
        public bool StarterWhiteFill { get; set; }
        public string StarterFillColor { get; set; } = "#FFFFFFFF";
        public WindowPosition? WindowPosition { get; set; }
        public int Width { get; set; } = 1920;
        public int Height { get; set; } = 1080;
        public List<string> Recent { get; set; } = [];
        public string ArtworkForeground { get; set; } = "#FF50A7FF";
        public string ArtworkBackground { get; set; } = "#FFFFFFFF";
        public string MaskForeground { get; set; } = "#FF000000";
        public string MaskBackground { get; set; } = "#FFFFFFFF";
        public bool CenterHorizontal { get; set; }
        public bool CenterVertical { get; set; }
        public double UiScale { get; set; } = 1;
        public bool ExperimentalGpu { get; set; } = true;
        public int GpuTextureCacheMiB { get; set; }
        public int GpuResourceCacheMiB { get; set; }
        public EffectKind[] CpuOnlyGpuEffects { get; set; } = [];
        public bool CpuOnlyOuterGlow { get; set; }
        public GpuApproximateEffect[] ApproximateGpuEffects { get; set; } = Enum.GetValues<GpuApproximateEffect>();
        public bool ShowPixelGrid { get; set; } = true;
        public double FillSamplingDiameter { get; set; } = 48;
        public int CursorSize { get; set; } = 32;
        public int CheckerSize { get; set; } = 8;
        public bool ShowRulers { get; set; } = true;
        public bool ShowGuides { get; set; } = true;
        public string GuideColor { get; set; } = "#FF48CDE9";
        public RulerUnit RulerUnit { get; set; }
        public int ToolCatalogVersion { get; set; }
        public string[]? ToolOrder { get; set; }
        public string[]? Tools { get; set; }
    }

    private readonly SkiaRenderer renderer = new();
    private WindowsGpuCompositor? gpu;
    private readonly List<Session> sessions = [];
    private readonly EditorCanvas emptyCanvas = new();
    private EditorCanvas canvas => active?.View ?? emptyCanvas;
    private LayoutDocumentPane? documentPane;
    private readonly StackPanel toolColors = new() { Margin = new Thickness(6) };
    private readonly StackPanel toolStack = new();
    private const string PalettePane = "Color Palette";
    private static IEnumerable<string> ToolDockTitles => new[] { "Tools", PalettePane };
    private readonly DockPanel layersPanel = new();
    private readonly ListBox layers = new() { SelectionMode = System.Windows.Controls.SelectionMode.Extended, AllowDrop = true };
    private readonly ListBox history = new();
    private readonly StackPanel properties = new() { Margin = new Thickness(4, 2, 4, 3) };
    private readonly DockPanel logPanel = new();
    private readonly ListBox commandLog = new() { SelectionMode = System.Windows.Controls.SelectionMode.Extended };
    private readonly Dictionary<string, FrameworkElement> panelContent = [];
    private readonly string settingsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CHOP");
    private readonly Preferences preferences;
    private LayoutDocument? workspace;
    private MenuItem? recentMenu;
    private bool syncing;
    private bool rendering;
    private int renderVersion;
    private Session? active;
    private string tool = "Move";
    private bool UsesMaskPalette => tool == "Masker" || active?.MaskTarget is { } id && ActiveLayer()?.Id == id;
    private string foreground
    {
        get => UsesMaskPalette ? preferences.MaskForeground : preferences.ArtworkForeground;
        set { if (UsesMaskPalette) preferences.MaskForeground = value; else preferences.ArtworkForeground = value; }
    }
    private string background
    {
        get => UsesMaskPalette ? preferences.MaskBackground : preferences.ArtworkBackground;
        set { if (UsesMaskPalette) preferences.MaskBackground = value; else preferences.ArtworkBackground = value; }
    }
    private double brushSize = 24, hardness = .8, brushOpacity = 1;
    private enum ShapeToolKind { Rectangle, RoundedRectangle, Ellipse, Line, Triangle, Polygon }
    private ShapeToolKind shapeKind;
    private double shapeCornerRadius = 12;
    private int polygonSides = 5;
    private Point? lastCursor;
    private static readonly string[] ToolNames = ["Selection", "Lasso", "Magic Wand", "Pen", "Path Select", "Text", "Shape", "Eyedropper", "Transform", "Rotate", "Scale", "Masker", "Move", "Brush", "Eraser", "Burn", "Dodge", "Bucket", "Chop"];

    public MainWindow()
    {
        InitializeComponent();
        LoadWindowIcon();
        HookFileDrops(this);
        PreviewKeyDown += (_, _) => RefreshMarqueeCursor();
        PreviewKeyUp += (_, _) => RefreshMarqueeCursor();
        System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage += TextEditorKeyMessage;
        Closed += (_, _) => System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage -= TextEditorKeyMessage;
        InputManager.Current.PreProcessInput += WorkspaceShortcuts;
        Closed += (_, _) => InputManager.Current.PreProcessInput -= WorkspaceShortcuts;
        Closed += (_, _) => { timelineClock.Stop(); StopTimelineAudio(); };
        Dock.Theme = new AvalonDock.Themes.Vs2013DarkTheme();
        Dock.AllowMixedOrientation = true;
        Dock.LayoutFloatingWindowControlCreated += (_, e) =>
        {
            if (e.LayoutFloatingWindowControl is AvalonDock.Controls.LayoutDocumentFloatingWindowControl host)
            {
                host.AllowMinimize = true;
                host.ResizeMode = ResizeMode.CanResize;
            }
        };
        preferences = LoadPreferences();
        ToolCursors.Size = preferences.CursorSize;
        Closed += (_, _) =>
        {
            foreach (var session in sessions) session.ReleaseSharedViewport();
            gpu?.Dispose();
        };
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Loaded += (_, _) => WindowPlacement.EnsureVisible(this);
        if (WindowPlacement.TryConstrain(preferences.WindowPosition, out var placement))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            SourceInitialized += (_, _) => WindowPlacement.Restore(this, placement);
        }
        if (preferences is { ToolCatalogVersion: < 4, Tools: { } configured })
        {
            var added = preferences.ToolCatalogVersion switch
            {
                0 => new[] { "Masker", "Bucket", "Lasso", "Magic Wand", "Pen", "Path Select" },
                1 => new[] { "Magic Wand", "Pen", "Path Select" },
                2 => new[] { "Pen", "Path Select" },
                _ => Array.Empty<string>()
            };
            preferences.Tools = configured.Concat(added).Concat(new[] { "Burn", "Dodge" }).Distinct().ToArray();
        }
        if (preferences is { ToolCatalogVersion: < 5, Tools: { } oldTools })
        {
            preferences.Tools = oldTools.Concat(["Rotate", "Scale"]).Distinct().ToArray();
            if (preferences.ToolOrder is { } order)
            {
                var tools = order.ToList();
                int index = tools.IndexOf("Transform");
                tools.InsertRange(index < 0 ? tools.Count : index + 1, ["Rotate", "Scale"]);
                preferences.ToolOrder = tools.Distinct().ToArray();
            }
        }
        preferences.ToolCatalogVersion = 5;
        BuildMenus();
        BuildPanels();
        ApplyControlScale();
        ResetLayout();
        Dock.ActiveContentChanged += (_, _) =>
        {
            if (sessions.FirstOrDefault(session => ReferenceEquals(Dock.ActiveContent, session.Viewport)) is { } session)
                Activate(session);
            if (ReferenceEquals(Dock.ActiveContent, history)) RestoreHistoryScroll();
            if (active?.Engine.Current is { } document) RefreshLighting(document);
        };
        SetTool("Move");
        Refresh();
    }

    private Preferences LoadPreferences()
    {
        try
        {
            return JsonSerializer.Deserialize<Preferences>(File.ReadAllText(Path.Combine(settingsFolder, "settings.json")), Format.Json) ?? new();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(settingsFolder, "layout-v4.xml");
        if (!File.Exists(path)) path = Path.Combine(settingsFolder, "layout-v3.xml");
        if (!File.Exists(path)) return;
        try
        {
            var serializer = new XmlLayoutSerializer(Dock);
            bool toolsRestored = false;
            serializer.LayoutSerializationCallback += (_, args) =>
            {
                if (args.Model.ContentId == TimelinePaneName) { args.Cancel = true; return; }
                if (args.Model.ContentId == "Tools" || args.Model.ContentId == "More Tools" ||
                    ToolSections.Any(section => section.Title == args.Model.ContentId))
                {
                    if (toolsRestored) { args.Cancel = true; return; }
                    toolsRestored = true;
                    args.Model.ContentId = "Tools";
                    args.Model.Title = "Tools";
                }
                args.Content = args.Model.ContentId == "workspace" ? emptyCanvas
                    : panelContent.GetValueOrDefault(args.Model.ContentId ?? "");
                args.Cancel = args.Content is null;
            };
            serializer.Deserialize(path);
            workspace = Dock.Layout.Descendents().OfType<LayoutDocument>().FirstOrDefault(item => item.ContentId == "workspace");
            documentPane = workspace?.Parent as LayoutDocumentPane ?? Dock.Layout.Descendents().OfType<LayoutDocumentPane>().FirstOrDefault();
            if (documentPane is null) ResetLayout();
            else
            {
                var existing = Dock.Layout.Descendents().OfType<LayoutAnchorable>().Select(panel => panel.ContentId).ToHashSet();
                var missing = ToolDockTitles.Where(title => !existing.Contains(title)).ToArray();
                if (missing.Length > 0)
                {
                    var newPanes = CreateToolDocks(missing);
                    var pantry = Dock.Layout.Descendents().OfType<LayoutAnchorable>()
                        .FirstOrDefault(panel => panel.ContentId == "Tools")?.FindParent<LayoutAnchorablePaneGroup>();
                    if (pantry is null) Dock.Layout.RootPanel.Children.Insert(0, newPanes);
                    else foreach (var pane in newPanes.Children.ToArray())
                    {
                        newPanes.Children.Remove(pane);
                        pantry.Children.Add(pane);
                    }
                }
            }
            if (!Dock.Layout.Descendents().OfType<LayoutAnchorable>().Any(panel => panel.ContentId == "Info") &&
                Dock.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(panel => panel.ContentId == "Navigation")?.Parent is LayoutAnchorablePane navigationPane)
                navigationPane.Children.Add(NewPanel("Info"));
            if (!Dock.Layout.Descendents().OfType<LayoutAnchorable>().Any(panel => panel.ContentId == LightingPaneName) &&
                Dock.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(panel => panel.ContentId == "Navigation")?.Parent is LayoutAnchorablePane lightPane)
                lightPane.Children.Add(NewPanel(LightingPaneName));
            if (Dock.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(panel => panel.ContentId == "Tools")?.FindParent<LayoutAnchorablePaneGroup>() is { } toolbox)
            {
                toolbox.DockMinWidth = 54;
                if (toolbox.DockWidth.IsAbsolute && toolbox.DockWidth.Value > 86) toolbox.DockWidth = new GridLength(86);
            }
            if (!Dock.Layout.Descendents().OfType<LayoutAnchorable>().Any(panel => panel.ContentId == "Channels") &&
                Dock.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(panel => panel.ContentId == "Layers")?.Parent is LayoutAnchorablePane rightPane)
                rightPane.Children.Insert(rightPane.Children.IndexOf(rightPane.Children.First(panel => panel.ContentId == "Layers")) + 1, NewPanel("Channels"));
            if (!Dock.Layout.Descendents().OfType<LayoutAnchorable>().Any(panel => panel.ContentId == AutoMatrixPaneName) &&
                Dock.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(panel => panel.ContentId == "Layers")?.Parent is LayoutAnchorablePane matrixPane)
                matrixPane.Children.Add(NewPanel(AutoMatrixPaneName));
        }
        catch (Exception error) { ResetLayout(); Say($"Workspace reset. {error.Message}"); }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (committingPaintStroke) { e.Cancel = true; return; }
        FinishTextEdit();
        foreach (var item in sessions.ToArray())
        {
            if (CanClose(item)) continue;
            e.Cancel = true;
            return;
        }
        try
        {
            Directory.CreateDirectory(settingsFolder);
            preferences.WindowPosition = WindowPlacement.Capture(this) ?? preferences.WindowPosition;
            SavePreferences();
            new XmlLayoutSerializer(Dock).Serialize(Path.Combine(settingsFolder, "layout-v4.xml"));
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "CHOP settings"); }
    }

    private void SavePreferences()
    {
        Directory.CreateDirectory(settingsFolder);
        var settings = Path.Combine(settingsFolder, "settings.json");
        var temporary = Path.Combine(settingsFolder, $".settings-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(preferences, Format.Json));
            File.Move(temporary, settings, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void ResetLayout()
    {
        if (Dock.Layout is { } old)
            foreach (var content in old.Descendents().OfType<LayoutContent>().ToArray()) content.Content = null;
        workspace = new LayoutDocument { Title = "Documents", ContentId = "workspace", Content = emptyCanvas, CanClose = false, CanFloat = false };
        var center = new LayoutDocumentPane();
        documentPane = center;
        if (sessions.Count == 0) center.Children.Add(workspace);
        foreach (var session in sessions)
        {
            session.Tab!.Parent?.RemoveChild(session.Tab);
            session.Tab.Content = session.Viewport;
            center.Children.Add(session.Tab);
        }
        var right = new LayoutAnchorablePane { DockHeight = new GridLength(3, GridUnitType.Star) };
        foreach (string title in new[] { "Layers", "Channels", "History", "Command Log", AutoMatrixPaneName }) right.Children.Add(NewPanel(title));
        var upper = new LayoutAnchorablePane { DockHeight = new GridLength(1, GridUnitType.Star) };
        upper.Children.Add(NewPanel("Navigation"));
        upper.Children.Add(NewPanel("Info"));
        upper.Children.Add(NewPanel(LightingPaneName));
        upper.SelectedContentIndex = 0;
        var sidebar = new LayoutAnchorablePaneGroup { Orientation = Orientation.Vertical, DockWidth = new GridLength(400),
            Children = { upper, right } };
        Dock.Layout = new LayoutRoot { RootPanel = new LayoutPanel { Orientation = Orientation.Horizontal, Children = { CreateToolDocks(), center, sidebar } } };
        right.SelectedContentIndex = 0;
        if (active?.Tab is { } selected) selected.IsActive = true;
    }

    private LayoutAnchorablePaneGroup CreateToolDocks(string[]? titles = null)
    {
        var group = new LayoutAnchorablePaneGroup { Orientation = Orientation.Vertical, DockWidth = new GridLength(86), DockMinWidth = 54 };
        foreach (string title in titles ?? ToolDockTitles)
        {
            var pane = new LayoutAnchorablePane();
            pane.Children.Add(NewPanel(title));
            group.Children.Add(pane);
        }
        return group;
    }

    private LayoutAnchorable NewPanel(string title) => new()
    {
        Title = title, ContentId = title, Content = panelContent[title], CanClose = false, CanHide = true
    };

    private void TogglePanel(string title)
    {
        var panel = Dock.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(item => item.ContentId == title);
        if (panel is null)
        {
            panel = NewPanel(title);
            panel.AddToLayout(Dock, AnchorableShowStrategy.Right);
        }
        else if (!panel.IsHidden && panel.IsActive)
        {
            panel.Hide();
            return;
        }
        if (panel.IsHidden) panel.Show();
        panel.IsActive = true;
    }

    private MenuItem? fileMenu;
    private void FileAccessKey(object sender, PreProcessInputEventArgs args)
    {
        if (blockRenderInput || committingPaintStroke || fileMenu is not { } menu || args.StagingItem.Input is not KeyEventArgs e ||
            e.RoutedEvent != Keyboard.PreviewKeyDownEvent || e.IsUp) return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F && Keyboard.Modifiers == ModifierKeys.Alt &&
            (IsActive || Application.Current.Windows.OfType<AvalonDock.Controls.LayoutFloatingWindowControl>().Any(host => host.IsActive)))
        {
            e.Handled = true;
            if (!IsActive) Activate();
            menu.Focus();
            menu.IsSubmenuOpen = true;
            return;
        }

        if (!menu.IsSubmenuOpen || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Alt)) return;
        Action? action = key switch
        {
            Key.A when active is not null => () => Save(active, true),
            Key.N => NewDocument,
            Key.O => OpenDocument,
            Key.S when active is not null => () => Save(active),
            Key.C when active is not null => () => CloseSession(active),
            _ => null
        };
        if (action is null) return;
        e.Handled = true;
        menu.IsSubmenuOpen = false;
        Dispatcher.BeginInvoke(action);
    }

    private void BuildMenus()
    {
        var file = fileMenu = Menu("_File");
        InputManager.Current.PreProcessInput += FileAccessKey;
        Closed += (_, _) => InputManager.Current.PreProcessInput -= FileAccessKey;
        Item(file, "_New…", NewDocument, "Ctrl+N");
        Item(file, "_Open…", OpenDocument, "Ctrl+O");
        recentMenu = new MenuItem { Header = "Recent files" };
        file.Items.Add(recentMenu);
        UpdateRecent();
        var save = Item(file, "_Save", () => { FinishTextEdit(); Save(active); }, "Ctrl+S");
        var saveAs = Item(file, "Save _As…", () => { FinishTextEdit(); Save(active, true); }, "Ctrl+Shift+S");
        var import = new MenuItem { Header = "_Import" };
        file.Items.Add(import);
        Item(import, "Image…", ImportImage);
        Item(import, "Photoshop PSD…", () => ImportPsd(false));
        Item(import, "Photoshop PSD (Flattened)…", () => ImportPsd(true));
        var export = new MenuItem { Header = "_Export" };
        file.Items.Add(export);
        Item(export, "PNG", ExportPng, "Ctrl+Shift+Alt+S").ToolTip = "Also available with Ctrl+Shift+E";
        Item(export, "JPEG", () => ExportImage("JPEG", ".jpg", "*.jpg;*.jpeg", ImageExportFormat.Jpeg));
        Item(export, "WebP", () => ExportImage("WebP", ".webp", "*.webp", ImageExportFormat.WebP));
        Item(export, "GIF…", () => ExportTimelineMedia("GIF", "gif", ImageExportFormat.Gif));
        var animationExport = new MenuItem { Header = "Animation" };
        var videoExport = new MenuItem { Header = "Video" };
        var audioExport = new MenuItem { Header = "Audio" };
        export.Items.Add(animationExport);
        export.Items.Add(videoExport);
        export.Items.Add(audioExport);
        Item(animationExport, "Animated WebP…", () => ExportTimelineMedia("Animated WebP", "webp", ImageExportFormat.AnimatedWebP));
        Item(animationExport, "Animated GIF…", () => ExportTimelineMedia("Animated GIF", "gif", ImageExportFormat.AnimatedGif));
        Item(videoExport, "MP4…", () => ExportTimelineMedia("MP4", "mp4", ImageExportFormat.Mp4));
        Item(videoExport, "WebM…", () => ExportTimelineMedia("WebM", "webm", ImageExportFormat.WebM));
        Item(audioExport, "MP3 Mixdown…", () => ExportTimelineMedia("MP3", "mp3", ImageExportFormat.Mp3));
        Item(audioExport, "WAV Mixdown…", () => ExportTimelineMedia("WAV", "wav", ImageExportFormat.Wave));
        Item(export, "ICO", () => ExportImage("Windows Icon", ".ico", "*.ico", ImageExportFormat.Ico));
        Item(export, "PSD…", ExportPsd);
        Item(export, "SVG", () => ExportImage("SVG", ".svg", "*.svg", ImageExportFormat.Svg));
        var close = Item(file, "_Close document", () => CloseSession(active), "Ctrl+W");
        save.IsEnabled = saveAs.IsEnabled = close.IsEnabled = false;
        file.SubmenuOpened += (_, _) => save.IsEnabled = saveAs.IsEnabled = close.IsEnabled = active?.Engine.Current is not null;

        var edit = Menu("Edit");
        Item(edit, "Document Settings…", EditDocumentSettings);
        Item(edit, "Undo", () => Run("history.undo", 0), "Ctrl+Z");
        Item(edit, "Redo", () => Run("history.redo", 0), "Ctrl+Y");
        Item(edit, "Copy Pixels", CopyPixels, "Ctrl+C");
        Item(edit, "Paste Pixels", () => PastePixels(), "Ctrl+V");
        Item(edit, "Configure tools…", ConfigureTools);
        var transformItem = new MenuItem { Header = "Transform" };
        edit.Items.Add(transformItem);
        Item(transformItem, "Free Transform", () => BeginTransform(SpatialKind.FreeTransform), "Ctrl+T");
        Item(transformItem, "Rotate", () => BeginTransform(SpatialKind.Rotate));
        Item(transformItem, "Skew", () => BeginTransform(SpatialKind.Skew));
        Item(transformItem, "Scale…", ScaleLayer);
        Item(transformItem, "Flip Horizontal", () => RunLayer(ActiveRasterMask() is null ? "layer.flip" : "mask.flip", new FlipArgs(true)));
        Item(transformItem, "Flip Vertical", () => RunLayer(ActiveRasterMask() is null ? "layer.flip" : "mask.flip", new FlipArgs(false)));
        var fill = Item(edit, "Fill…", FillPixels);
        var stroke = Item(edit, "Stroke…", StrokeSelection);
        var contentFill = Item(edit, "Content-Aware Fill…", OpenContentAwareFill);
        var textItem = Item(edit, "Edit text…", EditText);
        var shapeItem = Item(edit, "Edit shape…", EditShape);
        edit.Items.Add(new Separator());
        Item(edit, "Preferences…", EditPreferences);
        edit.SubmenuOpened += (_, _) =>
        {
            var selected = ActiveLayer();
            transformItem.IsEnabled = ActiveRasterMask() is not null || selected is not null && selected.Kind is not (LayerKind.Effect or LayerKind.Fill);
            bool rasterMask = ActiveRasterMask() is not null;
            fill.IsEnabled = selected?.Kind == LayerKind.Raster || rasterMask;
            stroke.IsEnabled = fill.IsEnabled && (!rasterMask || active?.Engine.Current?.Selection is not null);
            contentFill.IsEnabled = selected is not null && active?.Engine.Current?.Selection is not null;
            textItem.IsEnabled = selected?.Kind == LayerKind.Text;
            shapeItem.IsEnabled = selected?.Kind is LayerKind.Rectangle or LayerKind.Ellipse;
        };
        var image = Menu("Image");
        var adjustments = new MenuItem { Header = "Adjustments" };
        image.Items.Add(adjustments);
        var invertPixels = Item(adjustments, "Invert", InvertPixelsOrMask, "Ctrl+I");
        var levelsAdjustment = Item(adjustments, "Levels…", EditLevels, "Ctrl+L");
        var curvesAdjustment = Item(adjustments, "Curves…", EditCurves);
        var imageAdjustments = new List<MenuItem>();
        adjustments.SubmenuOpened += (_, _) =>
        {
            invertPixels.IsEnabled = InvertTarget() is not null;
            levelsAdjustment.IsEnabled = curvesAdjustment.IsEnabled = CanEditLevels();
            foreach (var item in imageAdjustments) item.IsEnabled = CanEditLevels();
        };
        foreach (var kind in new[] { EffectKind.BrightnessContrast, EffectKind.HueSaturation, EffectKind.Opacity, EffectKind.Burn, EffectKind.Dodge })
            imageAdjustments.Add(Item(adjustments, EffectName(kind), () => AddEffect(kind, destructiveAdjustment: true)));

        AddColorModeMenu(image);
        Item(image, "Canvas Size…", () => ResizeDocument(canvasOnly: true));
        Item(image, "Image Size…", () => ResizeDocument(canvasOnly: false));
        var orientation = new MenuItem { Header = "Image Rotation" };
        image.Items.Add(orientation);
        foreach (var (label, action) in new[]
        {
            ("Flip Horizontal", OrientationAction.FlipHorizontal), ("Flip Vertical", OrientationAction.FlipVertical),
            ("90° Clockwise", OrientationAction.Clockwise), ("90° Counterclockwise", OrientationAction.Counterclockwise),
            ("180°", OrientationAction.HalfTurn), ("Reset Rotation", OrientationAction.ResetRotation), ("Reset Flip", OrientationAction.ResetFlip), ("Bake Rotation / Flip…", OrientationAction.Bake)
        })
            Item(orientation, label, () =>
            {
                if (action == OrientationAction.Bake && !Confirm("Bake the image orientation into raster pixels?")) return;
                if (Run("document.orient", action)) Fit();
            });
        var chop = Item(image, "Chop", () =>
        {
            if (active?.Engine.Current?.Selection is { } area && Run("document.chop", area)) Fit();
        });
        image.SubmenuOpened += (_, _) => chop.IsEnabled = active?.Engine.Current?.Selection is not null;
        Item(image, "Flatten image…", Flatten);
        Item(image, "Default document size…", SetDefaults);

        var layer = Menu("Layer");
        var addLayerItem = new MenuItem { Header = "Add" };
        layer.Items.Add(addLayerItem);
        Item(addLayerItem, "Vector Mask", AddVectorMask);
        var newLayer = new MenuItem { Header = "New" };
        layer.Items.Add(newLayer);
        var layoutGroupItem = Item(newLayer, "Layout…", CreateLayoutGroup);
        var layoutObjectItem = Item(newLayer, "Layout Object…", CreateLayoutObject);
        newLayer.SubmenuOpened += (_, _) =>
        {
            layoutGroupItem.IsEnabled = active?.Engine.Current is not null;
            layoutObjectItem.IsEnabled = SelectedLayoutGroup() is { Locked: false };
        };
        Item(newLayer, "Puppet", CreatePuppetGroup);
        Item(newLayer, "Audio…", ImportAudioLayer);
        Item(newLayer, "Video…", ImportVideoLayer);
        Item(newLayer, "Particle Emitter", () => CreateLayer(LayerKind.ParticleEmitter));
        Item(newLayer, "QR Code…", CreateQrLayer);
        Item(newLayer, "Raster Layer", () => CreateLayer(LayerKind.Raster), "Ctrl+Shift+N");
        Item(newLayer, "Fill Layer…", () => CreateLayer(LayerKind.Fill));
        Item(newLayer, "Effect Layer", () => CreateLayer(LayerKind.Effect));
        Item(newLayer, "Text Layer", () =>
        {
            if (active?.Engine.Current is not { } doc) return;
            var point = canvas.FromView(new Point(canvas.ActualWidth / 2, canvas.ActualHeight / 2));
            CreateLayer(LayerKind.Text, new PointD(Math.Clamp(point.X, 0, doc.Width - 1), Math.Clamp(point.Y, 0, doc.Height - 1)));
        });
        Item(newLayer, "Chop Layer…", CreateChopLayer);
        Item(newLayer, "Path", () => CreateNewPath());
        Item(layer, "Duplicate selected layer", Duplicate);
        Item(layer, "Rename selected layer…", () => Rename());
        Item(layer, "Delete selected layer", DeleteLayer);
        Item(layer, "Group selected layers", Group, "Ctrl+G");
        Item(layer, "Ungroup", () => RunLayer("layer.ungroup", 0));
        Item(layer, "Move into group…", MoveToGroup);
        Item(layer, "Merge Down", MergeDown, "Ctrl+E");
        Item(layer, "Merge selected layers…", Merge);
        Item(layer, "Position and Rotation…", EditTransform);
        var select = Menu("Select");
        var selectAll = Item(select, "Select All", SelectAllPixels, "Ctrl+A");
        var invert = Item(select, "Invert Selection", InvertSelection, "Ctrl+Shift+I");
        Item(select, "Rectangular selection", () => SetTool("Selection"), "M");
        Item(select, "Convert Selection to Paths", ConvertSelectionToPaths);
        var modify = new MenuItem { Header = "Modify" };
        select.Items.Add(modify);
        Item(modify, "Expand…", () => ModifySelection(expand: true));
        Item(modify, "Contract…", () => ModifySelection(expand: false));
        Item(modify, "Smooth…", () => FilterSelection(feather: false));
        Item(modify, "Feather…", () => FilterSelection(feather: true));
        select.SubmenuOpened += (_, _) =>
        {
            selectAll.IsEnabled = invert.IsEnabled = active?.Engine.Current is not null;
            modify.IsEnabled = active?.Engine.Current?.Selection is not null;
        };
        Item(select, "Color Range…", SelectColorRange);
        Item(select, "Deselect", () => Run<Area?>("document.selection", null), "Ctrl+D");

        var filter = Menu("Filter");
        Item(filter, "Knead…", OpenKnead);
        var render = new MenuItem { Header = "Render" };
        filter.Items.Add(render);
        var clouds = Item(render, "Clouds…", OpenClouds);
        render.SubmenuOpened += (_, _) => clouds.IsEnabled = active?.Engine.Current is { } doc &&
            ActiveLayer() is { Kind: LayerKind.Raster } raster && ActiveRasterMask() is null && Editable(doc, raster.Id);
        Item(filter, "Noise…", () => AddEffect(EffectKind.Noise, rasterAdjustment: true));
        Item(filter, "Bit Crush…", BitCrush);
        Item(filter, EffectName(EffectKind.Grayscale), () => AddEffect(EffectKind.Grayscale, rasterAdjustment: true));
        var blur = new MenuItem { Header = "Blur" };
        filter.Items.Add(blur);
        foreach (var kind in new[] { EffectKind.GaussianBlur, EffectKind.MotionBlur, EffectKind.Sharpen })
            Item(blur, EffectName(kind), () => AddEffect(kind, rasterAdjustment: true));
        var view = Menu("View");
        UpdateGpuPreference();
        BuildGuideMenus(view);
        var cpuPreview = new MenuItem { Header = "Use CPU preview for this document", IsCheckable = true };
        view.Items.Add(cpuPreview);
        view.SubmenuOpened += (_, _) =>
        {
            cpuPreview.IsEnabled = active is not null && preferences.ExperimentalGpu;
            cpuPreview.IsChecked = active?.CpuPreview == true;
        };
        cpuPreview.Click += (_, _) =>
        {
            if (active is not { } session) return;
            session.CpuPreview = cpuPreview.IsChecked;
            session.Rendered = null;
            UpdateCanvas();
        };
        Item(view, "Zoom in", () => ZoomBy(1.25), "Ctrl++");
        Item(view, "Zoom out", () => ZoomBy(.8), "Ctrl+-");
        Item(view, "Fit canvas", Fit, "Ctrl+0");
        Item(view, "Actual pixels", ActualPixels, "Ctrl+1");
        var window = Menu("Window");
        foreach (string title in new[] { "Tools", PalettePane, "Navigation", "Info", LightingPaneName, "Layers", "Channels", "History", "Command Log", AutoMatrixPaneName })
            Item(window, title, () => TogglePanel(title));
        var timelineItem = new MenuItem { Header = TimelinePaneName, IsCheckable = true };
        timelineItem.Click += (_, _) => ShowTimeline(timelineItem.IsChecked);
        window.Items.Add(timelineItem);
        Item(window, "Split document to the right", SplitDocument);
        Item(window, "Float document", () => FloatDocument(WindowState.Normal));
        Item(window, "Maximize document window", () => FloatDocument(WindowState.Maximized));
        Item(window, "Minimize document window", () => FloatDocument(WindowState.Minimized));
        var openDocuments = new MenuItem { Header = "Open documents" };
        window.Items.Add(openDocuments);
        window.SubmenuOpened += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, window)) return;
            timelineItem.IsChecked = timelineDock?.Root == Dock.Layout && timelineDock.IsVisible;
            openDocuments.Items.Clear();
            openDocuments.IsEnabled = sessions.Count > 0;
            foreach (var session in sessions) Item(openDocuments, session.Title, () => SelectTab(session));
        };
        Item(window, "Reset workspace", ResetLayout);
        var help = Menu("Help");
        Item(help, "Report an issue on GitHub…", () => OpenSupportLink("https://github.com/buddy1616/PhotoChop/issues/new"))
            .ToolTip = "Requires a GitHub account. You can also send feedback by email.";
        Item(help, "Email feedback…", () => OpenSupportLink("mailto:buddy.wagner@hotmail.com?subject=PhotoChop%20feedback"));
        Item(help, "Rendering Diagnostics…", ShowRenderingDiagnostics);
        Item(help, "Run Move Gesture Benchmark…", RunMoveGestureBenchmark);
        var benchmarkMenu = new MenuItem { Header = "Run Rendering Benchmark" };
        help.Items.Add(benchmarkMenu);
        foreach (var profile in Enum.GetValues<RenderBenchmarkProfile>())
            Item(benchmarkMenu, $"{profile}…", () => RunRenderingBenchmark(profile));
        Item(help, "Editing controls", () => MessageBox.Show(this,
            "Use the wheel to zoom. Pan with the middle mouse button or Space + drag.\nDrag layers to reorder. Drop onto the center of a group to move into it.\nDrag inside a selection to move its outline with the Selection tool. Use Ctrl or Shift to select multiple layers or log entries.", "CHOP"));
        help.Items.Add(new Separator());
        Item(help, "About PhotoChop", ShowAboutPhotoChop);
    }

    private void ShowAboutPhotoChop()
    {
        var assembly = typeof(MainWindow).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        string displayVersion = Version.TryParse(version, out var build) && build.Revision == 0
            ? build.ToString(3) : version ?? "Unknown";
        string copyright = assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "";

        var content = new StackPanel { Margin = new Thickness(20) };
        if (Icon is { } icon)
            content.Children.Add(new Image { Source = icon, Width = 48, Height = 48, HorizontalAlignment = HorizontalAlignment.Left });
        content.Children.Add(new TextBlock { Text = "PhotoChop", FontSize = 24, FontWeight = FontWeights.SemiBold });
        content.Children.Add(new TextBlock { Text = $"Version {displayVersion}", Margin = new Thickness(0, 4, 0, 12) });
        content.Children.Add(new TextBlock { Text = copyright, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = "GNU General Public License v3.0" });
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        content.Children.Add(actions);
        var dialog = new Window { Owner = EditorOwner, Icon = Icon, Title = "About PhotoChop",
            Content = content, Width = 360, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        actions.Children.Add(Button("GitHub", () => OpenSupportLink("https://github.com/buddy1616/PhotoChop")));
        var close = Button("Close", dialog.Close);
        close.IsCancel = true;
        close.IsDefault = true;
        actions.Children.Add(close);
        dialog.ShowDialog();
    }

    private void OpenSupportLink(string link) => Guard(() =>
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link) { UseShellExecute = true });
    });

    private MenuItem Menu(string title)
    {
        var item = new MenuItem { Header = title };
        Menus.Items.Add(item);
        return item;
    }

    private static MenuItem Item(ItemsControl menu, string title, Action action, string? shortcut = null)
    {
        var item = new MenuItem { Header = title, InputGestureText = shortcut ?? "" };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    private void NewDocument()
    {
        var (width, height) = ClipboardDimensions() ?? (preferences.Width, preferences.Height);
        var settings = NewDocumentDialog.Show(this, width, height, background, preferences.StarterLayers, preferences.StarterWhiteFill, preferences.StarterFillColor);
        if (settings is null) return;
        Guard(() =>
        {
            var session = NewSession();
            session.Engine.Execute(Command.Of("document.create", settings));
            session.ActiveId = settings.StarterLayers ? settings.Id + "-layer" : session.Engine.Current?.Layers.LastOrDefault()?.Id;
            preferences.StarterLayers = settings.StarterLayers;
            preferences.StarterWhiteFill = settings.StarterFillColor is not null;
            preferences.StarterFillColor = settings.StarterFillColor ?? preferences.StarterFillColor;
            AddSession(session);
            SavePreferences();
        });
    }

    private static (int Width, int Height)? ClipboardDimensions()
    {
        try
        {
            var bitmap = ClipboardBitmap(Clipboard.GetDataObject());
            return bitmap is null ? null : (bitmap.PixelWidth, bitmap.PixelHeight);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or IOException or FormatException or NotSupportedException)
        { return null; }
    }

    private void SetDefaults()
    {
        var values = Form("Default document size", ("Width", preferences.Width.ToString()), ("Height", preferences.Height.ToString()));
        if (values is null) return;
        Guard(() =>
        {
            int width = Int(values[0]), height = Int(values[1]);
            Format.Dimensions(width, height);
            (preferences.Width, preferences.Height) = (width, height);
        });
    }

    private void OpenDocument()
    {
        var picker = new OpenFileDialog { Filter = "Supported files (*.chop;*.psd;*.png;*.jpg;*.jpeg;*.webp;*.ico;*.heic;*.heif;*.avif;*.bmp;*.tif;*.tiff;*.gif)|*.chop;*.psd;*.png;*.jpg;*.jpeg;*.webp;*.ico;*.heic;*.heif;*.avif;*.bmp;*.tif;*.tiff;*.gif|CHOP documents (*.chop)|*.chop|Images|*.png;*.jpg;*.jpeg;*.webp;*.ico;*.heic;*.heif;*.avif;*.bmp;*.tif;*.tiff;*.gif|Photoshop documents (*.psd)|*.psd" };
        if (picker.ShowDialog(this) != true) return;
        if (IsRasterFile(picker.FileName)) _ = ImportImagePath(picker.FileName, null);
        else if (Path.GetExtension(picker.FileName).Equals(".psd", StringComparison.OrdinalIgnoreCase)) _ = ImportPsdPath(picker.FileName);
        else _ = OpenPath(picker.FileName);
    }

    private async Task OpenPath(string path)
    {
        var existing = sessions.FirstOrDefault(item => string.Equals(item.Engine.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) { SelectTab(existing); return; }
        var session = NewSession();
        try
        {
            await WhileLoading(() => session.Engine.Execute(Command.Of("document.open", new OpenArgs(path, File.ReadAllBytes(path)))));
            existing = sessions.FirstOrDefault(item => string.Equals(item.Engine.Path, path, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) { SelectTab(existing); return; }
            Remember(path);
            AddSession(session);
        }
        catch (Exception error)
        {
            MessageBox.Show(EditorOwner, error.Message, "Could not open document", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private int waitingLoads;
    private Cursor? cursorBeforeLoading;

    private void StartWaiting()
    {
        if (waitingLoads++ != 0) return;
        cursorBeforeLoading = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
    }

    private void StopWaiting()
    {
        if (--waitingLoads == 0) Mouse.OverrideCursor = cursorBeforeLoading;
    }

    private async Task WhileLoading(Action load)
    {
        StartWaiting();
        try { await Task.Run(load); }
        finally { StopWaiting(); }
    }

    private Session NewSession()
    {
        var session = new Session(new CommandEngine(renderer));
        session.Engine.Executed += entry => { if (session.Recording) session.Log.Add(entry); };
        return session;
    }

    private void AddSession(Session session)
    {
        if (session.Engine.Current is { } document)
            session.Collapsed.UnionWith(document.AllLayers().Where(layer => layer.Kind == LayerKind.Group && layer.InitiallyCollapsed).Select(layer => layer.Id));
        var pane = active?.Tab?.Parent as LayoutDocumentPane;
        if (pane is null || pane.FindParent<LayoutDocumentFloatingWindow>() is not null)
            pane = Dock.Layout.Descendents().OfType<LayoutDocumentPane>()
                .FirstOrDefault(item => item.FindParent<LayoutDocumentFloatingWindow>() is null) ?? documentPane;
        if (pane is null) throw new InvalidOperationException("No document pane is available.");

        sessions.Add(session);
        session.Tab = new LayoutDocument { Title = session.Title, Content = session.Viewport,
            ContentId = "document-" + Format.Id(), CanClose = true, CanFloat = true };
        session.Tab.Closing += (_, e) => e.Cancel = !CanClose(session);
        session.Tab.Closed += (_, _) => RemoveSession(session);
        session.View.SizeChanged += (_, _) =>
        {
            if (ReferenceEquals(active, session) && session.NeedsFit && canvas.ActualWidth > 0) Fit();
            else UpdateScrollBars(session);
        };
        session.Viewport.Scrolled += offset =>
        {
            Activate(session);
            session.Offset = offset;
            UpdateView();
        };
        session.View.PreviewMouseDown += (_, _) => Activate(session);
        session.View.GotKeyboardFocus += (_, _) => Activate(session);
        session.View.PreviewKeyDown += (_, e) =>
        {
            if (Window.GetWindow(session.View) != this) OnKey(session.View, e);
        };
        HookCanvas(session.View);
        HookFileDrops(session.Viewport);
        session.View.AllowDrop = true;
        session.Viewport.Loaded += (_, _) =>
        {
            if (Window.GetWindow(session.Viewport) is { } host && !ReferenceEquals(host, this)) HookFileDrops(host);
        };
        HookRulers(session);
        session.View.Cursor = ToolCursor(tool);
        pane.Children.Add(session.Tab);
        if (workspace?.Parent is { } parent) parent.RemoveChild(workspace);
        SelectTab(session);
        var animation = session.Engine.Current?.Timeline;
        ShowTimeline(animation?.Settings.KeyFrames > 1 || animation?.Tracks is { Length: > 0 });
    }

    private void SelectTab(Session session)
    {
        if (session.Tab is null) return;
        session.Tab.IsSelected = true;
        session.Tab.IsActive = true;
        if (Window.GetWindow(session.View) is { } host && host != this)
        {
            if (host.WindowState == WindowState.Minimized) host.WindowState = WindowState.Normal;
            host.Activate();
        }
        Activate(session);
    }

    private void Activate(Session? session)
    {
        if (ReferenceEquals(active, session)) return;
        StopTimeline();
        meshEditing = null;
        FinishTextEdit();
        CancelTransform();
        CancelPathEditing();
        CancelGesture();
        active = session;
        lastCursor = null;
        Refresh();
        if (active is { NeedsFit: true } && canvas.ActualWidth > 0) Fit();
    }

    private void SplitDocument()
    {
        if (active?.Tab is not { Parent: LayoutDocumentPane pane } tab ||
            pane.FindParent<LayoutDocumentFloatingWindow>() is not null) return;
        var neighbor = new LayoutDocumentPane();
        if (pane.Parent is LayoutDocumentPaneGroup group && group.Orientation == Orientation.Horizontal)
            group.Children.Insert(group.Children.IndexOf(pane) + 1, neighbor);
        else if (pane.Parent is ILayoutContainer parent)
        {
            var split = new LayoutDocumentPaneGroup { Orientation = Orientation.Horizontal };
            parent.ReplaceChild(pane, split);
            split.Children.Add(pane);
            split.Children.Add(neighbor);
        }
        else return;
        neighbor.Children.Add(tab);
        tab.IsActive = true;
    }

    private void FloatDocument(WindowState state)
    {
        if (active is not { Tab: { } tab } session) return;
        if (!tab.IsFloating) tab.Float();
        if (state != WindowState.Normal)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (Window.GetWindow(session.View) is { } host && host != this) host.WindowState = state;
            }));
    }

    private bool Save(Session? session, bool saveAs = false)
    {
        if (session is null) return false;
        if (ReferenceEquals(session, editingText?.Session)) FinishTextEdit();
        string? path = saveAs ? null : session.Engine.Path;
        if (path is null)
        {
            var picker = new SaveFileDialog { Filter = "CHOP documents (*.chop)|*.chop", DefaultExt = ".chop", AddExtension = true };
            if (picker.ShowDialog(this) != true) return false;
            path = picker.FileName;
        }
        return Guard(() =>
        {
            if (sessions.Any(item => !ReferenceEquals(item, session) &&
                string.Equals(item.Engine.Path, path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("That document is already open in another tab.");
            session.Engine.Execute(Command.Of("document.save", new PathArgs(path)));
            Remember(path);
            Refresh();
        });
    }

    private async void ImportImage()
    {
        var picker = new OpenFileDialog { Filter = "Images (*.png;*.jpg;*.jpeg;*.webp;*.ico;*.heic;*.heif;*.avif;*.bmp;*.tif;*.tiff;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.ico;*.heic;*.heif;*.avif;*.bmp;*.tif;*.tiff;*.gif" };
        if (picker.ShowDialog(EditorOwner) == true) await ImportImagePath(picker.FileName, active);
    }

    private async Task ImportImagePath(string path, Session? destination)
    {
        try
        {
            var input = new ImageImportArgs(Format.Id(), Path.GetFileNameWithoutExtension(path), Path: path);
            if (destination is null)
            {
                var session = NewSession();
                await WhileLoading(() => session.Engine.Execute(Command.Of("document.importImage", input with { DocumentId = Format.Id() })));
                session.ActiveId = input.Id;
                AddSession(session);
            }
            else
            {
                Activate(destination);
                FinishTextEdit();
                string? parent = DestinationGroup();
                StartWaiting();
                try { await destination.Engine.ExecuteImageImportAsync(input with { Parent = parent }); }
                finally { StopWaiting(); }
                if (!sessions.Contains(destination)) return;
                if (parent is not null) destination.Collapsed.Remove(parent);
                destination.ActiveId = input.Id;
                if (ReferenceEquals(active, destination)) Refresh();
                else if (destination.Tab is { } tab) tab.Title = destination.Title;
            }
            Say($"Imported {Path.GetFileName(path)}");
        }
        catch (Exception error)
        {
            MessageBox.Show(EditorOwner, error.Message, "Could not import image", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportPsd()
    {
        if (active is null) return;
        var flatten = new CheckBox { Content = "Flatten Layers", IsChecked = true };
        var separate = new CheckBox { Content = "Keep layers separate", IsChecked = true, Margin = new Thickness(22, 4, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(flatten);
        panel.Children.Add(separate);
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        void DescribeExport()
        {
            separate.IsEnabled = flatten.IsChecked == true;
            note.Text = flatten.IsChecked != true
                ? "Keeps groups, compatible styles, solid fills, basic shapes and masks editable. Other features are baked where possible. Exports 8-bit RGB."
                : separate.IsChecked == true
                    ? "Keeps groups and bakes each layer separately. Group and adjustment effects can look different. Exports 8-bit RGB."
                    : "Exports the visible image as a single merged 8-bit RGB layer.";
        }
        flatten.Checked += (_, _) => { separate.IsChecked = true; DescribeExport(); };
        flatten.Unchecked += (_, _) => { separate.IsChecked = false; DescribeExport(); };
        separate.Checked += (_, _) => DescribeExport();
        separate.Unchecked += (_, _) => DescribeExport();
        DescribeExport();
        panel.Children.Add(note);
        var dialog = new Window { Owner = EditorOwner, Title = "Export PSD", Width = 375, Content = panel,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var actions = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var next = Button("Continue…", () => dialog.DialogResult = true);
        next.IsDefault = true;
        var cancel = Button("Cancel", () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        actions.Children.Add(next);
        actions.Children.Add(cancel);
        panel.Children.Add(actions);
        if (dialog.ShowDialog() != true) return;
        var picker = new SaveFileDialog { Filter = "Photoshop document (*.psd)|*.psd", DefaultExt = ".psd", AddExtension = true };
        if (picker.ShowDialog(EditorOwner) == true)
            Run("document.export", new ExportArgs(picker.FileName, ImageExportFormat.Psd, flatten.IsChecked == true, separate.IsChecked == true));
    }

    private void ExportPng() => ExportImage("PNG", ".png", "*.png", ImageExportFormat.Png);

    private void ExportImage(string label, string extension, string pattern, ImageExportFormat format)
    {
        if (active is null) return;
        var picker = new SaveFileDialog { Filter = $"{label} images ({pattern})|{pattern}", DefaultExt = extension, AddExtension = true };
        if (picker.ShowDialog(EditorOwner) == true) Run("document.export", new ExportArgs(picker.FileName, format));
    }

    private void ImportAudioLayer()
    {
        if (active is null) return;
        var open = new OpenFileDialog { Filter = "Audio (*.mp3;*.wav)|*.mp3;*.wav" };
        if (open.ShowDialog(EditorOwner) != true) return;
        string id = Format.Id();
        Run("layer.importAudio", new AudioImport(id, Path.GetFileNameWithoutExtension(open.FileName), open.FileName, Order: NewLayerPosition()), selectId: id);
    }

    private void ExportVideoWithProgress(Session session, string path, string label, ImageExportFormat format)
    {
        var dialog = new Window { Owner = EditorOwner, Title = $"Exporting {label}", Width = 390,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = System.IO.Path.GetFileName(path), TextWrapping = TextWrapping.Wrap });
        var bar = new ProgressBar { Height = 14, Margin = new Thickness(0, 12, 0, 6), IsIndeterminate = true };
        var status = new TextBlock { Text = "Preparing video…" };
        panel.Children.Add(bar);
        panel.Children.Add(status);
        var backend = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(backend);
        using var cancellation = new CancellationTokenSource();
        var cancel = Button("Cancel Export", () => cancellation.Cancel());
        cancel.HorizontalAlignment = HorizontalAlignment.Right;
        cancel.Margin = new Thickness(0, 12, 0, 0);
        panel.Children.Add(cancel);
        dialog.Content = panel;

        bool running = true;
        Exception? failure = null;
        dialog.Closing += (_, e) => e.Cancel = running;
        cancellation.Token.Register(() =>
        {
            cancel.IsEnabled = false;
            bar.IsIndeterminate = true;
            status.Text = "Canceling export…";
        });
        dialog.Loaded += async (_, _) =>
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var estimate = new ExportTimeEstimate();
            var accelerator = preferences.ExperimentalGpu && !session.CpuPreview
                ? gpu ??= new WindowsGpuCompositor(preferences.GpuTextureCacheMiB, preferences.GpuResourceCacheMiB,
                    new GpuEffectOptions(preferences.CpuOnlyGpuEffects, preferences.CpuOnlyOuterGlow, preferences.ApproximateGpuEffects)) : null;
            var progress = new Progress<ExportFrameProgress>(update =>
            {
                if (!running || cancellation.IsCancellationRequested) return;
                bool finalizing = update.Completed == update.Total;
                bar.Maximum = update.Total;
                bar.Value = update.Completed;
                bar.IsIndeterminate = finalizing;
                var remaining = estimate.Remaining(update, elapsed.Elapsed);
                string time = remaining is { TotalMinutes: >= 1 } duration
                    ? $" · about {Math.Ceiling(duration.TotalMinutes):N0} min remaining"
                    : remaining is { } shortDuration ? $" · about {Math.Ceiling(shortDuration.TotalSeconds):N0} sec remaining" : "";
                status.Text = finalizing ? "Finalizing video…" : $"Frame {update.Completed:N0} of {update.Total:N0}{time}";
                backend.Text = $"{update.Backend ?? "CPU rendering"}\n" +
                    $"Per frame · render {update.RenderMillisecondsPerFrame:N0} ms · send to encoder {update.EncoderMillisecondsPerFrame:N0} ms";
                if (update.ReadbackMillisecondsPerFrame is { } readback)
                    backend.Text += $"\nGPU wait and readback within render · {readback:N0} ms/frame";
            });
            try
            {
                await session.Engine.ExportMediaAsync(path, format, progress, cancellation.Token,
                    accelerator is null ? null : frame => accelerator.TryCompositeVideo(renderer, frame, session.GpuResources));
            }
            catch (Exception error) { failure = error; }
            finally
            {
                running = false;
                dialog.Close();
            }
        };
        dialog.ShowDialog();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private async void ExportTimelineMedia(string label, string extension, ImageExportFormat format)
    {
        if (active is not { } session || session.Engine.Current is null) return;
        var picker = new SaveFileDialog { Filter = $"{label} (*.{extension})|*.{extension}", DefaultExt = $".{extension}", AddExtension = true };
        if (picker.ShowDialog(EditorOwner) != true) return;
        StopTimeline();
        FinishTextEdit();
        StartWaiting();
        try
        {
            Say($"Exporting {label}…");
            if (format is ImageExportFormat.Mp4 or ImageExportFormat.WebM) ExportVideoWithProgress(session, picker.FileName, label, format);
            else await session.Engine.ExportMediaAsync(picker.FileName, format);
            Say($"{label} exported.");
        }
        catch (OperationCanceledException) { Say($"{label} export canceled."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        {
            Guard(() => throw error);
        }
        finally
        {
            StopWaiting();
            RefreshLog();
        }
    }

    private bool CanClose(Session session)
    {
        if (ReferenceEquals(session, editingText?.Session)) FinishTextEdit();
        if (!session.Engine.Dirty) return true;
        var result = MessageBox.Show(this, $"Save changes to {session.Title.TrimEnd(' ', '*')}?", "CHOP",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        return result == MessageBoxResult.No || (result == MessageBoxResult.Yes && Save(session));
    }

    private void CloseSession(Session? session)
    {
        if (ReferenceEquals(session, editingText?.Session)) FinishTextEdit();
        session?.Tab?.Close();
    }

    private void RemoveSession(Session session)
    {
        if (!sessions.Remove(session)) return;
        if (ReferenceEquals(session, timelinePlaying)) StopTimeline();
        session.ReleaseSharedViewport();
        _ = gpu?.ReleaseDocument(session.GpuResources);
        if (sessions.Count == 0)
        {
            gpu?.Dispose();
            gpu = null;
        }
        if (ReferenceEquals(colorRangeSession, session)) colorRangeWindow?.Close();
        if (sessions.Count == 0 && workspace?.Parent is null)
        {
            var pane = Dock.Layout.Descendents().OfType<LayoutDocumentPane>().FirstOrDefault();
            if (pane is not null && workspace is not null) pane.Children.Add(workspace);
        }
        if (ReferenceEquals(active, session))
            Activate(sessions.FirstOrDefault(item => item.Tab?.IsActive == true) ?? sessions.FirstOrDefault());
    }

    private void Remember(string path)
    {
        preferences.Recent.RemoveAll(item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));
        preferences.Recent.Insert(0, path);
        if (preferences.Recent.Count > 10) preferences.Recent.RemoveAt(10);
        UpdateRecent();
    }

    private void UpdateRecent()
    {
        if (recentMenu is null) return;
        recentMenu.Items.Clear();
        recentMenu.IsEnabled = preferences.Recent.Count != 0;
        foreach (var path in preferences.Recent) Item(recentMenu, path, () => _ = OpenPath(path));
    }

    private bool Run<T>(string action, T args, string? target = null, string? selectId = null,
        Action<Session>? beforeRefresh = null, bool updateProperties = true)
    {
        if (active is not { } session) return false;
        bool liveMix = action == "audio.mix";
        var before = session.Engine.Current;
        if (!liveMix)
        {
            if (!ReferenceEquals(timelinePlaying, session)) SnapTimelineToKey();
            if (interactiveTransform is not null) CancelTransform();
        }
        var ok = Guard(() =>
        {
            session.Engine.Execute(Command.Of(action, args, target));
            if (action == "history.change")
            {
                session.HistoryEdited = true;
                session.LogStart = 0;
            }
            if (session.MaskOnly is { } mask && session.Engine.Current?.AllLayers().Any(layer => layer.Id == mask && layer.Mask is not null) != true)
                session.MaskOnly = null;
            if (selectId is not null) session.ActiveId = selectId;
            if (session.VectorMaskTarget != session.ActiveId || session.Engine.Current?.AllLayers()
                .Any(layer => layer.Id == session.VectorMaskTarget && layer.VectorMask is not null) != true)
                session.VectorMaskTarget = null;
        });
        if (ok)
        {
            beforeRefresh?.Invoke(session);
            if (ReferenceEquals(timelinePlaying, session) && session.Engine.Current?.Floating is not null)
            {
                StopTimeline();
                SnapTimelineToKey();
            }
            if (ReferenceEquals(timelinePlaying, session) && session.Engine.Current is { } edited)
            {
                if (!TimelineAudioScheduleMatches(before, edited))
                {
                    _ = StartTimelineAudio(edited);
                    foreach (var player in timelinePlayers) player.Sync(lastAudioPosition, seek: true);
                }
                else if (liveMix || action.StartsWith("history.", StringComparison.Ordinal)) UpdateTimelineMix(edited, lastAudioPosition);

                if (!liveMix)
                {
                    var settings = edited.Timeline?.Settings ?? new();
                    int frame = Math.Clamp((int)(lastAudioPosition * settings.FramesPerSecond), 0,
                        AnimationTimeline.FrameCount(settings) - 1);
                    SetPlaybackFrame(session, edited, frame);
                }
            }
        }
        Refresh(updateCanvas: !liveMix, updateProperties: updateProperties);
        return ok;
    }

    private void RunLayer<T>(string action, T args)
    {
        if (active?.ActiveId is { } id) Run(action, args, id);
    }

    private bool Guard(Action action)
    {
        try { action(); return true; }
        catch (Exception error)
        {
            MessageBox.Show(effectDialog ?? this, error.Message, "CHOP", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void Refresh(bool updateCanvas = true, bool updateProperties = true)
    {
        syncing = true;
        try
        {
            foreach (var item in sessions)
                if (item.Tab is { } tab) tab.Title = item.Title;
            RefreshLayers();
            RefreshChannels();
            var entries = active?.Engine.History.Select(item => item.Name +
                (!item.Enabled ? " (disabled)" : item.Error is { } error ? $" (skipped: {error})" : "")).ToArray() ?? [];
            int cursor = active?.Engine.Cursor ?? -1;
            bool historyChanged = history.ItemsSource is not HistoryRow[] previous || !previous.Select(row => row.Label).SequenceEqual(entries);
            bool cursorChanged = history.SelectedIndex != cursor;
            bool historySessionChanged = !ReferenceEquals(history.Tag, active);
            if (historyChanged) history.ItemsSource = entries.Select(label => new HistoryRow(label)).ToArray();
            history.SelectedIndex = cursor;
            if (historyChanged || cursorChanged || historySessionChanged)
            {
                if (active is { } session && !historySessionChanged)
                    session.HistoryScrollOffset = null;
                history.Tag = active;
                RestoreHistoryScroll();
            }
            if (updateProperties) RefreshProperties();
            RefreshAutoMatrix();
            RefreshLog();
        }
        finally { syncing = false; }
        RefreshTools();
        RefreshPathOverlay();
        RefreshTimeline();
        UpdateGuideMenu();
        if (updateCanvas) UpdateCanvas();
        RefreshNavigation();
        Say();
    }

    private async void UpdateCanvas()
    {
        renderVersion++;
        if (active?.Engine.Current is not { } doc)
        {
            canvas.Frame = null;
            canvas.SharedFrame = null;
            canvas.ImageWidth = canvas.ImageHeight = 0;
            canvas.InvalidateVisual();
            return;
        }
        if (active.TonalDocument is { } toned && !SkiaRenderer.SameComposite(doc, toned))
        {
            active.TonalDocument = null;
            active.CommittedTonalFrame = null;
            if (tonalDrag is null) canvas.TonalFrame = null;
        }
        canvas.ImageWidth = doc.Width;
        canvas.ImageHeight = doc.Height;
        if (timelinePlaying is null && active.TimelineTween is null && preview is null && editingText?.Draft is null && paintGesture is null && !active.KeepPaintFrame && !active.KeepTextFrame &&
            active.MaskOnly is null && !active.VectorMaskOnly && active.ChannelView is null or "composite") canvas.Frame = active.Frame is { } priorFrame &&
            priorFrame.PixelWidth == doc.Width && priorFrame.PixelHeight == doc.Height ? priorFrame : null;
        canvas.Guides = preferences.ShowGuides ? doc.Guides : [];
        RefreshPuppetOverlay(preview ?? active.TimelineTween ?? doc);
        RefreshMeshOverlay(preview ?? active.TimelineTween ?? doc);
        RefreshLighting(preview ?? doc);
        var visibleSelection = interactiveTransform is not null ? preview ?? doc : doc;
        canvas.Selection = visibleSelection.Selection;
        canvas.SelectionMask = visibleSelection.SelectionMask;
        if (doc.Selection is { } selected && selectionDragDelta is { } delta)
            canvas.Selection = selected with { X = selected.X + (int)delta.X, Y = selected.Y + (int)delta.Y };
        canvas.Zoom = active.Zoom;
        canvas.Offset = active.Offset;
        UpdateScrollBars(active);
        if (doc.Floating is not null && active.FloatingGesture is { Failed: false } &&
            PositionFloatingGesture(active, doc, default)) return;
        if (!CanPresentFloatingMove(active) || doc.Floating is null && gesture != "Move selection")
        {
            if (!CanPresentFloatingMove(active) || active.FloatingGesture is not { } retained ||
                ReferenceEquals(retained.Source.Layers, doc.Layers))
                canvas.FloatingMoveImage = null;
            active.FloatingGesture = null;
        }
        canvas.InvalidateVisual();
        if (rendering) return;
        rendering = true;
        bool modalRender = timelinePlaying is null && !seekingTimeline && active.TimelineTween is null &&
            !puppetPropertiesPreviewOpen && !LiveComboNavigation.IsNavigating && active.CommittedTonalFrame is null && canvas.PendingBrush.Count == 0 && canvas.MovingText is null && canvas.FloatingMoveImage is null && !active.KeepTextFrame && !active.KeepMoveFrame && gesture is null && preview is null && editingText is null && paintGesture is null && effectDialog is not { IsVisible: true };
        bool waiting = false;
        try
        {
            while (active is { } session && session.Engine.Current is { } snapshot)
            {
                int version = renderVersion;
                var textEdit = editingText;
                var textDraft = ReferenceEquals(textEdit?.Session, session) && ReferenceEquals(textEdit?.DraftSource, snapshot) &&
                    preview is null ? textEdit?.Draft : null;
                var textCommand = textDraft is null ? null : textEdit?.DraftCommand;
                var target = preview ?? textDraft ?? session.TimelineTween ?? snapshot;
                double keyedTime = KeyPlaybackTime(session, snapshot);
                if (!ReferenceEquals(target, session.TimelineTween))
                    target = AnimationTimeline.WithAudioTime(target, keyedTime);
                if (preview is not null && emitterTestTime is { } testTime)
                    target = target with { TimelineSeconds = testTime, AnimateEmitters = true, EmitterLoopSeconds = null };
                var renderedVisual = session.Rendered is { } saved ? session.RenderedVisual ?? saved : null;
                var move = gesture == "Move" ? moveOriginal : null;
                var shift = selectionDragDelta;
                bool movingMask = gesture == "Move mask";
                string? targetId = moveId;
                var selectedLayer = ActiveLayer();
                var channel = (channelList.SelectedItem as ChannelRow) is { Key: not "composite" } component ? component : null;
                var paintCommand = paintPreview;
                var paintId = paintGesture;
                bool isPreview = preview is not null || textDraft is not null || session.TimelineTween is not null || shift is not null || paintCommand is not null;
                var maskLayer = session.MaskOnly is { } maskId
                    ? target.AllLayers().FirstOrDefault(layer => layer.Id == maskId && layer.Mask is not null) : null;
                var vectorLayer = session.VectorMaskOnly && session.VectorMaskTarget is { } vectorId
                    ? target.AllLayers().FirstOrDefault(layer => layer.Id == vectorId && layer.VectorMask is not null) : null;
                bool cached = !target.AutoMatrixLinks.Any(link => link.Enabled) && !isPreview && maskLayer is null && vectorLayer is null && channel is null && renderedVisual is { } prior &&
                    SkiaRenderer.SameComposite(target, prior) && (session.Frame is not null ||
                        ReferenceEquals(session.SharedFrameDocument, prior) && StrokeTone(tool) == TonalStroke.None);
                if (!cached && modalRender && !waiting)
                {
                    waiting = blockRenderInput = true;
                    StartWaiting();
                    RenderStatus.Visibility = Visibility.Visible;
                }
                var cpuComposite = paintCommand is null && shift is null && channel?.Component is not null &&
                    session.RenderBackend?.StartsWith("CPU", StringComparison.Ordinal) == true &&
                    renderedVisual is { } source && SkiaRenderer.SameComposite(target, source) ? session.Composite : null;
                var diagnostics = renderer.Diagnostics;
                long requestedAt = diagnostics is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
                diagnostics?.Count(cached ? "Document frame cache hit" : "Document frame cache miss");
                bool gpuRequested = preferences.ExperimentalGpu && !session.CpuPreview;
                string? fallback = !gpuRequested ? "GPU disabled" :
                    paintCommand is not null ? "paint preview" :
                    channel is not null ? "channel view" :
                    maskLayer is not null || vectorLayer is not null ? "mask view" :
                    cached ? null : SkiaRenderer.GpuIneligibilityReason(target);
                var accelerator = !cached && fallback is null ? gpu ??= new WindowsGpuCompositor(preferences.GpuTextureCacheMiB, preferences.GpuResourceCacheMiB,
                    new GpuEffectOptions(preferences.CpuOnlyGpuEffects, preferences.CpuOnlyOuterGlow, preferences.ApproximateGpuEffects)) : null;
                bool shareViewport = !session.SharedViewportUnavailable && StrokeTone(tool) == TonalStroke.None &&
                    System.Windows.Media.RenderCapability.Tier > 0;
                var patchDestination = isPreview ? null : session.Frame;
                var frame = cached ? new ViewportRender(session.Composite, session.Frame, session.RenderBackend) : await Task.Run(() =>
                {
                    if (movingMask && shift is { } maskOffset && targetId is not null)
                    {
                        target = session.Engine.Preview(snapshot, Command.Of("mask.move", maskOffset, targetId));
                        if (maskLayer is not null) maskLayer = target.AllLayers().FirstOrDefault(layer => layer.Id == targetId);
                    }
                    else if (shift is { } offset && snapshot.Selection is { } area && targetId is not null &&
                        snapshot.AllLayers().FirstOrDefault(layer => layer.Id == targetId) is { Pixels: not null } layer)
                    {
                        target = session.Engine.Preview(snapshot, Command.Of("layer.moveSelection", offset, targetId));
                    }
                    if (paintCommand is not null)
                    {
                        target = session.Engine.Preview(snapshot, paintCommand);
                        if (session.MaskOnly is { } editMask)
                            maskLayer = target.AllLayers().FirstOrDefault(layer => layer.Id == editMask && layer.Mask is not null);
                    }
                    if (shift is not null || paintCommand is not null)
                        target = AnimationTimeline.WithAudioTime(target, keyedTime);
                    target = renderer.ApplyAutoMatrix(target);
                    var gpuFrame = accelerator?.TryRender(renderer, target, session.GpuResources, shareViewport);
                    if (gpuFrame?.Shared is { } shared)
                    {
                        try
                        {
                            return new ViewportRender(null, null, gpuFrame.Backend, shared,
                                gpuFrame.Thumbnail is { } thumbnail ? EditorCanvas.Bitmap(thumbnail) : null);
                        }
                        catch { shared.Dispose(); throw; }
                    }
                    var accelerated = gpuFrame?.Pixels;
                    var backend = gpuFrame?.Backend ??
                        (gpuRequested ? $"CPU · {fallback}" : session.CpuPreview ? "CPU · document preview override" : "CPU");
                    Area dirtyArea = default;
                    var dirty = accelerated is null && maskLayer is null && vectorLayer is null && channel is null &&
                        session.RenderBackend?.StartsWith("CPU", StringComparison.Ordinal) == true &&
                        renderedVisual is { } rendered && session.Composite is { } oldFrame
                        ? renderer.TryCompositeDirtyStroke(rendered, target, oldFrame, out dirtyArea) : null;
                    if (dirty is not null && patchDestination is not null)
                    {
                        using var patchTiming = diagnostics?.Measure("Viewport patch conversion (CPU)");
                        return new ViewportRender(dirty, null, "CPU · dirty region",
                            Patch: new(dirtyArea, EditorCanvas.ViewportPatch(dirty, dirtyArea)));
                    }
                    var pixels = accelerated ?? dirty ?? (vectorLayer is not null ? renderer.VectorMaskView(target, vectorLayer) :
                        maskLayer is not null ? renderer.MaskView(target, maskLayer) : RenderChannel(target, channel, selectedLayer, cpuComposite));
                    using var conversion = diagnostics?.Measure("Viewport bitmap conversion (CPU)");
                    return new ViewportRender(pixels, EditorCanvas.Bitmap(pixels), dirty is null ? backend : "CPU · dirty region");
                });
                bool currentStroke = paintId is not null && ReferenceEquals(paintId, paintGesture);
                bool currentMove = move is not null && gesture == "Move" &&
                    ReferenceEquals(move, moveOriginal) && targetId == moveId;
                bool currentText = textDraft is not null && textEdit?.Draft is not null && preview is null;
                if (version != renderVersion && (frame.Shared is not null || !currentStroke && !currentMove && !currentText) ||
                    gpuRequested != (preferences.ExperimentalGpu && !session.CpuPreview) ||
                    (accelerator is not null && !ReferenceEquals(accelerator, gpu)) || !ReferenceEquals(active, session) ||
                    !ReferenceEquals(snapshot, session.Engine.Current) || !ReferenceEquals(textEdit, editingText))
                {
                    frame.Shared?.Dispose();
                    diagnostics?.Count("Obsolete render result");
                    continue;
                }
                if (frame.Patch is { } patch && patchDestination is not null)
                {
                    using var upload = diagnostics?.Measure("Viewport patch upload (CPU)");
                    var bitmap = patchDestination as WriteableBitmap ?? new WriteableBitmap(patchDestination);
                    var area = patch.Area;
                    if (area.Width > 0 && area.Height > 0)
                        bitmap.WritePixels(new Int32Rect(area.X, area.Y, area.Width, area.Height), patch.Bgra, area.Width * 4, 0);
                    frame = frame with { Bitmap = bitmap };
                }
                if (frame.Shared is { } shared)
                {
                    if (session.SharedViewport is null)
                    {
                        session.SharedViewport = new SharedViewportImage();
                        session.SharedViewport.Image.IsFrontBufferAvailableChanged += (_, _) =>
                        {
                            if (session.SharedViewport?.Image.IsFrontBufferAvailable != false) return;
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (session.SharedViewport?.Image.IsFrontBufferAvailable != false) return;
                                session.ReleaseSharedViewport();
                                session.SharedViewportUnavailable = true;
                                session.Rendered = null;
                                renderer.Diagnostics?.Count("WPF shared viewport front buffer loss");
                                if (ReferenceEquals(active, session)) UpdateCanvas();
                            });
                        };
                    }
                    var viewport = session.SharedViewport;
                    bool attached;
                    try
                    {
                        using var attach = diagnostics?.Measure("WPF shared viewport attachment (CPU)");
                        attached = viewport.Attach(shared, target.Width, target.Height);
                    }
                    catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
                    { attached = false; }
                    if (!attached)
                    {
                        session.ReleaseSharedViewport();
                        shared.Dispose();
                        session.SharedViewportUnavailable = true;
                        diagnostics?.Count("WPF shared viewport attachment fallback");
                        renderVersion++;
                        continue;
                    }
                    session.View.SharedFrame = viewport.Image;
                    session.SharedFrameDocument = target;
                    session.NavigationThumbnail = frame.Thumbnail ?? session.NavigationThumbnail;
                }
                else if (frame.Bitmap is not null)
                {
                    session.ReleaseSharedViewport();
                }
                if (frame.Backend is { } measuredBackend)
                {
                    diagnostics?.Backend(measuredBackend);
                    diagnostics?.Count($"Backend · {measuredBackend}");
                }
                if (!isPreview && maskLayer is null && vectorLayer is null && channel is null)
                {
                    session.Rendered = snapshot;
                    session.RenderedVisual = target;
                    session.RenderBackend = frame.Backend;
                    session.Composite = frame.Pixels;
                    session.Frame = frame.Bitmap;
                }
                if (frame.Backend is { } backend) GpuStatus.Content = backend;
                if (target.Floating is null && gesture != "Move selection") session.View.FloatingMoveImage = null;
                session.View.Frame = frame.Bitmap;
                if (textEdit is not null)
                {
                    textEdit.DisplayedCommand = textCommand;
                    textEdit.DisplayedSource = textCommand is null ? null : snapshot;
                    textEdit.DisplayedCpuFrame = textCommand is not null && maskLayer is null && vectorLayer is null &&
                        channel is null && frame.Pixels is not null && frame.Bitmap is not null &&
                        frame.Backend?.StartsWith("CPU", StringComparison.Ordinal) == true ? frame : null;
                }
                if (gesture != "Move" && session.KeepMoveFrame && session.View.MovingText is not null)
                {
                    session.KeepMoveFrame = false;
                    ClearTextMovePreview(session);
                }
                if (!isPreview)
                {
                    session.KeepTextFrame = false;
                    session.KeepMoveFrame = false;
                    if (interactiveTransform is null) session.View.TransformedPreview = null;
                    if (!committingPaintStroke) session.View.PendingBrush.Clear();
                    if (!committingPaintStroke && paintGesture is null)
                    {
                        session.KeepPaintFrame = false;
                        session.View.TonalFrame = null;
                        session.CommittedTonalFrame = null;
                        session.TonalDocument = null;
                        session.View.PendingPaint.Clear();
                    }
                    if (gesture != "Move" && session.View.MovingText is not null) ClearTextMovePreview(session);
                }
                session.View.MarkRenderedFrame(diagnostics, requestedAt);
                session.View.InvalidateVisual();
                if (paintCommand is null && !currentMove) RefreshNavigation();
                if (version == renderVersion) break;
            }
        }
        catch (Exception error)
        {
            canvas.PendingPaint.Clear();
            canvas.PendingBrush.Clear();
            if (active is { } failedSession)
            {
                failedSession.KeepTextFrame = false;
                failedSession.KeepMoveFrame = false;
            }
            canvas.InvalidateVisual();
            Say(error.Message);
        }
        finally
        {
            if (waiting) StopWaiting();
            blockRenderInput = false;
            rendering = false;
            RenderStatus.Visibility = Visibility.Collapsed;
        }
    }

    private void Say(string? message = null)
    {
        var doc = active?.Engine.Current;
        string maskStatus = active?.VectorMaskTarget is not null
            ? active.VectorMaskOnly ? "Vector mask selected (mask only)    ·    " : "Vector mask selected    ·    "
            : active?.MaskTarget is not null ? "Mask selected    ·    " : "";
        Status.Text = message ?? (doc is null ? "Ctrl+N  New document    ·    Ctrl+O  Open document"
            : $"{doc.Width} × {doc.Height} px    ·    {active!.Zoom:P0}    ·    {ActiveLayer()?.Name ?? "No layer"}    ·    " +
                maskStatus + (lastCursor is { } p ? $"X {Math.Floor(p.X)}  Y {Math.Floor(p.Y)}" : "X —  Y —"));
    }

    private static Button Button(string text, Action action, string? tip = null)
    {
        var item = new Button { Content = text, ToolTip = tip, Margin = new Thickness(2), Padding = new Thickness(6, 3, 6, 3) };
        item.Click += (_, _) => action();
        return item;
    }

    private string[]? Form(string title, params (string Label, string Initial)[] fields) => BuildForm(title, fields);

    private string[]? BuildForm(string title, (string Label, string Initial)[] fields, (double Min, double Max)[]? ranges = null, Action<string[]?>? previewChanged = null, int? hueField = null)
    {
        var dialog = new Window { Owner = effectDialog ?? this, Title = title, Width = 440, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        var panel = new StackPanel { Margin = new Thickness(16) };
        var boxes = new List<TextBox>();
        foreach (var (label, value) in fields)
        {
            var box = new TextBox { Text = value, Margin = new Thickness(0, 3, 0, 8), Padding = new Thickness(4) };
            if (ranges is not null) NumericWheel.Enable(box, ranges[boxes.Count].Min, ranges[boxes.Count].Max);
            else if (double.TryParse(value, out _)) NumericWheel.Enable(box);
            var caption = new Label { Content = label, Target = box, Padding = new Thickness(0) };
            panel.Children.Add(caption);
            bool rotary = label.Contains("Angle", StringComparison.OrdinalIgnoreCase) ||
                label.Contains("Rotation", StringComparison.OrdinalIgnoreCase);
            if (rotary) panel.Children.Add(AngleRow(box, signed: true));
            else if (ranges is not null)
            {
                var range = ranges[boxes.Count];
                bool isHue = hueField == boxes.Count;
                var row = new DockPanel();
                box.Width = 88;
                DockPanel.SetDock(box, System.Windows.Controls.Dock.Right);
                row.Children.Add(box);
                bool updating = false;
                void Write(double number)
                {
                    if (updating) return;
                    updating = true;
                    box.Text = number.ToString("0.###");
                    updating = false;
                }
                Action<double> updateControl;
                if (isHue)
                {
                    var hue = new HueSpectrum { Height = 22, Margin = new Thickness(0, 0, 8, 0),
                        VerticalAlignment = VerticalAlignment.Center, Value = (Number(value) + 360) % 360 };
                    hue.ValueChanged += (_, _) => Write(hue.Value > 180 ? hue.Value - 360 : hue.Value);
                    updateControl = number => hue.Value = (number + 360) % 360;
                    var dial = LinkAngleDial(box, signed: true);
                    DockPanel.SetDock(dial, System.Windows.Controls.Dock.Left);
                    row.Children.Add(dial);
                    row.Children.Add(hue);
                }
                else
                {
                    var slider = new Slider { Minimum = range.Min, Maximum = range.Max, Value = Number(value),
                        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                    slider.ValueChanged += (_, _) => Write(slider.Value);
                    updateControl = number => slider.Value = number;
                    row.Children.Add(slider);
                }
                box.TextChanged += (_, _) =>
                {
                    if (updating || !double.TryParse(box.Text, out var number) || !double.IsFinite(number)) return;
                    updating = true;
                    updateControl(number);
                    updating = false;
                };
                panel.Children.Add(row);
            }
            else panel.Children.Add(box);
            boxes.Add(box);
        }
        if (previewChanged is not null)
        {
            var check = new CheckBox { Content = "Live preview", IsChecked = true, Margin = new Thickness(0, 8, 0, 6) };
            void PreviewValues() => previewChanged(check.IsChecked == true ? boxes.Select(box => box.Text).ToArray() : null);
            check.Click += (_, _) => PreviewValues();
            foreach (var box in boxes) box.TextChanged += (_, _) => { if (check.IsChecked == true) PreviewValues(); };
            panel.Children.Add(check);
            dialog.Loaded += (_, _) => PreviewValues();
            dialog.Closed += (_, _) =>
            {
                if (dialog.DialogResult != true) previewChanged(null);
            };
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = Button("OK", () => dialog.DialogResult = true);
        ok.IsDefault = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(3) });
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { if (boxes.FirstOrDefault() is { } first) { first.Focus(); first.SelectAll(); } };
        return dialog.ShowDialog() == true ? boxes.Select(box => box.Text).ToArray() : null;
    }

    private static int Int(string value) => int.Parse(value, System.Globalization.CultureInfo.CurrentCulture);
    private static double Number(string value) => double.Parse(value, System.Globalization.CultureInfo.CurrentCulture);
}
