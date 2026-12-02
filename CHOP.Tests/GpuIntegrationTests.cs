using System.Runtime.InteropServices;
using Chop.Core;
using Chop.Rendering;
using SkiaSharp;
using Xunit;

namespace Chop.Tests;

public sealed class GpuIntegrationTests
{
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
