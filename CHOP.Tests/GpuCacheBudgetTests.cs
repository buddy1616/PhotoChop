using Chop.Rendering;
using Xunit;

namespace Chop.Tests;

public sealed class GpuCacheBudgetTests
{
    [Theory]
    [InlineData(null, 0, 0, 64, 128)]
    [InlineData(32, 0, 0, 16, 32)]
    [InlineData(8192, 0, 0, 192, 384)]
    [InlineData(512, 96, 160, 96, 160)]
    [InlineData(1024, -10, 4000, 128, 256)]
    public void ChoosesConservativeBudgetsAndAppliesValidOverrides(int? available, int textures, int resources,
        int expectedTextures, int expectedResources)
    {
        var budget = GpuCacheBudget.Choose(available, textures, resources);
        Assert.Equal(expectedTextures * 1048576L, budget.TextureBytes);
        Assert.Equal(expectedResources * 1048576L, budget.ResourceBytes);
    }
}
