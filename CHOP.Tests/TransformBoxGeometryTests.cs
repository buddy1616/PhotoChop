using Chop.Core;
using Xunit;

namespace Chop.Tests;

public sealed class TransformBoxGeometryTests
{
    [Fact]
    public void FreeEdgeResizeKeepsOppositeEdgeFixedInRotatedBox()
    {
        PointD[] corners = [new(20, 10), new(20, 30), new(10, 30), new(10, 10)];
        Assert.Equal(new PointD[] { new(25, 10), new(25, 30), new(10, 30), new(10, 10) },
            TransformBoxGeometry.ResizeEdge(corners, 0, new(5, 9), proportional: false));
    }

    [Fact]
    public void ProportionalResizeAnchorsTheOppositeEdgeMidpoint()
    {
        PointD[] corners = [new(0, 0), new(20, 0), new(20, 10), new(0, 10)];
        Assert.Equal(new PointD[] { new(-5, -5), new(25, -5), new(25, 10), new(-5, 10) },
            TransformBoxGeometry.ResizeEdge(corners, 0, new(3, -5), proportional: true));
    }
}
