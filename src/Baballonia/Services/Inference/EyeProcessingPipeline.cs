using OpenCvSharp;
﻿using Baballonia.Services.Calibration;
using Baballonia.Services.events;
using Baballonia.Services.Inference.Enums;
using System;

namespace Baballonia.Services.Inference;

public class EyeProcessingPipeline(IEyePipelineEventBus eyePipelineEventBus) : DefaultProcessingPipeline, IDisposable
{
    private readonly FastCorruptionDetector.FastCorruptionDetector _fastCorruptionDetector = new();
    private readonly ImageCollector _imageCollector = new();

    public enum EyelidMode
    {
        Both,
        LeftOnly,
        RightOnly
    }

    /// <summary>
    /// Optional dedicated eyelid model. It runs on the dual-eye image before
    /// the temporal eye model and overrides the lid channels afterwards.
    /// </summary>
    public IEyelidEnhancer? EyelidEnhancer { get; set; }

    /// <summary>
    /// Which eye the eyelid enhancer should use when mirroring a single eye.
    /// </summary>
    public EyelidMode EyelidModeSetting { get; set; } = EyelidMode.Both;

    public bool StabilizeEyes { get; set; } = true;

    /// <summary>
    /// Optional affine gaze calibration. When present it is applied after the
    /// eyelid enhancer (so raw calibration samples never include the previous
    /// correction) and before the OneEuro filter and ProcessExpressions.
    /// </summary>
    public GazeCalibrationService? GazeCalibration { get; set; }

    public float[]? RunUpdate()
    {
        var frame = VideoSource?.GetFrame(ColorType.Gray8);
        if(frame == null)
            return null;

        Mat? transformed = null;
        Mat? collected = null;
        try
        {
            if (_fastCorruptionDetector.IsCorrupted(frame).isCorrupted)
                return null;

            eyePipelineEventBus.Publish(new EyePipelineEvents.NewFrameEvent(frame));

            transformed = ImageTransformer?.Apply(frame);
            if(transformed == null)
                return null;

            EyelidEnhancer?.CaptureEyeImages(transformed);
            eyePipelineEventBus.Publish(new EyePipelineEvents.NewTransformedFrameEvent(transformed));

            collected = _imageCollector.Apply(transformed);
            if (collected == null)
                return null;

            if (InferenceService == null)
                return null;

            ImageConverter?.Convert(collected, InferenceService.GetInputTensor());

            var inferenceResult = InferenceService?.Run();
            if(inferenceResult == null)
                return null;

            EyelidEnhancer?.Enhance(inferenceResult);

            // Publish the raw model output for calibration BEFORE applying any
            // affine correction, so a recalibration never fits on top of the
            // previous one. Clone because subscribers may keep the array.
            eyePipelineEventBus.Publish(
                new EyePipelineEvents.GazeCalibrationSampleEvent((float[])inferenceResult.Clone()));

            GazeCalibration?.Apply(ref inferenceResult);

            if (Filter != null)
            {
                inferenceResult = Filter.Filter(inferenceResult);
            }

            ProcessExpressions(ref inferenceResult);

            eyePipelineEventBus.Publish(new EyePipelineEvents.NewFilteredResultEvent(inferenceResult));

            return inferenceResult;
        }
        finally
        {
            collected?.Dispose();
            transformed?.Dispose();
            frame.Dispose();
        }
    }

    private bool ProcessExpressions(ref float[] arKitExpressions)
    {
        if (arKitExpressions.Length < Utils.EyeRawExpressions)
            return false;

        const float mulV = 2.0f;
        const float mulY = 2.0f;

        var leftPitch = arKitExpressions[0] * mulY - mulY / 2;
        var leftYaw = arKitExpressions[1] * mulV - mulV / 2;
        var leftLid = 1 - arKitExpressions[2];

        var rightPitch = arKitExpressions[3] * mulY - mulY / 2;
        var rightYaw = arKitExpressions[4] * mulV - mulV / 2;
        var rightLid = 1 - arKitExpressions[5];

        var lidSum = leftLid + rightLid;
        var eyeY = lidSum > 1e-4f
            ? (leftPitch * leftLid + rightPitch * rightLid) / lidSum
            : 0.0f;

        var leftEyeYawCorrected = rightYaw * (1 - leftLid) + leftYaw * leftLid;
        var rightEyeYawCorrected = leftYaw * (1 - rightLid) + rightYaw * rightLid;

        if (StabilizeEyes)
        {
            var rawConvergence = (rightEyeYawCorrected - leftEyeYawCorrected) / 2.0f;
            var convergence = Math.Max(rawConvergence, 0.0f); // We clamp the value here to avoid accidental divergence, as the model sometimes decides that's a thing

            var averagedYaw = (rightEyeYawCorrected + leftEyeYawCorrected) / 2.0f;

            leftEyeYawCorrected = averagedYaw - convergence;
            rightEyeYawCorrected = averagedYaw + convergence;
        }

        // Publish the corrected, stabilized values (the same data the OSC/VRCFT
        // path consumes) instead of raw model output. Lock 1/open, 0/closed.
        //
        // The model's left/right heads are swapped relative to the physical
        // eyes: the OSC/VRCFT path compensates by writing rightYaw to
        // LeftEyeX and leftYaw to RightEyeX. Mirror that here so the UDP
        // per-eye fields are physical left/right as well.
        var combinedYaw = (leftEyeYawCorrected + rightEyeYawCorrected) * 0.5f;
        eyePipelineEventBus.Publish(new EyePipelineEvents.EyeGazeSampleEvent(
            combinedYaw * 45.0f,
            eyeY * 45.0f,
            rightEyeYawCorrected * 45.0f,
            rightPitch * 45.0f,
            leftEyeYawCorrected * 45.0f,
            leftPitch * 45.0f,
            rightLid,
            leftLid));

        // [left pitch, left yaw, left lid...
        float[] convertedExpressions = new float[Utils.EyeRawExpressions];

        convertedExpressions[0] = rightEyeYawCorrected; // left pitch
        convertedExpressions[1] = eyeY;                   // left yaw
        convertedExpressions[2] = rightLid;               // left lid
        convertedExpressions[3] = leftEyeYawCorrected;  // right pitch
        convertedExpressions[4] = eyeY;                   // right yaw
        convertedExpressions[5] = leftLid;                // right lid

        arKitExpressions = convertedExpressions;

        return true;
    }


    public void Dispose()
    {
        TryDisposeObject(VideoSource);
        TryDisposeObject(ImageTransformer);
        TryDisposeObject(ImageConverter);
        TryDisposeObject(InferenceService);
        TryDisposeObject(Filter);
        TryDisposeObject(EyelidEnhancer);
        TryDisposeObject(_fastCorruptionDetector);
        TryDisposeObject(_imageCollector);
    }

    private void TryDisposeObject(object? obj)
    {
        (obj as IDisposable)?.Dispose();
    }
}
