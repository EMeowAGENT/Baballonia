using Baballonia.CaptureBin.IO;
using CaptureBinIO = Baballonia.CaptureBin.IO.CaptureBin;
using Baballonia.Contracts;
using Baballonia.Desktop.Calibration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Baballonia.Tests.Calibration;

[TestClass]
public class TrainerOptionsTest
{
    [TestMethod]
    public void NormalizeParts_LowerCasesDeduplicatesAndDropsUnsupported()
    {
        var parts = TrainerOptions.NormalizeParts([" Gaze ", "blink", "GAZE", "brow", ""]);

        CollectionAssert.AreEqual(new[] { "gaze", "blink" }, parts.ToArray());
        CollectionAssert.AreEqual(Array.Empty<string>(), TrainerOptions.NormalizeParts(null).ToArray());
    }

    [TestMethod]
    public void ToArguments_IncludesRequestedOptions()
    {
        var options = new TrainerOptions
        {
            Parts = ["gaze"],
            Epochs = 12,
            MinSteps = 350,
            WarmStart = true,
            ProgressEvery = 50,
        };

        Assert.AreEqual(
            "--parts gaze --min-steps 350 --progress-every 50 --epochs 12 --warm-start",
            options.ToArguments());
    }

    [TestMethod]
    public void ToArguments_OmitsEpochsWhenNull()
    {
        var options = new TrainerOptions
        {
            Parts = ["gaze", "blink"],
            Epochs = null,
            MinSteps = 400,
            WarmStart = false,
            ProgressEvery = 25,
        };

        Assert.AreEqual(
            "--parts gaze,blink --min-steps 400 --progress-every 25",
            options.ToArguments());
    }

    [TestMethod]
    public void ToArguments_RejectsEmptyPartList()
    {
        var options = new TrainerOptions { Parts = ["brow"] };
        Assert.ThrowsExactly<ArgumentException>(() => options.ToArguments());
    }
}

[TestClass]
public class GazeCaptureValidatorTest
{
    private static CaptureFrameHeader Header(float pitch, float yaw) => new()
    {
        RoutinePitch = pitch,
        RoutineYaw = yaw,
        LeftEyePitch = pitch,
        LeftEyeYaw = yaw,
        RightEyePitch = pitch,
        RightEyeYaw = yaw,
    };

    private static IEnumerable<CaptureFrameHeader> Sweep(int count, float pitchSpan, float yawSpan)
    {
        for (var i = 0; i < count; i++)
        {
            var t = count <= 1 ? 0f : (float)i / (count - 1);
            yield return Header(-pitchSpan / 2 + pitchSpan * t, -yawSpan / 2 + yawSpan * t);
        }
    }

    [TestMethod]
    public void PercentileSpan_IgnoresSingleOutlier()
    {
        var values = Enumerable.Repeat(0f, 100).Concat([1000f]).ToArray();
        var span = GazeCaptureValidator.PercentileSpan(values);
        Assert.IsTrue(span < 1.0, $"Expected outlier to be trimmed, got {span}");
    }

    [TestMethod]
    public void Evaluate_AcceptsEnoughFramesAndMovement()
    {
        var quality = GazeCaptureValidator.Evaluate(Sweep(400, 30, 30));
        Assert.IsTrue(quality.IsSufficient, quality.FailureMessage);
        Assert.AreEqual(400, quality.FrameCount);
    }

    [TestMethod]
    public void Evaluate_RejectsTooFewFrames()
    {
        var quality = GazeCaptureValidator.Evaluate(Sweep(299, 30, 30));
        Assert.IsFalse(quality.IsSufficient);
        StringAssert.Contains(quality.FailureMessage, "299 frames");
    }

    [TestMethod]
    public void Evaluate_RejectsInsufficientSpan()
    {
        var quality = GazeCaptureValidator.Evaluate(Sweep(400, 5, 40));
        Assert.IsFalse(quality.IsSufficient);
        StringAssert.Contains(quality.FailureMessage, "pitch span");
    }

    [TestMethod]
    public void Evaluate_UsesPerEyeFallbackWhenRoutineAnglesAreEmpty()
    {
        var headers = Sweep(400, 30, 30).Select(h => new CaptureFrameHeader
        {
            RoutinePitch = 0,
            RoutineYaw = 0,
            LeftEyePitch = h.LeftEyePitch,
            LeftEyeYaw = h.LeftEyeYaw,
            RightEyePitch = h.RightEyePitch,
            RightEyeYaw = h.RightEyeYaw,
        });

        var quality = GazeCaptureValidator.Evaluate(headers);
        Assert.IsTrue(quality.IsSufficient, quality.FailureMessage);
    }

    [TestMethod]
    public void ReadHeaders_SkipsPayloadsAndMatchesFrameCount()
    {
        var path = Path.Combine(Path.GetTempPath(), $"baballonia-headers-{Guid.NewGuid():N}.bin");
        try
        {
            var frames = new List<Frame>();
            for (var i = 0; i < 5; i++)
            {
                frames.Add(new Frame
                {
                    Header = Header(i, i),
                    LeftJpeg = [1, 2, 3],
                    RightJpeg = [4, 5],
                });
            }

            CaptureBinIO.WriteAll(path, frames);
            var headers = CaptureBinIO.ReadHeaders(path).ToList();

            Assert.AreEqual(5, headers.Count);
            Assert.AreEqual(3u, headers[0].JpegDataLeftLength);
            Assert.AreEqual(2u, headers[0].JpegDataRightLength);
            Assert.AreEqual(4f, headers[4].RoutinePitch);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
