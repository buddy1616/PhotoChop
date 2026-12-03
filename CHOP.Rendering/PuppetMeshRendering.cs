using Chop.Core;
using SkiaSharp;

namespace Chop.Rendering;

public sealed partial class SkiaRenderer
{
    private sealed class MeshCache
    {
        public PuppetMesh? Mesh;
        public RasterEdit? Raster;
        public SKRect? Bounds;
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pixels, MeshCache> puppetMeshes = new();

    public SKRect? PuppetMeshBounds(Layer artwork)
    {
        if (ResolveRaster(artwork) is not { } raster) return null;
        var cache = puppetMeshes.GetOrCreateValue(raster.Pixels);
        lock (cache)
        {
            var bounds = cache.Bounds ??= ContentBounds(raster.Pixels, 0, 0);
            if (bounds.IsEmpty) return null;
            bounds.Offset(raster.X, raster.Y);
            return bounds;
        }
    }

    private Layer DeformPuppetArtwork(Layer part)
    {
        var rig = part.PuppetPart!;
        var mesh = rig.Mesh!;
        return part with { Children = part.Children.Select(art =>
        {
            if (art.Id != rig.ActiveVariant || art.Kind != LayerKind.Raster || ResolveRaster(art) is not { } original)
                return art;
            var cache = puppetMeshes.GetOrCreateValue(original.Pixels);
            RasterEdit warped;
            lock (cache)
            {
                if (cache.Mesh != mesh || cache.Raster is null)
                {
                    var source = original.Pixels;
                    var bounds = cache.Bounds ??= ContentBounds(source, 0, 0);
                    if (bounds.IsEmpty) return art;
                    int bx = (int)bounds.Left, by = (int)bounds.Top, width = (int)bounds.Width, height = (int)bounds.Height;
                    var crop = new PixelBuffer(width, height, PixelBuffer.Settings(source));
                    for (int y = 0; y < height; y++) crop.Copy(source, (by + y) * source.Width + bx, y * width, width);
                    var result = WarpPuppetPixels(crop.Finish(), mesh);
                    cache.Raster = result with { X = result.X + bx, Y = result.Y + by };
                    cache.Mesh = mesh;
                }
                warped = cache.Raster;
            }
            return art with { Pixels = warped.Pixels, PixelShifts = [],
                RasterX = original.X + warped.X, RasterY = original.Y + warped.Y };
        }).ToArray() };
    }

    private static RasterEdit WarpPuppetPixels(Pixels pixels, PuppetMesh mesh)
    {
        var points = new SKPoint[9];
        var uv = new SKPoint[9];
        for (int i = 0; i < points.Length; i++)
        {
            double x = (i % 3) / 2d, y = (i / 3) / 2d;
            var offset = mesh.Offsets[i];
            points[i] = new((float)((x + offset.X) * pixels.Width), (float)((y + offset.Y) * pixels.Height));
            uv[i] = new((float)(x * pixels.Width), (float)(y * pixels.Height));
        }
        int left = (int)Math.Floor(points.Min(point => point.X)), top = (int)Math.Floor(points.Min(point => point.Y));
        int width = Math.Max(1, (int)Math.Ceiling(points.Max(point => point.X)) - left);
        int height = Math.Max(1, (int)Math.Ceiling(points.Max(point => point.Y)) - top);
        Format.Dimensions(width, height);
        ushort[] triangles = [0,1,4, 0,4,3, 1,2,5, 1,5,4, 3,4,7, 3,7,6, 4,5,8, 4,8,7];
        var precision = WorkingPrecision(pixels);
        using var source = RasterBitmap(pixels, precision);
        using var shader = SKShader.CreateBitmap(source, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        using var surface = Surface(width, height, precision);
        using var canvas = new SKCanvas(surface);
        using var paint = new SKPaint { Shader = shader };
        using var vertices = SKVertices.CreateCopy(SKVertexMode.Triangles, points, uv, null, triangles);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(-left, -top);
        canvas.DrawVertices(vertices, SKBlendMode.SrcOver, paint);
        canvas.Flush();
        return new(Unpremultiply(surface, precision), left, top);
    }
}
