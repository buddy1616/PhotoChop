using System.Text.Json;

namespace Chop.Core;

/// <summary>Serializable command envelope. Stable IDs are supplied when creating objects.</summary>
public sealed record Command(string Name, string? Target, JsonElement Args)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? KeyFrame { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? EditFrame { get; init; }

    public static Command Of<T>(string name, T args, string? target = null) =>
        new(name, target, JsonSerializer.SerializeToElement(args, Format.Json));

    public T Read<T>() => Args.Deserialize<T>(Format.Json) ?? throw new InvalidDataException($"Missing arguments for {Name}.");
}

public sealed record VectorShapeArgs(string Id, string Name, PointD[] Points, string Color, bool Closed, string? Parent = null, string? Before = null);
public sealed record NewArgs(string Id, int Width, int Height, string? Background = null, double PixelsPerInch = 72, bool StarterLayers = false, ColorSettings? Color = null, bool StarterWhiteFill = false, string? StarterFillColor = null);
public sealed record LayerArgs(string Id, string Name, LayerKind Kind, string? Parent = null,
    Transform? Transform = null, string Text = "Text", string Font = "Liberation Sans", double Size = 48,
    string Color = "#FFFFFFFF", int Width = 100, int Height = 100, double TextBend = 0, RichText? Typography = null, bool CanvasAlignedText = false, double CornerRadius = 0, int EmitterSeed = 0, string? Before = null);
public sealed record ImportArgs(string Id, string Name, byte[]? Png = null, string? Parent = null, string? Path = null);
public sealed record PathArgs(string Path);
/// <summary>Optional accelerated RGBA video frame. Premultiplied RGB is already composited against black.</summary>
public readonly record struct VideoFrameRender(Pixels? Pixels, string Backend, bool Premultiplied = false, double? ReadbackMilliseconds = null);
public readonly record struct ExportFrameProgress(int Completed, int Total, string? Backend = null,
    double RenderMillisecondsPerFrame = 0, double EncoderMillisecondsPerFrame = 0, double? ReadbackMillisecondsPerFrame = null);
public enum ImageExportFormat { Png, Jpeg, WebP, Svg, Ico, Psd, AnimatedWebP, Gif, AnimatedGif, Mp4, Mp3, Wave, WebM }
public sealed record ExportArgs(string Path, ImageExportFormat Format = ImageExportFormat.Png, bool FlattenLayers = true, bool KeepLayersSeparate = true, bool? Loop = null);
public sealed record ImageImportArgs(string Id, string Name, byte[]? Data = null, string? Path = null,
    string? Parent = null, string? DocumentId = null);
public sealed record OpenArgs(string Path, byte[]? Data = null);
public sealed record TextArgs(string Text, string Font, double Size, string Color, double Bend = 0, RichText? Typography = null);
public sealed record ShapeArgs(int Width, int Height, string Color, double? CornerRadius = null);
public enum TonalStroke { None, Burn, Dodge }
public sealed record StrokeArgs(PointD[] Points, double Size, double Hardness, double Opacity, string Color, bool Erase, bool Pencil = false, TonalStroke Tone = TonalStroke.None);
public sealed record ReorderArgs(string? Parent, string? Before);
public sealed record GroupArgs(string Id, string Name, string[] Layers, string? Anchor = null);
public sealed record MergeArgs(string Id, string Name, string[] Layers);
public sealed record EffectOrder(string Id, int Index);
public sealed record LogEntry(DateTimeOffset Timestamp, string? DocumentId, Command Command, bool Success, string? Error);
public sealed record HistoryEntry(string Name, Document Document, Command? Command = null,
    bool Enabled = true, string? Error = null);
public sealed record DocumentSettingsArgs(ColorSettings Color, double PixelsPerInch);
public sealed record ResizeImageArgs(int Width, int Height, double? PixelsPerInch = null);
public sealed record ResizeCanvasArgs(int Width, int Height, int AnchorX = 1, int AnchorY = 1);
public enum StrokeAlignment { Inside, Center, Outside }
public sealed record OutlineArgs(string Color, int Thickness, StrokeAlignment Alignment);
public sealed record FlipArgs(bool Horizontal);
public sealed record HistoryChange(int Index, int? Destination = null, bool? Enabled = null);

/// <summary>Executes the same document commands for all clients and retains reversible snapshots.</summary>
public sealed class CommandEngine(IRasterBackend backend)
{
    private readonly List<HistoryEntry> history = [];
    private int cursor;
    public int HistoryBase { get; private set; }
    private Document? saved;
    private Document? savedFloating;
    private int keyFrame;
    private Document? cachedTimelineSource;
    private Document? cachedTimelineFrame;
    private int cachedKeyFrame;
    private int? cachedEditFrame, editFrame;
    private Document? Stored => history.Count == 0 ? null : history[cursor].Document;
    public int KeyFrame => Math.Min(keyFrame, (Stored?.Timeline?.KeyFrames.Length ?? 1) - 1);
    public int TimelineEditPosition => editFrame ?? AnimationTimeline.KeyPosition(Stored?.Timeline?.Settings ?? new(), KeyFrame);
    public Document? Current
    {
        get
        {
            var document = Stored;
            int key = KeyFrame;
            if (document is null || key == 0 && editFrame is null) return document;
            if (!ReferenceEquals(cachedTimelineSource, document) || cachedKeyFrame != key || cachedEditFrame != editFrame)
            {
                cachedTimelineFrame = editFrame is { } frame ? AnimationTimeline.AtEditingFrame(document, key, frame)
                    : AnimationTimeline.AtKeyFrame(document, key);
                cachedTimelineSource = document;
                cachedKeyFrame = key;
                cachedEditFrame = editFrame;
            }
            return cachedTimelineFrame;
        }
    }

    public void SeekKeyFrame(int index)
    {
        if (Stored is not { } doc || index < 0 || index >= (doc.Timeline?.KeyFrames.Length ?? 1))
            throw new InvalidDataException("Choose an existing keyframe.");
        if (doc.Floating is not null) throw new InvalidDataException("Commit floating pixels before changing keyframes.");
        keyFrame = index;
        editFrame = null;
    }
    public void SeekTimelineEditFrame(int frame)
    {
        var settings = Stored?.Timeline?.Settings ?? new();
        frame = Math.Clamp(frame, 0, AnimationTimeline.FrameCount(settings) - 1);
        SeekKeyFrame(AnimationTimeline.KeyAt(settings, frame));
        if (Stored?.Timeline?.Tracks is { Length: > 0 }) editFrame = frame;
    }

    public bool Dirty => Stored is { } doc && !ReferenceEquals(doc, savedFloating) && (saved is null || doc.Width != saved.Width ||
        doc.Height != saved.Height || doc.PixelsPerInch != saved.PixelsPerInch || !ReferenceEquals(doc.Layers, saved.Layers) ||
        !ReferenceEquals(doc.Metadata, saved.Metadata) || !ReferenceEquals(doc.Particles, saved.Particles) || !ReferenceEquals(doc.Timeline, saved.Timeline) || doc.Lighting != saved.Lighting || doc.GlobalLightAngle != saved.GlobalLightAngle || !ReferenceEquals(doc.Guides, saved.Guides) || doc.GuidesLocked != saved.GuidesLocked || doc.Floating != saved.Floating || doc.ImageOrientation != saved.ImageOrientation ||
        doc.ImageFlip != saved.ImageFlip || doc.Color != saved.Color || !ReferenceEquals(doc.Channels, saved.Channels));
    public IReadOnlyList<string> LastImportWarnings { get; private set; } = [];
    public string? Path { get; private set; }
    public int Cursor => cursor;
    public IReadOnlyList<HistoryEntry> History => history;
    public event Action<LogEntry>? Executed;

    /// <summary>Evaluate a command against the current document without committing it.</summary>
    public Document Preview(Document snapshot, Command command) => Apply(snapshot, command);
    public Document Preview(Command command) => Apply(Current ?? throw new InvalidOperationException("Open a document first."), command);


    public Document? Execute(Command command)
    {
        string? documentId = Current?.Id;
        LastImportWarnings = [];
        try
        {
            command = CaptureFileInputs(command) with { KeyFrame = command.KeyFrame, EditFrame = command.EditFrame };
            if (command.KeyFrame is null && Stored?.Timeline is not null && IsTimelineEdit(command)) command = command with { KeyFrame = KeyFrame, EditFrame = editFrame };
            Dispatch(command);
        }
        catch (Exception error)
        {
            Executed?.Invoke(new(DateTimeOffset.Now, documentId, command, false, error.Message));
            throw;
        }
        Executed?.Invoke(new(DateTimeOffset.Now, Current?.Id ?? documentId, command, true, null));
        return Current;
    }

    // Compute a paint edit off the UI thread and commit only if the source is still current.
    public async Task ExecutePaintStrokeAsync(Command command)
    {
        if (command.Name is not ("layer.paintStroke" or "mask.paintStroke"))
            throw new ArgumentException("Expected a raster or mask stroke.", nameof(command));
        await ExecuteEditAsync(command);
    }

    public Task ExecutePixelTransformAsync(WarpArgs args, string target) =>
        ExecuteTransformAsync(Command.Of("layer.warpPixels", args, target));

    public Task ExecuteTransformAsync(Command command)
    {
        if (command.Name is not ("layer.warp" or "layers.warp" or "layer.warpPixels" or "mask.warp"))
            throw new ArgumentException("Expected a layer transform.", nameof(command));
        return ExecuteEditAsync(command);
    }

    public Task ExecuteImageImportAsync(ImageImportArgs args) => ExecuteEditAsync(Command.Of("layer.importImage", args));

    public Task ExecuteContentAwareFillAsync(ContentAwareFillArgs args, string target, bool mask = false) =>
        ExecuteEditAsync(Command.Of(mask ? "mask.contentAwareFill" : "layer.contentAwareFill", args, target));

    public Task ExecuteInvertAsync(string command, string target)
    {
        if (command is not ("layer.invertPixels" or "mask.invert" or "vectorMask.invert"))
            throw new ArgumentException("Expected an invert command.", nameof(command));
        return ExecuteEditAsync(Command.Of(command, 0, target));
    }

    public Task ExecuteEffectBakeAsync(string effectId, string target) =>
        ExecuteEditAsync(Command.Of("effect.bake", effectId, target));

    public Task ExecuteAdjustmentAsync(Effect effect, string target, bool mask = false) =>
        ExecuteEditAsync(Command.Of(mask ? "mask.filter" : "layer.filter", effect, target));

    public Task ExecuteLevelsAsync(LevelsArgs args, string target, bool mask = false) =>
        ExecuteEditAsync(Command.Of(mask ? "mask.levels" : "layer.levels", args, target));

    public Task ExecuteCloudsAsync(CloudsArgs args, string target) =>
        ExecuteEditAsync(Command.Of("layer.clouds", args, target));

    public Task ExecuteKneadAsync(KneadArgs args, string target, bool mask = false) =>
        ExecuteEditAsync(Command.Of(mask ? "mask.knead" : "layer.knead", args, target));

    private async Task ExecuteEditAsync(Command command)
    {
        var snapshot = Current ?? throw new InvalidOperationException("Open a document first.");
        if (Stored?.Timeline is not null) command = command with { KeyFrame = KeyFrame, EditFrame = editFrame };
        try
        {
            var edit = await Task.Run(() =>
            {
                var captured = CaptureFileInputs(command) with { KeyFrame = command.KeyFrame, EditFrame = command.EditFrame };
                return (Command: captured, Result: Apply(snapshot, captured));
            });
            command = edit.Command;
            if (!ReferenceEquals(snapshot, Current)) throw new InvalidOperationException("The document changed before the edit could be committed.");
            var result = edit.Result;
            CommitEdit(snapshot, result, command);
        }
        catch (Exception error)
        {
            Executed?.Invoke(new(DateTimeOffset.Now, snapshot.Id, command, false, error.Message));
            throw;
        }
        Executed?.Invoke(new(DateTimeOffset.Now, snapshot.Id, command, true, null));
    }

    private Command CaptureFileInputs(Command command)
    {
        switch (command.Name)
        {
            case "document.importPsd":
                var psd = command.Read<PsdImportArgs>();
                if (psd is { Data: null, Path: { } psdPath })
                    return Command.Of(command.Name, psd with { Path = null, Data = PsdImport.ReadFile(psdPath) }, command.Target);
                break;
            case "layer.importAudio":
                var audio = command.Read<AudioImport>();
                if (audio is { Data: null, Path: { } audioPath })
                    return Command.Of(command.Name, audio with { Path = null, Data = AudioLayer.Read(audioPath) });
                break;
            case "layer.createChop":
                var create = command.Read<CreateChopArgs>();
                if (create.Snapshot is { Png: null, Native: null } source)
                    return Command.Of(command.Name, create with { Snapshot = CaptureChopSnapshot(source.SourcePath) }, command.Target);
                break;
            case "layer.rebakeChop":
                var snapshot = command.Read<ChopSnapshotArgs>();
                if (snapshot.Png is null && snapshot.Native is null)
                    return Command.Of(command.Name, CaptureChopSnapshot(snapshot.SourcePath), command.Target);
                break;
            case "document.importImage":
            case "layer.importImage":
                var image = command.Read<ImageImportArgs>();
                if (image is { Path: { } path, Data: null })
                    return Command.Of(command.Name, image with { Path = null, Data = File.ReadAllBytes(path) }, command.Target);
                break;
            case "layer.importPng":
                var png = command.Read<ImportArgs>();
                if (png is { Path: { } pngPath, Png: null })
                    return Command.Of(command.Name, png with { Path = null, Png = File.ReadAllBytes(pngPath) }, command.Target);
                break;
            case "layer.pastePixels":
                var paste = command.Read<PastePixelsArgs>();
                if (paste is { Path: { } pastePath, Png: null, Native: null })
                {
                    var pixels = backend.DecodeImage(File.ReadAllBytes(pastePath));
                    return Command.Of(command.Name, paste with { Path = null, Png = backend.EncodePng(pixels) }, command.Target);
                }
                break;
        }
        return command;
    }

    private void Dispatch(Command command)
    {
        switch (command.Name)
        {
            case "document.create":
                var args = command.Read<NewArgs>();
                Format.Dimensions(args.Width, args.Height);
                CheckId(args.Id);
                var settings = args.Color ?? new ColorSettings(Depth: ChannelDepth.Bit16);
                ChannelSamples.Validate(settings);
                var doc = new Document(args.Id, args.Width, args.Height)
                    { PixelsPerInch = Range(args.PixelsPerInch, 1, 100000), Color = settings };
                if (args.Background is { } color)
                {
                    Format.Color(color);
                    if (!args.StarterLayers)
                    {
                        doc = doc with { Layers = [new Layer(args.Id + "-background", "Background", LayerKind.Rectangle)
                            { Width = args.Width, Height = args.Height, Color = color }] };
                        CheckId(doc.Layers[0].Id);
                    }
                }
                if (args.StarterLayers)
                {
                    var groupId = args.Id + "-group";
                    var layerId = args.Id + "-layer";
                    CheckId(groupId);
                    CheckId(layerId);
                    doc = doc with { Layers = [new Layer(groupId, "Group 1", LayerKind.Group)
                    {
                        Children = [new Layer(layerId, "Layer 1", LayerKind.Raster)
                        {
                            Width = args.Width, Height = args.Height,
                            Pixels = args.Background is { } fill ? PixelBuffer.Convert(SolidPixels(args.Width, args.Height, Format.Color(fill)), settings) : null
                        }]
                    }] };
                }
                if ((args.StarterFillColor ?? (args.StarterWhiteFill ? "#FFFFFFFF" : null)) is { } starterFill)
                {
                    Format.Color(starterFill);
                    string fillId = args.Id + (args.StarterFillColor is null ? "-white-fill" : "-fill");
                    CheckId(fillId);
                    doc = doc with { Layers = [new Layer(fillId, args.StarterFillColor is null ? "White Fill" : "Fill", LayerKind.Fill)
                        { Width = args.Width, Height = args.Height, Color = starterFill }, .. doc.Layers] };
                }
                Reset(doc, null);
                return;
            case "document.importPsd":
                var psd = command.Read<PsdImportArgs>();
                if (psd.Data is null || psd.Path is not null)
                    throw new InvalidDataException("PSD import requires either embedded PSD bytes or a file path.");
                var importedPsd = PsdImport.Read(psd.Data, psd.Id, psd.Flattened);
                Reset(importedPsd.Document, null, "Imported PSD");
                LastImportWarnings = importedPsd.Warnings;
                return;
            case "document.importImage":
                var startImage = command.Read<ImageImportArgs>();
                CheckId(startImage.Id);
                CheckId(startImage.DocumentId ?? startImage.Id + "-document");
                if (startImage.Parent is not null) throw new InvalidDataException("A new image document starts at the root.");
                var imported = ReadImage(startImage);
                var imageColor = new ColorSettings(Depth: ChannelDepth.Bit16);
                var imageLayer = new Layer(startImage.Id, Name(startImage.Name), LayerKind.Raster)
                    { Width = imported.Width, Height = imported.Height, Pixels = PixelBuffer.Convert(imported, imageColor) };
                Reset(new Document(startImage.DocumentId ?? startImage.Id + "-document", imported.Width, imported.Height)
                    { Color = imageColor, Layers = [imageLayer] }, null, "Imported image");
                return;
            case "document.open":
                var open = command.Read<OpenArgs>();
                using (var embedded = open.Data is null ? null : new MemoryStream(open.Data, writable: false))
                    Reset(embedded is null ? ProjectFile.Open(open.Path) : ProjectFile.Open(embedded), open.Path);
                return;
        }

        var current = Current ?? throw new InvalidOperationException("Create or open a document first.");
        switch (command.Name)
        {
            case "timeline.seek":
                SeekKeyFrame(command.Read<int>());
                return;
            case "document.save":
                var path = command.Read<PathArgs>().Path;
                var committed = current.Floating is null ? Stored! :
                    StoreFrame(backend.ResolveFloating(current), KeyFrame, Command.Of("selection.commitFloating", 0) with { EditFrame = editFrame });
                ProjectFile.Save(path, committed);
                Path = path;
                saved = committed;
                savedFloating = current.Floating is null ? null : Stored;
                return;
            case "document.export":
                var output = command.Read<ExportArgs>();
                Export(current, output);
                return;
            case "history.undo": cursor = Math.Max(0, cursor - 1); return;
            case "history.redo": cursor = Math.Min(history.Count - 1, cursor + 1); return;
            case "history.change":
                ChangeHistory(command.Read<HistoryChange>());
                return;
            case "history.go":
                int step = checked(command.Read<int>() - HistoryBase);
                if (step < 0 || step >= history.Count) throw new InvalidDataException("Invalid history position.");
                cursor = step;
                return;
        }

        if (command.EditFrame is { } frame && editFrame != frame)
        {
            SeekTimelineEditFrame(frame);
            current = Current!;
        }
        else if (command.KeyFrame is { } requested && requested != KeyFrame)
        {
            SeekKeyFrame(requested);
            current = Current!;
        }
        CommitEdit(current, Apply(current, command), command);
    }

    private void CommitEdit(Document current, Document result, Command command)
    {
        if (ReferenceEquals(result, current)) return;
        history.RemoveRange(cursor + 1, history.Count - cursor - 1);
        history.Add(new(HistoryLabel(command), StoreFrame(result, KeyFrame, command), command));
        cursor = history.Count - 1;
        keyFrame = KeyFrame;
        TrimHistory();
    }

    private static bool IsTimelineEdit(Command command) =>
        !(command.Name.StartsWith("history.", StringComparison.Ordinal) ||
          command.Name is "timeline.seek" or "document.open" or "document.create" or "document.save" or
              "document.export" or "document.importPsd" or "document.importImage");

    private static Document StoreFrame(Document document, int key, Command command)
    {
        if (document.Timeline is null) return document;
        if (!command.Name.StartsWith("timeline.track", StringComparison.Ordinal) &&
            command.Name is not ("timeline.configure" or "timeline.duration" or "timeline.insertKey" or "timeline.deleteKey" or "layer.pasteTransformAll"))
            document = AnimationTimeline.Record(document, key, command.EditFrame);
        return AnimationTimeline.AtKeyFrame(document, 0);
    }

