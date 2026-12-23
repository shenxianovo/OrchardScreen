using OrchardScreen.Client;
using OrchardScreen.Windows.Input;

namespace OrchardScreen.Windows.Tests;

public class CursorCacheTests
{
    [Theory]
    [InlineData(1f, 28, 40, 5)]
    [InlineData(1.25f, 35, 50, 6)]
    [InlineData(1.5f, 42, 60, 8)]
    [InlineData(2f, 56, 80, 10)]
    public void MacArrowAndHotspotFollowMonitorScale(float scale, int width, int height, int hotspot)
    {
        var arrow = new CursorShape(1, new(5, 5, 28, 40), new byte[28 * 40 * 4]);
        var (geometry, pixels) = CursorCache.Rasterize(arrow, scale);
        Assert.Equal(new Rectangle(hotspot, hotspot, width, height), geometry);
        Assert.Equal(width * height * 4, pixels.Length);
    }

    [Fact]
    public void InterpolatesPremultipliedPixelsWithoutBleedingTransparentColors()
    {
        byte[] source = [0, 0, 255, 255, 255, 0, 0, 0];
        var cursor = new CursorShape(1, new(1, 0, 2, 1), source);
        var (geometry, pixels) = CursorCache.Rasterize(cursor, 2);
        Assert.Equal(new Rectangle(2, 0, 4, 2), geometry);
        byte[] row = [0, 0, 255, 255, 0, 0, 191, 191, 0, 0, 64, 64, 0, 0, 0, 0];
        Assert.Equal<byte>([.. row, .. row], pixels);
        Assert.Equal(255, source[4]);
    }

    [Fact]
    public void EmptyShapeStaysHiddenAtHighDpi()
    {
        var (geometry, pixels) = CursorCache.Rasterize(new(1, default, ReadOnlyMemory<byte>.Empty), 2);
        Assert.Equal(new Rectangle(0, 0, 1, 1), geometry);
        Assert.Equal(new byte[4], pixels);
    }

    [Fact]
    public void MovingBetweenMonitorsRefreshesTheSameCachedShape()
    {
        using var cache = new CursorCache();
        var shape = new CursorShape(1, new(1, 1, 16, 16), new byte[16 * 16 * 4]);
        var original = cache.Get(shape, 1);
        var enlarged = cache.Get(shape, 2);
        Assert.NotSame(original, enlarged);
        Assert.Same(enlarged, cache.Get(shape, 2));
        Assert.NotSame(enlarged, cache.Get(shape, 1));
    }
}
