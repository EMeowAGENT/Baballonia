using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Baballonia.PaperTrackerCapture;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PaperCapture = Baballonia.PaperTrackerCapture.PaperTrackerCapture;

namespace Baballonia.Tests.PaperTracker;

[TestClass]
public class PaperUsbHardwareTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("PaperTrackerHardware")]
    public async Task ThreeUsbCameras_DecodeAndRestart()
    {
        // Never open hardware during an ordinary unit-test run.
        if (Environment.GetEnvironmentVariable("BABALLONIA_TEST_PAPER_USB") != "1")
        {
            Assert.Inconclusive("Set BABALLONIA_TEST_PAPER_USB=1 to explicitly enable connected-hardware tests.");
            return;
        }

        Assert.IsTrue(OperatingSystem.IsLinux());
        var devices = PaperUsbDevice.Discover();
        foreach (int slot in new[] { 0, 1, 2 })
            Assert.AreEqual(1, devices.Count(device => device.Slot == slot));

        var captures = new[] { "face", "left", "right" }
            .Select(role => new PaperCapture($"paperusb:///{role}", NullLogger.Instance)).ToArray();
        try
        {
            foreach (var capture in captures)
                Assert.IsTrue(await capture.StartCapture(), capture.Source);
            await AssertFrames(captures);

            var stop = Stopwatch.StartNew();
            foreach (var capture in captures)
                Assert.IsTrue(await capture.StopCapture());
            Assert.IsTrue(stop.Elapsed < TimeSpan.FromSeconds(3), $"Stop latency: {stop.Elapsed}");

            // Reopen the same capture objects, not merely new instances.
            foreach (var capture in captures)
                Assert.IsTrue(await capture.StartCapture(), capture.Source);
            await AssertFrames(captures);
        }
        finally
        {
            foreach (var capture in captures)
            {
                await capture.StopCapture();
                using var last = capture.AcquireRawMat();
                capture.Dispose();
            }
        }
    }

    private async Task AssertFrames(PaperCapture[] captures)
    {
        var counts = new int[captures.Length];
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(12) && counts.Any(count => count < 30))
        {
            for (int i = 0; i < captures.Length; i++)
            {
                using var mat = captures[i].AcquireRawMat();
                if (mat is null)
                    continue;
                Assert.AreEqual(320, mat.Width);
                Assert.AreEqual(240, mat.Height);
                counts[i]++;
            }
            await Task.Delay(10);
        }

        for (int i = 0; i < counts.Length; i++)
        {
            TestContext.WriteLine($"{captures[i].Source}: acquired={counts[i]}, " +
                $"decoded={captures[i].DecodedFrames}, failed={captures[i].FailedFrames}, " +
                $"dropped={captures[i].DroppedFrames}");
            Assert.IsTrue(counts[i] >= 30, captures[i].Source);
            Assert.AreEqual(0L, captures[i].FailedFrames, captures[i].Source);
        }
    }
}
