using Suryacast.Core.Input;

namespace Suryacast.Core.Tests
{
    public class ViewportTouchMapperTests
    {
        [Fact]
        public void MapPortraitVideoInWidescreenViewport_IgnoresLeftRightBlackBars_MapsCenterTo05()
        {
            // viewport = 1600x900, video = 1080x2400 -> rendered width 405, x in [597.5, 1002.5]
            bool leftBarHit = ViewportTouchMapper.TryMapToVideo(200, 450, 1600, 900, 1080, 2400, out _, out _);
            Assert.False(leftBarHit);

            bool rightBarHit = ViewportTouchMapper.TryMapToVideo(1400, 450, 1600, 900, 1080, 2400, out _, out _);
            Assert.False(rightBarHit);

            bool centerHit = ViewportTouchMapper.TryMapToVideo(800, 450, 1600, 900, 1080, 2400, out float normX, out float normY);
            Assert.True(centerHit);
            Assert.InRange(normX, 0.499f, 0.501f);
            Assert.InRange(normY, 0.499f, 0.501f);
        }

        [Fact]
        public void MapLandscapeVideoInTallViewport_IgnoresTopBottomBlackBars_MapsEdgesAccurately()
        {
            // viewport = 1000x1000, video = 2000x1000 -> rendered 1000x500, y in [250, 750]
            bool topBarHit = ViewportTouchMapper.TryMapToVideo(500, 100, 1000, 1000, 2000, 1000, out _, out _);
            Assert.False(topBarHit);

            bool bottomBarHit = ViewportTouchMapper.TryMapToVideo(500, 900, 1000, 1000, 2000, 1000, out _, out _);
            Assert.False(bottomBarHit);

            bool topLeftHit = ViewportTouchMapper.TryMapToVideo(0, 250, 1000, 1000, 2000, 1000, out float normX, out float normY);
            Assert.True(topLeftHit);
            Assert.InRange(normX, 0.0f, 0.001f);
            Assert.InRange(normY, 0.0f, 0.001f);

            bool bottomRightHit = ViewportTouchMapper.TryMapToVideo(1000, 750, 1000, 1000, 2000, 1000, out normX, out normY);
            Assert.True(bottomRightHit);
            Assert.InRange(normX, 0.999f, 1.0f);
            Assert.InRange(normY, 0.999f, 1.0f);
        }

        [Fact]
        public void TryMapToVideo_RejectsNonPositiveDimensions()
        {
            Assert.False(ViewportTouchMapper.TryMapToVideo(100, 100, 0, 900, 1080, 2400, out _, out _));
            Assert.False(ViewportTouchMapper.TryMapToVideo(100, 100, 1600, 900, 0, 2400, out _, out _));
        }
    }
}
