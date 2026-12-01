namespace Chop.Rendering;

public readonly record struct GpuCacheBudget(int TextureMiB, int ResourceMiB)
{
    public const int MaximumOverrideMiB = 2048;
    private const long MiB = 1024 * 1024;
    public long TextureBytes => TextureMiB * MiB;
    public long ResourceBytes => ResourceMiB * MiB;

    public static GpuCacheBudget Choose(int? reportedAvailableMiB = null, int textureOverrideMiB = 0, int resourceOverrideMiB = 0)
    {
        int available = reportedAvailableMiB ?? 512;
        int textures = Math.Clamp(available / 8, 16, 192);
        int resources = Math.Clamp(available / 4, 32, 384);
        return new(Override(textureOverrideMiB, textures), Override(resourceOverrideMiB, resources));

        static int Override(int value, int automatic) => value is > 0 and <= MaximumOverrideMiB ? value : automatic;
    }
}