    private static string HistoryLabel(Command command) => command.Name switch
    {
        "layer.pasteTransformAll" => "Paste Transform to All Keyframes",
        "automatrix.set" => "Edit AutoMatrix",
        "timeline.configure" => "Configure Timeline",
        "timeline.trackAdd" => "Add Keyframe Track",
        "timeline.trackRemove" => "Remove Keyframe Track",
        "timeline.trackAssign" => "Assign Layers to Keyframe Track",
        "timeline.trackInsert" => "Insert Keyframe",
        "timeline.trackDelete" => "Delete Keyframe",
        "timeline.trackInterpolation" => "Change Interpolation",
        "timeline.trackConfigure" => "Configure Keyframe Track",
        "layout.createGroup" => "Create Layout Group",
        "layout.createObject" => "Create Layout Object",
        "layout.crop" => "Crop Canvas to Layout",
        "layout.line" => "Move Layout Line Endpoint",
        "layer.bakeNew" => "Bake into New Layer",
        "effect.bake" => "Bake Layer Effect",
        "layout.update" => "Update Layout Properties",
        "layer.createChop" => "Create Chop Layer",
        "layer.rebakeChop" => "Re-bake Chop Layer",
        "layer.createPath" => "Create Path",
        "layer.path" => "Edit Path",
        "selection.toPaths" => "Convert Selection to Paths",
        "layer.createShape" => "Create Vector Shape",
        "layer.create" => $"Create {command.Read<LayerArgs>().Kind.ToString().ToLowerInvariant()} layer",
        "layer.paintStroke" => command.Read<StrokeArgs>() switch
        {
            { Tone: TonalStroke.Burn } => "Burn pixels", { Tone: TonalStroke.Dodge } => "Dodge pixels",
            { Erase: true } => "Erase pixels", _ => "Brush stroke"
        },
        "mask.paintStroke" => command.Read<StrokeArgs>() switch
        {
            { Tone: TonalStroke.Burn } => "Burn mask", { Tone: TonalStroke.Dodge } => "Dodge mask",
            { Erase: true } => "Erase mask", _ => "Paint mask"
        },
        "layer.levels" or "mask.levels" => "Levels",
        "layer.curves" or "mask.curves" => "Curves",
        "mask.warp" => "Transform mask",
        "mask.move" or "mask.align" => "Move mask",
        "mask.flip" => "Flip mask",
        "mask.filter" => $"Apply {EffectLabel(command.Read<Effect>().Kind)} to mask",
        "layer.filter" => $"Apply {EffectLabel(command.Read<Effect>().Kind)}",
        "mask.gradient" => "Draw mask gradient",
        "mask.bucket" or "mask.fill" => "Fill mask",
        "mask.shape" => "Draw shape on mask",
        "mask.strokeSelection" => "Outline mask selection",
        "mask.clearSelection" => "Clear mask selection",
        "mask.paste" or "mask.pasteImage" => "Paste mask",
        "layer.text" => "Edit text layer",
        "path.break" => "Break Path",
        "effect.add" => $"Add {EffectLabel(command.Read<Effect>().Kind)}",
        "document.globalLight" => "Set Global Light",
        "effect.update" => $"Edit {EffectLabel(command.Read<Effect>().Kind)}",
        "layer.scale" => "Scale",
        "layer.knead" => "Knead Pixels",
        "mask.knead" => "Knead Mask",
        "layer.contentAwareFill" or "mask.contentAwareFill" => "Content-Aware Fill",
        "layers.warp" => "Transform Selected Layers",
        "layer.warpPixels" => "Transform layer pixels",
        "layer.clouds" => "Render Clouds",
        "layer.move" => "Move layer",
        "layer.align" => "Align Layer",
        "layer.dataObjects" => "Edit Layer Data Objects",
        "layers.align" => "Align Selected Layers",
        "layer.moveContent" => "Move Layer Content",
        "layers.moveContent" => "Move Layers",
        "layer.moveSelection" => "Move floating pixels",
        "selection.wand" or "mask.wand" => "Magic Wand",
        "audio.visualizer" => "Configure Audio Visualizer",
        "layer.importVideo" => "Import video and audio",
        "audio.samples" => "Edit Timeline Clips",
        "particle.import" => "Import Particle Image",
        "particle.emitter" => "Edit Particle Emitter",
        "audio.mix" => "Edit Audio Mix",
        "audio.replaceSource" => "Replace Audio Source",
        "video.replaceSource" => "Replace Video Source",
        "timeline.sliceAll" => "Slice All Tracks",
        "audio.clip" => "Edit Audio Clip",
        "audio.time" => "Set Audio Time",
        "timeline.insertKey" => "Insert Timeline Keyframe",
        "timeline.deleteKey" => "Delete Timeline Keyframe",
        "timeline.duration" => "Set Timeline Duration",
        "qr.settings" => "Configure QR Code",
        "document.orient" => $"Image {command.Read<OrientationAction>()}",
        "layer.warp" => command.Read<WarpArgs>().Kind.ToString(),
        "layer.bucket" => "Paint Bucket",
        "selection.lasso" => "Lasso Selection",
        "selection.all" => "Select All",
        "selection.invert" => "Invert Selection",
        "layer.invertPixels" => "Invert Pixels",
        "mask.invert" => "Invert Layer Mask",
        "vectorMask.invert" => "Invert Vector Mask",
        "selection.smooth" => "Smooth Selection",
        "selection.feather" => "Feather Selection",
        "mask.maskerStroke" => "Masker Stroke",
        "layer.flip" => command.Read<FlipArgs>().Horizontal ? "Flip horizontal" : "Flip vertical",
        "document.color" or "document.settings" => "Change Document Settings",
        "channel.set" => "Update Channel",
        "channel.remove" => "Delete Channel",
        "channel.select" => "Load Channel as Selection",
        "layer.channels" => "Set Layer Color Planes",
        "layer.clipping" => "Toggle Clipping",
        "vectorMask.add" => "Add Vector Mask",
        "vectorMask.path" => "Edit Vector Mask",
        "vectorMask.remove" => "Delete Vector Mask",
        "layer.gradient" => "Apply Gradient",
        "layers.move" => "Move Layers",
        "layers.delete" => "Delete Layers",
        "layers.duplicate" => "Duplicate Layers",
        "puppet.create" => "Create Puppet",
        "puppet.wrap" => "Create Puppet Part",
        "puppet.mesh" => "Deform Puppet Mesh",
        "puppet.ik" => "Pose Puppet Chain",
        "puppet.joint" => "Transform Puppet Joint",
        "puppet.configure" => "Configure Puppet Joint",
        "puppet.reparent" => "Reparent Puppet Joint",
        "puppet.pose" => "Manage Puppet Pose",
        "puppet.variant" => "Switch Puppet Artwork",
        "puppet.addVariant" => "Add Puppet Artwork",
        "puppet.options" => "Set Puppet Mode",
        "effects.removeAll" => "Remove All Effects",
        "effect.paste" => "Paste Layer Effects",
        "layer.pasteTransform" => "Paste Transform",
        "layer.pasteMirroredTransform" => "Paste Mirrored Transform",
        "layer.mergeDown" => "Merge Down",
        "guide.set" => $"Set {command.Read<Guide>().Axis.ToString().ToLowerInvariant()} guide",
        "guide.remove" => "Remove guide",
        "document.resizeImage" => "Image Size",
        "document.resizeCanvas" => "Canvas Size",
        _ => command.Name
    };

    public async Task ExportMediaAsync(string path, ImageExportFormat format, IProgress<ExportFrameProgress>? progress = null, CancellationToken cancellation = default,
        Func<Document, VideoFrameRender>? renderVideoFrame = null)
    {
        var snapshot = Current ?? throw new InvalidOperationException("Open a document first.");
        var output = new ExportArgs(path, format);
        var command = Command.Of("document.export", output);
        try { await Task.Run(() => Export(snapshot, output, progress, cancellation, renderVideoFrame), cancellation); }
        catch (Exception error)
        {
            Executed?.Invoke(new(DateTimeOffset.Now, snapshot.Id, command, false, error.Message));
            throw;
        }
        Executed?.Invoke(new(DateTimeOffset.Now, snapshot.Id, command, true, null));
    }

    private void Export(Document document, ExportArgs output, IProgress<ExportFrameProgress>? progress = null, CancellationToken cancellation = default,
        Func<Document, VideoFrameRender>? renderVideoFrame = null)
    {
        if (!Enum.IsDefined(output.Format)) throw new InvalidDataException("Unknown export format.");
        WriteExport(output.Path, stream =>
        {
            cancellation.ThrowIfCancellationRequested();
            if (output.Format == ImageExportFormat.Psd)
                backend.ExportPsd(document, stream, output.FlattenLayers, output.KeepLayersSeparate);
            else if (output.Format == ImageExportFormat.AnimatedWebP)
                backend.ExportAnimatedWebP(document, stream, output.Loop ?? document.Timeline?.Settings.Loop ?? false);
            else if (output.Format is ImageExportFormat.Gif or ImageExportFormat.AnimatedGif or ImageExportFormat.Mp4 or ImageExportFormat.Mp3 or ImageExportFormat.Wave or ImageExportFormat.WebM)
                backend.ExportTimelineMedia(document, stream, output.Format, output.Loop ?? document.Timeline?.Settings.Loop ?? false, progress, cancellation, renderVideoFrame);
            else stream.Write(backend.ExportImage(document, output.Format));
        }, cancellation);
    }

    private static void WriteExport(string path, Action<Stream> write, CancellationToken cancellation = default)
    {
        string target = System.IO.Path.GetFullPath(path);
        string temporary = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = File.Create(temporary)) write(stream);
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private Pixels ReadImage(ImageImportArgs import)
    {
        if ((import.Data is null) == (import.Path is null))
            throw new InvalidDataException("Import requires either embedded image bytes or an image file path.");
        return backend.DecodeImage(import.Data ?? File.ReadAllBytes(import.Path!));
    }

