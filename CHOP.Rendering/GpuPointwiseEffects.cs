using System.Runtime.CompilerServices;
using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private static readonly Lazy<SKRuntimeEffect?> PointwiseShader = new(() => Compile(PointwiseSource));
    private const string PointwiseSource = """
        uniform shader inputImage;
        uniform int operation;
        uniform int blendMode;
        uniform float4 paramsA;
        uniform float4 paramsB;

        float hard(float b, float f) { return f <= .5 ? 2*b*f : 1-2*(1-b)*(1-f); }
        float burn(float b, float f) { return b >= 1 ? 1 : f <= 0 ? 0 : 1-min(1,(1-b)/f); }
        float dodge(float b, float f) { return b <= 0 ? 0 : f >= 1 ? 1 : min(1,b/(1-f)); }
        float vivid(float b, float f) { return f < .5 ? burn(b, f*2) : dodge(b, f*2-1); }
        float component(float b, float f) {
            switch (blendMode) {
                case 1: return b*f;
                case 2: return 1-(1-b)*(1-f);
                case 3: return hard(f,b);
                case 4: return min(1,b+f);
                case 5: return min(b,f);
                case 6: return max(b,f);
                case 7: return burn(b,f);
                case 8: return dodge(b,f);
                case 9: return hard(b,f);
                case 10:
                    return f <= .5 ? b-(1-2*f)*b*(1-b) :
                        b+(2*f-1)*((b <= .25 ? ((16*b-12)*b+4)*b : sqrt(b))-b);
                case 11: return abs(b-f);
                case 12: return b+f-2*b*f;
                case 17: return max(0,b+f-1);
                case 18: return clamp(b+2*f-1,0,1);
                case 19: return vivid(b,f);
                case 20: return f < .5 ? min(b,2*f) : max(b,2*f-1);
                case 21: return vivid(b,f) < .5 ? 0 : 1;
                case 22: return max(0,b-f);
                case 23: return f <= 0 ? 1 : min(1,b/f);
                default: return f;
            }
        }

        float low(float3 x) { return min(min(x.r,x.g),x.b); }
        float high(float3 x) { return max(max(x.r,x.g),x.b); }
        float lum(float3 x) { return dot(x,float3(.30,.59,.11)); }
        float sat(float3 x) { return high(x)-low(x); }
        float3 setSat(float3 x,float s) {
            float range=sat(x);
            return range == 0 ? float3(0) : (x-low(x))*s/range;
        }
        float3 setLum(float3 x,float l) {
            x += l-lum(x);
            float lo=low(x), hi=high(x);
            if (lo < 0) x = l+(x-l)*l/(l-lo);
            if (hi > 1) x = l+(x-l)*(1-l)/(hi-l);
            return x;
        }

        float3 overlay(float3 b, float3 f) {
            if (blendMode == 13) return setLum(setSat(f,sat(b)),lum(b));
            if (blendMode == 14) return setLum(setSat(b,sat(f)),lum(b));
            if (blendMode == 15) return setLum(f,lum(b));
            if (blendMode == 16) return setLum(b,lum(f));
            return float3(component(b.r,f.r),component(b.g,f.g),component(b.b,f.b));
        }

        float4 main(float2 p) {
            float4 x = inputImage.eval(p);
            if (operation == 0) {
                x.rgb = mix(x.rgb,overlay(x.rgb,paramsA.rgb),paramsA.a);
                x.a *= paramsB.x;
            } else if (operation == 1) {
                x.rgb = (x.rgb-.5)*paramsA.y+.5+paramsA.x;
            } else if (operation == 2) {
                float3 t = paramsA.xyz;
                x.rgb = float3(dot(x.rgb,t),dot(x.rgb,t.zxy),dot(x.rgb,t.yzx));
                float gray = dot(x.rgb,float3(.2126,.7152,.0722));
                x.rgb = gray+(x.rgb-gray)*paramsA.w;
            } else if (operation == 3) {
                x.rgb = float3(dot(x.rgb,float3(.2126,.7152,.0722)));
            } else {
                x.a *= paramsA.x;
            }
            // CPU effects store each step back to straight RGBA8 before the next operation.
            return floor(clamp(x,0,1)*255+.5)/255;
        }
        """;

    private static readonly Lazy<SKRuntimeEffect?> GradientShader = new(() => Compile(PointwiseSource
        .Replace("uniform float4 paramsB;", """
            uniform float4 paramsB;
            uniform float4 colors[8];
            uniform float positions[8];
            """, StringComparison.Ordinal)
        .Replace("if (operation == 0) {", """
            if (operation == 5) {
                float position = clamp(dot(p - paramsB.yz, paramsA.xy) + .5, 0, 1);
                float4 ink = colors[0];
                for (int i = 1; i < 8; ++i) {
                    float t = (position - positions[i-1]) / (positions[i] - positions[i-1]);
                    ink = mix(ink, colors[i], clamp(t, 0, 1));
                }
                x.rgb = mix(x.rgb, overlay(x.rgb, ink.rgb), ink.a * paramsA.z);
            } else if (operation == 0) {
            """, StringComparison.Ordinal)));

    private static readonly Lazy<SKRuntimeEffect?> PremultiplyShader = new(() => Compile("""
        uniform shader inputImage;
        float4 main(float2 p) {
            float4 x = inputImage.eval(p);
            return float4(x.rgb*x.a,x.a);
        }
        """));

    public static string GpuRuntimeEffectStatus =>
        $"Pointwise: {Status(PointwiseShader)}; gradient: {Status(GradientShader)}.";

    private static string Status(Lazy<SKRuntimeEffect?> effect) =>
        !effect.IsValueCreated ? "cold" : effect.Value is null ? "unavailable" : "initialized";

    private static SKRuntimeEffect? Compile(string source)
    {
        var shader = SKRuntimeEffect.CreateShader(source, out string errors);
        if (shader is null) System.Diagnostics.Debug.WriteLine($"CHOP effect shader: {errors}");
        return shader;
    }

    private static bool CanRunPointwise(Effect effect) => effect.Kind switch
    {
        EffectKind.ColorOverlay => effect.CmykInk is null,
        EffectKind.GradientOverlay => !effect.ProfiledCmykStyle && effect.Stops is { Length: >= 2 and <= 8 },
        EffectKind.BrightnessContrast or EffectKind.HueSaturation or EffectKind.Grayscale or EffectKind.Opacity => true,
        _ => false
    };

    private static SKShader? BuildPointwiseShader(SKImage source, Effect[] effects)
    {
        if (PointwiseShader.Value is not { } pointwise || PremultiplyShader.Value is not { } premultiply ||
            source.AlphaType is not (SKAlphaType.Unpremul or SKAlphaType.Opaque)) return null;
        var shader = source.ToRawShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
            new SKSamplingOptions(SKFilterMode.Nearest));
        if (shader is null) return null;
        try
        {
            foreach (var effect in effects)
            {
                var effectShader = effect.Kind == EffectKind.GradientOverlay ? GradientShader.Value : pointwise;
                if (effectShader is null) return null;
                var uniforms = new SKRuntimeEffectUniforms(effectShader);
                float[] a = new float[4], b = new float[4];
                int operation;
                switch (effect.Kind)
                {
                    case EffectKind.ColorOverlay:
                        operation = 0;
                        var ink = PixelValue.FromArgb(Format.Color(effect.Ink));
                        bool replaces = ReducesOverlayCoverage(effect);
                        a = [(float)ink.R, (float)ink.G, (float)ink.B, (float)((replaces ? 1 : ink.A) * effect.Opacity)];
                        b[0] = (float)(replaces ? 1 - effect.Opacity * (1 - ink.A) : 1);
                        break;
                    case EffectKind.GradientOverlay:
                        operation = 5;
                        double radians = effect.A * Math.PI / 180;
                        double dx = Math.Cos(radians), dy = Math.Sin(radians);
                        double extent = Math.Max(1, Math.Abs(dx) * (source.Width - 1) + Math.Abs(dy) * (source.Height - 1));
                        a[0] = (float)(dx / extent);
                        a[1] = (float)(dy / extent);
                        a[2] = (float)effect.Opacity;
                        b[1] = source.Width / 2f;
                        b[2] = source.Height / 2f;
                        float[] colors = new float[32], positions = new float[8];
                        var stops = effect.Stops!;
                        for (int i = 0; i < 8; i++)
                        {
                            var stop = stops[Math.Min(i, stops.Length - 1)];
                            var color = PixelValue.FromArgb(Format.Color(stop.Color));
                            positions[i] = i < stops.Length ? (float)stop.Position : i - stops.Length + 2;
                            colors[i * 4] = (float)color.R;
                            colors[i * 4 + 1] = (float)color.G;
                            colors[i * 4 + 2] = (float)color.B;
                            colors[i * 4 + 3] = (float)color.A;
                        }
                        uniforms["colors"] = colors;
                        uniforms["positions"] = positions;
                        break;
                    case EffectKind.BrightnessContrast:
                        operation = 1;
                        a[0] = (float)effect.A;
                        a[1] = (float)((1 + effect.B) / Math.Max(.01, 1 - effect.B));
                        break;
                    case EffectKind.HueSaturation:
                        operation = 2;
                        double angle = effect.A * Math.PI / 180;
                        a = [(float)((1 + 2 * Math.Cos(angle)) / 3),
                             (float)((1 - Math.Cos(angle) - Math.Sqrt(3) * Math.Sin(angle)) / 3),
                             (float)((1 - Math.Cos(angle) + Math.Sqrt(3) * Math.Sin(angle)) / 3),
                             (float)(1 + effect.B)];
                        break;
                    case EffectKind.Grayscale:
                        operation = 3;
                        break;
                    default:
                        operation = 4;
                        a[0] = (float)effect.A;
                        break;
                }
                uniforms["operation"] = operation;
                uniforms["blendMode"] = (int)effect.Mode;
                uniforms["paramsA"] = a;
                uniforms["paramsB"] = b;
                var stage = effectShader.ToShader(uniforms, new SKRuntimeEffectChildren(effectShader) { ["inputImage"] = shader });
                if (stage is null) return null;
                shader.Dispose();
                shader = stage;
            }
            return premultiply.ToShader(new SKRuntimeEffectUniforms(premultiply),
                new SKRuntimeEffectChildren(premultiply) { ["inputImage"] = shader });
        }
        finally { shader.Dispose(); }
    }

    internal static Pixels? EvaluatePointwiseShader(Pixels source, Effect[] effects)
    {
        using var image = CreateFrameImage(source);
        using var shader = BuildPointwiseShader(image, effects);
        if (shader is null) return null;
        using var bitmap = Surface(source.Width, source.Height);
        using var canvas = new SKCanvas(bitmap);
        DrawPointwiseShader(canvas, shader);
        canvas.Flush();
        return Unpremultiply(bitmap);
    }

    private static void DrawPointwiseShader(SKCanvas canvas, SKShader shader)
    {
        using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
        canvas.DrawPaint(paint);
    }

    private sealed class EffectTextureKeys
    {
        private readonly List<(Effect[] Effects, Pixels Key)> entries = [];

        public Pixels Get(Pixels pixels, Effect[] effects, out Pixels? expired)
        {
            expired = null;
            int index = entries.FindIndex(entry => entry.Effects.SequenceEqual(effects));
            if (index >= 0) return entries[index].Key;
            if (entries.Count == 8)
            {
                expired = entries[0].Key;
                entries.RemoveAt(0);
            }
            var key = pixels with { };
            entries.Add((effects, key));
            return key;
        }
    }
}
