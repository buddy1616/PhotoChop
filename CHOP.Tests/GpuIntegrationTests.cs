using System.Runtime.InteropServices;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;
using Xunit;

namespace Chop.Tests;

public sealed class GpuIntegrationTests
{
    [EglFact]
    public void ImportedPhotoAdjustmentsInsideGroupUseGpuPreview()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var input = new Pixels(2, 1, [180, 140, 100, 255, 100, 180, 220, 255]);
        var native = PixelBuffer.Convert(input, new(ChannelColorMode.Rgb, ChannelDepth.Bit16));
        var photo = new Layer("photo", "Photo", LayerKind.Raster) { Pixels = native };
        var group = new Layer("group", "Group", LayerKind.Group) { Children = [photo] };
        var document = new Document("test", 1024, 1024)
        {
            Color = new(ChannelColorMode.Rgb, ChannelDepth.Bit16), Layers = [group]
        };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var owner = new object();
        foreach (var effect in new[]
        {
            new Effect("hue", EffectKind.HueSaturation, A: 60, B: .5),
            new Effect("tint", EffectKind.ColorOverlay, Mode: Blend.Multiply, Ink: "#FFFF0000")
        })
        {
            var changed = document.ReplaceLayer("photo", photo with { Effects = [effect] });
            Assert.Null(SkiaRenderer.GpuIneligibilityReason(changed));
            var result = Assert.IsType<Pixels>(gpu.Composite(changed, cacheOwner: owner));
            var fidelity = EffectBenchmarkReport.Compare(renderer.Composite(changed), result);
            Assert.InRange(fidelity.MaxPremultipliedColorDelta, 0, 3);
            Assert.Contains(renderer.Diagnostics!.Snapshot().Metrics, metric => metric.Name == $"GPU effect · {effect.Kind}");
        }
    }

    [EglFact]
    public void ImportedPhotoColorOverlayUpdatesGpuPreviewAndMatchesCpu()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var engine = new CommandEngine(renderer);
        var source = new Pixels(2, 1, [180, 140, 100, 255, 100, 180, 220, 255]);
        engine.Execute(Command.Of("document.importImage", new ImageImportArgs("photo", "Photo", Data: renderer.EncodePng(source))));
        var doc = engine.Current! with { Width = 1024, Height = 1024 };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var owner = new object();
        var initial = renderer.Composite(doc);
        foreach (var mode in new[] { Blend.Normal, Blend.Multiply, Blend.Color })
        {
            var effect = new Effect("tint", EffectKind.ColorOverlay, Mode: mode, Ink: "#FFFF0000");
            var preview = engine.Preview(doc, Command.Of("effect.add", effect, "photo"));
            var result = Assert.IsType<Pixels>(gpu.Composite(preview, cacheOwner: owner));
            Assert.False(initial.Rgba.AsSpan(0, 8).SequenceEqual(result.Rgba.AsSpan(0, 8)));
            var fidelity = EffectBenchmarkReport.Compare(renderer.Composite(preview), result);
            Assert.InRange(fidelity.MaxPremultipliedColorDelta, 0, 2);
        }
        Assert.Contains(renderer.Diagnostics!.Snapshot().Metrics, metric => metric.Name == "GPU effect · ColorOverlay");
    }

    [EglFact]
    public void PosedPuppetRendersOnGpuWithCpuFidelity()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var engine = PuppetTests.Assembly(renderer, 1024);
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var owner = new object();
        Assert.NotNull(gpu.Composite(engine.Current!, cacheOwner: owner));
        engine.Execute(Command.Of("puppet.joint", new PuppetJoint(Rotation: 90), "arm"));
        var posed = engine.Current!;
        var actual = Assert.IsType<Pixels>(gpu.Composite(posed, cacheOwner: owner));
        Assert.Contains(renderer.Diagnostics.Snapshot().Metrics, metric => metric.Name == "GPU dirty region composite");
        var fidelity = EffectBenchmarkReport.Compare(renderer.Composite(posed), actual);
        Assert.InRange(fidelity.MaxAlphaDelta, 0, 2);
        Assert.InRange(fidelity.MaxPremultipliedColorDelta, 0, 2);
    }

    [EglFact]
    public void SpatialAndPointwiseStylesStayResidentAndRespectCpuOverrides()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var reference = new SkiaRenderer();
        var fixture = RenderBenchmarkWorkload.CreateDocument(384, 256) with { Width = 1024, Height = 1024 };
        var scenario = RenderBenchmarkWorkload.Phase4Scenarios.Single(item => item.Name == "Stacked Layer Styles / initial application");
        var target = scenario.Prepare(new CommandEngine(renderer), fixture, 0);
        using (var compositor = renderer.CreateGpuCompositor(egl.Skia))
        {
            var before = renderer.Diagnostics.Snapshot();
            var actual = Assert.IsType<Pixels>(compositor.Composite(target));
            var report = EffectBenchmarkReport.Execution(scenario, before, renderer.Diagnostics.Snapshot(), true, "GPU · OpenGL");
            Assert.All(report, effect => Assert.Equal((0L, 1L), (effect.CpuEvaluations, effect.GpuEvaluations)));
            var fidelity = EffectBenchmarkReport.Compare(reference.Composite(target), actual);
            Assert.InRange(fidelity.MaxAlphaDelta, 0, 3);
            Assert.InRange(fidelity.MaxPremultipliedColorDelta, 0, 10);
            Assert.Equal(actual.Rgba, compositor.Composite(target)!.Rgba);
        }
        using (var compositor = renderer.CreateGpuCompositor(egl.Skia, effects: new([EffectKind.DropShadow])))
        {
            var before = renderer.Diagnostics.Snapshot();
            Assert.NotNull(compositor.Composite(target with
            {
                Layers = target.Layers.Select(layer => layer.Id == "layer-1" ? layer with
                { Effects = layer.Effects.Select(effect => effect with { Opacity = .9 }).ToArray() } : layer).ToArray()
            }));
            var report = EffectBenchmarkReport.Execution(scenario, before, renderer.Diagnostics.Snapshot(), true, "GPU · OpenGL");
            var shadow = Assert.Single(report, item => item.Effect == EffectKind.DropShadow);
            Assert.Equal((1L, 0L), (shadow.CpuEvaluations, shadow.GpuEvaluations));
        }
    }

    [EglFact]
    public void SharedSurfaceCallbackBypassesReadbackAndDirtyEditsMatchFreshGpuComposition()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var engine = new CommandEngine(renderer);
        var document = RenderBenchmarkWorkload.CreateDocument(1024, 1024);
        foreach (var kind in new[] { "raster", "mask" })
        {
            var scenario = RenderBenchmarkWorkload.Scenarios.Single(item => item.Name == $"Consecutive {kind} strokes");
            var prior = scenario.Start!(engine, document);
            using var gpu = renderer.CreateGpuCompositor(egl.Skia);
            var owner = new object();
            Assert.True(gpu.Present(prior, surface =>
            {
                using var image = surface.Snapshot();
                Assert.True(image.IsTextureBacked);
                return true;
            }, owner));
            Assert.DoesNotContain(renderer.Diagnostics.Snapshot().Metrics, metric => metric.Name.StartsWith("GPU readback") && kind == "raster");
            var target = scenario.Prepare(engine, prior, 1);
            var dirty = Assert.IsType<Pixels>(gpu.Composite(target, cacheOwner: owner));
            var advance = scenario.Prepare(engine, target, 2);
            var next = Assert.IsType<Pixels>(gpu.Composite(advance, cacheOwner: owner));
            using var reference = renderer.CreateGpuCompositor(egl.Skia);
            Assert.Equal(reference.Composite(target)!.Rgba, dirty.Rgba);
            Assert.Equal(reference.Composite(advance)!.Rgba, next.Rgba);
            Assert.Equal(reference.Composite(prior)!.Rgba, gpu.Composite(prior, cacheOwner: owner)!.Rgba);
            var metrics = renderer.Diagnostics.Snapshot().Metrics;
            Assert.Contains(metrics, metric => metric.Name == "GPU dirty region composite");
            Assert.Contains(metrics, metric => metric.Name == $"GPU partial {kind} texture upload");
        }
    }

    [EglFact]
    public void ClippedTransformedLayerUsesBothMasksAndOrderedBevelAndStroke()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var fixture = RenderBenchmarkWorkload.CreateDocument(256, 240) with { Width = 1024, Height = 1024 };
        var basis = fixture.Layers[1] with { Effects = [] };
        foreach (var alignment in Enum.GetValues<StrokeAlignment>())
        {
            var styled = fixture.Layers[2] with
            {
                Clipped = true, Transform = new(X: -22, Rotation: 5),
                Mask = new(65, 65, Enumerable.Repeat((byte)200, 65 * 65).ToArray(), 60, 60),
                VectorMask = new([new([new(new(49, 49)), new(new(160, 49)), new(new(160, 139)), new(new(49, 139))], true)]),
                Effects = [
                    new("stroke", EffectKind.Stroke, A: 3, B: 25, Ink: "#FF111111", Mode: Blend.Multiply,
                        Alignment: StrokeAlignment.Center, Stops: [new(0, "#FFF00000"), new(1, "#FF002060")]),
                    new("bevel", EffectKind.BevelEmboss, A: 38, B: 42, Size: 4, Alignment: alignment,
                        Lighting: new(Technique: BevelTechnique.ChiselHard))
                ]
            };
            var doc = fixture with { Layers = [fixture.Layers[0], basis, styled] };
            var actual = Assert.IsType<Pixels>(gpu.Composite(doc));
            var fidelity = EffectBenchmarkReport.Compare(new SkiaRenderer().Composite(doc), actual);
            Assert.InRange(fidelity.MaxAlphaDelta, 0, 4);
            Assert.InRange(fidelity.MaxPremultipliedColorDelta, 0, 30);
        }
        var metrics = renderer.Diagnostics.Snapshot().Metrics;
        foreach (var metric in new[] { "GPU effect · Stroke", "GPU effect · BevelEmboss", "GPU vector mask application",
            "GPU raster mask application", "GPU clipping stack" })
            Assert.Contains(metrics, item => item.Name == metric);
        Assert.DoesNotContain(metrics, item => item.Name is "Effect Stroke (CPU)" or "Effect BevelEmboss (CPU)");
    }

    [EglFact]
    public void DirtyClippingStackMatchesFullRenderAfterTransformedMaskEdit()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var fixture = RenderBenchmarkWorkload.CreateDocument(1024, 1024);
        var basis = fixture.Layers[1] with { Effects = [], Transform = new(5, 9, Rotation: 3),
            Mask = new(110, 105, Enumerable.Repeat((byte)255, 110 * 105).ToArray(), 104, 98) };
        var prior = fixture with { Layers = [fixture.Layers[0], basis, fixture.Layers[2] with { Effects = [], Clipped = true }] };
        var stroke = new StrokeArgs([new(130, 130), new(145, 135)], 12, .8, .7, "#FF000000", false);
        var target = prior.ReplaceLayer(basis.Id, basis with { Mask = renderer.PaintMask(prior, basis, stroke) });
        var owner = new object();
        var first = Assert.IsType<Pixels>(gpu.Composite(prior, cacheOwner: owner));
        var updated = Assert.IsType<Pixels>(gpu.Composite(target, cacheOwner: owner));
        using var fresh = renderer.CreateGpuCompositor(egl.Skia);
        Assert.NotEqual(first.Rgba, updated.Rgba);
        Assert.Equal(fresh.Composite(target)!.Rgba, updated.Rgba);
        Assert.Contains(renderer.Diagnostics.Snapshot().Metrics, item => item.Name == "GPU dirty region composite");
    }

    [EglFact]
    public void LocalStrokeRespectsBlurPaddingAndBlendedGlowUsesBackdrop()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var fixture = RenderBenchmarkWorkload.CreateDocument(1024, 1024);
        var layer = fixture.Layers[1] with { Effects = [
            new("blur", EffectKind.GaussianBlur, A: 3),
            new("glow", EffectKind.Glow, Size: 12, Alignment: StrokeAlignment.Outside, Mode: Blend.Multiply, Ink: "#FFE36335")
        ] };
        var before = fixture with { Layers = [fixture.Layers[0], layer] };
        var stroke = new StrokeArgs([new(155, 146), new(172, 150)], 15, .8, .7, "#FFFF0000", false);
        var target = before.ReplaceLayer(layer.Id, layer with { Pixels = renderer.Stroke(before, layer, stroke) });
        var owner = new object();
        Assert.NotNull(gpu.Composite(before, cacheOwner: owner));
        var patched = Assert.IsType<Pixels>(gpu.Composite(target, cacheOwner: owner));
        using var fresh = renderer.CreateGpuCompositor(egl.Skia);
        Assert.Equal(fresh.Composite(target)!.Rgba, patched.Rgba);
        var cpu = new SkiaRenderer().Composite(target);
        Assert.InRange(EffectBenchmarkReport.Compare(cpu, patched).MaxPremultipliedColorDelta, 0, 10);
        var metrics = renderer.Diagnostics.Snapshot().Metrics;
        Assert.Contains(metrics, item => item.Name == "GPU dirty region composite");
        Assert.Contains(metrics, item => item.Name == "GPU effect · Glow");
        Assert.DoesNotContain(metrics, item => item.Name == "Effect Glow (CPU)");
    }

    [EglFact]
    public void MaskedStyledGroupKeepsChildAndGroupEffectsOnGpu()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var fixture = RenderBenchmarkWorkload.CreateDocument(240, 240) with { Width = 1024, Height = 1024 };
        var member = fixture.Layers[1] with { Effects = [new("stroke", EffectKind.Stroke, A: 3, Ink: "#FF7711D3")] };
        var group = new Layer("group", "Group", LayerKind.Group)
        {
            Children = [member], Clipped = true, Opacity = .8, FillOpacity = .9,
            Mask = new(120, 120, Enumerable.Repeat((byte)192, 120 * 120).ToArray(), 32, 32, 0),
            VectorMask = new([new([new(new(30, 30)), new(new(155, 30)), new(new(155, 155)), new(new(30, 155))], true)]),
            Effects = [new("center-glow", EffectKind.Glow, Size: 5, Alignment: StrokeAlignment.Center, Ink: "#FF0020EE")]
        };
        var document = fixture with { Layers = [fixture.Layers[0], fixture.Layers[2] with { Effects = [] }, group] };
        var actual = Assert.IsType<Pixels>(gpu.Composite(document));
        var fidelity = EffectBenchmarkReport.Compare(new SkiaRenderer().Composite(document), actual);
        Assert.InRange(fidelity.MaxAlphaDelta, 0, 4);
        Assert.InRange(fidelity.MaxPremultipliedColorDelta, 0, 12);
        var metrics = renderer.Diagnostics.Snapshot().Metrics;
        Assert.Contains(metrics, item => item.Name == "GPU isolated group");
        Assert.Contains(metrics, item => item.Name == "GPU effect · Glow");
        Assert.Contains(metrics, item => item.Name == "GPU effect · Stroke");
        Assert.DoesNotContain(metrics, item => item.Name is "Effect Glow (CPU)" or "Effect Stroke (CPU)");
    }

    [EglFact]
    public void GradientOnRgb16FillUsesTheGpuPreviewPath()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var background = new Layer("bg", "Background", LayerKind.Fill)
            { Width = 1024, Height = 1024, Color = "#FF111111" };
        var fill = background with
        {
            Id = "gradient",
            Effects = [new("overlay", EffectKind.GradientOverlay, A: 35,
                Stops: [new(0, "#FF0B1838"), new(1, "#FF68839C")])]
        };
        var doc = new Document("test", 1024, 1024)
            { Color = new(ChannelColorMode.Rgb, ChannelDepth.Bit16), Layers = [background, fill] };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var pixels = Assert.IsType<Pixels>(gpu.Composite(doc));
        Assert.Contains(renderer.Diagnostics.Snapshot().Metrics, item => item.Name == "GPU effect · GradientOverlay");
        var fidelity = EffectBenchmarkReport.Compare(renderer.Composite(doc), pixels);
        Assert.Equal(0, fidelity.MaxAlphaDelta);
        Assert.InRange(fidelity.MaxPremultipliedColorDelta, 0, 2);
    }

    [EglFact]
    public void TranslatedMaskedGroupUsesGpuInRgb16Preview()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var background = new Layer("bg", "Background", LayerKind.Fill)
            { Width = 1024, Height = 1024, Color = "#FF111111" };
        var child = new Layer("art", "Art", LayerKind.Rectangle)
            { Width = 60, Height = 80, Transform = new(4, 11), Color = "#CFF54578" };
        var group = new Layer("group", "Group", LayerKind.Group)
        {
            Placement = new(38, 62), Children = [child],
            Mask = new(20, 20, Enumerable.Repeat((byte)80, 400).ToArray(), X: 7, Y: 12, Outside: 0)
        };
        var document = new Document("test", 1024, 1024)
            { Color = new(ChannelColorMode.Rgb, ChannelDepth.Bit16), Layers = [background, group] };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var owner = new object();
        var accelerated = Assert.IsType<Pixels>(gpu.Composite(document, cacheOwner: owner));
        Assert.Contains(renderer.Diagnostics.Snapshot().Metrics, item => item.Name == "GPU isolated group");
        var fidelity = EffectBenchmarkReport.Compare(renderer.Composite(document), accelerated);
        Assert.Equal(0, fidelity.MaxAlphaDelta);
        Assert.InRange(fidelity.MaxPremultipliedColorDelta, 0, 2);
        var moved = document with
        {
            Layers = [background, group with { Children = [child with { Transform = new(18, 15) }] }]
        };
        var changed = Assert.IsType<Pixels>(gpu.Composite(moved, cacheOwner: owner));
        Assert.InRange(EffectBenchmarkReport.Compare(renderer.Composite(moved), changed).MaxPremultipliedColorDelta, 0, 2);
        var metrics = renderer.Diagnostics.Snapshot().Metrics;
        Assert.Contains(metrics, metric => metric.Name == "GPU masked group avoided surface bytes");
        Assert.Contains(metrics, metric => metric.Name == "GPU expired effect variant release");
    }

    [EglFact]
    public void PackedAnimatedFillMatchesTheExpandedGpuFrame()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var background = new Layer("background", "Background", LayerKind.Fill)
            { Width = 1024, Height = 1024, Color = "#FF283450" };
        var fill = background with
        {
            Id = "fill", Color = "#B5000000", Opacity = .8, Placement = new(13, 11),
            Effects = [new("noise", EffectKind.Noise, A: .16, Size: 3), new("blur", EffectKind.MotionBlur, A: 23)]
        };
        var document = new Document("test", 1024, 1024)
            { Color = new(ChannelColorMode.Rgb, ChannelDepth.Bit16), Layers = [background, fill] };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var expanded = Assert.IsType<Pixels>(gpu.Composite(document));
        var packed = Assert.IsType<Pixels>(gpu.Composite(document, premultiplied: true));
        var diagnostics = renderer.Diagnostics.Snapshot().Metrics;
        Assert.Contains(diagnostics, metric => metric.Name == "GPU packed fill draw");
        Assert.Equal(expanded.Rgba, packed.Rgba);
    }

    [EglFact]
    public void VideoReadbackAlreadyHasBlackCompositedColorChannels()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer();
        var layer = new Layer("art", "Art", LayerKind.Rectangle)
            { Width = 100, Height = 100, Color = "#8055AAFF" };
        var background = layer with { Id = "bg", Color = "#00000000" };
        var document = new Document("test", 1024, 1024) { Layers = [background, layer] };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var frame = Assert.IsType<Pixels>(gpu.Composite(document, premultiplied: true));
        Assert.Equal(new byte[] { 43, 85, 128, 128 }, frame.Rgba.Take(4));
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, frame.Rgba.Skip(4 * 100).Take(4));
    }

    [EglFact]
    public void DirectMaskedRasterMatchesIsolatedGroupRendering()
    {
        using var egl = new EglContext();
        var renderer = new SkiaRenderer { Diagnostics = new() };
        var fill = new Layer("background", "Background", LayerKind.Fill)
            { Width = 1024, Height = 1024, Color = "#FF283450" };
        var pixels = new Pixels(40, 40, Enumerable.Range(0, 40 * 40 * 4).Select(i => (byte)(i * 37 % 253)).ToArray());
        var art = new Layer("art", "Baked text", LayerKind.Raster)
            { Pixels = pixels, Transform = new(2.25, 3.5, 1.3, 1.3) };
        var group = new Layer("group", "Group", LayerKind.Group)
        {
            Placement = new(23, 19), Children = [art],
            Mask = new(33, 38, Enumerable.Range(0, 33 * 38).Select(i => (byte)(i % 255)).ToArray(), Outside: 112)
        };
        var document = new Document("test", 1024, 1024)
            { Color = new(ChannelColorMode.Rgb, ChannelDepth.Bit16), Layers = [fill, group] };
        using var gpu = renderer.CreateGpuCompositor(egl.Skia);
        var actual = Assert.IsType<Pixels>(gpu.Composite(document));
        Assert.Contains(renderer.Diagnostics.Snapshot().Metrics, item => item.Name == "GPU direct masked group");
        var fidelity = EffectBenchmarkReport.Compare(renderer.Composite(document), actual);
        Assert.Equal(0, fidelity.MaxAlphaDelta);
        Assert.InRange(fidelity.MaxPremultipliedColorDelta, 0, 2);
    }

    private sealed class EglFactAttribute : FactAttribute
    {
        public EglFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("CHOP_TEST_EGL") != "1")
                Skip = "Set CHOP_TEST_EGL=1 with a Linux OpenGL EGL implementation to run GPU integration tests.";
        }
    }

    private sealed class EglContext : IDisposable
    {
        private readonly nint display, surface, context;
        private readonly GRGlInterface gl;
        internal GRContext Skia { get; }

        internal EglContext()
        {
            display = eglGetDisplay(0);
            if (eglInitialize(display, out _, out _) == 0 || eglBindAPI(0x30A2) == 0 ||
                eglChooseConfig(display, [0x3033, 1, 0x3040, 8, 0x3038], out var config, 1, out int count) == 0 || count == 0)
                throw new InvalidOperationException("EGL OpenGL configuration is unavailable.");
            surface = eglCreatePbufferSurface(display, config, [0x3057, 8, 0x3056, 8, 0x3038]);
            context = eglCreateContext(display, config, 0, [0x3038]);
            if (surface == 0 || context == 0 || eglMakeCurrent(display, surface, surface, context) == 0)
                throw new InvalidOperationException("EGL OpenGL context is unavailable.");
            gl = GRGlInterface.CreateOpenGl(eglGetProcAddress);
            Skia = GRContext.CreateGl(gl) ?? throw new InvalidOperationException("Skia OpenGL is unavailable.");
        }

        public void Dispose()
        {
            Skia.Dispose();
            gl.Dispose();
            eglMakeCurrent(display, 0, 0, 0);
            eglDestroyContext(display, context);
            eglDestroySurface(display, surface);
            eglTerminate(display);
        }

        private const string Egl = "libEGL.so.1";
        [DllImport(Egl)] private static extern nint eglGetDisplay(nint display);
        [DllImport(Egl)] private static extern uint eglInitialize(nint display, out int major, out int minor);
        [DllImport(Egl)] private static extern uint eglBindAPI(uint api);
        [DllImport(Egl)] private static extern uint eglChooseConfig(nint display, int[] attributes, out nint config, int size, out int count);
        [DllImport(Egl)] private static extern nint eglCreatePbufferSurface(nint display, nint config, int[] attributes);
        [DllImport(Egl)] private static extern nint eglCreateContext(nint display, nint config, nint share, int[] attributes);
        [DllImport(Egl)] private static extern uint eglMakeCurrent(nint display, nint draw, nint read, nint context);
        [DllImport(Egl)] private static extern nint eglGetProcAddress(string name);
        [DllImport(Egl)] private static extern uint eglDestroyContext(nint display, nint context);
        [DllImport(Egl)] private static extern uint eglDestroySurface(nint display, nint surface);
        [DllImport(Egl)] private static extern uint eglTerminate(nint display);
    }
}
