using Chop.Core;

namespace Chop.Rendering;

public sealed record EffectBenchmarkExecution(EffectKind Effect, long CpuEvaluations, long GpuEvaluations, string Detail);
public sealed record EffectBenchmarkFidelity(int MaxAlphaDelta, double MaxPremultipliedColorDelta);

public static class EffectBenchmarkReport
{
    public static EffectBenchmarkExecution[] Execution(RenderBenchmarkScenario scenario, RenderDiagnosticSnapshot before,
        RenderDiagnosticSnapshot after, bool gpuRequested, string backend)
    {
        long Delta(string key) => (after.Metrics.FirstOrDefault(metric => metric.Name == key)?.Count ?? 0) -
            (before.Metrics.FirstOrDefault(metric => metric.Name == key)?.Count ?? 0);
        return (scenario.ExpectedEffects ?? []).Select(effect =>
        {
            long cpu = Delta($"Effect {effect} (CPU)"), gpu = Delta($"GPU effect · {effect}");
            string prefix = $"GPU effect fallback · {effect} · ";
            var reasons = after.Metrics.Where(item => item.Name.StartsWith(prefix, StringComparison.Ordinal) && Delta(item.Name) > 0)
                .Select(item => item.Name[prefix.Length..]).ToArray();
            long approximate = effect == EffectKind.Glow
                ? Delta("GPU approximate effect · InnerGlow") + Delta("GPU approximate effect · OuterGlow")
                : Delta($"GPU approximate effect · {effect}");
            string detail = (cpu, gpu) switch
            {
                (0, 0) => "No effect evaluation observed (warm reuse when cached)",
                (0, _) => "GPU effect execution",
                (_, > 0) => "Mixed CPU and GPU effect execution",
                _ when !gpuRequested => "CPU reference",
                _ when !backend.Contains("GPU ·", StringComparison.Ordinal) => backend,
                _ when reasons.Length > 0 => $"CPU · {string.Join("; ", reasons)}",
                _ when effect is not (EffectKind.PatternOverlay or EffectKind.GradientOverlay or EffectKind.Stroke or
                    EffectKind.DropShadow or EffectKind.InnerShadow or EffectKind.Glow or EffectKind.GaussianBlur or EffectKind.BevelEmboss) =>
                    "CPU · no GPU implementation for this style",
                _ => "CPU · style eligibility, effect order, or shader resource fallback"
            };
            if (gpu > 0 && approximate > 0) detail += $" · {approximate} approximate GPU evaluations";
            return new EffectBenchmarkExecution(effect, cpu, gpu, detail);
        }).ToArray();
    }

    public static EffectBenchmarkFidelity Compare(Pixels cpu, Pixels candidate)
    {
        if (cpu.Width != candidate.Width || cpu.Height != candidate.Height)
            throw new ArgumentException("Benchmark image dimensions differ.", nameof(candidate));
        int alpha = 0, color = 0;
        for (int offset = 0; offset < cpu.Rgba.Length; offset += 4)
        {
            int a = cpu.Rgba[offset + 3], b = candidate.Rgba[offset + 3];
            alpha = Math.Max(alpha, Math.Abs(a - b));
            for (int channel = 0; channel < 3; channel++)
                color = Math.Max(color, Math.Abs(cpu.Rgba[offset + channel] * a - candidate.Rgba[offset + channel] * b));
        }
        return new(alpha, color / 255d);
    }
}
