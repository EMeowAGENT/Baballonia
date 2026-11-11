using System;
using Baballonia.Contracts;
using Baballonia.Services;
using Baballonia.Services.Calibration;
using Baballonia.Services.events;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Enums;
using JetBrains.Annotations;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;

namespace Baballonia.Tests.Calibration;

[TestClass]
[TestSubject(typeof(EyeProcessingPipeline))]
public class GazeCalibrationPipelineTest
{
    /// <summary>
    /// The raw calibration event must carry the post-PFLD / pre-affine output,
    /// while the filter must see the corrected values.
    /// </summary>
    [TestMethod]
    public void RunUpdate_PublishesRawSampleBeforeApplyingCalibration()
    {
        var calibration = new GazeCalibrationService(new InMemorySettingsService());
        Assert.IsTrue(calibration.TryFitAndSave(
            GazeCalibrationServiceTest.CreateSamples(GazeCalibrationServiceTest.Count, noiseDeg: 0),
            GazeCalibrationServiceTest.ModelHash,
            out var report), report.FailureReason);

        var bus = new EyePipelineEventBus();
        EyePipelineEvents.GazeCalibrationSampleEvent? sampleEvent = null;
        bus.Subscribe<EyePipelineEvents.GazeCalibrationSampleEvent>(e => sampleEvent = e);

        var filterInput = default(float[]);
        var pipeline = new EyeProcessingPipeline(bus)
        {
            VideoSource = new FakeVideoSource(),
            ImageTransformer = new FakeTransformer(),
            ImageConverter = new FakeConverter(),
            InferenceService = new FakeInferenceRunner(),
            Filter = new RecordingFilter(input => filterInput = (float[])input.Clone()),
            GazeCalibration = calibration
        };

        try
        {
            float[]? result = null;
            for (var i = 0; i < 8 && result is null; i++)
                result = pipeline.RunUpdate();

            Assert.IsNotNull(result, "pipeline never produced a result");
            Assert.IsNotNull(sampleEvent, "calibration sample event was not published");
            Assert.IsNotNull(filterInput, "filter never ran");

            // Raw, pre-correction values must survive in the event.
            Assert.AreEqual(FakeInferenceRunner.LeftPitch, sampleEvent!.Expressions[0], 1e-6f);
            Assert.AreEqual(FakeInferenceRunner.LeftYaw, sampleEvent.Expressions[1], 1e-6f);
            Assert.AreEqual(FakeInferenceRunner.LeftLid, sampleEvent.Expressions[2], 1e-6f);
            Assert.AreEqual(FakeInferenceRunner.RightPitch, sampleEvent.Expressions[3], 1e-6f);
            Assert.AreEqual(FakeInferenceRunner.RightYaw, sampleEvent.Expressions[4], 1e-6f);
            Assert.AreEqual(FakeInferenceRunner.RightLid, sampleEvent.Expressions[5], 1e-6f);

            // The affine correction must be visible downstream (but not on lids).
            Assert.AreNotEqual(sampleEvent.Expressions[0], filterInput![0], 1e-3f,
                "affine correction was not applied before the filter");
            Assert.AreNotEqual(sampleEvent.Expressions[3], filterInput[3], 1e-3f,
                "affine correction was not applied before the filter");
            Assert.AreEqual(sampleEvent.Expressions[2], filterInput[2], 1e-6f);
            Assert.AreEqual(sampleEvent.Expressions[5], filterInput[5], 1e-6f);
        }
        finally
        {
            pipeline.Dispose();
        }
    }

    private sealed class FakeVideoSource : IVideoSource
    {
        public bool Start() => true;
        public bool Stop() => true;
        public Mat? GetFrame(ColorType? color = null) => new(32, 32, MatType.CV_8UC1, Scalar.All(128));
        public void Dispose()
        {
        }
    }

    private sealed class FakeTransformer : IImageTransformer
    {
        public Mat? Apply(Mat image) => new(32, 32, MatType.CV_8UC2, Scalar.All(128));
    }

    private sealed class FakeConverter : IImageConverter
    {
        public void Convert(Mat input, DenseTensor<float> outTensor)
        {
        }
    }

    private sealed class FakeInferenceRunner : IInferenceRunner
    {
        public const float LeftPitch = 0.6f;
        public const float LeftYaw = 0.2f;
        public const float LeftLid = 0.05f;
        public const float RightPitch = 0.3f;
        public const float RightYaw = 0.8f;
        public const float RightLid = 0.05f;

        public float[]? Run() => [LeftPitch, LeftYaw, LeftLid, RightPitch, RightYaw, RightLid];

        public DenseTensor<float> GetInputTensor() => new(new[] { 1, 8, 32, 32 });
    }

    private sealed class RecordingFilter(Action<float[]> onFilter) : IFilter
    {
        public float[] Filter(float[] input)
        {
            onFilter(input);
            return input;
        }
    }
}
