using Baballonia.CaptureBin.IO;
using CaptureBinIO = Baballonia.CaptureBin.IO.CaptureBin;
using OverlaySDK;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration;

/// <summary>
/// Result of a cheap, header-only gaze capture quality check.
/// </summary>
public sealed record GazeCaptureQuality(
    int FrameCount,
    double PitchSpan,
    double YawSpan,
    int MinimumFrames,
    double MinimumSpanDegrees)
{
    public const int DefaultMinimumFrames = 300;
    public const double DefaultMinimumSpanDegrees = 20.0;

    public bool IsSufficient => FrameCount >= MinimumFrames
                                && PitchSpan >= MinimumSpanDegrees
                                && YawSpan >= MinimumSpanDegrees;

    public string FailureMessage
    {
        get
        {
            var problems = new List<string>();
            if (FrameCount < MinimumFrames)
                problems.Add($"only {FrameCount} frames captured (need at least {MinimumFrames})");
            if (YawSpan < MinimumSpanDegrees)
                problems.Add($"yaw span {YawSpan:F1}° (need at least {MinimumSpanDegrees:F0}°)");
            if (PitchSpan < MinimumSpanDegrees)
                problems.Add($"pitch span {PitchSpan:F1}° (need at least {MinimumSpanDegrees:F0}°)");

            return "Gaze capture quality is too low: " + string.Join("; ", problems) +
                   ". Keep your eyes on the target and move your head smoothly through the full range during the whole capture, then try again.";
        }
    }
}

/// <summary>
/// Pure helpers for evaluating a gaze capture without decoding JPEG payloads.
/// </summary>
public static class GazeCaptureValidator
{
    /// <summary>
    /// Compute the robust (1st-99th percentile) span of a set of angle values.
    /// The percentile trim keeps a single bad frame from inflating the span.
    /// </summary>
    public static double PercentileSpan(IEnumerable<float> values, double lowerPercentile = 0.01,
        double upperPercentile = 0.99)
    {
        var sorted = values
            .Where(v => !float.IsNaN(v) && !float.IsInfinity(v))
            .OrderBy(v => v)
            .ToArray();
        if (sorted.Length == 0)
            return 0.0;
        if (sorted.Length == 1)
            return 0.0;

        var lowerIndex = Math.Clamp((int)Math.Floor((sorted.Length - 1) * lowerPercentile), 0, sorted.Length - 1);
        var upperIndex = Math.Clamp((int)Math.Ceiling((sorted.Length - 1) * upperPercentile), 0, sorted.Length - 1);
        return Math.Abs(sorted[upperIndex] - sorted[lowerIndex]);
    }

    public static GazeCaptureQuality Evaluate(
        IEnumerable<CaptureFrameHeader> headers,
        int minimumFrames = GazeCaptureQuality.DefaultMinimumFrames,
        double minimumSpanDegrees = GazeCaptureQuality.DefaultMinimumSpanDegrees)
    {
        var frames = headers as IReadOnlyList<CaptureFrameHeader> ?? headers.ToList();
        if (frames.Count == 0)
        {
            return new GazeCaptureQuality(0, 0, 0, minimumFrames, minimumSpanDegrees);
        }

        var routinePitch = new List<float>(frames.Count);
        var routineYaw = new List<float>(frames.Count);
        var leftPitch = new List<float>(frames.Count);
        var leftYaw = new List<float>(frames.Count);
        var rightPitch = new List<float>(frames.Count);
        var rightYaw = new List<float>(frames.Count);

        foreach (var frame in frames)
        {
            routinePitch.Add(frame.RoutinePitch);
            routineYaw.Add(frame.RoutineYaw);
            leftPitch.Add(frame.LeftEyePitch);
            leftYaw.Add(frame.LeftEyeYaw);
            rightPitch.Add(frame.RightEyePitch);
            rightYaw.Add(frame.RightEyeYaw);
        }

        // Prefer the unified routine angles, but tolerate drivers that only
        // populate the per-eye channels.
        var pitchSpan = Math.Max(
            PercentileSpan(routinePitch),
            Math.Max(PercentileSpan(leftPitch), PercentileSpan(rightPitch)));
        var yawSpan = Math.Max(
            PercentileSpan(routineYaw),
            Math.Max(PercentileSpan(leftYaw), PercentileSpan(rightYaw)));

        return new GazeCaptureQuality(
            frames.Count, pitchSpan, yawSpan, minimumFrames, minimumSpanDegrees);
    }

    public static GazeCaptureQuality EvaluateFile(
        string path,
        int minimumFrames = GazeCaptureQuality.DefaultMinimumFrames,
        double minimumSpanDegrees = GazeCaptureQuality.DefaultMinimumSpanDegrees)
    {
        return Evaluate(CaptureBinIO.ReadHeaders(path), minimumFrames, minimumSpanDegrees);
    }
}

/// <summary>
/// Fails calibration early when the gaze capture did not cover enough frames
/// or eye movement, instead of training (and shipping) a bad model.
/// </summary>
public sealed class ValidateGazeCaptureStep(
    string fileName = "gaze.bin",
    int minimumFrames = GazeCaptureQuality.DefaultMinimumFrames,
    double minimumSpanDegrees = GazeCaptureQuality.DefaultMinimumSpanDegrees)
    : ICalibrationStep
{
    public string Name => "gaze_quality";

    public Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var path = Path.Combine(Utils.ModelDataDirectory, fileName);
        if (!File.Exists(path))
            throw new InvalidOperationException($"Gaze capture file {path} was not created. Calibration cannot continue.");

        var quality = GazeCaptureValidator.EvaluateFile(path, minimumFrames, minimumSpanDegrees);
        if (!quality.IsSufficient)
            throw new InvalidOperationException(quality.FailureMessage);

        return Task.CompletedTask;
    }
}
