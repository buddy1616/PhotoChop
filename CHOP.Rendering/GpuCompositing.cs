using System.Runtime.InteropServices;
using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    public static bool CanCompositeOnGpu(Document document) => GpuIneligibilityReason(document) is null;

    public static string? GpuIneligibilityReason(Document document)
    {
        if (document.Lighting.Kind == GlobalLightKind.Point || document.Lighting.Altitude != 45) return "custom global lighting";
        if ((long)document.Width * document.Height < 1_000_000) return "document below GPU size threshold";
        if (document.Floating is not null) return "floating selection";
        if (document.Color.Mode == ChannelColorMode.Grayscale) return "grayscale document";
        if (document.Color.Mode == ChannelColorMode.Cmyk && document.IccProfile is not null)
            return "ICC-profiled CMYK document";
        int leaves = 0;
        string? reason = Check(document.Layers);
        bool photoOverlay = document.Color.Mode == ChannelColorMode.Rgb && document.IccProfile is null &&
            document.Layers.Any(layer => layer.Visible && layer.TransformsEnabled && layer.Kind == LayerKind.Raster &&
                layer.Effects.Any(effect => effect.Enabled && effect.Kind == EffectKind.ColorOverlay));
        return reason ?? (leaves < 2 && !photoOverlay ? "fewer than two eligible render layers" : null);

        string? Check(Layer[] layers)
        {
            foreach (var layer in layers)
            {
                if (layer.Clipped && (document.Color != PixelBuffer.Rgba8 || document.IccProfile is not null))
                    return "clipping stack requires 8-bit RGB without an ICC profile";
                if (!layer.Visible || layer.Opacity == 0 || layer.Kind == LayerKind.Audio && layer.Visualizer is not { IsVisual: true }) continue;
                if (layer.PuppetPart?.Mesh is not null) return "puppet mesh deformation";
                if (layer.Kind == LayerKind.Effect) return "adjustment layer";
                if (layer.Kind != LayerKind.Group || !CanDrawGroupDirectly(layer)) leaves++;
                else if (Check(layer.Children) is { } childReason) return childReason;
            }
            return null;
        }
    }

    // An isolated group can be prepared on the CPU without reading the GPU backdrop.
    private static bool CanDrawGroupDirectly(Layer layer) =>
        !layer.IsLayoutGroup && layer.DataObjects is not { Length: > 0 } && layer.PuppetPart?.Mesh is null && layer.Placement == new Placement() && SpatialMatrix(layer) == SKMatrix.Identity &&
        (layer.Mask is null || !layer.MaskEnabled) && !ActiveVectorMask(layer.VectorMask) &&
        (!layer.TransformsEnabled || !layer.Effects.Any(ProcessesPixels)) &&
        (layer.TransformsEnabled ? CommandEngine.EffectiveBlend(layer) : layer.Blend) == Blend.Normal;

    /// <summary>Uses the caller's current, thread-affine OpenGL context. The caller owns that context.</summary>
    public GpuCompositor CreateGpuCompositor(GRContext context, GpuCacheBudget? budget = null, GpuEffectOptions? effects = null) =>
        new(this, context, budget ?? GpuCacheBudget.Choose(), effects ?? new());

    public sealed partial class GpuCompositor : IDisposable
    {
        private readonly SkiaRenderer renderer;
        private readonly GRContext context;
        private readonly FrameImageCache textures;
        private readonly GpuCacheBudget budget;
        private readonly GpuEffectOptions effectOptions;
        private SKSurface? retainedSurface;
        private SKImageInfo retainedInfo;
        private Document? retainedDocument;
        private object? retainedDocumentOwner;
        private string readbackWork = "steady frame";
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pixels, Pixels> displayPixels = new();
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pixels, EffectTextureKeys> effectKeys = new();
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pixels, EffectTextureKeys> stackEffectKeys = new();

        private sealed record LayerRevision(Pixels Pixels, PixelShift[] Shifts, object Owner);
        private readonly Dictionary<object, Dictionary<string, LayerRevision>> revisionOwners = new(ReferenceEqualityComparer.Instance);
        private sealed record MaskRevision(AlphaMask Mask, object Owner);
        private readonly Dictionary<object, Dictionary<string, MaskRevision>> maskOwners = new(ReferenceEqualityComparer.Instance);

        private object? MaskOwner(object? document, Layer layer, List<object> obsolete)
        {
            if (document is null) return null;
            if (!maskOwners.TryGetValue(document, out var layers)) maskOwners.Add(document, layers = new());
            if (layers.TryGetValue(layer.Id, out var prior))
            {
                if (ReferenceEquals(prior.Mask, layer.Mask) && layer.MaskEnabled) return prior.Owner;
                obsolete.Add(prior.Owner);
                layers.Remove(layer.Id);
            }
            if (layer.Mask is not { } mask || !layer.MaskEnabled) return null;
            var owner = new object();
            layers.Add(layer.Id, new(mask, owner));
            return owner;
        }

        private object? RevisionOwner(object? document, Layer layer, List<object> obsolete)
        {
            if (document is null || layer.Kind != LayerKind.Raster || layer.Pixels is not { } pixels) return document;
            if (!revisionOwners.TryGetValue(document, out var layers)) revisionOwners.Add(document, layers = new());
            if (layers.TryGetValue(layer.Id, out var previous))
            {
                if (ReferenceEquals(previous.Pixels, pixels) && ReferenceEquals(previous.Shifts, layer.PixelShifts))
                    return previous.Owner;
                obsolete.Add(previous.Owner);
            }
            var owner = new object();
            layers[layer.Id] = new(pixels, layer.PixelShifts, owner);
            return owner;
        }

        internal GpuCompositor(SkiaRenderer renderer, GRContext context, GpuCacheBudget budget, GpuEffectOptions effectOptions)
        {
            this.renderer = renderer;
            this.context = context;
            this.budget = budget;
            this.effectOptions = effectOptions;
            textures = new FrameImageCache(budget.TextureBytes);
            context.SetResourceCacheLimit(budget.ResourceBytes);
        }

        public Pixels? Composite(Document document, Action<SKSurface, RenderDiagnostics>? measureExecution = null, object? cacheOwner = null,
            bool premultiplied = false)
        {
            Pixels? pixels = null;
            Present(document, surface =>
            {
                pixels = ReadSurface(surface, document.Width, document.Height, measureExecution, premultiplied);
                return true;
            }, cacheOwner);
            return pixels;
        }

        public double LastReadbackMilliseconds { get; private set; }

        public Pixels ReadSurface(SKSurface surface, int width, int height,
            Action<SKSurface, RenderDiagnostics>? measureExecution = null, bool premultiplied = false)
        {
            var diagnostics = renderer.Diagnostics;
            if (diagnostics is not null) measureExecution?.Invoke(surface, diagnostics);
            return ReadIntoArray(width, height, (target, address) =>
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                bool read = surface.ReadPixels(target, address, target.RowBytes, 0, 0);
                LastReadbackMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long bytes = read ? (long)target.RowBytes * target.Height : 0;
                diagnostics?.RecordElapsed("GPU readback (includes flush and GPU wait)", start, bytes);
                if (diagnostics is not null && System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 20)
                    diagnostics.RecordElapsed($"GPU slow readback · {readbackWork}", start, bytes);
                return read;
            }, premultiplied ? SKAlphaType.Premul : SKAlphaType.Unpremul);
        }

        /// <summary>Present the composited GPU surface on the context thread. The callback borrows the surface.</summary>
        public bool Present(Document document, Func<SKSurface, bool> present, object? cacheOwner = null)
        {
            var diagnostics = renderer.Diagnostics;
            using var timing = diagnostics?.Measure("GPU document composite (CPU wall time)");
            if (!CanCompositeOnGpu(document)) return false;
            document = renderer.PrepareEmitters(document);
            if (context.IsAbandoned) throw new InvalidOperationException("Skia lost the OpenGL context.");
            if (Math.Max(document.Width, document.Height) > context.MaxRenderTargetSize) return false;
            if (cacheOwner is not null)
            {
                var currentLayers = document.AllLayers().Select(layer => layer.Id).ToHashSet(StringComparer.Ordinal);
                if (revisionOwners.TryGetValue(cacheOwner, out var knownLayers))
                    ReleaseDeleted(knownLayers, item => item.Owner, currentLayers);
                if (maskOwners.TryGetValue(cacheOwner, out var knownMasks))
                    ReleaseDeleted(knownMasks, item => item.Owner, currentLayers);
                if (latestGroups.TryGetValue(cacheOwner, out var groups))
                    foreach (string id in groups.Keys.Where(id => !currentLayers.Contains(id)).ToArray()) groups.Remove(id);
            }
            var region = new Area(0, 0, document.Width, document.Height);
            var info = new SKImageInfo(region.Width, region.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            bool retain = (long)info.RowBytes * info.Height <= budget.ResourceBytes / 2;
            SKSurface? surface = null;
            if (retain && retainedSurface is not null && retainedInfo == info)
            {
                surface = retainedSurface;
                diagnostics?.Count("GPU render target reuse");
            }
            else
            {
                ReleaseSurface();
                surface = SKSurface.Create(context, true, info);
                if (surface is not null)
                {
                    diagnostics?.Count("GPU render target allocation", (long)info.RowBytes * info.Height);
                    if (retain)
                    {
                        retainedSurface = surface;
                        retainedInfo = info;
                    }
                }
            }
            if (surface is null) return false;
            using var temporary = retain ? null : surface;
            var coldShaders = diagnostics is null ? [] : RuntimeEffects.Where(item => !item.Effect.IsValueCreated).ToArray();
            long previousEvictions = textures.Evictions;
            long previousAllocations = spatialAllocations;
            var obsolete = new List<object>();
            var canvas = surface.Canvas;
            var dirty = retain && retainedDocument is { } previous && document.Color == PixelBuffer.Rgba8 &&
                ReferenceEquals(retainedDocumentOwner, cacheOwner) ? renderer.FindDirtyBrushBounds(previous, document, allowAffine: true) : null;
            var compositingBounds = dirty ?? region;
            retainedDocument = null;
            canvas.Save();
            try
            {
                if (dirty is { } area)
                {
                    canvas.ClipRect(SKRect.Create(area.X, area.Y, area.Width, area.Height));
                    using var patch = diagnostics?.Measure("GPU dirty region submission (CPU)");
                    diagnostics?.Count("GPU dirty region composite", (long)area.Width * area.Height * 4);
                    canvas.DrawColor(SKColors.Transparent, SKBlendMode.Src);
                    if (area.Width > 0 && area.Height > 0) DrawTierOnGpu(canvas, document.Layers, SKMatrix.Identity);
                }
                else
                {
                    canvas.Clear(SKColors.Transparent);
                    DrawTierOnGpu(canvas, document.Layers, SKMatrix.Identity);
                }
            }
            finally
            {
                canvas.Restore();
                foreach (var owner in obsolete)
                    textures.ReleaseOwner(owner, diagnostics, "GPU obsolete pixel revision release");
            }
            if (retain)
            {
                retainedDocument = document;
                retainedDocumentOwner = cacheOwner;
            }
            if (diagnostics is not null)
            {
                var initialized = coldShaders.Where(item => item.Effect.IsValueCreated).ToArray();
                foreach (var item in initialized) diagnostics.Count($"GPU first shader use · {item.Name}");
                if (initialized.Length != 0) readbackWork = "first shader use";
                else if (textures.Evictions != previousEvictions) readbackWork = "texture cache eviction";
                else if (spatialAllocations != previousAllocations) readbackWork = "spatial target allocation";
                else if (dirty is not null) readbackWork = "dirty region";
                else readbackWork = "no new shader or spatial target";
            }
            bool displayed = present(surface);
            RecordMemory();
            return displayed;

            void ReleaseDeleted<T>(Dictionary<string, T> entries, Func<T, object> ownership, HashSet<string> current)
            {
                foreach (var id in entries.Keys.Where(id => !current.Contains(id)).ToArray())
                {
                    textures.ReleaseOwner(ownership(entries[id]), diagnostics, "GPU deleted layer release");
                    entries.Remove(id);
                }
            }

            void DrawTierOnGpu(SKCanvas destination, Layer[] layers, SKMatrix parent)
            {
                for (int start = 0; start < layers.Length;)
                {
                    int end = start + 1;
                    while (end < layers.Length && layers[end].Clipped) end++;
                    if (end == start + 1) DrawLayer(destination, layers[start], parent);
                    else if (layers[start].Visible && layers[start].Opacity > 0)
                    {
                        var stack = layers.AsSpan(start, end - start);
                        // A smaller origin can shift fractional sample locations by one quantization step.
                        // Resampled members retain whole-stack coordinates while the destination remains clipped.
                        var stackBounds = compositingBounds;
                        if (dirty is not null)
                            foreach (var item in stack)
                                if (!UsesIntegerSampling(item, parent))
                                {
                                    stackBounds = region;
                                    break;
                                }
                        if (!DrawGpuClippingStack(destination, stack, stackBounds, parent, DrawLayer))
                            renderer.DrawClippingStack(destination, stack, stackBounds, parent, precision: null);
                    }
                    start = end;
                }
            }

            static bool UsesIntegerSampling(Layer layer, SKMatrix parent)
            {
                var world = SKMatrix.Concat(parent, LayerMatrix(layer, !layer.TransformsEnabled));
                return SpatialMatrix(layer) == SKMatrix.Identity && layer.RasterGrid is null && IntegerTranslation(world) &&
                    layer.Children.All(child => UsesIntegerSampling(child, world));
            }

            void DrawLayer(SKCanvas destination, Layer layer, SKMatrix parent,
                bool withinClippingStack = false, bool forceIsolated = false)
            {
                if (!layer.Visible || layer.Opacity == 0) return;
                if (layer.Kind != LayerKind.Group || !CanDrawGroupDirectly(layer))
                {
                    if (layer.Kind == LayerKind.Group && (!layer.TransformsEnabled || DataReplicator(layer, layer.Effects) is null) &&
                        layer.DataObjects is not { Length: > 0 } && document.Color.Mode == ChannelColorMode.Rgb && document.IccProfile is null &&
                        (document.Color == PixelBuffer.Rgba8 || !layer.TransformsEnabled || !layer.Effects.Any(ProcessesPixels)) &&
                        TryDrawIsolatedGroup(destination, layer, region, parent, cacheOwner, obsolete, DrawTierOnGpu)) return;
                    var owner = RevisionOwner(cacheOwner, layer, obsolete);
                    renderer.Draw(destination, layer, region, parent, (c, frame, paint) => DrawGpuFrame(c, frame, paint, owner),
                        drawEffects: document.Color.Mode == ChannelColorMode.Rgb && document.IccProfile is null
                            ? (c, item, chain, bounds, paint, glow) =>
                                TryDrawPackedFill(c, item, chain, bounds, paint, owner) ||
                                ((document.Color == PixelBuffer.Rgba8 ||
                                    glow is null && item.Kind == LayerKind.Raster &&
                                        chain.Where(ProcessesPixels).All(effect => effect.Kind == EffectKind.ColorOverlay) ||
                                    item.Kind == LayerKind.Fill && glow is null &&
                                    chain.Count(ProcessesPixels) == 1 && chain.Any(effect => effect.Enabled && effect.Kind == EffectKind.GradientOverlay)) &&
                                DrawGpuEffects(c, item, chain, bounds, paint, owner, glow))
                            : null);
                    return;
                }
                using var timing = renderer.MeasureLayer(layer);
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha(Byte(layer.Opacity * layer.FillOpacity)) };
                bool isolate = forceIsolated || !IsPassThroughGroup(layer, withinClippingStack);
                if (isolate) destination.SaveLayer(paint);
                var world = SKMatrix.Concat(parent, LayerMatrix(layer, !layer.TransformsEnabled));
                DrawTierOnGpu(destination, layer.Children, world);
                if (isolate) destination.Restore();
            }

            bool DrawGpuEffects(SKCanvas target, Layer layer, Effect[] effects, Area? fillArea, SKPaint paint, object? owner, Effect? backdropGlow)
            {
                if (layer.Kind == LayerKind.Path || DataReplicator(layer, effects) is not null ||
                    layer.FillOpacity != 1 && !effectOptions.Allows(EffectKind.Opacity)) return false;
                var ordered = OrderedEffects(effects).Where(ProcessesPixels).ToArray();
                var maskOwner = MaskOwner(cacheOwner, layer, obsolete);
                if (backdropGlow is not null)
                {
                    if (TryDrawStyleStack(target, layer, fillArea, paint, owner, maskOwner, cacheOwner, ordered, backdropGlow))
                        return true;
                    diagnostics?.Count("GPU effect fallback · Glow · backdrop blend, kernel, or GPU surface");
                    return false;
                }
                bool hasMask = layer.MaskEnabled && layer.Mask is not null || ActiveVectorMask(layer.VectorMask);
                if (ordered.Length == 0 && layer.FillOpacity == 1 && hasMask &&
                    TryDrawGpuMask(target, layer, fillArea, paint, owner, maskOwner)) return true;
                if (TryDrawStyleStack(target, layer, fillArea, paint, owner, maskOwner, cacheOwner, ordered)) return true;
                if (layer.FillOpacity == 1 && ordered is [{ Kind: EffectKind.Stroke } stroke] &&
                    effectOptions.Allows(stroke.Kind))
                {
                    if (TryDrawStroke(target, layer, fillArea, paint, owner, stroke)) return true;
                    diagnostics?.Count("GPU effect fallback · Stroke · unsupported stroke settings, source, or GPU surface");
                    return false;
                }
                if (layer.FillOpacity == 1 && ordered is [{ Kind: EffectKind.DropShadow } shadow] &&
                    effectOptions.Allows(shadow.Kind))
                {
                    if (shadow.Spread == 100 ? TryDrawHardShadow(target, layer, fillArea, paint, owner, shadow) :
                        TryDrawSoftShadow(target, layer, fillArea, paint, owner, shadow)) return true;
                    diagnostics?.Count("GPU effect fallback · DropShadow · unsupported shadow contour, source, kernel, or GPU surface");
                    return false;
                }
                if (layer.FillOpacity == 1 && ordered is [{ Kind: EffectKind.GaussianBlur } blur] &&
                    effectOptions.Allows(blur.Kind))
                {
                    if (TryDrawGaussian(target, layer, fillArea, paint, owner, blur)) return true;
                    diagnostics?.Count("GPU effect fallback · GaussianBlur · unsupported blur settings, source, or GPU surface");
                    return false;
                }
                if (layer.FillOpacity == 1 && ordered is [var style] &&
                    (style.Kind == EffectKind.InnerShadow || style.Kind == EffectKind.Glow && style.Alignment != StrokeAlignment.Outside) &&
                    effectOptions.Allows(style.Kind))
                {
                    if (TryDrawInnerStyle(target, layer, fillArea, paint, owner, style)) return true;
                    diagnostics?.Count($"GPU effect fallback · {style.Kind} · unsupported inner style kernel, profile, or GPU surface");
                    return false;
                }
                if (layer.FillOpacity == 1 && ordered is [{ Kind: EffectKind.Glow, Alignment: StrokeAlignment.Outside } glow])
                {
                    if (!effectOptions.AllowsOuterGlow)
                    {
                        diagnostics?.Count("GPU effect fallback · Glow · outer glow disabled in Preferences");
                        return false;
                    }
                    if (TryDrawOuterGlow(target, layer, fillArea, paint, owner, glow)) return true;
                    diagnostics?.Count("GPU effect fallback · Glow · unsupported outer style kernel, profile, or GPU surface");
                    return false;
                }
                if (layer.FillOpacity == 1 && ordered is [{ Kind: EffectKind.BevelEmboss } bevel] &&
                    effectOptions.Allows(bevel.Kind))
                {
                    if (TryDrawBevel(target, layer, fillArea, paint, owner, bevel)) return true;
                    diagnostics?.Count("GPU effect fallback · BevelEmboss · unsupported bevel settings or GPU surface");
                    return false;
                }
                int start = ordered.Length;
                while (start > 0 && effectOptions.Allows(ordered[start - 1].Kind) && CanRunPointwise(ordered[start - 1])) start--;
                void Fallback(IEnumerable<Effect> items, string reason)
                {
                    if (diagnostics is null) return;
                    foreach (var item in items)
                        diagnostics.Count($"GPU effect fallback · {item.Kind} · {reason}");
                }

                for (int i = 0; i < start; i++)
                {
                    var effect = ordered[i];
                    Fallback([effect], !effectOptions.Allows(effect.Kind) ? "disabled in Preferences" :
                        CanRunPointwise(effect) ? "later effect needs its CPU output" :
                        effect.Kind is EffectKind.PatternOverlay or EffectKind.GradientOverlay
                            ? "style parameters unsupported by the shader" : ordered.Length > 1 ? "style stack could not stay GPU-resident" : "no GPU implementation");
                }
                if (start == ordered.Length) return false;

                // Imported styles can reorder operations globally. Leave mixed imported stacks on the CPU.
                if (start > 0 && effects.Any(effect => effect.PhotoshopStyle))
                {
                    Fallback(ordered[start..], "imported style ordering requires CPU");
                    return false;
                }
                var source = renderer.PrepareLayer(layer with { FillOpacity = 1 }, ordered[..start], fillArea: fillArea);
                if (source is null) return true;
                var pixels = source.Pixels;
                if (pixels.Native is not null && ordered[start..].All(effect => effect.Kind == EffectKind.ColorOverlay) &&
                    pixels.Native.Settings.Mode == ChannelColorMode.Rgb)
                    pixels = displayPixels.GetValue(pixels, original => new(original.Width, original.Height, original.Rgba));
                if (pixels.Native is not null || Math.Max(pixels.Width, pixels.Height) > context.MaxRenderTargetSize)
                    return false;

                Effect[] chain = ordered[start..];
                if (layer.FillOpacity != 1)
                    chain = [.. chain, new Effect("fill-opacity", EffectKind.Opacity, A: layer.FillOpacity)];
                if (chain.Length > 12) return false;
                diagnostics?.Count(PointwiseShader.IsValueCreated && PremultiplyShader.IsValueCreated
                    ? "GPU pointwise runtime effects previously initialized" : "GPU pointwise runtime effects first initialization");
                if (PointwiseShader.Value is null || PremultiplyShader.Value is null) return false;
                var key = effectKeys.GetOrCreateValue(pixels).Get(pixels, chain, out var expired);
                if (expired is not null) textures.RemoveExpiredEffect(expired, diagnostics);
                try
                {
                    textures.Use(key, _ =>
                    {
                        SKImage? result = null;
                        textures.Use(pixels, Upload, image =>
                        {
                            using var shader = BuildPointwiseShader(image, chain, png =>
                            {
                                SKShader? tileShader = null;
                                var tile = renderer.ReadPatternTile(png);
                                textures.Use(tile, Upload, texture => tileShader = PatternTileShader(texture),
                                    diagnostics, "GPU pattern tile cache", cacheOwner);
                                return tileShader;
                            });
                            if (shader is null) return;
                            var info = new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
                            using var effectSurface = SKSurface.Create(context, true, info);
                            if (effectSurface is null) return;
                            using var submit = diagnostics?.Measure("GPU effect pass submission (CPU)");
                            DrawPointwiseShader(effectSurface.Canvas, shader);
                            result = effectSurface.Snapshot();
                            foreach (var effect in chain) diagnostics?.Count($"GPU effect · {effect.Kind}");
                        }, diagnostics, "GPU texture cache", owner);
                        return result ?? throw new PointwiseUnavailableException();
                    }, image => target.DrawImage(image, source.X, source.Y, new SKSamplingOptions(SKFilterMode.Linear), paint),
                        diagnostics, "GPU effect result cache", owner);
                    return true;
                }
                catch (PointwiseUnavailableException)
                {
                    diagnostics?.Count("GPU pointwise fallback (shader or surface unavailable)");
                    Fallback(chain, "shader or surface unavailable");
                    return false;
                }
            }

            void DrawGpuFrame(SKCanvas target, Frame frame, SKPaint? paint, object? owner) =>
                textures.Use(frame.Pixels, dirty is null ? Upload : pixels => UploadRasterPatch(frame, pixels), image =>
                {
                    using var timing = diagnostics?.Measure("GPU DrawImage submission (CPU)");
                    target.DrawImage(image, frame.X, frame.Y, new SKSamplingOptions(SKFilterMode.Linear), paint);
                }, diagnostics, "GPU texture cache", owner);
        }

        public Pixels? ReadPixel(Document expected, object owner, int x, int y)
        {
            if (retainedSurface is not { } surface || !ReferenceEquals(retainedDocument, expected) ||
                !ReferenceEquals(retainedDocumentOwner, owner) || x < 0 || y < 0 || x >= expected.Width || y >= expected.Height)
                return null;
            using var timing = renderer.Diagnostics?.Measure("GPU viewport pixel sample readback (CPU)");
            return ReadIntoArray(1, 1, (target, address) => surface.ReadPixels(target, address, target.RowBytes, x, y));
        }

        public Pixels? ReadThumbnail(SKSurface source, int width, int height, int maxSide)
        {
            double scale = Math.Min(1, (double)maxSide / Math.Max(width, height));
            int w = Math.Max(1, (int)Math.Round(width * scale)), h = Math.Max(1, (int)Math.Round(height * scale));
            using var preview = CreateSpatialSurface(w, h);
            if (preview is null) return null;
            using var snapshot = source.Snapshot();
            preview.Canvas.DrawImage(snapshot, SKRect.Create(w, h), new SKSamplingOptions(SKFilterMode.Linear));
            using var timing = renderer.Diagnostics?.Measure("GPU viewport thumbnail readback (CPU)");
            return ReadIntoArray(w, h, (target, address) => preview.ReadPixels(target, address, target.RowBytes, 0, 0));
        }

        private SKImage UploadRasterPatch(Frame frame, Pixels pixels)
        {
            if (pixels.Native is not null || !renderer.strokeDirtyAreas.TryGetValue(pixels, out var edit) ||
                !edit.Previous.TryGetTarget(out var previous) || previous.Width != pixels.Width ||
                previous.Height != pixels.Height) return Upload(pixels);
            var patch = edit.Bounds with { X = edit.Bounds.X - frame.X, Y = edit.Bounds.Y - frame.Y };
            if (patch.X < 0 || patch.Y < 0 || patch.X + patch.Width > pixels.Width || patch.Y + patch.Height > pixels.Height)
                return Upload(pixels);
            return UploadTexturePatch(previous, pixels.Width, pixels.Height, patch, CopyPatch, "raster") ?? Upload(pixels);

            Pixels CopyPatch()
            {
                var bytes = new byte[checked(patch.Width * patch.Height * 4)];
                for (int row = 0; row < patch.Height; row++)
                    pixels.Rgba.AsSpan(((patch.Y + row) * pixels.Width + patch.X) * 4, patch.Width * 4)
                        .CopyTo(bytes.AsSpan(row * patch.Width * 4));
                return new(patch.Width, patch.Height, bytes);
            }
        }

        private SKImage? UploadTexturePatch(Pixels previousKey, int width, int height, Area region,
            Func<Pixels> copyPatch, string kind)
        {
            SKImage? updated = null;
            var diagnostics = renderer.Diagnostics;
            textures.TryUse(previousKey, previous =>
            {
                using var timing = diagnostics?.Measure($"GPU {kind} texture patch submission (CPU)");
                using var surface = CreateSpatialSurface(width, height);
                if (surface is null) return;
                var pixels = copyPatch();
                using var patch = Upload(pixels);
                using var replace = new SKPaint { BlendMode = SKBlendMode.Src };
                surface.Canvas.DrawImage(previous, 0, 0);
                surface.Canvas.DrawImage(patch, region.X, region.Y, replace);
                updated = surface.Snapshot();
                diagnostics?.Count($"GPU partial {kind} texture upload", pixels.Rgba.LongLength);
            });
            return updated;
        }

        private SKImage Upload(Pixels pixels)
        {
            var diagnostics = renderer.Diagnostics;
            SKImage prepared;
            using (diagnostics?.Measure("GPU upload bitmap preparation (CPU)")) prepared = CreateFrameImage(pixels);
            using var image = prepared;
            long start = diagnostics is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            var texture = image.ToTextureImage(context) ??
                throw new InvalidOperationException("Skia could not upload a layer texture.");
            diagnostics?.RecordElapsed("GPU texture upload call (CPU)", start, pixels.Rgba.LongLength);
            return texture;
        }

        public void ReleaseDocument(object owner)
        {
            latestGroups.Remove(owner);
            textures.ReleaseOwner(owner, renderer.Diagnostics);
            if (revisionOwners.Remove(owner, out var layers))
                foreach (var revision in layers.Values) textures.ReleaseOwner(revision.Owner, renderer.Diagnostics);
            if (maskOwners.Remove(owner, out var masks))
                foreach (var revision in masks.Values) textures.ReleaseOwner(revision.Owner, renderer.Diagnostics);
            ReleaseSurface();
            if (!context.IsAbandoned) context.PurgeUnlockedResources(false);
            RecordMemory();
        }

        public void TrimResources()
        {
            using var timing = renderer.Diagnostics?.Measure("GPU resource trim (CPU)");
            textures.Clear(renderer.Diagnostics, "GPU texture cache pressure eviction");
            ReleaseSurface();
            if (!context.IsAbandoned) context.PurgeUnlockedResources(false);
            RecordMemory();
        }

        private void RecordMemory()
        {
            if (renderer.Diagnostics is not { } diagnostics || context.IsAbandoned) return;
            context.GetResourceCacheUsage(out _, out long skiaBytes);
            if (skiaBytes >= budget.ResourceBytes * .9)
                diagnostics.Count("GPU Skia resource cache near configured limit");
            diagnostics.GpuMemory(textures.Bytes, skiaBytes);
        }

        private void ReleaseSurface()
        {
            retainedSurface?.Dispose();
            retainedSurface = null;
            retainedDocument = null;
            retainedDocumentOwner = null;
        }

        public void Dispose()
        {
            ReleaseSurface();
            textures.Dispose();
            renderer.Diagnostics?.GpuMemory(0, 0);
        }
    }

    private sealed class PointwiseUnavailableException : Exception;

    private static Pixels ReadIntoArray(int width, int height, Func<SKImageInfo, IntPtr, bool> read, SKAlphaType alpha = SKAlphaType.Unpremul)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, alpha);
        var bytes = GC.AllocateUninitializedArray<byte>(checked(info.RowBytes * height));
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            if (!read(info, pinned.AddrOfPinnedObject()))
                throw new InvalidOperationException("Could not read the composited image.");
            return new(width, height, bytes);
        }
        finally { pinned.Free(); }
    }

    private static SKImage CreateFrameImage(Pixels pixels)
    {
        using var bitmap = Bitmap(pixels);
        // Let Skia share the native pixels with the image instead of cloning the bitmap again.
        bitmap.SetImmutable();
        return SKImage.FromBitmap(bitmap);
    }

    private sealed class FrameImageCache(long capacity) : IDisposable
    {
        private sealed record Entry(Pixels Source, SKImage Image, long Bytes, HashSet<object>? Owners);
        private readonly LinkedList<Entry> order = new();
        private readonly Dictionary<Pixels, LinkedListNode<Entry>> lookup = new(ReferenceEqualityComparer.Instance);
        private long bytes;
        private readonly HashSet<SKImage> inUse = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<SKImage> deferredDisposals = new(ReferenceEqualityComparer.Instance);

        public long Bytes => bytes;
        public long Evictions { get; private set; }

        public void Use(Pixels pixels, Func<Pixels, SKImage> make, Action<SKImage> draw,
            RenderDiagnostics? diagnostics, string metric, object? owner = null, long? imageBytes = null)
        {
            long size = imageBytes ?? pixels.Rgba.LongLength;
            if (size > capacity)
            {
                diagnostics?.Count(metric + " miss (over budget)");
                using var image = make(pixels);
                draw(image);
                return;
            }
            lock (order)
            {
                if (!lookup.TryGetValue(pixels, out var node))
                {
                    diagnostics?.Count(metric + " miss");
                    var image = make(pixels);
                    while (bytes + size > capacity)
                    {
                        Evictions++;
                        diagnostics?.Count(metric + " eviction", order.Last!.Value.Bytes);
                        Remove(order.Last!);
                    }
                    node = order.AddFirst(new Entry(pixels, image, size, owner is null ? null : new(ReferenceEqualityComparer.Instance)));
                    lookup.Add(pixels, node);
                    bytes += size;
                }
                else
                {
                    diagnostics?.Count(metric + " hit");
                    order.Remove(node);
                    order.AddFirst(node);
                }
                if (owner is not null) node.Value.Owners?.Add(owner);
                Borrow(node.Value.Image, draw);
            }
        }

        public bool TryUse(Pixels pixels, Action<SKImage> draw)
        {
            lock (order)
            {
                if (!lookup.TryGetValue(pixels, out var node)) return false;
                Borrow(node.Value.Image, draw);
                return true;
            }
        }

        private void Borrow(SKImage image, Action<SKImage> draw)
        {
            bool firstBorrow = inUse.Add(image);
            try { draw(image); }
            finally
            {
                if (firstBorrow)
                {
                    inUse.Remove(image);
                    if (deferredDisposals.Remove(image)) image.Dispose();
                }
            }
        }

        private void Remove(LinkedListNode<Entry> node)
        {
            var item = node.Value;
            order.Remove(node);
            lookup.Remove(item.Source);
            bytes -= item.Bytes;
            if (inUse.Contains(item.Image)) deferredDisposals.Add(item.Image);
            else item.Image.Dispose();
        }

        public void RemoveExpiredEffect(Pixels key, RenderDiagnostics? diagnostics)
        {
            lock (order)
                if (lookup.TryGetValue(key, out var node))
                {
                    diagnostics?.Count("GPU expired effect variant release", node.Value.Bytes);
                    Remove(node);
                }
        }

        public void ReleaseOwner(object owner, RenderDiagnostics? diagnostics, string metric = "GPU texture cache document release")
        {
            lock (order)
            {
                var node = order.First;
                while (node is not null)
                {
                    var next = node.Next;
                    if (node.Value.Owners is { } owners && owners.Remove(owner) && owners.Count == 0)
                    {
                        diagnostics?.Count(metric, node.Value.Bytes);
                        Remove(node);
                    }
                    node = next;
                }
            }
        }

        public void Clear(RenderDiagnostics? diagnostics, string metric)
        {
            lock (order)
                while (order.Last is { } node)
                {
                    diagnostics?.Count(metric, node.Value.Bytes);
                    Remove(node);
                }
        }

        public void Dispose() => Clear(null, "");
    }
}
