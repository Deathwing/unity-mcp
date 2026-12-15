#if UNITY_EDITOR

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class CaptureMathTests
    {
        // ─── ClampToLongEdge ─────────────────────────────────────────────

        [TestCase(1920, 1080, 512, 512, 288, TestName = "Landscape 1920x1080 -> 512 long edge")]
        [TestCase(1080, 1920, 512, 288, 512, TestName = "Portrait 1080x1920 -> 512 long edge")]
        [TestCase(2048, 2048, 256, 256, 256, TestName = "Square shrinks both axes")]
        [TestCase(4096, 2160, 1024, 1024, 540, TestName = "4K landscape -> 1024")]
        [TestCase(1000, 333, 100, 100, 33, TestName = "Rounds to nearest (33.3 -> 33)")]
        [TestCase(1000, 335, 100, 100, 34, TestName = "Rounds half up (33.5 -> 34)")]
        public void ClampToLongEdge_ShrinksPreservingAspect(int w, int h, int max, int expectedW, int expectedH)
        {
            var (rw, rh) = CaptureCore.ClampToLongEdge(w, h, max);
            Assert.AreEqual(expectedW, rw, "width");
            Assert.AreEqual(expectedH, rh, "height");
        }

        [TestCase(640, 480, 1024, TestName = "Already within cap is untouched")]
        [TestCase(1024, 768, 1024, TestName = "Exactly at cap is untouched")]
        [TestCase(1920, 1080, 0, TestName = "maxLongEdge 0 disables the cap")]
        [TestCase(1920, 1080, -5, TestName = "Negative maxLongEdge disables the cap")]
        public void ClampToLongEdge_NoOpWhenNotNeeded(int w, int h, int max)
        {
            var (rw, rh) = CaptureCore.ClampToLongEdge(w, h, max);
            Assert.AreEqual(w, rw, "width");
            Assert.AreEqual(h, rh, "height");
        }

        [TestCase(4096, 1, 256, TestName = "Extreme landscape never rounds height to 0")]
        [TestCase(1, 4096, 256, TestName = "Extreme portrait never rounds width to 0")]
        [TestCase(10000, 3, 1, TestName = "Cap of 1 keeps both axes >= 1")]
        public void ClampToLongEdge_NeverReturnsZeroAxis(int w, int h, int max)
        {
            var (rw, rh) = CaptureCore.ClampToLongEdge(w, h, max);
            Assert.GreaterOrEqual(rw, 1, "width");
            Assert.GreaterOrEqual(rh, 1, "height");
            Assert.AreEqual(max, System.Math.Max(rw, rh), "long edge equals the cap");
        }

        [Test]
        public void ClampToLongEdge_NeverGrows()
        {
            var (rw, rh) = CaptureCore.ClampToLongEdge(320, 200, 4096);
            Assert.AreEqual(320, rw);
            Assert.AreEqual(200, rh);
        }

        [Test]
        public void ClampToLongEdge_NonPositiveInputIsRaisedToOne()
        {
            var (rw, rh) = CaptureCore.ClampToLongEdge(0, -3, 0);
            Assert.AreEqual(1, rw);
            Assert.AreEqual(1, rh);
        }

        // ─── ClampDimensions ─────────────────────────────────────────────

        [TestCase(1920, 1080, 1920, 1080, TestName = "Typical size passes through")]
        [TestCase(0, 0, 1920, 1080, TestName = "Zero means default 1920x1080")]
        [TestCase(-1, -1, 1920, 1080, TestName = "Negative means default 1920x1080")]
        [TestCase(0, 720, 1920, 720, TestName = "Only width defaulted")]
        [TestCase(1280, 0, 1280, 1080, TestName = "Only height defaulted")]
        [TestCase(8000, 9000, 4096, 4096, TestName = "Clamped to 4096")]
        [TestCase(4096, 4097, 4096, 4096, TestName = "Upper bound is inclusive")]
        [TestCase(1, 1, 1, 1, TestName = "Lower bound of 1 is allowed")]
        public void ClampDimensions_Table(int w, int h, int expectedW, int expectedH)
        {
            var (rw, rh) = CaptureCore.ClampDimensions(w, h);
            Assert.AreEqual(expectedW, rw, "width");
            Assert.AreEqual(expectedH, rh, "height");
        }
    }
}

#endif