    public ChopSnapshotArgs CaptureChopSnapshot(string file)
    {
        string path = System.IO.Path.GetFullPath(file);
        if (!string.Equals(System.IO.Path.GetExtension(path), ".chop", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a source .chop file.");
        if (Path is { } project && string.Equals(System.IO.Path.GetFullPath(project), path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A document cannot link to itself.");
        var document = ProjectFile.Open(path);
        var pixels = backend.CompositeForStorage(document);
        return pixels.Native is { } native ? new(path, Native: native) :
            new(path, backend.EncodePng(pixels, document.PixelsPerInch));
    }

    private Layer WithChopSnapshot(Layer layer, ChopSnapshotArgs snapshot)
    {
        if (layer.Kind != LayerKind.Chop || string.IsNullOrWhiteSpace(snapshot.SourcePath) ||
            !string.Equals(System.IO.Path.GetExtension(snapshot.SourcePath), ".chop", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A Chop Layer requires a source .chop file.");
        if (snapshot.Png is null && snapshot.Native is null) snapshot = CaptureChopSnapshot(snapshot.SourcePath);
        var pixels = snapshot.Native is { } native ? PixelBuffer.FromNative(native) : backend.DecodePng(snapshot.Png!);
        return layer with { ChopSource = snapshot.SourcePath, Pixels = pixels, Width = pixels.Width, Height = pixels.Height };
    }

    internal static void CheckVectorMask(VectorMask mask)
    {
        CheckContours(mask.Contours);
        if (mask.Operations is { } operations && (operations.Length != mask.Contours.Length ||
            operations.Any(value => !Enum.IsDefined(value))))
            throw new InvalidDataException("Invalid vector mask path operations.");
    }

    internal static void CheckContours(PathContour[] contours)
    {
        if (contours is null || contours.Length > 2000) throw new InvalidDataException("Invalid path contours.");
        long nodes = 0;
        bool Valid(PointD point) => double.IsFinite(point.X) && double.IsFinite(point.Y) &&
            Math.Abs(point.X) <= 1000000 && Math.Abs(point.Y) <= 1000000;
        foreach (var contour in contours)
        {
            if (contour?.Nodes is null || contour.Nodes.Length < (contour.Closed ? 2 : 1))
                throw new InvalidDataException("Invalid path contour.");
            nodes += contour.Nodes.Length;
            if (nodes > 100000 || contour.Nodes.Any(node => node is null || !Valid(node.Point) ||
                node.Incoming is { } incoming && !Valid(incoming) || node.Outgoing is { } outgoing && !Valid(outgoing)))
                throw new InvalidDataException("Invalid path anchor or handle.");
        }
    }

    private Document OrientImage(Document doc, OrientationAction action)
    {
        if (!Enum.IsDefined(action)) throw new InvalidDataException("Invalid image orientation.");
        var current = doc.ImageOrientation ?? Projective.Identity;
        if (action == OrientationAction.Bake)
        {
            if (current == Projective.Identity) return doc.ImageFlip is null ? doc : doc with { ImageFlip = null };
            var baked = doc.Layers.Select(layer =>
            {
                if (layer.Kind == LayerKind.Effect)
                    return layer with { ImagePlacement = null, Mask = layer.Mask is null ? null : backend.ReprojectMask(doc, layer) };
                var raster = backend.RasterizeLayer(doc, layer with { Opacity = 1, Visible = true, Blend = Blend.Normal,
                    Effects = layer.Effects.Where(effect => effect.Kind != EffectKind.BlendMode).ToArray() });
                return new Layer(layer.Id, layer.Name, LayerKind.Raster) { Pixels = PixelBuffer.Convert(raster.Pixels, doc.Color),
                    RasterX = raster.X, RasterY = raster.Y, Visible = layer.Visible, Locked = layer.Locked,
                    Opacity = layer.Opacity, Blend = layer.TransformsEnabled ? EffectiveBlend(layer) : layer.Blend, Clipped = layer.Clipped };
            }).ToArray();
            return doc with { ImageOrientation = null, ImageFlip = null, Layers = baked };
        }
        var horizontal = new Projective(-1, 0, 1, 0, 1, 0);
        var vertical = new Projective(1, 0, 0, 0, -1, 1);
        // Older files only recorded the combined matrix. Mixed reflections are ambiguous.
        var flip = doc.ImageFlip ?? (current == vertical ? vertical :
            current.A * current.E - current.B * current.D < 0 ? horizontal : Projective.Identity);
        var rotation = flip.Inverse().Then(current);
        var unit = action switch
        {
            OrientationAction.FlipHorizontal => horizontal,
            OrientationAction.FlipVertical => vertical,
            OrientationAction.Clockwise => new Projective(0, -1, 1, 1, 0, 0),
            OrientationAction.Counterclockwise => new Projective(0, 1, 0, -1, 0, 1),
            OrientationAction.HalfTurn => new Projective(-1, 0, 1, 0, -1, 1),
            OrientationAction.ResetRotation => rotation.Inverse(),
            OrientationAction.ResetFlip => current.Inverse().Then(rotation),
            _ => current.Inverse()
        };
        if (unit == Projective.Identity)
            return action == OrientationAction.Reset && doc.ImageFlip is not null ? doc with { ImageFlip = null } : doc;
        int width = unit.A == 0 ? doc.Height : doc.Width, height = unit.A == 0 ? doc.Width : doc.Height;
        var orientation = current.Then(unit);
        if (action is OrientationAction.FlipHorizontal or OrientationAction.FlipVertical)
            flip = orientation.Then(rotation.Inverse());
        else if (action is OrientationAction.Reset or OrientationAction.ResetFlip)
            flip = Projective.Identity;
        var matrix = Projective.Anchored(1d / doc.Width, 1d / doc.Height, 0, 0)
            .Then(unit).Then(Projective.Anchored(width, height, 0, 0));
        var inverse = matrix.Inverse();
        var result = doc with { Width = width, Height = height,
            Channels = TransformChannels(doc, matrix, inverse),
            ImageOrientation = orientation == Projective.Identity ? null : orientation,
            ImageFlip = flip == Projective.Identity ? null : flip,
            Layers = doc.Layers.Select(layer =>
            {
                var placement = (layer.ImagePlacement ?? Projective.Identity).Then(matrix);
                return layer with { ImagePlacement = placement == Projective.Identity ? null : placement };
            }).ToArray(),
            Guides = doc.Guides.Select(guide =>
            {
                var point = matrix.Map(guide.Axis == GuideAxis.Vertical ? guide.Position : 0,
                    guide.Axis == GuideAxis.Horizontal ? guide.Position : 0);
                bool vertical = (guide.Axis == GuideAxis.Vertical) != (unit.A == 0);
                return guide with { Axis = vertical ? GuideAxis.Vertical : GuideAxis.Horizontal,
                    Position = (int)Math.Round(vertical ? point.X : point.Y) };
            }).ToArray()
        };
        return doc.Selection is null ? result : SelectPixels(result, (x, y) =>
        {
            var p = inverse.Map(x + .5, y + .5);
            return doc.Selected((int)Math.Floor(p.X), (int)Math.Floor(p.Y));
        });
    }

    public static string EffectLabel(EffectKind kind) => kind switch
    {
        EffectKind.BrightnessContrast => "Brightness / Contrast",
        EffectKind.HueSaturation => "Hue / Saturation",
        EffectKind.GaussianBlur => "Gaussian Blur",
        EffectKind.MotionBlur => "Motion Blur",
        EffectKind.BevelEmboss => "Bevel / Emboss",
        EffectKind.GradientOverlay => "Gradient Overlay",
        EffectKind.PatternOverlay => "Pattern Overlay",
        EffectKind.InnerShadow => "Inner Shadow",
        EffectKind.ColorOverlay => "Color Overlay",
        EffectKind.PathFill => "Fill",
        EffectKind.DropShadow => "Drop Shadow",
        EffectKind.BitCrush => "Bit Crush",
        EffectKind.Sharpen => "Sharpen",
        EffectKind.Noise => "Noise",
        EffectKind.MonochromeNoise => "Monochromatic Noise",
        EffectKind.ColorNoise => "Color Noise",
        EffectKind.FilmGrain => "Film Grain",
        EffectKind.Extrude => "Extrude",
        EffectKind.BlendMode => "Blend mode",
        _ => kind.ToString()
    };

    private void ChangeHistory(HistoryChange change)
    {
        int index = change.Index - HistoryBase;
        int destination = (change.Destination ?? change.Index) - HistoryBase;
        if (index <= 0 || index >= history.Count || destination <= 0 || destination >= history.Count)
            throw new InvalidDataException("Choose a history entry after the starting state.");
        var entry = history[index];
        history.RemoveAt(index);
        history.Insert(destination, entry with { Enabled = change.Enabled ?? entry.Enabled });
        for (int i = Math.Min(index, destination); i < history.Count; i++)
        {
            var next = history[i];
            var doc = history[i - 1].Document;
            string? error = null;
            if (next.Enabled && next.Command is { } command)
            {
                try
                {
                    int key = command.KeyFrame ?? 0;
                    var snapshot = command.EditFrame is { } frame ? AnimationTimeline.AtEditingFrame(doc, key, frame) : AnimationTimeline.AtKeyFrame(doc, key);
                    doc = StoreFrame(Apply(snapshot, command), key, command);
                }
                catch (Exception failure) { error = failure.Message; }
            }
            history[i] = next with { Document = doc, Error = error };
        }
        cursor = history.Count - 1;
    }

    private void TrimHistory()
    {
        const long limit = 384L * 1024 * 1024;
        var seen = new HashSet<Pixels>(ReferenceEqualityComparer.Instance);
        var seenMasks = new HashSet<AlphaMask>(ReferenceEqualityComparer.Instance);
        var seenMaps = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        long size = 0;
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Document.SelectionMask is { } selection && seenMaps.Add(selection.Bits))
                size += selection.Bits.LongLength;
            foreach (var asset in history[i].Document.Particles ?? [])
                if (asset.Data is { } data && seenMaps.Add(data)) size += data.LongLength;
            foreach (var layer in history[i].Document.AllLayers())
            {
                if (layer.AudioData is { } audio && seenMaps.Add(audio)) size += audio.LongLength;
                if (layer.VideoData is { } video && seenMaps.Add(video)) size += video.LongLength;
                if (layer.Pixels is { } pixels && seen.Add(pixels)) size += pixels.StorageBytes;
                if (layer.Mask is { } mask && seenMasks.Add(mask)) size += mask.Alpha.LongLength;
                foreach (var shift in layer.PixelShifts)
                {
                    if (seenMaps.Add(shift.Bits)) size += shift.Bits.LongLength;
                    if (shift.Patch is { } patch && seen.Add(patch)) size += patch.StorageBytes;
                }
            }
            if (i == history.Count - 1 || (size <= limit && history.Count - i <= 250)) continue;
            // Keep the current document and the immediate undo state, even for large imports.
            int remove = Math.Min(i + 1, history.Count - 2);
            history.RemoveRange(0, remove);
            HistoryBase += remove;
            cursor = history.Count - 1;
            break;
        }
    }

    private void Reset(Document document, string? path, string? label = null)
    {
        history.Clear();
        keyFrame = 0;
        editFrame = null;
        cachedTimelineFrame = cachedTimelineSource = null;
        history.Add(new(label ?? (path is null ? "New document" : "Opened document"), document));
        cursor = 0;
        HistoryBase = 0;
        Path = path;
        saved = path is null ? null : document;
        savedFloating = null;
    }

    private Document Apply(Document doc, Command command)
    {
        if (command.Name is "layer.warp" or "layer.warpPixels")
        {
            var warpEdit = command.Read<WarpArgs>();
            if (warpEdit.SavePivot)
            {
                var result = Apply(doc, Command.Of(command.Name, warpEdit with { SavePivot = false, CanvasPivot = null }, command.Target));
                var layer = result.AllLayers().Single(item => item.Id == command.Target);
                PointD? pivot = warpEdit.CanvasPivot is { } canvasPoint ? backend.LayerPointFromCanvas(result, layer, canvasPoint) : null;
                if (pivot is { } point)
                {
                    Range(point.X, -1_000_000, 1_000_000);
                    Range(point.Y, -1_000_000, 1_000_000);
                }
                if (layer.RotationPivot == pivot) return result;
                var before = layer.Transform.NativeMatrix(layer.RotationPivot);
                var after = layer.Transform.NativeMatrix(pivot);
                var translated = layer.Transform with
                    { X = layer.Transform.X + before.C - after.C, Y = layer.Transform.Y + before.F - after.F };
                return result.ReplaceLayer(layer.Id, layer with { RotationPivot = pivot, Transform = translated });
            }
        }

        if (doc.Floating is not null && command.Name != "layer.moveSelection" && !command.Name.StartsWith("guide.", StringComparison.Ordinal)) doc = backend.ResolveFloating(doc);
        if (command.Name == "audio.mix" && doc.Timeline is { } existingTimeline)
            doc = AnimationTimeline.InitializeMixerKeys(doc, existingTimeline);
        var layers = doc.Layers;
        Layer Wanted() => doc.AllLayers().FirstOrDefault(layer => layer.Id == command.Target)
            ?? throw new InvalidDataException("The target layer does not exist.");
        Document With(Layer[] value)
        {
            Layer Normalize(Layer layer, bool inLayout, bool inPuppet = false)
            {
                if (layer.IsLayoutObject != inLayout)
                    throw new InvalidDataException("Layout objects must stay inside a layout group.");
                if ((layer.PuppetPart is not null) != inPuppet)
                    throw new InvalidDataException("Puppet parts must stay directly inside a puppet group.");
                if (layer.Puppet is not null) layer = PuppetRig.Synchronize(layer);
                var layout = layer.IsLayoutObject && layer.Layout!.Label != layer.Name
                    ? layer.Layout with { Label = layer.Name } : layer.Layout;
                var pixels = layer.Pixels is { } source ? PixelBuffer.Convert(source, doc.Color) : null;
                var children = layer.Children.Select(child => Normalize(child, layer.IsLayoutGroup, layer.Puppet is not null)).ToArray();
                if (ReferenceEquals(pixels, layer.Pixels) && ReferenceEquals(layout, layer.Layout) && children.SequenceEqual(layer.Children, ReferenceEqualityComparer.Instance))
                    return layer;
                return layer with { Pixels = pixels, Children = children, Layout = layout };
            }
            return doc with { Layers = value.Select(layer => Normalize(layer, false)).ToArray() };
        }
        Document Edit(Func<Layer, Layer> edit, bool checkLock = true)
        {
            var layer = Wanted();
            if (checkLock) EnsureEditable(layers, layer.Id);
            return With(Update(layers, layer.Id, edit));
        }
        Document DetachMovedClipping(Document result, bool force = false, Layer? movedLayer = null)
        {
            var target = movedLayer ?? Wanted();
            var updated = result.AllLayers().First(item => item.Id == target.Id);
            if (!force && ReferenceEquals(target, updated)) return result;
            var parentId = ParentOf(layers, target.Id);
            var siblings = parentId is null ? layers : doc.AllLayers().First(item => item.Id == parentId).Children;
            int index = Array.FindIndex(siblings, item => item.Id == target.Id);
            // A moved clipped layer cannot become the new clipping base for the layers above it.
            for (int i = index; i < siblings.Length && (i == index || siblings[i].Clipped); i++)
            {
                if (!siblings[i].Clipped) continue;
                var layer = result.AllLayers().First(item => item.Id == siblings[i].Id);
                result = result.ReplaceLayer(layer.Id, layer with { Clipped = false });
            }
            return result;
        }
        Layer LayoutParent(string? id) => doc.AllLayers().FirstOrDefault(layer => layer.Id == id && layer.IsLayoutGroup)
            ?? throw new InvalidDataException("Select a layout group.");
        Layer ConfigureLayout(Layer layer, LayoutSettings settings, string? parent)
        {
            if (settings is null) throw new InvalidDataException("Layout settings are required.");
            settings.Validate();
            if (layer.IsLayoutObject)
            {
                var label = string.IsNullOrWhiteSpace(settings.Label) ? layer.Name : Name(settings.Label);
                var group = LayoutParent(parent);
                var updatedObject = layer with { Layout = settings with { Label = label, Rotation = null }, Name = label,
                    Opacity = settings.Opacity, Transform = layer.Transform with { Rotation = settings.Rotation ?? layer.Transform.Rotation } };
                if (layer.Layout?.Shape != LayoutShape.Line || settings.Shape != LayoutShape.Line ||
                    !doc.AllLayers().Any(item => item.Id == layer.Id)) return LayoutGeometry.SizeObject(group, updatedObject);
                LayoutGeometry.ValidateBuffer(updatedObject);
                return LayoutGeometry.FitObject(group, updatedObject, updatedObject.Transform);
            }
            if (!layer.IsLayoutGroup) throw new InvalidDataException("Select a layout layer.");
            if (settings.Shape is not (LayoutShape.Rectangle or LayoutShape.RoundedRectangle or LayoutShape.Ellipse or LayoutShape.Circle or LayoutShape.Polygon))
                throw new InvalidDataException("Choose a supported layout boundary.");
            double width = settings.Inches(settings.Width);
            if (settings.Shape == LayoutShape.Circle) settings = settings with { Height = settings.Width };
            double height = settings.Inches(settings.Height);
            double stroke = settings.StrokeWidth;
            var shadow = settings.Shadow;
            double spread = (shadow?.Blur ?? 0) * 3;
            double left = stroke + 1 + Math.Max(0, spread - (shadow?.X ?? 0));
            double right = stroke + 1 + Math.Max(0, spread + (shadow?.X ?? 0));
            double top = stroke + 1 + Math.Max(0, spread - (shadow?.Y ?? 0));
            double bottom = stroke + 1 + Math.Max(0, spread + (shadow?.Y ?? 0));
            if (left + right >= doc.Width || top + bottom >= doc.Height)
                throw new InvalidDataException("The layout stroke and shadow exceed the canvas.");
            double availableWidth = doc.Width - left - right, availableHeight = doc.Height - top - bottom;
            double scale = Math.Min(availableWidth / width, availableHeight / height);
            int w = Math.Max(1, (int)Math.Floor(width * scale)), h = Math.Max(1, (int)Math.Floor(height * scale));
            var updated = layer with { Layout = settings, Width = w, Height = h, Opacity = settings.Opacity,
                Placement = new(), ImagePlacement = null,
                Transform = new(left + (availableWidth - w) / 2, top + (availableHeight - h) / 2) };
            return updated with { Children = layer.Children.Select(child => LayoutGeometry.SizeObject(updated, child)).ToArray() };
        }
        static Document SetLight(Document target, double angle)
        {
            Range(angle, 0, 360);
            angle %= 360;
            if (target.GlobalLightAngle == angle) return target;
            Layer UpdateLight(Layer layer)
            {
                var effects = layer.Effects.Select(effect => effect.UseGlobalLight && Effect.UsesLight(effect.Kind)
                    ? effect with { A = Effect.LightAngle(effect.Kind, angle) } : effect).ToArray();
                var children = layer.Children.Select(UpdateLight).ToArray();
                return effects.SequenceEqual(layer.Effects) && children.SequenceEqual(layer.Children, ReferenceEqualityComparer.Instance)
                    ? layer : layer with { Effects = effects, Children = children };
            }
            return target with { GlobalLightAngle = angle, Layers = target.Layers.Select(UpdateLight).ToArray() };
        }
        static Document UpdateLightForEffect(Document target, Effect effect) => effect.UseGlobalLight && Effect.UsesLight(effect.Kind)
            ? SetLight(target, Effect.LightAngle(effect.Kind, effect.A)) : target;
        void NewId(string id)
        {
            CheckId(id);
            if (doc.AllLayers().Any(layer => layer.Id == id)) throw new InvalidDataException("Layer ID already exists.");
        }
        void CheckParent(string? parent)
        {
            if (parent is not null) EnsureEditable(layers, parent);
        }

        (string? Parent, string? Before) PathDestination(string? above, string? preferredParent)
        {
            if (above is null) { CheckParent(preferredParent); return (preferredParent, null); }
            if (!doc.AllLayers().Any(item => item.Id == above)) throw new InvalidDataException("The source layer was not found.");
            string? parent = ParentOf(layers, above);
            CheckParent(parent);
            var siblings = parent is null ? layers : doc.AllLayers().Single(item => item.Id == parent).Children;
            int next = Array.FindIndex(siblings, item => item.Id == above) + 1;
            return (parent, next < siblings.Length ? siblings[next].Id : null);
        }

        Layer PathLayerForCanvas(Layer path, string? parent, string? before)
        {
            if (parent is null) return path;
            var staged = With(Insert(layers, parent, before, path));
            return path with { Transform = new Transform(Warp: backend.ParentCoordinates(staged, path).Inverse()) };
        }

        Projective PuppetParentCoordinates(Layer part, PuppetPart joint)
        {
            var parent = backend.ParentCoordinates(doc, part);
            if (joint.ParentId is not { } parentId) return parent;
            var puppet = doc.AllLayers().Single(item => item.Children.Any(child => child.Id == part.Id));
            return PuppetRig.Matrices(puppet)[parentId].Then(parent);
        }

        Document ApplySpatial(Projective transform)
        {
            var layer = Wanted();
            EnsureEditable(layers, layer.Id);
            if (layer.Kind is LayerKind.Effect or LayerKind.Fill) throw new InvalidDataException("This layer type does not have transforms.");
            if (transform == Projective.Identity) return doc;
            if (layer.PuppetPart is { } joint)
            {
                var parent = PuppetParentCoordinates(layer, joint);
                var jointSpace = parent.Then(transform).Then(parent.Inverse());
                return Edit(item => item with { PuppetPart = PuppetRig.ApplyAffine(joint, jointSpace) });
            }
            if (layer.IsLayoutGroup)
            {
                var mappedX = Math.Sqrt(transform.A * transform.A + transform.D * transform.D);
                var mappedY = Math.Sqrt(transform.B * transform.B + transform.E * transform.E);
                if (Math.Abs(mappedX - mappedY) > 1e-6 ||
                    Math.Abs(transform.A * transform.B + transform.D * transform.E) > 1e-6 ||
                    Math.Abs(transform.G) + Math.Abs(transform.H) > 1e-8)
                    throw new InvalidDataException("Layout scaling must preserve proportions.");
            }
            if (layer.IsLayoutObject)
            {
                var localTransform = backend.ToParentSpace(doc, layer, transform);
                var current = layer.Transform;
                double angle = current.Rotation * Math.PI / 180, c = Math.Cos(angle), s = Math.Sin(angle);
                var combinedTransform = new Projective(c * current.ScaleX, -s * current.ScaleY, current.X,
                    s * current.ScaleX, c * current.ScaleY, current.Y).Then(localTransform);
                double scaleX = Math.Sqrt(combinedTransform.A * combinedTransform.A + combinedTransform.D * combinedTransform.D);
                double determinant = combinedTransform.A * combinedTransform.E - combinedTransform.B * combinedTransform.D;
                if (scaleX < 1e-6 || Math.Abs(combinedTransform.G) > 1e-8 || Math.Abs(combinedTransform.H) > 1e-8 ||
                    Math.Abs(combinedTransform.A * combinedTransform.B + combinedTransform.D * combinedTransform.E) > 1e-5)
                    throw new InvalidDataException("Layout objects support rotation and scale without skew.");
                var result = new Transform(combinedTransform.C, combinedTransform.F, scaleX, determinant / scaleX,
                    Math.Atan2(combinedTransform.D, combinedTransform.A) * 180 / Math.PI);
                CheckTransform(result);
                return Edit(item => LayoutGeometry.FitObject(LayoutParent(ParentOf(layers, item.Id)), item, result));
            }
            if (!layer.IsGeneratedArtwork && layer.Layout is null && layer.Puppet is null && layer.Kind is not (LayerKind.Chop or LayerKind.Path or LayerKind.Text or LayerKind.Group) && doc.Selection is { } area)
                return TransformSelected(doc, layer, area, transform);
            var local = backend.ToParentSpace(doc, layer, transform);
            var combined = (layer.Transform.Warp ?? Projective.Identity).Then(local);
            combined.Inverse();
            return Edit(item => item with { Transform = item.Transform with { Warp = combined } });
        }

        Document WarpMask(Area area, Projective transform, bool antialias = false)
        {
            if (transform == Projective.Identity) return doc;
            var edited = Edit(layer =>
            {
                RequireMask(layer);
                return SetPaintedMask(layer, backend.TransformMask(doc, layer, area, transform, antialias));
            });
            if (doc.Selection is null) return edited;
            var inverse = transform.Inverse();
            return SelectCoverage(edited, (x, y) =>
            {
                var original = inverse.Map(x + .5, y + .5);
                return double.IsFinite(original.X) && double.IsFinite(original.Y)
                    ? doc.SelectionAmount((int)Math.Floor(original.X), (int)Math.Floor(original.Y)) : (byte)0;
            });
        }

        Area MaskBounds()
        {
            var layer = Wanted();
            RequireMask(layer);
            return doc.Selection ?? backend.MaskTransformBounds(doc, layer);
        }

        switch (command.Name)
        {
            case "particle.import":
            {
                var upload = command.Read<ParticleImport>();
                if (!Format.ValidId(upload.Id) || doc.ParticleCatalog().Any(asset => string.Equals(asset.Id, upload.Id, StringComparison.OrdinalIgnoreCase)) ||
                    doc.ParticleCatalog().Count() >= ParticleAsset.MaxCount)
                    throw new InvalidDataException("Invalid or duplicate particle ID, or the particle library is full.");
                string extension = ParticleAsset.Identify(upload.Data);
                var spritePixels = backend.DecodeImage(upload.Data);
                bool visible = false, transparent = false;
                for (int i = 3; i < spritePixels.Rgba.Length && !(visible && transparent); i += 4)
                {
                    visible |= spritePixels.Rgba[i] != 0;
                    transparent |= spritePixels.Rgba[i] != byte.MaxValue;
                }
                if (!visible || !transparent)
                    throw new InvalidDataException("Choose a particle image with visible content and transparency.");
                var particleAsset = new ParticleAsset(upload.Id, Name(upload.Name), extension, spritePixels.Width, spritePixels.Height) { Data = upload.Data };
                particleAsset.Validate();
                return doc with { Particles = [.. doc.Particles ?? [], particleAsset] };
            }
            case "particle.emitter":
            {
                var settings = command.Read<ParticleEmitterSettings>();
                var particleAsset = settings.Validate(doc);
                return Edit(layer => layer.Kind == LayerKind.ParticleEmitter ? layer with
                { Emitter = settings, Width = particleAsset.Width, Height = particleAsset.Height }
                    : throw new InvalidDataException("Select a particle emitter layer."));
            }
            case "layer.importAudio":
            {
                var input = command.Read<AudioImport>();
                NewId(input.Id);
                if (input.Data is not { } bytes || input.Path is not null) throw new InvalidDataException("Audio data is required.");
                CheckParent(input.Order?.Parent);
                return With(Insert(layers, input.Order?.Parent, input.Order?.Before, new Layer(input.Id, Name(input.Name), LayerKind.Audio)
                { AudioFormat = AudioLayer.Identify(bytes), AudioData = bytes, Width = Math.Min(doc.Width, 2048),
                    Height = Math.Clamp(doc.Height / 2, 1, 1024), Transform = new(0, doc.Height / 4) }));
            }
            case "layer.importVideo":
            {
                var input = command.Read<VideoImport>();
                NewId(input.Id);
                NewId(input.AudioId);
                if (input.Id == input.AudioId) throw new InvalidDataException("The video and audio need separate layer IDs.");
                input.Source.Validate();
                VideoSource.ValidateData(input.Video);
                var format = AudioLayer.Identify(input.Audio);
                double videoScale = Math.Min(1, Math.Min(doc.Width / (double)input.Source.Width, doc.Height / (double)input.Source.Height));
                var video = new Layer(input.Id, Name(input.Name), LayerKind.Video)
                {
                    Width = input.Source.Width, Height = input.Source.Height, Video = input.Source, VideoData = input.Video, VideoAudioId = input.AudioId,
                    Transform = new((doc.Width - input.Source.Width * videoScale) / 2, (doc.Height - input.Source.Height * videoScale) / 2, videoScale, videoScale)
                };
                var soundtrack = new Layer(input.AudioId, Name(input.Name + " Audio"), LayerKind.Audio)
                {
                    AudioFormat = format, AudioData = input.Audio, Width = Math.Min(doc.Width, 2048),
                    Height = Math.Clamp(doc.Height / 2, 1, 1024)
                };
                CheckParent(input.Order?.Parent);
                var placedAudio = Insert(layers, input.Order?.Parent, input.Order?.Before, soundtrack);
                return With(Insert(placedAudio, input.Order?.Parent, input.Order?.Before, video));
            }
            case "audio.replaceSource":
            {
                var bytes = command.Read<byte[]>();
                var format = AudioLayer.Identify(bytes);
                return Edit(layer => layer.Kind == LayerKind.Audio
                    ? layer with { AudioData = bytes, AudioFormat = format }
                    : throw new InvalidDataException("Select an audio layer."));
            }
            case "video.replaceSource":
            {
                var replacement = command.Read<VideoReplacement>();
                replacement.Source.Validate();
                VideoSource.ValidateData(replacement.Data);
                return Edit(layer => layer.Kind == LayerKind.Video ? layer with
                {
                    VideoData = replacement.Data, Video = replacement.Source,
                    Width = replacement.Source.Width, Height = replacement.Source.Height
                } : throw new InvalidDataException("Select a video layer."));
            }
            case "audio.visualizer":
                var visualizer = command.Read<AudioVisualizerEdit>();
                visualizer.Settings.Validate();
                if (visualizer.Time is { } time) Range(time, 0, double.MaxValue);
                return Edit(layer =>
                {
                    if (layer.Kind != LayerKind.Audio) throw new InvalidDataException("Select an audio layer.");
                    var next = layer with { Visualizer = visualizer.Settings, AudioTime = visualizer.Time ?? layer.AudioTime };
                    return visualizer.Settings.Style == AudioVisualizerStyle.RadialVignette &&
                        layer.Visualizer?.Style != AudioVisualizerStyle.RadialVignette
                        ? next with { Width = doc.Width, Height = doc.Height, Transform = new(), Placement = new() }
                        : next;
                });
            case "audio.mix":
            {
                var editMix = command.Read<AudioMixEdit>();
                if (editMix.Mix is null || editMix.Track is < 0 or > 4095)
                    throw new InvalidDataException("Choose valid audio mix settings.");
                editMix.Mix.Validate();
                var changedMix = Edit(layer =>
                {
                    if (layer.Kind != LayerKind.Audio) throw new InvalidDataException("Select an audio layer.");
                    if (editMix.Track is not { } track)
                        return layer with { AudioMix = editMix.Mix with { Mute = false, Solo = false } };
                    var mixes = new Dictionary<int, AudioMix>(layer.AudioTrackMixes ?? []);
                    mixes[track] = editMix.Mix;
                    return layer with { AudioTrackMixes = mixes };
                });
                return editMix.AllKeyframes ? AnimationTimeline.ApplyMixToAllKeys(changedMix, Wanted(), editMix) : changedMix;
            }
            case "timeline.sliceAll":
            {
                var changes = command.Read<Dictionary<string, AudioSample[]>>();
                var updated = doc;
                foreach (var (layerId, slicedSamples) in changes)
                    updated = Apply(updated, Command.Of("audio.samples", slicedSamples, layerId));
                return updated;
            }
            case "audio.samples":
                var samples = command.Read<AudioSample[]>();
                AudioSample.Validate(samples);
                return Edit(layer => layer.Kind is LayerKind.Audio or LayerKind.Video ? layer with { AudioSamples = samples }
                    : throw new InvalidDataException("Select an audio layer."));
            case "audio.clip":
            {
                var clip = command.Read<AudioClip>();
                clip.Validate();
                var targetClipLayer = Wanted();
                var clipDocument = Edit(layer => layer.Kind is LayerKind.Audio or LayerKind.Video ? layer with { AudioClip = clip }
                    : throw new InvalidDataException("Select an audio or video layer."));
                if (targetClipLayer.Kind == LayerKind.Video && clip.OnTimeline && targetClipLayer.AudioClip?.OnTimeline != true &&
                    clipDocument.AllLayers().FirstOrDefault(layer => layer.Id == targetClipLayer.VideoAudioId &&
                        layer.Kind == LayerKind.Audio && layer.AudioClip is null && !layer.Locked) is { } companion)
                    return clipDocument.ReplaceLayer(companion.Id, companion with { AudioClip = clip });
                return clipDocument;
            }
            case "audio.time":
                double audioTime = Range(command.Read<double>(), 0, double.MaxValue);
                return Edit(layer => layer.Kind is LayerKind.Audio or LayerKind.Video ? layer with { AudioTime = Math.Min(audioTime, layer.Video?.Duration ?? double.MaxValue) }
                    : throw new InvalidDataException("Select an audio layer."));
            case "qr.settings":
                var qr = command.Read<QrCodeSettings>();
                qr.Validate();
                return Edit(layer => layer.Kind == LayerKind.QrCode ? layer with { QrCode = qr }
                    : throw new InvalidDataException("Select a QR code layer."));
            case "timeline.trackAdd":
                return AnimationTimeline.AddTrack(doc, command.Target ?? "", command.Read<string>());
            case "timeline.trackRemove":
                return AnimationTimeline.RemoveTrack(doc, command.Read<string>());
            case "timeline.trackAssign":
                return AnimationTimeline.AssignTrack(doc, command.Read<KeyframeTrackAssignment>());
            case "timeline.trackInsert":
            case "timeline.trackDelete":
                return AnimationTimeline.EditTrackKey(doc, command.Read<KeyframeTrackEdit>(), command.Name == "timeline.trackInsert");
            case "timeline.trackInterpolation":
                return AnimationTimeline.CycleInterpolation(doc, command.Read<KeyframeTrackEdit>());
            case "timeline.trackConfigure":
                return AnimationTimeline.ConfigureTrack(doc, command.Target ?? "", command.Read<TimelineSettings>());
            case "timeline.insertKey":
            case "timeline.deleteKey":
                return AnimationTimeline.EditKey(doc, command.Read<int>(), command.Name == "timeline.insertKey");
            case "timeline.duration":
                return AnimationTimeline.Configure(doc, AnimationTimeline.WithDuration(doc.Timeline?.Settings ?? new(),
                    command.Read<double>()), command.KeyFrame ?? KeyFrame);
            case "timeline.configure":
                return AnimationTimeline.Configure(doc, command.Read<TimelineSettings>(), command.KeyFrame ?? KeyFrame);
            case "document.color":
                var colorSettings = command.Read<ColorSettings>();
                return ChangeSettings(doc, new(colorSettings, doc.PixelsPerInch));
            case "document.settings":
                return ChangeSettings(doc, command.Read<DocumentSettingsArgs>());
            case "channel.set":
                var channel = command.Read<ChannelPlane>();
                CheckId(channel.Info.Id);
                Name(channel.Info.Name);
                ChannelSamples.Validate(channel.Width, channel.Height, channel.Depth, channel.Samples);
                var channelList = doc.Channels.ToList();
                int existingChannel = channelList.FindIndex(item => item.Info.Id == channel.Info.Id);
                if (existingChannel < 0) channelList.Add(channel);
                else channelList[existingChannel] = channel;
                return doc with { Channels = channelList.ToArray() };
            case "channel.remove":
                var removeChannel = command.Read<string>();
                return doc.Channels.Any(item => item.Info.Id == removeChannel)
                    ? doc with { Channels = doc.Channels.Where(item => item.Info.Id != removeChannel).ToArray() } : doc;
            case "channel.select":
                var loadChannel = command.Read<string>();
                var selectionPlane = doc.Channels.FirstOrDefault(item => item.Info.Id == loadChannel)
                    ?? throw new InvalidDataException("The channel no longer exists.");
                return SelectPixels(doc, (x, y) =>
                {
                    long sx = (long)x - selectionPlane.Info.X, sy = (long)y - selectionPlane.Info.Y;
                    return sx >= 0 && sy >= 0 && sx < selectionPlane.Width && sy < selectionPlane.Height &&
                        ChannelSamples.Read(selectionPlane.Samples, selectionPlane.Depth, (int)(sy * selectionPlane.Width + sx)) >= .5;
                });
            case "layer.channels":
                var sourceChannels = command.Read<ColorPlanes>();
                var proxy = PixelBuffer.Convert(PixelBuffer.FromNative(sourceChannels), doc.Color);
                return Edit(layer => layer.Kind == LayerKind.Raster
                    ? layer with { SourceChannels = sourceChannels, Pixels = proxy, Width = proxy.Width, Height = proxy.Height, PixelShifts = [] }
                    : throw new InvalidDataException("Select a raster layer for color channels."));
            case "layer.clipping":
                var clippedLayer = Wanted();
                bool clipped = command.Read<bool>();
                var clippingParent = ParentOf(layers, clippedLayer.Id);
                var tier = clippingParent is null ? layers : doc.AllLayers().Single(item => item.Id == clippingParent).Children;
                if (clipped && Array.FindIndex(tier, item => item.Id == clippedLayer.Id) <= 0)
                    throw new InvalidDataException("A clipping layer needs a base layer below it.");
                return Edit(layer => layer.Clipped == clipped ? layer : layer with { Clipped = clipped });
            case "vectorMask.add":
                var vectorMask = command.Read<VectorMask>();
                CheckVectorMask(vectorMask);
                return Edit(layer => layer with { VectorMask = vectorMask });
            case "vectorMask.path":
                var newMaskContours = command.Read<PathContour[]>();
                CheckContours(newMaskContours);
                return Edit(layer => layer.VectorMask is { } currentMask
                    ? layer with { VectorMask = currentMask with { Contours = newMaskContours,
                        Operations = currentMask.Operations is { } operations && operations.Length == newMaskContours.Length ? operations : null } } : layer);
            case "vectorMask.enabled":
                var vectorEnabled = command.Read<bool>();
                return Edit(layer => layer.VectorMask is { } currentMask
                    ? layer with { VectorMask = currentMask with { Enabled = vectorEnabled } } : layer);
            case "vectorMask.remove":
                return Edit(layer => layer with { VectorMask = null });
            case "selection.commitFloating": return doc;
            case "document.selection":
                var selection = command.Args.Deserialize<Area?>(Format.Json);
                return doc with { Selection = selection is { } area ? Clip(area, doc) : null, SelectionMask = null };
            case "selection.all":
                return WithSelection(doc, (new Area(0, 0, doc.Width, doc.Height), null));
            case "selection.invert":
                var fullCanvas = new Area(0, 0, doc.Width, doc.Height);
                if (doc.Selection is null) return WithSelection(doc, (fullCanvas, null));
                if (doc.Selection == fullCanvas && doc.SelectionMask is null) return WithSelection(doc, (null, null));
                return SelectCoverage(doc, (x, y) => (byte)(255 - doc.SelectionAmount(x, y)));
            case "selection.smooth":
            case "selection.feather":
                int radius = command.Read<int>();
                Range(radius, 1, 128);
                return WithSelection(doc, PixelSelection.Filter(doc, radius, command.Name == "selection.feather"));
            case "selection.rectangle":
                var rect = command.Read<RectangleSelection>();
                if (rect.Mode == SelectionMode.Replace && !rect.Ellipse)
                    return WithSelection(doc, (rect.Area.Width > 0 && rect.Area.Height > 0 && Intersects(rect.Area, doc) ? Clip(rect.Area, doc) : null, null));
                return SelectCoverage(doc, (x, y) =>
                {
                    bool hit = Contains(rect.Area, x, y);
                    if (hit && rect.Ellipse)
                    {
                        double dx = (x + .5 - rect.Area.X) * 2 / rect.Area.Width - 1;
                        double dy = (y + .5 - rect.Area.Y) * 2 / rect.Area.Height - 1;
                        hit = dx * dx + dy * dy <= 1;
                    }
                    return PixelSelection.Combine(doc, rect.Mode, hit, x, y);
                });
            case "mask.wand":
            case "selection.wand":
                var wand = command.Read<WandArgs>();
                Range(wand.Tolerance, 0, 255);
                if (!Enum.IsDefined(wand.Mode)) throw new InvalidDataException("Invalid selection mode.");
                var wandLayer = Wanted();
                bool wandMask = command.Name == "mask.wand";
                if (wandMask) RequireMask(wandLayer);
                var region = backend.BucketRegion(doc, wandLayer, new BucketArgs(wand.Point, "#FF000000", wand.Tolerance), false, sampleMask: wandMask);
                return SelectCoverage(doc, (x, y) => PixelSelection.Combine(doc, wand.Mode, region?.Contains(x, y) == true, x, y));
            case "selection.lasso":
                var lasso = command.Read<LassoArgs>();
                return Lasso(doc, lasso);
            case "selection.translate":
                var shift = command.Read<PointD>();
                return TranslateSelection(doc, PixelDelta(shift.X), PixelDelta(shift.Y));
            case "selection.resize":
                return ResizeSelection(doc, command.Read<int>());
            case "selection.colorRange":
                var query = command.Read<ColorSelection>();
                return WithSelection(doc, PixelSelection.ColorRange(backend.Composite(doc), query, doc));
            case "document.orient": return OrientImage(doc, command.Read<OrientationAction>());
            case "document.resizeCanvas":
                var canvas = command.Read<ResizeCanvasArgs>();
                Format.Dimensions(canvas.Width, canvas.Height);
                if (canvas.AnchorX is < 0 or > 2 || canvas.AnchorY is < 0 or > 2)
                    throw new InvalidDataException("Choose a canvas anchor.");
                int sx = (int)((long)(canvas.Width - doc.Width) * canvas.AnchorX / 2);
                int sy = (int)((long)(canvas.Height - doc.Height) * canvas.AnchorY / 2);
                return backend.TrimCanvasPadding(Reframe(doc, canvas.Width, canvas.Height, sx, sy, 1, 1));
            case "document.resizeImage":
                var size = command.Read<ResizeImageArgs>();
                Format.Dimensions(size.Width, size.Height);
                double scaleX = (double)size.Width / doc.Width, scaleY = (double)size.Height / doc.Height;
                return Reframe(doc, size.Width, size.Height, 0, 0, scaleX, scaleY) with
                { PixelsPerInch = Range(size.PixelsPerInch ?? doc.PixelsPerInch, 1, 100000) };
            case "document.chop":
            case "document.crop":
                var chop = Clip(command.Read<Area>(), doc);
                return Reframe(doc, chop.Width, chop.Height, -chop.X, -chop.Y, 1, 1) with { Selection = null, SelectionMask = null };
            case "guide.lock": return doc with { GuidesLocked = command.Read<bool>() };
            case "guide.clear": return doc.Guides.Length == 0 ? doc : doc with { Guides = [] };
            case "guide.set":
                if (doc.GuidesLocked) throw new InvalidDataException("Unlock guides before moving or adding them.");
                var guide = command.Read<Guide>();
                if (!Format.ValidId(guide.Id) || !Enum.IsDefined(guide.Axis) || guide.Position < 0 ||
                    guide.Position > (guide.Axis == GuideAxis.Vertical ? doc.Width : doc.Height))
                    throw new InvalidDataException("The guide must be on a canvas pixel boundary.");
                if (doc.Guides.FirstOrDefault(item => item.Id == guide.Id) == guide) return doc;
                return doc with { Guides = [.. doc.Guides.Where(item => item.Id != guide.Id), guide] };
            case "guide.remove":
                if (doc.GuidesLocked) throw new InvalidDataException("Unlock guides before removing them.");
                var guideId = command.Read<string>();
                return doc.Guides.Any(item => item.Id == guideId)
                    ? doc with { Guides = doc.Guides.Where(item => item.Id != guideId).ToArray() } : doc;
            case "layer.createChop":
                var linked = command.Read<CreateChopArgs>();
                NewId(linked.Id);
                CheckParent(linked.Parent);
                return With(Insert(layers, linked.Parent, linked.Before,
                    WithChopSnapshot(new Layer(linked.Id, Name(linked.Name), LayerKind.Chop), linked.Snapshot)));
            case "layer.rebakeChop":
                var snapshot = command.Read<ChopSnapshotArgs>();
                return Edit(layer => WithChopSnapshot(layer, snapshot));
            case "layer.createPath":
                var path = command.Read<CreatePathArgs>();
                NewId(path.Id);
                CheckContours(path.Contours);
                var (pathParent, pathBefore) = PathDestination(path.Above, path.Parent);
                if (path.Above is null) pathBefore = path.Before;
                var vector = PathLayerForCanvas(new Layer(path.Id, Name(path.Name), LayerKind.Path)
                    { Contours = path.Contours }, pathParent, pathBefore);
                return With(Insert(layers, pathParent, pathBefore, vector));
            case "path.break":
                var cut = command.Read<BreakPathArgs>();
                return Edit(layer =>
                {
                    var contours = cut.VectorMask ? layer.VectorMask?.Contours :
                        layer.Kind == LayerKind.Path ? layer.Contours : null;
                    if (contours is null || cut.Contour < 0 || cut.Contour >= contours.Length ||
                        cut.Node < 0 || cut.Node >= contours[cut.Contour].Nodes.Length)
                        throw new InvalidDataException("Select an existing anchor point to break the path.");
                    var contour = contours[cut.Contour];
                    var before = contour.Nodes[..cut.Node];
                    var after = contour.Nodes[(cut.Node + 1)..];
                    PathNode[][] pieces = contour.Closed ? [[.. after, .. before]] : [before, after];
                    PathContour[] updated = [.. contours[..cut.Contour],
                        .. pieces.Where(nodes => nodes.Length != 0).Select(nodes => new PathContour(nodes)),
                        .. contours[(cut.Contour + 1)..]];
                    CheckContours(updated);
                    return cut.VectorMask ? layer with { VectorMask = layer.VectorMask! with { Contours = updated, Operations = null } } :
                        layer with { Contours = updated };
                });
            case "layer.createShape":
                var vectorShape = command.Read<VectorShapeArgs>();
                var created = Apply(doc, Command.Of("layer.create", new LayerArgs(vectorShape.Id, vectorShape.Name, LayerKind.Path, Parent: vectorShape.Parent, Before: vectorShape.Before)));
                var shapeContour = new PathContour(vectorShape.Points.Select(point => new PathNode(point)).ToArray(), vectorShape.Closed);
                var pathShape = Apply(created, Command.Of("layer.path", new[] { shapeContour }, vectorShape.Id));
                return Apply(pathShape, Command.Of("effect.add", new Effect("shape-style",
                    vectorShape.Closed ? EffectKind.PathFill : EffectKind.Stroke, A: 1, Ink: vectorShape.Color,
                    Alignment: StrokeAlignment.Center), vectorShape.Id));
            case "layer.path":
                var contours = command.Read<PathContour[]>();
                CheckContours(contours);
                return Edit(layer => layer.Kind == LayerKind.Path ? layer with { Contours = contours }
                    : throw new InvalidDataException("Select a Path layer."));
            case "selection.toPaths":
                var conversion = command.Read<SelectionPathsArgs>();
                var (conversionGroup, beforePath) = PathDestination(conversion.Above, conversion.Parent);
                var regions = SelectionContours.Trace(doc);
                var result = layers;
                for (int index = 0; index < regions.Length; index++)
                {
                    var convertedId = $"{conversion.IdPrefix}-{index + 1}";
                    NewId(convertedId);
                    CheckContours(regions[index]);
                    var extracted = PathLayerForCanvas(new Layer(convertedId, $"Path {index + 1}", LayerKind.Path)
                        { Contours = regions[index] }, conversionGroup, beforePath);
                    result = Insert(result, conversionGroup, beforePath, extracted);
                }
                return ReferenceEquals(result, layers) ? doc : With(result);
            case "puppet.create":
            {
                var args = command.Read<PuppetCreate>();
                NewId(args.Id);
                CheckParent(args.Parent);
                return With(Insert(layers, args.Parent, args.Before, new Layer(args.Id, Name(args.Name), LayerKind.Group) { Puppet = new() }));
            }
            case "puppet.wrap":
            {
                var args = command.Read<PuppetWrap>();
                var art = Wanted();
                NewId(args.Id);
                EnsureEditable(layers, art.Id);
                EnsureEditable(layers, args.GroupId);
                var rigGroup = doc.AllLayers().FirstOrDefault(item => item.Id == args.GroupId && item.Puppet is not null)
                    ?? throw new InvalidDataException("Select a puppet group.");
                if (art.Kind is LayerKind.Group or LayerKind.Fill or LayerKind.Effect || art.Layout is not null)
                    throw new InvalidDataException("Select raster, shape, path, text, or CHOP artwork.");
                var previousParent = backend.ParentCoordinates(doc, art);
                var part = new Layer(args.Id, Name(args.Name ?? art.Name), LayerKind.Group)
                {
                    PuppetPart = new(ActiveVariant: art.Id), Children = [art with { Visible = true }],
                    Visible = art.Visible, PassThrough = true
                };
                var staged = Update(Remove(layers, art.Id), rigGroup.Id, item => item with { Children = [.. item.Children, part] });
                var groupInverse = backend.ParentCoordinates(doc with { Layers = staged }, part).Inverse();
                var pivot = args.CanvasPivot is { } point ? groupInverse.Map(point.X, point.Y) : default;
                return With(Update(staged, part.Id, item => item with
                {
                    PuppetPart = item.PuppetPart! with
                    {
                        Binding = previousParent.Then(groupInverse),
                        Pivot = new(pivot.X, pivot.Y), Attachment = new(pivot.X, pivot.Y)
                    }
                }));
            }
            case "puppet.variant":
            {
                var part = Wanted();
                EnsureEditable(layers, part.Id);
                var artworkId = command.Read<string>();
                if (part.PuppetPart is not { } joint || !part.Children.Any(item => item.Id == artworkId))
                    throw new InvalidDataException("Choose artwork from this puppet part.");
                return Edit(item => PuppetRig.ActivateVariant(item, artworkId));
            }
            case "puppet.addVariant":
            {
                var part = Wanted();
                EnsureEditable(layers, part.Id);
                var artworkId = command.Read<string>();
                var art = doc.AllLayers().FirstOrDefault(item => item.Id == artworkId);
                if (part.PuppetPart is not { } joint || art is null ||
                    art.Kind is LayerKind.Group or LayerKind.Fill or LayerKind.Effect || art.Layout is not null || part.Children.Any(item => item.Id == artworkId))
                    throw new InvalidDataException("Choose artwork for this puppet part.");
                EnsureEditable(layers, art.Id);
                return With(Update(Remove(layers, art.Id), part.Id, item =>
                    PuppetRig.ActivateVariant(item with { Children = [.. item.Children, art] }, art.Id)));
            }
            case "puppet.options":
            {
                var rigOptions = command.Read<PuppetOptions>();
                if (!Enum.IsDefined(rigOptions.Mode)) throw new InvalidDataException("Unknown puppet mode.");
                return Edit(item => item.Puppet is { } rigGroup ? item with { Puppet = rigGroup with
                { Mode = rigOptions.Mode, ShowRig = rigOptions.ShowRig } } : throw new InvalidDataException("Select a puppet group."));
            }
            case "puppet.mesh":
            {
                var mesh = command.Args.Deserialize<PuppetMesh>(Format.Json);
                mesh?.Validate();
                return Edit(layer => layer.PuppetPart is { } joint && layer.Children.Any(art => art.Id == joint.ActiveVariant && art.Kind == LayerKind.Raster)
                    ? layer with { PuppetPart = joint with { Mesh = mesh } }
                    : throw new InvalidDataException("Select a puppet part whose active artwork is raster."));
            }
            case "puppet.ik":
            {
                var request = command.Read<PuppetIkArgs>();
                var part = Wanted();
                EnsureEditable(layers, part.Id);
                if (part.PuppetPart is null) throw new InvalidDataException("Select a puppet joint.");
                foreach (double value in new[] { request.Anchor.X, request.Anchor.Y, request.Target.X, request.Target.Y })
                    Range(value, -1_000_000, 1_000_000);
                var rig = doc.AllLayers().Single(item => item.Puppet is not null && item.Children.Any(child => child.Id == part.Id));
                var parentInverse = backend.ParentCoordinates(doc, part).Inverse();
                var goal = parentInverse.Map(request.Target.X, request.Target.Y);
                var solved = PuppetKinematics.Solve(rig, part.Id, request.Anchor, goal);
                return ReferenceEquals(rig, solved) ? doc : With(Update(layers, rig.Id, _ => solved));
            }
            case "puppet.joint":
            case "puppet.configure":
            case "puppet.reparent":
            {
                var layer = Wanted();
                EnsureEditable(layers, layer.Id);
                var part = layer.PuppetPart ?? throw new InvalidDataException("Select a puppet part.");
                var rigGroup = doc.AllLayers().Single(item => item.Puppet is not null && item.Children.Any(child => child.Id == layer.Id));
                var next = part;
                if (command.Name == "puppet.joint")
                    next = part with { Local = PuppetRig.Constrain(part, command.Read<PuppetJoint>(), honorLocks: true) };
                else if (command.Name == "puppet.configure")
                {
                    var args = command.Read<PuppetPart>();
                    next = part with { Pivot = args.Pivot, Attachment = args.Attachment, Minimum = args.Minimum, Maximum = args.Maximum,
                        LockPosition = args.LockPosition, LockRotation = args.LockRotation, LockScale = args.LockScale };
                    PuppetRig.Validate(next);
                    // Change pivot coordinates without moving the existing artwork.
                    var before = part.Joint.Matrix(part.Pivot, part.Attachment);
                    var after = next.Joint.Matrix(next.Pivot, part.Attachment);
                    var compensation = after.Map(part.Pivot.X, part.Pivot.Y);
                    var previous = before.Map(part.Pivot.X, part.Pivot.Y);
                    next = next with { Local = PuppetRig.Constrain(next, next.Joint with { Position = new(
                        next.Joint.Position.X + previous.X - compensation.X,
                        next.Joint.Position.Y + previous.Y - compensation.Y) }, honorLocks: false) };
                }
                else
                {
                    var parent = command.Read<PuppetReparent>().ParentId;
                    var matrices = PuppetRig.Matrices(rigGroup);
                    if (parent is not null && !matrices.ContainsKey(parent))
                        throw new InvalidDataException("The parent joint must belong to the same puppet.");
                    next = PuppetRig.Rebind(part, parent, matrices[layer.Id],
                        parent is null ? Projective.Identity : matrices[parent]);
                }
                return Edit(item => item with { PuppetPart = next });
            }
            case "puppet.pose":
            {
                var args = command.Read<PuppetPoseAction>();
                return Edit(item =>
                {
                    var rigGroup = item.Puppet ?? throw new InvalidDataException("Select a puppet group.");
                    var poses = new Dictionary<string, PuppetPose>(rigGroup.Poses ?? [], StringComparer.OrdinalIgnoreCase);
                    string name = args.Name ?? "";
                    if (args.Action == "setRest") return item with { Puppet = rigGroup with { Rest = PuppetRig.Capture(item) } };
                    if (args.Action == "reset")
                    {
                        var rest = rigGroup.Rest ?? new PuppetPose(item.Children.Select(part =>
                            new PuppetPosePart(part.Id, new(), part.Children.FirstOrDefault()?.Id, true, 1)).ToArray());
                        return PuppetRig.Restore(item, rest, args.PartId);
                    }
                    if (args.Action == "save") poses[Name(name)] = PuppetRig.Capture(item);
                    else
                    {
                        if (!poses.TryGetValue(name, out var pose)) throw new InvalidDataException("Choose a saved pose.");
                        switch (args.Action)
                        {
                            case "recall": return PuppetRig.Restore(item, pose, null);
                            case "delete": poses.Remove(name); break;
                            case "duplicate":
                            case "rename":
                                if (!poses.TryAdd(Name(args.Destination ?? ""), pose)) throw new InvalidDataException("That pose name is already used.");
                                if (args.Action == "rename") poses.Remove(name);
                                break;
                            default: throw new InvalidDataException("Unknown pose action.");
                        }
                    }
                    return item with { Puppet = rigGroup with { Poses = poses } };
                });
            }
            case "layout.createGroup":
            case "layout.createObject":
                var layout = command.Read<LayoutLayerArgs>();
                NewId(layout.Id);
                CheckParent(layout.Parent);
                var layoutLayer = new Layer(layout.Id, Name(layout.Name),
                    command.Name == "layout.createGroup" ? LayerKind.Group : LayerKind.Rectangle) { Layout = layout.Settings };
                return With(Insert(layers, layout.Parent, layout.Before, ConfigureLayout(layoutLayer, layout.Settings, layout.Parent)));
            case "layout.line":
                var endpoints = command.Read<LayoutLineArgs>();
                return Edit(layer =>
                {
                    if (!layer.IsLayoutObject || layer.Layout!.Shape != LayoutShape.Line)
                        throw new InvalidDataException("Select a layout line.");
                    var group = LayoutParent(ParentOf(layers, layer.Id));
                    double dx = endpoints.End.X - endpoints.Start.X, dy = endpoints.End.Y - endpoints.Start.Y;
                    double length = Math.Sqrt(dx * dx + dy * dy);
                    Range(length, 1, Format.MaxDimension);
                    int w = (int)Math.Ceiling(length);
                    int h = Math.Min(layer.Height, Math.Max(1, (int)Math.Floor(Math.Min(group.Width, group.Height) / 5d)));
                    double angle = Math.Atan2(dy, dx);
                    double pixelsPerUnit = LayoutGeometry.PixelsPerUnit(group, layer.Layout);
                    var line = layer with { Width = w, Height = h,
                        Layout = layer.Layout with { Width = length / pixelsPerUnit, Height = h / pixelsPerUnit } };
                    LayoutGeometry.ValidateBuffer(line);
                    return LayoutGeometry.FitObject(group, line,
                        new(endpoints.Start.X + Math.Sin(angle) * h / 2, endpoints.Start.Y - Math.Cos(angle) * h / 2,
                            length / w, 1, angle * 180 / Math.PI));
                });
            case "layout.crop":
            {
                var room = Wanted();
                if (!room.IsLayoutGroup) throw new InvalidDataException("Select a layout group.");
                var p = room.Placement;
                var roomMatrix = room.ActiveTransform.NativeMatrix().Then(new Projective(p.ScaleX, 0, p.X, 0, p.ScaleY, p.Y))
                    .Then(room.ActiveTransform.Warp ?? Projective.Identity).Then(room.ImagePlacement ?? Projective.Identity);
                if (ParentOf(layers, room.Id) is not null) throw new InvalidDataException("Crop requires a top-level layout.");
                var cropStroke = room.Layout!.StrokeWidth;
                var corners = new[] { roomMatrix.Map(-cropStroke, -cropStroke), roomMatrix.Map(room.Width + cropStroke, -cropStroke),
                    roomMatrix.Map(-cropStroke, room.Height + cropStroke), roomMatrix.Map(room.Width + cropStroke, room.Height + cropStroke) };
                int left = (int)Math.Floor(corners.Min(point => point.X)), top = (int)Math.Floor(corners.Min(point => point.Y));
                int width = (int)Math.Ceiling(corners.Max(point => point.X)) - left;
                int height = (int)Math.Ceiling(corners.Max(point => point.Y)) - top;
                Format.Dimensions(width, height);
                return Reframe(doc, width, height, -left, -top, 1, 1) with { Selection = null, SelectionMask = null };
            }
            case "layout.update":
                var options = command.Read<LayoutSettings>();
                return Edit(layer => ConfigureLayout(layer, options, ParentOf(layers, layer.Id)));
            case "layer.create":
                var create = command.Read<LayerArgs>();
                if (create.Kind is LayerKind.Audio or LayerKind.Video) throw new InvalidDataException("Use a media import command to add an audio or video layer.");
                NewId(create.Id);
                CheckParent(create.Parent);
                CheckTransform(create.Transform ?? new());
                if (create.EmitterSeed < 0) throw new InvalidDataException("Use a nonnegative particle seed.");
                if (!Enum.IsDefined(create.Kind) || create.Kind == LayerKind.Chop) throw new InvalidDataException("Unknown layer type.");
                Format.Color(create.Color);
                Range(create.CornerRadius, 0, Format.MaxDimension);
                Format.Dimensions(create.Width, create.Height);
                Range(create.Size, 1, 512);
                Range(create.TextBend, -1, 1);
                RichText.Check(create.Typography);
                if (create.Text is null || string.IsNullOrWhiteSpace(create.Font)) throw new InvalidDataException("Invalid text settings.");
                var createdLayer = new Layer(create.Id, create.Kind == LayerKind.Text && create.Name == "Text"
                    ? TextLayerTitle(create.Typography?.PlainText ?? create.Text) : Name(create.Name), create.Kind)
                {
                    Transform = create.Transform ?? new(), Text = create.Typography?.PlainText ?? create.Text, Typography = create.Typography,
                    Font = create.Font, Size = create.Size, TextBend = create.TextBend, Color = create.Color, CornerRadius = create.CornerRadius,
                    Emitter = create.Kind == LayerKind.ParticleEmitter ? ParticleEmitterSettings.Create(create.EmitterSeed) : null,
                    QrCode = create.Kind == LayerKind.QrCode ? new QrCodeSettings() : null,
                    Width = create.Kind == LayerKind.ParticleEmitter ? ParticleAsset.Raindrop.Width :
                        create.Kind == LayerKind.QrCode ? Math.Max(256, create.Width) :
                        create.Kind is LayerKind.Raster or LayerKind.Fill ? doc.Width : create.Width,
                    Height = create.Kind == LayerKind.ParticleEmitter ? ParticleAsset.Raindrop.Height :
                        create.Kind == LayerKind.QrCode ? Math.Max(256, create.Width) :
                        create.Kind is LayerKind.Raster or LayerKind.Fill ? doc.Height : create.Height
                };
                var createdDocument = With(Insert(layers, create.Parent, create.Before, createdLayer));
                if (create.CanvasAlignedText && create.Kind == LayerKind.Text && create.Parent is not null)
                {
                    var textLocation = createdLayer.Transform;
                    var grid = new Projective(1, 0, textLocation.X, 0, 1, textLocation.Y);
                    var local = grid.Then(backend.ParentCoordinates(createdDocument, createdLayer).Inverse());
                    return createdDocument.ReplaceLayer(createdLayer.Id, createdLayer with
                    { Transform = textLocation with { X = 0, Y = 0 }, RasterGrid = local });
                }
                return createdDocument;
            case "layer.importImage":
                var genericImport = command.Read<ImageImportArgs>();
                NewId(genericImport.Id);
                CheckParent(genericImport.Parent);
                var asset = ReadImage(genericImport);
                return With(Insert(layers, genericImport.Parent, null, new(genericImport.Id, Name(genericImport.Name), LayerKind.Raster)
                    { Pixels = asset, Width = asset.Width, Height = asset.Height }));
            case "layer.importPng":
                var import = command.Read<ImportArgs>();
                NewId(import.Id);
                CheckParent(import.Parent);
                if ((import.Png is null) == (import.Path is null))
                    throw new InvalidDataException("Import requires either embedded PNG bytes or a PNG file path.");
                var png = import.Png ?? File.ReadAllBytes(import.Path!);
                return With(Insert(layers, import.Parent, null, new(import.Id, Name(import.Name), LayerKind.Raster)
                    { Pixels = backend.DecodePng(png) }));
            case "mask.contentAwareFill":
            case "layer.contentAwareFill":
                var contentFill = command.Read<ContentAwareFillArgs>();
                NewId(contentFill.Id);
                if (doc.Selection is not { } contentBounds || (long)contentBounds.Width * contentBounds.Height > ContentAwareFill.MaxTargetPixels)
                    throw new InvalidDataException($"Select an area with bounds of at most {ContentAwareFill.MaxTargetPixels:N0} pixels to fill.");
                var fillAnchor = Wanted();
                if (command.Name == "mask.contentAwareFill")
                {
                    EnsureEditable(layers, fillAnchor.Id);
                    RequireMask(fillAnchor);
                    var sampleDocument = doc with { Selection = null, SelectionMask = null };
                    var maskSource = backend.CopyMaskPixels(sampleDocument, fillAnchor);
                    var maskFill = ContentAwareFill.Synthesize(doc, maskSource.Pixels, contentFill);
                    return Edit(layer => PaintMask(layer, sampleDocument,
                        new(maskFill.X, maskFill.Y, maskFill.Pixels.Width, maskFill.Pixels.Height),
                        (x, y) => PixelBuffer.Get(maskFill.Pixels, (y - maskFill.Y) * maskFill.Pixels.Width + x - maskFill.X)));
                }
                var (fillParent, fillBefore) = PathDestination(fillAnchor.Id, null);
                var filled = ContentAwareFill.Synthesize(doc, backend.Composite(doc), contentFill);
                var generated = new Layer(contentFill.Id, "Content-Aware Fill", LayerKind.Raster)
                {
                    Pixels = PixelBuffer.Convert(filled.Pixels, doc.Color), Width = filled.Pixels.Width, Height = filled.Pixels.Height
                };
                var output = With(Insert(layers, fillParent, fillBefore, generated));
                var placement = new Projective(1, 0, filled.X, 0, 1, filled.Y);
                if (fillParent is not null) placement = placement.Then(backend.ParentCoordinates(output, generated).Inverse());
                return output.ReplaceLayer(generated.Id, generated with { RasterGrid = placement });
            case "layer.pastePixels":
                var paste = command.Read<PastePixelsArgs>();
                NewId(paste.Id);
                CheckParent(paste.Parent);
                if (paste.Path is not null && (paste.Png is { Length: > 0 } || paste.Native is not null))
                    throw new InvalidDataException("Paste requires either a path or embedded pixels.");
                var pasteSource = paste.Native is { } nativePaste ? PixelBuffer.FromNative(nativePaste) :
                    paste.Path is { } pastePath ? backend.DecodeImage(File.ReadAllBytes(pastePath)) :
                    backend.DecodePng(paste.Png ?? throw new InvalidDataException("Paste requires an image."));
                var pastedPixels = PixelBuffer.Convert(pasteSource, doc.Color);
                var pasteLayer = new Layer(paste.Id, Name(paste.Name), LayerKind.Raster)
                    { Pixels = pastedPixels, Width = pastedPixels.Width, Height = pastedPixels.Height };
                var pastedDoc = With(Insert(layers, paste.Parent, null, pasteLayer));
                var location = backend.ToParentSpace(pastedDoc, pasteLayer, new Projective(1, 0, paste.X, 0, 1, paste.Y));
                if (paste.Parent is not null)
                {
                    // Clipboard coordinates are in the document grid, including inside transformed groups.
                    var parentMatrix = backend.ParentCoordinates(pastedDoc, pasteLayer);
                    location = new Projective(1, 0, paste.X, 0, 1, paste.Y).Then(parentMatrix.Inverse());
                }
                return pastedDoc.ReplaceLayer(pasteLayer.Id, pasteLayer with { RasterGrid = location });
            case "layers.move":
            case "layers.delete":
            case "layers.duplicate":
                var batch = command.Read<LayerBatch>();
                var ids = batch.Ids.ToHashSet();
                if (ids.Count == 0 || ids.Count != batch.Ids.Length ||
                    !ids.IsSubsetOf(doc.AllLayers().Select(item => item.Id)))
                    throw new InvalidDataException("Select valid layers.");
                IEnumerable<Layer> Roots(Layer[] items)
                {
                    foreach (var item in items)
                        if (ids.Contains(item.Id)) yield return item;
                        else foreach (var child in Roots(item.Children)) yield return child;
                }
                var roots = Roots(layers).ToArray();
                var updatedBatch = doc;
                if (command.Name == "layers.move")
                {
                    var dropOrder = batch.Order ?? throw new InvalidDataException("Choose a destination.");
                    CheckParent(dropOrder.Parent);
                    foreach (var root in roots)
                    {
                        EnsureEditable(layers, root.Id);
                        if (new Document("", 1, 1) { Layers = [root] }.AllLayers().Any(item =>
                            item.Id == dropOrder.Parent || item.Id == dropOrder.Before)) return doc;
                    }
                    foreach (var root in roots)
                        updatedBatch = DetachMovedClipping(updatedBatch, force: true, movedLayer: root);
                    var detached = updatedBatch.AllLayers().ToDictionary(layer => layer.Id);
                    var moved = updatedBatch.Layers;
                    foreach (var root in roots) moved = Remove(moved, root.Id);
                    foreach (var root in roots) moved = Insert(moved, dropOrder.Parent, dropOrder.Before, detached[root.Id]);
                    return With(moved);
                }
                if (command.Name == "layers.delete")
                {
                    RequireEditableSubtree(layers, roots);
                    foreach (var root in roots) updatedBatch = Apply(updatedBatch, Command.Of("layer.delete", 0, root.Id));
                    return updatedBatch;
                }
                if (batch.CopyIds?.Length != roots.Length) throw new InvalidDataException("Missing copy IDs.");
                for (int index = 0; index < roots.Length; index++)
                    updatedBatch = Apply(updatedBatch, Command.Of("layer.duplicate", batch.CopyIds[index], roots[index].Id));
                return updatedBatch;
            case "layer.delete":
                var deleted = Wanted();
                RequireEditableSubtree(layers, [deleted]);
                var retained = Remove(layers, deleted.Id);
                var owner = doc.AllLayers().FirstOrDefault(item => item.Children.Any(child => child.Id == deleted.Id));
                if (deleted.PuppetPart is { } removedJoint && owner?.Puppet is not null)
                {
                    var matrices = PuppetRig.Matrices(owner);
                    var parent = removedJoint.ParentId is { } jointParentId ? matrices[jointParentId] : Projective.Identity;
                    retained = Update(retained, owner.Id, item => item with { Children = item.Children.Select(child =>
                        child.PuppetPart is { } joint && joint.ParentId == deleted.Id ? child with
                        { PuppetPart = PuppetRig.Rebind(joint, removedJoint.ParentId, matrices[child.Id], parent) } : child).ToArray() });
                }
                else if (owner?.PuppetPart is { } ownerJoint && ownerJoint.ActiveVariant == deleted.Id)
                    retained = Update(retained, owner.Id, item => PuppetRig.ActivateVariant(item, item.Children.FirstOrDefault()?.Id));
                return With(retained);
            case "layer.duplicate":
                var source = Wanted();
                var duplicateId = command.Read<string>();
                int suffix = 0;
                var copyIds = new Dictionary<string, string>();
                Layer Copy(Layer item, string id)
                {
                    NewId(id);
                    copyIds.Add(item.Id, id);
                    return item with { Id = id, Children = item.Children.Select(child => Copy(child, $"{duplicateId}-{++suffix}")).ToArray() };
                }
                var duplicateParent = ParentOf(layers, source.Id);
                CheckParent(duplicateParent);
                return With(Insert(layers, duplicateParent, source.Id, PuppetRig.Remap(Copy(source, duplicateId), copyIds) with { Name = source.Name + " (copy)" }));
            case "layer.dataObjects":
                var dataObjects = command.Read<LayerDataObject[]>();
                LayerDataObject.Check(dataObjects);
                return Edit(layer => layer with { DataObjects = dataObjects.Length == 0 ? null : dataObjects });
            case "layer.rename":
                var renamed = Name(command.Read<string>());
                return Edit(layer => layer with { Name = renamed,
                    Layout = layer.IsLayoutObject ? layer.Layout! with { Label = renamed } : layer.Layout });
            case "layer.visibility": return Edit(layer => layer with { Visible = command.Read<bool>() }, false);
            case "layer.lock":
                CheckParent(ParentOf(layers, Wanted().Id));
                return Edit(layer => layer with { Locked = command.Read<bool>() }, false);
            case "layer.opacity": return Edit(layer => layer with { Opacity = Range(command.Read<double>(), 0, 1) });
            case "layer.passThrough":
                var passThrough = command.Read<bool>();
                return Edit(layer => layer.Kind == LayerKind.Group ? layer with { PassThrough = passThrough } :
                    throw new InvalidDataException("Pass-through blending is available for groups."));
            case "layer.fillOpacity":
                return Edit(layer => layer with { FillOpacity = Range(command.Read<double>(), 0, 1) });
            case "layer.blend":
                var blend = command.Read<Blend>();
                if (!Enum.IsDefined(blend)) throw new InvalidDataException("Unknown blend mode.");
                return Edit(layer => layer with { Blend = blend });
            case "layer.transformsEnabled":
                return Edit(layer => layer with { TransformsEnabled = command.Read<bool>() });
            case "layers.moveContent":
            {
                var moveContent = command.Read<ContentMove>();
                var targets = LayerContentMove.Roots(doc, moveContent.Ids);
                foreach (var layer in targets)
                {
                    EnsureEditable(layers, layer.Id);
                    if (!LayerContentMove.Supports(layer)) throw new InvalidDataException("Select layers with movable content.");
                }
                var moved = doc;
                foreach (var layer in targets)
                    moved = Apply(moved, Command.Of("layer.moveContent", moveContent.Delta, layer.Id));
                return moved;
            }
            case "layer.moveContent":
                var contentDelta = command.Read<PointD>();
                Range(contentDelta.X, -1_000_000, 1_000_000);
                Range(contentDelta.Y, -1_000_000, 1_000_000);
                if (contentDelta == default) return doc;
                return DetachMovedClipping(Edit(layer =>
                {
                    if (layer.PuppetPart is { } puppetPart)
                    {
                        if (puppetPart.LockPosition) return layer;
                        var parent = PuppetParentCoordinates(layer, puppetPart);
                        var local = parent.Then(PuppetRig.Translation(contentDelta.X, contentDelta.Y)).Then(parent.Inverse());
                        return layer with { PuppetPart = puppetPart with { Local = puppetPart.Joint with
                        { Position = new(puppetPart.Joint.Position.X + local.C, puppetPart.Joint.Position.Y + local.F) } } };
                    }
                    if (layer.IsLayoutObject)
                    {
                        var local = backend.ToParentSpace(doc, layer, PuppetRig.Translation(contentDelta.X, contentDelta.Y));
                        return LayoutGeometry.FitObject(LayoutParent(ParentOf(layers, layer.Id)), layer,
                            layer.Transform with { X = layer.Transform.X + local.C, Y = layer.Transform.Y + local.F });
                    }
                    if (layer.Kind == LayerKind.Group)
                    {
                        var local = backend.ToParentSpace(doc, layer, new Projective(1, 0, contentDelta.X, 0, 1, contentDelta.Y));
                        if (layer.Puppet is not null && layer.TransformsEnabled && layer.Placement == new Placement() &&
                            layer.Transform.Warp is null && !layer.Effects.Any(effect => effect.Enabled && effect.Kind == EffectKind.Transform))
                            return layer with { Transform = layer.Transform with { X = layer.Transform.X + local.C, Y = layer.Transform.Y + local.F } };
                        return layer.TranslatePlacement(new(local.C / layer.Placement.ScaleX, local.F / layer.Placement.ScaleY));
                    }
                    if (layer.Layout is not null || !LayerContentMove.Supports(layer))
                        throw new InvalidDataException("Select a layer with movable content.");
                    if (layer.IsGeneratedArtwork || layer.Kind == LayerKind.Text)
                    {
                        var local = backend.ToParentSpace(doc, layer, PuppetRig.Translation(contentDelta.X, contentDelta.Y));
                        return layer.TranslatePlacement(new(local.C / layer.Placement.ScaleX, local.F / layer.Placement.ScaleY));
                    }
                    RequireEditableSubtree(layers, [layer]);
                    return backend.MoveLayerContent(doc, layer, contentDelta);
                }));
            case "layers.align":
            {
                var alignmentBatch = command.Read<LayerAlignmentBatch>();
                var aligned = doc;
                foreach (var target in LayerContentMove.Roots(doc, alignmentBatch.Ids))
                    aligned = Apply(aligned, Command.Of("layer.align", alignmentBatch.Alignment, target.Id));
                return aligned;
            }
            case "layer.align":
            {
                var alignment = command.Read<LayerAlignment>();
                if (!Enum.IsDefined(alignment)) throw new InvalidDataException("Choose a layer alignment.");
                var layer = Wanted();
                EnsureEditable(layers, layer.Id);
                if (!LayerContentMove.Supports(layer)) throw new InvalidDataException("Select a movable layer.");
                if (backend.RenderedLayerBounds(doc, layer.Id) is not { } bounds) return doc;
                var viewport = doc.Selection ?? new Area(0, 0, doc.Width, doc.Height);
                var delta = alignment switch
                {
                    LayerAlignment.Left => new PointD(viewport.X - bounds.X, 0),
                    LayerAlignment.Center => new PointD(viewport.X - bounds.X + (viewport.Width - bounds.Width) / 2d, 0),
                    LayerAlignment.Right => new PointD(viewport.X - bounds.X + viewport.Width - bounds.Width, 0),
                    LayerAlignment.Top => new PointD(0, viewport.Y - bounds.Y),
                    LayerAlignment.Middle => new PointD(0, viewport.Y - bounds.Y + (viewport.Height - bounds.Height) / 2d),
                    _ => new PointD(0, viewport.Y - bounds.Y + viewport.Height - bounds.Height)
                };
                if (delta == default) return doc;
                if (layer.IsLayoutObject || layer.PuppetPart is not null)
                    return Apply(doc, Command.Of("layer.moveContent", delta, layer.Id));
                var local = backend.ToParentSpace(doc, layer, PuppetRig.Translation(delta.X, delta.Y));
                return DetachMovedClipping(Edit(item => item.TranslatePlacement(new(local.C / item.Placement.ScaleX, local.F / item.Placement.ScaleY))));
            }
            case "layer.move":
                if (Wanted().Kind is LayerKind.Effect or LayerKind.Fill) throw new InvalidDataException("This layer type cannot be moved.");
                var movement = command.Read<PointD>();
                Range(movement.X, -1000000, 1000000);
                Range(movement.Y, -1000000, 1000000);
                if (movement == default) return doc;
                return DetachMovedClipping(Edit(layer =>
                {
                    if (layer.IsLayoutObject)
                        return LayoutGeometry.FitObject(LayoutParent(ParentOf(layers, layer.Id)), layer,
                            layer.Transform with { X = layer.Transform.X + movement.X, Y = layer.Transform.Y + movement.Y });
                    return layer.TranslatePlacement(movement);
                }));
            case "layer.pasteTransformAll":
            {
                var pasteKeyTransform = command with { Name = "layer.pasteTransform", KeyFrame = null };
                if (doc.Timeline is not { } timeline) return Apply(doc, pasteKeyTransform);
                if (timeline.Tracks?.FirstOrDefault(track => track.LayerIds.Contains(command.Target ?? "")) is { } assigned)
                {
                    var trackFrames = Enumerable.Range(0, assigned.KeyFrames.Length).Select(i =>
                    {
                        int frame = AnimationTimeline.KeyPosition(assigned.Settings, i);
                        var materialized = AnimationTimeline.AtEditingFrame(doc, AnimationTimeline.KeyAt(timeline.Settings, frame), frame);
                        var selected = assigned.LayerIds.ToHashSet();
                        return new TimelineKeyFrame(AnimationTimeline.Capture(Apply(materialized, pasteKeyTransform)).Layers
                            .Where(state => selected.Contains(state.Id)).ToArray());
                    }).ToArray();
                    return doc with { Timeline = timeline with
                    {
                        Tracks = timeline.Tracks.Select(track => track.Id == assigned.Id ? track with { KeyFrames = trackFrames } : track).ToArray()
                    }};
                }
                var frames = Enumerable.Range(0, timeline.KeyFrames.Length).Select(i =>
                    AnimationTimeline.Capture(Apply(AnimationTimeline.AtKeyFrame(doc, i), pasteKeyTransform))).ToArray();
                return doc with { Timeline = timeline with { KeyFrames = frames } };
            }
            case "automatrix.set":
                var links = command.Read<AutoMatrixLink[]>();
                AutoMatrix.Validate(links);
                var priorLinks = doc.AutoMatrixLinks.ToHashSet();
                foreach (var link in links.Where(link => !priorLinks.Contains(link)))
                {
                    bool Exists(AutoProperty endpoint, bool source) => doc.AllLayers().FirstOrDefault(layer => layer.Id == endpoint.LayerId)
                        is { } layer && (AutoMatrix.Options(layer, source, includePlacement: true).Any(option => option.Property == endpoint) ||
                            !source && endpoint.EffectId is null && endpoint.Path is "Transform.ScaleX" or "Transform.ScaleY");
                    if (!Exists(link.Target, false) || !Exists(link.Source, true))
                        throw new InvalidDataException("Choose an existing source and target property.");
                }
                return doc with { AutoMatrixLinks = links };
            case "layer.pasteTransform":
            case "layer.pasteMirroredTransform":
            {
                var clipboard = command.Read<TransformClipboard>();
                return Edit(layer =>
                {
                    if (!clipboard.CanPasteTo(layer))
                        throw new InvalidDataException("Paste puppet joint transforms onto puppet parts, or layer transforms onto compatible layers.");
                    var copied = command.Name == "layer.pasteMirroredTransform" ? clipboard.Mirrored(layer, doc) : clipboard;
                    if (layer.PuppetPart is { } part)
                    {
                        var requested = copied.Joint!;
                        var joint = PuppetRig.Constrain(part, requested, honorLocks: true);
                        if (joint != requested || part.LockPosition || part.LockRotation || part.LockScale)
                            joint = joint with { Affine = part.Joint.Affine };
                        var updated = part with { Local = joint };
                        PuppetRig.Validate(updated);
                        return layer with { PuppetPart = updated };
                    }

                    var transform = copied.Transform!;
                    var placement = copied.Placement!;
                    CheckTransform(transform);
                    CheckTransform(new Transform(placement.X, placement.Y, placement.ScaleX, placement.ScaleY));
                    if (layer.IsLayoutGroup)
                    {
                        var combined = transform.NativeMatrix()
                            .Then(new Projective(placement.ScaleX, 0, placement.X, 0, placement.ScaleY, placement.Y))
                            .Then(transform.Warp ?? Projective.Identity);
                        double x = Math.Sqrt(combined.A * combined.A + combined.D * combined.D);
                        double y = Math.Sqrt(combined.B * combined.B + combined.E * combined.E);
                        if (Math.Abs(x - y) > 1e-6 || Math.Abs(combined.A * combined.B + combined.D * combined.E) > 1e-6 ||
                            Math.Abs(combined.G) + Math.Abs(combined.H) > 1e-8)
                            throw new InvalidDataException("Layout scaling must preserve proportions.");
                    }
                    if (layer.IsLayoutObject)
                    {
                        if (placement != new Placement() || transform.Warp is not null)
                            throw new InvalidDataException("Layout objects require a local position, scale and rotation.");
                        return LayoutGeometry.FitObject(LayoutParent(ParentOf(layers, layer.Id)), layer, transform);
                    }
                    return layer with { Transform = transform, Placement = placement };
                });
            }
            case "layer.transform":
                var transform = command.Read<Transform>();
                CheckTransform(transform);
                if (Wanted().IsLayoutGroup && Math.Abs(Math.Abs(transform.ScaleX) - Math.Abs(transform.ScaleY)) > 1e-8)
                    throw new InvalidDataException("Layout scaling must preserve proportions.");
                return Edit(layer => layer.IsLayoutObject
                    ? LayoutGeometry.FitObject(LayoutParent(ParentOf(layers, layer.Id)), layer, transform)
                    : layer.Kind is LayerKind.Effect or LayerKind.Fill
                        ? throw new InvalidDataException("This layer type does not have transforms.") : layer with { Transform = transform });
            case "layer.text":
                var text = command.Read<TextArgs>();
                Format.Color(text.Color);
                Range(text.Size, 1, 512);
                Range(text.Bend, -1, 1);
                RichText.Check(text.Typography);
                if (text.Text is null || string.IsNullOrWhiteSpace(text.Font)) throw new InvalidDataException("Invalid text settings.");
                return Edit(layer => layer.Kind == LayerKind.Text ? layer with
                    { Name = layer.Name == "Text" || layer.Name == TextLayerTitle(layer.Text)
                            ? TextLayerTitle(text.Typography?.PlainText ?? text.Text) : layer.Name,
                        Text = text.Typography?.PlainText ?? text.Text, Typography = text.Typography, Font = text.Font, Size = text.Size, Color = text.Color, TextBend = text.Bend,
                        Pixels = text == new TextArgs(layer.Text, layer.Font, layer.Size, layer.Color, layer.TextBend) ? layer.Pixels : null }
                    : throw new InvalidDataException("Select a text layer."));
            case "layer.fill":
                var fillColor = command.Read<string>();
                Format.Color(fillColor);
                return Edit(layer => layer.Kind == LayerKind.Fill ? layer with { Color = fillColor }
                    : throw new InvalidDataException("Select a fill layer."));
            case "layer.shape":
                var shape = command.Read<ShapeArgs>();
                Format.Color(shape.Color);
                if (shape.CornerRadius is { } cornerRadius) Range(cornerRadius, 0, Format.MaxDimension);
                Format.Dimensions(shape.Width, shape.Height);
                return Edit(layer => layer.Kind is LayerKind.Rectangle or LayerKind.Ellipse ? layer with
                    { Width = shape.Width, Height = shape.Height, Color = shape.Color, CornerRadius = shape.CornerRadius ?? layer.CornerRadius }
                    : throw new InvalidDataException("Select a shape layer."));
            case "layer.scale":
                var scale = command.Read<ScaleArgs>();
                Range(scale.X, .001, 1000);
                Range(scale.Y, .001, 1000);
                if (scale.AnchorX is < 0 or > 2 || scale.AnchorY is < 0 or > 2)
                    throw new InvalidDataException("Choose a transform anchor.");
                var scaleArea = (Wanted().Kind is LayerKind.Chop or LayerKind.Path or LayerKind.Text ? null : doc.Selection)
                    ?? new Area(0, 0, doc.Width, doc.Height);
                return ApplySpatial(Projective.Anchored(scale.X, scale.Y,
                    scaleArea.X + scaleArea.Width * scale.AnchorX / 2d, scaleArea.Y + scaleArea.Height * scale.AnchorY / 2d));
            case "layer.flip":
                bool horizontal = command.Read<FlipArgs>().Horizontal;
                var flipArea = (Wanted().Kind is LayerKind.Chop or LayerKind.Path or LayerKind.Text ? null : doc.Selection)
                    ?? new Area(0, 0, doc.Width, doc.Height);
                return ApplySpatial(Projective.Anchored(horizontal ? -1 : 1, horizontal ? 1 : -1,
                        flipArea.X + flipArea.Width / 2d, flipArea.Y + flipArea.Height / 2d));
            case "mask.warp":
                var maskWarp = command.Read<WarpArgs>();
                return WarpMask(maskWarp.Source, Projective.FromQuad(maskWarp.Source, maskWarp.Corners), maskWarp.Antialias);
            case "mask.move":
                var maskDelta = command.Read<PointD>();
                Range(maskDelta.X, -1_000_000, 1_000_000);
                Range(maskDelta.Y, -1_000_000, 1_000_000);
                if (maskDelta == default) return doc;
                return DetachMovedClipping(WarpMask(MaskBounds(), PuppetRig.Translation(maskDelta.X, maskDelta.Y)));
            case "mask.flip":
                var maskBox = MaskBounds();
                bool flipMaskX = command.Read<FlipArgs>().Horizontal;
                return WarpMask(maskBox, Projective.Anchored(flipMaskX ? -1 : 1, flipMaskX ? 1 : -1,
                    maskBox.X + maskBox.Width / 2d, maskBox.Y + maskBox.Height / 2d));
            case "mask.align":
                var maskAlignment = command.Read<LayerAlignment>();
                if (!Enum.IsDefined(maskAlignment)) throw new InvalidDataException("Choose a mask alignment.");
                var alignedLayer = Wanted();
                RequireMask(alignedLayer);
                var alignmentMaskBounds = backend.MaskTransformBounds(doc, alignedLayer);
                var maskViewport = doc.Selection ?? new Area(0, 0, doc.Width, doc.Height);
                var maskOffset = maskAlignment switch
                {
                    LayerAlignment.Left => new PointD(maskViewport.X - alignmentMaskBounds.X, 0),
                    LayerAlignment.Center => new PointD(maskViewport.X + (maskViewport.Width - alignmentMaskBounds.Width) / 2d - alignmentMaskBounds.X, 0),
                    LayerAlignment.Right => new PointD(maskViewport.X + maskViewport.Width - alignmentMaskBounds.Width - alignmentMaskBounds.X, 0),
                    LayerAlignment.Top => new PointD(0, maskViewport.Y - alignmentMaskBounds.Y),
                    LayerAlignment.Middle => new PointD(0, maskViewport.Y + (maskViewport.Height - alignmentMaskBounds.Height) / 2d - alignmentMaskBounds.Y),
                    _ => new PointD(0, maskViewport.Y + maskViewport.Height - alignmentMaskBounds.Height - alignmentMaskBounds.Y)
                };
                if (maskOffset == default) return doc;
                return DetachMovedClipping(Edit(layer => SetPaintedMask(layer, backend.TransformMask(doc with { Selection = null, SelectionMask = null },
                    layer, alignmentMaskBounds, PuppetRig.Translation(maskOffset.X, maskOffset.Y), antialias: false))));
            case "mask.curves":
            case "layer.curves":
            {
                var curves = command.Read<CurvesArgs>();
                var map = curves.Curve();
                if (command.Name == "mask.curves")
                {
                    if (curves.Channel != LevelsChannel.Rgb) throw new InvalidDataException("Raster masks have one grayscale channel.");
                    return Edit(layer =>
                    {
                        RequireMask(layer);
                        return SetPaintedMask(layer, backend.AdjustMask(doc, layer, map));
                    });
                }
                return Edit(layer => layer.Kind == LayerKind.Raster ? backend.AdjustCurve(doc, layer, curves.Channel, map)
                    : throw new InvalidDataException("Select a raster layer to adjust Curves."));
            }
            case "mask.levels":
            case "layer.levels":
                var levels = command.Read<LevelsArgs>();
                levels.Validate();
                if (levels == new LevelsArgs(Channel: levels.Channel)) return doc;
                if (command.Name == "mask.levels")
                {
                    if (levels.Channel != LevelsChannel.Rgb) throw new InvalidDataException("Raster masks have one grayscale channel.");
                    return Edit(layer =>
                    {
                        RequireMask(layer);
                        return SetPaintedMask(layer, backend.AdjustMask(doc, layer, levels.Curve()));
                    });
                }
                return Edit(layer => layer.Kind == LayerKind.Raster ? backend.AdjustLevels(doc, layer, levels)
                    : throw new InvalidDataException("Select a raster layer to adjust Levels."));
            case "layer.filter":
            {
                var adjustment = command.Read<Effect>();
                if (adjustment.Kind is not (EffectKind.BrightnessContrast or EffectKind.HueSaturation or EffectKind.Opacity or EffectKind.Burn or EffectKind.Dodge))
                    throw new InvalidDataException("Choose an image adjustment.");
                CheckEffect(adjustment);
                return Edit(layer => layer.Kind == LayerKind.Raster ? backend.FilterRaster(doc, layer, adjustment)
                    : throw new InvalidDataException("Select a raster layer to adjust its pixels."));
            }
            case "mask.filter":
                var maskFilter = command.Read<Effect>().NormalizeNoise();
                if (maskFilter.Kind is not (EffectKind.BrightnessContrast or EffectKind.HueSaturation or EffectKind.Opacity or
                    EffectKind.Grayscale or EffectKind.Burn or EffectKind.Dodge or EffectKind.BitCrush or
                    EffectKind.GaussianBlur or EffectKind.MotionBlur or EffectKind.Noise or EffectKind.Sharpen))
                    throw new InvalidDataException("Choose a raster mask adjustment.");
                CheckEffect(maskFilter);
                return Edit(layer =>
                {
                    RequireMask(layer);
                    return SetPaintedMask(layer, backend.FilterMask(doc, layer, maskFilter));
                });
            case "layers.warp":
            {
                var batchWarp = command.Read<LayerWarpBatch>();
                var targets = LayerContentMove.Roots(doc, batchWarp.Ids);
                foreach (var target in targets)
                {
                    EnsureEditable(layers, target.Id);
                    if (!TransformClipboard.Supports(target))
                        throw new InvalidDataException("Select layers with editable transforms.");
                }
                // The shared transform acts on whole layers. Keep the pixel selection and individual pivots intact.
                var transformed = doc with { Selection = null, SelectionMask = null };
                var sharedWarp = batchWarp.Warp with { SavePivot = false, CanvasPivot = null };
                foreach (var target in targets)
                    transformed = Apply(transformed, Command.Of("layer.warp", sharedWarp, target.Id));
                return transformed with { Selection = doc.Selection, SelectionMask = doc.SelectionMask };
            }
            case "layer.warpPixels":
            {
                var target = Wanted();
                EnsureEditable(layers, target.Id);
                var args = command.Read<WarpArgs>();
                var matrix = Projective.FromQuad(args.Source, args.Corners);
                if (target.IsGeneratedArtwork || target.Kind is LayerKind.Text or LayerKind.Group) return ApplySpatial(matrix);
                if (target.Layout is not null || target.Kind is LayerKind.Effect or LayerKind.Fill)
                    throw new InvalidDataException("This layer cannot be transformed as pixels.");
                if (matrix == Projective.Identity) return doc;
                var working = doc;
                if (target.Kind != LayerKind.Raster)
                {
                    if (doc.Selection is not null) throw new InvalidDataException("Select a raster layer to transform selected pixels.");
                    RequireEditableSubtree(layers, [target]);
                    var raster = backend.RasterizeLayer(doc, target with { Opacity = 1, Blend = Blend.Normal,
                        Effects = target.Effects.Where(effect => effect.Kind != EffectKind.BlendMode).ToArray() });
                    target = new Layer(target.Id, target.Name, LayerKind.Raster)
                    {
                        Pixels = raster.Pixels, RasterX = raster.X, RasterY = raster.Y, Width = raster.Pixels.Width,
                        Height = raster.Pixels.Height, Opacity = target.Opacity, Visible = target.Visible,
                        Blend = CommandEngine.EffectiveBlend(target), Clipped = target.Clipped
                    };
                    working = doc.ReplaceLayer(target.Id, target);
                }
                var editable = backend.PrepareRasterEditing(working, target, compact: true);
                working = working.ReplaceLayer(target.Id, editable);
                if (doc.Selection is { } rasterSelection)
                    return TransformSelected(working, editable, rasterSelection, matrix, args.Antialias);
                working = working with { Selection = args.Source, SelectionMask = null };
                var transformed = backend.TransformPixels(working, editable, args.Source, matrix, args.Antialias);
                return transformed?.Shift is null ? doc : doc.ReplaceLayer(target.Id, editable with
                {
                    Pixels = transformed.Pixels, RasterX = transformed.X, RasterY = transformed.Y, PixelShifts = []
                });
            }
            case "layer.warp":
                var warp = command.Read<WarpArgs>();
                if (warp.Kind is not (SpatialKind.FreeTransform or SpatialKind.Scale or SpatialKind.Rotate or SpatialKind.Skew))
                    throw new InvalidDataException("Unknown transform.");
                return ApplySpatial(Projective.FromQuad(warp.Source, warp.Corners));
            case "layer.resetTransform":
                return Edit(layer => layer with { Transform = new Transform() });
            case "mask.gradient":
            case "layer.gradient":
                var gradient = command.Read<GradientArgs>();
                Format.Color(gradient.StartColor);
                Format.Color(gradient.EndColor);
                GradientRamp.Validate(GradientRamp.Stops(gradient.StartColor, gradient.EndColor, gradient.Stops));
                static bool Finite(PointD point) => double.IsFinite(point.X) && double.IsFinite(point.Y) &&
                    Math.Abs(point.X) <= 1_000_000 && Math.Abs(point.Y) <= 1_000_000;
                if (!Finite(gradient.Start) || !Finite(gradient.End) || gradient.Start == gradient.End)
                    throw new InvalidDataException("Drag between two points to set the gradient direction.");
                if (command.Name == "mask.gradient")
                {
                    var sample = GradientRamp.Sampler(GradientRamp.Stops(gradient.StartColor, gradient.EndColor, gradient.Stops));
                    double dx = gradient.End.X - gradient.Start.X, dy = gradient.End.Y - gradient.Start.Y;
                    return Edit(layer => PaintMask(layer, doc, doc.Selection ?? new(0, 0, doc.Width, doc.Height), (x, y) =>
                        sample(((x - gradient.Start.X) * dx + (y - gradient.Start.Y) * dy) / (dx * dx + dy * dy))));
                }
                return Edit(layer => layer.Kind == LayerKind.Raster
                    ? ApplyPatch(layer, backend.PaintGradient(doc, layer, doc.Selection ?? new(0, 0, doc.Width, doc.Height), gradient))
                    : throw new InvalidDataException("Select a raster layer to apply a gradient."));
            case "layer.clouds":
            {
                var clouds = command.Read<CloudsArgs>();
                clouds.Validate();
                return Edit(layer => layer.Kind == LayerKind.Raster
                    ? ApplyPatch(layer, backend.PaintClouds(doc, layer, doc.Selection ?? new(0, 0, doc.Width, doc.Height), clouds))
                    : throw new InvalidDataException("Select a raster layer to render clouds."));
            }
            case "mask.knead":
            case "layer.knead":
            {
                var args = command.Read<KneadArgs>();
                args.Validate();
                var layer = Wanted();
                EnsureEditable(layers, layer.Id);
                if (command.Name == "mask.knead")
                {
                    RequireMask(layer);
                    return Edit(item => SetPaintedMask(item, backend.KneadMask(doc, item, args)));
                }
                if (layer.Kind != LayerKind.Raster) throw new InvalidDataException("Select a raster layer to Knead.");
                var editable = backend.PrepareRasterEditing(doc, layer);
                var working = doc.ReplaceLayer(layer.Id, editable);
                var deformation = backend.KneadPixels(working, editable, args);
                return deformation is null ? doc : doc.ReplaceLayer(layer.Id, ApplyPatch(editable, deformation));
            }
            case "mask.bucket":
            case "layer.bucket":
                var bucket = command.Read<BucketArgs>();
                Range(bucket.Tolerance, 0, 255);
                uint bucketColor = Format.Color(bucket.Color);
                return Edit(layer =>
                {
                    if (command.Name == "mask.bucket")
                    {
                        RequireMask(layer);
                        if (backend.BucketRegion(doc, layer, bucket, sampleMask: true) is not { } maskRegion) return layer;
                        var ink = PixelValue.FromArgb(bucketColor);
                        return PaintMask(layer, doc, maskRegion.Bounds, (x, y) => maskRegion.Contains(x, y) ? ink : default);
                    }
                    if (layer.Kind != LayerKind.Raster) throw new InvalidDataException("Select a raster layer for the paint bucket.");
                    var editable = backend.PrepareRasterEditing(doc, layer);
                    var working = With(Update(layers, layer.Id, _ => editable));
                    if (backend.BucketRegion(working, editable, bucket, sealMatchingEdges: true) is not { } region) return layer;
                    return ApplyInk(working, editable, region.Bounds, region.Contains, bucketColor);
                });
            case "mask.clearSelection":
                return doc.Selection is { } clearMaskArea
                    ? Edit(layer => PaintMask(layer, doc, clearMaskArea, (_, _) => new(0, 0, 0, 1))) : doc;
            case "mask.fill":
                var maskInk = PixelValue.FromArgb(Format.Color(command.Read<string>()));
                return Edit(layer => PaintMask(layer, doc, doc.Selection ?? new(0, 0, doc.Width, doc.Height), (_, _) => maskInk));
            case "mask.shape":
                var maskShape = command.Read<MaskShapeArgs>();
                Format.Color(maskShape.Color);
                Range(maskShape.Radius, 0, Format.MaxDimension);
                if (!Enum.IsDefined(maskShape.Kind) ||
                    maskShape.Kind is RasterMaskShape.Line or RasterMaskShape.Polygon &&
                    (maskShape.Points is not { Length: >= 2 and <= 2048 } || maskShape.Points.Any(point => !Finite(point))))
                    throw new InvalidDataException("Invalid mask shape.");
                return Edit(layer =>
                {
                    RequireMask(layer);
                    return SetPaintedMask(layer, backend.PaintMaskShape(doc, layer, maskShape));
                });
            case "mask.pasteImage":
                var stamp = command.Read<MaskImageArgs>();
                var image = backend.DecodePng(stamp.Png);
                return Edit(layer => PaintMask(layer, doc, new(stamp.X, stamp.Y, image.Width, image.Height),
                    (x, y) => PixelBuffer.Get(image, (y - stamp.Y) * image.Width + x - stamp.X)));
            case "layer.fillPixels":
                var fillInk = Format.Color(command.Read<string>());
                var fillBounds = new Area(0, 0, doc.Width, doc.Height);
                return Edit(layer => ApplyInk(doc with { SelectionMask = null }, layer, fillBounds, (_, _) => true, fillInk));
            case "layer.crushSelection":
                int block = (int)Range(command.Read<int>(), 1, 512);
                return Edit(layer => doc.Selection is not null && layer.Kind == LayerKind.Raster
                    ? backend.CrushSelection(doc, layer, block)
                    : throw new InvalidDataException("Select pixels on a raster layer."));
            case "mask.strokeSelection":
            case "layer.strokeSelection":
                var outline = command.Read<OutlineArgs>();
                uint strokeInk = Format.Color(outline.Color);
                int thickness = (int)Range(outline.Thickness, 1, 16384);
                if (!Enum.IsDefined(outline.Alignment)) throw new InvalidDataException("Invalid stroke alignment.");
                bool strokeMask = command.Name == "mask.strokeSelection";
                if (doc.Selection is null)
                {
                    if (strokeMask) throw new InvalidDataException("Select an area to outline on the mask.");
                    return Edit(layer => layer.Kind == LayerKind.Raster ? backend.BakeStroke(layer, outline)
                        : throw new InvalidDataException("Select a raster layer to stroke pixels."));
                }
                int outside = outline.Alignment switch { StrokeAlignment.Outside => thickness, StrokeAlignment.Center => thickness / 2, _ => 0 };
                int inside = thickness - outside;
                var outer = ResizeSelection(doc, outside);
                var inner = ResizeSelection(doc, -inside);
                if (strokeMask)
                {
                    var maskStrokeInk = PixelValue.FromArgb(strokeInk);
                    return outer.Selection is { } maskOutlineBounds
                        ? Edit(layer => PaintMask(layer, doc with { Selection = null, SelectionMask = null }, maskOutlineBounds,
                            (x, y) => outer.Selected(x, y) && !inner.Selected(x, y) ? maskStrokeInk : default))
                        : doc;
                }
                return outer.Selection is { } outlineBounds
                    ? Edit(layer => ApplyInk(doc with { SelectionMask = null }, layer, outlineBounds, (x, y) => outer.Selected(x, y) && !inner.Selected(x, y), strokeInk))
                    : doc;
            case "layer.invertPixels":
                return Edit(layer => layer.Kind == LayerKind.Raster ? backend.InvertPixels(doc, layer)
                    : throw new InvalidDataException("Select a raster layer to invert its pixels."));
            case "mask.invert":
                return Edit(layer => layer.Mask is not null ? layer with { Mask = backend.InvertMask(doc, layer) }
                    : throw new InvalidDataException("Select a raster mask to invert."));
            case "vectorMask.invert":
                if (doc.Selection is not null) throw new InvalidDataException("Pixel selections can invert part of a raster mask. Deselect to invert a vector mask.");
                return Edit(layer => layer.VectorMask is { } vector ? layer with { VectorMask = vector with { Inverted = !vector.Inverted } }
                    : throw new InvalidDataException("Select a vector mask to invert."));
            case "layer.clearSelection":
            case "layer.moveSelection":
                bool movingSelection = command.Name == "layer.moveSelection";
                if (!movingSelection && doc.Selection is null) return doc;
                if (movingSelection)
                {
                    var displacement = command.Read<PointD>();
                    int dx = PixelDelta(displacement.X), dy = PixelDelta(displacement.Y);
                    if (dx == 0 && dy == 0) return doc;
                    var floating = doc.Floating;
                    if (floating is null)
                    {
                        if (doc.Selection is not { } floatingArea) return doc;
                        var target = Wanted();
                        EnsureEditable(layers, target.Id);
                        if (target.Kind != LayerKind.Raster || target.Pixels is null) return doc;
                        var (bounds, contentOutline) = backend.SelectedContentCoverage(doc, target, floatingArea);
                        if (bounds is not { } content) return doc;
                        var mask = content == floatingArea ? doc.SelectionMask : doc.SelectionMask is { } sourceMask
                            ? PixelSelection.CreateCoverage(content, sourceMask.Amount).Mask : null;
                        floating = new FloatingPixels(target.Id, content, mask, 0, 0, contentOutline);
                    }
                    else if (floating.LayerId != command.Target) throw new InvalidDataException("Commit the floating pixels before moving another layer.");
                    var floatingSource = doc with { Selection = floating.Source, SelectionMask = floating.Outline };
                    var shiftedPixels = TranslateSelection(floatingSource, checked(floating.X + dx), checked(floating.Y + dy)) with
                    { Floating = floating with { X = checked(floating.X + dx), Y = checked(floating.Y + dy) } };
                    return doc.Floating is null ? DetachMovedClipping(shiftedPixels, force: true) : shiftedPixels;
                }
                var selectedLayer = Wanted();
                EnsureEditable(layers, selectedLayer.Id);
                if (selectedLayer.Kind != LayerKind.Raster || selectedLayer.Pixels is null) return doc;
                var edited = backend.ClearSelection(doc, selectedLayer);
                if (edited.Shift is not { } pixelEdit) return doc;
                return Edit(layer => layer with { PixelShifts = [.. layer.PixelShifts, pixelEdit] });
            case "mask.add":
                return Edit(layer => layer.Mask is not null ? layer : layer with
                {
                    Mask = doc.Selection is { } selectedMaskArea
                        ? backend.PaintMaskArea(doc, layer with { Mask = new AlphaMask(1, 1, [0], Outside: 0) },
                            selectedMaskArea, (_, _) => new PixelValue(1, 1, 1, 1))
                        : new AlphaMask(doc.Width, doc.Height, Enumerable.Repeat((byte)255, doc.Width * doc.Height).ToArray())
                });
            case "mask.remove": return Edit(layer => layer with { Mask = null, MaskEnabled = true });
            case "mask.enable": return Edit(layer => layer with { MaskEnabled = command.Read<bool>() });
            case "mask.paste":
                var pasted = command.Read<AlphaMask>();
                Format.Dimensions(pasted.Width, pasted.Height);
                if (pasted.Alpha?.Length != pasted.Width * pasted.Height) throw new InvalidDataException("Invalid mask data.");
                return Edit(layer => layer with { Mask = pasted, MaskEnabled = true });
            case "layer.mergeDown":
                var upper = Wanted();
                string? downParent = ParentOf(layers, upper.Id);
                var siblingsToMerge = downParent is null ? layers : doc.AllLayers().Single(item => item.Id == downParent).Children;
                int upperIndex = Array.FindIndex(siblingsToMerge, item => item.Id == upper.Id);
                if (upperIndex < 1) throw new InvalidDataException("There is no layer underneath in the same group.");
                var lower = siblingsToMerge[upperIndex - 1];
                RequireEditableSubtree(layers, [upper, lower]);
                if (lower.Kind == LayerKind.Effect)
                    throw new InvalidDataException("Select a layer above a layer with drawable content.");
                var compositeGroup = new Layer(upper.Id, upper.Name, LayerKind.Group) { Children = [lower, upper] };
                var merged = backend.RasterizeLayer(doc, compositeGroup);
                var mergedLayer = new Layer(lower.Id, lower.Name, LayerKind.Raster)
                {
                    Pixels = merged.Pixels, RasterX = merged.X, RasterY = merged.Y,
                    Width = merged.Pixels.Width, Height = merged.Pixels.Height, Clipped = lower.Clipped
                };
                return With(ReplaceItems(layers, downParent, [lower, upper], [mergedLayer]));
            case "layer.bakeNew":
            {
                var bakeNew = command.Read<BakeNewArgs>();
                NewId(bakeNew.Id);
                var bakedIds = bakeNew.Layers?.ToHashSet(StringComparer.Ordinal);
                if (bakedIds is null || bakedIds.Count == 0 || bakedIds.Count != bakeNew.Layers!.Length ||
                    !bakedIds.IsSubsetOf(doc.AllLayers().Select(layer => layer.Id)))
                    throw new InvalidDataException("Select valid layers to bake.");
                if (bakedIds.Select(id => ParentOf(layers, id)).Distinct().Skip(1).Any())
                {
                    Layer[] Isolate(Layer[] tier)
                    {
                        var result = new List<Layer>();
                        foreach (var layer in tier)
                        {
                            if (bakedIds.Contains(layer.Id))
                            {
                                if (layer.Kind == LayerKind.Effect) throw new InvalidDataException("Bake the containing group to include effect layers.");
                                RequireEditableSubtree(layers, [layer]);
                                result.Add(layer);
                            }
                            else
                            {
                                var children = Isolate(layer.Children);
                                if (children.Length > 0) result.Add(layer with { Children = children, Layout = null });
                            }
                        }
                        return result.ToArray();
                    }
                    var isolated = Isolate(layers);
                    var composite = backend.Composite(doc with { Layers = isolated });
                    var joined = new Layer(bakeNew.Id, "Baked Layers", LayerKind.Raster)
                        { Pixels = composite, Width = composite.Width, Height = composite.Height };
                    return With(Insert(layers, null, NextSibling(layers, isolated[^1].Id), joined));
                }
                var sources = Siblings(layers, bakeNew.Layers, out var bakeParent);
                RequireEditableSubtree(layers, sources);
                if (sources.Any(layer => layer.Kind == LayerKind.Effect))
                    throw new InvalidDataException("Bake the containing group to include effect layers.");
                var bakeSource = new Layer(sources[0].Id, sources.Length == 1 ? sources[0].Name : "Baked Layers", LayerKind.Group)
                    { Children = sources };
                if (bakeParent is not null && doc.AllLayers().First(layer => layer.Id == bakeParent) is { IsLayoutGroup: true } roomParent)
                {
                    var withoutBackground = roomParent with { Layout = null, Children = sources };
                    var layoutOutput = backend.RasterizeLayer(doc, withoutBackground);
                    return With(Insert(layers, ParentOf(layers, roomParent.Id), NextSibling(layers, roomParent.Id), BakedCopy(layoutOutput)));
                }
                var bakedCopy = backend.RasterizeLayer(doc, bakeSource);
                return With(Insert(layers, bakeParent, NextSibling(layers, sources[^1].Id), BakedCopy(bakedCopy)));

                Layer BakedCopy(RasterEdit raster) => new(bakeNew.Id, bakeSource.Name + " (baked)", LayerKind.Raster)
                    { Pixels = raster.Pixels, RasterX = raster.X, RasterY = raster.Y, Width = raster.Pixels.Width, Height = raster.Pixels.Height };
            }
            case "layer.bake":
            case "mask.bake":
                return Edit(layer =>
                {
                    if (layer.Kind == LayerKind.Effect) throw new InvalidDataException("Bake the containing group to apply this effect layer.");
                    bool maskOnly = command.Name == "mask.bake";
                    if (maskOnly && layer.Mask is null) return layer;
                    RequireEditableSubtree(layers, [layer]);
                    var activeBlend = layer.TransformsEnabled ? EffectiveBlend(layer) : layer.Blend;
                    var source = layer with
                    {
                        Opacity = 1, Blend = Blend.Normal, Visible = true,
                        MaskEnabled = maskOnly || layer.MaskEnabled,
                        Effects = layer.Effects.Where(effect => effect.Kind != EffectKind.BlendMode).ToArray()
                    };
                    var baked = backend.RasterizeLayer(doc, source);
                    return new Layer(layer.Id, layer.Name, LayerKind.Raster)
                    {
                        Pixels = baked.Pixels, RasterX = baked.X, RasterY = baked.Y, Visible = layer.Visible,
                        Opacity = layer.Opacity, Blend = activeBlend, Clipped = layer.Clipped, Width = baked.Pixels.Width, Height = baked.Pixels.Height
                    };
                });
            case "mask.paintStroke":
            case "mask.maskerStroke":
            case "layer.paintStroke":
                var stroke = command.Read<StrokeArgs>();
                if (!Enum.IsDefined(stroke.Tone) || stroke.Tone != TonalStroke.None && (stroke.Erase || command.Name == "mask.maskerStroke"))
                    throw new InvalidDataException("Choose a valid burn or dodge stroke.");
                Range(stroke.Size, 1, 2048);
                Range(stroke.Hardness, 0, 1);
                Range(stroke.Opacity, 0, 1);
                Format.Color(stroke.Color);
                if (stroke.Points is not { Length: > 0 and <= 100000 } ||
                    stroke.Points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
                    throw new InvalidDataException("Invalid stroke points.");
                if (command.Name == "mask.maskerStroke")
                    return Edit(layer =>
                    {
                        var masked = layer with { Mask = layer.Mask ?? new AlphaMask(doc.Width, doc.Height,
                            Enumerable.Repeat((byte)255, doc.Width * doc.Height).ToArray()), MaskEnabled = true };
                        return masked with { Mask = backend.PaintMask(doc, masked, stroke with { Erase = false }) };
                    });
                if (command.Name == "mask.paintStroke")
                    return Edit(layer => layer.Mask is not null ? layer with { Mask = backend.PaintMask(doc, layer, stroke) }
                        : throw new InvalidDataException("Add a mask before painting it."));
                return Edit(layer => layer.Kind == LayerKind.Raster
                    ? PaintRaster(doc, layer, stroke)
                    : throw new InvalidDataException("Select a raster layer to paint."));
            case "layer.reorder":
                var moving = Wanted();
                var order = command.Read<ReorderArgs>();
                EnsureEditable(layers, moving.Id);
                CheckParent(order.Parent);
                if (moving.Id == order.Before && ParentOf(layers, moving.Id) == order.Parent) return doc;
                if (order.Parent == moving.Id || new Document("", 1, 1) { Layers = moving.Children }.AllLayers()
                    .Any(child => child.Id == order.Parent)) return doc;
                var released = DetachMovedClipping(doc, force: true);
                var movingLayer = released.AllLayers().First(item => item.Id == moving.Id);
                return With(Insert(Remove(released.Layers, moving.Id), order.Parent, order.Before, movingLayer));
            case "layer.group":
                var group = command.Read<GroupArgs>();
                NewId(group.Id);
                if (group.Anchor is null)
                {
                    var items = Siblings(layers, group.Layers, out var parent);
                    foreach (var item in items) EnsureEditable(layers, item.Id);
                    var grouped = new Layer(group.Id, Name(group.Name), LayerKind.Group) { Children = items };
                    return With(ReplaceItems(layers, parent, items, [grouped]));
                }
                return With(GroupAtAnchor(doc, group));
            case "layer.ungroup":
                var ungroup = Wanted();
                EnsureEditable(layers, ungroup.Id);
                if (ungroup.Kind != LayerKind.Group || ungroup.Transform != new Transform() ||
                    ungroup.Mask is not null || !ungroup.Visible || ungroup.Opacity != 1 || ungroup.Effects.Length != 0 || ungroup.Blend != Blend.Normal)
                    throw new InvalidDataException("Ungroup requires a visible group with default transform, opacity and blend and no effects.");
                return With(ReplaceItems(layers, ParentOf(layers, ungroup.Id), [ungroup], ungroup.Children));
            case "layer.merge":
                var merge = command.Read<MergeArgs>();
                NewId(merge.Id);
                var selected = Siblings(layers, merge.Layers, out var mergeParent);
                RequireEditableSubtree(layers, selected);
                var siblings = mergeParent is null ? layers : doc.AllLayers().Single(layer => layer.Id == mergeParent).Children;
                var indexes = selected.Select(item => Array.IndexOf(siblings, item)).Order().ToArray();
                if (indexes.Length < 2 || indexes[^1] - indexes[0] + 1 != indexes.Length)
                    throw new InvalidDataException("Select at least two adjacent sibling layers to merge.");
                return With(ReplaceItems(layers, mergeParent, selected, [new(merge.Id, Name(merge.Name), LayerKind.Raster)
                    { Pixels = backend.CompositeForStorage(doc with { Layers = selected }) }]));
            case "document.flatten":
                var flat = command.Read<string>();
                NewId(flat);
                RequireEditableSubtree(layers, layers);
                return With([new(flat, "Flattened", LayerKind.Raster) { Pixels = backend.CompositeForStorage(doc) }]);
            case "document.lighting":
            {
                var light = command.Read<GlobalLightingArgs>();
                if (!Enum.IsDefined(light.Kind)) throw new InvalidDataException("Unknown global light type.");
                Range(light.Altitude, 0, 90);
                if (light.Point is { } point)
                {
                    Range(point.X, 0, 1);
                    Range(point.Y, 0, 1);
                }
                return SetLight(doc, light.Angle) with { Lighting = new(light.Kind, light.Altitude, light.Point) };
            }
            case "document.globalLight":
                return SetLight(doc, command.Read<double>());
            case "effect.paste":
            {
                var incoming = command.Read<Effect[]>();
                var target = Wanted();
                EnsureEditable(layers, target.Id);
                var compatible = incoming.Select(effect => effect.NormalizeNoise()).Where(effect => SupportsEffect(target, effect.Kind)).ToArray();
                if (compatible.Length == 0) return doc;
                var used = target.Effects.Select(effect => effect.Id).ToHashSet(StringComparer.Ordinal);
                int index = 0;
                var pastedEffects = compatible.Select(effect =>
                {
                    string effectId;
                    do { effectId = $"pasted-effect-{++index}"; } while (!used.Add(effectId));
                    var copy = effect with
                    {
                        Id = effectId,
                        A = effect.UseGlobalLight ? Effect.LightAngle(effect.Kind, doc.GlobalLightAngle) : effect.A
                    };
                    CheckEffect(copy);
                    return copy;
                }).ToArray();
                return Edit(layer => layer with { Effects = [.. layer.Effects, .. pastedEffects] });
            }
            case "effect.bake":
            {
                string effectId = command.Read<string>();
                return Edit(layer =>
                {
                    if (layer.Kind is not (LayerKind.Raster or LayerKind.Text or LayerKind.Rectangle or LayerKind.Ellipse or LayerKind.QrCode) ||
                        layer.Layout is not null || layer.Puppet is not null || layer.PuppetPart is not null)
                        throw new InvalidDataException("Choose a raster or individual artwork layer to bake this effect.");
                    var chosen = layer.Effects.FirstOrDefault(effect => effect.Id == effectId)
                        ?? throw new InvalidDataException("The effect no longer exists.");
                    if (!CanBakeEffect(layer, effectId))
                        throw new InvalidDataException("Bake the first enabled effect in the stack to preserve its appearance.");
                    var pixels = backend.BakeSingleEffect(doc, layer, chosen);
                    return layer with
                    {
                        Kind = LayerKind.Raster, Pixels = pixels.Pixels, RasterX = pixels.X, RasterY = pixels.Y,
                        PixelShifts = [], Width = pixels.Pixels.Width, Height = pixels.Pixels.Height,
                        Effects = layer.Effects.Where(effect => effect.Id != effectId).ToArray()
                    };
                });
            }
            case "effect.add":
                var effect = command.Read<Effect>().NormalizeNoise();
                CheckEffect(effect);
                if (!SupportsEffect(Wanted(), effect.Kind))
                    throw new InvalidDataException("This effect is incompatible with the target layer.");
                return UpdateLightForEffect(Edit(layer => layer.Effects.Any(item => item.Id == effect.Id)
                    ? throw new InvalidDataException("Effect ID already exists.") : layer with { Effects = [.. layer.Effects, effect] }), effect);
            case "effect.update":
                var update = command.Read<Effect>().NormalizeNoise();
                CheckEffect(update);
                if (!SupportsEffect(Wanted(), update.Kind))
                    throw new InvalidDataException("This effect is incompatible with the target layer.");
                return UpdateLightForEffect(Edit(layer => layer with { Effects = UpdateEffects(layer.Effects, update.Id, list =>
                    list[list.FindIndex(item => item.Id == update.Id)] = update) }), update);
            case "effects.removeAll":
                return Edit(layer => layer with { Effects = [] });
            case "effect.remove":
                var id = command.Read<string>();
                return Edit(layer => layer with { Effects = UpdateEffects(layer.Effects, id, list =>
                    list.RemoveAt(list.FindIndex(item => item.Id == id))) });
            case "effect.reorder":
                var move = command.Read<EffectOrder>();
                return Edit(layer => layer with { Effects = UpdateEffects(layer.Effects, move.Id, list =>
                {
                    if (move.Index < 0 || move.Index >= list.Count) throw new InvalidDataException("Invalid effect position.");
                    var item = list.Single(effect => effect.Id == move.Id);
                    list.Remove(item);
                    list.Insert(move.Index, item);
                }) });
            default: throw new InvalidDataException($"Unknown command '{command.Name}'.");
        }
    }

    private static Effect[] UpdateEffects(Effect[] effects, string id, Action<List<Effect>> edit)
    {
        if (!effects.Any(item => item.Id == id)) throw new InvalidDataException("Effect not found.");
        var list = effects.ToList();
        edit(list);
        return list.ToArray();
    }

    private static Document Reframe(Document doc, int width, int height, int x, int y, double sx, double sy)
    {
        var framing = new Projective(sx, 0, x, 0, sy, y);
        var inverse = framing.Inverse();
        Projective? ReframeMatrix(Projective? matrix) => matrix is { } value ? inverse.Then(value).Then(framing) : null;
        Transform ReframeTransform(Transform transform) => transform with { Warp = ReframeMatrix(transform.Warp) };
        Placement ReframePlacement(Placement placement) => new(placement.X * sx + x, placement.Y * sy + y,
            placement.ScaleX * sx, placement.ScaleY * sy);
        var roots = doc.Layers.Select(layer => layer.Id).ToHashSet();
        var timeline = doc.Timeline is { } animation ? animation with
        {
            KeyFrames = animation.KeyFrames.Select(frame => new TimelineKeyFrame(frame.Layers.Select(state => roots.Contains(state.Id)
                ? state with { Transform = ReframeTransform(state.Transform), Placement = ReframePlacement(state.Placement),
                    ImagePlacement = ReframeMatrix(state.ImagePlacement) } : state).ToArray())).ToArray()
        } : null;
        var result = doc with
        {
            Width = width, Height = height,
            Channels = TransformChannels(doc, framing, inverse),
            Guides = doc.Guides.Select(guide => guide with { Position = (int)Math.Round(
                guide.Axis == GuideAxis.Vertical ? guide.Position * sx + x : guide.Position * sy + y) })
                .Where(guide => guide.Position >= 0 && guide.Position <= (guide.Axis == GuideAxis.Vertical ? width : height)).ToArray(),
            Timeline = timeline,
            Layers = doc.Layers.Select(layer => layer with
            { ImagePlacement = ReframeMatrix(layer.ImagePlacement), Transform = ReframeTransform(layer.Transform),
                Placement = ReframePlacement(layer.Placement) }).ToArray()
        };
        if (doc.Selection is null) return result;
        return SelectCoverage(result, (px, py) => doc.SelectionAmount((int)Math.Floor((px - x + .5) / sx),
            (int)Math.Floor((py - y + .5) / sy)));
    }

    private static Document ChangeSettings(Document doc, DocumentSettingsArgs settings)
    {
        ChannelSamples.Validate(settings.Color);
        double resolution = Range(settings.PixelsPerInch, 1, 100000);
        if (doc.Color == settings.Color)
            return resolution == doc.PixelsPerInch ? doc : doc with { PixelsPerInch = resolution };
        Layer Convert(Layer layer) => layer with
        {
            Pixels = layer.Pixels is { } source ? PixelBuffer.Convert(source, settings.Color) : null,
            PixelShifts = layer.PixelShifts.Select(shift => shift.Patch is { } patch
                ? shift with { Patch = PixelBuffer.Convert(patch, settings.Color) } : shift).ToArray(),
            Children = layer.Children.Select(Convert).ToArray()
        };
        ChannelPlane ConvertChannel(ChannelPlane channel)
        {
            if (channel.Depth == settings.Color.Depth) return channel;
            int count = checked(channel.Width * channel.Height);
            var samples = new byte[checked(count * ChannelSamples.Bytes(settings.Color.Depth))];
            for (int i = 0; i < count; i++)
                ChannelSamples.Write(samples, settings.Color.Depth, i, ChannelSamples.Read(channel.Samples, channel.Depth, i));
            return channel with { Depth = settings.Color.Depth, Samples = samples };
        }
        return doc with
        {
            Color = settings.Color, PixelsPerInch = resolution, Layers = doc.Layers.Select(Convert).ToArray(),
            Channels = doc.Color.Depth == settings.Color.Depth ? doc.Channels : doc.Channels.Select(ConvertChannel).ToArray()
        };
    }

    private static ChannelPlane[] TransformChannels(Document doc, Projective transform, Projective inverse)
    {
        if (doc.Channels.Length == 0 || transform == Projective.Identity) return doc.Channels;
        return doc.Channels.Select(plane =>
        {
            var corners = new[]
            {
                transform.Map(plane.Info.X, plane.Info.Y), transform.Map((double)plane.Info.X + plane.Width, plane.Info.Y),
                transform.Map(plane.Info.X, (double)plane.Info.Y + plane.Height),
                transform.Map((double)plane.Info.X + plane.Width, (double)plane.Info.Y + plane.Height)
            };
            int x = checked((int)Math.Round(corners.Min(p => p.X))), y = checked((int)Math.Round(corners.Min(p => p.Y)));
            int width = Math.Max(1, checked((int)Math.Round(corners.Max(p => p.X)) - x));
            int height = Math.Max(1, checked((int)Math.Round(corners.Max(p => p.Y)) - y));
            Format.Dimensions(width, height);
            int sampleSize = ChannelSamples.Bytes(plane.Depth);
            var samples = new byte[checked(width * height * sampleSize)];
            for (int dy = 0; dy < height; dy++)
            for (int dx = 0; dx < width; dx++)
            {
                var point = inverse.Map(x + dx + .5, y + dy + .5);
                int sx = (int)Math.Floor(point.X - plane.Info.X), sy = (int)Math.Floor(point.Y - plane.Info.Y);
                if (sx < 0 || sx >= plane.Width || sy < 0 || sy >= plane.Height) continue;
                plane.Samples.AsSpan((sy * plane.Width + sx) * sampleSize, sampleSize)
                    .CopyTo(samples.AsSpan((dy * width + dx) * sampleSize, sampleSize));
            }
            return plane with { Info = plane.Info with { X = x, Y = y }, Width = width, Height = height, Samples = samples };
        }).ToArray();
    }

    private Document TransformSelected(Document doc, Layer layer, Area area, Projective transform, bool antialias = false)
    {
        if (layer.Kind != LayerKind.Raster) throw new InvalidDataException("Select a raster layer to transform selected pixels.");
        var edit = backend.TransformPixels(doc, layer, area, transform, antialias);
        var changed = edit?.Shift is { } patch
            ? doc with { Layers = Update(doc.Layers, layer.Id, item => item with { PixelShifts = [.. item.PixelShifts, patch] }) }
            : doc;
        var inverse = transform.Inverse();
        return SelectCoverage(changed, (x, y) =>
        {
            var previous = inverse.Map(x + .5, y + .5);
            return double.IsFinite(previous.X) && double.IsFinite(previous.Y)
                ? doc.SelectionAmount((int)Math.Floor(previous.X), (int)Math.Floor(previous.Y)) : (byte)0;
        });
    }

    public static bool CanBakeEffect(Layer layer, string effectId)
    {
        if (layer.Kind is not (LayerKind.Raster or LayerKind.Text or LayerKind.Rectangle or LayerKind.Ellipse or LayerKind.QrCode) ||
            layer.Layout is not null || layer.Puppet is not null || layer.PuppetPart is not null || !layer.TransformsEnabled)
            return false;
        var effects = layer.Effects;
        IEnumerable<Effect> ordered = effects;
        if (effects.All(effect => effect.PhotoshopStyle) &&
            effects.Select(effect => effect.PhotoshopOrder()).SequenceEqual(effects.Select(effect => effect.PhotoshopOrder()).Order()))
            ordered = effects.OrderBy(effect => effect.Kind is EffectKind.ColorOverlay or EffectKind.GradientOverlay or EffectKind.PatternOverlay ? -1 : effect.PhotoshopOrder());
        return ordered.FirstOrDefault(effect => effect.Enabled && effect.Kind != EffectKind.BlendMode)?.Id == effectId;
    }

    private static string TextLayerTitle(string content)
    {
        string line = content.Split(new[] { '\r', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault() ?? "Text";
        var elements = new System.Globalization.StringInfo(line);
        return elements.LengthInTextElements > 36 ? elements.SubstringByTextElements(0, 35) + "…" : line;
    }

    private static Document Lasso(Document doc, LassoArgs args)
    {
        if (args.Points is not { Length: >= 3 and <= 20000 } || !Enum.IsDefined(args.Mode) ||
            args.Points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y)))
            throw new InvalidDataException("Draw a closed lasso region.");
        var points = args.Points;
        var crossings = new List<double>();
        int row = -1, edge = 0;
        bool inside = false;
        return SelectCoverage(doc, (x, y) =>
        {
            if (row != y)
            {
                row = y; edge = 0; inside = false; crossings.Clear();
                double py = y + .5;
                for (int i = 0; i < points.Length; i++)
                {
                    var a = points[i]; var b = points[(i + 1) % points.Length];
                    if ((a.Y > py) == (b.Y > py)) continue;
                    crossings.Add(a.X + (b.X - a.X) * (py - a.Y) / (b.Y - a.Y));
                }
                crossings.Sort();
            }
            while (edge < crossings.Count && x + .5 >= crossings[edge]) { inside = !inside; edge++; }
            return PixelSelection.Combine(doc, args.Mode, inside, x, y);
        });
    }

    private static void RequireMask(Layer layer)
    {
        if (layer.Mask is null) throw new InvalidDataException("Add a raster mask before editing it.");
    }

    private static Layer SetPaintedMask(Layer layer, AlphaMask mask) =>
        ReferenceEquals(mask, layer.Mask) ? layer : layer with { Mask = mask };

    private Layer PaintMask(Layer layer, Document doc, Area bounds, Func<int, int, PixelValue> sample)
    {
        RequireMask(layer);
        return SetPaintedMask(layer, backend.PaintMaskArea(doc, layer, bounds, sample));
    }

    private Layer ApplyInk(Document doc, Layer layer, Area bounds, Func<int, int, bool> contains, uint color)
    {
        if (layer.Kind != LayerKind.Raster) throw new InvalidDataException("Select a raster layer to fill or stroke pixels.");
        return ApplyPatch(layer, backend.PaintArea(doc, layer, bounds, contains, color));
    }

    private static Layer ApplyPatch(Layer layer, RasterEdit edit) =>
        edit.Shift is null ? layer : layer.Pixels is null
            ? layer with { Pixels = edit.Pixels, RasterX = edit.X, RasterY = edit.Y }
            : layer with { PixelShifts = [.. layer.PixelShifts, edit.Shift] };

    public static Blend EffectiveBlend(Layer layer) =>
        layer.Effects.LastOrDefault(effect => effect.Enabled && effect.Kind == EffectKind.BlendMode)?.Mode ?? layer.Blend;

    private Layer PaintRaster(Document doc, Layer layer, StrokeArgs stroke)
    {
        var painted = backend.StrokeRaster(doc, layer, stroke);
        var pixels = painted.Pixels;
        if (layer.PixelShifts.Length == 0)
            return layer with { Pixels = pixels, RasterX = painted.X, RasterY = painted.Y };
        var effective = backend.ResolveRaster(layer)!;
        if (painted.X != effective.X || painted.Y != effective.Y ||
            pixels.Width != effective.Pixels.Width || pixels.Height != effective.Pixels.Height)
            return layer with { Pixels = pixels, RasterX = painted.X, RasterY = painted.Y, PixelShifts = [] };
        if (stroke.Tone != TonalStroke.None)
            return layer with { Pixels = pixels, RasterX = effective.X, RasterY = effective.Y, PixelShifts = [] };
        var prior = effective.Pixels;
        int left = pixels.Width, top = pixels.Height, right = -1, bottom = -1;
        for (int y = 0; y < pixels.Height; y++)
        for (int x = 0; x < pixels.Width; x++)
        {
            int i = y * pixels.Width + x;
            if (PixelBuffer.Get(prior, i) == PixelBuffer.Get(pixels, i)) continue;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x);
            bottom = Math.Max(bottom, y);
        }
        if (right < left) return layer;
        int width = right - left + 1, height = bottom - top + 1;
        var buffer = new PixelBuffer(width, height, doc.Color);
        for (int y = 0; y < height; y++)
            buffer.Copy(pixels, (top + y) * pixels.Width + left, y * width, width);
        var patch = buffer.Finish();
        var area = new Area(effective.X + left, effective.Y + top, width, height);
        return layer with { PixelShifts = [.. layer.PixelShifts, new(area, [], 0, 0, Patch: patch)] };
    }

    private static int PixelDelta(double value) => (int)Math.Round(Range(value, -32768, 32768));

    private static bool Contains(Area area, int x, int y) => x >= area.X && y >= area.Y &&
        x < (long)area.X + area.Width && y < (long)area.Y + area.Height;

    private static Document WithSelection(Document doc, (Area? Bounds, PixelSelection? Mask) selection) =>
        doc with { Selection = selection.Bounds, SelectionMask = selection.Mask };

    private static Document SelectPixels(Document doc, Func<int, int, bool> test) =>
        WithSelection(doc, PixelSelection.Create(doc.Width, doc.Height, test));

    private static Document SelectCoverage(Document doc, Func<int, int, byte> sample) =>
        WithSelection(doc, PixelSelection.CreateCoverage(new Area(0, 0, doc.Width, doc.Height), sample));

    private static Document TranslateSelection(Document doc, int dx, int dy)
    {
        if (doc.Selection is not { } selection || (dx == 0 && dy == 0)) return doc;
        if (doc.SelectionMask is { } mask)
        {
            var bounds = mask.Bounds with { X = checked(mask.Bounds.X + dx), Y = checked(mask.Bounds.Y + dy) };
            if (!Intersects(bounds, doc)) return WithSelection(doc, (null, null));
            var clipped = Clip(bounds, doc);
            if (clipped == bounds) return WithSelection(doc, (bounds, mask with { Bounds = bounds }));
            return WithSelection(doc, PixelSelection.CreateCoverage(clipped, (x, y) => mask.Amount(x - dx, y - dy)));
        }
        var shifted = selection with { X = selection.X + dx, Y = selection.Y + dy };
        return WithSelection(doc, (Intersects(shifted, doc) ? Clip(shifted, doc) : null, null));
    }

    private static Document ResizeSelection(Document doc, int amount)
    {
        if (doc.Selection is not { } selection || amount == 0) return doc;
        Range(amount, -16384, 16384);
        if (doc.SelectionMask is null)
        {
            var area = new Area(selection.X - amount, selection.Y - amount, selection.Width + 2 * amount, selection.Height + 2 * amount);
            return WithSelection(doc, (area.Width > 0 && area.Height > 0 && Intersects(area, doc) ? Clip(area, doc) : null, null));
        }

        // A separable sliding window grows or shrinks arbitrary selections in linear time.
        int width = doc.Width, height = doc.Height, radius = Math.Abs(amount);
        bool expand = amount > 0;
        int window = radius * 2 + 1;
        var horizontal = new byte[width * height];
        var result = new byte[horizontal.Length];
        for (int y = 0; y < height; y++)
        {
            int count = 0;
            for (int x = 0; x <= Math.Min(radius, width - 1); x++) if (doc.Selected(x, y)) count++;
            for (int x = 0; x < width; x++)
            {
                horizontal[y * width + x] = (byte)((expand ? count > 0 : count == window) ? 1 : 0);
                if (x - radius >= 0 && doc.Selected(x - radius, y)) count--;
                if (x + radius + 1 < width && doc.Selected(x + radius + 1, y)) count++;
            }
        }
        for (int x = 0; x < width; x++)
        {
            int count = 0;
            for (int y = 0; y <= Math.Min(radius, height - 1); y++) count += horizontal[y * width + x];
            for (int y = 0; y < height; y++)
            {
                result[y * width + x] = (byte)((expand ? count > 0 : count == window) ? 1 : 0);
                if (y - radius >= 0) count -= horizontal[(y - radius) * width + x];
                if (y + radius + 1 < height) count += horizontal[(y + radius + 1) * width + x];
            }
        }
        return SelectPixels(doc, (x, y) => result[y * width + x] != 0);
    }

    private static Pixels SolidPixels(int width, int height, uint argb)
    {
        var bytes = new byte[width * height * 4];
        for (int i = 0; i < bytes.Length; i += 4)
        {
            bytes[i] = (byte)(argb >> 16);
            bytes[i + 1] = (byte)(argb >> 8);
            bytes[i + 2] = (byte)argb;
            bytes[i + 3] = (byte)(argb >> 24);
        }
        return new(width, height, bytes);
    }

    private static bool Intersects(Area area, Document doc) => area.X < doc.Width && area.Y < doc.Height &&
        (long)area.X + area.Width > 0 && (long)area.Y + area.Height > 0;

    private static Area Clip(Area area, Document doc)
    {
        int x = Math.Clamp(area.X, 0, doc.Width);
        int y = Math.Clamp(area.Y, 0, doc.Height);
        int w = (int)Math.Clamp((long)area.X + area.Width, 0, doc.Width) - x;
        int h = (int)Math.Clamp((long)area.Y + area.Height, 0, doc.Height) - y;
        if (w <= 0 || h <= 0) throw new InvalidDataException("The rectangle does not intersect the canvas.");
        return new(x, y, w, h);
    }

    private static Layer[] Update(Layer[] layers, string id, Func<Layer, Layer> edit)
    {
        bool changed = false;
        var result = layers.Select(layer =>
        {
            if (layer.Id == id) { changed = true; return edit(layer); }
            var children = Update(layer.Children, id, edit);
            if (ReferenceEquals(children, layer.Children)) return layer;
            changed = true;
            return layer with { Children = children };
        }).ToArray();
        return changed ? result : layers;
    }

    private static Layer[] Remove(Layer[] layers, string id) => layers
        .Where(layer => layer.Id != id)
        .Select(layer => layer.Children.Length == 0 ? layer : layer with { Children = Remove(layer.Children, id) }).ToArray();

    private static Layer[] Insert(Layer[] layers, string? parent, string? before, Layer item)
    {
        Layer[] Add(Layer[] items, Layer? inserted = null)
        {
            int index = before is null ? items.Length : Array.FindIndex(items, layer => layer.Id == before);
            if (index < 0) throw new InvalidDataException("The insertion target is not a sibling.");
            return [.. items.Take(index), inserted ?? item, .. items.Skip(index)];
        }
        if (parent is null)
        {
            if (item.IsLayoutObject) throw new InvalidDataException("A layout object must stay in a layout group.");
            return Add(layers);
        }
        var updated = Update(layers, parent, layer =>
        {
            if (layer.Kind != LayerKind.Group) throw new InvalidDataException("Destination is not a group.");
            if (layer.IsLayoutGroup != item.IsLayoutObject)
                throw new InvalidDataException("Layout groups can contain only layout objects, and layout objects must stay inside layout groups.");
            return layer with { Children = Add(layer.Children, layer.IsLayoutGroup ? LayoutGeometry.SizeObject(layer, item) : item) };
        });
        if (ReferenceEquals(updated, layers)) throw new InvalidDataException("Group does not exist or is inside the moved layer.");
        return updated;
    }

    private static string? NextSibling(Layer[] layers, string id)
    {
        string? parent = ParentOf(layers, id);
        var siblings = parent is null ? layers : new Document("", 1, 1) { Layers = layers }.AllLayers()
            .Single(layer => layer.Id == parent).Children;
        int index = Array.FindIndex(siblings, layer => layer.Id == id) + 1;
        return index < siblings.Length ? siblings[index].Id : null;
    }

    private static string? ParentOf(Layer[] layers, string id) => new Document("", 1, 1) { Layers = layers }
        .AllLayers().FirstOrDefault(layer => layer.Children.Any(child => child.Id == id))?.Id;

    private static Layer[] Siblings(Layer[] layers, string[] ids, out string? parent)
    {
        if (ids is not { Length: > 0 } || ids.Distinct().Count() != ids.Length)
            throw new InvalidDataException("Select one or more distinct layers.");
        parent = ParentOf(layers, ids[0]);
        var parentId = parent;
        var items = parentId is null ? layers : new Document("", 1, 1) { Layers = layers }.AllLayers()
            .Single(layer => layer.Id == parentId).Children;
        var found = items.Where(item => ids.Contains(item.Id)).ToArray();
        if (found.Length != ids.Length) throw new InvalidDataException("Selected layers must be siblings.");
        return found;
    }

    private static Layer[] GroupAtAnchor(Document doc, GroupArgs group)
    {
        var all = doc.AllLayers().ToArray();
        if (group.Layers is not { Length: > 0 } || group.Layers.Distinct().Count() != group.Layers.Length ||
            !group.Layers.Contains(group.Anchor) || group.Layers.Any(id => !all.Any(layer => layer.Id == id)))
            throw new InvalidDataException("Select existing layers to group.");

        var ids = group.Layers.ToHashSet();
        string RootSelected(string id)
        {
            string root = id;
            for (string? parent = ParentOf(doc.Layers, id); parent is not null; parent = ParentOf(doc.Layers, parent))
                if (ids.Contains(parent)) root = parent;
            return root;
        }
        var roots = ids.Select(RootSelected).ToHashSet();
        var items = all.Where(layer => roots.Contains(layer.Id)).ToArray();
        var anchor = RootSelected(group.Anchor!);
        foreach (var item in items) EnsureEditable(doc.Layers, item.Id);
        var grouped = new Layer(group.Id, Name(group.Name), LayerKind.Group) { Children = items };

        Layer[] Replace(Layer[] layers) => layers.SelectMany<Layer, Layer>(layer =>
        {
            if (layer.Id == anchor) return [grouped];
            if (roots.Contains(layer.Id)) return [];
            return [layer.Kind == LayerKind.Group ? layer with { Children = Replace(layer.Children) } : layer];
        }).ToArray();

        return Replace(doc.Layers);
    }

    private static Layer[] ReplaceItems(Layer[] layers, string? parent, Layer[] remove, Layer[] insert)
    {
        Layer[] Replace(Layer[] items) => items.TakeWhile(layer => layer.Id != remove[0].Id)
            .Concat(insert).Concat(items.SkipWhile(layer => layer.Id != remove[0].Id)
            .Where(layer => remove.All(item => item.Id != layer.Id))).ToArray();
        return parent is null ? Replace(layers) : Update(layers, parent, layer => layer with { Children = Replace(layer.Children) });
    }

    private static void RequireEditableSubtree(Layer[] all, Layer[] roots)
    {
        foreach (var root in roots)
        {
            EnsureEditable(all, root.Id);
            if (new Document("", 1, 1) { Layers = root.Children }.AllLayers().Any(item => item.Locked))
                throw new InvalidDataException("An affected group contains a locked layer.");
        }
    }

    private static void EnsureEditable(Layer[] layers, string id)
    {
        var doc = new Document("", 1, 1) { Layers = layers };
        for (string? current = id; current is not null; current = ParentOf(layers, current))
            if (doc.AllLayers().FirstOrDefault(layer => layer.Id == current) is not { Locked: false })
                throw new InvalidDataException("The layer or its group is locked or unavailable.");
    }

    internal static void CheckTransform(Transform t)
    {
        Range(t.X, -1_000_000, 1_000_000);
        Range(t.Y, -1_000_000, 1_000_000);
        Range(Math.Abs(t.ScaleX), 0.001, 1000);
        Range(Math.Abs(t.ScaleY), 0.001, 1000);
        Range(t.Rotation, -360_000, 360_000);
        t.Warp?.Inverse();
    }

    public static bool SupportsEffect(Layer layer, EffectKind kind) => kind switch
    {
        EffectKind.PathFill => layer.Kind == LayerKind.Path,
        EffectKind.Transform => layer.Kind is not (LayerKind.Effect or LayerKind.Fill),
        _ => Enum.IsDefined(kind)
    };

    internal static void CheckEffect(Effect effect)
    {
        if (effect is null || !Enum.IsDefined(effect.Kind)) throw new InvalidDataException("Unknown effect.");
        if (!Enum.IsDefined(effect.Contour) || effect.UseGlobalLight && !Effect.UsesLight(effect.Kind))
            throw new InvalidDataException("Invalid contour or global light setting.");
        if (effect.CmykInk is { } inks)
        {
            if (effect.Kind != EffectKind.ColorOverlay) throw new InvalidDataException("Native CMYK ink requires a Color Overlay.");
            Range(inks.Cyan, 0, 1);
            Range(inks.Magenta, 0, 1);
            Range(inks.Yellow, 0, 1);
            Range(inks.Black, 0, 1);
        }
        CheckId(effect.Id);
        switch (effect.Kind)
        {
            case EffectKind.BrightnessContrast: Range(effect.A, -1, 1); Range(effect.B, -1, 1); break;
            case EffectKind.HueSaturation: Range(effect.A, -180, 180); Range(effect.B, -1, 1); break;
            case EffectKind.GaussianBlur: Range(effect.A, 0, 100); break;
            case EffectKind.MotionBlur: Range(effect.A, 0, 200); Range(effect.B, -180, 180); break;
            case EffectKind.Sharpen: Range(effect.A, 0, 5); Range(effect.B, .1, 20); break;
            case EffectKind.BitCrush: Range(effect.A, 1, 512); break;
            case EffectKind.Noise:
                if (!Enum.IsDefined(effect.NoiseType)) throw new InvalidDataException("Unknown noise type.");
                goto case EffectKind.MonochromeNoise;
            case EffectKind.MonochromeNoise:
            case EffectKind.ColorNoise:
            case EffectKind.FilmGrain:
                Range(effect.A, 0, 1);
                Range(effect.B, 0, int.MaxValue);
                Range(effect.Size, 0, 512);
                break;
            case EffectKind.Replicator:
                (effect.Replication ?? new()).Validate();
                break;
            case EffectKind.Extrude:
                Range(effect.A, 0, 360);
                Range(effect.B, 1, 128);
                Format.Color(effect.Ink);
                break;
            case EffectKind.GradientOverlay:
                if (!Enum.IsDefined(effect.GradientShape)) throw new InvalidDataException("Unknown gradient shape.");
                GradientRamp.Validate(effect.Stops ?? []);
                Range(effect.A, -360, 360);
                goto case EffectKind.ColorOverlay;
            case EffectKind.PatternOverlay:
                CheckTexture(effect.Texture ?? throw new InvalidDataException("Choose a pattern texture."));
                goto case EffectKind.ColorOverlay;
            case EffectKind.BevelEmboss:
                if (effect.Texture is { } bevelTexture) CheckTexture(bevelTexture);
                if (effect.Lighting is { } light)
                {
                    Format.Color(light.Highlight);
                    Format.Color(light.Shadow);
                    Range(light.HighlightOpacity, 0, 1);
                    Range(light.ShadowOpacity, 0, 1);
                    Range(light.Depth, 0, 10);
                    Range(light.Soften, 0, 16);
                    if (light.Contrast is { } legacy) Range(legacy, -1, 1);
                    if (light.HighlightContrast is { } highlight) Range(highlight, -1, 1);
                    if (light.ShadowContrast is { } shadow) Range(shadow, -1, 1);
                    if (!Enum.IsDefined(light.Technique))
                        throw new InvalidDataException("Unknown bevel technique.");
                    if (!Enum.IsDefined(light.HighlightMode) || !Enum.IsDefined(light.ShadowMode))
                        throw new InvalidDataException("Unknown bevel blend mode.");
                }
                Range(effect.A, -360, 360);
                Range(effect.B, 0, 90);
                Range(effect.Size, 1, 100);
                if (!Enum.IsDefined(effect.Alignment)) throw new InvalidDataException("Unknown bevel position.");
                goto case EffectKind.ColorOverlay;
            case EffectKind.Glow:
                Range(effect.GlowRange, 1, 100);
                goto case EffectKind.InnerShadow;
            case EffectKind.InnerShadow:
                Range(effect.Size, .1, 100);
                Range(effect.Spread, 0, 100);
                Range(effect.A, -360, 360);
                Range(effect.B, 0, 512);
                if (!Enum.IsDefined(effect.Alignment)) throw new InvalidDataException("Unknown glow position.");
                goto case EffectKind.ColorOverlay;
            case EffectKind.ColorOverlay:
                Format.Color(effect.Ink);
                Range(effect.Opacity, 0, 1);
                if (!Enum.IsDefined(effect.Mode)) throw new InvalidDataException("Unknown blend mode.");
                break;
            case EffectKind.PathFill: Format.Color(effect.Ink); break;
            case EffectKind.Stroke:
                Range(effect.A, 1, 512);
                Range(effect.Opacity, 0, 1);
                if (!Enum.IsDefined(effect.Alignment)) throw new InvalidDataException("Invalid stroke alignment.");
                Format.Color(effect.Ink);
                break;
            case EffectKind.DropShadow:
                Range(effect.A, 0, 360); Range(effect.B, 0, 512); Range(effect.Size, 0, 100);
                Range(effect.Spread, 0, 100); Range(effect.Opacity, 0, 1); Format.Color(effect.Ink);
                break;
            case EffectKind.Burn:
            case EffectKind.Dodge:
            case EffectKind.Opacity: Range(effect.A, 0, 1); break;
            case EffectKind.Transform:
                CheckTransform(effect.Spatial ?? throw new InvalidDataException("A transform effect needs transform parameters."));
                break;
            case EffectKind.BlendMode:
                if (!Enum.IsDefined(effect.Mode)) throw new InvalidDataException("Unknown blend mode.");
                break;
        }
    }

    private static void CheckTexture(LayerTexture texture)
    {
        if (!Enum.IsDefined(texture.Preset) || texture.Png is { Length: 0 or > 2_000_000 })
            throw new InvalidDataException("Choose a supported texture up to 2 MB.");
        if (texture.Png is { } png && (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(
            new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16)) is 0 or > 1024 ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20)) is 0 or > 1024))
            throw new InvalidDataException("Textures must be PNG images up to 1024 × 1024.");
        Range(texture.Scale, .1, 10);
        Range(texture.Depth, 0, 1);
    }

    private static void CheckId(string id)
    {
        if (!Format.ValidId(id)) throw new InvalidDataException("Invalid object ID.");
    }

    private static string Name(string name) => string.IsNullOrWhiteSpace(name)
        ? throw new InvalidDataException("Layer names must contain text.") : name.Trim();

    private static double Range(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max
        ? value : throw new InvalidDataException($"Value must be between {min} and {max}.");
}
